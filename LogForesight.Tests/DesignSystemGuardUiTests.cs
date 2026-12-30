using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 設計系統 v3 的守門（docs/DESIGN-SYSTEM.md §8）：文字語意色、btn-link、手寫按鈕類別在全站前端無條件禁止，
/// 另守樣式表唯一引用點、中斷點白名單與按鈕變體白名單。
/// </summary>
public sealed class DesignSystemGuardUiTests
{
    private static string WebRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        Assert.True(dir != null, "找不到 LogForesight.sln，無法定位專案根目錄");
        return Path.Combine(dir!.FullName, "LogForesight.Web");
    }

    private static IEnumerable<string> Files(string relativeDir, string pattern) =>
        Directory.GetFiles(Path.Combine(WebRoot(), relativeDir), pattern, SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(WebRoot(), f).Replace('\\', '/'));

    private static string Read(string relative) => File.ReadAllText(Path.Combine(WebRoot(), relative), Encoding.UTF8);

    /// <summary>掃描範圍內任何檔案命中 pattern 即失敗；scope 掃不到檔案也算失敗（路徑寫錯時守門會悄悄失效）。</summary>
    private static void AssertNone(IEnumerable<string> scope, Regex pattern, string rule)
    {
        var files = scope.ToList();
        Assert.True(files.Count > 0, $"{rule}：掃描範圍沒有任何檔案，守門的路徑寫錯了");
        var hits = files.Where(f => pattern.IsMatch(Read(f))).OrderBy(f => f).ToList();
        Assert.True(hits.Count == 0, $"{rule}：以下檔案出現舊樣式，改用設計系統 v3 的元件或角色類別：{string.Join("、", hits)}");
    }

    private static IEnumerable<string> PageScope() =>
        Files("wwwroot/js/pages", "*.js").Concat(Files("wwwroot/js/core", "*.js")).Concat(Files("Views", "*.cshtml"));

    // ── A-3 文字語意色：驗證與操作結果走 statusNote、風險狀態走 lf-text-alert、其餘回一般文字色 ──

    internal static readonly Regex AdHocTextColor =
        new(@"\btext-(danger|warning|success)\b|\bsmall text-muted\b|\btext-muted small\b", RegexOptions.Compiled);

    [Fact]
    public void 頁面不得現場拼文字語意色() =>
        AssertNone(PageScope(), AdHocTextColor, "文字語意色");

    // ── A-4 揭露：btn-link 不再當按鈕樣式，就地展開走 disclosure、開視窗走外框按鈕、換頁走連結 ──

    internal static readonly Regex BtnLink = new(@"\bbtn-link\b", RegexOptions.Compiled);

    /// <summary>
    /// 頁面模組以樣板字串拼出語意色類別（text-${x}、alert-${x}、text-bg-${x}、btn-${x}、bg-${x}）：
    /// 字面比對的守門看不到拼出來的類別名，等於繞過上面三條。語意色一律走 core 的 statusNote／statusBadge／button。
    /// </summary>
    internal static readonly Regex DynamicSemanticClass = new(@"\b(?:text-bg|text|alert|btn|bg)-\$\{", RegexOptions.Compiled);

    [Fact]
    public void 頁面模組不得以樣板字串拼語意色類別()
    {
        var pages = Path.Combine(WebRoot(), "wwwroot", "js", "pages");
        var offenders = Directory.GetFiles(pages, "*.js", SearchOption.AllDirectories)
            .Where(f => DynamicSemanticClass.IsMatch(File.ReadAllText(f)))
            .Select(Path.GetFileName)
            .ToList();
        Assert.True(offenders.Count == 0, "改用 statusNote／statusBadge／button：" + string.Join("、", offenders));
    }

    [Theory]
    [InlineData("el.className = `small text-${style}`;")]
    [InlineData("el.className = `alert alert-${v} py-2`;")]
    [InlineData("b.className = `badge text-bg-${x}`;")]
    public void 動態語意色判準抓得到三種寫法(string js) => Assert.Matches(DynamicSemanticClass, js);

    // ── §8.8 標記：舊的 Bootstrap 徽章（實心底色膠囊）不得出現，一般標記走 statusBadge／lf-badge ──

    /// <summary>
    /// 舊徽章的三種寫法：類別字串裡出現 Bootstrap 的 <c>badge</c> 類別（不論前後還有哪些類別，含 <c>classList.add('badge')</c>）、
    /// 單獨的 <c>text-bg-&lt;語意色&gt;</c>、以對照表欄位存 <c>bg: 'bg-*'</c> 再組成類別。
    /// 「類別字串」判斷為：引號或樣板插值結尾（<c>} </c>）開頭、中間只有類別名與空白、接著 <c>badge</c> 再接空白或引號——
    /// 變數名 <c>badge</c> 與 <c>lf-badge</c> 不會命中。
    /// 不設白名單：toast 的 <c>text-bg-${type}</c> 是樣板插值（不是語意色字面），進度條的 <c>bg-success</c> 沒有 badge 類別，
    /// 兩者以下方的反例案例鎖住不誤抓。
    /// </summary>
    internal static readonly Regex LegacyBadge = new(
        @"(?<=(?:['""`]|\}\x20)(?:[\w-]+\s+)*)badge(?=[\s'""`])|\btext-bg-(?:primary|secondary|success|danger|warning|info|light|dark)\b|\bbg:\s*['""`]bg-",
        RegexOptions.Compiled);

    [Fact]
    public void 不得使用舊的Bootstrap徽章寫法() =>
        AssertNone(PageScope(), LegacyBadge, "舊的 Bootstrap 徽章（改用 statusBadge 或 lf-badge 類別）");

    [Theory]
    [InlineData("<span class=\"badge bg-success\" id=\"x\">0</span>")]
    [InlineData("badge.className = 'badge text-bg-warning me-2';")]
    [InlineData("chip.className = 'text-bg-secondary d-inline-flex';")]
    [InlineData("success: { text: '成功', bg: 'bg-success' },")]
    [InlineData("el.className = 'badge rounded-pill bg-success';")]
    [InlineData("el.className = 'ms-1 badge';")]
    [InlineData("el.classList.add('badge');")]
    [InlineData("el.className = `${tone} badge`;")]
    public void 舊徽章判準抓得到各種寫法(string code) => Assert.Matches(LegacyBadge, code);

    [Theory]
    [InlineData("el.className = `toast align-items-center text-bg-${type} border-0`;")]
    [InlineData("bar.classList.toggle('bg-success', settled === total);")]
    [InlineData("<span class=\"lf-badge lf-badge--success\">0</span>")]
    [InlineData("const badge = statusBadge('成功', 'success');")]
    [InlineData("badge.className = 'lf-badge lf-badge--warning me-1';")]
    [InlineData("const box = document.getElementById('badge-prtg-value-baseline');")]
    [InlineData("link.querySelector('.lf-sidebar__badge');")]
    [InlineData("if (x) { y(); }\n    badge = statusBadge('a');")]
    public void 舊徽章判準不誤抓toast進度條與新標記(string code) => Assert.DoesNotMatch(LegacyBadge, code);

    [Fact]
    public void 不得以btn_link當按鈕樣式() =>
        AssertNone(Files("wwwroot/js", "*.js").Concat(Files("Views", "*.cshtml")), BtnLink, "btn-link");

    // ── A-5 按鈕工廠：頁面模組的按鈕一律經 ui.js button()，不手寫 'btn btn-…' ──

    internal static readonly Regex HandwrittenButton = new(@"['""`]btn btn-", RegexOptions.Compiled);

    [Fact]
    public void 頁面模組不得手寫按鈕類別() =>
        AssertNone(Files("wwwroot/js/pages", "*.js"), HandwrittenButton, "手寫按鈕類別");

    // ── 行內代碼的顏色只在 base.css 定一次（DESIGN-SYSTEM §8.1） ──

    /// <summary>選擇器含 code 元素、宣告區塊裡有 color（不含 background-color 之類）</summary>
    private static readonly Regex CodeColorRule = new(
        @"(?<=^|[{}])[^{}]*(?<![\w-])code(?![\w-])[^{}]*\{[^{}]*?(?<![\w-])color\s*:", RegexOptions.Compiled);

    [Fact]
    public void 行內代碼的顏色只在base_css定一次()
    {
        var hits = SiteCss.Files.ToDictionary(
            f => f,
            f => CodeColorRule.Matches(Regex.Replace(
                File.ReadAllText(Path.Combine(SiteCss.CssDir(), f)), @"/\*[\s\S]*?\*/", "")).Count);
        Assert.Equal(1, hits["base.css"]);
        Assert.All(hits.Where(h => h.Key != "base.css"), h => Assert.Equal(0, h.Value));
    }

    // ── A-1 樣式表唯一引用點：頁面殼一律 <partial name="_Styles" />，四檔載入順序只寫一次 ──

    [Fact]
    public void 樣式表只在共用partial引用()
    {
        var offenders = Files("Views", "*.cshtml")
            .Where(f => f != "Views/Shared/_Styles.cshtml" && Read(f).Contains("rel=\"stylesheet\"", StringComparison.Ordinal))
            .ToList();
        Assert.True(offenders.Count == 0, $"以下檢視自行引用樣式表，改用 <partial name=\"_Styles\" />：{string.Join("、", offenders)}");

        var styles = Read("Views/Shared/_Styles.cshtml");
        var order = SiteCss.Files.Select(f => styles.IndexOf($"~/css/{f}", StringComparison.Ordinal)).ToList();
        Assert.True(order.All(i => i >= 0), "_Styles.cshtml 必須引用 SiteCss.Files 的每一個樣式表");
        Assert.True(order.SequenceEqual(order.OrderBy(i => i)), "_Styles.cshtml 的載入順序必須與 SiteCss.Files 相同");
        Assert.Equal(SiteCss.Files.Length + 1, Regex.Matches(styles, "asp-append-version=\"true\"").Count);
        Assert.False(File.Exists(Path.Combine(SiteCss.CssDir(), "site.css")), "site.css 已拆成四檔，不得再出現");
    }

    // ── 紅字只給風險狀態（DESIGN-SYSTEM §8.1）：lf-text-alert 的使用處逐檔登錄 ──
    // 每一處都是逾期、失敗、超限、未回報、資料過期或關聯訊號；「本期新增」「昨日仍在發生」「上升」這類變化不上紅色。
    // 新增用法先確認是風險狀態，再更新這張表（數字變了就是有人新增或刪除）
    private static readonly Dictionary<string, int> AlertTextWhitelist = new()
    {
        ["core/format.js"] = 2,            // 逾期的狀態文字與預計完成日
        ["core/note-editor.js"] = 2,       // 字數超過上限、AI 整理前沒有內容
        ["pages/dashboard.js"] = 2,        // 關聯訊號、資料過期
        ["pages/handler-detail.js"] = 4,   // 逾期
        ["pages/handling-panel.js"] = 2,   // 逾期
        ["pages/hosts.js"] = 2,            // 失聯主機
        ["pages/imports.js"] = 2,          // 匯入錯誤筆數
        ["pages/prtg-admin.js"] = 2,       // 快照落後（退避、暫停、取樣不足）、取數失敗
        ["pages/prtg-guard.js"] = 1,       // PRTG 未啟用時的守門提示
        ["pages/record-detail.js"] = 2,    // 逾期、觀察到期
        ["pages/records.js"] = 1,          // 關聯訊號
        ["pages/reports.js"] = 1,          // 逾期
        ["pages/runs.js"] = 1,             // 執行失敗訊息
        ["pages/work-order-detail.js"] = 1 // 逾期
    };

    [Fact]
    public void 紅字只出現在登錄的風險狀態用途()
    {
        var jsRoot = Path.Combine(WebRoot(), "wwwroot", "js");
        var actual = Directory.GetFiles(jsRoot, "*.js", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "lib" + Path.DirectorySeparatorChar))
            .Select(f => (file: Path.GetRelativePath(jsRoot, f).Replace('\\', '/'), count: Regex.Matches(File.ReadAllText(f), "lf-text-alert").Count))
            .Where(x => x.count > 0)
            .ToDictionary(x => x.file, x => x.count);
        var diff = actual.Keys.Union(AlertTextWhitelist.Keys)
            .Where(k => actual.GetValueOrDefault(k) != AlertTextWhitelist.GetValueOrDefault(k))
            .Select(k => $"{k}：登錄 {AlertTextWhitelist.GetValueOrDefault(k)}、實際 {actual.GetValueOrDefault(k)}")
            .ToList();
        Assert.True(diff.Count == 0, "lf-text-alert 用法與登錄不符（紅字只給風險狀態）：" + string.Join("；", diff));
    }

    // ── A-5 按鈕變體白名單：primary／outline-primary／outline-secondary／outline-danger／danger ──

    private static readonly HashSet<string> AllowedButtonVariants = new(StringComparer.Ordinal)
    {
        "primary", "outline-primary", "outline-secondary", "outline-danger", "danger",
    };

    internal static IEnumerable<string> ButtonVariants(string text) =>
        Regex.Matches(text, @"\bbtn-((?:outline-)?(?:primary|secondary|success|danger|warning|info|light|dark))\b").Select(m => m.Groups[1].Value)
            .Concat(Regex.Matches(text, @"\b(?:button|linkButton|makeButton)\([^;]*?\bvariant:\s*'([\w-]+)'").Select(m => m.Groups[1].Value))
            .Concat(Regex.Matches(text, @"\bconfirmVariant:\s*'([\w-]+)'").Select(m => m.Groups[1].Value));

    [Fact]
    public void 按鈕只用設計系統的五種變體()
    {
        var bad = Files("wwwroot/js", "*.js").Concat(Files("Views", "*.cshtml"))
            .SelectMany(f => ButtonVariants(Read(f)).Select(v => (f, v)))
            .Where(x => !AllowedButtonVariants.Contains(x.v))
            // 唯一例外：深色側欄上的登出鈕，淺色底的變體在深底上看不見
            .Where(x => !(x.f is "Views/Shared/_Layout.cshtml" or "wwwroot/js/core/layout.js" && x.v == "outline-light"))
            .Select(x => $"{x.f}：{x.v}")
            .ToList();
        Assert.True(bad.Count == 0, $"以下按鈕用了白名單外的變體（只能 primary／outline-primary／outline-secondary／outline-danger／danger）：{string.Join("、", bad)}");
    }

    [Theory]
    [InlineData("class=\"btn btn-sm btn-outline-danger\"", true)]
    [InlineData("class=\"btn btn-success\"", false)]
    [InlineData("button('啟用', { variant: 'outline-success', onClick })", false)]
    [InlineData("confirmVariant: 'warning'", false)]
    [InlineData("confirmVariant: 'primary'", true)]
    [InlineData("id=\"btn-print-report\"", true)]
    public void 按鈕變體守門的邊界(string sample, bool allowed) =>
        Assert.Equal(allowed, ButtonVariants(sample).All(AllowedButtonVariants.Contains));

    // ── A-2 中斷點：只用 576／768／992／1200／1600（min-width: N、max-width: N−0.02）──

    private static readonly HashSet<string> AllowedBreakpoints = new(StringComparer.Ordinal)
    {
        "min-width: 576px", "min-width: 768px", "min-width: 992px", "min-width: 1200px", "min-width: 1600px",
        "max-width: 575.98px", "max-width: 767.98px", "max-width: 991.98px", "max-width: 1199.98px", "max-width: 1599.98px",
        // 唯一例外：KPI 卡收合時「全部卡片放得下」的內容寬度（components.css 註解說明），不是版面級中斷點
        "max-width: 1799.98px",
    };

    internal static IEnumerable<string> MediaWidthConditions(string css) =>
        Regex.Matches(css, @"@media[^{]*").SelectMany(m => Regex.Matches(m.Value, @"(?:(?:min|max)-width:\s*[\d.]+[a-z%]*|\bwidth\s*[<>]=?\s*[\d.]+[a-z%]*)").Select(c => Regex.Replace(c.Value, @":\s*", ": ")));

    [Fact]
    public void 中斷點只用設計系統的五個值()
    {
        var bad = SiteCss.Files
            .SelectMany(f => MediaWidthConditions(File.ReadAllText(Path.Combine(SiteCss.CssDir(), f))).Select(c => (f, c)))
            .Where(x => !AllowedBreakpoints.Contains(x.c))
            .Select(x => $"{x.f}：{x.c}")
            .ToList();
        Assert.True(bad.Count == 0, $"以下 @media 用了設計系統外的中斷點（只能 576／768／992／1200／1600）：{string.Join("、", bad)}");
    }

    [Theory]
    [InlineData("@media (max-width: 767.98px) {", true)]
    [InlineData("@media (max-width: 768px) {", false)]
    [InlineData("@media (min-width: 1600px) {", true)]
    [InlineData("@media (min-width:1400px) {", false)]
    [InlineData("@media (min-width: 48em) {", false)]
    [InlineData("@media (min-width: 100rem) {", false)]
    [InlineData("@media (width >= 768px) {", false)]
    [InlineData("@media print {", true)]
    public void 中斷點守門的邊界(string sample, bool allowed) =>
        Assert.Equal(allowed, MediaWidthConditions(sample).All(AllowedBreakpoints.Contains));

    /// <summary>元件自己的寬度（container query）只用兩個值：清單 56rem 收選單、風險日內容區 60.5rem 改上下排。</summary>
    [Fact]
    public void 元件寬度只用允許清單上的兩個值()
    {
        var css = Regex.Replace(SiteCss.Read(), @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
        var bad = Regex.Matches(css, @"@container[^{]*").Select(m => m.Value.Trim())
            .Where(q => !Regex.IsMatch(q, @"^@container [\w-]+ \(width (< 56rem|>= 60\.5rem)\)$"))
            .ToList();
        Assert.Empty(bad);
    }

    /// <summary>守門本身的邊界兩側：該命中的命中、相似但合法的不命中（避免 regex 寫寬或寫窄）。</summary>
    [Theory]
    [InlineData("el.className = 'text-danger small';", true)]
    [InlineData("<span class=\"small text-muted\">", true)]
    [InlineData("class=\"text-muted small\"", true)]
    [InlineData("class=\"lf-text-alert\"", false)]
    [InlineData("class=\"text-muted\"", false)]
    [InlineData("class=\"text-danger-emphasis\"", true)]
    public void 文字語意色守門的邊界(string sample, bool expected) =>
        Assert.Equal(expected, AdHocTextColor.IsMatch(sample));

    [Theory]
    [InlineData("toggle.className = 'btn btn-link btn-sm p-0';", true)]
    [InlineData("class=\"lf-disclosure\"", false)]
    [InlineData("className = 'btn btn-outline-secondary btn-sm'", true)]
    [InlineData("button('儲存', { variant: 'primary' })", false)]
    public void 揭露與按鈕守門的邊界(string sample, bool expected)
    {
        var isLinkSample = sample.Contains("link") || sample.Contains("disclosure");
        Assert.Equal(expected, isLinkSample ? BtnLink.IsMatch(sample) : HandwrittenButton.IsMatch(sample));
    }

    // ── 第 71 輪：標記與顏色訊號（DESIGN-SYSTEM §8.8）——有底色的標記只留給層級最高一級與「重大」 ──

    private static string Rule(string css, string selector)
    {
        var m = Regex.Match(css, $@"(?m)^{Regex.Escape(selector)}\s*\{{([^}}]*)\}}");
        Assert.True(m.Success, $"樣式表找不到 {selector} 規則");
        return m.Groups[1].Value;
    }

    [Fact]
    public void 一般標記的變體只決定圓點顏色_不設底色()
    {
        var css = Regex.Replace(SiteCss.Read(), @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
        foreach (var variant in new[] { "danger", "warning", "success", "info", "primary", "high", "mid", "low" })
        {
            var body = Rule(css, $".lf-badge--{variant}");
            Assert.Contains("--lf-badge-dot", body);
            Assert.DoesNotMatch(@"(^|[\s;])background", body);
        }
        Assert.Matches(@"background:\s*none", Rule(css, ".lf-badge"));
    }

    [Fact]
    public void 篩選膠囊選中不用實心主色()
    {
        var css = Regex.Replace(SiteCss.Read(), @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
        var body = Rule(css, ".lf-chip.active");
        Assert.DoesNotMatch(@"background:\s*var\(--lf-primary\)", body);
    }

    [Fact]
    public void 卡片不以左側色條表達嚴重度()
    {
        var css = Regex.Replace(SiteCss.Read(), @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
        Assert.DoesNotMatch(@"\.lf-card--(critical|warning|ok)\s*\{[^}]*border-left", css);
    }

    /// <summary>
    /// 可展開表格的末列是收合中的明細列（`lf-row-detail d-none`），以 `tr:last-child` 去底線會命中看不到的列，
    /// 可見的末列底線就和卡片邊框疊成兩條（DESIGN-SYSTEM §8.4a）。
    /// </summary>
    [Fact]
    public void 表格末列去底線要略過收合中的明細列_列印展開時分界仍在()
    {
        var css = Regex.Replace(SiteCss.Read(), @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);

        Assert.Matches(@"\.table > tbody > tr:nth-last-child\(1 of :not\(\.d-none\)\) > :is\(td, th\) \{ border-bottom: none; \}", css);
        // 內容收合的卡片：標頭的分界線不得與卡片外框並排
        Assert.Contains(".lf-card__header:nth-last-child(1 of :not(.d-none))", css);
        Assert.DoesNotContain(".table > tbody > tr:last-child", css);

        // 列印時風險日詳情的收合明細列照樣印出，主列與末列明細之間要保留分界、末列明細不留底線
        Assert.Matches(@"#detail-issues \.table > tbody > tr:has\(\+ tr\.lf-row-detail\.d-none:last-child\) > :is\(td, th\) \{\s*border-bottom: var\(--bs-border-width\) solid var\(--lf-border\);", css);
        Assert.Matches(@"#detail-issues \.table > tbody > tr\.lf-row-detail\.d-none:last-child \.lf-row-detail__body \{ border-bottom: none; \}", css);
    }

    /// <summary>
    /// 同一列的欄位對齊（DESIGN-SYSTEM §8.4a）：說明鈕固定高 24px、比標籤行高高，以負邊距抵銷、可點範圍不縮；
    /// 揭露鈕與按鈕、輸入框並排時取同一控制項高度，上緣才一致。
    /// </summary>
    /// <summary>疊在同一格、看不到的那幾塊仍佔位置，但 Tab 走不到、報讀讀不到。</summary>
    [Fact]
    public void 疊在同一格的隱藏內容用visibility藏起()
    {
        var css = Regex.Replace(SiteCss.Read(), @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);

        Assert.Matches(@"\.lf-stack > \.d-none \{ display: block !important; visibility: hidden; \}", css);
    }

    /// <summary>篩選列的直分隔線一換行就單獨掉在行首，組與組之間只用間距分開。</summary>
    [Fact]
    public void 篩選列不用直分隔線()
    {
        var web = WebRoot();
        var hits = new[] { "Views", "wwwroot" }
            .SelectMany(dir => Directory.GetFiles(Path.Combine(web, dir), "*", SearchOption.AllDirectories))
            .Where(f => f.EndsWith(".cshtml") || f.EndsWith(".css") || f.EndsWith(".js"))
            .Where(f => File.ReadAllText(f).Contains("lf-toolbar__divider"))
            .ToList();
        Assert.Empty(hits);
    }

    [Fact]
    public void 標籤旁說明鈕不撐高欄位_並排揭露鈕與控制項同高()
    {
        var css = Regex.Replace(SiteCss.Read(), @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);

        Assert.Matches(@"\.form-label \+ \.lf-help,\s*\.form-label \.lf-help \{ margin-block: -4px; vertical-align: middle; \}", css);
        Assert.Matches(@"\.lf-toolbar__row > \.lf-disclosure,\s*\.lf-toolbar__actions > \.lf-disclosure,\s*\.lf-list-row > \.lf-disclosure \{ min-height: var\(--lf-control-height-sm\); \}", css);
        Assert.Matches(@"(?s)\.lf-help \{.*?min-height: 24px;", css);
    }
}
