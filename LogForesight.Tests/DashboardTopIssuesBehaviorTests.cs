using Xunit;

namespace LogForesight.Tests;

/// <summary>儀表板「重點問題」表的欄位與格子內容（<c>JsBehavior/dashboard-top-issues.behavior.mjs</c>）。</summary>
public class DashboardTopIssuesBehaviorTests
{
    [NodeTheory]
    [InlineData("columnsFitNarrowScreens")]
    [InlineData("hostCellShowsBaseline")]
    [InlineData("hostCellWithoutBaseline")]
    [InlineData("firstSeenPrefersFleet")]
    [InlineData("firstSeenWithoutFleet")]
    [InlineData("groupRiskCountsIssues")]
    [InlineData("scoreColumnHasHelp")]
    public void 重點問題表行為(string caseName)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var scriptDir = Path.Combine(dir!.FullName, "LogForesight.Tests", "JsBehavior");
        var r = NodeRuntime.RunOrFail(new[] { Path.Combine(scriptDir, "dashboard-top-issues.behavior.mjs"), caseName }, scriptDir, label: caseName);
        Assert.True(r.ExitCode == 0, $"行為案例失敗：{caseName}{Environment.NewLine}{r.Stdout}{r.Stderr}");
        Assert.Contains($"PASS {caseName}", r.Stdout);
    }
}
