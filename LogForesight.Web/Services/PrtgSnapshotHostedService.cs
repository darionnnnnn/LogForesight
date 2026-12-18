using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Security.Cryptography;
using System.Text;
using LogForesight.Core;
using LogForesight.Core.Models;
using LogForesight.Core.Persistence;
using LogForesight.Core.Persistence.Sql;
using LogForesight.Core.Service;
using LogForesight.Web.Models;
using Microsoft.Extensions.Hosting;
using NLog;
using LogLevel = NLog.LogLevel;

namespace LogForesight.Web.Services;

/// <summary>
/// PRTG 數值快照服務的狀態（供鏡像狀態端點與測試查詢）。
/// </summary>
/// <param name="LastSuccessAt">上次成功快照時間</param>
/// <param name="LastSensorCount">上次成功快照處理的感測器數量</param>
/// <param name="IntervalMinutes">目前生效間隔（含退避後）</param>
/// <param name="ConsecutiveFailures">連續失敗次數</param>
/// <param name="PendingSamples">累積器中的樣本及已結算但待資料庫重試的列數</param>
/// <param name="LastSkipReason">快照跳過原因（若因前置條件未滿足暫停）</param>
/// <param name="JournalStopCode">待寫檔停止原因碼（<see cref="PrtgSnapshotJournalStopCodes"/>）；null＝待寫檔正常</param>
/// <param name="TargetCount">目前快照目標數；尚未算出時為 null</param>
/// <param name="StartedAt">可以開始採集的時間（站台啟動，或 PRTG 停用／連線設定不齊後重新具備條件）；「超過 N 小時沒有成功取樣」從它與最近成功時間取晚者起算</param>
public sealed record PrtgSnapshotStatus(
    DateTime? LastSuccessAt,
    int LastSensorCount,
    int IntervalMinutes,
    int ConsecutiveFailures,
    int PendingSamples,
    string? LastSkipReason,
    string? JournalStopCode = null,
    int? TargetCount = null,
    DateTime StartedAt = default);

/// <summary>待寫檔停止原因碼（對外字串）。</summary>
public static class PrtgSnapshotJournalStopCodes
{
    /// <summary>待寫檔記載的資料庫識別與目前資料庫不同；可封存。</summary>
    public const string DatabaseMismatch = "database-mismatch";
    /// <summary>PRTG 來源位址或世代變更後舊樣本待處理；可封存。</summary>
    public const string SourceChanged = "source-changed";
    /// <summary>其他原因（checksum、容量、權限、IO…）；不可由畫面封存。</summary>
    public const string Unavailable = "unavailable";

    public static bool IsArchivable(string? code) => code is DatabaseMismatch or SourceChanged;
}

/// <summary>待寫檔停止時的封存預覽（鏡像狀態的按鈕與確認對話用）。</summary>
public sealed record PrtgSnapshotJournalPreview(
    bool Stopped, string? StopCode, string? Message, bool CanArchive, string? CannotArchiveReason,
    int Rows, int RowsInReplayWindow, DateTime? Earliest, DateTime? Latest, string? ArchiveLocation);

/// <summary>手動封存結果。</summary>
public sealed record PrtgSnapshotArchiveResult(string Location, int Rows, DateTime? Earliest, DateTime? Latest, string StopCode);

/// <summary>
/// PRTG 數值快照背景服務（docs/PRTG-SPEC.md §3b）：定期發送一次 table.json 取得即時快照數值，
/// 由內部累積器依小時平均後寫入 lf_prtg_values。
/// </summary>
public class PrtgSnapshotHostedService : BackgroundService
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();
    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan TimelineSliceDeadline = TimeSpan.FromMinutes(5);
    private readonly TimeSpan _pollInterval;
    private readonly SemaphoreSlim _wakeSignal = new(0, 1);
    private volatile bool _scopeRefreshRequested;
    private int _recentStateQueueHttpDeferred;

    private static readonly Regex IntervalRegex = new(@"^(\d+(?:\.\d+)?)\s*([a-zA-Z]+)$", RegexOptions.Compiled);

    private readonly ISystemSettingsStore _settingsStore;
    private readonly StorageBackend _backend;
    private readonly SchedulerRunState _schedulerRunState;
    private readonly PrtgStructureSyncService _structureSync;
    private readonly PrtgBackfillService _backfill;
    private readonly IHostApplicationLifetime _lifetime;
    /// <summary>與數值缺口補抓服務共用的互斥判定（結構同步、手動回填、取數 PRTG 階段、環境探測）。</summary>
    private readonly PrtgRequestExclusion _exclusion;

    private readonly PrtgSnapshotAccumulator _accumulator = new();

    /// <summary>每次 Drain 都有獨立穩定 ID；提交結果不明時原批重試，不能把新列混入同一 ID。</summary>
    private readonly PrtgSnapshotJournal _journal;
    private bool _journalLoaded;
    private string? _journalEndpoint;
    private string? _journalError;
    private volatile string? _journalStopCode;
    private sealed class JournalWriteException : IOException { }
    private readonly List<PrtgSnapshotJournal.Batch> _pendingWrite = new();
    private int _pendingRows;

    /// <summary>最近一次從設定算出的每小時期望樣本數（見 ExpectedSamplesPerHour）。</summary>
    private int _expectedSamplesPerHour;

    private DateTime? _lastSuccessAt;

    /// <summary>
    /// 上次實際對 PRTG 發出快照請求的時間（成功或失敗都算）。退避的間隔從這裡量，
    /// 不是從上次成功——PRTG 回不來時上次成功會永遠停在過去，間隔條件恆成立，
    /// 服務就會每一輪都打一次全量快照，退避形同虛設。
    /// </summary>
    private DateTime? _lastAttemptAt;
    private int _lastSensorCount;
    private int _effectiveIntervalMinutes;
    private int _consecutiveFailures;
    private string? _lastSkipReason;

    /// <summary>目前這段暫停的開始時間（null＝沒有暫停）。</summary>
    private DateTime? _skipSince;

    /// <summary>暫停超過這個長度，恢復時才寫執行輸出。</summary>
    private static readonly TimeSpan PauseReportThreshold = TimeSpan.FromMinutes(15);

    /// <summary>鏡像補抓與近期狀態查詢每輪必須讓出採樣；測試可縮短期限。</summary>
    internal TimeSpan ScopeWorkBudget { get; set; } = TimeSpan.FromSeconds(30);

    private DateTime? _targetRefreshHour;

    /// <summary>上次看到的結構同步完成次數；變了就重算快照目標。</summary>
    private int _seenStructureSyncCompletions;
    /// <summary>
    /// 目標快取被重設的世代：每個重設點 +1。<see cref="RefreshTargets"/> 開始時記下世代，結束時若世代已變
    /// （請求執行緒在重算期間呼叫了 <see cref="RequestScopeRefresh"/>）就不標本小時已算過，下一個 tick 再算一次；
    /// 否則重算中途的重設會被收尾的 <c>_targetRefreshHour = currentHour</c> 蓋掉，帶著舊目標撐到下一個整點。
    /// </summary>
    private int _targetResetGeneration;

    /// <summary>
    /// 上次刷新目標時的整體指紋（型別白名單、守門設定、主機與 Sentinel 清單版本）。
    /// 同小時內指紋沒變就不重算，避免每個 tick 整表重載。
    /// </summary>
    private string? _targetFingerprint;

    /// <summary>守門監看的 sensor objid；與 <see cref="_targetState"/> 同一個週期刷新，守門停用時為空。</summary>
    private IReadOnlyList<long>? _guardSensorObjids;

    /// <summary>測試鉤子：<see cref="RefreshTargets"/> 實際執行的次數。</summary>
    internal int TargetRefreshCount { get; private set; }
    /// <summary>
    /// 目標集合與感測器類型表是同一次讀取的結果，合成一個不可變物件整份替換／清除：
    /// 分開存會讓重設點在「解析目標」與「換算流量」之間清掉類型表，流量型感測器就以原始值入庫。
    /// </summary>
    private sealed record TargetState(HashSet<long> Targets, IReadOnlyDictionary<long, string> SensorTypes);

    private TargetState? _targetState;


    /// <summary>每輪範圍補抓最多處理的裝置數（由 objid 小到大），其餘留給下一輪。</summary>
    internal const int MaxBackfillDevicesPerTick = 50;

    private static readonly IRunConsole SilentConsole = new SilentRunConsole();

    private readonly IHostStore _hosts;
    /// <summary>全服務共用一個讀取器：內部快取以資料庫版本為鍵、內容是純鏡像結構，與使用者無關，跨週期共用安全；
    /// 每個週期不再重算主機指紋（版本變了才重算）。讀取器內部以鎖保護，多執行緒呼叫安全。</summary>
    private readonly PrtgScopeRevisionReader _scopeRevisionReader;
    private readonly ISentinelStore _sentinels;
    private readonly PrtgProbeRunState _probeState;
    internal Action? BeforeOperationScopeCapture { get; set; }
    private readonly PrtgSnapshotDiagnosticsStore _diagnosticsStore;
    public PrtgSnapshotDiagnosticsService Diagnostics { get; }

    /// <summary>服務持有的單一實例：DNS 快取跨輪有效，取數範圍計算不必每輪重新解析。</summary>
    private readonly PrtgAddressResolver _addressResolver = new();

    /// <summary>
    /// 補抓過、PRTG 端確實一顆感測器都沒有的裝置（只在記憶體）：不再每輪重打。
    /// 結構同步寫過鏡像後清空，讓那時已長出感測器的裝置有機會再補。
    /// </summary>
    private readonly HashSet<long> _confirmedEmptyDevices = new();

    /// <summary>
    /// 守門覆寫清單中、向 PRTG 查所在裝置時回傳裡找不到的感測器 objid（只在記憶體）：不再每輪重查。
    /// 清空時機與 <see cref="_confirmedEmptyDevices"/> 相同（結構同步寫過鏡像後）。
    /// </summary>
    private readonly HashSet<long> _overrideObjidsNotFound = new();

    /// <summary>上次看到的感測器鏡像 synced_at 最大值（已吸收補抓自身寫入的部分）。</summary>
    private DateTime? _seenStructureSyncedAt;

    internal Func<PrtgClient>? ClientFactory { get; set; }

    /// <summary>重用中的 PRTG client：設定指紋不同才換新的、換掉的舊 client 立即釋放（見 <see cref="GetClient"/>）。
    /// 只由 ExecuteAsync 的單一迴圈使用，換 client 時沒有進行中的請求，所以不需要寬限期。</summary>
    private readonly SettingsBoundClient<PrtgClientSnapshot, PrtgClient> _clientBinding;
    private Action? _operationCheckpoint;

    /// <summary>目前重用中的 client（診斷與測試讀取；不觸發重建）。</summary>
    internal PrtgClient? CurrentClient => _clientBinding.Current;
    internal IRunConsole? Console { get; set; }
    internal Func<DateTime> Now { get; set; } = () => DateTime.Now;
    internal PrtgSnapshotAccumulator Accumulator => _accumulator;

    /// <summary>可以開始採集的時間：服務啟動時設定，PRTG 停用或連線設定不齊期間每輪往後推，重新啟用後的逾時警示才不會從停用前起算（測試可覆寫）。</summary>
    internal DateTime StartedAt { get; set; } = DateTime.Now;

    /// <summary>系統自動行為的稽核出口（action、summary、detail）；DI 於組裝時接上，測試可替換。</summary>
    internal Action<string, string, object?>? SystemAudit { get; set; }

    public PrtgSnapshotHostedService(
        ISystemSettingsStore systemSettingsStore,
        StorageBackend storageBackend,
        SchedulerRunState schedulerRunState,
        PrtgStructureSyncService structureSyncService,
        PrtgBackfillService backfillService,
        IHostStore hostStore,
        ISentinelStore sentinelStore,
        PrtgProbeRunState probeState,
        IHostApplicationLifetime lifetime)
        : this(systemSettingsStore, storageBackend, schedulerRunState, structureSyncService, backfillService,
               hostStore, sentinelStore, probeState, lifetime, DefaultPollInterval)
    {
    }

    public PrtgSnapshotHostedService(
        ISystemSettingsStore systemSettingsStore,
        StorageBackend storageBackend,
        SchedulerRunState schedulerRunState,
        PrtgStructureSyncService structureSyncService,
        PrtgBackfillService backfillService,
        IHostStore hostStore,
        ISentinelStore sentinelStore,
        PrtgProbeRunState probeState,
        IHostApplicationLifetime lifetime,
        TimeSpan pollInterval)
    {
        _clientBinding = new SettingsBoundClient<PrtgClientSnapshot, PrtgClient>(
            snapshot => CreateClient(snapshot.Settings), disposeGrace: TimeSpan.Zero);
        _pollInterval = pollInterval;
        _hosts = hostStore ?? throw new ArgumentNullException(nameof(hostStore));
        _probeState = probeState ?? throw new ArgumentNullException(nameof(probeState));
        _sentinels = sentinelStore ?? throw new ArgumentNullException(nameof(sentinelStore));
        _settingsStore = systemSettingsStore ?? throw new ArgumentNullException(nameof(systemSettingsStore));
        _backend = storageBackend ?? throw new ArgumentNullException(nameof(storageBackend));
        _journal = new PrtgSnapshotJournal(_backend);
        _scopeRevisionReader = new PrtgScopeRevisionReader(_backend, _hosts);
        _schedulerRunState = schedulerRunState ?? throw new ArgumentNullException(nameof(schedulerRunState));
        _structureSync = structureSyncService ?? throw new ArgumentNullException(nameof(structureSyncService));
        _backfill = backfillService ?? throw new ArgumentNullException(nameof(backfillService));
        _lifetime = lifetime ?? throw new ArgumentNullException(nameof(lifetime));
        _exclusion = new PrtgRequestExclusion(_schedulerRunState, _structureSync, _backfill, _probeState);
        _diagnosticsStore = new PrtgSnapshotDiagnosticsStore(_backend.Blob("prtg_snapshot_diagnostics_v1"), () =>
        {
            var current = _settingsStore.Get();
            return Math.Min(current.PrtgRetentionDays, current.RetentionDays);
        });
        Diagnostics = new PrtgSnapshotDiagnosticsService(_diagnosticsStore,
            (from, to) => _backend.PrtgStore().GetSnapshotValueCoverage(from, to));
        RecordDiagnostic(Now(), "startup", "startup-partial-hour");

        var settings = _settingsStore.Get();
        _effectiveIntervalMinutes = PrtgFetchStrategy.Profile(settings.PrtgFetchStrategy).SnapshotIntervalMinutes;
        _expectedSamplesPerHour = ExpectedSamplesPerHour(settings);
        if (_effectiveIntervalMinutes <= 0)
        {
            _effectiveIntervalMinutes = PrtgFetchStrategy.ConservativeIntervalMinutes;
        }

        _lifetime.ApplicationStopping.Register(OnStopping);
    }

    /// <summary>
    /// 要求在輪詢等待中喚醒並執行範圍補抓（新主機對應或改 IP 後呼叫）。
    /// </summary>
    public virtual void RequestScopeRefresh()
    {
        _scopeRefreshRequested = true;
        InvalidateTargets();
        try
        {
            _wakeSignal.Release();
        }
        catch (SemaphoreFullException)
        {
            // 已有等待中的信號
        }
    }

    /// <summary>
    /// 每小時期望樣本數以策略設定的間隔算，不用退避後的生效間隔：
    /// 退避期間實際取到的樣本本來就少，coverage 要如實變低；改用拉長後的間隔算會把 1 個樣本算成滿涵蓋，
    /// 讓取樣不足的列通過可用門檻進入基線。
    /// </summary>
    private static int ExpectedSamplesPerHour(SystemSettings settings) => ExpectedRoundsPerHour(settings.PrtgFetchStrategy);

    /// <summary>策略設定的每小時期望快照輪數（取樣涵蓋率與 <see cref="PrtgSnapshotAlert"/> 的取樣不足共用）。</summary>
    internal static int ExpectedRoundsPerHour(string? fetchStrategy) =>
        Math.Max(1, 60 / Math.Max(1, PrtgFetchStrategy.Profile(fetchStrategy).SnapshotIntervalMinutes));

    public PrtgSnapshotStatus GetStatus()
    {
        int pendingRows;
        lock (_pendingWrite) pendingRows = _pendingRows;
        return new(
            LastSuccessAt: _lastSuccessAt,
            LastSensorCount: _lastSensorCount,
            IntervalMinutes: _effectiveIntervalMinutes,
            ConsecutiveFailures: _consecutiveFailures,
            PendingSamples: _accumulator.SampleCount + pendingRows,
            LastSkipReason: _lastSkipReason,
            JournalStopCode: _journalStopCode,
            TargetCount: _targetState?.Targets.Count,
            StartedAt: StartedAt);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            var initialWait = _pollInterval < TimeSpan.FromSeconds(10) ? _pollInterval : TimeSpan.FromSeconds(10);
            await _wakeSignal.WaitAsync(initialWait, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
        // A refresh requested before the hosted loop starts may include a new device
        // that the first snapshot cannot see yet. Give that one already-pending request
        // a bounded turn before the first sample; later requests remain sampling-first.
        if (_scopeRefreshRequested)
        {
            try
            {
                _scopeRefreshRequested = false;
                await ScopeRefreshTickAsync(stoppingToken, prepareBeforeFirstSample: true);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // 站台停機：不是錯誤，後面的迴圈會直接結束
            }
            catch (Exception ex)
            {
                Log.Error(ex, "PRTG 啟動時範圍補抓發生未預期錯誤；不影響後續快照輪詢");
            }
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // 採樣優先；未完成的範圍更新不能一直占用整個服務迴圈。
                await TickAsync(stoppingToken);
                if (_scopeRefreshRequested)
                {
                    _scopeRefreshRequested = false;
                    await ScopeRefreshTickAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break; // 站台停機：不是錯誤
            }
            catch (Exception ex)
            {
                Log.Error(ex, "PRTG 數值快照輪詢發生未預期錯誤（不影響下次輪詢）");
                // 輸出區也留一行（例外型別，不含原文）：這種錯誤每輪重複時狀態停在上一個跳過原因，只看狀態會以為是在等維護作業
                Console?.WriteLine($"[PRTG快照] 輪詢發生未預期錯誤（{ex.GetType().Name}），詳見記錄檔；下一輪再試。");
            }

            try
            {
                await _wakeSignal.WaitAsync(_pollInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
        }
        finally
        {
            _journal.Dispose(); // 所有輪詢確實結束後才釋放跨程序擁有權。
        }
    }

    internal async Task ScopeRefreshTickAsync(CancellationToken ct = default)
        => await ScopeRefreshTickAsync(ct, prepareBeforeFirstSample: false);

    private async Task ScopeRefreshTickAsync(CancellationToken ct, bool prepareBeforeFirstSample)
    {
        BeginScopeCycle();
        var settings = _settingsStore.Get();
        if (!settings.PrtgEnabled) return;
        if (string.IsNullOrWhiteSpace(settings.PrtgUrl) || !PrtgClientFactory.HasUsableCredentials(settings)) return;
        if (_exclusion.Current() is not null)
        {
            // 保留更新請求，等下一輪再試，不自行喚醒造成忙碌迴圈。
            _scopeRefreshRequested = true;
            return;
        }

        // Queue scope reconciliation is local metadata work. It must run even when the
        // snapshot/profile plan does not admit HTTP, so removed business devices can be
        // stopped promptly. Keep the same settings/scope fence used by the admitted work;
        // transport calls remain below the joint-admission checks.
        var queueReconciled = false;
        RecentStateChangeScopeContext? queueContext = null;
        try
        {
            await WithOperationScopeAsync(settings, ct, _ =>
            {
                _operationCheckpoint?.Invoke();
                // Startup prepares discovery only. The first sampling tick owns queue
                // reconciliation and its defer-until-fresh-admission boundary.
                queueContext = prepareBeforeFirstSample
                    ? CaptureRecentStateChangeScopeContext(settings)
                    : ReconcileRecentStateChangesForCurrentScope(settings);
                _operationCheckpoint?.Invoke();
                queueReconciled = true;
                return Task.CompletedTask;
            });
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _scopeRefreshRequested = true;
            WriteOutput("[PRTG快照] 設定或監看範圍已變更，本輪本機 Queue 整理停止；下輪重新檢查。", LogLevel.Info);
            return;
        }
        if (!queueReconciled)
        {
            _scopeRefreshRequested = true;
            return;
        }

        if (ResolveTargets(settings, DateTime.Now).Count == 0)
        {
            _scopeRefreshRequested = true;
            NoteSkip("snapshot-empty-scope-idle", "目前快照範圍為空；本輪只完成本機 Queue 整理，沒有發出 PRTG 請求。", trackPause: false, targetCount: 0);
            return;
        }

        await WithOperationScopeAsync(settings, ct, async token =>
        {
            _operationCheckpoint?.Invoke();
            var currentQueueContextMatches = queueContext is not null &&
                queueContext.SourceIdentityHash == SourceIdentityHash(settings) &&
                queueContext.ScopeVersionHash == ScopeVersionHash(_scopeRevisionReader.Read()) &&
                queueContext.LocalToday == Now().Date;
            if (!currentQueueContextMatches)
            {
                _scopeRefreshRequested = true;
                return;
            }

            await RunBoundedScopeWorkAsync(token, async slice =>
            {
                await BackfillScopeSensorsAsync(settings, queueContext!, slice);
                _operationCheckpoint?.Invoke();
                // Startup preparation exists to make newly mapped sensors visible before the
                // first sample. Leave the message queue drain to that sampling pass so the
                // pre-sample turn cannot consume its one-pass queue deferral.
                if (!prepareBeforeFirstSample)
                    await FetchRecentStateChangesAsync(settings, slice);
            });
        });
    }

    private async Task RunBoundedScopeWorkAsync(CancellationToken parent, Func<CancellationToken, Task> work)
    {
        using var slice = CancellationTokenSource.CreateLinkedTokenSource(parent);
        slice.CancelAfter(ScopeWorkBudget);
        try { await work(slice.Token); }
        catch (OperationCanceledException) when (slice.IsCancellationRequested && !parent.IsCancellationRequested)
        {
            _scopeRefreshRequested = true;
            InvalidateTargets();
            WriteOutput("[PRTG快照] 本輪範圍補抓已達期限，未完成項留待下一輪；繼續日常採樣。", LogLevel.Warn);
        }
    }

    private async Task WithOperationScopeAsync(SystemSettings settings, CancellationToken parent, Func<CancellationToken, Task> work)
    {
        using var operation = new PrtgOperationScope(settings, _settingsStore.Get, parent,
            _scopeRevisionReader.ReadRawSemantic, "快照與範圍補抓");
        _operationCheckpoint = operation.Checkpoint;
        try
        {
            operation.Checkpoint();
            await work(operation.Token);
            operation.CompletedStage("本輪快照／補抓工作已返回");
        }
        catch (OperationCanceledException) when (!parent.IsCancellationRequested && operation.SettingsChanged)
        {
            InvalidateTargets();
            _lastSkipReason = "PRTG 設定已變更，本輪快照停止；已取得的樣本保留";
            WriteOutput(_lastSkipReason, LogLevel.Info);
        }
        finally
        {
            _operationCheckpoint = null;
            if (_clientBinding.Current is { } client) client.OperationCheckpoint = null;
        }
    }

    internal virtual async Task TickAsync(CancellationToken ct = default)
    {
        BeginScopeCycle();
        var settings = _settingsStore.Get();
        // 新樣本保存採集時的涵蓋率；此值也供尚未帶涵蓋率的程序內累積列結算使用。
        _expectedSamplesPerHour = ExpectedSamplesPerHour(settings);

        // 已結算的舊樣本是採集事實；即使之後停用 PRTG，資料庫恢復時仍須先補寫。
        // 這裡只重試待寫列，不開新的 PRTG 工作。
        if (!RestoreJournal(settings)) return;
        FlushAccumulator(Now(), all: false);
        if (_journalError != null) return;

        // 1. PrtgEnabled 為 false → 不跑。
        if (!settings.PrtgEnabled)
        {
            NoteSkip(PrtgSnapshotSkipReasonCodes.PrtgDisabled, "PRTG 擷取未啟用", trackPause: false);
            StartedAt = Now();
            return;
        }

        // 2. 連線設定不齊（PrtgUrl 空 或 PrtgClientFactory.HasUsableCredentials(settings) 為 false）→ 不跑。
        if (string.IsNullOrWhiteSpace(settings.PrtgUrl) || !PrtgClientFactory.HasUsableCredentials(settings))
        {
            NoteSkip(PrtgSnapshotSkipReasonCodes.ConnectionNotConfigured, "PRTG 連線設定不齊", trackPause: false);
            StartedAt = Now();
            return;
        }

        // 其他作業只可短暫讓出一個策略採樣間隔，不能讓採樣永久等待。
        // 已有採樣時以最近嘗試為期限起點；首次啟動則從首次等待開始。
        var maintenance = _exclusion.Current(includeProbe: false) switch
        {
            PrtgExclusionKind.StructureSync => (PrtgSnapshotSkipReasonCodes.StructureSyncActive, "結構同步執行中，暫停快照"),
            PrtgExclusionKind.Backfill => (PrtgSnapshotSkipReasonCodes.BackfillActive, "歷史回填執行中，暫停快照"),
            PrtgExclusionKind.FetchPrtgPhase => (PrtgSnapshotSkipReasonCodes.NightlyFetchPrtgPhase, "夜間取數正在 PRTG 階段，暫停快照"),
            _ => ((string, string)?)null
        };
        if (maintenance is { } busy)
        {
            var interval = TimeSpan.FromMinutes(Math.Max(1,
                PrtgFetchStrategy.Profile(settings.PrtgFetchStrategy).SnapshotIntervalMinutes));
            var waitingFrom = _lastAttemptAt ?? _skipSince ?? Now();
            if (Now() - waitingFrom < interval)
            {
                NoteSkip(busy.Item1, busy.Item2);
                return;
            }
        }

        NoteResumed();
        _lastSkipReason = null;

        // 若無退避，生效間隔隨策略設定更新
        if (_consecutiveFailures == 0)
        {
            _effectiveIntervalMinutes = PrtgFetchStrategy.Profile(settings.PrtgFetchStrategy).SnapshotIntervalMinutes;
        }

        // 6. 距上次嘗試的間隔 < 目前生效間隔（見 §4 退避）→ 不跑。
        //    以「上次嘗試」而非「上次成功」量：失敗也要讓出間隔，退避才真的減輕 PRTG 負擔。
        var now = Now();
        if (_lastAttemptAt.HasValue && (now - _lastAttemptAt.Value) < TimeSpan.FromMinutes(_effectiveIntervalMinutes))
        {
            return;
        }

        _lastAttemptAt = now;

        // 7. 快照之前先補抓新進取數範圍、鏡像還沒有感測器的裝置（自帶 try/catch，不進退避）。
        //    跟著快照間隔走、不每分鐘跑：取數範圍計算要讀整份對應與鏡像，沒必要比快照更頻繁。
        BeforeOperationScopeCapture?.Invoke();
        await WithOperationScopeAsync(settings, ct, async token =>
        {
            // Re-read the source binding after PrtgOperationScope captures settings/revisions.
            // A source generation change after the first restore must stop before any PRTG HTTP.
            if (!RestoreJournal(settings)) return;
            _operationCheckpoint?.Invoke();
            var queueContext = ReconcileRecentStateChangesForCurrentScope(settings);
            _operationCheckpoint?.Invoke();

            var sampled = false;
            try
            {
                sampled = await ExecuteSnapshotAsync(settings, now, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (JournalWriteException) { /* 待寫錯誤已有獨立狀態，不算 PRTG 連線失敗。 */ }
            catch (Exception ex)
            {
                RecordFailure(ex);
            }
            if (!sampled) return;

            if (maintenance is null && !_exclusion.IsProbeRunning())
            {
                await RunBoundedScopeWorkAsync(token, async slice =>
                {
                    // 補抓進來的 sensor 下一輪才進快照範圍：真的補到東西才清目標快取，下一輪重算。
                    // 無條件清會讓「同小時只重算一次」在每次快照之後失效，等於每個 tick 都整表重讀。
                    var backfilled = await BackfillScopeSensorsAsync(settings, queueContext, slice);
                    if (backfilled.Count > 0) InvalidateTargets();
                    _operationCheckpoint?.Invoke();
                    await FetchRecentStateChangesAsync(settings, slice);
                });
            }
            else
            {
                _scopeRefreshRequested = true;
            }
        });
    }

    /// <summary>
    /// 前置條件不通過：記下原因；由「通過」轉「不通過」時記下暫停開始時間。
    /// 暫停中原因改變不重設開始時間（恢復時印最後一個原因）。
    /// 「未啟用／設定不齊」不算暫停（trackPause=false）：那段期間本來就沒有在取樣，
    /// 啟用當天印「暫停 43200 分鐘、coverage 偏低」是假訊息；要量的是取數、同步、回填佔用造成的暫停。
    /// </summary>
    private void NoteSkip(string reasonCode, string reason, bool trackPause = true, int? targetCount = null)
    {
        // 時鐘只讀一次，且先更新暫停起點再公開跳過原因：狀態讀取端（畫面、測試）看到原因時，起點必須已經記好。
        // 反過來的話，中間那筆診斷寫入（會落盤）期間時鐘若已前進，起點會被記成較晚的時刻，維護讓出的期限跟著往後推。
        var now = Now();
        if (trackPause) _skipSince ??= now;
        else _skipSince = null;
        _lastSkipReason = reason;
        RecordDiagnostic(now, "skip", reason, targetCount ?? _targetState?.Targets.Count ?? 0, reasonCode: reasonCode);
    }

    /// <summary>
    /// 前置條件回到通過：暫停超過門檻才寫一行，讓「這段期間取樣列 coverage 偏低」看得到。
    /// 門檻內的暫停不寫——保守策略一次快照間隔就是 15 分鐘，寫了只是洗版。
    /// </summary>
    private void NoteResumed()
    {
        if (!_skipSince.HasValue) return;

        var since = _skipSince.Value;
        var now = Now();
        _skipSince = null;
        if (now - since > PauseReportThreshold)
        {
            var minutes = (int)(now - since).TotalMinutes;
            WriteOutput(
                $"快照已恢復：因「{_lastSkipReason}」暫停 {minutes} 分鐘（{since:HH:mm}～{now:HH:mm}），這段期間的取樣列 coverage 會偏低",
                LogLevel.Info);
        }
    }


    private async Task<bool> ExecuteSnapshotAsync(SystemSettings settings, DateTime now, CancellationToken ct)
    {
        var targets = ResolveTargets(settings, now, out var sensorTypes);
        if (targets.Count == 0)
            NoteSkip("snapshot-empty-scope-idle", "目前快照範圍為空（取數範圍為空：沒有已對應主機的白名單 sensor）；本輪未發出 PRTG 請求。", trackPause: false, targetCount: 0);
        lock (_pendingWrite)
        {
            if (_accumulator.EntryCount + _pendingRows + targets.Count > PrtgSnapshotJournal.MaxRows ||
                _journal.SavedBytes + ((long)targets.Count + 1) * PrtgSnapshotJournal.ReservedBytesPerRow > PrtgSnapshotJournal.MaxBytes)
            {
                JournalFailed(new InvalidDataException("待寫空間不足以容納下一輪快照；等待資料庫恢復"));
                return true;
            }
        }
        var tally = new SnapshotTally { SensorTypes = sensorTypes };
        if (targets.Count > 0)
        {
            await FetchFilteredAsync(settings, targets, now, tally, ct);
        }

        if (tally.UnparsedIntervals > 0)
        {
            var msg = $"{tally.UnparsedIntervals} 顆感測器的掃描間隔無法解析，以 60 秒計";
            WriteOutput(msg, LogLevel.Warn);
        }

        // 範圍為空時沒有取樣可言：不算成功（不推進最近成功、不重設失敗、不寫新鮮度），
        // 否則健康頁會顯示「快照正常」。診斷已在上面 NoteSkip 寫入「取數範圍為空」。
        if (targets.Count > 0) RecordSuccess(settings, tally.Added, now);

        FlushAccumulator(now, all: false);
        return true;
    }

    /// <summary>
    /// 快照目標（docs/PRTG-SPEC.md §3b）：最近 30 日內最近一次 ok 對應、主機啟用中的裝置上，
    /// 型別在取數白名單內的未暫停 sensor，加上資源守門監看的 sensor；監看政策的 sensor 清單非空時再縮圈。
    /// </summary>
    internal IReadOnlyList<long> ResolveTargets(SystemSettings settings, DateTime now)
        => ResolveTargets(settings, now, out _);

    /// <summary>同 <see cref="ResolveTargets(SystemSettings, DateTime)"/>，並回傳與目標同一份讀取的感測器類型表（本輪換算用）。</summary>
    internal IReadOnlyList<long> ResolveTargets(SystemSettings settings, DateTime now,
        out IReadOnlyDictionary<long, string> sensorTypes)
    {
        // 結構同步完成後鏡像的感測器集合已變：立即重算，下一輪就採用新集合（不等整點）。
        var completions = _structureSync.CompletionCount;
        if (completions != _seenStructureSyncCompletions)
        {
            _seenStructureSyncCompletions = completions;
            InvalidateTargets();
        }
        var currentHour = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0);
        // 只在「尚未算過／換小時／輸入指紋變了」時整表重算；其餘 tick 沿用快取。
        // 重設點把 _targetRefreshHour 設 null，所以第一個 tick 與跳過數小時後的 tick 一定會刷新。
        var fingerprint = ComputeTargetFingerprint(settings);
        // 先取一次欄位：另一條執行緒的 RequestScopeRefresh 隨時可能把它清成 null。
        // 清掉了就重算並用這次算出的結果，不能把 null 當成「範圍為空」——那會讓這一輪記下嘗試卻沒採樣，
        // 整個採樣週期被吃掉（主機管理改 IP 時就會呼叫重設）。
        var state = _targetState;
        if (state == null || _targetRefreshHour != currentHour || _targetFingerprint != fingerprint)
            RefreshTargets(settings, now, currentHour, fingerprint, out state);
        sensorTypes = state.SensorTypes;
        var targetObjids = state.Targets;
        var guardSensors = _guardSensorObjids ?? Array.Empty<long>();
        var policy = new PrtgMonitoringPolicyStore(_backend.Blob(PrtgMonitoringPolicyStore.BlobKey)).Get();
        return PrtgSnapshotTargetResolver.SelectEffectiveTargets(targetObjids, policy, guardSensors);
    }

    /// <summary>
    /// 分批模式：依 objid 排序後每 100 顆一個 filter_objid 請求，最多 3 批並行（共享配額另有在途上限）。
    /// 單批失敗（非取消）只記數、其餘照做；全部批次都失敗才往外擲，交給既有退避。
    /// 一輪必須在一個採樣間隔內完成，否則下一輪又疊上來。
    /// </summary>
    internal const int MaximumConcurrentSnapshotBatches = 3;
    internal const int MaximumSnapshotBatchResponseBytes = PrtgSnapshotResponseContract.MaximumResponseBytes;

    private async Task FetchFilteredAsync(
        SystemSettings settings, IReadOnlyList<long> targets, DateTime now, SnapshotTally tally, CancellationToken ct)
    {
        var batchSize = PrtgSnapshotTargetResolver.BatchSize;
        var batchCount = (targets.Count + batchSize - 1) / batchSize;
        var failedBatches = 0;
        var requested = 0;
        Exception? lastError = null;

        // 嘗試數與成功數在記憶體累計、輪末（含例外與取消）一次寫入診斷，不逐批整份讀改寫 blob。
        // 已知差異：輪中途查看診斷頁時，本輪的嘗試數要到輪末才出現；行程在輪中途崩潰時該輪的嘗試數不記入（診斷本來就是盡力而為）。
        var attempts = 0;
        var successes = 0;
        try
        {
            var client = GetClient(settings);
            var window = TimeSpan.FromMinutes(Math.Max(1, PrtgFetchStrategy.Profile(settings.PrtgFetchStrategy).SnapshotIntervalMinutes));
            using var roundDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            roundDeadline.CancelAfter(window);
            try
            {
                await Parallel.ForEachAsync(Enumerable.Range(0, batchCount), new ParallelOptions
                {
                    MaxDegreeOfParallelism = MaximumConcurrentSnapshotBatches,
                    CancellationToken = roundDeadline.Token
                }, async (batchIndex, batchToken) =>
                {
                    var batch = targets.Skip(batchIndex * batchSize).Take(batchSize).ToList();
                    try
                    {
                        Interlocked.Increment(ref attempts);
                        var url = PrtgSnapshotTargetResolver.BuildSnapshotRelativeUrl(batch);
                        string json;
                        try
                        {
                            json = await client.GetBoundedJsonAsync(url, MaximumSnapshotBatchResponseBytes, batchToken);
                        }
                        catch (PrtgClientException connectTimeout) when (connectTimeout.IsConnectPhase && !batchToken.IsCancellationRequested)
                        {
                            json = await RetryWithFreshClientAsync(settings, url, batchToken);
                        }
                        // count=batch+1 是哨兵：回應不是恰好要求的那一組 objid（例如 PRTG 忽略 filter_objid 回整站）就整批不收。
                        PrtgSnapshotCapacityResponseValidator.Validate(json, batch);
                        Interlocked.Increment(ref successes);
                        ParseAndCheckpoint(json, now, tally, batch.ToHashSet());
                        Interlocked.Add(ref requested, batch.Count);
                    }
                    catch (OperationCanceledException) when (batchToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (JournalWriteException) { throw; }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref failedBatches);
                        lastError = ex;
                    }
                });
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && roundDeadline.IsCancellationRequested)
            {
                RecordDiagnostic(now, "skip", "snapshot-window-incomplete", targets.Count,
                    reasonCode: "snapshot-window-incomplete");
                throw new PrtgClientException($"PRTG 快照未能在一個採樣間隔（{window.TotalMinutes:0} 分鐘）內完成；已取得的批次保留，未完成的 sensor 本小時涵蓋率會偏低。");
            }

            if (failedBatches == batchCount && lastError != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(lastError).Throw();
            }

            if (failedBatches > 0)
            {
                WriteOutput($"[PRTG快照] {failedBatches} 批查詢失敗，其餘已取得", LogLevel.Warn);
            }

            // 取不齊只比對成功的批次：失敗批次已在上一行出聲，不重複算成「缺」
            var received = tally.Matched;
            if (received < requested)
            {
                WriteOutput($"[PRTG快照] 要求 {requested} 顆、取回 {received} 顆，缺 {requested - received} 顆（感測器可能已在 PRTG 刪除或改變，下次結構同步後自動修正）", LogLevel.Warn);
            }
        }
        finally
        {
            RecordDiagnosticBatchCounts(now, Volatile.Read(ref attempts), Volatile.Read(ref successes), targets.Count);
        }
    }

    /// <summary>
    /// 建立連線逾時（請求還沒送到 PRTG）時，以一個只給這次用的新 client 重試同一批一次。
    /// 不換掉本輪共用的 client：同一輪最多 <see cref="MaximumConcurrentSnapshotBatches"/> 批並行共用它，中途釋放會讓其他批次失敗。
    /// 重試仍失敗就把例外交回呼叫端，照一般批次失敗處理。
    /// </summary>
    private async Task<string> RetryWithFreshClientAsync(SystemSettings settings, string url, CancellationToken batchToken)
    {
        using var fresh = CreateClient(settings);
        fresh.RequestPurpose = PrtgRequestPurpose.Snapshot;
        fresh.OperationCheckpoint = _operationCheckpoint;
        var json = await fresh.GetBoundedJsonAsync(url, MaximumSnapshotBatchResponseBytes, batchToken);
        Interlocked.Increment(ref _connectRetriesSucceeded);
        WriteOutput("[PRTG快照] 與 PRTG 建立連線逾時，已改用新的連線重試成功", LogLevel.Warn);
        return json;
    }

    /// <summary>建立連線逾時後以新 client 重試成功的累計次數（測試與診斷用；只增不減）。</summary>
    private int _connectRetriesSucceeded;
    internal int ConnectRetriesSucceeded => Volatile.Read(ref _connectRetriesSucceeded);

    /// <summary>
    /// 解析一份 table.json 回應並逐列累積（分批模式唯一解析入口）。
    /// </summary>
    /// <returns>回應的 treesize（沒有時 null）與 sensors 陣列長度</returns>
    private (long? TreeSize, int Total) ParseSnapshotResponse(string json, DateTime now, SnapshotTally tally, IReadOnlySet<long> accept)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new PrtgClientException("PRTG 回傳內容非預期的 JSON 物件格式。");
        }

        long? treeSize = null;
        if (root.TryGetProperty("treesize", out var tsProp))
        {
            if (tsProp.ValueKind == JsonValueKind.Number && tsProp.TryGetInt64(out var tsNum))
                treeSize = tsNum;
            else if (tsProp.ValueKind == JsonValueKind.String && long.TryParse(tsProp.GetString(), out var tsStr))
                treeSize = tsStr;
        }

        if (!root.TryGetProperty("sensors", out var sensorsArr) || sensorsArr.ValueKind != JsonValueKind.Array)
        {
            return (treeSize, 0);
        }

        foreach (var el in sensorsArr.EnumerateArray())
        {
            AccumulateSensorRow(el, now, tally, accept);
        }

        return (treeSize, sensorsArr.GetArrayLength());
    }

    /// <summary>單列：只收 accept 內的感測器（本批要求的 objid），換算（流量類轉每小時量）後進累積器。</summary>
    private void AccumulateSensorRow(JsonElement el, DateTime now, SnapshotTally tally, IReadOnlySet<long> accept)
    {
        long? objid = null;
        if (el.TryGetProperty("objid", out var objidProp))
        {
            if (objidProp.ValueKind == JsonValueKind.Number && objidProp.TryGetInt64(out var oNum))
                objid = oNum;
            else if (objidProp.ValueKind == JsonValueKind.String && long.TryParse(objidProp.GetString(), out var oStr))
                objid = oStr;
        }

        if (!objid.HasValue) return;

        if (!accept.Contains(objid.Value))
            return;

        tally.Matched++;

        double? lastValueRaw = null;
        if (el.TryGetProperty("lastvalue_raw", out var valProp))
        {
            if (valProp.ValueKind == JsonValueKind.Number && valProp.TryGetDouble(out var vNum))
                lastValueRaw = vNum;
            else if (valProp.ValueKind == JsonValueKind.String && double.TryParse(valProp.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var vStr))
                lastValueRaw = vStr;
        }

        if (!lastValueRaw.HasValue || !double.IsFinite(lastValueRaw.Value)) return;

        string? intervalStr = null;
        if (el.TryGetProperty("interval", out var intProp))
        {
            if (intProp.ValueKind == JsonValueKind.String)
                intervalStr = intProp.GetString();
            else if (intProp.ValueKind == JsonValueKind.Number && intProp.TryGetInt64(out var iNum))
                intervalStr = iNum.ToString(CultureInfo.InvariantCulture);
        }

        double intervalSeconds = ParseIntervalSeconds(intervalStr, ref tally.UnparsedIntervals);

        double sampleValue;
        // 類型表隨本輪目標一起解析（tally 帶著），重設點清快取不影響本輪換算。
        if (tally.SensorTypes.TryGetValue(objid.Value, out var sensorType) &&
            PrtgVolumeSensorTypes.IsVolume(sensorType))
        {
            sampleValue = lastValueRaw.Value * 3600.0 / intervalSeconds;
        }
        else
        {
            sampleValue = lastValueRaw.Value;
        }

        if (!double.IsFinite(sampleValue)) return;
        _accumulator.Add(objid.Value, now, sampleValue,
            _expectedSamplesPerHour > 0 ? 100.0 / _expectedSamplesPerHour : null);
        tally.Added++;
    }

    /// <summary>一輪快照的計數。欄位而非屬性：間隔解析以 ref 累加。</summary>
    private sealed class SnapshotTally
    {
        public int Matched;
        public int Added;
        public int UnparsedIntervals;
        public IReadOnlyDictionary<long, string> SensorTypes = new Dictionary<long, string>();
    }

    internal sealed record RecentStateChangeScopeContext(
        IReadOnlySet<long> BusinessDeviceObjids,
        string SourceIdentityHash,
        string ScopeVersionHash,
        DateTime LocalToday,
        DateTime ReconciledAtUtc);

    /// <summary>
    /// 範圍補抓：找出取數範圍 S 內「鏡像一顆感測器都沒有」且未確認為空的裝置，逐台補抓感測器。
    /// 整段失敗只出聲，不進快照的退避計數、不影響本輪快照。
    /// <para>
    /// 另處理資源守門覆寫清單中「鏡像找不到」的感測器：鏡像只含範圍內裝置，而範圍的守門項只認得
    /// 鏡像裡有的覆寫 objid——所在裝置不在主機主檔、位址又比對不到時兩邊互等，守門永遠讀不到分類而靜默失效。
    /// 這裡先向 PRTG 查這些感測器的 parentid（所在裝置），把裝置併入待補清單（不要求在範圍內、
    /// 即使鏡像已有該裝置其他感測器也補）。補抓後感測器進了鏡像，下一次 <see cref="PrtgScopeDevices.Compute"/>
    /// 的守門項就會把該裝置納入範圍，之後由結構同步持續刷新、不會被「未刷新即刪除」清掉。
    /// </para>
    /// </summary>
    internal async Task<IReadOnlyList<long>> BackfillScopeSensorsAsync(SystemSettings settings,
        RecentStateChangeScopeContext queueContext, CancellationToken ct)
    {
        var newlyBackfilled = new List<long>();
        // 環境探測執行中不補抓：探測在量 PRTG 的回應時間與併發（步驟 9），疊上補抓的請求會讓量測失真。
        // 快照本身不受這道限制（它一輪只有少數請求，且探測的前置說明已涵蓋）。
        if (_exclusion.IsProbeRunning()) return newlyBackfilled;

        try
        {
            var store = _backend.PrtgStore();

            // 「已確認為空」的清空條件：最後結構同步時間比上次記下的新＝有結構同步跑過。
            // 這個時間取裝置表（見 GetLatestStructureSyncedAt），補抓只寫感測器、不會推動它。
            var latestSynced = store.GetLatestStructureSyncedAt();
            if (latestSynced.HasValue && (!_seenStructureSyncedAt.HasValue || latestSynced.Value > _seenStructureSyncedAt.Value))
            {
                _confirmedEmptyDevices.Clear();
                _overrideObjidsNotFound.Clear();
            }
            _seenStructureSyncedAt = latestSynced;

            // 同一個來源實例：Compute 讀過的 sensor 整表直接沿用，單趟只讀一次。
            var mirrorSource = new PrtgMirrorGuardSource(store);
            var scope = PrtgScopeDevices.Compute(
                store, _hosts, mirrorSource, settings, _sentinels.GetAll(),
                SilentConsole, _addressResolver, hostIds: null);

            var mirrorSensors = mirrorSource.GetSensors();
            var devicesWithSensors = mirrorSensors.Select(s => s.DeviceObjid).ToHashSet();
            var scopePending = scope.DeviceObjids
                .Where(id => !devicesWithSensors.Contains(id) && !_confirmedEmptyDevices.Contains(id))
                .ToList();

            // 覆寫清單中鏡像沒有、也還沒確認查不到的感測器
            var missingOverride = new List<long>();
            if (settings.PrtgResourceGuardSensorObjids != null && settings.PrtgResourceGuardSensorObjids.Count > 0)
            {
                var mirrorObjids = mirrorSensors.Select(s => s.Objid).ToHashSet();
                missingOverride = PrtgResourceGuardTargets.ParseOverrideObjids(settings.PrtgResourceGuardSensorObjids)
                    .Where(id => !mirrorObjids.Contains(id) && !_overrideObjidsNotFound.Contains(id))
                    .OrderBy(id => id)
                    .ToList();
            }
            if (scopePending.Count == 0 && missingOverride.Count == 0) return newlyBackfilled;

            PrtgSensorBackfillResult result;
            List<long> pending;
            var client = GetClient(settings, PrtgRequestPurpose.General);
            {
                var overrideDevices = await LookupOverrideDevicesAsync(client, missingOverride, ct);
                // 守門覆寫清單的裝置排在前面：它們進不了鏡像時守門會靜默失效，不能被大批新進範圍的裝置擠到後面幾輪
                pending = overrideDevices.Distinct().OrderBy(id => id)
                    .Concat(scopePending.Where(id => !overrideDevices.Contains(id)).OrderBy(id => id))
                    .Take(MaxBackfillDevicesPerTick)
                    .ToList();
                if (pending.Count == 0) return newlyBackfilled;

                var fetch = PrtgFetchService.Create(client, _backend, store, settings, SilentConsole, guard: null);
                var queueItems = pending.Where(queueContext.BusinessDeviceObjids.Contains).Distinct().ToDictionary(id => id,
                    id => new PrtgRecentStateChangeQueueItem(id, queueContext.LocalToday.AddDays(-1), queueContext.LocalToday,
                        queueContext.SourceIdentityHash, queueContext.ScopeVersionHash,
                        queueContext.ReconciledAtUtc, queueContext.ReconciledAtUtc,
                        Attempts: 0, LeaseOwner: null, LeaseExpiresAtUtc: null, CompletedAtUtc: null));
                // 補抓寫入的列 SyncedAt 是當下時間（沿用 mapper），晚於任何已開始的結構同步起點，
                // 不會被那趟「未刷新即刪除」清掉
                result = await fetch.BackfillSensorsForDevicesAsync(pending, settings.PrtgFetchConcurrency, ct,
                    requireCompleteDevice: true, recentStateQueueItems: queueItems);
            }

            foreach (var id in result.EmptyDevices) _confirmedEmptyDevices.Add(id);
            // 覆寫清單的感測器補抓後仍不在鏡像（所在裝置回 0 顆、或回傳裡沒有這顆）→ 記為查不到，
            // 否則它每一輪都會被重查 parentid、重補同一台，永遠不收斂。清空時機同「已確認為空」。
            if (missingOverride.Count > 0 && result.FailedDevices.Count == 0)
            {
                var nowMirrored = store.GetAllSensors().Select(s => s.Objid).ToHashSet();
                foreach (var id in missingOverride.Where(id => !nowMirrored.Contains(id)))
                    _overrideObjidsNotFound.Add(id);
            }
            if (result.SensorsWritten > 0)
            {
                WriteOutput($"[PRTG快照] 已為 {pending.Count} 台新進取數範圍的裝置補上 {result.SensorsWritten} 個感測器", LogLevel.Info);
            }
            if (result.FailedDevices.Count > 0)
            {
                WriteOutput($"[PRTG快照] {result.FailedDevices.Count} 台新進取數範圍的裝置感測器補抓失敗，下次再試", LogLevel.Warn);
            }

            newlyBackfilled = pending.Except(result.FailedDevices).Except(result.EmptyDevices).ToList();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // WriteOutput 的 Warn 會同時寫 Log.Warn
            Log.Warn(ex, $"[PRTG快照] 新進取數範圍裝置的感測器補抓失敗（不影響本輪快照）");
            WriteOutput($"[PRTG快照] 新進取數範圍裝置的感測器補抓失敗（不影響本輪快照）；詳細原因見記錄檔。");
        }

        return newlyBackfilled;
    }

    private RecentStateChangeScopeContext ReconcileRecentStateChangesForCurrentScope(SystemSettings settings)
    {
        // The defer bit suppresses HTTP only in the pass that changed queue metadata.
        // A capacity or scope fence may end that pass before the queue drain, so discard
        // any stale bit before reconciling the next pass.
        Interlocked.Exchange(ref _recentStateQueueHttpDeferred, 0);
        var store = _backend.PrtgStore();
        var context = CaptureRecentStateChangeScopeContext(settings);
        var reconciled = store.ReconcileRecentStateChanges(context.BusinessDeviceObjids, context.SourceIdentityHash,
            context.ScopeVersionHash, context.LocalToday.AddDays(-1), context.LocalToday, context.ReconciledAtUtc);
        if (reconciled > 0) Interlocked.Exchange(ref _recentStateQueueHttpDeferred, 1);
        var stoppedQueue = store.ReadRecentStateChangeQueueStopSummary();
        if (stoppedQueue?.AtUtc == context.ReconciledAtUtc && stoppedQueue.StoppedCount > 0)
            WriteOutput($"[PRTG快照] 監看範圍變更，已停止 {stoppedQueue.StoppedCount} 台離開業務範圍的狀態補抓工作（{stoppedQueue.Reason}）。", LogLevel.Info);
        return context;
    }

    private RecentStateChangeScopeContext CaptureRecentStateChangeScopeContext(SystemSettings settings)
    {
        var store = _backend.PrtgStore();
        var businessDeviceObjids = ComputeBusinessScopeDevices(store);
        var sourceIdentityHash = SourceIdentityHash(settings);
        var scopeRevision = _scopeRevisionReader.Read();
        var scopeVersionHash = ScopeVersionHash(scopeRevision);
        var localToday = Now().Date;
        return new RecentStateChangeScopeContext(businessDeviceObjids, sourceIdentityHash,
            scopeVersionHash, localToday, DateTime.UtcNow);
    }

    private async Task FetchRecentStateChangesAsync(SystemSettings settings, CancellationToken ct)
    {
        try { await DrainRecentStateChangesAsync(settings, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Log.Warn(ex, $"[PRTG快照] 狀態補抓佇列處理失敗（不影響快照）");
            WriteOutput($"[PRTG快照] 狀態補抓佇列處理失敗（不影響快照）；詳細原因見記錄檔。");
        }
    }

    private async Task DrainRecentStateChangesAsync(SystemSettings settings, CancellationToken ct)
    {
        var store = _backend.PrtgStore();
        var businessDeviceObjids = ComputeBusinessScopeDevices(store);
        var sourceIdentityHash = SourceIdentityHash(settings);
        var scopeReader = _scopeRevisionReader;
        var scopeRevision = scopeReader.Read();
        var scopeVersionHash = ScopeVersionHash(scopeRevision);
        var localToday = Now().Date;
        var nowUtc = DateTime.UtcNow;
        var reboundRows = store.ReconcileRecentStateChanges(businessDeviceObjids, sourceIdentityHash, scopeVersionHash,
            localToday.AddDays(-1), localToday, nowUtc);
        if (reboundRows > 0)
        {
            NoteRecentStateQueueDeferred("來源或業務範圍剛更新");
            return; // 來源或範圍不符時先更新佇列，下一輪才可向新來源發 HTTP。
        }
        if (Interlocked.Exchange(ref _recentStateQueueHttpDeferred, 0) != 0)
        {
            NoteRecentStateQueueDeferred("本輪剛完成範圍整理");
            return;
        }

        var owner = Guid.NewGuid().ToString("N");
        var leases = store.ClaimRecentStateChanges(owner, nowUtc, TimeSpan.FromMinutes(2), take: 50);
        for (var leaseIndex = 0; leaseIndex < leases.Count; leaseIndex++)
        {
            var lease = leases[leaseIndex];
            if (ct.IsCancellationRequested)
            {
                for (var pendingIndex = leaseIndex; pendingIndex < leases.Count; pendingIndex++)
                    store.ReleaseRecentStateChangeLease(leases[pendingIndex], DateTime.UtcNow);
                ct.ThrowIfCancellationRequested();
            }
            if (!businessDeviceObjids.Contains(lease.Item.DeviceObjid) ||
                lease.Item.SourceIdentityHash != sourceIdentityHash || lease.Item.BusinessScopeVersion != scopeVersionHash)
            {
                store.RetryRecentStateChange(lease, DateTime.UtcNow, TimeSpan.FromSeconds(30));
                continue;
            }

            var operationRevision = store.ReadCatalogueDataRevision();
            using var operationToken = CancellationTokenSource.CreateLinkedTokenSource(ct);
            void Checkpoint()
            {
                operationToken.Token.ThrowIfCancellationRequested();
                var currentSettings = _settingsStore.Get();
                if (SourceIdentityHash(currentSettings) != lease.Item.SourceIdentityHash ||
                    ScopeVersionHash(scopeReader.Read()) != lease.Item.BusinessScopeVersion ||
                    store.ReadCatalogueDataRevision() != operationRevision)
                {
                    operationToken.Cancel();
                    operationToken.Token.ThrowIfCancellationRequested();
                }
            }

            try
            {
                var client = GetClient(settings, PrtgRequestPurpose.General);
                client.OperationCheckpoint = () =>
                {
                    _operationCheckpoint?.Invoke();
                    Checkpoint();
                };
                var fetch = PrtgFetchService.Create(client, _backend, store, settings, SilentConsole, guard: null);
                var result = await fetch.FetchStateChangesRangeAsync(lease.Item.FromLocalDate, lease.Item.ToLocalDate,
                    new[] { lease.Item.DeviceObjid }, settings.PrtgFetchConcurrency, operationToken.Token);
                Checkpoint();
                if (result.Converged && result.QueriedObjects == 1 && result.FailedObjects == 0 && result.Pages > 0)
                {
                    if (!store.AcknowledgeRecentStateChange(lease))
                        WriteOutput($"[PRTG快照] 裝置 {lease.Item.DeviceObjid} 狀態補抓完成，但佇列 lease 已改變；保留佇列供重試。", LogLevel.Warn);
                }
                else
                {
                    store.RetryRecentStateChange(lease, DateTime.UtcNow);
                    WriteOutput($"[PRTG快照] 裝置 {lease.Item.DeviceObjid} 狀態補抓未收斂，保留佇列稍後重試。", LogLevel.Warn);
                }
            }
            // 只有本輪或站台真的取消才中止整輪；HttpClient 逾時也是 OperationCanceledException，
            // 那是單一裝置的失敗，落到下面的一般失敗處理、繼續下一個 lease
            catch (OperationCanceledException) when (operationToken.IsCancellationRequested)
            {
                store.RetryRecentStateChange(lease, DateTime.UtcNow, TimeSpan.FromSeconds(15));
                for (var pendingIndex = leaseIndex + 1; pendingIndex < leases.Count; pendingIndex++)
                    store.ReleaseRecentStateChangeLease(leases[pendingIndex], DateTime.UtcNow);
                throw;
            }
            catch (Exception ex)
            {
                store.RetryRecentStateChange(lease, DateTime.UtcNow);
                Log.Warn(ex, $"[PRTG快照] 裝置 {lease.Item.DeviceObjid} 狀態補抓失敗（不影響快照）");
                WriteOutput($"[PRTG快照] 裝置 {lease.Item.DeviceObjid} 狀態補抓失敗（不影響快照）；詳細原因見記錄檔。");
            }
            finally
            {
                if (_clientBinding.Current is { } client) client.OperationCheckpoint = _operationCheckpoint;
            }
        }
    }

    private void NoteRecentStateQueueDeferred(string cause)
    {
        NoteSkip("recent-state-queue-deferred",
            $"狀態補抓 Queue {cause}；本輪未送出 messages 請求，尚未完成工作保留至下一輪，並依當前來源、範圍與容量證據重新准入。",
            trackPause: false);
        // The first pass after a local queue reconciliation intentionally sends no messages
        // request. Keep the refresh pending so a later service loop retries under fresh gates;
        // this is paced by the hosted-service poll interval and cannot bypass admission.
        _scopeRefreshRequested = true;
    }

    private static string SourceIdentityHash(SystemSettings settings)
    {
        var source = string.Join("\u001f", settings.PrtgUrl ?? string.Empty, settings.PrtgAuthMode ?? string.Empty,
            settings.PrtgUsername ?? string.Empty, settings.PrtgApiTokenEnc ?? string.Empty,
            settings.PrtgPasswordEnc ?? string.Empty, settings.PrtgPasshashEnc ?? string.Empty);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)));
    }

    private static string ScopeVersionHash(string revision) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(revision)));

    /// <summary>同一個執行週期內業務範圍的計算結果與當時的三個版本（見 <see cref="ComputeBusinessScopeDevices"/>）。</summary>
    private sealed record BusinessScopeCacheEntry(long HostsVersion, long HostMapRevision, string ScopeRevision, IReadOnlySet<long> Devices);

    private BusinessScopeCacheEntry? _cycleBusinessScope;
    private int _businessScopeComputeCount;

    /// <summary>測試用：本實例實際計算業務範圍（不含沿用）的次數。</summary>
    internal int BusinessScopeComputeCount => Volatile.Read(ref _businessScopeComputeCount);

    /// <summary>新的執行週期開始：不沿用上一個週期的業務範圍（版本相同時也重算一次，讓週期之間不互相依賴）。</summary>
    private void BeginScopeCycle() => _cycleBusinessScope = null;

    /// <summary>
    /// 同一週期內（對帳前、領取前各呼叫一次）版本不變就沿用第一次的結果：主機清單版本、
    /// 主機對應版本（正式日映射寫入遞增）、範圍版本（人工對應、Sentinel、監看政策等，含主機清單）三者都相同才沿用，
    /// 任何一個不同就重算。版本先於資料讀取：兩次讀之間有寫入時，記下的是較舊的版本，下一次必然不符而重算。
    /// 兩階段對帳是刻意分開的狀態機，這裡只共用範圍的計算結果，不合併、不省略對帳。
    /// 回傳唯讀型別：同一週期內兩個呼叫端共用同一個集合。
    /// </summary>
    private IReadOnlySet<long> ComputeBusinessScopeDevices(EfPrtgStore store)
    {
        var hostsVersion = _hosts.DataVersion;
        var hostMapRevision = store.ReadHostMapDataRevision();
        var scopeRevision = _scopeRevisionReader.Read();
        if (_cycleBusinessScope is { } cached && cached.HostsVersion == hostsVersion &&
            cached.HostMapRevision == hostMapRevision && cached.ScopeRevision == scopeRevision)
            return cached.Devices;
        var devices = ComputeBusinessScopeDevicesCore(store);
        Interlocked.Increment(ref _businessScopeComputeCount);
        _cycleBusinessScope = new BusinessScopeCacheEntry(hostsVersion, hostMapRevision, scopeRevision, devices);
        return devices;
    }

    private HashSet<long> ComputeBusinessScopeDevicesCore(EfPrtgStore store)
    {
        // 持久化近期狀態交接沿用 PrtgScopeDevices 的已對應／衝突／人工業務裝置範圍，但排除僅供守門使用的裝置。
        // 不呼叫停用守門的 Compute：該路徑仍會掃描全部鏡像感測器，以尋找守門裝置並保留其資料列。
        var mapRows = store.GetLatestHostMap();
        var businessDevices = mapRows.Where(row => row.MapStatus == PrtgMapStatus.Ok)
            .Select(row => row.DeviceObjid).ToHashSet();
        var activeHosts = _hosts.GetAll().Where(host => host.Active && host.MergedInto == null).ToArray();
        var hostsById = activeHosts.Select(host => host.HostId).ToHashSet();
        var hostIdsByIp = new Dictionary<string, HashSet<long>>(StringComparer.OrdinalIgnoreCase);
        foreach (var host in activeHosts)
        {
            var ip = _addressResolver.Resolve(host.IpAddress);
            if (ip == null) continue;
            if (!hostIdsByIp.TryGetValue(ip, out var ids)) hostIdsByIp[ip] = ids = [];
            ids.Add(host.HostId);
        }
        foreach (var row in mapRows.Where(row => row.MapStatus == PrtgMapStatus.Conflict))
        {
            if (row.HostId.HasValue)
            {
                businessDevices.Add(row.DeviceObjid);
                continue;
            }
            var ip = _addressResolver.Resolve(row.Ip);
            if (ip != null && hostIdsByIp.ContainsKey(ip)) businessDevices.Add(row.DeviceObjid);
        }
        foreach (var manual in store.GetManualMaps())
            if (hostsById.Contains(manual.HostId)) businessDevices.Add(manual.DeviceObjid);
        return businessDevices;
    }

    /// <summary>
    /// 向 PRTG 查覆寫清單感測器的所在裝置（parentid），每 <see cref="PrtgResourceGuardProbe.MaxBatchSize"/> 顆一批。
    /// 回傳中找不到的 objid 記進「已查過找不到」。請求失敗只寫一行警告並回傳已查到的部分：
    /// 不讓這段拖垮同一輪的範圍補抓（失敗的批次不記成找不到，下一輪再查）。
    /// </summary>
    private async Task<List<long>> LookupOverrideDevicesAsync(PrtgClient client, IReadOnlyList<long> objids, CancellationToken ct)
    {
        var devices = new List<long>();
        if (objids.Count == 0) return devices;

        try
        {
            for (var i = 0; i < objids.Count; i += PrtgResourceGuardProbe.MaxBatchSize)
            {
                ct.ThrowIfCancellationRequested();
                var batch = objids.Skip(i).Take(PrtgResourceGuardProbe.MaxBatchSize).ToList();
                var json = await client.GetJsonAsync(
                    "api/table.json?content=sensors&columns=objid,parentid"
                    + PrtgResourceGuardProbe.BuildObjidFilter(batch), ct);

                var found = new HashSet<long>();
                using (var doc = JsonDocument.Parse(json))
                {
                    var root = doc.RootElement;
                    if (root.ValueKind == JsonValueKind.Object &&
                        root.TryGetProperty("sensors", out var arr) && arr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in arr.EnumerateArray())
                        {
                            var objid = PrtgJson.GetLong(el, "objid");
                            var parent = PrtgJson.GetLong(el, "parentid");
                            // 只認本批要求的 objid：PRTG 忽略 filter 時會回整站，不能把無關裝置拉進來
                            if (!objid.HasValue || !parent.HasValue || !batch.Contains(objid.Value)) continue;
                            found.Add(objid.Value);
                            devices.Add(parent.Value);
                        }
                    }
                }

                foreach (var id in batch)
                {
                    if (!found.Contains(id)) _overrideObjidsNotFound.Add(id);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warn(ex, $"[PRTG快照] 查詢守門覆寫清單感測器的所在裝置失敗（不影響本輪快照）");
            WriteOutput($"[PRTG快照] 查詢守門覆寫清單感測器的所在裝置失敗（不影響本輪快照）；詳細原因見記錄檔。");
        }

        return devices;
    }


    /// <summary>取數範圍與補抓過程的輸出在這條路徑上不需要（守門偵測警告不該洗進快照執行輸出）。</summary>
    private sealed class SilentRunConsole : IRunConsole
    {
        public void WriteLine(string message = "") { }
    }

    /// <summary>
    /// 首輪恢復已落盤樣本；之後阻止不同來源位址的樣本混寫。
    /// </summary>
    private bool RestoreJournal(SystemSettings settings) => RestoreJournalCore(settings, allowAutoArchive: true);

    private bool RestoreJournalCore(SystemSettings settings, bool allowAutoArchive)
    {
        lock (_pendingWrite)
        {
            try
            {
                _journal.AcquireOwnership();
                var binding = PrtgSnapshotJournal.CaptureBindingPair(_backend, settings.PrtgUrl);
                var endpoint = binding.Current;
                if (!_journalLoaded)
                {
                    var state = _journal.Load(endpoint, Now(), binding.Legacy);
                    _journal.EnableIncremental(endpoint, Now(), binding.Legacy);
                    if (state != null)
                    {
                        _accumulator.Restore(state.Accumulator);
                        _pendingWrite.AddRange(state.Pending);
                        _pendingRows = state.Pending.Sum(batch => batch.Rows.Count);
                    }
                    _journalEndpoint = endpoint;
                    _journalLoaded = true;
                }
                if (endpoint != _journalEndpoint)
                {
                    if (_accumulator.SampleCount > 0 || _pendingWrite.Count > 0)
                        throw PrtgSnapshotJournalReason.Tag(
                            new InvalidDataException("PRTG 來源位址或來源世代變更，舊樣本保留待處理；不寫入新身分"),
                            PrtgSnapshotJournalStopCodes.SourceChanged);
                    _journal.EnableIncremental(endpoint, Now(), binding.Legacy);
                    _journalEndpoint = endpoint;
                }
                _journalError = null;
                _journalStopCode = null;
                return true;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
            {
                // 只有「資料庫識別不符」且待寫檔沒有任何仍在重播期限內的樣本時才自動封存並重試一次。
                if (allowAutoArchive && PrtgSnapshotJournalReason.Of(ex) == PrtgSnapshotJournalStopCodes.DatabaseMismatch && TryAutoArchiveJournal())
                    return RestoreJournalCore(settings, allowAutoArchive: false);
                JournalFailed(ex);
                return false;
            }
        }
    }

    /// <summary>
    /// 資料庫識別不符時的自動封存：完整性驗證通過且沒有期限內樣本才搬走整個待寫目錄。
    /// 搬移失敗（目的地已存在、權限、IO）維持停止、原檔完整。
    /// </summary>
    private bool TryAutoArchiveJournal()
    {
        try
        {
            var now = Now();
            var inspection = _journal.Inspect(now);
            if (!inspection.IntegrityOk)
            {
                Log.Warn("PRTG 快照待寫檔資料庫識別不符，但完整性檢查未通過，不自動封存：{Reason}", inspection.Failure);
                return false;
            }
            if (inspection.RowsInReplayWindow > 0)
            {
                Log.Warn("PRTG 快照待寫檔資料庫識別不符，但含 {Rows} 筆仍在 {Days} 日重播期限內的樣本，不自動封存；請到 PRTG 維護 > 鏡像狀態確認後手動封存。",
                    inspection.RowsInReplayWindow, PrtgSnapshotJournal.ReplayDays);
                return false;
            }
            var location = _journal.Archive(PrtgSnapshotJournalStopCodes.DatabaseMismatch, now);
            ResetInMemoryJournalState();
            var message = $"PRTG 快照待寫檔的資料庫識別與目前資料庫不符，且沒有仍在重播期限內的樣本；已封存 {inspection.Rows} 筆舊樣本到 {location} 並重新開始採集。";
            WriteOutput(message, LogLevel.Warn);
            WriteAutoArchiveAudit(inspection, location);
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            Log.Warn(ex, "PRTG 快照待寫檔自動封存失敗，維持停止並保留原檔");
            return false;
        }
    }

    private void ResetInMemoryJournalState()
    {
        _journalLoaded = false;
        _journalEndpoint = null;
        _accumulator.Restore(Array.Empty<PrtgSnapshotAccumulator.CheckpointRow>());
        _pendingWrite.Clear();
        _pendingRows = 0;
    }

    /// <summary>自動封存只發生在資料庫識別不符，以系統帳號寫稽核；手動封存由控制器以操作者帳號寫，這裡不重複寫。</summary>
    private void WriteAutoArchiveAudit(PrtgSnapshotJournalInspection inspection, string location)
    {
        try
        {
            const string stopCode = PrtgSnapshotJournalStopCodes.DatabaseMismatch;
            SystemAudit?.Invoke(AuditActions.PrtgSnapshotJournalArchive,
                $"自動封存 PRTG 快照待寫檔（{inspection.Rows} 筆，原因 {stopCode}）",
                new { stopCode, auto = true, rows = inspection.Rows, earliest = inspection.Earliest, latest = inspection.Latest, location });
        }
        catch (Exception ex) { Log.Warn(ex, "PRTG 快照待寫檔封存稽核寫入失敗"); }
    }

    /// <summary>目前待寫檔停止原因與可否封存；停止時附上待寫檔的筆數與時間範圍（唯讀檢查）。</summary>
    public PrtgSnapshotJournalPreview GetJournalPreview()
    {
        var code = _journalStopCode;
        if (code == null)
            return new(false, null, null, false, null, 0, 0, null, null, null);
        var message = _journalError;
        if (!PrtgSnapshotJournalStopCodes.IsArchivable(code))
            return new(true, code, message, false,
                "這個停止原因不能由畫面封存；請依訊息檢查檔案完整性、容量或服務帳號權限，必要時由維護管理者處理。",
                0, 0, null, null, null);
        PrtgSnapshotJournalInspection inspection;
        lock (_pendingWrite) inspection = _journal.Inspect(Now(), _accumulator.CaptureDelta().Upserts);
        if (!inspection.IntegrityOk)
            return new(true, code, message, false, "待寫檔完整性檢查未通過，不能封存：" + inspection.Failure,
                0, 0, null, null, null);
        return new(true, code, message, true, null, inspection.Rows, inspection.RowsInReplayWindow,
            inspection.Earliest, inspection.Latest, _journal.ArchiveRoot);
    }

    /// <summary>
    /// 手動封存（資料庫識別不符、來源位址變更兩種停止原因）。其他原因或完整性不通過回 409。
    /// 不提供「強制寫進目前資料庫」：舊樣本只搬到封存夾。
    /// </summary>
    public PrtgSnapshotArchiveResult ArchiveJournalManually()
    {
        lock (_pendingWrite)
        {
            var code = _journalStopCode;
            if (code == null) throw DomainException.Conflict("快照待寫檔目前沒有停止，不需要封存。");
            if (!PrtgSnapshotJournalStopCodes.IsArchivable(code))
                throw DomainException.Conflict("這個停止原因不能由畫面封存；請依鏡像狀態的訊息檢查檔案完整性、容量或服務帳號權限。");
            try
            {
                _journal.AcquireOwnership();
                var now = Now();
                var inspection = _journal.Inspect(now, _accumulator.CaptureDelta().Upserts);
                if (!inspection.IntegrityOk)
                    throw DomainException.Conflict("待寫檔完整性檢查未通過，不能封存：" + inspection.Failure);
                var location = _journal.Archive(code, now);
                ResetInMemoryJournalState();
                _journalError = null;
                _journalStopCode = null;
                _lastSkipReason = null;
                WriteOutput($"管理者已封存 PRTG 快照待寫檔到 {location}（放棄 {inspection.Rows} 筆舊樣本，含尚未寫入待寫檔的；原因 {code}），重新開始採集。", LogLevel.Warn);
                RestoreJournalCore(_settingsStore.Get(), allowAutoArchive: false);
                return new PrtgSnapshotArchiveResult(location, inspection.Rows, inspection.Earliest, inspection.Latest, code);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn(ex, "PRTG 快照待寫檔手動封存失敗，維持停止並保留原檔");
                throw DomainException.Conflict("封存失敗，待寫檔維持原狀；請檢查磁碟空間、檔案鎖定與服務帳號權限（原文見記錄檔）。");
            }
        }
    }

    private bool SaveJournal()
    {
        try
        {
            var delta = _accumulator.CaptureDelta();
            _journal.AppendDelta(_journalEndpoint!, delta, null, null, Now());
            _accumulator.CommitDelta(delta);
            _journalError = null;
            _journalStopCode = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            JournalFailed(ex);
            return false;
        }
    }

    private void JournalFailed(Exception ex)
    {
        _journalStopCode = PrtgSnapshotJournalReason.Of(ex) ?? PrtgSnapshotJournalStopCodes.Unavailable;
        var detail = ex switch
        {
            JsonException => "復原檔格式不完整或已損壞；請維護管理者先備份並檢查，勿直接刪除。",
            UnauthorizedAccessException => "服務帳號無法存取復原目錄；請檢查資料目錄的讀寫與替換權限。",
            InvalidDataException or PrtgSnapshotJournalLockedException => ex.Message,
            _ => "本機待寫檔案無法讀寫；請檢查磁碟空間、檔案鎖定與服務帳號權限。"
        };
        var reason = $"快照待寫復原檔無法使用，已停止採集並保留資料：{detail}";
        if (_journalError != reason)
        {
            WriteOutput(reason, LogLevel.Warn);
            Log.Warn(ex, "PRTG 快照復原檔失敗詳細原因");
        }
        _journalError = reason;
        _lastSkipReason = reason;
        // 失敗發生在算出目標之前：目標數未知（-1），不可記成 0 讓診斷誤判成「無目標」。
        RecordDiagnostic(Now(), "journal-stopped", "local-journal-unavailable", -1, reasonCode: _journalStopCode);
    }

    private void FlushAccumulator(DateTime now, bool all)
    {
        lock (_pendingWrite)
        {
            var hour = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0);
            var rows = all ? _accumulator.PreviewDrainAll(_expectedSamplesPerHour, now)
                : _accumulator.PreviewDrainBefore(hour, _expectedSamplesPerHour, now);
            var keys = all ? _accumulator.KeysForDrainAll() : _accumulator.KeysForDrainBefore(hour);
            WriteSampledRowsCore(rows, keys);
        }
    }

    private (long? TreeSize, int Total) ParseAndCheckpoint(string json, DateTime now, SnapshotTally tally,
        IReadOnlySet<long> accept)
    {
        lock (_pendingWrite)
        {
            var result = ParseSnapshotResponse(json, now, tally, accept);
            if (!SaveJournal()) throw new JournalWriteException();
            return result;
        }
    }

    /// <summary>結算列先記入復原檔再提交 SQL，資料庫失敗保留穩定批次 ID。</summary>
    private void WriteSampledRows(IReadOnlyList<PrtgValueRow> rows) =>
        WriteSampledRowsCore(rows, Array.Empty<PrtgSnapshotAccumulator.CheckpointKey>());

    private void WriteSampledRowsCore(IReadOnlyList<PrtgValueRow> rows, IReadOnlyList<PrtgSnapshotAccumulator.CheckpointKey> drainKeys)
    {
        lock (_pendingWrite)
        {
            if (!_journalLoaded && !RestoreJournal(_settingsStore.Get())) return;
            var added = rows.Count > 0
                ? new[] { new PrtgSnapshotJournal.Batch(Guid.NewGuid().ToString("N"), rows.ToArray()) }
                : Array.Empty<PrtgSnapshotJournal.Batch>();
            var delta = _accumulator.CaptureDelta(drainKeys);
            try
            {
                if (delta.Upserts.Count > 0 || delta.Removals.Count > 0 || added.Length > 0)
                    _journal.AppendDelta(_journalEndpoint!, delta, added, null, Now());
                _accumulator.CommitDelta(delta);
                _pendingWrite.AddRange(added);
                _pendingRows += added.Sum(batch => batch.Rows.Count);
                _journalError = null;
                _journalStopCode = null;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
            {
                JournalFailed(ex);
                return;
            }
            if (_pendingWrite.Count == 0) return;

            foreach (var pending in _pendingWrite.ToArray())
            {
                try
                {
                    var merged = _backend.PrtgStore().MergeSampledValues(pending.Rows, pending.Id);
                    if (merged > 0)
                        foreach (var hourGroup in pending.Rows.GroupBy(row => row.PeriodStart))
                            RecordDiagnostic(hourGroup.Key, "persisted", sampled: hourGroup.Count());
                    try
                    {
                        _journal.AppendAck(_journalEndpoint!, pending.Id, Now());
                    }
                    catch (Exception journalEx) when (journalEx is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
                    {
                        JournalFailed(journalEx);
                        break;
                    }
                    _pendingWrite.Remove(pending);
                    _pendingRows -= pending.Rows.Count;
                    _journalError = null;
                    _journalStopCode = null;
                }
                catch (Exception ex)
                {
                    foreach (var hourGroup in pending.Rows.GroupBy(row => row.PeriodStart))
                        RecordDiagnostic(hourGroup.Key, "write-failure", "database-write-failed", _targetState?.Targets.Count ?? 0, hourGroup.Count());
                    var msg = $"快照樣本寫入資料庫失敗，{_pendingRows} 列留待下次重試（詳細原因見記錄檔）。";
                    WriteOutput(msg, LogLevel.Warn);
                    Log.Error(ex, "PRTG 快照樣本寫入資料庫失敗");
                    break;
                }
            }
        }
    }

    /// <summary>讓下一個 tick 重算快照目標（五個重設點共用）。</summary>
    private void InvalidateTargets()
    {
        _targetRefreshHour = null;
        _targetState = null;
        Interlocked.Increment(ref _targetResetGeneration);
    }

    private int RefreshTargets(SystemSettings settings, DateTime now, DateTime currentHour, string fingerprint,
        out TargetState state)
    {
        TargetRefreshCount++;
        var generation = Volatile.Read(ref _targetResetGeneration);
        var store = _backend.PrtgStore();
        var today = now.Date;
        // 與校準同一個來源：錨點今天、回看 30 天的最近一次對應
        var (_, hostMaps) = store.GetLatestHostMapWithDate(PrtgHostMapLookup.LatestLookbackDays, today);
        var activeHostIds = _hosts.GetAll().Where(h => h.Active && !h.MergedInto.HasValue)
            .Select(h => h.HostId).ToHashSet();
        var okDeviceIds = hostMaps
            .Where(m => m.MapStatus == PrtgMapStatus.Ok && m.HostId.HasValue && activeHostIds.Contains(m.HostId.Value))
            .Select(m => m.DeviceObjid)
            .Distinct()
            .ToList();

        var targets = store.GetValueFetchTargets(settings.PrtgSensorTypeWhitelist, okDeviceIds).ToHashSet();
        state = new TargetState(targets, store.GetSensorTypes());
        _targetState = state;

        _guardSensorObjids = settings.PrtgResourceGuardEnabled
            ? PrtgResourceGuardTargets.Resolve(new PrtgMirrorGuardSource(store), settings,
                _sentinels.GetAll(), SilentConsole, _addressResolver).SensorObjids
            : Array.Empty<long>();

        // 重算期間有人重設過（世代變了）就不標本小時已算過，下一個 tick 再算；否則舊目標會撐到下一個整點
        _targetRefreshHour = Volatile.Read(ref _targetResetGeneration) == generation ? currentHour : null;
        _targetFingerprint = fingerprint;
        return okDeviceIds.Count;
    }

    /// <summary>
    /// 快照目標的輸入指紋：型別白名單、守門相關設定（啟用旗標、覆寫清單、PRTG 網址）、
    /// 主機與 Sentinel 清單的 blob 版本。任何一項改變，下一個 tick 立即重算。
    /// </summary>
    private string ComputeTargetFingerprint(SystemSettings settings)
    {
        var overrides = settings.PrtgResourceGuardSensorObjids == null
            ? string.Empty
            : string.Join(",", settings.PrtgResourceGuardSensorObjids);
        return string.Join("|",
            WhitelistFingerprint(settings.PrtgSensorTypeWhitelist),
            settings.PrtgResourceGuardEnabled ? "1" : "0",
            overrides,
            settings.PrtgUrl ?? string.Empty,
            _backend.Blob("hosts").ReadVersion(),
            _backend.Blob("sentinels").ReadVersion());
    }

    private static string WhitelistFingerprint(IReadOnlyCollection<string>? whitelist) =>
        string.Join("\n", (whitelist ?? Array.Empty<string>())
            .Select(value => value.Trim().ToUpperInvariant())
            .Where(value => value.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(value => value, StringComparer.Ordinal));

    private static double ParseIntervalSeconds(string? intervalStr, ref int unparsedCount)
    {
        if (!string.IsNullOrWhiteSpace(intervalStr))
        {
            var trimmed = intervalStr.Trim();
            if (double.TryParse(trimmed, NumberStyles.Any, CultureInfo.InvariantCulture, out var numSecs) && numSecs > 0)
            {
                return numSecs;
            }

            var match = IntervalRegex.Match(trimmed);
            if (match.Success)
            {
                var valStr = match.Groups[1].Value;
                var unit = match.Groups[2].Value;

                if (double.TryParse(valStr, NumberStyles.Any, CultureInfo.InvariantCulture, out var val) && val > 0)
                {
                    if (string.Equals(unit, "s", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(unit, "sec", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(unit, "seconds", StringComparison.OrdinalIgnoreCase))
                    {
                        return val;
                    }
                    if (string.Equals(unit, "m", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(unit, "min", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(unit, "minutes", StringComparison.OrdinalIgnoreCase))
                    {
                        return val * 60.0;
                    }
                    if (string.Equals(unit, "h", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(unit, "hr", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(unit, "hours", StringComparison.OrdinalIgnoreCase))
                    {
                        return val * 3600.0;
                    }
                }
            }
        }

        unparsedCount++;
        return 60.0;
    }

    private void RecordSuccess(SystemSettings settings, int addedCount, DateTime now)
    {
        _lastSuccessAt = now;
        _lastSensorCount = addedCount;

        var strategyInterval = PrtgFetchStrategy.Profile(settings.PrtgFetchStrategy).SnapshotIntervalMinutes;
        if (_effectiveIntervalMinutes != strategyInterval)
        {
            int oldInterval = _effectiveIntervalMinutes;
            _effectiveIntervalMinutes = strategyInterval;
            var msg = $"PRTG 快照成功，生效間隔由 {oldInterval} 分鐘恢復為策略設定值 {strategyInterval} 分鐘。";
            WriteOutput(msg, LogLevel.Info);
        }
        _consecutiveFailures = 0;

        // 擷取紀錄是記帳，寫不進資料庫不是 PRTG 的失敗，不能往外丟進退避計數
        try
        {
            new PrtgFreshnessStore(_backend.Blob(PrtgFreshnessStore.BlobKey)).Record(PrtgFreshnessStore.Snapshot, addedCount);
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "PRTG 快照擷取紀錄寫入失敗");
        }
    }

    private void RecordDiagnostic(DateTime at, string outcome, string? reason = null, int targets = 0, int sampled = 0,
        string? reasonCode = null)
    {
        try { _diagnosticsStore.Record(at, outcome, reason, targets, sampled, reasonCode); }
        catch (Exception ex) { Log.Warn(ex, "PRTG 快照診斷統計寫入失敗（不影響取樣）"); }
    }

    private void RecordDiagnosticBatchCounts(DateTime at, int attempts, int successes, int targets)
    {
        if (attempts == 0 && successes == 0) return;
        try { _diagnosticsStore.RecordBatchCounts(at, attempts, successes, targets); }
        catch (Exception ex) { Log.Warn(ex, "PRTG 快照診斷統計寫入失敗（不影響取樣）"); }
    }

    private void RecordFailure(Exception ex)
    {
        // 失敗的一輪丟掉重用中的 client：PrtgClient 會把帳號類憑證失敗「黏住」（防 PRTG 帳號被鎖），
        // 重用後若不丟，PRTG 端解鎖或修好帳號但站台設定沒變時，快照會永遠卡在那個失敗上
        DisposeClient();
        _consecutiveFailures++;
        if (_consecutiveFailures >= 3 && _consecutiveFailures % 3 == 0)
        {
            int oldInterval = _effectiveIntervalMinutes;
            int newInterval = Math.Min(60, oldInterval * 2);
            if (newInterval != oldInterval)
            {
                _effectiveIntervalMinutes = newInterval;
                var msg = $"PRTG 快照連續失敗達 {_consecutiveFailures} 次，生效間隔由 {oldInterval} 分鐘拉長為 {newInterval} 分鐘。";
                WriteOutput(msg, LogLevel.Warn);
            }
        }
        Log.Error(ex, "PRTG 快照執行失敗（第 {Failures} 次連續失敗）：{Message}", _consecutiveFailures, ex.Message);
    }

    private void WriteOutput(string message, NLog.LogLevel? logLevel = null)
    {
        Console?.WriteLine(message);
        if (logLevel == NLog.LogLevel.Warn)
            Log.Warn(message);
        else if (logLevel == NLog.LogLevel.Info)
            Log.Info(message);
    }

    private void OnStopping()
    {
        try
        {
            var now = Now();
            if (!RestoreJournal(_settingsStore.Get())) return;
            if (_journalLoaded) FlushAccumulator(now, all: true);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "站台關閉時寫出 PRTG 快照殘存樣本失敗");
        }
    }

    /// <summary>
    /// 取得重用的 PRTG client：每輪都建新的會讓 SocketsHttpHandler 的連線池與 TLS 握手每輪重來。
    /// 設定指紋（連線位址、認證方式、帳號、各憑證密文、逾時、忽略憑證錯誤）不同才換新的。
    /// 只由 ExecuteAsync 的單一迴圈呼叫，沒有併發。
    /// </summary>
    private PrtgClient GetClient(SystemSettings settings, PrtgRequestPurpose purpose = PrtgRequestPurpose.Snapshot)
    {
        var fingerprint = string.Join("\u001f",
            settings.PrtgUrl ?? string.Empty,
            settings.PrtgAuthMode ?? string.Empty,
            settings.PrtgUsername ?? string.Empty,
            settings.PrtgPasswordEnc ?? string.Empty,
            settings.PrtgPasshashEnc ?? string.Empty,
            settings.PrtgApiTokenEnc ?? string.Empty,
            settings.PrtgTimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            settings.PrtgIgnoreSslErrors ? "1" : "0",
            settings.PrtgTrustedCertificateSha256 ?? string.Empty);

        var client = _clientBinding.Get(new PrtgClientSnapshot(fingerprint, settings))!;
        // Scope discovery and messages use the general purpose; refresh it on every use of the cached client.
        client.RequestPurpose = purpose;
        client.OperationCheckpoint = _operationCheckpoint;
        return client;
    }

    /// <summary>設定指紋相同就視為同一個 client；<see cref="Settings"/> 只供建立新 client 時使用，不參與比對。</summary>
    private sealed record PrtgClientSnapshot(string Fingerprint, SystemSettings Settings)
    {
        public bool Equals(PrtgClientSnapshot? other) => other != null && Fingerprint == other.Fingerprint;
        public override int GetHashCode() => Fingerprint.GetHashCode();
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        DisposeClient();
        if (ExecuteTask == null || ExecuteTask.IsCompleted) _journal.Dispose();
    }

    public override void Dispose()
    {
        DisposeClient();
        base.Dispose();
        if (ExecuteTask == null || ExecuteTask.IsCompleted) _journal.Dispose();
        else _ = ExecuteTask.ContinueWith(_ => _journal.Dispose(), TaskScheduler.Default);
    }

    private void DisposeClient() => _clientBinding.Dispose();

    internal virtual PrtgClient CreateClient(SystemSettings settings)
    {
        return ClientFactory != null
            ? ClientFactory()
            : PrtgClientFactory.Create(settings);
    }
}
