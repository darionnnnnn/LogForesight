using Xunit;

namespace LogForesight.Tests;

/// <summary>校準數值匯出（prtg-calibration.js）：殘留判定卡的容量揭露列與判定查詢失敗時的錯誤區塊。</summary>
public class PrtgCalibrationBehaviorTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        Assert.True(dir != null, "找不到 LogForesight.sln，無法定位專案根目錄");
        return dir!.FullName;
    }

    [NodeTheory]
    [InlineData("disclosureHiddenWhenZero")]
    [InlineData("disclosureShownWhenNonZero")]
    [InlineData("errorBlockBelowToolbarAndClearedOnSuccess")]
    [InlineData("statusBadgeVariants")]
    public void 校準卡揭露與錯誤狀態(string caseName)
    {
        var scriptDir = Path.Combine(FindRepoRoot(), "LogForesight.Tests", "JsBehavior");
        var script = Path.Combine(scriptDir, "prtg-calibration.behavior.mjs");
        Assert.True(File.Exists(script), $"找不到行為測試腳本: {script}");

        var r = NodeRuntime.RunOrFail(new[] { script, caseName }, scriptDir, timeout: TimeSpan.FromSeconds(30), label: caseName);
        Assert.True(r.ExitCode == 0, $"行為案例失敗：{caseName}{Environment.NewLine}{r.Stdout}{r.Stderr}");
        Assert.Contains($"PASS {caseName}", r.Stdout);
    }
}
