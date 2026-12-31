using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 執行總表主機表與說明書、後端之間要一致的字與代碼：狀態詞在說明書查得到、
/// 前端帶小節的說明書連結有對應標題、需要人檢查的恢復原因代碼兩邊相同。
/// </summary>
public sealed class RunsProgressGuardTests
{
    private const string Section = "主機表的狀態與處理進度怎麼看";

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        Assert.True(dir != null, "找不到 LogForesight.sln，無法定位專案根目錄");
        return dir!.FullName;
    }

    private static string Read(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { FindRepoRoot() }.Concat(parts).ToArray())).Replace("\r\n", "\n");

    private static string RunsJs() => Read("LogForesight.Web", "wwwroot", "js", "pages", "runs.js");

    /// <summary>章節裡某個「## 小節」到下一個小節之前的內容；沒有這一節回 null。</summary>
    private static string? SectionBody(string chapter, string section) =>
        Regex.Match(chapter, $@"^## {Regex.Escape(section)}\n(.*?)(?=^## |\z)", RegexOptions.Multiline | RegexOptions.Singleline)
            is { Success: true } match ? match.Groups[1].Value : null;

    /// <summary>表格第一欄沒有列出的狀態詞。</summary>
    private static List<string> MissingFromTable(string body, IEnumerable<string> labels)
    {
        var firstColumn = body.Split('\n').Where(line => line.StartsWith('|'))
            .Select(line => line.Split('|')[1].Trim()).ToHashSet();
        return labels.Where(label => !firstColumn.Contains(label)).ToList();
    }

    [Theory]
    [InlineData("10-scheduler.md")]
    [InlineData("10-scheduler.ai.md")]
    public void 每個主機狀態詞都在說明書那一節的表格裡(string file)
    {
        var meta = Regex.Match(RunsJs(), @"const STATUS_META = \{(.*?)\n\};", RegexOptions.Singleline).Groups[1].Value;
        var labels = Regex.Matches(meta, @"statusMeta\('([^']+)'").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(10, labels.Count);

        var body = SectionBody(Read("LogForesight.Web", "HelpContent", file), Section);
        Assert.True(body != null, $"{file} 沒有「{Section}」這一節");
        Assert.Empty(MissingFromTable(body!, labels));

        // 反例：少一列抓得到
        var lessOne = string.Join('\n', body!.Split('\n').Where(line => !line.StartsWith("| 異常中斷 |")));
        Assert.Equal(new[] { "異常中斷" }, MissingFromTable(lessOne, labels));
    }

    /// <summary>原始碼裡「#章節/小節」的連結，回傳說明書找不到標題的那幾個。</summary>
    private static List<string> BrokenSectionLinks(string source, IReadOnlyDictionary<string, string> chapterText)
    {
        var ids = string.Join('|', chapterText.Keys.Select(Regex.Escape));
        return Regex.Matches(source, $@"#({ids})/([^'""`<>\n]+)['""`]")
            .Where(m => SectionBody(chapterText[m.Groups[1].Value], m.Groups[2].Value) == null)
            .Select(m => m.Value.TrimEnd('\'', '"', '`'))
            .ToList();
    }

    [Fact]
    public void 前端帶小節的說明書連結都有那個標題()
    {
        using var manifest = JsonDocument.Parse(Read("LogForesight.Web", "HelpContent", "manifest.json"));
        var chapters = manifest.RootElement.GetProperty("chapters").EnumerateArray()
            .Where(c => c.TryGetProperty("file", out _))
            .ToDictionary(c => c.GetProperty("id").GetString()!, c => Read("LogForesight.Web", "HelpContent", c.GetProperty("file").GetString()!));

        var web = Path.Combine(FindRepoRoot(), "LogForesight.Web");
        var sources = Directory.GetFiles(Path.Combine(web, "wwwroot", "js"), "*.js", SearchOption.AllDirectories)
            .Concat(Directory.GetFiles(Path.Combine(web, "Views"), "*.cshtml", SearchOption.AllDirectories))
            .Select(File.ReadAllText).ToList();

        Assert.Contains(sources, s => s.Contains($"#scheduler/{Section}"));
        Assert.Empty(sources.SelectMany(s => BrokenSectionLinks(s, chapters)));
        // 反例：錯一個字抓得到
        Assert.Equal(new[] { "#scheduler/主機表的狀態與處理進度怎麼著" },
            BrokenSectionLinks("x + '#scheduler/主機表的狀態與處理進度怎麼著';", chapters));
    }

    [Fact]
    public void 需要人檢查的恢復原因代碼_前端與後端相同()
    {
        var backend = Regex.Match(Read("LogForesight.Web", "Services", "RunMonitorService.cs"),
            @"RecoveryWaitingReason is (""[^;]+);").Groups[1].Value;
        var frontend = Regex.Match(RunsJs(), @"const RECOVERY_NEEDS_CHECK = \[([^\]]*)\]").Groups[1].Value;

        var expected = Regex.Matches(backend, @"""([^""]+)""").Select(m => m.Groups[1].Value).Order().ToList();
        Assert.NotEmpty(expected);
        Assert.Equal(expected, Regex.Matches(frontend, @"'([^']+)'").Select(m => m.Groups[1].Value).Order().ToList());
    }
}
