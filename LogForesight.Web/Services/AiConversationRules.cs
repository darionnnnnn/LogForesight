using LogForesight.Web.Models;
using LogForesight.Web.Models.Dto;

namespace LogForesight.Web.Services;

/// <summary>
/// 對話輪數上限、角色交錯、單則長度的唯一判定——client 端的限制只是 UX，
/// 真正的防線在這裡（例如用 curl 直接打端點跳過前端）。
/// </summary>
public static class AiConversationRules
{
    private const int MaxTurns = 10;
    private const int MaxUserMessageChars = 500;
    private const int MaxAssistantMessageChars = 1500;

    public static void Validate(List<ChatMessageDto> messages)
    {
        if (messages.Count == 0 || messages.Any(m => m is null)) throw DomainException.Validation("對話內容不可為空。");

        var userTurns = messages.Count(m => m.Role == "user");
        if (userTurns > MaxTurns) throw DomainException.Validation("對話已達 10 輪上限，請清除重來。");

        if (messages[^1].Role != "user") throw DomainException.Validation("對話格式錯誤：最後一則必須是使用者訊息。");

        for (int i = 0; i < messages.Count; i++)
        {
            var expectedRole = i % 2 == 0 ? "user" : "assistant";
            if (messages[i].Role != expectedRole)
                throw DomainException.Validation("對話格式錯誤：角色必須依使用者／AI 交替。");

            var maxLen = messages[i].Role == "user" ? MaxUserMessageChars : MaxAssistantMessageChars;
            if (string.IsNullOrWhiteSpace(messages[i].Content) || messages[i].Content.Length > maxLen)
                throw DomainException.Validation($"對話格式錯誤：訊息內容不可為空，且不可超過 {maxLen} 字。");
        }
    }
}
