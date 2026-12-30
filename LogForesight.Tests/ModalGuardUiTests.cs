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
    [InlineData("sendingClosesWithoutAsking")]
    [InlineData("finishedSendingAsksAgain")]
    [InlineData("checkingWhileSavingStillClosesWithoutAsking")]
    [InlineData("closedOrReopenedIsNotTheSameOpening")]
    [InlineData("askingKeepsTheSameOpening")]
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

    /// <summary>
    /// 不必問 <c>holdOpening</c> 的 <c>.hide()</c>：鍵是（檔名, 去空白的整行），值是出現次數與理由。
    /// 不分析是不是在 await 之後，同步的也列出來，清單本身就是全部。
    /// </summary>
    private static readonly Dictionary<(string File, string Line), (int Count, string Why)> UnaskedHides = new()
    {
        [("netiq-import-wizard.js", "wizardModal.hide();")] = (1, "完成畫面的按鈕，同步"),
        [("availability-choice.js", "const choose = value => () => { choice = value; modal.instance.hide(); };")] = (1, "動態視窗，同步"),
        [("rules.js", "if (kbFilled > 0) kbCollapse.show(); else kbCollapse.hide();")] = (1, "Collapse，不是視窗"),
        [("rules.js", "ruleModal.hide();")] = (1, "重新載入：按鈕還看得見才走到"),
        [("users.js", "modal.hide();")] = (1, "重新載入：按鈕還看得見才走到"),
    };

    private static IEnumerable<(string File, string[] Lines)> PageModules() =>
        Directory.GetFiles(Path.Combine(WebRoot(), "wwwroot", "js", "pages"), "*.js")
            .Select(p => (Path.GetFileName(p), File.ReadAllText(p).ReplaceLineEndings("\n").Split('\n')));

    /// <summary>等回應的期間使用者可能已經改開別的；關視窗前沒問，關掉的是後開的那一個。</summary>
    [Fact]
    public void 頁面關視窗前要問是不是同一次開啟()
    {
        var found = new Dictionary<(string, string), int>();
        foreach (var (file, lines) in PageModules())
        {
            var text = string.Join('\n', lines);
            foreach (var line in lines.Select(l => l.Trim()))
            {
                if (!Regex.IsMatch(line, @"\??\.hide\??\.?\(\)")) continue;
                var guarded = Regex.Match(line, @"^if \((\w+)\(\)\) [\w.]+\??\.hide\(\);");
                if (guarded.Success && Regex.IsMatch(text, $@"const {guarded.Groups[1].Value} = holdOpening\(")) continue;
                found[(file, line)] = found.GetValueOrDefault((file, line)) + 1;
            }
        }

        var problems = found.Where(f => !UnaskedHides.TryGetValue(f.Key, out var listed) || listed.Count != f.Value)
            .Select(f => $"{f.Key.Item1} ×{f.Value}: {f.Key.Item2}")
            .Concat(UnaskedHides.Keys.Where(k => !found.ContainsKey(k)).Select(k => $"清單過期 {k.File}: {k.Line}"))
            .ToList();
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    /// <summary>
    /// 只想記住是哪一次開啟時用 <c>sending: false</c>。先標成送出中再立刻 <c>done()</c>，
    /// 會把同一個視窗在途的儲存一起當成沒送出，關閉時問「要放棄嗎」而內容其實已經送出。
    /// </summary>
    [Fact]
    public void 沒有送出的動作不先標成送出中()
    {
        var bad = Directory.GetFiles(Path.Combine(WebRoot(), "wwwroot", "js"), "*.js", SearchOption.AllDirectories)
            .SelectMany(p => Regex.Matches(File.ReadAllText(p), @"(\w+) = [^;\n]*holdOpening\([^;]*;\s*\1\??\.done\(\)")
                .Select(m => $"{Path.GetFileName(p)}：{m.Groups[1].Value}"))
            .ToList();
        Assert.True(bad.Count == 0, string.Join(Environment.NewLine, bad));
    }

    /// <summary>掃到了但按鈕不在視窗裡的 <c>withBusy</c>：鍵是（檔名, 去空白的整行），值是出現次數與理由。</summary>
    private static readonly Dictionary<(string File, string Line), (int Count, string Why)> BusyOutsideModal = new()
    {
        [("record-detail.js", "const restore = withBusy(trigger, '載入中');")] = (1, "按鈕在頁面上，視窗是讀到資料之後才開"),
    };

    /// <summary>送出鈕停用後焦點會掉到頁面、Esc 沒有反應；<c>withBusy</c> 要帶視窗讓焦點留在裡面。</summary>
    [Fact]
    public void 視窗送出中的忙碌按鈕要帶視窗()
    {
        // 共用模組只有自己開動態視窗的才看得出按鈕在不在視窗裡；ui.js 是 withBusy 與 showDetailModal 本身
        var modules = PageModules().Concat(Directory.GetFiles(Path.Combine(WebRoot(), "wwwroot", "js", "core"), "*.js")
            .Where(p => Path.GetFileName(p) != "ui.js")
            .Select(p => (Path.GetFileName(p), File.ReadAllText(p).ReplaceLineEndings("\n").Split('\n'))));

        var problems = new List<string>();
        var checkedCalls = 0;
        var exempted = new HashSet<(string File, int Row, string Line)>();
        foreach (var (file, lines) in modules)
        {
            for (var i = 0; i < lines.Length; i++)
            {
                if (lines[i].TrimStart().StartsWith("import ") || lines[i].TrimStart().StartsWith("*")) continue;
                // 視窗內容由別的函式畫時，那個函式以參數收下視窗控制代碼
                var takesModal = Regex.IsMatch(lines[i], @"^(async )?function \w+\([^)]*\bmodal\b");
                if (!takesModal && !lines[i].Contains("holdOpening(") && !lines[i].Contains("showDetailModal(")) continue;

                // 同一個函式＝上下縮排不小於這一行的連續範圍（函式宣告行則取它的下一行）
                var at = takesModal ? i + 1 : i;
                var indent = Indent(lines[at]);
                bool Inside(string l) => l.Trim().Length == 0 || Indent(l) >= indent;
                var from = at;
                while (from > 0 && Inside(lines[from - 1])) from--;
                var to = at;
                while (to < lines.Length - 1 && Inside(lines[to + 1])) to++;
                if (indent == 0) continue;

                var body = string.Join('\n', lines[from..(to + 1)]);
                foreach (Match call in Regex.Matches(body, @"\bwithBusy\("))
                {
                    var row = from + body[..call.Index].Count(c => c == '\n');
                    if (BusyOutsideModal.ContainsKey((file, lines[row].Trim())))
                    {
                        exempted.Add((file, row, lines[row].Trim()));
                        continue;
                    }
                    checkedCalls++;
                    if (ArgumentCount(body, call.Index + call.Length) < 3)
                        problems.Add($"{file}:{row + 1}");
                }
            }
        }

        foreach (var (key, listed) in BusyOutsideModal)
        {
            var seen = exempted.Count(e => e.File == key.File && e.Line == key.Line);
            if (seen != listed.Count) problems.Add($"例外清單過期 {key.File} ×{seen}: {key.Line}");
        }

        Assert.True(checkedCalls >= 25, $"只掃到 {checkedCalls} 個 withBusy，掃描可能失準");
        Assert.True(problems.Count == 0, "withBusy 少了第三個參數或例外清單過期：" + string.Join("、", problems.Distinct()));
    }

    private static int Indent(string line) => line.Length - line.TrimStart().Length;

    /// <summary>從左括號之後數最外層的引數個數（引號與巢狀括號內的逗號不算）。</summary>
    private static int ArgumentCount(string text, int start)
    {
        var depth = 0;
        var count = 1;
        var quote = '\0';
        for (var i = start; i < text.Length; i++)
        {
            var c = text[i];
            if (quote != '\0')
            {
                if (c == '\\') i++;
                else if (c == quote) quote = '\0';
            }
            else if (c is '\'' or '"' or '`') quote = c;
            else if (c is '(' or '[' or '{') depth++;
            else if (c is ')' or ']' or '}')
            {
                if (depth-- == 0) return count;
            }
            else if (c == ',' && depth == 0) count++;
        }

        return count;
    }
}
