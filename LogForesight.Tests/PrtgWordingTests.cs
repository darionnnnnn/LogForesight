using System.Reflection;
using System.Text.RegularExpressions;
using LogForesight.Core.Service;
using LogForesight.Web.Controllers.Api;
using LogForesight.Web.Services;
using Xunit;

namespace LogForesight.Tests;

/// <summary>PRTG 維護頁與主機詳情給人看的字：原因代碼有中文、類別與狀態不露出英文、同一個數字不寫兩次。</summary>
public sealed class PrtgWordingTests
{
    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        Assert.True(dir != null, "找不到 LogForesight.sln，無法定位專案根目錄");
        return dir!.FullName;
    }

    private static string Web(params string[] parts) =>
        File.ReadAllText(Path.Combine([Root(), "LogForesight.Web", .. parts]));

    private static IEnumerable<string> Constants(Type type) =>
        type.GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!);

    /// <summary>快照服務寫進診斷的字面代碼（RecordDiagnostic／NoteSkip 的引數；寫入結果類別不是原因）。</summary>
    private static IEnumerable<string> LiteralCodes()
    {
        var source = Web("Services", "PrtgSnapshotHostedService.cs");
        return Regex.Matches(source, @"(?:RecordDiagnostic|NoteSkip)\([^;]*;", RegexOptions.Singleline)
            .SelectMany(call => Regex.Matches(call.Value, "\"([a-z]+(?:-[a-z]+)+)\""))
            .Select(m => m.Groups[1].Value)
            .Where(code => code is not ("journal-stopped" or "write-failure"));
    }

    [Fact]
    public void 診斷會出現的每個原因代碼都有中文()
    {
        var literals = LiteralCodes().Distinct().ToList();
        Assert.Contains("startup-partial-hour", literals); // 掃描式樣失效時不能靜默通過
        var codes = Constants(typeof(PrtgSnapshotSkipReasonCodes))
            .Concat(Constants(typeof(PrtgSnapshotJournalStopCodes)))
            .Concat(PrtgSnapshotFailureReasons.All)
            .Append(PrtgSnapshotAlert.BatchFailedReason)
            .Concat(literals)
            .Distinct();

        var missing = codes.Where(code => !Regex.IsMatch(PrtgSnapshotAlert.ReasonLabel(code), @"\p{IsCJKUnifiedIdeographs}")).ToList();

        Assert.True(missing.Count == 0, "沒有中文說明的原因代碼：" + string.Join("、", missing));
    }

    [Fact]
    public void 診斷回應的原因以中文呈現_同一說明的次數合併()
    {
        var labels = PrtgSnapshotDiagnosticsController.ReasonCounts(new Dictionary<string, int>
        {
            ["startup-partial-hour"] = 1,
            ["PRTG 擷取未啟用"] = 2,
            [PrtgSnapshotSkipReasonCodes.PrtgDisabled] = 3
        });

        Assert.DoesNotContain("startup-partial-hour", labels.Keys);
        Assert.Equal(5, labels["PRTG 擷取未啟用"]);
        Assert.Equal(2, labels.Count);
    }

    [Theory]
    [InlineData("healthy", "healthy", "正常")]
    [InlineData("covered", "ok-covered", "歷史值補足")]
    [InlineData("insufficient", "insufficient", "未達標")]
    [InlineData("unknown", "unknown", "資料未知")]
    public void 健康頁與維護頁的快照狀態用同一組字(string healthKey, string adminKey, string word)
    {
        var health = Labels("health.js", "const labels = { disabled:", "}");
        var admin = Labels("prtg-admin.js", "const snapshotStateLabels = {", "};");

        Assert.Equal(word, health[healthKey]);
        Assert.Equal(health[healthKey], admin[adminKey]);

        static Dictionary<string, string> Labels(string page, string head, string tail)
        {
            var script = Web("wwwroot", "js", "pages", page);
            var start = script.IndexOf(head, StringComparison.Ordinal);
            Assert.True(start >= 0, $"{page} 找不到快照狀態對照表");
            var block = script[start..script.IndexOf(tail, start, StringComparison.Ordinal)];
            return Regex.Matches(block, @"'?([\w-]+)'?: '([^']*)'").ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
        }
    }

    [Fact]
    public void 主機詳情的數值資料說明涵蓋全部原因()
    {
        var script = Web("wwwroot", "js", "pages", "host-detail.js");
        foreach (var reason in Enum.GetValues<PrtgValueReason>())
            Assert.Contains(PrtgValueReasonText.Label(reason) + "：", script);
    }

    [Fact]
    public void 資源守門的類別欄用中文短稱()
    {
        var script = Web("wwwroot", "js", "pages", "prtg-guard.js");
        Assert.DoesNotContain("title: '分類'", script);
        Assert.Contains("{ title: '類別', render: s => prtgCategoryShort(s.category) || '—' }", script);
    }

    [Fact]
    public void 鏡像頁已對應與未對應各只出現一次_未對應可以點()
    {
        var view = Web("Views", "Pages", "Prtg.cshtml");
        var panelStart = view.IndexOf("id=\"prtg-mirror-stats\"", StringComparison.Ordinal);
        var panel = view[panelStart..view.IndexOf("id=\"prtg-conflicts-section\"", StringComparison.Ordinal)];

        Assert.Single(Regex.Matches(panel, "已對應主機(?![上清])(?=：|</div>)"));
        Assert.Single(Regex.Matches(panel, "未對應(?:主機)?(?:：| -)"));
        Assert.Matches("<button[^>]*id=\"prtg-mirror-map-unmatched\"", panel);
    }

    [Fact]
    public void 鏡像摘要的數字在讀到之前不寫0()
    {
        var view = Web("Views", "Pages", "Prtg.cshtml");

        foreach (var id in new[] { "map-conflict", "map-unmatched", "map-name-mismatch", "ip-exclude-count", "whitelist-count", "whitelist-mapped" })
            Assert.Matches($"id=\"prtg-mirror-{id}\"[^>]*>-<", view);
    }

    [NodeTheory]
    [InlineData("effectivenessPartialContent")]
    [InlineData("effectivenessCompleteHidesLimitation")]
    [InlineData("effectivenessNoData")]
    [InlineData("snapshotStateWords")]
    [InlineData("operationsMainRowAndDetails")]
    [InlineData("hostDetailMapStatus")]
    [InlineData("hostDetailCategory")]
    [InlineData("hostDetailValueHelp")]
    [InlineData("monitoringLoadFailureKeepsReason")]
    public void PRTG畫面用字的production行為(string caseName)
    {
        var scriptDir = Path.Combine(Root(), "LogForesight.Tests", "JsBehavior");
        var r = NodeRuntime.RunOrFail(
            new[] { Path.Combine(scriptDir, "prtg-wording.behavior.mjs"), caseName }, scriptDir,
            timeout: TimeSpan.FromSeconds(60), label: caseName);
        Assert.True(r.ExitCode == 0, $"行為案例失敗：{caseName}{Environment.NewLine}{r.Stdout}{r.Stderr}");
        Assert.Contains($"PASS {caseName}", r.Stdout);
    }
}
