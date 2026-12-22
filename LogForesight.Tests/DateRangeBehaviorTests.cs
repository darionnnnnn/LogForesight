using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 起訖日期檢查（core/date-range.js）與各查詢頁在日期填反時不送查詢：實際執行 production 模組與頁面函式，
/// 只替換 DOM 與 API 邊界（見 JsBehavior/date-range.behavior.mjs）。
/// </summary>
public class DateRangeBehaviorTests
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

    [NodeTheory]
    [InlineData("rangeProblemBoundaries")]
    [InlineData("fieldErrorAppearsAndClears")]
    [InlineData("recordsSearchBlocksReversedRange")]
    [InlineData("auditSearchBlocksReversedRange")]
    [InlineData("permissionLoadBlocksReversedRange")]
    [InlineData("workOrderGapsBlockReversedRange")]
    [InlineData("prtgEffectivenessUsesSharedCheck")]
    public void 起訖日期檢查行為(string caseName)
    {
        var scriptDir = Path.Combine(FindRepoRoot(), "LogForesight.Tests", "JsBehavior");
        var script = Path.Combine(scriptDir, "date-range.behavior.mjs");
        Assert.True(File.Exists(script), $"找不到行為測試腳本: {script}");

        var r = NodeRuntime.RunOrFail(
            new[] { script, caseName }, scriptDir,
            timeout: TimeSpan.FromSeconds(30), label: caseName);

        Assert.True(r.ExitCode == 0, $"行為案例失敗：{caseName}{Environment.NewLine}{r.Stdout}{r.Stderr}");
        Assert.Contains($"PASS {caseName}", r.Stdout);
    }

    /// <summary>起訖比較與區間天數上限只在 core/date-range.js；頁面模組一律呼叫它</summary>
    [Fact]
    public void 頁面模組沒有另寫起訖比較()
    {
        var pages = Path.Combine(FindRepoRoot(), "LogForesight.Web", "wwwroot", "js", "pages");
        var comparison = new System.Text.RegularExpressions.Regex(
            @"\b(from|fromDate|start|startDate)(Input)?(\.value)?\s*[<>]=?\s*(to|toDate|end|endDate|through)\b|[<>]=?\s*366\b");

        var hits = Directory.GetFiles(pages, "*.js")
            .SelectMany(file => File.ReadAllLines(file)
                .Select((line, index) => (file: Path.GetFileName(file), line, number: index + 1)))
            .Where(x => comparison.IsMatch(x.line))
            .Select(x => $"{x.file}:{x.number} {x.line.Trim()}")
            .ToList();

        Assert.True(hits.Count == 0, "請改用 core/date-range.js 的 rangeProblem：" + Environment.NewLine + string.Join(Environment.NewLine, hits));
    }
}
