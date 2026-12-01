using System.Diagnostics;
using LogForesight.Core.Persistence.Sql;
using LogForesight.Web.Services;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 儀表板摘要分段耗時：超過慢操作門檻的段與整體照舊進慢操作清單（docs/WEB-SPEC.md 診斷匯出 `dashboardBodyTimings`），
/// 未超過門檻的不進清單，兩個出口不互斥。
/// </summary>
public class DashboardBodyTimingsSlowOperationTests
{
    private static long LongAgo() => Stopwatch.GetTimestamp() - Stopwatch.Frequency * 5;   // 5 秒前

    [Fact]
    public void 超過門檻的段與整體進慢操作清單_名稱帶段名()
    {
        var monitor = new SqlPerformanceMonitor(thresholdMs: 1000);
        var timings = new DashboardBodyTimings();
        var stage = DashboardBodyTimings.StageNames[0];

        timings.Lap(stage, LongAgo(), monitor);
        timings.RecordOverall(LongAgo(), visibleHosts: 3, days: 7, monitor);

        var slow = monitor.Snapshot().TopSlowOperations.Select(o => o.Operation).ToList();
        Assert.Contains("dashboard-body:" + stage, slow);
        Assert.Contains("dashboard-body:overall", slow);
    }

    [Fact]
    public void 未超過門檻的段不進慢操作清單()
    {
        var monitor = new SqlPerformanceMonitor(thresholdMs: 60_000);
        var timings = new DashboardBodyTimings();
        var stage = DashboardBodyTimings.StageNames[0];

        timings.Lap(stage, LongAgo(), monitor);

        Assert.DoesNotContain(monitor.Snapshot().TopSlowOperations, o => o.Operation.StartsWith("dashboard-body:", StringComparison.Ordinal));
    }
}
