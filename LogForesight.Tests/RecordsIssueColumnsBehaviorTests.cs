using Xunit;

namespace LogForesight.Tests;

/// <summary>問題查詢「依問題」表的欄位整併、排序選單與「更多條件」的 production 行為。</summary>
public sealed class RecordsIssueColumnsBehaviorTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        Assert.True(dir != null, "找不到 LogForesight.sln，無法定位專案根目錄");
        return dir!.FullName;
    }

    [NodeTheory]
    [InlineData("sevenColumns")]
    [InlineData("hostCountCellKeepsSpreadWarning")]
    [InlineData("ownershipCellHasHandlersAndAssigned")]
    [InlineData("issueCellShowsCategory")]
    [InlineData("issueCellWithoutExplanationSaysNone")]
    [InlineData("listProgressAndCoverageWording")]
    [InlineData("evidenceLineHasMovedFields")]
    [InlineData("expandedRowStartsWithEvidenceLine")]
    [InlineData("csvKeepsMovedFields")]
    [InlineData("csvAiStateIsLastColumn")]
    [InlineData("sortMenuListsEverySort")]
    [InlineData("sortMenuAppliesAndReflects")]
    [InlineData("groupFilterCountsInMoreFilters")]
    public void 問題查詢依問題表的production行為(string caseName)
    {
        var scriptDir = Path.Combine(FindRepoRoot(), "LogForesight.Tests", "JsBehavior");
        var script = Path.Combine(scriptDir, "records-issue-columns.behavior.mjs");
        Assert.True(File.Exists(script), $"找不到行為測試腳本: {script}");

        var r = NodeRuntime.RunOrFail(new[] { script, caseName }, scriptDir, timeout: TimeSpan.FromSeconds(30), label: caseName);
        Assert.True(r.ExitCode == 0, $"行為案例失敗：{caseName}{Environment.NewLine}{r.Stdout}{r.Stderr}");
        Assert.Contains($"PASS {caseName}", r.Stdout);
    }
}
