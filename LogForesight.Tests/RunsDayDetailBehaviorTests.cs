using Xunit;

namespace LogForesight.Tests;

/// <summary>執行總表展開某日（runs.js）：各日期獨立的排序與分頁狀態，以及主機表的狀態與處理進度。</summary>
public class RunsDayDetailBehaviorTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        Assert.True(dir != null, "找不到 LogForesight.sln，無法定位專案根目錄");
        return dir!.FullName;
    }

    [NodeTheory]
    [InlineData("eachDayKeepsItsOwnSortAndPage")]
    [InlineData("statusFilterResetsPageAndStaysPerDay")]
    [InlineData("threeColumnsAndNarrowLayout")]
    [InlineData("allDoneReadsAsComplete")]
    [InlineData("onlyExceptionsProblemsFirst")]
    [InlineData("aiLastFailureOnlyInDetail")]
    [InlineData("flaggedWithoutStepSaysAttention")]
    [InlineData("recoveryStates")]
    [InlineData("recoveryReasonInChinese")]
    [InlineData("resumeSummarySitsUnderStatus")]
    [InlineData("everyStepCodeHasExactWords")]
    [InlineData("firstStepNamedBySource")]
    [InlineData("rowsWithoutProgress")]
    [InlineData("statusNoteVisibleAndLegacyInDetail")]
    [InlineData("detailEndsWithHelpLink")]
    [InlineData("statusAndProgressHeadersHaveHelp")]
    public void 執行總表展開各日獨立狀態(string caseName)
    {
        var scriptDir = Path.Combine(FindRepoRoot(), "LogForesight.Tests", "JsBehavior");
        var script = Path.Combine(scriptDir, "runs-day-detail.behavior.mjs");
        Assert.True(File.Exists(script), $"找不到行為測試腳本: {script}");

        var r = NodeRuntime.RunOrFail(new[] { script, caseName }, scriptDir, timeout: TimeSpan.FromSeconds(30), label: caseName);
        Assert.True(r.ExitCode == 0, $"行為案例失敗：{caseName}{Environment.NewLine}{r.Stdout}{r.Stderr}");
        Assert.Contains($"PASS {caseName}", r.Stdout);
    }
}
