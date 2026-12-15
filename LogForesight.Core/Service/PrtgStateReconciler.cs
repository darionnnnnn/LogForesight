using LogForesight.Core.Models;
using LogForesight.Core.Persistence.Sql;

namespace LogForesight;

/// <summary>某顆 sensor 的最後一筆狀態列。</summary>
public sealed record PrtgLastState(long SensorObjid, DateTime ChangedAt, string Status, string? Quality);

/// <summary>某顆 sensor 的鏡像現況（對帳輸入）。</summary>
public sealed record PrtgMirrorSensorState(long Objid, long DeviceObjid, string? Status, bool Paused, DateTime SyncedAt);

/// <summary>對帳結果：要補寫的觀測列與三類計數。</summary>
public sealed record PrtgReconcileResult(IReadOnlyList<PrtgStateChangeRow> Rows, int Down, int Warning, int Cleared);

/// <summary>
/// 依 PRTG 現況對帳（純函式，docs/PRTG-SPEC.md §9）：時間軸可信的最後一筆與鏡像狀態類別不一致時，
/// 以鏡像同步時間補一筆觀測列，時間軸從此自我修正。全新站台、新進範圍、涵蓋中斷、列被保留期清掉、
/// PRTG 沒記下某次轉變，都由這一條涵蓋。可信判定與日初延續共用 <see cref="PrtgStateCoverage.IsTrusted"/>。
/// </summary>
public static class PrtgStateReconciler
{
    public const string ObservedMessage = "站台依 PRTG 當下狀態補上，不是 PRTG 的訊息紀錄";

    private enum Kind { Down, Warning, Other }

    private static Kind Classify(string? status, bool paused) =>
        paused ? Kind.Other
        : PrtgSensorStatuses.IsDown(status) ? Kind.Down
        : PrtgSensorStatuses.IsWarning(status) ? Kind.Warning
        : Kind.Other;

    /// <param name="sensors">要對帳的 sensor 鏡像（呼叫端只給本趟狀態變更取數成功的裝置）</param>
    /// <param name="lastStates">每顆 sensor 的最後一筆狀態列（未經可信篩選）</param>
    /// <param name="coverage">裝置涵蓋區間</param>
    /// <param name="mirrorFreshSince">鏡像同步時間不早於此才算本趟刷新過的現況</param>
    public static PrtgReconcileResult Reconcile(
        IEnumerable<PrtgMirrorSensorState> sensors,
        IReadOnlyDictionary<long, PrtgLastState> lastStates,
        IReadOnlyDictionary<long, PrtgCoverageSpan> coverage,
        DateTime mirrorFreshSince,
        DateTime createdAt)
    {
        var rows = new List<PrtgStateChangeRow>();
        int down = 0, warning = 0, cleared = 0;
        foreach (var s in sensors)
        {
            if (s.SyncedAt < mirrorFreshSince) continue;
            coverage.TryGetValue(s.DeviceObjid, out var span);
            // 觀測列本身也要落在可信區間內，否則寫了也不會被採用
            if (!PrtgStateCoverage.IsTrusted(span, s.SyncedAt, s.SyncedAt)) continue;

            lastStates.TryGetValue(s.Objid, out var last);
            if (last != null && last.ChangedAt >= s.SyncedAt) continue; // 訊息比鏡像新，不對帳
            if (last != null && !PrtgStateCoverage.IsTrusted(span, last.ChangedAt, s.SyncedAt)) last = null;

            var mirror = Classify(s.Status, s.Paused);
            var timeline = last == null ? (Kind?)null : Classify(last.Status, false);
            var write = mirror == Kind.Other
                ? timeline is Kind.Down or Kind.Warning
                : timeline != mirror;
            if (!write) continue;

            var status = s.Paused ? PrtgSensorStatuses.Paused
                : string.IsNullOrWhiteSpace(s.Status) ? PrtgSensorStatuses.Unknown : s.Status!;
            rows.Add(new PrtgStateChangeRow
            {
                SensorObjid = s.Objid,
                ChangedAt = s.SyncedAt,
                Status = status,
                PrevStatus = last?.Status,
                Message = ObservedMessage,
                Quality = PrtgDataQuality.Observed,
                CreatedAt = createdAt
            });
            switch (mirror)
            {
                case Kind.Down: down++; break;
                case Kind.Warning: warning++; break;
                default: cleared++; break;
            }
        }
        return new PrtgReconcileResult(rows, down, warning, cleared);
    }
}
