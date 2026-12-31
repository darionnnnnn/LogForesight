using System.Text.RegularExpressions;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 詢問 AI 的浮動對話（core/ai-assistant.js，由共用版型在每頁裝一次）：接線、舊入口已移除、動畫只動 transform 與 opacity。
/// 操作行為在同檔的三組行為測試，畫面關係（重疊、動畫長度、手機高度）在 tools/ui-scenarios.json 的「詢問AI」情境。
/// </summary>
public class AiAssistantUiTests
{
    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        Assert.True(dir != null, "找不到 LogForesight.sln，無法定位專案根目錄");
        return dir!.FullName;
    }

    private static string Web(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { Root(), "LogForesight.Web" }.Concat(parts).ToArray())).Replace("\r\n", "\n");

    internal static void RunCase(string scriptName, string caseName)
    {
        var scriptDir = Path.Combine(Root(), "LogForesight.Tests", "JsBehavior");
        var r = NodeRuntime.RunOrFail(new[] { Path.Combine(scriptDir, scriptName), caseName }, scriptDir, timeout: TimeSpan.FromSeconds(15), label: caseName);
        Assert.True(r.ExitCode == 0, $"行為案例失敗：{caseName}{Environment.NewLine}{r.Stdout}{r.Stderr}");
        Assert.Contains($"PASS {caseName}", r.Stdout);
    }

    [Fact]
    public void 由共用版型裝一次且登入頁與錯誤頁不經過它()
    {
        var layout = Web("wwwroot", "js", "core", "layout.js");
        Assert.Single(Regex.Matches(layout, @"\binitAiAssistant\(user\)"));
        foreach (var page in new[] { "Login.cshtml", "Error.cshtml" })
        {
            var view = Web("Views", "Pages", page);
            Assert.Contains("Layout = null", view);
            Assert.DoesNotContain("core/layout.js", view);
        }
        Assert.Contains("clearAllConversations()", Web("wwwroot", "js", "pages", "login.js"));
    }

    [Fact]
    public void 舊的問答區塊與收合記憶鍵在前端搜尋為零()
    {
        var web = Path.Combine(Root(), "LogForesight.Web");
        var files = new[] { "Views", Path.Combine("wwwroot", "js"), Path.Combine("wwwroot", "css") }
            .SelectMany(dir => Directory.GetFiles(Path.Combine(web, dir), "*.*", SearchOption.AllDirectories)).ToList();
        Assert.True(files.Count > 50, $"只掃到 {files.Count} 個檔案，路徑可能失準");
        var hits = from file in files
                   let text = File.ReadAllText(file)
                   from old in new[] { "chat-card", "chat-panel", "help-ask", "record-detail-chat", "ask-available", "/api/ai/chat", "/api/help/ask" }
                   where text.Contains(old, StringComparison.Ordinal)
                   select $"{Path.GetFileName(file)}：{old}";
        Assert.Empty(hits);
    }

    /// <summary>只有儀表板、報表、問題查詢的「問這頁」是實驗性；別處再寫就是舊說法沒清乾淨</summary>
    [Fact]
    public void 實驗性只寫在外殼與三頁的說明()
    {
        var web = Path.Combine(Root(), "LogForesight.Web");
        var files = new[] { "Views", Path.Combine("wwwroot", "js"), "HelpContent" }
            .SelectMany(dir => Directory.GetFiles(Path.Combine(web, dir), "*.*", SearchOption.AllDirectories));
        var hits = files.Where(file => File.ReadAllText(file).Contains("實驗性", StringComparison.Ordinal))
            .Select(file => Path.GetFileName(file)!).OrderBy(name => name, StringComparer.Ordinal).ToList();
        Assert.Equal(new[]
        {
            "02-dashboard.ai.md", "02-dashboard.md", "03-issues.ai.md", "03-issues.md", "15-reports.ai.md", "15-reports.md",
            "24-whats-changed.ai.md", "24-whats-changed.md", "ai-assistant.js"
        }, hits);
    }

    [Fact]
    public void 對話的動畫只動transform與opacity()
    {
        var css = Regex.Replace(Web("wwwroot", "css", "components.css"), @"/\*.*?\*/", "", RegexOptions.Singleline);
        var frames = Regex.Matches(css, @"@keyframes lf-ai-[\w-]+ \{(.*?)\n\}", RegexOptions.Singleline);
        Assert.Equal(2, frames.Count);
        var moved = frames.SelectMany(f => Regex.Matches(f.Groups[1].Value, @"([\w-]+)\s*:")).Select(m => m.Groups[1].Value)
            .Concat(Regex.Matches(css, @"\.lf-ai__panel \{[^}]*?transition-property:([^;]+);").SelectMany(m => m.Groups[1].Value.Split(',')).Select(p => p.Trim()))
            .Distinct().ToList();
        Assert.NotEmpty(moved);
        // visibility 只在收完那一刻切換，不是逐格變化
        Assert.Empty(moved.Except(new[] { "opacity", "transform", "visibility" }));
    }

    /// <summary>例句只放在可以點的問題上；輸入框的提示字與頁面補的說明都不放</summary>
    [Fact]
    public void 輸入框提示字與頁面登記不放例句()
    {
        var pages = Directory.GetFiles(Path.Combine(Root(), "LogForesight.Web", "wwwroot", "js", "pages"), "*.js")
            .SelectMany(file => Regex.Matches(File.ReadAllText(file), @"registerAiPage\(\{.*?\}\);", RegexOptions.Singleline))
            .Select(m => m.Value).ToList();
        Assert.True(pages.Count >= 5, $"只掃到 {pages.Count} 處 registerAiPage，比對式可能失準");
        var prompts = Regex.Matches(Web("wwwroot", "js", "core", "ai-assistant.js"), @"(placeholder|intro): '([^']*)'")
            .Select(m => m.Value).ToList();
        Assert.Equal(6, prompts.Count);
        Assert.DoesNotContain(pages.Concat(prompts), text => text.Contains("例如", StringComparison.Ordinal));
    }

    /// <summary>頁面補的說明只有風險日詳情與交辦單有；沒有 placeholder 這個參數，寫了會被默默忽略</summary>
    [Fact]
    public void 只有風險日詳情與交辦單補一句說明()
    {
        var pages = Directory.GetFiles(Path.Combine(Root(), "LogForesight.Web", "wwwroot", "js", "pages"), "*.js")
            .SelectMany(file => Regex.Matches(File.ReadAllText(file), @"registerAiPage\(\{.*?\}\);", RegexOptions.Singleline)
                .Select(m => (Page: Path.GetFileName(file), Text: m.Value)))
            .ToList();
        Assert.Equal(new[] { "record-detail.js", "work-order-detail.js" },
            pages.Where(p => p.Text.Contains("intro:", StringComparison.Ordinal)).Select(p => p.Page).Distinct().Order(StringComparer.Ordinal));
        Assert.DoesNotContain(pages, p => p.Text.Contains("placeholder:", StringComparison.Ordinal));
    }

    [Fact]
    public void 全螢幕斷點在程式與樣式一致()
    {
        Assert.Contains("(max-width: 767.98px)", Web("wwwroot", "js", "core", "ai-assistant.js"));
        Assert.Matches(@"@media \(max-width: 767\.98px\) \{\s*\.lf-ai__panel \{", Web("wwwroot", "css", "components.css"));
    }
}

/// <summary>外殼、對話保留、等待、回答內容與找資料。</summary>
public class AiAssistantBehaviorTests
{
    [NodeTheory]
    [InlineData("aiUnavailableHasNoIcon")]
    [InlineData("pageWithoutModuleHasNoIcon")]
    [InlineData("idleSendsNothingButStatus")]
    [InlineData("keyboardOpensAndEscReturnsToIcon")]
    [InlineData("enterSendsExceptWhileComposing")]
    [InlineData("tabsFollowRegistration")]
    [InlineData("lateRegistrationKeepsTypingTab")]
    [InlineData("promptsSendDirectly")]
    [InlineData("pagingKeepsConversation")]
    [InlineData("promptsFollowCapabilities")]
    [InlineData("rescueAccountFindsOnlyOnAudit")]
    [InlineData("everyTabHasPromptsByDefault")]
    [InlineData("askManualAgainKeepsQuestion")]
    [InlineData("modalHidesAndRestores")]
    [InlineData("cancelledModalDoesNotHide")]
    [InlineData("phoneCoversPage")]
    [InlineData("answerLinksItsChapters")]
    [InlineData("subPathPrefixesRequestsAndLinks")]
    [InlineData("experimentalOnlyWhenRegistered")]
    [InlineData("blockedPageExplainsAndSwitches")]
    [InlineData("blockedPageKeepsConversation")]
    [InlineData("blockedPageStillResendsEarlierQuestions")]
    [InlineData("closingKeepsChosenTab")]
    [InlineData("redrawKeepsReadingPlace")]
    [InlineData("changingConditionsKeepsReadingPlace")]
    [InlineData("replyArrivingOutOfSightReadsFromItsStart")]
    [InlineData("replyForAnotherTabKeepsReadingPlace")]
    [InlineData("conversationSurvivesNavigation")]
    [InlineData("pendingContinuesOnNextPage")]
    [InlineData("leavingBeforeResponseStillGetsAnswer")]
    [InlineData("undeliveredQuestionCanBeResent")]
    [InlineData("sixthThreadDropsOldest")]
    [InlineData("changedConditionsMarkOldThread")]
    [InlineData("anotherUserSeesNothing")]
    [InlineData("loginPageClearsConversations")]
    [InlineData("blockedStorageStillChats")]
    [InlineData("brokenStorageStartsEmpty")]
    [InlineData("upgradedSiteStartsEmpty")]
    [InlineData("waitingShowsPlaceAndSeconds")]
    [InlineData("replyWhileClosedShowsDot")]
    [InlineData("replyWhileOpenHasNoDot")]
    [InlineData("replyOnAnotherTabMarksThatTab")]
    [InlineData("failureKeepsQuestion")]
    [InlineData("failedStateUsesServerReason")]
    [InlineData("missingQuestionOffersResend")]
    [InlineData("offlineRetriesThenGivesUp")]
    [InlineData("cancelFreesTheQuestion")]
    [InlineData("cancelBeforeAcceptedStillFrees")]
    [InlineData("replyDoesNotStealFocusFromPage")]
    [InlineData("entranceAnimationPlaysOnce")]
    [InlineData("answerListsBasisAndTruncation")]
    [InlineData("fetchedLogCountIsShown")]
    [InlineData("aiTextIsNeverParsedAsHtml")]
    [InlineData("historyStaysAlternatingAndBounded")]
    [InlineData("tenTurnsThenAsksToClear")]
    [InlineData("fullConversationIsShownBeforeClearing")]
    [InlineData("openPanelTellsAnalysisIsRunning")]
    [InlineData("backButtonShowsLatestConversation")]
    [InlineData("backWhileSendingKeepsWaiting")]
    [InlineData("cancelOnNextPageKeepsFocusInside")]
    [InlineData("lostResponseDoesNotBlockResend")]
    [InlineData("findAppliesOnThisPageAndRestores")]
    [InlineData("findAppliedHereShrinksWidePanel")]
    [InlineData("narrowWindowApplyKeepsWidePreference")]
    [InlineData("fontScaleChangeResizesInput")]
    [InlineData("findOptionsAskFirst")]
    [InlineData("findRestoreSurvivesNextFailure")]
    [InlineData("findRestoreSurvivesReload")]
    [InlineData("findStaysAppliedWhenOnlySortedOrReordered")]
    [InlineData("findNoticesConditionsChangedByHand")]
    [InlineData("findChangedByHandWithoutReloadDropsRestore")]
    [InlineData("answerLinksToOtherPages")]
    [InlineData("findForUnknownPageShowsConditionsOnly")]
    [InlineData("findElsewhereGivesLink")]
    [InlineData("findCarriedOverCountsAsApplied")]
    [InlineData("findNothingUsableExplains")]
    [InlineData("wideSurvivesNavigationAndCloseBringsIconBack")]
    [InlineData("linkLeavingPageShrinks")]
    [InlineData("backButtonShowsCurrentSize")]
    [InlineData("linkOpenedElsewhereKeepsPanel")]
    [InlineData("inputHeightFollowsWindowWidth")]
    [InlineData("inputHeightIsMeasuredWithoutScrollbar")]
    [InlineData("keyboardFocusUnderWidePanelShrinks")]
    [InlineData("pageCanAskWhereWidePanelCoversAndCloseIt")]
    [InlineData("eachTabExplainsItself")]
    [InlineData("blankInputCannotSend")]
    [InlineData("inputHeightFollowsContentAndResetsAfterSend")]
    [InlineData("failedQuestionPutBackCanBeSentAgain")]
    [InlineData("clearingDisablesSend")]
    [InlineData("waitingBlocksSendEvenWithText")]
    public void 詢問AI行為案例(string caseName) => AiAssistantUiTests.RunCase("ai-assistant.behavior.mjs", caseName);
}

/// <summary>等待回覆時的鎖定，以及清除重來後丟棄舊回覆。</summary>
public class AiAssistantGenerationBehaviorTests
{
    [NodeTheory]
    [InlineData("pendingLocksControls")]
    [InlineData("sameConversationReplyKept")]
    [InlineData("staleReplyDropped")]
    [InlineData("staleFailureDropped")]
    [InlineData("staleReplyDoesNotChangeFocus")]
    [InlineData("舊請求收尾不得重新開啟新請求等待中的控制項")]
    public void 詢問AI舊回覆丟棄行為案例(string caseName) => AiAssistantUiTests.RunCase("ai-assistant-generation.behavior.mjs", caseName);
}

/// <summary>每日分析的焦點標籤與指定問題清單。</summary>
public class AiAssistantFocusBehaviorTests
{
    [NodeTheory]
    [InlineData("initialState")]
    [InlineData("keywordFocusThenFollowUp")]
    [InlineData("removeChipKeepsConversation")]
    [InlineData("pickerLimitsToFour")]
    [InlineData("pickerOpensInline")]
    [InlineData("pickerApply")]
    [InlineData("pickerCancel")]
    [InlineData("pickerClosesWhenSending")]
    [InlineData("pickerClosesOnClear")]
    [InlineData("pickerEscCancels")]
    [InlineData("updateIssueOptionsKeepsState")]
    [InlineData("pendingLocksFocusControls")]
    [InlineData("clearWhilePendingDropsStaleReply")]
    [InlineData("defaultAndManualHints")]
    [InlineData("defaultHintSameWithOrWithoutEventId")]
    public void 詢問AI焦點行為案例(string caseName) => AiAssistantUiTests.RunCase("ai-assistant-focus.behavior.mjs", caseName);
}
