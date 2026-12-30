using LogForesight.Core.Models;
using LogForesight.Core.Persistence;
using LogForesight.Core.Service;
using LogForesight.Web.Auth;
using LogForesight.Web.Filters;
using LogForesight.Web.Models;
using LogForesight.Web.Models.Dto;
using LogForesight.Web.Services;
using Microsoft.AspNetCore.Mvc;

namespace LogForesight.Web.Controllers.Api;

/// <summary>
/// 排程設定與手動觸發（docs/archive/WEB-SCHEDULER-PLAN.md §1.4.4，「排程作業」頁）。
///
/// 讀端（<see cref="GetOptions"/>／<see cref="GetStatus"/>）開放 DevMonitor 或 Maintain，寫端
/// （設定／預覽／觸發／停止）僅 Maintain——與側欄「排程作業」入口、頁面權限（PagesController.Runs）
/// 同一套：dev 看得到排程長什麼樣子與有沒有在跑，只有 admin/serverAdmin 能改。
/// </summary>
[ApiController]
[Route("api/admin/schedule")]
public class ScheduleController : ControllerBase
{
    private readonly ScheduleOptionsStore _optionsStore;
    private readonly SchedulerHostedService _scheduler;
    private readonly SchedulerRunState _runState;
    private readonly IHostStore _hosts;
    private readonly ISentinelStore _sentinels;
    private readonly IAuditService _audit;
    private readonly ICurrentUser _currentUser;
    private readonly IUserStore _users;
    private readonly IAnalysisRecordQuery _records;
    private readonly ISystemSettingsStore _settingsStore;
    private readonly IUserDisplayNameService _userDisplayNames;
    private readonly IWebAiService? _webAi;
    private readonly NetiqOptionsStore? _netiqStore;
    private readonly AiAnalysisHostedService _aiScheduler;
    private readonly AiAnalysisRunState _aiRunState;
    private readonly INetiqHostDayTimingCollector? _hostDayTiming;
    private readonly StorageBackend? _storageBackend;

    public ScheduleController(
        ScheduleOptionsStore optionsStore, SchedulerHostedService scheduler, SchedulerRunState runState,
        IHostStore hosts, ISentinelStore sentinels, IAuditService audit, ICurrentUser currentUser, IUserStore users,
        IAnalysisRecordQuery records, ISystemSettingsStore settingsStore, IUserDisplayNameService userDisplayNames,
        AiAnalysisHostedService aiScheduler, AiAnalysisRunState aiRunState,
        IWebAiService? webAi = null, NetiqOptionsStore? netiqStore = null, INetiqHostDayTimingCollector? hostDayTiming = null,
        StorageBackend? storageBackend = null)
    {
        _optionsStore = optionsStore;
        _scheduler = scheduler;
        _runState = runState;
        _hosts = hosts;
        _sentinels = sentinels;
        _audit = audit;
        _currentUser = currentUser;
        _users = users;
        _records = records;
        _settingsStore = settingsStore;
        _userDisplayNames = userDisplayNames;
        _webAi = webAi;
        _netiqStore = netiqStore;
        _aiScheduler = aiScheduler;
        _aiRunState = aiRunState;
        _hostDayTiming = hostDayTiming;
        _storageBackend = storageBackend;
    }

    [HttpGet("options")]
    [Permission(Capability.DevMonitor, Capability.Maintain)]
    public ApiResponse<ScheduleOptionsDto> GetOptions() => ApiResponse<ScheduleOptionsDto>.Ok(ToDto(_optionsStore.Get()));

    [HttpPut("options")]
    [Permission(Capability.Maintain)]
    public ApiResponse<ScheduleOptionsDto> SaveOptions([FromBody] SaveScheduleOptionsRequest request)
    {
        var validation = ScheduleCalculator.Validate(request.Windows);
        if (!validation.IsValid)
            throw DomainException.Validation(string.Join("；", validation.Errors));

        var aiValidation = ScheduleCalculator.Validate(request.AiWindows);
        if (!aiValidation.IsValid)
            throw DomainException.Validation("AI 執行窗口驗證失敗：" + string.Join("；", aiValidation.Errors));

        if (request.AiConcurrency < 1 || request.AiConcurrency > 8)
            throw DomainException.Validation("AI 分析併發數必須在 1 到 8 之間。");

        var saved = _optionsStore.Update(o =>
        {
            if (request.Enabled && !o.Enabled) o.EnabledAt = DateTime.Now;
            o.Enabled = request.Enabled;
            o.Windows = request.Windows;
            o.DebugDump = request.DebugDump;
            o.LocalAnalysisEnabled = request.LocalAnalysisEnabled;
            o.AutoCatchUp = request.AutoCatchUp;
            o.AiWindows = request.AiWindows;
            o.AiConcurrency = Math.Clamp(request.AiConcurrency, 1, 8);
            o.UpdatedByAccount = _currentUser.Account;
        });

        _audit.Record(
            action: AuditActions.ScheduleOptionsUpdate,
            summary: $"更新排程設定：{(saved.Enabled ? "已啟用" : "未啟用")}、{saved.Windows.Count} 個執行窗口" +
                     (saved.DebugDump ? "，AI 診斷傾印開啟中" : "") +
                     (saved.LocalAnalysisEnabled ? "" : "，本機分析已停用") +
                     (saved.AutoCatchUp ? "" : "，錯過窗口不自動補跑") +
                     $"，AI 分析：{saved.AiWindows.Count} 個背景補跑窗口、併發 {saved.AiConcurrency}",
            targetKind: "schedule",
            detail: new
            {
                saved.Enabled,
                saved.Windows,
                saved.DebugDump,
                saved.LocalAnalysisEnabled,
                saved.AutoCatchUp,
                saved.AiWindows,
                saved.AiConcurrency
            });

        return ApiResponse<ScheduleOptionsDto>.Ok(ToDto(saved));
    }

    [HttpGet("status")]
    [Permission(Capability.DevMonitor, Capability.Maintain)]
    public ApiResponse<ScheduleStatusDto> GetStatus()
    {
        var s = _runState.Snapshot();
        var options = _optionsStore.Get();
        var systemSettings = _settingsStore.Get();

        var lastOutcome = s.LastOutcome;
        var prtgPendingDays = new List<string>();
        string? prtgLastIssueDate = null;
        string? prtgLastIssueOutcome = null;
        string? prtgLastIssueNote = null;
        PrtgLastScheduledDayDto? prtgLastScheduledDay = null;
        int? prtgPendingDevices = null;

        // 單元測試以 scheduler: null! 建控制器（只測狀態欄位），與本控制器其他可省略相依同一慣例；正式 DI 一定有值
        if (!s.IsRunning && _scheduler is not null)
        {
            var (healthPending, healthLastIssue, healthLastScheduled, healthPendingDevices) = _scheduler.PrtgRunHealth();
            prtgPendingDevices = healthPendingDevices;
            if (healthLastScheduled is { } scheduled)
            {
                prtgLastScheduledDay = new PrtgLastScheduledDayDto
                {
                    Date = scheduled.Day.Date.ToString("yyyy-MM-dd"),
                    Outcome = scheduled.Day.Outcome,
                    Findings = scheduled.Day.Findings,
                    AttributedHosts = scheduled.Day.AttributedHosts,
                    RunId = scheduled.RunId
                };
            }
            prtgPendingDays = healthPending.Select(d => d.ToString("yyyy-MM-dd")).ToList();
            if (healthLastIssue != null)
            {
                prtgLastIssueDate = healthLastIssue.Date.ToString("yyyy-MM-dd");
                prtgLastIssueOutcome = healthLastIssue.Outcome;
                prtgLastIssueNote = healthLastIssue.Note;
            }
        }

        return ApiResponse<ScheduleStatusDto>.Ok(new ScheduleStatusDto
        {
            IsRunning = s.IsRunning,
            TriggerText = TriggerText(s.Trigger),
            StartedAt = s.StartedAt,
            CatchUpDeadline = s.CatchUpDeadline,
            WindowEnd = s.WindowEnd,
            WindowNote = s.WindowNote,
            LatestMessage = s.LatestMessage,
            ProgressPhase = s.ProgressPhase,
            ProgressDone = s.ProgressDone,
            ProgressTotal = s.ProgressTotal,
            LocalProgressPhase = s.LocalProgressPhase,
            LocalProgressDone = s.LocalProgressDone,
            LocalProgressTotal = s.LocalProgressTotal,
            PrtgProgressPhase = s.PrtgProgressPhase,
            PrtgProgressDone = s.PrtgProgressDone,
            PrtgProgressTotal = s.PrtgProgressTotal,
            PrtgDayCount = s.PrtgDayCount,
            PrtgDayIndex = s.PrtgDayIndex,
            SkippedScheduleAt = s.SkippedScheduleAt,
            LocalCompleted = s.LocalCompleted,
            NetiqCompleted = s.NetiqCompleted,
            PrtgCompleted = s.PrtgCompleted,
            PausedReason = s.PausedReason,
            PrtgPausedCount = s.PrtgPausedCount,
            PrtgResumeAt = s.PrtgResumeAt,
            PrtgHaltedPending = s.PrtgHaltedPending,
            PrtgPendingDevices = prtgPendingDevices,
            CanStop = s.IsRunning,
            ScheduleEnabled = options.Enabled,
            NextTriggerTime = options.Enabled ? ScheduleCalculator.NextTriggerTime(DateTime.Now, options.Windows) : null,
            PrtgEnabled = systemSettings.PrtgEnabled,
            PrtgCredentialState = PrtgClientFactory.CredentialState(systemSettings).ToWire(),
            PrtgValueFetchScope = PrtgValueFetchScope.Normalize(systemSettings.PrtgValueFetchScope),
            PrtgFetchStrategy = PrtgFetchStrategy.Normalize(systemSettings.PrtgFetchStrategy),
            PrtgBackfillDays = Math.Clamp(systemSettings.PrtgBackfillDays, 1, 365),
            PrtgPendingDays = prtgPendingDays,
            PrtgLastIssueDate = prtgLastIssueDate,
            PrtgLastIssueOutcome = prtgLastIssueOutcome,
            PrtgLastIssueNote = prtgLastIssueNote,
            PrtgLastScheduledDay = prtgLastScheduledDay,
            PrtgBackfillWaiting = _scheduler?.PrtgBackfillWaiting ?? false,
            LastRunSuccess = lastOutcome?.Success,
            LastRunMessage = lastOutcome?.Message,
            LastRunTriggerText = lastOutcome != null ? TriggerText(lastOutcome.Trigger) : null,
            LastRunEndedAt = lastOutcome?.EndedAt,
            LastRunBatchRunId = lastOutcome?.BatchRunId,
            NetiqHostDayTiming = NetiqHostDayTimingDto.FromSnapshot(_hostDayTiming?.Read())
        });
    }

    /// <summary>執行前預覽：這個範圍實際會涵蓋幾台主機（docs/archive/WEB-SCHEDULER-PLAN.md §1.4.4）</summary>
    [HttpGet("run-preview")]
    [Permission(Capability.Maintain)]
    public ApiResponse<RunPreviewDto> RunPreview(
        [FromQuery] string scope, [FromQuery] string? segment, [FromQuery] long? hostId,
        [FromQuery] bool onlyMissingOrFailed = false, [FromQuery] int? backfillDays = null,
        [FromQuery] string[]? hostNames = null)
    {
        var (_, hostIds, includesLocal) = ResolveScope(scope, segment, hostId, hostNames);
        var aiDisabled = !(_webAi?.Available ?? true);

        if (!onlyMissingOrFailed)
        {
            // 重新分析會刪資料，視窗要寫出起訖日。天數留空時兩路預設不同（NetIQ 用維護頁的回望天數、本機用趨勢窗口），
            // 取法與分析流程共用 EffectiveLookback
            var limit = NetiqOptions.GetEffectiveBackfillDaysLimit(_settingsStore.Get().RetentionDays);
            // 小於 1 的天數送不出去，預覽照補跑分支當 1 天，不寫出起日晚於迄日的範圍
            int? requested = backfillDays is { } asked ? Math.Max(asked, 1) : null;
            int Days(int fallback) => AnalysisOrchestrator.EffectiveLookback(requested, fallback, isCatchUp: false, limit);
            string From(int days) => DateTime.Today.AddDays(-days).ToString("yyyy-MM-dd");
            int? netiqDays = hostIds is { Count: > 0 } ? Math.Min(Days(_netiqStore?.Get().BackfillDays ?? 1), limit) : null;
            int? localDays = includesLocal ? Days(AnalysisOrchestrator.TrendWindowDays) : null;
            return ApiResponse<RunPreviewDto>.Ok(new RunPreviewDto
            {
                HostCount = (hostIds?.Count ?? 0) + (includesLocal ? 1 : 0),
                AiDisabled = aiDisabled,
                RerunFrom = netiqDays is { } n ? From(n) : null,
                RerunDays = netiqDays,
                LocalRerunFrom = localDays is { } l ? From(l) : null,
                LocalRerunDays = localDays,
                RerunTo = DateTime.Today.AddDays(-1).ToString("yyyy-MM-dd")
            });
        }

        var useAi = !aiDisabled;
        var effectiveLimit = NetiqOptions.GetEffectiveBackfillDaysLimit(_settingsStore.Get().RetentionDays);
        var defaultBackfill = _netiqStore?.Get().BackfillDays ?? 1;
        var lookback = Math.Clamp(backfillDays ?? defaultBackfill, 1, effectiveLimit);
        var from = DateTime.Today.AddDays(-lookback);
        var to = DateTime.Today.AddDays(-1);
        // 走日層級輕量查詢：這裡只需要主機／日期／風險等級／AI 狀態／資料來源，
        // 不讀問題子表（QueryLightweight 連每筆紀錄的問題列都載入，三千台 × 14 天在預覽這種互動路徑上代價過高）
        // 只有 PRTG finding 的主機日仍是待日誌分析的缺日，不算進「回望窗口已有紀錄」
        var recentRecords = _records.QueryDayStatusLightweight(new RecordQueryFilter { From = from, To = to })
            .Where(r => r.LogSource != AnalysisLogSource.Prtg).ToList();

        HashSet<long> retryAttemptHostIds = new();
        if (_storageBackend != null && hostIds is { Count: > 0 })
        {
            try
            {
                var latestAttempts = NetiqSourceAttempt.ReadLatest(_storageBackend, from, to);
                if (latestAttempts.Values.Any(attempt => attempt.Status == NetiqAttemptStatus.Unknown))
                    throw new DomainException(ApiErrorCodes.NetiqAttemptLedgerInvalid,
                        "NetIQ 最近執行狀態資料不完整，無法準確預覽補跑範圍；請先檢查執行狀態或聯絡管理員。");

                retryAttemptHostIds = latestAttempts.Values
                    .Where(attempt => NetiqAttemptStatus.LedgerNeedsRetry(attempt.Status))
                    .Select(attempt => attempt.HostId)
                    .ToHashSet();
            }
            catch (InvalidDataException)
            {
                throw new DomainException(ApiErrorCodes.NetiqAttemptLedgerInvalid,
                    "NetIQ 最近執行狀態資料損毀或超出可檢查範圍，無法準確預覽補跑範圍；請檢查執行狀態或聯絡管理員。");
            }
        }

        var count = 0;

        if (hostIds is { Count: > 0 })
        {
            var recordsByHost = recentRecords.Where(r => r.HostId != 0).GroupBy(r => r.HostId).ToDictionary(g => g.Key, g => g.ToList());
            foreach (var id in hostIds)
            {
                // 「該主機在回望窗口內的紀錄筆數不足＝有缺日」語意保留
                if (retryAttemptHostIds.Contains(id) || !recordsByHost.TryGetValue(id, out var hostRecords) || hostRecords.Count < lookback ||
                    hostRecords.Any(r => HostDayPostProcessor.NeedsBackfill(r, useAi)))
                {
                    count++;
                }
            }
        }

        if (includesLocal)
        {
            var localHostName = Environment.MachineName;
            var localRecords = recentRecords.Where(r => string.Equals(r.Host, localHostName, StringComparison.OrdinalIgnoreCase)).ToList();
            if (localRecords.Count < lookback || localRecords.Any(r => HostDayPostProcessor.NeedsBackfill(r, useAi)))
            {
                count++;
            }
        }

        return ApiResponse<RunPreviewDto>.Ok(new RunPreviewDto
        {
            HostCount = count,
            AiDisabled = aiDisabled
        });
    }

    /// <summary>回望天數的有效上限驗證：超過目前保留天數回 400，不靜默 clamp。
    /// 抽成靜態方法讓測試能單獨驗證邊界，不必為了建構整個 controller 而在正式碼塞遷就替身的分支</summary>
    internal static void ValidateBackfillDays(int? backfillDays, int retentionDays)
    {
        if (backfillDays is not { } days) return;
        var effectiveLimit = NetiqOptions.GetEffectiveBackfillDaysLimit(retentionDays);
        if (days > effectiveLimit)
        {
            throw DomainException.Validation(
                $"回望天數（{days} 天）不可超過歷史資料保留天數（{effectiveLimit} 天），超過保留天數的回補資料會在下次清理時被刪除。");
        }
    }

    [HttpPost("run")]
    [Permission(Capability.Maintain)]
    public async Task<ApiResponse<TriggerRunResultDto>> Run([FromBody] TriggerRunRequest request)
    {
        ValidateBackfillDays(request.BackfillDays, _settingsStore.Get().RetentionDays);

        if (request.RerunMode != RerunMode.None)
        {
            // 兩者是同一個下拉選單的四個值，不該同時成立：OnlyMissingOrFailed 是模式 None 的語意，
            // 同時給等於要求「只補缺日」又要求「重跑既有日」，行為未定義——擋掉而不是猜使用者想要哪個
            if (request.OnlyMissingOrFailed)
                throw DomainException.Validation("「只補跑失敗或未執行」與重新分析模式不能同時指定。");

        }

        var (runScope, hostIds, _) = ResolveScope(request.Scope, request.Segment, request.HostId, request.HostNames);
        if (runScope == RunScope.NetiqHosts && (hostIds == null || hostIds.Count == 0))
            throw DomainException.Validation("找不到符合條件的主機，請確認網段或主機是否正確。");

        var runRequest = ToRunRequest(request, runScope, hostIds, _currentUser.Account, _settingsStore.Get());

        // 回望天數是缺漏補跑與重新分析共用的單一欄位（回饋三十四輪 C）；
        // 留空代表沿用 NetIQ 維護頁設定的回望天數
        var daysText = request.BackfillDays is { } d ? $"{d} 天" : "沿用設定天數";
        var rerunSummary = request.RerunMode != RerunMode.None
            ? $"，重新分析：{RerunModeText(request.RerunMode)}（{daysText}）"
            : "";

        _audit.Record(
            action: AuditActions.ScheduleManualRun,
            summary: $"手動觸發分析執行（範圍：{ScopeText(request.Scope)}" +
                     (request.Segment != null ? $"「{request.Segment}」" : "") +
                     (hostIds != null ? $"，涵蓋 {hostIds.Count} 台主機" : "") +
                     (request.OnlyMissingOrFailed ? "，僅補跑失敗或未執行" : "") +
                     rerunSummary +
                     (runRequest.PrtgBackfillDays > 0 ? $"，接續補 PRTG 數值 {runRequest.PrtgBackfillDays} 天" : "") + "）",
            targetKind: "schedule",
            detail: new
            {
                request.Scope,
                request.Segment,
                request.HostId,
                request.HostNames,
                request.BackfillDays,
                request.OnlyMissingOrFailed,
                request.RerunMode,
                request.IncludePrtgValues
            });

        var started = await _scheduler.TriggerRunAsync(runRequest);
        return ApiResponse<TriggerRunResultDto>.Ok(new TriggerRunResultDto
        {
            Started = started,
            Message = started ? "已開始執行。" : "目前已有其他執行進行中，請稍後再試（不會排隊）。"
        });
    }

    /// <summary>
    /// 手動觸發請求 → 執行請求的欄位對應。抽成獨立函式是為了讓「欄位有沒有全部帶到」測得到——
    /// 同型的漏抄曾讓 <see cref="RunRequest.OnlyMissingOrFailed"/> 靜默失效（API 設了、稽核也印了、
    /// 執行端收不到）。新增 <see cref="TriggerRunRequest"/> 欄位時必須同步這裡。
    /// </summary>
    /// <param name="settings">決定「一併補 PRTG 數值」是否生效：PRTG 已啟用、取數策略為保守、回望天數 &gt; 1。</param>
    internal static RunRequest ToRunRequest(
        TriggerRunRequest request, RunScope runScope, IReadOnlyList<long>? hostIds, string account, SystemSettings settings) => new()
    {
        Scope = runScope,
        HostIds = hostIds,
        BackfillOverride = request.BackfillDays,
        OnlyMissingOrFailed = request.OnlyMissingOrFailed,
        RerunMode = request.RerunMode,
        Trigger = $"manual:{account}",
        // 激進策略本來就逐顆取數值，不需接續；回望 1 天（只有昨天）交給快照與觸發式取數
        PrtgBackfillDays = request.IncludePrtgValues && settings.PrtgEnabled &&
                           PrtgFetchStrategy.Normalize(settings.PrtgFetchStrategy) == PrtgFetchStrategy.Conservative &&
                           request.BackfillDays is int days && days > 1
            ? days
            : 0
    };

    [HttpPost("cancel")]
    [Permission(Capability.Maintain)]
    public ApiResponse Cancel()
    {
        // 沒有可停止的對象是狀態衝突而非輸入錯誤——與 PRTG 停止端點同一種語意，一律 409。
        if (!_runState.TryCancel())
            throw DomainException.Conflict("目前沒有正在執行的分析。");

        _audit.Record(action: AuditActions.ScheduleManualCancel, summary: "手動停止進行中的執行（優雅停止，停在主機日邊界）", targetKind: "schedule");
        return ApiResponse.Ok();
    }

    /// <summary>
    /// scope=all/segment/host 解析成 orchestrator 看得懂的 RunScope＋主機清單。
    /// 網段解析與比對複用 <see cref="CidrMatcher"/>（與 NetIQ 匯入精靈同一套，不寫第二份）；
    /// 主機清單複用 <see cref="HostListSelection"/>（與 NetIQ 機房分析同一份
    /// 「實際會被查詢」語意，網段找不到符合的主機不會被靜默吞掉；Windows／Linux 主機皆涵蓋在內，
    /// docs/archive/FEEDBACK-12-PLAN.md §4B——Linux 取數上線後這裡不再需要另外分開處理）。
    /// </summary>
    private (RunScope Scope, List<long>? HostIds, bool IncludesLocal) ResolveScope(string scope, string? segment, long? hostId, IReadOnlyList<string>? hostNames = null)
    {
        switch (scope)
        {
            case "all":
                var allTargets = HostListSelection.FromStore(_hosts, _sentinels);
                var allFlat = allTargets.ByServer.Values.SelectMany(v => v).ToList();
                // 本機分析停用時（回饋十八輪批次D），全部主機的範圍不再涵蓋本機——預覽台數與
                // 執行監控要如實反映，不能讓使用者以為本機也在這次執行內
                return (RunScope.Full, allFlat.Select(t => t.HostId).ToList(),
                    _optionsStore.Get().LocalAnalysisEnabled && !LocalHostPolicy.IsDisabled(_hosts.GetAll(), Environment.MachineName));

            case "segment":
                return (RunScope.NetiqHosts, ResolveSegmentHostIds(segment, _hosts, _sentinels), false);

            case "host":
                if (hostId is not { } id) throw DomainException.Validation("請指定要更新的主機。");
                var host = _hosts.Get(id) ?? throw DomainException.NotFound("找不到這台主機。");
                if (host.Source == "local")
                {
                    if (!_optionsStore.Get().LocalAnalysisEnabled)
                        throw DomainException.Validation("本機分析已停用，請先於排程作業頁啟用「分析本機主機」。");
                    if (!host.Active)
                        throw DomainException.Validation("這台本機主機已在主機清單停用，不會分析本機日誌。");
                    return (RunScope.LocalOnly, null, true);
                }

                // 確認目前真的在會被查詢的清單內（Pollable，Windows／Linux 皆同一套判準），
                // 不然「1 台」的預覽會是假象——停用／待歸屬／IP 衝突／所屬 Sentinel 停用的主機
                // 實際執行時會被 orchestrator 濾掉、靜默變成 0 台，跟「不靜默少幾台」原則相悖，
                // 這裡先擋下並給出明確理由
                var pollableIds = HostListSelection.FromStore(_hosts, _sentinels)
                    .ByServer.Values.SelectMany(v => v).Select(t => t.HostId).ToHashSet();
                if (!pollableIds.Contains(id))
                    throw DomainException.Validation(
                        $"「{host.HostName}」目前不會被查詢（可能已停用、待歸屬 Sentinel、IP 衝突，" +
                        "或所屬 Sentinel 已停用），請至主機頁確認狀態後再試。");

                return (RunScope.NetiqHosts, new List<long> { id }, false);

            case "hosts":
                // 執行總表「補跑這些主機」帶入的主機名單：只取目前會被查詢的 NetIQ 主機（與 all／segment 同一份清單），
                // 名單裡已不會被查詢或不存在的主機明說，不靜默少幾台
                var names = (hostNames ?? Array.Empty<string>())
                    .Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (names.Count == 0) throw DomainException.Validation("請指定要補跑的主機。");
                if (names.Count > RunMonitorService.MaxRerunHostNames)
                    throw DomainException.Validation($"一次最多指定 {RunMonitorService.MaxRerunHostNames} 台主機，請改用全部主機並勾選只補跑失敗或未執行。");
                var pollable = HostListSelection.FromStore(_hosts, _sentinels).ByServer.Values.SelectMany(v => v).ToList();
                var byName = pollable.GroupBy(t => t.HostName, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First().HostId, StringComparer.OrdinalIgnoreCase);
                var missing = names.Where(n => !byName.ContainsKey(n)).ToList();
                if (missing.Count > 0)
                    throw DomainException.Validation(
                        $"有 {missing.Count} 台主機目前不會被查詢（可能已停用、待歸屬 Sentinel，或不是 NetIQ 主機）：" +
                        string.Join("、", missing.Take(5)) + (missing.Count > 5 ? " 等" : "") + "。請重新整理執行總表後再試。");
                return (RunScope.NetiqHosts, names.Select(n => byName[n]).Distinct().ToList(), false);

            default:
                throw DomainException.Validation($"範圍「{scope}」不合法，僅接受 all/segment/host/hosts。");
        }
    }

    /// <summary>
    /// 網段範圍 → 會被查詢的 NetIQ 主機 HostId（立即執行與 PRTG 數值估算端點共用）。
    /// </summary>
    internal static List<long> ResolveSegmentHostIds(string? segment, IHostStore hosts, ISentinelStore sentinels)
    {
        if (string.IsNullOrWhiteSpace(segment))
            throw DomainException.Validation("請輸入要執行的網段。");

        // 輸入語法與 NetIQ 匯入精靈一致（前綴 192.168.0 或 CIDR 192.168.0.0/24），
        // 共用同一份 NormalizeSubnetPrefix；比對主機清單改用 CidrMatcher（同一套邏輯的
        // 另一個消費端——精靈用正規化後的前綴組 Sentinel 查詢字串，這裡組本地萬用字元比對）
        string normalizedPrefix;
        try
        {
            normalizedPrefix = SentinelQueryBuilder.NormalizeSubnetPrefix(segment);
        }
        catch (SubnetPrefixFormatException ex)
        {
            throw DomainException.Validation(ex.Message);
        }
        var range = CidrMatcher.Parse($"{normalizedPrefix}.*")!;

        return HostListSelection.FromStore(hosts, sentinels).ByServer.Values
            .SelectMany(v => v)
            .Where(t => CidrMatcher.Matches(range, t.IpAddress))
            .Select(t => t.HostId)
            .ToList();
    }

    private static string ScopeText(string scope) => scope switch
    {
        "all" => "全部主機",
        "segment" => "網段",
        "host" => "單一主機",
        "hosts" => "指定主機",
        _ => scope
    };

    /// <summary>觸發者文字：與 /api/run-activity 共用同一份判定（回饋四十五輪批次A3）</summary>
    private string TriggerText(string? trigger) =>
        trigger is null ? "閒置" : RunTriggerText.Of(trigger, _userDisplayNames, _users);

    private static string RerunModeText(RerunMode mode) => mode switch
    {
        RerunMode.Unhandled => "未處理",
        RerunMode.UnhandledAndAssigned => "未處理與處理中",
        RerunMode.All => "全部",
        _ => "不重跑"
    };

    /// <summary>退避中（idleReason 為 backoff）才帶重試時間，其餘為 null</summary>
    internal static DateTime? MapNextRetryAt(string? idleReason, DateTime? backoffUntil) =>
        idleReason == AiIdleReasons.Backoff ? backoffUntil : null;

    /// <summary>AI 排程狀態查詢（是否執行中、本輪已處理／目標數、待補總數、最後訊息）</summary>
    [HttpGet("ai-status")]
    [Permission(Capability.DevMonitor, Capability.Maintain)]
    public ApiResponse<AiScheduleStatusDto> GetAiStatus()
    {
        var options = _optionsStore.Get();
        var snapshot = _aiRunState.Snapshot();
        var lastOutcome = snapshot.LastOutcome;
        var pendingTotal = _aiRunState.GetPendingAiCount(() => _records.CountPendingAi());
        var idleReason = snapshot.IsRunning ? null
            : _aiScheduler is not null ? _aiScheduler.CurrentIdleReason(() => pendingTotal) : snapshot.IdleReason;

        return ApiResponse<AiScheduleStatusDto>.Ok(new AiScheduleStatusDto
        {
            IsRunning = snapshot.IsRunning,
            TriggerText = TriggerText(snapshot.Trigger),
            StartedAt = snapshot.StartedAt,
            CompletedAt = snapshot.CompletedAt,
            LatestMessage = snapshot.LatestMessage,
            ProgressPhase = snapshot.IsRunning ? "netiq-ai" : null,
            ProgressDone = snapshot.ProgressDone,
            ProgressTotal = snapshot.ProgressTotal,
            PendingTotal = pendingTotal,
            UnitText = "件",
            CanStop = snapshot.IsRunning,
            // 讀取當下即時判定；單元測試以 aiScheduler: null! 建控制器時退回上一輪輪詢記下的值（同 GetStatus 的 _scheduler 慣例）
            IdleReason = idleReason,
            NextRetryAt = MapNextRetryAt(idleReason, _aiScheduler?.CurrentBackoffUntil()),
            AiConcurrency = options.AiConcurrency,
            // 「下一個背景補跑窗口」——AI 本身一律啟用，這個時間只說明積壓什麼時候會被消化。
            // 已經在窗口內時為 null（不必說「下一次」，它現在就會跑）。
            NextTriggerTime = ScheduleCalculator.IsWithinAnyWindow(DateTime.Now, options.AiWindows)
                ? null
                : ScheduleCalculator.NextTriggerTime(DateTime.Now, options.AiWindows),
            AiWindowConfigured = ScheduleCalculator.HasAnyWindow(options.AiWindows),
            LastRunSuccess = lastOutcome?.Success,
            LastRunMessage = lastOutcome?.Message,
            LastRunTriggerText = lastOutcome != null ? TriggerText(lastOutcome.Trigger) : null,
            LastRunEndedAt = lastOutcome?.EndedAt
        });
    }

    /// <summary>手動立即執行 AI 分析（可指定是否強制重新分析）</summary>
    [HttpPost("ai-run")]
    [Permission(Capability.Maintain)]
    public async Task<ApiResponse<TriggerRunResultDto>> RunAi([FromBody] TriggerAiRunRequest? request)
    {
        var force = request?.ForceRerun ?? false;

        // 取數執行中不放行手動 AI：那一輪會被 AI 的資料完整性閘門擋掉而空跑，
        // 「強制重新分析」更會在資料還沒到齊時整批重標重跑。取數本身會在 PRTG finding 就緒時
        // 以 fetch-followup 內部觸發 AI，所以守門只放在 controller，不下沉到 service。
        if (_runState.IsRunning)
            throw DomainException.Conflict("取數執行中，AI 分析會自動跟隨取數進度；請等它結束後再手動補跑。");

        // AI 服務不可用時直接擋下（判定沿用本檔既有語意：_webAi 為 null 視為可用、不擋）。
        if (!(_webAi?.Available ?? true))
            throw DomainException.Validation("AI 服務尚未設定或無法使用，請先到系統設定頁完成 AI 設定後再執行分析。");

        _audit.Record(
            action: AuditActions.ScheduleManualRun,
            summary: $"手動觸發 AI 分析執行（{(force ? "強制重新分析全部紀錄" : "補跑待補紀錄")}）",
            targetKind: "schedule",
            detail: new { forceRerun = force });

        var started = await _aiScheduler.TriggerRunAsync(force, $"manual:{_currentUser.Account}");
        return ApiResponse<TriggerRunResultDto>.Ok(new TriggerRunResultDto
        {
            Started = started,
            Message = started ? "已開始執行。" : "目前已有其他 AI 執行進行中，請稍後再試（不會排隊）。"
        });
    }

    /// <summary>停止進行中的 AI 分析（優雅停止，停在單筆邊界）</summary>
    [HttpPost("ai-cancel")]
    [Permission(Capability.Maintain)]
    public ApiResponse CancelAi()
    {
        // 同上：沒有可停止的對象回 409。
        if (!_aiRunState.TryCancel())
            throw DomainException.Conflict("目前沒有可停止的 AI 分析執行（可能已結束或已在停止中）。");

        _audit.Record(
            action: AuditActions.ScheduleManualCancel,
            summary: "手動停止進行中的 AI 分析（優雅停止，停在單筆邊界）",
            targetKind: "schedule");

        return ApiResponse.Ok();
    }

    private ScheduleOptionsDto ToDto(ScheduleOptions options) => new()
    {
        Enabled = options.Enabled,
        Windows = options.Windows,
        DebugDump = options.DebugDump,
        LocalAnalysisEnabled = options.LocalAnalysisEnabled,
        AutoCatchUp = options.AutoCatchUp,
        AiWindows = options.AiWindows,
        AiConcurrency = options.AiConcurrency,
        NextAiTriggerTime = ScheduleCalculator.IsWithinAnyWindow(DateTime.Now, options.AiWindows)
            ? null
            : ScheduleCalculator.NextTriggerTime(DateTime.Now, options.AiWindows),
        AiWindowConfigured = ScheduleCalculator.HasAnyWindow(options.AiWindows),
        UpdatedAt = options.UpdatedAt,
        UpdatedByAccount = options.UpdatedByAccount,
        UpdatedByDisplayName = string.IsNullOrEmpty(options.UpdatedByAccount)
            ? null
            : (_users.FindByAccount(options.UpdatedByAccount) is { } user ? _userDisplayNames.Of(user.DisplayName) : null),
        NextTriggerTime = options.Enabled ? ScheduleCalculator.NextTriggerTime(DateTime.Now, options.Windows) : null,
        MaxBackfillDays = NetiqOptions.GetEffectiveBackfillDaysLimit(_settingsStore.Get().RetentionDays),
        HasNetiqHosts = NetiqHostList.Listed(_hosts.GetAll()).Any()
    };
}
