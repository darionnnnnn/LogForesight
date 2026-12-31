using System.Text.RegularExpressions;
using LogForesight.Core.Persistence.Sql;
using LogForesight.Core.Service;
using LogForesight.Web.Auth;
using LogForesight.Web.Models.Dto;
using LogForesight.Web.Repositories;
using LogForesight.Web.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 批次 D（H8／O2）：沒有 AI 摘要時全站同一個出口——標題是當日最重的問題名稱與白話說明，不再是日期單獨一行、
/// 「（無 AI 摘要）」或「（統計模式紀錄，未呼叫 AI 分析）」；風險日詳情的標題與「狀況」不重複。
/// </summary>
public sealed class NoAiSummaryTests : IDisposable
{
    private readonly EfSqliteFixture _fixture = new();
    private readonly EfAnalysisRecordStore _recordStore;
    private readonly FakeHostStore _hosts = new();
    private readonly RecordQueryServiceFacade _service;
    private readonly Func<IssueExclusion, RecordQueryServiceFacade> _serviceWith;
    private readonly EfIssueAggregateQuery _aggregates;
    private readonly FakeSystemSettingsService _severity = new();

    // 舊版統計模式寫進資料庫的佔位字（既有資料仍帶著它；測試資料用拼接避免在原始碼留下整句，見守門測試）
    private static readonly string LegacyPlaceholder = "（統計模式紀錄，" + "未呼叫 AI 分析）";

    public NoAiSummaryTests()
    {
        _recordStore = new EfAnalysisRecordStore(_fixture.NewContext, "test");
        var visibility = new AlwaysVisibleService(_hosts);
        var severity = _severity;
        var settings = new FakeSystemSettingsStore();
        var issueHandlings = new FakeIssueHandlingStore();
        var cases = new FakeIssueCaseStore();
        var repository = new RecordRepository(_recordStore, _hosts, visibility, severity);
        _aggregates = new EfIssueAggregateQuery(_fixture.NewContext, _hosts);
        _serviceWith = exclusion => new RecordQueryServiceFacade(
            repository, new NullReportReader(), _hosts, new FakeUserStore(), new FakeHostGroupStore(), visibility,
            new FakeHandlingStore(), issueHandlings, cases, new FakeNoiseMarkStore(), new FakeRuleStore(),
            FakeCurrentUser.WithCapabilities(), settings, _aggregates,
            new OccurrenceStatusResolver(_hosts, issueHandlings, cases, settings),
            new FakeIssueOwnerStore(), severity, exclusion: exclusion);
        _service = _serviceWith(IssueExclusion.None);
    }

    public void Dispose() { _fixture.Dispose(); GC.SuppressFinalize(this); }

    private static LogIssueSignature Issue(string source, int eventId, IssueSeverity severity, int count,
        bool elevates = false, string? known = null, bool suppressed = false) => new()
        {
            LogName = "System", Source = source, EventId = eventId, Severity = severity, Count = count,
            ElevatesDayRisk = elevates, KnownIssue = known, Suppressed = suppressed, Category = IssueCategory.Other
        };

    private WebHost AddRecord(string name, DateTime date, string headline, string summary, params LogIssueSignature[] issues) =>
        AddRecord(name, date, headline, summary, RiskLevels.High, issues);

    private WebHost AddRecord(string name, DateTime date, string headline, string summary, string risk,
        params LogIssueSignature[] issues)
    {
        var host = TestData.AddHost(_hosts, name);
        _recordStore.Append(new DailyAnalysisRecord
        {
            HostId = host.HostId, Host = host.HostName, Date = date, RiskLevel = risk,
            Headline = headline, Summary = summary, TopIssues = issues.ToList()
        });
        return host;
    }

    private static readonly DateTime Day = DateTime.Today.AddDays(-1);

    // ── 判定：什麼算「沒有摘要」──────────────────────────────────

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("   ", true)]
    [InlineData("（統計模式紀錄，未呼叫 AI 分析）", true)]
    [InlineData("（統計已完成，AI 分析排隊中）", false)]   // 待補是另一種狀態（徽章表達），不在這裡改寫
    [InlineData("今日狀況正常，無需處理", false)]
    [InlineData("磁碟 I/O 錯誤，請檢查陣列", false)]
    [InlineData("（統計模式）", false)]                    // 只有一半特徵不算
    public void IsPlaceholder_空白與舊版佔位字才算沒有摘要(string? text, bool expected) =>
        Assert.Equal(expected, NoAiSummary.IsPlaceholder(text));

    // ── 標題：當日最重的問題名稱與白話說明 ───────────────────────

    [Fact]
    public void 標題是最重問題的名稱與白話說明()
    {
        var headline = NoAiSummary.HeadlineFor(new[]
        {
            Issue("app", 1, IssueSeverity.Low, count: 99),
            Issue("disk", 153, IssueSeverity.High, count: 3, known: "磁碟發生 I/O 錯誤"),
        });

        Assert.Equal("disk EventId 153：磁碟發生 I/O 錯誤", headline);
    }

    [Fact]
    public void 最重的判定_重大旗標優先於嚴重度_嚴重度優先於次數()
    {
        // 重大旗標 > 嚴重度
        Assert.StartsWith("elev EventId 2", NoAiSummary.HeadlineFor(new[]
        {
            Issue("high", 1, IssueSeverity.High, 50),
            Issue("elev", 2, IssueSeverity.Low, 1, elevates: true),
        }));
        // 嚴重度 > 次數
        Assert.StartsWith("high EventId 1", NoAiSummary.HeadlineFor(new[]
        {
            Issue("high", 1, IssueSeverity.High, 1),
            Issue("low", 2, IssueSeverity.Low, 500),
        }));
        // 同嚴重度時次數多者
        Assert.StartsWith("b EventId 2", NoAiSummary.HeadlineFor(new[]
        {
            Issue("a", 1, IssueSeverity.Medium, 3),
            Issue("b", 2, IssueSeverity.Medium, 4),
        }));
    }

    [Fact]
    public void 沒有已知說明時寫今日出現幾次()
    {
        Assert.Equal("svc EventId 7：今日出現 5 次",
            NoAiSummary.HeadlineFor(new[] { Issue("svc", 7, IssueSeverity.Medium, 5) }));
    }

    [Fact]
    public void 已抑制的問題不參與_全部被抑制時才使用()
    {
        Assert.StartsWith("shown EventId 2", NoAiSummary.HeadlineFor(new[]
        {
            Issue("muted", 1, IssueSeverity.High, 9, suppressed: true),
            Issue("shown", 2, IssueSeverity.Low, 1),
        }));
        Assert.StartsWith("muted EventId 1", NoAiSummary.HeadlineFor(new[]
        {
            Issue("muted", 1, IssueSeverity.High, 9, suppressed: true),
        }));
    }

    [Fact]
    public void 沒有任何問題時有固定標題_不是空白或日期()
    {
        var headline = NoAiSummary.HeadlineFor(Array.Empty<LogIssueSignature>());
        Assert.Equal(NoAiSummary.NoIssueHeadline, headline);
        Assert.False(NoAiSummary.IsPlaceholder(headline));
    }

    [Fact]
    public void 零問題但資料不完整_標題不寫未偵測到_有問題時不受影響()
    {
        var headline = NoAiSummary.HeadlineFor(Array.Empty<LogIssueSignature>(), coverageGap: true);

        Assert.Equal(NoAiSummary.NoIssueIncompleteHeadline, headline);
        Assert.Equal("資料不完整，尚未偵測到需要處理的問題", headline);
        Assert.DoesNotContain("今日未偵測到", headline);
        Assert.False(NoAiSummary.IsPlaceholder(headline));
        // 已存的是佔位字時，讀取端也依同一個判定改標題
        Assert.Equal(NoAiSummary.NoIssueIncompleteHeadline,
            NoAiSummary.ResolveHeadline("", Array.Empty<LogIssueSignature>(), coverageGap: true, RiskLevels.High));
        // 有問題時標題仍是最重的問題，資料不完整不改它
        Assert.StartsWith("shown EventId 2", NoAiSummary.HeadlineFor(new[] { Issue("shown", 2, IssueSeverity.Low, 1) }, coverageGap: true));
    }

    [Fact]
    public void 標題過長截斷到上限()
    {
        var headline = NoAiSummary.HeadlineFor(new[]
        {
            Issue("svc", 7, IssueSeverity.High, 1, known: new string('長', 300))
        });
        Assert.True(headline.Length <= AiDegradation.MaxConclusionChars, headline.Length.ToString());
    }

    [Fact]
    public void 解析標題_有摘要原樣回傳_佔位字才改寫()
    {
        var issues = new[] { Issue("disk", 153, IssueSeverity.High, 3, known: "磁碟錯誤") };
        Assert.Equal("AI 寫的標題", NoAiSummary.ResolveHeadline("AI 寫的標題", issues, coverageGap: false, RiskLevels.High));
        Assert.Equal("disk EventId 153：磁碟錯誤", NoAiSummary.ResolveHeadline(LegacyPlaceholder, issues, coverageGap: false, RiskLevels.High));
        Assert.Equal("disk EventId 153：磁碟錯誤", NoAiSummary.ResolveHeadline("", issues, coverageGap: false, RiskLevels.High));
        Assert.Equal("", NoAiSummary.ResolveSummary(LegacyPlaceholder));
        Assert.Equal("今日無異常訊號", NoAiSummary.ResolveSummary("今日無異常訊號"));
    }

    // ── 三個畫面同一個出口（清單、依主機、詳情與時間軸、儀表板排行）──────

    [Fact]
    public void 清單列_舊紀錄的佔位字改顯示最重問題()
    {
        AddRecord("HOST-A", Day, LegacyPlaceholder, LegacyPlaceholder,
            Issue("disk", 153, IssueSeverity.High, 3, known: "磁碟錯誤"));

        var item = Assert.Single(_service.Search(new RecordSearchRequest { Page = 1, PageSize = 50 }).Items);

        Assert.Equal("disk EventId 153：磁碟錯誤", item.Headline);
    }

    [Fact]
    public void 依主機視角_資料庫聚合也補上最重問題()
    {
        AddRecord("HOST-A", Day, LegacyPlaceholder, LegacyPlaceholder,
            Issue("low", 1, IssueSeverity.Low, 9), Issue("disk", 153, IssueSeverity.High, 3, known: "磁碟錯誤"));
        AddRecord("HOST-B", Day, "", "", RiskLevels.Low);
        AddRecord("HOST-C", Day, "AI 寫的標題", "AI 寫的說明", Issue("x", 1, IssueSeverity.High, 1));

        var rows = _aggregates.AggregateByHost(IssueExclusion.None, Day, Day, null)
            .ToDictionary(a => _hosts.GetAll().Single(h => h.HostId == a.HostId).HostName, a => a.LatestHeadline);

        Assert.Equal("disk EventId 153：磁碟錯誤", rows["HOST-A"]);
        Assert.Equal(NoAiSummary.NoIssueHeadline, rows["HOST-B"]);
        Assert.Equal("AI 寫的標題", rows["HOST-C"]);   // 邊界另一側：有 AI 標題不改
        // 依主機視角的 DTO 與聚合同一個值（不是日期單獨一行）
        var group = _service.SearchByHost(new RecordSearchRequest { Page = 1, PageSize = 50 }).Items;
        Assert.All(group, g => Assert.False(string.IsNullOrWhiteSpace(g.LatestHeadline)));
    }

    [Fact]
    public void 詳情_標題補最重問題_狀況不重複同一句()
    {
        var host = AddRecord("HOST-A", Day, LegacyPlaceholder, LegacyPlaceholder,
            Issue("disk", 153, IssueSeverity.High, 3, known: "磁碟錯誤"));

        var detail = _service.GetDetail(host.HostId, Day);

        Assert.Equal("disk EventId 153：磁碟錯誤", detail.Headline);
        Assert.Equal("", detail.Summary);
        Assert.NotEqual(detail.Headline, detail.Summary);
    }

    [Fact]
    public void 詳情_有AI摘要時標題與狀況原樣不動()
    {
        var host = AddRecord("HOST-A", Day, "AI 標題", "AI 狀況說明", Issue("disk", 153, IssueSeverity.High, 3));

        var detail = _service.GetDetail(host.HostId, Day);

        Assert.Equal("AI 標題", detail.Headline);
        Assert.Equal("AI 狀況說明", detail.Summary);
    }

    [Fact]
    public void 主機詳情時間軸_補最重問題()
    {
        var host = AddRecord("HOST-A", Day, LegacyPlaceholder, LegacyPlaceholder,
            Issue("disk", 153, IssueSeverity.High, 3, known: "磁碟錯誤"));

        var cell = _service.GetHostDetail(host.HostId, days: 7).Timeline.Single(t => t.HasRecord);

        Assert.Equal("disk EventId 153：磁碟錯誤", cell.Headline);
    }

    [Theory]
    [InlineData("資料不完整")]
    [InlineData("最重的被隱藏")]
    [InlineData("全部被隱藏")]
    public void 待補日的清單與主機彙總寫同一句(string scenario)
    {
        const string queued = "（統計已完成，AI 分析排隊中）";
        var issues = new List<LogIssueSignature>();
        if (scenario != "資料不完整") issues.Add(Issue("disk", 153, IssueSeverity.High, 3, known: "磁碟錯誤"));
        if (scenario == "最重的被隱藏") issues.Add(Issue("svc", 7, IssueSeverity.Low, 2));
        if (scenario != "資料不完整") _severity.VisibleSeverities = new HashSet<string> { "Medium", "Low" };
        var host = TestData.AddHost(_hosts, "HOST-A");
        _recordStore.Append(new DailyAnalysisRecord
        {
            HostId = host.HostId, Host = host.HostName, Date = Day,
            // 沒有任何問題、又不是低風險又沒有缺口時留空，這裡的缺口情境用低風險
            RiskLevel = scenario == "資料不完整" ? RiskLevels.Low : RiskLevels.High,
            Headline = queued, Summary = queued, AiPending = true, DataIncomplete = scenario == "資料不完整", TopIssues = issues
        });
        var expected = scenario switch
        {
            "資料不完整" => NoAiSummary.NoIssueIncompleteHeadline,
            "最重的被隱藏" => "svc EventId 7：今日出現 2 次",
            _ => ""
        };

        var item = Assert.Single(_service.Search(new RecordSearchRequest { Page = 1, PageSize = 50 }).Items);
        var group = Assert.Single(_service.SearchByHost(new RecordSearchRequest { Page = 1, PageSize = 50 }).Items);

        Assert.Equal(expected, item.Headline);
        Assert.Equal(expected, group.LatestHeadline);
    }

    [Fact]
    public void 儀表板主機排行_記憶體聚合補最重問題()
    {
        var hostsByName = new Dictionary<string, WebHost>(StringComparer.OrdinalIgnoreCase);
        var record = new DailyAnalysisRecord
        {
            HostId = 1, Host = "HOST-A", Date = Day, RiskLevel = RiskLevels.High, Headline = LegacyPlaceholder,
            TopIssues = new List<LogIssueSignature> { Issue("disk", 153, IssueSeverity.High, 3, known: "磁碟錯誤") }
        };

        var host = Assert.Single(RecordStatsBuilder.BuildHostRanking(new List<DailyAnalysisRecord> { record }, hostsByName, IssueExclusion.None));

        Assert.Equal("disk EventId 153：磁碟錯誤", host.LatestHeadline);
    }

    // ── 要換標題而沒有可見問題：不是低風險就不寫「沒有問題」────────

    [Theory]
    [InlineData("")]
    [InlineData(NoAiSummary.QueuedText)]
    [InlineData(LogAnalysisService.LowRiskHeadline)]
    [InlineData(NoAiSummary.NoIssueHeadline)]
    [InlineData(NoAiSummary.NoIssueIncompleteHeadline)]
    public void 非低風險且沒有可見問題_不寫沒有問題(string stored)
    {
        var none = Array.Empty<LogIssueSignature>();
        Assert.Equal("", NoAiSummary.ResolveHeadline(stored, none, coverageGap: false, RiskLevels.High));
        Assert.Equal(NoAiSummary.NoIssueIncompleteHeadline,
            NoAiSummary.ResolveHeadline(stored, none, coverageGap: true, RiskLevels.High));
    }

    [Fact]
    public void 依主機聚合_高風險空標題零問題回空字串()
    {
        AddRecord("HOST-D", Day, "", "");

        var row = Assert.Single(_aggregates.AggregateByHost(IssueExclusion.None, Day, Day, null));

        Assert.Equal("", row.LatestHeadline);
    }

    // ── 存檔標題是低風險固定句或「沒有問題」────────────────────

    [Theory]
    [InlineData(LogAnalysisService.LowRiskHeadline, "高")]
    [InlineData(NoAiSummary.NoIssueHeadline, "中")]
    [InlineData(NoAiSummary.NoIssueIncompleteHeadline, "高")]
    [InlineData(LogAnalysisService.LowRiskHeadline, "低")]
    [InlineData(NoAiSummary.NoIssueHeadline, "低")]
    public void 固定句遇到非低風險改寫問題名稱_低風險維持(string stored, string risk)
    {
        var host = AddRecord("HOST-A", Day, stored, "", risk, Issue("disk", 153, IssueSeverity.High, 3, known: "磁碟錯誤"));
        var expected = risk == RiskLevels.Low ? stored : "disk EventId 153：磁碟錯誤";
        var request = new RecordSearchRequest { Page = 1, PageSize = 50, RiskLevels = new List<string> { risk } };

        Assert.Equal(expected, Assert.Single(_service.Search(request).Items).Headline);
        Assert.Equal(expected, _service.GetDetail(host.HostId, Day).Headline);
        Assert.Equal(expected, Assert.Single(_aggregates.AggregateByHost(IssueExclusion.None, Day, Day, null)).LatestHeadline);
    }

    // ── 詳情已清除：以資料列原標題為準 ───────────────────────────

    [Fact]
    public void 詳情已清除的高風險日_各處都是原標題_詳情仍標AI()
    {
        var host = AddRecord("HOST-A", Day, "AI 當時寫的標題", "AI 說明", Issue("disk", 153, IssueSeverity.High, 3));
        using (var ctx = _fixture.NewContext())
            ctx.DailyRecords.Where(r => r.HostId == host.HostId).ExecuteUpdate(s => s
                .SetProperty(r => r.DetailPruned, true).SetProperty(r => r.ContentJson, "")
                .SetProperty(r => r.AiAnalyzed, true));

        var detail = _service.GetDetail(host.HostId, Day);

        Assert.Equal("AI 當時寫的標題", Assert.Single(_service.Search(new RecordSearchRequest { Page = 1, PageSize = 50 }).Items).Headline);
        Assert.Equal("AI 當時寫的標題", detail.Headline);
        Assert.True(detail.AiAnalyzed);
        Assert.Equal("AI 當時寫的標題", _service.GetHostDetail(host.HostId, days: 7).Timeline.Single(t => t.HasRecord).Headline);
        Assert.Equal("AI 當時寫的標題",
            Assert.Single(_service.SearchByHost(new RecordSearchRequest { Page = 1, PageSize = 50 }).Items).LatestHeadline);
    }

    // ── 靜音的問題不當標題 ───────────────────────────────────────

    [Theory]
    [InlineData(true)]    // 目前靜音中
    [InlineData(false)]   // 靜音已到期，但紀錄日落在區間內
    public void 最重的問題已靜音_各處標題都選下一個(bool current)
    {
        var host = AddRecord("HOST-A", Day, NoAiSummary.QueuedText, NoAiSummary.QueuedText,
            Issue("disk", 153, IssueSeverity.High, 3, known: "磁碟錯誤"), Issue("svc", 7, IssueSeverity.Medium, 2));
        var today = DateTime.Today;
        var exclusion = IssueExclusion.From(new[]
        {
            new IssueProfile
            {
                SourceName = "DISK", EventId = 153,
                Mutes = { new MuteInterval { From = Day, To = current ? today : Day } }
            }
        }, today);

        const string expected = "svc EventId 7：今日出現 2 次";
        var service = _serviceWith(exclusion);
        var record = Assert.Single(_recordStore.QueryLightweight(new RecordQueryFilter { From = Day, To = Day }));

        Assert.Equal(expected, Assert.Single(_aggregates.AggregateByHost(exclusion, Day, Day, null)).LatestHeadline);
        Assert.Equal(expected, Assert.Single(service.Search(new RecordSearchRequest { Page = 1, PageSize = 50 }).Items).Headline);
        Assert.Equal(expected, Assert.Single(service.Search(new RecordSearchRequest
        {
            Page = 1, PageSize = 50, Statuses = new List<string> { "open" }
        }).Items).Headline);
        Assert.Equal(expected, service.GetDetail(host.HostId, Day).Headline);
        Assert.Equal(expected, service.GetHostDetail(host.HostId, days: 7).Timeline.Single(t => t.HasRecord).Headline);
        Assert.Equal(expected, Assert.Single(RecordStatsBuilder.BuildHostRanking(new List<DailyAnalysisRecord> { record },
            new Dictionary<string, WebHost>(StringComparer.OrdinalIgnoreCase), exclusion)).LatestHeadline);
    }

    [Fact]
    public void 同分時依名稱決勝_傳入順序與素材來源不影響標題()
    {
        var first = Issue("alpha", 1, IssueSeverity.High, 2, elevates: true);
        var second = Issue("beta", 2, IssueSeverity.High, 2, elevates: true);
        const string expected = "alpha EventId 1：今日出現 2 次";

        Assert.Equal(expected, NoAiSummary.HeadlineFor(new[] { first, second }));
        Assert.Equal(expected, NoAiSummary.HeadlineFor(new[] { second, first }));

        // 資料庫子列那一路（NameOf 組名稱）同樣挑到這一個
        var candidates = new[] { second, first }.Select(i => new NoAiSummary.Candidate(
            NoAiSummary.NameOf(i.LogName, i.Source, i.EventId, i.EventKey), (int)i.Severity, i.ElevatesDayRisk,
            i.Count, i.KnownIssue, i.Suppressed)).ToList();
        Assert.Equal(expected, NoAiSummary.HeadlineFor(candidates));
    }

    [Fact]
    public void 同分且同名時依白話說明決勝_傳入順序不影響標題()
    {
        var a = Issue("app", 1, IssueSeverity.Medium, 2, known: "甲說明");
        var b = Issue("app", 1, IssueSeverity.Medium, 2, known: "乙說明");

        Assert.Equal(NoAiSummary.HeadlineFor(new[] { a, b }), NoAiSummary.HeadlineFor(new[] { b, a }));
    }

    // ── 判定依據：中風險指名那天看得到的中嚴重度問題 ──────────────

    private RecordDetailDto DetailWithMediumBasis(IssueExclusion exclusion, params LogIssueSignature[] issues)
    {
        var host = TestData.AddHost(_hosts, "HOST-M");
        _recordStore.Append(new DailyAnalysisRecord
        {
            HostId = host.HostId, Host = host.HostName, Date = Day, RiskLevel = RiskLevels.Medium,
            RiskBasis = "medium", Headline = "AI 標題", TopIssues = issues.ToList()
        });
        return _serviceWith(exclusion).GetDetail(host.HostId, Day);
    }

    [Fact]
    public void 判定依據medium_指名次數最多的中嚴重度問題_略過靜音與抑制()
    {
        var exclusion = IssueExclusion.From(new[]
        {
            new IssueProfile { SourceName = "muted", EventId = 1, Mutes = { new MuteInterval { From = Day, To = Day } } }
        }, DateTime.Today);

        var detail = DetailWithMediumBasis(exclusion,
            Issue("muted", 1, IssueSeverity.Medium, 90),
            Issue("suppressed", 2, IssueSeverity.Medium, 80, suppressed: true),
            Issue("low", 3, IssueSeverity.Low, 70),
            Issue("few", 4, IssueSeverity.Medium, 2),
            Issue("many", 5, IssueSeverity.Medium, 9));

        Assert.Equal("中嚴重度問題：many EventId 5", detail.RiskBasisText);
    }

    [Fact]
    public void 判定依據medium_沒有可指名的中嚴重度問題時不給依據()
    {
        var detail = DetailWithMediumBasis(IssueExclusion.None,
            Issue("low", 3, IssueSeverity.Low, 70),
            Issue("suppressed", 2, IssueSeverity.Medium, 80, suppressed: true));

        Assert.Null(detail.RiskBasisText);
    }

    [Fact]
    public void 判定依據medium_不露出被顯示設定隱藏的嚴重度()
    {
        _severity.VisibleSeverities = new HashSet<string> { "Critical", "High" };

        var detail = DetailWithMediumBasis(IssueExclusion.None, Issue("hidden", 5, IssueSeverity.Medium, 9));

        Assert.Null(detail.RiskBasisText);
    }

    // ── 寫入端：統計模式紀錄不再寫佔位字 ─────────────────────────

    [Fact]
    public async Task 統計模式紀錄寫入的標題是最重問題_摘要留空()
    {
        var history = new EfAnalysisRecordStore(_fixture.NewContext, "test");
        var service = new LogAnalysisService(new EventLogService(), new FakeAiService(), history, new FakeSuppressionStore());
        var events = Enumerable.Range(0, 20).Select(i => new EventLogEntryData
        {
            TimeGenerated = DateTime.Today.AddHours(-(i % 20)), EntryType = LogEntryType.Error,
            LogName = "System", Source = "disk", EventId = 153, Message = $"磁碟發生 I/O 錯誤 #{i}"
        }).ToList();

        var record = await service.AnalyzeDayStatisticalAsync(Day, events, useAi: false);

        Assert.False(record.AiAnalyzed);
        Assert.False(NoAiSummary.IsPlaceholder(record.Headline));
        Assert.StartsWith("disk EventId 153", record.Headline);
        Assert.Equal("", record.Summary);
    }

    // ── 守門：三種舊寫法在正式碼零命中（含反例，確認守門會抓到）──────────

    private static readonly string[] OldTexts =
    {
        "（無 AI " + "摘要）",
        "（統計模式紀錄，" + "未呼叫 AI 分析）",
        "統計模式紀錄，" + "未呼叫"
    };

    /// <summary>「只剩日期」：把日期與標題用樣板字串直接黏成一個字串（標題空白時就只剩日期）。</summary>
    private static readonly Regex DateOnlyPattern = new(@"\$\{[^}]*[dD]ate[^}]*\}　\$\{[^}]*[hH]eadline[^}]*\}", RegexOptions.Compiled);

    internal static List<string> Violations(string text, string name)
    {
        var found = new List<string>();
        foreach (var old in OldTexts)
            if (text.Contains(old, StringComparison.Ordinal)) found.Add($"{name} 含舊寫法：{old}");
        if (DateOnlyPattern.IsMatch(text)) found.Add($"{name} 把日期與標題直接黏成一個字串（標題空白時只剩日期）");
        return found;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        Assert.True(dir != null, "找不到 LogForesight.sln");
        return dir!.FullName;
    }

    private static IEnumerable<string> ProductionFiles(string root)
    {
        foreach (var project in new[] { "LogForesight.Core", "LogForesight.Web" })
        {
            var projectDir = Path.Combine(root, project);
            foreach (var file in Directory.EnumerateFiles(projectDir, "*.*", SearchOption.AllDirectories))
            {
                var ext = Path.GetExtension(file);
                if (ext is not (".cs" or ".js" or ".cshtml" or ".mjs")) continue;
                var relative = Path.GetRelativePath(projectDir, file);
                if (relative.StartsWith("bin" + Path.DirectorySeparatorChar) || relative.StartsWith("obj" + Path.DirectorySeparatorChar)) continue;
                if (relative.Contains("node_modules")) continue;
                yield return file;
            }
        }
    }

    [Fact]
    public void 三種舊寫法在正式碼零命中()
    {
        var violations = ProductionFiles(FindRepoRoot())
            .SelectMany(f => Violations(File.ReadAllText(f), Path.GetFileName(f)))
            .ToList();
        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    [Theory]
    [InlineData("text.textContent = record.headline || '" + "（無 AI " + "摘要）';")]
    [InlineData("record.Headline = \"" + "（統計模式紀錄，" + "未呼叫 AI 分析）\";")]
    [InlineData("render: h => latestStatusCell(h, `${h.latestDate}　${h.latestHeadline}`)")]
    public void 反例_守門會抓到舊寫法(string offending) =>
        Assert.NotEmpty(Violations(offending, "反例"));

    // ── SQL Server 翻譯：新增的批次查詢可翻成 SQL ─────────────────

    [Fact]
    public void 沒有摘要的問題子列查詢_SqlServer可翻譯為單一IN查詢()
    {
        var options = new DbContextOptionsBuilder<LfDbContext>()
            .UseSqlServer("Server=.;Database=LfTranslateOnly;Trusted_Connection=True;").Options;
        using var ctx = new LfDbContext(options);

        var sql = EfIssueAggregateQuery.NoSummaryIssueRows(ctx, new long[] { 1, 2, 3 }).ToQueryString();

        Assert.Contains("lf_top_issues", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("record_id", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Matches(@"(?is)\bIN\b|OPENJSON", sql);
    }
}
