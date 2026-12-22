using Xunit;

namespace LogForesight.Tests;

/// <summary>NetIQ 節流參數收合區的自動展開、問題負責與靜音頁分頁延後載入（netiq.js、issue-owners.js）。</summary>
public sealed class CollapsedSectionsBehaviorTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        Assert.True(dir != null, "找不到 LogForesight.sln，無法定位專案根目錄");
        return dir!.FullName;
    }

    [NodeTheory]
    [InlineData("netiqStartsCollapsed")]
    [InlineData("netiqHashToAdvancedFieldExpands")]
    [InlineData("netiqHashChangeExpandsOnlyForAdvancedField")]
    [InlineData("netiqNativeInvalidExpands")]
    [InlineData("netiqSubmitValidationExpands")]
    [InlineData("issueOwnersSummaryLoadsOnlyWhenTabShown")]
    public void 收合區與分頁的production行為(string caseName)
    {
        var scriptDir = Path.Combine(FindRepoRoot(), "LogForesight.Tests", "JsBehavior");
        var script = Path.Combine(scriptDir, "collapsed-sections.behavior.mjs");
        Assert.True(File.Exists(script), $"找不到行為測試腳本: {script}");
        var r = NodeRuntime.RunOrFail(
            new[] { script, caseName }, scriptDir,
            timeout: TimeSpan.FromSeconds(60), label: caseName);
        Assert.True(r.ExitCode == 0, $"行為案例失敗：{caseName}{Environment.NewLine}{r.Stdout}{r.Stderr}");
        Assert.Contains($"PASS {caseName}", r.Stdout);
    }
}
