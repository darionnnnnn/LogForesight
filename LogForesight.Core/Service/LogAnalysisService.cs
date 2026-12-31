using System.Diagnostics;
using NLog;

namespace LogForesight.Core.Service;

/// <summary>
/// 每日分析流程：取多來源 log → 聚合 → 規則分類 → 帶入近期歷史 → 呼叫 AI 白話翻譯 → 寫回歷史。
/// 設計原則見 docs/archive/HISTORY.md：規則/趨勢/關聯三層負責偵測與風險判定（確定性、AI 判斷只能
/// 把風險往上拉不能往下壓），AI 負責把這些結論翻譯成白話——低風險日（三層皆無訊號）不呼叫 AI。
/// </summary>
public class LogAnalysisService
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    /// <summary>低風險日定案文字（統計段與 <see cref="RetryAiAsync"/> 的低風險跳過共用）</summary>
    public const string LowRiskHeadline = "今日狀況正常，無需處理";

    /// <summary>低風險日的標題：資料不完整時只能說尚未偵測到，不看當天有沒有低風險問題（缺資料要講清楚）。</summary>
    private static string LowRiskDayHeadline(DailyAnalysisRecord record) =>
        record.HasCoverageGap ? NoAiSummary.NoIssueIncompleteHeadline : LowRiskHeadline;

    /// <summary>敘事欄位（story/trend_story/action）的合理長度上限。這些是一到兩句話的白話敘述，
    /// 不該超過這個長度，超過視為模型異常重複輸出（JSON 語法可能仍合法，但內容不合理），觸發 JSON 重試。
    /// 公開是為了讓診斷匯出的說明與案例回覆形狀判定引用同一個值，不各寫一份</summary>
    public const int MaxSummaryChars = 600;

    /// <summary>標題欄位（headline）的長度上限——比敘事欄位更短，一句話而非一段話</summary>
    public const int MaxHeadlineChars = 60;

    /// <summary>「重點速報」（brief）的長度上限。brief 是選填欄位，不進 validate（不合格不重試、不降級），
    /// 超長時由 <see cref="NormalizeBrief"/> 截到句末或丟棄</summary>
    public const int MaxBriefChars = 150;

    /// <summary>格式異常降級摘要的說明前綴（嘗試次數前段）；產生處（<see cref="BuildAiFormatAnomalySummary"/>）與
    /// 診斷匯出的解析（<see cref="TryParseAiFormatAnomalySummary"/>）共用，不各寫一份字面值</summary>
    public const string AiFormatAnomalySummaryPrefixHead = "（AI 回覆經 ";

    /// <summary>格式異常降級摘要的說明前綴（嘗試次數後段）</summary>
    public const string AiFormatAnomalySummaryPrefixTail = " 次嘗試仍未通過 JSON 檢查，保留原文供參考）";

    /// <summary>組出格式異常降級的摘要：說明前綴＋截斷後的回覆原文</summary>
    internal static string BuildAiFormatAnomalySummary(int attempts, string rawContent) =>
        $"{AiFormatAnomalySummaryPrefixHead}{attempts}{AiFormatAnomalySummaryPrefixTail}{TextTruncation.Truncate(rawContent, MaxSummaryChars)}";

    /// <summary>
    /// 把格式異常降級摘要拆成「嘗試次數」與「保留的回覆原文」。前綴不存在或次數解析不到時，
    /// <paramref name="attempts"/> 為 null，<paramref name="reply"/> 為整段摘要（不剝除任何內容）；回傳值表示前綴是否存在。
    /// </summary>
    public static bool TryParseAiFormatAnomalySummary(string? summary, out int? attempts, out string reply)
    {
        attempts = null;
        reply = summary ?? string.Empty;
        if (!reply.StartsWith(AiFormatAnomalySummaryPrefixHead, StringComparison.Ordinal)) return false;

        var tailAt = reply.IndexOf(AiFormatAnomalySummaryPrefixTail, AiFormatAnomalySummaryPrefixHead.Length, StringComparison.Ordinal);
        if (tailAt < 0) return false;

        var digits = reply.Substring(AiFormatAnomalySummaryPrefixHead.Length, tailAt - AiFormatAnomalySummaryPrefixHead.Length);
        if (int.TryParse(digits, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n))
            attempts = n;
        reply = reply[(tailAt + AiFormatAnomalySummaryPrefixTail.Length)..];
        return true;
    }

    /// <summary>
    /// 歷史資料的格式異常降級標題（原文保留）。新的降級不再寫入這個標題（改為規則層結論加次數後綴，
    /// 見 <see cref="AiDegradation"/>）；保留常數是為了讓匯出仍認得存量資料中標題精確等於它的案例。
    /// </summary>
    public const string AiFormatAnomalyHeadline = "AI 回覆格式異常，以下為原始內容";

    private readonly EventLogService _eventLogService;
    private readonly IAiService _aiService;
    private readonly IAnalysisRecordStore _historyService;
    private readonly ISuppressionStore _suppressionStore;
    private readonly RiskReportService? _reportService;

    /// <summary>組裝時注入的報告服務（工廠組裝驗證用）</summary>
    internal RiskReportService? ReportService => _reportService;
    private readonly string _serverDescription;
    private readonly string _host;
    private readonly long _hostId;
    private readonly AnalysisPromptBuilder _promptBuilder;
    private readonly string _hostOs;
    private readonly IRiskyEventStore? _riskyEventStore;
    private readonly IReadOnlyCollection<long> _hostGroupIds;
    private readonly List<RuleSuppression>? _suppressionSnapshot;
    private readonly AnalysisLogSource _logSource;
    private readonly Func<DateTime, Func<EventLogEntryData, bool>, EventLogScanResult>? _localSecuritySupplementScanner;

    /// <param name="suppressionStore">主機級告警抑制設定（見 docs/RULES-SPEC.md）：只影響「要不要吵」
    /// （通知、風險升級），偵測與紀錄照常——事件照樣聚合、命中規則、寫入歷史，只是不進告警清單、不拉高風險</param>
    /// <param name="serverDescription">伺服器角色描述（如「AD 網域控制站」），會帶入 prompt 讓 AI 依環境判讀；空字串則略過</param>
    /// <param name="reportService">提供時，風險「中」以上的日期會產生風險報告全文（存入 lf_reports）</param>
    /// <param name="host">寫入紀錄的主機名稱；null/空字串時預設為 Environment.MachineName（本機情境的自然值）</param>
    /// <param name="hostId">寫入紀錄的主機 PK（主機清單登記後取得）。**紀錄與主機的關聯鍵**；
    /// 0＝取不到主機列時的降級，查詢端會退回以主機名稱比對，分析本身不受影響</param>
    /// <param name="riskyEventStore">風險 log 暫存（回饋十三輪 C）：只有 <see cref="RetryAiAsync"/>
    /// （孤兒補跑）用得到——原始 log 不落地，補跑時要重建深析報告的佐證只能從這裡撈。
    /// null＝不補（沿用既有「報告從缺」行為，本機分析路徑一律傳 null）</param>
    /// <param name="hostGroupIds">這台主機目前所屬的主機群組 Id（回饋十三輪 F：抑制的 Group／Site
    /// 範圍判定要知道主機的群組成員資格，見 <see cref="SuppressionFilter"/>）。呼叫端解析一次傳入，
    /// 這裡不查 store——null／未提供＝視為不屬於任何群組，Group 範圍的抑制對這台主機不生效
    /// （Host／Site 範圍不受影響）。</param>
    /// <param name="suppressionSnapshot">整批執行（NetIQ pipeline）用的抑制清單快照（回饋十四輪 A3）：
    /// 呼叫端在 run 開始時 <c>LoadAll()</c> 一次，往下傳給每台主機每一天共用，取代原本每主機日各自
    /// 呼叫一次 <c>LoadAll()</c>（2000 台×14 天＝28,000 次整份反序列化）。null＝維持既有行為，
    /// 每次用到都即時查 <see cref="_suppressionStore"/>（本機分析路徑單機單次執行，這個成本本來就
    /// 可忽略，不需要快照；也讓「排程執行中使用者新增的抑制」在本機路徑仍是即時生效）。
    /// 快照語意：整趟 run 內看到的是同一份清單，run 開始後才新增的抑制要下次執行才生效——
    /// 對批次規模執行反而更一致（不會同一晚不同主機看到不同的抑制清單）。</param>
    /// <param name="logSource">事件資料實際來源。只有 Local 分析可補查執行此服務的主機 Security 4624；
    /// 遠端來源只使用傳入的遠端 4624 與 RDP 事件。</param>
    /// <param name="localSecuritySupplementScanner">可選的本機 4624 補查提供者，供隔離測試驗證來源邊界；
    /// 第二個參數是補掃的事件過濾（只留與失敗集合有帳號或 IP 交集的 4624），提供者應照樣套用或原樣回傳皆可；
    /// null 時由 <see cref="EventLogService.ScanRange"/> 讀取本機 Security log。</param>
    public LogAnalysisService(EventLogService eventLogService, IAiService aiService, IAnalysisRecordStore historyService,
        ISuppressionStore suppressionStore, string serverDescription = "", RiskReportService? reportService = null,
        string? host = null, long hostId = 0, IRiskyEventStore? riskyEventStore = null,
        IReadOnlyCollection<long>? hostGroupIds = null, List<RuleSuppression>? suppressionSnapshot = null,
        AnalysisLogSource logSource = AnalysisLogSource.Local,
        Func<DateTime, Func<EventLogEntryData, bool>, EventLogScanResult>? localSecuritySupplementScanner = null,
        string hostOs = WebHost.OsWindows)
    {
        _hostOs = hostOs;
        _eventLogService = eventLogService;
        _aiService = aiService;
        _historyService = historyService;
        _suppressionStore = suppressionStore;
        _serverDescription = serverDescription;
        _reportService = reportService;
        _host = string.IsNullOrEmpty(host) ? Environment.MachineName : host;
        _hostId = hostId;
        _promptBuilder = new AnalysisPromptBuilder(aiService);
        _riskyEventStore = riskyEventStore;
        _hostGroupIds = hostGroupIds ?? Array.Empty<long>();
        _suppressionSnapshot = suppressionSnapshot;
        _logSource = logSource;
        _localSecuritySupplementScanner = localSecuritySupplementScanner;
    }

    /// <summary>run 開始時已有快照就用快照，否則即時查 store——見建構子 <c>suppressionSnapshot</c> 參數說明。</summary>
    private List<RuleSuppression> LoadSuppressions() => _suppressionSnapshot ?? _suppressionStore.LoadAll();

    /// <summary>
    /// 本機分析統計段並寫入（docs/archive/FEEDBACK-12-PLAN.md §3.3、批次 E）：
    /// 只做統計段並寫入資料庫（不在此同步呼叫 AI，AI 留給 AI 排程處理）。
    /// 兩階段脫鉤：統計先寫入，AI 由背景消費者（AI 排程）延後以 <see cref="RetryAiAsync"/> 補上。
    ///
    /// 參數：<c>useAi</c> false＝統計模式（聚合、規則分類、趨勢比對照常，但不排 AI）；
    /// <c>dataIncomplete</c> true＝本日事件來源不完整，寫入紀錄供趨勢基準排除；
    /// <c>securityLogAvailable</c> false 時停用相關規則層偵測並在趨勢基準排除本日 Security 簽章；
    /// <c>channels</c> 為各頻道讀取三態（null＝舊呼叫端，退回三頻道假設）；
    /// <c>replaceExisting</c> true 時刪除緊貼 <see cref="IAnalysisRecordStore.Append"/> 之前，
    /// 分析途中拋例外時舊紀錄仍在。
    /// </summary>
    public async Task<DailyAnalysisRecord> AnalyzeDayStatisticalAsync(DateTime targetDate, List<EventLogEntryData> logs, bool useAi = true,
        int historyDays = 14, bool dataIncomplete = false, bool? securityLogAvailable = true, ChannelAvailability? channels = null,
        CancellationToken ct = default, bool replaceExisting = false, bool deferNonAiReport = false)
    {
        ct.ThrowIfCancellationRequested();

        var sw = Stopwatch.StartNew();

        var (record, _) = await BuildStatisticalRecordAsync(
            targetDate, logs, useAi, historyDays, dataIncomplete, securityLogAvailable, channels, ct,
            deferNonAiReport: deferNonAiReport);

        ct.ThrowIfCancellationRequested();

        if (_hostId == 0)
        {
            record.AiPending = false;
        }

        record.RiskReportPending = RiskLevels.IsActionable(record.RiskLevel);

        CommitRecord(record, targetDate, replaceExisting, sw.ElapsedMilliseconds);
        if (!deferNonAiReport) PersistPendingRiskReport(record);

        return record;
    }

    private void CommitRecord(DailyAnalysisRecord record, DateTime targetDate, bool replaceExisting, long elapsedMs)
    {
        if (replaceExisting)
        {
            // 刪舊日與寫新日同一個交易：寫入失敗時舊紀錄仍在
            _historyService.ReplaceDay(record);
        }
        else
        {
            _historyService.Append(record);
        }

        Log.Info("完成分析 {Date:yyyy-MM-dd}：風險={Risk}, 錯誤={Errors}, 警告={Warnings}, 稽核={Audit}, " +
                 "aiAnalyzed={AiAnalyzed}, 耗時={ElapsedMs}ms, 報告參照={ReportFile}",
            targetDate, record.RiskLevel, record.ErrorCount, record.WarningCount, record.AuditEventCount,
            record.AiAnalyzed, elapsedMs, record.ReportFile ?? "(無)");
    }

    private void PersistPendingRiskReport(DailyAnalysisRecord record)
    {
        var draft = record.PendingRiskReportDraft;
        if (draft == null) return;

        string? reportFile = null;
        try
        {
            if (record.RecordId > 0 &&
                StringComparer.Ordinal.Equals(draft.DecisionInputFingerprint,
                    HostDayWorkflowFingerprint.ForReportInput(record)) &&
                StringComparer.Ordinal.Equals(draft.PrtgEvidenceFingerprint,
                    HostDayWorkflowFingerprint.PrtgInputFingerprint(record)))
                reportFile = _historyService.AttachDailyRiskReport(record.Date, draft, record.RecordId,
                    HostDayWorkflowFingerprint.ForRecord(record), draft.PrtgEvidenceFingerprint);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warn(ex, "{Date:yyyy-MM-dd} 報告草稿未能在主機日交易中附掛", record.Date);
        }

        if (reportFile == null)
        {
            record.ReportFile = null;
            record.PrtgReportEvidenceFingerprint = null;
            Log.Warn("{Date:yyyy-MM-dd} 報告草稿與目前主機日不符或附掛失敗，未發布報告參照", record.Date);
        }
        else
        {
            record.ReportFile = reportFile;
            record.PrtgReportEvidenceFingerprint = draft.PrtgEvidenceFingerprint;
        }
        record.PendingRiskReportDraft = null;
    }

    /// <summary>
    /// 統計段（docs/archive/FEEDBACK-12-PLAN.md §3.3）：聚合、規則分類、趨勢／慢速趨勢／關聯比對——
    /// 全部確定性計算，不呼叫 AI。回傳的 <see cref="DailyAnalysisRecord"/> 在「不需要 AI」時
    /// 已經是定案內容（含報告檔，若風險可行動）；「需要 AI」時則是暫代內容（Headline/Summary
    /// 顯示排隊中字樣、<c>AiPending=true</c>），<c>NeedsAi</c> 為 true，由 AI 排程之後以
    /// <see cref="RetryAiAsync"/> 補完。
    ///
    /// 「需要 AI」的判準：<c>useAi &amp;&amp; !lowRisk</c>——低風險日（規則／趨勢／慢速趨勢／關聯四層皆無訊號）
    /// 一律直接定案（標題見 <see cref="LowRiskDayHeadline"/>），不排 AI。
    /// </summary>
    /// <param name="hostOs">'windows'（預設）｜'linux'（docs/archive/FEEDBACK-12-PLAN.md §4.3）：Linux 主機
    /// 跳過跨 log 關聯比對（<see cref="CorrelationAnalyzer"/> 目前無 Platform 概念，Linux 事件
    /// 餵進去會被 Windows 事件 ID 群組靜默誤讀）並在 UncoveredChecks 誠實申報「不適用」，
    /// 不是還沒做完；本機路徑固定 Windows，不傳這個參數。</param>
    internal async Task<(DailyAnalysisRecord Record, bool NeedsAi)> BuildStatisticalRecordAsync(
        DateTime targetDate, List<EventLogEntryData> logs, bool useAi = true, int historyDays = 14,
        bool dataIncomplete = false, bool? securityLogAvailable = true, ChannelAvailability? channels = null,
        CancellationToken ct = default, string hostOs = WebHost.OsWindows, bool deferNonAiReport = false)
    {
        Log.Info("開始分析 {Date:yyyy-MM-dd}：log 筆數={LogCount}, useAi={UseAi}", targetDate, logs.Count, useAi);

        var issues = LogAggregator.Aggregate(logs);

        // 主機級告警抑制（見 docs/RULES-SPEC.md）：只標記「這個簽章命中的規則被本機抑制」，
        // 不影響聚合、分類或後續寫入歷史——偵測與紀錄照常，只是後面判定風險/組告警文字時要跳過它。
        // 保留完整的 activeSuppressions（含 Reason）供風險報告的「已抑制的告警」區塊顯示。
        //
        // 簽章級抑制（回饋十五輪 A-1）：issue.RuleId==null（Other 類未命中規則）過去完全沒有
        // 抑制掛載點，是 A1 指出的核心缺口。TargetType=Signature 的抑制以 IssueSignatureKey 比對，
        // 不看有沒有命中規則——同一個 issue 也可能同時被 Rule 與 Signature 兩種抑制命中，兩者是
        // 「或」的關係，任一命中即算抑制。
        //
        // 問題靜音（IssueMute）：由完整清單取出，以紀錄日（targetDate）判定，不以執行時間判定——
        // 重新分析過去的日子永遠得到同一個答案。activeSuppressions 本身不含靜音項目。
        var allSuppressions = LoadSuppressions();
        var activeSuppressions = SuppressionFilter.ActiveForHost(allSuppressions, _host, _hostGroupIds, DateTime.Now);
        var mutes = SuppressionFilter.MutesOf(allSuppressions);
        SuppressionFilter.MarkSuppressed(issues, activeSuppressions, mutes, targetDate);
        // 傳給報告（含 AI 段的報告）的抑制清單：生效中抑制＋當日命中的靜音項目，供「已抑制的告警」反查原因
        var reportSuppressions = activeSuppressions.Concat(SuppressionFilter.MutesOn(mutes, targetDate)).ToList();

        // EntryType 0 是 classic API 讀到的 Critical 等級事件（如 Kernel-Power 41），計入錯誤
        var errorCount = logs.Count(l => l.EntryType == LogEntryType.Error || (int)l.EntryType == 0);
        var warningCount = logs.Count(l => l.EntryType == LogEntryType.Warning);
        var auditCount = logs.Count(l => l.EntryType is LogEntryType.FailureAudit or LogEntryType.SuccessAudit);

        // 錨定在被分析的那一天：回補中間缺漏日時，檔案裡已經有該日之後的紀錄，
        // 而 TrendAnalyzer 不自行過濾日期——不錨定就等於拿後來發生的事去判斷這一天
        // 只有 PRTG finding 的主機日事件數全零，不能進日誌基線（會壓低中位數、冒充「多數日無錯誤」）
        var history = _historyService.ReadRecent(targetDate, historyDays)
            .Where(r => r.LogSource != AnalysisLogSource.Prtg).ToList();

        // 基準一律排除被分析日自己：ReadRecent 窗口含錨定日，正常缺日分析時該日沒有紀錄、
        // 這行是 no-op；但重新分析既有日（replaceExisting）時舊紀錄要到寫入前才刪，不排除的話
        // 舊版的「今天」會混進趨勢基準——事件在舊列出現過就不再算新問題、量值也墊高基準，
        // New/Rising 與慢速趨勢全部失真。分析某一天的基準只能是那一天之前的世界。
        history.RemoveAll(h => h.Date.Date == targetDate.Date);

        // 殘留憑證重試判定（A3）：登入失敗若為機械性重複且跨日重現，標記為疑似殘留憑證重試並調降嚴重度，
        // 必須在 TrendAnalyzer 之前執行，避免殘留憑證因頻率上升而被誤升為高風險日
        ResidualCredentialDetector.Mark(issues, history, targetDate);

        // 總量抑制（回饋十五輪 A-1）：整體錯誤量／安全稽核事件量突增過去不掛任何簽章，
        // 結構上沒有抑制掛載點——TargetType=Volume 補上這個缺口。
        bool suppressErrorVolume = SuppressionFilter.HasVolumeSuppression(activeSuppressions, VolumeKinds.Error);
        bool suppressAuditVolume = SuppressionFilter.HasVolumeSuppression(activeSuppressions, VolumeKinds.Audit);

        // 程式端確定性頻率比對：當日 vs 前一日 vs 歷史基準，頻率上升會就地升級該事件的嚴重度
        var trendAlerts = TrendAnalyzer.Apply(issues, history, targetDate, errorCount, auditCount,
            suppressErrorVolume, suppressAuditVolume, out var suppressedTrendAlerts, out var trendAlertRefs);

        // 慢速趨勢偵測（2026-07-20，見 docs/archive/HISTORY.md）：近 7 天 vs 前 7 天總量比較，
        // 每日、全主機、確定性執行，捕捉躲在 TrendAnalyzer 單日門檻下的緩慢惡化訊號——
        // 取代原本「週六全量體檢」找慢速斜線的職責，偵測延遲從最壞 7 天縮到 1 天。
        // 併入既有 trendAlerts 清單：同屬程式比對出的頻率異常，prompt/報告/console 沿用同一套呈現與風險下限判定
        var slowTrendAlerts = SlowTrendAnalyzer.Apply(issues, history, targetDate, out bool slowTrendEvaluated, out var suppressedSlowTrendAlerts);
        trendAlerts.AddRange(slowTrendAlerts);
        suppressedTrendAlerts.AddRange(suppressedSlowTrendAlerts);

        issues = issues
            .OrderByDescending(i => i.Severity)
            .ThenByDescending(i => i.Count)
            .ToList();

        // 條件式撈取 4624（成功登入）：只有當日 4625 達暴力破解門檻才額外查一次，
        // 平時不收（SuccessAudit 量極大），比對是否與失敗記錄同一組帳號/IP——
        // 這是暴力破解「得手」最直接的證據，比只看見帳號建立/提權更早、更確定
        SuccessfulLogonMatch? successfulLogonMatch = null;
        if (securityLogAvailable != false)
        {
            var bruteForceSignature = issues.FirstOrDefault(CorrelationAnalyzer.IsBruteForceAnchor);

            if (bruteForceSignature != null)
            {
                successfulLogonMatch = await DetectSuccessfulLogonAfterBruteForceAsync(targetDate, logs, ct);
            }
        }

        // 跨 log 關聯比對：多個獨立訊號的已知攻擊鏈/故障鏈組合（含跨日比對）。
        // 單一事件各自不嚴重、組合起來卻是明確故事——小模型最容易漏掉的判讀，由程式確定性比對。
        // Linux 主機改走獨立的 LinuxCorrelationAnalyzer（docs/archive/FEEDBACK-12-PLAN.md §4.5，批 4C）：
        // CorrelationAnalyzer 是以 Windows Event ID 群組比對的，Linux 事件（EventId 恆 0）餵進去
        // 會被錯誤群組、靜默誤判，兩套比對機制完全不同，不能共用同一支。
        var isLinuxHost = hostOs.Equals(WebHost.OsLinux, StringComparison.OrdinalIgnoreCase);
        var correlations = isLinuxHost
            ? LinuxCorrelationAnalyzer.Detect(issues, logs)
            : CorrelationAnalyzer.Detect(issues, history, targetDate, successfulLogonMatch);

        // 密碼噴灑偵測（A5）：少數密碼嘗試大量帳號的特徵，適用 Windows 與 Linux
        correlations.AddRange(PasswordSprayDetector.Detect(issues));

        // 關聯模式抑制（回饋十五輪 A-1）：跨 log 關聯訊號過去無抑制路徑，且
        // correlations.Count > 0 直接判中風險（見下方 ComputeRuleBasedRisk）、ElevatesDayRisk
        // 命中甚至直接判高風險——是本輪影響面最大的一種抑制，建立時要求理由必填＋強警告
        // （批次 C 的 UI 職責），這裡只管過濾：被抑制的模式整批移出 correlations，不參與風險判定、
        // 不進 prompt、不進告警清單，改記到 suppressedCorrelations 供「已抑制的告警」誠實申報。
        var correlationPatternIdSet = SuppressionFilter.ToCorrelationPatternIdSet(activeSuppressions);
        var suppressedCorrelations = correlations.Where(c => correlationPatternIdSet.Contains(c.PatternId)).ToList();
        if (suppressedCorrelations.Count > 0)
        {
            correlations = correlations.Where(c => !correlationPatternIdSet.Contains(c.PatternId)).ToList();
        }

        // 這幾個清單都是程式自己產生的短結構化字串（不是原始 log 內容），數量也有上限，記錄完整內容沒問題
        if (trendAlerts.Count > 0)
        {
            Log.Info("頻率異常 {Count} 項：{Alerts}", trendAlerts.Count, string.Join(" | ", trendAlerts));
        }
        if (correlations.Count > 0)
        {
            Log.Info("關聯訊號 {Count} 項：{Alerts}", correlations.Count, string.Join(" | ", correlations.Select(c => c.Description)));
        }

        // 程式判定的風險下限：規則或關聯鏈命中「重大」旗標 → 高；有 High 問題/頻率異常/關聯訊號 → 中
        var ruleRisk = ComputeRuleBasedRisk(issues, trendAlerts, correlations);
        bool lowRisk = ruleRisk == RiskLevels.Low;

        // 判定依據（docs/archive/HISTORY.md #11）：純顯示用途，說明「為什麼是這個風險等級」，
        // 不影響任何判定邏輯本身。AI 若把風險往上拉，AI 排程補跑時會覆寫為 "ai_raise"
        var riskBasis = DescribeRiskBasis(issues, correlations, trendAlerts, ruleRisk);

        // 只需要「日後要不要進 AI 段」的判準，見本方法 XML 文件的說明：低風險日不排 AI
        bool needsAi = useAi && !lowRisk;

        var uncoveredChecks = BuildUncoveredChecks(securityLogAvailable, channels);

        // 新主機趨勢基準空窗（回饋十三輪 A8）：TrendAnalyzer 對「歷史不足」已有既定的靜默降級
        // 行為（history.Count==0 時全部標 Unknown、不產生 New/Rising 告警；channelWarmingUp
        // 進一步用 WarmupDays=3 防切換日告警風暴）——偵測邏輯正確，但完全沒有對應的使用者申報，
        // 「沒有趨勢告警」與「趨勢層根本還沒有基準可比對」在畫面上長得一模一樣。與「沒告警 ≠
        // 沒問題」同一個誠實申報原則：NetIQ 新主機預設每次只回補 1 天（NetiqOptions.BackfillDays），
        // 要 14 個日曆天才能長出完整基準，這段期間值得讓使用者知道，而不是留給他自己發現。
        //
        // 門檻是 historyDays - 1 不是 historyDays：ReadRecent(targetDate, historyDays) 的窗口
        // 含 targetDate 本身（[targetDate-(historyDays-1), targetDate]），但當下這一天的紀錄
        // 還沒寫入（正在分析中）——history 最多只可能有 historyDays-1 筆，用 historyDays 當門檻
        // 這條件永遠成立，每天都會誤報「基準未建立」。
        var fullHistoryDays = historyDays - 1;
        if (history.Count < fullHistoryDays)
        {
            uncoveredChecks.Add($"趨勢基準建立中（歷史 {history.Count}/{fullHistoryDays} 天）：" +
                                 "期間趨勢層（首次出現／頻率上升等判定）對本機尚未有完整比對基準，可能低估或漏判");
        }

        if (isLinuxHost)
        {
            // 「涵蓋範圍」而非「完全不適用」（docs/archive/FEEDBACK-12-PLAN.md §4.5，批 4C 落地後更新）：
            // 關聯層現在涵蓋【SSH 破解得手】一項，但 Windows 面其餘的組合模式（帳號異動/新服務/
            // 儲存連鎖/Defender 組合等）在 Linux 上仍未涵蓋——與「沒告警 ≠ 沒問題」同一個誠實
            // 申報原則，不能讓人以為關聯層對 Linux 主機做了跟 Windows 對等的完整檢查。
            uncoveredChecks.Add("關聯層（攻擊鏈/故障鏈比對）僅涵蓋 SSH 破解得手一項——" +
                                "其餘 Windows 面的組合模式（帳號異動/新服務/儲存連鎖等）不適用於 Linux 主機");

            // 檢索面比 Windows 窄一階（回饋十三輪 A9）：SentinelQueryBuilder 對 Linux 主機只拉
            // 「規則 program 前綴 ∪ sev:[2 TO 5]」——不是整頻道拉取。命中已知規則的事件、與達到
            // sev 門檻的事件會進來，但**規則外、severity 又不到門檻的未知新問題**永遠不會被
            // Sentinel 回傳，本日趨勢層自然也看不見它、不會產生 New/Rising 告警。這不是本日的
            // 資料缺口（回補不了），是這個檢索範圍的常態限制，每個 Linux 主機的每一天皆適用——
            // Windows 主機是整頻道拉取（System/Application），沒有這層篩選，不受此限。
            uncoveredChecks.Add("Linux 檢索範圍限「已知規則命中」與「sev 2-5」——" +
                                "範圍外的未知新問題不會被取回，趨勢層對這類事件不可見（Windows 主機無此限制）");
        }

        // 慢速趨勢層若因前期歷史不足而完全沒有比對，要明講——「沒告警」不等於「沒問題」。
        // 歷史本來就不足（部署未滿兩週）屬預期，記 Info；歷史夠長卻仍無法比對，代表前期窗口內
        // 有 DataIncomplete 的日子把可靠天數吃掉了，那是需要留意的靜默失效，記 WARN 並列入申報。
        if (!slowTrendEvaluated)
        {
            if (history.Count >= 2 * SlowTrendAnalyzer.WindowDays)
            {
                Log.Warn("{Date:yyyy-MM-dd} 慢速趨勢比對未執行：前期窗口可靠歷史不足 {Window} 天" +
                         "（歷史共 {HistoryDays} 天，可能含 DataIncomplete 的日子）", targetDate, SlowTrendAnalyzer.WindowDays, history.Count);
                uncoveredChecks.Add($"慢速趨勢比對未執行（前期窗口可靠歷史不足 {SlowTrendAnalyzer.WindowDays} 天，緩慢惡化訊號本日未檢查）");
            }
            else
            {
                Log.Info("{Date:yyyy-MM-dd} 慢速趨勢比對未執行：歷史累積未滿兩期（共 {HistoryDays} 天），屬預期",
                    targetDate, history.Count);
            }
        }

        var record = new DailyAnalysisRecord
        {
            Date = targetDate.Date,
            LogSource = AnalysisLogSource.Local,
            HostId = _hostId,
            Host = _host,
            ErrorCount = errorCount,
            WarningCount = warningCount,
            AuditEventCount = auditCount,
            TopIssues = issues,
            TrendAlerts = trendAlerts,
            CorrelationAlerts = correlations.Select(c => c.Description).ToList(),
            TrendAlertRefs = trendAlertRefs,
            CorrelationAlertRefs = correlations.Select(c => new CorrelationAlertRef { Text = c.Description, PatternId = c.PatternId }).ToList(),
            SuppressedTrendAlerts = suppressedTrendAlerts,
            SuppressedCorrelationAlerts = suppressedCorrelations.Select(c => c.Description).ToList(),
            RiskLevel = ruleRisk,
            // This survives later report-render/attach failure and is independent of AiPending.
            RiskReportPending = RiskLevels.IsActionable(ruleRisk),
            RiskBasis = riskBasis,
            AiAnalyzed = false,
            DataIncomplete = dataIncomplete,
            SecurityLogAvailable = securityLogAvailable,
            UncoveredChecks = uncoveredChecks,
            ChannelsRead = channels?.Read
        };

        if (needsAi)
        {
            record.Headline = NoAiSummary.QueuedText;
            record.Summary = NoAiSummary.QueuedText;
            record.AiPending = true;
            return (record, true);
        }

        // 不需要 AI：lowRisk 且尾巴事件不夠多（既有 skipAiForLowRisk 語意），或 useAi 全域關閉——
        // 兩者都在這裡直接定案，不進 AI 段
        bool skipAiForLowRisk = useAi && lowRisk;
        // 沒有 AI 摘要時全站同一個出口（NoAiSummary）：標題是當日最重的問題名稱與白話說明，摘要留空不重複
        record.Headline = skipAiForLowRisk ? LowRiskDayHeadline(record) : NoAiSummary.HeadlineFor(issues, record.HasCoverageGap);
        record.Summary = string.Empty;

        // record 此時已是完整定案內容（Headline/Summary/RiskLevel/TrendAlerts/CorrelationAlerts/
        // UncoveredChecks/DataIncomplete 皆已設好），直接傳給報告產生器，PrepareAsync 會就地
        // 把 DeepDives 寫進同一個物件，不需要另外合併
        if (!deferNonAiReport)
            record.PendingRiskReportDraft = await GenerateReportIfActionableAsync(record, logs, reportSuppressions, ct);

        return (record, false);
    }

    /// <summary>Generate the non-AI report only after the authoritative PRTG attachment has updated the saved host-day.</summary>
    internal async Task<bool> FinalizeNonAiReportAfterPrtgAttachmentAsync(
        DailyAnalysisRecord record, List<EventLogEntryData> logs, CancellationToken ct = default)
    {
        if (record.AiAnalyzed) return false;

        return await FinalizeGuardedReportAsync(record, logs, ct, reportContextNote: null,
            allowAiDeepDive: false);
    }

    /// <summary>Retries a durably marked report from the saved host-day and bounded event cache; never calls AI.</summary>
    internal Task<bool> FinalizePendingRiskReportAsync(DailyAnalysisRecord record, CancellationToken ct = default)
    {
        if (!record.RiskReportPending) return Task.FromResult(true);
        var expectedParent = HostDayWorkflowFingerprint.ForRecord(record);
        var expectedPrtg = HostDayWorkflowFingerprint.PrtgInputFingerprint(record);
        if (!RiskLevels.IsActionable(record.RiskLevel))
            return Task.FromResult(_historyService.TryClearPendingDailyRiskReport(record.Date, record.RecordId,
                expectedParent, expectedPrtg));

        var cached = _riskyEventStore?.QueryDay(record.HostId, record.Date) ?? [];
        var logs = cached.Select(ToEventLogEntryData).ToList();
        var cacheContext = cached.Count == 0
            ? "風險事件快取為空；本報告不含原始事件摘錄。未重新查詢來源。"
            : $"原始事件摘錄取自每主機日有界風險事件快取（最多 {RiskyEventSelector.MaxPerHostDay} 筆），不代表完整日誌。未重新查詢來源。";
        return FinalizeGuardedReportAsync(record, logs, ct, cacheContext, allowAiDeepDive: false);
    }

    private async Task<bool> FinalizeGuardedReportAsync(DailyAnalysisRecord record,
        List<EventLogEntryData> logs, CancellationToken ct, string? reportContextNote, bool allowAiDeepDive)
    {

        var allSuppressions = LoadSuppressions();
        var activeSuppressions = SuppressionFilter.ActiveForHost(allSuppressions, _host, _hostGroupIds, DateTime.Now);
        var reportSuppressions = activeSuppressions
            .Concat(SuppressionFilter.MutesOn(SuppressionFilter.MutesOf(allSuppressions), record.Date))
            .ToList();
        var expectedParentRecordId = record.RecordId;
        var expectedDecisionFingerprint = HostDayWorkflowFingerprint.ForRecord(record);
        var expectedReportInputFingerprint = HostDayWorkflowFingerprint.ForReportInput(record);
        var expectedPrtgFingerprint = HostDayWorkflowFingerprint.PrtgInputFingerprint(record);
        var reportDraft = await GenerateReportIfActionableAsync(record, logs, reportSuppressions, ct,
            reportContextNote, allowAiDeepDive);
        if (reportDraft == null) return false;

        // A concurrent PRTG refresh must not leave the persisted record claiming this report describes a different evidence set.
        string? reportFile = null;
        try
        {
            if (expectedParentRecordId > 0 &&
                StringComparer.Ordinal.Equals(expectedDecisionFingerprint, HostDayWorkflowFingerprint.ForRecord(record)) &&
                StringComparer.Ordinal.Equals(expectedReportInputFingerprint, reportDraft.DecisionInputFingerprint) &&
                StringComparer.Ordinal.Equals(expectedReportInputFingerprint,
                    HostDayWorkflowFingerprint.ForReportInput(record)) &&
                StringComparer.Ordinal.Equals(expectedPrtgFingerprint,
                    HostDayWorkflowFingerprint.PrtgInputFingerprint(record)))
                reportFile = _historyService.AttachDailyRiskReport(record.Date, reportDraft, expectedParentRecordId,
                    expectedDecisionFingerprint, expectedPrtgFingerprint);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warn(ex, "{Date:yyyy-MM-dd} PRTG 報告附掛失敗", record.Date);
        }
        if (reportFile == null)
        {
            Log.Warn("{Date:yyyy-MM-dd} 報告參照未能安全附掛到目前主機日；保留未驗證狀態", record.Date);
            record.ReportFile = null;
            record.PrtgReportEvidenceFingerprint = null;
            record.PendingRiskReportDraft = null;
            return false;
        }

        record.ReportFile = reportFile;
        record.PrtgReportEvidenceFingerprint = expectedPrtgFingerprint;
        record.RiskReportPending = false;
        record.PendingRiskReportDraft = null;
        return true;
    }

    /// <summary>
    /// AiPending 孤兒補跑（docs/archive/FEEDBACK-12-PLAN.md §3.10）：執行被取消時留下「統計已完成、
    /// AI 沒跑完」的紀錄，下次執行改由 <paramref name="pendingRecord"/> 本身重建主分析所需輸入——
    /// TopIssues／TrendAlerts／CorrelationAlerts／各項計數全部持久化在 ContentJson，足以重建
    /// prompt；歷史一樣在這裡才重讀。
    ///
    /// **深析報告一併補**（回饋十三輪 C，體檢批 0 #6，取代舊決策「刻意不補」）：原始 log 雖然
    /// 不隨紀錄落地，但規則命中或趨勢異常的簽章已經寫進 <c>lf_risky_events</c> 風險暫存
    /// （<see cref="HostDayPostProcessor.ReplaceRiskyEvents"/>，每簽章至多 50／每主機日至多 500 筆），
    /// 只要還在保留期內就能重建出報告需要的原始 log 佐證，不必留一份永久缺報告的紀錄。
    /// 暫存已逾期（回補超過保留期，見 <see cref="Analysis.RiskyEventSelector.WithinRetention"/>）
    /// 或本來就沒有合格事件寫入時，誠實維持 <c>ReportFile=null</c> 並在 <see cref="DailyAnalysisRecord.ReportNotes"/> 追加說明——
    /// 不偽造一份沒有佐證的報告。
    /// <see cref="DailyAnalysisRecord.CorrelationAlerts"/> 持久化時只留描述文字（結構化的
    /// <see cref="CorrelationFinding.Severity"/>／<see cref="CorrelationFinding.ElevatesDayRisk"/>
    /// 沒有隨紀錄存下來），這裡用中性嚴重度重建只為了滿足 prompt 組裝的型別需求——
    /// 風險再判定只看 AI 自己回報的 risk_level 與 <paramref name="pendingRecord"/> 既有的
    /// <see cref="DailyAnalysisRecord.RiskLevel"/>，不看這裡重建的嚴重度，所以這個簡化
    /// 不影響風險判定正確性。
    /// </summary>
    public async Task<AiOutcome> RetryAiAsync(DailyAnalysisRecord pendingRecord, int historyDays, CancellationToken ct = default)
    {
        var inputPrtgFingerprint = HostDayWorkflowFingerprint.PrtgInputFingerprint(pendingRecord);

        // 低風險日（四層皆無訊號，且 AI 沒有把它拉高過）不呼叫 AI：沒有訊號就沒有故事可講，
        // 2000 台規模下這是 AI 時間預算能否成立的關鍵。舊資料中被標待補的低風險日，補跑到這裡也一併清掉待補。
        if (pendingRecord.RiskLevel == RiskLevels.Low && pendingRecord.RiskBasis != "ai_raise")
        {
            return new AiOutcome(LowRiskDayHeadline(pendingRecord), string.Empty, string.Empty, string.Empty,
                pendingRecord.RiskLevel, pendingRecord.RiskBasis, false,
                pendingRecord.ScreenedTailCount, pendingRecord.ScreeningNotes,
                null, new List<CategoryDeepDive>(),
                InputPrtgFingerprint: inputPrtgFingerprint, Skipped: true);
        }
        var history = _historyService.ReadRecent(pendingRecord.Date, historyDays)
            .Where(r => r.LogSource != AnalysisLogSource.Prtg).ToList();
        // PatternId 重建不出來：持久化時只留描述文字（同 Severity/ElevatesDayRisk 的既有簡化，
        // 見本方法 XML 文件），空字串不影響 prompt 組裝，也不會被誤判成任何已知模式（不落在
        // CorrelationPatternIds.All 內，Web 層驗證與抑制比對都用得到這個目錄，這裡只是重建輸入不比對）
        var correlations = pendingRecord.CorrelationAlerts
            .Select(desc => new CorrelationFinding { Description = desc, Severity = IssueSeverity.High, ElevatesDayRisk = false, PatternId = "" })
            .ToList();

        var main = await RunMainAnalysisAsync(
            pendingRecord.Date, pendingRecord.TopIssues, pendingRecord.ErrorCount, pendingRecord.WarningCount,
            pendingRecord.AuditEventCount, history, pendingRecord.TrendAlerts, correlations,
            pendingRecord.DataIncomplete, pendingRecord.UncoveredChecks, pendingRecord.RiskLevel,
            _hostId != 0 ? _hostId : pendingRecord.HostId, ct);
        var (headline, summary, trendAssessment, action, riskLevel, aiAnalyzed, brief) =
            (main.Headline, main.Summary, main.TrendAssessment, main.Action, main.RiskLevel, main.AiAnalyzed, main.Brief);
        var riskBasis = main.RiskBasisOverride ?? pendingRecord.RiskBasis;

        PreparedRiskReport? reportDraft = null;
        List<CategoryDeepDive> deepDives = new();
        List<string>? reportNotes = null;

        if (_riskyEventStore != null)
        {
            var riskyEvents = _riskyEventStore.QueryDay(pendingRecord.HostId, pendingRecord.Date);
            if (riskyEvents.Count > 0)
            {
                var logs = riskyEvents.Select(ToEventLogEntryData).ToList();
                // 已抑制段反查原因：生效中抑制＋紀錄日命中的靜音項目（同統計段的口徑）
                var allSuppressions = LoadSuppressions();
                var activeSuppressions = SuppressionFilter.ActiveForHost(allSuppressions, _host, _hostGroupIds, DateTime.Now)
                    .Concat(SuppressionFilter.MutesOn(SuppressionFilter.MutesOf(allSuppressions), pendingRecord.Date))
                    .ToList();

                // 形狀要與持久化紀錄一致的 scratch：GenerateReportIfActionableAsync 只看
                // record 上這些欄位，少一個報告內容就缺一塊
                var scratch = CloneForReport(pendingRecord);
                scratch.RiskLevel = riskLevel;
                scratch.RiskBasis = riskBasis;
                scratch.Headline = headline;
                scratch.Brief = brief;
                scratch.Summary = summary;
                scratch.TrendAssessment = trendAssessment;
                scratch.Action = action;
                scratch.AiAnalyzed = aiAnalyzed;
                scratch.AiPending = false;
                var cacheProvenanceNote = "本報告原始 log 來自有界風險事件暫存（每簽章至多 50 筆），不是完整原始主機日資料。";
                if (!scratch.UncoveredChecksWithReportNotes().Contains(cacheProvenanceNote, StringComparer.Ordinal))
                    (scratch.ReportNotes ??= new List<string>()).Add(cacheProvenanceNote);

                reportDraft = await GenerateReportIfActionableAsync(scratch, logs, activeSuppressions, ct,
                    reportContextNote: cacheProvenanceNote);
                deepDives = scratch.DeepDives;
                if (reportDraft != null)
                {
                    reportNotes = new List<string> { cacheProvenanceNote };
                }
            }
            else if (RiskLevels.IsActionable(riskLevel))
            {
                // 只有「這天原本該有報告」時才值得申報從缺——低風險日本來就不產報告，講了反而多餘
                reportNotes = new List<string>
                {
                    "本日風險事件暫存沒有合格事件，報告的原始 log 佐證從缺"
                };
            }
        }

        return new AiOutcome(headline, summary, trendAssessment, action, riskLevel, riskBasis, aiAnalyzed,
            pendingRecord.ScreenedTailCount, pendingRecord.ScreeningNotes,
            null, deepDives, reportNotes, inputPrtgFingerprint,
            ReportPrtgEvidenceFingerprint: reportDraft?.PrtgEvidenceFingerprint,
            ReportDraft: reportDraft,
            AiDegraded: main.Degraded,
            Brief: brief);
    }

    // 句末：全形。！？；，或後面接空白／結尾的半形 .!?（半形句點夾在數字之間是版本號或小數，不是句尾）
    private static readonly System.Text.RegularExpressions.Regex BriefSentenceEnd = new(
        @"[。！？；]|[.!?](?=\s|$)", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    // Event ID 的寫法容許空白、底線、連字號（Event-ID、Event_ID、EventId）；IPv6 與主機名稱不擋，prompt 只禁 IP 與 Event ID
    private static readonly System.Text.RegularExpressions.Regex BriefForbiddenPattern = new(
        @"(?<!\d)\d{1,3}(\.\d{1,3}){3}(?!\d)|Event[\s_\-]*ID|事件[\s_\-]*ID|事件編號",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// 「重點速報」後處理（只在 AI 成功路徑套用）：trim；超過 <see cref="MaxBriefChars"/> 時在前 150 字內最後一個
    /// 句末標點（。！？；與半形 . ! ?）截斷，找不到就丟棄；截斷後含 IPv4／Event ID／事件編號字樣一律丟棄。
    /// 丟棄＝回空字串並以 <paramref name="droppedReason"/> 說明原因（呼叫端記 Debug）；不影響 AI 判讀本身。
    /// </summary>
    internal static string NormalizeBrief(string? raw, out string? droppedReason)
    {
        droppedReason = null;
        // 換行一律壓成單一空白（brief 是一段可照念的話，不留段落結構）
        var text = System.Text.RegularExpressions.Regex.Replace((raw ?? string.Empty).Trim(), @"\s*[\r\n]+\s*", " ");
        if (text.Length == 0) return string.Empty;

        if (text.Length > MaxBriefChars)
        {
            // 句末要在完整字串上判定：對截出的前 150 字判定時，正則的 $ 會在第 150 字成立，
            // 「…v1.」後面接著數字也會被當句尾而截成半截版本號
            var cut = -1;
            foreach (System.Text.RegularExpressions.Match m in BriefSentenceEnd.Matches(text))
            {
                if (m.Index >= MaxBriefChars) break;
                cut = m.Index;
            }
            if (cut < 0)
            {
                droppedReason = $"超過 {MaxBriefChars} 字且前 {MaxBriefChars} 字內沒有句末標點";
                return string.Empty;
            }
            text = text[..(cut + 1)];
        }

        if (BriefForbiddenPattern.IsMatch(text))
        {
            droppedReason = "含 IP 位址或 Event ID／事件編號字樣";
            return string.Empty;
        }
        // 只剩標點或符號（例如「。。。」）不是一句話，不顯示
        if (!text.Any(char.IsLetterOrDigit))
        {
            droppedReason = "沒有任何文字，只有標點或符號";
            return string.Empty;
        }
        return text;
    }

    /// <summary>
    /// <see cref="RunMainAnalysisAsync"/> 的結果。<c>RiskBasisOverride</c>：null＝AI 沒有把風險往上拉，
    /// 呼叫端應維持原本的 RiskBasis；非 null（恆為 "ai_raise"）＝呼叫端應覆寫 RiskBasis。
    /// <c>Degraded</c>：AI 重試耗盡仍是格式異常（標題為規則層結論，後綴與次數由寫入端補）。
    /// </summary>
    private sealed record MainAnalysisResult(
        string Headline, string Summary, string TrendAssessment, string Action, string RiskLevel,
        string? RiskBasisOverride, bool AiAnalyzed, bool Degraded = false, string Brief = "");

    /// <summary>
    /// 風險事件暫存 → 原始 log（回饋十三輪 C）：欄位形狀足以餵報告產生器
    /// （<see cref="RiskReportService.SelectRawLogs"/> 只比對 LogName/Source/EventId/EntryType，
    /// <see cref="RiskReportService.FormatRawLog"/> 只讀 Message/TimeGenerated）——唯一缺的
    /// InstanceId 兩者皆不使用，留預設值 0 無妨。
    /// </summary>
    private static DailyAnalysisRecord CloneForReport(DailyAnalysisRecord record)
    {
        // Preserve every input included in the report fingerprint. Hand-built scratch rows drifted
        // from the persisted parent as that contract grew (channels and suppression outcomes were omitted).
        var clone = System.Text.Json.JsonSerializer.Deserialize<DailyAnalysisRecord>(
            System.Text.Json.JsonSerializer.Serialize(record))
            ?? throw new InvalidDataException("Could not clone the report input record.");
        clone.RecordId = record.RecordId;
        clone.PendingRiskReportDraft = null;
        return clone;
    }

    private static EventLogEntryData ToEventLogEntryData(RiskyEvent e) => new()
    {
        TimeGenerated = e.EventTime,
        EntryType = e.EntryType,
        LogName = e.LogName,
        Source = e.Source,
        Message = e.Message,
        EventId = e.EventId
    };

    /// <summary>
    /// 主分析 AI 呼叫本體，由 <see cref="RetryAiAsync"/> 呼叫（輸入從既有紀錄重建）：
    /// AI 呼叫、JSON 契約驗證、三種降級分支都在這裡。
    /// </summary>
    /// <param name="ruleRisk">程式規則層判定的風險下限，AI 只能把它往上拉（見
    /// <see cref="RiskLevels.MoreSevere"/>），不能往下壓</param>
    private async Task<MainAnalysisResult> RunMainAnalysisAsync(
        DateTime date, List<LogIssueSignature> issues, int errorCount, int warningCount, int auditCount,
        List<DailyAnalysisRecord> history, List<string> trendAlerts, List<CorrelationFinding> correlations,
        bool dataIncomplete, List<string> uncoveredChecks,
        string ruleRisk, long hostId, CancellationToken ct)
    {
        var prompt = AnalysisPromptBuilder.BuildPrompt(date, issues, errorCount, warningCount, auditCount, history,
            trendAlerts, correlations, dataIncomplete, uncoveredChecks, _serverDescription, _hostOs);

        // response_format=json_object 只保證「合法 JSON」，不保證是我們要的物件形狀
        // （模型可能回傳陣列、或欄位塞入異常冗長的重複文字）；驗證失敗會自動重新請求
        var result = await _aiService.ChatJsonAsync<AiAnalysisResult>(prompt, AnalysisPromptBuilder.SystemPromptFor(_hostOs),
            validate: r => r.RiskLevel.Length > 0 && r.Headline.Length > 0 && r.Story.Length > 0
                           && r.Headline.Length <= MaxHeadlineChars && r.Story.Length <= MaxSummaryChars
                           && r.TrendStory.Length <= MaxSummaryChars && r.Action.Length <= MaxSummaryChars,
            // label 帶主機識別（第 63 輪 F-3）：失敗診斷才對得回「哪一台、哪一天」
            label: $"daily-{date:yyyyMMdd}-h{hostId}", ct: ct);

        if (result.Success)
        {
            // AI 判斷與程式判斷取較嚴重者：即使模型輕忽了，規則與趨勢比對的結論也會強制拉高風險等級
            var normalized = RiskLevels.Normalize(result.Value!.RiskLevel);
            if (normalized == "未知")
            {
                // 不改判定（MoreSevere 仍以規則風險為準），但出一行聲：AI 給了無法歸一化的等級字串
                Log.Warn("{Date:yyyy-MM-dd} AI 回覆的風險等級無法歸一化（原字串：{Raw}），風險維持規則層判定", date, result.Value.RiskLevel);
            }
            var riskLevel = RiskLevels.MoreSevere(normalized, ruleRisk);
            var brief = NormalizeBrief(result.Value.Brief, out var droppedReason);
            if (droppedReason != null)
                Log.Debug("{Date:yyyy-MM-dd} 主機日 {Label} 的 brief 已丟棄：{Reason}", date, $"daily-{date:yyyyMMdd}-h{hostId}", droppedReason);
            return new MainAnalysisResult(result.Value.Headline, result.Value.Story, result.Value.TrendStory, result.Value.Action,
                riskLevel, riskLevel != ruleRisk ? "ai_raise" : null, true, Brief: brief);
        }

        if (result.RawContent.Length > 0)
        {
            // 網路正常但重試 JsonRetryCount 次後仍不合格：保留原文（截斷避免報告膨脹），不當機、不遺失資訊；
            // 仍算完成 AI 分析（AiAnalyzed=true），只是白話翻譯品質降級；標題改用規則層結論，
            // 次數後綴與「是否仍待補」由寫入端在交易內決定（Degraded=true）
            // 原文是格式不合格的自由文字，不從中推風險（單字比對會把「其中」「中斷」誤判成等級）；風險維持規則層判定
            var riskLevel = ruleRisk;
            Log.Warn("{Date:yyyy-MM-dd} 主分析降級為原文保留（{Attempts} 次嘗試仍未通過 JSON 檢查）：{Error}",
                date, result.Attempts, result.Error);
            return new MainAnalysisResult(AiDegradation.BuildRuleLayerHeadline(issues),
                BuildAiFormatAnomalySummary(result.Attempts, result.RawContent),
                string.Empty, string.Empty, riskLevel, null, true, Degraded: true);
        }

        // 重試耗盡仍完全失敗（如 llama.cpp 未啟動、網路不通）時降級為統計模式紀錄。
        // 偵測（規則/趨勢/關聯）與規則命中問題的處置建議（靜態知識庫）完全不受影響，
        // 只是少了白話摘要——降級語意刻意用正面表述，AI 已不是偵測的必要環節
        // headline 用規則層結論（與格式異常降級共用），並帶「AI 待補」後綴（回饋二十輪 N）：這種主機日維持
        // AiPending 讓「只補跑失敗或未執行」撿得到，但前端對 AiPending 一律顯示「AI 分析中」——
        // 沒有這個標記，失敗的主機日會永久顯示成「分析中」，使用者看不出它其實已經失敗
        Log.Error("{Date:yyyy-MM-dd} 主分析完全失敗，降級為統計模式：{Error}", date, result.Error);
        return new MainAnalysisResult(AiDegradation.BuildServiceFailedHeadline(issues),
            $"偵測與處置建議仍完整，僅白話摘要因 AI 服務未回應而從缺（{result.Error}）。可用排程頁「只補跑失敗或未執行」補回。",
            string.Empty, string.Empty, ruleRisk, null, false);
    }

    /// <summary>
    /// 風險「中」以上輸出報告檔（含第二階段 AI 深入分析與原始 log）。統計段（不需要 AI）與
    /// AI 補跑（<see cref="RetryAiAsync"/>）都會呼叫——判準只看 <paramref name="record"/> 最終的
    /// <see cref="DailyAnalysisRecord.RiskLevel"/>，不管風險是規則判定還是 AI 拉高的，這與拆分前
    /// 「report 生成不看 useAi、只看最終風險等級」的既有行為一致（統計模式下規則本身判定
    /// 中/高風險一樣會出報告，只是報告內容不含 AI 深析）。
    ///
    /// <paramref name="record"/> 必須已填好 <see cref="RiskReportService.PrepareAsync"/> 會讀取的
    /// 全部欄位（Headline/Summary/TrendAssessment/Action/TopIssues/TrendAlerts/CorrelationAlerts/
    /// UncoveredChecks/DataIncomplete/ScreeningNotes/AiAnalyzed）——呼叫端若沒有現成的完整紀錄
    /// （例如補跑時組出的暫用物件），要組一個形狀完全對齊的物件，
    /// 少任何一個欄位，報告內容就會缺一塊。<see cref="DailyAnalysisRecord.DeepDives"/> 由
    /// <see cref="RiskReportService.PrepareAsync"/> 就地寫入同一個 <paramref name="record"/>。
    /// </summary>
    private async Task<PreparedRiskReport?> GenerateReportIfActionableAsync(
        DailyAnalysisRecord record, List<EventLogEntryData> logs, List<RuleSuppression> activeSuppressions,
        CancellationToken ct, string? reportContextNote = null, bool allowAiDeepDive = true)
    {
        if (_reportService == null || !RiskLevels.IsActionable(record.RiskLevel))
        {
            return null;
        }

        try
        {
            // 主機一定要帶：多台主機同一天、同風險等級、同類別組合的報告只差在這個鍵
            return await _reportService.PrepareAsync(record, logs, _serverDescription, activeSuppressions,
                host: new HostKey { HostId = _hostId, HostName = _host }, ct: ct,
                reportContextNote: reportContextNote, allowAiDeepDive: allowAiDeepDive);
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            Log.Error(ex, "風險報告輸出失敗：{Date:yyyy-MM-dd}", record.Date);
            return null;
        }
    }

    /// <summary>
    /// 4625 達暴力破解門檻時，條件式撈取當日 4624（成功登入），比對是否與失敗記錄同一組帳號/IP。
    /// 平時不收 4624（SuccessAudit 量極大），只在已有暴力破解訊號時才多查一次，兼顧偵測面與效能。
    /// 此外加上時序條件：成功登入必須晚於或等於該帳號/IP 當日首次失敗時間，避免正常登入後續遭排程失敗污染而誤判。
    /// </summary>
    private async Task<SuccessfulLogonMatch?> DetectSuccessfulLogonAfterBruteForceAsync(DateTime targetDate, List<EventLogEntryData> logs,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var failedEntries = logs
            .Where(l => l.LogName.Equals("Security", StringComparison.OrdinalIgnoreCase) && l.EventId == 4625);
        var (failedAccounts, failedIps, earliestFailureByAccount, earliestFailureByIp) =
            ExtractAccountsAndIpsWithTimes(failedEntries, pickEarliest: true);

        if (failedAccounts.Count == 0 && failedIps.Count == 0)
        {
            return null;
        }

        // Remote source events belong to the analyzed host; reading this process host's
        // Security log here would create cross-host success evidence. Keep the historical
        // conditional local supplement only for local analysis. Remote-provided 4624 records
        // remain valid evidence when the source supplied them.
        IEnumerable<EventLogEntryData> logonSuccessEntries = logs.Where(l =>
            l.LogName.Equals("Security", StringComparison.OrdinalIgnoreCase) && l.EventId == 4624);
        if (_logSource == AnalysisLogSource.Local)
        {
            // 串流過濾：最終結果只看「成功集合 ∩ 失敗集合」與交集項目的最晚成功時間，
            // 帳號與 IP 都不在失敗集合的成功登入不影響結論，掃描時就丟掉，不讓整天 4624 常駐記憶體。
            // 抽取走與後續解析相同的 LogAggregator.ExtractAccountsAndIps。
            bool KeepRelevantLogon(EventLogEntryData e)
            {
                if (e.EventId != 4624 || string.IsNullOrEmpty(e.Message))
                {
                    return false;
                }

                var (accounts, ips) = LogAggregator.ExtractAccountsAndIps(new[] { e.Message });
                return accounts.Any(failedAccounts.Contains) || ips.Any(failedIps.Contains);
            }

            var scan = await Task.Run(() => _localSecuritySupplementScanner?.Invoke(targetDate.Date, KeepRelevantLogon) ??
                _eventLogService.ScanRange(targetDate.Date, targetDate.Date.AddDays(1), "Security",
                    securityExtraEventIds: new[] { 4624 }, keep: KeepRelevantLogon, ct: ct), ct);
            ct.ThrowIfCancellationRequested();
            logonSuccessEntries = logonSuccessEntries.Concat(scan.Entries.Where(l => l.EventId == 4624));
        }

        // RDP 成功登入（LSM 21/25、RCM 1149）已在主掃描收進 logs（Operational 頻道 watchlist），
        // 一併納入成功登入面：暴力破解未必走 4624，也可能直接以 RDP 工作階段得手
        var rdpSuccessEntries = logs.Where(IsRdpSuccessLogon).ToList();

        var allSuccessEntries = logonSuccessEntries.Concat(rdpSuccessEntries);
        var (successAccounts, successIps, latestSuccessByAccount, latestSuccessByIp) =
            ExtractAccountsAndIpsWithTimes(allSuccessEntries, pickEarliest: false);

        if (successAccounts.Count == 0 && successIps.Count == 0)
        {
            return null;
        }

        var rawMatchedAccounts = successAccounts.Intersect(failedAccounts, StringComparer.OrdinalIgnoreCase).ToList();
        var rawMatchedIps = successIps.Intersect(failedIps, StringComparer.OrdinalIgnoreCase).ToList();

        var matchedAccounts = FilterByTiming(rawMatchedAccounts, earliestFailureByAccount, latestSuccessByAccount);
        var matchedIps = FilterByTiming(rawMatchedIps, earliestFailureByIp, latestSuccessByIp);

        if (matchedAccounts.Count == 0 && matchedIps.Count == 0)
        {
            return null;
        }

        // 判斷「得手途徑是否含 RDP」：僅當交集帳號/IP 確實出現在 RDP 成功面時才標註，避免 4624 得手也誤稱 RDP
        var (rdpAccounts, rdpIps) = LogAggregator.ExtractAccountsAndIps(rdpSuccessEntries.Select(l => l.Message));
        var rdpAccountSet = new HashSet<string>(rdpAccounts, StringComparer.OrdinalIgnoreCase);
        var rdpIpSet = new HashSet<string>(rdpIps, StringComparer.OrdinalIgnoreCase);
        bool includesRdp = matchedAccounts.Any(rdpAccountSet.Contains) || matchedIps.Any(rdpIpSet.Contains);

        Log.Warn("{Date:yyyy-MM-dd} 偵測到破解得手跡象：大量登入失敗後同一組帳號/IP 出現成功登入（帳號={Accounts}，IP={Ips}，含RDP={Rdp}）",
            targetDate, string.Join(",", matchedAccounts), string.Join(",", matchedIps), includesRdp);

        Log.Debug("{Date:yyyy-MM-dd} 破解得手時序過濾結果：過濾帳號={FilteredAccounts} 個，過濾 IP={FilteredIps} 個",
            targetDate, rawMatchedAccounts.Count - matchedAccounts.Count, rawMatchedIps.Count - matchedIps.Count);

        return new SuccessfulLogonMatch { MatchedAccounts = matchedAccounts, MatchedIps = matchedIps, IncludesRdp = includesRdp };
    }

    /// <summary>
    /// 依時序條件過濾帳號或 IP 候選清單：成功時間須晚於或等於該項目的最早失敗時間（latestSuccess >= earliestFailure）。
    /// 若任一邊缺少時間資料（例如 TimeGenerated 未設定），則保守保留該項目，避免因資料不全而漏報。
    /// </summary>
    internal static List<string> FilterByTiming(
        IEnumerable<string> candidates,
        IReadOnlyDictionary<string, DateTime> earliestFailureTimes,
        IReadOnlyDictionary<string, DateTime> latestSuccessTimes)
    {
        var matched = new List<string>();
        foreach (var item in candidates)
        {
            if (earliestFailureTimes.TryGetValue(item, out var failureTime) &&
                latestSuccessTimes.TryGetValue(item, out var successTime))
            {
                if (successTime >= failureTime)
                {
                    matched.Add(item);
                }
            }
            else
            {
                // 任一邊缺少時間資料時退回保守行為，予以保留
                matched.Add(item);
            }
        }

        return matched;
    }

    /// <summary>
    /// 逐筆事件抽取帳號與 IP，並維護各帳號/IP 的時間戳記（pickEarliest=true 取最早失敗時間，false 取最晚成功時間）。
    /// 若事件未帶時間（TimeGenerated 為 default），帳號/IP 仍會納入集合，但跳過時間更新，後續比較時退回保守保留。
    /// </summary>
    private static (HashSet<string> Accounts, HashSet<string> Ips, Dictionary<string, DateTime> TimeByAccount, Dictionary<string, DateTime> TimeByIp)
        ExtractAccountsAndIpsWithTimes(IEnumerable<EventLogEntryData> entries, bool pickEarliest)
    {
        var accounts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ips = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var timeByAccount = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        var timeByIp = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in entries)
        {
            if (string.IsNullOrEmpty(entry.Message))
            {
                continue;
            }

            var (extractedAccounts, extractedIps) = LogAggregator.ExtractAccountsAndIps(new[] { entry.Message });

            foreach (var account in extractedAccounts)
            {
                accounts.Add(account);
            }

            foreach (var ip in extractedIps)
            {
                ips.Add(ip);
            }

            if (entry.TimeGenerated == default)
            {
                continue;
            }

            foreach (var account in extractedAccounts)
            {
                if (!timeByAccount.TryGetValue(account, out var existingTime))
                {
                    timeByAccount[account] = entry.TimeGenerated;
                }
                else if (pickEarliest ? entry.TimeGenerated < existingTime : entry.TimeGenerated > existingTime)
                {
                    timeByAccount[account] = entry.TimeGenerated;
                }
            }

            foreach (var ip in extractedIps)
            {
                if (!timeByIp.TryGetValue(ip, out var existingTime))
                {
                    timeByIp[ip] = entry.TimeGenerated;
                }
                else if (pickEarliest ? entry.TimeGenerated < existingTime : entry.TimeGenerated > existingTime)
                {
                    timeByIp[ip] = entry.TimeGenerated;
                }
            }
        }

        return (accounts, ips, timeByAccount, timeByIp);
    }

    /// <summary>RDP 成功登入事件：LocalSessionManager 21（登入）/25（重連），RemoteConnectionManager 1149（驗證成功）。</summary>
    private static bool IsRdpSuccessLogon(EventLogEntryData l) =>
        (l.LogName.Equals(ChannelCatalog.RdpLsmChannel, StringComparison.OrdinalIgnoreCase) && (l.EventId is 21 or 25)) ||
        (l.LogName.Equals(ChannelCatalog.RdpRcmChannel, StringComparison.OrdinalIgnoreCase) && l.EventId == 1149);

    /// <summary>
    /// 逐條列出因權限或來源限制而停用的偵測項目——覆蓋率誠實申報，而不是一句「讀取失敗」帶過。
    /// 只申報「被拒」（存在卻讀不到＝偵測盲區）；「頻道不存在」（該偵測本來就不適用於這台主機）
    /// 由 Program.cs 印到 console，不塞進這裡逐日重複，以免無 Defender/RDP 角色的主機每天噪音。
    /// </summary>
    private static List<string> BuildUncoveredChecks(bool? securityLogAvailable, ChannelAvailability? channels)
    {
        var checks = new List<string>();

        if (securityLogAvailable == false)
        {
            checks.Add("入侵跡象規則表（Security-Auditing 相關：登入失敗/帳戶鎖定/帳號建立/權限與角色異動等）未檢查");
            checks.Add("跨 log 關聯模式【入侵鏈】【持久化】【滅跡】【提權→植入】【跨日入侵鏈】【破解得手】【暴力破解→RDP 得手】未檢查（皆需要 Security log）");
            checks.Add("安全稽核事件總量趨勢比對未檢查");
        }

        if (channels != null)
        {
            if (channels.WasDenied(ChannelCatalog.DefenderChannel))
            {
                checks.Add("防毒（Microsoft Defender）頻道存取被拒：惡意程式偵測／防護遭關閉規則與【防護遭關閉→惡意程式】【惡意程式→持久化】關聯未檢查");
            }
            if (channels.WasDenied(ChannelCatalog.RdpLsmChannel) || channels.WasDenied(ChannelCatalog.RdpRcmChannel))
            {
                checks.Add("遠端桌面（RDP TerminalServices）頻道存取被拒：RDP 工作階段收集與【暴力破解→RDP 得手】關聯未檢查");
            }
        }

        return checks;
    }

    /// <summary>
    /// 程式判定的風險下限。被抑制的簽章不參與風險判定的旗標/High 門檻——抑制關的是
    /// 「要不要吵」，這裡正是「吵不吵」的判定點；關聯層（correlations）完全不受抑制影響，
    /// 單事件被關掉不代表組合出來的攻擊鏈/故障鏈訊號也該被關掉（見 docs/RULES-SPEC.md 語意邊界）。
    /// docs/archive/HISTORY.md #1（B1 三級化）：原本看 Severity==Critical 判定高風險日，
    /// 三級化後嚴重度封頂 High，改看 ElevatesDayRisk 旗標——判定行為完全不變。
    /// </summary>
    internal static string ComputeRuleBasedRisk(List<LogIssueSignature> issues, List<string> trendAlerts,
        List<CorrelationFinding> correlations)
    {
        if (issues.Any(i => !i.Suppressed && i.ElevatesDayRisk) ||
            correlations.Any(c => c.ElevatesDayRisk))
        {
            return RiskLevels.High;
        }

        if (trendAlerts.Count > 0 || correlations.Count > 0 || issues.Any(i => !i.Suppressed && i.Severity == IssueSeverity.High))
        {
            return RiskLevels.Medium;
        }

        return RiskLevels.Low;
    }

    /// <summary>
    /// 程式判定依據的代碼（docs/archive/HISTORY.md #11）：純顯示用途，說明「為什麼是這個
    /// 風險等級」，不影響任何判定邏輯。與 ComputeRuleBasedRisk 判斷同一組條件，只是額外指名
    /// 是哪一條規則/哪一種訊號觸發的。呼叫端在 AI 把風險往上拉時會覆寫成 "ai_raise"。
    /// </summary>
    private static string? DescribeRiskBasis(
        List<LogIssueSignature> issues, List<CorrelationFinding> correlations, List<string> trendAlerts, string ruleRisk)
    {
        if (ruleRisk == RiskLevels.High)
        {
            var flagged = issues.FirstOrDefault(i => !i.Suppressed && i.ElevatesDayRisk);
            if (flagged != null) return $"rule:{flagged.Source} EventId {flagged.EventId}";
            return correlations.Any(c => c.ElevatesDayRisk) ? "correlation" : "rule";
        }

        if (ruleRisk == RiskLevels.Medium)
        {
            if (trendAlerts.Count > 0) return "trend";
            if (correlations.Count > 0) return "correlation";
            var high = issues.FirstOrDefault(i => !i.Suppressed && i.Severity == IssueSeverity.High);
            return high != null ? $"high_issue:{high.Source} EventId {high.EventId}" : "medium";
        }

        return null;   // 低風險：沒有明確依據可講
    }
}
