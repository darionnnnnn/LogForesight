using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 全站動態只有一套節奏（docs/DESIGN-SYSTEM.md §4）：秒數寫在 base.css 的 --lf-motion-*，
/// 捲動、出現與消失、定位提示的程式出口在 core/motion.js。
/// </summary>
public sealed partial class MotionGuardUiTests
{
    private static string WebRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        Assert.True(dir != null, "找不到 LogForesight.sln，無法定位專案根目錄");
        return Path.Combine(dir!.FullName, "LogForesight.Web", "wwwroot");
    }

    /// <summary>秒數常數：.15s、0.24s、300ms、1S、-.3s、1e-1s；節奏的定義與減少動態的 .01ms 除外</summary>
    [GeneratedRegex(@"(?<![\w.-])-?\d*\.?\d+(e[+-]?\d+)?m?s\b", RegexOptions.IgnoreCase)]
    private static partial Regex SecondsPattern();

    /// <summary>節奏的定義：整行只有一個 --lf-motion-* 宣告（同一行後面再接別的規則不算）</summary>
    [GeneratedRegex(@"^\s*--lf-motion-[\w-]+:[^;{}]+;\s*$")]
    private static partial Regex TokenLinePattern();

    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex CommentPattern();

    /// <param name="definesTokens">這份樣式表可以定義節奏（只有 base.css）；別處自訂一個新節奏等於寫死秒數</param>
    private static List<string> HardcodedSeconds(string css, bool definesTokens) =>
        CommentPattern().Replace(css, "").Split('\n')
            .Where(line => !(definesTokens && TokenLinePattern().IsMatch(line.TrimEnd('\r'))) && !line.Contains(".01ms !important", StringComparison.Ordinal))
            .Where(line => SecondsPattern().IsMatch(line))
            .Select(line => line.Trim()).ToList();

    [Fact]
    public void 樣式表不寫死秒數()
    {
        var hits = Directory.GetFiles(Path.Combine(WebRoot(), "css"), "*.css")
            .SelectMany(file => HardcodedSeconds(File.ReadAllText(file, Encoding.UTF8), Path.GetFileName(file) == "base.css")
                .Select(line => $"{Path.GetFileName(file)}：{line}")).ToList();
        Assert.True(hits.Count == 0, "動畫與轉場的秒數一律引用 base.css 定義的 --lf-motion-*（或 --lf-transition）：\n" + string.Join("\n", hits));
    }

    [Theory]
    [InlineData("    transition: transform .15s ease;", true)]
    [InlineData("    animation: x 300ms;", true)]
    [InlineData("    animation: x 1.2s infinite;", true)]
    [InlineData("    transition-duration: 1S;", true)]
    [InlineData("    transition: opacity -.3s;", true)]
    [InlineData("    transition: opacity 1e-1s;", true)]
    [InlineData("    --lf-motion-fast: .15s; } .x { transition: opacity 9s;", true)]
    [InlineData("    transition: opacity var(--lf-motion-mid);", false)]
    [InlineData("    --lf-motion-mid: .24s;", false)]
    [InlineData("    padding: 1.5rem;", false)]
    public void 秒數判準認得寫死的寫法(string line, bool expected) => Assert.Equal(expected, HardcodedSeconds(line, definesTokens: true).Count > 0);

    [Fact]
    public void 節奏只能定義在base樣式表() =>
        Assert.NotEmpty(HardcodedSeconds("    --lf-motion-slow: 5s;", definesTokens: false));

    [Fact]
    public void 節奏只有快中離開三種()
    {
        var css = File.ReadAllText(Path.Combine(WebRoot(), "css", "base.css"), Encoding.UTF8);
        Assert.Contains("--lf-motion-fast: .15s;", css, StringComparison.Ordinal);
        Assert.Contains("--lf-motion-mid: .24s;", css, StringComparison.Ordinal);
        Assert.Contains("--lf-motion-exit: .18s;", css, StringComparison.Ordinal);
        Assert.Contains("--lf-transition: var(--lf-motion-fast) ease;", css, StringComparison.Ordinal);
    }

    private static bool BypassesMotionModule(string js) =>
        Regex.IsMatch(js, @"behavior:[^,}]*smooth") || js.Contains("lf-focus-flash", StringComparison.Ordinal);

    // 門檻值收掉時，排在它右邊的欄位會橫移、下面整段會瞬間跳：分類要排在前面，兩欄都要在 swap 的外框裡
    [Fact]
    public void 規則視窗的分類與門檻在換欄位的外框裡且分類在前()
    {
        var view = File.ReadAllText(Path.Combine(WebRoot(), "..", "Views", "Pages", "Rules.cshtml"));
        int At(string id) => view.IndexOf($"id=\"{id}\"", StringComparison.Ordinal);
        var order = new[]
        {
            At("rule-prtg-condition-box"), At("rule-match-prtg-sensor-category"),
            At("rule-match-prtg-threshold"), At("rule-prtg-disk-trend-fields")
        };
        Assert.DoesNotContain(-1, order);
        Assert.Equal(order.Order(), order);
    }

    [Theory]
    [InlineData("card.scrollIntoView({ behavior: 'smooth', block: 'start' });", true)]
    [InlineData("card.scrollTo({ top: 0, behavior: calm ? 'auto' : 'smooth' });", true)]
    [InlineData("row.classList.add('lf-focus-flash');", true)]
    [InlineData("card.scrollIntoView({ block: 'nearest' });", false)]
    public void 繞過動態出口的寫法認得出來(string js, bool expected) => Assert.Equal(expected, BypassesMotionModule(js));

    [Fact]
    public void 平滑捲動與閃一下只走共用出口()
    {
        var js = Path.Combine(WebRoot(), "js");
        var hits = Directory.GetFiles(js, "*.js", SearchOption.AllDirectories)
            .Where(file => Path.GetRelativePath(js, file).Replace('\\', '/') != "core/motion.js")
            .Where(file => File.ReadAllText(file, Encoding.UTF8) is var text &&
                BypassesMotionModule(text))
            .Select(file => Path.GetRelativePath(js, file)).ToList();
        Assert.True(hits.Count == 0, "捲到定點用 scrollToElement／scrollToTop、定位提示用 flash（core/motion.js），才會遵守減少動態：\n" + string.Join("\n", hits));
    }

    [NodeTheory]
    [InlineData("motion.behavior.mjs", "scrollFollowsMotionPreference")]
    [InlineData("motion.behavior.mjs", "scrollWaitsForUnfoldingTarget")]
    [InlineData("motion.behavior.mjs", "revealSwitchesImmediately")]
    [InlineData("motion.behavior.mjs", "revealHasNoTransitionBeforeUserActs")]
    [InlineData("motion.behavior.mjs", "revealSkipsWhenNothingChangesOrContainerHidden")]
    [InlineData("motion.behavior.mjs", "revealClassLeavesAfterTransition")]
    [InlineData("motion.behavior.mjs", "tripleClickLeavesNoStaleClass")]
    [InlineData("motion.behavior.mjs", "reopenAfterFailureWaitsForRetry")]
    [InlineData("motion.behavior.mjs", "swapRevealsAtOnce")]
    [InlineData("motion.behavior.mjs", "swapHasNoTransitionWithReducedMotion")]
    [InlineData("motion.behavior.mjs", "swapRepeatedlyKeepsLastState")]
    [InlineData("motion.behavior.mjs", "prtgRuleConditionSwapsAtOnce")]
    [InlineData("motion.behavior.mjs", "swapSkipsBeforeUserActsOrWhileHidden")]
    [InlineData("motion.behavior.mjs", "hintKeepsTextWhileHiding")]
    [InlineData("motion.behavior.mjs", "rowWithoutFoldStillOpens")]
    [InlineData("motion.behavior.mjs", "tallContentIsCappedOnlyDuringTransition")]
    [InlineData("motion.behavior.mjs", "fastContentGrowsOnce")]
    [InlineData("motion.behavior.mjs", "slowContentShowsLoadingThenGrows")]
    [InlineData("motion.behavior.mjs", "pressAgainWhileWaitingCancels")]
    [InlineData("motion.behavior.mjs", "expandAllOpensImmediately")]
    [InlineData("motion.behavior.mjs", "orderLinkOpensImmediately")]
    [InlineData("motion.behavior.mjs", "redrawAfterReplyOpensImmediately")]
    [InlineData("motion.behavior.mjs", "redrawKeepsRememberedRowsOpen")]
    [InlineData("motion.behavior.mjs", "enterPlaysOnce")]
    [InlineData("motion.behavior.mjs", "watchChangesFlashesOnlyChangedFields")]
    [InlineData("motion.behavior.mjs", "flashRemovesItself")]
    public void 動態出口的production行為(string scriptName, string caseName)
    {
        var scriptDir = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(WebRoot()))!, "LogForesight.Tests", "JsBehavior");
        var r = NodeRuntime.RunOrFail(new[] { Path.Combine(scriptDir, scriptName), caseName }, scriptDir, timeout: TimeSpan.FromSeconds(60), label: caseName);
        Assert.True(r.ExitCode == 0, $"行為案例失敗：{caseName}{Environment.NewLine}{r.Stdout}{r.Stderr}");
        Assert.Contains($"PASS {caseName}", r.Stdout);
    }
}
