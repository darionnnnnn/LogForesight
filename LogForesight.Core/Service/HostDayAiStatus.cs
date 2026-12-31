using LogForesight.Core.Analysis;
using LogForesight.Core.Models;

namespace LogForesight.Core.Service;

/// <summary>
/// 一個主機日的 AI 狀態，全站唯一判定：只看分析紀錄。清單、詳情、主機彙總、儀表板與執行總表都由這裡算出代碼，前端不自己推。
/// </summary>
public static class HostDayAiStatus
{
    public const string Retry = "retry";
    public const string Pending = "pending";
    public const string Abandoned = "abandoned";
    public const string Done = "done";
    public const string NotNeeded = "not-needed";
    public const string None = "none";

    /// <summary>由上往下，先符合先用。</summary>
    /// <param name="storedHeadline">資料庫裡的原始標題（讀取端把空白換成最重的問題之前）：
    /// 只有 PRTG 資料的主機日沒送過 AI，但 AI 已分析旗標是 true，要靠空白標題分出來。</param>
    public static string Of(string? riskLevel, bool aiAnalyzed, bool aiPending, bool detailPruned, int degradedAttempts, string? storedHeadline)
    {
        if (aiPending && !detailPruned) return degradedAttempts > 0 ? Retry : Pending;
        if (AiDegradation.IsAbandoned(degradedAttempts)) return Abandoned;
        if (aiAnalyzed && !string.IsNullOrWhiteSpace(storedHeadline)) return Done;
        return riskLevel == RiskLevels.Low ? NotNeeded : None;
    }

    public static string Of(DailyAnalysisRecord record) => Of(record.RiskLevel,
        record.PrunedAiColumns?.AiAnalyzed ?? record.AiAnalyzed, record.AiPending, record.DetailPruned,
        record.AiDegradedAttempts, record.PrunedAiColumns?.Headline ?? record.Headline);

    /// <summary>詢問 AI 的備料要寫的那一行：只有 AI 還沒做完或已放棄時有，其他回 null。</summary>
    public static string? UnfinishedNote(string? code, int degradedAttempts) => code switch
    {
        Pending => "AI 摘要：待補",
        Retry => $"AI 摘要：待補（第 {degradedAttempts} 次格式異常）",
        Abandoned => $"AI 摘要：已放棄（連續 {AiDegradation.MaxAttempts} 次格式異常）",
        _ => null
    };

    /// <summary>代碼換回工作流的 AI 步驟，讓整體是否做完、是否需注意沿用工作流既有的判斷。</summary>
    public static WorkflowLegState ToLeg(string code) => code switch
    {
        Pending or Retry => WorkflowLegState.Waiting,
        Abandoned => WorkflowLegState.Failed,
        Done => WorkflowLegState.Succeeded,
        _ => WorkflowLegState.Disabled
    };

    /// <summary>查不到當天的分析紀錄時，由工作流的 AI 步驟反推。呼叫失敗算待補：背景補跑會再試。</summary>
    public static string FromLeg(WorkflowLegState leg) => leg switch
    {
        WorkflowLegState.Succeeded => Done,
        WorkflowLegState.Waiting or WorkflowLegState.Running or WorkflowLegState.Failed => Pending,
        _ => None
    };
}
