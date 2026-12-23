using LogForesight.Web.Auth;
using LogForesight.Web.Models.Dto;

namespace LogForesight.Web.Services;

/// <summary>稽核紀錄查閱（docs/WEB-SPEC.md §9.11）</summary>
public class AuditQueryService
{
    private readonly AuditLogStore _store;
    private readonly IUserStore _users;
    private readonly IUserDisplayNameService _displayNameService;

    public AuditQueryService(AuditLogStore store, IUserStore users, IUserDisplayNameService displayNameService)
    {
        _store = store;
        _users = users;
        _displayNameService = displayNameService;
    }

    public AuditPageDto Query(AuditQuery query)
    {
        var users = _users.GetAll();
        if (query.UserId is { } userId)
            query.Account = users.FirstOrDefault(u => u.UserId == userId) is { } user ? AccountNames.Canonical(user.Account) : null;
        var result = _store.Query(query);

        // 一次載入做字典（docs/archive/FEEDBACK-8-PLAN.md #6）：單頁筆數有限，不必逐筆查
        var byAccount = users.ToDictionary(u => u.Account, u => _displayNameService.Of(u.DisplayName), StringComparer.OrdinalIgnoreCase);

        return new AuditPageDto
        {
            Items = result.Items.Select(e => ToDto(e, byAccount)).ToList(),
            Page = result.Page,
            PageSize = result.PageSize,
            Total = result.Total,
            DefaultRangeApplied = result.DefaultRangeApplied
        };
    }

    public Dictionary<string, string> GetActionNames() => new(ActionNames);

    /// <summary>動作代碼對中文名，「找資料」的條件清單由它產生（新增動作常數必須同時補中文名，由 AuditActionNamesTests 守門）</summary>
    public static IReadOnlyDictionary<string, string> ActionNameMap => ActionNames;

    /// <summary>
    /// 動作代碼 → 中文。放在後端而不是前端：動作代碼由後端定義，
    /// 對照表跟著定義走才不會在新增動作時漏掉一邊。
    /// </summary>
    private static readonly Dictionary<string, string> ActionNames = new()
    {
        [AuditActions.Login] = "登入",
        [AuditActions.Logout] = "登出",
        [AuditActions.LoginFailed] = "登入失敗",
        [AuditActions.SessionExpired] = "工作階段逾期",
        [AuditActions.LoginThrottled] = "登入嘗試過多暫停",
        [AuditActions.LoginThrottleCleared] = "解除登入暫停",
        [AuditActions.AccessDenied] = "權限不足被拒",

        [AuditActions.HandlingAssign] = "指派處理人",
        [AuditActions.HandlingStatus] = "變更處理狀態",
        [AuditActions.HandlingNote] = "更新處理說明",
        [AuditActions.IssueBulkClose] = "統一標記問題",
        [AuditActions.WorkOrderCreate] = "交辦",
        [AuditActions.WorkOrderAppend] = "交辦單追加主機",
        [AuditActions.WorkOrderReassign] = "交辦單改派",
        [AuditActions.WorkOrderSplit] = "交辦單拆分",
        [AuditActions.WorkOrderCancel] = "取消交辦",
        [AuditActions.WorkOrderAdminClose] = "代為結案",
        [AuditActions.WorkOrderReturn] = "退回處理人",
        [AuditActions.WorkOrderUndoClose] = "撤回結案",
        [AuditActions.WorkOrderDueDate] = "修改交辦單期限",
        [AuditActions.WorkOrderAutoDispatchRun] = "立即派工",
        [AuditActions.WorkOrderDismissRestore] = "恢復自動派工",
        [AuditActions.EscalationNoRecipient] = "上報信沒有收件人",

        [AuditActions.PermConfirmAuthorized] = "確認權限異動為授權",
        [AuditActions.PermConfirmSuspicious] = "標記權限異動可疑",
        [AuditActions.PermConfirmBatch] = "批次確認權限異動",

        [AuditActions.RuleCreate] = "新增規則",
        [AuditActions.RuleUpdate] = "修改規則",
        [AuditActions.RuleEnable] = "啟用規則",
        [AuditActions.RuleDisable] = "停用規則",
        [AuditActions.RuleRestoreSeed] = "回復規則預設",
        [AuditActions.RuleDelete] = "刪除規則",
        [AuditActions.SuppressAdd] = "新增抑制",
        [AuditActions.SuppressRemove] = "移除抑制",

        [AuditActions.UserCreate] = "新增使用者",
        [AuditActions.UserUpdate] = "更新使用者",
        [AuditActions.UserDispatchPaused] = "設定暫停接單",
        [AuditActions.HostUpdate] = "更新主機",
        [AuditActions.HostMerge] = "合併主機",
        [AuditActions.HostUnmerge] = "解除主機合併",
        [AuditActions.GroupCreate] = "新增群組",
        [AuditActions.GroupUpdate] = "更新群組",
        [AuditActions.GroupDelete] = "刪除群組",
        [AuditActions.GroupDispatchPool] = "設定派工池",
        [AuditActions.AccessGrant] = "授予存取權",
        [AuditActions.AccessRevoke] = "收回存取權",

        [AuditActions.ImportApply] = "套用 CSV 匯入",

        [AuditActions.NetiqImportApplied] = "NetIQ 掃描匯入",

        [AuditActions.SentinelCreate] = "新增 Sentinel",
        [AuditActions.SentinelUpdate] = "更新 Sentinel",
        [AuditActions.SentinelDelete] = "刪除 Sentinel",
        [AuditActions.SentinelSetActive] = "變更 Sentinel 啟用狀態",

        [AuditActions.SettingsUpdate] = "更新系統設定",
        [AuditActions.NetiqOptionsUpdate] = "更新 NetIQ 連線與節流參數",

        [AuditActions.RuleSeedImport] = "套用規則升級",

        [AuditActions.ScheduleOptionsUpdate] = "更新排程設定",
        [AuditActions.ScheduleManualRun] = "手動觸發分析",
        [AuditActions.ScheduleManualCancel] = "取消執行中的分析",
        [AuditActions.HealthFreshnessAck] = "確認資料過期提醒",

        [AuditActions.NetiqProbeRun] = "執行 NetIQ API 診斷",

        [AuditActions.PrtgConnectionTest] = "測試 PRTG 連線",
        [AuditActions.PrtgProbeRun] = "執行 PRTG 環境探測",
        [AuditActions.PrtgProbeCancel] = "停止環境探測",
        [AuditActions.PrtgBackfillRun] = "啟動 PRTG 歷史回填",
        [AuditActions.PrtgBackfillCancel] = "停止 PRTG 歷史回填",
        [AuditActions.PrtgStructureSyncRun] = "啟動 PRTG 同步結構與對應",
        [AuditActions.PrtgStructureSyncCancel] = "停止 PRTG 同步結構與對應",
        [AuditActions.PrtgScopePurge] = "清除監看範圍外的 PRTG 資料",
        [AuditActions.PrtgSnapshotJournalArchive] = "封存 PRTG 快照待寫檔",
        [AuditActions.PrtgManualMapSet] = "設定 PRTG 人工主機對應",
        [AuditActions.PrtgManualMapDelete] = "刪除 PRTG 人工主機對應",
        [AuditActions.PrtgIpExcludeSet] = "設定 PRTG IP 排除",
        [AuditActions.PrtgIpExcludeDelete] = "刪除 PRTG IP 排除",
        [AuditActions.PrtgDataExport] = "匯出 PRTG 鏡像資料",
        [AuditActions.PrtgDataImport] = "匯入 PRTG 鏡像資料",
        [AuditActions.PrtgSettingsUpdate] = "更新 PRTG 設定",

        [AuditActions.CalibrationExport] = "匯出校準數值",
        [AuditActions.RunDiagnosticsExport] = "匯出排程診斷資料",
        [AuditActions.AiNoteTidy] = "AI 整理處理說明",
        [AuditActions.AiRuleDraft] = "AI 草擬規則說明",

        [AuditActions.IssueOwnerUpdate] = "設定問題負責人",
        [AuditActions.IssueOwnerDelete] = "刪除問題負責人",

        [AuditActions.IssueMute] = "靜音問題",
        [AuditActions.IssueUnmute] = "解除靜音"
    };

    private static AuditEntryDto ToDto(AuditEntry entry, IReadOnlyDictionary<string, string> displayNameByAccount) => new()
    {
        AuditId = entry.AuditId,
        OccurredAt = entry.OccurredAt,
        Account = entry.Account,
        // 查無對應使用者（登入失敗的帳號打錯、外部帳號等）時為 null，前端退回只顯示帳號——
        // 這正是登入失敗稽核最常見的情境，不能因為查不到就整列出錯（docs/archive/FEEDBACK-8-PLAN.md #6）
        AccountDisplayName = displayNameByAccount.TryGetValue(entry.Account, out var displayName) ? displayName : null,
        Action = entry.Action,
        ActionText = ActionNames.TryGetValue(entry.Action, out var name) ? name : entry.Action,
        TargetKind = entry.TargetKind,
        TargetId = entry.TargetId,
        Summary = entry.Summary,
        DetailJson = entry.DetailJson,
        IpAddress = entry.IpAddress,
        Result = entry.Result.ToString().ToLowerInvariant()
    };
}
