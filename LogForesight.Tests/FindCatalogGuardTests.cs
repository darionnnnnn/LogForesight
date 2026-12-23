using System.Reflection;
using System.Text.RegularExpressions;
using LogForesight.Web.Models.Dto;
using LogForesight.Web.Services;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 「找資料」的條件清單與畫面同步：問題查詢、稽核兩頁的每個條件、每個選項，在清單裡都要有說明。
/// 紅了就到 <c>FindCatalog.cs</c> 補上那個條件或選項的白話說明；AI 只看得到清單，漏掉就永遠帶不出來。
/// </summary>
public sealed class FindCatalogGuardTests
{
    private static readonly FindCatalog Records = FindCatalogs.Records;
    private static readonly FindCatalog Audit = FindCatalogs.Audit(AuditQueryService.ActionNameMap);

    /// <summary>畫面上的條件元素 → 清單欄位。值為 null＝不是條件（搜尋框的輔助）</summary>
    private static readonly Dictionary<string, string?> RecordsControls = new()
    {
        ["filter-host-search"] = "hosts", ["filter-from"] = "from", ["filter-to"] = "to",
        ["filter-event-id"] = "eventId", ["filter-source"] = "source", ["filter-group-chips"] = "groups",
        ["filter-risk-chips"] = "riskLevels", ["filter-category-chips"] = "categories", ["filter-status-chips"] = "statuses",
        ["filter-unassigned-chip"] = "unassigned", ["view-toggle"] = "view",
        ["issue-sort"] = null   // 排序只影響呈現順序，不是條件
    };

    private static readonly Dictionary<string, string?> AuditControls = new()
    {
        ["audit-from"] = "from", ["audit-to"] = "to", ["audit-account-field"] = "account", ["audit-actions"] = "actions",
        ["audit-result"] = "result", ["audit-hide-logins"] = "hideLogins",
        ["audit-actions-search"] = null   // 只過濾下拉的選項
    };

    private static string View(string name) =>
        File.ReadAllText(Path.Combine(ConvergenceScan.FindRepoRoot(), "LogForesight.Web", "Views", "Pages", name));

    /// <summary>畫面上的條件元素：輸入欄、下拉、chip 群組、獨立 chip、由程式建立內容的欄位容器</summary>
    private static List<string> ProblemsIn(string html, FindCatalog catalog, Dictionary<string, string?> controls)
    {
        var problems = new List<string>();
        var ids = Regex.Matches(html, """<(?:input|select|textarea)\b[^>]*\bid="([^"]+)"|\bid="([^"]+(?:-chips|-chip|-field|view-toggle))"|\bid="(view-toggle)"|<button[^>]*class="lf-chip"[^>]*\bid="([^"]+)" """.Trim())
            .Select(m => m.Groups.Values.Skip(1).First(g => g.Success).Value)
            .Where(id => id != "filter-host-chips").Distinct();   // 已選主機的標籤，條件本身是主機搜尋框
        foreach (var id in ids)
        {
            if (!controls.TryGetValue(id, out var name)) problems.Add($"條件 {id} 在清單裡沒有對應");
            else if (name is not null && (catalog.Fields.FirstOrDefault(f => f.Name == name)?.Meaning ?? "").Length == 0) problems.Add($"條件 {id} 沒有說明");
        }

        foreach (var (attribute, field) in new[] { ("risk", "riskLevels"), ("category", "categories"), ("status", "statuses"), ("view", "view") })
            foreach (Match m in Regex.Matches(html, $"data-{attribute}=\"([^\"]+)\">([^<]+)<"))
                CheckOption(field, m);
        if (catalog.Page == "audit")
            foreach (Match m in Regex.Matches(html, "<option value=\"([^\"]+)\">([^<]+)<"))
                CheckOption("result", m);
        return problems;

        void CheckOption(string field, Match m)
        {
            var option = catalog.Field(field).Options.FirstOrDefault(o => o.Code == m.Groups[1].Value);
            if (option is null || option.Meaning.Length == 0) problems.Add($"選項 {m.Groups[1].Value} 沒有說明");
            else if (option.Label != m.Groups[2].Value) problems.Add($"選項 {option.Code} 的名稱與畫面不同：{option.Label}／{m.Groups[2].Value}");
        }
    }

    [Fact]
    public void 問題查詢畫面上的條件與選項都有說明() => Assert.Empty(ProblemsIn(View("Records.cshtml"), Records, RecordsControls));

    [Fact]
    public void 稽核畫面上的條件與選項都有說明() => Assert.Empty(ProblemsIn(View("Audit.cshtml"), Audit, AuditControls));

    /// <summary>守門本身有效：畫面多一個條件或選項、改了名稱，都會被抓到</summary>
    [Fact]
    public void 新增沒說明的條件或選項會被抓到()
    {
        var html = View("Records.cshtml");
        Assert.Equal("選項 極高 沒有說明", Assert.Single(ProblemsIn(
            html.Replace("data-risk=\"低\">低</button>", "data-risk=\"低\">低</button><button type=\"button\" class=\"lf-chip\" data-risk=\"極高\">極高</button>"), Records, RecordsControls)));
        Assert.Equal("條件 filter-handler 在清單裡沒有對應", Assert.Single(ProblemsIn(
            html + "<input type=\"text\" class=\"form-control\" id=\"filter-handler\" />", Records, RecordsControls)));
        Assert.Equal("條件 filter-os-chips 在清單裡沒有對應", Assert.Single(ProblemsIn(
            html + "<div class=\"lf-toolbar__chips\" id=\"filter-os-chips\"></div>", Records, RecordsControls)));
        Assert.StartsWith("選項 open 的名稱與畫面不同", Assert.Single(ProblemsIn(
            html.Replace("data-status=\"open\">未處理<", "data-status=\"open\">待辦<"), Records, RecordsControls)));
        Assert.Equal("選項 Partial 沒有說明", Assert.Single(ProblemsIn(
            View("Audit.cshtml").Replace("<option value=\"Failed\">", "<option value=\"Partial\">部分</option><option value=\"Failed\">"), Audit, AuditControls)));
    }

    [Fact]
    public void 清單的每個條件與選項都有說明()
    {
        foreach (var catalog in new[] { Records, Audit })
            foreach (var field in catalog.Fields)
            {
                Assert.False(string.IsNullOrWhiteSpace(field.Meaning), $"{catalog.Page}.{field.Name} 沒有說明");
                foreach (var option in field.Options)
                    Assert.False(string.IsNullOrWhiteSpace(option.Meaning) || string.IsNullOrWhiteSpace(option.Label), $"{catalog.Page}.{field.Name} 的選項 {option.Code} 沒有說明");
            }
    }

    /// <summary>選項涵蓋既有常數的全部值：常數新增一個值，清單跟著多一個（而且上一個測試會要求補說明）</summary>
    [Fact]
    public void 選項涵蓋既有常數()
    {
        Assert.Equal(RiskLevels.All, Records.Field("riskLevels").Options.Select(o => o.Code));
        Assert.Equal(Enum.GetNames<IssueCategory>().Order(), Records.Field("categories").Options.Select(o => o.Code).Order());
        Assert.Equal(Enum.GetNames<AuditResult>(), Audit.Field("result").Options.Select(o => o.Code));
        Assert.Equal(Enum.GetValues<RecordView>().Length, Records.Field("view").Options.Count);
        var actions = typeof(AuditActions).GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.IsLiteral && f.Name != nameof(AuditActions.SystemAccount)).Select(f => (string)f.GetRawConstantValue()!);
        Assert.Equal(actions.Order(StringComparer.Ordinal), Audit.Field("actions").Options.Select(o => o.Code).Order(StringComparer.Ordinal));
    }

    /// <summary>查詢端點認得的條件都在清單裡；刻意不放的在這裡寫明理由</summary>
    [Fact]
    public void 查詢參數都有對應的條件()
    {
        var notConditions = new[]
        {
            "severity",                          // 只由儀表板下鑽帶入，畫面沒有這個條件，與「風險」重疊
            "sort", "dir", "page", "pageSize"    // 排序與分頁
        };
        var covered = Records.Fields.SelectMany(f => f.Params).ToHashSet();
        var parameters = typeof(RecordQuery).GetProperties().Select(p => char.ToLowerInvariant(p.Name[0]) + p.Name[1..]);
        Assert.Equal(notConditions.Order(), parameters.Except(covered).Order());

        var js = File.ReadAllText(Path.Combine(ConvergenceScan.FindRepoRoot(), "LogForesight.Web", "wwwroot", "js", "pages", "audit.js"));
        var auditParams = Regex.Matches(Regex.Match(js, @"const CONDITION_PARAMS = \[([^\]]+)\]").Groups[1].Value, "'([^']+)'").Select(m => m.Groups[1].Value);
        Assert.Equal(auditParams.Order(), Audit.Fields.SelectMany(f => f.Params).Distinct().Order());
    }

    /// <summary>提示由清單組出，長度留得下一句話與回覆</summary>
    [Fact]
    public void 提示含全部選項且長度在預算內()
    {
        foreach (var catalog in new[] { Records, Audit })
        {
            var prompt = catalog.SystemPrompt();
            foreach (var field in catalog.Fields)
            {
                Assert.Contains($"- {field.Name}（", prompt);
                Assert.Contains(field.Meaning, prompt);
                foreach (var option in field.Options) Assert.Contains($"  {option.Code}＝{option.Label}", prompt);
            }
            var tokens = PromptBudget.EstimateTokens(prompt);
            Assert.True(tokens <= 4000, $"{catalog.Page} 的提示約 {tokens} token");
        }
    }
}
