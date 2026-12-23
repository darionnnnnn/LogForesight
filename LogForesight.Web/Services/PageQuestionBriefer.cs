using System.Globalization;
using System.Text;
using LogForesight.Core;
using LogForesight.Core.Analysis;
using LogForesight.Web.Models.Dto;

namespace LogForesight.Web.Services;

/// <summary>
/// 儀表板、報表、問題查詢「問這頁」的共同部分：系統提示、資料與對話的組法、長度上限、依據清單。
/// 各頁只實作 <see cref="Read"/>：用該頁 API 的同一個服務，以本人的可見範圍與能力取數。
/// </summary>
public abstract class PageQuestionBriefer : IAiQuestionBriefer
{
    /// <summary>頁面資料最多占用的 token（暫定）。放得下兩份前 20 名的清單；再多，地端模型光讀提示就要數十秒</summary>
    internal const int DataMaxTokens = 6000;

    /// <summary>先前對話最多占用的 token（暫定），超過時從最舊的一則開始不附</summary>
    internal const int HistoryMaxTokens = 3000;

    public string Mode => AiQuestionModes.Page;

    public string? Page => PageCode;

    /// <summary>頁面代號，與前端頁面模組的檔名相同</summary>
    protected abstract string PageCode { get; }

    /// <summary>選單上的頁面名稱</summary>
    protected abstract string PageName { get; }

    /// <summary>取這一頁目前條件下的資料；條件不合法時擲既有的驗證例外</summary>
    protected abstract PageBriefData Read(string query);

    public Task<AiBrief> BriefAsync(AskAiRequest request, CancellationToken ct)
    {
        var (data, basis) = Read(request.Query).Render(DataMaxTokens);
        return Task.FromResult(new AiBrief(SystemPrompt(), UserPrompt(data, request.Messages),
            text => new AiAnswerDto { Text = text, Basis = basis }) { Label = $"ask-{PageCode}" });
    }

    private string SystemPrompt() =>
        $"你是維運分析助手，正在回答使用者對「{PageName}」這一頁的提問。" + PromptGuidelines.Language +
        "只能依據提供的資料回答。數字照抄，不要自行加總、相減、換算百分比，也不要推測原因或未來。" +
        "標示「前 N 筆」的清單只是排在最前面的幾筆，不是全部；總數以「共 N 筆」為準。" +
        "資料裡沒有的，直接回答「這頁沒有這項資料」，並說可以到哪一頁看：" +
        "單一主機或某一天的細節、處理人與處理狀態在「問題查詢」；期間比較與處理成效在「報表」；目前的整體狀況在「總覽儀表板」。" +
        "不要叫使用者呼叫 API、改程式或查資料庫。" + PromptDataFence.SystemNotice +
        "回答用一般文字、條列或表格，不要使用 LaTeX 數學式。";

    private string UserPrompt(string data, IReadOnlyList<ChatMessageDto> messages)
    {
        // 頁面資料含主機名、事件來源等外部文字；先前的 AI 回答可能轉述它們，一樣包進界線
        var fence = new PromptDataFence();
        var sb = new StringBuilder();
        sb.AppendLine($"使用者在「{PageName}」頁看到的資料：");
        sb.Append(fence.Block(data));
        var history = History(messages);
        if (history.Length > 0)
        {
            sb.AppendLine();
            sb.AppendLine("先前的對話（條件可能已經換過，數字以上面的資料為準）：");
            sb.Append(fence.Block(history));
        }
        sb.AppendLine();
        sb.AppendLine($"【新問題】{messages[^1].Content}");
        sb.AppendLine(PromptGuidelines.LanguageReminder);
        return sb.ToString();
    }

    private static string History(IReadOnlyList<ChatMessageDto> messages)
    {
        var lines = new List<string>();
        var left = HistoryMaxTokens;
        for (var i = messages.Count - 2; i >= 0; i--)
        {
            var line = $"{(messages[i].Role == "assistant" ? "AI" : "使用者")}：{messages[i].Content}";
            left -= PromptBudget.EstimateTokens(line);
            if (left < 0)
            {
                lines.Insert(0, "（更早的對話沒有附上）");
                break;
            }
            lines.Insert(0, line);
        }
        return string.Join("\n", lines);
    }

    // ── 各頁共用的寫法 ──────────────────────────────────────────────

    /// <summary>問題排行的一列；儀表板的重點問題與報表的問題排行是同一份投影</summary>
    protected static string IssueRow(IssueRankingDto issue)
    {
        var row = $"{PageBriefData.Clean(issue.IssueLabel, 120)}：分數 {issue.PriorityScore.ToString("F0", CultureInfo.InvariantCulture)}" +
                  $"、{IssueCategoryNames.Zh(issue.Category)}、嚴重度{SeverityText(issue.MaxSeverity)}{(issue.ElevatesDayRisk ? "（重大）" : "")}" +
                  $"、主機 {PageBriefData.Number(issue.HostCount)} 台（未處理 {PageBriefData.Number(issue.OpenHostCount)} 台）" +
                  $"、總次數 {PageBriefData.Number(issue.TotalCount)}、出現 {issue.ActiveDays}/{issue.PeriodDays} 天、最近出現 {issue.LastSeen}" +
                  (issue.IsNew ? "、本期新出現" : $"、前期主機 {PageBriefData.Number(issue.PreviousHostCount)} 台");
        return Explained(row, issue.PlainExplanation);
    }

    protected static string HostRow(DashboardHostDto host)
    {
        var row = $"{HostName(host)}：高風險日 {PageBriefData.Number(host.HighRiskDays)}、中風險日 {PageBriefData.Number(host.MediumRiskDays)}" +
                  $"、關聯訊號日 {PageBriefData.Number(host.CorrelationDays)}";
        return string.IsNullOrWhiteSpace(host.LatestHeadline) ? row : $"{row}、最新狀況「{PageBriefData.Clean(host.LatestHeadline, 80)}」";
    }

    protected static string Explained(string row, string? explanation) =>
        string.IsNullOrWhiteSpace(explanation) ? row : $"{row}、說明「{PageBriefData.Clean(explanation, 60)}」";

    protected static string SeverityText(string severity) =>
        severity switch { "High" or "Critical" => "高", "Medium" => "中", "Low" => "低", _ => severity };

    /// <summary>管理者隱藏的日風險等級，數字一律是 0；不說明會被讀成「沒有發生」</summary>
    protected static bool IsRiskHidden(ISystemSettingsService settings, string level) =>
        settings.GetVisibleDayRiskLevels() is { } visible && !visible.Contains(level);

    protected static void NoteHiddenRisks(PageBriefData data, ISystemSettingsService settings)
    {
        var hidden = new[] { RiskLevels.High, RiskLevels.Medium }.Where(level => IsRiskHidden(settings, level)).ToList();
        if (hidden.Count > 0) data.Note($"系統設定不顯示{string.Join("、", hidden)}風險日，相關數字是 0，不代表沒有發生。");
    }

    private static string HostName(DashboardHostDto host) => string.IsNullOrWhiteSpace(host.DisplayName)
        ? PageBriefData.Clean(host.HostName, 80)
        : $"{PageBriefData.Clean(host.HostName, 80)}（{PageBriefData.Clean(host.DisplayName, 80)}）";
}

/// <summary>
/// 一頁要交給 AI 的資料。提示與「依據的資料」由同一份內容產生，所以依據裡的每一項都在提示裡，且寫法逐字相同。
/// </summary>
public sealed class PageBriefData
{
    private sealed record DataList(string Title, List<string> Rows, int? Total, string Unit);

    private readonly List<AiBasisItemDto> _facts = new();
    private readonly List<DataList> _lists = new();
    private readonly List<string> _notes = new();

    /// <summary>千分位寫法與畫面的 <c>formatNumber</c> 相同</summary>
    public static string Number(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>外部文字收成一行並限制長度，避免用換行冒充另一列資料</summary>
    public static string Clean(string text, int maxChars) =>
        TextTruncation.SafeCutEllipsis(text.ReplaceLineEndings(" ").Trim(), maxChars);

    public void Fact(string label, string value) => _facts.Add(new AiBasisItemDto { Label = label, Value = value });

    public void Fact(string label, long value) => Fact(label, Number(value));

    /// <param name="total">全部的筆數，由服務提供；服務沒有提供時傳 null，只寫「前 N 筆」</param>
    public void List(string title, IEnumerable<string> rows, int? total, string unit = "筆") =>
        _lists.Add(new DataList(title, rows.ToList(), total, unit));

    /// <summary>解讀數字時要知道的事，例如資料不完整；不列入依據</summary>
    public void Note(string text) => _notes.Add(text);

    /// <summary>超過上限時從最後一個清單的尾端逐筆拿掉；各頁因此把最重要的清單放前面</summary>
    internal (string Text, List<AiBasisItemDto> Basis) Render(int maxTokens)
    {
        var kept = _lists.Select(l => l.Rows.Count).ToArray();
        while (true)
        {
            var text = Text(kept);
            var last = Array.FindLastIndex(kept, count => count > 0);
            if (last < 0 || PromptBudget.EstimateTokens(text) <= maxTokens)
                return (text, _facts.Concat(_lists.Select((l, i) => new AiBasisItemDto { Label = l.Title, Value = Extent(l, kept[i]) })).ToList());
            kept[last]--;
        }
    }

    private string Text(int[] kept)
    {
        var sb = new StringBuilder();
        foreach (var fact in _facts) sb.AppendLine($"{fact.Label}：{fact.Value}");
        foreach (var note in _notes) sb.AppendLine($"注意：{note}");
        for (var i = 0; i < _lists.Count; i++)
        {
            sb.AppendLine();
            sb.AppendLine($"{_lists[i].Title}：{Extent(_lists[i], kept[i])}");
            for (var row = 0; row < kept[i]; row++) sb.AppendLine($"{row + 1}. {_lists[i].Rows[row]}");
        }
        return sb.ToString();
    }

    private static string Extent(DataList list, int kept)
    {
        var cut = kept < list.Rows.Count ? "（資料太長，後面的沒有提供給 AI）" : string.Empty;
        if (list.Total is not { } total) return $"前 {Number(kept)} {list.Unit}{cut}";
        return kept < total
            ? $"前 {Number(kept)} {list.Unit}／共 {Number(total)} {list.Unit}{cut}"
            : $"共 {Number(total)} {list.Unit}";
    }
}
