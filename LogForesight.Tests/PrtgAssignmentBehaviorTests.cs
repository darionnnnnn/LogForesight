using System.Text.RegularExpressions;
using Xunit;

namespace LogForesight.Tests;

/// <summary>PRTG 裝置指派的前端行為（docs/PRTG-SPEC.md §4）。</summary>
public sealed class PrtgAssignmentBehaviorTests
{
    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        return dir!.FullName;
    }

    [NodeTheory]
    [InlineData("confirmWhenMovingToAnotherHost")]
    [InlineData("confirmWhenSameHostButSiblingsStop")]
    [InlineData("noConfirmWhenSameHostAlone")]
    [InlineData("noConfirmWhenUnmappedAlone")]
    [InlineData("noConfirmWhenSiblingIsManual")]
    [InlineData("confirmWhenNameMatchedDevicesStop")]
    [InlineData("conflictListCarriesNameMatched")]
    [InlineData("searchRowAndConfirmContent")]
    [InlineData("otherEntriesConfirmAndCancel")]
    [InlineData("hostAssignRecoversFromStaleRevision")]
    [InlineData("conflictAssignRecoversFromStaleRevision")]
    [InlineData("syncWhileOpenStillSendsTheSeenRevision")]
    [InlineData("conflictListActionsSendTheListRevision")]
    [InlineData("removalSendsTheRevisionSeenBeforeConfirming")]
    [InlineData("conflictListRemembersTheRevisionItWasReadWith")]
    [InlineData("searchAsksForTheLatestRevisionFirst")]
    [InlineData("otherConflictReasonsStayOrdinaryFailures")]
    [InlineData("batchAndRemovalRefreshOnStaleRevision")]
    public void 前端行為(string caseName)
    {
        var dir = Path.Combine(Root(), "LogForesight.Tests", "JsBehavior");
        var r = NodeRuntime.RunOrFail(new[] { Path.Combine(dir, "prtg-assignment.behavior.mjs"), caseName }, dir,
            timeout: TimeSpan.FromSeconds(60), label: caseName);
        Assert.True(r.ExitCode == 0, $"行為案例失敗：{caseName}{Environment.NewLine}{r.Stdout}{r.Stderr}");
        Assert.Contains($"PASS {caseName}", r.Stdout);
    }

    [Fact]
    public void 改動對應版本的六個送出點都走同一段過期處理()
    {
        var js = File.ReadAllText(Path.Combine(Root(), "LogForesight.Web", "wwwroot", "js", "pages", "prtg-admin.js"));
        var sends = Regex.Matches(js, @"api\.(?:put|delete)\([`'](?:/api/admin/settings/prtg-(?:manual-map|ip-excludes))");

        Assert.Equal(6, sends.Count);
        foreach (Match send in sends)
        {
            // 送出點之後最近的 catch 區塊要呼叫共用處理
            var handler = js.IndexOf("catch (error)", send.Index, StringComparison.Ordinal);
            Assert.Matches(@"recoverFromStaleMapping\(error[,)]|reportMappingFailure\(error,",
                js.Substring(handler, 200));
        }
    }
}
