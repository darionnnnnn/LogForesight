using LogForesight.Core.Persistence.Sql;

namespace LogForesight.Core.Service;

/// <summary>
/// 數值缺口的判定常數與純函式（不碰資料庫與時鐘；docs/FEEDBACK-82-PLAN.md 定案 2、5、13）。
/// 「缺口」＝某 sensor 某日已結算可用小時數＋尚未結算的小時數不足 <see cref="PrtgValueAssessment.MinDailyUsableHours"/>。
/// </summary>
public static class PrtgValueGap
{
    /// <summary>一個小時結束後要再等多久才算已結算（讓快照與 PRTG 自己的小時彙總落定；暫定）。</summary>
    public static readonly TimeSpan SettleGrace = TimeSpan.FromHours(1);

    /// <summary>一次規劃最多回傳的待補筆數（暫定）。</summary>
    public const int DefaultPlanLimit = 120;

    /// <summary>連續幾筆「補抓後仍 0」就視為停止回報（暫定）。</summary>
    public const int StopReportStreak = 3;

    /// <summary>
    /// 已結算界線：只有 <c>PeriodStart &lt; settledBefore</c> 的小時算已結算。
    /// 12:00 → 11:00（10:00～11:00 那小時剛好結束滿 1 小時）；11:59 → 10:00。
    /// </summary>
    public static DateTime SettledBefore(DateTime now)
    {
        var hourStart = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0, DateTimeKind.Unspecified);
        return hourStart - SettleGrace;
    }

    /// <summary>該日 24 小時中尚未結算（<c>PeriodStart &gt;= settledBefore</c>）的小時數；過去的日子為 0，未來的日子為 24。</summary>
    public static int UnsettledHours(DateTime day, DateTime settledBefore)
    {
        var start = day.Date;
        var count = 0;
        for (var hour = 0; hour < 24; hour++)
            if (start.AddHours(hour) >= settledBefore) count++;
        return count;
    }

    /// <summary>該日 24:00 是否已經不晚於 settledBefore（整天都已結算）。</summary>
    public static bool IsDaySettled(DateTime day, DateTime settledBefore) => day.Date.AddDays(1) <= settledBefore;

    /// <summary>缺口判定式：已結算可用小時數＋尚未結算的小時數＜門檻。</summary>
    public static bool IsGap(int settledUsableHours, DateTime day, DateTime settledBefore) =>
        settledUsableHours + UnsettledHours(day, settledBefore) < PrtgValueAssessment.MinDailyUsableHours;
}

/// <summary>待補清單的一筆：某 sensor 的某日。</summary>
public sealed record PrtgValueGapItem(long SensorObjid, DateTime Day);

/// <summary>規劃結果：待補清單（有上限）、缺口總數（只是數字）、停止回報的 sensor 數。</summary>
public sealed record PrtgValueGapPlan(IReadOnlyList<PrtgValueGapItem> Items, int TotalGaps, int StoppedSensors)
{
    public static PrtgValueGapPlan Empty { get; } = new(Array.Empty<PrtgValueGapItem>(), 0, 0);
}

/// <summary>缺口規劃（純函式）。</summary>
public static class PrtgValueGapPlanner
{
    /// <param name="now">現在（本地時間）；今天＝<c>now.Date</c></param>
    /// <param name="windowDays">回看天數：今天（第 0 天）往前到第 <paramref name="windowDays"/> 天（含）</param>
    /// <param name="targetsOfDay">某日的目標 sensor 集合</param>
    /// <param name="usableHours">各 sensor 日的已結算可用小時數；不在字典內＝0</param>
    /// <param name="attempts">各 sensor 日最後一次補抓紀錄</param>
    /// <param name="limit">清單上限</param>
    public static PrtgValueGapPlan Plan(
        DateTime now, int windowDays, Func<DateTime, IReadOnlyCollection<long>> targetsOfDay,
        IReadOnlyDictionary<(long SensorObjid, DateTime Day), int> usableHours,
        IReadOnlyDictionary<(long SensorObjid, DateTime Day), PrtgValueFillAttempt> attempts, int limit)
    {
        var settledBefore = PrtgValueGap.SettledBefore(now);
        var today = now.Date;
        var items = new List<PrtgValueGapItem>();
        var totalGaps = 0;
        var stopped = new HashSet<long>();
        var stoppable = StoppedReportingSensors(attempts);

        for (var offset = 0; offset <= windowDays; offset++)
        {
            var day = today.AddDays(-offset);
            foreach (var sensor in targetsOfDay(day).Distinct().OrderBy(id => id))
            {
                var usable = usableHours.GetValueOrDefault((sensor, day));
                if (!PrtgValueGap.IsGap(usable, day, settledBefore)) continue;
                if (!MayAskAgain(attempts.GetValueOrDefault((sensor, day)), day, settledBefore)) continue;
                if (usable == 0 && stoppable.Contains(sensor))
                {
                    stopped.Add(sensor);
                    continue;
                }

                totalGaps++;
                if (items.Count < limit) items.Add(new PrtgValueGapItem(sensor, day));
            }
        }

        return new PrtgValueGapPlan(items, totalGaps, stopped.Count);
    }

    /// <summary>
    /// 最多問兩次：沒有紀錄可問；紀錄是全日結算後問的（終局）不再問；
    /// 紀錄是當日未結算時問的，只有該日現在已全日結算（仍是缺口由呼叫端判定）才再問一次。
    /// </summary>
    private static bool MayAskAgain(PrtgValueFillAttempt? attempt, DateTime day, DateTime settledBefore) =>
        attempt == null || (!attempt.DaySettled && PrtgValueGap.IsDaySettled(day, settledBefore));

    /// <summary>最近（日期新到舊）連續 <see cref="PrtgValueGap.StopReportStreak"/> 筆紀錄都是「補抓後仍 0」的 sensor 集合。</summary>
    private static HashSet<long> StoppedReportingSensors(
        IReadOnlyDictionary<(long SensorObjid, DateTime Day), PrtgValueFillAttempt> attempts) =>
        attempts.Values.GroupBy(a => a.SensorObjid)
            .Where(g =>
            {
                var recent = g.OrderByDescending(a => a.Day).Take(PrtgValueGap.StopReportStreak).ToList();
                return recent.Count == PrtgValueGap.StopReportStreak
                    && recent.All(a => a.Result == PrtgFillAttemptResults.StillShort && a.UsableAfter == 0);
            })
            .Select(g => g.Key).ToHashSet();
}
