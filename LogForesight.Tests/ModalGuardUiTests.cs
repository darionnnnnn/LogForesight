using System.Text.RegularExpressions;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 彈窗關閉保護（DESIGN-SYSTEM §6b）：行為在 <c>core/modal-guard.js</c>，全站由 <c>core/layout.js</c> 裝一次。
/// </summary>
public class ModalGuardUiTests
{
    /// <summary>不套用關閉保護的彈窗與理由；新增一個要在這裡寫明。</summary>
    private static readonly Dictionary<string, string> Exempt = new()
    {
        ["runs.js"] = "PRTG 回望範圍確認框：只有一個執行選項，沒有要保存的內容",
        ["netiq-import-wizard.js"] = "只在匯入送出後到有結果前不問：內容已經送出，問「要放棄嗎」會讓人以為關掉就能收回",
    };

    private static string WebRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        Assert.True(dir != null, "找不到 LogForesight.sln，無法定位專案根目錄");
        return Path.Combine(dir!.FullName, "LogForesight.Web");
    }

    private static string Js(params string[] parts) => File.ReadAllText(Path.Combine(new[] { WebRoot(), "wwwroot", "js" }.Concat(parts).ToArray()));

    [NodeTheory]
    [InlineData("untouchedClosesDirectly")]
    [InlineData("editedAsksForEveryUserClose")]
    [InlineData("changeAlsoCounts")]
    [InlineData("askingTwiceKeepsOnePrompt")]
    [InlineData("keepEditingRestoresFooterAndFocus")]
    [InlineData("discardCloses")]
    [InlineData("programmaticHideIsNotBlocked")]
    [InlineData("otherClicksAndKeysAreNotCloseActions")]
    [InlineData("reopenStartsOver")]
    [InlineData("clearedGuardStartsOver")]
    [InlineData("searchAndProgramEventsDoNotCount")]
    [InlineData("buttonChoicesCount")]
    [InlineData("viewOnlyControlsDoNotCount")]
    [InlineData("programmaticEditCanBeMarked")]
    [InlineData("hiddenFieldFallsBackToModal")]
    [InlineData("plainButtonsDoNotCount")]
    [InlineData("exemptModalIsNotGuarded")]
    [InlineData("noteIsShownUnderQuestion")]
    [InlineData("modalWithoutFooterStillAsks")]
    [InlineData("promptIsItsOwnRowAndLeavesFootersAlone")]
    [InlineData("secondCloseOnlyRefocusesKeep")]
    public void 彈窗關閉保護行為(string caseName)
    {
        var scriptDir = Path.GetFullPath(Path.Combine(WebRoot(), "..", "LogForesight.Tests", "JsBehavior"));
        var r = NodeRuntime.RunOrFail(new[] { Path.Combine(scriptDir, "modal-guard.behavior.mjs"), caseName }, scriptDir, label: caseName);
        Assert.True(r.ExitCode == 0, $"行為案例失敗：{caseName}{Environment.NewLine}{r.Stdout}{r.Stderr}");
        Assert.Contains($"PASS {caseName}", r.Stdout);
    }

    [Fact]
    public void 全站由共用版型裝一次()
    {
        Assert.Single(Regex.Matches(Js("core", "layout.js"), @"installModalGuard\(\);"));
    }

    /// <summary>存檔後不關閉的視窗要自己清掉「改過」，否則已經存好了還問要不要放棄。</summary>
    [Theory]
    [InlineData("hosts.js", "renderBulkResult(result);", "bulk-modal")]
    [InlineData("netiq-import-wizard.js", "wizardPane = 'done';", "netiq-wizard-modal")]
    [InlineData("groups.js", "", "members-modal")]
    public void 存檔後仍開著的視窗要清掉改過的記錄(string page, string afterSaved, string modalId)
    {
        var js = Js("pages", page);
        var saved = js.IndexOf(afterSaved, StringComparison.Ordinal);
        Assert.True(saved >= 0, $"{page} 找不到「{afterSaved}」");
        Assert.Contains($"clearModalGuard(document.getElementById('{modalId}'))", js[saved..]);
    }

    [Fact]
    public void 不套用保護的彈窗都在清單內()
    {
        var files = Directory.GetFiles(Path.Combine(WebRoot(), "wwwroot", "js"), "*.js", SearchOption.AllDirectories)
            .Concat(Directory.GetFiles(Path.Combine(WebRoot(), "Views"), "*.cshtml", SearchOption.AllDirectories));
        var marked = files
            .Where(f => Regex.IsMatch(File.ReadAllText(f), @"lfGuard = 'off'|data-lf-guard=""off"""))
            .Select(Path.GetFileName)
            .Where(f => f != "modal-guard.js")
            .OrderBy(f => f, StringComparer.Ordinal);

        Assert.Equal(Exempt.Keys.OrderBy(f => f, StringComparer.Ordinal), marked);
    }

    [Fact]
    public void 回覆彈窗沒有自己的關閉判斷_草稿說明交給共用保護()
    {
        var reply = Js("pages", "issue-status-reply.js");
        Assert.DoesNotContain("hide.bs.modal", reply);
        Assert.Contains("dataset.lfGuardNote = '說明的草稿已自動保留", reply);
    }
}
