using System.ComponentModel.DataAnnotations;

namespace LogForesight.Web.Models.Dto;

public class UserDto
{
    public long UserId { get; set; }

    /// <summary>
    /// 這位使用者目前的版本（顯示名稱、Email、啟用、群組的雜湊）。開啟編輯視窗時帶著它，
    /// 儲存時放進 <see cref="SaveUserRequest.Version"/>；伺服器當下的版本不同就整筆拒絕（409）。
    /// </summary>
    public string Version { get; set; } = string.Empty;

    public string Account { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string? Email { get; set; }
    public bool Active { get; set; }
    public List<long> GroupIds { get; set; } = new();

    /// <summary>群組名稱（清單畫面直接顯示，前端不必自己 join）</summary>
    public List<string> GroupNames { get; set; } = new();

    /// <summary>最近一次登入時間；null＝從未登入（docs/archive/FEEDBACK-11-PLAN.md §3）</summary>
    public DateTime? LastLoginAt { get; set; }

    /// <summary>
    /// 身為負責人的主機數（體檢 H3）。**清單頁必須看得見這條授權路徑**——
    /// 回饋第十一輪 §2b 讓負責人成為群組之外的第二條授權路徑之後，
    /// 「沒有群組」不再等於「沒有權限」，只看群組欄的管理者會誤判
    /// 「這個人沒權限，可以不用管」。
    /// </summary>
    public int OwnedHostCount { get; set; }

    /// <summary>暫停接單：夜間自動派工跳過此人</summary>
    public bool DispatchPaused { get; set; }

    /// <summary>
    /// 這位處理人名下進行中的交辦單數。只在「儲存使用者」的回應填入（停用帳號後畫面據此提示要改派或結案），
    /// 清單與詳情不帶（恆為 0）。
    /// </summary>
    public int ActiveWorkOrders { get; set; }
}

/// <summary>
/// 使用者詳細（docs/archive/FEEDBACK-11-PLAN.md §3）：管理視角的單一使用者全貌。
/// 工作負載（進行中案件／被指派風險日）**不在這裡**——前端另打既有的
/// `api/handlers/{id}/workload`，不重複第二套投影規則。
/// </summary>
public class UserDetailDto
{
    public UserDto User { get; set; } = new();

    /// <summary>所屬群組（含角色，用來說明「他能用哪些功能」）</summary>
    public List<UserGroupDto> Groups { get; set; } = new();

    /// <summary>
    /// 由所屬群組角色推導的能力字串；**含負責人隱含能力**（§2b）——
    /// 「他為什麼能標記處理狀態」在這裡看得到答案。
    /// </summary>
    public List<string> Capabilities { get; set; } = new();

    /// <summary>此人（不是檢視者）看得到的主機，含來源標示</summary>
    /// <summary>看得到的主機數；清單本身走分頁端點 <c>GET api/admin/users/{id}/visible-hosts</c></summary>
    public int VisibleHostCount { get; set; }

    /// <summary>
    /// 被指派歷程：以問題案件（<c>IssueCase</c>）為事實來源，新到舊。
    /// **刻意不用稽核表反查**——稽核有保留天數且要比對 detail JSON，案件本身就是指派的第一手紀錄。
    /// 誠實邊界：案件只保存**目前**處理人，被改派走的案件不再出現在這裡
    /// （那次改派記在該主機的處理歷程 `case_reassign`）。
    /// </summary>
    public List<UserAssignmentHistoryDto> AssignmentHistory { get; set; } = new();
}

/// <summary>
/// 此人看得到的一台主機。<see cref="ViaOwner"/>／<see cref="ViaGroup"/> 是「為什麼看得到」——
/// 兩條路徑可同時成立（既是負責人、部門群組也被授權），因此不是二選一的列舉。
/// </summary>
public class UserVisibleHostDto
{
    public long HostId { get; set; }
    public string HostName { get; set; } = string.Empty;
    public string? IpAddress { get; set; }
    public string? Os { get; set; }
    public List<string> GroupNames { get; set; } = new();

    /// <summary>經群組授權矩陣看得到</summary>
    public bool ViaGroup { get; set; }

    /// <summary>身為這台主機的負責人而看得到（§2b）</summary>
    public bool ViaOwner { get; set; }
}

/// <summary>被指派歷程的一列（案件生命週期事件）</summary>
public class UserAssignmentHistoryDto
{
    public string CaseId { get; set; } = string.Empty;
    public long? HostId { get; set; }
    public string HostName { get; set; } = string.Empty;
    public string IssueLabel { get; set; } = string.Empty;

    /// <summary>案件目前狀態（含結案類；改派時為 "reassigned"）</summary>
    public string Status { get; set; } = string.Empty;
    public string StatusText { get; set; } = string.Empty;

    /// <summary>true＝案件已結案（或已改派走）；false＝仍在此人名下進行中</summary>
    public bool Closed { get; set; }

    /// <summary>建案時間與建案者帳號（誰把這件事交辦給他）</summary>
    public DateTime CreatedAt { get; set; }

    public string CreatedByAccount { get; set; } = string.Empty;

    public DateTime? ClosedAt { get; set; }

    /// <summary>案件涵蓋的風險日區間（首見～最近掛接）</summary>
    public string FirstLinkedDate { get; set; } = string.Empty;
    public string LastLinkedDate { get; set; } = string.Empty;

    /// <summary>案件所屬交辦單；舊案件未整併時為 null</summary>
    public long? WorkOrderId { get; set; }

    /// <summary>選填：若案件被改派，記錄新處理人顯示名稱</summary>
    public string? NewHandler { get; set; }
}

public class SaveUserRequest
{
    [Required(ErrorMessage = "請輸入帳號")]
    [StringLength(255, ErrorMessage = "帳號長度不可超過 255 字元")]
    public string Account { get; set; } = string.Empty;

    [StringLength(255)]
    public string DisplayName { get; set; } = string.Empty;

    [StringLength(255)]
    public string? Email { get; set; }

    public bool Active { get; set; } = true;

    /// <summary>
    /// 開啟編輯時讀到的 <see cref="UserDto.Version"/>。帳號已存在時必填（空白或與伺服器當下不同＝409，資料不變）；
    /// 新增帳號不需要。
    /// </summary>
    [StringLength(64)]
    public string? Version { get; set; }

    /// <summary>
    /// true＝這次是「新增使用者」。伺服器看到此旗標且帳號已存在時回「帳號已存在」的驗證錯誤，而不是版本衝突（409）；
    /// 未帶（false）＝編輯，沒帶版本或版本過期仍是 409。
    /// </summary>
    public bool IsNew { get; set; }

    /// <summary>
    /// 編輯視窗勾選的群組，與基本資料同一個請求、同一個版本比對。
    /// null（不帶）＝不動群組，沿用伺服器當下的值——只改基本資料不會以開啟視窗時的群組快照覆蓋；
    /// 空陣列＝清空群組。
    /// </summary>
    public List<long>? GroupIds { get; set; }
}

public class SetUserGroupsRequest
{
    public List<long> GroupIds { get; set; } = new();
}

public class SetUserDispatchPausedRequest
{
    public bool Paused { get; set; }
}

/// <summary>暫停或恢復接單的回應：畫面在暫停且進行中單數不為 0 時提示管理者</summary>
public class SetUserDispatchPausedResultDto
{
    /// <summary>這位處理人名下進行中的交辦單數（暫停接單不影響既有單，單仍在他名下）</summary>
    public int ActiveWorkOrders { get; set; }
}

/// <summary>
/// 一次新增多個帳號（docs/archive/HISTORY.md #7）。只填帳號＋所屬群組——顯示名稱與 Email
/// 由伺服器端決定（顯示名稱＝帳號、Email 留空），前端多筆模式因此隱藏這兩個欄位。
/// </summary>
public class BatchCreateUsersRequest
{
    [Required(ErrorMessage = "請輸入至少一個帳號")]
    public List<string> Accounts { get; set; } = new();

    public List<long> GroupIds { get; set; } = new();

    public bool Active { get; set; } = true;

    /// <summary>已存在的帳號是否以這批勾選的群組覆蓋其權限；false（預設）＝跳過已存在帳號</summary>
    public bool OverwriteExisting { get; set; }
}

public class BatchCreateUsersResultDto
{
    public List<string> Created { get; set; } = new();

    /// <summary>已存在且 OverwriteExisting=true，群組已被整組取代</summary>
    public List<string> Overwritten { get; set; } = new();

    /// <summary>已存在但 OverwriteExisting=false，維持原樣未動</summary>
    public List<string> Skipped { get; set; } = new();

    /// <summary>去除空白行、去重後，因超長等原因不合格而被捨棄的筆數</summary>
    public int InvalidCount { get; set; }
}

public class UserGroupDto
{
    public long GroupId { get; set; }
    public string GroupName { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;
    public bool Builtin { get; set; }
    public bool Active { get; set; }
    public int MemberCount { get; set; }

    /// <summary>派工池：此群組的成員為夜間自動派工的候選人</summary>
    public bool DispatchPool { get; set; }
}

public class SetGroupDispatchPoolRequest
{
    public bool InPool { get; set; }
}

public class SaveUserGroupRequest
{
    public long GroupId { get; set; }

    [Required(ErrorMessage = "請輸入群組名稱")]
    [StringLength(100, ErrorMessage = "群組名稱長度不可超過 100 字元")]
    public string GroupName { get; set; } = string.Empty;

    /// <summary>User | Dev | Manager | Admin。builtin 群組不可變更</summary>
    public string Role { get; set; } = "User";

    public bool Active { get; set; } = true;
}

public class HostGroupDto
{
    public long GroupId { get; set; }
    public string GroupName { get; set; } = string.Empty;
    public bool Active { get; set; }
    public int HostCount { get; set; }

    /// <summary>
    /// 看得到這個主機群組的啟用派工池群組數（<c>DispatchReadinessService</c> 的判定）。0＝沒有派工池群組看得到，群組內的主機不會被自動派工；
    /// null＝不適用：群組停用、沒有啟用主機（空群組不算），或派工池沒有可接單的成員而無從比對。
    /// </summary>
    public int? VisiblePoolGroups { get; set; }
}

public class SaveHostGroupRequest
{
    public long GroupId { get; set; }

    [Required(ErrorMessage = "請輸入群組名稱")]
    [StringLength(100, ErrorMessage = "群組名稱長度不可超過 100 字元")]
    public string GroupName { get; set; } = string.Empty;

    public bool Active { get; set; } = true;
}

// ── 批次加入群組成員（網段／關鍵字，docs/archive/HISTORY.md §3）─────────────

public class HostGroupMemberQueryRequest
{
    /// <summary>網段：CIDR（192.168.0.0/24）或萬用字元（192.168.0.*）或單一 IP</summary>
    public string? Pattern { get; set; }

    /// <summary>關鍵字：比對 hostname 或 IP（Pattern 與 Query 擇一）</summary>
    public string? Query { get; set; }

    /// <summary>預覽的頁碼（從 1 起算）</summary>
    public int Page { get; set; } = 1;

    /// <summary>預覽每頁筆數（預設 50）</summary>
    public int PageSize { get; set; } = 50;
}

/// <summary>預覽命中的主機——含現有群組（顯性通知已屬其他群組）與是否已在目標群組</summary>
public class HostGroupMemberCandidateDto
{
    public long HostId { get; set; }
    public string HostName { get; set; } = string.Empty;
    public string? IpAddress { get; set; }
    public List<string> CurrentGroups { get; set; } = new();
    public bool InOtherGroups { get; set; }
    public bool AlreadyInTarget { get; set; }
}

public class HostGroupMemberPreviewDto
{
    public long GroupId { get; set; }
    public string GroupName { get; set; } = string.Empty;
    public int MatchCount { get; set; }
    public int InOtherGroupsCount { get; set; }

    /// <summary>命中的主機中已在本群組的台數（前端算「全部加入」實際會加幾台）</summary>
    public int AlreadyInTargetCount { get; set; }

    public int Page { get; set; }
    public int PageSize { get; set; }

    /// <summary>只含當頁</summary>
    public List<HostGroupMemberCandidateDto> Candidates { get; set; } = new();
}

public class AddHostGroupMembersRequest
{
    public List<long> HostIds { get; set; } = new();

    /// <summary>
    /// true＝忽略 <see cref="HostIds"/>，以 <see cref="Pattern"/>／<see cref="Query"/> 重新比對，
    /// 加入所有尚未在群組的命中主機（預覽之後才新增的符合主機也會被加入）
    /// </summary>
    public bool AllMatching { get; set; }

    /// <summary>AllMatching 的比對條件：網段（與預覽同語意）</summary>
    public string? Pattern { get; set; }

    /// <summary>AllMatching 的比對條件：關鍵字（與預覽同語意）</summary>
    public string? Query { get; set; }

    /// <summary>同時把這些主機移出其原本所屬的其他主機群組（預設否，僅加入）</summary>
    public bool RemoveFromOthers { get; set; }
}

/// <summary>「目前成員」頁籤用：本群組現有成員，附帶移除後是否會變未分組的判斷依據</summary>
public class HostGroupMemberDto
{
    public long HostId { get; set; }
    public string HostName { get; set; } = string.Empty;
    public string? IpAddress { get; set; }

    /// <summary>扣除本群組後，此主機仍隸屬的其他群組數；0 代表移除後會變成未分組</summary>
    public int OtherGroupCount { get; set; }
}

/// <summary>加入成員的結果：實際加入的台數（略過的不計）</summary>
public class AddHostGroupMembersResultDto
{
    /// <summary>這次新加入本群組的台數（原本就在本群組的不算）</summary>
    public int AddedCount { get; set; }

    /// <summary>勾「移出原群組」時，原本就在本群組、這次只被移出其他群組的台數</summary>
    public int MovedFromOthersCount { get; set; }
}

public class RemoveHostGroupMembersRequest
{
    public List<long> HostIds { get; set; } = new();
}

/// <summary>授權矩陣：列＝使用者群組、欄＝主機群組</summary>
public class AccessMatrixDto
{
    public List<AccessMatrixRowDto> UserGroups { get; set; } = new();
    public List<HostGroupDto> HostGroups { get; set; } = new();
}

public class AccessMatrixRowDto
{
    public long UserGroupId { get; set; }
    public string UserGroupName { get; set; } = string.Empty;
    public bool Active { get; set; }
    public List<long> GrantedHostGroupIds { get; set; } = new();
}

/// <summary>授權寫入只有增減一種形式：伺服器以當下資料庫狀態套用，不收整份清單（避免舊畫面互相覆蓋）</summary>
public class SetAccessRequest
{
    /// <summary>要新增授權的主機群組；null＝沒提供（與空陣列不同：兩者都沒提供視為舊格式請求，回驗證錯誤）</summary>
    public List<long>? Grant { get; set; }

    /// <summary>要收回授權的主機群組；null＝沒提供</summary>
    public List<long>? Revoke { get; set; }
}

/// <summary>增減套用後，該使用者群組的完整授權清單（前端以它重繪整列）</summary>
public class AccessChangeResultDto
{
    public List<long> GrantedHostGroupIds { get; set; } = new();
}

public class HostDto
{
    public long HostId { get; set; }
    public string HostName { get; set; } = string.Empty;

    /// <summary>Sentinel 回報的主機名稱（批次回填，唯讀）——NetIQ 主機以 IP 登錄時的辨識依據</summary>
    public string? DisplayName { get; set; }

    public string? IpAddress { get; set; }
    public string? NetiqServer { get; set; }
    public string RoleDesc { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;

    /// <summary>'windows' | 'linux'——決定套用哪個平台的規則面（docs/LINUX-RULES.md）</summary>
    public string Os { get; set; } = "windows";

    /// <summary>'core' | 'standard' | 'test'（回饋十九輪批次G，純人工分類）</summary>
    public string Tier { get; set; } = "standard";

    /// <summary>Tier 的中文顯示（核心／一般／測試）</summary>
    public string TierText { get; set; } = "一般";

    public bool Active { get; set; }
    public long? MergedInto { get; set; }
    public DateTime? LastReportAt { get; set; }

    /// <summary>建立時間——「未回報」告警的寬限期依據，剛匯入的主機不該立刻被當成無回報（定案 9）</summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>與主機清單篩選共用的未回報判定。</summary>
    public bool IsSilent { get; set; }

    public List<long> GroupIds { get; set; } = new();
    public List<string> GroupNames { get; set; } = new();
    public List<long> OwnerUserIds { get; set; } = new();
    public List<string> OwnerNames { get; set; } = new();

    /// <summary>可編輯欄位的內容版本（HostVersion），儲存時送回</summary>
    public string Version { get; set; } = string.Empty;

    /// <summary>
    /// 重算今日 PRTG 對應的警告（null＝正常或不需要重算）。主機已經存好了，
    /// 重算失敗只代表「對應要等下次夜間批次才會跟上」——把它說出來，
    /// 否則使用者改完 IP 卻看到 PRTG 區塊還是舊的，會以為是存檔沒生效。
    /// </summary>
    public string? RemapWarning { get; set; }

    /// <summary>
    /// 未回報主機的 PRTG 現況提示：no-map | down | unknown | up（PrtgPresenceHint 常數）。
    /// 非未回報主機、或 PRTG 未啟用時為 null。
    /// </summary>
    public string? PrtgHint { get; set; }

    /// <summary>PRTG 結構鏡像從未同步或超過 2 天沒同步——提示可能已過時</summary>
    public bool PrtgHintStale { get; set; }

}

public class SaveHostRequest
{
    [Required(ErrorMessage = "請輸入主機名稱")]
    [StringLength(255, ErrorMessage = "主機名稱長度不可超過 255 字元")]
    public string HostName { get; set; } = string.Empty;

    [StringLength(45)]
    public string? IpAddress { get; set; }

    [StringLength(50)]
    public string? NetiqServer { get; set; }

    [StringLength(500)]
    public string? RoleDesc { get; set; }

    /// <summary>'windows'（預設）| 'linux'</summary>
    public string Os { get; set; } = "windows";

    /// <summary>'core' | 'standard'（預設）| 'test'（回饋十九輪批次G）</summary>
    public string Tier { get; set; } = "standard";

    public bool Active { get; set; } = true;

    /// <summary>true＝這次是「新增主機」：名稱已存在就拒絕。省略＝false（編輯既有主機要帶 Version）</summary>
    public bool IsNew { get; set; }

    /// <summary>開啟編輯時讀到的版本；編輯既有主機必填</summary>
    public string? Version { get; set; }

    /// <summary>null＝不動群組；空清單＝全部拿掉</summary>
    public List<long>? GroupIds { get; set; }

    /// <summary>null＝不動負責人；空清單＝全部拿掉</summary>
    public List<long>? OwnerUserIds { get; set; }
}

/// <summary>批次設定分級（回饋十九輪批次G，同 SetGroupsBatchRequest 一次 Mutate 完成整批的理由）</summary>
public class SetTierBatchRequest
{
    public List<long> HostIds { get; set; } = new();

    /// <summary>'core' | 'standard' | 'test'</summary>
    public string Tier { get; set; } = "standard";
}

public class SetIdsRequest
{
    public List<long> Ids { get; set; } = new();
}

/// <summary>批次改群組（docs/archive/FEEDBACK-5-PLAN.md §8）</summary>
public class SetGroupsBatchRequest
{
    public List<long> HostIds { get; set; } = new();
    public List<long> GroupIds { get; set; } = new();

    /// <summary>"add"（加入，保留既有群組）｜ "replace"（取代，改為僅這些群組）</summary>
    public string Mode { get; set; } = "add";
}

public class HostGroupsBatchResultDto
{
    public int UpdatedCount { get; set; }
    public List<SkippedHostDto> Skipped { get; set; } = new();

    /// <summary>
    /// 這次設定的目標群組中，沒有任何派工池群組看得到的（僅在有主機被更新時評估）：
    /// 這些群組的主機不會被自動派工，畫面提示並附「去授權」。群組停用、空群組、派工池沒有可接單成員時不列。
    /// </summary>
    public List<HostGroupNoPoolDto> NoPoolGroups { get; set; } = new();
}

public class HostGroupNoPoolDto
{
    public long GroupId { get; set; }
    public string GroupName { get; set; } = string.Empty;
}

/// <summary>批次設定分級的結果（回饋十九輪批次G，形狀同 HostGroupsBatchResultDto）</summary>
public class HostTierBatchResultDto
{
    public int UpdatedCount { get; set; }
    public List<SkippedHostDto> Skipped { get; set; } = new();
}

/// <summary>批次指派負責人（回饋第 50 輪批次F-2）</summary>
public class SetOwnersBatchRequest
{
    public List<long> HostIds { get; set; } = new();
    public List<long> OwnerUserIds { get; set; } = new();

    /// <summary>"replace"（改為僅這些人）｜ "add"（加入）｜ "remove"（移除）</summary>
    public string Mode { get; set; } = "add";
}

/// <summary>批次指派負責人的結果：附更新後的主機列，前端就地替換不整頁重載</summary>
public class HostOwnersBatchResultDto
{
    public int UpdatedCount { get; set; }
    public List<HostDto> Hosts { get; set; } = new();
}

public class SkippedHostDto
{
    public string HostName { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
}

public class MergeHostRequest
{
    public long SourceHostId { get; set; }
    public long TargetHostId { get; set; }
}

/// <summary>主篩選列的主機選單項目（已依授權過濾）</summary>
public class VisibleHostDto
{
    public long HostId { get; set; }
    public string HostName { get; set; } = string.Empty;

    /// <summary>Sentinel 回報的顯示名稱（NetIQ 主機以 IP 登錄時用來認人）；沒有為 null</summary>
    public string? DisplayName { get; set; }

    /// <summary>最近已知 IP（顯示線索）；沒有為 null</summary>
    public string? IpAddress { get; set; }
    public string RoleDesc { get; set; } = string.Empty;
    public DateTime? LastReportAt { get; set; }
}

/// <summary>
/// 主機查詢結果（體檢 X4）。**為什麼不直接回一個陣列**：autocomplete 的結果有 20 筆上限，
/// 只回陣列的話畫面無從得知「還有更多」——2000 台環境輸入「SRV」可能有 500 台符合，
/// 使用者看到 20 筆會合理地認為只有這些。這與本專案自己的「涵蓋範圍要誠實顯示」原則相牴觸
/// （掃描結果、隱藏問題數都有誠實申報，唯獨這裡沒有）。
/// </summary>
/// <summary>
/// 「全選符合目前篩選的主機」的結果（體檢 X3）。回 id 清單而不是直接執行寫入：
/// 批次改群組的既有端點會逐台檢查（已併入的主機略過並回報）並寫一筆彙總稽核，
/// 讓全選走同一條寫入路徑，就不會有第二套規則與第二份稽核格式。
/// </summary>
public class HostIdListDto
{
    public List<long> HostIds { get; set; } = new();

    /// <summary>主機編號 → 負責人編號（沒有負責人的主機不列）：批次「移除」要知道別頁主機掛著誰</summary>
    public Dictionary<long, List<long>> OwnerUserIds { get; set; } = new();

    /// <summary>符合篩選的主機總數（截斷前）</summary>
    public int Total { get; set; }

    /// <summary>true＝超過單次上限，畫面必須說明要分批</summary>
    public bool Truncated { get; set; }
}

public class VisibleHostListDto
{
    public List<VisibleHostDto> Items { get; set; } = new();

    /// <summary>符合條件的總數（未受上限截斷）</summary>
    public int Total { get; set; }

    /// <summary>true＝顯示的筆數少於 Total，畫面必須說出來</summary>
    public bool Truncated { get; set; }
}

/// <summary>主機群組篩選選項（§5.4 D-4）——比完整 HostGroupDto 精簡，一般使用者用不到 MemberCount/Active</summary>
public class HostGroupOptionDto
{
    public long GroupId { get; set; }
    public string GroupName { get; set; } = string.Empty;
}
