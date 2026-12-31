using Xunit;

namespace LogForesight.Tests;

/// <summary>交辦總覽進行中清單：預設排序依狀態、併欄後資訊仍看得到的 production 行為。</summary>
public sealed class WorkOrdersListBehaviorTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        Assert.True(dir != null, "找不到 LogForesight.sln，無法定位專案根目錄");
        return dir!.FullName;
    }

    [NodeTheory]
    [InlineData("work-orders-list.behavior.mjs", "defaultSortFollowsStatus")]
    [InlineData("work-orders-list.behavior.mjs", "urlSortWins")]
    [InlineData("work-orders-list.behavior.mjs", "userChosenSortSurvivesStatusChange")]
    [InlineData("work-orders-list.behavior.mjs", "sortChangeIsRememberedBeforeReload")]
    [InlineData("work-orders-list.behavior.mjs", "closedFilterShowsUnusualReason")]
    [InlineData("work-orders-list.behavior.mjs", "mergedColumnsAreGone")]
    [InlineData("work-orders-list.behavior.mjs", "overdueShowsInDueDate")]
    [InlineData("work-orders-list.behavior.mjs", "unreadReplyShowsInUnreplied")]
    [InlineData("work-orders-list.behavior.mjs", "lastAppendedShowsInMembers")]
    [InlineData("work-orders-list.behavior.mjs", "exceptionalStatesStayVisibleWithoutStatusColumn")]
    [InlineData("work-orders-list.behavior.mjs", "escalatedCountSaysStillEscalated")]
    public void 交辦清單的production行為(string scriptName, string caseName)
    {
        var scriptDir = Path.Combine(FindRepoRoot(), "LogForesight.Tests", "JsBehavior");
        var script = Path.Combine(scriptDir, scriptName);
        Assert.True(File.Exists(script), $"找不到行為測試腳本: {script}");
        var r = NodeRuntime.RunOrFail(
            new[] { script, caseName }, scriptDir,
            timeout: TimeSpan.FromSeconds(60), label: caseName);
        Assert.True(r.ExitCode == 0, $"行為案例失敗：{caseName}{Environment.NewLine}{r.Stdout}{r.Stderr}");
        Assert.Contains($"PASS {caseName}", r.Stdout);
    }
}
