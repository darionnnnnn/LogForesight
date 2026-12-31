using LogForesight.Core.Analysis;
using LogForesight.Core.Models;

namespace LogForesight.Core.Service;

/// <summary>
/// 沒有 AI 摘要時全站同一個出口（批次 D：H8／O2）：標題顯示<b>當日最重的問題名稱與白話說明</b>，
/// 風險日詳情的「狀況」不再重複同一句。清單、儀表板、報表與詳情都經這裡，不各自寫佔位字。
/// <list type="bullet">
/// <item>名稱走 <see cref="LogIssueSignature.SourceEventLabel"/>（它的 Windows 格式出自 <see cref="IssueNames.For"/>，Linux 規則與 PRTG 感測器各有顯示規則），
/// 不在這裡另拼「來源＋事件編號」；白話說明取規則表的已知問題說明，沒有才寫「今日出現 N 次」。</item>
/// <item>最重＝重大旗標優先、再依嚴重度、再依次數，同分依名稱與白話說明決勝；已被抑制的問題不參與（全部被抑制時才使用）。</item>
/// <item>當日沒有任何問題：寫「今日未偵測到需要處理的問題」。</item>
/// <item>寫入端（<see cref="LogAnalysisService"/> 的統計模式紀錄）與讀取端（舊紀錄、資料庫聚合）用同一個函式；
/// 讀取端對要換掉的存檔標題（<see cref="NeedsReplacement"/>）現場補，不必搬資料。</item>
/// <item>AI 待補、已放棄等狀態由徽章表達，顯示用標題不帶降級／放棄後綴。</item>
/// </list>
/// </summary>
public static class NoAiSummary
{
    /// <summary>當日沒有任何問題時的標題</summary>
    public const string NoIssueHeadline = "今日未偵測到需要處理的問題";

    /// <summary>
    /// 零問題但當日資料不完整（取數不全、安全日誌缺）時的標題：沒看到問題不等於沒有問題，
    /// 不寫「未偵測到」，改明說資料不完整（判定同 <see cref="DailyAnalysisRecord.HasCoverageGap"/>）。
    /// </summary>
    public const string NoIssueIncompleteHeadline = "資料不完整，尚未偵測到需要處理的問題";

    /// <summary>需要 AI 的主機日在 AI 補上之前，標題與摘要欄存的暫代文字（寫入端與讀取端共用）</summary>
    public const string QueuedText = "（統計已完成，AI 分析排隊中）";

    /// <summary>
    /// 一個問題的排序與顯示素材（資料庫聚合列沒有完整簽章，用這個最小形狀）。
    /// <see cref="Name"/> 是 <see cref="LogIssueSignature.SourceEventLabel"/> 的結果；資料庫列用 <see cref="NameOf"/> 組。
    /// </summary>
    public readonly record struct Candidate(
        string Name, int SeverityRank, bool ElevatesDayRisk, int Count, string? KnownIssue, bool Suppressed);

    /// <summary>資料庫問題子列（沒有完整簽章）的名稱：只填顯示名稱用得到的欄位，仍走 <see cref="LogIssueSignature.SourceEventLabel"/>。</summary>
    public static string NameOf(string logName, string source, int eventId, string eventKey) =>
        new LogIssueSignature { LogName = logName, Source = source, EventId = eventId, EventKey = eventKey }.SourceEventLabel;

    /// <summary>
    /// 這段文字算不算「沒有摘要」：空白，或舊版統計模式寫進資料庫的佔位括號字
    /// （以「（統計模式…未呼叫 AI…）」的結構辨認，不比對整句，舊資料不必搬）。
    /// <see cref="QueuedText"/> 不算——那是待補，不是沒有摘要。
    /// </summary>
    public static bool IsPlaceholder(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        var t = text.Trim();
        return t.StartsWith('（') && t.EndsWith('）') && t.Contains("統計模式", StringComparison.Ordinal)
            && t.Contains("未呼叫 AI", StringComparison.Ordinal);
    }

    /// <summary>
    /// 存檔標題要不要換成當日最重的問題：待補暫代文字、空白或舊佔位字；
    /// 或當天不是低風險、存的卻是「正常／沒有問題」的固定句（風險在標題寫入後被拉高）。
    /// </summary>
    public static bool NeedsReplacement(string? stored, string? riskLevel) =>
        stored == QueuedText || IsPlaceholder(stored) ||
        (riskLevel != RiskLevels.Low &&
         stored is LogAnalysisService.LowRiskHeadline or NoIssueHeadline or NoIssueIncompleteHeadline);

    /// <summary>
    /// 一筆紀錄的顯示用標題。詳情已清除的紀錄以資料列原標題為準（還原的骨架不帶標題與問題）。
    /// </summary>
    /// <param name="visibleIssues">呼叫端可見的當日問題</param>
    /// <param name="exclusion">靜音區間：靜音的問題視同已抑制（分析之後才靜音的也算）</param>
    public static string DisplayHeadline(
        DailyAnalysisRecord record, IReadOnlyList<LogIssueSignature> visibleIssues, IssueExclusion exclusion) =>
        ResolveHeadline(record.PrunedAiColumns?.Headline ?? record.Headline,
            ToCandidates(visibleIssues, i => i.Suppressed || exclusion.IsMuted(i.Source, i.EventId, record.Date)),
            record.HasCoverageGap, record.RiskLevel);

    /// <summary>
    /// 顯示用標題：要換掉的（<see cref="NeedsReplacement"/>）換成當日最重問題的標題；其他原樣回傳，只拿掉降級／放棄後綴。
    /// 要換而沒有任何可見的問題、當天又不是低風險時（例如問題全屬全站隱藏的嚴重度），
    /// 回空字串，有涵蓋缺口則寫資料不完整——不能寫成沒有問題。
    /// </summary>
    public static string ResolveHeadline(
        string? stored, IReadOnlyList<LogIssueSignature> issues, bool coverageGap, string? riskLevel) =>
        ResolveHeadline(stored, ToCandidates(issues, i => i.Suppressed), coverageGap, riskLevel);

    /// <inheritdoc cref="ResolveHeadline(string?, IReadOnlyList{LogIssueSignature}, bool, string?)"/>
    public static string ResolveHeadline(
        string? stored, IReadOnlyList<Candidate> issues, bool coverageGap, string? riskLevel)
    {
        if (!NeedsReplacement(stored, riskLevel)) return AiDegradation.StripSuffix(stored!);
        if (issues.Count == 0 && riskLevel != RiskLevels.Low && !coverageGap) return string.Empty;
        return HeadlineFor(issues, coverageGap);
    }

    /// <summary>已存的摘要是佔位字或待補暫代文字時回空字串（不重複標題與徽章）；否則原樣回傳。</summary>
    public static string ResolveSummary(string? stored) =>
        stored == QueuedText || IsPlaceholder(stored) ? string.Empty : stored!;

    /// <param name="issues">當日問題</param>
    /// <param name="coverageGap">當日資料不完整或有涵蓋缺口（<see cref="DailyAnalysisRecord.HasCoverageGap"/>）；只影響零問題時的標題</param>
    public static string HeadlineFor(IReadOnlyList<LogIssueSignature> issues, bool coverageGap = false) =>
        HeadlineFor(ToCandidates(issues, i => i.Suppressed), coverageGap);

    private static List<Candidate> ToCandidates(IReadOnlyList<LogIssueSignature> issues, Func<LogIssueSignature, bool> suppressed) =>
        issues.Select(i => new Candidate(
            i.SourceEventLabel, (int)i.Severity, i.ElevatesDayRisk, i.Count, i.KnownIssue, suppressed(i))).ToList();

    public static string HeadlineFor(IReadOnlyList<Candidate> issues, bool coverageGap = false)
    {
        if (issues.Count == 0) return coverageGap ? NoIssueIncompleteHeadline : NoIssueHeadline;

        var pool = issues.Where(i => !i.Suppressed).ToList();
        if (pool.Count == 0) pool = issues.ToList();
        var worst = pool
            .OrderByDescending(i => i.ElevatesDayRisk)
            .ThenByDescending(i => i.SeverityRank)
            .ThenByDescending(i => i.Count)
            // 同分時各出口傳入的子列順序不一定相同，以名稱、白話說明決勝，標題才會一致
            .ThenBy(i => i.Name, StringComparer.Ordinal)
            .ThenBy(i => i.KnownIssue, StringComparer.Ordinal)
            .First();

        var name = worst.Name;
        var description = string.IsNullOrWhiteSpace(worst.KnownIssue) ? $"今日出現 {worst.Count} 次" : worst.KnownIssue.Trim();
        return AiDegradation.Clamp(string.IsNullOrWhiteSpace(name) ? description : $"{name}：{description}");
    }
}
