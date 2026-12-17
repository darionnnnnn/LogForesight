using LogForesight.Core.Persistence.Sql;
using LogForesight.Core.Time;
using NLog;

namespace LogForesight.Core.Service;

/// <summary>單次補抓請求的結果種類。</summary>
public enum PrtgSingleFetchKind
{
    /// <summary>請求成功（寫入 0 筆也算成功：PRTG 沒有該段資料）。</summary>
    Success,
    /// <summary>可重試失敗：逾時、連線失敗、429、5xx。</summary>
    Retryable,
    /// <summary>HTTP 401／403：憑證或權限問題，不是這顆感測器的問題。</summary>
    AccessDenied,
    /// <summary>永久拒絕：請求被明確拒絕（例如感測器已刪除的 404），重試結果也一樣。</summary>
    Permanent,
    /// <summary>其他失敗：回應無法解析、寫入例外等。</summary>
    Failed
}

public sealed record PrtgSingleFetchResult(PrtgSingleFetchKind Kind, int Written);

/// <summary>單次補抓的最終結果（含是否寫了紀錄）。</summary>
public enum PrtgValueFillOutcome
{
    /// <summary>補抓後不再是缺口（已寫 <c>filled</c> 紀錄）。</summary>
    Filled,
    /// <summary>補抓後仍是缺口（已寫 <c>still_short</c> 紀錄）。</summary>
    StillShort,
    /// <summary>永久拒絕（已寫 <c>rejected</c> 紀錄）。</summary>
    Rejected,
    /// <summary>可重試失敗，沒有寫紀錄。</summary>
    Retryable,
    /// <summary>PRTG 拒絕存取（401／403），沒有寫紀錄。</summary>
    AccessDenied,
    /// <summary>其他失敗（含本機寫入例外），沒有寫紀錄。</summary>
    Failed
}

public sealed record PrtgValueFillResult(PrtgValueFillOutcome Outcome, int Written, int UsableBefore, int UsableAfter);

/// <summary>單次補抓的流程：讀補抓前可用小時 → 單次取數 → 重算 → 寫紀錄（docs/PRTG-SPEC.md §3d）。</summary>
public sealed class PrtgValueGapFiller
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    private readonly PrtgFetchService _fetch;
    private readonly EfPrtgStore _store;
    private readonly TimeProvider _clock;

    public PrtgValueGapFiller(PrtgFetchService fetch, EfPrtgStore store, TimeProvider clock)
    {
        _fetch = fetch;
        _store = store;
        _clock = clock;
    }

    /// <summary>
    /// 補一個 sensor 日：取數前讀已結算可用小時（before）→ 單次取數 → 成功時再讀一次（after）並以缺口判定式重算 →
    /// 寫紀錄。永久拒絕記 <c>rejected</c>；可重試失敗、拒絕存取與其他失敗不寫紀錄（之後仍會再挑）。
    /// 取消照常往外擲；其餘例外（含寫入衝突）都只算這一次失敗，不往外拋。
    /// </summary>
    public async Task<PrtgValueFillResult> FillAsync(long sensorObjid, DateTime day, CancellationToken ct)
    {
        var date = day.Date;
        var before = 0;
        try
        {
            var now = _clock.LocalNow();
            var settledBefore = PrtgValueGap.SettledBefore(now);
            var daySettled = PrtgValueGap.IsDaySettled(date, settledBefore);
            before = ReadUsable(sensorObjid, date, settledBefore);

            var fetched = await _fetch.FetchSensorDayOnceAsync(sensorObjid, date, settledBefore, ct);
            switch (fetched.Kind)
            {
                case PrtgSingleFetchKind.Success:
                    var after = ReadUsable(sensorObjid, date, settledBefore);
                    var stillShort = PrtgValueGap.IsGap(after, date, settledBefore);
                    if (after < before)
                        Log.Warn("[PRTG] 缺口補抓後可用小時變少（sensor {Sensor}，{Day:yyyy-MM-dd}）：{Before} → {After}",
                            sensorObjid, date, before, after);
                    Save(sensorObjid, date, now, stillShort ? PrtgFillAttemptResults.StillShort : PrtgFillAttemptResults.Filled,
                        daySettled, before, after);
                    return new PrtgValueFillResult(
                        stillShort ? PrtgValueFillOutcome.StillShort : PrtgValueFillOutcome.Filled, fetched.Written, before, after);
                case PrtgSingleFetchKind.Permanent:
                    Save(sensorObjid, date, now, PrtgFillAttemptResults.Rejected, daySettled, before, before);
                    return new PrtgValueFillResult(PrtgValueFillOutcome.Rejected, 0, before, before);
                case PrtgSingleFetchKind.Retryable:
                    return new PrtgValueFillResult(PrtgValueFillOutcome.Retryable, 0, before, before);
                case PrtgSingleFetchKind.AccessDenied:
                    return new PrtgValueFillResult(PrtgValueFillOutcome.AccessDenied, 0, before, before);
                default:
                    return new PrtgValueFillResult(PrtgValueFillOutcome.Failed, 0, before, before);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 寫入衝突、資料庫暫時無法使用等任何例外都只算這一次失敗
            Log.Warn(ex, "[PRTG] 缺口補抓單次失敗（sensor {Sensor}，{Day:yyyy-MM-dd}）", sensorObjid, date);
            return new PrtgValueFillResult(PrtgValueFillOutcome.Failed, 0, before, before);
        }
    }

    private int ReadUsable(long sensorObjid, DateTime day, DateTime settledBefore) =>
        _store.GetSettledUsableHours([sensorObjid], day, day.AddDays(1), settledBefore).GetValueOrDefault((sensorObjid, day));

    private void Save(long sensorObjid, DateTime day, DateTime askedAt, string result, bool daySettled, int before, int after) =>
        _store.SaveFillAttempt(new PrtgValueFillAttempt(sensorObjid, day, askedAt, result, daySettled, before, after));
}
