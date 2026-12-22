using Xunit;

namespace LogForesight.Tests;

/// <summary>交辦單頁：處理歷程先列最近 10 筆、觀察中成員的再發生文字的 production 行為。</summary>
public sealed class WorkOrderHistoryBehaviorTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        Assert.True(dir != null, "找不到 LogForesight.sln，無法定位專案根目錄");
        return dir!.FullName;
    }

    [NodeTheory]
    [InlineData("work-order-history.behavior.mjs", "noHistoryHasNoButton")]
    [InlineData("work-order-history.behavior.mjs", "tenAreAllShown")]
    [InlineData("work-order-history.behavior.mjs", "elevenShowsLatestTenThenAll")]
    [InlineData("work-order-history.behavior.mjs", "printShowsEverythingOnlyInPrint")]
    public void 交辦單歷程的production行為(string scriptName, string caseName)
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
