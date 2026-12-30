using System.Text.Json;
using System.Text.RegularExpressions;
using LogForesight.Core.Models;
using LogForesight.Web.Auth;
using LogForesight.Web.Services;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 詢問 AI 的預設提問（<c>core/ai-prompts.js</c>）：每頁都有、各角色都看得到至少兩句，
/// 而且「問操作」的每一句在說明書裡都選得到該頁的段落——系統自己建議的問題不能是答不出來的。
/// </summary>
public sealed class AiPromptsTests
{
    private static readonly HelpContentService Content = new();

    /// <summary>頁面 → 能進這一頁的角色（與選單的能力要求相同）</summary>
    private static IEnumerable<UserRole> RolesFor(string page)
    {
        Capability? needed = page switch
        {
            "audit" => Capability.ViewAudit,
            "permission-changes" => Capability.ConfirmPermission,
            "hosts" or "groups" or "users" or "user-detail" or "rules" or "issue-owners" or "imports" or "netiq"
                or "prtg-admin" or "settings" or "setup" => Capability.Maintain,
            _ => null
        };
        return Enum.GetValues<UserRole>().Where(r => needed == null || RoleCapabilityMap.For(r).Contains(needed.Value))
            .Where(r => page is not ("runs" or "health")
                || RoleCapabilityMap.For(r).Overlaps(new[] { Capability.Maintain, Capability.DevMonitor }));
    }

    private static readonly Lazy<Dictionary<string, Dictionary<string, List<string>>>> Shown = new(() =>
    {
        var pages = PageModules();
        var asks = (from page in pages
                    from role in RolesFor(page)
                    select new { key = $"{page}|{role}", page, capabilities = RoleCapabilityMap.For(role).Select(c => c.ToString()) }).ToList();
        var module = new Uri(Path.Combine(Root(), "LogForesight.Web", "wwwroot", "js", "core", "ai-prompts.js")).AbsoluteUri;
        var script = $$"""
            import { promptsFor } from '{{module}}';
            const asks = {{JsonSerializer.Serialize(asks)}};
            console.log(JSON.stringify(Object.fromEntries(asks.map(a => [a.key,
                Object.fromEntries(['page', 'manual', 'find'].map(mode => [mode, promptsFor(a.page, mode, a.capabilities)]))]))));
            """;
        var result = NodeRuntime.RunOrFail(new[] { "--input-type=module", "-" }, stdin: script, label: "預設提問");
        Assert.True(result.ExitCode == 0, result.Stderr);
        return JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, List<string>>>>(result.Stdout)!;
    });

    [Fact]
    public void 每頁每個角色至少兩句_且不重複()
    {
        Assert.True(Shown.Value.Count > 40, $"只列出 {Shown.Value.Count} 組，來源可能失準");
        var short_ = Shown.Value.SelectMany(p => p.Value.Where(m => m.Key != "page").Select(m => (p.Key, Mode: m.Key, m.Value)))
            .Where(x => x.Value.Count < 2 || x.Value.Distinct().Count() != x.Value.Count)
            .Select(x => $"{x.Key} {x.Mode}：{x.Value.Count} 句").ToList();
        Assert.Empty(short_);
    }

    [Fact]
    public void 有問這頁的頁面_各有兩到三句()
    {
        var web = Path.Combine(Root(), "LogForesight.Web", "wwwroot", "js", "pages");
        var asking = Directory.GetFiles(web, "*.js").Where(f => File.ReadAllText(f).Contains("askPage:"))
            .Select(Path.GetFileNameWithoutExtension).ToList();
        Assert.NotEmpty(asking);
        foreach (var page in asking)
            Assert.All(Shown.Value.Where(p => p.Key.StartsWith(page + "|")), p => Assert.InRange(p.Value["page"].Count, 2, 3));
    }

    [Fact]
    public void 問操作的每一句_都選得到該頁章節的段落()
    {
        var misses = new List<string>();
        foreach (var (key, modes) in Shown.Value)
        {
            var (page, role) = (key.Split('|')[0], Enum.Parse<UserRole>(key.Split('|')[1]));
            var chapters = Content.GetVisibleChapters(RoleCapabilityMap.For(role));
            var own = chapters.Where(c => c.Pages?.Contains(page) == true).Select(c => c.Id).ToHashSet();
            foreach (var question in modes["manual"])
            {
                var selected = HelpSectionSelector.Select(question, null, page, chapters, Content.SectionsOf);
                // 看不到該頁章節的角色（開發監看看系統健康）至少要選得到其他說明
                if (selected.Count == 0 || (own.Count > 0 && !selected.Any(s => own.Contains(s.ChapterId))))
                    misses.Add($"{key}「{question}」→ {string.Join("、", selected.Select(s => $"{s.ChapterId}#{s.Heading}"))}");
            }
        }
        Assert.True(misses.Count == 0, string.Join("\n", misses));
    }

    [Fact]
    public void 主機頁改名重灌的預設問題選得到講清楚的段落()
    {
        var chapters = Content.GetVisibleChapters(RoleCapabilityMap.For(UserRole.Admin));
        var question = Shown.Value["hosts|Admin"]["manual"].Single(q => q.Contains("改名"));
        var selected = HelpSectionSelector.Select(question, null, "hosts", chapters, Content.SectionsOf);
        Assert.True(selected.Any(s => s.ChapterId == "hosts" && s.Text.Contains("改名") && s.Text.Contains("重灌") && s.Text.Contains("不會跟過去")),
            string.Join("、", selected.Select(s => $"{s.ChapterId}#{s.Heading}")));
    }

    [Fact]
    public void 主機合併的文字只說做得到的事()
    {
        var web = Path.Combine(Root(), "LogForesight.Web");
        var scripts = Directory.GetFiles(Path.Combine(web, "wwwroot", "js"), "*.js", SearchOption.AllDirectories);
        Assert.DoesNotContain(scripts, f => File.ReadAllText(f).Contains("怎麼合併"));

        var manual = File.ReadAllText(Path.Combine(web, "HelpContent", "08-hosts.ai.md"));
        Assert.DoesNotContain("關聯案件一併呈現", manual);
        const string lost = "處理狀態、案件、抑制、已知雜訊記憶、權限異動";
        Assert.Contains(lost, manual);
        Assert.Contains(lost, File.ReadAllText(Path.Combine(Root(), "docs", "BACKLOG.md")));
    }

    private static List<string> PageModules()
    {
        var views = Directory.GetFiles(Path.Combine(Root(), "LogForesight.Web", "Views"), "*.cshtml", SearchOption.AllDirectories);
        return views.SelectMany(v => Regex.Matches(File.ReadAllText(v), @"~/js/pages/([a-z-]+)\.js")).Select(m => m.Groups[1].Value)
            .Distinct().Where(p => p != "login").Order().ToList();
    }

    private static string Root([System.Runtime.CompilerServices.CallerFilePath] string path = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, ".."));
}
