using System.Text.RegularExpressions;
using LogForesight.Web.Services;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 第 88 輪 D5：開放章節（所有人都看得到、會拿去回答「怎麼操作」）的 AI 版只用畫面上看得到的說法，
/// 不寫端點路徑、元素代號、程式檔名、能力代碼與程式識別字——模型照抄出來使用者看不懂也做不到。
/// </summary>
public sealed class HelpAiOpenChapterWordingGuardTests
{
    // 邊界用明確的 ASCII 環顧：.NET 的 \b 把中文字也當成詞字元，「呼叫api」這種貼著中文的寫法會漏掉
    private const string Start = "(?<![A-Za-z0-9_])";
    private const string End = "(?![A-Za-z0-9_])";

    private static readonly (string Name, Regex Pattern)[] Rules =
    {
        ("端點路徑", new Regex("api/|" + Start + "(?:GET|POST|PUT|DELETE|PATCH)" + End)),
        ("元素代號", new Regex(@"(?<![&A-Za-z0-9_/])#[a-z][a-z0-9_-]*|(?<![A-Za-z0-9_.])\.[a-z]+-[a-z0-9-]+")),
        ("程式檔名", new Regex(@"[A-Za-z0-9_-]+\.(?:cs|cshtml|js|mjs|css|json|sql|ps1|config)(?![A-Za-z])")),
        ("能力代碼", new Regex(Start + "(?:ViewAll|ViewAudit|Maintain|DevMonitor|ConfirmPermission|Handle|Assign|Capability)" + End)),
        ("程式識別字", new Regex(Start + "(?:[a-z]+[A-Z][A-Za-z0-9]*|[A-Z][a-z0-9]+(?:[A-Z][A-Za-z0-9]*)+|[a-z]+(?:_[a-z0-9]+)+)" + End))
    };

    /// <summary>形似識別字、但本來就是畫面或日常看得到的名稱</summary>
    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
    {
        "NetIQ", "LogForesight", "OpenAI",          // 產品名
        "RemoteConnectionManager", "TerminalServices", // Windows 事件來源名稱，畫面原樣顯示
        "serverAdmin",                               // 救援帳號的帳號名稱
        "EventId"                                    // 問題名稱在畫面上就寫「來源 EventId 編號」
    };

    private static List<string> Violations(string text) => Rules
        .SelectMany(r => r.Pattern.Matches(text).Where(m => !Allowed.Contains(m.Value))
            .Select(m => $"{r.Name}「{m.Value}」"))
        .ToList();

    [Fact]
    public void 開放章節的AI版只用畫面用語()
    {
        var open = new HelpContentService().Chapters.Where(c => c.Requires == null && c.Type == "markdown").ToList();
        Assert.True(open.Count >= 10, $"開放章節只有 {open.Count} 章");

        var found = open.SelectMany(c => Violations(c.ContentForAi).Select(v => $"{c.Id}：{v}")).ToList();

        Assert.True(found.Count == 0, "開放章節的 AI 版有畫面上看不到的字眼：\n" + string.Join("\n", found));
    }

    [Theory]
    [InlineData("呼叫api/records取得清單", "端點路徑")]
    [InlineData("送出 POST 請求", "端點路徑")]
    [InlineData("點 #btn-save 儲存", "元素代號")]
    [InlineData("套用 .lf-card 樣式", "元素代號")]
    [InlineData("改appsettings.json即可", "程式檔名")]
    [InlineData("需要ViewAll能力", "能力代碼")]
    [InlineData("欄位 updatedAt 表示時間", "程式識別字")]
    [InlineData("由 WorkOrderCoordinator 建立", "程式識別字")]
    [InlineData("讀 lf_top_issues 表", "程式識別字")]
    public void 反例會被抓到(string text, string rule)
    {
        Assert.Contains(Violations(text), v => v.StartsWith(rule, StringComparison.Ordinal));
    }
}
