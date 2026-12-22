using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 防止簡體字混進 Web 介面文字（docs 需求：台灣繁體中文＋資訊業慣用詞）。
/// 掃 Views 的 .cshtml 與 wwwroot/js 的 .js——這些是使用者看得到的文字來源。
/// AI 動態產出（history.txt）不在此列，那是資料不是原始碼，用詞由 prompt 規範（PromptGuidelines）。
///
/// 字集只收「繁簡字形不同、不可能出現在正確繁體中文裡」的高信心簡體字，避免誤判繁簡同形字。
/// </summary>
public class LocalizationLintTests
{
    // 高信心簡體字（各自的繁體寫法不同，正確繁體文字不會用到這些字形）
    private const string SimplifiedChars =
        "网络软盘数据认户务显删执录设备终权风险规则页节线关过这时说现见观门问间" +
        "单双变书车标导统计让证识语讯论测级检处应资编缓缩属击图题样别类脑两协华觉齐";

    [Fact]
    public void Web介面文字不得含簡體字()
    {
        var webRoot = Path.Combine(FindRepoRoot(), "LogForesight.Web");
        var charset = SimplifiedChars.ToHashSet();

        var files = Directory.EnumerateFiles(Path.Combine(webRoot, "Views"), "*.cshtml", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(Path.Combine(webRoot, "wwwroot", "js"), "*.js", SearchOption.AllDirectories));

        var offenders = new List<string>();
        foreach (var file in files)
        {
            var lines = File.ReadAllLines(file);
            for (int i = 0; i < lines.Length; i++)
            {
                var bad = lines[i].Where(charset.Contains).Distinct().ToArray();
                if (bad.Length > 0)
                {
                    offenders.Add($"{Path.GetFileName(file)}:{i + 1} 含簡體字 [{new string(bad)}]：{lines[i].Trim()}");
                }
            }
        }

        Assert.True(offenders.Count == 0,
            "發現簡體字，請改用台灣繁體：\n" + string.Join("\n", offenders));
    }

    /// <summary>不該出現在任何使用者看得到的字串裡的詞（畫面與後端訊息都掃）</summary>
    private static readonly Regex BannedEverywhere = new("探活|冪等|落地|他名下", RegexOptions.Compiled);

    /// <summary>
    /// 只掃畫面（Views 與 wwwroot/js）的英文工程詞：後端的記錄訊息與 AI 提示詞仍用得到。
    /// 前後的排除字元用來跳過識別字、屬性存取與插值佔位（`day.findings`、`{Fallback}`）。
    /// </summary>
    private static readonly Regex BannedOnScreen = new(
        @"(?<![\w.{$/\-])(finding|fallback|seed)(?![\w}\-])", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.ECMAScript);

    [Fact]
    public void 使用者看得到的字串不得含工程用語()
    {
        var root = FindRepoRoot();
        var web = Path.Combine(root, "LogForesight.Web");
        var offenders = new List<string>();

        void Check(string file, int line, string text, bool onScreen)
        {
            var hit = BannedEverywhere.Match(text);
            if (!hit.Success && onScreen) hit = BannedOnScreen.Match(text);
            if (hit.Success) offenders.Add($"{Path.GetRelativePath(root, file)}:{line} 含「{hit.Value}」：{text.Trim()}");
        }

        foreach (var file in Directory.EnumerateFiles(Path.Combine(web, "Views"), "*.cshtml", SearchOption.AllDirectories))
        {
            // Razor 與 HTML 註解不會到畫面上：換成同樣行數的空白
            var text = Regex.Replace(File.ReadAllText(file), @"@\*.*?\*@|<!--.*?-->",
                m => new string('\n', m.Value.Count(c => c == '\n')), RegexOptions.Singleline);
            var lines = text.Split('\n');
            for (var i = 0; i < lines.Length; i++) Check(file, i + 1, lines[i], onScreen: true);
        }

        // 操作說明書（使用者版與 AI 版）也是使用者看得到的字：同一份禁用詞
        foreach (var file in Directory.EnumerateFiles(Path.Combine(web, "HelpContent"), "*.md"))
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++) Check(file, i + 1, lines[i], onScreen: false);
        }

        var sources = Directory.EnumerateFiles(Path.Combine(web, "wwwroot", "js"), "*.js", SearchOption.AllDirectories)
            .Concat(new[] { web, Path.Combine(root, "LogForesight.Core") }
                .SelectMany(dir => Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
                .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                    && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")));
        foreach (var file in sources)
        {
            foreach (var (line, text) in HandlerFacingWordingUiTests.ExtractStringLiterals(File.ReadAllText(file)))
                Check(file, line, text, onScreen: file.EndsWith(".js", StringComparison.Ordinal));
        }

        Assert.True(offenders.Count == 0, "發現工程用語，請改白話（WEB-SPEC §8.6a）：\n" + string.Join("\n", offenders));
    }

    /// <summary>從測試組件輸出目錄往上找到含 LogForesight.sln 的專案根目錄</summary>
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
}
