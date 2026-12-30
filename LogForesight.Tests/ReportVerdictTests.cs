using System.Text.RegularExpressions;
using LogForesight.Web.Models.Dto;
using LogForesight.Web.Services;
using Xunit;

namespace LogForesight.Tests;

/// <summary>報表總覽結論句的組句規則（WEB-SPEC §9.6）：判定順序與門檻是契約</summary>
public class ReportVerdictTests
{
    private static ReportVerdictInput In(int open = 0, int progress = 0, int resolved = 0, int overdue = 0, string scope = "all",
        bool noData = false, bool hidden = false, int days = 30, int daily = 0, int high = 0, int previous = 0, string? label = "前 30 天",
        bool outOf = false, bool partial = false, bool partialData = false, bool comparisonNoData = false, int missing = 0, bool lagging = false) =>
        new(scope, noData, hidden,
            new HandlingTodoDto { OpenCount = open, InProgressCount = progress, ResolvedCount = resolved, OverdueCount = overdue, TotalCount = open + progress + resolved },
            days, daily, label == null ? null : high - previous, label, outOf, partial, partialData, comparisonNoData, missing, lagging, "2026-12-27");

    private static string Lead(ReportVerdictInput i) => string.Concat(ReportVerdict.Build(i).Lead.Select(p => p.Text));

    private static string[] Notes(ReportVerdictInput i) => ReportVerdict.Build(i).Notes.ToArray();

    [Fact]
    public void 第一列_沒有資料而且沒有風險()
    {
        Assert.Equal("這段期間還沒有資料，看不出有沒有風險。", Lead(In(noData: true)));
        Assert.Equal("這段期間還沒有資料，看不出有沒有風險。", Lead(In(noData: true, hidden: true, scope: "open")));
        // 排程還沒跑完時完整度是沒有資料，但已收到的風險照樣算
        Assert.Equal("3 筆風險都還沒處理。", Lead(In(open: 3, noData: true)));
    }

    [Fact]
    public void 第二列_風險等級全部藏起來() =>
        Assert.Equal("目前的顯示設定沒有列出任何風險等級。", Lead(In(hidden: true, scope: "open")));

    [Theory]
    [InlineData("unassigned", "未指派")]
    [InlineData("open", "未處理")]
    [InlineData("unresolved", "未結案")]
    public void 第三列_縮小顯示範圍的四種寫法(string scope, string name)
    {
        Assert.Equal($"沒有符合「{name}」的風險。", Lead(In(scope: scope)));
        Assert.Equal($"符合「{name}」的 12 筆風險都處理完了。", Lead(In(resolved: 12, scope: scope)));
        Assert.Equal($"符合「{name}」的風險有 55 筆沒結案。", Lead(In(open: 55, scope: scope)));
        Assert.Equal($"符合「{name}」的風險有 55 筆沒結案，其中 6 筆逾期。", Lead(In(open: 55, overdue: 6, scope: scope)));
    }

    [Fact]
    public void 第四到第九列()
    {
        Assert.Equal("這段期間沒有主機出現風險。", Lead(In()));
        Assert.Equal("這段期間的 198 筆風險都處理完了。", Lead(In(resolved: 198)));
        Assert.Equal("還有 55 筆風險沒結案，其中 6 筆逾期。", Lead(In(open: 17, progress: 38, resolved: 1, overdue: 6)));
        Assert.Equal("198 筆風險都還沒處理。", Lead(In(open: 198)));
        Assert.Equal("還有 55 筆風險沒結案，其中 17 筆還沒開始處理。", Lead(In(open: 17, progress: 38, resolved: 9)));
        Assert.Equal("還有 55 筆風險沒結案，都還沒開始處理。", Lead(In(open: 55, resolved: 9)));
        Assert.Equal("還有 38 筆風險沒結案，都在處理中。", Lead(In(progress: 38, resolved: 9)));
    }

    [Fact]
    public void 全部未處理而且有逾期_寫逾期且只有逾期那幾個字標紅()
    {
        var lead = ReportVerdict.Build(In(open: 10, overdue: 2)).Lead;

        Assert.Equal("還有 10 筆風險沒結案，其中 2 筆逾期。", string.Concat(lead.Select(p => p.Text)));
        Assert.Equal("2 筆逾期", Assert.Single(lead, p => p.Alert).Text);
    }

    [Theory]
    [InlineData(10, 8, 1)]   // 剛好八成
    [InlineData(10, 7, 0)]   // 差一天
    [InlineData(30, 24, 1)]
    [InlineData(30, 23, 0)]
    [InlineData(5, 4, 1)]    // 期間至少 5 天
    [InlineData(4, 4, 0)]
    [InlineData(1, 1, 0)]
    public void 幾乎天天高風險的門檻(int days, int highDays, int expected) =>
        Assert.Equal(expected, ReportVerdict.DailyHighRiskHosts(new[] { new DashboardHostDto { HighRiskDays = highDays } }, days));

    [Theory]
    [InlineData(13, 12, "高風險比前 30 天多 1 筆")]
    [InlineData(12, 13, "高風險比前 30 天少 1 筆")]
    [InlineData(100, 100, "高風險和前 30 天一樣多")]
    [InlineData(1, 0, "高風險比前 30 天多 1 筆")]
    [InlineData(0, 0, "高風險和前 30 天一樣多")]
    public void 小字_和比較期間比高風險筆數(int high, int previous, string expected) =>
        Assert.Equal(new[] { expected }, Notes(In(open: 1, high: high, previous: previous)));

    [Fact]
    public void 小字_比較期間的叫法()
    {
        Assert.Equal("前 30 天", ReportVerdict.PeriodLabel("previous", 30));
        Assert.Equal("前一天", ReportVerdict.PeriodLabel("previous", 1));
        Assert.Equal("去年同期", ReportVerdict.PeriodLabel("yoy", 30));
    }

    [Fact]
    public void 小字_超出保留期改寫警示_沒有可比的前期就不寫增減()
    {
        Assert.Equal(new[] { ReportVerdict.OutOfRetentionText }, Notes(In(open: 1, label: null, outOf: true)));
        Assert.Equal(new[] { ReportVerdict.PartialRetentionText }, Notes(In(open: 1, label: null, partial: true)));
        Assert.Equal(new[] { ReportVerdict.PartialDataText }, Notes(In(open: 1, label: null, partialData: true)));
        Assert.Equal(new[] { ReportVerdict.NoComparisonDataText }, Notes(In(open: 1, label: null, comparisonNoData: true)));
        // 整段早於保留期而且已清除：原因是保留期
        Assert.Equal(new[] { ReportVerdict.OutOfRetentionText }, Notes(In(open: 1, label: null, outOf: true, comparisonNoData: true)));
        Assert.Empty(Notes(In(open: 1, label: null)));
        Assert.Equal(new[] { "2 台主機幾乎天天高風險", "高風險和前 30 天一樣多" }, Notes(In(open: 1, daily: 2)));
    }

    [Fact]
    public void 小字_資料狀況兩種都有就都寫()
    {
        static string[] Data(ReportVerdictInput i) => ReportVerdict.Build(i).DataNotes.ToArray();
        const string missing = "有 30 筆每日資料沒收到或不完整，實際可能更多";

        Assert.Equal(new[] { missing }, Data(In(open: 1, missing: 30)));
        Assert.Equal(new[] { "資料只到 12/27" }, Data(In(open: 1, lagging: true)));
        Assert.Equal(new[] { missing, "資料只到 12/27" }, Data(In(open: 1, missing: 30, lagging: true)));
    }

    [Fact]
    public void 第一二列成立時不寫增減與天天高風險()
    {
        Assert.Empty(Notes(In(noData: true, previous: 40, daily: 1)));
        Assert.Empty(Notes(In(hidden: true, previous: 40, daily: 1)));
    }

    [Fact]
    public void 報表摘要不帶沒人讀寫的欄位_儀表板的還在()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        var source = File.ReadAllText(Path.Combine(dir!.FullName, "LogForesight.Web", "Models", "Dto", "DashboardDtos.cs"));

        Assert.Single(Regex.Matches(source, "int AnalyzedHostDays"));
        Assert.Single(Regex.Matches(source, "int PendingRiskReviewDays"));
    }
}
