using LogForesight.Web.Models.Dto;

namespace LogForesight.Web.Services;

/// <summary>
/// 備料：把一題變成要送給 AI 的提示。每一種問法一個實作，加新頁面只加實作。
/// 在使用者自己的請求內執行，授權與取數沿用畫面用的那一組服務；不碰排隊，也不呼叫 AI。
/// </summary>
public interface IAiQuestionBriefer
{
    /// <summary>見 <see cref="AiQuestionModes"/></summary>
    string Mode { get; }

    /// <summary>處理的頁面代號；null＝這個 Mode 的所有頁面都由它處理</summary>
    string? Page { get; }

    /// <summary>沒有權限、找不到資料、輸入不合法時擲既有的領域例外</summary>
    Task<AiBrief> BriefAsync(AskAiRequest request, CancellationToken ct);
}

/// <summary>
/// 組好的一題。<paramref name="ToAnswer"/> 把 AI 的文字變成回答，並帶上依據、焦點等資料；
/// 執行時使用者的請求早已結束，只能使用備料當下取好的純資料，不得碰 scoped 服務。
/// </summary>
public sealed record AiBrief(string SystemPrompt, string UserPrompt, Func<string, AiAnswerDto> ToAnswer)
{
    /// <summary>記錄檔用的名稱（提示超出預算等警告看得出是哪一種問法）；不影響行為</summary>
    public string Label { get; init; } = "ask-ai";
}
