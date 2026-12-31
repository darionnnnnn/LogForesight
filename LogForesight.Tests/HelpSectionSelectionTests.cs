using LogForesight.Core.Models;
using LogForesight.Web.Auth;
using LogForesight.Web.Services;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 問操作的選段：固定的 20 句口語問題，每句標出應選到的小節（任一即可）。
/// <c>整章選法</c> 是同一句在「整章選取、上限 12000 token」做法下，應選小節所在章節有沒有被選到——
/// 留作對照基準，小節選法不得比它差。
/// </summary>
public class HelpSectionSelectionTests
{
    private static readonly HelpContentService Content = new();

    public sealed record Case(string Question, string Page, UserRole Role, bool WholeChapterBaselineHit, params string[] Expected);

    internal static readonly Case[] Cases =
    {
        // 處理人
        new("這頁怎麼用", "work-order-detail", UserRole.User, false, "handling#頁面與權限"),
        new("我修好了，要在哪裡按結案", "handler-detail", UserRole.User, true, "my-work#更新處理結果", "handling#回覆流程"),
        new("清單裡怎麼看不到我的單子", "handler-detail", UserRole.User, true, "my-work#找不到工作時"),
        new("上面那個紅紅黃黃是在講這天多嚴重嗎", "record-detail", UserRole.User, true, "record-detail#頁首摘要"),
        new("我只想看某一台機器上禮拜出了什麼事", "records", UserRole.User, true, "issues#篩選條件"),
        new("這個我真的弄不了，要怎麼往上報", "work-order-detail", UserRole.User, true,
            "handling#處理狀態模型", "handling#回覆流程", "my-work#更新處理結果"),
        new("問 AI 都沒反應，是不是壞掉了", "record-detail", UserRole.User, true, "faq#Q4"),
        new("說明打到一半先離開，打的字會不會不見", "handler-detail", UserRole.User, false, "my-work#草稿"),
        new("通知信一直沒收到", "records", UserRole.User, true, "faq#Q11:"),
        // 派工者
        new("怎麼把小王手上的單全部換給別人", "work-orders", UserRole.Admin, false, "handling#待派三段"),
        new("有些問題沒人接，要怎麼派出去", "work-orders", UserRole.Admin, false, "handling#待派與立即派工", "handling#待派三段"),
        new("這頁怎麼用", "work-orders", UserRole.Admin, false, "handling#頁面與權限"),
        new("這個一直跳很煩，可以讓它不要再出現嗎", "records", UserRole.Admin, true,
            "alert-tools#「不再顯示這個問題：選", "alert-tools#「不再顯示這個問題…」分流", "issues#「不再顯示"),
        // 檢視者
        new("首頁那個分數是怎麼算出來的", "dashboard", UserRole.Manager, false, "dashboard#1. 優先度分數"),
        new("要怎麼印出來給長官看", "reports", UserRole.Manager, false, "reports#工具列"),
        new("跟上一期比是變多還是變少", "reports", UserRole.Manager, true, "reports#三個數字", "reports#工具列"),
        new("卡片寫三台，點進去每列加起來怎麼不一樣", "dashboard", UserRole.Manager, true,
            "dashboard#下鑽對齊", "dashboard#常見問答", "issues#主機數口徑"),
        // 維護者
        new("我改過的規則升級之後又變回原本的了", "rules", UserRole.Admin, true, "rules#內建規則改版", "faq#Q7"),
        new("同一台機器變成兩筆，要怎麼併起來", "hosts", UserRole.Admin, false, "hosts#主機合併"),
        new("這頁怎麼用", "netiq", UserRole.Admin, false, "netiq#頁面基本資訊"),
    };

    private static IReadOnlyList<HelpSection> Select(Case c, string? previous = null) =>
        HelpSectionSelector.Select(c.Question, previous, c.Page,
            Content.GetVisibleChapters(RoleCapabilityMap.For(c.Role)), Content.SectionsOf);

    private static bool Matches(HelpSection section, string expected)
    {
        var parts = expected.Split('#', 2);
        return section.ChapterId == parts[0] && section.Heading.StartsWith(parts[1], StringComparison.Ordinal);
    }

    [Fact]
    public void 應選小節都真的存在()
    {
        var all = Content.Chapters.SelectMany(Content.SectionsOf).ToList();
        var missing = Cases.SelectMany(c => c.Expected).Where(e => !all.Any(s => Matches(s, e))).ToList();
        Assert.True(missing.Count == 0, "說明書沒有這些小節：" + string.Join("、", missing));
    }

    [Fact]
    public void 二十句操作問題全部選中應選的小節()
    {
        Assert.Equal(20, Cases.Length);
        var misses = Cases
            .Select(c => (Case: c, Selected: Select(c)))
            .Where(x => !x.Selected.Any(s => x.Case.Expected.Any(e => Matches(s, e))))
            .Select(x => $"{x.Case.Question}（{x.Case.Page}）→ " +
                         string.Join("、", x.Selected.Select(s => $"{s.ChapterId}#{s.Heading}")))
            .ToList();

        Assert.True(misses.Count == 0, "沒選中應選小節：\n" + string.Join("\n", misses));
        // 不得比整章選法差
        Assert.True(Cases.Length - misses.Count >= Cases.Count(c => c.WholeChapterBaselineHit));
    }

    [Fact]
    public void 選段總量不超過上限()
    {
        foreach (var c in Cases)
        {
            var total = Select(c).Sum(HelpSectionSelector.EstimateTokens);
            Assert.InRange(total, 1, HelpSectionSelector.TokenBudget);
        }
    }

    [Fact]
    public void 只在看得到的章節裡選()
    {
        foreach (var c in Cases)
        {
            var visible = Content.GetVisibleChapters(RoleCapabilityMap.For(c.Role)).Select(x => x.Id).ToHashSet();
            Assert.All(Select(c), s => Assert.Contains(s.ChapterId, visible));
        }
    }

    [Fact]
    public void 沒有關鍵字的問題靠目前頁面選到該頁的章節()
    {
        var onPage = Select(new Case("這頁怎麼用", "reports", UserRole.User, false));
        Assert.NotEmpty(onPage);
        Assert.All(onPage, s => Assert.Equal("reports", s.ChapterId));
        Assert.Empty(Select(new Case("這頁怎麼用", "", UserRole.User, false)));
    }

    [Fact]
    public void 追問沿用上一題的主題()
    {
        var followUp = new Case("那第二步呢", "dashboard", UserRole.User, false);
        var previous = "通知信一直沒收到";

        Assert.DoesNotContain(Select(followUp), s => Matches(s, "faq#Q11:"));
        Assert.Contains(Select(followUp, previous), s => Matches(s, "faq#Q11:"));
    }

    [Theory]
    [InlineData("整體工作流是什麼")]
    [InlineData("AI 停用是什麼")]
    [InlineData("孤兒是什麼")]
    [InlineData("暫停中交辦單是什麼")]
    [InlineData("主流程失敗是什麼")]
    [InlineData("仍有待補是什麼")]
    public void 用換掉的舊名稱提問_選得到新舊名稱對照(string question)
    {
        var selected = Select(new Case(question, "", UserRole.User, false));

        Assert.Contains(selected, s => Matches(s, "whats-changed#新舊名稱對照"));
    }

    [Fact]
    public void 切段依標題_程式區塊裡的井號不算標題()
    {
        var chapter = new HelpChapter("demo", "示範", "", new List<string>(), new List<string>(), "info-circle",
            AiContent: "# 示範\n## 甲\n內文\n```\n# 不是標題\n```\n### 乙\n內文二\n## 空的\n");

        var sections = HelpSectionSelector.Split(chapter);

        Assert.Equal(new[] { "甲", "乙" }, sections.Select(s => s.Heading));
        Assert.Contains("# 不是標題", sections[0].Text);
    }
}
