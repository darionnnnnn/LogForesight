using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using LogForesight.Web.Auth;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 第 82 輪批次 C4：Cookie 驗證讀使用者資料失敗（資料庫暫時讀不到）的契約。
/// 讀取失敗的請求視為未登入（頁面回站台錯誤頁 500、API 回標準信封），不清登入 cookie，
/// 資料庫恢復後同一個 cookie 直接進入。沿用 <see cref="AuthDbFailureProbeXTests"/> 的替身寫法。
/// </summary>
[Collection("NLogGlobalConfig")]
public class AuthDbFailureCookieTests
{
    private const string Secret = "C4-SECRET-DB-DOWN";

    public class Proxy : DispatchProxy
    {
        public IUserStore Inner = null!;
        public static volatile bool Throw;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (Throw && targetMethod!.Name == nameof(IUserStore.Get)) throw new InvalidOperationException(Secret);
            try { return targetMethod!.Invoke(Inner, args); }
            catch (TargetInvocationException e) { throw e.InnerException!; }
        }
    }

    private static async Task Run(Func<HttpClient, string, Task> body)
    {
        var root = Path.Combine(Path.GetTempPath(), "lf-c4-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var saved = new Dictionary<string, string?>();
        void Set(string k, string v) { saved[k] = Environment.GetEnvironmentVariable(k); Environment.SetEnvironmentVariable(k, v); }
        var savedNLog = NLog.LogManager.Configuration;
        Proxy.Throw = false;
        try
        {
            Set("Storage__Type", "Sqlite"); Set("Storage__DataRoot", root); Set("Storage__ConnectionString", "");
            Set("Auth__Provider", "Stub"); Set("Server__PathBase", "");
            using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            {
                b.UseSetting(Microsoft.AspNetCore.Hosting.WebHostDefaults.EnvironmentKey, "Development");
                b.ConfigureTestServices(s =>
                {
                    s.RemoveAll<IHostedService>();
                    var d = s.Last(x => x.ServiceType == typeof(IUserStore));
                    s.Remove(d);
                    s.AddSingleton<IUserStore>(sp =>
                    {
                        var inner = d.ImplementationFactory != null ? (IUserStore)d.ImplementationFactory(sp)
                            : (IUserStore)ActivatorUtilities.CreateInstance(sp, d.ImplementationType!);
                        var p = DispatchProxy.Create<IUserStore, Proxy>();
                        ((Proxy)(object)p).Inner = inner;
                        return p;
                    });
                });
            });
            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false, HandleCookies = false, BaseAddress = new Uri("https://localhost/")
            });
            client.DefaultRequestHeaders.Add("X-Requested-By", "LogForesight");
            using var login = await client.PostAsJsonAsync("api/auth/login", new { account = "demo-admin", password = "" });
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            await body(client, AuthTestKit.ReadSessionCookiePair(login)!);
        }
        finally
        {
            Proxy.Throw = false;
            foreach (var (k, v) in saved) Environment.SetEnvironmentVariable(k, v);
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (NLog.LogManager.Configuration != null && DateTime.UtcNow < deadline) Thread.Sleep(20);
            NLog.LogManager.Configuration = savedNLog;
            CryptoHelper.ResetForTests();
            try { Directory.Delete(root, true); } catch { }
        }
    }

    private static async Task<HttpResponseMessage> Send(HttpClient c, string cookie, string url, bool page)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Add("Cookie", cookie);
        if (page) req.Headers.Add("Accept", "text/html");
        return await c.SendAsync(req);
    }

    private static string Title(string html) =>
        System.Text.RegularExpressions.Regex.Match(html, "<title>(.*?)</title>").Groups[1].Value;

    [Fact]
    public async Task 讀取失敗的請求不被當成已登入_回應不含受保護頁面內容()
    {
        await Run(async (c, cookie) =>
        {
            using var ok = await Send(c, cookie, "/", true);
            var okBody = await ok.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            var protectedTitle = Title(okBody);
            Assert.False(string.IsNullOrWhiteSpace(protectedTitle));

            Proxy.Throw = true;
            using var r = await Send(c, cookie, "/", true);
            var body = await r.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.InternalServerError, r.StatusCode);
            Assert.NotEqual(protectedTitle, Title(body));
            Assert.DoesNotContain(Secret, body);
            Assert.Contains("發生未預期的錯誤", body);

            using var api = await Send(c, cookie, "api/auth/me", false);
            Assert.NotEqual(HttpStatusCode.OK, api.StatusCode);
        });
    }

    [Fact]
    public async Task 讀取失敗的回應不清除登入cookie()
    {
        await Run(async (c, cookie) =>
        {
            Proxy.Throw = true;
            foreach (var (url, page) in new[] { ("/", true), ("api/auth/me", false) })
            {
                using var r = await Send(c, cookie, url, page);
                if (r.Headers.TryGetValues("Set-Cookie", out var values))
                    Assert.DoesNotContain(values, v => v.StartsWith("lf_session=", StringComparison.Ordinal));
            }
        });
    }

    [Fact]
    public async Task 資料庫恢復後同一個cookie的下一個請求正常進入()
    {
        await Run(async (c, cookie) =>
        {
            Proxy.Throw = true;
            using var bad = await Send(c, cookie, "/", true);
            Assert.Equal(HttpStatusCode.InternalServerError, bad.StatusCode);

            Proxy.Throw = false;
            using var page = await Send(c, cookie, "/", true);
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            using var api = await Send(c, cookie, "api/auth/me", false);
            Assert.Equal(HttpStatusCode.OK, api.StatusCode);
        });
    }

    [Fact]
    public async Task 讀取失敗時API路徑回標準JSON信封且不含例外原文()
    {
        await Run(async (c, cookie) =>
        {
            Proxy.Throw = true;
            using var r = await Send(c, cookie, "api/auth/me", false);
            var body = await r.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.InternalServerError, r.StatusCode);
            Assert.DoesNotContain(Secret, body);
            using var doc = JsonDocument.Parse(body);
            Assert.False(doc.RootElement.GetProperty("success").GetBoolean());
            Assert.False(string.IsNullOrEmpty(doc.RootElement.GetProperty("error").GetProperty("code").GetString()));
        });
    }
}
