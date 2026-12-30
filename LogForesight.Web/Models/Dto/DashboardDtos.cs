namespace LogForesight.Web.Models.Dto;

public class DashboardDto
{
    /// <summary>淺層複本：快取內的共用主體不能被改，疊上能力相關欄位前先複製（清單等巢狀物件共用、不被改動）</summary>
    public DashboardDto ShallowCopy() => (DashboardDto)MemberwiseClone();

    public int Days { get; set; }
    public string From { get; set; } = string.Empty;
    public string To { get; set; } = string.Empty;

    public int TotalHosts { get; set; }
    public int AnalyzedHostDays { get; set; }
    /// <summary>只有 PRTG finding、當日沒有日誌分析的主機日數（不計入 <see cref="AnalyzedHostDays"/>）。</summary>
    public int PrtgOnlyHostDays { get; set; }
    public int PendingRiskReviewDays { get; set; }
    public int HighRiskDays { get; set; }
    public int MediumRiskDays { get; set; }

    /// <summary>資料不完整或 Security log 未讀取的天數——「沒告警 ≠ 沒問題」的量化指標</summary>
    public int CoverageGapDays { get; set; }

    /// <summary>近 24 小時的 Web 登入失敗次數（僅具 ViewAudit 能力者可見）</summary>
    public int? RecentLoginFailures { get; set; }

    /// <summary>待辦：未處理/處理中/逾期的風險日數——供 IssueTodo 的「未處理風險日 M」副標用，
    /// 不再是 KPI 卡的主要數字（回饋十九輪批次D2）</summary>
    public HandlingTodoDto Todo { get; set; } = new();

    /// <summary>待辦的問題口徑（回饋十九輪批次D2）：KPI 卡主要數字，見 <see cref="IssueTodoDto"/></summary>
    public IssueTodoDto IssueTodo { get; set; } = new();

    /// <summary>待確認的權限異動筆數</summary>
    public int PendingPermissionChanges { get; set; }

    public List<DashboardCategoryDto> Categories { get; set; } = new();
    public List<DashboardHostDto> HostRanking { get; set; } = new();

    /// <summary>
    /// 重點問題 Top N（docs/archive/FEEDBACK-11-PLAN.md §8-1）：儀表板原本只有「類別」與「主機」
    /// 兩個維度，看不出「現在最該處理的是哪幾個問題」——而問題是全站的第一視角（§8）。
    /// 點列下鑽問題查詢的依問題視角（帶 source＋eventId）。
    /// </summary>
    public List<IssueRankingDto> TopIssues { get; set; } = new();

    /// <summary>本期問題排行中「全部主機都已有結論」而未列入 <see cref="TopIssues"/> 的筆數
    /// （§10.6：不讓已結案的問題佔用重點清單版面，但卡底要誠實說出來，不是悄悄少了幾筆）</summary>
    public int ConcludedTopIssueCount { get; set; }

    /// <summary>目前靜音中、與重點問題同一段期間與可見主機下有出現但未列出的相異問題數</summary>
    public int MutedIssueCount { get; set; }

    /// <summary>
    /// 問題統計是否還在背景整理（回填或搬移中，docs/archive/SCALE-FIX-PLAN-2026-08-06.md G2）。
    ///
    /// **為什麼放在這裡而不是 /api/health/detail**：那支需要 <c>Maintain</c>，
    /// 而看排行的是全部角色；而且「這張卡的數字準不準」本來就是這張卡的資料，
    /// 放同一份 DTO 就不可能有人忘了查。未完成時數字**偏低但看起來完全正常**——
    /// 那正是本專案最忌諱的「靜默給錯數字」。
    /// </summary>
    public bool IssueStatsPending { get; set; }

    /// <summary>可直接顯示的說明（非 pending 時為 null）</summary>
    public string? IssueStatsPendingHint { get; set; }

    /// <summary>未回報主機數（§5.4 D-4：計數卡＋下鑽，不再整表渲染逐台清單——
    /// 兩千台規模下這個清單可能本身就有數百筆）。點卡片導向主機頁的「未回報」篩選</summary>
    public int SilentHostsCount { get; set; }

    /// <summary>
    /// 可見範圍內未回報主機的名稱，依名稱排序、最多 <see cref="LogForesight.Web.Services.DashboardService.SilentHostNameLimit"/> 台
    /// （完整清單在主機頁，只有 Maintain 進得去；其他角色的卡片提示用這份）。0 台時為空。
    /// </summary>
    public List<string> SilentHostNames { get; set; } = new();

    /// <summary>可見未回報主機中 PRTG 現況提示為 down 的台數（PRTG 未啟用時為 0）</summary>
    public int SilentHostsPrtgDownCount { get; set; }

    /// <summary>依主機群組的風險概況（§5.4 D-4）：兩千台規模下「先看部門、再下鑽」是主要動線</summary>
    public List<DashboardGroupRiskDto> GroupRisk { get; set; } = new();

    /// <summary>待派工問題（§9.1）：僅具 Assign 者填，其餘為 null——前端據此決定要不要建卡片</summary>
    public PendingDispatchDto? PendingDispatch { get; set; }

    /// <summary>
    /// 「需要你處理」列的資料（與交辦總覽提醒區同一個彙整，<c>AdminReminderService.Compute</c>）：僅具 Assign 者填，Manager、Dev 為 null。
    /// 各項數字為 0 的類別不顯示；全部為 0 時畫面收成一行「目前沒有需要你處理的項目」。
    /// </summary>
    public AdminReminderDto? AdminTodo { get; set; }
}

/// <summary>儀表板「待派工問題」卡：資料同交辦總覽待派頁籤的試跑（近 7 天）</summary>
public class PendingDispatchDto
{
    /// <summary>
    /// 卡片的待派問題數＝「可以派」＋「派不出去」兩段的問題數相加（<see cref="DispatchableIssueCount"/> ＋ <see cref="UnassignableIssueCount"/>，
    /// 與待派頁兩段的問題數一致）。「不會派」（嚴重度未達、不再打擾等）不計入。同一問題在不同主機上分屬兩段時各算一次。
    /// <see cref="TooLarge"/> 時為 0 且不可信。
    /// </summary>
    public int IssueCount { get; set; }

    /// <summary>第一段「可以派」的問題數；沒有可派項目時為 0（畫面顯示空狀態文字）</summary>
    public int DispatchableIssueCount { get; set; }

    /// <summary>第二段「派不出去」（無可接單人選）的問題數</summary>
    public int UnassignableIssueCount { get; set; }

    /// <summary>出現點超過試跑上限：不計數，請到待派頁籤縮小期間</summary>
    public bool TooLarge { get; set; }

    /// <summary>試跑期間起日（yyyy-MM-dd）</summary>
    public string From { get; set; } = string.Empty;

    /// <summary>試跑期間迄日（yyyy-MM-dd）</summary>
    public string To { get; set; } = string.Empty;
}

/// <summary>
/// 問題排行的一列（docs/archive/FEEDBACK-11-PLAN.md §8）：儀表板「重點問題」卡與報表「問題排行」
/// 共用同一個投影（<see cref="LogForesight.Web.Services.IssueRankingBuilder"/>，SQL 端聚合），
/// 兩邊的數字因此必然一致。
///
/// 刻意**不含處理狀態**：處理概況要逐問題查 handling 標記（依問題視角才做的事），
/// 排行卡回答的是「哪幾個問題影響最大」；點進去的依問題視角就有完整的處理概況。
/// </summary>
public class IssueRankingDto
{
    public string Source { get; set; } = string.Empty;
    public int EventId { get; set; }

    /// <summary>顯示用的問題名稱（<see cref="IssueNames.ForRules"/>，全站唯一出口）：事件編號為 0 時只顯示來源並附規則名稱（恰好一條規則命中才附），不顯示「0」。前端一律用它，不自行組來源與事件編號。</summary>
    public string IssueLabel { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;

    /// <summary>期間內這個問題出現過的最高嚴重度</summary>
    public string MaxSeverity { get; set; } = string.Empty;

    /// <summary>出現過這個問題的相異主機數（需求：包含此問題的主機數量）</summary>
    public int HostCount { get; set; }

    /// <summary>出現過的主機日總數（同一台主機多天各算一次）</summary>
    public int DayCount { get; set; }

    /// <summary>全部主機加總的事件次數</summary>
    public int TotalCount { get; set; }

    // ── 時間形狀（docs/archive/SCALE-ISSUE-FIRST-PLAN.md §10.3／P4）──────────────────
    //
    // 這些是「今天該先看哪一個」的唯一來源。改版前排行只看數量，結果是 2000 台環境下
    // DCOM 10016 這種「每台都有、每天都一樣」的雜訊恆在第一名（資訊量為零），
    // 而 disk 153 這種「3 台、都在近 3 天、高嚴重度」的硬碟前兆排在很後面。
    // 全部由既有資料推導，不需要新的儲存。

    /// <summary>期間內最早出現的日期（需求：期間跨度的起點）</summary>
    public string FirstSeen { get; set; } = string.Empty;

    /// <summary>期間內最近出現的日期（需求：期間跨度的終點）</summary>
    public string LastSeen { get; set; } = string.Empty;

    /// <summary>相異出現日數——與 <see cref="PeriodDays"/> 相除即出現密度（「2/90 天」）</summary>
    public int ActiveDays { get; set; }

    /// <summary>查詢期間的天數（密度的分母）</summary>
    public int PeriodDays { get; set; }

    /// <summary>距今幾天沒再出現（0＝今天還在發生）。回答「還要不要處理，還是已經自己好了」</summary>
    public int DaysSinceLastSeen { get; set; }

    /// <summary>影響率＝主機數 ÷ 可見主機總數。「600 台」在 2000 台環境是 30%、
    /// 在 50 台環境是全滅——絕對值無法跨環境解讀（§10.2 維度 2）</summary>
    public double HostRatio { get; set; }

    /// <summary>期間內是否曾命中「重大」旗標（過去只在詳情頁看得到，排行清單上缺這個維度）</summary>
    public bool ElevatesDayRisk { get; set; }

    /// <summary>白話說明（取自命中規則的 PlainExplanation；未命中或規則無說明時為 null）</summary>
    public string? PlainExplanation { get; set; }

    /// <summary>前一個等長期間的主機數（變化幅度的基準；0＝本期新出現）</summary>
    public int PreviousHostCount { get; set; }

    /// <summary>前一個等長期間的總次數</summary>
    public int PreviousTotalCount { get; set; }

    /// <summary>本期新出現＝前一個等長期間完全沒有出現過。回答「今天有什麼不一樣」</summary>
    public bool IsNew { get; set; }

    /// <summary>未處理的主機數（§10.6）：全部主機都已有結論的問題不該霸佔重點清單</summary>
    public int OpenHostCount { get; set; }

    /// <summary>已有結論的主機數</summary>
    public int ResolvedHostCount { get; set; }

    /// <summary>PRTG 問題：期間內每台主機的最近一次出現都在 30 日誤報窗內（<see cref="LogForesight.Core.Models.PrtgFalsePositiveWindow"/>）</summary>
    public bool MarkedFalsePositive { get; set; }

    // ── 機房級基準線（回饋十九輪批次G1）──────────────────────────────────────
    //
    // 基準＝過去 30 天出現日台數中位數；偏離倍數＝最近出現日台數 ÷ 基準。
    // BaselineOccurrenceDays < 3（規劃定案 N=3）時 Median/Multiplier 皆為 null，
    // 前端顯示「新問題，無基準」——見 IssueBaselineCalculator。

    /// <summary>基準期（過去 30 天）出現日台數中位數，無基準時為 null</summary>
    public double? BaselineMedianHostCount { get; set; }

    /// <summary>基準期最近一次出現日的台數，無基準時為 null</summary>
    public int? BaselineLatestHostCount { get; set; }

    /// <summary>偏離倍數＝BaselineLatestHostCount ÷ BaselineMedianHostCount，無基準時為 null</summary>
    public double? BaselineDeviationMultiplier { get; set; }

    /// <summary>基準期實際出現的天數（呼叫端用於判斷「新問題，無基準」的門檻是否達到）</summary>
    public int BaselineOccurrenceDays { get; set; }

    // ── fleet 首見（回饋十九輪批次G4）───────────────────────────────────────

    /// <summary>問題在整個機房第一次出現的日期（不受查詢期間截斷，↔ lf_issue_first_seen）。
    /// 查無資料時退回 FirstSeen（理論上不會發生，見 IIssueAggregateQuery.FirstSeenFor）。</summary>
    public string FleetFirstSeen { get; set; } = string.Empty;

    // ── 優先度分數（回饋十九輪批次G3，見 IssuePriorityScorer）─────────────────
    //
    // 重點問題卡（儀表板／報表共用本投影）改依這個分數排序，取代單純的
    // 「嚴重度→主機數→總次數」——後者看不出「這個問題今天特別該優先處理」。
    // 六個成分權重原樣附上，前端展開列直接顯示「為什麼是 N 分」，不必重算拆解。

    public double PriorityScore { get; set; }
    public double PriorityScoreSeverityWeight { get; set; }
    public double PriorityScoreHostRatioFactor { get; set; }
    public double PriorityScoreSpreadWeight { get; set; }
    public double PriorityScoreNoveltyWeight { get; set; }
    public double PriorityScoreOpenWeight { get; set; }
    public double PriorityScoreTierWeight { get; set; }
}

/// <summary>
/// 風險類型卡。三種計數口徑並存，語意見 <see cref="CategoryAggregate"/>：
/// <see cref="IssueTypeCount"/> 是大數字（問題類型數）、<see cref="AffectedHosts"/> 是主機數、
/// <see cref="CumulativeCount"/> 是累計主機×日；<see cref="RiskItemCount"/> 保留供其他消費端。
/// High/Medium/Low/ElevatesCount 皆依 <see cref="RiskItemCount"/> 的去重口徑分桶，三桶之和＝RiskItemCount。
/// </summary>
public class DashboardCategoryDto
{
    public string Category { get; set; } = string.Empty;
    public int IssueTypeCount { get; set; }
    public int RiskItemCount { get; set; }
    public long CumulativeCount { get; set; }
    public long TotalEvents { get; set; }
    public int HighCount { get; set; }
    public int MediumCount { get; set; }
    public int LowCount { get; set; }

    /// <summary>依問題類型分桶（與 IssueTypeCount 同量綱，卡片嚴重度分解用）</summary>
    public int HighTypeCount { get; set; }
    public int MediumTypeCount { get; set; }
    public int LowTypeCount { get; set; }

    /// <summary>命中「重大」旗標（或舊資料 Critical 正規化強制）的風險資訊數，去重口徑</summary>
    public int ElevatesCount { get; set; }

    public int AffectedHosts { get; set; }
}

public class DashboardHostDto
{
    public long HostId { get; set; }
    public string HostName { get; set; } = string.Empty;
    public int HighRiskDays { get; set; }
    public int MediumRiskDays { get; set; }
    public int CorrelationDays { get; set; }
    public string LatestRiskLevel { get; set; } = string.Empty;
    public string LatestHeadline { get; set; } = string.Empty;
    public bool LatestAiPending { get; set; }
    public int LatestAiDegradedAttempts { get; set; }

    /// <summary>主機顯示名（<c>WebHost.DisplayName</c>，空白視為 null）；NetIQ 主機的 <see cref="HostName"/> 是 IP，畫面靠它辨識</summary>
    public string? DisplayName { get; set; }
}

/// <summary>依主機群組的風險概況（§5.4 D-4）</summary>
public class DashboardGroupRiskDto
{
    public long GroupId { get; set; }
    public string GroupName { get; set; } = string.Empty;
    public int HostCount { get; set; }
    public int HighRiskDays { get; set; }
    public int MediumRiskDays { get; set; }
    public int UnhandledCount { get; set; }
}

// ── 報表（§9.6）────────────────────────────────────────────────────────────

public class ReportSummaryDto
{
    public string From { get; set; } = string.Empty;
    public string To { get; set; } = string.Empty;

    /// <summary>套用的處理狀態顯示範圍（§5）：all｜unresolved｜open｜unassigned。非 all 時資料已抽掉一部分，
    /// 結論句與第一張卡不說成整體，也不畫處理進度（母體已抽掉，恆 0%／100% 無資訊量）。</summary>
    public string HandlingScope { get; set; } = "all";

    /// <summary>KPI 卡：本期數字＋與前一個等長期間的對比</summary>
    public ReportKpiDto Kpi { get; set; } = new();

    /// <summary>比較期間沒有任何分析紀錄：結論下方寫「比較期間沒有資料」，不把前期數字當成 0</summary>
    public bool ComparisonNoData { get; set; }

    /// <summary>比較期間從中間才開始有分析紀錄（剛上線的站台）：前期數字只有幾天份，不拿來算增減</summary>
    public bool ComparisonPartiallyNoData { get; set; }

    /// <summary>趨勢折線：逐日的高/中風險數</summary>
    public List<ReportTrendPointDto> Trend { get; set; } = new();

    /// <summary>前一期（或去年同期）逐日高／中風險數；DayIndex 與 <see cref="Trend"/> 依期間第幾天對齊，長度相同。比較期整段超出保留期時為空陣列</summary>
    public List<ReportPreviousTrendPointDto> PreviousTrend { get; set; } = new();

    /// <summary>主機排行前 10 名（畫面的清單只列前幾名，其餘給「問這頁」的備料）</summary>
    public List<DashboardHostDto> HostRanking { get; set; } = new();

    /// <summary>本期有風險日的主機總數——主機量大時 Top 10 之外還有多少台，畫面要說得出來</summary>
    public int RankedHostCount { get; set; }

    /// <summary>Top 10 以外主機的合計（高＋中風險日）；畫面不顯示，只給「問這頁」的備料。無其他主機時為 null</summary>
    public HostRankingOthersDto? Others { get; set; }

    /// <summary>問題排行：報表總覽與主機排行並排的另一張卡，與儀表板「重點問題」同一份投影（IssueRankingBuilder）</summary>
    public List<IssueRankingDto> IssueRanking { get; set; } = new();

    /// <summary>本期出現過的相異問題總數——Top 10 之外還有多少個，畫面要說得出來</summary>
    public int RankedIssueCount { get; set; }

    /// <summary>本期問題排行中「全部主機都已有結論」而未列入 <see cref="IssueRanking"/> 的筆數
    /// （§10.6，與 <see cref="DashboardDto.ConcludedTopIssueCount"/> 同一件事）</summary>
    public int ConcludedIssueCount { get; set; }

    /// <summary>目前靜音中、與問題排行同一段期間與可見主機下有出現但未列出的相異問題數</summary>
    public int MutedIssueCount { get; set; }

    /// <summary>問題統計是否還在背景整理——與 <see cref="DashboardDto.IssueStatsPending"/> 同一件事</summary>
    public bool IssueStatsPending { get; set; }

    public string? IssueStatsPendingHint { get; set; }

    /// <summary>可見且啟用的主機總數（docs/archive/HISTORY.md #6）——與儀表板 TotalHosts 同一來源，
    /// 「出現過風險的主機」卡的分母（Kpi.AffectedHosts / TotalHosts）</summary>
    public int TotalHosts { get; set; }

    /// <summary>結論句（畫面與「問這頁」讀同一份）</summary>
    public ReportVerdictDto Verdict { get; set; } = new();

    /// <summary>
    /// 比較期間的叫法（「前 30 天」等）；null＝不能比（前期沒有資料或只有一部分日子有、超出保留期、本期沒有資料或風險等級全部隱藏），不寫增減
    /// </summary>
    public string? ComparisonLabel { get; set; }

    /// <summary>高風險筆數的本期減前期；與 <see cref="ComparisonLabel"/> 同進退，null＝不能比</summary>
    public int? HighRiskDaysDelta { get; set; }

    /// <summary>出現過風險的主機台數的本期減前期；null 的意思同 <see cref="HighRiskDaysDelta"/></summary>
    public int? AffectedHostsDelta { get; set; }

    /// <summary>前面等長的那一段資料可比（在保留期內、整段都已開始收資料），問題清單才能標「本期新出現」、備料才能寫前期台數</summary>
    public bool PreviousIssuesComparable { get; set; }

    /// <summary>期間內高＋中風險日的處理彙總（docs/archive/HISTORY.md #6）——與儀表板待辦
    /// 同一套 HandlingHistoryQueryService.GetTodo 規則，供結論句與「還沒結案」卡（含處理進度條）</summary>
    public HandlingTodoDto Handling { get; set; } = new();

    public string ComparisonMode { get; set; } = string.Empty;

    /// <summary>
    /// 為什麼需要這一欄：超過保留期的資料早就被清掉了（去年同期尤其容易落在保留期外）。
    /// 不申報的話畫面會顯示比較期各項為 0，使用者會讀成「去年完全沒問題」——
    /// 那是最糟的一種錯，因為它看起來完全正常。前端會用這個旗標顯示提示。
    /// </summary>
    public bool ComparisonOutOfRetention { get; set; }

    /// <summary>
    /// 比較期「一部分」早於保留線（起點超出、終點還在）。
    /// 這種情形比全部超出更隱微：比較期有數字、只是被截掉一截而偏低，
    /// 對比百分比因此虛高，畫面上完全看不出異狀。與
    /// <see cref="ComparisonOutOfRetention"/> 互斥（全部超出時只設前者）。
    /// </summary>
    public bool ComparisonPartiallyOutOfRetention { get; set; }

    /// <summary>
    /// 目前的歷史資料保留天數。前端的「自動切換比較模式」門檻與
    /// 「去年同期超出保留期」標註都要用它——不帶出來的話前端只能寫死一個猜測的天數。
    /// </summary>
    public int RetentionDays { get; set; }

    /// <summary>資料完整度（與顯示範圍、處理狀態無關，同一份）</summary>
    public ReportCoverageDto Coverage { get; set; } = new();
}

/// <summary>報表結論句：一句大字（分段標出要標紅的部分）＋小字</summary>
public class ReportVerdictDto
{
    public List<ReportVerdictPartDto> Lead { get; set; } = new();
    public List<string> Notes { get; set; } = new();
    /// <summary>資料狀況（畫面上前面有琥珀色圓點）</summary>
    public List<string> DataNotes { get; set; } = new();
}

public class ReportVerdictPartDto
{
    public string Text { get; set; } = string.Empty;
    public bool Alert { get; set; }
}

/// <summary>
/// 報表「資料完整度」。與 <see cref="ReportKpiDto.CoverageGapDays"/> 不同：後者只數「有紀錄且標了缺口」的主機日，
/// 整晚取數失敗、完全沒有紀錄的主機日不在內；這裡把那種主機日也算進 <see cref="MissingHostDays"/>。
/// </summary>
public class ReportCoverageDto
{
    /// <summary>缺漏主機日（應有日誌分析紀錄卻沒有）＋既有缺口紀錄數</summary>
    public int MissingHostDays { get; set; }

    /// <summary>期間內最後一個有任何主機日誌分析紀錄的日期（yyyy-MM-dd），沒有則 null</summary>
    public string? DataThrough { get; set; }

    /// <summary>資料落後：<see cref="DataThrough"/> 早於「應有資料的最後一天」＝ min(期間終點, 昨天)</summary>
    public bool Lagging { get; set; }

    /// <summary>沒有可評估的資料：可見且啟用的主機數為 0，或期間內沒有任何日誌分析紀錄</summary>
    public bool NoData { get; set; }
}

/// <summary>主機排行 Top 10 之外的彙總（讓「問這頁」知道尾端還有多少主機）</summary>
public class HostRankingOthersDto
{
    public int HostCount { get; set; }
    public int HighRiskDays { get; set; }
    public int MediumRiskDays { get; set; }
}

public class ReportKpiDto
{
    public int TotalIssues { get; set; }
    public int TotalIssuesPrevious { get; set; }
    public int HighRiskDays { get; set; }
    public int HighRiskDaysPrevious { get; set; }
    public int AffectedHosts { get; set; }
    public int AffectedHostsPrevious { get; set; }
    public int CoverageGapDays { get; set; }
}

public class ReportTrendPointDto
{
    public string Date { get; set; } = string.Empty;
    public int HighRisk { get; set; }
    public int MediumRisk { get; set; }
    public int ErrorCount { get; set; }
}
