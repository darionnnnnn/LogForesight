using System.Text.RegularExpressions;
using Xunit;

namespace LogForesight.Tests;

/// <summary>管理頁的常駐說明只留一句；例外與限制收在欄位旁的「?」裡，一句都不能掉。</summary>
public sealed class ManagementNoteWordingUiTests
{
    private static string View(string name) => Web("Views", "Pages", name);

    private static string Script(string name) => Web("wwwroot", "js", "pages", name);

    private static string Web(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(new[] { dir!.FullName, "LogForesight.Web" }.Concat(parts).ToArray()));
    }

    /// <summary>取出指定 id 元素的常駐文字</summary>
    private static string Text(string view, string id)
    {
        var match = Regex.Match(view, $"<(\\w+)[^>]*\\bid=\"{id}\"[^>]*>(.*?)</\\1>", RegexOptions.Singleline);
        Assert.True(match.Success, $"找不到 #{id}");
        return match.Groups[2].Value.Trim();
    }

    /// <summary>全部「?」說明的內容</summary>
    private static string Helps(string view) =>
        string.Join("\n", Regex.Matches(view, "data-bs-content=\"([^\"]*)\"").Select(m => m.Groups[1].Value));

    private static void AssertInHelp(string view, params string[] sentences)
    {
        var helps = Helps(view);
        foreach (var sentence in sentences) Assert.Contains(sentence, helps);
    }

    [Fact]
    public void NetIQ指紋欄只常駐套用範圍與填法()
    {
        var view = View("Netiq.cshtml");
        Assert.Equal("套用於全部 Sentinel，一行一個", Text(view, "opt-trusted-cert-help"));
        AssertInHelp(view, "也可用逗號或分號分隔", "任何一個相符就信任", "按「測試連線」會顯示伺服器出示的指紋", "單一指紋內可含冒號或空白", "憑證更新後指紋會改變");
    }

    [Fact]
    public void 磁碟趨勢預覽只常駐一句()
    {
        var view = View("Rules.cshtml");
        Assert.Equal("預覽不會儲存；啟用時會檢查是否有資料足夠的 sensor", Text(view, "rule-disk-preview-description"));
        AssertInHelp(view, "只讀已完成日資料", "最多選 730 日", "每頁最多 100 組", "同一 sensor 跨日會重複計入", "只涵蓋目前頁面",
            "6 日資料不等於已驗證", "超過 28 日也不等於語意已驗證");
        Assert.DoesNotContain("正式站", view);

        var script = Script("rules.js");
        Assert.DoesNotContain("正式站", script);
        Assert.DoesNotContain("rule-disk-preview-description", script);
    }

    [Fact]
    public void 精靈全部處理完的提示不寫完成()
    {
        Assert.Contains("<span>全部步驟都已處理（含跳過的步驟）。</span>", View("Setup.cshtml"));
    }

    [Fact]
    public void 有效日說明不寫死規則要求的天數()
    {
        var script = Script("host-detail.js");
        Assert.Contains("就緒：有效日已達規則要求的天數（預設 28 天）", script);
        Assert.Contains("有效日不足：有效日還沒達到規則要求的天數，欄內寫「資料累積中」。", script);
        Assert.DoesNotContain("滿 28 天", script);
    }

    [Fact]
    public void 儀表板用資料不完整()
    {
        var script = Script("dashboard.js");
        Assert.Contains("未回報、資料不完整與隱藏項目仍須檢查", script);
        Assert.DoesNotContain("涵蓋缺口", script);
    }

    [Theory]
    [InlineData("wwwroot/js/pages/hosts.js")]
    [InlineData("wwwroot/js/pages/groups.js")]
    [InlineData("wwwroot/js/pages/netiq-import-wizard.js")]
    [InlineData("wwwroot/js/pages/work-orders.js")]
    [InlineData("Views/Pages/Hosts.cshtml")]
    [InlineData("Views/Pages/Netiq.cshtml")]
    [InlineData("Services/AdminReminderService.cs")]
    public void 未分組的可見對象不漏掉能看全部主機的角色(string path)
    {
        var source = Web(path.Split('/'));
        Assert.DoesNotContain("只有管理者與負責人", source);
        Assert.Contains("一般使用者看不到，負責人除外", source);
    }

    [Fact]
    public void 日風險等級顯示只常駐一句()
    {
        var view = View("Settings.cshtml");
        Assert.Equal("未勾選等級的風險日不會出現在儀表板、報表與問題查詢。", Text(view, "day-risk-level-note"));
        AssertInHelp(view, "儀表板 KPI、報表趨勢、問題查詢的統計與清單", "判定結果本身不受影響", "風險日詳情的直接連結與主機詳情頁的時間軸不受此設定影響");
    }
}
