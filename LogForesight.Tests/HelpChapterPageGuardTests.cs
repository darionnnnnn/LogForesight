using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using LogForesight.Web.Auth;
using LogForesight.Web.Controllers;
using LogForesight.Web.Filters;
using LogForesight.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 第 76-2 輪批次 F2～F4 的守門：說明章節的可見條件要與對應頁面的 <c>[Permission]</c> 相同，
/// 章節標題要以導覽名稱開頭，條件不得寫不存在的能力名。
/// 頁面↔章節的對應只有 manifest 的 <c>pages</c> 一份（第一項是主要頁面）；頁面代號到
/// PagesController action 由各 view 實際載入的腳本推得。
/// </summary>
public sealed class HelpChapterPageGuardTests
{
    /// <summary>沒有對話圖示、不需要章節的頁面：登入頁在登入前顯示，沒有可看的說明書。</summary>
    private static readonly string[] PagesWithoutChapter = { "login" };

    /// <summary>主要頁面有導覽項目、但章節講的不是那個頁面本身，標題不以導覽名稱開頭：
    /// 系統總覽（放在操作說明書頁）、抑制（放在規則維護頁）、資源守門（放在 PRTG 維護頁）。</summary>
    private static readonly string[] TitleNotNavLabel = { "overview", "suppression", "resource-guard" };

    private readonly HelpContentService _service = new();

    private static string[] PageCapabilities(string action)
    {
        var method = typeof(PagesController).GetMethods().First(m => m.Name == action);
        return method.GetCustomAttributes<PermissionAttribute>(true)
            .SelectMany(a => (Capability[])a.Arguments![0]).Select(c => c.ToString()).Distinct().OrderBy(n => n).ToArray();
    }

    private static string WebRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        return Path.Combine(dir!.FullName, "LogForesight.Web");
    }

    private static string LayoutSource() => File.ReadAllText(Path.Combine(WebRoot(), "wwwroot", "js", "core", "layout.js"));

    /// <summary>頁面代號 → PagesController action（view 檔名就是 action 名稱）</summary>
    private static Dictionary<string, string> PageActions() =>
        Directory.GetFiles(Path.Combine(WebRoot(), "Views", "Pages"), "*.cshtml")
            .SelectMany(file => Regex.Matches(File.ReadAllText(file), @"js/pages/([a-z0-9-]+)\.js")
                .Select(m => (Page: m.Groups[1].Value, Action: Path.GetFileNameWithoutExtension(file))))
            .Distinct()
            .ToDictionary(x => x.Page, x => x.Action);

    /// <summary>該頁在側欄的顯示文字；沒有導覽項目回傳 null</summary>
    private static string? NavLabel(string action, string layout)
    {
        var route = typeof(PagesController).GetMethods().First(m => m.Name == action)
            .GetCustomAttribute<HttpGetAttribute>()!.Template!;
        var pattern = route.Contains('{')
            // 帶識別碼的路由只認「我的交辦」那種由目前使用者組出的連結
            ? "href: user => `" + Regex.Escape(route[..route.IndexOf('{')]) + @"\$\{[^}]+\}`, label: '([^']+)'"
            : "href: '" + Regex.Escape(route) + "', label: '([^']+)'";
        var match = Regex.Match(layout, pattern);
        return match.Success ? match.Groups[1].Value : null;
    }

    [Fact]
    public void F3_有對應頁面的章節_條件與主要頁面Permission相同()
    {
        var actions = PageActions();
        foreach (var chapter in _service.Chapters.Where(c => c.Pages != null))
        {
            var chapterCaps = (chapter.Requires ?? Array.Empty<string>()).OrderBy(n => n).ToArray();
            var pageCaps = PageCapabilities(actions[chapter.Pages![0]]);
            Assert.True(pageCaps.SequenceEqual(chapterCaps),
                $"章節 {chapter.Id} 的條件 [{string.Join(",", chapterCaps)}] 與頁面 {chapter.Pages[0]} 的 [Permission] [{string.Join(",", pageCaps)}] 不同");
        }
    }

    [Fact]
    public void F3_有條件的章節都有對應頁面()
    {
        foreach (var chapter in _service.Chapters.Where(c => c.Requires != null))
            Assert.True(chapter.Pages is { Count: > 0 }, $"有條件的章節 {chapter.Id} 沒有 pages");
    }

    [Fact]
    public void D6_每個頁面都有開得了該頁的人看得到的章節()
    {
        var actions = PageActions();
        var named = _service.Chapters.SelectMany(c => c.Pages ?? Array.Empty<string>()).ToHashSet();
        var unknown = named.Where(p => !actions.ContainsKey(p)).ToList();
        Assert.True(unknown.Count == 0, "manifest 的 pages 寫了不存在的頁面：" + string.Join("、", unknown));

        foreach (var (page, action) in actions.Where(x => !PagesWithoutChapter.Contains(x.Key)))
        {
            var pageCaps = PageCapabilities(action);
            var covered = _service.Chapters.Any(c => c.Pages?.Contains(page) == true &&
                (c.Requires == null || c.Requires.OrderBy(n => n).SequenceEqual(pageCaps)));
            Assert.True(covered, $"頁面 {page} 沒有開得了它的人都看得到的章節");
        }
    }

    [Fact]
    public void F4_對應到導覽項目的章節標題以導覽顯示文字開頭()
    {
        var layout = LayoutSource();
        var actions = PageActions();
        var checkedCount = 0;
        foreach (var chapter in _service.Chapters.Where(c => c.Pages != null && !TitleNotNavLabel.Contains(c.Id)))
        {
            var label = NavLabel(actions[chapter.Pages![0]], layout);
            if (label == null) continue;
            checkedCount++;
            Assert.True(chapter.Title.StartsWith(label, StringComparison.Ordinal),
                $"章節 {chapter.Id} 的標題「{chapter.Title}」沒有以導覽名稱「{label}」開頭");
        }
        Assert.True(checkedCount >= 16, $"只核對到 {checkedCount} 章，導覽項目的比對方式可能失效");
    }

    [Fact]
    public void F2c_條件寫了不存在的能力名_載入就失敗()
    {
        using var bad = JsonDocument.Parse("\"Maintian\"");
        Assert.Throws<InvalidOperationException>(() => HelpContentService.ParseRequires("demo", bad.RootElement));
        using var badInArray = JsonDocument.Parse("[\"DevMonitor\",\"NoSuchCap\"]");
        Assert.Throws<InvalidOperationException>(() => HelpContentService.ParseRequires("demo", badInArray.RootElement));
        using var empty = JsonDocument.Parse("[]");
        Assert.Throws<InvalidOperationException>(() => HelpContentService.ParseRequires("demo", empty.RootElement));
    }

    [Fact]
    public void F2_字串與陣列兩種寫法都接受()
    {
        using var one = JsonDocument.Parse("\"Maintain\"");
        using var many = JsonDocument.Parse("[\"DevMonitor\",\"Maintain\"]");
        Assert.Equal(new[] { "Maintain" }, HelpContentService.ParseRequires("demo", one.RootElement));
        Assert.Equal(new[] { "DevMonitor", "Maintain" }, HelpContentService.ParseRequires("demo", many.RootElement));
        Assert.Null(HelpContentService.ParseRequires("demo", null));
    }
}
