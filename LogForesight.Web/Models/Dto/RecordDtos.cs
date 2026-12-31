using LogForesight.Core.Service;

namespace LogForesight.Web.Models.Dto;

/// <summary>
/// 問題查詢「依問題」視角的分頁結果（回饋二十輪 B2）：在既有分頁結果上附加去重主機總數，
/// 供前端顯示「共 N 台主機（去重）」與風險類型卡對齊。
/// </summary>
public class IssueSearchResultDto : PagedResult<IssueGroupDto>
{
    /// <summary>期間內符合條件的問題所影響的相異存活主機去重計數（定義同風險類型卡的主機數）</summary>
    public int DistinctHostCount { get; set; }

    /// <summary>目前靜音中、在同一組期間／可見範圍下有出現但未列出的相異問題數</summary>
    public int MutedIssueCount { get; set; }
}

/// <summary>問題查詢的清單列</summary>
public class RecordListItemDto
{
    public long HostId { get; set; }
    public string HostName { get; set; } = string.Empty;
    public string Date { get; set; } = string.Empty;
    public string RiskLevel { get; set; } = string.Empty;
    public string Headline { get; set; } = string.Empty;
    public int ErrorCount { get; set; }
    public int WarningCount { get; set; }

    /// <summary>當日出現的風險類型（依最高嚴重度排序）</summary>
    public List<string> Categories { get; set; } = new();

    /// <summary>有關聯訊號（攻擊鏈/故障鏈）——緊急程度排序的第二順位依據</summary>
    public bool HasCorrelation { get; set; }

    /// <summary>資料不完整或 Security log 未讀取，清單上要標示「沒告警 ≠ 沒問題」</summary>
    public bool HasCoverageGap { get; set; }

    public bool AiAnalyzed { get; set; }

    /// <summary>當日沒有日誌分析、只有 PRTG 訊號的主機日（<c>AnalysisLogSource.Prtg</c>），清單標「PRTG」徽章</summary>
    public bool PrtgOnly { get; set; }

    /// <summary>統計已完成、AI 分析還在排隊或執行中（docs/archive/FEEDBACK-12-PLAN.md §3.5）——
    /// 與 AiAnalyzed=false 不同：那是「AI 已定案不需要或已嘗試但失敗」，這是「還沒定案」。
    /// 前端顯示「AI 分析中」而非「統計模式」，避免看起來像失敗。</summary>
    public bool AiPending { get; set; }

    /// <summary>AI 回覆格式異常而降級的次數（0＝沒降級過）。前端以 <c>aiStateOf</c> 搭配 <see cref="AiPending"/> 判定
    /// 「降級待補（第 N 次）」「已放棄」；已恢復成功的主機日次數仍保留，但不待補、未達上限，畫面視為一般完成。</summary>
    public int AiDegradedAttempts { get; set; }

    /// <summary>AI 狀態代碼（<c>HostDayAiStatus</c>）：retry／pending／abandoned／done／not-needed／none。</summary>
    public string? AiState { get; set; }

    /// <summary>處理狀態（由問題層級推導：全結案→已處理、部分→處理中、未標記→退回日層級）</summary>
    public string HandlingStatus { get; set; } = HandlingStatuses.Open;
    public string HandlingStatusText { get; set; } = string.Empty;

    /// <summary>
    /// 處理人 Id（docs/archive/FEEDBACK-4-PLAN.md §6）——供前端把處理人姓名連到
    /// 「/handlers/{id}」工作頁；日層級未指派、案件 fallback 也沒有時為 null。
    /// </summary>
    public long? HandlerId { get; set; }

    /// <summary>處理人顯示名稱（§9 起為純顯示名，不含後綴；(帳號) 與「（案件）」由前端組）</summary>
    public string? HandlerName { get; set; }

    /// <summary>處理人帳號（§9：前端以 formatUserName 組「顯示名稱(帳號)」）</summary>
    public string? HandlerAccount { get; set; }

    /// <summary>處理人來自案件 fallback（Q5）：前端於名稱後加「（案件）」標示</summary>
    public bool HandlerFromCase { get; set; }

    public bool IsOverdue { get; set; }

    /// <summary>當日問題結案進度（清單顯示 N/M 已處理）；TotalIssues 為 0 時前端不顯示</summary>
    public int TotalIssues { get; set; }
    public int ClosedIssues { get; set; }
}

/// <summary>
/// 問題查詢「依主機」視角的彙總列（把同一台主機的多天合併成一列）。
/// 回答的是「哪台主機在這段期間最該擔心」，與明細視角看的是同一批紀錄、同一組篩選。
/// </summary>
public class RecordHostGroupDto
{
    public long HostId { get; set; }
    public string HostName { get; set; } = string.Empty;
    public int HighRiskDays { get; set; }
    public int MediumRiskDays { get; set; }
    public int LowRiskDays { get; set; }

    /// <summary>有關聯訊號（攻擊鏈／故障鏈）的日數——緊急程度排序的第二順位</summary>
    public int CorrelationDays { get; set; }

    /// <summary>期間內出現過的風險類型（跨日去重，依最高嚴重度排序）</summary>
    public List<string> Categories { get; set; } = new();

    public string LatestDate { get; set; } = string.Empty;
    public string LatestRiskLevel { get; set; } = string.Empty;
    public string LatestHeadline { get; set; } = string.Empty;
    public bool LatestAiPending { get; set; }
    public int LatestAiDegradedAttempts { get; set; }

    /// <summary>最新一天的 AI 狀態代碼，見 <see cref="RecordListItemDto.AiState"/>。</summary>
    public string? AiState { get; set; }
}

/// <summary>
/// 問題查詢「依日期」視角的彙總列（把同一天的多台主機合併成一列）。
/// 回答的是「哪一天整體最不平靜」，適合看事件是否集中爆發。
/// </summary>
public class RecordDateGroupDto
{
    public string Date { get; set; } = string.Empty;
    public int HighRiskHosts { get; set; }
    public int MediumRiskHosts { get; set; }
    public int LowRiskHosts { get; set; }

    /// <summary>當天有關聯訊號的主機數</summary>
    public int CorrelationHosts { get; set; }

    /// <summary>當天出現過的風險類型（跨主機去重，依最高嚴重度排序）</summary>
    public List<string> Categories { get; set; } = new();

    /// <summary>當天有風險紀錄的主機數（去重）</summary>
    public int HostCount { get; set; }
}

/// <summary>
/// 問題查詢「依問題」視角的彙總列（docs/archive/FEEDBACK-4-PLAN.md §4）：一列一個問題
/// （Source＋EventId），回答「這個問題影響多大範圍、誰在處理」。
/// </summary>
public class IssueGroupDto
{
    public string Source { get; set; } = string.Empty;
    public int EventId { get; set; }

    /// <summary>
    /// 顯示用的問題名稱（<see cref="IssueNames.For"/>，全站問題名稱的唯一出口）：事件編號大於 0 是「來源 EventId 編號」，
    /// 為 0（Linux、PRTG）只顯示來源，不顯示「0」。一列一個問題（來源＋事件編號）；前端一律用它，不自行組「來源 (編號)」。
    /// </summary>
    public string IssueLabel { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;

    /// <summary>期間內這個問題出現過的最高嚴重度</summary>
    public string MaxSeverity { get; set; } = string.Empty;

    /// <summary>影響範圍：出現過這個問題的相異主機數</summary>
    public int HostCount { get; set; }

    /// <summary>這個問題已在進行中交辦單內的主機數（分母是 HostCount）</summary>
    public int AssignedHostCount { get; set; }

    /// <summary>出現過的主機日總數（同一台主機多天各算一次）</summary>
    public int DayCount { get; set; }

    /// <summary>全部主機加總的事件次數</summary>
    public int TotalCount { get; set; }

    public string LastSeen { get; set; } = string.Empty;

    // ── 時間形狀（docs/archive/SCALE-ISSUE-FIRST-PLAN.md §10.3／P5）──────────────────
    // 需求「同時顯示包含此問題的主機數量與**期間跨度**」的後半：只有「最近出現」
    // 回答不了「這是老問題還是新問題／天天都有還是零星爆發」。
    // 這幾個欄位全由本群組既有的紀錄推導，不需要額外查詢。

    /// <summary>期間內最早出現的日期——與 <see cref="LastSeen"/> 合為「涵蓋範圍」</summary>
    public string FirstSeen { get; set; } = string.Empty;

    /// <summary>相異出現日數（密度的分子）</summary>
    public int ActiveDays { get; set; }

    /// <summary>查詢期間的天數（密度的分母）。「2/90 天」與「90/90 天」是完全不同的問題</summary>
    public int PeriodDays { get; set; }

    /// <summary>距今幾天沒再出現（0＝今天還在發生）。回答「還要不要處理，還是已經自己好了」</summary>
    public int DaysSinceLastSeen { get; set; }

    /// <summary>期間內是否曾命中「重大」旗標（過去只在詳情頁看得到，清單上缺這個維度）</summary>
    public bool ElevatesDayRisk { get; set; }

    public string? KnownIssue { get; set; }

    /// <summary>白話說明（取自命中規則的 PlainExplanation；未命中或規則無說明時為 null）</summary>
    public string? PlainExplanation { get; set; }

    /// <summary>
    /// 命中規則的 Id（與白話說明同一個查法：<c>KnownIssueCatalog.FindRuleByAggregateKey</c>）；未命中、規則已退役為 null。
    /// 「調整這條規則」的目的地；不分檢視者（規則 Id 不是敏感資料，能不能開規則頁由畫面依 Maintain 決定、後端另擋），
    /// 所以不影響依檢視者分流的快取。
    /// </summary>
    public string? RuleId { get; set; }

    /// <summary>「N 台未處理／M 台處理中／K 台已處理」三態摘要（依各主機進行中案件與
    /// 最近一次出現的標記彙總）</summary>
    public string HandlingSummary { get; set; } = string.Empty;

    /// <summary>處理概況：未處理台數（與 HandlingSummary 來源一致）</summary>
    public int UnhandledCount { get; set; }

    /// <summary>處理概況：處理中台數（與 HandlingSummary 來源一致）</summary>
    public int InProgressCount { get; set; }

    /// <summary>處理概況：已處理台數（與 HandlingSummary 來源一致）。只算有人標記的結案類；不含 <see cref="DefaultIgnoredCount"/></summary>
    public int ResolvedCount { get; set; }

    /// <summary>
    /// 處理概況：預設不處理的台數。一台主機算一台，條件是這台主機在這個問題上的每個出現點都沒有任何標記
    /// （沒有進行中案件、沒有逐日處理標記），只因嚴重度不在「需處理」名單內而被視為已處理。
    /// 沒有任何一台時為 0。與 <see cref="ResolvedCount"/> 不合計：未處理＋處理中＋已處理＋預設不處理＝受影響主機數。
    /// </summary>
    public int DefaultIgnoredCount { get; set; }

    /// <summary>群組層級處理概況的對外三態（§10 篩選用）：open｜in_progress｜resolved
    /// ——有未處理→open，否則有處理中→in_progress，否則 resolved</summary>
    public string GroupStatus { get; set; } = string.Empty;

    /// <summary>進行中案件的處理人（去重、依姓名排序）——帶 Id 讓前端把姓名連到
    /// 處理人工作頁（docs/archive/FEEDBACK-4-PLAN.md §4/§6）；超過 3 人的「○○○ 等 N 人」收斂
    /// 由前端做（伺服器端收斂成純文字，收斂後的第一個名字就沒有 Id 可連了）</summary>
    public List<IssueGroupHandlerDto> Handlers { get; set; } = new();

    /// <summary>這個問題的問題負責人（回饋十八輪批次F，若有指派規則）——與 Handlers（進行中案件的
    /// 處理人）是不同概念：這是「歸誰管」的長期屬性，Handlers 是「現在誰在處理」的事件層級指派，
    /// 兩者可以不同（同 WebHost.OwnerUserIds 與 RecordHandling.HandlerId 的既有區分）。空清單＝
    /// 沒有指派問題負責人規則。</summary>
    public List<string> IssueOwnerNames { get; set; } = new();

    // ── 機房級基準線（回饋十九輪批次G1，語意同 IssueRankingDto 同名欄位）───────

    public double? BaselineMedianHostCount { get; set; }
    public int? BaselineLatestHostCount { get; set; }
    public double? BaselineDeviationMultiplier { get; set; }
    public int BaselineOccurrenceDays { get; set; }

    /// <summary>問題在整個機房第一次出現的日期（回饋十九輪批次G4，不受查詢期間截斷）</summary>
    public string FleetFirstSeen { get; set; } = string.Empty;
}

/// <summary>依問題視角「處理人」欄的單一處理人（姓名＋工作頁連結用的 Id）</summary>
/// <summary>依問題視角展開列的一列：這個問題在一台主機上的出現情形（<c>GET api/records/issue-hosts</c>）</summary>
public class IssueHostRowDto
{
    public long HostId { get; set; }
    public string HostName { get; set; } = string.Empty;

    /// <summary>期間內有這個問題的天數（合併主機的同一天只算一天）</summary>
    public int DayCount { get; set; }

    public string LastSeen { get; set; } = string.Empty;

    /// <summary>最近出現日＝期間最後一天（畫面標「仍在發生」）</summary>
    public bool OngoingAtPeriodEnd { get; set; }

    /// <summary>出現日（新到舊），最多 <c>RecordListQueryService.IssueHostDateTagLimit</c> 個</summary>
    public List<string> Dates { get; set; } = new();

    /// <summary>超過標籤上限沒列出的天數</summary>
    public int MoreDays { get; set; }

    /// <summary>期間內這個問題在這台主機的最高嚴重度</summary>
    public string MaxSeverity { get; set; } = string.Empty;

    /// <summary>處理概況（open／in_progress／resolved），同依問題列的判定：這台主機取最差狀態</summary>
    public string Status { get; set; } = HandlingStatuses.Open;

    /// <summary>進行中案件的處理人（顯示名稱(帳號)）；沒有案件為 null</summary>
    public string? HandlerName { get; set; }
}

public class IssueGroupHandlerDto
{
    public long HandlerId { get; set; }
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>顯示格式統一「顯示名稱(帳號)」的素材（docs/archive/FEEDBACK-8-PLAN.md #6）——
    /// 格式化本身是前端的事，這裡只補齊素材</summary>
    public string Account { get; set; } = string.Empty;
}

/// <summary>風險日詳情</summary>
public class RecordDetailDto
{
    public long HostId { get; set; }
    public string HostName { get; set; } = string.Empty;

    /// <summary>Sentinel 回報的主機名稱（NetIQ 來源專用）——NetIQ 主機以 IP 登錄，光看 HostName 認不出是哪台機器</summary>
    public string? HostDisplayName { get; set; }

    public string? HostIpAddress { get; set; }

    /// <summary>'windows' | 'linux'（docs/LINUX-RULES.md）</summary>
    public string HostOs { get; set; } = "windows";

    public string HostRoleDesc { get; set; } = string.Empty;
    public string Date { get; set; } = string.Empty;
    public string RiskLevel { get; set; } = string.Empty;

    /// <summary>日風險等級的判定依據說明（docs/archive/HISTORY.md #11），已轉為白話文字；
    /// null＝舊紀錄（本欄位問世前寫入），前端顯示通用說明。</summary>
    public string? RiskBasisText { get; set; }
    public LogForesight.Core.Models.HistoricalRiskReview? RiskReview { get; set; }
    public string? LogSource { get; set; }
    public string? LatestNetiqAttemptStatus { get; set; }
    public DateTime? LatestNetiqAttemptAtUtc { get; set; }
    public bool? PrtgSupplementEligible { get; set; }

    /// <summary>因全站嚴重度顯示設定被隱藏的問題數（0＝無隱藏或非 SiteHidden 模式）；
    /// 風險等級判定不受此設定影響，這個數字只用來解釋「為什麼看到的問題比判定依據少」</summary>
    public int HiddenIssueCount { get; set; }

    public string Headline { get; set; } = string.Empty;

    /// <summary>重點速報（brief，2～3 句、可直接照念）；空＝沒有</summary>
    public string Brief { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public string TrendAssessment { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty;
    public bool AiAnalyzed { get; set; }

    /// <summary>統計已完成、AI 分析還在排隊或執行中（docs/archive/FEEDBACK-12-PLAN.md §3.5），
    /// 見 <see cref="RecordListItemDto.AiPending"/> 的說明。</summary>
    public bool AiPending { get; set; }

    /// <summary>AI 回覆格式異常而降級的次數，見 <see cref="RecordListItemDto.AiDegradedAttempts"/> 的說明。</summary>
    public int AiDegradedAttempts { get; set; }

    /// <summary>AI 狀態代碼，見 <see cref="RecordListItemDto.AiState"/>。</summary>
    public string? AiState { get; set; }

    /// <summary>原始樣本訊息與詳情已超過保留期並清除（整列與統計欄、問題清單仍保留）</summary>
    public bool DetailPruned { get; set; }

    public int ErrorCount { get; set; }
    public int WarningCount { get; set; }
    public int AuditEventCount { get; set; }

    public List<IssueDto> TopIssues { get; set; } = new();
    public List<CategorySummaryDto> Categories { get; set; } = new();
    public List<string> TrendAlerts { get; set; } = new();
    public List<string> CorrelationAlerts { get; set; } = new();

    /// <summary>TrendAlerts 的結構化平行資料（回饋十五輪 C-1）：供頁內導航（點擊捲到對應問題
    /// 分節）。舊紀錄為空清單，前端據此降級回純文字顯示。</summary>
    public List<TrendAlertRefDto> TrendAlertRefs { get; set; } = new();

    /// <summary>CorrelationAlerts 的結構化平行資料（回饋十五輪 C-1）：供模式說明 popover 與
    /// 「抑制此模式」出口。</summary>
    public List<CorrelationAlertRefDto> CorrelationAlertRefs { get; set; } = new();

    /// <summary>因抑制設定未進 TrendAlerts、但原本會產生的告警文字（回饋十五輪 A/C）——
    /// 抑制關的是「要不要吵」不是「要不要記」，這裡誠實申報「暫時關掉的東西其實還在發生」。</summary>
    public List<string> SuppressedTrendAlerts { get; set; } = new();

    /// <summary>因抑制設定未進 CorrelationAlerts 的告警文字，語意同 SuppressedTrendAlerts。</summary>
    public List<string> SuppressedCorrelationAlerts { get; set; } = new();

    public List<DeepDiveDto> DeepDives { get; set; } = new();

    /// <summary>資料完整性申報（§「沒告警 ≠ 沒問題」）</summary>
    public bool DataIncomplete { get; set; }
    public bool? SecurityLogAvailable { get; set; }
    public List<string> UncoveredChecks { get; set; } = new();

    public bool HasReport { get; set; }
    /// <summary>Risk report content is awaiting background regeneration; null when whole-day status is not visible.</summary>
    public bool? RiskReportPending { get; set; }
    public WeeklyCheckupDto? WeeklyCheckup { get; set; }

    /// <summary>
    /// true＝檢視者只因為是案件處理人才看得到這一頁（docs/archive/FEEDBACK-10-PLAN.md §7）：
    /// 重點問題只剩被交辦的那些，整日敘事（白話總覽／關聯訊號／深入分析／報告全文）
    /// 已在後端清空。前端據此顯示「您以案件處理人身分檢視，僅顯示被指派的問題」，
    /// 讓使用者知道畫面是被裁剪過的，而不是這天真的只有這些事。
    /// </summary>
    public bool CaseGrantOnly { get; set; }

    /// <summary>目前登入者是否可維護處理狀態——前端據此決定逐列狀態是可操作還是唯讀（防線在後端）</summary>
    public bool CanHandle { get; set; }

    /// <summary>系統設定的未處理計算嚴重度——前端嚴重度篩選預設值依此初始化（見系統管理 > 設定）</summary>
    public List<string> UnhandledSeverities { get; set; } = new();

    /// <summary>層級顯示模式：DefaultHidden／Locked／GlobalFilter（見 SystemSettings.SeverityDisplayMode）</summary>
    public string SeverityDisplayMode { get; set; } = "DefaultHidden";
}

/// <summary>趨勢告警的結構化平行資料（回饋十五輪 C-1），對應 Core 的 TrendAlertRef</summary>
public class TrendAlertRefDto
{
    public string Text { get; set; } = string.Empty;

    /// <summary>Kind=signature 時的問題簽章鍵，供跳轉到對應的問題分節；其餘 Kind 為 null</summary>
    public string? IssueKey { get; set; }

    /// <summary>signature｜volume-error｜volume-audit</summary>
    public string Kind { get; set; } = "signature";
}

/// <summary>關聯告警的結構化平行資料（回饋十五輪 C-1），對應 Core 的 CorrelationAlertRef</summary>
public class CorrelationAlertRefDto
{
    public string Text { get; set; } = string.Empty;
    public string PatternId { get; set; } = string.Empty;
}

public class IssueDto
{
    public string LogName { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public int EventId { get; set; }
    public int Count { get; set; }
    public string Category { get; set; } = string.Empty;
    public string Severity { get; set; } = string.Empty;

    /// <summary>顯示用的來源＋事件標籤（LogIssueSignature.SourceEventLabel）：Windows 是
    /// 「{Source} EventId {EventId}」，Linux（EventId 恆為 0）改顯示「{Source}（規則Id）」，
    /// 前端一律用這個欄位取代自行組裝 "Source EventId N"，避免 Linux 出現無意義的 EventId 0。</summary>
    public string SourceEventLabel { get; set; } = string.Empty;

    /// <summary>命中即列為高風險日（docs/archive/HISTORY.md #1，B1 三級化）：前端顯示「重大」
    /// 徽章——這條問題就是讓當天判定為高風險日的原因，取代原本「嚴重」等級給人的直覺。</summary>
    public bool ElevatesDayRisk { get; set; }

    /// <summary>
    /// 這個問題的「不再打擾」滿 30 天會自動解除（目前規則嚴重度高或重大，見 <c>DismissalRelease.AppliesTo</c>）。
    /// 處理面板選到不處理類時據此換後果提示，前端不自己判斷嚴重度。
    /// </summary>
    public bool DismissalReleases { get; set; }

    public string? KnownIssue { get; set; }
    public string FirstSeen { get; set; } = string.Empty;
    public string LastSeen { get; set; } = string.Empty;
    /// <summary>Bounded source observations; fields absent from the native source remain null.</summary>
    public List<IssueSourceObservationDto> SourceObservations { get; set; } = new();
    public bool SourceObservationsTruncated { get; set; }
    public int DistinctMessageCount { get; set; }
    public string? KeyDetails { get; set; }

    /// <summary>登入失敗（4625／4771／Linux ssh 認證失敗）的結構化明細，非登入失敗簽章為 null。</summary>
    public List<LoginFailureDetailDto>? LoginFailureDetails { get; set; }

    /// <summary>截斷前的明細總次數——明細封頂 50 組，前端「另有 N 筆」不能拿封頂後的清單長度當全貌。</summary>
    public int LoginFailureTotalCount { get; set; }

    /// <summary>明細是否因封頂而截斷。</summary>
    public bool LoginFailureDetailsTruncated { get; set; }

    /// <summary>true＝此簽章判定為疑似殘留憑證重試（機械性重複，非攻擊）。</summary>
    public bool ResidualCredentialRetry { get; set; }

    /// <summary>殘留憑證重試（或 4740 由殘留觸發）的白話判定依據，未命中為 null。</summary>
    public string? ResidualCredentialBasis { get; set; }
    public List<string> SampleMessages { get; set; } = new();
    public PrtgTrendEvidence? PrtgTrendEvidence { get; set; }
    public bool Suppressed { get; set; }

    /// <summary>趨勢的白話描述（含比對數字），前端直接顯示不再自行組裝</summary>
    public string TrendText { get; set; } = string.Empty;
    public string Trend { get; set; } = string.Empty;

    /// <summary>問題簽章的穩定鍵（IssueSignatureKey）——逐列設定處理狀態時回傳給後端</summary>
    public string IssueKey { get; set; } = string.Empty;

    /// <summary>命中的規則 Id（未命中規則為 null）——標「已知雜訊」時可據此一鍵建立抑制規則</summary>
    public string? RuleId { get; set; }

    /// <summary>此問題的處理狀態（方案 B）：resolved/wont_fix/false_positive/known_noise/open，
    /// 空字串＝從未標記過（實際顯示是「未處理」還是自動推導的預設值，見下列兩個旗標）</summary>
    public string HandlingStatus { get; set; } = string.Empty;
    public string HandlingStatusText { get; set; } = string.Empty;

    /// <summary>
    /// true＝從未標記過且為低風險——前端顯示「不處理（預設）」而非「未處理」，
    /// 並提供「確認不處理」／「調回未處理」兩個動作（§5.1 D-1 #2）。
    /// </summary>
    public bool IsDefaultUnhandled { get; set; }

    /// <summary>
    /// true＝從未標記過，但同主機同簽章有已知雜訊記憶——前端顯示「已知雜訊（自動）」，
    /// 提供「調回未處理」動作（§5.1 D-1 #3）。與 IsDefaultUnhandled 互斥（記憶優先於低風險預設）。
    /// </summary>
    public bool IsAutoNoise { get; set; }

    /// <summary>記憶當初標記時留下的備註，IsAutoNoise 為 true 時才有意義</summary>
    public string? NoiseNote { get; set; }

    /// <summary>預計完成日（yyyy-MM-dd）——只有 HandlingStatus=in_progress 時才有意義</summary>
    public string? DueDate { get; set; }

    /// <summary>
    /// 這個問題目前的進行中案件（docs/archive/FEEDBACK-4-PLAN.md §2），null＝沒有進行中案件。
    /// 案件涵蓋這個問題的其他日子也會同步這個狀態——前端據此顯示「○○○ 處理中（1/10 起）」，
    /// 解釋為什麼某些問題的狀態會「自己動」。
    /// </summary>
    /// <summary>案件處理人 Id（docs/archive/FEEDBACK-4-PLAN.md §6）——供前端把案件徽章連到其工作頁</summary>
    public long? CaseHandlerId { get; set; }
    public string? CaseHandlerName { get; set; }

    /// <summary>案件處理人帳號（docs/archive/FEEDBACK-10-PLAN.md §6）：徽章顯示全站統一的
    /// 「顯示名稱(帳號)」格式，只給 DisplayName 組不出來</summary>
    public string? CaseHandlerAccount { get; set; }
    public string? CaseStatus { get; set; }
    public string? CaseFirstLinkedDate { get; set; }

    /// <summary>這個問題在本機的進行中案件所屬的交辦單；沒有案件或舊案件未整併時為 null</summary>
    public long? WorkOrderId { get; set; }

    /// <summary>
    /// true＝這個問題簽章在本主機更早的日期有結案過的紀錄（逐日標記或已結案案件皆算）
    /// ——docs/archive/FEEDBACK-5-PLAN.md §4「之前處理過的問題再次發生」。前端據此顯示「先前處理」
    /// 按鈕，點開 modal 打 <c>issue-history</c> 端點查詳情；本欄只是「有沒有」的旗標，
    /// 不帶內容，避免每個問題都攜帶一份可能用不到的歷史清單。
    /// </summary>
    public bool HasPriorHandling { get; set; }

    /// <summary>這一列是否被靜音（與讀取側排除 <c>IssueExclusion.IsMuted(來源, 事件編號, 紀錄日)</c> 同一判定）</summary>
    public bool IsMuted { get; set; }

    /// <summary>顯示用的靜音區間起日（yyyy-MM-dd）：紀錄日所在區間優先，否則今天所在區間；都沒有為 null</summary>
    public string? MuteFrom { get; set; }

    /// <summary>顯示用的靜音區間迄日（yyyy-MM-dd），取法同 <see cref="MuteFrom"/></summary>
    public string? MuteTo { get; set; }

    /// <summary>該區間的靜音原因</summary>
    public string? MuteReason { get; set; }

    /// <summary>該區間的設定者帳號</summary>
    public string? MutedByAccount { get; set; }

    /// <summary>
    /// 規則命中問題的處置參考（知識庫），null＝未命中規則或該規則無知識內容。
    /// 掛在問題列下方（可展開），讓「這個問題怎麼辦」與問題本身直接對齊，
    /// 不必再到獨立的深入分析卡玩多對多連連看。
    /// </summary>
    public IssueGuidanceDto? Guidance { get; set; }
}

/// <summary>Safe presentation projection of source provenance; projection fingerprints are intentionally omitted.</summary>
public sealed class IssueSourceObservationDto
{
    public string SourceKind { get; set; } = "Unknown";
    public string ResourceScope { get; set; } = "Unknown";
    public string? ExactHostKey { get; set; }
    public string? ExactResourceKey { get; set; }
    public DateTimeOffset? EventTimeUtc { get; set; }
    public DateTimeOffset? WindowStartUtc { get; set; }
    public DateTimeOffset? WindowEndUtc { get; set; }
    public string? WindowResolution { get; set; }
    public string? NativeReference { get; set; }
}

public class LoginFailureDetailDto
{
    public string Account { get; set; } = string.Empty;
    public bool IsComputerAccount { get; set; }
    public string Source { get; set; } = string.Empty;
    /// <summary>登入類型的白話文字（如「網路登入」），Linux／4771 無此欄時為空字串。</summary>
    public string LogonTypeText { get; set; } = string.Empty;
    /// <summary>失敗原因的白話文字（如「密碼錯誤」）。</summary>
    public string ReasonText { get; set; } = string.Empty;
    public int Count { get; set; }
}

/// <summary>單一問題的處置參考——欄位對應 KnownIssueRule 的白話知識庫（也是 txt 報告「處置參考」的來源）</summary>
public class IssueGuidanceDto
{
    public string Explanation { get; set; } = string.Empty;
    public string Impact { get; set; } = string.Empty;
    public List<string> LikelyCauses { get; set; } = new();
    public List<string> NextSteps { get; set; } = new();

    /// <summary>
    /// 規則的處置參考（風險日問題列與交辦單頁共用的唯一組法）：白話說明、影響、可能原因、處置步驟都沒有內容時回 null，
    /// 前端就不掛展開面板；規則為 null（未命中、已退役的 PRTG 代碼）同樣回 null。
    /// </summary>
    public static IssueGuidanceDto? From(KnownIssueRule? rule)
    {
        if (rule == null) return null;
        var hasContent = !string.IsNullOrWhiteSpace(rule.PlainExplanation) ||
                         !string.IsNullOrWhiteSpace(rule.Impact) ||
                         rule.LikelyCauses.Length > 0 || rule.NextSteps.Length > 0;
        if (!hasContent) return null;

        return new IssueGuidanceDto
        {
            Explanation = rule.PlainExplanation,
            Impact = rule.Impact,
            LikelyCauses = rule.LikelyCauses.ToList(),
            NextSteps = rule.NextSteps.ToList()
        };
    }
}

/// <summary>
/// 單一問題簽章在本主機的先前處理歷史（docs/archive/FEEDBACK-5-PLAN.md §4）：
/// <c>Cases</c> 是已結案案件摘要（較接近「上次怎麼解的」的答案），
/// <c>Entries</c> 是逐日結案標記（只含結案類，倒序）。兩者可能重疊
/// （案件同步時會把逐日列的 CaseId 標起來，見 <see cref="IssueHistoryEntryDto.FromCase"/>），
/// 前端分開呈現不強行去重——案件摘要答「這個問題的處理協調史」，逐日列答「哪幾天發生過」。
/// </summary>
public class IssueHistoryDto
{
    public List<IssueHistoryCaseDto> Cases { get; set; } = new();
    public List<IssueHistoryEntryDto> Entries { get; set; } = new();
}

public class IssueHistoryCaseDto
{
    public string? HandlerName { get; set; }
    public string FirstLinkedDate { get; set; } = string.Empty;
    public string LastLinkedDate { get; set; } = string.Empty;
    public string? ClosedAt { get; set; }
    public string Status { get; set; } = string.Empty;
    public string StatusText { get; set; } = string.Empty;
    public string? Note { get; set; }
}

public class IssueHistoryEntryDto
{
    public string Date { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string StatusText { get; set; } = string.Empty;
    public string? Note { get; set; }
    public string ActorAccount { get; set; } = string.Empty;

    /// <summary>顯示格式統一「顯示名稱(帳號)」的素材（docs/archive/FEEDBACK-8-PLAN.md #6）；
    /// 查無對應使用者時為 null，前端退回只顯示帳號</summary>
    public string? ActorDisplayName { get; set; }

    /// <summary>true＝這筆標記出自案件同步（非人工逐日手動標的）</summary>
    public bool FromCase { get; set; }
}

public class CategorySummaryDto
{
    public string Category { get; set; } = string.Empty;
    public int IssueCount { get; set; }
    public int TotalEvents { get; set; }
    public string MaxSeverity { get; set; } = string.Empty;
    public int CriticalCount { get; set; }
    public int HighCount { get; set; }
    public int MediumCount { get; set; }
    public int LowCount { get; set; }

    /// <summary>命中「重大」旗標的問題數（docs/archive/HISTORY.md #1）</summary>
    public int ElevatesCount { get; set; }
}

public class DeepDiveDto
{
    public string Category { get; set; } = string.Empty;
    public List<DeepDiveFindingDto> Findings { get; set; } = new();
}

public class DeepDiveFindingDto
{
    public string Problem { get; set; } = string.Empty;
    public string Impact { get; set; } = string.Empty;
    public List<string> LikelyCauses { get; set; } = new();
    public List<string> NextSteps { get; set; } = new();
}

public class WeeklyCheckupDto
{
    public string CheckupDate { get; set; } = string.Empty;
    public bool HasFindings { get; set; }
    public string Conclusion { get; set; } = string.Empty;

    /// <summary>這次體檢有沒有留下報告全文可看（有結論不代表有全文——AI 失敗那次不寫入）</summary>
    public bool HasReport { get; set; }
}

/// <summary>
/// 報告全文與它的顯示欄位（三種報告共用同一個形狀，前端也就共用同一個檢視元件）。
/// </summary>
public class ReportViewDto
{
    /// <summary>種類字面值（daily_risk／weekly_checkup／permission）</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>種類的中文名稱，直接當卡片標題用</summary>
    public string KindName { get; set; } = string.Empty;

    public string ReportDate { get; set; } = string.Empty;

    /// <summary>下載時的檔名（沿用產生當時的命名慣例）</summary>
    public string FileName { get; set; } = string.Empty;

    public string? RiskLevel { get; set; }

    /// <summary>當日發現的類別串（僅風險報告）</summary>
    public string? Categories { get; set; }

    public string Content { get; set; } = string.Empty;

    /// <summary>current/stale/unknown for daily risk reports; reports without a saved fingerprint remain unverified.</summary>
    public string PrtgEvidenceVersionStatus { get; set; } = "not_applicable";

    /// <summary>儲存層的報告 → 畫面 DTO。三種報告共用同一條轉換，避免各服務各寫一份而漂移。</summary>
    public static ReportViewDto From(ReportContent content, string prtgEvidenceVersionStatus = "not_applicable") => new()
    {
        Kind = content.Kind,
        KindName = ReportKinds.Zh(content.Kind),
        ReportDate = content.ReportDate.ToString("yyyy-MM-dd"),
        FileName = content.FileName,
        RiskLevel = content.RiskLevel,
        Categories = content.Categories,
        Content = content.Content,
        PrtgEvidenceVersionStatus = prtgEvidenceVersionStatus
    };
}

/// <summary>主機時間軸的單日格子</summary>
public class TimelineDayDto
{
    public string Date { get; set; } = string.Empty;
    public string? RiskLevel { get; set; }
    public string Headline { get; set; } = string.Empty;
    public bool HasRecord { get; set; }
    public bool HasCoverageGap { get; set; }
    /// <summary>Saved daily risk report is awaiting background regeneration; null for case-grant-only viewers.</summary>
    public bool? RiskReportPending { get; set; }
}

public class HostDetailDto
{
    public long HostId { get; set; }
    /// <summary>True when this host is visible only through an issue-specific case grant.</summary>
    public bool CaseGrantOnly { get; set; }
    public string HostName { get; set; } = string.Empty;
    public string? DisplayName { get; set; }
    public string RoleDesc { get; set; } = string.Empty;
    public string? IpAddress { get; set; }

    /// <summary>'windows' | 'linux'（docs/LINUX-RULES.md）</summary>
    public string Os { get; set; } = "windows";

    /// <summary>'core' | 'standard' | 'test'（回饋十九輪批次G）</summary>
    public string Tier { get; set; } = "standard";

    /// <summary>Tier 的中文顯示（核心／一般／測試）</summary>
    public string TierText { get; set; } = "一般";

    /// <summary>'local'（本機直讀）| 'netiq'（自 Sentinel 取得），↔ WebHost.Source（回饋十八輪批次D）：
    /// 前端據此判斷「指定主機更新」按鈕在本機分析停用時是否要隱藏。</summary>
    public string Source { get; set; } = "local";

    public string? NetiqServer { get; set; }
    public DateTime? LastReportAt { get; set; }
    public List<string> GroupNames { get; set; } = new();
    public List<string> OwnerNames { get; set; } = new();
    public List<TimelineDayDto> Timeline { get; set; } = new();
    public WeeklyCheckupDto? LatestCheckup { get; set; }

    /// <summary>期間內問題彙總（docs/archive/FEEDBACK-3-PLAN.md #4）：問題查詢「依主機」下鑽進來
    /// 原本只看得到時間軸色格，逐格點日期才看得到問題——這裡直接列出期間內出現過的
    /// 問題（依 Source+EventId 分組），每列連結到最近一次出現的那天詳情</summary>
    public List<HostIssueSummaryDto> TopSignatures { get; set; } = new();

    /// <summary>回望天數有效上限（歷史資料保留天數）</summary>
    public int MaxBackfillDays { get; set; }
}

/// <summary>主機詳情頁「重點問題（期間彙總）」的單列（docs/archive/FEEDBACK-3-PLAN.md #4）。
/// 與 <see cref="LogForesight.Web.Services.IssueClusterDto"/>（跨主機同簽章聚類，供 AI 歸納）
/// 分組鍵相同（Source+EventId）但彙總維度不同——這裡是單一主機跨日，關心的是「出現幾天」
/// 而不是「幾台主機」。</summary>
public class HostIssueSummaryDto
{
    public string Source { get; set; } = string.Empty;
    public int EventId { get; set; }

    /// <summary>顯示用的問題名稱（<see cref="IssueNames.ForRules"/>，全站唯一出口）：事件編號為 0 時只顯示來源並附規則名稱（恰好一條規則命中才附），不顯示「0」。前端一律用它，不自行組來源與事件編號。</summary>
    public string IssueLabel { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;

    /// <summary>期間內出現過的最高嚴重度（High/Medium/Low）</summary>
    public string MaxSeverity { get; set; } = string.Empty;

    public int TotalCount { get; set; }

    /// <summary>出現過這個問題的天數（不是次數——一天出現多次只算一天）</summary>
    public int DaysSeen { get; set; }

    /// <summary>最近一次出現的日期（yyyy-MM-dd），連結到該日詳情</summary>
    public string LastSeenDate { get; set; } = string.Empty;

    /// <summary>最近一次出現時的說明——規則的已知問題文字可能被管理者事後編輯過，
    /// 各天的舊紀錄各自保留分析當下的快照，取最近一天的最新</summary>
    public string? KnownIssue { get; set; }
}

/// <summary>
/// 主機詳情頁「重點問題」某一列展開後的發生明細（docs/archive/FEEDBACK-4-PLAN.md §3）：
/// 這個問題（Source+EventId）在期間內逐日出現的頻率、間隔與各日處理狀態。
/// </summary>
public class HostIssueOccurrenceDto
{
    public HostIssueOccurrenceStatsDto Stats { get; set; } = new();

    /// <summary>有進行中或最近結案案件時才有值——上次（或目前）誰在處理、怎麼結的</summary>
    public HostIssueOccurrenceCaseDto? Case { get; set; }

    public List<HostIssueOccurrenceDayDto> Occurrences { get; set; } = new();
}

public class HostIssueOccurrenceStatsDto
{
    /// <summary>出現天數（不是次數）</summary>
    public int DaysSeen { get; set; }

    public int TotalCount { get; set; }

    /// <summary>平均間隔天數；只出現過一天時無意義，回 null</summary>
    public double? AvgGapDays { get; set; }

    /// <summary>最長連續出現天數（日曆日相鄰才算連續）</summary>
    public int LongestStreak { get; set; }

    public string FirstSeen { get; set; } = string.Empty;
    public string LastSeen { get; set; } = string.Empty;
}

public class HostIssueOccurrenceCaseDto
{
    public long? HandlerId { get; set; }
    public string? HandlerName { get; set; }
    public string Status { get; set; } = string.Empty;
    public string StatusText { get; set; } = string.Empty;
    public string FirstLinkedDate { get; set; } = string.Empty;

    /// <summary>null＝案件仍進行中</summary>
    public DateTime? ClosedAt { get; set; }
}

public class HostIssueOccurrenceDayDto
{
    public string Date { get; set; } = string.Empty;
    public int Count { get; set; }
    public string RiskLevel { get; set; } = string.Empty;
    public string StatusText { get; set; } = string.Empty;

    /// <summary>這個標記是不是案件同步展開寫入的（而非使用者當天手動標的）——前端顯示「案件同步」小字</summary>
    public bool FromCase { get; set; }
}

public class RecordSearchRequest
{
    public List<long>? HostIds { get; set; }

    /// <summary>主機群組篩選（§5.4 D-4）：展開為主機集合後與 HostIds 取聯集，
    /// 兩千台規模下「看某個部門的主機」比一台台勾選實際得多</summary>
    public List<long>? GroupIds { get; set; }
    public DateTime? From { get; set; }
    public DateTime? To { get; set; }
    public List<string>? RiskLevels { get; set; }
    public List<string>? Categories { get; set; }
    public string? Severity { get; set; }
    public int? EventId { get; set; }
    public string? Source { get; set; }

    /// <summary>處理狀態篩選（待辦清單的下鑽目標）</summary>
    public List<string>? Statuses { get; set; }

    /// <summary>只看逾期未處理</summary>
    public bool? Overdue { get; set; }

    /// <summary>只看未指派（§5/§10）：無有效處理人（日層級無處理人且無案件涵蓋）。
    /// 明細視角依此過濾風險日；依問題視角依「處理人清單為空」過濾。</summary>
    public bool Unassigned { get; set; }

    /// <summary>
    /// 表頭排序（docs/WEB-SPEC.md §9.2）。null／不合法值＝維持各視角原本的預設排序。
    /// 明細視角：date | host | risk。依主機視角：host | highRisk | mediumRisk | lowRisk | correlation。
    /// 依日期視角：date | hostCount | highRisk | mediumRisk | lowRisk | correlation。
    /// </summary>
    public string? SortKey { get; set; }

    public bool Ascending { get; set; }

    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 50;
}
