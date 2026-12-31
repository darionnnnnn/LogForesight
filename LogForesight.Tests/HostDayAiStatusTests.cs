using LogForesight.Core.Analysis;
using LogForesight.Core.Models;
using LogForesight.Core.Service;
using Xunit;

namespace LogForesight.Tests;

/// <summary>一個主機日的 AI 狀態判定：由上往下、先符合先用，每一列的上一列與下一列都有邊界案例。</summary>
public class HostDayAiStatusTests
{
    // 風險、已分析、待補、詳情已清除、格式異常次數、存進資料庫的標題 → 代碼
    [Theory]
    [InlineData("中", false, true, false, 1, "標題", "retry")]
    [InlineData("中", false, true, false, 2, "標題", "retry")]
    [InlineData("中", false, true, false, 0, "標題", "pending")]
    [InlineData("低", false, true, false, 0, "標題", "pending")]       // 強制補跑的低風險日：待補優先於「不需要」
    [InlineData("低", false, true, false, 1, "標題", "retry")]
    [InlineData("高", true, false, false, 3, "標題", "abandoned")]     // 放棄的那天 AiAnalyzed 是 true，不得寫「完成」
    [InlineData("高", false, false, false, 3, "標題", "abandoned")]
    [InlineData("高", true, false, false, 2, "標題", "done")]          // 差一次就放棄的另一側：重試後成功
    [InlineData("低", true, false, false, 3, "標題", "abandoned")]
    [InlineData("高", true, false, false, 0, "標題", "done")]
    [InlineData("低", true, false, false, 0, "標題", "done")]          // 低風險但真的有 AI 摘要
    [InlineData("高", true, false, true, 0, "標題", "done")]           // 詳情清除後，已寫好的摘要仍算完成
    [InlineData("高", true, false, false, 0, "", "none")]              // 只有 PRTG 資料：AiAnalyzed 為 true 但沒有標題
    [InlineData("高", true, false, false, 0, "  ", "none")]
    [InlineData("高", true, false, false, 0, null, "none")]
    [InlineData("低", true, false, false, 0, "", "not-needed")]
    [InlineData("低", false, false, false, 0, "今日狀況正常，無需處理", "not-needed")]
    [InlineData("低", false, false, true, 0, "標題", "not-needed")]
    [InlineData("中", false, false, false, 0, "標題", "none")]
    [InlineData("高", false, false, true, 0, "標題", "none")]
    [InlineData("高", false, true, true, 0, "標題", "none")]           // 待補但詳情已清除：補不了，不得寫待補
    [InlineData("高", false, true, true, 2, "標題", "none")]
    public void 每一種組合只有一個代碼(string risk, bool analyzed, bool pending, bool pruned, int degraded, string? headline, string expected)
    {
        Assert.Equal(expected, HostDayAiStatus.Of(risk, analyzed, pending, pruned, degraded, headline));
        Assert.Equal(expected, HostDayAiStatus.Of(new DailyAnalysisRecord
        {
            RiskLevel = risk, AiAnalyzed = analyzed, AiPending = pending, DetailPruned = pruned,
            AiDegradedAttempts = degraded, Headline = headline!
        }));
    }

    /// <summary>執行總表把推導後的狀態換回工作流的 AI 步驟，再讀既有的完成判斷；六個代碼都要有對應。</summary>
    [Theory]
    [InlineData("pending", WorkflowLegState.Waiting)]
    [InlineData("retry", WorkflowLegState.Waiting)]
    [InlineData("abandoned", WorkflowLegState.Failed)]
    [InlineData("done", WorkflowLegState.Succeeded)]
    [InlineData("not-needed", WorkflowLegState.Disabled)]
    [InlineData("none", WorkflowLegState.Disabled)]
    public void 代碼對照工作流的AI步驟(string code, WorkflowLegState expected) =>
        Assert.Equal(expected, HostDayAiStatus.ToLeg(code));

    /// <summary>查不到當天的分析紀錄時，由工作流的 AI 步驟反推。</summary>
    [Theory]
    [InlineData(WorkflowLegState.Succeeded, "done")]
    [InlineData(WorkflowLegState.Waiting, "pending")]
    [InlineData(WorkflowLegState.Running, "pending")]
    [InlineData(WorkflowLegState.Failed, "pending")]
    [InlineData(WorkflowLegState.Disabled, "none")]
    public void 沒有分析紀錄時由工作流反推(WorkflowLegState leg, string expected) =>
        Assert.Equal(expected, HostDayAiStatus.FromLeg(leg));
}
