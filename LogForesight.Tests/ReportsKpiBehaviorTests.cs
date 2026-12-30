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
    [InlineData("三張卡的標籤數值與增減")]
    [InlineData("結論句與高風險卡讀同一個增減")]
    [InlineData("基準說明_和後端共用案例")]
    [InlineData("第一張卡_有進展時畫三段進度條")]
    [InlineData("第一張卡_全部未處理不畫進度條")]
    [InlineData("第一張卡_中風險被藏起來只寫高風險")]
    [InlineData("第一張卡_縮小顯示範圍時不說成整體")]
    [InlineData("第一張卡_未結案與未處理的範圍本來就沒有已結案")]
    [InlineData("三張卡的下鑽網址_全部與未指派")]
    [InlineData("結論句_逾期是連結_其他照文字")]
    [InlineData("結論句_沒有缺資料時問號仍在_沒有圓點")]
    [InlineData("結論句_大螢幕不輸出連結")]
    [InlineData("問題清單_天數用不重複的日子")]
    [InlineData("問題清單_標題重複或沒有白話說明時寫正式名稱")]
    [InlineData("問題清單_前面那段不可比時不標新出現")]
    [InlineData("清單_各最多五列_超過五筆才有看全部")]
    [InlineData("清單_下鑽網址_全部與未指派")]
    [InlineData("清單_下載CSV不管幾筆都在")]
    [InlineData("清單_沒有資料時各寫一句")]
    [InlineData("清單_大螢幕不輸出連結")]
    [InlineData("主機天數的寫法")]
    [InlineData("問題清單的四種說明")]
    [InlineData("排行標籤_有顯示名")]
    [InlineData("排行標籤_沒有顯示名")]
    [InlineData("走勢是折線_不填色_高中實線_前期灰虛線")]
    [InlineData("走勢_只有一天時畫出資料點")]
    [InlineData("趨勢圖_工具列帶完整CSV下載連結")]
    [InlineData("趨勢圖下鑽_高_中_前期各帶各的日期與層級")]
    [InlineData("趨勢圖_前期早於保留線的點為null_不畫點_表格留白_不下鑽")]
    [InlineData("趨勢圖下鑽帶上顯示範圍")]
    [InlineData("趨勢圖_沒有前期資料時不畫前期線")]
    [InlineData("趨勢圖_中風險被隱藏時只畫高")]
    [InlineData("趨勢圖_期間全為0顯示無資料")]
    [InlineData("條件文字只讀已套用的快照_不讀還沒套用的輸入")]
    [InlineData("工具列條件文字")]
    [InlineData("沒有資料的期間_走勢與清單都寫還沒有資料")]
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
