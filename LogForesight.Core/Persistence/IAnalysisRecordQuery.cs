namespace LogForesight.Core.Persistence;

/// <summary>
/// 待補 AI 查詢的日期範圍與方向（AI 排程分層消化用，docs/WEB-SPEC.md §9.10）。
/// <paramref name="From"/> 含、<paramref name="ToExclusive"/> 不含，皆以日期比較；null＝不限。
/// </summary>
public sealed record PendingAiQuery(DateTime? From = null, DateTime? ToExclusive = null, bool OldestFirst = false)
{
    /// <summary>全範圍、日期新到舊。</summary>
    public static readonly PendingAiQuery All = new();
}

/// <summary>
/// 查詢條件。全部欄位為選用（null／空 = 不限），組合起來就是 Web 的主篩選列
/// （主機／日期區間／風險層級／風險類型／Event ID）。
/// </summary>
public class RecordQueryFilter
{
    /// <summary>
    /// 限定主機識別（PK 為主、名稱為舊紀錄 fallback，比對規則見 <see cref="HostMatcher"/>）。
    /// **空集合 = 查不到任何資料**，不是「不限」——授權範圍為空的使用者必須得到空結果，
    /// 若把空集合當成不限，沒有任何授權的人反而看得到全部，那是最糟的失敗方向。
    /// null 才代表不限（僅供不需授權過濾的內部呼叫使用）。
    ///
    /// 一台主機可能對應多個識別（本身＋已併入它的墓碑列），由呼叫端以
    /// <see cref="HostIdentityResolver.Expand"/> 展開後傳入。
    /// </summary>
    public IReadOnlyCollection<HostKey>? Hosts { get; set; }

    public DateTime? From { get; set; }

    public DateTime? To { get; set; }

    /// <summary>風險等級（高/中/低）</summary>
    public IReadOnlyCollection<string>? RiskLevels { get; set; }

    /// <summary>風險類型；紀錄中任一問題簽章屬於這些類別即命中</summary>
    public IReadOnlyCollection<IssueCategory>? Categories { get; set; }

    /// <summary>嚴重度；紀錄中任一問題簽章達到此嚴重度即命中（報表下鑽用）</summary>
    public IssueSeverity? MinSeverity { get; set; }

    /// <summary>指定 Event ID；紀錄中任一問題簽章的 EventId 相符即命中</summary>
    public int? EventId { get; set; }

    /// <summary>指定來源（搭配 EventId 做跨主機同簽章查詢）</summary>
    public string? Source { get; set; }
}

/// <summary>
/// 分析紀錄的查詢（Web 專用的讀取介面，↔ lf_daily_records 的查詢路徑）。
///
/// 與批次用的 <see cref="IAnalysisRecordReader"/> 刻意分開（ISP）：
/// 批次要的是「近 N 天」「這天有沒有紀錄」，Web 要的是多條件篩選與分頁，
/// 合成一個介面會讓兩邊都被迫依賴自己用不到的方法。
///
/// 語意（尤其是 <see cref="RecordQueryFilter.Hosts"/> 空集合的行為）由合約測試強制一致，
/// Sqlite 與 SqlServer 兩個 provider 跑同一組案例。
/// </summary>
public interface IAnalysisRecordQuery
{
    /// <summary>Single-row, bounded lookup by immutable SQL parent id for durable notification retries.</summary>
    ExactAnalysisRecordLookup LookupByRecordId(long recordId, int maximumPayloadBytes = WorkflowRecoveryPage.MaximumPayloadBytes) =>
        throw new NotSupportedException("This record query does not support bounded exact-record lookup.");

    /// <summary>取每個主機／PRTG disk 趨勢 sensor 最新一筆有界證據，不載入無關每日紀錄。</summary>
    List<DiskTrendEvidenceRecord> QueryDiskTrendEvidence(
        IReadOnlyCollection<(long HostId, string SensorId)> hostSensors, DateTime from, DateTime to);

    /// <summary>依條件查詢，依日期新到舊排序</summary>
    List<DailyAnalysisRecord> Query(RecordQueryFilter filter);

    /// <summary>
    /// 依條件查詢，回傳輕量版 <see cref="DailyAnalysisRecord"/>（回饋十九輪批次E3）：
    /// 只填「明細清單頁需要處理狀態篩選時」實際會讀到的欄位（B1 抽出欄＋TopIssues 的判定用子集），
    /// 不反序列化整份 <c>ContentJson</c>——<see cref="Query"/> 在 Statuses/Overdue/Unassigned
    /// 篩選啟用時必須整批撈回才能算出每筆的處理狀態，2000 台規模下那正是全量載入整份分析內容
    /// 的效能熱點。TopIssues 只帶判定與分類需要的欄位（不含 SampleMessages／KeyDetails 等
    /// 僅風險日詳情頁會用到的內容），CorrelationAlerts 只表達「有沒有」（單一佔位元素，
    /// 呼叫端一律只檢查 Count > 0，不讀內容）。
    /// </summary>
    List<DailyAnalysisRecord> QueryLightweight(RecordQueryFilter filter);

    /// <summary>
    /// <see cref="QueryLightweight"/> 以相同篩選會回傳的筆數**下界**，只做一次計數查詢、不載入任何紀錄內容；
    /// 供「候選數超過上限就拒絕」的呼叫端在整批載入之前先擋下。保證 <c>下界 ≤ QueryLightweight(filter).Count</c>：
    /// 只計入 SQL 條件與記憶體端覆核必然相同的列（日期、風險等級、以 host_id 歸戶的主機）；
    /// 帶問題層級條件（類別／最低嚴重度／事件／來源）時記憶體端還會再覆核，不能保證相同，回傳 null＝無法預先判斷。
    /// 預設實作回傳 null（呼叫端退回「載入後再檢查」）。
    /// </summary>
    int? CountLightweightAtLeast(RecordQueryFilter filter) => null;

    /// <summary>
    /// <see cref="QueryLightweight"/> 的「只要日層級狀態」版本：篩選與排序完全相同，但只投影
    /// 主機、日期、風險等級、AI 狀態與原始標題、資料來源與 Security 記錄檔讀取狀況這幾個欄位，**不讀問題子表**（<see cref="DailyAnalysisRecord.TopIssues"/> 為空）。
    /// 供只看「這一天有沒有紀錄、要不要補跑」的呼叫端使用（例如執行前預覽）。
    /// 帶問題層級條件（類別／最低嚴重度／事件／來源）時需要問題列才能覆核，退回 <see cref="QueryLightweight"/>。
    /// 預設實作直接呼叫 <see cref="QueryLightweight"/>。
    /// </summary>
    List<DailyAnalysisRecord> QueryDayStatusLightweight(RecordQueryFilter filter) => QueryLightweight(filter);

    /// <summary>Keyset-paged authoritative rows for resumable workflow reconstruction; SQL caps each JSON prefix.</summary>
    WorkflowRecoveryPage QueryWorkflowRecoveryPage(DateTime from, DateTime to, long afterRecordId, int take) =>
        throw new NotSupportedException("This record query does not support workflow recovery paging.");

    /// <summary>單筆、較大上限的恢復讀取（超過單頁上限的主機日逐列恢復用）；回傳只含這一列的頁。</summary>
    WorkflowRecoveryPage QueryWorkflowRecoveryRecord(long recordId, int maximumPayloadBytes) =>
        throw new NotSupportedException("This record query does not support single-row workflow recovery.");

    /// <summary>Bounded scalar projection for closing notification plans, including below-threshold days.</summary>
    List<NotificationWorkflowRecord> QueryNotificationWorkflowPage(DateTime from, DateTime to, long afterRecordId, int take) =>
        throw new NotSupportedException("This record query does not support notification workflow paging.");

    /// <summary>Bounded keyset page of one host's retained parent days for durable PRTG mode replay.</summary>
    List<NotificationWorkflowRecord> QueryModeReplayHostPage(long hostId, DateTime from, DateTime to,
        long afterRecordId, int take) =>
        throw new NotSupportedException("This record query does not support host mode replay paging.");

    /// <summary>Batch existence check for at most 500 exact host-day keys during orphan cleanup.</summary>
    HashSet<(long HostId, DateTime Date)> ExistingHostDays(IReadOnlyCollection<(long HostId, DateTime Date)> keys) =>
        throw new NotSupportedException("This record query does not support workflow orphan checks.");

    /// <summary>
    /// 單筆紀錄（主機＋日期）；不存在回 null。
    /// 主機以識別集合表示——併入其他主機後同一台機器會有多個識別（本身＋墓碑），
    /// 依傳入順序擇一命中（呼叫端把存活主機排在最前，見 <see cref="HostIdentityResolver.Expand"/>）。
    /// </summary>
    DailyAnalysisRecord? GetOne(IReadOnlyCollection<HostKey> hosts, DateTime date);

    /// <summary>
    /// 分頁查詢（docs/archive/HISTORY.md P1-2），依「風險等級→有無關聯訊號→日期」新到舊排序——
    /// 與 <c>RecordListQueryService.Search</c> 清單頁的排序同一套規則。
    ///
    /// 與 <see cref="Query"/> 不同：<see cref="Query"/> 撈回全部符合條件的紀錄（批次與不分頁呼叫端用），
    /// 這個方法在條件允許時直接在 SQL 端排序＋分頁，不必先把全部符合條件的紀錄撈進記憶體——
    /// 這是 2000 台規模下清單頁效能的關鍵。若篩選條件裡含有無法下推的殘餘（見
    /// <see cref="EfAnalysisRecordStore"/> 的實作說明），會退回「SQL 過濾＋整批撈回→記憶體排序與分頁」，
    /// 正確性優先，退化的只有效能。
    ///
    /// sortKey（選填，表格表頭排序，docs/WEB-SPEC.md §9.2）：date | host | risk。
    /// null／不合法值＝維持預設的「風險→關聯→日期」緊急程度排序（既有行為不變）。
    /// </summary>
    PagedResult<DailyAnalysisRecord> QueryPage(RecordQueryFilter filter, int page, int pageSize, string? sortKey = null, bool ascending = false);

    /// <summary>
    /// 窗口內「哪個主機（HostId）、哪一天有分析紀錄」的輕量投影（執行監控頁 NetIQ 主機專用，
    /// docs/WEB-SPEC.md §9.10）。NetIQ 主機沒有個別的 <c>batch_runs</c> 紀錄（管線只用主批次
    /// 那一筆彙總計數，見 <c>NetiqPipelineService</c>），「當日是否有分析紀錄」是唯一可用的執行代理指標。
    /// 只投影 HostId／RecordDate，不反序列化整份 ContentJson——避免逐格查詢在兩千台規模下退化成
    /// 全量載入。HostId=0（舊列／無主機識別）不列入，NetIQ 紀錄必有真實 HostId。
    /// </summary>
    /// <param name="logAnalysisOnly">true＝排除只有 PRTG finding 的主機日（執行監看、涵蓋類統計用）。</param>
    HashSet<(long HostId, DateTime Date)> ListHostDates(DateTime from, DateTime to, bool logAnalysisOnly = false);

    /// <summary>
    /// 依日期範圍查「AI 格式異常降級」案例的**完整**紀錄（非輕量投影），日期新到舊、同日依主機 id、紀錄 id；
    /// 最多 <paramref name="take"/> 筆。<paramref name="from"/>、<paramref name="to"/> 皆含界（以日期比較）。
    /// 案例判定只有這一處（條件全部下推到 SQL，不載入不相關列）：
    /// 降級次數 &gt; 0 且仍未成功（<c>AiPending</c>，或次數已達 <see cref="LogForesight.Core.Service.AiDegradation.MaxAttempts"/> 放棄）；
    /// 或標題精確等於歷史資料的 <see cref="LogForesight.Core.Service.LogAnalysisService.AiFormatAnomalyHeadline"/>。
    /// 已恢復成功（次數 &gt; 0、不待補、未達上限）不是案例。
    /// 不套用主機授權——呼叫端自行處理；詳情已清除的列照回（<see cref="DailyAnalysisRecord.DetailPruned"/>＝true）。
    /// take ≤ 0 或日期區間顛倒回空清單。
    /// </summary>
    List<DailyAnalysisRecord> QueryAiDegradedCases(DateTime from, DateTime to, int take);

    /// <summary>
    /// 取一批待補 AI 的主機日（批次C）：條件 ai_pending = true，日期範圍與方向由 <paramref name="query"/> 決定
    /// （null＝全範圍、日期新到舊）；同日依主機、紀錄 id 排序。
    /// 不反序列化 ContentJson，只回傳識別資訊與重建 AI 輸入時必要的最小欄位（沿用 QueryLightweight 投影手法）。
    /// </summary>
    List<DailyAnalysisRecord> QueryPendingAi(int batchSize, PendingAiQuery? query = null);

    /// <summary>
    /// 待補總數計數（批次C）：回傳目前全庫 ai_pending = true 的筆數。
    /// SQL 端 COUNT，不載入列資料。
    /// </summary>
    int CountPendingAi();

    /// <summary>
    /// 強制重新分析（批次D2）：把全庫「該有 AI」的紀錄整批重標為待補，回傳受影響筆數。
    /// 規則更新後要讓既有結論重跑一遍時使用。
    ///
    /// 判準是 <c>風險等級 != 低</c>——與
    /// <see cref="LogForesight.Service.LogAnalysisService"/> 決定 AiPending 的判準同源：
    /// 低風險日不送 AI，標成待補只會讓補跑回 Skipped 並以通用字樣覆寫既有的 AI 白話，
    /// 所以已有 AI 白話的低風險列也不標、內容維持不變。
    ///
    /// SQL 端整批 UPDATE：**不逐筆讀寫、不重寫 content_json**（幾十萬列不可行）。
    /// 因此欄位與 ContentJson 內的同名值會短暫不一致——這是設計內行為，
    /// 待補判定一律以欄位為事實來源（見批次C）。
    /// </summary>
    int MarkAllForAiRerun();

    /// <summary>
    /// 批次候選日：一次查多台主機 × 多個問題鍵（<see cref="IssueSignatureKey.For(LogIssueSignature)"/>）
    /// 出現過的日子。主機比對語意同 <see cref="Query"/> 的 <see cref="RecordQueryFilter.Hosts"/>；
    /// 結果以（主機, 鍵, 日）去重，<see cref="IssueDayHit.HostId"/> 是紀錄自帶的主機 id。
    /// hosts 或 issueKeys 為空回空清單。
    /// </summary>
    List<IssueDayHit> IssueDaysFor(IReadOnlyCollection<HostKey> hosts, IReadOnlyCollection<string> issueKeys);
}

/// <summary>一個授權主機 sensor 的最新落盤趨勢證據。</summary>
public sealed record DiskTrendEvidenceRecord(long HostId, DateTime RecordDate, string SensorId, string? Detail);

/// <summary>批次候選日查詢的一筆命中：某主機某天出現某問題鍵（Date 只含日期部分）</summary>
public sealed record IssueDayHit(long HostId, string IssueKey, DateTime Date);

public sealed record NotificationWorkflowRecord(long RecordId, long HostId, DateTime Date, string RiskLevel);
public sealed record ModeReplayHostDay(long RecordId, long HostId, DateTime Date);

public sealed record ExactAnalysisRecordLookup(long RecordId, long HostId, DateTime Date, string RiskLevel,
    bool Exists, bool PayloadTooLarge, bool DetailPruned, bool Malformed, DailyAnalysisRecord? Record,
    bool IdentityMismatch = false);

/// <summary>One source row that cannot safely be deserialized within the workflow recovery payload bound.</summary>
public sealed record WorkflowRecoveryWaitingHostDay(long RecordId, long HostId, DateTime Date,
    string ReasonCode, int ReportedPayloadCharacters, long CapturedWriteRevision = 0,
    DateTime CapturedAtUtc = default);

/// <summary>Bounded keyset page. RawCount and NextRecordId include valid, oversized, and malformed rows.</summary>
public sealed record WorkflowRecoveryPage(IReadOnlyList<DailyAnalysisRecord> Records,
    IReadOnlyList<WorkflowRecoveryWaitingHostDay> WaitingHostDays, int RawCount, long? NextRecordId,
    long PayloadBytesRead, IReadOnlyDictionary<long, long>? CapturedWriteRevisions = null)
{
    public const int MaximumRows = 100;
    public const int MaximumPayloadBytes = 128 * 1024;
    public const int MaximumPayloadPrefixCharacters = MaximumPayloadBytes + 1;
    /// <summary>逐列恢復的單列上限（暫定）：超過的主機日維持恢復等待並在系統健康警示——代表資料異常，需要人看。</summary>
    public const int MaximumOversizedPayloadBytes = 4 * 1024 * 1024;
}
