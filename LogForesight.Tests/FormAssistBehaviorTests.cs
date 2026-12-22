using Xunit;

namespace LogForesight.Tests;

/// <summary>表單帶入與提示（core/form-assist.js）及各頁接線。</summary>
public class FormAssistBehaviorTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        Assert.True(dir != null, "找不到 LogForesight.sln，無法定位專案根目錄");
        return dir!.FullName;
    }

    [NodeTheory]
    [InlineData("smtpHintOnlyForTlsOnPort25")]
    [InlineData("smtpPortChangesOnlyWhenApplied")]
    [InlineData("aiWindowProposedOnlyWhenAiSetAndNoWindow")]
    [InlineData("aiWindowAppliedOnlyOnClick")]
    [InlineData("saveFromAnotherTabKeepsStoredValues")]
    [InlineData("saveFromSameTabWritesPrefilledValues")]
    [InlineData("saveWritesUserEditedValuesFromAnyTab")]
    [InlineData("clearSecretOnlyShownWhenStored")]
    [InlineData("clearSecretHiddenAgainIsUnchecked")]
    [InlineData("prefillFillsEmptyFieldAndMarksIt")]
    [InlineData("prefillKeepsSavedValueAndSkipsUnknown")]
    [InlineData("prefillDoesNotRefillWhatUserCleared")]
    [InlineData("siteUrlKeepsSubPathAndSkipsLocalAndIp")]
    [InlineData("adBaseDnNeedsAFullyQualifiedName")]
    [InlineData("settingsFillsSiteUrlAndRecipients")]
    [InlineData("settingsKeepsSavedAndSkipsWhenUnknown")]
    [InlineData("ruleIdFromSourceAndEventWithSequence")]
    [InlineData("ruleIdStopsFollowingAfterManualEdit")]
    [InlineData("dispatchPoolShownOnlyForNewHandlerGroup")]
    [InlineData("dispatchPoolWriteAndFailure")]
    public void 表單帶入行為(string caseName)
    {
        var scriptDir = Path.Combine(FindRepoRoot(), "LogForesight.Tests", "JsBehavior");
        var script = Path.Combine(scriptDir, "form-assist.behavior.mjs");
        Assert.True(File.Exists(script), $"找不到行為測試腳本: {script}");

        var r = NodeRuntime.RunOrFail(new[] { script, caseName }, scriptDir, timeout: TimeSpan.FromSeconds(30), label: caseName);
        Assert.True(r.ExitCode == 0, $"行為案例失敗：{caseName}{Environment.NewLine}{r.Stdout}{r.Stderr}");
        Assert.Contains($"PASS {caseName}", r.Stdout);
    }
}
