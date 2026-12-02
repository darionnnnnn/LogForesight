using LogForesight.Core;
using LogForesight.Core.Persistence;
using LogForesight.Core.Time;
using LogForesight.Web.Models.Dto;

namespace LogForesight.Web.Services;

/// <summary>
/// 數值缺口補抓的對外狀態組裝（維護頁「鏡像狀態」與診斷匯出共用，數字只算這一份）：
/// 補抓服務的狀態快照＋紀錄表近 24 小時的計數。時間走注入的 <see cref="TimeProvider"/>（與補抓服務寫入詢問時刻的是同一個時鐘）。
/// </summary>
public sealed class PrtgValueGapFillStatusProvider
{
    /// <summary>待補超過這個數就算量大：補抓每分鐘最多 1 個，一天最多 1,440 個（等於 1,440 不算量大）。</summary>
    public const int HeavyThreshold = 1440;

    /// <summary>「近 24 小時」的長度；詢問時刻在「現在 − 24 小時」（含）之後才計。</summary>
    public static readonly TimeSpan RecentWindow = TimeSpan.FromHours(24);

    private readonly PrtgValueGapFillState _state;
    private readonly StorageBackend _backend;
    private readonly TimeProvider _clock;

    public PrtgValueGapFillStatusProvider(PrtgValueGapFillState state, StorageBackend backend, TimeProvider clock)
    {
        _state = state;
        _backend = backend;
        _clock = clock;
    }

    public PrtgValueGapFillDto Get()
    {
        var now = _clock.LocalNow();
        var (filled, stillShort) = _backend.PrtgStore().CountFillAttemptsSince(now - RecentWindow);
        return Build(_state.Snapshot(), filled, stillShort);
    }

    /// <summary>純組裝：狀態快照＋計數 → 對外 DTO（量大判定與預估時數只在這裡）。</summary>
    internal static PrtgValueGapFillDto Build(PrtgValueGapFillStatus status, int filled, int stillShort)
    {
        var heavy = status.PendingGaps is > HeavyThreshold;
        return new PrtgValueGapFillDto
        {
            Paused = status.Paused,
            Code = status.Code,
            Text = status.Text,
            PausedSince = status.PausedSince,
            LastScanAt = status.LastScanAt,
            PendingGaps = status.PendingGaps,
            StoppedSensors = status.StoppedSensors,
            IntervalMinutes = status.IntervalMinutes,
            FilledLast24h = filled,
            StillShortLast24h = stillShort,
            IsHeavy = heavy,
            EstimatedHours = heavy ? (status.PendingGaps!.Value + 59) / 60 : null
        };
    }
}
