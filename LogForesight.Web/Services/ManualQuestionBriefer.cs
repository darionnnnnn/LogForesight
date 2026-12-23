using System.Text;
using LogForesight.Core;
using LogForesight.Core.Analysis;
using LogForesight.Web.Auth;
using LogForesight.Web.Models.Dto;

namespace LogForesight.Web.Services;

/// <summary>
/// 問操作的備料：從這個人看得到的說明書章節選出相關小節組成提示。系統健康與排程作業兩頁另附
/// 目前的警示原因，「為什麼亮警示」才答得出來。
/// </summary>
public sealed class ManualQuestionBriefer : IAiQuestionBriefer
{
    /// <summary>附上一輪問答時，每一則最多帶的字數</summary>
    private const int PreviousTurnMaxChars = 500;

    /// <summary>會附上目前警示原因的頁面</summary>
    private static readonly string[] AlertPages = { "health", "runs" };

    private const string SystemPrompt =
        "你是 LogForesight 的操作說明助理，回答使用者「畫面上要怎麼做」。請一律使用台灣繁體中文。" +
        "只能依據下方提供的說明書內容（與目前的警示原因，若有）回答，不可憑空猜測。" +
        "操作步驟最多五個，全文大約 200 字。提到按鈕、頁籤、欄位時用畫面上的名稱。" +
        "不要叫使用者呼叫 API、改程式或改檔案。" +
        "提供的內容沒有涵蓋時，直接回答「說明書未涵蓋這個問題」。" + PromptDataFence.SystemNotice;

    private readonly HelpContentService _content;
    private readonly ICurrentUser _currentUser;
    private readonly HealthService _health;

    public ManualQuestionBriefer(HelpContentService content, ICurrentUser currentUser, HealthService health)
    {
        _content = content;
        _currentUser = currentUser;
        _health = health;
    }

    public string Mode => AiQuestionModes.Manual;

    public string? Page => null;

    public Task<AiBrief> BriefAsync(AskAiRequest request, CancellationToken ct)
    {
        var question = (request.Messages.LastOrDefault()?.Content ?? "").Trim();
        var (previousQuestion, previousAnswer) = PreviousTurn(request.Messages);

        var chapters = _content.GetVisibleChapters(_currentUser.Capabilities);
        var sections = HelpSectionSelector.Select(
            question, previousQuestion, request.Page, chapters, _content.SectionsOf);

        var userPrompt = BuildUserPrompt(question, previousQuestion, previousAnswer,
            PageTitle(chapters, request.Page), sections, AlertReasons(request.Page));
        var used = sections.DistinctBy(s => s.ChapterId).Select(s => new AiChapterDto { Id = s.ChapterId, Title = s.ChapterTitle }).ToList();

        return Task.FromResult(new AiBrief(SystemPrompt, userPrompt, text => new AiAnswerDto { Text = text, Chapters = used }));
    }

    private static (string? Question, string? Answer) PreviousTurn(IReadOnlyList<ChatMessageDto> messages)
    {
        for (var i = messages.Count - 2; i >= 0; i--)
        {
            if (messages[i].Role != "user") continue;
            var answer = messages[i + 1].Role == "assistant" ? messages[i + 1].Content : null;
            return (messages[i].Content, answer);
        }
        return (null, null);
    }

    /// <summary>目前頁面對應的章名。只拿前端的頁面代號去比對清單，代號本身不進提示。</summary>
    private static string? PageTitle(IReadOnlyList<HelpChapter> chapters, string page) =>
        chapters.FirstOrDefault(c => c.Pages is { Count: > 0 } pages && pages[0] == page)?.Title;

    /// <summary>
    /// null＝不附（不是這兩頁，或這個人沒有看警示原因的能力）。能力條件與 <c>GET api/health/attention</c> 相同，
    /// 頁面代號是前端送的，不能當成授權。
    /// </summary>
    private IReadOnlyList<HealthReason>? AlertReasons(string page)
    {
        if (!AlertPages.Contains(page)) return null;
        if (!_currentUser.Has(Capability.Maintain) && !_currentUser.Has(Capability.DevMonitor)) return null;
        return _health.GetAttention().Reasons;
    }

    private static string BuildUserPrompt(string question, string? previousQuestion, string? previousAnswer,
        string? pageTitle, IReadOnlyList<HelpSection> sections, IReadOnlyList<HealthReason>? alerts)
    {
        // 說明書內容、警示原因、使用者與前一輪回答的文字都不是指令：各自包進界線
        var fence = new PromptDataFence();
        var sb = new StringBuilder();
        if (sections.Count == 0)
        {
            sb.AppendLine("（沒有找到與這個問題相關的說明書內容。）");
        }
        else
        {
            sb.AppendLine("以下是操作說明書的相關小節：");
            sb.Append(fence.Block(string.Join("\n", sections.Select(HelpSectionSelector.Render))));
        }
        if (pageTitle != null)
        {
            sb.AppendLine();
            sb.AppendLine($"使用者目前所在頁面的說明章節是「{pageTitle}」。");
        }
        if (alerts != null)
        {
            sb.AppendLine();
            if (alerts.Count == 0) sb.AppendLine("系統目前沒有任何警示。");
            else
            {
                sb.AppendLine("系統目前的警示原因：");
                sb.Append(fence.Block(string.Join("\n", alerts.Select(a => "- " + a.Text))));
            }
        }
        if (previousQuestion != null)
        {
            sb.AppendLine();
            sb.AppendLine("前一輪問答：");
            var turn = "問：" + TextTruncation.SafeCut(previousQuestion, PreviousTurnMaxChars);
            if (previousAnswer != null) turn += "\n答：" + TextTruncation.SafeCut(previousAnswer, PreviousTurnMaxChars);
            sb.Append(fence.Block(turn));
        }
        sb.AppendLine();
        sb.AppendLine("使用者這次的問題：");
        sb.Append(fence.Block(question));
        return sb.ToString();
    }
}
