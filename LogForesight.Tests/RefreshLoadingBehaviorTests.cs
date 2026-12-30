using Xunit;

namespace LogForesight.Tests;

/// <summary>重查時留著舊內容、失敗時一起清（core/ui.js 的 renderLoading／guardLoad）。實際執行 production 模組。</summary>
public class RefreshLoadingBehaviorTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln")))
        {
            dir = dir.Parent;
        }

        Assert.True(dir != null, "找不到 LogForesight.sln，無法定位專案根目錄");
        return dir!.FullName;
    }

    [NodeTheory]
    [InlineData("refreshKeepsOldContentAndBlocksIt")]
    [InlineData("withoutRefreshOldContentIsReplaced")]
    [InlineData("firstLoadAndFailureShowSkeleton")]
    [InlineData("busyRangeCanBeWiderThanContainer")]
    [InlineData("lostFocusReturnsToList")]
    [InlineData("focusElsewhereIsNotStolen")]
    [InlineData("focusInClosingModalIsCheckedAfterItCloses")]
    [InlineData("staleFailureKeepsNewResult")]
    [InlineData("latestFailureClearsCountAndPager")]
    [InlineData("rapidDayChangesDrawOnlyLatest")]
    public void 重查與失敗的畫面行為(string caseName)
    {
        var scriptDir = Path.Combine(FindRepoRoot(), "LogForesight.Tests", "JsBehavior");
        var script = Path.Combine(scriptDir, "refresh-loading.behavior.mjs");
        Assert.True(File.Exists(script), $"找不到行為測試腳本: {script}");

        var r = NodeRuntime.RunOrFail(
            new[] { script, caseName }, scriptDir,
            timeout: TimeSpan.FromSeconds(60), label: caseName);

        Assert.True(r.ExitCode == 0, $"行為案例失敗：{caseName}{Environment.NewLine}{r.Stdout}{r.Stderr}");
        Assert.Contains($"PASS {caseName}", r.Stdout);
    }
}
