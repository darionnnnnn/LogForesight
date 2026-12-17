using LogForesight.Core;
using LogForesight.Core.Models;
using LogForesight.Core.Persistence;
using LogForesight.Core.Persistence.Sql;
using LogForesight.Core.Service;
using LogForesight.Core.Time;
using Microsoft.Extensions.Hosting;
using NLog;

namespace LogForesight.Web.Services;

/// <summary>數值缺口補抓服務的狀態代碼（對外字串）。</summary>
public static class PrtgValueGapFillCodes
{
    public const string Starting = "starting";
    /// <summary>剛送出一個請求，運作中。</summary>
    public const string Working = "working";
    public const string NoGaps = "no-gaps";
    public const string PrtgDisabled = "prtg-disabled";
    public const string ConnectionNotConfigured = "connection-not-configured";
    public const string WhitelistEmpty = "whitelist-empty";
    public const string StructureSyncActive = "structure-sync-active";
    public const string BackfillActive = "backfill-active";
    public const string NightlyFetchPrtgPhase = "nightly-fetch-prtg-phase";
    public const string EnvironmentProbeActive = "environment-probe-active";
    public const string ResourceGuardBusy = "resource-guard-busy";
    public const string Backoff = "backoff";
    public const string AccessDenied = "access-denied";

    /// <summary>可恢復的暫停原因：連續超過 24 小時要寫 Warn（未啟用、白名單為空、沒有缺口不算）。</summary>
    public static bool IsRecoverablePause(string code) => code is
        AccessDenied or Backoff or ResourceGuardBusy or StructureSyncActive or BackfillActive
        or NightlyFetchPrtgPhase or EnvironmentProbeActive;

    /// <summary>狀態代碼對應的中文說明；不含感測器名稱或編號。</summary>
    public static string TextOf(string code) => code switch
    {
        Starting => "剛啟動，尚未檢查",
        Working => "補抓中",
        NoGaps => "沒有缺口",
        PrtgDisabled => "PRTG 擷取未啟用",
        ConnectionNotConfigured => "PRTG 連線設定不齊",
        WhitelistEmpty => "未設定要監看的感測器型別",
        StructureSyncActive => "結構同步執行中",
        BackfillActive => "歷史回填執行中",
        NightlyFetchPrtgPhase => "夜間取數正在 PRTG 階段",
        EnvironmentProbeActive => "環境探測執行中",
        ResourceGuardBusy => "PRTG 主機忙碌（資源守門）",
        Backoff => "PRTG 請求失敗，稍後自動再試",
        AccessDenied => "PRTG 拒絕存取",
        _ => code
    };
}

/// <summary>
/// 數值缺口補抓的狀態快照（B4a 的維護頁與診斷匯出直接讀）。
/// </summary>
/// <param name="Paused">true＝最近一次檢查沒有送請求且屬於暫停（未啟用、設定不齊、白名單為空、其他作業執行中、資源守門、退避、拒絕存取）；
/// 「沒有缺口」不算暫停（<c>Paused=false</c>、<c>Code=no-gaps</c>）</param>
/// <param name="Code">最近一次檢查的結果代碼（<see cref="PrtgValueGapFillCodes"/>）</param>
/// <param name="Text">中文狀態文字，不含感測器名稱或編號</param>
/// <param name="PausedSince">目前這段暫停的起始時刻（本地時間）；沒有暫停為 null。暫停原因在暫停期間改變不重設</param>
/// <param name="LastScanAt">最近一次掃描時刻（本地時間）；尚未掃描為 null</param>
/// <param name="PendingGaps">最近一次掃描的缺口總數（待補 N）；尚未掃描為 null，掃過且沒有缺口是 0</param>
/// <param name="StoppedSensors">最近一次掃描的停止回報感測器數</param>
/// <param name="IntervalMinutes">目前的檢查間隔分鐘數（含退避；正常 1，上限 60）</param>
public sealed record PrtgValueGapFillStatus(
    bool Paused, string Code, string Text, DateTime? PausedSince, DateTime? LastScanAt,
    int? PendingGaps, int StoppedSensors, int IntervalMinutes);

/// <summary>補抓服務的狀態物件（singleton；以不可變快照整份替換，讀寫皆執行緒安全）。</summary>
public sealed class PrtgValueGapFillState
{
    private volatile PrtgValueGapFillStatus _current = new(
        false, PrtgValueGapFillCodes.Starting, PrtgValueGapFillCodes.TextOf(PrtgValueGapFillCodes.Starting),
        null, null, null, 0, 1);

    public PrtgValueGapFillStatus Snapshot() => _current;

    internal void Replace(PrtgValueGapFillStatus status) => _current = status;
}

/// <summary>
/// 數值缺口補抓常駐服務（docs/PRTG-SPEC.md §3d）：
/// 每分鐘檢查一次，條件允許時最多送出 1 個 historicdata 請求；失敗時間隔加倍（上限 60 分鐘）。
/// 與快照服務各自常駐，共用的只有 PRTG 請求配額與互斥判定。
/// </summary>
public sealed class PrtgValueGapFillHostedService : BackgroundService
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    /// <summary>檢查間隔（無退避時）。</summary>
    internal static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);
    /// <summary>重新掃描整個範圍的節奏。</summary>
    internal static readonly TimeSpan RescanInterval = TimeSpan.FromHours(1);
    /// <summary>退避間隔上限（分鐘）。</summary>
    internal const int MaxBackoffMinutes = 60;
    /// <summary>可恢復的暫停連續超過這麼久，每隔同樣長度寫一筆 Warn。</summary>
    internal static readonly TimeSpan PauseWarnInterval = TimeSpan.FromHours(24);

    private readonly ISystemSettingsStore _settingsStore;
    private readonly StorageBackend _backend;
    private readonly ISentinelStore _sentinels;
    private readonly PrtgRequestExclusion _exclusion;
    private readonly TimeProvider _clock;

    /// <summary>狀態物件（B4a 讀取）。</summary>
    public PrtgValueGapFillState State { get; }

    /// <summary>測試鉤子：建立 PRTG 用戶端（預設走既有工廠，共用請求配額）。</summary>
    internal Func<SystemSettings, PrtgClient>? ClientFactory { get; set; }

    /// <summary>測試鉤子：建立資源守門（預設走守門的唯一入口 <see cref="PrtgResourceGuard.TryCreate"/>）；回 null＝不守門。</summary>
    internal Func<SystemSettings, PrtgResourceGuard?>? GuardFactory { get; set; }

    /// <summary>長時間暫停 Warn 的出口（預設寫 NLog Warn）；測試可替換以收集。</summary>
    internal Action<string> WarnSink { get; set; } = message => Log.Warn(message);

    /// <summary>每次重新掃描的清單上限。</summary>
    internal int PlanLimit { get; set; } = PrtgValueGap.DefaultPlanLimit;

    /// <summary>
    /// 待補清單：每次重新掃描整份替換，長度不超過 <see cref="PlanLimit"/>（掃描的 limit）。
    /// 只由單一迴圈（或測試逐次驅動的 TickAsync）存取。
    /// </summary>
    private readonly Queue<PrtgValueGapItem> _pending = new();

    private PrtgValueGapPlan? _lastPlan;
    private DateTime? _lastScanAt;
    /// <summary>最近一次清除範圍外補抓紀錄的日期（一天一次）</summary>
    private DateTime? _lastAttemptPurgeDate;

    private int _intervalMinutes = 1;
    private DateTime? _nextAllowedAt;
    private string _backoffCode = PrtgValueGapFillCodes.Backoff;

    private DateTime? _pausedSince;
    private DateTime? _recoverablePausedSince;
    private DateTime? _nextWarnAt;

    private PrtgResourceGuard? _guard;
    private string? _guardKey;
    private DateTime? _guardBuiltAt;

    public PrtgValueGapFillHostedService(
        ISystemSettingsStore settingsStore,
        StorageBackend backend,
        ISentinelStore sentinelStore,
        PrtgRequestExclusion exclusion,
        PrtgValueGapFillState state,
        TimeProvider clock)
    {
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _sentinels = sentinelStore ?? throw new ArgumentNullException(nameof(sentinelStore));
        _exclusion = exclusion ?? throw new ArgumentNullException(nameof(exclusion));
        State = state ?? throw new ArgumentNullException(nameof(state));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // 站台啟動後第一次檢查在一個檢查間隔之後，不在啟動當下
                await Task.Delay(CheckInterval, _clock, stoppingToken);
                await TickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break; // 站台停機：只有這個訊號能結束迴圈
            }
        }
        DisposeGuard();
    }

    public override void Dispose()
    {
        DisposeGuard();
        base.Dispose();
    }

    /// <summary>
    /// 單次檢查（測試以固定時鐘逐次驅動）：最多送出 1 個 historicdata 請求。
    /// 任何非取消的例外都只算這一次失敗（進退避、記 Error log），不往外拋。
    /// </summary>
    internal async Task TickAsync(CancellationToken ct)
    {
        var now = _clock.LocalNow();
        try
        {
            await CheckAsync(now, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[PRTG] 數值缺口補抓檢查發生未預期錯誤（只算這一次失敗，下次檢查照常進行）");
            Backoff(now, PrtgValueGapFillCodes.Backoff);
            Publish(now, PrtgValueGapFillCodes.Backoff);
        }
    }

    private async Task CheckAsync(DateTime now, CancellationToken ct)
    {
        var settings = _settingsStore.Get();

        // 未啟用或憑證不齊：讀完設定就結束，不查數值表與紀錄表
        if (!settings.PrtgEnabled)
        {
            ForgetScan();
            Publish(now, PrtgValueGapFillCodes.PrtgDisabled);
            return;
        }
        if (string.IsNullOrWhiteSpace(settings.PrtgUrl) || !PrtgClientFactory.HasUsableCredentials(settings))
        {
            ForgetScan();
            Publish(now, PrtgValueGapFillCodes.ConnectionNotConfigured);
            return;
        }
        var whitelist = settings.PrtgSensorTypeWhitelist;
        if (whitelist == null || whitelist.Count == 0)
        {
            ForgetScan();
            Publish(now, PrtgValueGapFillCodes.WhitelistEmpty);
            return;
        }

        if (_exclusion.Current() is { } kind)
        {
            Publish(now, kind switch
            {
                PrtgExclusionKind.StructureSync => PrtgValueGapFillCodes.StructureSyncActive,
                PrtgExclusionKind.Backfill => PrtgValueGapFillCodes.BackfillActive,
                PrtgExclusionKind.FetchPrtgPhase => PrtgValueGapFillCodes.NightlyFetchPrtgPhase,
                _ => PrtgValueGapFillCodes.EnvironmentProbeActive
            });
            return;
        }

        if (_nextAllowedAt is { } next && now < next)
        {
            Publish(now, _backoffCode);
            return;
        }

        var store = _backend.PrtgStore();
        EnsurePending(now, store, settings, whitelist);
        if (_pending.Count == 0)
        {
            Publish(now, PrtgValueGapFillCodes.NoGaps);
            return;
        }

        // 資源守門：忙碌就這一分鐘不送（不在這裡等）
        var guard = GetGuard(now, settings, store);
        if (guard != null && await guard.IsBusyAsync(ct))
        {
            Publish(now, PrtgValueGapFillCodes.ResourceGuardBusy);
            return;
        }

        var item = _pending.Dequeue();
        var result = await FillOneAsync(settings, store, item, ct);
        switch (result.Outcome)
        {
            case PrtgValueFillOutcome.Filled:
            case PrtgValueFillOutcome.StillShort:
            case PrtgValueFillOutcome.Rejected:
                _intervalMinutes = 1;
                _nextAllowedAt = null;
                Publish(now, PrtgValueGapFillCodes.Working);
                break;
            case PrtgValueFillOutcome.AccessDenied:
                Requeue(item);
                Backoff(now, PrtgValueGapFillCodes.AccessDenied);
                Publish(now, PrtgValueGapFillCodes.AccessDenied);
                break;
            default: // Retryable、Failed
                Requeue(item);
                Backoff(now, PrtgValueGapFillCodes.Backoff);
                Publish(now, PrtgValueGapFillCodes.Backoff);
                break;
        }
    }

    /// <summary>
    /// 請求失敗沒有寫紀錄的缺口放回清單最後面：它仍在清單內（不會誤報「沒有缺口」、不必等每小時重掃），
    /// 但不擋住其他缺口——某顆感測器每次都失敗時，放回最前面會讓其餘缺口永遠排不到。清單長度不變，仍有界。
    /// </summary>
    private void Requeue(PrtgValueGapItem item) => _pending.Enqueue(item);

    /// <summary>未運作（未啟用、連線設定不齊、白名單為空）時丟掉上次掃描的結果：狀態不顯示過時的待補數，恢復後第一次檢查重新掃描。</summary>
    private void ForgetScan()
    {
        _pending.Clear();
        _lastPlan = null;
        _lastScanAt = null;
    }

    /// <summary>
    /// 每小時重掃整個範圍；清單處理完（上次掃描有項目）就立刻重掃，讓待補數與「沒有缺口」反映現況。
    /// 處理過的缺口都已寫紀錄，重掃不會再挑到；重掃結果是空的才等下一個節奏。
    /// </summary>
    private void EnsurePending(DateTime now, EfPrtgStore store, SystemSettings settings, IReadOnlyCollection<string> whitelist)
    {
        var due = _lastScanAt is null || now - _lastScanAt.Value >= RescanInterval;
        if (!due && _pending.Count == 0 && _lastPlan is { Items.Count: > 0 }) due = true;
        if (!due) return;

        var rules = PrtgTrendWindow.EnabledPrtgRules();
        // 數值實際的保留期是兩個保留設定取小（與快照、歷史回填同一個算式）
        var retentionDays = Math.Min(settings.PrtgRetentionDays, settings.RetentionDays);
        PurgeAttemptsOutsideRange(now, store, rules, retentionDays);
        var plan = PrtgValueGapScanner.Scan(store, _backend.RecordStore(), whitelist, retentionDays,
            rules, _clock, PlanLimit);
        _lastPlan = plan;
        _lastScanAt = now;
        _pending.Clear();
        foreach (var item in plan.Items.Take(PlanLimit)) _pending.Enqueue(item);
    }

    /// <summary>
    /// 範圍外的補抓紀錄每天清一次（補抓紀錄的出口）：範圍與掃描同一個 <see cref="PrtgValueGapScanner.WindowDays"/>，
    /// 掃描涵蓋第 0～N 天，早於第 N 天的紀錄不會再被讀到。保留期清除與範圍清除另外連帶刪除（EfPrtgStore／PrtgScopePurgeStore）。
    /// </summary>
    private void PurgeAttemptsOutsideRange(DateTime now, EfPrtgStore store, IReadOnlyList<KnownIssueRule> rules, int retentionDays)
    {
        if (_lastAttemptPurgeDate == now.Date) return;
        var windowDays = PrtgValueGapScanner.WindowDays(rules, retentionDays);
        store.PurgeFillAttemptsBefore(now.Date.AddDays(-windowDays));
        _lastAttemptPurgeDate = now.Date;
    }

    private async Task<PrtgValueFillResult> FillOneAsync(SystemSettings settings, EfPrtgStore store, PrtgValueGapItem item, CancellationToken ct)
    {
        using var client = ClientFactory?.Invoke(settings) ?? PrtgClientFactory.Create(settings);
        var fetch = PrtgFetchService.Create(client, _backend, store, settings, SilentConsole.Instance, guard: null);
        var filler = new PrtgValueGapFiller(fetch, store, _clock);
        return await filler.FillAsync(item.SensorObjid, item.Day, ct);
    }

    /// <summary>失敗：檢查間隔加倍（1→2→4…上限 60 分鐘），下一次允許檢查的時刻往後推。</summary>
    private void Backoff(DateTime now, string code)
    {
        _intervalMinutes = Math.Min(MaxBackoffMinutes, _intervalMinutes * 2);
        _nextAllowedAt = now.AddMinutes(_intervalMinutes);
        _backoffCode = code;
    }

    private void Publish(DateTime now, string code)
    {
        var paused = code is not (PrtgValueGapFillCodes.Working or PrtgValueGapFillCodes.NoGaps);
        if (paused) _pausedSince ??= now; else _pausedSince = null;
        TrackLongPause(now, code);
        State.Replace(new PrtgValueGapFillStatus(
            paused, code, PrtgValueGapFillCodes.TextOf(code), _pausedSince, _lastScanAt,
            _lastPlan?.TotalGaps, _lastPlan?.StoppedSensors ?? 0, _intervalMinutes));
    }

    /// <summary>可恢復的暫停連續超過 24 小時，每 24 小時寫一筆 Warn。</summary>
    private void TrackLongPause(DateTime now, string code)
    {
        if (!PrtgValueGapFillCodes.IsRecoverablePause(code))
        {
            _recoverablePausedSince = null;
            _nextWarnAt = null;
            return;
        }
        _recoverablePausedSince ??= now;
        _nextWarnAt ??= _recoverablePausedSince.Value + PauseWarnInterval;
        if (now < _nextWarnAt.Value) return;
        var hours = (int)((now - _recoverablePausedSince.Value).TotalHours);
        WarnSink($"[PRTG] 數值缺口補抓已連續暫停約 {hours} 小時（{PrtgValueGapFillCodes.TextOf(code)}）；缺口在暫停期間不會被補回。");
        _nextWarnAt = _nextWarnAt.Value + PauseWarnInterval;
    }

    private PrtgResourceGuard? GetGuard(DateTime now, SystemSettings settings, EfPrtgStore store)
    {
        if (!settings.PrtgResourceGuardEnabled)
        {
            DisposeGuard();
            return null;
        }
        // 守門的受監看目標來自鏡像與設定：設定指紋改變或每小時重建一次（重建會重設連續超標計數，可接受）
        var key = string.Join('|', settings.PrtgUrl, settings.PrtgAuthMode, settings.PrtgResourceGuardCheckSeconds,
            settings.PrtgResourceGuardStrikes, settings.PrtgResourceGuardCpuPercent, settings.PrtgResourceGuardMemoryFreePercent,
            string.Join(",", settings.PrtgResourceGuardSensorObjids ?? []));
        if (_guardBuiltAt is { } builtAt && key == _guardKey && now - builtAt < RescanInterval) return _guard;
        DisposeGuard();
        _guard = GuardFactory != null
            ? GuardFactory(settings)
            : PrtgResourceGuard.TryCreate(settings, store, _sentinels, new BatchRunRecorder(null, "value-gap-fill", []),
                SilentConsole.Instance, null);
        _guardKey = key;
        _guardBuiltAt = now;
        return _guard;
    }

    private void DisposeGuard()
    {
        _guard?.Dispose();
        _guard = null;
        _guardKey = null;
        _guardBuiltAt = null;
    }

    private sealed class SilentConsole : IRunConsole
    {
        public static readonly SilentConsole Instance = new();
        public void WriteLine(string message = "") { }
    }
}
