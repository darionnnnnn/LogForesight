using Xunit;

namespace LogForesight.Tests;

/// <summary>重查時留著舊內容、失敗時一起清（core/ui.js 的 renderLoading／guardLoad）。實際執行 production 模組。</summary>
public class RefreshLoadingBehaviorTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln")))
        {
            dir = dir.Parent;
        }

        Assert.True(dir != null, "找不到 LogForesight.sln，無法定位專案根目錄");
        return dir!.FullName;
    }

    [Fact]
    public void 只有同一份清單換條件的頁面指定重查()
    {
        // 換成另一個人、另一台主機的頁面不可列進來：舊內容會留著別人的資料
        string[] expected =
        [
            "audit.js", "dashboard.js", "groups.js", "handler-detail.js", "host-detail.js", "host-orders.js", "hosts.js",
            "issue-owners.js", "netiq.js", "permission-changes.js", "prtg-admin.js", "records.js", "reports.js", "rules.js", "runs.js", "users.js", "work-order-detail.js",
            "work-orders.js"
        ];
        var js = Path.Combine(FindRepoRoot(), "LogForesight.Web", "wwwroot", "js");
        var actual = Directory.GetFiles(js, "*.js", SearchOption.AllDirectories)
            .Where(f => Path.GetFileName(f) != "ui.js" && File.ReadAllText(f).Contains("refresh: true"))
            .Select(Path.GetFileName)
            .OrderBy(n => n, StringComparer.Ordinal);

        Assert.Equal(expected, actual);
    }

    [NodeTheory]
    [InlineData("refreshKeepsOldContentAndBlocksIt")]
    [InlineData("withoutRefreshOldContentIsReplaced")]
    [InlineData("firstLoadAndFailureShowSkeleton")]
    [InlineData("busyRangeCanBeWiderThanContainer")]
    [InlineData("lostFocusReturnsToList")]
    [InlineData("focusElsewhereIsNotStolen")]
    [InlineData("focusInClosingModalIsCheckedAfterItCloses")]
    [InlineData("staleFailureKeepsNewResult")]
    [InlineData("latestFailureClearsCountAndPager")]
    [InlineData("failedRetryLeavesNotesWithoutSkeleton")]
    [InlineData("openerKeepsFocusAfterModalCloses")]
    [InlineData("hostsSaveReloadQueryFailureShows")]
    [InlineData("hostsSelectionStillWorksAfterFailedQuery")]
    [InlineData("hostsBatchOwnersKeepsSilentMark")]
    [InlineData("hostsBatchListCountsOtherPages")]
    [InlineData("permissionSelectAllWorksAfterFailedQuery")]
    [InlineData("auditInitQueryFailureShows")]
    [InlineData("auditFailureHidesDefaultRangeNotice")]
    [InlineData("handlerFirstLoadQueryFailureShowsOnList")]
    [InlineData("reportsFailureKeepsOtherViewPeriod")]
    [InlineData("issueOwnerMuteReloadFailureShows")]
    [InlineData("rapidDayChangesDrawOnlyLatest")]
    [InlineData("localHostSlowOptionsDoNotOverwrite")]
    [InlineData("staleHostDetailFailureIsSwallowed")]
    [InlineData("hostsSelectAllDuringRefreshKeepsList")]
    [InlineData("hostsBatchOwnersDuringRefreshKeepsList")]
    [InlineData("hostsOptionsFailureDropsOldResult")]
    [InlineData("permissionSelectAllDuringRefreshKeepsList")]
    [InlineData("reportsRedrawDuringRefreshKeepsList")]
    [InlineData("reportsFailureBlocksAskUntilLoaded")]
    [InlineData("dashboardFailureBlocksAskUntilLoaded")]
    [InlineData("retryFromKeyboardKeepsFocusOnList")]
    [InlineData("firstLoadDoesNotStealFocus")]
    public void 重查與失敗的畫面行為(string caseName)
    {
        var scriptDir = Path.Combine(FindRepoRoot(), "LogForesight.Tests", "JsBehavior");
        var script = Path.Combine(scriptDir, "refresh-loading.behavior.mjs");
        Assert.True(File.Exists(script), $"找不到行為測試腳本: {script}");

        var r = NodeRuntime.RunOrFail(
            new[] { script, caseName }, scriptDir,
            timeout: TimeSpan.FromSeconds(60), label: caseName);

        Assert.True(r.ExitCode == 0, $"行為案例失敗：{caseName}{Environment.NewLine}{r.Stdout}{r.Stderr}");
        Assert.Contains($"PASS {caseName}", r.Stdout);
    }
}
