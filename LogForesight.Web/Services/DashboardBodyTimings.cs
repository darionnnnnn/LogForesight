using System.Diagnostics;
using LogForesight.Core.Persistence.Sql;

namespace LogForesight.Web.Services;

/// <summary>
/// 儀表板摘要主體（<c>DashboardService.BuildBody</c>）的分段耗時統計，Singleton、行程重啟歸零。
///
/// 只有「未命中快取、真的進入 BuildBody」才計；命中快取不進 BuildBody、同鍵並發經 SingleFlight 只算一次，
/// 所以量測放在 BuildBody 內部，次數就是未命中次數。段數固定（<see cref="StageNames"/>），集合在建構時就定型，
/// 之後只更新既有項目，不隨請求成長。
/// 每個統計物件各自一把鎖（臨界區只做幾個數字更新），並發的 BuildBody 同時寫也不會互相覆蓋。
/// 記錄成本只有 <see cref="Stopwatch.GetTimestamp"/> 與一次短鎖，不配置物件，可以常駐。
/// </summary>
public sealed class DashboardBodyTimings
{
    /// <summary>BuildBody 的固定段名（依程式實際結構切）</summary>
    public static readonly IReadOnlyList<string> StageNames = new[]
    {
        "hostRisk", "dayCounts", "categories", "hostRanking", "topIssues", "mutedCount",
        "silentHosts", "actionable", "groupRisk", "kpiTodo", "issueTodo"
    };

    private sealed class Stat
    {
        public readonly object Lock = new();
        public readonly string OperationName;
        public long Count;
        public long TotalTicks;
        public long MaxTicks;
        public long LastTicks;
        public int MaxVisibleHosts;
        public int MaxDays;

        public Stat(string operationName) => OperationName = operationName;

        public void Add(long ticks, int visibleHosts, int days)
        {
            lock (Lock)
            {
                Count++;
                TotalTicks += ticks;
                LastTicks = ticks;
                if (ticks >= MaxTicks)
                {
                    MaxTicks = ticks;
                    MaxVisibleHosts = visibleHosts;
                    MaxDays = days;
                }
            }
        }
    }

    // 建構時定型：鍵是固定段名，之後不增不減（登錄於 LongLivedCollectionGuardTests）
    private readonly Dictionary<string, Stat> _stages;
    private readonly Stat _overall = new("dashboard-body:overall");

    public DashboardBodyTimings()
    {
        _stages = StageNames.ToDictionary(n => n, n => new Stat("dashboard-body:" + n), StringComparer.Ordinal);
    }

    /// <summary>
    /// 記錄「自 <paramref name="sinceTimestamp"/> 起」這一段的耗時並回傳目前時間戳，呼叫端接著量下一段。
    /// 超過慢操作門檻時由 <paramref name="monitor"/> 照舊進慢操作清單。未知段名不記（段數固定）。
    /// </summary>
    public long Lap(string stage, long sinceTimestamp, SqlPerformanceMonitor? monitor = null)
    {
        var now = Stopwatch.GetTimestamp();
        if (_stages.TryGetValue(stage, out var stat))
        {
            var ticks = now - sinceTimestamp;
            stat.Add(ticks, 0, 0);
            monitor?.Record(stat.OperationName, (long)ToMs(ticks));
        }
        return Stopwatch.GetTimestamp();
    }

    /// <summary>記錄 BuildBody 全程（含當時可見主機數與查詢天數，只有數字）</summary>
    public void RecordOverall(long startTimestamp, int visibleHosts, int days, SqlPerformanceMonitor? monitor = null)
    {
        var ticks = Stopwatch.GetTimestamp() - startTimestamp;
        _overall.Add(ticks, visibleHosts, days);
        monitor?.Record(_overall.OperationName, (long)ToMs(ticks));
    }

    private static double ToMs(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    /// <summary>目前統計的複本；一次都沒有未命中時次數為 0、耗時欄為 null（不是 0 毫秒）</summary>
    public DashboardBodyTimingsSnapshot Snapshot()
    {
        var overall = Read(_overall, true);
        return new DashboardBodyTimingsSnapshot(
            overall.Count,
            overall,
            StageNames.Select(n => Read(_stages[n], false) with { Name = n }).ToList());
    }

    private static DashboardTimingStat Read(Stat s, bool withContext)
    {
        lock (s.Lock)
        {
            if (s.Count == 0) return new DashboardTimingStat(string.Empty, 0, null, null, null, null, null);
            return new DashboardTimingStat(
                string.Empty, s.Count, ToMs(s.TotalTicks) / s.Count, ToMs(s.MaxTicks), ToMs(s.LastTicks),
                withContext ? s.MaxVisibleHosts : null, withContext ? s.MaxDays : null);
        }
    }
}

/// <summary>單段（或整體）統計；毫秒。最大那次的主機數與天數只有整體有值；各段內部記 0，輸出時為 null（<see cref="Read"/>）。</summary>
public sealed record DashboardTimingStat(
    string Name, long Count, double? AvgMs, double? MaxMs, double? LastMs, int? MaxVisibleHosts, int? MaxDays);

/// <summary>整體與各段統計；<see cref="Misses"/> 即未命中快取（進入 BuildBody）的次數</summary>
public sealed record DashboardBodyTimingsSnapshot(
    long Misses, DashboardTimingStat Overall, IReadOnlyList<DashboardTimingStat> Stages);
