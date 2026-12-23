using System.Text;
using System.Text.RegularExpressions;
using LogForesight.Core.Analysis;

namespace LogForesight.Web.Services;

/// <summary>說明書的一個小節（AI 版內容依 Markdown 標題切出）。<paramref name="Text"/> 含標題行。</summary>
public sealed record HelpSection(string ChapterId, string ChapterTitle, string Heading, string Text);

/// <summary>
/// 問操作的選段：以小節為單位，依問題的相關度排序、裝到總量上限為止。目前頁面對應的章節優先，
/// 所以「這頁怎麼用」這種沒有任何關鍵字的問題也拿得到該頁的說明。
/// 純靜態、只吃傳入的章節清單——呼叫端先依能力過濾，看不到的章節不會進到這裡。
/// </summary>
public static class HelpSectionSelector
{
    /// <summary>選入提示的小節總量上限（估算 token）</summary>
    public const int TokenBudget = 5000;

    // 相關度：內文以 BM25 計分，標題、章名、章節關鍵字命中另加；單一中文字的命中權重較低，
    // 用來接住口語與文件用詞只差半個詞的情形（「併起來」與「合併」）。數值由固定的問句集校準。
    private const double K1 = 1.2;
    private const double B = 0.5;
    private const double HeadingWeight = 2.0;
    private const double ChapterTitleWeight = 0.5;
    private const double KeywordWeight = 0.3;
    private const double CharHeadingWeight = 0.7;
    private const double CharBodyWeight = 0.5;
    private const double PreviousQuestionWeight = 0.5;

    // 目前頁面的加權：這一頁是章節的主要頁面（pages 第一項）時加得多，只是附帶提到時加得少
    private const double MainPageFactor = 2.0;
    private const double MainPageBase = 6.0;
    private const double OtherPageFactor = 1.3;
    private const double OtherPageBase = 1.0;

    /// <summary>問句裡不帶主題的虛詞：切詞前先換成空白，避免湊出沒有意義的雙字詞</summary>
    private static readonly string[] Fillers =
    {
        "是做什麼的", "怎麼用", "為什麼", "怎麼辦", "怎麼", "什麼", "怎樣", "如何", "哪裡", "哪邊", "可不可以", "可以", "要在", "請問",
        "這一頁", "這頁", "這裡", "這個", "那個", "意思", "一下", "到底", "有些", "嗎", "呢", "啊", "吧", "的", "我", "了"
    };

    private static readonly Regex HeadingLine = new(@"^#{1,4}\s+(.*)$", RegexOptions.Compiled);

    public static IReadOnlyList<HelpSection> Split(HelpChapter chapter)
    {
        var sections = new List<HelpSection>();
        var heading = chapter.Title;
        var lines = new List<string>();
        var hasBody = false;
        var inFence = false;

        void Flush()
        {
            if (hasBody)
                sections.Add(new HelpSection(chapter.Id, chapter.Title, heading, string.Join('\n', lines).Trim()));
            lines.Clear();
            hasBody = false;
        }

        foreach (var line in chapter.ContentForAi.Replace("\r\n", "\n").Split('\n'))
        {
            if (line.StartsWith("```", StringComparison.Ordinal)) inFence = !inFence;
            var match = inFence ? Match.Empty : HeadingLine.Match(line);
            if (match.Success)
            {
                Flush();
                heading = match.Groups[1].Value.Trim();
                lines.Add(line);
                continue;
            }
            lines.Add(line);
            if (!string.IsNullOrWhiteSpace(line)) hasBody = true;
        }
        Flush();
        return sections;
    }

    private sealed class Indexed
    {
        public required HelpSection Section { get; init; }
        public required HelpChapter Chapter { get; init; }
        public required Dictionary<string, int> Body { get; init; }
        public required int Length { get; init; }
        public required HashSet<string> Heading { get; init; }
        public required HashSet<string> Title { get; init; }
        public required HashSet<string> Keywords { get; init; }
    }

    /// <summary>
    /// 依相關度排序後裝到 <paramref name="tokenBudget"/> 為止（裝不下的小節跳過、繼續試下一個）。
    /// <paramref name="previousQuestion"/> 讓「那第二步呢」這種追問沿用上一題的主題。
    /// </summary>
    public static IReadOnlyList<HelpSection> Select(string question, string? previousQuestion, string? page,
        IReadOnlyList<HelpChapter> chapters, Func<HelpChapter, IReadOnlyList<HelpSection>> sectionsOf,
        int tokenBudget = TokenBudget)
    {
        var index = chapters.SelectMany(c => sectionsOf(c).Select(s => Index(c, s))).ToList();
        if (index.Count == 0) return Array.Empty<HelpSection>();

        var scores = Score(question, index);
        if (!string.IsNullOrWhiteSpace(previousQuestion))
        {
            var previous = Score(previousQuestion, index);
            for (var i = 0; i < scores.Length; i++) scores[i] += previous[i] * PreviousQuestionWeight;
        }

        for (var i = 0; i < scores.Length; i++)
        {
            var pages = index[i].Chapter.Pages;
            if (string.IsNullOrEmpty(page) || pages == null || !pages.Contains(page)) continue;
            scores[i] = pages[0] == page
                ? scores[i] * MainPageFactor + MainPageBase
                : scores[i] * OtherPageFactor + OtherPageBase;
        }

        var selected = new List<HelpSection>();
        var used = 0;
        // 排序是穩定的：同分時照章節與小節在說明書裡的順序
        foreach (var i in Enumerable.Range(0, scores.Length).Where(i => scores[i] > 0).OrderByDescending(i => scores[i]))
        {
            var tokens = EstimateTokens(index[i].Section);
            if (used + tokens > tokenBudget) continue;
            selected.Add(index[i].Section);
            used += tokens;
        }
        return selected;
    }

    /// <summary>小節放進提示時的估算量（含章名那一行）</summary>
    public static int EstimateTokens(HelpSection section) =>
        PromptBudget.EstimateTokens(Render(section));

    /// <summary>小節在提示裡的樣子</summary>
    public static string Render(HelpSection section) => $"【{section.ChapterTitle}】\n{section.Text}\n";

    private static Indexed Index(HelpChapter chapter, HelpSection section)
    {
        var body = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var length = 0;
        foreach (var token in Tokens(section.Text))
        {
            body[token] = body.GetValueOrDefault(token) + 1;
            length++;
        }
        // 單一中文字也進同一張表（與雙字詞不會撞鍵），只供低權重比對
        foreach (var ch in section.Text.Where(IsCjk)) body.TryAdd(ch.ToString(), 1);

        var heading = Tokens(section.Heading).ToHashSet(StringComparer.OrdinalIgnoreCase);
        heading.UnionWith(section.Heading.Where(IsCjk).Select(c => c.ToString()));
        return new Indexed
        {
            Section = section,
            Chapter = chapter,
            Body = body,
            Length = length,
            Heading = heading,
            Title = Tokens(chapter.Title).ToHashSet(StringComparer.OrdinalIgnoreCase),
            Keywords = chapter.Keywords.SelectMany(Tokens).ToHashSet(StringComparer.OrdinalIgnoreCase)
        };
    }

    private static double[] Score(string question, List<Indexed> index)
    {
        var text = Fillers.Aggregate(question ?? "", (current, filler) => current.Replace(filler, " "));
        var words = Tokens(text).Where(t => t.Length > 1 || !IsCjk(t[0])).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var chars = text.Where(IsCjk).Select(c => c.ToString()).ToHashSet();
        var averageLength = Math.Max(1.0, index.Average(x => x.Length));

        double Idf(string token)
        {
            var count = index.Count(x => x.Body.ContainsKey(token));
            return Math.Log(1 + (index.Count - count + 0.5) / (count + 0.5));
        }

        var scores = new double[index.Count];
        foreach (var token in words)
        {
            var idf = Idf(token);
            for (var i = 0; i < index.Count; i++)
            {
                var x = index[i];
                var tf = x.Body.GetValueOrDefault(token);
                if (tf > 0) scores[i] += idf * tf * (K1 + 1) / (tf + K1 * (1 - B + B * x.Length / averageLength));
                if (x.Heading.Contains(token)) scores[i] += idf * HeadingWeight;
                if (x.Title.Contains(token)) scores[i] += idf * ChapterTitleWeight;
                if (x.Keywords.Contains(token)) scores[i] += idf * KeywordWeight;
            }
        }
        foreach (var ch in chars)
        {
            var idf = Idf(ch);
            for (var i = 0; i < index.Count; i++)
            {
                if (index[i].Heading.Contains(ch)) scores[i] += idf * CharHeadingWeight;
                if (index[i].Body.ContainsKey(ch)) scores[i] += idf * CharBodyWeight;
            }
        }
        return scores;
    }

    private static bool IsCjk(char c) =>
        (c >= 0x4E00 && c <= 0x9FFF) || (c >= 0x3400 && c <= 0x4DBF) || (c >= 0xF900 && c <= 0xFAFF);

    /// <summary>
    /// 中文以雙字元 bigram 切詞（"風險等級" → "風險"／"險等"／"等級"），英文／數字以連續字母數字為一個詞、
    /// 標點與空白斷詞；落單的一個中文字自成一詞。重複的詞照出現次數回傳。
    /// </summary>
    internal static IEnumerable<string> Tokens(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) yield break;

        var run = new StringBuilder();
        var cjk = false;
        foreach (var ch in text + " ")
        {
            var isCjk = IsCjk(ch);
            var isWord = !isCjk && char.IsLetterOrDigit(ch);
            if (run.Length > 0 && (cjk ? !isCjk : !isWord))
            {
                var value = run.ToString();
                run.Clear();
                if (!cjk || value.Length == 1) yield return value.ToLowerInvariant();
                else
                {
                    for (var i = 0; i + 1 < value.Length; i++) yield return value.Substring(i, 2);
                }
            }
            if (isCjk || isWord)
            {
                run.Append(ch);
                cjk = isCjk;
            }
        }
    }
}
