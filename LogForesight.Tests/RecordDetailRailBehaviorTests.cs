using Xunit;

namespace LogForesight.Tests;

/// <summary>第 66 輪終檢：風險日詳情側軌接線、處理面板 onRefreshed、報告卡不記展開狀態的 production 行為。</summary>
public sealed class RecordDetailRailBehaviorTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        Assert.True(dir != null, "找不到 LogForesight.sln，無法定位專案根目錄");
        return dir!.FullName;
    }

    [NodeTheory]
    [InlineData("record-detail-rail.behavior.mjs", "statusShortLabelCombinations")]
    [InlineData("record-detail-rail.behavior.mjs", "pruneDropsHiddenSelectionAndNotifies")]
    [InlineData("record-detail-rail.behavior.mjs", "pruneKeepsSelectionWhenAllVisible")]
    [InlineData("record-detail-rail.behavior.mjs", "pruneToZeroSelection")]
    [InlineData("record-detail-rail.behavior.mjs", "pruneKeepsDoneSelectionBecauseNothingCollapses")]
    [InlineData("record-detail-rail.behavior.mjs", "pruneRunsAtRenderIssuesEntry")]
    [InlineData("record-detail-rail.behavior.mjs", "hashHandlingWideExpandsOnceAndClearsHash")]
    [InlineData("record-detail-rail.behavior.mjs", "hashHandlingNarrowOnlyClearsHash")]
    [InlineData("record-detail-rail.behavior.mjs", "hashHandlingCaseGrantWithoutRailStillClearsHash")]
    [InlineData("record-detail-rail.behavior.mjs", "noHashDoesNotTouchHistory")]
    [InlineData("record-detail-rail.behavior.mjs", "summaryShowsOverdueSuffixAndLogCount")]
    [InlineData("record-detail-rail.behavior.mjs", "expandForSelectionRules")]
    [InlineData("record-detail-rail.behavior.mjs", "expandForSelectionKeepsAnchorInView")]
    [InlineData("record-detail-rail.behavior.mjs", "expandForSelectionFollowsTheWholeTransition")]
    [InlineData("record-detail-rail.behavior.mjs", "railModeComesFromTheStylesheetVariable")]
    [InlineData("record-detail-rail.behavior.mjs", "selectionCountShownInSummary")]
    [InlineData("record-detail-rail.behavior.mjs", "selectionPathsBothRefreshSummary")]
    [InlineData("record-detail-rail.behavior.mjs", "briefCopyUsesRenderedText")]
    [InlineData("record-detail-rail.behavior.mjs", "panelNotifiesOnRefreshed")]
    [InlineData("record-detail-rail.behavior.mjs", "panelInternalReloadsKeepOptions")]
    [InlineData("record-detail-rail.behavior.mjs", "collapseButtonLivesInHandlingHeader")]
    [InlineData("record-detail-rail.behavior.mjs", "pickBarAppearsWhenWideAiCoversTheTitle")]
    [InlineData("record-detail-rail.behavior.mjs", "goToHandlingClosesAiBeforeMoving")]
    [InlineData("report-card.behavior.mjs", "withoutStorageKeyAlwaysCollapsedAndNeverStores")]
    [InlineData("report-card.behavior.mjs", "withStorageKeyStillRemembers")]
    public void 側軌接線與報告卡的production行為(string scriptName, string caseName)
    {
        var scriptDir = Path.Combine(FindRepoRoot(), "LogForesight.Tests", "JsBehavior");
        var script = Path.Combine(scriptDir, scriptName);
        Assert.True(File.Exists(script), $"找不到行為測試腳本: {script}");
        var r = NodeRuntime.RunOrFail(
            new[] { script, caseName }, scriptDir,
            timeout: TimeSpan.FromSeconds(60), label: caseName);
        Assert.True(r.ExitCode == 0, $"行為案例失敗：{caseName}{Environment.NewLine}{r.Stdout}{r.Stderr}");
        Assert.Contains($"PASS {caseName}", r.Stdout);
    }

    /// <summary>收合鈕在 &lt; lg（預設 display:none，只在寬螢幕展開時顯示）與列印都必須隱藏。</summary>
    [Fact]
    public void 側軌收合鈕在小螢幕與列印維持隱藏()
    {
        var css = SiteCss.Read().Replace("\r\n", "\n");
        Assert.Contains(".lf-side-rail,\n.lf-side-rail__collapse {\n    display: none;\n}", css);
        Assert.Contains("@media print {\n    .lf-side-rail,\n    .lf-side-rail__collapse {\n        display: none !important;\n    }", css);
        // 展開才顯示收合鈕，且只在放得下兩欄的區塊內
        var wide = css.IndexOf("@container lf-detail (width >= 60.5rem)", StringComparison.Ordinal);
        var shown = css.IndexOf(".lf-detail-layout--side-open .lf-side-rail__collapse {", StringComparison.Ordinal);
        Assert.True(wide >= 0 && shown > wide, "收合鈕的顯示規則必須在兩欄的 container query 之內");
    }

    /// <summary>按「收合」後焦點立刻交給直條：欄寬過程中藏它不能用會讓它失去焦點能力的寫法。</summary>
    [Fact]
    public void 欄寬過程中的直條仍能接焦點()
    {
        var rule = System.Text.RegularExpressions.Regex.Match(
            SiteCss.Read(), @"\.lf-side-moving \.lf-side-rail \{([^}]*)\}");
        Assert.True(rule.Success, "找不到欄寬過程中的直條規則");
        Assert.DoesNotContain("display", rule.Groups[1].Value);
        Assert.DoesNotContain("visibility", rule.Groups[1].Value);
    }

    /// <summary>左側選單是直欄的寬度，「去處理」那一列從內容區起算，不蓋住版本號與「登出」。</summary>
    [Fact]
    public void 去處理那一列不蓋住左側選單()
    {
        var css = SiteCss.Read().Replace("\r\n", "\n");
        Assert.Contains("@media (min-width: 768px) {\n    .lf-pick-bar { left: var(--lf-sidebar-width); }\n}", css);
    }

    /// <summary>
    /// 紙上勾不了東西：列印不帶勾選欄。欄位要留著、寬度歸零——整欄 display: none 時展開列仍跨原來的欄數，
    /// 固定版面多出的那一欄會讓表格右邊空一塊。
    /// </summary>
    [Fact]
    public void 列印不印風險日的勾選欄()
    {
        var css = SiteCss.Read().Replace("\r\n", "\n");
        Assert.Contains("@media print {\n    /* 只收寬度、不拿掉整格：展開列跨的欄數不變，拿掉一格會空出一欄的寬度 */\n    #detail-issues .lf-pick-cell { width: 0; min-width: 0; padding: 0; }\n    #detail-issues .lf-pick-cell > * { display: none; }", css);
        // 沒有那一欄的紙上，展開內容的縮排也不加寬
        Assert.Contains("@media screen {\n    .lf-table-wrap:has(.lf-pick-cell) { --lf-row-indent:", css);
    }

    [Fact]
    public void RecordDetail只經onRefreshed更新側軌_不再直接呼叫()
    {
        var js = File.ReadAllText(Path.Combine(FindRepoRoot(), "LogForesight.Web", "wwwroot", "js", "pages", "record-detail.js"));
        Assert.Contains("onRefreshed: updateSideRail", js);
        Assert.DoesNotContain("    updateSideRail(panelInfo);", js);
    }

    /// <summary>行為測試只切出函式本體，頁面層的接線沒被執行過：這裡以原始碼守住六個接線點（任一條拿掉，側軌整個失效卻沒有測試會紅）。</summary>
    [Fact]
    public void 側軌在頁面層的接線點齊全()
    {
        var js = File.ReadAllText(Path.Combine(FindRepoRoot(), "LogForesight.Web", "wwwroot", "js", "pages", "record-detail.js"));
        Assert.Contains("let pendingHandlingHash = location.hash === '#handling';", js);
        Assert.Contains("if (!sideRail) {", js);
        Assert.Contains("if (!currentDetail.caseGrantOnly) sideRail = setupSideRail();", js);
        Assert.Contains("else document.getElementById('record-layout')?.classList.add('lf-detail-layout--side-open');", js);
        // 單列與表頭全選兩條勾選路徑都要自動展開並更新摘要；傳入剛勾的勾選框，展開後捲回它原本的視窗位置
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(js, @"if \(check\.checked\) expandSideRailForSelection\(check\);").Count);
        Assert.Contains("setupPickBar();\n", js.Replace("\r\n", "\n"));
        // 單選、全選、updateSideRail、篩選修剪四處
        Assert.Equal(4, System.Text.RegularExpressions.Regex.Matches(js, @"^\s+refreshRailSelectionSummary\(\);", System.Text.RegularExpressions.RegexOptions.Multiline).Count);
    }
}
