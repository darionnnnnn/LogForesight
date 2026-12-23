namespace LogForesight.Core.Models;

/// <summary>操作的結果。denied（權限不足被擋下）刻意一併記錄——見 <see cref="AuditEntry"/></summary>
public enum AuditResult
{
    Ok,

    /// <summary>權限不足被擋下的嘗試</summary>
    Denied,

    /// <summary>嘗試執行但失敗（如登入密碼錯誤）</summary>
    Failed
}

/// <summary>
/// 操作稽核紀錄（↔ lf_audit_logs，docs/WEB-SPEC.md §10.1）。**append-only**：
/// 介面只有 Append 與 Query，沒有更新或刪除的路徑——稽核表不該有「順手修正」的可能。
///
/// 記錄範圍是**寫入類操作與身分事件**，不記查詢/瀏覽：每次點擊都記會讓這張表變成流量表，
/// 真正重要的行會被淹沒。
/// </summary>
public class AuditEntry
{
    public long AuditId { get; set; }

    public DateTime OccurredAt { get; set; }

    /// <summary>對應的使用者；登入失敗的未知帳號、系統自動行為為 null</summary>
    public long? UserId { get; set; }

    /// <summary>
    /// 帳號字串。**刻意冗餘保存**：使用者日後停用、改名或合併後，稽核行仍要能自己讀懂，
    /// 不能因為關聯資料變了就看不出當初是誰做的。系統自動行為固定存 "(system)"。
    /// </summary>
    public string Account { get; set; } = string.Empty;

    /// <summary>動作代碼，見 <see cref="AuditActions"/></summary>
    public string Action { get; set; } = string.Empty;

    /// <summary>對象類型：handling / rule / user / host / group / import / auth …</summary>
    public string? TargetKind { get; set; }

    /// <summary>對象識別（規則是字串鍵，所以統一用字串容納）</summary>
    public string? TargetId { get; set; }

    /// <summary>
    /// 人讀的一句話，**在寫入當下就組好**（「將 SRV-OO-WEB01 2026-07-19 的處理人由 OOO 改為 XXX」）。
    /// 不留到查詢時從 DetailJson 反推：稽核清單要能直接讀，這也延續專案「能預先算好的
    /// 不要留到查詢時算」的原則。
    /// </summary>
    public string Summary { get; set; } = string.Empty;

    /// <summary>欄位級的異動前後對照（點開才看）</summary>
    public string? DetailJson { get; set; }

    public string? IpAddress { get; set; }

    public AuditResult Result { get; set; } = AuditResult.Ok;
}

/// <summary>
/// 稽核動作代碼（docs/WEB-SPEC.md §11-1 的六類）。用常數而不是字串字面量：
/// 拼錯字會讓篩選查不到那筆紀錄，而稽核最需要的就是「查得到」。
/// </summary>
public static class AuditActions
{
    // 身分
    public const string Login = "login";
    public const string Logout = "logout";
    public const string LoginFailed = "login_failed";
    public const string SessionExpired = "session_expired";

    // 登入節流（LoginThrottle）：同一次暫停只在第一次被擋時寫一筆
    public const string LoginThrottled = "login_throttled";
    public const string LoginThrottleCleared = "login_throttle_cleared";

    /// <summary>權限不足被拒（PermissionAttribute 寫入）：嘗試存取自己沒有能力的功能</summary>
    public const string AccessDenied = "access_denied";

    // 處理流程
    public const string HandlingAssign = "handling_assign";
    public const string HandlingStatus = "handling_status";
    public const string HandlingNote = "handling_note";

    /// <summary>
    /// 統一標記（docs/archive/FEEDBACK-11-PLAN.md §6）：把一個問題在尚未有人接手的主機上一次標成結論。
    /// 刻意與 <see cref="HandlingStatus"/> 分開——它的影響範圍是「跨主機跨日」，
    /// 稽核查詢要能單獨篩出這種大範圍操作。
    /// </summary>
    public const string IssueBulkClose = "issue_bulk_close";

    // 交辦單命令（交辦單 API）
    public const string WorkOrderCreate = "work_order_create";
    public const string WorkOrderAppend = "work_order_append";
    public const string WorkOrderReassign = "work_order_reassign";
    public const string WorkOrderSplit = "work_order_split";
    public const string WorkOrderCancel = "work_order_cancel";
    public const string WorkOrderAdminClose = "work_order_admin_close";
    public const string WorkOrderReturn = "work_order_return";
    public const string WorkOrderUndoClose = "work_order_undo_close";
    public const string WorkOrderAutoDispatchRun = "work_order_auto_dispatch_run";
    public const string WorkOrderDismissRestore = "work_order_dismiss_restore";

    /// <summary>上報（無法處理）時沒有任何管理者收件人，上報信寄不出去（系統帳號寫入，含單號）</summary>
    public const string EscalationNoRecipient = "escalation_no_recipient";
    public const string WorkOrderDueDate = "work_order_due_date";

    // 權限異動確認
    public const string PermConfirmAuthorized = "perm_confirm_authorized";
    public const string PermConfirmSuspicious = "perm_confirm_suspicious";
    public const string PermConfirmBatch = "perm_confirm_batch";

    // 規則
    public const string RuleCreate = "rule_create";
    public const string RuleUpdate = "rule_update";
    public const string RuleEnable = "rule_enable";
    public const string RuleDisable = "rule_disable";
    public const string RuleRestoreSeed = "rule_restore_seed";
    public const string RuleDelete = "rule_delete";
    public const string RuleSeedImport = "rule_seed_import";
    public const string SuppressAdd = "suppress_add";
    public const string SuppressRemove = "suppress_remove";

    // 帳號/主機/群組
    public const string UserCreate = "user_create";
    public const string UserUpdate = "user_update";
    public const string UserDispatchPaused = "user_dispatch_paused";
    public const string HostUpdate = "host_update";
    public const string HostMerge = "host_merge";
    public const string HostUnmerge = "host_unmerge";
    public const string GroupCreate = "group_create";
    public const string GroupUpdate = "group_update";
    public const string GroupDelete = "group_delete";
    public const string GroupDispatchPool = "group_dispatch_pool";
    public const string AccessGrant = "access_grant";
    public const string AccessRevoke = "access_revoke";

    // 問題負責人（回饋十八輪批次F）
    public const string IssueOwnerUpdate = "issue_owner_update";
    public const string IssueOwnerDelete = "issue_owner_delete";

    // 問題靜音
    public const string IssueMute = "issue_mute";
    public const string IssueUnmute = "issue_unmute";

    // 匯入
    public const string ImportApply = "import_apply";

    // NetIQ 掃描匯入（定案 7:改即時落盤,不再有排入/取消的中間狀態）：
    // 不沿用 ImportApply——那個字面是給 CSV 匯入用的，混用會讓稽核清單的動作標籤說謊
    public const string NetiqImportApplied = "netiq_import_applied";

    // Sentinel 維護（docs/archive/HISTORY.md 定案 1）：密碼欄位絕不進 DetailJson
    public const string SentinelCreate = "sentinel_create";
    public const string SentinelUpdate = "sentinel_update";
    public const string SentinelDelete = "sentinel_delete";
    public const string SentinelSetActive = "sentinel_set_active";

    // 系統設定：AI 金鑰欄位絕不進 DetailJson，只留「是否變動」的布林
    public const string SettingsUpdate = "settings_update";
    public const string NetiqOptionsUpdate = "netiq_options_update";

    // 排程作業（docs/archive/WEB-SCHEDULER-PLAN.md §1.4.4）
    public const string ScheduleOptionsUpdate = "schedule_options_update";
    public const string ScheduleManualRun = "schedule_manual_run";
    public const string ScheduleManualCancel = "schedule_manual_cancel";

    // 健康檢查（任務 A-3）
    /// <summary>確認資料過期提醒</summary>
    public const string HealthFreshnessAck = "health_freshness_ack";

    // NetIQ API 診斷（docs/archive/WEB-SCHEDULER-PLAN.md §1.4.11）：對 Sentinel 的主動查詢操作
    public const string NetiqProbeRun = "netiq_probe_run";

    // PRTG 測試連線（PRTG 第 1 輪批次B）
    public const string PrtgConnectionTest = "prtg_connection_test";

    // PRTG API 探測（PRTG 第 1 輪批次B-3）：對 PRTG 的主動查詢操作
    public const string PrtgProbeRun = "prtg_probe_run";
    public const string PrtgProbeCancel = "prtg_probe_cancel";

    // PRTG 歷史回填（PRTG 第 1 輪批次E）
    public const string PrtgBackfillRun = "prtg_backfill_run";
    public const string PrtgBackfillCancel = "prtg_backfill_cancel";
    public const string PrtgStructureSyncRun = "prtg_structure_sync_run";
    public const string PrtgStructureSyncCancel = "prtg_structure_sync_cancel";
    public const string PrtgScopePurge = "prtg_scope_purge";
    /// <summary>PRTG 快照待寫檔停擺後封存（自動：資料庫識別不符且無期限內樣本；手動：維護頁按鈕）</summary>
    public const string PrtgSnapshotJournalArchive = "prtg_snapshot_journal_archive";

    // PRTG 人工主機對應（PRTG 第 2 輪任務E-1）
    public const string PrtgManualMapSet = "prtg_manual_map_set";
    public const string PrtgManualMapDelete = "prtg_manual_map_delete";

    // PRTG IP 排除清單（批次B 階段2）
    public const string PrtgIpExcludeSet = "prtg_ip_exclude_set";
    public const string PrtgIpExcludeDelete = "prtg_ip_exclude_delete";

    // PRTG 鏡像資料匯出／匯入（PRTG 任務G）
    public const string PrtgDataExport = "prtg_data_export";
    public const string PrtgDataImport = "prtg_data_import";

    // PRTG 設定維護（docs/archive/FEEDBACK-37-PLAN.md 批次F1）
    public const string PrtgSettingsUpdate = "prtg_settings_update";

    // 校準數值匯出（docs/archive/FEEDBACK-37-PLAN.md 批次A4）
    public const string CalibrationExport = "calibration_export";

    /// <summary>排程作業診斷匯出（第 63 輪）：DetailJson 只含天數、組數、趟數、位元組數與各類代號數，不含任何內容</summary>
    public const string RunDiagnosticsExport = "run_diagnostics_export";

    /// <summary>處理說明 AI 整理（回饋第 50 輪批次C-3）：DetailJson 只含長度／問題名稱／結果，不含原文與輸出</summary>
    public const string AiNoteTidy = "ai_note_tidy";

    /// <summary>規則維護 AI 草擬說明：對象是規則編號，DetailJson 只含結果，不含草稿內容</summary>
    public const string AiRuleDraft = "ai_rule_draft";

    /// <summary>系統自動行為的帳號值（如負責人唯一時自動帶入處理人）</summary>
    public const string SystemAccount = "(system)";
}

/// <summary>稽核查詢條件（全部為選用，null = 不限）</summary>
public class AuditQuery
{
    public string? TargetId { get; set; }
    public DateTime? From { get; set; }
    public DateTime? To { get; set; }
    public long? UserId { get; set; }

    /// <summary>
    /// <see cref="UserId"/> 對應的帳號。密碼錯誤時還不知道是誰、只記得下輸入的帳號（列上沒有使用者編號），
    /// 帶了它這類紀錄才算在同一個人名下；不含網域前綴，只搭配 <see cref="UserId"/> 使用。
    /// </summary>
    public string? Account { get; set; }

    public List<string>? Actions { get; set; }

    /// <summary>要排除的動作代碼；有指定 <see cref="Actions"/> 時不套用（以指定的動作為準）</summary>
    public List<string>? ExcludeActions { get; set; }

    public string? TargetKind { get; set; }
    public AuditResult? Result { get; set; }

    /// <summary>時間欄表頭排序（預設 false＝新到舊，稽核頁原本恆有的排序）</summary>
    public bool Ascending { get; set; }

    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 50;
}
