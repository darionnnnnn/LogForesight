using System.Text.RegularExpressions;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 無障礙基本面守門（WCAG 2.2 AA）：modal 標題關聯、label 關聯、側欄對比、目前頁標示、圖示按鈕名稱退路。
/// 靜態頁面殼用字串／正規式檢查；.NET 測試無法執行 JS，ui.js 與 layout.js 只能以讀檔字串守門。
/// </summary>
public class AccessibilityUiTests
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

    private static string WebPath(params string[] parts)
    {
        var segments = new List<string> { FindRepoRoot(), "LogForesight.Web" };
        segments.AddRange(parts);
        return Path.Combine(segments.ToArray());
    }

    private static string ReadWeb(params string[] parts)
    {
        var path = WebPath(parts);
        Assert.True(File.Exists(path), $"找不到檔案: {path}");
        return File.ReadAllText(path);
    }

    private static IEnumerable<string> AllViews()
    {
        var files = Directory.GetFiles(WebPath("Views"), "*.cshtml", SearchOption.AllDirectories);
        Assert.NotEmpty(files);
        return files;
    }

    // modal 根元素：class 的第一個 token 是 modal（排除 modal-dialog／modal-content 等子元件）
    private static readonly Regex ModalRoot = new(@"<div\b[^>]*\bclass=""modal[ ""][^>]*>", RegexOptions.Compiled);

    [Fact]
    public void 每個modal根元素都有aria_labelledby且指向同檔存在的id()
    {
        var total = 0;
        var problems = new List<string>();
        foreach (var file in AllViews())
        {
            var text = File.ReadAllText(file);
            foreach (Match m in ModalRoot.Matches(text))
            {
                total++;
                var labelled = Regex.Match(m.Value, @"aria-labelledby=""([^""]+)""");
                if (!labelled.Success)
                {
                    problems.Add($"{Path.GetFileName(file)}: 缺 aria-labelledby → {m.Value}");
                    continue;
                }

                var id = labelled.Groups[1].Value;
                var count = Regex.Matches(text, $@"\bid=""{Regex.Escape(id)}""").Count;
                if (count != 1)
                {
                    problems.Add($"{Path.GetFileName(file)}: aria-labelledby=\"{id}\" 指向的 id 出現 {count} 次（應為 1）");
                }
            }
        }

        Assert.True(total >= 20, $"modal 根元素只掃到 {total} 個，正規式可能失準");
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void 非form_check_label的label都有for且指向同檔存在的id()
    {
        var problems = new List<string>();
        var scanned = 0;
        foreach (var file in AllViews())
        {
            var text = File.ReadAllText(file);
            foreach (Match m in Regex.Matches(text, @"<label\b[^>]*>"))
            {
                if (Regex.IsMatch(m.Value, @"class=""[^""]*\bform-check-label\b")) continue;
                scanned++;
                var f = Regex.Match(m.Value, @"\bfor=""([^""]+)""");
                if (!f.Success)
                {
                    problems.Add($"{Path.GetFileName(file)}: label 缺 for → {m.Value}");
                    continue;
                }

                // 含 Razor 運算式的 for 無法靜態比對，略過存在性檢查
                if (f.Groups[1].Value.Contains('@')) continue;
                if (!Regex.IsMatch(text, $@"\bid=""{Regex.Escape(f.Groups[1].Value)}"""))
                {
                    problems.Add($"{Path.GetFileName(file)}: label for=\"{f.Groups[1].Value}\" 在同檔找不到對應 id");
                }
            }
        }

        Assert.True(scanned >= 50, $"label 只掃到 {scanned} 個，正規式可能失準");
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Theory]
    [InlineData("RecordDetail.cshtml", "chat-input")]
    [InlineData("HelpManual.cshtml", "help-ask-input")]
    [InlineData("Imports.cshtml", "import-owners-file")]
    public void 原本沒有label的輸入現在有label或aria_label(string view, string inputId)
    {
        var text = ReadWeb("Views", "Pages", view);
        var tag = Regex.Match(text, $@"<(?:input|select|textarea)\b[^>]*\bid=""{Regex.Escape(inputId)}""[^>]*>");
        Assert.True(tag.Success, $"{view} 找不到 #{inputId}");

        var hasAria = Regex.IsMatch(tag.Value, @"aria-label=""[^""]+""");
        var hasLabel = Regex.IsMatch(text, $@"<label\b[^>]*\bfor=""{Regex.Escape(inputId)}""[^>]*>[^<]+</label>");
        Assert.True(hasAria || hasLabel, $"{view} 的 #{inputId} 沒有 label[for] 也沒有 aria-label");
    }

    // ── 側欄對比（WCAG 2.x 相對亮度；sRGB 線性化門檻 0.03928）──────────────

    private static string RootTokenValue(string css, string name)
    {
        // 只取 :root 區塊內的定義（深色模式或其他區塊的同名 token 不算）；先去掉註解——
        // :root 裡的說明註解寫了 html{font-size}，不去掉的話 [^}]* 會在註解裡提早結束
        css = Regex.Replace(css, @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
        foreach (Match block in Regex.Matches(css, @":root\s*\{([^}]*)\}"))
        {
            var m = Regex.Match(block.Groups[1].Value, $@"{Regex.Escape(name)}\s*:\s*(#[0-9a-fA-F]{{6}})\b");
            if (m.Success) return m.Groups[1].Value;
        }

        Assert.Fail($"base.css 的 :root 找不到 {name}");
        return string.Empty;
    }

    private static double Luminance(string hex)
    {
        double Channel(int offset)
        {
            var v = Convert.ToInt32(hex.Substring(offset, 2), 16) / 255.0;
            return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel(1) + 0.7152 * Channel(3) + 0.0722 * Channel(5);
    }

    private static double Contrast(string a, string b)
    {
        var la = Luminance(a);
        var lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    [Fact]
    public void 側欄分組標題色對側欄底色對比至少4_5()
    {
        var css = SiteCss.Read();
        var fg = RootTokenValue(css, "--lf-sidebar-section");
        var bg = RootTokenValue(css, "--lf-sidebar-bg");
        var ratio = Contrast(fg, bg);
        Assert.True(ratio >= 4.5, $"--lf-sidebar-section {fg} 對 --lf-sidebar-bg {bg} 對比 {ratio:F2}:1，低於 4.5:1");
    }

    /// <summary>
    /// 設計系統 v3 文字角色與揭露／操作結果訊息的前景色，對它們會出現的底色都要 ≥ 4.5:1
    /// （docs/DESIGN-SYSTEM.md §8.1）。第三欄是該規則必須引用的 token，避免規則改用別的色而這裡測了寂寞。
    /// </summary>
    [Theory]
    [InlineData("--lf-text", "--lf-card-bg", ".lf-text-title")]
    [InlineData("--lf-text-muted", "--lf-card-bg", ".lf-text-meta")]
    [InlineData("--lf-text-muted", "--lf-gray-50", ".lf-text-label")]
    [InlineData("--lf-text-muted", "--lf-content-bg", ".lf-disclosure")]
    [InlineData("--lf-danger-text", "--lf-card-bg", ".lf-text-alert")]
    [InlineData("--lf-danger-text", "--lf-gray-50", ".lf-status-note--error")]
    [InlineData("--lf-success-text", "--lf-card-bg", ".lf-status-note--success")]
    [InlineData("--lf-primary", "--lf-primary-soft", ".lf-disclosure:hover")]
    public void 文字角色前景對底色對比至少4_5(string fgToken, string bgToken, string selector)
    {
        var css = SiteCss.Read();
        var rule = Regex.Match(css, $@"(?m)^{Regex.Escape(selector)}\s*\{{([^}}]*)\}}");
        Assert.True(rule.Success, $"找不到 {selector} 規則");
        Assert.Contains($"var({fgToken})", rule.Groups[1].Value);
        var ratio = Contrast(RootTokenValue(css, fgToken), RootTokenValue(css, bgToken));
        Assert.True(ratio >= 4.5, $"{selector}：{fgToken} 對 {bgToken} 對比 {ratio:F2}:1，低於 4.5:1");
    }

    /// <summary>
    /// 焦點指示要量得出來（WCAG 2.4.11／1.4.11，DESIGN-SYSTEM §4）：外環必須是實色，且對白底、淡底、頁底都 ≥ 3:1。
    /// 半透明的光暈（例：主色 22% 透明度）合成後對白底只有約 1.5:1，不得改回。
    /// </summary>
    [Fact]
    public void 焦點指示是實色外環_對淺色底至少3比1()
    {
        var css = Regex.Replace(SiteCss.Read(), @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
        var ring = Regex.Match(css, @"--lf-focus-ring\s*:\s*([^;]+);");
        Assert.True(ring.Success, "base.css 找不到 --lf-focus-ring");
        Assert.DoesNotMatch(@"rgba\(", ring.Groups[1].Value);
        Assert.Contains("var(--lf-focus-color)", ring.Groups[1].Value);

        var colorDef = Regex.Match(css, @"--lf-focus-color\s*:\s*var\((--[a-z0-9-]+)\)");
        Assert.True(colorDef.Success, "--lf-focus-color 應指向一個色票 token");
        var color = RootTokenValue(css, colorDef.Groups[1].Value);
        foreach (var bg in new[] { "--lf-card-bg", "--lf-content-bg", "--lf-gray-50", "--lf-primary-soft", "--lf-danger-soft" })
        {
            var ratio = Contrast(color, RootTokenValue(css, bg));
            Assert.True(ratio >= 3, $"焦點指示 {color} 對 {bg} 只有 {ratio:F2}:1");
        }
    }

    [Fact]
    public void 揭露按鈕鍵盤焦點可見()
    {
        var css = SiteCss.Read();
        var rule = Regex.Match(css, @"(?m)^\.lf-disclosure:focus-visible\s*\{([^}]*)\}");
        Assert.True(rule.Success, "缺少 .lf-disclosure:focus-visible 規則");
        Assert.Contains("var(--lf-focus-ring)", rule.Groups[1].Value);
    }

    [Fact]
    public void 對比公式自我校驗_舊值3_81_新值7_6()
    {
        Assert.InRange(Contrast("#68799a", "#0f1d3a"), 3.7, 3.9);
        Assert.InRange(Contrast("#9fb0cc", "#0f1d3a"), 7.5, 7.7);
    }

    [Fact]
    public void 側欄目前頁有aria_current且詳情頁前綴對照齊全()
    {
        var js = ReadWeb("wwwroot", "js", "core", "layout.js");
        Assert.Contains("link.setAttribute('aria-current', 'page')", js);
        foreach (var prefix in new[] { "/hosts/", "/handlers/", "/records/", "/work-orders/" })
        {
            Assert.Contains($"prefix: '{prefix}'", js);
        }

        // 路由比對走 appPath()，不直接讀 location.pathname
        Assert.Contains("appPath()", js);
    }

    [Fact]
    public void 圖示按鈕缺title時有aria_label退路與console_warn()
    {
        var js = ReadWeb("wwwroot", "js", "core", "ui.js");
        var start = js.IndexOf("export function button(", StringComparison.Ordinal);
        Assert.True(start >= 0, "找不到 ui.js 的 button()");
        var end = js.IndexOf("\nexport ", start + 10, StringComparison.Ordinal);
        var body = end > 0 ? js[start..end] : js[start..];

        Assert.Contains("console.warn", body);
        Assert.Contains("ICON_FALLBACK_LABELS", body);
        Assert.DoesNotContain("throw ", body);
        Assert.Contains("ICON_FALLBACK_LABELS", js);
        foreach (var pair in new[] { "'x-lg': '關閉'", "'trash': '刪除'", "'pencil': '編輯'", "'arrow-clockwise': '重新整理'", "'clipboard': '複製'" })
        {
            Assert.Contains(pair, js);
        }
    }

    [Fact]
    public void modal內互動元件有focus_visible規則()
    {
        var css = SiteCss.Read();
        foreach (var sel in new[] { ".modal .btn:focus-visible", ".modal .form-control:focus-visible", ".modal .form-select:focus-visible", ".modal .form-check-input:focus-visible" })
        {
            Assert.Contains(sel, css);
        }
    }

    /// <summary>
    /// 必填的原因欄，標籤要先寫「必填」，不是送出後才跳錯誤：統一標記、靜音、「不再顯示這個問題…」引導面板，
    /// 以及共用的確認並填原因對話框（抑制、退回、取消交辦都用它，呼叫端沒寫就由它補上）。
    /// </summary>
    [Fact]
    public void 必填的原因欄_標籤標示必填()
    {
        Assert.Contains("noteLabel.textContent = '原因（必填）';", ReadWeb("wwwroot", "js", "pages", "records.js"));
        Assert.Contains("reasonLabel.textContent = '原因（必填）';", ReadWeb("wwwroot", "js", "pages", "issue-mute-modal.js"));
        Assert.Contains("reasonLabel.textContent = '原因（必填）';", ReadWeb("wwwroot", "js", "pages", "hide-triage-panel.js"));
        var ui = ReadWeb("wwwroot", "js", "core", "ui.js");
        Assert.Contains("reasonLabel.includes('必填') ? reasonLabel : `${reasonLabel}（必填）`", ui);
        // 未填時的錯誤訊息不重複帶出「（必填）」
        Assert.Contains("`請填寫${reasonLabel.replace(/（必填）$/, '')}`", ui);
    }

    [Fact]
    public void ui_js動態確認對話框都設aria_labelledby()
    {
        // confirmAction／confirmActionWithReason 由 JS 動態建立 modal，標題 id 需每次呼叫唯一並掛在 .modal 上
        var js = ReadWeb("wwwroot", "js", "core", "ui.js");
        foreach (var name in new[] { "export function confirmAction(", "export function confirmActionWithReason(" })
        {
            var start = js.IndexOf(name, StringComparison.Ordinal);
            Assert.True(start >= 0, $"找不到 {name}");
            var next = js.IndexOf("\nexport function ", start + name.Length, StringComparison.Ordinal);
            var body = js.Substring(start, (next < 0 ? js.Length : next) - start);
            Assert.Contains("el.setAttribute('aria-labelledby', titleId)", body);
            Assert.Contains("titleEl.id = titleId", body);
        }
    }

    [Fact]
    public void modal關閉後焦點還給開啟者()
    {
        // 全站 modal 多由 JS 呼叫 show()，Bootstrap 不會歸還焦點；layout.js 以事件委派統一處理
        var js = ReadWeb("wwwroot", "js", "core", "layout.js");
        Assert.Contains("addEventListener('show.bs.modal'", js);
        Assert.Contains("addEventListener('hidden.bs.modal'", js);
        Assert.Contains("opener.focus()", js);
        Assert.Contains("initModalFocusReturn();", js);
    }

    [Fact]
    public void 交辦單回覆modal的欄位label都有for_結論群組有labelledby_期限有min()
    {
        var js = ReadWeb("wwwroot", "js", "pages", "issue-status-reply.js");

        // 結論是一排按鈕（role=group），不是單一表單控制項：以 aria-labelledby 指到標題，不用沒有對象的 label for
        Assert.Contains(".id = 'wo-reply-status-label'", js);
        Assert.Contains("setAttribute('aria-labelledby', 'wo-reply-status-label')", js);
        foreach (var id in new[] { "wo-reply-note", "wo-reply-due" })
        {
            Assert.Contains($"htmlFor = '{id}'", js);
            Assert.Contains($".id = '{id}'", js);
        }

        Assert.Contains("dueInput.min = ", js);
    }

    [Fact]
    public void 處理人工作頁的交辦單表格_動作欄固定且每列勾選框有aria_label()
    {
        var js = ReadWeb("wwwroot", "js", "pages", "handler-detail.js");

        Assert.Contains("stickyLastColumn: true", js);
        Assert.Contains("aria-label', `選取單號 ${row.workOrderId}`", js);
    }

    [Fact]
    public void 第一個可聚焦元素是跳到主要內容_主要內容可程式聚焦()
    {
        var layout = ReadWeb("Views", "Shared", "_Layout.cshtml");
        var body = layout[layout.IndexOf("<body>", StringComparison.Ordinal)..];

        var first = Regex.Match(body, @"<(a|button|input|select|textarea)\b[^>]*>");
        Assert.Contains("href=\"#lf-main-content\"", first.Value);
        Assert.Contains("id=\"lf-skip-link\"", first.Value);
        Assert.Contains("visually-hidden-focusable", first.Value);
        Assert.Matches(@"<main\b[^>]*id=""lf-main-content""[^>]*tabindex=""-1""", body);
        Assert.Contains("bindSkipLink();", ReadWeb("wwwroot", "js", "core", "layout.js"));
    }

    [Fact]
    public void 未勾選的核取框框線對白底對比至少三比一()
    {
        var css = Regex.Replace(SiteCss.Read(), @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
        var rule = Regex.Match(css, @"(?<![^\s}])\.form-check-input \{ border-color: var\((--lf-[\w-]+)\); \}");
        Assert.True(rule.Success, "找不到未勾選核取框的框線規則");
        // 勾選與焦點的框線規則排在後面才蓋得過（同為類別選擇器，靠順序與虛擬類別）
        Assert.True(rule.Index < css.IndexOf(".form-check-input:checked", StringComparison.Ordinal));

        var color = Regex.Match(css, Regex.Escape(rule.Groups[1].Value) + @":\s*#([0-9a-fA-F]{6});").Groups[1].Value;
        Assert.Equal(6, color.Length);
        double Channel(int i)
        {
            var c = Convert.ToInt32(color.Substring(i * 2, 2), 16) / 255.0;
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        var luminance = 0.2126 * Channel(0) + 0.7152 * Channel(1) + 0.0722 * Channel(2);
        Assert.True(1.05 / (luminance + 0.05) >= 3, $"#{color} 對白底對比不足");
    }

    /// <summary>說明鈕的名稱由 helpIcon／initHelpPopovers 統一補；輸入欄要自己帶標籤（只有 placeholder 不算名稱）。</summary>
    [Fact]
    public void 頁面的輸入欄都有名稱()
    {
        var problems = new List<string>();
        var total = 0;
        foreach (var file in AllViews())
        {
            var text = Regex.Replace(File.ReadAllText(file), @"@\*.*?\*@", string.Empty, RegexOptions.Singleline);
            var fors = Regex.Matches(text, @"<label\b[^>]*\bfor=""([^""]+)""").Select(m => m.Groups[1].Value).ToHashSet();
            var wrapping = Regex.Matches(text, @"<label\b.*?</label>", RegexOptions.Singleline).ToList();
            foreach (Match m in Regex.Matches(text, @"<(input|select|textarea)\b[^>]*>", RegexOptions.Singleline))
            {
                if (m.Value.Contains("type=\"hidden\"")) continue;
                total++;
                if (m.Value.Contains("aria-label") || m.Value.Contains("title=\"")) continue;
                var id = Regex.Match(m.Value, @"\bid=""([^""]+)""");
                if (id.Success && fors.Contains(id.Groups[1].Value)) continue;
                if (wrapping.Any(l => m.Index > l.Index && m.Index < l.Index + l.Length)) continue;
                problems.Add($"{Path.GetFileName(file)}: {m.Value}");
            }
        }

        Assert.True(total >= 50, $"只掃到 {total} 個輸入欄，正規式可能失準");
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void 全情境版面檢查包含控制項名稱()
    {
        var json = File.ReadAllText(Path.Combine(FindRepoRoot(), "LogForesight.Tests", "tools", "ui-global-asserts.json"));
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        Assert.Contains(doc.RootElement.EnumerateArray(), e => e.GetProperty("name").GetString() == "控制項名稱");
    }
}
