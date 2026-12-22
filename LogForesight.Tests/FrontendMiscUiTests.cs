using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 第 59 輪 G4：對話面板換目標殘留、下載走 api 出口等前端小項的守門。
/// 只切出目標函式主體斷言，避免整檔斷言恆真。
/// </summary>
public class FrontendMiscUiTests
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

    private static string JsRoot() =>
        Path.Combine(FindRepoRoot(), "LogForesight.Web", "wwwroot", "js");

    private static string ReadPage(string file) =>
        File.ReadAllText(Path.Combine(JsRoot(), "pages", file)).Replace("\r\n", "\n");

    /// <summary>切出以 declaration 開頭的函式主體（含大括號配對），並確認非空</summary>
    private static string FunctionBody(string source, string declaration)
    {
        var start = source.IndexOf(declaration, StringComparison.Ordinal);
        Assert.True(start >= 0, $"找不到函式：{declaration}");
        var open = source.IndexOf('{', source.IndexOf(')', start));
        var depth = 0;
        for (var i = open; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}' && --depth == 0) return source.Substring(start, i - start + 1);
        }

        throw new InvalidOperationException($"函式未閉合：{declaration}");
    }

    [Fact]
    public void 系統健康背景工作表接上郵件帳本提示且不含案件字樣()
    {
        var source = ReadPage("health.js");
        var render = FunctionBody(source, "function renderBackgroundJobs(");
        Assert.Contains("mailLedgerNotice(detail.mailContributionLedger)", render);
        Assert.Contains("item: '郵件貢獻帳本'", render);
        var notice = FunctionBody(source, "function mailLedgerNotice(");
        Assert.DoesNotContain("案件", notice);
        Assert.DoesNotContain("innerHTML", notice);
    }

    [Fact]
    public void 頁面模組不得直接呼叫fetch或location_assign()
    {
        var pagesDir = Path.Combine(JsRoot(), "pages");
        var offenders = new List<string>();
        foreach (var file in Directory.GetFiles(pagesDir, "*.js"))
        {
            var text = File.ReadAllText(file);
            if (Regex.IsMatch(text, @"(?<![\w.])fetch\s*\(") || Regex.IsMatch(text, @"location\.assign\s*\("))
                offenders.Add(Path.GetFileName(file));
        }

        Assert.True(offenders.Count == 0,
            "頁面直接 fetch／location.assign 會繞過逾時、401 導頁與錯誤提示，改走 api.js：" + string.Join("、", offenders));
    }

    [Fact]
    public void 兩處下載都走api_download並以暫時連結儲存()
    {
        var calibration = FunctionBody(ReadPage("prtg-calibration.js"), "async function downloadPackage(");
        Assert.Contains("api.download(", calibration);
        Assert.Contains("saveBlobAsFile(", calibration);
        Assert.Contains("'danger'", calibration);

        var admin = ReadPage("prtg-admin.js");
        var exportIdx = admin.IndexOf("prtg-export?from=", StringComparison.Ordinal);
        Assert.True(exportIdx >= 0, "找不到 PRTG 匯出呼叫");
        var around = admin.Substring(Math.Max(0, exportIdx - 400), 1200);
        Assert.Contains("api.download(", around);
        Assert.Contains("saveBlobAsFile(", around);
        Assert.Contains("'danger'", around);

        var api = File.ReadAllText(Path.Combine(JsRoot(), "core", "api.js")).Replace("\r\n", "\n");
        var save = FunctionBody(api, "export function saveBlobAsFile(");
        Assert.Contains("URL.createObjectURL", save);
        Assert.Contains("URL.revokeObjectURL", save);
        Assert.Contains("removeChild", save);
    }

    [Fact]
    public void 對話面板以世代計數器丟棄舊回覆且收尾依是否已選問題決定輸入框()
    {
        var source = ReadPage("chat-panel.js");
        var reset = FunctionBody(source, "function resetConversation(");
        Assert.Contains("generationGuard.next()", reset);

        var submit = FunctionBody(source, "async function onSubmit(");
        Assert.Contains("const requestGeneration = generationGuard.next()", submit);
        Assert.Contains("!generationGuard.isCurrent(requestGeneration)", submit);
        Assert.Contains("setConversationControlsDisabled(true)", submit);
        Assert.DoesNotContain("issueKey:", source);
        Assert.Contains("focusKeys", submit);
    }

    [Fact]
    public void PRTG維護頁六個寫入點都先呼叫requireScopeRevision且不寫死runs路徑()
    {
        var admin = ReadPage("prtg-admin.js");
        Assert.DoesNotContain("'/runs'", admin);
        FunctionBody(admin, "function requireScopeRevision(");

        var sites = Regex.Matches(admin, @"expectedScopeRevision(:\s*|=\$\{)scopeRevision").Select(m => m.Index).ToList();
        Assert.Equal(6, sites.Count);
        foreach (var site in sites)
        {
            var before = admin.Substring(0, site);
            var guardIdx = before.LastIndexOf("requireScopeRevision()", StringComparison.Ordinal);
            var handlerIdx = before.LastIndexOf("addEventListener(", StringComparison.Ordinal);
            Assert.True(handlerIdx >= 0 && guardIdx > handlerIdx,
                $"寫入點（第 {before.Count(c => c == '\n') + 1} 行）所在的事件處理器沒有先呼叫 requireScopeRevision()");
        }

        var view = File.ReadAllText(Path.Combine(FindRepoRoot(), "LogForesight.Web", "Views", "Pages", "Prtg.cshtml"));
        Assert.Matches(@"id=""prtg-full-backfill-preview-result""[^>]*data-runs-url=", view);
    }

    [Fact]
    public void 詳情頁報告各自失敗不拖垮載入且批次儲存後重載經guardLoad()
    {
        var source = ReadPage("record-detail.js");
        var reports = FunctionBody(source, "async function loadReports(");
        Assert.Equal(2, Regex.Matches(reports, @"\.catch\(\(\) => null\)").Count);

        var saved = FunctionBody(source, "async function onBatchSaved(");
        Assert.Contains("loadPage()", saved);
        Assert.Contains("guardLoad(", FunctionBody(source, "function loadPage("));
        // 單筆抑制後的重載也走同一出口：明細請求是 silent，直接呼叫 load() 失敗時畫面沒有任何訊息
        Assert.DoesNotContain("await load();", source);
        Assert.DoesNotContain("await load();", saved);
    }

    [Fact]
    public void 主機清單的有無篩選與查詢參數共用同一份條件()
    {
        var hosts = ReadPage("hosts.js");
        var render = FunctionBody(hosts, "function render(");
        Assert.Contains("hasActiveFilter()", render);
        Assert.Contains("activeFilterEntries()", FunctionBody(hosts, "function hasActiveFilter("));
        Assert.Contains("activeFilterEntries()", FunctionBody(hosts, "function currentFilterParams("));
        Assert.Contains("'prtgMap'", FunctionBody(hosts, "function activeFilterEntries("));
    }

    [Fact]
    public void 預計完成日上限常數集中在處理狀態目錄且與後端一致()
    {
        var statuses = File.ReadAllText(Path.Combine(JsRoot(), "core", "handling-statuses.js"));
        var match = Regex.Match(statuses, @"export const MAX_DUE_DATE_DAYS = (\d+);");
        Assert.True(match.Success, "handling-statuses.js 找不到 MAX_DUE_DATE_DAYS");
        Assert.Equal(LogForesight.Web.Services.WorkOrderReplyService.MaxDueDateDays, int.Parse(match.Groups[1].Value));

        var reply = ReadPage("issue-status-reply.js");
        Assert.Contains("MAX_DUE_DATE_DAYS", reply);
        Assert.Matches(@"(?m)^\s*dueInput\.max = ", reply);   // 排除被註解掉的寫法

        var handler = ReadPage("handler-detail.js");
        Assert.Contains("MAX_DUE_DATE_DAYS", handler);
        Assert.DoesNotContain("const MAX_DUE_DATE_DAYS", handler);
    }

    [Fact]
    public void 負責人匯入確認文字說明既有負責人會被整組取代()
    {
        var imports = ReadPage("imports.js");
        var idx = imports.IndexOf("整組取代", StringComparison.Ordinal);
        Assert.True(idx >= 0, "imports.js 沒有「整組取代」說明");
        Assert.Contains("currentKind === 'Owners'", imports);
        Assert.DoesNotContain("案件", imports.Substring(Math.Max(0, idx - 300), 600));
    }

    [Fact]
    public void PRTG維護頁檢查清單的認證項讀後端憑證狀態()
    {
        var source = ReadPage("prtg-admin.js");
        Assert.Contains("Boolean(settings.prtgUrl) && settings.prtgCredentialState === 'ok'", source);
        Assert.Contains("憑證無法解密，請重新輸入並儲存", source);
    }

    [Fact]
    public void 說明書只有首次載入關閉捲動且報表起訖日與範圍chip守門()
    {
        var help = ReadPage("help-manual.js");
        Assert.Equal(1, Regex.Matches(help, @"scroll: false").Count);

        var reports = ReadPage("reports.js");
        var load = FunctionBody(reports, "async function load(");
        Assert.Contains("rangeProblem(from, to", load);
        Assert.Contains("syncScopeChips()", load);

        // 點 chip 只發查詢，不再當場改 currentScope／active
        var chipHandler = reports.Substring(reports.IndexOf("report-scope-chips').addEventListener", StringComparison.Ordinal), 500);
        Assert.DoesNotContain("currentScope =", chipHandler);
        Assert.Contains("requestedScope = btn.dataset.scope", chipHandler);
    }

    [Fact]
    public void 衝突清單載入遇403顯示權限說明而非載入失敗()
    {
        var body = FunctionBody(ReadPage("prtg-admin.js"), "async function refreshConflicts(");
        Assert.Contains("status === 403", body);
        Assert.Contains("需要可檢視全部主機的權限才能查看衝突清單", body);
    }
}

/// <summary>G4 小項行為：載入 production 頁面模組的目標函式，以替身驅動。</summary>
public class FrontendMiscBehaviorTests
{
    [NodeTheory]
    [InlineData("requireScopeRevision未載入時擋下並提示")]
    [InlineData("requireScopeRevision已載入時放行")]
    [InlineData("loadReports一份失敗另一份仍顯示")]
    [InlineData("loadReports兩份都失敗也不外擲")]
    [InlineData("hosts只有prtgMap篩選也算有篩選且帶進查詢")]
    [InlineData("reports起日晚於迄日時擋下")]
    [InlineData("reports載入失敗時範圍chip與currentScope不變")]
    [InlineData("reports載入成功時才以回應範圍更新chip")]
    [InlineData("reports起訖日顛倒時清掉待生效範圍")]
    [InlineData("reports載入失敗後清掉待生效範圍")]
    [InlineData("reports已亮起的chip可取消待生效範圍")]
    [InlineData("reports已亮起的chip無待生效範圍時不重查")]
    [InlineData("hostDetail收合後回應不呼叫highlightTimeline")]
    [InlineData("hostDetail仍展開時照常高亮")]
    [InlineData("hostDetail收合再展開沿用快取並高亮")]
    [InlineData("hostDetail回應未到前收合再展開不重打也不重畫")]
    [InlineData("hostDetail先展開列晚到的回應不蓋掉最後展開的列")]
    [InlineData("runs天數連點舊回應晚到不蓋新結果")]
    [InlineData("runs舊載入失敗不外擲")]
    [InlineData("runs最新載入失敗要外擲")]
    [InlineData("runs慢的舊loadSummary不覆寫新載入的總表")]
    [InlineData("runs載入期間換總表頁時總表交給較新的請求")]
    [InlineData("runs整頁載入帶目前選的等級")]
    [InlineData("runs換等級只重取異常彙總一塊")]
    [InlineData("runs換等級舊回應晚到不覆寫新結果")]
    [InlineData("runs整頁載入晚到不覆寫較新的等級結果")]
    [InlineData("runs換等級失敗走失敗態且不影響其他區塊")]
    [InlineData("runs提示N為0不顯示")]
    [InlineData("runs提示N大於0顯示且帶趟數")]
    [InlineData("runs有ViewAll才顯示匯出鈕")]
    [InlineData("runs匯出帶目前天數並存檔")]
    [InlineData("runs匯出沒有資料時提示不同")]
    [InlineData("runs異常彙總缺affectedHosts欄位不拋例外")]
    [InlineData("runs等級值只認warn其餘為error")]
    [InlineData("runs切全部時匯出帶後端最大天數")]
    [InlineData("runs匯出失敗有提示且按鈕復原")]
    [InlineData("說明書首次載入不捲動而一般切章會捲動")]
    [InlineData("記憶體卡_格式化函式處理空值千分位與命中率")]
    [InlineData("記憶體卡_警示為真時渲染含接近上限的徽章")]
    [InlineData("記憶體卡_memory為null時不擲例外且顯示空值")]
    [InlineData("記憶體卡_有設硬上限時標硬上限與設定百分比")]
    [InlineData("記憶體卡_沒設硬上限時改稱可用記憶體且警示文字不說硬上限")]
    [InlineData("郵件帳本提示_未達九成且無滿載紀錄時不顯示")]
    [InlineData("郵件帳本提示_滿載時帶出數字時間與收件人")]
    [InlineData("郵件帳本提示_顯示五個佔用分項且各有白話說明")]
    [InlineData("郵件帳本提示_達九成但無滿載紀錄時顯示接近上限")]
    [InlineData("PRTG主機對應摘要_衝突主機大於0才是警示標記")]
    [InlineData("runs清單PRTG未啟用有原因時徽章旁顯示文字")]
    [InlineData("runs清單PRTG未啟用沒有原因時只有徽章")]
    [InlineData("runs清單PRTG原因一律走textContent不當HTML")]
    [InlineData("runs清單PRTG有成果時不顯示趟次原因")]
    [InlineData("runs卡片憑證無法解密時顯示已啟用但憑證無法解密並露出連結提示")]
    [InlineData("runs卡片憑證正常或未啟用時不顯示憑證提示")]
    [InlineData("hosts徽章有ViewAll時無PRTG對應是連結")]
    [InlineData("hosts徽章沒有ViewAll時無PRTG對應維持span")]
    [InlineData("hosts徽章其他prtgHint不因ViewAll變連結")]
    [InlineData("hosts載入時依ViewAll能力決定徽章連結")]
    [InlineData("prtg未對應帶參數載入用pin跳轉高亮並清網址")]
    [InlineData("prtg未對應跳轉等初次載入全部結束才做")]
    [InlineData("過期告示的連結與聯絡人依權限")]
    [InlineData("排程清單的觸發來源只標範圍縮小的趟次")]
    [InlineData("PRTG憑證欄位提示只在目前模式解不開時改寫")]
    [InlineData("過期告示的原因句依憑證與最近一趟狀態")]
    [InlineData("prtg未對應沒有參數時不pin不跳轉不改網址")]
    [InlineData("prtg未對應載入失敗不跳轉但錯誤態顯示且之後不再pin")]
    [InlineData("prtg未對應清單第一筆不是該台時跳轉但不高亮")]
    [InlineData("prtg未對應focus參數不合法視為沒給")]
    [InlineData("prtg未對應翻頁仍帶同一個pin_只有第一頁第一次跳轉")]
    [InlineData("prtg未對應清網址保留其他參數與hash")]
    [InlineData("prtg未對應跳轉共用既有區塊展開與捲動")]
    [InlineData("稽核動作分組_依前綴歸組且未知動作歸其他")]
    [InlineData("稽核動作搜尋_名稱或代碼比對且已選項目保留")]
    [InlineData("負責人匯入預覽_將建立的帳號用警告標示")]
    public void 小項行為案例(string caseName)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln")))
        {
            dir = dir.Parent;
        }

        Assert.True(dir != null, "找不到 LogForesight.sln，無法定位專案根目錄");
        var scriptDir = Path.Combine(dir!.FullName, "LogForesight.Tests", "JsBehavior");
        var script = Path.Combine(scriptDir, "misc-pages.behavior.mjs");
        Assert.True(File.Exists(script), $"找不到行為測試腳本: {script}");

        var r = NodeRuntime.RunOrFail(
            new[] { script, caseName }, scriptDir,
            timeout: TimeSpan.FromSeconds(15), label: caseName);
        var stdout = r.Stdout;
        var stderr = r.Stderr;
        Assert.True(r.ExitCode == 0, $"行為案例失敗：{caseName}{Environment.NewLine}{stdout}{stderr}");
        Assert.Contains($"PASS {caseName}", stdout);
    }
}

/// <summary>對話面板世代行為：載入 production 的 chat-panel.js，以替身驅動換問題與回覆時序。</summary>
public class ChatPanelGenerationBehaviorTests
{
    [NodeTheory]
    [InlineData("pendingLocksControls")]
    [InlineData("sameConversationReplyKept")]
    [InlineData("staleReplyDropped")]
    [InlineData("staleFailureDropped")]
    [InlineData("staleReplyDoesNotChangeFocus")]
    [InlineData("舊請求收尾不得重新開啟新請求等待中的控制項")]
    public void 對話面板世代行為案例(string caseName)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln")))
        {
            dir = dir.Parent;
        }

        Assert.True(dir != null, "找不到 LogForesight.sln，無法定位專案根目錄");
        var scriptDir = Path.Combine(dir!.FullName, "LogForesight.Tests", "JsBehavior");
        var script = Path.Combine(scriptDir, "chat-panel-generation.behavior.mjs");
        Assert.True(File.Exists(script), $"找不到行為測試腳本: {script}");

        var r = NodeRuntime.RunOrFail(
            new[] { script, caseName }, scriptDir,
            timeout: TimeSpan.FromSeconds(15), label: caseName);
        var stdout = r.Stdout;
        var stderr = r.Stderr;
        Assert.True(r.ExitCode == 0, $"行為案例失敗：{caseName}{Environment.NewLine}{stdout}{stderr}");
        Assert.Contains($"PASS {caseName}", stdout);
    }
}

/// <summary>對話面板焦點列行為：載入 production 的 chat-panel.js，以替身驅動焦點 chip、指定問題清單與回覆時序。</summary>
public class ChatPanelFocusBehaviorTests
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
    public void 對話面板焦點列行為案例(string caseName)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln")))
        {
            dir = dir.Parent;
        }

        Assert.True(dir != null, "找不到 LogForesight.sln，無法定位專案根目錄");
        var scriptDir = Path.Combine(dir!.FullName, "LogForesight.Tests", "JsBehavior");
        var script = Path.Combine(scriptDir, "chat-panel-focus.behavior.mjs");
        Assert.True(File.Exists(script), $"找不到行為測試腳本: {script}");

        var r = NodeRuntime.RunOrFail(
            new[] { script, caseName }, scriptDir,
            timeout: TimeSpan.FromSeconds(15), label: caseName);
        var stdout = r.Stdout;
        var stderr = r.Stderr;
        Assert.True(r.ExitCode == 0, $"行為案例失敗：{caseName}{Environment.NewLine}{stdout}{stderr}");
        Assert.Contains($"PASS {caseName}", stdout);
    }
}

/// <summary>詢問 AI 的焦點列守門：畫面不再有必選下拉，送出 body 不帶舊欄位。</summary>
public class ChatFocusUiTests
{
    private static string Web(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln")))
        {
            dir = dir.Parent;
        }

        Assert.True(dir != null, "找不到 LogForesight.sln，無法定位專案根目錄");
        return File.ReadAllText(Path.Combine(new[] { dir!.FullName, "LogForesight.Web" }.Concat(parts).ToArray()));
    }

    [Fact]
    public void 詳情頁不含必選下拉且有焦點列()
    {
        var view = Web("Views", "Pages", "RecordDetail.cshtml");
        Assert.DoesNotContain("chat-issue-select", view);
        Assert.Contains("id=\"chat-focus\"", view);
    }

    [Fact]
    public void 焦點列有群組語意且指定問題不再開modal()
    {
        var view = Web("Views", "Pages", "RecordDetail.cshtml");
        Assert.Matches("id=\"chat-focus\"[^>]*role=\"group\"", view);
        Assert.Contains("id=\"chat-focus-picker\"", view);
        var js = Web("wwwroot", "js", "pages", "chat-panel.js");
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(js, @"showDetailModal\("));
        var expand = js.IndexOf("function expandChat", StringComparison.Ordinal);
        var call = js.IndexOf("showDetailModal(", StringComparison.Ordinal);
        Assert.True(expand >= 0 && call > expand, "showDetailModal 只能出現在 expandChat 內");
    }

    [Fact]
    public void 對話面板送出body不帶舊欄位issueKey()
    {
        var js = Web("wwwroot", "js", "pages", "chat-panel.js");
        Assert.DoesNotContain("issueKey:", js);
        Assert.DoesNotContain("chat-issue-select", js);
        Assert.Contains("focusKeys", js);
    }
}
