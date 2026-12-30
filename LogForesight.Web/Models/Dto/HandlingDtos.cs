using System.ComponentModel.DataAnnotations;

namespace LogForesight.Web.Models.Dto;

public class HandlingDto
{
    public long HostId { get; set; }
    public string HostName { get; set; } = string.Empty;
    public string Date { get; set; } = string.Empty;

    public string Status { get; set; } = string.Empty;
    public string StatusText { get; set; } = string.Empty;

    /// <summary>
    /// 由問題標記推導出的日狀態（docs/archive/HISTORY.md #6）——與 Status 不同：
    /// Status 是存的日層級快照，這個是「現在真正的狀態」，兩者在批次套用問題標記後可能不同步。
    /// null＝呼叫端未補算（Update/Assign 的回傳值），前端應 fallback 用 Status/StatusText。
    /// </summary>
    public string? DerivedStatus { get; set; }
    public string? DerivedStatusText { get; set; }

    /// <summary>當日問題總數與已結案數（供「處理中（3/5 已結案）」這類提示使用）</summary>
    public int TotalIssues { get; set; }
    public int ClosedIssues { get; set; }

    /// <summary>處理人（事件層級，admin 可改派）</summary>
    public long? HandlerId { get; set; }
    public string? HandlerName { get; set; }
    /// <summary>處理人帳號（§9：唯讀顯示時前端以 formatUserName 組「顯示名稱(帳號)」）</summary>
    public string? HandlerAccount { get; set; }

    public string? DueDate { get; set; }
    public bool IsOverdue { get; set; }
    public string? Note { get; set; }
    public DateTime? UpdatedAt { get; set; }

    /// <summary>主機負責人（長期屬性，唯讀顯示——改派處理人不會動到它）</summary>
    public List<string> OwnerNames { get; set; } = new();

    /// <summary>前端據此決定處理人欄位是下拉還是唯讀文字（真正的防線在後端）</summary>
    public bool CanAssign { get; set; }
    public bool CanHandle { get; set; }

    /// <summary>
    /// 本日問題中屬進行中案件的數量（docs/archive/FEEDBACK-4-PLAN.md §2）：「N 項屬進行中案件」提示，
    /// 讓使用者知道為什麼某些問題狀態會「自己動」（案件同步的結果）。
    /// </summary>
    public int OpenCaseCount { get; set; }

    /// <summary>本次指派新建立的案件數（僅 Assign 回應有意義，其餘呼叫端固定為 0）</summary>
    public int CasesCreated { get; set; }

    /// <summary>
    /// 本次指派因該問題已有他人進行中案件而略過的處理人姓名（去重）——2.1「同主機同問題只由
    /// 一個人處理」：不搶走既有案件，前端據此提示「N 個問題已由 ○○○ 的案件涵蓋，未變更」。
    /// </summary>
    public List<string> CasesSkippedHandlerNames { get; set; } = new();

    /// <summary>本次指派因派工閘門（已抑制／已知雜訊／不再打擾／靜音中）而未建交辦的問題數，依原因分列</summary>
    public Dictionary<string, int> SkippedByReason { get; set; } = new();

    /// <summary>本次指派改派掉的他人案件數（docs/archive/FEEDBACK-10-PLAN.md §9，只有帶 reassign 才會 &gt; 0）</summary>
    public int CasesReassigned { get; set; }

    /// <summary>
    /// true＝被指派的人沒有這台主機的一般檢視權（docs/archive/FEEDBACK-10-PLAN.md §7）。
    /// 指派**仍然成立**——對方以案件處理人身分取得該問題的範圍限定檢視權；
    /// 這個旗標是講給執行指派的人聽的，讓他知道對方看得到的只有被交辦的問題。
    /// </summary>
    public bool AssigneeHasNoHostAccess { get; set; }

    /// <summary>
    /// true＝被指派的人沒有 Handle 能力（回饋十三輪，體檢 H1 殘餘：
    /// IssueHandlingCommandService 的批次指派已有同款提示，日層級指派原本沒有）。
    /// **不擋、只提示**——與批次指派同一個決策：把工作知會給主管是合理用法，
    /// 只是執行指派的人該知道對方按下「回覆處理狀態」會被後端擋下來。
    /// </summary>
    public bool AssigneeCannotHandle { get; set; }

    /// <summary>處理人沒有設定 email（不會收到交辦通知）；只在日層級指派（Assign）路徑填，其餘維持 false。</summary>
    public bool HandlerHasNoEmail { get; set; }
}

public class UpdateHandlingRequest
{
    [Required]
    public string Status { get; set; } = string.Empty;

    [StringLength(1000, ErrorMessage = "處理說明長度不可超過 1000 字元")]
    public string? Note { get; set; }

    public DateTime? DueDate { get; set; }
}

public class AssignHandlerRequest
{
    /// <summary>null = 取消指派</summary>
    public long? HandlerId { get; set; }

    /// <summary>
    /// 確認要改派已由他人案件處理中的問題（docs/archive/FEEDBACK-10-PLAN.md §9）。
    /// false（預設）時，若當日有問題已被別人的進行中案件涵蓋，後端**不動它們**並回 conflict，
    /// 由前端問過使用者「要不要改派」再帶 true 重送——不確認就靜默搶走別人手上的工作，
    /// 是原本這個機制刻意避免的事。
    /// </summary>
    public bool Reassign { get; set; }
}

/// <summary>日層級指派預覽的請求（只讀，不寫入）</summary>
public class AssignPreviewRequest
{
    public long HandlerId { get; set; }
}

/// <summary>
/// 日層級指派預覽（docs/WEB-SPEC.md §9.3）：確認前先讓使用者看到「會建幾件、哪些已有人處理」。
/// 數字與接著呼叫 <c>PUT .../assign</c> 的結果同源（共用 <c>PlanCasesForDay</c>）。
/// </summary>
public class HandlingAssignPreviewDto
{
    /// <summary>將新建案件的問題數</summary>
    public int CasesToCreate { get; set; }

    /// <summary>已由他人進行中案件處理的問題數（確認時帶 reassign 才會改派）</summary>
    public int HeldByOthers { get; set; }

    /// <summary>占用中的他人處理人名稱（顯示名稱(帳號)，去重）</summary>
    public List<string> HeldByHandlerNames { get; set; } = new();

    /// <summary>
    /// 因派工閘門而不建交辦的問題數，依原因分列：suppressed（已抑制）、noise（已知雜訊）、
    /// dismissed（不再打擾）、muted（靜音中）。與夜間／立即派工共用同一組判定。
    /// </summary>
    public Dictionary<string, int> SkippedByReason { get; set; } = new();

    /// <summary>被指派者沒有 Handle 能力</summary>
    public bool AssigneeCannotHandle { get; set; }

    /// <summary>被指派者看不到這台主機</summary>
    public bool AssigneeCannotSeeHost { get; set; }

    /// <summary>被指派者沒有設定 email（收不到通知）</summary>
    public bool HandlerHasNoEmail { get; set; }
}

/// <summary>設定單一問題的處理狀態（低風險預設不處理／已知雜訊自動判讀的快速動作用）</summary>
public class SetIssueStatusRequest
{
    /// <summary>問題簽章鍵（IssueSignatureKey）</summary>
    [Required]
    public string IssueKey { get; set; } = string.Empty;

    /// <summary>resolved | wont_fix | false_positive | known_noise | in_progress | open；空字串＝清除標記（回到未處理）</summary>
    public string Status { get; set; } = string.Empty;

    [StringLength(1000, ErrorMessage = "處理說明長度不可超過 1000 字元")]
    public string? Note { get; set; }

    /// <summary>預計完成日——只有 Status=in_progress 時才會被存下</summary>
    public DateTime? DueDate { get; set; }

    /// <summary>
    /// status=open 時才有意義：這個問題目前是「低風險預設不處理」或「已知雜訊記憶自動判讀」
    /// 而使用者要「調回未處理」——true 時一併刪除對應的雜訊記憶，之後同簽章不再自動判讀成雜訊。
    /// </summary>
    public bool ForgetNoise { get; set; }
}

/// <summary>
/// 批次設定多個問題的處理狀態（風險日詳情：勾選多個問題 → 右側處理狀態區塊填一次 → 套用）。
/// 取代逐列各自開面板填寫的舊流程。
/// </summary>
public class BatchSetIssueStatusRequest
{
    /// <summary>勾選的問題簽章鍵清單</summary>
    [Required]
    [MinLength(1, ErrorMessage = "請至少勾選一個問題")]
    public List<string> IssueKeys { get; set; } = new();

    /// <summary>resolved | wont_fix | false_positive | known_noise | in_progress | open；空字串＝清除標記（回到未處理）</summary>
    public string Status { get; set; } = string.Empty;

    [StringLength(1000, ErrorMessage = "處理說明長度不可超過 1000 字元")]
    public string? Note { get; set; }

    /// <summary>預計完成日——只有 Status=in_progress 時才會被存下</summary>
    public DateTime? DueDate { get; set; }

    /// <summary>同 <see cref="SetIssueStatusRequest.ForgetNoise"/>，套用到每一個勾選的問題</summary>
    public bool ForgetNoise { get; set; }
}

/// <summary>
/// 剛才手動改的那一天屬於這張單的已結案成員：單不會跟著變，畫面據此說明「只改了這一天」並連到單。
/// 只在檢視者看得到這張單、該（主機, 問題）沒有進行中案件、且改成的狀態與結案狀態不同時才帶。
/// </summary>
public class ClosedWorkOrderNoticeDto
{
    public long WorkOrderId { get; set; }

    /// <summary>整張單已結案；false＝單還在進行，只有這台主機的成員已結案</summary>
    public bool WorkOrderClosed { get; set; }

    /// <summary>成員目前的結案狀態（代碼）</summary>
    public string ClosedStatus { get; set; } = string.Empty;
    public string ClosedStatusText { get; set; } = string.Empty;

    /// <summary>呼叫者現在可以到單上撤回這次結案</summary>
    public bool CanUndo { get; set; }
}

/// <summary>批次套用後的結果：更新了哪些問題＋更新後的當日進度</summary>
public class BatchIssueStatusResultDto
{
    public List<string> UpdatedIssueKeys { get; set; } = new();
    public int TotalIssues { get; set; }
    public int ClosedIssues { get; set; }
    public string DayStatus { get; set; } = string.Empty;
    public string DayStatusText { get; set; } = string.Empty;

    /// <summary>本批次因案件同步而額外更新的天數總和（跨全部勾選問題加總，不含各自的觸發日）；
    /// 0＝這批問題目前都沒有進行中案件（docs/archive/FEEDBACK-4-PLAN.md §2）</summary>
    public int CaseSyncedDayCount { get; set; }

    /// <summary>改到的日子所屬、仍是結案的交辦單（同一張單只列一次）；沒有為空</summary>
    public List<ClosedWorkOrderNoticeDto> ClosedWorkOrders { get; set; } = new();
}

/// <summary>問題狀態更新後回傳的當日進度（讓前端就地更新「N/M 已處理」與日層級推導狀態）</summary>
public class IssueStatusResultDto
{
    public string IssueKey { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string StatusText { get; set; } = string.Empty;

    /// <summary>當日問題總數與已結案數（清單／標題顯示 N/M 已處理）</summary>
    public int TotalIssues { get; set; }
    public int ClosedIssues { get; set; }

    /// <summary>由問題層推導出的日層級狀態（全結案＝resolved，否則沿用日層級 open/in_progress）</summary>
    public string DayStatus { get; set; } = string.Empty;
    public string DayStatusText { get; set; } = string.Empty;

    /// <summary>這個問題若有進行中案件，這次標記同步展開到的天數（不含觸發日本身）；
    /// 0＝目前沒有進行中案件（docs/archive/FEEDBACK-4-PLAN.md §2）</summary>
    public int CaseSyncedDayCount { get; set; }

    /// <summary>改到的這一天所屬、仍是結案的交辦單（至多一張）；沒有為空</summary>
    public List<ClosedWorkOrderNoticeDto> ClosedWorkOrders { get; set; } = new();
}

public class HandlingLogDto
{
    public string Action { get; set; } = string.Empty;
    public string ActionText { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string StatusText { get; set; } = string.Empty;
    public string? HandlerName { get; set; }
    public string? Note { get; set; }

    /// <summary>問題層級操作才有值（「Source EventId」）——docs/archive/HISTORY.md #6</summary>
    public string? IssueLabel { get; set; }

    public string ActorAccount { get; set; } = string.Empty;

    /// <summary>顯示格式統一「顯示名稱(帳號)」的素材（docs/archive/FEEDBACK-8-PLAN.md #6）；
    /// 查無對應使用者（帳號已刪除等）時為 null，前端退回只顯示帳號</summary>
    public string? ActorDisplayName { get; set; }

    public DateTime CreatedAt { get; set; }
}

public class HandlingTodoDto
{
    public int OpenCount { get; set; }
    public int InProgressCount { get; set; }
    public int OverdueCount { get; set; }

    /// <summary>
    /// 已處理的風險日數——docs/archive/HISTORY.md #6、docs/archive/HISTORY.md #12
    /// 「還沒結案」卡的處理進度用。對外三態（<see cref="HandlingStatuses.ExternalOf"/>）：
    /// 日層級 fallback 若為 wont_fix／false_positive／known_noise 也算已處理——這三態是
    /// 「這天已有結論」，對外部檢視（report/dashboard 只看還有沒有事要做）而言等同已處理，
    /// 不再像舊版那樣落在 Open/InProgress/Resolved 三個桶都數不到、讓「未完成」把已結案的
    /// 日子誤算進去。**與問題層級（詳情頁）「已處理」計數是不同的哲學**：詳情頁的三段計數器
    /// （見 record-detail.js renderProgress）刻意把 wont_fix/誤報/已知雜訊排除在「已處理」外，
    /// 那是「這件事的處理方式」的細節，只在單筆問題層級才有意義。</summary>
    public int ResolvedCount { get; set; }

    /// <summary>母體：期間內高＋中風險日總數（分母）——docs/archive/HISTORY.md #6「還沒結案」卡的處理進度用</summary>
    public int TotalCount { get; set; }
}

/// <summary>
/// 待辦的問題口徑（回饋十九輪批次D2）：儀表板 KPI 卡的主要數字，答的是「有幾個不同的問題
/// 要處理」而不是「有幾個主機日還沒結案」——後者仍看 <see cref="HandlingTodoDto"/>
/// （供「未處理風險日 M」副標與「還沒結案」卡的處理進度用，兩者角色不同、不互相取代）。
/// </summary>
public class IssueTodoDto
{
    /// <summary>未處理問題數（依 (Source, EventId) 去重）——KPI 卡的大數字</summary>
    public int OpenIssueCount { get; set; }

    public int InProgressIssueCount { get; set; }

    /// <summary>處理中但預計完成日已過的問題數，與批次H 郵件的逾期區塊同一個口徑</summary>
    public int OverdueIssueCount { get; set; }

    /// <summary>
    /// 這些未處理問題所影響的相異主機數——KPI 卡副標「影響 N 台」。與問題查詢下鑽（<c>distinctHostCount</c>）同口徑：
    /// 只要某個問題有任何一台主機未處理，那個問題在母體內出現過的每一台主機都算（含其中已處理、處理中的）；沒有未處理問題時為 0。
    /// </summary>
    public int AffectedHostCount { get; set; }
}


/// <summary>
/// 統一標記（docs/archive/FEEDBACK-11-PLAN.md §6）：admin 直接把一個問題在**尚未有人接手**的主機上
/// 標成結論。與處理人回覆自己名下案件的交辦單回覆（<c>/api/work-orders/{id}/reply</c>）刻意分開：
/// 對象不同（無案件的主機 vs 自己的案件）、值域不同（只收結案四態）、原因必填。
/// </summary>
public class BulkCloseIssueRequest
{
    [Required]
    public string Source { get; set; } = string.Empty;

    public int EventId { get; set; }

    /// <summary>期間（依問題視角目前的篩選區間）。null＝不設邊界，但前端一律帶值</summary>
    public DateTime? From { get; set; }

    public DateTime? To { get; set; }

    /// <summary>只收結案四態（resolved／wont_fix／false_positive／known_noise）</summary>
    [Required]
    public string Status { get; set; } = string.Empty;

    /// <summary>原因**必填**——這是代全體下結論的操作，理由是紀錄的一部分</summary>
    [Required(ErrorMessage = "請填寫原因")]
    [StringLength(1000, ErrorMessage = "原因長度不可超過 1000 字元")]
    public string Note { get; set; } = string.Empty;

    /// <summary>
    /// 之後新出現的主機日是否自動套用這個結論（回饋十九輪批次F，§2 決策一）：勾選時同時把
    /// (Source,EventId) 的問題負責與靜音設成機房結論，見 IssueOwnerAdminService.SetConclusion——
    /// 這一次的統一標記只處理**既有**日子，AutoApply 才是「以後也這樣」的開關。
    /// </summary>
    public bool AutoApply { get; set; }
}

/// <summary>統一標記的預覽／結果共用的逐主機列</summary>
public class IssueBulkCloseHostDto
{
    public long HostId { get; set; }
    public string HostName { get; set; } = string.Empty;

    /// <summary>將被（或已被）標記的日數</summary>
    public int DayCount { get; set; }

    /// <summary>其中原本標著「處理中／觀察中」、會被本次結論覆蓋的日數（定案 6-3）</summary>
    public int OverwriteDayCount { get; set; }

    /// <summary>已有結論、本次不動的日數</summary>
    public int AlreadyClosedDayCount { get; set; }

    /// <summary>非 null＝這台主機整台略過，值是可直接顯示的原因</summary>
    public string? SkipReason { get; set; }
}

public class IssueBulkClosePreviewDto
{
    /// <summary>期間（回顯給 modal，讓操作者看得到「本次只處理這段」）</summary>
    public string? From { get; set; }
    public string? To { get; set; }

    /// <summary>本次顯示的主機（可能被 <see cref="Truncated"/> 截斷）</summary>
    public List<IssueBulkCloseHostDto> Hosts { get; set; } = new();

    /// <summary>
    /// 受影響主機總數（截斷前，體檢 M10）。**統一標記尤其需要這個數字**：
    /// 它按下去是跨主機跨日的寫入，使用者需要的是「我到底影響了多少」的正確感知，
    /// 而不是一份捲不完、還可能把瀏覽器塞爆的清單。
    /// </summary>
    public int TotalHostCount { get; set; }

    /// <summary>將被標記的總日數（截斷前）——比主機數更能反映實際寫入規模</summary>
    public int TotalDayCount { get; set; }

    /// <summary>true＝<see cref="Hosts"/> 少於 <see cref="TotalHostCount"/>，畫面必須說明</summary>
    public bool Truncated { get; set; }

    /// <summary>整台被略過的主機數（截斷前）</summary>
    public int SkippedHostCount { get; set; }
}

public class BulkCloseIssueResultDto
{
    /// <summary>實際被標記的主機數</summary>
    public int UpdatedHostCount { get; set; }

    /// <summary>實際被標記的主機日數</summary>
    public int UpdatedDayCount { get; set; }

    /// <summary>整台略過的主機（含原因；同預覽，逐台清單受上限截斷）</summary>
    public List<IssueBulkCloseHostDto> Skipped { get; set; } = new();

    /// <summary>略過的主機總數（截斷前）</summary>
    public int SkippedHostCount { get; set; }

    /// <summary>
    /// 這次操作的稽核追溯連結參數（體檢 X6）：批次寫入沒有復原機制，
    /// 但**至少要查得到影響了哪些**。前端據此組成「檢視這次影響的清單」連結。
    /// </summary>
    public string Source { get; set; } = string.Empty;
    public int EventId { get; set; }
    public string? From { get; set; }
    public string? To { get; set; }
}


/// <summary>「這位處理人看不到這台主機」的提示素材（§7）</summary>
public class AssigneeNoAccessDto
{
    public string HostName { get; set; } = string.Empty;
    public string HandlerName { get; set; } = string.Empty;
}

/// <summary>
/// 被指派者**沒有處理能力**（體檢 H1）。
///
/// 與 <see cref="AssigneeNoAccessDto"/> 是兩件不同的事，刻意分開回報：
///   - NoAccess＝「他看不到這台主機」——指派仍成立，他會取得案件範圍的檢視權；
///   - CannotHandle＝「他動不了」——工作進了對方清單、對方**做不了任何事**，
///     而指派的人完全不知情。
///
/// **不擋**：把工作知會給主管是合理用法。問題不在能不能指派，
/// 而在於指派的人不知道對方動不了——所以要講。
/// 一個處理人只回報一次（不逐台重複），清單會很長時對決策沒有幫助。
/// </summary>
public class AssigneeCannotHandleDto
{
    public string HandlerName { get; set; } = string.Empty;

    /// <summary>指派給他的主機數（讓操作者判斷影響多大）</summary>
    public int HostCount { get; set; }
}

// ── 權限異動（§9.5）────────────────────────────────────────────────────────

public class PermissionChangeQueryRequest
{
    public string? Keyword { get; set; }
    public string? Subnet { get; set; }
    public List<string>? Categories { get; set; }
    public string? Status { get; set; }
    public string? Source { get; set; }
    public DateTime? From { get; set; }
    public DateTime? To { get; set; }
    public string Sort { get; set; } = "detectedAt";
    public bool Ascending { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 50;
}

public class PermissionChangeDto
{
    public string ChangeId { get; set; } = string.Empty;
    public long HostId { get; set; }
    public string HostName { get; set; } = string.Empty;
    public string? HostIp { get; set; }
    public DateTime DetectedAt { get; set; }
    public string Target { get; set; } = string.Empty;
    public string ChangeType { get; set; } = string.Empty;
    public string Category { get; set; } = PermissionCategory.Other;
    public string CategoryLabel { get; set; } = string.Empty;
    public bool IsPrivilegedTarget { get; set; }
    public string? InitiatorAccount { get; set; }
    /// <summary>操作者帳號顯示短名（由 InitiatorAccount 經 ToShortName 轉換）</summary>
    public string? InitiatorAccountDisplay { get; set; }
    public string? TargetAccount { get; set; }
    /// <summary>目標帳號顯示短名（由 TargetAccount 經 ToShortName 轉換）</summary>
    public string? TargetAccountDisplay { get; set; }
    /// <summary>原始事件 ID（NetIQ 事件填入，本機監控為 null）</summary>
    public int? EventId { get; set; }
    public string Before { get; set; } = string.Empty;
    public string After { get; set; } = string.Empty;
    public string AlertText { get; set; } = string.Empty;

    /// <summary>未截斷的原始事件訊息。升級前寫入的資料與彙總列為 null，
    /// 此時展開明細只能退而顯示 500 字截斷版的 AlertText</summary>
    public string? RawText { get; set; }

    /// <summary>
    /// 「無法解析」的列：類別為其他、沒有可用的對象（空白或舊壞值）、沒有操作者與目標帳號、異動前後皆空，
    /// 且不是彙總列。清單上只有這種列在說明欄提供「展開原文」（可解析的列沒有，改看列展開明細）。
    /// 判定只在 <c>PermissionChangeService.IsUnparsed</c>。
    /// </summary>
    public bool IsUnparsed { get; set; }

    public string SummaryText { get; set; } = string.Empty;
    public string Source { get; set; } = PermissionChangeSources.Local;

    /// <summary>4670 的物件類型與處理程序名稱（非 4670 或訊息未提供時為 null）</summary>
    public string? ObjectType { get; set; }
    public string? ProcessName { get; set; }

    /// <summary>彙總列涵蓋的事件時間區間與對數；逐則列與既有彙總列為 null（三者皆空時展開明細不顯示這一行）</summary>
    public DateTime? CoveredFrom { get; set; }
    public DateTime? CoveredTo { get; set; }
    public int? PairCount { get; set; }

    public string Status { get; set; } = PermissionConfirmStatuses.Pending;
    public string? ConfirmedByAccount { get; set; }
    /// <summary>確認者顯示名稱（§9：前端以 formatUserName 組「顯示名稱(帳號)」）</summary>
    public string? ConfirmedByDisplayName { get; set; }
    public DateTime? ConfirmedAt { get; set; }
    public string? ConfirmNote { get; set; }
}

public class ConfirmPermissionChangeRequest
{
    /// <summary>authorized（確認為授權操作）| suspicious（標記可疑）</summary>
    [Required]
    public string Status { get; set; } = string.Empty;

    [StringLength(500)]
    public string? Note { get; set; }
}

public class BatchConfirmPermissionChangesRequest
{
    [Required(ErrorMessage = "請至少勾選一筆權限異動。")]
    [MinLength(1, ErrorMessage = "請至少勾選一筆權限異動。")]
    public List<string> ChangeIds { get; set; } = new();

    /// <summary>authorized（確認為授權操作）| suspicious（標記可疑）</summary>
    [Required]
    public string Status { get; set; } = string.Empty;

    [StringLength(500)]
    public string? Note { get; set; }
}

public class BatchConfirmPermissionChangesResultDto
{
    public int UpdatedCount { get; set; }
    public List<SkippedPermissionChangeDto> Skipped { get; set; } = new();
}

public class SkippedPermissionChangeDto
{
    public string ChangeId { get; set; } = string.Empty;
    public string HostName { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
}

public class PermissionChangeIdListDto
{
    public List<string> ChangeIds { get; set; } = new();

    /// <summary>符合篩選的異動總數（截斷前）</summary>
    public int Total { get; set; }

    /// <summary>true＝超過單次上限，畫面必須說明要分批</summary>
    public bool Truncated { get; set; }
}

// ── 稽核紀錄（§9.11）───────────────────────────────────────────────────────

/// <summary>稽核分頁結果（§9.11）：共用 <see cref="PagedResult{T}"/> 之外多帶是否套用了預設起日</summary>
public class AuditPageDto : PagedResult<AuditEntryDto>
{
    /// <summary>true＝有篩選條件但沒指定起日，只查了近 90 天</summary>
    public bool DefaultRangeApplied { get; set; }
}

public class AuditEntryDto
{
    public long AuditId { get; set; }
    public DateTime OccurredAt { get; set; }
    public string Account { get; set; } = string.Empty;

    /// <summary>顯示格式統一「顯示名稱(帳號)」的素材（docs/archive/FEEDBACK-8-PLAN.md #6）；
    /// 查無對應使用者（登入失敗打錯帳號、外部帳號等）時為 null，前端退回只顯示帳號</summary>
    public string? AccountDisplayName { get; set; }

    public string Action { get; set; } = string.Empty;
    public string ActionText { get; set; } = string.Empty;
    public string? TargetKind { get; set; }
    public string? TargetId { get; set; }
    public string Summary { get; set; } = string.Empty;
    public string? DetailJson { get; set; }
    public string? IpAddress { get; set; }
    public string Result { get; set; } = string.Empty;
}

// ── 處理人員工作頁（docs/archive/FEEDBACK-4-PLAN.md §6）─────────────────────────────

public class HandlerWorkloadDto
{
    public long UserId { get; set; }
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>顯示格式統一「顯示名稱(帳號)」的素材（docs/archive/FEEDBACK-8-PLAN.md #6）——
    /// 格式化本身是前端的事，這裡只補齊素材</summary>
    public string Account { get; set; } = string.Empty;

    /// <summary>被查看的使用者已停用時仍顯示交辦紀錄（歷史事實不因停用消失），前端後綴「（已停用）」</summary>
    public bool Active { get; set; }

    public int OpenCaseCount { get; set; }
    public int UnresolvedDayCount { get; set; }
    public int OverdueCount { get; set; }

    /// <summary>分頁前、篩選後的案件／風險日筆數（Cases／Days 只放當頁）</summary>
    public int CasesTotal { get; set; }
    public int DaysTotal { get; set; }

    /// <summary>名下進行中案件（資料以檢視者的可見範圍過濾）</summary>
    public List<HandlerCaseItemDto> Cases { get; set; } = new();

    /// <summary>名下被指派的風險日——預設只列推導後未結案，includeResolvedDays=true 時另含近 30 天已結案</summary>
    public List<HandlerDayItemDto> Days { get; set; } = new();
}

public class HandlerCaseItemDto
{
    public long HostId { get; set; }
    public string HostName { get; set; } = string.Empty;
    public string IssueLabel { get; set; } = string.Empty;

    /// <summary>
    /// 問題簽章的來源與 Event ID（docs/archive/FEEDBACK-11-PLAN.md §7）：工作頁「依問題」視角用這兩個
    /// 欄位分組，與問題查詢 by-issue 視角同一把分組鍵；也是「回覆處理狀態」端點的參數。
    /// 由 <c>IssueCase.IssueKey</c> 解析而來（見 <c>IssueSignatureKey.TryParse</c>），非新儲存欄位。
    /// </summary>
    public string Source { get; set; } = string.Empty;
    public int EventId { get; set; }

    public string Status { get; set; } = string.Empty;
    public string StatusText { get; set; } = string.Empty;
    public string? DueDate { get; set; }
    public bool IsOverdue { get; set; }
    public string FirstLinkedDate { get; set; } = string.Empty;
    public string LastLinkedDate { get; set; } = string.Empty;
}

public class HandlerDayItemDto
{
    public long HostId { get; set; }
    public string HostName { get; set; } = string.Empty;
    public string Date { get; set; } = string.Empty;
    public string RiskLevel { get; set; } = string.Empty;

    /// <summary>由問題標記推導出的日狀態（同詳情頁 DerivedStatus）——日層級快照指派後恆為
    /// in_progress，必須看推導值才知道「現在真正的狀態」</summary>
    public string DerivedStatus { get; set; } = string.Empty;
    public string DerivedStatusText { get; set; } = string.Empty;

    /// <summary>推導後是否仍未結案——由 <c>HandlingStatuses.Unresolved</c> 判定（與
    /// <c>UnresolvedDayCount</c> 同一出處），前端不必自己維護一份狀態集合</summary>
    public bool IsUnresolved { get; set; }
    public string? DueDate { get; set; }
    public bool IsOverdue { get; set; }
}

/// <summary>權限異動類別選項（供前端篩選下拉使用）</summary>
public class PermissionCategoryOptionDto
{
    public string Key { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
}

public class LastIssueNoteDto
{
    public string Note { get; set; } = "";
    public string HostName { get; set; } = "";
    public string Date { get; set; } = "";
}
