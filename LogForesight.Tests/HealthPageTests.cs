using System.Text.RegularExpressions;
using LogForesight.Web.Auth;
using LogForesight.Web.Controllers;
using LogForesight.Web.Filters;
using Xunit;

namespace LogForesight.Tests;

/// <summary>系統健康是獨立頁（/admin/health）：權限、選單、設定頁的頁籤順序，以及站內連結都指向新頁。</summary>
public class HealthPageTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        Assert.True(dir != null, "找不到 LogForesight.sln");
        return dir!.FullName;
    }

    private static string Web(string relative) => File.ReadAllText(Path.Combine(RepoRoot(), "LogForesight.Web", relative));

    private static Capability[] PageCapabilities(string action) =>
        typeof(PagesController).GetMethod(action)!
            .GetCustomAttributes(typeof(PermissionAttribute), true).Cast<PermissionAttribute>()
            .SelectMany(a => (Capability[])a.Arguments![0]).ToArray();

    [Fact]
    public void 健康頁與設定頁權限相同()
    {
        Assert.Equal(new[] { Capability.Maintain }, PageCapabilities("Health"));
        Assert.Equal(PageCapabilities("Settings"), PageCapabilities("Health"));
    }

    [Fact]
    public void 側欄系統選單有系統健康()
    {
        var layout = Web("wwwroot/js/core/layout.js");
        var group = layout[layout.IndexOf("label: '系統',", StringComparison.Ordinal)..];
        Assert.Matches(@"\{ href: '/admin/health', label: '系統健康', icon: '[a-z0-9-]+', requires: 'Maintain' \}", group);
    }

    [Fact]
    public void 設定頁籤順序固定且沒有健康頁籤()
    {
        var cshtml = Web("Views/Pages/Settings.cshtml");
        var tabs = Regex.Matches(cshtml, @"data-tab=""([a-z]+)""").Select(m => m.Groups[1].Value).ToArray();
        Assert.Equal(new[] { "levels", "analysis", "dispatch", "ai", "ad", "mail", "retention", "guard", "brand" }, tabs);
        // 預設落點仍是第一個頁籤
        Assert.Contains(@"class=""nav-link active"" data-tab=""levels""", cshtml);
        Assert.DoesNotContain("data-panel=\"health\"", cshtml);
        Assert.DoesNotContain("data-health-alert", cshtml);
    }

    [Fact]
    public void 站內沒有指向舊健康頁籤的連結()
    {
        var web = Path.Combine(RepoRoot(), "LogForesight.Web");
        var offenders = new[] { "Views", "wwwroot/js", "Services", "Controllers", "HelpContent" }
            .SelectMany(folder => Directory.EnumerateFiles(Path.Combine(web, folder), "*", SearchOption.AllDirectories))
            .Where(file => Regex.IsMatch(File.ReadAllText(file), @"admin/settings[^\n]{0,10}#health\b"))
            .Select(file => Path.GetRelativePath(web, file))
            .ToArray();
        Assert.Empty(offenders);
    }
}
