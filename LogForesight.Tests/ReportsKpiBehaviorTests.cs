using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 報表頁（pages/reports.js）的行為：第一排四格（含資料完整度五種狀態）、處理進度條、排行標籤、
/// 風險趨勢折線圖與工具列條件文字。實際執行 production 函式原文，只替換 DOM 與 Chart 包裝層。
/// </summary>
public class ReportsKpiBehaviorTests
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
    [InlineData("資料完整度_無資料")]
    [InlineData("資料完整度_完整")]
    [InlineData("資料完整度_缺漏")]
    [InlineData("資料完整度_落後")]
    [InlineData("資料完整度_缺漏且落後")]
    [InlineData("未結案_有逾期副標寫逾期")]
    [InlineData("未結案_無逾期不出現逾期字樣")]
    [InlineData("未結案_四種顯示範圍的下鑽網址")]
    [InlineData("受影響主機寫成N除以M台")]
    [InlineData("對比_分母為0寫前期0不畫箭頭")]
    [InlineData("對比_前期為0寫前期0不畫箭頭")]
    [InlineData("對比_前期沒有資料")]
    [InlineData("對比_正常時寫出分子與分母")]
    [InlineData("前期為空時對比副標留空")]
    [InlineData("處理進度_總數為0顯示空狀態且沒有條")]
    [InlineData("處理進度_三段相加等於總數且替代文字含三段數字")]
    [InlineData("處理進度_零值段不畫但數字仍列出")]
    [InlineData("處理進度_中風險被隱藏時風險層級只列高")]
    [InlineData("排行標籤_有顯示名")]
    [InlineData("排行標籤_沒有顯示名")]
    [InlineData("排行_其他不進圖表_改成圖下一行_表格仍列彙總")]
    [InlineData("排行_沒有其他時不顯示那行")]
    [InlineData("排行_沒有資料時收掉上一次的其他那行")]
    [InlineData("排行_座標軸名稱後接完整數值_截斷只截名稱")]
    [InlineData("趨勢圖是折線_高實線淡面積_中實線_前期虛線")]
    [InlineData("趨勢圖_工具列帶完整CSV下載連結")]
    [InlineData("趨勢圖下鑽_高_中_前期各帶各的日期與層級")]
    [InlineData("趨勢圖_前期早於保留線的點為null_不畫點_表格留白_不下鑽")]
    [InlineData("趨勢圖下鑽帶上顯示範圍")]
    [InlineData("趨勢圖_沒有前期資料時不畫前期線")]
    [InlineData("趨勢圖_中風險被隱藏時只畫高")]
    [InlineData("趨勢圖_期間全為0顯示無資料")]
    [InlineData("條件文字只讀已套用的快照_不讀還沒套用的輸入")]
    [InlineData("工具列條件文字")]
    public void 報表頁行為(string caseName)
    {
        var scriptDir = Path.Combine(FindRepoRoot(), "LogForesight.Tests", "JsBehavior");
        var script = Path.Combine(scriptDir, "reports-kpi.behavior.mjs");
        Assert.True(File.Exists(script), $"找不到行為測試腳本: {script}");

        var r = NodeRuntime.RunOrFail(
            new[] { script, caseName }, scriptDir,
            timeout: TimeSpan.FromSeconds(60), label: caseName);

        Assert.True(r.ExitCode == 0, $"行為案例失敗：{caseName}{Environment.NewLine}{r.Stdout}{r.Stderr}");
        Assert.Contains($"PASS {caseName}", r.Stdout);
    }
}
