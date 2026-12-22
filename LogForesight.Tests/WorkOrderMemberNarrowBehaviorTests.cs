using Xunit;

namespace LogForesight.Tests;

/// <summary>交辦單成員表的窄螢幕版面。實際執行 work-order-detail.js 的 production 函式（見 JsBehavior/work-order-member-narrow.behavior.mjs）。</summary>
public sealed class WorkOrderMemberNarrowBehaviorTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        Assert.True(dir != null, "找不到 LogForesight.sln，無法定位專案根目錄");
        return dir!.FullName;
    }

    [NodeTheory]
    [InlineData("onlyHostColumnStaysOnNarrow")]
    [InlineData("narrowLineCarriesDueOverdueAndNotes")]
    [InlineData("narrowLineOmitsMissingValues")]
    [InlineData("replyPickerKeepsStatusUnderHostOnNarrow")]
    public void 成員表窄螢幕版面的production行為(string caseName)
    {
        var scriptDir = Path.Combine(FindRepoRoot(), "LogForesight.Tests", "JsBehavior");
        var script = Path.Combine(scriptDir, "work-order-member-narrow.behavior.mjs");
        Assert.True(File.Exists(script), $"找不到行為測試腳本: {script}");
        var r = NodeRuntime.RunOrFail(
            new[] { script, caseName }, scriptDir,
            timeout: TimeSpan.FromSeconds(60), label: caseName);
        Assert.True(r.ExitCode == 0, $"行為案例失敗：{caseName}{Environment.NewLine}{r.Stdout}{r.Stderr}");
        Assert.Contains($"PASS {caseName}", r.Stdout);
    }
}
