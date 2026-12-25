using System.Text.RegularExpressions;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 彈窗共用殼（DESIGN-SYSTEM §6b）：送出類按鈕經 <c>showDetailModal</c> 的 <c>actions</c> 放在頁尾，
/// 與表單以 <c>form</c> 屬性關聯（按鈕在表單外仍能送出、Enter 照常）。
/// </summary>
public class ModalShellUiTests
{
    private static string JsRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        Assert.True(dir != null, "找不到 LogForesight.sln，無法定位專案根目錄");
        return Path.Combine(dir!.FullName, "LogForesight.Web", "wwwroot", "js");
    }

    private static string Js(params string[] parts) => File.ReadAllText(Path.Combine(new[] { JsRoot() }.Concat(parts).ToArray()));

    [NodeTheory]
    [InlineData("actionsFollowCloseInGivenOrder")]
    [InlineData("withoutActionsOnlyClose")]
    [InlineData("missingActionIsSkipped")]
    [InlineData("stackedDialogTakesFocusOnceShown")]
    [InlineData("focusAlreadyInsideIsLeftAlone")]
    [InlineData("focusReturnsToTheFormAfterTheDialogCloses")]
    public void 彈窗頁尾行為(string caseName)
    {
        var scriptDir = Path.GetFullPath(Path.Combine(JsRoot(), "..", "..", "..", "LogForesight.Tests", "JsBehavior"));
        var r = NodeRuntime.RunOrFail(new[] { Path.Combine(scriptDir, "modal-shell.behavior.mjs"), caseName }, scriptDir, label: caseName);
        Assert.True(r.ExitCode == 0, $"行為案例失敗：{caseName}{Environment.NewLine}{r.Stdout}{r.Stderr}");
        Assert.Contains($"PASS {caseName}", r.Stdout);
    }

    [Theory]
    [InlineData("records.js", "bulk-close-form")]
    [InlineData("records.js", "wo-assign-form")]
    [InlineData("work-order-detail.js", "wo-select-handler-form")]
    [InlineData("work-order-detail.js", "wo-admin-close-form")]
    [InlineData("issue-mute-modal.js", "issue-mute-form")]
    [InlineData("hide-triage-panel.js", "hide-triage-form")]
    public void 會送出的彈窗_送出鈕在頁尾且關聯表單(string file, string formId)
    {
        var js = Js("pages", file);
        Assert.Contains($".setAttribute('form', '{formId}')", js);
        Assert.Contains($"form.id = '{formId}';", js);
        Assert.Matches(new Regex(@"showDetailModal\(\{.*actions: \["), js);
    }

    [Fact]
    public void 頁面不自己搬按鈕到彈窗頁尾()
    {
        foreach (var file in Directory.GetFiles(JsRoot(), "*.js", SearchOption.AllDirectories))
        {
            var js = File.ReadAllText(file);
            Assert.DoesNotContain("placeSubmitInFooter", js);
            if (!file.EndsWith(Path.Combine("core", "ui.js")) && !file.EndsWith(Path.Combine("core", "modal-guard.js")))
                Assert.False(js.Contains("querySelector('.modal-footer')"), $"{file}：頁尾按鈕一律走 showDetailModal 的 actions");
        }
    }
}
