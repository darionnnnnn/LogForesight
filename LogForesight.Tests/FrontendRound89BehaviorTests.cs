using Xunit;

namespace LogForesight.Tests;

/// <summary>維護頁表單與確認視窗的前端行為：選項載好才能新增、新增不覆蓋既有資料、只送有改的部分、已停用的原負責人保留、
/// 關掉詢問等於不做、靜音視窗說出目前的靜音。</summary>
public sealed class FrontendRound89BehaviorTests
{
    private static string ScriptDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        Assert.True(dir != null, "找不到 LogForesight.sln，無法定位專案根目錄");
        return Path.Combine(dir!.FullName, "LogForesight.Tests", "JsBehavior");
    }

    private static void Run(string script, string caseName)
    {
        var scriptDir = ScriptDir();
        var r = NodeRuntime.RunOrFail(new[] { Path.Combine(scriptDir, script), caseName }, scriptDir,
            timeout: TimeSpan.FromSeconds(30), label: caseName);
        Assert.True(r.ExitCode == 0, $"行為案例失敗：{caseName}{Environment.NewLine}{r.Stdout}{r.Stderr}");
        Assert.Contains($"PASS {caseName}", r.Stdout);
    }

    [NodeTheory]
    [InlineData("hostsCreateWaitsForOptions")]
    [InlineData("usersCreateWaitsForOptions")]
    [InlineData("groupsCreateWaitsForOptions")]
    [InlineData("issueOwnersCreateWaitsForOptions")]
    [InlineData("usersSearchKeepsRetryUntilLoaded")]
    [InlineData("usersReloadFailureKeepsRetry")]
    [InlineData("rulesSearchKeepsRetryUntilLoaded")]
    [InlineData("netiqOptionsSaveWaitsForOptions")]
    public void 選項與設定載好才能新增或儲存(string caseName) => Run("form-options-ready.behavior.mjs", caseName);

    [NodeTheory]
    [InlineData("newHostSendsIsNewAndSkipsEmptyLists")]
    [InlineData("rejectedNewHostSendsNothingElseAndReloads")]
    [InlineData("editSendsOnlyWhatChanged")]
    [InlineData("listsGoInTheSameRequestAsTheFields")]
    [InlineData("sentinelMissingFromOptionsIsKept")]
    [InlineData("lateSentinelListKeepsTheHostsValueAfterReload")]
    [InlineData("groupAndOwnerMissingFromOptionsAreKept")]
    [InlineData("conflictKeepsInputAndReloadShowsLatest")]
    [InlineData("rejectedNewOwnerKeepsInput")]
    [InlineData("failedSaveEndsTheSendingState")]
    [InlineData("batchTargetsAreTheOnesTickedWhenOpened")]
    [InlineData("earlierSaveLeavesLaterWindowAlone")]
    [InlineData("inactiveOwnerStaysUnlessUnchecked")]
    [InlineData("bulkNamesReactivatedHosts")]
    [InlineData("bulkAllSkippedIsNotSuccess")]
    [InlineData("nameTakenMarksNameField")]
    [InlineData("ipErrorDoesNotMarkNameField")]
    [InlineData("reloadAlsoRefreshesTheList")]
    [InlineData("scopePurgeBusyShowsServerMessage")]
    [InlineData("selectAllThenRemoveListsInactiveOwnersFromOtherPages")]
    [InlineData("replaceWithNoGroupSendsOnlyAfterConfirm")]
    [InlineData("addWithNoGroupIsNotSent")]
    public void 主機表單送出的內容(string caseName) => Run("host-form.behavior.mjs", caseName);

    [NodeTheory]
    [InlineData("newRuleSendsIsNewAndEditDoesNot")]
    [InlineData("savedToastNamesTheIssue")]
    [InlineData("configuredIssueDisablesSaveAndOffersToOpen")]
    [InlineData("openExistingLoadsRuleAndClearsGuard")]
    [InlineData("typedNoteIsConfirmedBeforeItIsDropped")]
    [InlineData("tickedOwnersAreConfirmedToo")]
    [InlineData("rejectedNewRuleReloadsAndOffersToOpen")]
    [InlineData("earlierSaveLeavesLaterWindowAlone")]
    [InlineData("earlierNewSaveLeavesLaterNewWindowAlone")]
    [InlineData("editingWhileSavingKeepsSaveDisabled")]
    [InlineData("earlierClearedConclusionLeavesLaterWindowAlone")]
    [InlineData("noticeRedrawKeepsFocusInTheForm")]
    [InlineData("failedSaveRechecksTheIssueChosenMeanwhile")]
    [InlineData("manualSummaryNeverSaysUndefined")]
    [InlineData("inactiveOwnerStaysUnlessUnchecked")]
    public void 問題負責表單送出的內容(string caseName) => Run("issue-owner-form.behavior.mjs", caseName);

    [NodeTheory]
    [InlineData("confirmActionReportsThreeAnswers")]
    [InlineData("batchUsersHonoursThreeAnswers")]
    [InlineData("reopenNoiseHonoursThreeAnswers")]
    [InlineData("muteModalLooksUpCurrentMuteWhenNotTold")]
    [InlineData("muteModalTrustsCallerWhenTold")]
    [InlineData("muteModalSaysWhenLookupFails")]
    [InlineData("muteModalSaysWhenNewPeriodEndsEarlier")]
    [InlineData("callersDoNotClaimThereIsNoMute")]
    public void 確認視窗與靜音現況(string caseName) => Run("confirm-answer.behavior.mjs", caseName);
}
