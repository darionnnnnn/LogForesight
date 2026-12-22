using Xunit;

namespace LogForesight.Tests;

/// <summary>使用者詳細頁：被指派歷程分頁與可見範圍提醒。</summary>
public class UserDetailBehaviorTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        Assert.True(dir != null, "找不到 LogForesight.sln，無法定位專案根目錄");
        return dir!.FullName;
    }

    [NodeTheory]
    [InlineData("歷程0筆顯示空狀態且只有一頁")]
    [InlineData("歷程20筆一頁放完")]
    [InlineData("歷程21筆分兩頁_換頁看到第21筆")]
    [InlineData("看得到全部主機的檢視者不顯示可能不完整")]
    [InlineData("受限的檢視者仍看得到提醒")]
    public void 使用者詳細頁行為(string caseName)
    {
        var scriptDir = Path.Combine(FindRepoRoot(), "LogForesight.Tests", "JsBehavior");
        var script = Path.Combine(scriptDir, "user-detail.behavior.mjs");
        Assert.True(File.Exists(script), $"找不到行為測試腳本: {script}");

        var r = NodeRuntime.RunOrFail(new[] { script, caseName }, scriptDir, timeout: TimeSpan.FromSeconds(30), label: caseName);
        Assert.True(r.ExitCode == 0, $"行為案例失敗：{caseName}{Environment.NewLine}{r.Stdout}{r.Stderr}");
        Assert.Contains($"PASS {caseName}", r.Stdout);
    }
}
