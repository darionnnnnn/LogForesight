using LogForesight.Core.Models;
using LogForesight.Core.Persistence;
using LogForesight.Web.Services.Mail;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace LogForesight.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class DayTodoMailSiteCollection
{
    public const string Name = "DayTodoMailSite";
}

/// <summary>
/// 站台真正的相依注入組裝、沒有任何登入者時，週報仍算得出全站的未結案數
/// （通知信服務沒拿到計算器時這一句整行不寫）。
/// </summary>
[Collection(DayTodoMailSiteCollection.Name)]
public class DayTodoMailSiteTests
{
    [Fact]
    public async Task 週報在沒有登入者時算得出非零的未結案數()
    {
        var dataRoot = Path.Combine(Path.GetTempPath(), "lf-daytodo-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataRoot);
        var savedNLog = NLog.LogManager.Configuration;
        var savedEnv = new Dictionary<string, string?>();
        var sender = new FakeSmtpMailSender();
        try
        {
            foreach (var (key, value) in new[]
                     {
                         ("Storage__Type", "Sqlite"), ("Storage__DataRoot", dataRoot),
                         ("Storage__ConnectionString", ""), ("Auth__Provider", "Stub")
                     })
            {
                savedEnv[key] = Environment.GetEnvironmentVariable(key);
                Environment.SetEnvironmentVariable(key, value);
            }

            using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting(Microsoft.AspNetCore.Hosting.WebHostDefaults.EnvironmentKey, "Development");
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IHostedService>();
                    services.RemoveAll<ISmtpMailSender>();
                    services.AddSingleton<ISmtpMailSender>(sender);
                });
            });
            var services = factory.Services;
            var now = DateTime.Today.AddHours(9);
            var host = services.GetRequiredService<IHostStore>().Upsert(new WebHost { HostName = "site-host", Active = true });
            services.GetRequiredService<StorageBackend>().RecordStore().Append(new DailyAnalysisRecord
            {
                HostId = host.HostId, Host = host.HostName, Date = DateTime.Today.AddDays(-2), RiskLevel = RiskLevels.High
            });
            services.GetRequiredService<ISystemSettingsStore>().Update(s =>
            {
                s.MailEnabled = true;
                s.SmtpServer = "smtp.test.local";
                s.MailFrom = "logforesight@test.local";
                s.MailRecipients = new List<string> { "ops@test.local" };
                s.MailWeeklyEnabled = true;
                s.MailWeeklyDayOfWeek = now.DayOfWeek.ToString();
                s.MailWeeklyTime = "08:00";
            });

            await services.GetRequiredService<MailNotificationService>().CheckAndSendDailyWeeklyAsync(now);

            Assert.Contains("全站還沒結案的風險共 1 筆", Assert.Single(sender.Sent).Message.Body);
        }
        finally
        {
            foreach (var (key, value) in savedEnv) Environment.SetEnvironmentVariable(key, value);
            // 站台結束時會清掉全域 NLog 設定，等它清完再還原
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (NLog.LogManager.Configuration != null && DateTime.UtcNow < deadline) Thread.Sleep(20);
            NLog.LogManager.Configuration = savedNLog;
            CryptoHelper.ResetForTests();
            try { Directory.Delete(dataRoot, recursive: true); } catch (IOException) { /* SQLite 檔案可能仍被連線池占用 */ }
        }
    }
}
