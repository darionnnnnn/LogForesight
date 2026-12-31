using System.Text;
using System.Text.Json.Serialization;
using LogForesight.Core.Persistence;
using NLog;

namespace LogForesight.Core.Service;

/// <summary>
/// 風險日報告：當日風險等級「中」以上時產生報告，讓使用者聚焦問題點。
/// 報告依問題類別分區塊（儲存裝置、硬體、安全、服務、備份、設定、資源）。
/// **處置參考的來源依類別分流**（2026-07-20 AI 角色轉換，見 docs/archive/HISTORY.md）：
/// 規則已命中的類別（Category ≠ Other）直接查 <see cref="KnownIssueCatalog"/> 的靜態知識庫，
/// 零 AI 呼叫、零延遲、零幻覺；只有 Other 類別（未命中規則、AI 唯一還需要判讀的地方）
/// 才發一次獨立的 AI 深入分析呼叫——類別內的事件彼此相關該一起看
/// （如 disk/Ntfs/storahci 常是同一顆硬碟的故事），跨類別的整合判讀已由主分析完成，
/// 各類別結果並列呈現、不需合併結論，所以分開呼叫沒有整合問題。
/// 報告全文存進 `lf_reports`（一主機一天一份，同日重跑就地取代）；無風險的日期不產生報告。
/// </summary>
public class RiskReportService
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    /// <summary>全檔原始 log 的總預算，平均分配給各類別（每類別至少 3 筆）</summary>
    private const int MaxRawLogsPerReport = 20;
    private const int MinRawLogsPerCategory = 3;
    private const int MaxIssuesPerCategory = 4;

    /// <summary>
    /// 深入分析 prompt 的字元硬上限（context 20480 token 的環境下，深入分析輸出保留 8192 token 後
    /// prompt 只剩約 10K token 空間，唯一貼近預算的呼叫）。異常情況下（如單筆事件訊息異常長）
    /// 沒有硬上限就可能爆 context；超出時從原始 log 區尾端截斷，問題清單與主分析摘要永不截斷。
    /// </summary>
    private const int MaxDeepDivePromptChars = 16 * 1024;

    private static string DeepDiveSystemPromptFor(string? hostOs) =>
        "你是資深 " + PromptGuidelines.HostKindText(hostOs) + " 維運與資安分析師。請針對已確認的問題深入分析可能原因、影響與處置方式，" +
        "只根據提供的資料判斷，不要臆測資料中不存在的事件。" + PromptDataFence.SystemNotice + PromptGuidelines.Narrative +
        "直接以 { 開始輸出，不要有任何前言、推理過程或說明文字，也不要使用 markdown code fence，" +
        "回覆的第一個字元必須是 {，只輸出符合使用者指定結構的 JSON 物件。";

    private readonly IAiService _aiService;
    private readonly string? _hostOs;
    private readonly int _deepDiveMaxTokens;

    /// <summary>深入分析呼叫的 token 上限（工廠組裝驗證用）</summary>
    internal int DeepDiveMaxTokens => _deepDiveMaxTokens;
    private readonly Func<IReadOnlyList<KnownIssueRule>>? _ruleProvider;

    /// <param name="ruleProvider">由組裝端注入「目前生效規則清單」（從規則儲存讀取）。處置參考以簽章的
    /// RuleId 反查這份清單；靜態 <see cref="KnownIssueCatalog.Rules"/> 在 Web 重啟後、第一次取數 run 之前
    /// 只是內建種子，自訂規則與 Linux 規則會查不到。為 null 時退回靜態 FindRule 行為。</param>
    public RiskReportService(IAiService aiService, IReportSink reportSink, int deepDiveMaxTokens = 8192,
        Func<IReadOnlyList<KnownIssueRule>>? ruleProvider = null, string? hostOs = null)
    {
        _hostOs = hostOs;
        _ruleProvider = ruleProvider;
        _aiService = aiService;
        // Kept in the constructor for existing composition roots; report persistence now belongs
        // to the guarded parent writer, never to this renderer.
        _ = reportSink;
        _deepDiveMaxTokens = deepDiveMaxTokens;
    }

    /// <summary>準備風險報告內容；資料庫寫入必須由持有主機日鎖的 guarded parent writer 完成。</summary>
    /// <param name="host">主機識別。**必須帶入真實主機**——多台主機同一天、同風險等級、
    /// 同類別組合的報告只差在這個鍵，不帶就會互相覆蓋</param>
    /// <param name="activeSuppressions">本機現在生效中的抑制項目（含 Reason），用來在報告的
    /// 「已抑制的告警」區塊顯示原因；null/空清單時該區塊不輸出</param>
    public async Task<PreparedRiskReport> PrepareAsync(DailyAnalysisRecord record, List<EventLogEntryData> logs, string serverDescription = "",
        List<RuleSuppression>? activeSuppressions = null, HostKey? host = null, CancellationToken ct = default,
        string? reportContextNote = null, bool allowAiDeepDive = true)
    {
        var decisionInputFingerprint = HostDayWorkflowFingerprint.ForReportInput(record);
        var prtgEvidenceFingerprint = HostDayWorkflowFingerprint.PrtgInputFingerprint(record);
        var focusIssues = SelectFocusIssues(record.TopIssues);

        // 依類別分組，嚴重度最高的類別排最前面
        var groups = focusIssues
            .GroupBy(i => i.Category)
            .OrderByDescending(g => g.Max(i => i.Severity))
            .ThenByDescending(g => g.Sum(i => i.Count))
            .ToList();

        Log.Info("開始產生 {Date:yyyy-MM-dd} 風險報告：風險={Risk}, 重點類別={CategoryCount}",
            record.Date, record.RiskLevel, groups.Count);

        int logQuotaPerCategory = Math.Max(MinRawLogsPerCategory, MaxRawLogsPerReport / Math.Max(1, groups.Count));

        var sections = new List<CategorySection>();
        foreach (var group in groups)
        {
            var issues = group
                .OrderByDescending(i => i.Severity)
                .ThenByDescending(i => i.Count)
                .Take(MaxIssuesPerCategory)
                .ToList();

            var categoryLogs = SelectRawLogs(logs, issues, logQuotaPerCategory);

            // 規則已命中的類別直接查表渲染靜態知識庫內容，零 AI 呼叫（見 docs/archive/HISTORY.md）；
            // 只有 Other（未命中規則、AI 唯一還需要判讀的地方）才發一次深入分析呼叫
            var outcome = group.Key == IssueCategory.Other
                ? (record.AiAnalyzed && allowAiDeepDive
                    ? await DeepDiveAsync(record, group.Key, issues, categoryLogs, serverDescription, ct)
                    : new DeepDiveOutcome(null, false, 0, categoryLogs.Count))
                : BuildStaticOutcome(issues, categoryLogs.Count, _ruleProvider);

            if (group.Key == IssueCategory.Other && record.AiAnalyzed && allowAiDeepDive && outcome.Result == null)
            {
                Log.Warn("{Date:yyyy-MM-dd} 【{Category}】深入分析失敗或無法解析，該區塊將標注從缺", record.Date, group.Key);
            }

            // 結構化落地：與報告全文（下方 BuildReport）並存，供未來 DB/查詢直接讀欄位，不用反解析文字報告
            if (outcome.Result != null && outcome.Result.Analyses.Count > 0)
            {
                record.DeepDives.Add(new CategoryDeepDive
                {
                    Category = group.Key,
                    Findings = outcome.Result.Analyses.Select(a => new DeepDiveFinding
                    {
                        Problem = a.Problem,
                        LikelyCauses = a.LikelyCauses,
                        Impact = a.Impact,
                        NextSteps = a.NextSteps
                    }).ToList()
                });
            }

            sections.Add(new CategorySection(group.Key, issues, categoryLogs, outcome.Result, outcome.Truncated, outcome.IncludedLogs));
        }

        var categories = string.Join("+", sections.Select(s => CategoryZh(s.Category)).Distinct());
        var fileName = BuildFileName(record.Date, record.RiskLevel, categories);
        var hostKey = host ?? new HostKey { HostId = record.HostId, HostName = record.Host };
        var report = new PreparedRiskReport(record.Date.Date, hostKey, fileName,
            BuildReport(record, sections, activeSuppressions, reportContextNote, allowAiDeepDive),
            new ReportMeta(record.RiskLevel, categories.Length > 0 ? categories : null),
            prtgEvidenceFingerprint,
            decisionInputFingerprint);
        record.PendingRiskReportDraft = report;
        return report;
    }

    /// <summary>類別的中文顯示名稱（區塊標題與檔名共用）——委派給 Core 的唯一字典
    /// <see cref="IssueCategoryNames"/>（回饋十九輪批次I，BACKLOG S13 的收斂），
    /// 本地保留這個名字讓既有呼叫端零改動</summary>
    internal static string CategoryZh(IssueCategory category) => IssueCategoryNames.Zh(category);

    /// <summary>
    /// 檔名：日期＋風險等級＋當日發現的類別，如 2026-07-15_高風險_儲存裝置+安全.txt。
    /// 這個字串存進 `lf_reports.file_name`，是報告的顯示名稱與下載檔名——風險等級緊接在
    /// 日期之後，讓使用者不用打開報告就能一眼看出重要性。
    /// </summary>
    private static string BuildFileName(DateTime date, string riskLevel, string categories)
    {
        var categorySuffix = categories.Length > 0 ? "_" + categories : "";
        return $"{date:yyyy-MM-dd}_{riskLevel}風險{categorySuffix}.txt";
    }

    /// <summary>挑出值得深入分析的重點問題：High 以上、頻率上升、或首次出現的 Medium 以上</summary>
    private static List<LogIssueSignature> SelectFocusIssues(List<LogIssueSignature> issues)
    {
        // 已被抑制的簽章不佔類別名額、也不觸發 Other 類深入分析（與主 prompt 排除被抑制問題的口徑一致）
        issues = issues.Where(i => !i.Suppressed).ToList();
        var focus = issues
            .Where(i => i.Severity >= IssueSeverity.High
                        || i.Trend == IssueTrend.Rising
                        || (i.Trend == IssueTrend.New && i.Severity >= IssueSeverity.Medium))
            .ToList();

        // 風險「中」可能來自頻率異常等總量訊號，沒有單一重點事件時取前幾名供參
        return focus.Count > 0 ? focus : issues.Take(3).ToList();
    }

    /// <summary>依問題分配額度挑選原始 log，避免單一高頻事件佔滿名額</summary>
    private static List<EventLogEntryData> SelectRawLogs(List<EventLogEntryData> logs, List<LogIssueSignature> issues, int maxTotal)
    {
        if (issues.Count == 0)
        {
            return new List<EventLogEntryData>();
        }

        int quota = Math.Max(2, maxTotal / issues.Count);
        var selected = new List<EventLogEntryData>();

        foreach (var issue in issues)
        {
            // 與 RiskyEventSelector 相同的分組鍵（含 Linux 規則 Id），同 program 不同規則的 log 不互撈
            selected.AddRange(logs.Where(l =>
                    LogAggregator.GroupKeyFor(l) == (issue.LogName, issue.Source, issue.EventId, issue.EntryType, issue.EventKey))
                .Take(quota));
        }

        return selected.OrderBy(l => l.TimeGenerated).Take(maxTotal).ToList();
    }

    /// <summary>
    /// 組 prompt 時把「頭部」（問題清單、全局脈絡——永不截斷）與「原始 log 區」分開組裝，
    /// 原始 log 依時間順序累加，一旦逼近 <see cref="MaxDeepDivePromptChars"/> 就停止累加、
    /// 不是整批塞入後才發現超標。問題清單與統計數字不受影響，只有佐證用的原始 log 可能被截斷。
    /// </summary>
    private async Task<DeepDiveOutcome> DeepDiveAsync(DailyAnalysisRecord record, IssueCategory category,
        List<LogIssueSignature> issues, List<EventLogEntryData> rawLogs, string serverDescription,
        CancellationToken ct = default)
    {
        // 程式寫的標題與指引句留在界線外，只有外部文字（環境描述、全局脈絡含 AI 敘事、問題清單含事件訊息、原始 log）進界線；
        // 同一份 fence 逐區塊包裝（隨機值相同、聲明只出現一次）。
        var fence = new PromptDataFence();
        var head = new StringBuilder();

        if (serverDescription.Length > 0)
        {
            head.AppendLine("【伺服器環境】");
            head.Append(fence.Block(serverDescription));
        }

        head.AppendLine($"{record.Date:yyyy-MM-dd} 的每日分析已判定風險等級「{record.RiskLevel}」。" +
                      $"本次請聚焦【{CategoryZh(category)}】類別的問題，逐一深入分析可能原因與處置方式。");
        head.AppendLine();
        head.AppendLine("【全局脈絡】（跨類別的每日分析結論，供參考）");
        head.Append(fence.Block(record.Summary +
                      (record.TrendAssessment.Length > 0 ? $" 趨勢：{record.TrendAssessment}" : "")));
        head.AppendLine();
        head.AppendLine($"【{CategoryZh(category)}類別的重點問題】");
        var issueData = new StringBuilder();
        foreach (var issue in issues)
        {
            issueData.AppendLine(FormatIssue(issue));
        }
        head.Append(fence.Block(issueData.ToString()));

        var footer = new StringBuilder();
        footer.AppendLine();
        footer.AppendLine("請只回傳一個 JSON 物件（不要任何其他文字），每個重點問題一則分析、依嚴重程度排序：");
        footer.AppendLine("""
{
  "analyses": [
    {
      "problem": "問題簡述",
      "likely_causes": ["可能原因，依可能性高低排序"],
      "impact": "不處理會發生什麼",
      "next_steps": ["具體的調查或處置步驟"]
    }
  ]
}
""");

        var logLines = rawLogs.Select(l => FormatRawLog(l, maxMessageLength: 300)).ToList();

        var sb = new StringBuilder(head.ToString());
        int included = logLines.Count;
        bool truncated = false;

        if (logLines.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("【相關原始 log】（依時間排序，可觀察事件先後順序與關聯）");
            var logData = new StringBuilder();

            // 留給資料界線（前後標記約 100 字）、截斷註記與 footer 的餘裕，避免算到剛好卡在邊界
            int budget = MaxDeepDivePromptChars - head.Length - footer.Length - 400;
            int used = 0;
            included = 0;
            foreach (var line in logLines)
            {
                if (used + line.Length > budget)
                {
                    truncated = true;
                    break;
                }
                logData.AppendLine(line);
                used += line.Length;
                included++;
            }
            sb.Append(fence.Block(logData.ToString()));

            if (truncated)
            {
                sb.AppendLine($"（原始 log 因 prompt 長度上限已截斷，僅列出 {included}/{logLines.Count} 筆；問題清單與統計數字不受影響）");
                Log.Warn("{Date:yyyy-MM-dd}【{Category}】深入分析原始 log 因 {Limit} 字元上限截斷：{Included}/{Total} 筆",
                    record.Date, category, MaxDeepDivePromptChars, included, logLines.Count);
            }
        }
        sb.Append(footer);

        var result = await _aiService.ChatJsonAsync<DeepDiveResult>(sb.ToString(), DeepDiveSystemPromptFor(_hostOs), maxTokens: _deepDiveMaxTokens,
            label: $"deepdive-{record.Date:yyyyMMdd}-{category}", ct: ct);
        return new DeepDiveOutcome(result.Value, truncated, included, logLines.Count);
    }

    /// <summary>
    /// 規則已命中的類別直接查 KnownIssueCatalog 的靜態知識庫渲染，不呼叫 AI：同一 Event ID 的
    /// 原因/處置幾乎不變，寫死比每次重新生成更快、更一致、零幻覺，AI 服務不可用時也不會從缺。
    /// 理論上該類別的每個問題都命中過規則（Category 正是規則分類來的），查不到規則屬防禦性情況，
    /// 略過該問題而非產生空白區塊。
    /// </summary>
    private static DeepDiveOutcome BuildStaticOutcome(List<LogIssueSignature> issues, int totalLogs,
        Func<IReadOnlyList<KnownIssueRule>>? ruleProvider)
    {
        var analyses = new List<DeepDiveItem>();
        IReadOnlyList<KnownIssueRule>? rules = null;
        foreach (var issue in issues)
        {
            KnownIssueRule? rule = null;
            if (!string.IsNullOrEmpty(issue.RuleId) && ruleProvider != null)
            {
                rules ??= ruleProvider();
                rule = rules.FirstOrDefault(r => r.Id == issue.RuleId);
            }
            rule ??= KnownIssueCatalog.FindRule(issue.Source, issue.EventId);
            if (rule == null || rule.PlainExplanation.Length == 0)
            {
                continue;
            }

            analyses.Add(new DeepDiveItem
            {
                Problem = rule.PlainExplanation,
                Impact = rule.Impact,
                LikelyCauses = rule.LikelyCauses.ToList(),
                NextSteps = rule.NextSteps.ToList()
            });
        }

        // 查表零延遲，原始 log 不受 prompt 篇幅限制，視為「全數已涵蓋」
        return new DeepDiveOutcome(new DeepDiveResult { Analyses = analyses }, false, totalLogs, totalLogs);
    }

    private static string BuildReport(DailyAnalysisRecord record, List<CategorySection> sections,
        List<RuleSuppression>? activeSuppressions, string? reportContextNote, bool allowAiDeepDive)
    {
        var sb = new StringBuilder();
        AppendHeader(sb, record, sections);
        AppendOverview(sb, record);
        foreach (var section in sections)
        {
            AppendCategorySection(sb, section, allowAiDeepDive);
        }
        AppendSuppressedIssues(sb, record, activeSuppressions);
        AppendScreeningTail(sb, record);
        if (!string.IsNullOrWhiteSpace(reportContextNote))
        {
            sb.AppendLine();
            sb.AppendLine("■ 本次報告資料範圍");
            sb.AppendLine($"  {reportContextNote}");
        }
        return sb.ToString();
    }

    private static void AppendHeader(StringBuilder sb, DailyAnalysisRecord record, List<CategorySection> sections)
    {
        sb.AppendLine("══════════════════════════════════════════════════════════");
        sb.AppendLine($"  LogForesight 風險報告  {record.Date:yyyy-MM-dd}    風險等級：{record.RiskLevel}");
        sb.AppendLine($"  問題類別：{(sections.Count > 0 ? string.Join("、", sections.Select(s => CategoryZh(s.Category))) : "（無重點類別）")}");
        sb.AppendLine($"  產生時間：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"  已保存 PRTG 證據版本比對參照：sha256:{HostDayWorkflowFingerprint.PrtgInputFingerprint(record)}（僅供本報告與主機日存檔比對，不代表目前授權或即時狀態）");
        sb.AppendLine("══════════════════════════════════════════════════════════");
    }

    /// <summary>白話總覽（置頂，主管/非技術讀者看完即可結束）＋技術摘要（趨勢數字、關聯訊號、覆蓋率申報，
    /// 供維運人員查證；2026-07-20 AI 角色轉換，見 docs/archive/HISTORY.md）</summary>
    private static void AppendOverview(StringBuilder sb, DailyAnalysisRecord record)
    {
        sb.AppendLine();
        sb.AppendLine(record.AiAnalyzed ? "■ 白話總覽（AI 產出）" : "■ 白話總覽");
        var headline = NoAiSummary.DisplayHeadline(record, record.TopIssues, IssueExclusion.None);
        if (headline.Length > 0)
        {
            sb.AppendLine($"  {headline}");
        }
        // AI 結果失效（AiAnalyzed=false）後 Brief 是舊的，不印
        if (record.AiAnalyzed && record.Brief.Length > 0)
        {
            sb.AppendLine($"  重點速報：{record.Brief}");
        }
        if (record.Summary.Length > 0)
        {
            sb.AppendLine($"  {record.Summary}");
        }
        if (record.Action.Length > 0)
        {
            sb.AppendLine($"  現在該做：{record.Action}");
        }
        sb.AppendLine();

        sb.AppendLine("■ 技術摘要");
        var uncoveredChecks = record.UncoveredChecksWithReportNotes();
        if (uncoveredChecks.Count > 0)
        {
            sb.AppendLine("  ⚠ 本次未能檢查的項目（權限或來源限制，非「已檢查且無異常」）：");
            foreach (var check in uncoveredChecks)
            {
                sb.AppendLine($"    - {check}");
            }
        }
        if (record.DataIncomplete)
        {
            sb.AppendLine("  ⚠ 本日部分事件來源的保留歷史不足以涵蓋整天，統計數字可能偏低，非真實反映當日狀況。");
        }
        if (record.TrendAssessment.Length > 0)
        {
            sb.AppendLine(record.AiAnalyzed
                ? $"  趨勢（AI 判讀）：{record.TrendAssessment}"
                : $"  趨勢：{record.TrendAssessment}");
        }
        foreach (var alert in record.CorrelationAlerts)
        {
            sb.AppendLine($"  🔗 {alert}");
        }
        foreach (var alert in record.TrendAlerts)
        {
            sb.AppendLine($"  ⚠ {alert}");
        }
        sb.AppendLine();
    }

    /// <summary>單一類別區塊：問題清單 → 該類別的處置參考（知識庫或 AI 深入分析） → 該類別的原始 log</summary>
    private static void AppendCategorySection(StringBuilder sb, CategorySection section, bool allowAiDeepDive)
    {
        sb.AppendLine($"━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━");
        sb.AppendLine($"■【{CategoryZh(section.Category)}】重點問題 {section.Issues.Count} 項");
        sb.AppendLine();
        foreach (var issue in section.Issues)
        {
            sb.AppendLine(FormatIssue(issue));
        }

        // Other 以外的類別已由規則命中，處置參考直接查靜態知識庫（零 AI 呼叫）；
        // 只有 Other 類別（未命中規則、AI 唯一還需要判讀的地方）才是真正的 AI 深入分析
        bool isStaticSection = section.Category != IssueCategory.Other;
        sb.AppendLine();
        sb.AppendLine(isStaticSection
            ? "  ── 處置參考（知識庫） ──"
            : $"  ── AI 深入分析（{CategoryZh(section.Category)}） ──");
        if (section.LogsTruncatedInPrompt)
        {
            sb.AppendLine($"  （原始 log 篇幅超出深入分析 prompt 上限，AI 僅參考其中 {section.LogsIncludedInPrompt}/{section.Logs.Count} 筆；" +
                          "下方「相關原始 Log」仍完整列出全部證據）");
        }
        if (section.DeepDive == null || section.DeepDive.Analyses.Count == 0)
        {
            sb.AppendLine(isStaticSection
                ? "  （知識庫查無對應處置參考）"
                : allowAiDeepDive
                    ? "  （AI 深入分析未能執行：模型未啟動、呼叫失敗或回覆無法解析）"
                    : "  （本次未重新執行 AI 深入分析）");
        }
        else
        {
            for (int i = 0; i < section.DeepDive.Analyses.Count; i++)
            {
                var item = section.DeepDive.Analyses[i];
                sb.AppendLine($"  {i + 1}. {item.Problem}");
                if (item.LikelyCauses.Count > 0)
                {
                    sb.AppendLine("     可能原因：");
                    foreach (var cause in item.LikelyCauses)
                    {
                        sb.AppendLine($"       - {cause}");
                    }
                }
                if (item.Impact.Length > 0)
                {
                    sb.AppendLine($"     影響：{item.Impact}");
                }
                if (item.NextSteps.Count > 0)
                {
                    sb.AppendLine("     建議步驟：");
                    foreach (var step in item.NextSteps)
                    {
                        sb.AppendLine($"       - {step}");
                    }
                }
                sb.AppendLine();
            }
        }

        sb.AppendLine($"  ── 相關原始 Log（{section.Logs.Count} 筆，供人工比對） ──");
        if (section.Logs.Count == 0)
        {
            sb.AppendLine("  （無對應的原始 log）");
        }
        foreach (var log in section.Logs)
        {
            sb.AppendLine(FormatRawLog(log, maxMessageLength: 500));
        }
        sb.AppendLine();
    }

    /// <summary>已抑制的告警：本機維護者關閉通知的規則，仍列出讓看報告的人知道「有東西被關掉了」——
    /// 偵測與紀錄照常，只是不吵、不拉風險（見 docs/RULES-SPEC.md 語意邊界）</summary>
    private static void AppendSuppressedIssues(StringBuilder sb, DailyAnalysisRecord record, List<RuleSuppression>? activeSuppressions)
    {
        var suppressedIssues = record.TopIssues.Where(i => i.Suppressed).ToList();
        if (suppressedIssues.Count == 0) return;

        sb.AppendLine($"━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━");
        sb.AppendLine($"■ 已抑制的告警 {suppressedIssues.Count} 項（通知已關閉，偵測與紀錄照常）");
        foreach (var issue in suppressedIssues)
        {
            // 反查抑制原因要兩條路都試（回饋十五輪 A-1）：issue.Suppressed 現在可能來自
            // Rule 或 Signature 兩種抑制（見 LogAnalysisService 的標記邏輯）——issue.RuleId
            // 為 null（未命中規則）時只查 RuleId 一定查無結果，會誤報「原因未知」，
            // 但其實是命中了簽章級抑制，原因清清楚楚存在 SignatureKey 那筆裡。
            // 物件版重載（含 EventKey 第五段，理由同 LogAnalysisService 的標記邏輯）
            var issueKey = IssueSignatureKey.For(issue);
            var reason = activeSuppressions?.FirstOrDefault(s =>
                s.TargetType != SuppressionTargetTypes.IssueMute &&
                ((issue.RuleId != null && s.RuleId.Equals(issue.RuleId, StringComparison.OrdinalIgnoreCase)) ||
                 (s.TargetType == SuppressionTargetTypes.Signature &&
                  string.Equals(s.SignatureKey, issueKey, StringComparison.OrdinalIgnoreCase))))?.Reason;
            // 第三條：問題靜音——以 (Source 不分大小寫, EventId) 且紀錄日在區間內比對
            if (reason == null)
            {
                var mute = activeSuppressions?.FirstOrDefault(s =>
                    SuppressionFilter.MuteMatches(s, issue.Source, issue.EventId, record.Date));
                if (mute != null)
                    reason = $"靜音至 {mute.MuteTo!.Value:yyyy-MM-dd}：{mute.Reason}";
            }
            sb.AppendLine($"  - [{SeverityNames.Zh(issue.Severity.ToString())}] {issue.LogName}/{issue.SourceEventLabel} x{issue.Count}" +
                          $"：{issue.KnownIssue}");
            sb.AppendLine($"    抑制原因：{reason ?? "（原因未知，可能是設定檔異動或匯入時未帶入）"}");
        }
    }

    /// <summary>前置掃描結果：主分析前已由獨立 AI 呼叫篩選過的低嚴重度項目</summary>
    private static void AppendScreeningTail(StringBuilder sb, DailyAnalysisRecord record)
    {
        if (record.ScreenedTailCount == 0) return;

        sb.AppendLine($"━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━");
        sb.AppendLine($"■ 前置掃描（主分析篇幅外的 {record.ScreenedTailCount} 項較低嚴重度事件，已由獨立 AI 呼叫先行篩選）");
        if (record.ScreeningNotes.Count == 0)
        {
            sb.AppendLine("  AI 檢視後未發現隱藏異常，皆屬一般事件。");
        }
        foreach (var note in record.ScreeningNotes)
        {
            sb.AppendLine($"  - {note}");
        }
    }

    private static string FormatIssue(LogIssueSignature i)
    {
        var sb = new StringBuilder();
        sb.Append($"- [{SeverityNames.Zh(i.Severity.ToString())}] {i.LogName}/{i.SourceEventLabel} x{i.Count}（{i.FirstSeen}~{i.LastSeen}）");
        if (i.KnownIssue != null)
        {
            sb.Append($"：{i.KnownIssue}");
        }
        sb.AppendLine();
        sb.Append($"  趨勢：{TrendZh(i)}");
        if (i.KeyDetails != null)
        {
            sb.AppendLine();
            sb.Append($"  {i.KeyDetails}");
        }
        // 殘留憑證判定依據（FEEDBACK-30 A3）：這條簽章的嚴重度被判定調降過，
        // 報告不寫出理由的話，讀者只會看到一個沒來由變成 Medium 的登入失敗。
        if (i.ResidualCredentialBasis != null)
        {
            sb.AppendLine();
            sb.Append($"  {i.ResidualCredentialBasis}");
        }
        if (PrtgFindingMapper.IsPrtg(i))
        {
            var detail = BoundedReportLiteral(i.SampleMessages?.FirstOrDefault(), 320);
            if (!string.IsNullOrWhiteSpace(detail) && !ContainsCredentialAssignment(detail))
            {
                sb.AppendLine();
                sb.Append($"  PRTG量值／期間說明（原始判定；不代表跨來源確認）：{detail}");
            }

            var proof = i.SourceObservations?.FirstOrDefault(e => e.SourceKind == SourceEvidenceKind.Prtg)?.BoundedCopy();
            sb.AppendLine();
            sb.Append("  PRTG來源佐證：");
            if (proof == null)
            {
                sb.Append("UTC 時間未確認；主機身分未確認；資源身分未確認；原生來源引用未確認");
            }
            else
            {
                sb.Append($"UTC 時間：{FormatEvidenceTime(proof)}；主機身分：{KnownOrUnknown(proof.ExactHostKey)}；");
                var resourceIsExact = proof.ResourceScope != SourceResourceScope.Unknown &&
                    Enum.IsDefined(proof.ResourceScope) &&
                    !string.IsNullOrWhiteSpace(proof.ExactResourceKey);
                sb.Append($"資源身分：{(resourceIsExact ? $"{proof.ResourceScope}（{KnownOrUnknown(proof.ExactResourceKey)}）" : "未確認")}；");
                sb.Append($"原生來源引用：{(proof.HasExactReference ? KnownOrUnknown(proof.SourceReference, 128) : "未確認")}");
            }

        }
        return sb.ToString();
    }

    private static string FormatEvidenceTime(SourceEvidence evidence)
    {
        if (evidence.EventTimeUtc is { Offset: var eventOffset } eventTime && eventOffset == TimeSpan.Zero)
            return eventTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        if (evidence.HasValidWindow && evidence.WindowStartUtc is { } start && evidence.WindowEndUtc is { } end)
            return $"[{start.ToString("O", System.Globalization.CultureInfo.InvariantCulture)},{end.ToString("O", System.Globalization.CultureInfo.InvariantCulture)})";
        return "unknown";
    }

    private static string KnownOrUnknown(string? value, int maximumLength = 96) =>
        string.IsNullOrWhiteSpace(value) ? "未確認" : $"已確認（{SafeEvidenceLiteral(value, maximumLength)}）";

    private static string SafeEvidenceLiteral(string? value, int maximumLength) =>
        string.IsNullOrWhiteSpace(value) ? "unknown" :
        ContainsCredentialAssignment(value) ? "[redacted]" : BoundedReportLiteral(value, maximumLength);

    private static string BoundedReportLiteral(string? value, int maximumLength)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var safe = new string(value
            .Where(c => !char.IsControl(c))
            .Select(c => c switch { '<' => '‹', '>' => '›', '&' => '＆', _ => c })
            .Take(maximumLength)
            .ToArray());
        return value.Length > maximumLength ? safe + "…" : safe;
    }

    private static bool ContainsCredentialAssignment(string value) =>
        System.Text.RegularExpressions.Regex.IsMatch(value,
            @"\b(password|passwd|secret|token|api[_-]?key)\s*[:=]",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static string TrendZh(LogIssueSignature i) => i.Trend switch
    {
        IssueTrend.New => "首次出現，近期歷史中從未發生",
        IssueTrend.Rising => $"頻率上升（昨日 x{i.PreviousDayCount?.ToString() ?? "-"}、近期基準 x{i.HistoryDailyAverage}）",
        IssueTrend.Recurring => $"重複出現（近期 {i.DaysSeenInHistory} 天有發生、基準 x{i.HistoryDailyAverage}）",
        IssueTrend.Declining => "頻率下降",
        _ => "無歷史可比對"
    };

    private static string FormatRawLog(EventLogEntryData log, int maxMessageLength)
    {
        var type = (int)log.EntryType == 0 ? "Critical" : log.EntryType.ToString();
        var message = string.Join(' ', log.Message.Split('\r', '\n', '\t').Where(p => p.Length > 0));
        if (message.Length > maxMessageLength)
        {
            message = message[..maxMessageLength] + "...";
        }
        var evidence = log.SourceEvidence == null ? string.Empty : $"\n    {SourceEvidenceSummary.Describe(log.SourceEvidence)}";
        return $"[{log.TimeGenerated:HH:mm:ss}] {log.LogName}/{log.Source} #{log.EventId} ({type}){evidence}\n    {message}";
    }

    /// <summary>單一類別的報告區塊素材</summary>
    private record CategorySection(
        IssueCategory Category,
        List<LogIssueSignature> Issues,
        List<EventLogEntryData> Logs,
        DeepDiveResult? DeepDive,
        bool LogsTruncatedInPrompt,
        int LogsIncludedInPrompt);

    /// <summary>DeepDiveAsync 的結果：分析內容 + 原始 log 是否因 prompt 上限被截斷</summary>
    private record DeepDiveOutcome(DeepDiveResult? Result, bool Truncated, int IncludedLogs, int TotalLogs);

    /// <summary>深入分析呼叫的 JSON 契約</summary>
    private class DeepDiveResult
    {
        [JsonPropertyName("analyses")]
        public List<DeepDiveItem> Analyses { get; set; } = new();
    }

    private class DeepDiveItem
    {
        [JsonPropertyName("problem")]
        public string Problem { get; set; } = string.Empty;

        [JsonPropertyName("likely_causes")]
        public List<string> LikelyCauses { get; set; } = new();

        [JsonPropertyName("impact")]
        public string Impact { get; set; } = string.Empty;

        [JsonPropertyName("next_steps")]
        public List<string> NextSteps { get; set; } = new();
    }
}
