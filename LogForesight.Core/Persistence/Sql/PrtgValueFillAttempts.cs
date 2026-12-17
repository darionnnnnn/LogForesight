namespace LogForesight.Core.Persistence.Sql;

/// <summary>補抓紀錄的詢問結果（<c>lf_prtg_value_fill_attempts.result</c> 的三種合法值，唯一定義處）。</summary>
public static class PrtgFillAttemptResults
{
    /// <summary>詢問後該 sensor 日可用小時數已達門檻。</summary>
    public const string Filled = "filled";

    /// <summary>詢問後仍不足門檻（PRTG 端本來就沒有更多資料）。</summary>
    public const string StillShort = "still_short";

    /// <summary>PRTG 拒絕或無法回應該次詢問（非資料不足）。</summary>
    public const string Rejected = "rejected";

    public static bool IsValid(string? result) => result is Filled or StillShort or Rejected;
}

/// <summary>某個 sensor 日最後一次補抓詢問的紀錄（本站台的作業狀態，不是量測資料）。</summary>
/// <param name="Day">資料日（本機時間 00:00）</param>
/// <param name="AskedAt">詢問時刻（本機時間）</param>
/// <param name="Result">見 <see cref="PrtgFillAttemptResults"/></param>
/// <param name="DaySettled">詢問時該日是否已全日結算</param>
public sealed record PrtgValueFillAttempt(
    long SensorObjid, DateTime Day, DateTime AskedAt, string Result, bool DaySettled, int UsableBefore, int UsableAfter);
