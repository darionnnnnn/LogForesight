using System.Text;
using LogForesight.Core.Analysis;
using LogForesight.Web.Models.Dto;

namespace LogForesight.Web.Services;

/// <summary>「問這頁」各備料共用的提示組件：對話段落、資料的 token 預算與截斷。各頁的資料內容不在這裡。</summary>
internal static class AiPromptParts
{
    /// <summary>
    /// 頁面資料在對話提示中的佔用上限（docs/archive/HISTORY.md #11）。不是有多少預算就填多少——
    /// 地端模型 prefill 一萬多 token 要數十秒，60 秒逾時會開始不夠；8k 涵蓋絕大多數資料，延遲仍可控。
    /// 之後換更快硬體只需調這一個數字。
    /// </summary>
    public const int DataMaxTokens = 8000;

    /// <summary>
    /// 對話情境的輸出上限（須與 WebAiService 對話用 AiSettings.MaxTokens 一致）——
    /// 這裡只是估算資料可用空間的保守假設，不是真正送出的請求參數，兩處數字各自維護但意義相同。
    /// </summary>
    public const int OutputTokens = 768;

    /// <summary>畫面只渲染粗體、行內代碼、清單與表格（markdown-lite），LaTeX 會原樣露出 $\rightarrow$ 這種字</summary>
    public const string PlainFormatRule =
        "回答用一般文字、條列或表格，不要使用 LaTeX 數學式；箭頭與比較符號直接寫成 →、≤、≥ 這類字元。";

    /// <summary>扣掉其餘內容與輸出保留量後，頁面資料還能用幾個 token（0＝沒有空間）</summary>
    public static int RemainingDataTokens(params string[] otherParts) =>
        Math.Min(DataMaxTokens, Math.Max(0, PromptBudget.UsableTokens - OutputTokens - otherParts.Sum(PromptBudget.EstimateTokens)));

    /// <summary>規則嚴重度的畫面用字</summary>
    public static string SeverityText(string severity) =>
        severity switch { "High" or "Critical" => "高", "Medium" => "中", "Low" => "低", _ => severity };

    /// <summary>先前對話最多占用的 token（暫定）：對話長度的合法上限本身就接近整個預算，不限的話資料會被擠掉</summary>
    public const int HistoryMaxTokens = 4000;

    /// <summary>
    /// 對話歷史＋新問題＋語言提醒；使用者自己的提問，放在資料界線外。
    /// 歷史超過 <see cref="HistoryMaxTokens"/> 時從最舊的開始省略並註明，新問題一定保留。
    /// </summary>
    public static string ConversationTail(IReadOnlyList<ChatMessageDto> messages)
    {
        var sb = new StringBuilder();

        // 對話歷史攤平成單一 user prompt：小模型對 chat template 多輪的遵循度本就不可靠，
        // 攤平反而可控——與 AIService.ChatAsync 只支援 [system,user] 的既有限制一致
        if (messages.Count > 1)
        {
            sb.AppendLine();
            sb.AppendLine("【對話至今】");
            var lines = messages.Take(messages.Count - 1)
                .Select(m => $"{(m.Role == "assistant" ? "AI" : "使用者")}：{m.Content}").ToList();
            var first = lines.Count;
            for (var used = 0; first > 0; first--)
            {
                used += PromptBudget.EstimateTokens(lines[first - 1]);
                if (used > HistoryMaxTokens) break;
            }
            if (first > 0) sb.AppendLine("（較早的對話已省略）");
            foreach (var line in lines.Skip(first)) sb.AppendLine(line);
        }

        sb.AppendLine();
        sb.AppendLine($"【新問題】{messages[^1].Content}");
        // 尾端語言強化（S7）：對話輪數愈多，攤平後的 prompt 愈長，system prompt 尾端規範
        // 被稀釋的風險愈高——在 user prompt 真正的最後一行重申一次
        sb.AppendLine(PromptGuidelines.LanguageReminder);

        return sb.ToString();
    }

    /// <summary>將文字截到估計不超過 maxTokens，保留開頭、從尾端截斷；二分搜尋找最長符合的前綴</summary>
    public static string TruncateToBudget(string text, int maxTokens)
    {
        if (PromptBudget.EstimateTokens(text) <= maxTokens) return text;

        int lo = 0, hi = text.Length;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (PromptBudget.EstimateTokens(text[..mid]) <= maxTokens) lo = mid;
            else hi = mid - 1;
        }
        return TextTruncation.SafeCut(text, lo);
    }
}
