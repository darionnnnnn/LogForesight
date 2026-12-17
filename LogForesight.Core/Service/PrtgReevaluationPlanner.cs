using LogForesight.Core.Persistence;

namespace LogForesight.Core.Service;

/// <summary>
/// PRTG 缺日補評估規劃器（純函數）。
/// </summary>
public static class PrtgReevaluationPlanner
{
    public const int LookbackDays = 7;

    /// <summary>
    /// 最近 LookbackDays 天內需要補評估的 PRTG 資料日（由近到遠、不重複、不含 today-1、不早於保留期起點 today-retentionDays）。
    /// 規則：只看 JobType 不是 ai 的執行；對每個資料日 D，取 StartedAt 最晚、且 PrtgDays 含 D 的那一筆的 PrtgDayStat；
    /// 其 NeedsReevaluation 為 true → D 入選。
    /// D 沒有任何執行的 PrtgDays 含它、但存在 Trigger=="schedule" 且 Interrupted 的執行其 StartedAt.Date.AddDays(-1)==D → D 入選。
    /// D 沒有逐日統計、隔天也沒有任何排程取數趟（站台那一晚沒在跑），且不早於 <paramref name="firstMappedDate"/> → D 入選。
    /// </summary>
    /// <param name="firstMappedDate">PRTG 首次成功主機對應的日期；null＝從未成功對應，停跑日不補（全新站台不回頭評估啟用前的日子）。</param>
    public static IReadOnlyList<DateTime> Select(IReadOnlyList<BatchRun> recentRuns, DateTime today, int retentionDays,
        DateTime? firstMappedDate)
    {
        recentRuns ??= Array.Empty<BatchRun>();
        if (recentRuns.Count == 0 && firstMappedDate == null)
        {
            return Array.Empty<DateTime>();
        }

        var todayDate = today.Date;
        var minDate = todayDate.AddDays(-Math.Min(LookbackDays, retentionDays));
        var maxDate = todayDate.AddDays(-2);

        if (minDate > maxDate)
        {
            return Array.Empty<DateTime>();
        }

        var nonAiRuns = recentRuns.Where(r => r.JobType != BatchRun.JobTypeAi).ToList();

        var selected = new List<DateTime>();

        for (var date = maxDate; date >= minDate; date = date.AddDays(-1))
        {
            if (BatchRunQueries.LatestPrtgDayStat(nonAiRuns, date) is { } latest)
            {
                if (latest.Stat.NeedsReevaluation)
                {
                    selected.Add(date);
                }
            }
            else
            {
                // 排程趟被中斷，或因憑證沒設定／解不開而早退（沒有逐日統計）：那一晚該評估的日子沒有任何紀錄，
                // 憑證修好後要補回來；「PRTG 未啟用」的早退不算，那是刻意關掉
                var hasInterruptedSchedule = nonAiRuns.Any(r =>
                    r.IsScheduledFetch() &&
                    (r.Interrupted || SkippedForCredentials(r)) &&
                    r.StartedAt.Date.AddDays(-1) == date);

                // 站台那一晚沒在跑（停機、行程不在）：沒有任何排程趟，夾在首次成功對應之後的日子補評估
                var hadScheduledRun = nonAiRuns.Any(r => r.IsScheduledFetch() && r.StartedAt.Date.AddDays(-1) == date);

                if (hasInterruptedSchedule ||
                    (!hadScheduledRun && firstMappedDate is { } mapped && date >= mapped.Date))
                {
                    selected.Add(date);
                }
            }
        }

        return selected;
    }

    /// <summary>PRTG 因憑證沒設定或解不開而早退的趟（<see cref="BatchRun.PrtgOutcomeDisabled"/> 且原因不是未啟用）。</summary>
    internal static bool SkippedForCredentials(BatchRun run) =>
        run.PrtgOutcome == BatchRun.PrtgOutcomeDisabled &&
        run.PrtgOutcomeNote is BatchRun.PrtgNoteNotConfigured or BatchRun.PrtgNoteUndecryptable;

    /// <summary>
    /// 最近一趟已結束的取數執行（JobType 不是 ai、FinishedAt 非空，取 StartedAt 最晚者）中，第一個 Outcome 不是 success 的逐日統計；
    /// 沒有或全部 success 回 null。
    /// </summary>
    public static PrtgDayStat? LastRunIssue(IReadOnlyList<BatchRun> recentRuns)
    {
        if (recentRuns == null || recentRuns.Count == 0)
        {
            return null;
        }

        var lastFinishedRun = recentRuns
            .Where(r => r.JobType != BatchRun.JobTypeAi && r.FinishedAt.HasValue)
            .OrderByDescending(r => r.StartedAt)
            .ThenByDescending(r => r.RunId)
            .FirstOrDefault();

        if (lastFinishedRun?.PrtgDays == null || lastFinishedRun.PrtgDays.Count == 0)
        {
            return null;
        }

        return lastFinishedRun.PrtgDays.FirstOrDefault(s => s.Outcome != BatchRun.PrtgOutcomeSuccess);
    }
    /// <summary>
    /// 沿用同步時要補的裝置：這幾天最新統計留下的待補聯集（缺欄的舊紀錄當沒有）。
    /// 已完成的裝置不重查，只補這些。
    /// </summary>
    public static (IReadOnlyList<long> Sensors, IReadOnlyList<long> Messages) PendingDevices(
        IReadOnlyList<BatchRun>? recentRuns, IReadOnlyList<DateTime> days)
    {
        var sensors = new HashSet<long>();
        var messages = new HashSet<long>();
        if (recentRuns != null)
        {
            foreach (var day in days)
            {
                if (BatchRunQueries.LatestPrtgDayStat(recentRuns, day) is not { } latest) continue;
                sensors.UnionWith(latest.Stat.PendingSensorDevices ?? Array.Empty<long>());
                messages.UnionWith(latest.Stat.PendingMessageDevices ?? Array.Empty<long>());
            }
        }
        return (sensors.OrderBy(id => id).ToList(), messages.OrderBy(id => id).ToList());
    }

    /// <summary>最新一趟取數留下的待補裝置數（各天、感測器與狀態變更的聯集，與 <see cref="RunResume"/> 同一口徑）；舊紀錄缺欄位時回 null（未知，不顯示）。</summary>
    public static int? PendingDeviceCount(IReadOnlyList<BatchRun> runs)
    {
        var latest = runs.Where(r => r.JobType != BatchRun.JobTypeAi && r.PrtgDays is { Count: > 0 })
            .OrderByDescending(r => r.StartedAt).ThenByDescending(r => r.RunId).FirstOrDefault();
        if (latest == null || latest.PrtgDays!.All(d => d.PendingSensorDevices == null && d.PendingMessageDevices == null)) return null;
        return PendingDeviceUnion(latest.PrtgDays!).Count();
    }

    /// <summary>一趟逐日統計裡沒完成的裝置（缺欄的舊紀錄當沒有）：狀態卡台數與執行紀錄「仍待補」都讀這一份。</summary>
    public static IEnumerable<long> PendingDeviceUnion(IEnumerable<PrtgDayStat> days) =>
        days.SelectMany(d => (d.PendingSensorDevices ?? Array.Empty<long>()).Concat(d.PendingMessageDevices ?? Array.Empty<long>())).Distinct();

    /// <summary>
    /// 本趟能否沿用同日另一趟的來源同步（docs/PRTG-SPEC.md §3）：只有排程趟、Full 範圍，而且本趟每一天
    /// 最新的那筆統計都是今天開跑、來源同步完整。手動執行一律重做——按下去就是要重跑。
    /// 回傳來源同步實際發生的時刻（沿用趟會一路傳下去，不會變成沿用趟自己的時間）；不能沿用回 null。「最新」刻意不跳過失敗趟：同步失敗之後的下一個窗口要重試。
    /// </summary>
    public static DateTime? ReusableSyncFrom(string? trigger, RunScope scope, IReadOnlyList<BatchRun>? recentRuns,
        IReadOnlyList<DateTime> days, DateTime today)
    {
        if (trigger != BatchRunTriggers.Schedule || scope != RunScope.Full || recentRuns == null || days.Count == 0)
        {
            return null;
        }

        DateTime? reusedFrom = null;
        foreach (var day in days)
        {
            if (BatchRunQueries.LatestPrtgDayStat(recentRuns, day) is not { } latest ||
                !latest.Stat.SourceSynced ||
                latest.Run.StartedAt.Date != today.Date)
            {
                return null;
            }

            var syncedAt = latest.Stat.SourceSyncedAt ?? latest.Run.StartedAt;
            if (reusedFrom == null || syncedAt < reusedFrom) reusedFrom = syncedAt;
        }

        return reusedFrom;
    }
}
