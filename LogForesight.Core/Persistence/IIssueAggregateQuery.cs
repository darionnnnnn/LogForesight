namespace LogForesight.Core.Persistence;

/// <summary>
/// 一個問題（Source＋EventId）在某段期間內的聚合結果
/// （docs/archive/SCALE-ISSUE-FIRST-PLAN.md §4.2／根因 C）。
///
/// **這是需求「主視角改成問題」的資料形狀**：主機數與期間跨度是使用者明確要求的兩個數字，
/// 其餘是規劃 §10.3「時間形狀」的五個訊號——它們回答的是
/// 「這是老問題還是新問題／天天都有還是零星爆發／還在不在發生」，
/// 而那正是數量排序永遠答不了、卻決定「今天該先看哪一個」的資訊。
/// </summary>
public sealed class IssueAggregate
{
    public string Source { get; init; } = string.Empty;
    public int EventId { get; init; }

    /// <summary>
    /// 風險類別（<see cref="IssueCategory"/> 的字串）。
    /// 同一個 (Source, EventId) 的類別由規則決定、實務上恆定，因此在 SQL 端取確定性的一個值即可
    /// ——不是「隨便挑」，是「這一組本來就只有一個值」。
    /// </summary>
    public string Category { get; init; } = string.Empty;

    /// <summary>期間內出現過的最高嚴重度（<see cref="IssueSeverity"/> 的整數值）</summary>
    public int MaxSeverityRank { get; init; }

    /// <summary>期間內是否曾命中「重大」旗標</summary>
    public bool ElevatesDayRisk { get; init; }

    /// <summary>影響的相異**存活**主機數（需求：包含此問題的主機數量）</summary>
    public int HostCount { get; init; }

    /// <summary>出現過的主機日總數（同一台主機多天各算一次）</summary>
    public int DayCount { get; init; }

    /// <summary>相異出現日數——與期間天數相除即「出現密度」（§10.3）</summary>
    public int ActiveDays { get; init; }

    /// <summary>期間內最早出現的日期（需求：期間跨度的起點）</summary>
    public DateTime FirstSeen { get; init; }

    /// <summary>期間內最近出現的日期（需求：期間跨度的終點；與今天相減即「是否仍在發生」）</summary>
    public DateTime LastSeen { get; init; }

    /// <summary>全部主機加總的事件次數</summary>
    public long TotalCount { get; init; }

    /// <summary>期間內出現過的相異完整簽章（LogName|Source|EventId|EntryType，EventKey 非空時加第五段）——
    /// 處理狀態以完整簽章為鍵，少了它就 join 不到「這個問題有沒有結論」（規劃 §8.1 缺陷 1）</summary>
    public IReadOnlyList<string> IssueKeys { get; init; } = Array.Empty<string>();
}

/// <summary>
/// 問題聚合查詢（P4）。
///
/// **存在的理由**：改版前「這個問題影響幾台、跨哪段期間」只能把整段期間的
/// <c>DailyAnalysisRecord</c> 全部撈回記憶體再 GroupBy——6000 台 × 30 天約 18 萬筆紀錄、
/// 近 GB 的 ContentJson，儀表板每次載入都做一遍，報表還要再做一次前期對比（雙倍）。
/// 這條路沒有優化空間，只能換路：改由 <c>lf_top_issues</c> 一句 GROUP BY 回答。
///
/// **每個方法的第一個參數 <see cref="IssueExclusion"/> 刻意沒有預設值**：靜音排除要不要套，
/// 由呼叫端逐一明寫（套用時傳同一次請求取得的那一份，不套時明寫「不排除」那一份靜態實例），
/// 不讓新呼叫端以「沒傳」的形式靜默漏套（反射測試守門）。
/// </summary>
public interface IIssueAggregateQuery
{
    /// <summary>
    /// 期間內依 (Source, EventId) 聚合。<paramref name="hostIds"/> 為可見範圍
    /// （null＝不限制；空集合＝零結果，與 <c>RecordQueryFilter.Hosts</c> 同一套授權語意）。
    /// <paramref name="visibleSeverities"/>＝SiteHidden 模式的問題嚴重度可見性
    /// （<c>ISystemSettingsService.GetVisibleSeverities</c>，null＝不限制／DefaultHidden 模式）——
    /// 這裡繞過 <c>RecordRepository</c> 的「單一咽喉」，呼叫端必須自己把這道過濾傳進來，
    /// 否則 SiteHidden 模式下應該被隱藏的問題會在依問題／依主機／依日期視角重新冒出來。
    /// <paramref name="riskLevels"/>＝**日**風險等級（畫面上的「風險層級」chip），篩的是
    /// 「問題出現在哪些主機日」，與問題自身的嚴重度是兩套層級；null＝不限制。與
    /// <see cref="AggregateByCategory"/> 同一套語意，儀表板風險類型卡的數字才等於下鑽筆數。
    /// </summary>
    List<IssueAggregate> Aggregate(
        IssueExclusion exclusion, DateTime from, DateTime to, IReadOnlyCollection<long>? hostIds,
        IReadOnlySet<IssueSeverity>? visibleSeverities = null,
        IReadOnlySet<string>? riskLevels = null);

    /// <summary>
    /// 每個問題（Source＋EventId）只算主機數與總次數的輕量聚合：母體條件與 <see cref="Aggregate"/> 完全相同
    /// （靜音排除、期間、可見主機、可見嚴重度、日風險等級），欄位只留 <see cref="IssueHostTotals"/> 的四個。
    /// 供「前一期對比」使用——前一期只用得到主機數、總次數與「是否存在」，不需要期間跨度、類別、簽章這些欄位，
    /// 沒必要為它多讀那幾趟。預設實作以 <see cref="Aggregate"/> 投影，既有替身不必改；
    /// SQL 實作覆寫成只讀必要欄位的版本，兩者的結果必須逐欄相同。
    /// </summary>
    List<IssueHostTotals> AggregateHostTotals(
        IssueExclusion exclusion, DateTime from, DateTime to, IReadOnlyCollection<long>? hostIds,
        IReadOnlySet<IssueSeverity>? visibleSeverities = null,
        IReadOnlySet<string>? riskLevels = null) =>
        Aggregate(exclusion, from, to, hostIds, visibleSeverities, riskLevels)
            .Select(a => new IssueHostTotals(a.Source, a.EventId, a.HostCount, a.TotalCount))
            .ToList();

    /// <summary>
    /// 「N 個靜音中的問題未列出」計數：<see cref="IssueExclusion.CurrentlyMuted"/> 裡，在期間內、
    /// 可見主機、可見嚴重度、日風險等級母體下至少有一列的相異問題數。篩選與 <see cref="Aggregate"/> 同一套；
    /// <paramref name="hostIds"/> 為空集合或沒有目前靜音中的問題時回 0。
    /// </summary>
    int CountCurrentlyMutedIssues(
        IssueExclusion exclusion, DateTime from, DateTime to, IReadOnlyCollection<long>? hostIds,
        IReadOnlySet<IssueSeverity>? visibleSeverities, IReadOnlySet<string>? riskLevels);

    /// <summary>
    /// 目前靜音中、在篩選母體下期間內至少有一列的問題（回饋第 47 輪 G-2a）。篩選與 <see cref="CountCurrentlyMutedIssues"/> 相同；
    /// 每列帶類別與期間最高嚴重度，供呼叫端套與主清單相同的後段篩選。
    /// </summary>
    List<MutedIssueSummary> CurrentlyMutedIssues(
        IssueExclusion exclusion, DateTime from, DateTime to, IReadOnlyCollection<long>? hostIds,
        IReadOnlySet<IssueSeverity>? visibleSeverities, IReadOnlySet<string>? riskLevels);

    /// <summary>單一問題在期間內的主機日數（存活主機去重）；篩選與 Aggregate 相同，結果等於 Aggregate 該問題列的 DayCount</summary>
    int IssueHostDayCount(IssueExclusion exclusion, string source, int eventId, DateTime from, DateTime to,
        IReadOnlyCollection<long>? hostIds, IReadOnlySet<IssueSeverity>? visibleSeverities, IReadOnlySet<string>? riskLevels);

    /// <summary>
    /// 反查：期間內出現過指定問題（Source＋EventId，任一命中即算）的相異存活主機 ID
    /// （回饋十八輪批次F，問題負責人的授權路徑用）。Source 比對不分大小寫；
    /// EventId=0 的問題（未命中規則的 Windows 事件不會落地成 0，這裡單純防禦）不會誤配。
    /// host_id=0（未回填或無主機識別的舊列）不列入——與 <see cref="EfAnalysisRecordStore.ListHostDates"/>
    /// 同一套排除慣例。
    /// </summary>
    HashSet<long> HostIdsFor(IssueExclusion exclusion, IReadOnlyCollection<(string Source, int EventId)> issues, DateTime from, DateTime to);

    /// <summary>
    /// 期間內每個問題各自影響的相異存活主機 id 集合（回饋十九輪批次G3，PriorityScore 的
    /// tierW 用：「受影響主機最高分級」需要逐一問題各自的主機清單，不是合起來的一個集合）。
    /// 與 <see cref="HostIdsFor"/> 的差異只在回傳形狀——那裡是輸入問題集合「合起來」影響的
    /// 主機（授權反查用），這裡是「逐一問題」各自的主機集合。查無資料的問題不在回傳字典中。
    /// </summary>
    Dictionary<(string SourceKey, int EventId), HashSet<long>> HostIdsByIssue(
        IssueExclusion exclusion, IReadOnlyCollection<(string Source, int EventId)> issues, DateTime from, DateTime to,
        IReadOnlyCollection<long>? hostIds);

    /// <summary>
    /// 期間內每個 (存活主機, 完整簽章) 最近一次出現的日期與當時嚴重度（回饋十九輪批次A，
    /// §10.6「排除已有結論的問題」的資料基礎）。這裡只回答「這個組合最後一次出現時長什麼樣子」——
    /// 「有沒有結論」由呼叫端另外查處理狀態／案件表判斷，兩件事分開才不會把 SQL 查詢與
    /// 處理狀態的業務規則（案件優先／觀察到期／預設嚴重度）綁在同一層。
    /// <see cref="HostIssueOccurrence.IssueKey"/> 為完整簽章鍵（含 EventKey 第五段），與處理狀態、案件同一個鍵。
    /// </summary>
    /// <paramref name="visibleSeverities"/> 語意同 <see cref="Aggregate"/>。
    List<HostIssueOccurrence> LatestOccurrences(
        IssueExclusion exclusion, IReadOnlyCollection<(string Source, int EventId)> issues, DateTime from, DateTime to,
        IReadOnlyCollection<long>? hostIds, IReadOnlySet<IssueSeverity>? visibleSeverities = null,
        IReadOnlySet<string>? riskLevels = null);

    /// <summary>
    /// 單一問題在期間內的（存活主機, 日）清單，每列帶該日這個問題的最高嚴重度；母體與 <see cref="Aggregate"/> 相同
    /// （依問題視角展開列用：各主機天數加總＝該列主機日數，主機數＝該列主機數）。
    /// </summary>
    List<IssueHostDay> IssueHostDays(
        IssueExclusion exclusion, string source, int eventId, DateTime from, DateTime to,
        IReadOnlyCollection<long>? hostIds, IReadOnlySet<IssueSeverity>? visibleSeverities = null,
        IReadOnlySet<string>? riskLevels = null) => throw new NotSupportedException();

    /// <summary>
    /// 期間內出現在「可行動」風險日（高／中）上的每個 (存活主機, 完整簽章) 最近一次出現快照
    /// （回饋十九輪批次D，Todo 問題口徑用）。母體與 <c>HandlingHistoryQueryService.GetTodo</c>
    /// 的既有定義一致：日層級 RiskLevel 為高或中，不是問題自身嚴重度。
    /// <paramref name="visibleSeverities"/> 語意同 <see cref="Aggregate"/>。
    /// <see cref="HostIssueOccurrence.IssueKey"/> 為完整簽章鍵（含 EventKey 第五段），與處理狀態、案件同一個鍵。
    /// </summary>
    List<HostIssueOccurrence> ActionableOccurrences(
        IssueExclusion exclusion, DateTime from, DateTime to, IReadOnlyCollection<long>? hostIds,
        IReadOnlySet<IssueSeverity>? visibleSeverities = null,
        IReadOnlySet<string>? riskLevels = null);

    /// <summary>
    /// 依風險類別彙總（回饋十九輪批次D，取代 <c>CategoryAggregator.Merge</c> 在記憶體對
    /// 整段期間紀錄的彙總）。<paramref name="allowedSeverities"/> 為 null 時不限制，
    /// 否則只計入落在集合內的問題（已含 Critical→High 的舊資料相容映射，呼叫端不必自己展開）。
    /// </summary>
    List<CategoryAggregate> AggregateByCategory(
        IssueExclusion exclusion, DateTime from, DateTime to, IReadOnlyCollection<long>? hostIds,
        IReadOnlySet<IssueSeverity>? allowedSeverities,
        IReadOnlySet<string>? riskLevels = null);

    /// <summary>
    /// 依日期彙總（回饋十九輪批次E2，取代「依日期」視角在記憶體對整段期間紀錄的 GroupBy）。
    /// 彙總單位是 <c>lf_daily_records</c>（不是問題表）：一天一列，回答「這一天整體有多不平靜」。
    /// <paramref name="riskLevels"/> 非 null 時只計入日風險等級落在集合內的紀錄——這是母體篩選
    /// （篩掉的日子連同它的高/中/低分桶一起消失），不是分桶後再過濾，篩「只看高」時
    /// 中/低分桶自然全為零，與舊版 <c>RecordFilterMatcher</c> 的既有語意相同。
    /// <paramref name="categories"/>／<paramref name="eventId"/>／<paramref name="source"/>
    /// 語意同 <see cref="RecordQueryFilter"/> 的同名欄位（紀錄中任一問題簽章符合即命中該紀錄）。
    /// </summary>
    /// <paramref name="visibleSeverities"/> 語意同 <see cref="Aggregate"/>：套用在風險類型 chips 的
    /// 母體上（<c>Categories</c> 欄位），不影響高/中/低風險日分桶——那是日層級欄位，不受問題嚴重度
    /// 可見性影響（同 <c>RecordRepository.ApplySeverityVisibility</c> 只砍 TopIssues、不動 RiskLevel 的既有原則）。
    List<DateRiskAggregate> AggregateByDate(
        IssueExclusion exclusion, DateTime from, DateTime to, IReadOnlyCollection<long>? hostIds,
        IReadOnlySet<string>? riskLevels = null, IReadOnlySet<IssueCategory>? categories = null,
        int? eventId = null, string? source = null, IssueSeverity? minSeverity = null,
        IReadOnlySet<IssueSeverity>? visibleSeverities = null);

    /// <summary>
    /// 依主機彙總（回饋十九輪批次E2，取代「依主機」視角在記憶體對整段期間紀錄的 GroupBy）。
    /// 彙總單位同樣是 <c>lf_daily_records</c>，跨整段期間攤平成一台主機一列。
    /// 其餘參數語意同 <see cref="AggregateByDate"/>。
    /// </summary>
    List<HostRiskAggregate> AggregateByHost(
        IssueExclusion exclusion, DateTime from, DateTime to, IReadOnlyCollection<long>? hostIds,
        IReadOnlySet<string>? riskLevels = null, IReadOnlySet<IssueCategory>? categories = null,
        int? eventId = null, string? source = null, IssueSeverity? minSeverity = null,
        IReadOnlySet<IssueSeverity>? visibleSeverities = null);

    /// <summary>
    /// 期間內每個 (問題, 出現日) 的相異存活主機數（回饋十九輪批次G1，機房級基準線用）。
    /// 只回傳有出現的日子——沒出現的日子不落地成 0，呼叫端用列數就能知道「出現日數」，
    /// 不必額外傳日曆天數展開。<paramref name="issues"/> 是呼叫端已經算出的候選問題集合
    /// （通常是當頁排行結果），不是整份表——與 <see cref="LatestOccurrences"/> 同一個規模假設。
    /// <paramref name="dayRiskLevels"/> **必填**（null＝不限日風險等級）：必須與同一頁主清單 <c>Aggregate</c> 傳的是同一個值，
    /// 否則基準的每日台數會比期間的主機數還大（主清單只看到限縮後的日子、基準卻算進全部日子）。
    /// 「一台」＝該日該問題出現過的相異存活主機，沒出現的日子不產生列。
    /// </summary>
    List<IssueDailyHostCount> DailyHostCounts(
        IssueExclusion exclusion, IReadOnlyCollection<(string Source, int EventId)> issues, DateTime from, DateTime to,
        IReadOnlyCollection<long>? hostIds, IReadOnlySet<string>? dayRiskLevels);

    /// <summary>
    /// 規則試算用的問題子列（F19-2）：期間內指定問題（<paramref name="issues"/>，呼叫端已依規則縮小的少數幾種）的每一列
    /// （存活主機, 日, 簽章）與當日發生次數，母體與 <see cref="Aggregate"/> 相同的可見主機；靜音排除依呼叫端傳入的
    /// <see cref="IssueExclusion"/>（規則試算傳 <see cref="IssueExclusion.None"/>，靜音中的問題仍計入）。
    /// 同一存活主機、日、簽章（含合併主機別名）的次數相加成一列；唯讀，不寫入任何資料。
    /// </summary>
    List<RuleTrialRow> RuleTrialRows(
        IssueExclusion exclusion, IReadOnlyCollection<(string Source, int EventId)> issues, DateTime from, DateTime to,
        IReadOnlyCollection<long>? hostIds) => throw new NotSupportedException();

    /// <summary>
    /// 問題的機房首見日（回饋十九輪批次G4呈現，批次B落地，↔ lf_issue_first_seen）。
    /// 鍵為 (SourceKey 正規化大寫, EventId)，呼叫端查詢時要對 Source 做同樣的
    /// <c>ToUpperInvariant()</c> 正規化才查得到——與本檔其餘方法的 wanted-normalization 慣例一致。
    /// 查無資料（理論上不會發生，機房首見日在每次分析寫入時 insert-if-absent）時該問題不在回傳字典中，
    /// 呼叫端須自行決定 fallback（如退回本次查詢窗口內的 FirstSeen）。
    ///
    /// **刻意沒有 <c>hostIds</c> 參數——這是「空集合＝零結果」授權慣例的唯一例外，不是漏做**
    /// （回饋十九輪批次I 體檢確認）：「機房首見」的語意本來就是**跨主機的機房級事實**
    /// （「這個問題第一次在機房出現是什麼時候」），套上可見範圍過濾就會退化成「這個問題在
    /// 我看得到的主機上第一次出現」——那正是呼叫端已經有的 <see cref="IssueAggregate.FirstSeen"/>，
    /// 兩欄會變成同一個數字，這個欄位存在的理由（分辨「本期首見」與「其實是老問題」）就消失了。
    /// 揭露面可接受：回傳值只有日期、不含任何主機資訊，且呼叫端傳入的問題集合本來就已經過
    /// 可見範圍過濾（見 <c>IssueRankingBuilder.Build</c>），使用者問不到自己看不見的問題。
    /// 做授權下推稽核時請勿把這裡「修」成有過濾。
    /// </summary>
    Dictionary<(string SourceKey, int EventId), DateTime> FirstSeenFor(
        IssueExclusion exclusion, IReadOnlyCollection<(string Source, int EventId)> issues);

    /// <summary>
    /// 推導風險日的處理狀態（SQL 端實作）。
    /// 注意：墓碑主機不在本查詢的責任範圍，呼叫端必須排除並自行處理。
    /// </summary>
    List<DayHandlingProjection> DeriveDayHandling(
        IssueExclusion exclusion, DateTime from, DateTime to,
        IReadOnlyCollection<long>? hostIds,
        IReadOnlySet<IssueSeverity> unhandledSeverities,
        IReadOnlyCollection<long> excludedHostIds);

    DayTodoAggregate AggregateDayTodo(
        IssueExclusion exclusion, DateTime from, DateTime to,
        IReadOnlyCollection<long>? hostIds,
        IReadOnlySet<IssueSeverity> unhandledSeverities,
        IReadOnlyCollection<long> excludedHostIds,
        DateTime today,
        IReadOnlySet<string>? riskLevels = null);

    /// <summary>
    /// 報表 KPI 聚合 (scope == all)。
    /// </summary>
    ReportKpiAggregate AggregateReportKpi(IssueExclusion exclusion, DateTime from, DateTime to, IReadOnlyCollection<long>? hostIds, IReadOnlySet<string>? riskLevels, IReadOnlySet<IssueSeverity>? visibleSeverities);

    /// <summary>
    /// 報表逐日趨勢聚合 (scope == all)。
    /// </summary>
    List<TrendAggregate> AggregateReportTrend(IssueExclusion exclusion, DateTime from, DateTime to, IReadOnlyCollection<long>? hostIds, IReadOnlySet<string>? riskLevels, IReadOnlySet<IssueSeverity>? visibleSeverities);

    /// <summary>
    /// PRTG 規則命中分組查詢（docs/archive/FEEDBACK-37-PLAN.md 批次A，校準數值匯出用）。
    /// 依 (規則代碼, 日期) 分組，回傳期間內的命中筆數與相異存活主機數。
    /// 僅納入 LogName == "PRTG" 的列，EventKey 格式不符者歸入「其他」桶。
    /// </summary>
    /// <param name="hostIds">目標存活主機集合；null＝不篩主機（校準匯出用），空集合＝零結果。</param>
    List<PrtgRuleHitAggregate> AggregatePrtgRuleHits(IssueExclusion exclusion, DateTime from, DateTime to, IReadOnlyCollection<long>? hostIds);

    /// <summary>Calibration-only complete query with an explicit source-row ceiling; oversized data is rejected, never sampled.</summary>
    List<PrtgRuleHitAggregate> AggregatePrtgRuleHitsBounded(IssueExclusion exclusion, DateTime from, DateTime to,
        IReadOnlyCollection<long>? hostIds, int maximumSourceRows, LogForesight.Core.Service.PrtgCalibrationCaptureBudget budget)
    {
        var rows = AggregatePrtgRuleHits(exclusion, from, to, hostIds);
        if (rows.Count > maximumSourceRows)
            throw new LogForesight.Core.Service.CalibrationCapacityException("PRTG calibration rule-hit source exceeds the bounded query contract.");
        budget.Charge(rows.Count * 256L, "bounded test/custom PRTG rule-hit result rows");
        return rows;
    }

    /// <summary>
    /// PRTG finding 跨日命中日期（docs/PRTG-SPEC.md 跨日判定）：回傳每個 EventKey 在
    /// <c>[fromInclusive, toExclusive)</c> 內出現過的相異日期。只取 <c>LogName == "PRTG"</c> 的列，
    /// **不限主機**——同一顆 sensor 換了對應主機仍是同一顆。EventKey 清單分批查詢（每批最多 500 個），
    /// 查不到的鍵不會出現在結果裡。
    /// </summary>
    Dictionary<string, HashSet<DateTime>> GetPrtgFindingHitDates(
        IssueExclusion exclusion, IReadOnlyCollection<string> eventKeys, DateTime fromInclusive, DateTime toExclusive);

    /// <summary>
    /// 本期＋前期 KPI 一次取回（回饋二十七輪作業 F3）。契約＝與分別呼叫兩次
    /// <see cref="AggregateReportKpi"/> 逐欄位相同；預設實作就是那樣呼叫兩次
    /// （測試替身自動取得等值行為），EF 實作覆寫成合併查詢收斂資料庫往返。
    /// </summary>
    (ReportKpiAggregate Current, ReportKpiAggregate Previous) AggregateReportKpiPair(
        IssueExclusion exclusion, DateTime from, DateTime to, DateTime previousFrom, DateTime previousTo,
        IReadOnlyCollection<long>? hostIds, IReadOnlySet<string>? riskLevels, IReadOnlySet<IssueSeverity>? visibleSeverities) =>
        (AggregateReportKpi(exclusion, from, to, hostIds, riskLevels, visibleSeverities),
         AggregateReportKpi(exclusion, previousFrom, previousTo, hostIds, riskLevels, visibleSeverities));

    /// <summary>
    /// 報表「資料完整度」的缺漏主機日（本輪 F-a）。<paramref name="activeHostIds"/> 是呼叫端已決定的對象：
    /// 可見（授權範圍內）、啟用、未合併的存活主機；別名（被合併主機）的紀錄併入存活主機計算。
    /// 「日誌分析紀錄」＝ LogSource 不是 PRTG 的每日紀錄（只有 PRTG 訊號的主機日算缺漏）。
    /// 每台主機的起算日＝ max(期間起日, 該主機有史以來第一筆日誌分析紀錄的日期)、迄日＝期間內最後一個有任何主機
    /// 日誌分析紀錄的日期（<see cref="ReportCoverageAggregate.DataThrough"/>）；缺漏＝ max(0, 起訖天數 − 區間內紀錄天數)。
    /// 從沒有任何紀錄的主機不算。與靜音無關，<paramref name="exclusion"/> 只為符合介面慣例而保留。
    /// 預設實作回「沒有資料」狀態（測試替身自動取得）。
    /// </summary>
    ReportCoverageAggregate AggregateReportCoverage(
        IssueExclusion exclusion, DateTime from, DateTime to, IReadOnlyCollection<long> activeHostIds) =>
        ReportCoverageAggregate.Empty;
}

/// <summary>
/// 報表資料完整度的 SQL 端聚合結果：<paramref name="MissingHostDays"/> 是沒有日誌分析紀錄的主機日，
/// <paramref name="GapRecords"/> 是有紀錄但資料不完整或 Security log 未讀取的筆數（同一母體，呼叫端加總），
/// <paramref name="FirstData"/> 是同一母體有史以來第一筆日誌分析紀錄的日期（不受期間限制）。
/// </summary>
public sealed record ReportCoverageAggregate(int MissingHostDays, DateTime? DataThrough, bool NoData, int GapRecords = 0, DateTime? FirstData = null)
{
    /// <summary>沒有可評估資料（無對象主機或期間內無任何日誌分析紀錄）</summary>
    public static readonly ReportCoverageAggregate Empty = new(0, null, true);
}

/// <summary>
/// PRTG 規則命中的分組聚合結果（A2）
/// </summary>
public sealed record PrtgHitDateRow(string EventKey, DateTime RecordDate);

public sealed record PrtgRuleHitAggregate(string RuleCode, DateTime Date, int HitCount, int HostCount);

public sealed record ReportKpiAggregate(int TotalIssues, int HighRiskDays, int MediumRiskDays, int AffectedHosts, int CoverageGapDays);
public sealed record TrendAggregate(DateTime Date, int HighRisk, int MediumRisk, int ErrorCount);

/// <summary>
/// SQL 端推導出的風險日處理狀態（不含墓碑主機）。
/// </summary>
public sealed record DayHandlingProjection(long HostId, DateTime Date, string DayStatus, bool HasHandler);

/// <summary>單一問題的一個（存活主機, 日）出現，<see cref="SeverityRank"/> 為該日這個問題的最高嚴重度</summary>
public sealed record IssueHostDay(long HostId, DateTime Date, int SeverityRank);

/// <summary>規則試算的一列問題子列：<see cref="Count"/> 是當日該簽章的發生次數，<see cref="EventKey"/> 是 Linux 聚合時比對命中的規則 Id（Windows 為空）</summary>
public sealed record RuleTrialRow(long HostId, DateTime Date, string Source, int EventId, string EventKey, int Count);

/// <summary>單一問題在單一出現日的相異存活主機數（回饋十九輪批次G1）</summary>
public sealed class IssueDailyHostCount
{
    public string Source { get; init; } = string.Empty;
    public int EventId { get; init; }
    public DateTime Date { get; init; }
    public int HostCount { get; init; }
}

/// <summary>單一天（跨全部主機）的風險彙總</summary>
public sealed class DateRiskAggregate
{
    public DateTime Date { get; init; }
    public int HighRiskHosts { get; init; }
    public int MediumRiskHosts { get; init; }
    public int LowRiskHosts { get; init; }

    /// <summary>當天有關聯訊號的相異存活主機數</summary>
    public int CorrelationHosts { get; init; }

    /// <summary>當天有風險紀錄的相異存活主機數</summary>
    public int HostCount { get; init; }

    /// <summary>當天出現過的風險類型，依「最高嚴重度、問題數」排序（<see cref="CategoryAggregator"/> 同一套規則）</summary>
    public IReadOnlyList<string> Categories { get; init; } = Array.Empty<string>();
}

/// <summary>單一（存活）主機跨整段期間的風險彙總</summary>
public sealed class HostRiskAggregate
{
    public long HostId { get; init; }
    public int HighRiskDays { get; init; }
    public int MediumRiskDays { get; init; }
    public int LowRiskDays { get; init; }
    public int CorrelationDays { get; init; }

    /// <summary>期間內出現過的風險類型，依「最高嚴重度、問題數」排序（跨日去重）</summary>
    public IReadOnlyList<string> Categories { get; init; } = Array.Empty<string>();

    public DateTime LatestDate { get; init; }
    public string LatestRiskLevel { get; init; } = string.Empty;
    /// <summary>最新一天的風險日標題</summary>
    public string LatestHeadline { get; init; } = string.Empty;
    /// <summary>最新一天是否待補 AI（徽章判定用，與降級次數一起看）</summary>
    public bool LatestAiPending { get; init; }
    /// <summary>最新一天的 AI 格式異常降級次數</summary>
    public int LatestAiDegradedAttempts { get; init; }
    /// <summary>最新一天的 AI 狀態代碼（<c>HostDayAiStatus</c>，以原始標題判定）</summary>
    public string? LatestAiState { get; init; }
}

/// <summary>單一（存活主機, 完整簽章）在期間內最近一次出現的快照</summary>
public sealed class HostIssueOccurrence
{
    public long HostId { get; init; }
    public string IssueKey { get; init; } = string.Empty;
    public DateTime LastSeen { get; init; }
    public int SeverityRank { get; init; }

    /// <summary>最近一次出現當天的已知問題說明（回饋十九輪批次E1，依問題視角用），未命中規則為 null</summary>
    public string? KnownIssue { get; init; }

    /// <summary>
    /// 最近一次出現當天命中「重大」旗標（<c>elevates_day_risk</c>；舊資料的 Critical 經 <see cref="LegacySeverityRank.ForcesElevate"/> 視為重大）。
    /// 只有 <c>LatestOccurrences</c> 填這一欄（交辦單清單的嚴重度與重大旗標用），其他入口維持 false。
    /// </summary>
    public bool ElevatesDayRisk { get; init; }
}

/// <summary>
/// 單一風險類別在期間內的彙總（回饋十九輪批次D，§二-2「大數字該是去重筆數」）。
///
/// **兩種計數口徑並存，各自回答不同的問題**：
///   - <see cref="IssueTypeCount"/>（卡片大數字）＝相異 (Source, EventId) 數，跨主機跨日皆去重，
///     答的是「這個類別有幾種問題」。
///   - <see cref="RiskItemCount"/>＝這段期間「有幾個不同的（主機,問題）風險資訊」
///     ——同一台主機同一個問題連續多天出現只算一筆，答的是「現在有多少個問題要處理」。
///   - <see cref="CumulativeCount"/>（小字）＝主機×日的原始出現次數加總，答的是
///     「這段期間累計看到幾次」，數字大不代表問題多，只代表拖得久。
/// 過去只有後者（<c>CategoryAggregator</c> 的既有語意），且被誤當「有幾個問題」顯示，
/// 是外部審查點名「總覽儀表板看不出真正嚴重程度」的直接原因。
/// </summary>
public sealed class CategoryAggregate
{
    public string Category { get; init; } = string.Empty;

    /// <summary>去重問題類型數：相異 (SourceName 大小寫不敏感, EventId) 組合數，跨主機、跨日期皆去重</summary>
    public int IssueTypeCount { get; init; }

    /// <summary>去重風險資訊筆數：相異 (存活主機, Source, EventId) 組合數</summary>
    public int RiskItemCount { get; init; }

    /// <summary>主機×日累計出現次數（COUNT(*)，即舊 IssueCount 的語意）</summary>
    public long CumulativeCount { get; init; }

    /// <summary>相異存活主機數</summary>
    public int AffectedHosts { get; init; }

    /// <summary>期間內全部事件次數加總（原始日誌筆數，不去重——與風險資訊筆數是不同的量綱）</summary>
    public long TotalEvents { get; init; }

    /// <summary>
    /// 依風險資訊（去重後）的最高嚴重度分桶，三者之和＝<see cref="RiskItemCount"/>。
    /// 三級化後不再有 Critical 分桶（正規化為 High，見 <see cref="LegacySeverityRank"/>）。
    /// </summary>
    public int HighCount { get; init; }
    public int MediumCount { get; init; }
    public int LowCount { get; init; }

    /// <summary>
    /// 依「問題類型」（相異 Source+EventId，取該類型跨主機跨日的最高嚴重度）分桶，
    /// 三者之和＝<see cref="IssueTypeCount"/>——卡片大數字與嚴重度分解同一量綱。
    /// </summary>
    public int HighTypeCount { get; init; }
    public int MediumTypeCount { get; init; }
    public int LowTypeCount { get; init; }

    /// <summary>命中「重大」旗標（或舊資料 Critical 正規化強制）的風險資訊筆數，去重口徑</summary>
    public int ElevatesCount { get; init; }
}

/// <summary>
/// 目前靜音中的一個問題（<see cref="IIssueAggregateQuery.CurrentlyMutedIssues"/> 的回傳列）。
/// <see cref="Category"/>／<see cref="MaxSeverityRank"/> 與 <see cref="IssueAggregate"/> 同口徑：
/// 類別取期間內最近一天的類別、嚴重度為期間最高並經 LegacySeverityRank 正規化。
/// </summary>
public sealed record MutedIssueSummary(string Source, int EventId, string Category, int MaxSeverityRank);

public sealed record DayTodoAggregate(
    int TotalCount, int OpenCount, int InProgressCount, int ResolvedCount, int OverdueCount);

/// <summary>一個問題的主機數與總次數（<see cref="IIssueAggregateQuery.AggregateHostTotals"/> 的回傳列）</summary>
public sealed record IssueHostTotals(string Source, int EventId, int HostCount, long TotalCount);
