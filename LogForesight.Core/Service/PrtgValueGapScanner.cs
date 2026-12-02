using LogForesight.Core.Analysis;
using LogForesight.Core.Persistence;
using LogForesight.Core.Persistence.Sql;
using LogForesight.Core.Time;

namespace LogForesight.Core.Service;

/// <summary>
/// 缺口掃描（讀資料庫、不送任何 PRTG 請求）：解析日期範圍 → 逐日取目標 sensor（<see cref="PrtgValueFetchScope.AllMapped"/>）
/// → 以 sensor 分批讀已結算可用小時與補抓紀錄 → <see cref="PrtgValueGapPlanner"/>。
/// </summary>
public static class PrtgValueGapScanner
{
    /// <summary>
    /// 回看天數：各類趨勢規則窗長的最大者（沒有啟用的趨勢規則時用磁碟暫定值）與數值保留期取小。
    /// 保留期比趨勢窗短時若仍看趨勢窗，保留清除剛刪掉的日子會立刻被當成缺口補回來。
    /// </summary>
    public static int WindowDays(IReadOnlyList<KnownIssueRule> prtgRules, int retentionDays) =>
        Math.Max(0, Math.Min(PrtgTrendWindow.MaxWindowDays(prtgRules), retentionDays));

    /// <param name="whitelist">sensor 型別白名單；空白名單回空結果（不會對全部 sensor 補抓）</param>
    /// <param name="retentionDays">數值保留期（設定 <c>PrtgRetentionDays</c>）</param>
    /// <param name="prtgRules">已啟用的 PRTG 規則（<see cref="PrtgTrendWindow.EnabledPrtgRules"/>）</param>
    public static PrtgValueGapPlan Scan(
        EfPrtgStore store, IAnalysisRecordQuery records, IReadOnlyCollection<string>? whitelist, int retentionDays,
        IReadOnlyList<KnownIssueRule> prtgRules, TimeProvider clock, int limit = PrtgValueGap.DefaultPlanLimit)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(clock);
        if (whitelist == null || whitelist.Count == 0) return PrtgValueGapPlan.Empty;

        var now = clock.LocalNow();
        var today = now.Date;
        var windowDays = WindowDays(prtgRules, retentionDays);
        var targetsByDay = new Dictionary<DateTime, IReadOnlyCollection<long>>();
        var allSensors = new HashSet<long>();
        for (var offset = 0; offset <= windowDays; offset++)
        {
            var day = today.AddDays(-offset);
            var targets = PrtgFullBackfillPlanBuilder.ResolveDay(store, records, day, Array.Empty<long>(), whitelist,
                PrtgValueFetchScope.AllMapped, null);
            targetsByDay[day] = targets.SensorObjids;
            allSensors.UnionWith(targets.SensorObjids);
        }
        if (allSensors.Count == 0) return PrtgValueGapPlan.Empty;

        var from = today.AddDays(-windowDays);
        var to = today.AddDays(1);
        var usable = store.GetSettledUsableHours(allSensors, from, to, PrtgValueGap.SettledBefore(now));
        var attempts = store.GetFillAttempts(allSensors, from, to);
        return PrtgValueGapPlanner.Plan(now, windowDays,
            day => targetsByDay.TryGetValue(day.Date, out var set) ? set : Array.Empty<long>(),
            usable, attempts, limit);
    }
}
