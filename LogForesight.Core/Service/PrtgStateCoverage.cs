namespace LogForesight;

/// <summary>
/// 一台裝置「狀態變更已完整取回」的連續區間（本地時間，含兩端）。
/// <see cref="From"/> 是取數起點日的 00:00；<see cref="Through"/> 是取到的時刻（取到今天時為開始查詢的時刻，
/// 取到過去日時為該日隔天 00:00）。見 docs/PRTG-SPEC.md §3。
/// </summary>
public sealed class PrtgCoverageSpan
{
    public DateTime From { get; set; }
    public DateTime Through { get; set; }

    public PrtgCoverageSpan() { }

    public PrtgCoverageSpan(DateTime from, DateTime through)
    {
        From = from;
        Through = through;
    }
}

/// <summary>
/// 狀態時間軸涵蓋區間的判定（純函式）：取數起點接續、區間合併、列是否可信。
/// 對帳（<c>PrtgStateReconciler</c>）與日初延續（<c>PrtgStateChangeWindow</c>）共用 <see cref="IsTrusted"/>，
/// 「哪些列可以當成起始狀態」只有這一份定義。
/// </summary>
public static class PrtgStateCoverage
{
    /// <summary>
    /// 停跑後最多往回追幾天（暫定 30，對應 messages 查詢的 30 天級距）。超過就不追，區間中斷重設，
    /// 持續中的狀態由現況對帳補上；涵蓋紀錄超過這個天數沒更新也視同不存在而丟棄。
    /// </summary>
    public const int MaxCatchUpDays = 30;

    /// <summary>
    /// 本次查詢的起點日。只在取到今天時接續：起點＝呼叫端給的起點與「上次取到那天的前一天」取較早者；
    /// 上次取到的日子距今超過 <see cref="MaxCatchUpDays"/> 天就不追。取到過去日（回填）不接續。
    /// </summary>
    public static DateTime ResumeFrom(DateTime requestedFrom, DateTime toDate, PrtgCoverageSpan? existing, DateTime today)
    {
        var from = requestedFrom.Date;
        if (existing == null || toDate.Date < today.Date) return from;
        var lastDay = existing.Through.Date;
        if (lastDay < today.Date.AddDays(-MaxCatchUpDays)) return from;
        var resume = lastDay.AddDays(-1);
        return resume < from ? resume : from;
    }

    /// <summary>本次成功取得的區間（含兩端）。時刻存成不帶時區的本地牆鐘時間，與狀態列的時間同一種，換時區時不被位移。</summary>
    public static PrtgCoverageSpan Fetched(DateTime fromDate, DateTime toDate, DateTime queryStartedAt, DateTime today) =>
        new(DateTime.SpecifyKind(fromDate.Date, DateTimeKind.Unspecified),
            DateTime.SpecifyKind(toDate.Date >= today.Date ? queryStartedAt : toDate.Date.AddDays(1), DateTimeKind.Unspecified));

    /// <summary>
    /// 合併：重疊或相接 → 聯集；本次較晚且不相接 → 取到今天時以本次取代（<paramref name="reset"/> 為 true），
    /// 只取到過去日（回填）時既有不動——中間的洞由下一趟取到今天時自既有位置接續補上；
    /// 本次較早且不相接 → 既有不動。沒有既有紀錄 → 以本次建立。
    /// </summary>
    public static PrtgCoverageSpan Merge(PrtgCoverageSpan? existing, PrtgCoverageSpan fetched, out bool reset, bool reachesToday = true)
    {
        reset = false;
        if (existing == null) return new(fetched.From, fetched.Through);
        if (fetched.From > existing.Through)
        {
            if (!reachesToday) return new(existing.From, existing.Through);
            reset = true;
            return new(fetched.From, fetched.Through);
        }
        if (fetched.Through < existing.From) return new(existing.From, existing.Through);
        return new(
            fetched.From < existing.From ? fetched.From : existing.From,
            fetched.Through > existing.Through ? fetched.Through : existing.Through);
    }

    /// <summary>涵蓋紀錄是否已過期（最後取到的時刻早於 <see cref="MaxCatchUpDays"/> 天前），過期者等同沒有紀錄。</summary>
    public static bool IsStale(PrtgCoverageSpan span, DateTime now) =>
        span.Through < now.AddDays(-MaxCatchUpDays);

    /// <summary>
    /// 某筆狀態列能不能當成評估時的起始狀態：所屬裝置有涵蓋紀錄、列的時間不早於 <see cref="PrtgCoverageSpan.From"/>，
    /// 且涵蓋延伸到 <paramref name="evaluatedThrough"/>（評估日的結束時刻；評估日是今天時為評估時刻）。
    /// 涵蓋沒延伸到評估日代表中間可能漏了「已恢復」的訊息，不能延續。
    /// </summary>
    public static bool IsTrusted(PrtgCoverageSpan? span, DateTime changedAt, DateTime evaluatedThrough) =>
        span != null && changedAt >= span.From && span.Through >= evaluatedThrough;
}
