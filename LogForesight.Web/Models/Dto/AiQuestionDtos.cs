using System.ComponentModel.DataAnnotations;

namespace LogForesight.Web.Models.Dto;

/// <summary>問 AI 的一題。伺服器只信任「問了什麼、在哪一頁、當下的條件」，資料一律由伺服器依本人權限重取。</summary>
public class AskAiRequest
{
    /// <summary>前端產生的題號：送出後還沒收到回應就換頁，下一頁用它接著查。沒帶時由伺服器產生</summary>
    [RegularExpression("^[0-9a-f]{32}$", ErrorMessage = "題號格式不正確。")]
    public string? Id { get; set; }

    /// <summary>見 <see cref="AiQuestionModes"/></summary>
    [StringLength(16)]
    public string Mode { get; set; } = string.Empty;

    /// <summary>頁面代號，與 <c>wwwroot/js/pages</c> 的檔名相同（record-detail、records…）；說明書以它優先選對應章節</summary>
    [StringLength(40)]
    public string Page { get; set; } = string.Empty;

    /// <summary>頁面當下的條件，查詢字串格式、不含問號，參數名與該頁的查詢端點相同</summary>
    [StringLength(4000)]
    public string Query { get; set; } = string.Empty;

    /// <summary>每日分析：使用者明確指定的焦點問題鍵</summary>
    [MaxLength(50)]
    public List<string>? FocusKeys { get; set; }

    /// <summary>同一串對話的完整歷史，最後一則是這次的問題</summary>
    [MaxLength(20)]
    public List<ChatMessageDto> Messages { get; set; } = new();
}

public static class AiQuestionModes
{
    /// <summary>問這頁</summary>
    public const string Page = "page";
    /// <summary>問操作</summary>
    public const string Manual = "manual";
    /// <summary>找資料（一句話帶出篩選條件）</summary>
    public const string Find = "find";
}

/// <summary>一題的進度。送出與查進度回同一個形狀。</summary>
public class AiQuestionDto
{
    public string Id { get; set; } = string.Empty;

    /// <summary>見 <see cref="AiQuestionStates"/></summary>
    public string State { get; set; } = string.Empty;

    /// <summary>排隊中時排在第幾位（1 起算）；其他狀態為 0</summary>
    public int Position { get; set; }

    /// <summary>state＝done 時有值</summary>
    public AiAnswerDto? Answer { get; set; }

    /// <summary>state＝failed 時給使用者看的原因</summary>
    public string? Message { get; set; }
}

public static class AiQuestionStates
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Done = "done";
    public const string Failed = "failed";
}

public class AiAnswerDto
{
    /// <summary>AI 的回答（Markdown），前端只走 markdown-lite 呈現；找資料沒有文字，結果都在 <see cref="Find"/></summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>回答碰到長度上限被切斷</summary>
    public bool Truncated { get; set; }

    /// <summary>交給 AI 的資料清單，由伺服器列出、與 AI 的文字無關</summary>
    public List<AiBasisItemDto> Basis { get; set; } = new();

    /// <summary>問操作：提供給 AI 的說明書章節，都是提問者看得到的</summary>
    public List<AiChapterDto> Chapters { get; set; } = new();

    /// <summary>問這頁：這頁沒有的資料可以去看的頁面，由伺服器列出、與 AI 的文字無關</summary>
    public List<AiPageLinkDto> Elsewhere { get; set; } = new();

    /// <summary>每日分析：這輪採用的焦點與來源（見 ChatFocusResolver）</summary>
    public List<AiChatFocusItemDto>? Focus { get; set; }
    public string? FocusSource { get; set; }

    /// <summary>每日分析：這輪另外取回的現場事件數；沒有取則為 null</summary>
    public int? FetchedLogCount { get; set; }

    /// <summary>找資料：帶出的篩選條件；其他問法為 null</summary>
    public AiFindDto? Find { get; set; }
}

public class AiPageLinkDto
{
    /// <summary>選單上的頁面名稱</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>站內路徑（<c>/records</c>），前端經 <c>appUrl</c> 補上站台前綴</summary>
    public string Path { get; set; } = string.Empty;
}

public class AiChapterDto
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
}

/// <summary>找資料的結果。條件一律以該頁的網址查詢字串表示，本頁套用、還原與跨頁開啟共用同一種格式。</summary>
public class AiFindDto
{
    /// <summary>目標頁代號：records（問題查詢）或 audit（稽核紀錄）</summary>
    public string Page { get; set; } = string.Empty;

    /// <summary>接在該頁網址問號後面的查詢字串，是一組完整條件；null＝沒有可套用的條件，或要先從 <see cref="Choices"/> 選一個</summary>
    public string? Query { get; set; }

    /// <summary>已帶入的條件，含沒提到而採用的預設；等使用者選的那個名稱不在裡面</summary>
    public List<AiFindConditionDto> Applied { get; set; } = new();

    /// <summary>略過了什麼、自動調整了什麼</summary>
    public List<string> Notes { get; set; } = new();

    /// <summary>要使用者選的是哪個條件，例如「主機」；沒有要選時為 null</summary>
    public string? ChoiceLabel { get; set; }

    /// <summary>為什麼要選，例如「符合「WEB」的主機有 3 台，請選一個。」</summary>
    public string? ChoiceNote { get; set; }

    /// <summary>名稱符合多個時的選項；主機與群組最後一個是「全部」</summary>
    public List<AiFindChoiceDto> Choices { get; set; } = new();
}

public class AiFindConditionDto
{
    public string Label { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;

    /// <summary>句子沒提到，採用該頁預設</summary>
    public bool IsDefault { get; set; }
}

public class AiFindChoiceDto
{
    public string Label { get; set; } = string.Empty;

    /// <summary>選這個時的完整查詢字串，用法同 <see cref="AiFindDto.Query"/></summary>
    public string Query { get; set; } = string.Empty;
}

/// <summary>依據的一項，例如「高風險日｜12」</summary>
public class AiBasisItemDto
{
    public string Label { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
}

/// <summary>每日分析：對話的一個焦點問題</summary>
public class AiChatFocusItemDto
{
    public string IssueKey { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
}
