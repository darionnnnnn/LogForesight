using Xunit;

namespace LogForesight.Tests;

/// <summary>NetIQ 匯入精靈的群組指派與匯入後授權。</summary>
public class NetiqWizardGroupsBehaviorTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        Assert.True(dir != null, "找不到 LogForesight.sln，無法定位專案根目錄");
        return dir!.FullName;
    }

    [NodeTheory]
    [InlineData("noHostGroupsDefaultsToNewGroupNamedAfterSubnet")]
    [InlineData("existingHostGroupsRequireAChoice")]
    [InlineData("importThenGrantsOnlyCheckedUserGroups")]
    [InlineData("nothingCheckedGrantsNothing")]
    [InlineData("checkedGroupsWithoutHostGroupAreExplained")]
    [InlineData("grantFailureSaysImportedButNotGranted")]
    [InlineData("listNotReadyKeepsPrimaryDisabledAndSendsNothing")]
    [InlineData("retryAfterFailureEnablesSubmit")]
    [InlineData("reopeningStartsWithEmptyChoices")]
    [InlineData("lateListAnswerDoesNotLeakIntoReopenedWizard")]
    [InlineData("lateListFailureDoesNotReplaceReopenedWizard")]
    [InlineData("backAndNextKeepsChoices")]
    [InlineData("sendingOffersCloseAndDoesNotAsk")]
    [InlineData("failedImportKeepsGuardAndAllowsRetry")]
    [InlineData("lostAnswerDoesNotClaimFailure")]
    [InlineData("refusalSpeaksOnlyForThisAttempt")]
    [InlineData("doneLeavesOnlyOneCloseButton")]
    [InlineData("onlyExistingHostsLeaveGroupsAlone")]
    [InlineData("existingOnlyHidesNewHostPartsWhileLoadingAndOnFailure")]
    [InlineData("mergedHostCannotBePicked")]
    [InlineData("inactiveHostIsLabelledAndPickingItSaysSo")]
    [InlineData("secondPressOfDoubleClickIsIgnored")]
    [InlineData("resultCountsReactivatedSeparately")]
    [InlineData("removedSourceHostCarriesBadge")]
    public void 匯入精靈群組與授權(string caseName)
    {
        var scriptDir = Path.Combine(FindRepoRoot(), "LogForesight.Tests", "JsBehavior");
        var script = Path.Combine(scriptDir, "netiq-wizard-groups.behavior.mjs");
        Assert.True(File.Exists(script), $"找不到行為測試腳本: {script}");

        var r = NodeRuntime.RunOrFail(new[] { script, caseName }, scriptDir, timeout: TimeSpan.FromSeconds(30), label: caseName);
        Assert.True(r.ExitCode == 0, $"行為案例失敗：{caseName}{Environment.NewLine}{r.Stdout}{r.Stderr}");
        Assert.Contains($"PASS {caseName}", r.Stdout);
    }
}
