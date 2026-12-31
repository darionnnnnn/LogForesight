using LogForesight.Core.Analysis;
using LogForesight.Core.Models;
using LogForesight.Core.Persistence.Sql;
using LogForesight.Web.Auth;
using LogForesight.Web.Models;
using LogForesight.Web.Models.Dto;
using LogForesight.Web.Repositories;
using LogForesight.Web.Services;
using LogForesight.Web.Services.Mail;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 儀表板彙總全面下推 SQL（SCALE-3000 S4）之後的行為契約。這一組存在的理由不是「數字算對」，
/// 而是**三件本來由 RecordRepository 保證、下推後要自己扛的事**：
///   1. 三層可見範圍（可見主機／日風險等級顯示範圍／可見嚴重度）不得被繞過；
///   2. 合併過的主機（墓碑列）的紀錄要折進存活主機，且同一頁的分項加總必須等於全站總數；
///   3. 儀表板與報表共用同一套聚合，兩頁的排行與待辦數字不可漂移。
/// 與 <see cref="ReportServiceTests"/> 同一套慣例：串接真正的 EF store 與聚合查詢，不用替身。
/// </summary>
public class DashboardServiceTests : IDisposable
{
    private readonly EfSqliteFixture _fixture = new();
    private readonly EfAnalysisRecordStore _recordStore;
    private readonly FakeHostStore _hosts = new();
    private readonly FakeHostGroupStore _hostGroups = new();
    private readonly FakeUserStore _users = new();
    private readonly EfRecordHandlingStore _handlingStore;
    private readonly EfIssueHandlingStore _issueHandlingStore;
    private readonly FakeIssueCaseStore _caseStore = new();
    private readonly FakeSystemSettingsStore _settingsStore = new();
    private readonly FakeSystemSettingsService _severityVisibility = new();
    private readonly DashboardService _service;
    private readonly ReportService _reports;

    /// <summary>儀表板的期間終點錨在昨天（分析只產到昨天），測試資料一律以它為基準往前排</summary>
    private static readonly DateTime Anchor = DateTime.Today.AddDays(-1);

    public DashboardServiceTests()
    {
        _recordStore = new EfAnalysisRecordStore(_fixture.NewContext, "test");
        _handlingStore = new EfRecordHandlingStore(_fixture.NewContext, new EfJsonLogStore(_fixture.NewContext, "handling"));
        _issueHandlingStore = new EfIssueHandlingStore(_fixture.NewContext);
        (_service, _reports) = BuildServices(new AlwaysVisibleService(_hosts));
    }

    /// <summary>以指定的可見範圍組裝儀表板與報表服務（其餘串接同一組 store 與聚合查詢）</summary>
    private (DashboardService Dashboard, ReportService Reports) BuildServices(IVisibilityService visibility)
    {
        var repository = new RecordRepository(_recordStore, _hosts, visibility, _severityVisibility);

        var progress = new HandlingProgressCalculator(_issueHandlingStore, _handlingStore, _caseStore, _settingsStore, new FixedIssueExclusionSource(IssueExclusion.None));
        var aggregates = new EfIssueAggregateQuery(_fixture.NewContext, _hosts);
        var handling = new HandlingHistoryQueryService(
            _handlingStore, _issueHandlingStore, _caseStore, _hosts, _users, visibility, _settingsStore, repository, progress, new DayTodoCalculator(_handlingStore, _issueHandlingStore, _hosts, _settingsStore, _recordStore, aggregates, new FixedIssueExclusionSource(IssueExclusion.None)),
            new UserDisplayNameService(_settingsStore), new FixedIssueExclusionSource(IssueExclusion.None));
        var statusResolver = new OccurrenceStatusResolver(_hosts, _issueHandlingStore, _caseStore, _settingsStore);
        var issueRanking = new IssueRankingBuilder(aggregates, _hosts, new FixedIssueExclusionSource(IssueExclusion.None),
            new IssueHandlingRollupQuery(aggregates, statusResolver));
        var audit = new AuditLogStore(new EfJsonLogStore(_fixture.NewContext, "audit"));
        var currentUser = FakeCurrentUser.WithCapabilities();
        var permStore = new PermissionChangeStore(_fixture.NewContext);
        var permissionChanges = new PermissionChangeService(permStore, _hosts, visibility, currentUser, new RecordingAuditService(), _users, new NullReportReader(), new FakeSystemSettingsStore());
        var issueTodo = new IssueTodoQuery(aggregates, statusResolver, new FixedIssueExclusionSource(IssueExclusion.None));

        var dashboard = new DashboardService(
            visibility, audit, currentUser, handling, permissionChanges,
            _hostGroups, issueRanking, _settingsStore, aggregates, issueTodo, _severityVisibility, new SummaryCache(new DataVersionStamp()),
            new EfPrtgStore(_fixture.NewContext), new FixedIssueExclusionSource(IssueExclusion.None),
            PendingCountsTestFactory.FromGaps((_, _, _) => new GapsDto(), new SummaryCache(new DataVersionStamp()), visibility, new FixedIssueExclusionSource(IssueExclusion.None)));
        // 兩頁一致的對照組：報表走同一組 store 與聚合
        var reports = new ReportService(repository, _hosts, visibility, handling, issueRanking, _settingsStore, aggregates, _severityVisibility, new SummaryCache(new DataVersionStamp()), new FixedIssueExclusionSource(IssueExclusion.None), new LogForesight.Core.Persistence.Sql.SqlPerformanceMonitor());
        return (dashboard, reports);
    }

    public void Dispose() => _fixture.Dispose();

    private WebHost AddHost(string name, long groupId, bool active = true)
    {
        var host = TestData.AddHost(_hosts, name);
        host.GroupIds = new List<long> { groupId };
        host.Active = active;
        return host;
    }

    private void AddRecord(WebHost host, int daysAgo, string risk, bool dataIncomplete = false, bool? securityLogAvailable = null) =>
        _recordStore.Append(new DailyAnalysisRecord
        {
            HostId = host.HostId, Host = host.HostName, Date = Anchor.AddDays(-daysAgo), RiskLevel = risk,
            DataIncomplete = dataIncomplete, SecurityLogAvailable = securityLogAvailable
        });

    /// <summary>
    /// 一台被合併進 surviving 的墓碑主機：仍留在清單裡（Active=false、MergedInto 指向存活主機），
    /// 它的舊識別下有紀錄——這正是「群組加總與全站總數矛盾」的成因，每支合併相關的測試都要有它。
    /// </summary>
    private WebHost AddTombstone(string name, WebHost mergedInto)
    {
        var tomb = TestData.AddHost(_hosts, name);
        tomb.Active = false;
        tomb.MergedInto = mergedInto.HostId;
        tomb.GroupIds = new List<long>(mergedInto.GroupIds);
        return tomb;
    }

    /// <summary>
    /// 受限可見範圍（兩台主機各有高風險紀錄、只授權其中一台）：KPI、排行與群組風險（儀表板）、KPI、趨勢與排行（報表）只算授權那台。用 <see cref="HostScopedVisibility"/>（連 <c>GetVisibleHosts()</c> 都只回授權的主機；既有的 <c>ScopedVisibility</c> 這個清單回空）
    /// 而不是 <see cref="AlwaysVisibleService"/>——後者對誰都回全部主機，這類測試用它永遠看不到洩漏。另一台主機的紀錄刻意比授權那台多，
    /// 漏套範圍時數字會明顯偏大。
    /// </summary>
    [Fact]
    public void GetSummary_受限可見範圍_KPI排行趨勢只算授權的主機()
    {
        _hostGroups.Upsert(new HostGroup { GroupId = 1, GroupName = "G1", Active = true });
        var allowed = AddHost("ALLOWED", 1);
        var hidden = AddHost("HIDDEN", 1);
        AddRecord(allowed, 0, RiskLevels.High);
        AddRecord(allowed, 1, RiskLevels.High);
        AddRecord(hidden, 0, RiskLevels.High);
        AddRecord(hidden, 1, RiskLevels.High);
        AddRecord(hidden, 2, RiskLevels.High);

        var (dashboard, reports) = BuildServices(new HostScopedVisibility(_hosts, allowed.HostId));

        // 對照組：不限範圍時兩台都算（證明資料與判準比得到東西）
        Assert.Equal(5, _service.GetSummary(7).HighRiskDays);

        var summary = dashboard.GetSummary(7);
        Assert.Equal(2, summary.HighRiskDays);
        Assert.Equal("ALLOWED", Assert.Single(summary.HostRanking).HostName);
        Assert.Equal(2, Assert.Single(summary.GroupRisk).HighRiskDays);

        var report = reports.GetSummary(Anchor.AddDays(-6), Anchor);
        Assert.Equal(2, report.Kpi.HighRiskDays);
        Assert.Equal(1, report.Kpi.AffectedHosts);
        Assert.Equal("ALLOWED", Assert.Single(report.HostRanking).HostName);
        Assert.Equal(2, report.Trend.Sum(t => t.HighRisk));
    }

    [Fact]
    public void GetSummary_GroupRiskDays加總正確()
    {
        _hostGroups.Upsert(new HostGroup { GroupId = 1, GroupName = "G1", Active = true });
        var h1 = AddHost("H1", 1);
        var h2 = AddHost("H2", 1);
        AddRecord(h1, 0, RiskLevels.High);
        AddRecord(h1, 1, RiskLevels.High);
        AddRecord(h2, 0, RiskLevels.High);
        AddRecord(h2, 1, RiskLevels.High);

        var summary = _service.GetSummary(7);

        var group = Assert.Single(summary.GroupRisk);
        Assert.Equal("G1", group.GroupName);
        Assert.Equal(2, group.HostCount);
        Assert.Equal(4, group.HighRiskDays);
    }

    /// <summary>
    /// B5 回歸：同一頁的「各群組高風險日加總」必須等於「全站高風險日」。改版前群組風險用
    /// 紀錄上的主機名稱建索引，墓碑列的紀錄對不上存活主機名稱，加總會比全站少——
    /// 兩個數字在同一頁上互相矛盾。全站數字刻意由另一支查詢（KPI 聚合）取得，
    /// 這條測試因此是在比對兩支不同查詢對同一份資料的答案。
    /// </summary>
    [Fact]
    public void GetSummary_含合併主機時_群組高風險日加總等於全站總數()
    {
        _hostGroups.Upsert(new HostGroup { GroupId = 1, GroupName = "G1", Active = true });
        _hostGroups.Upsert(new HostGroup { GroupId = 2, GroupName = "G2", Active = true });
        var a = AddHost("A", 1);
        var b = AddHost("B", 2);
        var oldA = AddTombstone("A-OLD", a);

        AddRecord(a, 0, RiskLevels.High);
        AddRecord(oldA, 1, RiskLevels.High);   // 舊識別下的高風險日
        AddRecord(oldA, 2, RiskLevels.Medium);
        AddRecord(b, 0, RiskLevels.High);
        AddRecord(b, 1, RiskLevels.Low);

        var summary = _service.GetSummary(7);

        Assert.Equal(3, summary.HighRiskDays);
        Assert.Equal(1, summary.MediumRiskDays);
        Assert.Equal(summary.HighRiskDays, summary.GroupRisk.Sum(g => g.HighRiskDays));
        Assert.Equal(summary.MediumRiskDays, summary.GroupRisk.Sum(g => g.MediumRiskDays));
        Assert.Equal(2, summary.GroupRisk.Single(g => g.GroupName == "G1").HighRiskDays);   // A 本身 1 天＋舊識別 1 天
    }

    [Fact]
    public void GetSummary_合併主機的紀錄計入存活主機的排行()
    {
        _hostGroups.Upsert(new HostGroup { GroupId = 1, GroupName = "G1", Active = true });
        var a = AddHost("A", 1);
        var b = AddHost("B", 1);
        var oldA = AddTombstone("A-OLD", a);
        AddRecord(oldA, 0, RiskLevels.High);
        AddRecord(oldA, 1, RiskLevels.High);
        AddRecord(b, 0, RiskLevels.High);

        var summary = _service.GetSummary(7);

        var top = summary.HostRanking[0];
        Assert.Equal("A", top.HostName);          // 顯示成存活主機，不是 A-OLD
        Assert.Equal(2, top.HighRiskDays);
        Assert.DoesNotContain(summary.HostRanking, h => h.HostName == "A-OLD");
    }

    /// <summary>
    /// 兩頁一致：儀表板與報表的主機排行走同一支聚合與同一套排序（RecordStatsBuilder），
    /// 同一份資料、同一窗口，順序與數字必須相同——這是專案的既有不變式，下推 SQL 不得破壞它。
    /// </summary>
    [Fact]
    public void GetSummary_主機排行與報表同窗口一致()
    {
        _hostGroups.Upsert(new HostGroup { GroupId = 1, GroupName = "G1", Active = true });
        var a = AddHost("A", 1);
        var b = AddHost("B", 1);
        var c = AddHost("C", 1);
        AddRecord(a, 0, RiskLevels.High); AddRecord(a, 1, RiskLevels.High);
        AddRecord(b, 0, RiskLevels.High); AddRecord(b, 1, RiskLevels.Medium);
        AddRecord(c, 0, RiskLevels.Medium);

        var dash = _service.GetSummary(7).HostRanking;
        var report = _reports.GetSummary(Anchor.AddDays(-6), Anchor).HostRanking;

        Assert.Equal(report.Count, dash.Count);
        for (var i = 0; i < report.Count; i++)
        {
            Assert.Equal(report[i].HostName, dash[i].HostName);
            Assert.Equal(report[i].HighRiskDays, dash[i].HighRiskDays);
            Assert.Equal(report[i].MediumRiskDays, dash[i].MediumRiskDays);
        }
    }

    /// <summary>
    /// 第二層可見範圍：日風險等級顯示範圍只勾「高」時，中風險日不得計入任何數字，
    /// 只有中風險日的主機不得出現在排行。這一層原本由 RecordRepository 套用，
    /// 直接下 SQL 之後要自己傳進去——漏傳的症狀是設定失效而不是報錯。
    /// </summary>
    [Fact]
    public void GetSummary_日風險等級只顯示高時_中風險日不計入且不進排行()
    {
        _hostGroups.Upsert(new HostGroup { GroupId = 1, GroupName = "G1", Active = true });
        var a = AddHost("A", 1);
        var b = AddHost("B", 1);
        AddRecord(a, 0, RiskLevels.High);
        AddRecord(a, 1, RiskLevels.Medium);
        AddRecord(b, 0, RiskLevels.Medium);
        _severityVisibility.VisibleDayRiskLevels = new HashSet<string> { RiskLevels.High };

        var summary = _service.GetSummary(7);

        Assert.Equal(1, summary.HighRiskDays);
        Assert.Equal(0, summary.MediumRiskDays);
        var only = Assert.Single(summary.HostRanking);
        Assert.Equal("A", only.HostName);
        Assert.Equal(0, only.MediumRiskDays);
        Assert.Equal(0, summary.GroupRisk.Single().MediumRiskDays);
        Assert.Equal(1, summary.Todo.TotalCount);
        Assert.Equal(1, summary.Todo.OpenCount);
    }

    /// <summary>可見範圍交集為空時整頁歸零，而不是（因為空集合被當「不限制」）變成全部可見。</summary>
    [Fact]
    public void GetSummary_日風險等級全部隱藏時_數字全為零()
    {
        _hostGroups.Upsert(new HostGroup { GroupId = 1, GroupName = "G1", Active = true });
        var a = AddHost("A", 1);
        AddRecord(a, 0, RiskLevels.High);
        _severityVisibility.VisibleDayRiskLevels = new HashSet<string>();

        var summary = _service.GetSummary(7);

        Assert.Equal(0, summary.HighRiskDays);
        Assert.Empty(summary.HostRanking);
        Assert.Equal(0, summary.Todo.TotalCount);
    }

    [Fact]
    public void GetSummary_待辦四計數與報表同窗口一致且含TotalCount()
    {
        _hostGroups.Upsert(new HostGroup { GroupId = 1, GroupName = "G1", Active = true });
        var a = AddHost("A", 1);
        var b = AddHost("B", 1);
        var oldA = AddTombstone("A-OLD", a);
        AddRecord(a, 0, RiskLevels.High);
        AddRecord(oldA, 1, RiskLevels.High);      // 墓碑的待辦也要算
        AddRecord(b, 0, RiskLevels.Medium);
        AddRecord(b, 1, RiskLevels.Low);          // 低風險不進母體
        _handlingStore.Save(new RecordHandling
        {
            HostName = b.HostName, Date = Anchor, Status = HandlingStatuses.InProgress, UpdatedAt = DateTime.Now
        });

        var dash = _service.GetSummary(7).Todo;
        var report = _reports.GetSummary(Anchor.AddDays(-6), Anchor).Handling;

        Assert.Equal(3, dash.TotalCount);                    // 高 2（含墓碑）＋中 1
        Assert.Equal(report.TotalCount, dash.TotalCount);
        Assert.Equal(report.OpenCount, dash.OpenCount);
        Assert.Equal(report.InProgressCount, dash.InProgressCount);
        Assert.Equal(report.ResolvedCount, dash.ResolvedCount);
        Assert.Equal(1, dash.InProgressCount);
    }

    [Fact]
    public void GetSummary_涵蓋缺口日數_兩種觸發方式各計一次()
    {
        _hostGroups.Upsert(new HostGroup { GroupId = 1, GroupName = "G1", Active = true });
        var a = AddHost("A", 1);
        AddRecord(a, 0, RiskLevels.Low, dataIncomplete: true);
        AddRecord(a, 1, RiskLevels.Low, securityLogAvailable: false);
        AddRecord(a, 2, RiskLevels.Low, securityLogAvailable: true);   // 有安全記錄、資料完整：不算缺口
        AddRecord(a, 3, RiskLevels.Low);                                // 未知（null）：不算缺口

        Assert.Equal(2, _service.GetSummary(7).CoverageGapDays);
    }

    [Fact]
    public void GetSummary_SiteHidden隱藏嚴重度時_風險類型卡主機數與依問題視角去重主機數相等()
    {
        _hostGroups.Upsert(new HostGroup { GroupId = 1, GroupName = "G1", Active = true });
        var a = AddHost("HOST-A", 1);
        var b = AddHost("HOST-B", 1);
        var c = AddHost("HOST-C", 1);

        var highIssue = new LogIssueSignature
        {
            LogName = "Security", Source = "Auth", EventId = 4625,
            EntryType = LogForesight.Core.Models.LogEntryType.Error,
            Category = IssueCategory.Security, Severity = IssueSeverity.High
        };
        var lowIssue = new LogIssueSignature
        {
            LogName = "Security", Source = "Audit", EventId = 4624,
            EntryType = LogForesight.Core.Models.LogEntryType.Information,
            Category = IssueCategory.Security, Severity = IssueSeverity.Low
        };

        _recordStore.Append(new DailyAnalysisRecord { HostId = a.HostId, Host = a.HostName, Date = Anchor, RiskLevel = RiskLevels.High, TopIssues = new() { highIssue } });
        _recordStore.Append(new DailyAnalysisRecord { HostId = b.HostId, Host = b.HostName, Date = Anchor, RiskLevel = RiskLevels.High, TopIssues = new() { highIssue } });
        _recordStore.Append(new DailyAnalysisRecord { HostId = c.HostId, Host = c.HostName, Date = Anchor, RiskLevel = RiskLevels.Low, TopIssues = new() { lowIssue } });

        // SiteHidden 模式：隱藏 Low，只顯示 High
        _severityVisibility.VisibleSeverities = new HashSet<string> { "High" };

        var summary = _service.GetSummary(7);
        var secCard = Assert.Single(summary.Categories, cat => cat.Category == "Security");

        var visibility = new AlwaysVisibleService(_hosts);
        var repository = new RecordRepository(_recordStore, _hosts, visibility, _severityVisibility);
        var aggregates = new EfIssueAggregateQuery(_fixture.NewContext, _hosts);
        var statusResolver = new OccurrenceStatusResolver(_hosts, _issueHandlingStore, _caseStore, _settingsStore);
        var listService = new RecordListQueryService(
            repository, _hosts, _users, _handlingStore, _issueHandlingStore, _caseStore, _settingsStore,
            _severityVisibility, visibility, aggregates, statusResolver, new UserDisplayNameService(_settingsStore),
            new NextUnhandledSequenceCache(new DataVersionStamp()), new FixedIssueExclusionSource(IssueExclusion.None));

        var issueResult = listService.SearchByIssue(new RecordSearchRequest
        {
            From = Anchor.AddDays(-6),
            To = Anchor,
            Categories = new() { "Security" }
        });

        // 驗證：風險類型卡主機數（2 台：A、B）與依問題視角去重主機數相等
        Assert.Equal(2, secCard.AffectedHosts);
        Assert.Equal(secCard.AffectedHosts, issueResult.DistinctHostCount);
    }

    [Fact]
    public void 未處理問題KPI與依問題視角下鑽筆數一致_站台隱藏嚴重度()
    {
        _hostGroups.Upsert(new HostGroup { GroupId = 1, GroupName = "G1", Active = true });
        var a = AddHost("HOST-A", 1);
        var b = AddHost("HOST-B", 1);

        var highIssue = new LogIssueSignature
        {
            LogName = "Security", Source = "Auth", EventId = 4625,
            EntryType = LogForesight.Core.Models.LogEntryType.Error,
            Category = IssueCategory.Security, Severity = IssueSeverity.High
        };
        var lowIssue = new LogIssueSignature
        {
            LogName = "Security", Source = "Audit", EventId = 4624,
            EntryType = LogForesight.Core.Models.LogEntryType.Information,
            Category = IssueCategory.Security, Severity = IssueSeverity.Low
        };

        _recordStore.Append(new DailyAnalysisRecord { HostId = a.HostId, Host = a.HostName, Date = Anchor, RiskLevel = RiskLevels.High, TopIssues = new() { highIssue } });
        _recordStore.Append(new DailyAnalysisRecord { HostId = b.HostId, Host = b.HostName, Date = Anchor, RiskLevel = RiskLevels.High, TopIssues = new() { lowIssue } });

        _settingsStore.Update(s => s.UnhandledSeverities = new() { "High", "Medium", "Low" });

        // SiteHidden 模式：隱藏 Low，只顯示 High
        _severityVisibility.VisibleSeverities = new HashSet<string> { "High" };

        var summary = _service.GetSummary(7);

        var visibility = new AlwaysVisibleService(_hosts);
        var repository = new RecordRepository(_recordStore, _hosts, visibility, _severityVisibility);
        var aggregates = new EfIssueAggregateQuery(_fixture.NewContext, _hosts);
        var statusResolver = new OccurrenceStatusResolver(_hosts, _issueHandlingStore, _caseStore, _settingsStore);
        var listService = new RecordListQueryService(
            repository, _hosts, _users, _handlingStore, _issueHandlingStore, _caseStore, _settingsStore,
            _severityVisibility, visibility, aggregates, statusResolver, new UserDisplayNameService(_settingsStore),
            new NextUnhandledSequenceCache(new DataVersionStamp()), new FixedIssueExclusionSource(IssueExclusion.None));

        var issueResult = listService.SearchByIssue(new RecordSearchRequest
        {
            From = DateTime.Parse(summary.From),
            To = DateTime.Parse(summary.To),
            Statuses = new() { "open" }
        });

        // 驗證：隱藏 Low 後，KPI 與依問題視角下鑽都只剩 High 那個未處理問題（1 個）
        Assert.Equal(1, summary.IssueTodo.OpenIssueCount);
        Assert.Equal(summary.IssueTodo.OpenIssueCount, issueResult.Total);
    }

    /// <summary>
    /// K1：卡片「影響 N 台」＝下鑽（問題查詢 distinctHostCount）。同一個未處理問題上，一台未處理、一台已標處理，
    /// 兩台都算（下鑽列出的就是這兩台）；問題沒有任何未處理時兩邊都是 0。
    /// </summary>
    [Fact]
    public void 未處理問題卡影響台數與依問題視角下鑽的去重主機數一致()
    {
        _hostGroups.Upsert(new HostGroup { GroupId = 1, GroupName = "G1", Active = true });
        var a = AddHost("HOST-A", 1);
        var b = AddHost("HOST-B", 1);
        var c = AddHost("HOST-C", 1);
        var open = new LogIssueSignature
        {
            LogName = "System", Source = "disk", EventId = 7, EntryType = LogForesight.Core.Models.LogEntryType.Error,
            Category = IssueCategory.Storage, Severity = IssueSeverity.High
        };
        var allDone = new LogIssueSignature
        {
            LogName = "System", Source = "ntfs", EventId = 55, EntryType = LogForesight.Core.Models.LogEntryType.Error,
            Category = IssueCategory.Storage, Severity = IssueSeverity.High
        };
        _recordStore.Append(new DailyAnalysisRecord { HostId = a.HostId, Host = a.HostName, Date = Anchor, RiskLevel = RiskLevels.High, TopIssues = new() { open } });
        _recordStore.Append(new DailyAnalysisRecord { HostId = b.HostId, Host = b.HostName, Date = Anchor, RiskLevel = RiskLevels.High, TopIssues = new() { open } });
        _recordStore.Append(new DailyAnalysisRecord { HostId = c.HostId, Host = c.HostName, Date = Anchor, RiskLevel = RiskLevels.High, TopIssues = new() { allDone } });
        _issueHandlingStore.Save(new IssueHandling
        {
            HostName = b.HostName, Date = Anchor, IssueKey = IssueSignatureKey.For(open),
            Status = IssueHandlingStatuses.Resolved, UpdatedAt = DateTime.Now
        });
        _issueHandlingStore.Save(new IssueHandling
        {
            HostName = c.HostName, Date = Anchor, IssueKey = IssueSignatureKey.For(allDone),
            Status = IssueHandlingStatuses.Resolved, UpdatedAt = DateTime.Now
        });

        var summary = _service.GetSummary(7);

        var visibility = new AlwaysVisibleService(_hosts);
        var repository = new RecordRepository(_recordStore, _hosts, visibility, _severityVisibility);
        var aggregates = new EfIssueAggregateQuery(_fixture.NewContext, _hosts);
        var statusResolver = new OccurrenceStatusResolver(_hosts, _issueHandlingStore, _caseStore, _settingsStore);
        var listService = new RecordListQueryService(
            repository, _hosts, _users, _handlingStore, _issueHandlingStore, _caseStore, _settingsStore,
            _severityVisibility, visibility, aggregates, statusResolver, new UserDisplayNameService(_settingsStore),
            new NextUnhandledSequenceCache(new DataVersionStamp()), new FixedIssueExclusionSource(IssueExclusion.None));
        var drill = listService.SearchByIssue(new RecordSearchRequest
        {
            From = DateTime.Parse(summary.From), To = DateTime.Parse(summary.To), Statuses = new() { "open" }
        });

        Assert.Equal(1, summary.IssueTodo.OpenIssueCount);
        Assert.Equal(2, summary.IssueTodo.AffectedHostCount);   // HOST-A（未處理）＋HOST-B（已處理）；ntfs 的 HOST-C 不算
        Assert.Equal(drill.DistinctHostCount, summary.IssueTodo.AffectedHostCount);
    }

    /// <summary>Linux 與 PRTG 的處理狀態鍵帶 EventKey 第五段，儀表板重點問題與問題查詢要給出同一個未處理主機數</summary>
    [Theory]
    [InlineData("syslog", "sshd", "rule-open", "rule-done")]
    [InlineData("PRTG", "PRTG:disk_free_trend", "prtg:disk_free_trend:1", "prtg:disk_free_trend:2")]
    public void 重點問題未處理主機數與問題查詢一致_全部結案的離開清單(string logName, string source, string openKey, string doneKey)
    {
        _hostGroups.Upsert(new HostGroup { GroupId = 1, GroupName = "G1", Active = true });
        LogIssueSignature Signature(int eventId, string eventKey) => new()
        {
            LogName = logName, Source = source, EventId = eventId, EntryType = LogForesight.Core.Models.LogEntryType.Warning,
            Category = IssueCategory.Storage, Severity = IssueSeverity.High, EventKey = eventKey
        };
        var open = Signature(0, openKey);
        var done = Signature(1, doneKey);   // 另一個問題（EventId 不同），全部主機都結案
        foreach (var name in new[] { "HOST-A", "HOST-B", "HOST-C" })
        {
            var host = AddHost(name, 1);
            _recordStore.Append(new DailyAnalysisRecord
            {
                HostId = host.HostId, Host = name, Date = Anchor, RiskLevel = RiskLevels.High, TopIssues = new() { open, done }
            });
            _issueHandlingStore.Save(new IssueHandling
            {
                HostName = name, Date = Anchor, IssueKey = IssueSignatureKey.For(done),
                Status = IssueHandlingStatuses.Resolved, UpdatedAt = DateTime.Now
            });
        }

        var summary = _service.GetSummary(7);

        var visibility = new AlwaysVisibleService(_hosts);
        var repository = new RecordRepository(_recordStore, _hosts, visibility, _severityVisibility);
        var aggregates = new EfIssueAggregateQuery(_fixture.NewContext, _hosts);
        var listService = new RecordListQueryService(
            repository, _hosts, _users, _handlingStore, _issueHandlingStore, _caseStore, _settingsStore,
            _severityVisibility, visibility, aggregates,
            new OccurrenceStatusResolver(_hosts, _issueHandlingStore, _caseStore, _settingsStore),
            new UserDisplayNameService(_settingsStore),
            new NextUnhandledSequenceCache(new DataVersionStamp()), new FixedIssueExclusionSource(IssueExclusion.None));
        var listed = listService.SearchByIssue(new RecordSearchRequest
        {
            From = DateTime.Parse(summary.From), To = DateTime.Parse(summary.To)
        }).Items.Single(i => i.EventId == 0);

        var top = Assert.Single(summary.TopIssues);
        Assert.Equal(0, top.EventId);
        Assert.Equal(3, top.OpenHostCount);
        Assert.Equal(listed.UnhandledCount, top.OpenHostCount);
        Assert.Equal(1, summary.ConcludedTopIssueCount);
    }

    [Fact]
    public void 未處理問題KPI與依問題視角下鑽筆數一致_來源名稱大小寫不同視為同一問題()
    {
        _hostGroups.Upsert(new HostGroup { GroupId = 1, GroupName = "G1", Active = true });
        var a = AddHost("HOST-A", 1);
        var b = AddHost("HOST-B", 1);

        var issue1 = new LogIssueSignature
        {
            LogName = "System", Source = "Disk", EventId = 7,
            EntryType = LogForesight.Core.Models.LogEntryType.Error,
            Category = IssueCategory.Storage, Severity = IssueSeverity.High
        };
        var issue2 = new LogIssueSignature
        {
            LogName = "System", Source = "disk", EventId = 7,
            EntryType = LogForesight.Core.Models.LogEntryType.Error,
            Category = IssueCategory.Storage, Severity = IssueSeverity.High
        };

        _recordStore.Append(new DailyAnalysisRecord { HostId = a.HostId, Host = a.HostName, Date = Anchor, RiskLevel = RiskLevels.High, TopIssues = new() { issue1 } });
        _recordStore.Append(new DailyAnalysisRecord { HostId = b.HostId, Host = b.HostName, Date = Anchor, RiskLevel = RiskLevels.High, TopIssues = new() { issue2 } });

        var summary = _service.GetSummary(7);

        var visibility = new AlwaysVisibleService(_hosts);
        var repository = new RecordRepository(_recordStore, _hosts, visibility, _severityVisibility);
        var aggregates = new EfIssueAggregateQuery(_fixture.NewContext, _hosts);
        var statusResolver = new OccurrenceStatusResolver(_hosts, _issueHandlingStore, _caseStore, _settingsStore);
        var listService = new RecordListQueryService(
            repository, _hosts, _users, _handlingStore, _issueHandlingStore, _caseStore, _settingsStore,
            _severityVisibility, visibility, aggregates, statusResolver, new UserDisplayNameService(_settingsStore),
            new NextUnhandledSequenceCache(new DataVersionStamp()), new FixedIssueExclusionSource(IssueExclusion.None));

        var issueResult = listService.SearchByIssue(new RecordSearchRequest
        {
            From = DateTime.Parse(summary.From),
            To = DateTime.Parse(summary.To),
            Statuses = new() { "open" }
        });

        // 驗證：Source 大小寫不同但 EventId 相同時，KPI 與依問題視角下鑽皆視為同一個未處理問題（1 個）
        Assert.Equal(1, summary.IssueTodo.OpenIssueCount);
        Assert.Equal(summary.IssueTodo.OpenIssueCount, issueResult.Total);
    }

    /// <summary>
    /// 群組風險概況的 UnhandledCount 與全站 KPI 卡「未處理問題」同口徑：只計未處理（Open），
    /// 不含「處理中」（InProgress）的問題。
    /// </summary>
    [Fact]
    public void GetSummary_群組風險概況的未處理數只計未處理問題()
    {
        _hostGroups.Upsert(new HostGroup { GroupId = 1, GroupName = "G1", Active = true });
        var host = AddHost("HOST-A", 1);

        var openIssue = new LogIssueSignature
        {
            LogName = "System", Source = "Disk", EventId = 7,
            EntryType = LogForesight.Core.Models.LogEntryType.Error,
            Category = IssueCategory.Storage, Severity = IssueSeverity.High
        };
        var inProgressIssue = new LogIssueSignature
        {
            LogName = "System", Source = "DCOM", EventId = 10016,
            EntryType = LogForesight.Core.Models.LogEntryType.Warning,
            Category = IssueCategory.Service, Severity = IssueSeverity.High
        };

        _recordStore.Append(new DailyAnalysisRecord
        {
            HostId = host.HostId, Host = host.HostName, Date = Anchor, RiskLevel = RiskLevels.High,
            TopIssues = new() { openIssue, inProgressIssue }
        });

        _issueHandlingStore.Save(new IssueHandling
        {
            HostName = host.HostName,
            Date = Anchor,
            IssueKey = IssueSignatureKey.For(inProgressIssue),
            Status = IssueHandlingStatuses.InProgress,
            DueDate = Anchor.AddDays(7)
        });

        var summary = _service.GetSummary(7);

        var group = Assert.Single(summary.GroupRisk);
        Assert.Equal(1, group.UnhandledCount);
        Assert.Equal(summary.IssueTodo.OpenIssueCount, group.UnhandledCount);
    }

    [Fact]
    public void GetSummary_未回報主機中PRTG為down的台數()
    {
        HostAdminServiceTests.SeedSilentPrtgScenario(_hosts, new EfPrtgStore(_fixture.NewContext), DateTime.Now);
        _settingsStore.Update(s => s.PrtgEnabled = true);

        var summary = _service.GetSummary(7);

        Assert.Equal(1, summary.SilentHostsPrtgDownCount);
        // 三台最後回報在 5 天前、一台 1 小時前：未回報判定收斂成一份後計數不變
        Assert.Equal(3, summary.SilentHostsCount);
    }

    [Fact]
    public void GetSummary_PRTG未啟用_down台數為0()
    {
        HostAdminServiceTests.SeedSilentPrtgScenario(_hosts, new EfPrtgStore(_fixture.NewContext), DateTime.Now);
        _settingsStore.Update(s => s.PrtgEnabled = false);

        var summary = _service.GetSummary(7);

        Assert.Equal(0, summary.SilentHostsPrtgDownCount);
        Assert.Equal(3, summary.SilentHostsCount);
    }

    private WebHost AddSilentHost(string name) =>
        _hosts.Upsert(new WebHost { HostName = name, Active = true, CreatedAt = DateTime.Now.AddDays(-30), LastReportAt = DateTime.Now.AddDays(-5) });

    [Fact]
    public void GetSummary_未回報主機名只含可見範圍且依名稱排序()
    {
        var mine2 = AddSilentHost("B-MINE");
        var mine1 = AddSilentHost("A-MINE");
        AddSilentHost("Z-OTHER-DEPT");   // 不在授權範圍：名稱不得出現
        _hosts.Upsert(new WebHost { HostName = "OK-HOST", Active = true, CreatedAt = DateTime.Now.AddDays(-30), LastReportAt = DateTime.Now.AddHours(-1) });

        var (dashboard, _) = BuildServices(new HostScopedVisibility(_hosts, mine1.HostId, mine2.HostId));
        var summary = dashboard.GetSummary(7);

        Assert.Equal(2, summary.SilentHostsCount);
        Assert.Equal(new[] { "A-MINE", "B-MINE" }, summary.SilentHostNames);
        Assert.DoesNotContain("Z-OTHER-DEPT", summary.SilentHostNames);
    }

    [Fact]
    public void GetSummary_已併入卻仍啟用的主機_不算未回報()
    {
        var keep = AddSilentHost("KEEP");
        var merged = AddSilentHost("MERGED");
        merged.MergedInto = keep.HostId;
        _hosts.Upsert(merged);

        var summary = _service.GetSummary(7);

        Assert.Equal(1, summary.SilentHostsCount);
        Assert.Equal(new[] { "KEEP" }, summary.SilentHostNames);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(3, 3)]
    [InlineData(5, 5)]
    [InlineData(6, 5)]
    [InlineData(7, 5)]
    public void GetSummary_未回報主機名單最多五台_計數仍是全部(int silentCount, int expectedNames)
    {
        for (var i = 0; i < silentCount; i++) AddSilentHost($"SILENT-{i:00}");

        var summary = _service.GetSummary(7);

        Assert.Equal(silentCount, summary.SilentHostsCount);
        Assert.Equal(expectedNames, summary.SilentHostNames.Count);
        if (silentCount > 0) Assert.Equal("SILENT-00", summary.SilentHostNames[0]);
    }

    // ── 「N 個靜音中的問題未列出」（批次 B-2b）──────────────────────────────

    /// <summary>以指定靜音排除條件組一套與建構子相同的服務（儀表板、報表、依問題視角）</summary>
    private (DashboardService Dashboard, ReportService Reports, RecordListQueryService List) ServicesWith(IssueExclusion exclusion)
    {
        var source = new FixedIssueExclusionSource(exclusion);
        var visibility = new AlwaysVisibleService(_hosts);
        var repository = new RecordRepository(_recordStore, _hosts, visibility, _severityVisibility);
        var progress = new HandlingProgressCalculator(_issueHandlingStore, _handlingStore, _caseStore, _settingsStore, source);
        var aggregates = new EfIssueAggregateQuery(_fixture.NewContext, _hosts);
        var handling = new HandlingHistoryQueryService(
            _handlingStore, _issueHandlingStore, _caseStore, _hosts, _users, visibility, _settingsStore, repository, progress, new DayTodoCalculator(_handlingStore, _issueHandlingStore, _hosts, _settingsStore, _recordStore, aggregates, new FixedIssueExclusionSource(IssueExclusion.None)),
            new UserDisplayNameService(_settingsStore), source);
        var issueRanking = new IssueRankingBuilder(aggregates, _hosts, source);
        var audit = new AuditLogStore(new EfJsonLogStore(_fixture.NewContext, "audit"));
        var currentUser = FakeCurrentUser.WithCapabilities();
        var permissionChanges = new PermissionChangeService(new PermissionChangeStore(_fixture.NewContext), _hosts, visibility, currentUser,
            new RecordingAuditService(), _users, new NullReportReader(), new FakeSystemSettingsStore());
        var statusResolver = new OccurrenceStatusResolver(_hosts, _issueHandlingStore, _caseStore, _settingsStore);
        var issueTodo = new IssueTodoQuery(aggregates, statusResolver, source);

        var dashboard = new DashboardService(
            visibility, audit, currentUser, handling, permissionChanges,
            _hostGroups, issueRanking, _settingsStore, aggregates, issueTodo, _severityVisibility, new SummaryCache(new DataVersionStamp()),
            new EfPrtgStore(_fixture.NewContext), source,
            PendingCountsTestFactory.FromGaps((_, _, _) => new GapsDto(), new SummaryCache(new DataVersionStamp()), visibility, source));
        var reports = new ReportService(repository, _hosts, visibility, handling, issueRanking, _settingsStore, aggregates,
            _severityVisibility, new SummaryCache(new DataVersionStamp()), source, new LogForesight.Core.Persistence.Sql.SqlPerformanceMonitor());
        var list = new RecordListQueryService(
            repository, _hosts, _users, _handlingStore, _issueHandlingStore, _caseStore, _settingsStore,
            _severityVisibility, visibility, aggregates, statusResolver, new UserDisplayNameService(_settingsStore),
            new NextUnhandledSequenceCache(new DataVersionStamp()), source);
        return (dashboard, reports, list);
    }

    /// <summary>一台主機、昨天一筆高風險紀錄：Auth/4625（未靜音）＋ Cron/7（目前靜音中，無已到期區間）</summary>
    private IssueExclusion SeedCurrentlyMutedOnly()
    {
        _hostGroups.Upsert(new HostGroup { GroupId = 1, GroupName = "G1", Active = true });
        var a = AddHost("HOST-A", 1);
        var b = AddHost("HOST-B", 1);
        LogIssueSignature Sig(string source, int eventId) => new()
        {
            LogName = "System", Source = source, EventId = eventId, EntryType = LogForesight.Core.Models.LogEntryType.Error,
            Category = IssueCategory.Service, Severity = IssueSeverity.High, Count = 2
        };
        _recordStore.Append(new DailyAnalysisRecord { HostId = a.HostId, Host = a.HostName, Date = Anchor, RiskLevel = RiskLevels.High, TopIssues = new() { Sig("Auth", 4625), Sig("Cron", 7) } });
        _recordStore.Append(new DailyAnalysisRecord { HostId = b.HostId, Host = b.HostName, Date = Anchor.AddDays(-1), RiskLevel = RiskLevels.High, TopIssues = new() { Sig("CRON", 7) } });

        return IssueExclusion.From(new[]
        {
            new IssueProfile { SourceName = "cron", EventId = 7, Mutes = { new MuteInterval { From = Anchor.AddDays(-3), To = DateTime.Today.AddDays(5) } } }
        }, DateTime.Today);
    }

    [Fact]
    public void 依問題視角_MutedIssueCount與列出筆數互補()
    {
        var exclusion = SeedCurrentlyMutedOnly();
        RecordSearchRequest Req() => new() { From = Anchor.AddDays(-6), To = Anchor };

        var none = ServicesWith(IssueExclusion.None).List.SearchByIssue(Req());
        var muted = ServicesWith(exclusion).List.SearchByIssue(Req());

        Assert.Equal(2, none.Total);
        Assert.Equal(0, none.MutedIssueCount);
        Assert.Equal(1, muted.MutedIssueCount);
        Assert.Equal(none.Total, muted.Total + muted.MutedIssueCount);
        Assert.DoesNotContain(muted.Items, i => i.EventId == 7);
    }

    [Fact]
    public void 儀表板_MutedIssueCount()
    {
        var exclusion = SeedCurrentlyMutedOnly();

        var muted = ServicesWith(exclusion).Dashboard.GetSummary(7);
        var none = ServicesWith(IssueExclusion.None).Dashboard.GetSummary(7);

        Assert.Equal(1, muted.MutedIssueCount);
        Assert.DoesNotContain(muted.TopIssues, i => i.EventId == 7);
        Assert.Equal(0, none.MutedIssueCount);
    }

    [Fact]
    public void 報表_MutedIssueCount()
    {
        var exclusion = SeedCurrentlyMutedOnly();

        var muted = ServicesWith(exclusion).Reports.GetSummary(Anchor.AddDays(-6), Anchor);
        var none = ServicesWith(IssueExclusion.None).Reports.GetSummary(Anchor.AddDays(-6), Anchor);
        // 期間外（只含昨天以前 10～20 天）沒有列：不算
        var outside = ServicesWith(exclusion).Reports.GetSummary(Anchor.AddDays(-20), Anchor.AddDays(-10));

        Assert.Equal(1, muted.MutedIssueCount);
        Assert.Equal(0, none.MutedIssueCount);
        Assert.Equal(0, outside.MutedIssueCount);
    }

    // ── 待派工問題卡（§9.1）──────────────────────────────────────────────────

    // ── 儀表板摘要分段耗時（第 82 輪 E0）────────────────────────────────────

    [Fact]
    public void 分段耗時_未命中計一次_命中快取不計_段落加總不超過整體_最大那次附實際主機數與天數()
    {
        _hostGroups.Upsert(new HostGroup { GroupId = 1, GroupName = "G1", Active = true });
        AddRecord(AddHost("T-A", 1), 0, RiskLevels.High);
        AddRecord(AddHost("T-B", 1), 0, RiskLevels.Medium);
        var timings = new DashboardBodyTimings();
        var cache = new SummaryCache(new DataVersionStamp());
        var service = ServiceFor(FakeCurrentUser.WithCapabilities(), cache, (_, _, _) => new GapsDto(), timings: timings);

        // 還沒有任何未命中：快照存在、次數 0、耗時欄是 null（不是 0 毫秒）
        var before = timings.Snapshot();
        Assert.Equal(0, before.Misses);
        Assert.Equal(DashboardBodyTimings.StageNames.Count, before.Stages.Count);
        Assert.All(before.Stages.Append(before.Overall), s => { Assert.Equal(0, s.Count); Assert.Null(s.AvgMs); Assert.Null(s.MaxMs); Assert.Null(s.LastMs); });

        service.GetSummary(7);
        var first = timings.Snapshot();
        Assert.Equal(1, first.Misses);
        Assert.Equal(1, first.Overall.Count);
        Assert.All(first.Stages, s => Assert.Equal(1, s.Count));

        // 立刻再開一次：命中快取，不進 BuildBody，各段與整體次數都不變
        service.GetSummary(7);
        var second = timings.Snapshot();
        Assert.Equal(1, second.Misses);
        Assert.Equal(1, second.Overall.Count);
        Assert.All(second.Stages, s => Assert.Equal(1, s.Count));

        // 各段耗時加總 <= 整體（段落是整體的子區間）
        Assert.True(second.Stages.Sum(s => s.LastMs!.Value) <= second.Overall.LastMs!.Value + 0.0001);

        // 最大那次附的是該次呼叫的實際可見主機數與天數
        Assert.Equal(2, second.Overall.MaxVisibleHosts);
        Assert.Equal(7, second.Overall.MaxDays);
    }

    [Fact]
    public void 分段耗時_沒有注入統計物件時摘要照常產出()
    {
        _hostGroups.Upsert(new HostGroup { GroupId = 1, GroupName = "G1", Active = true });
        AddRecord(AddHost("T-C", 1), 0, RiskLevels.High);
        var summary = ServiceFor(FakeCurrentUser.WithCapabilities(), new SummaryCache(new DataVersionStamp()), (_, _, _) => new GapsDto()).GetSummary(7);
        Assert.Equal(1, summary.HighRiskDays);
    }

    [Theory]
    [InlineData(true, false, 0, "AI 摘要：待補")]
    [InlineData(true, false, 2, "AI 摘要：待補（第 2 次格式異常）")]
    [InlineData(false, true, 3, "AI 摘要：已放棄（連續 3 次格式異常）")]
    [InlineData(false, true, 0, null)]
    public void 問這頁的主機列寫得出AI摘要待補或已放棄(bool pending, bool analyzed, int attempts, string? expected)
    {
        _hostGroups.Upsert(new HostGroup { GroupId = 1, GroupName = "G1", Active = true });
        var host = AddHost("SRV-AIQ", 1);
        _recordStore.Append(new DailyAnalysisRecord
        {
            HostId = host.HostId, Host = host.HostName, Date = Anchor, RiskLevel = RiskLevels.High, Headline = "磁碟錯誤偏多",
            AiPending = pending, AiAnalyzed = analyzed
        });
        using (var ctx = _fixture.NewContext())
            ctx.DailyRecords.ExecuteUpdate(s => s.SetProperty(r => r.AiDegradedAttempts, attempts));
        var user = FakeCurrentUser.WithCapabilities();
        var briefer = new DashboardQuestionBriefer(
            ServiceFor(user, new SummaryCache(new DataVersionStamp()), (_, _, _) => new GapsDto()), user, new FakeSystemSettingsService());

        var brief = briefer.BriefAsync(new AskAiRequest
        {
            Mode = AiQuestionModes.Page, Page = "dashboard", Query = "days=7",
            Messages = new List<ChatMessageDto> { new() { Role = "user", Content = "哪台要先看？" } }
        }, CancellationToken.None).GetAwaiter().GetResult();

        Assert.Contains("SRV-AIQ", brief.UserPrompt);
        if (expected == null) Assert.DoesNotContain("AI 摘要：", brief.UserPrompt);
        else Assert.Contains(expected, brief.UserPrompt);
    }

    /// <summary>以指定使用者與共用的快取組一個儀表板服務（其餘相依同建構子）；回報每次 gaps 呼叫的參數</summary>
    private DashboardService ServiceFor(FakeCurrentUser user, SummaryCache cache, PendingDispatchGapsProvider gaps,
        Func<AdminTodoService>? adminTodo = null, AuditLogStore? auditStore = null, DashboardBodyTimings? timings = null)
    {
        var visibility = new AlwaysVisibleService(_hosts);
        var repository = new RecordRepository(_recordStore, _hosts, visibility, _severityVisibility);
        var progress = new HandlingProgressCalculator(_issueHandlingStore, _handlingStore, _caseStore, _settingsStore, new FixedIssueExclusionSource(IssueExclusion.None));
        var aggregates = new EfIssueAggregateQuery(_fixture.NewContext, _hosts);
        var handling = new HandlingHistoryQueryService(
            _handlingStore, _issueHandlingStore, _caseStore, _hosts, _users, visibility, _settingsStore, repository, progress, new DayTodoCalculator(_handlingStore, _issueHandlingStore, _hosts, _settingsStore, _recordStore, aggregates, new FixedIssueExclusionSource(IssueExclusion.None)),
            new UserDisplayNameService(_settingsStore), new FixedIssueExclusionSource(IssueExclusion.None));
        var issueRanking = new IssueRankingBuilder(aggregates, _hosts, new FixedIssueExclusionSource(IssueExclusion.None));
        var permissionChanges = new PermissionChangeService(new PermissionChangeStore(_fixture.NewContext), _hosts, visibility, user,
            new RecordingAuditService(), _users, new NullReportReader(), new FakeSystemSettingsStore());
        var statusResolver = new OccurrenceStatusResolver(_hosts, _issueHandlingStore, _caseStore, _settingsStore);
        var issueTodo = new IssueTodoQuery(aggregates, statusResolver, new FixedIssueExclusionSource(IssueExclusion.None));
        return new DashboardService(
            visibility, auditStore ?? new AuditLogStore(new EfJsonLogStore(_fixture.NewContext, "audit")), user, handling, permissionChanges,
            _hostGroups, issueRanking, _settingsStore, aggregates, issueTodo, _severityVisibility, cache,
            new EfPrtgStore(_fixture.NewContext), new FixedIssueExclusionSource(IssueExclusion.None),
            PendingCountsTestFactory.FromGaps(gaps, cache, visibility, new FixedIssueExclusionSource(IssueExclusion.None)),
            adminTodo: adminTodo?.Invoke(), timings: timings);
    }

    /// <summary>
    /// 三段統計：可以派 116、派不出去 4、不會派 30（Total＝全部問題 150 不被卡片使用）。第 1 頁 50 列；
    /// 卡片數字由 GetGaps 的全量段統計提供，不在第 1 頁的列上。
    /// </summary>
    private static PendingDispatchGapsProvider PagedGaps(List<(DateTime? From, DateTime? To, int Page)> calls, bool tooLarge = false) =>
        (from, to, page) =>
        {
            calls.Add((from, to, page));
            var dto = new GapsDto { Page = page, From = from!.Value, To = to!.Value, TooLarge = tooLarge };
            if (tooLarge) return dto;
            dto.Total = 150;
            dto.UnassignableTotal = 4;
            dto.Dispatchable = new GapSectionDto { Issues = 116, Hosts = 300 };
            dto.UnassignableSection = new GapSectionDto { Issues = 4, Hosts = 5 };
            dto.NotDispatched = new GapSectionDto { Issues = 30, Hosts = 400 };
            var count = page < 3 ? 50 : 20;
            for (var i = 0; i < count; i++)
            {
                var row = new GapRowDto { Source = "s", EventId = (page - 1) * 50 + i };
                if (page == 2 && i < 3) row.Unassignable.Add(new GapUnassignableDto { Reason = "no_pool", Hosts = 1 });
                if (page == 3 && i == 0) row.Unassignable.Add(new GapUnassignableDto { Reason = "all_paused", Hosts = 2 });
                dto.Rows.Add(row);
            }
            return dto;
        };

    [Fact]
    public void GetSummary_具Assign_待派工問題以昨天往前7天試跑一次並取全量計數()
    {
        var calls = new List<(DateTime? From, DateTime? To, int Page)>();
        var service = ServiceFor(FakeCurrentUser.WithCapabilities(Capability.Assign), new SummaryCache(new DataVersionStamp()), PagedGaps(calls));

        var pending = service.GetSummary(7).PendingDispatch;

        Assert.NotNull(pending);
        // 卡片只計前兩段：可以派 116＋派不出去 4＝120；「不會派」的 30 個與全部問題數 150 都不計入
        Assert.Equal(120, pending!.IssueCount);
        Assert.Equal(116, pending.DispatchableIssueCount);
        Assert.Equal(4, pending.UnassignableIssueCount);
        Assert.False(pending.TooLarge);
        Assert.Equal(Anchor.AddDays(-6).ToString("yyyy-MM-dd"), pending.From);
        Assert.Equal(Anchor.ToString("yyyy-MM-dd"), pending.To);
        Assert.Equal(new[] { 1 }, calls.Select(c => c.Page));   // 試跑只跑一次，不逐頁重跑
        Assert.All(calls, c => Assert.Equal((Anchor.AddDays(-6), Anchor), (c.From, c.To)));
    }

    [Fact]
    public void GetSummary_不具Assign_待派工問題為null且不試跑()
    {
        var calls = new List<(DateTime? From, DateTime? To, int Page)>();
        var service = ServiceFor(FakeCurrentUser.WithCapabilities(Capability.Handle), new SummaryCache(new DataVersionStamp()), PagedGaps(calls));

        Assert.Null(service.GetSummary(7).PendingDispatch);
        Assert.Empty(calls);
    }

    [Fact]
    public void GetSummary_待派試跑超過上限_TooLarge照傳且不再翻頁()
    {
        var calls = new List<(DateTime? From, DateTime? To, int Page)>();
        var service = ServiceFor(FakeCurrentUser.WithCapabilities(Capability.Assign), new SummaryCache(new DataVersionStamp()), PagedGaps(calls, tooLarge: true));

        var pending = service.GetSummary(7).PendingDispatch;

        Assert.NotNull(pending);
        Assert.True(pending!.TooLarge);
        Assert.Equal(0, pending.IssueCount);
        Assert.Single(calls);
    }

    /// <summary>
    /// 快取鍵含 Assign 維度：同一份快取、同一組可見主機，具 Assign 者先取一次，
    /// 無 Assign 者再取必須是 null（不得吃到前者的整包）；反向亦然。
    /// </summary>
    [Fact]
    public void GetSummary_同可見主機下Assign與非Assign不共用快取()
    {
        var cache = new SummaryCache(new DataVersionStamp());
        var calls = new List<(DateTime? From, DateTime? To, int Page)>();
        var assigner = ServiceFor(FakeCurrentUser.WithCapabilities(Capability.Assign), cache, PagedGaps(calls));
        var plain = ServiceFor(FakeCurrentUser.WithCapabilities(Capability.Handle), cache, PagedGaps(calls));

        Assert.NotNull(assigner.GetSummary(7).PendingDispatch);
        Assert.Null(plain.GetSummary(7).PendingDispatch);

        // 反向：先無 Assign 再 Assign（另一份快取，避免前一段的結果遮住問題）
        var cache2 = new SummaryCache(new DataVersionStamp());
        var plain2 = ServiceFor(FakeCurrentUser.WithCapabilities(Capability.Handle), cache2, PagedGaps(calls));
        var assigner2 = ServiceFor(FakeCurrentUser.WithCapabilities(Capability.Assign), cache2, PagedGaps(calls));
        Assert.Null(plain2.GetSummary(7).PendingDispatch);
        Assert.NotNull(assigner2.GetSummary(7).PendingDispatch);
    }

    /// <summary>以與儀表板相同的快取與待派計數組一個「需要你處理」服務（呼叫者能力由 user 決定）</summary>
    private AdminTodoService AdminTodoFor(FakeCurrentUser user, SummaryCache cache, PendingDispatchGapsProvider gaps)
    {
        var mail = new MailNotificationService(
            _settingsStore, new FakeSmtpMailSender(), _hosts, _users, new FakeUserGroupStore(), new FakeGroupAccessStore(),
            new FakeAnalysisRecordQuery(), new MailNotifyStateStore(_fixture.Blob("mail_notify_state")),
            new ScheduleFreshnessService(
                new BatchRunStore(_fixture.LogStore("batch_runs"), _fixture.LogStore("batch_run_logs")),
                new ScheduleOptionsStore(_fixture.Blob("schedule_options"))),
            new WorkOrderOutboxStore(_fixture.Blob(WorkOrderOutboxStore.BlobKey)), new FakeWorkOrderStore(_caseStore), _caseStore,
            new FakeRuleStore(), new FakeIssueOwnerStore());
        var reminders = new AdminReminderService(
            _settingsStore, new FakeWorkOrderStore(_caseStore), _caseStore, _hosts, _users, new FakeUserGroupStore(),
            new MailNotifyStateStore(_fixture.Blob("mail_notify_state")), mail, new FakeRuleStore(), cache: cache);
        var counts = PendingCountsTestFactory.FromGaps(gaps, cache, new AlwaysVisibleService(_hosts), new FixedIssueExclusionSource(IssueExclusion.None));
        return new AdminTodoService(reminders, user, counts);
    }

    private AuditLogStore AuditWithLoginFailures(int count)
    {
        var store = new AuditLogStore(new EfJsonLogStore(_fixture.NewContext, "audit"));
        for (var i = 0; i < count; i++)
            store.Append(new AuditEntry { Account = "x", Action = AuditActions.LoginFailed, OccurredAt = DateTime.Now.AddMinutes(-5) });
        return store;
    }

    /// <summary>
    /// 主體與個人能力分開快取：可見範圍相同、能力不同的管理員、主管、處理人共用同一份主體（待派試跑也只算一次），
    /// 但能力欄位各自正確——無 Assign 者 PendingDispatch／AdminTodo 為 null，無 ViewAudit 者看不到登入失敗數。
    /// 兩種先後順序各跑一次（先算的人不能把自己的能力欄位留在共用主體裡）。
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GetSummary_可見範圍相同能力不同_共用主體且能力欄位各自正確(bool adminFirst)
    {
        var cache = new SummaryCache(new DataVersionStamp());
        var calls = new List<(DateTime? From, DateTime? To, int Page)>();
        var gaps = PagedGaps(calls);
        var audit = AuditWithLoginFailures(3);
        var adminUser = FakeCurrentUser.WithCapabilities(Capability.ViewAll, Capability.Assign, Capability.ViewAudit, Capability.Handle);
        var managerUser = FakeCurrentUser.WithCapabilities(Capability.ViewAll, Capability.Assign, Capability.Handle);
        var handlerUser = FakeCurrentUser.WithCapabilities(Capability.Handle);
        var admin = ServiceFor(adminUser, cache, gaps, () => AdminTodoFor(adminUser, cache, gaps), audit);
        var manager = ServiceFor(managerUser, cache, gaps, () => AdminTodoFor(managerUser, cache, gaps), audit);
        var handler = ServiceFor(handlerUser, cache, gaps, () => AdminTodoFor(handlerUser, cache, gaps), audit);

        DashboardDto a, m;
        if (adminFirst) { a = admin.GetSummary(7); m = manager.GetSummary(7); }
        else { m = manager.GetSummary(7); a = admin.GetSummary(7); }
        var h = handler.GetSummary(7);

        Assert.Equal(3, a.RecentLoginFailures);
        Assert.Null(m.RecentLoginFailures);
        Assert.Null(h.RecentLoginFailures);

        Assert.NotNull(a.PendingDispatch);
        Assert.NotNull(m.PendingDispatch);
        Assert.Null(h.PendingDispatch);
        Assert.Equal(120, m.PendingDispatch!.IssueCount);
        Assert.NotNull(a.AdminTodo);
        Assert.NotNull(m.AdminTodo);
        Assert.True(m.AdminTodo!.TodoIncluded);
        Assert.Null(h.AdminTodo);

        // 共用主體：三人拿到的是同一份主體內容（清單參考相同），待派試跑只跑一次
        Assert.Same(a.Categories, m.Categories);
        Assert.Same(a.TopIssues, h.TopIssues);
        Assert.Equal(new[] { 1 }, calls.Select(c => c.Page));
        // 疊加用的是複本：能力欄位沒有被寫回共用主體（處理人看不到前人疊上去的值）
        Assert.NotSame(a, m);
    }

    /// <summary>
    /// 24 小時登入失敗卡下鑽（dashboard.js 帶 actions=login_failed、from＝昨天、to＝今天、不帶 result）：
    /// 登入失敗有 Failed（密碼錯、AD 失敗、查無帳號）與 Denied（帳號停用）兩種結果，
    /// 以同一組參數查稽核紀錄要包含卡片計入的每一筆、不含其他動作的被拒紀錄；
    /// 清單另含昨天但超過 24 小時的那一筆，所以筆數大於等於卡片數字。
    /// </summary>
    [Fact]
    public void 登入失敗卡下鑽參數查得到卡片計入的每一筆()
    {
        var audit = new AuditLogStore(new EfJsonLogStore(_fixture.NewContext, "audit"));
        var now = DateTime.Now;
        for (var i = 0; i < 3; i++)
            audit.Append(new AuditEntry { Account = $"f{i}", Action = AuditActions.LoginFailed, Result = AuditResult.Failed, OccurredAt = now.AddMinutes(-5 - i) });
        audit.Append(new AuditEntry { Account = "disabled", Action = AuditActions.LoginFailed, Result = AuditResult.Denied, OccurredAt = now.AddMinutes(-9) });
        // 超過 24 小時、但仍在「昨天」：取昨天 00:00:01，只有本機剛過午夜 1 秒內才會落到卡片窗內
        audit.Append(new AuditEntry { Account = "old", Action = AuditActions.LoginFailed, Result = AuditResult.Failed, OccurredAt = DateTime.Today.AddDays(-1).AddSeconds(1) });
        audit.Append(new AuditEntry { Account = "other", Action = AuditActions.AccessDenied, Result = AuditResult.Denied, OccurredAt = now.AddMinutes(-7) });

        var user = FakeCurrentUser.WithCapabilities(Capability.ViewAudit);
        var card = ServiceFor(user, new SummaryCache(new DataVersionStamp()), PagedGaps(new List<(DateTime? From, DateTime? To, int Page)>()), auditStore: audit)
            .GetSummary(7).RecentLoginFailures;
        Assert.Equal(4, card);

        var controller = new LogForesight.Web.Controllers.Api.AuditController(
            new AuditQueryService(audit, _users, new UserDisplayNameService(_settingsStore)));
        var page = controller.Query(
            from: DateTime.Today.AddDays(-1).ToString("yyyy-MM-dd"), to: DateTime.Today.ToString("yyyy-MM-dd"),
            userId: null, actions: AuditActions.LoginFailed, targetKind: null, result: null, pageSize: 100).Data!;

        Assert.Equal(5, page.Items.Count);
        Assert.All(page.Items, e => Assert.Equal(AuditActions.LoginFailed, e.Action));
        Assert.Contains(page.Items, e => e.Account == "disabled");
        Assert.DoesNotContain(page.Items, e => e.Account == "other");
    }

    /// <summary>
    /// 主體共用、但待確認權限異動數依 ViewAll 分支：同一組可見主機下，有 ViewAll 與沒有的兩人
    /// 共用一份主體（命中一次）、各自一筆權限異動計數（不互相命中）。
    /// </summary>
    [Fact]
    public void GetSummary_同可見主機下ViewAll與非ViewAll_共用主體但權限異動計數各自一筆()
    {
        var cache = new SummaryCache(new DataVersionStamp());
        var calls = new List<(DateTime? From, DateTime? To, int Page)>();
        ServiceFor(FakeCurrentUser.WithCapabilities(Capability.ViewAll), cache, PagedGaps(calls)).GetSummary(7);
        ServiceFor(FakeCurrentUser.WithCapabilities(Capability.Handle), cache, PagedGaps(calls)).GetSummary(7);

        var stats = cache.GetStatistics();
        Assert.Equal(3, stats.Entries);   // 主體 1＋權限異動計數 2
        Assert.Equal(1, stats.Hits);      // 只有主體被第二人命中
    }
}

/// <summary>
/// 只授權指定主機的可見範圍替身：<see cref="IVisibilityService.GetVisibleHostIds"/> 與
/// <see cref="IVisibilityService.GetVisibleHosts"/> 都只回授權的那幾台（儀表板、報表兩者都用到）。
/// 與 <see cref="AlwaysVisibleService"/> 相反——它存在就是為了讓「漏套可見範圍」的退化讓數字變大而轉紅。
/// </summary>
internal sealed class HostScopedVisibility : IVisibilityService
{
    private readonly FakeHostStore _hosts;
    private readonly HashSet<long> _visible;

    public HostScopedVisibility(FakeHostStore hosts, params long[] visibleHostIds)
    {
        _hosts = hosts;
        _visible = visibleHostIds.ToHashSet();
    }

    public IReadOnlySet<long> GetVisibleHostIds() => _visible;
    public IReadOnlySet<long> GetVisibleHostIdsFor(long userId) => _visible;
    public IReadOnlySet<long> GetOwnedHostIdsFor(long userId) => _visible;
    public IReadOnlySet<long> GetGroupVisibleHostIdsFor(long userId) => _visible;
    public IReadOnlyList<string> GetCaseGrantHostNames() => Array.Empty<string>();
    public bool IsCaseGrantOnly(long hostId) => false;
    public IReadOnlySet<string>? GetIssueKeyRestriction(long hostId) => null;
    public List<WebHost> GetVisibleHosts() => _hosts.GetAll().Where(h => _visible.Contains(h.HostId)).ToList();

    public void EnsureVisible(long hostId)
    {
        if (!_visible.Contains(hostId)) throw DomainException.NotFound("找不到這台主機。");
    }
}
