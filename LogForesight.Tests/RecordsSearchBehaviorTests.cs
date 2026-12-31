using System.Text;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 問題查詢頁 search() 的競態與失敗態：抽出 production 函式逐案檢查。
/// </summary>
public class RecordsSearchBehaviorTests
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
    [InlineData("舊回應晚到不渲染")]
    [InlineData("視角切換後舊回應不進render")]
    [InlineData("同序號但視角已變也丟棄")]
    [InlineData("api擲錯呼叫renderError")]
    [InlineData("舊請求失敗不蓋掉新結果")]
    [InlineData("依主機視角不送逾期不顯示標籤且提示被略過")]
    [InlineData("切回明細恢復逾期與標籤且提示消失")]
    [InlineData("依問題視角只略過逾期")]
    [InlineData("支援矩陣與後端一致")]
    [InlineData("風險層級欄位只篩一級時其他欄顯示破折號")]
    [InlineData("aiSummaryStaleResponseIsDropped")]
    [InlineData("aiSummaryFailureShowsNoticeAndKeepsPrevious")]
    [InlineData("aiSummaryFailureAfterFilterChangeIsSilent")]
    [InlineData("aiSummary429KeepsRestMessage")]
    [InlineData("aiSummary429ThenFailureShowsSingleNoticeAndKeepsPrevious")]
    [InlineData("主機欄_完全相同的一台自動加入")]
    [InlineData("主機欄_只有一台符合自動加入")]
    [InlineData("主機欄_兩台以上不查詢並打開清單")]
    [InlineData("主機欄_符合的主機都已選過時照常查詢")]
    [InlineData("主機欄_兩台顯示名稱相同時不自動加入")]
    [InlineData("主機欄_一台都沒有")]
    [InlineData("主機欄_主機清單讀取失敗")]
    [InlineData("主機欄_直接點近7天也先查主機")]
    [InlineData("主機欄_改字後錯誤消失")]
    [InlineData("主機欄_從清單選了之後錯誤消失")]
    [InlineData("主機欄_清空欄位後套用錯誤消失")]
    [InlineData("主機欄_套用條件清空欄位時清掉錯誤")]
    [InlineData("主機欄_查詢中改字不加條件不顯示錯誤")]
    [InlineData("主機欄_前一次查詢未回時改字清單不停在重查狀態")]
    [InlineData("主機欄_較新的查詢接手時舊的主機回應不動畫面")]
    [InlineData("主機欄_擋下後AI歸納不送請求")]
    [InlineData("主機欄_打了字沒查詢就按AI歸納不送請求")]
    [InlineData("主機欄_在第3頁自動加入時送出第1頁")]
    [InlineData("主機欄_擋下後換視角沒有舊的列")]
    [InlineData("主機欄_空白時不多送請求")]
    [InlineData("主機欄_擋下後才回來的AI歸納丟掉")]
    [InlineData("主機欄_查主機期間離開明細後AI歸納丟掉")]
    [InlineData("主機欄_先讀取失敗再成功且全部已選時清掉錯誤")]
    [InlineData("主機欄_換視角查主機期間顯示重查中且不能複製舊列")]
    [InlineData("主機欄_只打字還沒查詢時照常能問AI")]
    [InlineData("主機欄_查詢擋下後不能問AI_到下一次查詢為止")]
    [InlineData("主機欄_擋下後清空還沒查詢不能歸納")]
    [InlineData("日期有誤被擋下時不能問AI")]
    [InlineData("主機欄_點欄位或焦點回來時以現值重開清單")]
    [InlineData("主機欄_不到兩個字時點它不查")]
    [InlineData("主機欄_按到主機欄後焦點在主機欄且清單打開")]
    [InlineData("主機欄_完整IP只有相近的主機時不自動換台")]
    [InlineData("主機欄_完整IP相近的都已選過時也不照常查詢")]
    [InlineData("主機欄_完整IP完全相同自動加入")]
    [InlineData("主機欄_半截IP只有一台符合自動加入")]
    [InlineData("主機欄_站台顯示的寫法貼回來認得")]
    [InlineData("主機欄_全文查得到時不再查第二次")]
    [InlineData("主機欄_只靠前段查到的不自動採用")]
    [InlineData("主機欄_建議清單貼全名也查得到")]
    [InlineData("主機欄_條件標籤與清單同寫法")]
    [InlineData("主機欄_查詢中清空欄位照常查詢")]
    [InlineData("主機欄_已選的不算不只一台")]
    [InlineData("主機欄_打的字等於已選的那台時不改加別台")]
    [InlineData("主機欄_結果被截斷時扣掉已選剩一台也不自動加入")]
    [InlineData("主機欄_結果被截斷而列出的全都已選時不照常查詢")]
    [InlineData("主機欄_離開欄位後才到的清單不打開")]
    [InlineData("找資料帶入條件時收起主機建議清單")]
    public void 查詢頁search行為(string caseName)
    {
        var scriptDir = Path.Combine(FindRepoRoot(), "LogForesight.Tests", "JsBehavior");
        var script = Path.Combine(scriptDir, "records-search.behavior.mjs");
        Assert.True(File.Exists(script), $"找不到行為測試腳本: {script}");

        var r = NodeRuntime.RunOrFail(
            new[] { script, caseName }, scriptDir,
            timeout: TimeSpan.FromSeconds(15), label: caseName);
        var stdout = r.Stdout;
        var stderr = r.Stderr;

        Assert.True(r.ExitCode == 0, $"行為案例失敗：{caseName}{Environment.NewLine}{stdout}{stderr}");
        Assert.Contains($"PASS {caseName}", stdout);
    }
}
