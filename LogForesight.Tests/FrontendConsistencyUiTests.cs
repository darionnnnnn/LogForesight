using System.Text.RegularExpressions;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 回饋第 45 輪批次 A4：前端 bug 修正與重複判定收斂的守門。
///
/// 這裡刻意不對「整個檔案」做 Assert.Contains——大型頁面檔案裡同一段字串到處都有，
/// 整檔斷言等於沒有斷言。每條都先把目標函式主體切出來（並確認切到非空），再對主體斷言。
/// </summary>
public class FrontendConsistencyUiTests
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

    private static string JsDir(params string[] parts)
    {
        var segments = new List<string> { FindRepoRoot(), "LogForesight.Web", "wwwroot", "js" };
        segments.AddRange(parts);
        return Path.Combine(segments.ToArray());
    }

    /// <summary>建立抑制的舊筆比對與 409 處理只有一份：其他模組直接送出就會漏掉。</summary>
    [Fact]
    public void 建立抑制的請求只從一個模組送出()
    {
        var offenders = Directory.GetFiles(JsDir(), "*.js", SearchOption.AllDirectories)
            .Where(path => Path.GetFileName(path) != "suppression-post.js")
            .Where(path => System.Text.RegularExpressions.Regex.IsMatch(
                File.ReadAllText(path), @"api\.post\(\s*[`'""][^`'""]*suppressions"))
            .Select(Path.GetFileName)
            .ToList();

        Assert.Empty(offenders);
        Assert.Contains("api.post(path, body", File.ReadAllText(JsDir("core", "suppression-post.js")));
    }

    [Fact]
    public void 下拉選項明確指定前景與背景色_避免Chrome選項文字空白()
    {
        var css = SiteCss.Read();
        var match = System.Text.RegularExpressions.Regex.Match(css, @"select option,\s*select optgroup\s*\{(?<body>[^}]*)\}");
        Assert.True(match.Success, "樣式表必須有 select option／optgroup 規則");
        Assert.Contains("color: var(--lf-text)", match.Groups["body"].Value);
        Assert.Contains("background-color:", match.Groups["body"].Value);
        Assert.Matches(@"select\s*\{\s*color-scheme:\s*light;", css);
        // 多選清單的已選取項目不得被上面的底色規則蓋掉
        Assert.Matches(@"select\[multiple\] option:checked\s*\{[^}]*background-color:", css);
    }

    [Fact]
    public void KPI副標最多兩行_空佔位保留兩行高()
    {
        var css = SiteCss.Read();
        var sub = Regex.Match(css, @"\.lf-kpi-card__sub\s*\{(?<body>[^}]*)\}");
        Assert.True(sub.Success);
        Assert.Contains("-webkit-line-clamp: 2", sub.Groups["body"].Value);
        Assert.Contains("min-height: 2.5em", sub.Groups["body"].Value);
        Assert.DoesNotContain("nowrap", sub.Groups["body"].Value);
        // 大字級＋1200px 附近：組寬下限不得超過容器，否則橫向捲動
        Assert.Matches(@"min-width:\s*min\(calc\(var\(--lf-kpi-count", css);
    }

    private static string ReadJs(params string[] parts)
    {
        var path = JsDir(parts);
        Assert.True(File.Exists(path), $"找不到檔案: {path}");
        return File.ReadAllText(path);
    }

    /// <summary>
    /// 從 header（函式或事件處理的起始樣式）之後的第一個 '{' 起，做大括號配對取出主體。
    /// 掃描時跳過字串與樣板字面值、行／區塊註解，避免裡面的大括號干擾配對。
    /// </summary>
    private static string ExtractBody(string js, string headerPattern)
    {
        var match = Regex.Match(js, headerPattern);
        Assert.True(match.Success, $"找不到起始樣式: {headerPattern}");

        var open = js.IndexOf('{', match.Index + match.Length - 1);
        Assert.True(open >= 0, $"起始樣式之後找不到 '{{': {headerPattern}");

        var depth = 0;
        for (var i = open; i < js.Length; i++)
        {
            var c = js[i];
            switch (c)
            {
                case '\'':
                case '"':
                case '`':
                    i = SkipString(js, i);
                    continue;
                case '/' when i + 1 < js.Length && js[i + 1] == '/':
                    i = js.IndexOf('\n', i);
                    if (i < 0) i = js.Length - 1;
                    continue;
                case '/' when i + 1 < js.Length && js[i + 1] == '*':
                    i = js.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    Assert.True(i >= 0, "區塊註解沒有結尾");
                    i += 1;
                    continue;
                case '{':
                    depth++;
                    break;
                case '}':
                    depth--;
                    if (depth == 0)
                    {
                        var body = js.Substring(open, i - open + 1);
                        Assert.False(string.IsNullOrWhiteSpace(body), $"擷取到空主體: {headerPattern}");
                        return body;
                    }

                    break;
            }
        }

        Assert.Fail($"大括號沒有配對成功: {headerPattern}");
        return string.Empty;
    }

    /// <summary>擷取某個模組的 import 名單（大括號內容），確認擷取到非空。</summary>
    private static string ExtractImportList(string js, string modulePath)
    {
        var pattern = @"import\s*\{([^}]*)\}\s*from\s*'" + Regex.Escape(modulePath) + "';";
        var match = Regex.Match(js, pattern);
        Assert.True(match.Success, $"找不到 import ... from '{modulePath}'");
        var list = match.Groups[1].Value;
        Assert.False(string.IsNullOrWhiteSpace(list), $"'{modulePath}' 的 import 名單是空的");
        return list;
    }

    /// <summary>回傳字串字面值結尾引號的索引。樣板字面值內的 ${} 也一併吃掉。</summary>
    private static int SkipString(string js, int start)
    {
        var quote = js[start];
        for (var i = start + 1; i < js.Length; i++)
        {
            if (js[i] == '\\')
            {
                i++;
                continue;
            }

            if (quote == '`' && js[i] == '$' && i + 1 < js.Length && js[i + 1] == '{')
            {
                var depth = 0;
                for (var k = i + 1; k < js.Length; k++)
                {
                    if (js[k] == '{') depth++;
                    else if (js[k] == '}')
                    {
                        depth--;
                        if (depth == 0) { i = k; break; }
                    }
                }

                continue;
            }

            if (js[i] == quote) return i;
        }

        Assert.Fail("字串字面值沒有結尾");
        return start;
    }

    // ── C1：排程頁「執行模式」下拉的未定義變數 ──────────────────────────

    [Fact]
    public void C1_執行模式UI不再引用未定義的daysWrap()
    {
        var runs = ReadJs("pages", "runs.js");

        // Runs.cshtml 的「立即執行」modal 內沒有任何天數包裝元素（run-now-backfill 是恆常顯示的
        // 輸入框、沒有 id 包裝層），所以修法是直接移除該行，而不是改指向某個元素。
        var cshtml = File.ReadAllText(Path.Combine(
            FindRepoRoot(), "LogForesight.Web", "Views", "Pages", "Runs.cshtml"));
        Assert.DoesNotContain("daysWrap", cshtml);
        Assert.DoesNotContain("daysWrap", runs);

        // 主體仍要具備原有的警示與非預設模式分支
        var body = ExtractBody(runs, @"function updateRerunModeUI\(\)");
        Assert.Contains("run-now-rerun-warning", body);
        Assert.Contains("config.consequence", body);
    }

    // ── C2：AI 判讀失敗不得鎖死按鈕 ────────────────────────────────────

    [Fact]
    public void C2_AI判讀只有成功才鎖按鈕()
    {
        var js = ReadJs("pages", "record-detail.js");
        var handler = ExtractBody(js, @"button\.addEventListener\('click', async event => ");

        Assert.Contains("disabled = true", handler);

        // finally 區塊內不得有 disabled = true——逾時／失敗也會走 finally，鎖了就只能重整整頁
        var finallyBody = ExtractBody(handler, @"\}\s*finally\s*");
        Assert.Contains("restore()", finallyBody);
        Assert.DoesNotContain("disabled", finallyBody);

        // catch 區塊（失敗路徑）同樣不得鎖
        var catchBody = ExtractBody(handler, @"\}\s*catch\s*");
        Assert.DoesNotContain("disabled", catchBody);

        // 成功路徑（renderAiText 那一支）才鎖
        var successIndex = handler.IndexOf("renderAiText(", StringComparison.Ordinal);
        Assert.True(successIndex > 0, "找不到成功路徑的 renderAiText 呼叫");
        var lockIndex = handler.IndexOf("disabled = true", StringComparison.Ordinal);
        Assert.True(lockIndex > successIndex, "鎖定按鈕必須發生在成功取得判讀結果之後");
    }

    // ── C3：PRTG 結構同步的啟動／停止四個處理都要有 catch ─────────────

    [Theory]
    [InlineData("runs.js", @"function bindPrtgSync\(\)")]
    [InlineData("prtg-admin.js", @"function bindStructureSync\(\)")]
    public void C3_結構同步啟動與停止都有catch(string file, string headerPattern)
    {
        var js = ReadJs("pages", file);
        var binder = ExtractBody(js, headerPattern);

        if (file == "runs.js")
        {
            Assert.DoesNotContain("prtg-structure-sync/start", binder);
        }

        var actions = file == "runs.js" ? new[] { "cancel" } : new[] { "start", "cancel" };
        foreach (var action in actions)
        {
            var marker = $"prtg-structure-sync/{action}";
            var at = binder.IndexOf(marker, StringComparison.Ordinal);
            Assert.True(at > 0, $"{file} 找不到 {marker}");

            // 取該 api.post 所在的 try 區塊到後續的 finally，確認中間有 catch
            var tryAt = binder.LastIndexOf("try {", at, StringComparison.Ordinal);
            Assert.True(tryAt > 0, $"{file}/{action} 找不到所屬的 try");
            var finallyAt = binder.IndexOf("finally", at, StringComparison.Ordinal);
            Assert.True(finallyAt > at, $"{file}/{action} 找不到 finally");

            var segment = binder.Substring(tryAt, finallyAt - tryAt);
            Assert.False(string.IsNullOrWhiteSpace(segment));
            Assert.Contains("catch", segment);
        }
    }

    // ── C4：規則驗證鈕要有 withBusy ───────────────────────────────────

    [Fact]
    public void C4_規則驗證鈕有withBusy防連點()
    {
        var js = ReadJs("pages", "rules.js");
        var handler = ExtractBody(js, @"document\.getElementById\('rule-validate'\)\.addEventListener\('click', async [^\r\n]*=> ");

        Assert.Contains("withBusy(", handler);
        Assert.Contains("restore()", handler);
        Assert.Contains("/api/rules/validate", handler);
    }

    // ── C5：spinner 文字 helper 收斂到 core/ui.js ─────────────────────

    [Fact]
    public void C5_SpinnerText僅在coreUi定義並由兩頁呼叫()
    {
        var ui = ReadJs("core", "ui.js");
        Assert.Contains("export function setSpinnerText(", ui);
        var helper = ExtractBody(ui, @"export function setSpinnerText\(container, text\)");
        Assert.Contains("renderSpinner(container, text)", helper);
        Assert.Contains("spinner-border", helper);

        foreach (var file in new[] { "runs.js", "prtg-admin.js" })
        {
            var js = ReadJs("pages", file);

            // 定義為零命中（含改名殘留的舊私有版本）
            Assert.DoesNotContain("function setSpinnerText", js);
            Assert.DoesNotContain("SpinnerText(container, text) {", js);

            // 呼叫與 import 為有命中
            Assert.Contains("setSpinnerText(", js);
            Assert.Contains("setSpinnerText", ExtractImportList(js, "../core/ui.js"));
        }
    }

    // ── C6：aiAvailable 判定收斂到 core/api.js ────────────────────────

    [Fact]
    public void C6_AI可用性收斂到coreApi()
    {
        var api = ReadJs("core", "api.js");
        Assert.Contains("export async function getAiAvailable(", api);

        var fn = ExtractBody(api, @"export async function getAiAvailable\(\)");
        Assert.Contains("/api/ai/status", fn);
        Assert.Contains("aiAvailableCache", fn);
        // 取不到回 null＝還不知道：只做真值判斷的呼叫端仍當不可用，但排程頁比對明確的 false，
        // 暫時性網路失敗才不會被畫成「AI 服務未設定」
        Assert.Contains("return null;", fn);
        Assert.DoesNotContain("return false;", fn);
    }

    [Fact]
    public void C6_Pages底下不得再直接呼叫AiStatus端點()
    {
        var pagesDir = JsDir("pages");
        Assert.True(Directory.Exists(pagesDir), $"找不到目錄: {pagesDir}");

        var offenders = Directory.GetFiles(pagesDir, "*.js", SearchOption.AllDirectories)
            .Where(f => File.ReadAllText(f).Contains("/api/ai/status", StringComparison.Ordinal))
            .Select(Path.GetFileName)
            .ToList();

        Assert.Empty(offenders);
    }

    [Theory]
    [InlineData("runs.js")]
    [InlineData("records.js")]
    [InlineData("record-detail.js")]
    [InlineData("dashboard.js")]
    [InlineData("netiq.js")]
    public void C6_五個頁面改為匯入getAiAvailable(string file)
    {
        var js = ReadJs("pages", file);
        Assert.Contains("getAiAvailable", ExtractImportList(js, "../core/api.js"));
        Assert.Contains("getAiAvailable(", js);
    }

    [Fact]
    public void C7_Pages與Core底下不得以含插值的樣板字串指派innerHTML()
    {
        // core 也要掃：core 的共用元件（modal 工廠、按鈕忙碌狀態）被全站呼叫，
        // 參數來自各頁，一處插值等於全站都有注入點。目前無允許清單。
        var dirs = new[] { JsDir("pages"), JsDir("core") };
        foreach (var dir in dirs)
            Assert.True(Directory.Exists(dir), $"找不到目錄: {dir}");

        var offenders = dirs
            .SelectMany(dir => Directory.GetFiles(dir, "*.js", SearchOption.AllDirectories))
            .SelectMany(f => HtmlSinkViolations(File.ReadAllText(f)).Select(v => $"{Path.GetRelativePath(JsDir(), f)}：{v}"))
            .ToList();

        Assert.Empty(offenders);
    }

    /// <summary>
    /// 允許清單式判準：HTML 字串寫入點（innerHTML／outerHTML 指派、insertAdjacentHTML、document.write）
    /// 只接受不含插值的字串字面值。字串串接、變數、函式回傳值、含 ${} 的樣板一律算違規——
    /// 只比對「樣板字串含插值」的舊判準擋不住 el.innerHTML = '&lt;b&gt;' + name 與 el.innerHTML = html。
    /// </summary>
    internal static List<string> HtmlSinkViolations(string js)
    {
        var hits = new List<string>();
        var sink = new Regex(@"(?:\b(?:inner|outer)HTML\s*\+?=|\binsertAdjacentHTML\s*\(\s*[^,]+,|\bdocument\.write(?:ln)?\s*\()\s*", RegexOptions.Compiled);
        foreach (Match m in sink.Matches(js))
        {
            var rest = js.Substring(m.Index + m.Length);
            if (!IsPlainLiteralExpression(rest)) hits.Add(js.Substring(m.Index, Math.Min(60, js.Length - m.Index)).Split('\n')[0]);
        }
        return hits;
    }

    /// <summary>從 rest 開頭讀一個字串字面值，且字面值之後直接是 ; ) 或換行（不得再串接）</summary>
    private static bool IsPlainLiteralExpression(string rest)
    {
        if (rest.Length == 0 || rest[0] is not ('\'' or '"' or '`')) return false;
        var quote = rest[0];
        var i = 1;
        for (; i < rest.Length; i++)
        {
            if (rest[i] == '\\') { i++; continue; }
            if (quote == '`' && rest[i] == '$' && i + 1 < rest.Length && rest[i + 1] == '{') return false;
            if (rest[i] == quote) break;
        }
        if (i >= rest.Length) return false;
        var after = rest.Substring(i + 1).TrimStart(' ', '\t');
        return after.Length == 0 || after[0] is ';' or ')' or '\n' or '\r' or ',';
    }

    [Theory]
    [InlineData("el.innerHTML = '<b>' + name;")]
    [InlineData("el.innerHTML = html;")]
    [InlineData("el.innerHTML = `<b>${name}</b>`;")]
    [InlineData("el.outerHTML += build();")]
    [InlineData("el.insertAdjacentHTML('beforeend', html);")]
    [InlineData("document.write(x);")]
    public void C7_判準抓得到串接變數與插值三種寫法(string js) => Assert.NotEmpty(HtmlSinkViolations(js));

    [Theory]
    [InlineData("li.innerHTML = '<span class=\"page-link\">…</span>';")]
    [InlineData("el.innerHTML = `\n  <div class=\"x\"></div>\n`;")]
    public void C7_判準放行不含插值的字面值(string js) => Assert.Empty(HtmlSinkViolations(js));

    [Fact]
    public void D3_主機頁狀態徽章涵蓋四種PRTG提示()
    {
        var js = ReadJs("pages", "hosts.js");
        Assert.Contains("host.prtgHint", js);
        Assert.Contains("host.prtgHintStale", js);
        Assert.Contains("case 'down': text = 'PRTG 監測異常'; variant = 'danger'", js);
        Assert.Contains("case 'up': text = 'PRTG 有回應，原因待查'; variant = 'warning'", js);
        Assert.Contains("case 'unknown': text = 'PRTG 無資料'; variant = 'secondary'", js);
        Assert.Contains("case 'no-map': text = '沒有對應 PRTG'; variant = 'secondary'", js);
        Assert.Contains("（資料較舊）", js);
        Assert.Contains("prtgHintBadge(host)", js);
    }

    [Fact]
    public void 儀表板待派工問題卡_pendingDispatch為null不建卡_點卡進待派頁籤()
    {
        var js = ReadJs("pages", "dashboard.js");
        Assert.Contains("if (data.pendingDispatch)", js);
        Assert.Contains("'/work-orders#gaps'", js);
        Assert.Contains("label: '待派工問題'", js);
        Assert.Contains("'超過上限'", js);
        // 卡片副標改為「可以派 N 個、派不出去 M 個」兩段分開寫（第 81 輪批次 F，A3）
        Assert.Contains("可以派 ${formatNumber(dispatchable)} 個、派不出去 ${formatNumber(unassignable)} 個", js);
    }

    [Fact]
    public void D3_儀表板未回報卡依PRTG失聯數切換提示()
    {
        var js = ReadJs("pages", "dashboard.js");
        Assert.Contains("data.silentHostsPrtgDownCount > 0", js);
        Assert.Contains("台有 PRTG 監測項目異常", js);
        // WEB-SPEC §9.1：這句放卡片 tooltip，不佔副標
        Assert.Contains("title: '沒回報 ≠ 沒問題'", js);
    }

    [Fact]
    public void 風險日來源佐證有界顯示且不產生原始參照連結或HTML()
    {
        var js = ReadJs("pages", "record-detail.js");
        var block = ExtractBody(js, @"function sourceEvidenceBlock\(issue\)");
        Assert.Contains("slice(0, 64)", block);
        Assert.Contains("['主機', hostLabel(item.exactHostKey)]", block);
        Assert.Contains("key || '未知'", block);
        Assert.Contains("item.exactResourceKey || '未知'", block);
        Assert.Contains("['時間／時段', '未知']", block);
        // 沒有值的「時間依據」「來源事件編號」不逐筆印，警語在摘要行（第 73 輪 E；第 81 輪批次 T 改成白話與當地時間）
        Assert.Contains("if (item.nativeReference) row.appendChild(sourceLine([['來源事件編號', item.nativeReference]]", block);
        Assert.Contains("disclosure('技術細節', list", block);
        // 欄位名與值分開包裝，一律寫 textContent（實際輸出的文字由 record-detail-issue-cell.behavior.mjs 守住）
        Assert.Contains("keyEl.textContent = `${key}：`", block);
        Assert.Contains("valueEl.textContent = value", block);
        Assert.DoesNotContain("innerHTML", block);
        Assert.DoesNotContain("href", block);
        // 內部用語不再出現在畫面（反例由行為測試 sourceEvidenceNoInternalPhrases 先確認守門會中）
        Assert.DoesNotContain("群組顯示時段不是來源時間窗", js);
        Assert.DoesNotContain("無時間解讀，不能推定連續狀態", js);
        Assert.DoesNotContain("原生參照", js);
    }

    [Fact]
    public void 風險報告待補狀態接到詳情提示與主機時間軸標記()
    {
        var detailJs = ReadJs("pages", "record-detail.js");
        Assert.Contains("currentDetail.riskReportPending !== true", ExtractBody(detailJs, @"async function loadReports\(\)"));
        Assert.Contains("風險報告待補，背景自動重試；舊報告仍保留。", detailJs);

        var hostJs = ReadJs("pages", "host-detail.js");
        var timeline = ExtractBody(hostJs, @"function renderTimeline\(detail\)");
        Assert.Contains("day.riskReportPending === true", timeline);
        Assert.Contains("cell.setAttribute('aria-label'", timeline);
        Assert.Contains("風險報告待補，背景自動重試", timeline);
    }

    [Fact]
    public void 案件授與主機頁不把裁剪後的空資料顯示成全主機結論或載入PRTG對應()
    {
        var hostJs = ReadJs("pages", "host-detail.js");
        Assert.Contains("function renderCaseGrantScopeNotice(container, message)", hostJs);
        // 說明文字只走 statusNote（內部 textContent），不把授權範圍說明當 HTML 解析
        var notice = ExtractBody(hostJs, @"function renderCaseGrantScopeNotice\(container, message\)");
        Assert.Contains("statusNote('info', message)", notice);
        Assert.DoesNotContain("innerHTML", notice);
        Assert.Contains("if (detail.caseGrantOnly === true)", ExtractBody(hostJs, @"function renderTimeline\(detail\)"));
        Assert.Contains("交辦授與只包含被交辦的問題；此頁不顯示整台主機的時間軸。", hostJs);
        Assert.Contains("交辦授與只包含被交辦的問題；此頁不顯示整台主機的問題摘要。", hostJs);
        var load = ExtractBody(hostJs, @"async function load\(\)");
        Assert.Contains("if (detail.caseGrantOnly === true)", load);
        Assert.Contains("loadPrtgMapping();", load);
        Assert.Contains("交辦授與只包含被交辦的問題；不顯示主機整體的 PRTG 對應資訊。", hostJs);
    }

    [Fact]
    public void 交辦單回覆旗標與處理人頁無權時不卡載入()
    {
        var detailJs = ReadJs("pages", "work-order-detail.js");
        var handlerJs = ReadJs("pages", "handler-detail.js");
        Assert.Contains("viewerCanReply", detailJs);
        Assert.Contains("viewerCanReply", handlerJs);
        Assert.Contains("viewerIsPreviousHandler", detailJs);
        Assert.Contains("只能檢視自己的交辦", handlerJs);
        Assert.Contains("canViewHandlerPage(user, userId)", ExtractBody(handlerJs, @"async function load\(\)"));
        Assert.Contains("export function canViewHandlerPage(", ReadJs("core", "api.js"));
        foreach (var page in new[] { "host-detail.js", "record-detail.js", "records.js", "work-order-detail.js" })
            Assert.Contains("canViewHandlerPage(", ReadJs("pages", page));
    }

    [Fact]
    public void 三個手動派工入口都走派工人選端點且不再拉全部使用者()
    {
        foreach (var page in new[] { "records.js", "work-order-detail.js", "handling-panel.js" })
        {
            var js = ReadJs("pages", page);
            Assert.Contains("work-orders/candidates", js);
            Assert.DoesNotContain("api/admin/users", js);
            Assert.Contains("candidatesToUserOptions", js);
        }

        var ui = ReadJs("core", "ui.js");
        Assert.Contains("export function candidatesToUserOptions(", ui);
        Assert.Contains("Array.isArray(user.badges)", ui);
    }

    [Fact]
    public void 回覆與交辦modal_即時檢查預計完成日_派工成功帶單號連結_取消交辦文字依通知開關()
    {
        foreach (var page in new[] { "issue-status-reply.js", "records.js" })
        {
            var js = ReadJs("pages", page);
            Assert.Contains("預計完成日不可早於今天", js);
            Assert.Contains("aria-live", js);
        }

        Assert.Contains("/work-orders/", ReadJs("pages", "records.js"));
        Assert.Contains("mailNotifyText", ReadJs("pages", "work-order-detail.js"));
        Assert.Contains("mailWorkOrdersEnabled", ReadJs("core", "mail-notify.js"));
    }

    [Fact]
    public void 日層級指派改為預覽後確認一次送出_下拉變更不直接寫入()
    {
        var js = ReadJs("pages", "handling-panel.js");
        Assert.Contains("handling/assign/preview", js);

        // select 的 change 處理函式只負責切換「指派」按鈕：起 15 行內不得出現 api.put
        var lines = js.Split('\n');
        var start = Array.FindIndex(lines, l => l.Contains("addEventListener('change'"));
        Assert.True(start >= 0, "找不到 change 事件處理");
        var window = string.Join("\n", lines.Skip(start).Take(15));
        Assert.DoesNotMatch(@"api\.put", window);

        // 整個檔案只在確認後的送出函式裡寫入一次指派
        Assert.Single(Regex.Matches(js, @"api\.put\(base"));
    }

    /// <summary>
    /// 側欄徽章輪詢（回饋第 56 輪）：全站唯一的徽章計時器在 core/badges.js（走 pollWhile），
    /// 且分頁隱藏時暫停、回到前景立即刷新；各頁不得另開計時器、訂閱 lf:badges 即可。
    /// </summary>
    [Fact]
    public void 徽章輪詢_badges_js恰一個pollWhile且背景分頁暫停_各頁不另開計時器()
    {
        const string timerCall = "setInterval(";
        var badges = ReadJs("core", "badges.js");
        // 全站唯一的徽章計時器走共用輪詢出口 pollWhile（背景分頁暫停、回前景立即刷新由它處理）
        Assert.Single(Regex.Matches(badges, Regex.Escape("pollWhile(")));
        Assert.Contains("pauseWhenHidden: true", badges);
        Assert.DoesNotContain(timerCall, badges);
        Assert.Contains("'lf:badges'", badges);
        Assert.Contains("/api/work-orders/unread-count", badges);
        Assert.Contains("/api/handlers/me/badge", badges);

        foreach (var file in new[] { new[] { "core", "layout.js" }, new[] { "pages", "work-orders.js" }, new[] { "pages", "work-order-detail.js" } })
            Assert.DoesNotContain(timerCall, ReadJs(file));

        var layout = ReadJs("core", "layout.js");
        Assert.Contains("startBadgePolling(user)", layout);
        Assert.Contains("badgeSource = 'unread-replies'", layout);
        Assert.DoesNotContain("function loadMyWorkBadge", layout);
    }

    [Fact]
    public void 未讀回覆與退回_前端接線_seen與return與unreadOnly與lf_badges訂閱()
    {
        var detail = ReadJs("pages", "work-order-detail.js");
        Assert.Contains("/seen", detail);
        Assert.Contains("/return", detail);
        Assert.Contains("退回處理人", detail);
        // 退回鈕是次要動作：經 button() 工廠建立、不指定 primary／danger 變體（預設 outline-secondary），且開 modal
        Assert.Contains("button('退回處理人', { size: null, opens: 'dialog'", detail);

        var orders = ReadJs("pages", "work-orders.js");
        Assert.Contains("unreadOnly", orders);
        Assert.Contains("lf:badges", orders);
        Assert.Contains("新回覆", orders);
        Assert.Contains("title: '靜音暫停的交辦單'", orders);
    }

    [Fact]
    public void 日期數字格式走format_js單一出口_pages不得直接toLocale顯示()
    {
        // 日期／時間／數字顯示一律走 core/format.js（formatDate／formatDateTime／formatTime／
        // toLocalDateString／formatNumber）；toLocaleLowerCase 這類字串比對不在此限（pattern 要帶 "("）。
        // 允許清單：目前沒有任何例外。runs.js 的 Date 運算只有 getFullYear 做計算、不呼叫 toLocale*。
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pagesDir = JsDir("pages");
        var offenders = new List<string>();
        foreach (var file in Directory.GetFiles(pagesDir, "*.js"))
        {
            if (allowed.Contains(Path.GetFileName(file))) continue;
            var text = File.ReadAllText(file);
            foreach (var api in new[] { "toLocaleString(", "toLocaleDateString(", "toLocaleTimeString(" })
            {
                if (text.Contains(api, StringComparison.Ordinal)) offenders.Add($"{Path.GetFileName(file)}: {api}");
            }
        }

        Assert.True(offenders.Count == 0, "以下頁面直接呼叫 toLocale*，請改走 core/format.js：" + string.Join("; ", offenders));
    }

    [Fact]
    public void 載入中文字走renderSpinner_pages不得直接寫載入中純文字()
    {
        // 只允許 renderSpinner(…, '載入中…') 的呼叫；下拉選項無法放 spinner，列入允許清單（prtg-admin.js 的 new Option）。
        var offenders = new List<string>();
        foreach (var file in Directory.GetFiles(JsDir("pages"), "*.js"))
        {
            foreach (var line in File.ReadAllLines(file))
            {
                if (!line.Contains("'載入中…'", StringComparison.Ordinal)) continue;
                if (line.Contains("renderSpinner(", StringComparison.Ordinal)) continue;
                if (line.Contains("new Option('載入中…'", StringComparison.Ordinal)) continue;
                offenders.Add($"{Path.GetFileName(file)}: {line.Trim()}");
            }
        }

        // 頁面殼用 lf-pending，文字由樣式表補
        var views = Path.GetFullPath(Path.Combine(JsDir("pages"), "..", "..", "..", "Views"));
        offenders.AddRange(Directory.GetFiles(views, "*.cshtml", SearchOption.AllDirectories)
            .Where(f => File.ReadAllText(f).Contains("載入中…", StringComparison.Ordinal)).Select(f => Path.GetFileName(f)));

        Assert.True(offenders.Count == 0, "以下位置直接寫「載入中…」，請改用 renderSpinner／renderLoading／withBusy：" + string.Join("; ", offenders));
    }

    [Fact]
    public void 日期格式化只有format_js一份_handler與work_orders與prtg_admin與rules已收斂()
    {
        foreach (var page in new[] { "handler-detail.js", "work-orders.js", "prtg-admin.js", "rules.js" })
        {
            var js = ReadJs("pages", page);
            Assert.DoesNotContain("padStart(2", js);
        }

        Assert.Contains("export function formatTime(", ReadJs("core", "format.js"));
        Assert.Contains("formatTime(", ReadJs("pages", "prtg-calibration.js"));
    }

    [Fact]
    public void 交辦單詳情頁_改派註記由後端給姓名_前端不再用id翻譯也不自己推原處理人()
    {
        var js = ReadJs("pages", "work-order-detail.js");

        Assert.DoesNotContain("fetchCandidates([])", js);
        Assert.DoesNotContain("handlerNameCache", js);
        Assert.DoesNotContain("(\\d+)→(\\d+)", js);
        Assert.Contains("viewerIsPreviousHandler", js);
    }

    [Fact]
    public void 交辦單詳情頁_返回連結傳純站內路徑_backLinkNode自己補站台前綴()
    {
        var js = ReadJs("pages", "work-order-detail.js");

        Assert.DoesNotContain("backLink: { href: appUrl(", js);
    }

    [Fact]
    public void 狀態徽章資料只有handling_statuses一份_各頁不再自己從目錄衍生()
    {
        var catalog = ReadJs("core", "handling-statuses.js");
        Assert.Contains("export function statusBadgeMeta(", catalog);
        Assert.Contains("export function statusVariant(", catalog);

        foreach (var page in new[] { "handler-detail.js", "work-order-detail.js", "handling-panel.js", "record-detail.js" })
        {
            var js = ReadJs("pages", page);
            Assert.DoesNotContain("MEMBER_STATUS_META", js);
            Assert.DoesNotContain("ISSUE_HISTORY_STATUS_VARIANTS", js);
            Assert.DoesNotContain("statusVariantOf", js);
        }
    }

    [Theory]
    [InlineData("dashboard.js")]
    [InlineData("reports.js")]
    [InlineData("user-detail.js")]
    public void KPI卡列四頁一律走kpiStrip_不再手刻欄格(string page)
    {
        var js = ReadJs("pages", page);
        Assert.DoesNotContain("col-6 col-lg-3", js);
        Assert.DoesNotContain("statCard", js);
        Assert.Contains("kpiStrip(", js);
    }

    [Fact]
    public void kpiStrip只定義在coreUi_其餘JS不得另寫一份()
    {
        var definitions = Directory.EnumerateFiles(JsDir(), "*.js", SearchOption.AllDirectories)
            .Where(p => Regex.IsMatch(File.ReadAllText(p), @"function\s+kpiStrip\s*\("))
            .Select(p => Path.GetRelativePath(JsDir(), p).Replace('\\', '/'))
            .ToList();
        Assert.Equal(new[] { "core/ui.js" }, definitions);
    }

    [Fact]
    public void 頁面不得再宣告已上提到core的共用儲存格與類別查表()
    {
        // 這些共用函式／常數只在 core/format.js、core/ui.js 定義一次；頁面本地同名宣告會蓋過 import，
        // 內嵌 CATEGORY_NAMES[x] 查表則繞過 categoryName() 單一出口。
        var banned = new[]
        {
            new Regex(@"function\s+severityCell\s*\("),
            new Regex(@"function\s+issueSeverityCell\s*\("),
            new Regex(@"function\s+renderUpdatedAt\s*\("),
            new Regex(@"function\s+issueDensityCell\s*\("),
            new Regex(@"function\s+renderPager\s*\("),
            new Regex(@"const\s+CATEGORY_NAMES\b"),
            new Regex(@"const\s+SEVERITY_ORDER\b"),
            new Regex(@"CATEGORY_NAMES\s*\["),
            new Regex(@"function\s+renderIssueCell\s*\("),
            new Regex(@"function\s+dueCell\s*\("),
            new Regex(@"const\s+ORIGIN_LABELS\b"),
            new Regex(@"function\s+loadRunHint\s*\("),
            new Regex(@"const\s+PRTG_SENSOR_CATEGORY_LABELS\b"),
        };
        // runs.js 的 statusText(detail) 是批次執行狀態文字，與處理狀態儲存格同名不同語意，不在此列
        var statusTextRx = new Regex(@"function\s+statusText\s*\(");
        // 數值就緒度頁的類別顯示一律走 core/prtg-sensor-categories.js，不得再內嵌 switch 對照
        var categorySwitchRx = new Regex(@"case\s+'(cpu|memory|disk|availability|traffic|hardware)'");
        var files = Directory.GetFiles(JsDir("pages"), "*.js", SearchOption.AllDirectories);
        Assert.NotEmpty(files);
        var offenders = new List<string>();
        foreach (var path in files)
        {
            var text = File.ReadAllText(path);
            var name = Path.GetFileName(path);
            foreach (var rx in banned)
            {
                if (rx.IsMatch(text)) offenders.Add($"{name}：{rx}");
            }
            if (name != "runs.js" && statusTextRx.IsMatch(text)) offenders.Add($"{name}：{statusTextRx}");
            if (name == "prtg-value-readiness.js" && categorySwitchRx.IsMatch(text)) offenders.Add($"{name}：{categorySwitchRx}");
        }

        Assert.True(offenders.Count == 0, "頁面仍有已上提的本地宣告或內嵌查表: " + string.Join("; ", offenders));
    }

    [Fact]
    public void 規則頁sensor分類選項文字等於core字典label()
    {
        var cshtml = File.ReadAllText(Path.Combine(FindRepoRoot(), "LogForesight.Web", "Views", "Pages", "Rules.cshtml"));
        var select = Regex.Match(cshtml, @"<select[^>]*id=""rule-prtg-sensor-category""[^>]*>(?<body>.*?)</select>", RegexOptions.Singleline);
        Assert.True(select.Success, "找不到 rule-prtg-sensor-category 下拉");
        var options = Regex.Matches(select.Groups["body"].Value, @"<option value=""(?<v>[^""]*)"">(?<t>[^<]*)</option>")
            .Select(m => (value: m.Groups["v"].Value, text: m.Groups["t"].Value.Trim()))
            .Where(o => o.value != "")
            .ToList();
        Assert.Equal(6, options.Count);

        // 字典：core/prtg-sensor-categories.js 內 key: { label: '…' } 的 label
        var dict = File.ReadAllText(JsDir("core", "prtg-sensor-categories.js"));
        foreach (var (value, text) in options)
        {
            var m = Regex.Match(dict, @"\b" + value + @"\s*:\s*\{\s*label:\s*'(?<l>[^']*)'");
            Assert.True(m.Success, $"字典缺少類別 {value}");
            Assert.Equal(m.Groups["l"].Value, text);
        }
    }

    [Fact]
    public void 數值就緒度頁類別顯示走core字典_availability顯示Ping_traffic顯示流量()
    {
        var page = ReadJs("pages", "prtg-value-readiness.js");
        Assert.Contains("prtgCategoryShort(", page);
        var dict = ReadJs("core", "prtg-sensor-categories.js");
        Assert.Matches(@"availability\s*:\s*\{\s*label:\s*'連通性',\s*short:\s*'Ping'", dict);
        Assert.Matches(@"traffic\s*:\s*\{\s*label:\s*'流量'", dict);
        var rules = ReadJs("pages", "rules.js");
        Assert.Contains("prtgCategoryLabel(", rules);
    }

    [Fact]
    public void KPI卡_hover規則只變陰影與邊框_不得位移()
    {
        var css = SiteCss.Read();
        // 所有選擇器含 lf-kpi 的規則區塊（含 hover／focus／一般狀態）都不得有 transform，transition 也不得列 transform
        var blocks = Regex.Matches(css, @"(?<sel>[^{}]*\.lf-kpi[^{}]*)\{(?<body>[^}]*)\}");
        Assert.NotEmpty(blocks);
        Assert.Contains(blocks, b => b.Groups["sel"].Value.Contains(":hover"));
        foreach (Match b in blocks)
        {
            Assert.DoesNotContain("transform", b.Groups["body"].Value);
        }

    }

    [Fact]
    public void 卡片滑過_只限可點的卡片且只換底色()
    {
        var css = Regex.Replace(SiteCss.Read(), @"/\*.*?\*/", "", RegexOptions.Singleline);
        var selectors = Regex.Matches(css, @"(?<sel>[^{}@;]+)\{")
            .SelectMany(m => Regex.Split(m.Groups["sel"].Value, @",(?![^()]*\))"))
            .Select(sel => sel.Trim())
            .ToList();

        // 不可點的卡片（頁首、處理狀態、狀態卡…）滑過不變色：不得有「所有卡片」層級的滑過規則。
        // 「.lf-card:hover」前面是開頭或組合子才算全卡；button.lf-card、.lf-card--clickable 是可點的卡
        var bare = selectors.Where(sel => Regex.IsMatch(sel, @"(^|[\s>+~])\.lf-card:hover")).ToList();
        Assert.True(bare.Count == 0, "不得對所有卡片設滑過樣式：" + string.Join(" | ", bare));

        // 可點的卡片：滑過只換底色（DESIGN-SYSTEM §5：陰影只給浮在內容上方的東西），只給滑鼠裝置，不位移
        var rule = Regex.Match(css, @"@media \(hover: hover\) and \(pointer: fine\)\s*\{\s*(?<sel>[^{}]*\.lf-card--clickable:hover[^{}]*)\{(?<body>[^}]*)\}");
        Assert.True(rule.Success, "可點卡片的滑過規則要放在 @media (hover: hover) and (pointer: fine) 內");
        // 停用的卡片按鈕不是可點的卡片：:not(:disabled)
        foreach (var expected in new[] { "a.lf-stat:hover .lf-card", "button.lf-card:not(:disabled):hover", ".lf-card--clickable:hover" })
            Assert.Contains(expected, rule.Groups["sel"].Value);
        var body = rule.Groups["body"].Value;
        Assert.Contains("background", body);
        foreach (var forbidden in new[] { "box-shadow", "border-color", "transform" })
            Assert.DoesNotContain(forbidden, body);

        // 其他任何 .lf-card 的滑過規則也不得加陰影或位移（格線內曾有一組覆寫陰影的規則）
        foreach (Match m in Regex.Matches(css, @"(?<sel>[^{}@;]*\.lf-card[^{}@;]*:hover[^{}@;]*)\{(?<body>[^}]*)\}"))
        {
            Assert.DoesNotContain("box-shadow", m.Groups["body"].Value);
            Assert.DoesNotContain("transform", m.Groups["body"].Value);
        }
    }

    [Fact]
    public void 儀表板揭露鈕_原生button帶aria且列印全部顯示()
    {
        var reveal = ReadJs("core", "reveal.js");
        Assert.Contains("document.createElement('button')", reveal);
        Assert.Contains("toggle.setAttribute('aria-expanded'", reveal);
        Assert.Contains("toggle.setAttribute('aria-controls'", reveal);

        var css = SiteCss.Read();
        var print = Regex.Match(css, @"@media print\s*\{\s*\.lf-kpi-grid > \[hidden\][\s\S]*?\.lf-reveal-bar\s*\{\s*display:\s*none !important;");
        Assert.True(print.Success, "列印樣式要還原被藏的卡並隱藏揭露鈕");
    }

    [Fact]
    public void 儀表板刪除的版面複述句不得回來()
    {
        var js = ReadJs("pages", "dashboard.js");
        var view = File.ReadAllText(Path.Combine(FindRepoRoot(), "LogForesight.Web", "Views", "Pages", "Dashboard.cshtml"));
        foreach (var removed in new[] { "批次分析算定'", "資料不完整或未讀取", "點選卡片檢視該類型", "影響最廣的前 5 個問題", "點列檢視該群組" })
        {
            Assert.DoesNotContain(removed, js);
            Assert.DoesNotContain(removed, view);
        }
    }
}
