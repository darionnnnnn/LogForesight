using Xunit;

namespace LogForesight.Tests;

/// <summary>問題查詢與稽核頁「以查詢字串整組套用條件」、稽核頁條件寫回網址的 production 行為。</summary>
public sealed class ApplyConditionsBehaviorTests
{
    [NodeTheory]
    [InlineData("findQueriesBecomeThePageUrl")]
    [InlineData("recordsSecondApplyLeavesNothingBehind")]
    [InlineData("recordsRestoreGivesIdenticalUrl")]
    [InlineData("recordsOverdueIsSentInDetailView")]
    [InlineData("recordsLateHostNamesDoNotLeakIntoNextApply")]
    [InlineData("recordsHostConditionCountsBeforeNamesArrive")]
    [InlineData("recordsKeepsHostsWithoutNames")]
    [InlineData("recordsOpensMoreFiltersWhenApplied")]
    [InlineData("auditApplyShowsHiddenActions")]
    [InlineData("auditSecondApplyLeavesNothingBehind")]
    [InlineData("auditTellsAssistantTheNewConditions")]
    [InlineData("auditReloadKeepsConditions")]
    [InlineData("auditReloadKeepsUnlimitedDates")]
    [InlineData("auditAccountCanBeClearedAndListsInactive")]
    [InlineData("auditKeepsAccountWhenListUnavailable")]
    public void 整組套用條件(string caseName)
    {
        var scriptDir = Path.Combine(ConvergenceScan.FindRepoRoot(), "LogForesight.Tests", "JsBehavior");
        var r = NodeRuntime.RunOrFail(
            new[] { Path.Combine(scriptDir, "apply-conditions.behavior.mjs"), caseName }, scriptDir,
            timeout: TimeSpan.FromSeconds(60), label: caseName);
        Assert.True(r.ExitCode == 0, $"行為案例失敗：{caseName}{Environment.NewLine}{r.Stdout}{r.Stderr}");
        Assert.Contains($"PASS {caseName}", r.Stdout);
    }
}
