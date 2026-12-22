using Xunit;

namespace LogForesight.Tests;

/// <summary>手動改到已結案交辦單某一天的提示文字與連結。實際執行 production 函式（見 JsBehavior/closed-order-notice.behavior.mjs）。</summary>
public sealed class ClosedOrderNoticeBehaviorTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        Assert.True(dir != null, "找不到 LogForesight.sln，無法定位專案根目錄");
        return dir!.FullName;
    }

    [NodeTheory]
    [InlineData("sameDayTellsToUndoOnTheOrder")]
    [InlineData("pastDayTellsToAskAdmin")]
    [InlineData("unrelatedSaysNothing")]
    [InlineData("multipleOrdersAndPartiallyClosedOrder")]
    [InlineData("singleMarkToastCarriesNoticeAndLink")]
    [InlineData("batchMarkToastCarriesNoticeAndLink")]
    public void 已結案交辦單提示的production行為(string caseName)
    {
        var scriptDir = Path.Combine(FindRepoRoot(), "LogForesight.Tests", "JsBehavior");
        var script = Path.Combine(scriptDir, "closed-order-notice.behavior.mjs");
        Assert.True(File.Exists(script), $"找不到行為測試腳本: {script}");
        var r = NodeRuntime.RunOrFail(
            new[] { script, caseName }, scriptDir,
            timeout: TimeSpan.FromSeconds(60), label: caseName);
        Assert.True(r.ExitCode == 0, $"行為案例失敗：{caseName}{Environment.NewLine}{r.Stdout}{r.Stderr}");
        Assert.Contains($"PASS {caseName}", r.Stdout);
    }
}
