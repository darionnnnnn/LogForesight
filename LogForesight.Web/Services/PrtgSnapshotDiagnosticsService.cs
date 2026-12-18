namespace LogForesight.Web.Services;

// Healthy is retained for API/health compatibility, but this service never emits it:
// persisted aggregate write counts do not retain sensor identity.
// Stopped：待寫檔無法使用而停止採集（目標數可能未知，不得當成無目標）。
public enum PrtgSnapshotHourState { NoTargets, Healthy, OkCovered, Insufficient, Unknown, ReportedWriteCountMetTarget, Stopped }

public static class PrtgSnapshotSkipReasonCodes
{
    public const string PrtgDisabled = "prtg-disabled";
    public const string ConnectionNotConfigured = "connection-not-configured";
    public const string StructureSyncActive = "structure-sync-active";
    public const string BackfillActive = "backfill-active";
    public const string NightlyFetchPrtgPhase = "nightly-fetch-prtg-phase";
    public const string MaintenanceWindow = "maintenance-window";
    public const string MaintenanceConfirmed = "maintenance-confirmed";
}

/// <summary>
/// 快照單批查詢失敗的原因碼：由 <see cref="For"/> 從 <see cref="PrtgClientException.Kind"/> 與
/// <see cref="PrtgClientException.IsConnectPhase"/> 得出，不另立分類。一批記一次，寫進該小時診斷的原因碼計數。
/// </summary>
public static class PrtgSnapshotFailureReasons
{
    public const string ConnectTimeout = "prtg-connect-timeout";
    public const string ResponseTimeout = "prtg-response-timeout";
    public const string Transport = "prtg-transport";
    public const string HttpStatus = "prtg-http-status";
    public const string Credential = "prtg-credential";
    public const string Other = "prtg-other";

    /// <summary>建立連線逾時、以新 client 重試成功：不是失敗，只供診斷計數，不當成取樣不足的原因</summary>
    public const string ConnectRetriedOk = "prtg-connect-retried-ok";

    /// <summary>全部原因碼（含重試成功），依顯示順序。</summary>
    public static IReadOnlyList<string> All { get; } =
        [ConnectTimeout, ResponseTimeout, Transport, HttpStatus, Credential, Other, ConnectRetriedOk];

    /// <summary>一批查詢最終失敗的原因碼（建立連線逾時重試後仍失敗時，看的是重試那次的例外）。</summary>
    public static string For(Exception ex) => ex is not LogForesight.Core.PrtgClientException prtg ? Other : prtg.Kind switch
    {
        LogForesight.Core.PrtgFailureKind.Timeout => prtg.IsConnectPhase ? ConnectTimeout : ResponseTimeout,
        LogForesight.Core.PrtgFailureKind.Transport => Transport,
        LogForesight.Core.PrtgFailureKind.HttpStatus => HttpStatus,
        LogForesight.Core.PrtgFailureKind.Credential => Credential,
        _ => Other
    };
}

/// <summary>AvailableValues is the persisted snapshot write count; it may double-count retries and proves no per-sensor coverage.</summary>
public sealed record PrtgSnapshotHourDiagnostic(DateTime Hour, PrtgSnapshotHourState State,
    int Targets, int AvailableValues, int Attempts, int Successes, int Skips, int WriteFailures,
    IReadOnlyDictionary<string, int> Reasons)
{
    public IReadOnlyDictionary<string, int> ReasonCodes { get; init; } = new Dictionary<string, int>();
    public int SampledUsableValues { get; init; }
    public int SampledLowCoverageValues { get; init; }
    public int OkValues { get; init; }
    public int DatabaseUsableValues { get; init; }

    /// <summary>這個小時有診斷紀錄（行程在跑）；false＝沒有任何紀錄，計數全為 0</summary>
    public bool Recorded { get; init; } = true;

    /// <summary>
    /// 預期中的暫停（夜間取數的 PRTG 階段、結構同步、回填、維護時段）：不算故障也不算取樣不足。
    /// 健康頁與 <see cref="PrtgSnapshotAlert"/> 共用這一個判斷。
    /// </summary>
    public bool IsExpectedPause => Skips > 0 &&
        (ReasonCodes.ContainsKey(PrtgSnapshotSkipReasonCodes.NightlyFetchPrtgPhase)
            || ReasonCodes.ContainsKey(PrtgSnapshotSkipReasonCodes.StructureSyncActive)
            || ReasonCodes.ContainsKey(PrtgSnapshotSkipReasonCodes.BackfillActive)
            || ReasonCodes.ContainsKey(PrtgSnapshotSkipReasonCodes.MaintenanceWindow)
            || ReasonCodes.ContainsKey(PrtgSnapshotSkipReasonCodes.MaintenanceConfirmed));
}

/// <summary>唯讀彙整持久化執行計數及最近 24 個完整小時的索引範圍數值品質；不保留 sensor 級身分。</summary>
public sealed class PrtgSnapshotDiagnosticsService
{
    private readonly PrtgSnapshotDiagnosticsStore _statistics;
    private readonly Func<DateTime, DateTime, IReadOnlyList<LogForesight.Core.Persistence.Sql.PrtgSnapshotValueCoverage>> _readCoverage;

    internal PrtgSnapshotDiagnosticsService(PrtgSnapshotDiagnosticsStore statistics,
        Func<DateTime, DateTime, IReadOnlyList<LogForesight.Core.Persistence.Sql.PrtgSnapshotValueCoverage>>? readCoverage = null)
    { _statistics = statistics; _readCoverage = readCoverage ?? ((_, _) => Array.Empty<LogForesight.Core.Persistence.Sql.PrtgSnapshotValueCoverage>()); }

    /// <summary>快照第一筆診斷紀錄的小時（保留期內）；沒有任何紀錄為 null。取樣不足判定的起算下限。</summary>
    public DateTime? FirstRecordedHour()
    {
        var hours = _statistics.ReadHours();
        return hours.Count == 0 ? null : hours.Min(h => h.Hour);
    }

    public IReadOnlyList<PrtgSnapshotHourDiagnostic> ReadRecent(DateTime now, int completeHours = 24)
    {
        if (completeHours < 1) throw new ArgumentOutOfRangeException(nameof(completeHours));
        var end = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0);
        var start = end.AddHours(-completeHours);
        var stats = _statistics.ReadHours().Where(x => x.Hour >= start && x.Hour < end).ToDictionary(x => x.Hour);
        var coverage = _readCoverage(start, end).ToDictionary(x => x.Hour);
        var result = new List<PrtgSnapshotHourDiagnostic>(completeHours);
        for (var hour = start; hour < end; hour = hour.AddHours(1))
        {
            stats.TryGetValue(hour, out var s);
            var targetCount = s?.Targets ?? 0;
            // Aggregate the bounded 24-hour window through IX_lf_prtg_values_period.
            // This reports persisted quality/coverage counts; sensor identity is not retained.
            var available = s?.Sampled ?? 0;
            coverage.TryGetValue(hour, out var db);
            var usable = db?.Usable ?? 0;
            var reportedComplete = s is not null && targetCount > 0 && available >= targetCount && usable >= targetCount
                && s.Attempts > 0 && s.Successes > 0 && s.Skips == 0 && s.WriteFailures == 0;
            var journalStopped = s is { JournalStops: > 0 };
            var state = s == null ? PrtgSnapshotHourState.Unknown
                : journalStopped ? PrtgSnapshotHourState.Stopped
                : s.Reasons.ContainsKey("startup-partial-hour") ? PrtgSnapshotHourState.Unknown
                : targetCount == 0 ? PrtgSnapshotHourState.NoTargets
                : s.WriteFailures > 0 || s.Skips > 0 || db?.SampledLowCoverage > 0 || usable < targetCount ? PrtgSnapshotHourState.Insufficient
                : db?.Ok >= targetCount ? PrtgSnapshotHourState.OkCovered
                : reportedComplete ? PrtgSnapshotHourState.ReportedWriteCountMetTarget
                : PrtgSnapshotHourState.Unknown;
            // 停止且沒有任何已知目標數：回 -1（未知），不是 0。
            var reportedTargets = journalStopped && targetCount == 0 ? -1 : targetCount;
            result.Add(new PrtgSnapshotHourDiagnostic(hour, state, reportedTargets, available, s?.Attempts ?? 0,
                s?.Successes ?? 0, s?.Skips ?? 0, s?.WriteFailures ?? 0,
                s?.Reasons ?? new Dictionary<string, int>())
            {
                Recorded = s != null,
                ReasonCodes = s?.ReasonCodes ?? new Dictionary<string, int>(),
                SampledUsableValues = db?.SampledUsable ?? 0,
                SampledLowCoverageValues = db?.SampledLowCoverage ?? 0,
                OkValues = db?.Ok ?? 0,
                DatabaseUsableValues = usable
            });
        }
        return result;
    }
}
