using System.Diagnostics;
using System.Text.Json;
using LogForesight.Core.Persistence.Sql;
using Xunit;
using Xunit.Abstractions;

namespace LogForesight.Tests;

/// <summary>
/// 稽核頁預設檢視（近 7 天、排除登入成功與登出）的規模量測——預設不執行，設 <c>LF_SCALE_BENCH=1</c> 才跑。
/// </summary>
public class AuditScaleBenchmarks
{
    private readonly ITestOutputHelper _out;

    public AuditScaleBenchmarks(ITestOutputHelper output) => _out = output;

    [ScaleFact]
    public void 稽核預設檢視_10萬筆分布90天_一秒內()
    {
        const int total = 100_000;
        using var fixture = new EfSqliteFixture();
        var actions = new[] { AuditActions.Login, AuditActions.Logout, AuditActions.LoginFailed, AuditActions.HostUpdate };
        var start = DateTime.Today.AddDays(-89);
        using (var ctx = fixture.NewContext())
        {
            for (var i = 0; i < total; i++)
            {
                // 平均分布在 90 天（含今天）
                var at = start.AddDays((long)i * 90 / total).AddSeconds(i % 3600);
                var entry = new AuditEntry
                {
                    AuditId = i + 1,
                    OccurredAt = at,
                    Account = "DOMAIN\\scale",
                    Action = actions[i % actions.Length],
                    Summary = "壓測資料集產生的稽核紀錄。"
                };
                ctx.LogLines.Add(new LogLineRow { LogKey = "audit", Line = JsonSerializer.Serialize(entry), CreatedAt = at });
            }
            ctx.SaveChanges();
        }

        var store = new AuditLogStore(fixture.LogStore("audit"));
        var sw = Stopwatch.StartNew();
        var result = store.Query(new AuditQuery
        {
            From = DateTime.Today.AddDays(-6),
            To = InputParsing.EndOfDay(DateTime.Today),
            ExcludeActions = new List<string> { AuditActions.Login, AuditActions.Logout },
            PageSize = 50
        });
        sw.Stop();

        _out.WriteLine($"稽核預設檢視（{total} 筆／90 天）：{sw.ElapsedMilliseconds} ms，符合 {result.Total} 筆");
        Assert.InRange(result.Total, 3_000, 5_000);
        Assert.True(sw.ElapsedMilliseconds < 1000, $"預設檢視 {sw.ElapsedMilliseconds} ms，超過 1 秒");
    }
}
