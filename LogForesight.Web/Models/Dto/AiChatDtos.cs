using System.ComponentModel.DataAnnotations;

namespace LogForesight.Web.Models.Dto;

/// <summary>風險日詳情頁對話（R7 精簡版）的一則訊息</summary>
public class ChatMessageDto
{
    public string Role { get; set; } = string.Empty; // "user" | "assistant"
    public string Content { get; set; } = string.Empty;
}

/// <summary>處理說明「AI 整理」請求（回饋第 50 輪批次C-3）</summary>
public class TidyNoteRequest
{
    [StringLength(4000)]
    public string Text { get; set; } = string.Empty;

    [StringLength(300)]
    public string? IssueLabel { get; set; }

    public int? HostCount { get; set; }
}

/// <summary>處理說明「AI 整理」回應：一律 HTTP 200，由旗標區分結果</summary>
public class TidyNoteResponseDto
{
    public string? Text { get; set; }
    public bool Truncated { get; set; }
    public bool TooShort { get; set; }
    public bool Unavailable { get; set; }
    public bool Failed { get; set; }
}

public class AiStatusDto
{
    public bool Available { get; set; }

    /// <summary>目前設定的提供者不是本機端點——內容會送到外部 AI 服務</summary>
    public bool External { get; set; }

    /// <summary>AI 分析排程正在執行（互動請求可能較慢）</summary>
    public bool BatchBusy { get; set; }
}
