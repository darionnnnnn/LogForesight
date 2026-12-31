using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 「先看重點」的前端行為：頁頂告示只留一則、主機詳情的重點問題先列前幾個。
/// </summary>
public class FocusFirstBehaviorTests
{
    [NodeTheory]
    [InlineData("layout-alerts.behavior.mjs", "noAlertNoButton")]
    [InlineData("layout-alerts.behavior.mjs", "oneAlertNoButton")]
    [InlineData("layout-alerts.behavior.mjs", "twoAlertsKeepTheImportantOne")]
    [InlineData("layout-alerts.behavior.mjs", "returnToSetupStaysVisibleBesideMoreImportantAlerts")]
    [InlineData("layout-alerts.behavior.mjs", "fourAlertsExpandShowsAllAndSurvivesRerender")]
    [InlineData("layout-alerts.behavior.mjs", "setupGuideOnlyOnDashboard")]
    [InlineData("layout-alerts.behavior.mjs", "returnToWizardOnTargetPage")]
    [InlineData("layout-alerts.behavior.mjs", "skippedStepsHintDoesNotSayDone")]
    [InlineData("host-detail-issues.behavior.mjs", "nineShowsAll")]
    [InlineData("host-detail-issues.behavior.mjs", "tenShowsAll")]
    [InlineData("host-detail-issues.behavior.mjs", "elevenShowsTenAndButton")]
    [InlineData("host-detail-issues.behavior.mjs", "sortTakesNewFirstTen")]
    [InlineData("host-detail-issues.behavior.mjs", "showAllStaysAfterSort")]
    public void 前端行為(string scriptName, string caseName)
    {
        var scriptDir = Path.Combine(FindRepoRoot(), "LogForesight.Tests", "JsBehavior");
        var r = NodeRuntime.RunOrFail(
            new[] { Path.Combine(scriptDir, scriptName), caseName }, scriptDir,
            timeout: TimeSpan.FromSeconds(60), label: caseName);
        Assert.True(r.ExitCode == 0, $"行為案例失敗：{caseName}{Environment.NewLine}{r.Stdout}{r.Stderr}");
        Assert.Contains($"PASS {caseName}", r.Stdout);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("找不到專案根目錄");
    }
}
