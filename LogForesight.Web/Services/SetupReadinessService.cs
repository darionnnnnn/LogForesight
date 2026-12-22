using System.Collections.Frozen;
using LogForesight.Core.Models;
using LogForesight.Core.Persistence;
using LogForesight.Web.Configuration;
using LogForesight.Web.Models.Dto;

namespace LogForesight.Web.Services;

/// <summary>
/// 首次啟動精靈的就緒度判定（「/setup」頁，十一步）：把 /api/health/detail 已有的
/// 部分狀態（儲存體）與其餘散落各處的設定狀態彙整成一份 checklist，一眼看出「還缺什麼」。
///
/// **與 /api/health/detail 刻意分開**：那支 API 回答「現在健康嗎」（六大塊，含慢操作／
/// 遷移進度等維運訊號），這支回答「設好了嗎」（十一個一次性設定步驟），關注點不同，硬併會讓
/// health/detail 更難用（那支已經 90% 內容沒有 UI 消費）。
///
/// 混合制：「完成」全部自動判定（讀現成 store，不新增探測邏輯），「跳過」由使用者手動決定
/// （見 <see cref="SetupWizardStateStore"/>）。步驟清單本身**不含規則版本**——規則庫由
/// RuleBootstrapper 啟動時自動就緒，使用者無事可做，列了只會困惑。
/// </summary>
public class SetupReadinessService
{
    private readonly HealthService _health;
    private readonly IdentityService _identity;
    private readonly ISystemSettingsStore _settings;
    private readonly ISentinelStore _sentinels;
    private readonly IHostStore _hosts;
    private readonly IGroupAccessStore _groupAccess;
    private readonly IUserGroupStore _userGroups;
    private readonly ScheduleOptionsStore _scheduleOptions;
    private readonly SetupWizardStateStore _state;
    private readonly WebAppSettings _webSettings;
    private readonly PrtgStructureSyncStatusStore _prtgSyncStatus;
    private readonly IAiProbeService _aiProbe;
    private readonly DispatchReadinessService _dispatch;

    public SetupReadinessService(
        HealthService health,
        IdentityService identity,
        ISystemSettingsStore settings,
        ISentinelStore sentinels,
        IHostStore hosts,
        IGroupAccessStore groupAccess,
        IUserGroupStore userGroups,
        ScheduleOptionsStore scheduleOptions,
        SetupWizardStateStore state,
        WebAppSettings webSettings,
        PrtgStructureSyncStatusStore prtgSyncStatus,
        IAiProbeService aiProbe,
        DispatchReadinessService dispatch)
    {
        _health = health;
        _identity = identity;
        _settings = settings;
        _sentinels = sentinels;
        _hosts = hosts;
        _groupAccess = groupAccess;
        _userGroups = userGroups;
        _scheduleOptions = scheduleOptions;
        _state = state;
        _webSettings = webSettings;
        _prtgSyncStatus = prtgSyncStatus;
        _aiProbe = aiProbe ?? throw new ArgumentNullException(nameof(aiProbe));
        _dispatch = dispatch;
    }

    public Task<AiProbeResult> RefreshProbeAsync(CancellationToken ct = default) =>
        _aiProbe.RefreshAsync(ct);

    /// <summary>狀態端點用：在背景更新 AI 探測，不等待（狀態讀的是上次探測結果）。</summary>
    public void RequestBackgroundProbe() => _aiProbe.RefreshInBackground();

    /// <summary>明確的同步探測（精靈「儲存並測試」、設定頁「測試連線」）：重新探一次並回這次的結果。</summary>
    public Task<AiProbeResult> ProbeNowAsync(CancellationToken ct = default) => _aiProbe.ProbeNowAsync(ct);

    private sealed record StepMetadata(
        string Id,
        string Title,
        string? TargetUrl,
        Func<WebAppSettings, bool> CanSkip,
        Func<SetupEvaluationContext, bool> IsDone,
        Func<SetupEvaluationContext, string> DoneDetail,
        Func<SetupEvaluationContext, string> NotDoneDetail);

    private sealed class SetupEvaluationContext
    {
        public required bool StorageOk { get; init; }
        public required bool AdConfigured { get; init; }
        public required bool HasAdmins { get; init; }
        public required bool HasDeptGroups { get; init; }
        public required bool HasNetiqHosts { get; init; }
        public required bool HasAuthorization { get; init; }
        public required bool PrtgConfigured { get; init; }
        public required bool MailConfigured { get; init; }
        public required string MailDetail { get; init; }
        public required bool AiConfigured { get; init; }
        /// <summary>尚無探測結果（<see cref="AiProbeStatus.NotProbed"/>）：AI 步驟是「檢查中」，不是「未完成」</summary>
        public required bool AiChecking { get; init; }
        public required string AiProbeDetail { get; init; }
        public required bool LegacyAiConfigured { get; init; }
        public required bool ScheduleEnabled { get; init; }
        public required bool ScheduleConfigured { get; init; }

        /// <summary>
        /// 派工條件中不通過的項目。延後到真的要判定才算：它要建候選人快照（查進行中的單、算每人看得到的主機），
        /// 而狀態端點每次管理員開頁都會讀；已跳過這一步的站台不付這個成本。
        /// </summary>
        public required Lazy<List<DispatchReadinessItemDto>> DispatchMissing { get; init; }
    }

    /// <summary>步驟清單版本（<see cref="SetupWizardState.StepsVersion"/>）：加步驟時加一，並在 <see cref="MigrateSteps"/> 處理既有站台。</summary>
    private const int CurrentStepsVersion = 3;

    private const string DispatchStepId = "dispatch";

    /// <summary>「處理人員與派工」的完成條件：<see cref="DispatchReadinessService"/> 的這三項都通過，而且不是每台主機都沒有群組
    /// （全部未分組時沒有主機群組可判定，「主機群組都有派工池看得到」會成立，但派工池其實一台都看不到）。</summary>
    private static readonly FrozenSet<string> DispatchItemIds =
        new[] { "no-pool", "host-group-no-pool", "auto-dispatch-off" }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly IReadOnlyList<StepMetadata> StepDefinitions = new[]
    {
        new StepMetadata("storage", "儲存體", null,
            _ => false,
            ctx => ctx.StorageOk,
            _ => "資料庫連線正常。", _ => "資料庫目前無法連線，請檢查連線設定。"),

        new StepMetadata("ad", "AD 驗證", "/admin/settings#ad",
            s => string.Equals(s.Auth?.Provider, "Stub", StringComparison.OrdinalIgnoreCase),
            ctx => ctx.AdConfigured,
            _ => "AD 驗證已啟用並設定伺服器。", _ => "尚未啟用 AD 驗證或未設定伺服器位址。"),

        new StepMetadata("admin-account", "管理員帳號", "/admin/users",
            _ => false,
            ctx => ctx.HasAdmins,
            _ => "已有啟用中的管理員帳號。", _ => "尚未指派任何管理員，請至「使用者」頁建立。"),

        new StepMetadata("dept-groups", "部門群組", "/admin/groups",
            _ => true,
            ctx => ctx.HasDeptGroups,
            _ => "已有啟用中的一般使用者部門群組。", _ => "尚未建立任何一般使用者部門群組，請至「群組與授權」建立。"),

        new StepMetadata("netiq", "NetIQ Sentinel 與主機", "/admin/netiq",
            _ => true,
            ctx => ctx.HasNetiqHosts,
            _ => "已有啟用中的 Sentinel 與可輪巡的 NetIQ 主機。", _ => "尚未設定 Sentinel 或沒有可輪巡的 NetIQ 主機。"),

        new StepMetadata("groups", "主機群組與授權", "/admin/groups",
            _ => true,
            ctx => ctx.HasAuthorization,
            _ => "已有部門群組授權或主機負責人設定。", _ => "尚未設定任何部門群組授權或主機負責人——一般使用者將看不到任何主機。"),

        new StepMetadata("prtg", "PRTG 整合", "/admin/prtg",
            _ => true,
            ctx => ctx.PrtgConfigured,
            _ => "PRTG 監控已啟用且結構同步正常。", _ => "PRTG 監控尚未啟用、未完成同步或尚無主機對應成功。"),

        new StepMetadata("mail", "郵件通知", "/admin/settings#mail",
            _ => true,
            ctx => ctx.MailConfigured,
            _ => "郵件通知已啟用，SMTP 伺服器、觸發項目與收件人皆已就緒。", ctx => ctx.MailDetail),

        new StepMetadata("ai", "AI 服務", "/admin/settings#ai",
            _ => true,
            ctx => ctx.AiConfigured,
            _ => "AI 服務連線測試成功，可正常提供白話摘要。", ctx => ctx.AiProbeDetail),

        new StepMetadata("schedule", "排程啟用", "/runs#settings",
            _ => true,
            ctx => ctx.ScheduleConfigured,
            _ => "排程已啟用且設有執行窗口，將自動定時執行分析。", _ => "排程尚未啟用或未設定執行窗口，僅能於「排程作業」頁手動立即執行。"),

        // 沒有單一目標頁：缺的每一項各帶自己的說明與連結（SetupStepDto.Missing）
        new StepMetadata(DispatchStepId, "處理人員與派工", null,
            _ => true,
            ctx => ctx.DispatchMissing.Value.Count == 0,
            _ => "有可接單的處理人、主機群組都有人看得到，夜間分析後會自動派工。",
            ctx => $"還沒達成：{string.Join("、", ctx.DispatchMissing.Value.Select(i => i.Title))}。")
    };

    private static readonly Dictionary<string, StepMetadata> StepDefinitionsById =
        StepDefinitions.ToDictionary(s => s.Id);

    private static readonly HashSet<string> OldSevenStepIds = new()
    {
        "storage", "admin-account", "mail", "ai", "netiq", "groups", "schedule"
    };

    private static readonly string[] NewThreeStepIds = new[]
    {
        "ad", "dept-groups", "prtg"
    };

    public SetupStatusDto GetStatus()
    {
        var state = _state.Get();
        var evalCtx = BuildEvaluationContext();

        if (state.StepsVersion < CurrentStepsVersion)
        {
            MigrateSteps(state, evalCtx);
            state = _state.Get();
        }

        var steps = StepDefinitions.Select(def =>
        {
            bool canSkip = def.CanSkip(_webSettings);
            bool skipped = canSkip && state.SkippedSteps.Contains(def.Id);
            // 派工步驟跳過後就不再判定（理由見 DispatchMissing）；其餘步驟跳過後做完了仍顯示已完成
            bool dispatchSkipped = skipped && def.Id == DispatchStepId;
            bool done = !dispatchSkipped && def.IsDone(evalCtx);
            bool checking = def.Id == "ai" && !done && evalCtx.AiChecking;
            return new SetupStepDto
            {
                Id = def.Id,
                Title = def.Title,
                Done = done,
                Skipped = skipped,
                CanSkip = canSkip,
                Detail = dispatchSkipped ? "已跳過，不檢查派工條件；要在這裡設定請取消跳過。"
                    : done ? def.DoneDetail(evalCtx) : def.NotDoneDetail(evalCtx),
                Missing = def.Id == DispatchStepId && !skipped ? evalCtx.DispatchMissing.Value : new(),
                Checking = checking,
                TargetUrl = def.TargetUrl
            };
        }).ToList();

        return new SetupStatusDto
        {
            Steps = steps,
            AllSettled = steps.All(s => s.Done || s.Skipped),
            Hidden = state.Hidden
        };
    }

    /// <summary>
    /// 步驟清單升級：精靈已完成或已隱藏的站台自動略過新增的步驟，不再跳出提示；做到一半的照常列出。
    /// 「已完成」以該站台當時的步驟清單判定。
    /// </summary>
    private void MigrateSteps(SetupWizardState state, SetupEvaluationContext evalCtx)
    {
        var isSevenSteps = state.StepsVersion < 2;
        var newStepIds = isSevenSteps ? NewThreeStepIds.Append(DispatchStepId) : new[] { DispatchStepId };
        var previousStepIds = isSevenSteps
            ? OldSevenStepIds
            : StepDefinitions.Select(d => d.Id).Where(id => id != DispatchStepId);

        // AI 以「設有位址」判定，不看探測：升級後第一次讀取時還沒有探測結果，看探測會把已完成的站台誤判成做到一半。
        // 七步版的排程只要求啟用，不要求執行窗口。
        bool WasSettled(string id)
        {
            var def = StepDefinitionsById[id];
            var done = id switch
            {
                "ai" => evalCtx.AiConfigured || evalCtx.LegacyAiConfigured,
                "schedule" when isSevenSteps => evalCtx.ScheduleEnabled,
                _ => def.IsDone(evalCtx)
            };
            return done || (def.CanSkip(_webSettings) && state.SkippedSteps.Contains(id));
        }

        // 派工步驟不論現在是否達成都略過：條件會隨暫停接單、關閉自動派工變動，不略過的話提示之後又會跳出來
        var toSkip = state.Hidden || previousStepIds.All(WasSettled)
            ? newStepIds.Where(id => id == DispatchStepId
                || (StepDefinitionsById[id].CanSkip(_webSettings) && !StepDefinitionsById[id].IsDone(evalCtx))).ToList()
            : new List<string>();

        _state.Update(s =>
        {
            s.StepsVersion = CurrentStepsVersion;
            s.SkippedSteps.UnionWith(toSkip);
        });
    }

    public void SetSkipped(string stepId, bool skipped)
    {
        if (!StepDefinitionsById.TryGetValue(stepId, out var def)) return;
        if (skipped && !def.CanSkip(_webSettings)) return;

        _state.Update(s =>
        {
            if (skipped) s.SkippedSteps.Add(stepId);
            else s.SkippedSteps.Remove(stepId);
        });
    }

    public void SetHidden(bool hidden) => _state.Update(s => s.Hidden = hidden);

    private SetupEvaluationContext BuildEvaluationContext()
    {
        var settings = _settings.Get();
        var allHosts = _hosts.GetAll();
        var activeHosts = allHosts.Count(h => h.Active && h.MergedInto == null);
        var scheduleOptions = _scheduleOptions.Get();
        var prtgSync = _prtgSyncStatus.GetOrNull();

        var (mailConfigured, mailDetail) = EvaluateMail(settings);
        var probe = _aiProbe.LatestResult;

        return new SetupEvaluationContext
        {
            StorageOk = _health.GetLiveness().StorageOk,
            AdConfigured = settings.AdAuthEnabled && settings.AdServers.Any(s => !string.IsNullOrWhiteSpace(s)),
            HasAdmins = !_identity.HasNoAdmins(),
            HasDeptGroups = _userGroups.GetAll().Any(g => g.Active && g.Role == UserRole.User),
            HasNetiqHosts = HasPollableNetiqHosts(allHosts),
            HasAuthorization = HasAnyAuthorization(allHosts),
            PrtgConfigured = settings.PrtgEnabled && prtgSync != null && prtgSync.Success && prtgSync.MapOk > 0,
            MailConfigured = mailConfigured,
            MailDetail = mailDetail,
            AiConfigured = probe.IsReady,
            AiChecking = probe.Status == AiProbeStatus.NotProbed,
            AiProbeDetail = probe.Detail,
            LegacyAiConfigured = !string.IsNullOrWhiteSpace(settings.AiBaseUrl),
            ScheduleEnabled = scheduleOptions.Enabled,
            ScheduleConfigured = scheduleOptions.Enabled && (scheduleOptions.Windows?.Count ?? 0) > 0,
            DispatchMissing = new(() => _dispatch.Evaluate().Items
                .Where(i => !i.Passed && (DispatchItemIds.Contains(i.Id) || (i.Id == "host-no-group" && i.Affected == activeHosts))).ToList())
        };
    }

    private static (bool Configured, string Detail) EvaluateMail(SystemSettings settings)
    {
        var mailEnabled = settings.MailEnabled;
        var hasSmtpServer = !string.IsNullOrWhiteSpace(settings.SmtpServer);
        var hasTriggers = SystemSettingsMailHelper.HasAnyTriggerEnabled(settings);
        var hasRecipients = SystemSettingsMailHelper.HasValidRecipient(settings.MailRecipients);

        if (mailEnabled && hasSmtpServer && hasTriggers && hasRecipients)
        {
            return (true, "郵件通知已啟用，SMTP 伺服器、觸發項目與收件人皆已就緒。");
        }

        if (!mailEnabled || !hasSmtpServer)
        {
            return (false, "尚未啟用郵件通知或未設定 SMTP 伺服器。");
        }

        if (!hasTriggers)
        {
            return (false, "郵件通知已啟用，但未開啟任何通知觸發項目。");
        }

        return (false, "郵件通知已啟用，但未設定任何有效收件人。");
    }

    private bool HasPollableNetiqHosts(List<WebHost> allHosts)
    {
        var sentinels = _sentinels.GetAll();
        if (!sentinels.Any(s => s.Active)) return false;

        var sentinelsById = sentinels.ToDictionary(s => s.SentinelId);
        return NetiqHostList.Pollable(allHosts, id => sentinelsById.TryGetValue(id, out var s) && s.Active).Count > 0;
    }

    /// <summary>有部門群組授權**或**任一啟用中主機有負責人——兩條路徑（群組授權／主機負責人）
    /// 任一成立就算「有人看得到東西」，不強制兩者都設。</summary>
    private bool HasAnyAuthorization(List<WebHost> allHosts) =>
        _groupAccess.GetAll().Count > 0 || allHosts.Any(h => h.Active && h.OwnerUserIds.Count > 0);
}
