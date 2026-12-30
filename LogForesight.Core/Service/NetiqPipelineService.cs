using System.Collections.Concurrent;
using System.Diagnostics;
using LogForesight.Core.Models;
using NLog;

namespace LogForesight.Core.Service;

/// <summary>
/// 機房分析 pipeline（docs/archive/HISTORY.md 決策 B2、§4；docs/BACKLOG.md Phase 4）：
/// 逐 Sentinel、逐日、批次向 Sentinel 取事件，映射後餵進與本機路徑完全相同的
/// <see cref="LogAnalysisService"/>——五層偵測/AI/報告零改動重用（見
/// <c>SentinelPipelineContractTests</c> 的合約驗證）。
///
/// **同時支援 Windows／Linux 主機**（docs/archive/FEEDBACK-12-PLAN.md §4B，2026-08-07 起）：
/// 同一台 Sentinel 轄下的主機依 <see cref="NetiqTarget.Os"/> 分成兩組各自處理
/// （<see cref="RunServerAsync"/>）——查詢 filter／投影欄位／事件映射三處分路
/// （<see cref="SentinelQueryBuilder"/>／<see cref="SentinelFieldMap"/>／
/// <see cref="SentinelEventMapper"/>），統計/趨勢/AI/報告仍是同一條零改動重用的下游。
///
/// **當日續跑免費取得**：完成標記＝該主機當日已有分析紀錄（<c>MissingDateFinder.FindWithExistingDates</c>，每台主機一次
/// <c>ReadRecent</c> 取回望窗內的紀錄再算缺漏日，
/// 各主機的 record store 已按 owner host 隔離）。凌晨排程跑到一半掛掉，白天重跑只會補上
/// 還沒完成的主機/日期，不會重複分析——與本機模式的缺漏日回補同一機制，不是另外設計的功能。
/// </summary>
public class NetiqPipelineService
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    /// <summary>單一 event-search job 的 IP 批次上限。第一、二輪 probe 實證 10/50/100 個
    /// repip 子句皆被接受、耗時無明顯差異，取中間值——批次越大單日查詢次數越少，
    /// 但單一 job 逾時/失敗時受影響的主機也越多，50 是安全邊際下的實務選擇。</summary>
    internal const int IpBatchSize = 50;

    /// <summary>
    /// 本次實際的 Sentinel 平行度（docs/archive/SCALE-FIX-PLAN-2026-08-06.md S-3）。
    ///
    /// <see cref="NetiqOptions.MaxParallelServers"/> 是管理者可調的設定，但那個設定當初是在
    /// 「分析獨佔一個批次行程」的前提下訂的。分析搬進站台行程之後（Web 排程化），平行度
    /// 直接等於「同時有幾條執行緒在跟前景請求搶 thread pool 與連線」，所以設定值仍然有效，
    /// 只是被夾在 <see cref="NetiqOptions.MaxParallelServersLimit"/> 之內。
    /// 下限 1＝完全依序（docs/archive/FEEDBACK-3-PLAN.md #2 的既有語意，不變）。
    /// </summary>
    internal static int ResolveParallelism(int configured) =>
        Math.Clamp(configured, 1, NetiqOptions.MaxParallelServersLimit);

    /// <summary>
    /// 單一 Sentinel 內部的批次查詢平行度（回饋十三輪 D）。與 <see cref="ResolveParallelism"/>
    /// 同一個夾住理由，只是維度不同——見 <see cref="NetiqOptions.MaxParallelQueriesPerServer"/>。
    /// </summary>
    internal static int ResolveQueryParallelism(int configured) =>
        Math.Clamp(configured, 1, NetiqOptions.MaxParallelQueriesPerServerLimit);

    private readonly StorageBackend _backend;
    private readonly NetiqOptions _netiqOptions;
    private readonly ISentinelStore _sentinels;
    private readonly IHostStore _hosts;
    private readonly EventLogService _eventLogService;
    private readonly IAiService _aiService;
    private readonly ISuppressionStore _suppressionStore;
    private readonly RiskReportService _reportService;
    private readonly BatchRunRecorder _runRecorder;
    private readonly IssueCaseCoordinator _caseCoordinator;
    private readonly NightlyDispatch _dispatch;
    private readonly IRunConsole _console;
    private readonly IRiskyEventStore? _riskyEventStore;
    private readonly PrtgFindingsRegistry _prtgFindings;
    private readonly int _rawEventRetentionDays;
    private readonly bool _useAi;
    private readonly IRunProgress? _progress;
    private readonly bool _onlyMissingOrFailed;
    /// <summary>排程續跑：失敗或未完成的主機日往回補幾天（0＝關閉：手動走模式選單，不走這條）。</summary>
    private readonly int _resumeRetryDays;
    /// <summary>排程續跑開跑時讀一次的嘗試摘要；null＝關閉或帳本讀不到（退回原本只看回望窗的判定）。</summary>
    private IReadOnlyDictionary<(long HostId, DateTime Date), NetiqSourceAttempt.AttemptHistory>? _attemptHistory;
    /// <summary>本趟開始時刻（UTC，可注入）：判斷空資料待複查是否已隔夠 <see cref="ScheduleCalculator.EmptyRecheckGap"/>。</summary>
    private readonly DateTime _runStartedUtc;
    /// <summary>只為空資料複查的趟：計畫只涵蓋帳本有待重查的主機（<see cref="RunRequest.NetiqLedgerRetryOnly"/>）。</summary>
    private readonly bool _ledgerRetryOnly;
    /// <summary>帳本有重查狀態的主機：只有它們要讀到 7 天前的紀錄，其餘維持常態回望（每台每趟都多讀一週不划算）。</summary>
    private HashSet<long> _hostsWithRetry = new();
    /// <summary>本趟已送出查詢的主機日：它們的回執由查詢路徑寫，沒開始的才由 <see cref="RecordUnattempted"/> 補記。</summary>
    private readonly ConcurrentDictionary<(long HostId, DateTime Date), byte> _startedHostDays = new();
    /// <summary>已開始、但查詢階段擲出未處理例外而沒有計入成功或失敗的主機日：整台 Sentinel 的失敗出口要把它們算進失敗數。</summary>
    private readonly ConcurrentDictionary<(long HostId, DateTime Date), byte> _startedUncountedHostDays = new();
    private readonly Func<Sentinel, ISentinelSearchClient> _clientFactory;
    private readonly PermissionChangeStore? _permissionChangeStore;
    private readonly PermissionFieldMappings? _permissionMappings;
    private readonly RerunMode _rerunMode;
    private readonly PrtgResourceGuard? _guard;
    private readonly HostDayWorkflowService? _workflow;
    private readonly bool _prtgEnabled;
    private readonly INetiqHostDayTimingCollector? _hostDayTiming;
    /// <summary>權限異動的主機日佔位（回饋三十四輪 A2）：只放「主機＋日期」，不放事件內容——
    /// 內容去重由 <see cref="PermissionChangeStore.GetDedupeKeysForHost"/> 逐主機日現查承擔。</summary>
    private ConcurrentDictionary<string, byte> _permissionHostDayClaims = new();
    /// <summary>待寫回的主機回報時間，key＝HostId（見 <see cref="FlushHostTouches"/>）。
    /// 執行緒安全的集合是必要的：多台 Sentinel 平行處理，會同時寫進這裡。</summary>
    private readonly ConcurrentDictionary<long, HostTouch> _hostTouches = new();

    /// <summary>單台主機待寫回的回報時間與顯示名。同一台主機重複觸發時後寫覆蓋前寫——
    /// 一趟執行內的 <c>DateTime.Now</c> 差異對「最後回報時間」沒有意義。</summary>
    private sealed record HostTouch(string? DisplayName, DateTime ReportedAt);

    /// <summary>本趟的「今天」：由 orchestrator 趟首取一次下傳，跨午夜不漂移；測試不傳時等於建構當下的今天</summary>
    private readonly DateTime _today;

    /// <param name="console">輸出去哪裡（docs/archive/FEEDBACK-8-PLAN.md #2）：原本整支寫死 Console.WriteLine，
    /// console 批次專案退場後這些輸出沒有任何地方接收——排程跑到 NetIQ 段（整晚執行的大宗）時
    /// Web 狀態卡的訊息其實是凍結的。改走與本機路徑相同的 <see cref="IRunConsole"/>。</param>
    /// <param name="riskyEventStore">風險 log 暫存（docs/archive/WEB-SCHEDULER-PLAN.md §2）；null＝不寫暫存（測試情境）</param>
    /// <param name="rawEventRetentionDays">原始事件保留天數——超過保留期的回補日跳過寫入
    /// （見 <see cref="RiskyEventSelector.WithinRetention"/>），與本機路徑同一個閘門</param>
    /// <param name="useAi">false＝AI 未設定，本次以統計模式跑（不呼叫 AI），與本機路徑同一個
    /// 開關（docs/archive/FEEDBACK-7-PLAN.md）；本 pipeline 每次執行都重新建構，用建構參數而不是
    /// 每個方法都加一個參數傳遞</param>
    /// <param name="progress">進度回報（docs/archive/FEEDBACK-8-PLAN.md #2）；null＝不回報（測試預設不傳）</param>
    /// <param name="clientFactory">依 Sentinel 建立搜尋用戶端（docs/archive/FEEDBACK-12-PLAN.md §3.8-2）；
    /// null＝預設走真正的 <see cref="SentinelClient"/>（<see cref="SentinelConnectionFactory.ToConnectable"/>
    /// 轉連線資訊）。測試可覆寫成回傳假搜尋結果的替身，不必真的連 Sentinel，也不用重寫
    /// 整個 <see cref="RunAsync"/> 的批次／逐日邏輯。</param>
    /// <param name="onlyMissingOrFailed">只補跑失敗或未執行的主機（略過已成功且有 AI 分析的），預設 false</param>
    /// <param name="permissionChangeStore">權限異動 store；null＝預設由 backend 建構</param>
    /// <param name="permissionMappings">權限異動自訂欄位對應；null＝使用內建官方欄位名</param>
    /// <param name="rerunMode">重新分析模式，預設 None</param>
    /// <param name="guard">PRTG 資源守門閘門；null＝不受守門（測試／離峰手動作業）</param>
    public NetiqPipelineService(
        StorageBackend backend, NetiqOptions netiqOptions,
        ISentinelStore sentinels, IHostStore hosts, EventLogService eventLogService,
        IAiService aiService, ISuppressionStore suppressionStore, RiskReportService reportService,
        BatchRunRecorder runRecorder, IssueCaseCoordinator caseCoordinator, NightlyDispatch dispatch, IRunConsole console,
        IRiskyEventStore? riskyEventStore = null, int? rawEventRetentionDays = null, bool useAi = true,
        IRunProgress? progress = null, Func<Sentinel, ISentinelSearchClient>? clientFactory = null,
        bool onlyMissingOrFailed = false,
        PermissionChangeStore? permissionChangeStore = null,
        PermissionFieldMappings? permissionMappings = null,
        RerunMode rerunMode = RerunMode.None,
        PrtgResourceGuard? guard = null,
        PrtgFindingsRegistry? prtgFindings = null,
        HostDayWorkflowService? workflow = null,
        bool prtgEnabled = true,
        INetiqHostDayTimingCollector? hostDayTiming = null, DateTime? runToday = null, int resumeRetryDays = 0,
        DateTime? runStartedUtc = null, bool ledgerRetryOnly = false)
    {
        _backend = backend;
        _netiqOptions = netiqOptions;
        _sentinels = sentinels;
        _hosts = hosts;
        _eventLogService = eventLogService;
        _aiService = aiService;
        _suppressionStore = suppressionStore;
        _reportService = reportService;
        _runRecorder = runRecorder;
        _caseCoordinator = caseCoordinator;
        _dispatch = dispatch;
        _console = console;
        _riskyEventStore = riskyEventStore;
        // 未提供時用「已就緒且無 finding」的共用實例（語意等同 PRTG 停用），
        // 消費端因此不必寫 null 判斷——那種分支在正式路徑永遠不會執行。
        _prtgFindings = prtgFindings ?? PrtgFindingsRegistry.Empty;
        _rawEventRetentionDays = rawEventRetentionDays ?? SystemSettings.DefaultRawEventRetentionDays;
        _useAi = useAi;
        _progress = progress;
        _onlyMissingOrFailed = onlyMissingOrFailed;
        _resumeRetryDays = onlyMissingOrFailed || rerunMode != RerunMode.None ? 0 : Math.Max(resumeRetryDays, 0);
        _clientFactory = clientFactory ?? (sentinel =>
            new SentinelClient(SentinelConnectionFactory.ToConnectable(sentinel), netiqOptions));
        _permissionChangeStore = permissionChangeStore ?? backend.PermissionChanges();
        _permissionMappings = permissionMappings;
        _rerunMode = rerunMode;
        _today = (runToday ?? DateTime.Today).Date;
        _guard = guard;
        _workflow = workflow;
        _prtgEnabled = prtgEnabled;
        _hostDayTiming = hostDayTiming;
        _runStartedUtc = runStartedUtc ?? DateTime.UtcNow;
        _ledgerRetryOnly = ledgerRetryOnly;
    }

    /// <param name="hostList">今晚要查詢的主機（<see cref="HostListSelection"/>）；
    /// <see cref="HostListResult.Warnings"/> 已在呼叫端印過，這裡不重複。</param>
    /// <param name="trendWindowDays">已有歷史紀錄的主機，正常情況下只檢查這麼多天內的缺漏
    /// （與本機模式同一個 TrendWindowDays 常數，由呼叫端傳入避免整個程式碼庫出現第二個
    /// 寫死的 14）。</param>
    public async Task<NetiqPipelineResult> RunAsync(HostListResult hostList, int trendWindowDays, CancellationToken ct = default)
    {
        var result = new NetiqPipelineResult();
        if (hostList.TotalHosts == 0)
        {
            return result;
        }
        var timingRunId = _runRecorder.RunId;
        // 權限異動去重（回饋三十四輪 A2）：跨執行的內容去重改由資料庫逐主機日現查
        // （PermissionChangeStore.GetDedupeKeysForHost），這裡只留主機日層級的佔位集合，
        // 確保平行處理下同一個主機日不會被處理兩次。舊做法是開跑時把整個查詢窗的內容去重鍵
        // 一次全載，正式環境每日近十萬筆、回望天數一拉大就是數 GB 且整趟不釋放。
        _permissionHostDayClaims = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        var lookbackDays = ResolveLookbackDays(_netiqOptions.BackfillDays);
        _attemptHistory = ReadAttemptHistoryForResume(lookbackDays);
        _hostsWithRetry = _attemptHistory?
            .Where(pair => NetiqAttemptStatus.LedgerNeedsRetry(pair.Value.LatestStatus))
            .Select(pair => pair.Key.HostId).ToHashSet() ?? new HashSet<long>();

        var configured = _netiqOptions.MaxParallelServers;
        var maxParallel = ResolveParallelism(configured);
        if (maxParallel < configured)
        {
            // 夾住時要明講：管理者調了 8 卻只跑 3、畫面又不說，會被當成設定沒生效
            _console.WriteLine($"  ⓘ Sentinel 平行度設定為 {configured}，本次以 {maxParallel} 執行" +
                              "（分析與網站同行程，平行度設上限以免拖慢前景畫面）");
        }

        // 回饋十三輪 D：單一 Sentinel 內部的批次查詢平行度，與上面的跨 Sentinel 平行是正交維度，
        // 這裡先夾一次算出本次要用的值並申報，RunServerOsGroupAsync 內部重算同一個純函數取用
        // （不跨方法傳遞這個值，各自算一次，結果必然一致）。
        var configuredQueries = _netiqOptions.MaxParallelQueriesPerServer;
        var maxQueries = ResolveQueryParallelism(configuredQueries);
        if (maxQueries < configuredQueries)
        {
            _console.WriteLine($"  ⓘ 單台 Sentinel 查詢平行度設定為 {configuredQueries}，本次以 {maxQueries} 執行" +
                              "（同一個行程架構上限，不是效能旋鈕）");
        }

        _console.WriteLine($"\n══════════ NetIQ 機房分析（{hostList.TotalHosts} 台主機，" +
                          $"{hostList.ByServer.Count} 台 Sentinel，平行度 {maxParallel}" +
                          (maxQueries > 1 ? $"，單台 Sentinel 內查詢平行度 {maxQueries}" : "") +
                          $"）══════════");

        // 抑制清單 run 開始時讀一次（回饋十四輪 A3），往下傳給每台主機每一天共用——取代原本
        // 每主機日各自呼叫一次 LoadAll()（見 LogAnalysisService 建構子 suppressionSnapshot 參數
        // 說明）。快照語意：整趟 run 內所有主機看到同一份抑制清單，run 開始後才新增的抑制要
        // 下次執行才生效——這個 pipeline 本來就是每次執行重新建構（見類別文件），與本機路徑
        // 「每次分析即時查」的即時性差異只在批次規模下才有感。
        var suppressionSnapshot = _suppressionStore.LoadAll();

        try
        {
            // 各台 Sentinel 轄下主機互不重疊、各自獨立的 SentinelClient 連線，跨台平行不破壞
            // 「同一台主機同一天內依序處理」的趨勢比對前提（該限制只在單一主機內成立）。
            // MaxDegreeOfParallelism 由管理者設定，設 1 等同完全依序處理（docs/archive/FEEDBACK-3-PLAN.md #2）。
            // 取消交給 ParallelOptions.CancellationToken 統一處理，body 內不必再自行檢查。
            await Parallel.ForEachAsync(hostList.ByServer, new ParallelOptions
            {
                MaxDegreeOfParallelism = maxParallel,
                CancellationToken = ct
            }, async (entry, serverCt) =>
            {
                var (serverName, allTargets) = entry;
                // 空資料複查趟：只看帳本有待重查的主機（帳本讀不到時 _attemptHistory 為 null，退回全部主機，寧可多掃不漏查）。
                // 在這裡就收窄，下面整台 Sentinel 的失敗路徑（計失敗主機日、補失敗回執）才不會波及本趟沒要查的主機
                var targets = _ledgerRetryOnly && _attemptHistory != null
                    ? allTargets.Where(t => _hostsWithRetry.Contains(t.HostId)).ToList()
                    : allTargets;
                if (targets.Count == 0) return;

                var sentinel = _sentinels.FindByName(serverName);
                if (sentinel == null)
                {
                    _hostDayTiming?.MarkIncomplete(timingRunId);
                    _console.WriteLine($"  ⚠ Sentinel「{serverName}」設定已消失，略過（轄下 {targets.Count} 台主機本次不查詢）");
                    result.AddWarning($"Sentinel「{serverName}」設定已消失，轄下 {targets.Count} 台主機本次不查詢");
                    return;
                }
                // 憑證狀態讀單一出口（SentinelConnectionFactory），不再用 POCO 的 CanDiscover——
                // 它只看密文欄位非空，解不開時仍是 true，會拿空密碼去登入（每晚重複，有鎖帳號風險）
                var credentialState = SentinelConnectionFactory.CredentialStateOf(sentinel);
                if (credentialState == CredentialState.Undecryptable)
                {
                    // 不建 client、不送任何請求；與整台失敗路徑一致：計失敗主機日並標未完成，讓下次執行重試
                    _hostDayTiming?.MarkIncomplete(timingRunId);
                    _console.WriteLine($"  ⚠ Sentinel「{serverName}」密碼無法解密，略過（轄下 {targets.Count} 台主機本次不查詢）");
                    result.AddWarning($"Sentinel「{serverName}」密碼無法解密，轄下 {targets.Count} 台主機本次不查詢");
                    result.AddFailed(UnfinishedPlannedHostDays(targets));
                    RecordUnattempted(() => MissingHostDays(targets), NetiqAttemptStatus.Failed);
                    return;
                }
                if (credentialState != CredentialState.Ok)
                {
                    _hostDayTiming?.MarkIncomplete(timingRunId);
                    _console.WriteLine($"  ⚠ Sentinel「{serverName}」查詢帳密未設定，略過（轄下 {targets.Count} 台主機本次不查詢）");
                    result.AddWarning($"Sentinel「{serverName}」查詢帳密未設定，轄下 {targets.Count} 台主機本次不查詢");
                    RecordUnattempted(() => MissingHostDays(targets), NetiqAttemptStatus.Failed);
                    return;
                }

                try
                {
                    await RunServerAsync(sentinel, targets, trendWindowDays, result, suppressionSnapshot, serverCt);
                }
                catch (Exception ex) when (!(ex is OperationCanceledException && serverCt.IsCancellationRequested))
                {
                    _hostDayTiming?.MarkIncomplete(timingRunId);
                    // 失敗隔離：一台 Sentinel 整台失聯（如連線位址設定壞掉）不該讓其餘 Sentinel
                    // 完全沒被查詢——這正是 HostListResult.Warnings 一貫的「不能靜默略過」原則
                    Log.Warn(ex, "[{Server}] NetIQ 分析失敗，轄下主機本次未完成", serverName);
                    _console.WriteLine($"  ✗ Sentinel「{serverName}」整體失敗：{ex.Message}（轄下 {targets.Count} 台主機本次未完成，下次執行自動重試缺漏日）");
                    result.AddWarning($"Sentinel「{serverName}」整體失敗：{ex.Message}");
                    result.AddFailed(UnfinishedPlannedHostDays(targets));
                    RecordUnattempted(() => MissingHostDays(targets), NetiqAttemptStatus.Failed);
                }
            });
        }
        finally
        {
            FlushHostTouches();
        }

        _console.WriteLine($"\n── NetIQ 機房分析結果：已完成跳過 {result.HostsSkippedUpToDate} 台" +
                          $"、本次分析 {result.HostDaysAnalyzed} 個主機日、失敗 {result.HostsFailed} 個主機日" +
                          (result.EmptyDeferred > 0 ? $"、回 0 筆待複查 {result.EmptyDeferred} 個主機日" : "") +
                          (result.RerunDaysAnalyzed > 0 || result.RerunDaysRetained > 0
                              ? "、" + HostDayPostProcessor.RerunSummary(result.RerunDaysAnalyzed, result.RerunDaysRetained)
                              : "") +
                          " ──");

        ct.ThrowIfCancellationRequested();
        return result;
    }

    /// <summary>
    /// 回補天數計算（docs/archive/FEEDBACK-3-PLAN.md #1）：不超過管理者設定的 BackfillDays——
    /// 首次執行與缺漏日回補一視同仁，不再有「首次深度回補」的例外路徑。
    /// 回望窗口與趨勢基線窗口是兩件不同的事，上限夾在 <see cref="NetiqOptions.MaxBackfillDaysLimit"/>（或指定的有效上限），
    /// 不再受趨勢窗口天數限制。抽成獨立純函式方便單元測試，不需要建構整個 pipeline 的相依物件。
    /// </summary>
    private IReadOnlyDictionary<(long HostId, DateTime Date), NetiqSourceAttempt.AttemptHistory>? ReadAttemptHistoryForResume(int lookbackDays)
    {
        if (_resumeRetryDays <= 0 || lookbackDays <= 0) return null;
        try
        {
            // 範圍要蓋過常態回望：回望設 10 天時，第 8～10 天的 empty-once 若讀不到，每趟都當第一次、永遠不定案
            return NetiqSourceAttempt.ReadHistory(_backend, _today.AddDays(-Math.Max(lookbackDays, _resumeRetryDays)), _today.AddDays(-1), _today);
        }
        catch (InvalidDataException ex)
        {
            Log.Warn(ex, "NetIQ 嘗試帳本讀取失敗，本趟只依回望窗判定待補");
            return null;
        }
    }

    /// <summary>
    /// 寫嘗試回執：帳本是輔助紀錄，寫不進去（損毀之外的資料庫錯誤、父紀錄不一致）只記警告，
    /// 不往上擲——否則整台 Sentinel 會被記成失敗，已分析寫入的主機日也會被重複計入失敗。
    /// 取消照常往上傳。帳本單列損毀已在 <see cref="NetiqSourceAttempt.RecordBatch"/> 內就地覆寫，不會走到這裡。
    /// </summary>
    private void TryRecordAttempt(IReadOnlyCollection<long> hostIds, DateTime date, long runId, string status)
    {
        try
        {
            NetiqSourceAttempt.RecordBatch(_backend, hostIds, date, runId, status);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warn(ex, "NetIQ 嘗試回執寫入失敗（{Date} 狀態 {Status}，{Count} 台），不影響本趟其他主機的處理", date, status, hostIds.Count);
        }
    }

    /// <summary>
    /// 一台主機這一趟要處理的主機日：缺漏日（經續跑規則）聯集重跑日。正常路徑的計畫與整台 Sentinel 不查時的
    /// 失敗計數共用這一份（docs/WEB-SPEC.md「取數前憑證前置檢查」），兩邊才會對同一台主機算出同樣的日子。
    /// <paramref name="result"/> 為 null 時不計「空資料複查延後」：整台沒查時那個計數會進進度的已處理數，不該增加。
    /// </summary>
    private (List<DateTime> TargetDates, List<DateTime> RerunDates, MissingDateScanResult MissingScan) PlanHostDates(
        NetiqTarget target, IAnalysisRecordReader store, int lookback, NetiqPipelineResult? result)
    {
        var missingScan = MissingDateFinder.FindWithExistingDates(
            // 第二個參數是本趟的今天（見 runToday）
            store, _today, _hostsWithRetry.Contains(target.HostId) ? Math.Max(lookback, _resumeRetryDays) : lookback,
            requireAi: _onlyMissingOrFailed, useAi: _useAi);
        var missingDates = ApplyResumePolicy(target.HostId, missingScan.MissingDates, lookback, result);

        // 缺漏日與重跑日共用同一個回望窗口（回饋三十四輪 C）：兩者找的是同一條時間軸上
        // 互斥的兩半（沒紀錄的補、有紀錄的依模式重跑），沒有任何模式需要兩個不同的天數。
        var rerunDates = _rerunMode != RerunMode.None
            ? RerunDateFinder.Find(store, _today, _backend.IssueHandlingStore(), _backend.RecordHandlingStore(), target.HostName, lookback, _rerunMode)
            : new List<DateTime>();
        return (missingDates.Union(rerunDates).OrderBy(d => d).ToList(), rerunDates, missingScan);
    }

    /// <summary>
    /// 整台 Sentinel 沒查（憑證解不開、整台失敗）時的失敗主機日數：這一趟對這些主機原本會排進計畫、
    /// 而且還沒由逐日路徑計過（成功或失敗）的主機日。沒有任何這種主機日時是 0——這一趟本來就不會對它們送查詢。
    /// 無法查詢的主機（作業系統標記無法辨識、位址不是 IPv4）正常路徑也不排計畫，這裡同樣不算。
    /// </summary>
    private int UnfinishedPlannedHostDays(IEnumerable<NetiqTarget> targets)
    {
        var lookback = ResolveLookbackDays(_netiqOptions.BackfillDays);
        try
        {
            return targets.Where(IsQueryable).Sum(target =>
                PlanHostDates(target, _backend.RecordStore(new HostKey { HostId = target.HostId, HostName = target.HostName }), lookback, result: null)
                    .TargetDates.Count(date => !_startedHostDays.ContainsKey((target.HostId, date.Date))
                        || _startedUncountedHostDays.ContainsKey((target.HostId, date.Date))));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 這裡在整台 Sentinel 的失敗出口內：計畫日要讀分析紀錄，資料庫正是失敗原因時會再擲一次。
            // 例外離開失敗出口會連其他 Sentinel 一起中止，所以退回以主機數計——單位不準，但這一趟仍記為失敗
            Log.Warn(ex, "NetIQ 失敗主機日數算不出來，改以主機數計");
            return targets.Count();
        }
    }

    private bool MarkStartedUncounted(HostPlan[] batch, DateTime date)
    {
        foreach (var plan in batch) _startedUncountedHostDays[(plan.Target.HostId, date.Date)] = 0;
        return false;
    }

    private static bool IsKnownOs(string? os) =>
        string.Equals(os, WebHost.OsWindows, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(os, WebHost.OsLinux, StringComparison.OrdinalIgnoreCase);

    /// <summary>這台主機有沒有對應的查詢形狀：作業系統標記可辨識、位址是嚴格 IPv4。正常路徑與失敗計數共用。</summary>
    private static bool IsQueryable(NetiqTarget target) => IsKnownOs(target.Os) && IpSyntax.IsStrictIpv4(target.IpAddress);

    /// <summary>
    /// 排程續跑：這些主機日本趟一個查詢都沒送出（窗口到點、Sentinel 憑證解不開或整台失敗）也要留回執。
    /// 沒有回執就是「從沒嘗試過」，隔天落在常態回望外就再也不會補。已有回執的不動（重查計數與狀態都在），
    /// 本趟已開始的由查詢路徑自己寫（覆寫會把成功蓋成停止）。寫不進去不該蓋掉原本的停止或失敗，只記 log。
    /// </summary>
    private void RecordUnattempted(Func<IEnumerable<(long HostId, DateTime Date)>> hostDays, string status)
    {
        if (_attemptHistory == null) return;
        try
        {
            foreach (var group in hostDays()
                .Select(hostDay => (hostDay.HostId, Date: hostDay.Date.Date))
                .Where(hostDay => !_attemptHistory.ContainsKey(hostDay) && !_startedHostDays.ContainsKey(hostDay))
                .GroupBy(hostDay => hostDay.Date))
            {
                TryRecordAttempt(group.Select(hostDay => hostDay.HostId).Distinct().ToArray(), group.Key, _runRecorder.RunId, status);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warn(ex, "NetIQ 未開始主機日的回執寫入失敗，這些主機日隔天可能不會自動補回");
        }
    }

    /// <summary>這些主機在常態回望內還沒完成的日子（整台 Sentinel 沒查時寫回執用；這時還沒有逐台計畫）。
    /// 不可用來計失敗數：它不含重跑日、也沒套續跑規則，重新分析模式下會算出 0（失敗數走 <see cref="UnfinishedPlannedHostDays"/>）。</summary>
    private IEnumerable<(long HostId, DateTime Date)> MissingHostDays(IEnumerable<NetiqTarget> targets)
    {
        var lookback = ResolveLookbackDays(_netiqOptions.BackfillDays);
        return targets.SelectMany(target => MissingDateFinder.FindWithExistingDates(
                _backend.RecordStore(new HostKey { HostId = target.HostId, HostName = target.HostName }),
                _today, lookback, requireAi: _onlyMissingOrFailed, useAi: _useAi)
            .MissingDates.Select(date => (target.HostId, date)));
    }

    /// <summary>
    /// 排程續跑的待補日：回望窗內照舊（沒紀錄或狀態要重查），窗外只補帳本記著失敗或未完成的日子；
    /// 從沒嘗試過的舊日子不算（否則新主機第一天就補一週）；已達自動重查上限的不再重查。成功的不動。
    /// </summary>
    private List<DateTime> ApplyResumePolicy(long hostId, List<DateTime> scanned, int lookback, NetiqPipelineResult? result)
    {
        if (_attemptHistory == null) return scanned;
        var windowStart = _today.AddDays(-lookback);
        return scanned.Where(date =>
        {
            _attemptHistory.TryGetValue((hostId, date.Date), out var history);
            if (history != null && NetiqAttemptStatus.LedgerNeedsRetry(history.LatestStatus) && NetiqAttemptStatus.AutoRetryExhausted(history))
                return false;
            // 空資料待複查：距上次嘗試未滿 EmptyRecheckGap 的本趟不查（不送查詢、不寫回執，帳本不動），同窗口內稍後再複查
            if (history != null && history.LatestStatus == NetiqAttemptStatus.EmptyOnce
                && _runStartedUtc - history.LastAttemptAtUtc < ScheduleCalculator.EmptyRecheckGap)
            {
                result?.AddEmptyRecheckDeferred();
                return false;
            }
            return date >= windowStart || (history != null && NetiqAttemptStatus.LedgerNeedsRetry(history.LatestStatus));
        }).ToList();
    }

    internal static int ResolveLookbackDays(int backfillDays) =>
        Math.Clamp(backfillDays, 0, NetiqOptions.MaxBackfillDaysLimit);   // 0＝不回望（既有語意）；有效上限由呼叫端先夾（AnalysisOrchestrator）

    /// <summary>
    /// 依 <see cref="NetiqTarget.Os"/> 把這台 Sentinel 轄下的主機分成兩組，各自跑完整的
    /// 缺漏日掃描＋孤兒補跑流程（docs/archive/FEEDBACK-12-PLAN.md §4.4）——同一台 Sentinel 依環境事實
    /// 通常只會有單一 OS（見類別文件），但這裡不依賴此假設，兩組都有目標時依序各跑一輪
    /// （批次內部仍是各自 OS 同質，filter 只需要建一次）。
    /// </summary>
    private async Task RunServerAsync(
        Sentinel sentinel, List<NetiqTarget> targets, int trendWindowDays, NetiqPipelineResult result,
        List<RuleSuppression> suppressionSnapshot, CancellationToken ct)
    {
        var windowsTargets = targets.Where(t => string.Equals(t.Os, WebHost.OsWindows, StringComparison.OrdinalIgnoreCase)).ToList();
        var linuxTargets = targets.Where(t => string.Equals(t.Os, WebHost.OsLinux, StringComparison.OrdinalIgnoreCase)).ToList();

        // 作業系統標記不是 windows／linux 的目標沒有對應的查詢形狀，無法查詢：逐台出聲而不是靜默略過
        // （TotalHosts 有算它們，不講就變成「清單上有、查詢裡沒有」）。這些主機沒有進任何計畫，
        // 不進進度分母（HostDaysTotal 只累加計畫內的缺漏日），所以不影響進度到 100%；
        // 也不計入「已完成跳過」——那個計數的語意是「已有分析紀錄」，混進去會讓使用者誤以為它們分析過了。
        foreach (var t in targets.Where(t => !IsKnownOs(t.Os)))
        {
            _hostDayTiming?.MarkIncomplete(_runRecorder.RunId);
            _console.WriteLine($"  ⚠ [{sentinel.Name}] 主機 {t.HostName} 的作業系統標記 {t.Os} 無法辨識，未查詢");
            result.AddWarning($"主機 {t.HostName} 的作業系統標記 {t.Os} 無法辨識，未查詢");
        }

        if (windowsTargets.Count > 0)
        {
            await RunServerOsGroupAsync(sentinel, windowsTargets, WebHost.OsWindows, trendWindowDays, result, suppressionSnapshot, ct);
        }
        if (linuxTargets.Count > 0)
        {
            await RunServerOsGroupAsync(sentinel, linuxTargets, WebHost.OsLinux, trendWindowDays, result, suppressionSnapshot, ct);
        }

        FlushHostTouches();
    }

    private async Task RunServerOsGroupAsync(
        Sentinel sentinel, List<NetiqTarget> targets, string os, int trendWindowDays, NetiqPipelineResult result,
        List<RuleSuppression> suppressionSnapshot, CancellationToken ct)
    {
        // 位址不是合法 IPv4 的主機不進查詢：壞值會被原樣插進 Lucene，讓同批其他主機一起被 Sentinel 拒絕。
        // 在計畫階段就濾掉，所以它們不進進度分母（HostDaysTotal 只累加計畫內的缺漏日），進度仍能到 100%。
        var unqueryable = targets.Where(t => !IpSyntax.IsStrictIpv4(t.IpAddress)).ToList();
        foreach (var t in unqueryable)
        {
            _hostDayTiming?.MarkIncomplete(_runRecorder.RunId);
            _console.WriteLine($"  ⚠ [{sentinel.Name}] 主機 {t.HostName} 的位址 {t.IpAddress} 不是 IPv4，未查詢");
            result.AddWarning($"主機 {t.HostName} 的位址 {t.IpAddress} 不是 IPv4，未查詢");
        }
        if (unqueryable.Count > 0)
        {
            targets = targets.Except(unqueryable).ToList();
            if (targets.Count == 0) return;
        }

        var osLabel = os.Equals(WebHost.OsLinux, StringComparison.OrdinalIgnoreCase) ? "Linux" : "Windows";
        _console.WriteLine($"\n[{sentinel.Name}] {targets.Count} 台 {osLabel} 主機");

        // 首次與非首次統一套用 BackfillDays（docs/archive/FEEDBACK-3-PLAN.md #1）：不再區分
        // 「該主機是否已有任何紀錄」——2000 台規模下不管是首次登錄還是排程漏跑，
        // 對 Sentinel 做大量歷史日查詢都不現實，一律以管理者設定的回補窗口為準
        var lookback = ResolveLookbackDays(_netiqOptions.BackfillDays);

        var plans = new List<HostPlan>();
        foreach (var target in targets)
        {
            var store = _backend.RecordStore(new HostKey { HostId = target.HostId, HostName = target.HostName });
            var (targetDates, rerunDates, missingScan) = PlanHostDates(target, store, lookback, result);

            // 群組成員資格計畫階段解析一次（回饋十四輪 A3）：取代原本每主機日各自呼叫一次
            // HostStore.Get（整份主機清單 JSON blob 反序列化、無快取）——2000 台×14 天等於
            // 28,000 次全量讀。IsHighVolume（回饋十四輪 B1，二分重查跨日記憶）順便從同一次
            // Get 一併取得，不額外多查。
            var hostRecord = _hosts.Get(target.HostId);
            var groupIds = (IReadOnlyCollection<long>?)hostRecord?.GroupIds ?? Array.Empty<long>();
            var isHighVolume = hostRecord?.IsHighVolume ?? false;

            if (targetDates.Count == 0)
            {
                result.AddSkipped();
            }
            else
            {
                plans.Add(new HostPlan(target, store, targetDates, rerunDates.ToHashSet(),
                    missingScan.ExistingNetiqDates, groupIds, isHighVolume));
            }
        }

        if (plans.Count == 0)
        {
            _console.WriteLine(_onlyMissingOrFailed
                ? $"  [{sentinel.Name}] 今日全數主機皆已完成且具備 AI 分析，跳過。"
                : $"  [{sentinel.Name}] 今日全數主機皆已有分析紀錄，跳過。");
            return;
        }

        if (plans.Count > 0)
        {
            // 進度分母（docs/archive/FEEDBACK-8-PLAN.md #2）：各 Sentinel 平行掃描完才知道各自要補幾天，
            // 這裡累加進共享的 HostDaysTotal，分母隨掃描進度自然變大
            result.AddToTotal(plans.Sum(p => p.MissingDates.Count));
            _hostDayTiming?.AddPlanned(_runRecorder.RunId, plans.Sum(p => p.MissingDates.Count));
            _progress?.Report(RunPhases.Netiq, result.HostDaysDone, result.HostDaysTotal);

            var allDates = plans.SelectMany(p => p.MissingDates).Distinct().OrderBy(d => d).ToList();

            // client pool（回饋十三輪 D）：SentinelClient 單一 instance 是單一併發佇列（見其類別
            // 文件），要平行查詢就得各自建立獨立實例——各自獨立的 SAML token、各自
            // DisposeAsync 登出。maxQueries=1（預設）時池只有一個 client，下面的
            // Parallel.ForEachAsync 退化成依序處理單一 batch，與改動前逐位相同。
            var maxQueries = ResolveQueryParallelism(_netiqOptions.MaxParallelQueriesPerServer);
            var clientPool = new ConcurrentBag<ISentinelSearchClient>(
                Enumerable.Range(0, maxQueries).Select(_ => _clientFactory(sentinel)));
            try
            {
                // 缺漏日跨主機遞增：同一天內所有需要這天的主機一次查完（批次化），
                // 但不同天之間依序處理——同一台主機的趨勢比對需要前面日期已經寫入的歷史。
                // 同一天內的批次彼此主機不重疊（Chunk 保證每台主機只落在一個批次裡），
                // 這層批次間平行是安全的：不會有同一台主機同時被兩個批次處理。
                // 日期 → 該日要查的主機計畫：計畫階段後一次建好，不在每個日期對所有主機的缺日清單線性比對
                var plansByDate = PlansByMissingDate(plans, p => p.MissingDates);

                foreach (var date in allDates)
                {
                    ct.ThrowIfCancellationRequested();
                    var hostsNeedingDate = plansByDate.TryGetValue(date, out var needing) ? needing.ToList() : new List<HostPlan>();   // 複本：後續分批不動共用清單

                    // 高流量主機跨日記憶（回饋十四輪 B1）：曾在單獨查詢下仍截斷的主機直接讓它
                    // 單獨成一批，不必每天都從整批大小重新二分收斂到它（見 RunBatchDayAsync
                    // 的截斷處理）——穩態下每天只多付這 1 次查詢，而不是 log₂(批次大小) 次。
                    // 其餘主機照舊依 IpBatchSize 分批。
                    var highVolumeBatches = hostsNeedingDate.Where(p => p.IsHighVolume).Select(p => new[] { p });
                    var normalBatches = hostsNeedingDate.Where(p => !p.IsHighVolume).Chunk(IpBatchSize);
                    var batches = highVolumeBatches.Concat(normalBatches).ToList();

                    // 取消交給 ParallelOptions.CancellationToken 統一處理（同 RunAsync 頂層的既有模式）。
                    await Parallel.ForEachAsync(batches, new ParallelOptions
                    {
                        MaxDegreeOfParallelism = maxQueries,
                        CancellationToken = ct
                    }, async (batch, batchCt) =>
                    {
                        if (_guard != null) await _guard.WaitIfBusyAsync(batchCt);

                        // 租一個 client：並行度上限已等於池大小，池子裡永遠有東西可租——
                        // TryTake 失敗代表這個不變量被破壞了，是程式錯誤而非可預期的執行期狀況。
                        if (!clientPool.TryTake(out var client))
                            throw new InvalidOperationException("Sentinel client pool 耗盡（不應發生：並行度已受池大小節制）。");
                        try
                        {
                            await RunBatchDayAsync(client, sentinel.Name, batch, date, os, trendWindowDays, result, suppressionSnapshot, batchCt);
                        }
                        finally
                        {
                            clientPool.Add(client);
                        }
                    });
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                RecordUnattempted(() => plans.SelectMany(p => p.MissingDates.Select(date => (p.Target.HostId, date))), NetiqAttemptStatus.Stopped);
                throw;
            }
            finally
            {
                foreach (var client in clientPool)
                {
                    await client.DisposeAsync();
                }
            }
        }
    }

    private async Task RunBatchDayAsync(
        ISentinelSearchClient client, string sentinelName, HostPlan[] batch, DateTime date, string os,
        int trendWindowDays, NetiqPipelineResult result,
        List<RuleSuppression> suppressionSnapshot, CancellationToken ct)
    {
        foreach (var plan in batch) _startedHostDays[(plan.Target.HostId, date.Date)] = 0;
        var isLinux = os.Equals(WebHost.OsLinux, StringComparison.OrdinalIgnoreCase);
        var ips = batch.Select(p => p.Target.IpAddress).ToList();
        // 當地日 00:00 → 翌日 00:00，轉 UTC 交給 SentinelClient；用 DateTimeOffset 建構子
        // 讓 .NET 依系統時區規則正確處理 DST 轉換，不手動硬編位移
        var start = new DateTimeOffset(date, TimeZoneInfo.Local.GetUtcOffset(date));
        var end = new DateTimeOffset(date.AddDays(1), TimeZoneInfo.Local.GetUtcOffset(date.AddDays(1)));

        string filter;
        try
        {
            filter = isLinux
                ? SentinelQueryBuilder.BuildLinuxFilter(ips, KnownIssueCatalog.Rules)
                : SentinelQueryBuilder.BuildWindowsFilter(ips, KnownIssueCatalog.Rules);
        }
        catch (ArgumentException)
        {
            foreach (var plan in batch) _hostDayTiming?.RecordSourceFailure(_runRecorder.RunId, plan.Target.HostId, date);
            TryRecordAttempt(batch.Select(p => p.Target.HostId).ToArray(), date, _runRecorder.RunId, NetiqAttemptStatus.Failed);
            _hostDayTiming?.MarkIncomplete(_runRecorder.RunId);
            result.AddFailed(batch.Length);
            return; // ips 不可能為空（Chunk 保證每批至少 1 筆），這裡只是防禦性守住
        }

        var projectionFields = isLinux ? SentinelFieldMap.LinuxQ1ProjectionFields : SentinelFieldMap.Q1ProjectionFields;

        // 串流分組（回饋三十四輪 A3）：以往是「整個 job 的事件先全量取回 → GroupBy 分組 → 逐主機再映射」，
        // 同一批資料同時有三份在記憶體裡（單 job 上限 10 萬筆、最多 12 個 job 並行）。改成逐頁進來就
        // 直接分進各主機的桶子，任何時刻都不存在整批的扁平清單。
        var eventsByIp = new Dictionary<string, List<SentinelEvent>>(StringComparer.OrdinalIgnoreCase);

        SentinelSearchResult searchResult;
        TryRecordAttempt(batch.Select(p => p.Target.HostId).ToArray(), date, _runRecorder.RunId, NetiqAttemptStatus.Running);
        try
        {
            searchResult = await client.SearchAsync(
                new SentinelSearchRequest(
                    filter, start, end, projectionFields,
                    PageObserver: page =>
                    {
                        foreach (var evt in page)
                        {
                            var ip = evt.Fields.GetValueOrDefault(SentinelFieldMap.HostIp, string.Empty);
                            if (!eventsByIp.TryGetValue(ip, out var bucket))
                            {
                                bucket = new List<SentinelEvent>();
                                eventsByIp[ip] = bucket;
                            }
                            bucket.Add(evt);
                        }
                        return true;
                    },
                    StreamOnly: true),
                ct);
        }
        // 逾時（HttpClient 擲 TaskCanceledException 但 ct 未取消）與 SentinelClientException 同樣算該批失敗、續跑下一批
        catch (Exception ex) when (ex is SentinelClientException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            foreach (var plan in batch) _hostDayTiming?.RecordSourceFailure(_runRecorder.RunId, plan.Target.HostId, date);
            TryRecordAttempt(batch.Select(p => p.Target.HostId).ToArray(), date, _runRecorder.RunId, NetiqAttemptStatus.Failed);
            _console.WriteLine($"  ✗ [{sentinelName}] {date:yyyy-MM-dd} 批次查詢失敗（{batch.Length} 台）：{ex.Message}");
            Log.Warn(ex, "[{Server}] {Date} 批次查詢失敗", sentinelName, date);
            result.AddFailed(batch.Length);
            _progress?.Report(RunPhases.Netiq, result.HostDaysDone, result.HostDaysTotal);
            return;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            TryRecordAttempt(batch.Select(p => p.Target.HostId).ToArray(), date, _runRecorder.RunId, NetiqAttemptStatus.Stopped);
            // 這裡的 ct 也會因同一天另一批擲出未處理例外而被 Parallel.ForEachAsync 取消（不是使用者停止）：
            // 那時整台 Sentinel 走失敗出口，這批沒計入成功或失敗，要算進失敗數。使用者停止時不會走到失敗出口，記下也不會被讀
            MarkStartedUncounted(batch, date);
            throw;
        }
        // 其餘例外不在這裡處理，會一路傳到整台 Sentinel 的失敗出口；這批已標成「已開始」卻沒有計入成功或失敗，
        // 篩選條件只記下它們（回傳 false＝不攔截），讓失敗出口把它們算進失敗數
        catch (Exception) when (MarkStartedUncounted(batch, date))
        {
            throw;
        }

        if (searchResult.Unreadable)
        {
            // Sentinel 回報有資料卻一筆都取不回（結果頁讀不到或解析不出）：這不是筆數截斷，
            // 二分重查只會得到同樣的空結果（50 台批次會白查 99 次），也不能污染 IsHighVolume。
            // 該批記為失敗，沿用批次查詢失敗的記法。
            foreach (var plan in batch) _hostDayTiming?.RecordSourceFailure(_runRecorder.RunId, plan.Target.HostId, date);
            TryRecordAttempt(batch.Select(p => p.Target.HostId).ToArray(), date, _runRecorder.RunId, NetiqAttemptStatus.Failed);
            _console.WriteLine($"  ✗ [{sentinelName}] {date:yyyy-MM-dd} 批次查詢失敗（{batch.Length} 台）：Sentinel 回報 {searchResult.Found} 筆但取回 0 筆");
            Log.Warn("[{Server}] {Date} Sentinel 回報 {Found} 筆但取回 0 筆，不視為截斷，該批記為失敗", sentinelName, date, searchResult.Found);
            result.AddFailed(batch.Length);
            _progress?.Report(RunPhases.Netiq, result.HostDaysDone, result.HostDaysTotal);
            return;
        }

        if (searchResult.Truncated)
        {
            // 截斷時二分重查（回饋十三輪 B2）：整批共用一個 job，原本無法判斷截斷影響哪幾台，
            // 只能全部連坐標記資料不完整——一台吵的主機拖垮一整批的趨勢基準（Linux 上線後
            // sshd/kernel 量級更容易撞上單一 job 的 MaxResultsPerJob 上限）。批次還能再切時，
            // 切半各自重查：真的還是截斷就繼續切，收斂到單台才誠實標記；成本只在真的截斷時付，
            // 多數情況下切一次的較小批次就不再截斷。批次序（同一天內主機互不重疊）與計數方式
            // （AddToTotal 已在上層算完、AddAnalyzed/AddFailed 在 per-plan 層）不受影響，
            // 遞迴呼叫本身就是「換一批更小的 ips 重新走一次這個函式」，不會重複計數。
            if (batch.Length > 1)
            {
                // 重查前先把這次分組好的資料放掉，否則遞迴下去時上一層的整批事件還被參照著
                eventsByIp.Clear();
                var mid = batch.Length / 2;
                await RunBatchDayAsync(client, sentinelName, batch[..mid], date, os, trendWindowDays, result, suppressionSnapshot, ct);
                await RunBatchDayAsync(client, sentinelName, batch[mid..], date, os, trendWindowDays, result, suppressionSnapshot, ct);
                return;
            }

            // 已收斂到單台仍截斷：真的沒辦法再切了，誠實標記資料不完整
            _console.WriteLine($"  ⚠ [{sentinelName}] {date:yyyy-MM-dd} 查詢結果被截斷" +
                              $"（found={searchResult.Found}，取回={searchResult.Retrieved}），標記資料不完整");

            // 跨日記憶（回饋十四輪 B1）：單獨查詢都還截斷，記下來讓明天分批直接把這台獨立成一批，
            // 不必再從整批大小重新二分收斂。只在旗標還沒設時才寫，避免同一台主機連續高流量的
            // 每一天都白白多一次 blob 寫入。
            if (!batch[0].IsHighVolume)
            {
                _hosts.SetHighVolume(batch[0].Target.HostId, true);
            }
        }
        else if (batch.Length == 1 && batch[0].IsHighVolume && searchResult.Found < _netiqOptions.MaxResultsPerJob / 2)
        {
            // 旗標清除（回饋十四輪 B1）：單獨查詢已經不再截斷，且量遠低於上限（<50%）才清除——
            // 遲滯設計防臨界主機在「單獨成批／合批再二分」間日日震盪。門檻用 Found（Sentinel
            // 回報的符合條件總數，不受 max-results 截斷影響）而非取回筆數，才是真實日流量。
            _hosts.SetHighVolume(batch[0].Target.HostId, false);
        }

        var totalSkipped = 0;
        // 防禦性：目標清單來自 NetiqHostList.Pollable，已依 IP 去重，正式路徑不會有同 IP 兩台；
        // 若日後有繞過 Pollable 的目標來源，這道閘門避免第二台拿到空事件被誤判未回報。
        // 用剩餘台數決定何時可以把桶子丟掉——只剩最後一台在用時才移除。
        var plansPerIp = batch
            .GroupBy(p => p.Target.IpAddress, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        var terminalAttempts = new List<(long HostId, string Status)>(batch.Length);

        try
        {
            foreach (var plan in batch)
            {
                var hostRawEvents = eventsByIp.TryGetValue(plan.Target.IpAddress, out var raw) ? raw : new List<SentinelEvent>();
                var (mapped, skipped) = SentinelEventMapper.MapAll(hostRawEvents, os);
                // repip/IP identifies the emitting host; promote it to the canonical owner key only when
                // this IP maps to one configured target. Duplicate-IP targets remain host-IP scoped/weak.
                if (plansPerIp[plan.Target.IpAddress] == 1 && plan.Target.HostId > 0)
                {
                    var canonicalHostKey = $"host-id:{plan.Target.HostId.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
                    foreach (var item in mapped)
                        if (item.SourceEvidence != null)
                            item.SourceEvidence = SourceEvidence.WithCanonicalHost(item.SourceEvidence, canonicalHostKey);
                }
                totalSkipped += skipped;

                // sn（回報此事件的主機名稱）回填 DisplayName——NetIQ 主機以 IP 登錄，
                // 光看清單認不出是哪台機器，這是既有 TouchNetiq 設計就支援的欄位
                var displayName = hostRawEvents
                    .Select(e => e.Fields.GetValueOrDefault(SentinelFieldMap.HostName))
                    .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
                var hostReported = hostRawEvents.Count > 0;

                // 這台的原始事件已經映射完，分析期間不必再留著（回饋三十四輪 A3）：
                // 移出桶子讓原始字典層在 AnalyzeHostDayAsync 執行期間就能被回收。
                // 共用同一 IP 的主機都取用過了才丟。
                if (--plansPerIp[plan.Target.IpAddress] == 0)
                {
                    eventsByIp.Remove(plan.Target.IpAddress);
                }

                var attemptStatus = await AnalyzeHostDayAsync(
                    plan, date, mapped, searchResult.Truncated, displayName,
                    hostReported, trendWindowDays, result, sentinelName, suppressionSnapshot, ct);
                terminalAttempts.Add((plan.Target.HostId, attemptStatus));

                // 主機之間讓出執行緒（docs/archive/SCALE-FIX-PLAN-2026-08-06.md S-3）：統計段（AI 已脫鉤，
                // §3）幾乎全程同步完成，這個 foreach 會一路把同一條 thread pool 執行緒佔到整批
                // 50 台跑完，期間前景請求只能等 thread pool 長新執行緒（每秒才補一條）。
                // Yield 讓已排隊的前景工作先跑——成本是每台一次排程往返，相對於一台主機一天的
                // 分析時間可以忽略。回饋十三輪 D 之後，MaxParallelQueriesPerServer 大於 1 時會有
                // 多個批次的這個 foreach 同時執行、各自佔用一條執行緒各自 yield——讓步的必要性
                // 隨批次平行度等比放大，不是變得沒必要，故不因批次 D 而移除或改變頻率。
                await Task.Yield();
            }
        }
        catch (OperationCanceledException)
        {
            foreach (var group in terminalAttempts.GroupBy(item => item.Status))
                TryRecordAttempt(group.Select(item => item.HostId).ToArray(), date, _runRecorder.RunId, group.Key);
            var finished = terminalAttempts.Select(item => item.HostId).ToHashSet();
            var pending = batch.Select(plan => plan.Target.HostId).Where(hostId => !finished.Contains(hostId)).ToArray();
            TryRecordAttempt(pending, date, _runRecorder.RunId, ct.IsCancellationRequested ? NetiqAttemptStatus.Stopped : NetiqAttemptStatus.Failed);
            throw;
        }

        foreach (var group in terminalAttempts.GroupBy(item => item.Status))
            TryRecordAttempt(group.Select(item => item.HostId).ToArray(), date, _runRecorder.RunId, group.Key);

        if (totalSkipped > 0)
        {
            _console.WriteLine($"  ⚠ [{sentinelName}] {date:yyyy-MM-dd} 有 {totalSkipped} 筆事件解析失敗（欄位缺席/格式異常），已略過");
        }
    }

    /// <summary>
    /// 統計段：聚合/規則/趨勢/關聯計算完立刻寫入。取數端只負責統計分析與落地，
    /// 不再執行 AI 分析；需要 AI 的紀錄標記 AiPending=true，留待獨立 AI 排程處理。
    /// </summary>
    private async Task<string> AnalyzeHostDayAsync(
        HostPlan plan, DateTime date, List<EventLogEntryData> events, bool dataIncomplete,
        string? displayName, bool hostReported, int trendWindowDays, NetiqPipelineResult result, string sentinelName,
        List<RuleSuppression> suppressionSnapshot, CancellationToken ct)
    {
        var timingStarted = Stopwatch.GetTimestamp();
        var timingRecorded = false;
        var target = plan.Target;
        var isExplicitRerun = plan.RerunDates.Contains(date.Date);
        var hasExistingNetiqRecord = plan.ExistingNetiqDates.Contains(date.Date);
        var replacesExistingRecord = isExplicitRerun || hasExistingNetiqRecord;

        // 重跑日：來源取不到資料、或這次取得的資料比當初殘缺（查詢被截斷）時保留原結果——
        // 判定與本機路徑共用同一個函式，不各寫一份
        if (replacesExistingRecord && HostDayPostProcessor.ShouldRetainExistingDay(events.Count, dataIncomplete, sourceDegraded: false))
        {
            _hostDayTiming?.RecordUnknown(_runRecorder.RunId, target.HostId, date);
            timingRecorded = true;
            TryRecordAttempt(new[] { target.HostId }, date, _runRecorder.RunId, NetiqAttemptStatus.RetainedIncomplete);
            result.AddRerunRetained();
            _console.WriteLine($"  [{sentinelName}] [{target.IpAddress}] {date:yyyy-MM-dd} 來源已無事件或資料不完整，保留原分析結果");
            _progress?.Report(RunPhases.Netiq, result.HostDaysDone, result.HostDaysTotal);
            return NetiqAttemptStatus.RetainedIncomplete;
        }

        // 沒有舊紀錄又回 0 筆：第一次不定案（可能是 Sentinel 暫時沒資料），只記帳本、下一趟再查一次。只有排程續跑才等，手動是要立刻看到結果
        if (_attemptHistory != null && !replacesExistingRecord && events.Count == 0 && !dataIncomplete &&
            !(_attemptHistory.TryGetValue((target.HostId, date.Date), out var earlier) && earlier.LatestStatus == NetiqAttemptStatus.EmptyOnce))
        {
            _hostDayTiming?.RecordUnknown(_runRecorder.RunId, target.HostId, date);
            timingRecorded = true;
            result.AddEmptyDeferred();
            _console.WriteLine($"  [{sentinelName}] [{target.IpAddress}] {date:yyyy-MM-dd} 來源回 0 筆，下一趟再查一次才定案");
            _progress?.Report(RunPhases.Netiq, result.HostDaysDone, result.HostDaysTotal);
            return NetiqAttemptStatus.EmptyOnce;
        }

        // 每台主機各自一個 LogAnalysisService 實例：historyService（owner-host 隔離）與
        // host/hostId 綁定同一台，但 eventLogService/aiService/reportService/suppressionStore
        // 全部共用既有實例，不重複建構。
        // hostGroupIds（回饋十三輪 F）：抑制的 Group 範圍判定要知道這台主機的群組成員資格，
        // 回饋十四輪 A3 改讀計畫階段已解析好的 plan.GroupIds，不再每主機日查一次 HostStore。
        var analysisService = AnalysisServiceFactory.Create(
            _eventLogService, _aiService, plan.Store, _suppressionStore,
            _reportService, target.RoleDesc, target.HostName, target.HostId,
            hostGroupIds: plan.GroupIds, suppressionSnapshot: suppressionSnapshot,
            logSource: AnalysisLogSource.Netiq, hostOs: target.Os);

        // 記錄是否已成功寫入
        DailyAnalysisRecord? record = null;

        try
        {
            // securityLogAvailable 固定 true、channels 固定 null：三輪 probe 已確認 Sentinel
            // 收得到 Security 頻道事件（本機模式的「讀取權限被拒」概念在此不適用）；
            // Defender/RDP Operational 頻道在 Sentinel 端的覆蓋現況**尚未驗證**
            // （docs/BACKLOG.md 未決事項 #3，留待試點核對），v1 誠實的作法是不宣稱
            // 「已檢查且無異常」——channels=null 时 UncoveredChecks 不會列出這兩個頻道，
            // 這是已知的 v1 限制而非遺漏，待試點確認覆蓋現況後再決定要不要正式申報「不適用」。
            bool needsAi;
            (record, needsAi) = await analysisService.BuildStatisticalRecordAsync(
                date, events, useAi: _useAi, historyDays: trendWindowDays, dataIncomplete: dataIncomplete,
                securityLogAvailable: true, channels: null, ct, hostOs: target.Os, deferNonAiReport: true);

            record.LogSource = AnalysisLogSource.Netiq;
            record.LatestNetiqAttemptStatus = dataIncomplete ? NetiqAttemptStatus.Partial : NetiqAttemptStatus.Success;
            record.LatestNetiqAttemptAtUtc = DateTime.UtcNow;

            if (replacesExistingRecord)
            {
                // 刪舊日與寫新日同一個交易：寫入失敗時舊紀錄仍在，不留空日
                plan.Store.ReplaceDay(record);
                result.AddRerunAnalyzed();
            }
            else
            {
                plan.Store.Append(record);
            }
            // 落庫後的後續處理一律走單一入口（順序與失敗邊界見 HostDayPostProcessor.RunAsync，本機路徑共用）。
            // 案件掛接、風險 log 暫存、權限異動只依賴 TopIssues 與 events，AI 不會改動，所以留在統計段。
            var logContext = $"[{sentinelName}] [{target.IpAddress}] ";
            await HostDayPostProcessor.RunAsync(new HostDayPostRequest
            {
                Record = record, HostId = target.HostId, HostName = target.HostName, Date = date,
                Events = events, EventCount = events.Count,
                RunId = _runRecorder.RunId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                LogContext = logContext, PrtgEnabled = _prtgEnabled, AiConfigured = _useAi, NeedsAi = needsAi,
                PrtgFindings = _prtgFindings, Store = plan.Store, Workflow = _workflow,
                CaseCoordinator = _caseCoordinator, Dispatch = _dispatch, Clock = _backend.Clock,
                RiskyEventStore = _riskyEventStore, RawEventRetentionDays = _rawEventRetentionDays,
                PermissionChangeStore = _permissionChangeStore, PermissionHostDayClaims = _permissionHostDayClaims,
                HostOs = target.Os, PermissionMappings = _permissionMappings,
                // Formal-parent qualification consumers still read this existing metadata; retain that contract.
                RecordTiming = () =>
                {
                    if (dataIncomplete)
                        _hostDayTiming?.RecordUnknown(_runRecorder.RunId, target.HostId, date);
                    else
                        _hostDayTiming?.RecordCommitted(_runRecorder.RunId, target.HostId, date, Stopwatch.GetTimestamp() - timingStarted);
                    timingRecorded = true;
                },
                FinalizeNonAiReport = token => analysisService.FinalizeNonAiReportAfterPrtgAttachmentAsync(record, events, token),
                RecordResult = () =>
                {
                    result.AddAnalyzed();
                    _runRecorder.RecordDayAnalyzed();
                }
            }, ct);

            // 只在該主機當日真的有事件進 Sentinel 時才回填 LastReportAt（零事件不更新，沿用既有「未回報」機制，
            // 判定見 HostAdminService.IsSilent）——零事件也 Touch 的話，
            // 轉送已掛掉的主機會永遠顯示為正常回報，正是「沒查 ≠ 沒事」要防的靜默盲區。
            // 代價是「當日剛好沒有任何 watchlist/錯誤事件」的安靜主機兩天後會被標無回報——
            // 這個訊號值得人工看一眼（確認是真安靜還是轉送掛了），試點階段再依誤報率校準。
            if (hostReported)
            {
                _hostTouches[target.HostId] = new HostTouch(displayName, DateTime.Now);
            }

            if (needsAi)
            {
                _console.WriteLine($"  [{sentinelName}] [{target.IpAddress}] {date:yyyy-MM-dd} 統計完成（待 AI 排程分析）");
            }
            else
            {
                _console.WriteLine($"  [{sentinelName}] [{target.IpAddress}] {date:yyyy-MM-dd} 風險【{record.RiskLevel}】" +
                                  (record.ReportFile != null ? " → 已產生風險報告" : ""));
            }

            // 統計完成即算 done（取數端不再處理 AI）：進度條分子分母只反映搜尋+統計的進度
            _progress?.Report(RunPhases.Netiq, result.HostDaysDone, result.HostDaysTotal);
            return dataIncomplete ? NetiqAttemptStatus.Partial : NetiqAttemptStatus.Success;
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            if (!timingRecorded) _hostDayTiming?.RecordUnknown(_runRecorder.RunId, target.HostId, date);
            TryRecordAttempt(new[] { target.HostId }, date, _runRecorder.RunId, NetiqAttemptStatus.Failed);
            try { _workflow?.ParentFailed(target.HostId, target.HostName, date, _runRecorder.RunId.ToString(System.Globalization.CultureInfo.InvariantCulture), NetiqAttemptStatus.Failed); }
            catch (Exception workflowError) { Log.Warn(workflowError, "NetIQ workflow failure metadata could not be persisted"); }
            result.AddFailed();
            Log.Warn(ex, "[{Server}] [{Ip}] {Date} 分析失敗", sentinelName, target.IpAddress, date);
            _console.WriteLine($"  ✗ [{sentinelName}] [{target.IpAddress}] {date:yyyy-MM-dd} 分析失敗：{ex.Message}" +
                              "（未寫入紀錄，下次執行自動重試）");
            _progress?.Report(RunPhases.Netiq, result.HostDaysDone, result.HostDaysTotal);
            // 刻意不寫入歷史：下次執行的缺漏日判定（MissingDateFinder）會自動把這天當缺漏重新處理，
            // 與本機模式的既有回補機制同一套邏輯，不需要另外設計重試旗標
            return NetiqAttemptStatus.Failed;
        }
    }

    /// <summary>
    /// 日期 → 該日有缺漏的計畫清單。每個日期內的順序是輸入順序（與逐日 <c>plans.Where(p =&gt; p.MissingDates.Contains(date))</c>
    /// 相同）；同一計畫的缺日清單即使有重複日期，也只進該日清單一次。
    /// </summary>
    internal static Dictionary<DateTime, List<TPlan>> PlansByMissingDate<TPlan>(
        IEnumerable<TPlan> plans, Func<TPlan, IEnumerable<DateTime>> missingDatesOf)
    {
        var byDate = new Dictionary<DateTime, List<TPlan>>();
        foreach (var plan in plans)
            foreach (var missing in missingDatesOf(plan).Distinct())
            {
                if (!byDate.TryGetValue(missing, out var list)) byDate[missing] = list = new List<TPlan>();
                list.Add(plan);
            }
        return byDate;
    }

    /// <summary>
    /// 把累積的回報時間一次寫回主機清單。逐台 <c>TouchNetiq</c> 是整份 blob 的讀→改→寫，
    /// 3000 台 × 120 天的初次回補等於 36 萬次 4 MB 全量重寫；改為累積後在**每台 Sentinel
    /// 跑完**與 <see cref="RunAsync"/> 的 finally 各 flush 一次，一趟執行降到個位數次。
    ///
    /// 延遲寫入的代價是崩潰時丟掉尚未 flush 的回報時間，那些主機會短暫顯示為無回報；
    /// 損失上界是「一台 Sentinel 的回報時間」，而執行中途崩潰本來就代表那一批資料不完整。
    ///
    /// **逐鍵 TryRemove 而不是「複製一份再 Clear」**：多台 Sentinel 平行處理，各自跑完都會
    /// 呼叫這裡。<c>Clear</c> 會把「複製之後、清除之前」由別台 Sentinel 寫入的新項目一併刪掉，
    /// 那台主機的 LastReportAt 就這樣消失、畫面顯示成無回報，而且不會有任何錯誤訊息——
    /// 正是「沒查 ≠ 沒事」要防的靜默盲區。只移除自己真的取走的鍵才不會漏。
    /// </summary>
    private void FlushHostTouches()
    {
        if (_hostTouches.IsEmpty) return;

        var touches = new List<KeyValuePair<long, HostTouch>>();
        foreach (var hostId in _hostTouches.Keys)
        {
            if (_hostTouches.TryRemove(hostId, out var touch))
            {
                touches.Add(new KeyValuePair<long, HostTouch>(hostId, touch));
            }
        }

        if (touches.Count == 0) return;

        // 寫入失敗不讓整台 Sentinel 作廢（比照 HostDayPostProcessor 的既定哲學）：
        // blob 的行程內互斥是 per-instance 的鎖，Web 端與分析端各有一份 backend，
        // 同一份 hosts blob 真的會在 DB 層競爭、撞滿重試次數後拋出。這個例外若冒到
        // RunServerAsync 尾端，會被 Parallel.ForEachAsync 的 catch 記成「整台 Sentinel 失敗」
        // ——幾百台已經分析完成的主機被記為失敗，只因為回報時間寫不回去。
        // 失敗時把 touch 放回字典等下次 flush；已有較新的值就保留較新的，不要覆蓋回舊值。
        try
        {
            _hosts.MutateBatch(batch =>
            {
                var hostDict = batch.ToDictionary(h => h.HostId);
                foreach (var kvp in touches)
                {
                    if (hostDict.TryGetValue(kvp.Key, out var host))
                    {
                        host.LastReportAt = kvp.Value.ReportedAt;
                        if (!string.IsNullOrWhiteSpace(kvp.Value.DisplayName))
                        {
                            host.DisplayName = kvp.Value.DisplayName;
                        }
                    }
                }
            });
        }
        catch (Exception ex)
        {
            foreach (var kvp in touches)
            {
                // 逐欄合併而不是整筆二選一：ReportedAt 取較新，DisplayName 取非空的那個——
                // 整筆丟掉會連帶丟掉另一筆才有的顯示名稱，容錯機制自己先丟一半資料
                _hostTouches.AddOrUpdate(
                    kvp.Key,
                    kvp.Value,
                    (_, existing) => new HostTouch(
                        !string.IsNullOrWhiteSpace(existing.DisplayName) ? existing.DisplayName : kvp.Value.DisplayName,
                        existing.ReportedAt >= kvp.Value.ReportedAt ? existing.ReportedAt : kvp.Value.ReportedAt));
            }

            Log.Warn(ex, "回報時間批次寫回失敗（{Count} 台），保留待下次 flush 重試：{Msg}",
                touches.Count, ex.Message);
        }
    }

    /// <param name="GroupIds">這台主機所屬的主機群組 Id（回饋十四輪 A3）：計畫階段（<see cref="RunServerOsGroupAsync"/>）
    /// 解析一次，取代原本 <see cref="AnalyzeHostDayAsync"/> 每主機日各自呼叫一次 <c>HostStore.Get</c>——
    /// 該方法整份 blob 反序列化、無快取，2000 台×14 天等於 28,000 次全量讀。</param>
    /// <param name="IsHighVolume">這台主機上次是否曾在單獨查詢下仍被截斷（回饋十四輪 B1，
    /// <see cref="WebHost.IsHighVolume"/> 的計畫階段快照）：true 時分批（<see cref="RunServerOsGroupAsync"/>）
    /// 直接讓它單獨成一批，不必每天都從整批大小重新二分收斂到它。</param>
    private sealed record HostPlan(NetiqTarget Target, IAnalysisRecordStore Store, List<DateTime> MissingDates,
        HashSet<DateTime> RerunDates, HashSet<DateTime> ExistingNetiqDates,
        IReadOnlyCollection<long> GroupIds, bool IsHighVolume);
}

/// <summary>
/// 單次 NetIQ 機房分析的執行結果總結，供 console 輸出與 BatchRunRecorder 里程碑使用。
///
/// 多台 Sentinel 平行處理後（docs/archive/FEEDBACK-3-PLAN.md #2），這幾個計數與 Warnings
/// 會被多個平行執行的 Task 同時寫入——內部一律經 Interlocked／lock 更新，呼叫端不再
/// 直接 ++/+=/Add，避免散落的非原子更新在平行情境下掉計數。
/// </summary>
public sealed class NetiqPipelineResult
{
    private int _hostsSkippedUpToDate;
    private int _hostDaysAnalyzed;
    private int _hostsFailed;
    private int _hostDaysTotal;
    private int _rerunDaysAnalyzed;
    private int _rerunDaysRetained;
    private readonly List<string> _warnings = new();

    /// <summary>今日已有分析紀錄、本次跳過的主機數（當日續跑的核心：不重複分析）</summary>
    public int HostsSkippedUpToDate => _hostsSkippedUpToDate;

    /// <summary>本次成功分析的「主機×日」次數（不是主機數——回補多天時一台主機可能算好幾次）</summary>
    public int HostDaysAnalyzed => _hostDaysAnalyzed;

    /// <summary>失敗的「主機×日」次數（含批次查詢失敗與單台分析失敗）</summary>
    public int HostsFailed => _hostsFailed;

    /// <summary>重新分析完成的「主機×日」天數</summary>
    public int RerunDaysAnalyzed => _rerunDaysAnalyzed;

    /// <summary>重跑但來源無資料而保留原結果的「主機×日」天數</summary>
    public int RerunDaysRetained => _rerunDaysRetained;

    private int _emptyDeferred;
    private int _emptyRecheckDeferred;

    /// <summary>空資料待複查但距上次嘗試未滿 <see cref="ScheduleCalculator.EmptyRecheckGap"/>、本趟延後的主機日數。</summary>
    public int EmptyRecheckDeferred => _emptyRecheckDeferred;

    internal void AddEmptyRecheckDeferred() => Interlocked.Increment(ref _emptyRecheckDeferred);

    /// <summary>來源回 0 筆、等下一趟複查的主機日數。</summary>
    public int EmptyDeferred => _emptyDeferred;

    /// <summary>算進度：這個主機日本趟已處理完，只是還沒定案。</summary>
    public void AddEmptyDeferred() => Interlocked.Increment(ref _emptyDeferred);

    /// <summary>
    /// 本次需要分析的「主機×日」總數（docs/archive/FEEDBACK-8-PLAN.md #2，進度條分母）：
    /// 各 Sentinel 平行掃描後才知道各自轄下要補幾天，隨掃描逐步累加——只會變大、不會倒退，
    /// 呼叫端（狀態卡進度條）看到的分母會隨掃描進度自然變準。
    /// </summary>
    public int HostDaysTotal => _hostDaysTotal;

    /// <summary>已處理（含成功、失敗與保留原結果）的「主機×日」次數——進度條分子</summary>
    public int HostDaysDone => _hostDaysAnalyzed + _hostsFailed + _rerunDaysRetained + _emptyDeferred;

    /// <summary>需要人工留意的項目（Sentinel 失聯、Linux 主機不支援等）——不是可以吞掉的雜訊</summary>
    public IReadOnlyList<string> Warnings => _warnings;

    internal void AddSkipped() => Interlocked.Increment(ref _hostsSkippedUpToDate);

    internal void AddAnalyzed() => Interlocked.Increment(ref _hostDaysAnalyzed);

    internal void AddFailed(int count = 1) => Interlocked.Add(ref _hostsFailed, count);

    internal void AddToTotal(int count) => Interlocked.Add(ref _hostDaysTotal, count);

    internal void AddRerunAnalyzed() => Interlocked.Increment(ref _rerunDaysAnalyzed);

    internal void AddRerunRetained() => Interlocked.Increment(ref _rerunDaysRetained);

    internal void AddWarning(string message)
    {
        lock (_warnings) _warnings.Add(message);
    }
}
