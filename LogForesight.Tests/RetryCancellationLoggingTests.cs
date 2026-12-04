using System.Net;
using System.Text;
using NLog;
using NLog.Config;
using NLog.Targets;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 使用者取消（呼叫端的權杖已觸發）不是逾時：重試策略不得把它當成可重試的失敗，也不得記「第 N 次重試」警告
/// （docs/archive/FEEDBACK-83-PLAN.md 批次 A）。未取消的逾時與連線失敗照舊重試、照舊記錄（反例那一側）。
///
/// 紀錄以 NLog 記憶體 target 收集，並以 <see cref="ScopeContext"/> 的逐案識別碼過濾：全量並行時別的測試也會記同一句，
/// 只比對訊息會把別人的紀錄算進來。ScopeContext 隨 AsyncLocal 流進 Polly 的回呼。
/// </summary>
public class RetryCancellationLoggingTests
{
    private const string BaseUrl = "https://sentinel.local:8443";
    private static string AuthUrl => $"{BaseUrl}/SentinelAuthServices/auth/tokens";
    private static string JobCollectionUrl => $"{BaseUrl}/SentinelRESTServices/objects/event-search";

    private static SentinelServer Server() => new()
    {
        Name = "SENTINEL-RETRY-CANCEL", BaseUrl = BaseUrl, Username = "svc", Password = "secret"
    };

    private static SentinelSearchRequest Request() =>
        new("evt:test", DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow);

    /// <summary>執行 <paramref name="body"/>，回傳這段期間、帶本案識別碼的 Warn 以上紀錄（訊息文字）。</summary>
    private static async Task<List<string>> CaptureWarnings(Func<Task> body)
    {
        var probe = Guid.NewGuid().ToString("N");
        var target = new MemoryTarget("lf-retry-cancel-" + probe)
        {
            Layout = "${level}|${scopeproperty:item=lf-retry-probe}|${message}"
        };
        var config = LogManager.Configuration ??= new LoggingConfiguration();
        config.AddTarget(target);
        config.AddRule(NLog.LogLevel.Warn, NLog.LogLevel.Fatal, target, "*");
        LogManager.ReconfigExistingLoggers();
        try
        {
            using (ScopeContext.PushProperty("lf-retry-probe", probe))
            {
                await body();
            }
            return target.Logs
                .Select(line => line.Split('|', 3))
                .Where(parts => parts.Length == 3 && parts[1] == probe)
                .Select(parts => parts[2])
                .ToList();
        }
        finally
        {
            config.RemoveTarget(target.Name);
            config.LoggingRules.Where(r => r.Targets.Contains(target)).ToList().ForEach(r => config.LoggingRules.Remove(r));
            LogManager.ReconfigExistingLoggers();
        }
    }

    private sealed class Handler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> OnSend { get; set; } =
            (_, _) => throw new InvalidOperationException("測試未設定 OnSend");
        public List<(HttpMethod Method, string Url)> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (Requests) Requests.Add((request.Method, request.RequestUri!.ToString()));
            return OnSend(request, ct);
        }
    }

    /// <summary>回應本文讀完的那一刻才取消：HttpClient 已經把完整的失敗回應交出來，取消落在「回應到手」與「重試判定」之間。</summary>
    private sealed class CancelWhenReadContent(CancellationTokenSource cts) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            cts.Cancel();
            return Task.CompletedTask;
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return true;
        }
    }

    // ── Sentinel ────────────────────────────────────────────────────────────

    /// <summary>A-v1：請求進行中呼叫端取消 → 只送 1 次、沒有重試紀錄、例外仍是 OCE 且不被包成 SentinelClientException。</summary>
    [Fact]
    public async Task Sentinel_請求進行中呼叫端取消_不重試不記重試警告()
    {
        var handler = new Handler();
        using var cts = new CancellationTokenSource();
        handler.OnSend = async (req, ct) =>
        {
            cts.Cancel();
            await Task.Yield();
            throw new TaskCanceledException("模擬按下停止時中止的連線", null, cts.Token);
        };

        Exception? ex = null;
        var warnings = await CaptureWarnings(async () =>
        {
            await using var client = new SentinelClient(Server(), new NetiqOptions { RetryCount = 3, TimeoutSeconds = 120 }, handler);
            ex = await Record.ExceptionAsync(() => client.SearchAsync(Request(), cts.Token));
        });

        Assert.IsAssignableFrom<OperationCanceledException>(ex);
        Assert.IsNotType<SentinelClientException>(ex);
        Assert.Single(handler.Requests, r => r.Url == AuthUrl);
        Assert.DoesNotContain(warnings, w => w.Contains("次重試"));
    }

    /// <summary>A-v1 另一例：進入前權杖就已取消 → 一個請求都不送、沒有任何重試紀錄。</summary>
    [Fact]
    public async Task Sentinel_進入前已取消_不送請求不記重試警告()
    {
        var handler = new Handler();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Exception? ex = null;
        var warnings = await CaptureWarnings(async () =>
        {
            await using var client = new SentinelClient(Server(), new NetiqOptions { RetryCount = 3, TimeoutSeconds = 120 }, handler);
            ex = await Record.ExceptionAsync(() => client.SearchAsync(Request(), cts.Token));
        });

        Assert.IsAssignableFrom<OperationCanceledException>(ex);
        Assert.Empty(handler.Requests);
        Assert.DoesNotContain(warnings, w => w.Contains("次重試"));
    }

    /// <summary>A-v2：權杖未取消、請求逾時 → 照舊重試到上限、每次重試記一筆警告。</summary>
    [Fact]
    public async Task Sentinel_未取消的逾時_照舊重試並記警告()
    {
        var handler = new Handler
        {
            OnSend = (_, _) => throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout")
        };

        Exception? ex = null;
        var warnings = await CaptureWarnings(async () =>
        {
            await using var client = new SentinelClient(Server(), new NetiqOptions { RetryCount = 1, TimeoutSeconds = 120 }, handler);
            ex = await Record.ExceptionAsync(() => client.SearchAsync(Request()));
        });

        Assert.NotNull(ex);
        Assert.IsNotAssignableFrom<OperationCanceledException>(ex);
        Assert.Equal(2, handler.Requests.Count(r => r.Url == AuthUrl));
        Assert.Single(warnings, w => w.Contains("Sentinel 呼叫失敗，第 1/1 次重試"));
    }

    /// <summary>A-v7：建立搜尋工作（不重試逾時的那條管線）未取消的逾時仍只送 1 次，改動沒有波及它。</summary>
    [Fact]
    public async Task Sentinel_建立搜尋工作逾時_仍不重送()
    {
        var handler = new Handler();
        handler.OnSend = (req, _) =>
        {
            var url = req.RequestUri!.ToString();
            if (req.Method == HttpMethod.Post && url == AuthUrl)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"Token\":\"tok-1\"}", Encoding.UTF8, "application/json")
                });
            if (req.Method == HttpMethod.Post && url == JobCollectionUrl)
                throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        };

        await using var client = new SentinelClient(Server(), new NetiqOptions { RetryCount = 3, TimeoutSeconds = 120 }, handler);
        await Assert.ThrowsAnyAsync<Exception>(() => client.SearchAsync(Request()));

        Assert.Single(handler.Requests, r => r.Method == HttpMethod.Post && r.Url == JobCollectionUrl);
    }

    /// <summary>
    /// 取消的同時收到的是「不是取消」的失敗（503）：仍以取消離開，不得讓 SentinelTransientException 原樣穿出去——
    /// 管線會把它當成整台 Sentinel 失敗，使用者按停止卻記成失敗。
    /// </summary>
    [Fact]
    public async Task Sentinel_取消的同時收到503_仍以取消離開()
    {
        var handler = new Handler();
        using var cts = new CancellationTokenSource();
        handler.OnSend = (_, _) =>
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new CancelWhenReadContent(cts) });
        };

        await using var client = new SentinelClient(Server(), new NetiqOptions { RetryCount = 3, TimeoutSeconds = 120 }, handler);
        var ex = await Record.ExceptionAsync(() => client.SearchAsync(Request(), cts.Token));

        Assert.IsAssignableFrom<OperationCanceledException>(ex);
        Assert.Single(handler.Requests);
    }

    // ── AI ──────────────────────────────────────────────────────────────────

    private static AIService Ai(Handler handler, int retryCount) => new(
        new AiSettings { BaseUrl = "http://ai.local", RetryCount = retryCount, RetryDelaySeconds = 0, TimeoutSeconds = 30 },
        handler, NullAiRequestGate.Instance);

    /// <summary>A-v3：請求進行中呼叫端取消 → 只送 1 次、沒有「AI 網路層呼叫失敗」紀錄、取消原樣穿透。</summary>
    [Fact]
    public async Task AI_請求進行中呼叫端取消_不重試不記重試警告()
    {
        var handler = new Handler();
        using var cts = new CancellationTokenSource();
        handler.OnSend = async (_, _) =>
        {
            cts.Cancel();
            await Task.Yield();
            throw new TaskCanceledException("模擬按下停止時中止的連線", null, cts.Token);
        };

        Exception? ex = null;
        var warnings = await CaptureWarnings(async () =>
        {
            using var service = Ai(handler, retryCount: 3);
            ex = await Record.ExceptionAsync(() => service.ChatAsync("hi", ct: cts.Token));
        });

        Assert.IsAssignableFrom<OperationCanceledException>(ex);
        Assert.Single(handler.Requests);
        Assert.DoesNotContain(warnings, w => w.Contains("AI 網路層呼叫失敗"));
    }

    /// <summary>A-v4：未取消的連線失敗照舊重試並記錄。</summary>
    [Fact]
    public async Task AI_未取消的連線失敗_照舊重試並記警告()
    {
        var handler = new Handler { OnSend = (_, _) => throw new HttpRequestException("connection refused") };

        AiResponse? response = null;
        var warnings = await CaptureWarnings(async () =>
        {
            using var service = Ai(handler, retryCount: 1);
            response = await service.ChatAsync("hi");
        });

        Assert.False(response!.Success);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Single(warnings, w => w.Contains("AI 網路層呼叫失敗，第 1/1 次重試"));
    }

    /// <summary>A-v4：HttpClient 逾時（內層 TimeoutException）照舊不重試。</summary>
    [Fact]
    public async Task AI_HttpClient逾時_照舊不重試()
    {
        var handler = new Handler
        {
            OnSend = (_, _) => throw new TaskCanceledException("timeout", new TimeoutException())
        };

        using var service = Ai(handler, retryCount: 3);
        var response = await service.ChatAsync("hi");

        Assert.False(response.Success);
        Assert.Single(handler.Requests);
    }

    /// <summary>
    /// 取消的同時收到的是「不是取消」的失敗（HTTP 500）：仍以取消穿透，不得落到降級失敗路徑——
    /// 否則該筆會被寫成 AI 失敗，而不是留待下次補跑。
    /// </summary>
    [Fact]
    public async Task AI_取消的同時收到500_仍以取消穿透()
    {
        var handler = new Handler();
        using var cts = new CancellationTokenSource();
        handler.OnSend = (_, _) =>
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new CancelWhenReadContent(cts) });
        };

        using var service = Ai(handler, retryCount: 3);
        var ex = await Record.ExceptionAsync(() => service.ChatAsync("hi", ct: cts.Token));

        Assert.IsAssignableFrom<OperationCanceledException>(ex);
        Assert.Single(handler.Requests);
    }
}
