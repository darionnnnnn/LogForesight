using System.Text;
using Xunit;

namespace LogForesight.Tests;

/// <summary>PRTG 維護頁的判定行為：最近一次排程驗收（core/prtg-acceptance.js）與全量回填的完成水位按鈕。</summary>
public sealed class PrtgAcceptanceBehaviorTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        Assert.True(dir != null, "找不到 LogForesight.sln，無法定位專案根目錄");
        return dir!.FullName;
    }

    [NodeTheory]
    [InlineData("prtg-acceptance.behavior.mjs", "scheduledRun")]
    [InlineData("prtg-acceptance.behavior.mjs", "ai")]
    [InlineData("prtg-acceptance.behavior.mjs", "snapshot")]
    [InlineData("prtg-readiness.behavior.mjs", "snapshotReadFailure")]
    [InlineData("prtg-readiness.behavior.mjs", "probeReadFailure")]
    [InlineData("prtg-readiness.behavior.mjs", "syncReadFailure")]
    [InlineData("prtg-readiness.behavior.mjs", "rulesReadFailure")]
    [InlineData("prtg-readiness.behavior.mjs", "scheduleReadFailure")]
    [InlineData("prtg-readiness.behavior.mjs", "settingsReadFailure")]
    [InlineData("prtg-readiness.behavior.mjs", "snapshotWhenPrtgDisabled")]
    [InlineData("prtg-readiness.behavior.mjs", "loadingIsNotPending")]
    [InlineData("prtg-readiness.behavior.mjs", "allConfirmed")]
    [InlineData("prtg-readiness.behavior.mjs", "acceptanceReadFailureHasRetry")]
    [InlineData("prtg-readiness.behavior.mjs", "probeThreeSentences")]
    [InlineData("prtg-readiness.behavior.mjs", "hostDetailReadFailure")]
    [InlineData("prtg-full-backfill.behavior.mjs", "startButtonFollowsCompletionAndRedo")]
    [InlineData("prtg-full-backfill.behavior.mjs", "startButtonTextReturnsAfterLaunch")]
    [InlineData("prtg-full-backfill.behavior.mjs", "noCompletedDaysHasNoRedoCheckbox")]
    [InlineData("prtg-snapshot-stop.behavior.mjs", "archiveButtonShownForMaintainAndViewAll")]
    [InlineData("prtg-snapshot-stop.behavior.mjs", "archiveButtonHiddenWithoutEnoughCapability")]
    [InlineData("prtg-snapshot-stop.behavior.mjs", "cannotArchiveShowsReasonOnly")]
    [InlineData("prtg-snapshot-stop.behavior.mjs", "notStoppedRendersNothing")]
    [InlineData("prtg-snapshot-stop.behavior.mjs", "confirmDialogStatesRowsRangeAndLocation")]
    [InlineData("prtg-snapshot-stop.behavior.mjs", "clickConfirmedPostsArchiveAndRefreshes")]
    [InlineData("prtg-snapshot-stop.behavior.mjs", "clickDeclinedDoesNothing")]
    [InlineData("prtg-snapshot-stop.behavior.mjs", "stoppedStateLabelAndNextStep")]
    [InlineData("prtg-snapshot-stop.behavior.mjs", "setupChecklistHasSnapshotItem")]
    [InlineData("prtg-preview-paging.behavior.mjs", "atCapWithMoreDataDisablesNextAndExplains")]
    [InlineData("prtg-preview-paging.behavior.mjs", "oneStepBeforeCapStillAllowsNext")]
    [InlineData("prtg-preview-paging.behavior.mjs", "smallTotalHasNoNote")]
    [InlineData("prtg-preview-paging.behavior.mjs", "lastPageWithinCapHasNoNote")]
    [InlineData("prtg-preview-paging.behavior.mjs", "limitComesFromResponseNotHardcoded")]
    [InlineData("prtg-host-search.behavior.mjs", "prtgAdminNoHostsAllAndSingleSearchPath")]
    [InlineData("prtg-host-search.behavior.mjs", "searchParamsAndLimit")]
    [InlineData("prtg-host-search.behavior.mjs", "debounceAndStaleResponseDropped")]
    [InlineData("prtg-gap-fill.behavior.mjs", "workingShowsAllCounts")]
    [InlineData("prtg-gap-fill.behavior.mjs", "pausedShowsReasonAndSince")]
    [InlineData("prtg-gap-fill.behavior.mjs", "noGapsShowsZeroNotUnscanned")]
    [InlineData("prtg-gap-fill.behavior.mjs", "notScannedShowsUnscannedNotBlankOrZero")]
    [InlineData("prtg-gap-fill.behavior.mjs", "heavyHintOnlyWhenHeavy")]
    [InlineData("prtg-gap-fill.behavior.mjs", "externalTextIsPlainText")]
    [InlineData("prtg-gap-fill.behavior.mjs", "emptyGapClearsHost")]
    [InlineData("ui-collapse.behavior.mjs", "defaultCollapsedAndRemembersChoice")]
    [InlineData("ui-collapse.behavior.mjs", "storageUnavailableStillWorks")]
    [InlineData("ui-collapse.behavior.mjs", "headerClickForwardsToToggle")]
    [InlineData("ui-collapse.behavior.mjs", "withoutHeaderKeepsButtonOnly")]
    public void PRTG維護頁判定的production行為(string scriptName, string caseName)
    {
        var scriptDir = Path.Combine(FindRepoRoot(), "LogForesight.Tests", "JsBehavior");
        var script = Path.Combine(scriptDir, scriptName);
        Assert.True(File.Exists(script), $"找不到行為測試腳本: {script}");
        var r = NodeRuntime.RunOrFail(
            new[] { script, caseName }, scriptDir,
            timeout: TimeSpan.FromSeconds(60), label: caseName);
        var stdout = r.Stdout;
        var stderr = r.Stderr;
        Assert.True(r.ExitCode == 0, $"行為案例失敗：{caseName}{Environment.NewLine}{stdout}{stderr}");
        Assert.Contains($"PASS {caseName}", stdout);
    }
}
