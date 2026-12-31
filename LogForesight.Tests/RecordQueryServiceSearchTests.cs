using LogForesight.Web.Auth;
using LogForesight.Web.Models.Dto;
using LogForesight.Web.Repositories;
using LogForesight.Web.Services;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// P1-2：<see cref="RecordListQueryService.Search"/> 的兩條路徑——
/// 沒有 Statuses/Overdue 篩選時走 <see cref="IRecordRepository.QueryPage"/>（SQL 端排序＋分頁，
/// 只為當頁載入處理狀態）；有篩選時退回既有的「全撈→算處理狀態→篩選→排序→分頁」邏輯
/// （那段邏輯本身不是這次改動的對象，這裡只驗證分支沒有把它弄壞）。
///
/// 這是 <see cref="RecordListQueryService.Search"/> 第一次有專屬測試——實際串接真正的
/// <see cref="EfAnalysisRecordStore"/>＋<see cref="RecordRepository"/>，而非重新實作一份簡化邏輯，
/// 這樣測到的是真正會跑進 SQL 分頁下推的那條路徑。
/// </summary>
public class RecordQueryServiceSearchTests : IDisposable
{
    private readonly EfSqliteFixture _fixture = new();
    private readonly EfAnalysisRecordStore _recordStore;
    private readonly FakeHostStore _hosts = new();
    private readonly FakeUserStore _users = new();
    private readonly FakeHandlingStore _handlingStore = new();
    private readonly FakeIssueHandlingStore _issueHandlingStore = new();
    private readonly FakeIssueCaseStore _caseStore = new();
    private readonly FakeSystemSettingsStore _settingsStore = new();
    private readonly FakeSystemSettingsService _severityVisibility = new();
    private readonly FakeIssueOwnerStore _issueOwners = new();
    private readonly FakeWorkOrderStore _workOrders;
    private readonly RecordQueryServiceFacade _service;
    private readonly HandlingServiceFacade _handlingService;

    /// <summary>分析永遠只產出到昨天——測試紀錄以此為基準日而非 DateTime.Today（回饋十七輪
    /// 頭號教訓；本檔於回饋十九輪批次I 隨 ResolveDateRange 預設終點右移昨天一併遷移）</summary>
    private static readonly DateTime Yesterday = DateTime.Today.AddDays(-1);

    public RecordQueryServiceSearchTests()
    {
        _recordStore = new EfAnalysisRecordStore(_fixture.NewContext, "test");
        _workOrders = new FakeWorkOrderStore(_caseStore);
        var visibility = new AlwaysVisibleService(_hosts);
        var repository = new RecordRepository(_recordStore, _hosts, visibility, _severityVisibility);
        var aggregates = new EfIssueAggregateQuery(_fixture.NewContext, _hosts);
        var statusResolver = new OccurrenceStatusResolver(_hosts, _issueHandlingStore, _caseStore, _settingsStore);

        _service = new RecordQueryServiceFacade(
            repository: repository,
            reports: new NullReportReader(),
            hosts: _hosts,
            users: _users,
            hostGroups: new FakeHostGroupStore(),
            visibility: visibility,
            handlings: _handlingStore,
            issueHandlings: _issueHandlingStore,
            cases: _caseStore,
            noiseMarks: new FakeNoiseMarkStore(),
            rules: new FakeRuleStore(),
            currentUser: FakeCurrentUser.WithCapabilities(),
            settings: _settingsStore,
            aggregates: aggregates,
            statusResolver: statusResolver,
            issueOwners: _issueOwners,
            settingsService: _severityVisibility);

        // 依問題視角的批次指派測試共用同一份主機/紀錄——HandlingService 與 RecordQueryService
        // 指向同一個 repository/_recordStore，Assign() 建的案在 SearchByIssue 查得到
        var caseCoordinator = new IssueCaseCoordinator(_caseStore, _issueHandlingStore, _handlingStore, _recordStore, _hosts, _issueOwners);
        _handlingService = new HandlingServiceFacade(
            store: _handlingStore,
            issueStore: _issueHandlingStore,
            cases: _caseStore,
            caseCoordinator: caseCoordinator,
            noiseMarks: new FakeNoiseMarkStore(),
            repository: repository,
            hosts: _hosts,
            users: _users,
            visibility: visibility,
            currentUser: FakeCurrentUser.WithCapabilities(Capability.Assign, Capability.Handle),
            audit: new RecordingAuditService(),
            settings: _settingsStore, records: _recordStore);
    }

    public void Dispose() => _fixture.Dispose();

    private WebHost AddHost(string name) => TestData.AddHost(_hosts, name);

    private void AddRecord(WebHost host, DateTime date, string risk, bool correlation = false, params LogIssueSignature[] issues) =>
        _recordStore.Append(new DailyAnalysisRecord
        {
            HostId = host.HostId,
            Host = host.HostName,
            Date = date,
            RiskLevel = risk,
            Headline = $"{host.HostName} {date:MM-dd}",
            CorrelationAlerts = correlation ? new List<string> { "跨主機同時重啟" } : new List<string>(),
            TopIssues = issues.ToList()
        });

    // ── 快速路徑（無 Statuses/Overdue）─────────────────────────────────────────

    [Fact]
    public void Search_無篩選條件_排序依風險等級_關聯訊號_日期()
    {
        var a = AddHost("HOST-A");
        var b = AddHost("HOST-B");
        AddRecord(a, Yesterday.AddDays(-2), "低");
        AddRecord(b, Yesterday, "高", correlation: false);
        AddRecord(a, Yesterday.AddDays(-1), "高", correlation: true);

        var result = _service.Search(new RecordSearchRequest { Page = 1, PageSize = 50 });

        Assert.Equal(3, result.Total);
        Assert.Equal(new[] { "HOST-A", "HOST-B", "HOST-A" }, result.Items.Select(i => i.HostName));
        Assert.Equal(
            new[] { Yesterday.AddDays(-1), Yesterday, Yesterday.AddDays(-2) },
            result.Items.Select(i => DateTime.Parse(i.Date)));
    }

    /// <summary>只有 PRTG 訊號的主機日在清單標 PrtgOnly（畫面「PRTG」徽章）；日誌分析主機日不標</summary>
    [Fact]
    public void Search_PRTG獨立主機日標PrtgOnly_日誌分析主機日不標()
    {
        var log = AddHost("HOST-LOG");
        var prtg = AddHost("HOST-PRTG");
        AddRecord(log, Yesterday, "中");
        Assert.True(_recordStore.AppendPrtgOnlyIfAbsent(prtg.HostId, prtg.HostName, Yesterday,
            [new LogIssueSignature
            {
                LogName = "PRTG", Source = "PRTG:down", EventId = 0,
                EntryType = LogForesight.Core.Models.LogEntryType.Warning, EventKey = "prtg:down:2001",
                Severity = IssueSeverity.High, Count = 1
            }], aiConfigured: false));

        var result = _service.Search(new RecordSearchRequest { Page = 1, PageSize = 50 });

        Assert.True(Assert.Single(result.Items, i => i.HostName == "HOST-PRTG").PrtgOnly);
        Assert.False(Assert.Single(result.Items, i => i.HostName == "HOST-LOG").PrtgOnly);
    }

    [Fact]
    public void Search_無篩選條件_分頁正確()
    {
        var host = AddHost("HOST-A");
        for (var i = 0; i < 5; i++)
            AddRecord(host, Yesterday.AddDays(-i), "低");

        var page1 = _service.Search(new RecordSearchRequest { Page = 1, PageSize = 2 });
        var page2 = _service.Search(new RecordSearchRequest { Page = 2, PageSize = 2 });

        Assert.Equal(5, page1.Total);
        Assert.Equal(2, page1.Items.Count);
        Assert.Equal(2, page2.Items.Count);
        Assert.NotEqual(page1.Items[0].Date, page2.Items[0].Date);
    }

    /// <summary>快速路徑只為當頁載入處理狀態，仍必須正確帶出處理人與狀態文字</summary>
    [Fact]
    public void Search_無篩選條件_正確帶出處理狀態與處理人()
    {
        var host = AddHost("HOST-A");
        var user = _users.Upsert(new WebUser { Account = "DOMAIN\\wang", DisplayName = "王小明" });
        AddRecord(host, Yesterday, "高");
        _handlingStore.Save(new RecordHandling
        {
            HostName = host.HostName,
            Date = Yesterday,
            Status = HandlingStatuses.InProgress,
            HandlerId = user.UserId
        });

        var result = _service.Search(new RecordSearchRequest());

        var item = Assert.Single(result.Items);
        Assert.Equal(HandlingStatuses.InProgress, item.HandlingStatus);
        Assert.Equal("王小明", item.HandlerName);
    }

    /// <summary>
    /// 處理人 fallback（docs/archive/FEEDBACK-4-PLAN.md §0.4-D／Q5）：日層級從未指派、但當日問題
    /// 屬進行中案件時，清單顯示案件處理人（後綴「（案件）」）——否則使用者會看到狀態已同步、
    /// 處理人卻空白的矛盾畫面。
    /// </summary>
    [Fact]
    public void Search_日層級未指派時_處理人欄fallback案件處理人()
    {
        var host = AddHost("HOST-A");
        var user = _users.Upsert(new WebUser { Account = "DOMAIN\\li", DisplayName = "小李" });
        var issue = new LogIssueSignature
        {
            LogName = "System", Source = "disk", EventId = 153,
            EntryType = LogForesight.Core.Models.LogEntryType.Error, Severity = IssueSeverity.High
        };
        AddRecord(host, Yesterday, "高", issues: new[] { issue });

        _caseStore.Save(new IssueCase
        {
            CaseId = "case-1", HostName = host.HostName, IssueKey = IssueSignatureKey.For(issue),
            IssueLabel = "disk 153", Status = IssueHandlingStatuses.InProgress, HandlerId = user.UserId,
            FirstLinkedDate = Yesterday, LastLinkedDate = Yesterday,
            CreatedAt = DateTime.Now, CreatedByAccount = "a", UpdatedAt = DateTime.Now
        });

        var result = _service.Search(new RecordSearchRequest());

        var item = Assert.Single(result.Items);
        Assert.Equal(user.UserId, item.HandlerId);
        // §9：HandlerName 改為純顯示名，「（案件）」標記改由 HandlerFromCase 旗標帶（前端組後綴），
        // 帳號另走 HandlerAccount（前端 formatUserName 組「顯示名稱(帳號)」）
        Assert.Equal("小李", item.HandlerName);
        Assert.Equal("DOMAIN\\li", item.HandlerAccount);
        Assert.True(item.HandlerFromCase);
    }

    [Fact]
    public void Search_無篩選條件_授權範圍以外的主機不出現()
    {
        var visible = AddHost("HOST-A");
        // 直接建一台不在 FakeHostStore 授權清單裡的紀錄（用不存在的 HostId 模擬）：
        // AlwaysVisibleService 依 _hosts.GetAll() 決定可見範圍，未登錄的主機不會出現在可見清單，
        // 因此其紀錄應在 RecordRepository 的可見範圍過濾中被排除
        AddRecord(visible, Yesterday, "高");
        _recordStore.Append(new DailyAnalysisRecord
        {
            HostId = 9999, Host = "HOST-GHOST", Date = Yesterday, RiskLevel = "高", Headline = "ghost"
        });

        var result = _service.Search(new RecordSearchRequest());

        Assert.Single(result.Items);
        Assert.Equal("HOST-A", result.Items[0].HostName);
    }

    // ── 慢速路徑（Statuses / Overdue）：驗證分支沒有弄壞既有邏輯 ──────────────────

    [Fact]
    public void Search_依Statuses篩選_走慢速路徑仍正確篩選()
    {
        var a = AddHost("HOST-A");
        var b = AddHost("HOST-B");
        AddRecord(a, Yesterday, "高"); // 無問題、無日層級狀態 → open
        AddRecord(b, Yesterday, "高"); // 無問題、有日層級 resolved
        _handlingStore.Save(new RecordHandling { HostName = b.HostName, Date = Yesterday, Status = HandlingStatuses.Resolved });

        var result = _service.Search(new RecordSearchRequest { Statuses = new List<string> { HandlingStatuses.Resolved } });

        Assert.Single(result.Items);
        Assert.Equal("HOST-B", result.Items[0].HostName);
        Assert.Equal(HandlingStatuses.Resolved, result.Items[0].HandlingStatus);
    }

    /// <summary>
    /// docs/archive/HISTORY.md #12：對外一律三態——日層級狀態為 wont_fix（不處理/誤報/
    /// 已知雜訊同理）時，清單的「已處理」chip 也要查得到，不能只精確比對 resolved。
    /// </summary>
    [Fact]
    public void Search_依Statuses篩選_WontFix視同已處理()
    {
        var a = AddHost("HOST-A");
        AddRecord(a, Yesterday, "高");
        _handlingStore.Save(new RecordHandling { HostName = a.HostName, Date = Yesterday, Status = HandlingStatuses.WontFix });

        var result = _service.Search(new RecordSearchRequest { Statuses = new List<string> { HandlingStatuses.Resolved } });

        Assert.Single(result.Items);
        Assert.Equal("HOST-A", result.Items[0].HostName);
        // 對外三態：清單顯示的是收斂後的 resolved，不是原始的 wont_fix
        Assert.Equal(HandlingStatuses.Resolved, result.Items[0].HandlingStatus);
        Assert.Equal("已處理", result.Items[0].HandlingStatusText);
    }

    /// <summary>日層級 DueDate 過期且未結案＝逾期；未過期或已結案都不算</summary>
    [Fact]
    public void Search_依Overdue篩選_走慢速路徑仍正確篩選()
    {
        var overdue = AddHost("HOST-OVERDUE");
        var onTrack = AddHost("HOST-ONTRACK");
        AddRecord(overdue, Yesterday, "高");
        AddRecord(onTrack, Yesterday, "高");
        _handlingStore.Save(new RecordHandling
        {
            HostName = overdue.HostName, Date = Yesterday,
            Status = HandlingStatuses.InProgress, DueDate = Yesterday.AddDays(-1)
        });
        _handlingStore.Save(new RecordHandling
        {
            HostName = onTrack.HostName, Date = Yesterday,
            Status = HandlingStatuses.InProgress, DueDate = Yesterday.AddDays(7)
        });

        var result = _service.Search(new RecordSearchRequest { Overdue = true });

        Assert.Single(result.Items);
        Assert.Equal("HOST-OVERDUE", result.Items[0].HostName);
        Assert.True(result.Items[0].IsOverdue);
    }

    [Fact]
    public void Search_Statuses為空清單_視同不篩選走快速路徑()
    {
        var host = AddHost("HOST-A");
        AddRecord(host, Yesterday, "高");

        // 空清單（不是 null）應等同「沒有篩選」，走快速路徑也要能正確回傳
        var result = _service.Search(new RecordSearchRequest { Statuses = new List<string>() });

        Assert.Single(result.Items);
    }

    // ── 嚴重度可見性（docs/archive/HISTORY.md S1）：釘住查詢頁分組視圖的漏套修正 ──

    private static LogIssueSignature Issue(string source, int eventId, IssueSeverity severity, IssueCategory category) =>
        new() { LogName = "System", Source = source, EventId = eventId, Severity = severity, Category = category, Count = 1 };

    /// <summary>
    /// 修正前：SearchByHost／SearchByDate 的類別聚合完全不過濾嚴重度可見性，
    /// SiteHidden 模式下這裡仍會列出未勾選層級的類別——這正是原本的漏套。
    /// 過濾現由 RecordRepository 統一套用，SearchByHost 不必自己判斷即可繼承正確結果。
    /// </summary>
    [Fact]
    public void SearchByHost_SiteHidden模式下類別聚合不含被隱藏層級()
    {
        var host = AddHost("HOST-A");
        AddRecord(host, Yesterday, "高", issues: new[]
        {
            Issue("disk", 153, IssueSeverity.Critical, IssueCategory.Storage),
            Issue("app", 1000, IssueSeverity.Medium, IssueCategory.Resource)
        });
        _severityVisibility.VisibleSeverities = new HashSet<string> { "Critical", "High" };

        var result = _service.SearchByHost(new RecordSearchRequest());

        var group = Assert.Single(result.Items);
        Assert.Equal(new[] { "Storage" }, group.Categories);
    }

    // ── 表頭排序（docs/WEB-SPEC.md §9.2）─────────────────────────────────────

    [Fact]
    public void Search_快速路徑_指定SortKey時覆蓋預設緊急程度排序()
    {
        var a = AddHost("HOST-A");
        var b = AddHost("HOST-B");
        AddRecord(a, Yesterday.AddDays(-1), "高");
        AddRecord(b, Yesterday, "低");

        var result = _service.Search(new RecordSearchRequest { SortKey = "date", Ascending = true });

        // 日期升冪：不管風險等級，最早的日期排最前面——證明 SortKey 真的覆蓋了預設排序
        Assert.Equal("HOST-A", result.Items[0].HostName);
    }

    [Fact]
    public void Search_慢速路徑_指定SortKey時覆蓋預設緊急程度排序()
    {
        var a = AddHost("HOST-A");
        var b = AddHost("HOST-B");
        // 較舊的一天風險較低、較新的一天風險較高：預設緊急程度排序會把 HOST-B 排前面，日期升冪則是 HOST-A 在前。
        // 狀態篩選未指定風險等級時只查高／中風險日（第 55 輪 D-1），所以兩天都用高／中。
        AddRecord(a, Yesterday.AddDays(-1), "中");
        AddRecord(b, Yesterday, "高");
        // Statuses 非空清單強制走慢速路徑（見類別註解）；未建立處理紀錄的日一律預設 open 外部狀態
        var result = _service.Search(new RecordSearchRequest
        {
            Statuses = new List<string> { HandlingStatuses.Open },
            SortKey = "date",
            Ascending = true
        });

        Assert.Equal(2, result.Items.Count);
        // 日期升冪：不管風險等級，最早的日期排最前面——證明 SortKey 真的覆蓋了預設排序
        Assert.Equal("HOST-A", result.Items[0].HostName);
    }

    [Fact]
    public void SearchByHost_依高風險日數升冪排序()
    {
        var a = AddHost("HOST-A");
        var b = AddHost("HOST-B");
        AddRecord(a, Yesterday, "高");
        AddRecord(a, Yesterday.AddDays(-1), "高");
        AddRecord(b, Yesterday, "高");

        var result = _service.SearchByHost(new RecordSearchRequest { SortKey = "highRisk", Ascending = true });

        Assert.Equal("HOST-B", result.Items[0].HostName);   // 1 天高風險，排最前
        Assert.Equal("HOST-A", result.Items[1].HostName);   // 2 天高風險
    }

    [Fact]
    public void SearchByDate_依主機數降冪排序()
    {
        var a = AddHost("HOST-A");
        var b = AddHost("HOST-B");
        AddRecord(a, Yesterday, "高");
        AddRecord(a, Yesterday.AddDays(-1), "高");
        AddRecord(b, Yesterday.AddDays(-1), "高");

        var result = _service.SearchByDate(new RecordSearchRequest { SortKey = "hostCount", Ascending = false });

        // AddDays(-1) 那天有 2 台主機、今天只有 1 台——降冪應把 2 台那天排最前
        Assert.Equal(2, result.Items[0].HostCount);
    }

    // ── 問題案件（docs/archive/FEEDBACK-4-PLAN.md §2）───────────────────────────────────

    /// <summary>詳情頁的問題列帶回進行中案件的處理人／狀態／起始日，前端據此顯示連動徽章</summary>
    [Fact]
    public void GetDetail_問題有進行中案件時帶回案件資訊()
    {
        var host = AddHost("HOST-A");
        var handler = _users.Upsert(new WebUser { Account = "DOMAIN\\h", DisplayName = "小明" });
        var issue = new LogIssueSignature
        {
            LogName = "System", Source = "disk", EventId = 153,
            EntryType = LogForesight.Core.Models.LogEntryType.Error, Severity = IssueSeverity.High
        };
        AddRecord(host, Yesterday, "高", issues: new[] { issue });

        _caseStore.Save(new IssueCase
        {
            CaseId = "case-1", HostName = host.HostName, IssueKey = IssueSignatureKey.For(issue),
            IssueLabel = "disk 153", Status = IssueHandlingStatuses.InProgress, HandlerId = handler.UserId,
            FirstLinkedDate = Yesterday.AddDays(-5), LastLinkedDate = Yesterday,
            CreatedAt = DateTime.Now, CreatedByAccount = "a", UpdatedAt = DateTime.Now
        });

        var detail = _service.GetDetail(host.HostId, Yesterday);

        var dto = detail.TopIssues.Single();
        Assert.Equal("小明", dto.CaseHandlerName);
        Assert.Equal(IssueHandlingStatuses.InProgress, dto.CaseStatus);
        Assert.Equal(Yesterday.AddDays(-5).ToString("yyyy-MM-dd"), dto.CaseFirstLinkedDate);
    }

    /// <summary>沒有進行中案件時，案件欄位維持 null（既有行為不受影響）</summary>
    [Fact]
    public void GetDetail_問題無案件時案件欄位為null()
    {
        var host = AddHost("HOST-A");
        var issue = new LogIssueSignature
        {
            LogName = "System", Source = "disk", EventId = 153,
            EntryType = LogForesight.Core.Models.LogEntryType.Error, Severity = IssueSeverity.High
        };
        AddRecord(host, Yesterday, "高", issues: new[] { issue });

        var detail = _service.GetDetail(host.HostId, Yesterday);

        var dto = detail.TopIssues.Single();
        Assert.Null(dto.CaseHandlerName);
        Assert.Null(dto.CaseStatus);
        Assert.Null(dto.CaseFirstLinkedDate);
    }

    /// <summary>
    /// 案件所屬交辦單（回饋第 47 輪 D-2c）：有單就帶單號給前端組單號連結；
    /// 沒有案件時為 null（舊案件未整併也是 null，同一條路徑）。
    /// </summary>
    [Fact]
    public void GetDetail_問題案件有交辦單時帶回單號_無案件時為null()
    {
        var host = AddHost("HOST-A");
        var other = AddHost("HOST-B");
        var issue = new LogIssueSignature
        {
            LogName = "System", Source = "disk", EventId = 153,
            EntryType = LogForesight.Core.Models.LogEntryType.Error, Severity = IssueSeverity.High
        };
        AddRecord(host, Yesterday, "高", issues: new[] { issue });
        AddRecord(other, Yesterday, "高", issues: new[] { issue });

        _caseStore.Save(new IssueCase
        {
            CaseId = "case-wo", HostName = host.HostName, IssueKey = IssueSignatureKey.For(issue),
            IssueLabel = "disk 153", Status = IssueHandlingStatuses.InProgress, WorkOrderId = 77,
            FirstLinkedDate = Yesterday, LastLinkedDate = Yesterday,
            CreatedAt = DateTime.Now, CreatedByAccount = "a", UpdatedAt = DateTime.Now
        });

        Assert.Equal(77, _service.GetDetail(host.HostId, Yesterday).TopIssues.Single().WorkOrderId);
        Assert.Null(_service.GetDetail(other.HostId, Yesterday).TopIssues.Single().WorkOrderId);
    }

    // ── 依問題視角（docs/archive/FEEDBACK-4-PLAN.md §4）─────────────────────────────────

    private static LogIssueSignature DiskIssue(IssueSeverity severity = IssueSeverity.High) => new()
    {
        LogName = "System", Source = "disk", EventId = 153,
        EntryType = LogForesight.Core.Models.LogEntryType.Error, Severity = severity
    };

    // ── 依問題視角展開列：一台主機一列（第 77 輪批次 B）───────────────────────

    private static RecordSearchRequest IssueHosts(int page = 1, int pageSize = 50) =>
        new() { Source = "disk", EventId = 153, Page = page, PageSize = pageSize };

    [Fact]
    public void IssueHosts_同主機多日合併成一列_天數與日期正確()
    {
        var a = AddHost("HOST-A");
        var b = AddHost("HOST-B");
        var issue = DiskIssue();
        AddRecord(a, Yesterday.AddDays(-2), "高", issues: new[] { issue });
        AddRecord(a, Yesterday, "高", issues: new[] { issue });
        AddRecord(b, Yesterday.AddDays(-1), "中", issues: new[] { DiskIssue(IssueSeverity.Medium) });

        var result = _service.SearchIssueHosts(IssueHosts());

        Assert.Equal(2, result.Total);
        var first = result.Items[0];
        Assert.Equal("HOST-A", first.HostName);
        Assert.Equal(2, first.DayCount);
        Assert.Equal(new[] { Yesterday.ToString("yyyy-MM-dd"), Yesterday.AddDays(-2).ToString("yyyy-MM-dd") }, first.Dates);
        Assert.Equal("High", first.MaxSeverity);
        var second = result.Items[1];
        Assert.Equal(1, second.DayCount);
        Assert.Equal("Medium", second.MaxSeverity);
    }

    /// <summary>與依問題那一列對帳：列數＝主機數、各列天數加總＝主機日數（同一組篩選下）</summary>
    [Fact]
    public void IssueHosts_與依問題列對帳_主機數與主機日數一致()
    {
        var issue = DiskIssue();
        for (var h = 0; h < 5; h++)
        {
            var host = AddHost($"HOST-{h}");
            for (var d = 0; d <= h; d++) AddRecord(host, Yesterday.AddDays(-d), d % 2 == 0 ? "高" : "中", issues: new[] { issue });
        }
        AddRecord(AddHost("OTHER"), Yesterday, "高", issues: new[] { Issue("cpu", 9, IssueSeverity.High, IssueCategory.Hardware) });

        var group = _service.SearchByIssue(new RecordSearchRequest()).Items.Single(g => g.EventId == 153);
        var rows = _service.SearchIssueHosts(IssueHosts(pageSize: 2));
        var all = Enumerable.Range(1, 3).SelectMany(p => _service.SearchIssueHosts(IssueHosts(p, 2)).Items).ToList();

        Assert.Equal(group.HostCount, rows.Total);
        Assert.Equal(group.HostCount, all.Count);
        Assert.Equal(group.DayCount, all.Sum(r => r.DayCount));
        // 分頁接續：無重複無遺漏；排序天數多者在前
        Assert.Equal(all.Count, all.Select(r => r.HostId).Distinct().Count());
        Assert.Equal(all.Select(r => r.DayCount).OrderByDescending(x => x), all.Select(r => r.DayCount));
    }

    [Fact]
    public void IssueHosts_同天數依最近出現日再依主機名排序()
    {
        var issue = DiskIssue();
        AddRecord(AddHost("HOST-B"), Yesterday, "高", issues: new[] { issue });
        AddRecord(AddHost("HOST-A"), Yesterday, "高", issues: new[] { issue });
        AddRecord(AddHost("HOST-C"), Yesterday.AddDays(-3), "高", issues: new[] { issue });

        var names = _service.SearchIssueHosts(IssueHosts()).Items.Select(r => r.HostName).ToList();

        Assert.Equal(new[] { "HOST-A", "HOST-B", "HOST-C" }, names);
    }

    [Fact]
    public void IssueHosts_日期標籤上限_十四與十五天兩側()
    {
        var issue = DiskIssue();
        var fourteen = AddHost("HOST-14");
        var fifteen = AddHost("HOST-15");
        for (var d = 0; d < 14; d++) AddRecord(fourteen, Yesterday.AddDays(-d), "高", issues: new[] { issue });
        for (var d = 0; d < 15; d++) AddRecord(fifteen, Yesterday.AddDays(-d), "高", issues: new[] { issue });

        var rows = _service.SearchIssueHosts(new RecordSearchRequest
        {
            Source = "disk", EventId = 153, From = Yesterday.AddDays(-20), To = Yesterday
        }).Items.ToDictionary(r => r.HostName);

        Assert.Equal(14, rows["HOST-14"].Dates.Count);
        Assert.Equal(0, rows["HOST-14"].MoreDays);
        Assert.Equal(14, rows["HOST-15"].Dates.Count);
        Assert.Equal(1, rows["HOST-15"].MoreDays);
        Assert.Equal(15, rows["HOST-15"].DayCount);
        Assert.True(rows["HOST-15"].OngoingAtPeriodEnd);
    }

    [Fact]
    public void IssueHosts_處理概況三態與處理人同依問題列()
    {
        var processingHost = AddHost("HOST-P");
        var resolvedHost = AddHost("HOST-R");
        var unhandledHost = AddHost("HOST-U");
        var handler = _users.Upsert(new WebUser { Account = "DOMAIN\\h", DisplayName = "小陳" });
        var issue = DiskIssue();
        AddRecord(processingHost, Yesterday, "高", issues: new[] { issue });
        _caseStore.Save(new IssueCase
        {
            CaseId = "case-1", HostName = processingHost.HostName, IssueKey = IssueSignatureKey.For(issue),
            IssueLabel = "disk 153", Status = IssueHandlingStatuses.InProgress, HandlerId = handler.UserId,
            FirstLinkedDate = Yesterday, LastLinkedDate = Yesterday,
            CreatedAt = DateTime.Now, CreatedByAccount = "a", UpdatedAt = DateTime.Now
        });
        AddRecord(resolvedHost, Yesterday, "高", issues: new[] { issue });
        _issueHandlingStore.Save(new IssueHandling
        {
            HostName = resolvedHost.HostName, Date = Yesterday, IssueKey = IssueSignatureKey.For(issue),
            Status = IssueHandlingStatuses.Resolved, UpdatedAt = DateTime.Now
        });
        AddRecord(unhandledHost, Yesterday, "高", issues: new[] { issue });

        var rows = _service.SearchIssueHosts(IssueHosts()).Items.ToDictionary(r => r.HostName);

        Assert.Equal(HandlingStatuses.InProgress, rows["HOST-P"].Status);
        Assert.Contains("小陳", rows["HOST-P"].HandlerName);
        Assert.Equal(HandlingStatuses.Resolved, rows["HOST-R"].Status);
        Assert.Equal(HandlingStatuses.Open, rows["HOST-U"].Status);
        Assert.Null(rows["HOST-U"].HandlerName);
    }

    /// <summary>合併主機：墓碑與存活主機同一天各有一筆時只算一天、只出現一列（掛在存活主機名下）</summary>
    [Fact]
    public void IssueHosts_合併主機同一天只算一天()
    {
        var alive = AddHost("HOST-NEW");
        var tomb = AddHost("HOST-OLD");
        var issue = DiskIssue();
        AddRecord(alive, Yesterday, "高", issues: new[] { issue });
        AddRecord(tomb, Yesterday, "高", issues: new[] { issue });
        AddRecord(tomb, Yesterday.AddDays(-1), "高", issues: new[] { issue });
        tomb.MergedInto = alive.HostId;
        tomb.Active = false;
        _hosts.Upsert(tomb);

        var row = Assert.Single(_service.SearchIssueHosts(IssueHosts()).Items);

        Assert.Equal(alive.HostId, row.HostId);
        Assert.Equal(2, row.DayCount);
    }

    [Fact]
    public void IssueHosts_主機篩選只列範圍內主機()
    {
        var a = AddHost("HOST-A");
        var b = AddHost("HOST-B");
        var issue = DiskIssue();
        AddRecord(a, Yesterday, "高", issues: new[] { issue });
        AddRecord(b, Yesterday, "高", issues: new[] { issue });

        var result = _service.SearchIssueHosts(new RecordSearchRequest { Source = "disk", EventId = 153, HostIds = new List<long> { a.HostId } });

        Assert.Equal(1, result.Total);
        Assert.Equal("HOST-A", Assert.Single(result.Items).HostName);
    }

    [Fact]
    public void IssueHosts_沒指定問題時拒絕_沒有出現時回空()
    {
        Assert.Throws<LogForesight.Web.Models.DomainException>(() => _service.SearchIssueHosts(new RecordSearchRequest()));
        var empty = _service.SearchIssueHosts(IssueHosts());
        Assert.Equal(0, empty.Total);
        Assert.Empty(empty.Items);
    }

    [Fact]
    public void SearchByIssue_依主機數與嚴重度分組彙總()
    {
        var a = AddHost("HOST-A");
        var b = AddHost("HOST-B");
        var issue = DiskIssue();
        AddRecord(a, Yesterday.AddDays(-1), "高", issues: new[] { issue });
        AddRecord(a, Yesterday, "高", issues: new[] { issue });   // 同主機第二天：算同一個問題、多一個風險日
        AddRecord(b, Yesterday, "高", issues: new[] { issue });

        var result = _service.SearchByIssue(new RecordSearchRequest());

        var group = Assert.Single(result.Items);
        Assert.Equal("disk", group.Source);
        Assert.Equal(153, group.EventId);
        Assert.Equal(2, group.HostCount);   // HOST-A、HOST-B 各一台
        Assert.Equal(3, group.DayCount);    // HOST-A 兩天 + HOST-B 一天
        Assert.Equal("High", group.MaxSeverity);
        Assert.Equal(Yesterday.ToString("yyyy-MM-dd"), group.LastSeen);
    }

    /// <summary>單台出現的問題也要列出來——這裡不像 ClusterSignatures 排除單機問題，
    /// 「依問題」視角就是要回答「有哪些問題、影響多大」，單機問題一樣是答案的一部分</summary>
    [Fact]
    public void SearchByIssue_單台主機的問題也列出()
    {
        var host = AddHost("HOST-A");
        AddRecord(host, Yesterday, "高", issues: new[] { DiskIssue() });

        var result = _service.SearchByIssue(new RecordSearchRequest());

        Assert.Single(result.Items);
        Assert.Equal(1, result.Items[0].HostCount);
    }

    /// <summary>問題負責人 badge（回饋十八輪批次F）：有規則時 IssueOwnerNames 附上；
    /// 沒有規則時是空清單，不是 null——前端 group.issueOwnerNames?.length 判斷要有東西可判斷。</summary>
    [Fact]
    public void SearchByIssue_附上問題負責人()
    {
        var owner = _users.Upsert(new WebUser { Account = "DOMAIN\\owner", DisplayName = "OOO", Active = true });
        var host = AddHost("HOST-A");
        AddRecord(host, Yesterday, "高", issues: new[] { DiskIssue() });
        _issueOwners.Upsert(new IssueProfile { SourceName = "disk", EventId = 153, OwnerUserIds = new List<long> { owner.UserId } });

        var result = _service.SearchByIssue(new RecordSearchRequest());

        Assert.Equal(new List<string> { "OOO(DOMAIN\\owner)" }, result.Items[0].IssueOwnerNames);
    }

    [Fact]
    public void SearchByIssue_沒有問題負責人規則時回空清單()
    {
        var host = AddHost("HOST-A");
        AddRecord(host, Yesterday, "高", issues: new[] { DiskIssue() });

        var result = _service.SearchByIssue(new RecordSearchRequest());

        Assert.Empty(result.Items[0].IssueOwnerNames);
    }

    // ── 機房級基準線與 fleet 首見（回饋十九輪批次G1/G4）─────────────────────────

    [Fact]
    public void SearchByIssue_基準線與偏離倍數()
    {
        var to = new DateTime(2026, 8, 10);
        var a = AddHost("HOST-A");
        var b = AddHost("HOST-B");
        // 基準期兩個出現日各 1 台，第三個出現日（查詢當天）2 台
        AddRecord(a, to.AddDays(-25), "高", issues: new[] { DiskIssue() });
        AddRecord(a, to.AddDays(-15), "高", issues: new[] { DiskIssue() });
        AddRecord(a, to, "高", issues: new[] { DiskIssue() });
        AddRecord(b, to, "高", issues: new[] { DiskIssue() });

        var result = _service.SearchByIssue(new RecordSearchRequest { From = to, To = to });

        var group = Assert.Single(result.Items);
        Assert.Equal(3, group.BaselineOccurrenceDays);
        Assert.Equal(1, group.BaselineMedianHostCount);
        Assert.Equal(2, group.BaselineLatestHostCount);
        Assert.Equal(2.0, group.BaselineDeviationMultiplier);
    }

    [Fact]
    public void SearchByIssue_機房首見不受查詢期間截斷()
    {
        var oldDate = new DateTime(2026, 1, 1);
        var recentDate = new DateTime(2026, 8, 1);
        var host = AddHost("HOST-A");
        AddRecord(host, oldDate, "高", issues: new[] { DiskIssue() });
        AddRecord(host, recentDate, "高", issues: new[] { DiskIssue() });

        var result = _service.SearchByIssue(new RecordSearchRequest { From = recentDate, To = recentDate });

        var group = Assert.Single(result.Items);
        Assert.Equal("2026-08-01", group.FirstSeen);
        Assert.Equal("2026-01-01", group.FleetFirstSeen);
    }

    [Fact]
    public void SearchByIssue_處理概況三態彙總()
    {
        var processingHost = AddHost("HOST-PROCESSING");
        var resolvedHost = AddHost("HOST-RESOLVED");
        var unhandledHost = AddHost("HOST-UNHANDLED");
        var handler = _users.Upsert(new WebUser { Account = "DOMAIN\\h", DisplayName = "小陳" });
        var issue = DiskIssue();

        AddRecord(processingHost, Yesterday, "高", issues: new[] { issue });
        _caseStore.Save(new IssueCase
        {
            CaseId = "case-1", HostName = processingHost.HostName, IssueKey = IssueSignatureKey.For(issue),
            IssueLabel = "disk 153", Status = IssueHandlingStatuses.InProgress, HandlerId = handler.UserId,
            FirstLinkedDate = Yesterday, LastLinkedDate = Yesterday,
            CreatedAt = DateTime.Now, CreatedByAccount = "a", UpdatedAt = DateTime.Now
        });

        AddRecord(resolvedHost, Yesterday, "高", issues: new[] { issue });
        _issueHandlingStore.Save(new IssueHandling
        {
            HostName = resolvedHost.HostName, Date = Yesterday, IssueKey = IssueSignatureKey.For(issue),
            Status = IssueHandlingStatuses.Resolved, UpdatedAt = DateTime.Now
        });

        AddRecord(unhandledHost, Yesterday, "高", issues: new[] { issue });   // 從未標記過

        var result = _service.SearchByIssue(new RecordSearchRequest());

        var group = Assert.Single(result.Items);
        Assert.Equal(3, group.HostCount);
        Assert.Contains("1 台未處理", group.HandlingSummary);
        Assert.Contains("1 台處理中", group.HandlingSummary);
        Assert.Contains("1 台已處理", group.HandlingSummary);
        var groupHandler = Assert.Single(group.Handlers);
        Assert.Equal("小陳", groupHandler.DisplayName);
        Assert.Equal(handler.UserId, groupHandler.HandlerId);   // 前端靠 Id 把姓名連到工作頁
        // docs/archive/FEEDBACK-8-PLAN.md #6：帳號素材供前端組「顯示名稱(帳號)」
        Assert.Equal("DOMAIN\\h", groupHandler.Account);
    }

    /// <summary>問題層級的 escalated（無法處理，回饋十八輪批次G）在依問題視角要算「處理中」，
    /// 不是已處理也不是未處理——體檢輪修正：原本的三態分類鏈沒有涵蓋這個新狀態，
    /// 落到嚴重度後備分支被誤算成已處理或未處理。</summary>
    [Fact]
    public void SearchByIssue_問題層級Escalated算處理中()
    {
        var host = AddHost("HOST-A");
        var issue = DiskIssue();
        AddRecord(host, Yesterday, "高", issues: new[] { issue });
        _issueHandlingStore.Save(new IssueHandling
        {
            HostName = host.HostName, Date = Yesterday, IssueKey = IssueSignatureKey.For(issue),
            Status = IssueHandlingStatuses.Escalated, Note = "需要外部廠商", UpdatedAt = DateTime.Now
        });

        var result = _service.SearchByIssue(new RecordSearchRequest());

        var group = Assert.Single(result.Items);
        Assert.Contains("1 台處理中", group.HandlingSummary);
        Assert.Equal(HandlingStatuses.InProgress, group.GroupStatus);
    }

    [Fact]
    public void SearchByIssue_未指派過濾_只留處理人清單為空的問題()
    {
        // §10：未指派＝這個問題沒有任何主機被指派（Handlers 為空）
        var assignedHost = AddHost("HOST-ASSIGNED");
        var unassignedHost = AddHost("HOST-UNASSIGNED");
        var handler = _users.Upsert(new WebUser { Account = "DOMAIN\\h", DisplayName = "小陳" });
        var assignedIssue = new LogIssueSignature
        {
            LogName = "System", Source = "disk", EventId = 153,
            EntryType = LogForesight.Core.Models.LogEntryType.Error, Severity = IssueSeverity.High
        };
        var unassignedIssue = new LogIssueSignature
        {
            LogName = "System", Source = "Ntfs", EventId = 55,
            EntryType = LogForesight.Core.Models.LogEntryType.Error, Severity = IssueSeverity.High
        };

        AddRecord(assignedHost, Yesterday, "高", issues: new[] { assignedIssue });
        _caseStore.Save(new IssueCase
        {
            CaseId = "case-1", HostName = assignedHost.HostName, IssueKey = IssueSignatureKey.For(assignedIssue),
            IssueLabel = "disk 153", Status = IssueHandlingStatuses.InProgress, HandlerId = handler.UserId,
            FirstLinkedDate = Yesterday, LastLinkedDate = Yesterday,
            CreatedAt = DateTime.Now, CreatedByAccount = "a", UpdatedAt = DateTime.Now
        });
        AddRecord(unassignedHost, Yesterday, "高", issues: new[] { unassignedIssue });

        var all = _service.SearchByIssue(new RecordSearchRequest());
        Assert.Equal(2, all.Items.Count);

        var unassignedOnly = _service.SearchByIssue(new RecordSearchRequest { Unassigned = true });
        var group = Assert.Single(unassignedOnly.Items);
        Assert.Equal("Ntfs", group.Source);
        Assert.Empty(group.Handlers);
    }

    [Fact]
    public void SearchByIssue_處理概況三態篩選_只留符合狀態的問題()
    {
        // §10：by-issue 支援 statuses（群組層級 GroupStatus 三態）
        var openHost = AddHost("HOST-OPEN");
        var resolvedHost = AddHost("HOST-RES");
        var openIssue = new LogIssueSignature
        {
            LogName = "System", Source = "disk", EventId = 153,
            EntryType = LogForesight.Core.Models.LogEntryType.Error, Severity = IssueSeverity.High
        };
        var resolvedIssue = new LogIssueSignature
        {
            LogName = "System", Source = "Ntfs", EventId = 55,
            EntryType = LogForesight.Core.Models.LogEntryType.Error, Severity = IssueSeverity.High
        };
        AddRecord(openHost, Yesterday, "高", issues: new[] { openIssue });   // 從未標記＝未處理
        AddRecord(resolvedHost, Yesterday, "高", issues: new[] { resolvedIssue });
        _issueHandlingStore.Save(new IssueHandling
        {
            HostName = resolvedHost.HostName, Date = Yesterday, IssueKey = IssueSignatureKey.For(resolvedIssue),
            Status = IssueHandlingStatuses.Resolved, UpdatedAt = DateTime.Now
        });

        var openOnly = _service.SearchByIssue(new RecordSearchRequest { Statuses = new() { "open" } });
        var group = Assert.Single(openOnly.Items);
        Assert.Equal("disk", group.Source);
        Assert.Equal("open", group.GroupStatus);
    }

    [Fact]
    public void SearchByIssue_已交辦主機數_只計進行中交辦單成員主機數()
    {
        var a = AddHost("HOST-A");
        var b = AddHost("HOST-B");
        var c = AddHost("HOST-C");
        var d = AddHost("HOST-D");

        var disk = DiskIssue();
        AddRecord(a, Yesterday, "高", issues: new[] { disk });
        AddRecord(b, Yesterday, "高", issues: new[] { disk });
        AddRecord(c, Yesterday, "高", issues: new[] { disk });

        var net = new LogIssueSignature
        {
            LogName = "System", Source = "Network", EventId = 99,
            EntryType = LogForesight.Core.Models.LogEntryType.Error, Severity = IssueSeverity.Medium
        };
        AddRecord(d, Yesterday, "中", issues: new[] { net });

        var order = new WorkOrder
        {
            SourceName = "disk",
            EventId = 153,
            IssueLabel = "disk 153",
            HandlerId = 1,
            Origin = WorkOrderOrigins.Manual,
            ScopeKind = WorkOrderScopes.Hosts,
            CreatedAt = DateTime.Now
        };
        var orderId = _workOrders.Insert(order);

        _caseStore.Save(new IssueCase
        {
            CaseId = "case-a",
            HostName = a.HostName,
            IssueKey = IssueSignatureKey.For(disk),
            IssueLabel = "disk 153",
            Status = IssueHandlingStatuses.InProgress,
            HandlerId = 1,
            WorkOrderId = orderId,
            CreatedAt = Yesterday,
            UpdatedAt = Yesterday
        });
        _caseStore.Save(new IssueCase
        {
            CaseId = "case-b",
            HostName = b.HostName,
            IssueKey = IssueSignatureKey.For(disk),
            IssueLabel = "disk 153",
            Status = IssueHandlingStatuses.InProgress,
            HandlerId = 1,
            WorkOrderId = orderId,
            CreatedAt = Yesterday,
            UpdatedAt = Yesterday
        });

        var result = _service.SearchByIssue(new RecordSearchRequest());

        var diskGroup = Assert.Single(result.Items, i => i.Source == "disk" && i.EventId == 153);
        Assert.Equal(3, diskGroup.HostCount);
        Assert.Equal(2, diskGroup.AssignedHostCount);

        var netGroup = Assert.Single(result.Items, i => i.Source == "Network" && i.EventId == 99);
        Assert.Equal(1, netGroup.HostCount);
        Assert.Equal(0, netGroup.AssignedHostCount);
    }

    /// <summary>以指定可見範圍組裝的服務（其餘與建構子同一套 store）</summary>
    private RecordQueryServiceFacade ServiceWithVisibility(IVisibilityService visibility) =>
        new(
            repository: new RecordRepository(_recordStore, _hosts, visibility, _severityVisibility),
            reports: new NullReportReader(),
            hosts: _hosts,
            users: _users,
            hostGroups: new FakeHostGroupStore(),
            visibility: visibility,
            handlings: _handlingStore,
            issueHandlings: _issueHandlingStore,
            cases: _caseStore,
            noiseMarks: new FakeNoiseMarkStore(),
            rules: new FakeRuleStore(),
            currentUser: FakeCurrentUser.WithCapabilities(),
            settings: _settingsStore,
            aggregates: new EfIssueAggregateQuery(_fixture.NewContext, _hosts),
            statusResolver: new OccurrenceStatusResolver(_hosts, _issueHandlingStore, _caseStore, _settingsStore),
            issueOwners: _issueOwners,
            settingsService: _severityVisibility);

    /// <summary>進行中且已屬於交辦單的案件</summary>
    private void AssignedCase(WebHost host, LogIssueSignature issue, long workOrderId) =>
        _caseStore.Save(new IssueCase
        {
            CaseId = $"case-{host.HostName}",
            HostName = host.HostName,
            IssueKey = IssueSignatureKey.For(issue),
            IssueLabel = "disk 153",
            Status = IssueHandlingStatuses.InProgress,
            HandlerId = 1,
            WorkOrderId = workOrderId,
            CreatedAt = Yesterday,
            UpdatedAt = Yesterday
        });

    private long DiskOrder() => _workOrders.Insert(new WorkOrder
    {
        SourceName = "disk", EventId = 153, IssueLabel = "disk 153", HandlerId = 1,
        Origin = WorkOrderOrigins.Manual, ScopeKind = WorkOrderScopes.Hosts, CreatedAt = DateTime.Now
    });

    [Fact]
    public void 指定的群組底下沒有主機_四個視角都回零筆_不指定回全部_聯集不退()
    {
        // 「指定了卻一台都對不到」與「沒指定」是兩回事：前者要零筆，不能當成不限而列出全部可見主機
        var a = AddHost("HOST-A");
        var b = AddHost("HOST-B");
        a.GroupIds = new List<long> { 10 };
        _hosts.Upsert(a);
        AddRecord(a, Yesterday, "高", issues: new[] { DiskIssue() });
        AddRecord(b, Yesterday, "高", issues: new[] { DiskIssue() });

        var emptyGroup = new RecordSearchRequest { GroupIds = new List<long> { 99 } };
        Assert.Equal(0, _service.Search(emptyGroup).Total);
        Assert.Equal(0, _service.SearchByHost(emptyGroup).Total);
        Assert.Equal(0, _service.SearchByDate(emptyGroup).Total);
        Assert.Equal(0, _service.SearchByIssue(emptyGroup).Total);

        // 邊界另一側：不指定任何主機或群組＝全部
        Assert.Equal(2, _service.Search(new RecordSearchRequest()).Total);
        Assert.Equal(2, _service.SearchByHost(new RecordSearchRequest()).Total);

        // 群組＋額外勾一台不在群組內的主機＝聯集
        var union = new RecordSearchRequest { GroupIds = new List<long> { 10 }, HostIds = new List<long> { b.HostId } };
        Assert.Equal(2, _service.Search(union).Total);
        Assert.Equal(1, _service.Search(new RecordSearchRequest { GroupIds = new List<long> { 10 } }).Total);
    }

    /// <summary>
    /// 受限可見範圍下的「依主機」視角：只列授權的主機，且高風險日數只算它自己的紀錄。
    /// 用 <see cref="ScopedVisibility"/>（不是 <see cref="AlwaysVisibleService"/>）；另一台主機的紀錄刻意較多，漏套範圍時數字會偏大。
    /// </summary>
    [Fact]
    public void SearchByHost_受限可見範圍_只列授權的主機()
    {
        var allowed = AddHost("HOST-ALLOWED");
        var hidden = AddHost("HOST-HIDDEN");
        AddRecord(allowed, Yesterday, "高");
        AddRecord(hidden, Yesterday, "高");
        AddRecord(hidden, Yesterday.AddDays(-1), "高");

        // 對照組：不限範圍時兩台都列（證明資料與判準比得到東西）
        Assert.Equal(2, _service.SearchByHost(new RecordSearchRequest()).Total);

        var result = ServiceWithVisibility(new ScopedVisibility(allowed.HostId)).SearchByHost(new RecordSearchRequest());

        Assert.Equal(1, result.Total);
        var item = Assert.Single(result.Items);
        Assert.Equal("HOST-ALLOWED", item.HostName);
        Assert.Equal(1, item.HighRiskDays);
    }

    /// <summary>受限可見範圍下的「依日期」視角：每天的主機數只算授權的主機，只有未授權主機有紀錄的日子不出現</summary>
    [Fact]
    public void SearchByDate_受限可見範圍_主機數只算授權的主機()
    {
        var allowed = AddHost("HOST-ALLOWED");
        var hidden = AddHost("HOST-HIDDEN");
        AddRecord(allowed, Yesterday, "高");
        AddRecord(hidden, Yesterday, "高");
        AddRecord(hidden, Yesterday.AddDays(-1), "高");   // 只有未授權主機有紀錄的日子

        // 對照組：不限範圍時兩天都在、昨天有 2 台
        var all = _service.SearchByDate(new RecordSearchRequest());
        Assert.Equal(2, all.Total);
        Assert.Equal(2, all.Items.Single(i => DateTime.Parse(i.Date) == Yesterday).HostCount);

        var result = ServiceWithVisibility(new ScopedVisibility(allowed.HostId)).SearchByDate(new RecordSearchRequest());

        Assert.Equal(1, result.Total);
        var item = Assert.Single(result.Items);
        Assert.Equal(Yesterday, DateTime.Parse(item.Date));
        Assert.Equal(1, item.HostCount);
    }

    [Fact]
    public void 已交辦_只數檢視者範圍內的主機()
    {
        var a = AddHost("HOST-A");
        var b = AddHost("HOST-B");
        var c = AddHost("HOST-C");
        var disk = DiskIssue();
        var orderId = DiskOrder();
        foreach (var host in new[] { a, b, c })
        {
            AddRecord(host, Yesterday, "高", issues: new[] { disk });
            AssignedCase(host, disk, orderId);
        }

        var result = ServiceWithVisibility(new ScopedVisibility(a.HostId)).SearchByIssue(new RecordSearchRequest());

        var group = Assert.Single(result.Items);
        Assert.Equal(1, group.HostCount);
        Assert.Equal(1, group.AssignedHostCount);
    }

    [Fact]
    public void 已交辦_期間外的主機不計()
    {
        var inside = AddHost("HOST-IN");
        var outside = AddHost("HOST-OUT");
        var disk = DiskIssue();
        var orderId = DiskOrder();
        AddRecord(inside, Yesterday, "高", issues: new[] { disk });
        AddRecord(outside, Yesterday.AddDays(-10), "高", issues: new[] { disk });
        AssignedCase(inside, disk, orderId);
        AssignedCase(outside, disk, orderId);

        var result = _service.SearchByIssue(new RecordSearchRequest { From = Yesterday, To = Yesterday });

        var group = Assert.Single(result.Items);
        Assert.Equal(1, group.HostCount);
        Assert.Equal(1, group.AssignedHostCount);
    }

    [Fact]
    public void Search_未指派過濾_只留無有效處理人的風險日()
    {
        // §5/§10：明細視角未指派＝日層級無處理人且無案件涵蓋
        var assignedHost = AddHost("HOST-ASSIGNED");
        var unassignedHost = AddHost("HOST-UNASSIGNED");
        var handler = _users.Upsert(new WebUser { Account = "DOMAIN\\h", DisplayName = "小陳" });
        var issue = DiskIssue();

        AddRecord(assignedHost, Yesterday, "高", issues: new[] { issue });
        _handlingStore.Save(new RecordHandling
        {
            HostName = assignedHost.HostName, Date = Yesterday,
            Status = HandlingStatuses.InProgress, HandlerId = handler.UserId, UpdatedAt = DateTime.Now
        });
        AddRecord(unassignedHost, Yesterday, "高", issues: new[] { issue });

        var all = _service.Search(new RecordSearchRequest());
        Assert.Equal(2, all.Items.Count);

        var unassignedOnly = _service.Search(new RecordSearchRequest { Unassigned = true });
        var item = Assert.Single(unassignedOnly.Items);
        Assert.Equal("HOST-UNASSIGNED", item.HostName);
        Assert.Null(item.HandlerId);
    }

    /// <summary>
    /// docs/archive/FEEDBACK-8-PLAN.md #4：依問題視角的處理概況——觀察中（未到期）算處理中，
    /// 觀察到期算未處理（問題仍在發生，不是「有結論」）。
    /// </summary>
    [Fact]
    public void SearchByIssue_觀察中未到期算處理中_到期算未處理()
    {
        var observingHost = AddHost("HOST-OBSERVING");
        var expiredHost = AddHost("HOST-EXPIRED");
        var issue = DiskIssue();

        AddRecord(observingHost, Yesterday, "高", issues: new[] { issue });
        _issueHandlingStore.Save(new IssueHandling
        {
            HostName = observingHost.HostName, Date = Yesterday, IssueKey = IssueSignatureKey.For(issue),
            Status = IssueHandlingStatuses.Observing, DueDate = Yesterday.AddDays(7), UpdatedAt = DateTime.Now
        });

        AddRecord(expiredHost, Yesterday, "高", issues: new[] { issue });
        _issueHandlingStore.Save(new IssueHandling
        {
            HostName = expiredHost.HostName, Date = Yesterday, IssueKey = IssueSignatureKey.For(issue),
            Status = IssueHandlingStatuses.Observing, DueDate = Yesterday.AddDays(-1), UpdatedAt = DateTime.Now
        });

        var result = _service.SearchByIssue(new RecordSearchRequest());

        var group = Assert.Single(result.Items);
        Assert.Contains("1 台處理中", group.HandlingSummary);
        Assert.Contains("1 台未處理", group.HandlingSummary);
    }

    /// <summary>
    /// docs/archive/FEEDBACK-8-PLAN.md #5：依問題視角的 chips 篩的是**問題嚴重度**——
    /// 高風險日裡本來就可能同時有低嚴重度的問題（規則命中不代表整批問題都同一嚴重度），
    /// 勾「高＋中」時不該出現低嚴重度的問題組。
    /// </summary>
    // ── 靜音數套用與主清單相同的後段篩選（回饋第 47 輪 G-2a）──────────────────

    /// <summary>
    /// 依問題視角改接假聚合查詢：主清單有一個未靜音問題 net/99（Security、高）；
    /// 目前靜音中兩個問題 disk/153（Storage、高）與 cron/7（Service、低）。
    /// </summary>
    private RecordQueryServiceFacade ServiceWithMutedIssues()
    {
        var aggregates = new FakeIssueAggregateQuery
        {
            Result = new List<IssueAggregate>
            {
                new()
                {
                    Source = "net", EventId = 99, Category = IssueCategory.Security.ToString(),
                    MaxSeverityRank = (int)IssueSeverity.High, HostCount = 1, DayCount = 1, ActiveDays = 1,
                    FirstSeen = Yesterday, LastSeen = Yesterday, TotalCount = 1
                }
            },
            MutedIssuesResult = new List<MutedIssueSummary>
            {
                new("Disk", 153, IssueCategory.Storage.ToString(), (int)IssueSeverity.High),
                new("cron", 7, IssueCategory.Service.ToString(), (int)IssueSeverity.Low)
            }
        };
        var visibility = new AlwaysVisibleService(_hosts);
        return new RecordQueryServiceFacade(
            repository: new RecordRepository(_recordStore, _hosts, visibility, _severityVisibility),
            reports: new NullReportReader(),
            hosts: _hosts,
            users: _users,
            hostGroups: new FakeHostGroupStore(),
            visibility: visibility,
            handlings: _handlingStore,
            issueHandlings: _issueHandlingStore,
            cases: _caseStore,
            noiseMarks: new FakeNoiseMarkStore(),
            rules: new FakeRuleStore(),
            currentUser: FakeCurrentUser.WithCapabilities(),
            settings: _settingsStore,
            aggregates: aggregates,
            statusResolver: new OccurrenceStatusResolver(_hosts, _issueHandlingStore, _caseStore, _settingsStore),
            issueOwners: _issueOwners,
            settingsService: _severityVisibility);
    }

    [Fact]
    public void 依問題_篩來源與事件時靜音數只算符合的問題()
    {
        AddHost("HOST-A");
        var service = ServiceWithMutedIssues();

        Assert.Equal(2, service.SearchByIssue(new RecordSearchRequest()).MutedIssueCount);
        // 來源大小寫不分（與主清單同一個比對）
        Assert.Equal(1, service.SearchByIssue(new RecordSearchRequest { Source = "disk", EventId = 153 }).MutedIssueCount);
        Assert.Equal(1, service.SearchByIssue(new RecordSearchRequest { EventId = 7 }).MutedIssueCount);

        var unmuted = service.SearchByIssue(new RecordSearchRequest { Source = "net", EventId = 99 });
        Assert.Equal(0, unmuted.MutedIssueCount);
        Assert.Single(unmuted.Items);
    }

    [Fact]
    public void 依問題_篩類別與嚴重度時靜音數同樣套用()
    {
        AddHost("HOST-A");
        var service = ServiceWithMutedIssues();

        Assert.Equal(1, service.SearchByIssue(new RecordSearchRequest { Categories = new List<string> { "storage" } }).MutedIssueCount);
        var low = service.SearchByIssue(new RecordSearchRequest { RiskLevels = new List<string> { RiskLevels.Low } });
        Assert.Equal(1, low.MutedIssueCount);
        Assert.Empty(low.Items);
        // 嚴重度門檻：只有 disk/153（高）達到
        Assert.Equal(1, service.SearchByIssue(new RecordSearchRequest { Severity = "High" }).MutedIssueCount);
    }

    [Fact]
    public void SearchByIssue_高風險日內的低嚴重度問題_預設高中篩選下不出現_勾低後出現()
    {
        var host = AddHost("HOST-A");
        var lowIssue = new LogIssueSignature
        {
            LogName = "System", Source = "noisy", EventId = 111,
            EntryType = LogForesight.Core.Models.LogEntryType.Information, Severity = IssueSeverity.Low
        };
        AddRecord(host, Yesterday, "高", issues: new[] { lowIssue });

        var filtered = _service.SearchByIssue(new RecordSearchRequest { RiskLevels = new List<string> { "高", "中" } });
        Assert.Empty(filtered.Items);

        var withLow = _service.SearchByIssue(new RecordSearchRequest { RiskLevels = new List<string> { "高", "中", "低" } });
        Assert.Single(withLow.Items);

        var unfiltered = _service.SearchByIssue(new RecordSearchRequest());
        Assert.Single(unfiltered.Items);
    }

    /// <summary>
    /// 回饋十三輪新增項1：BuildFilter 的 Categories 是記錄層過濾（record.TopIssues 任一簽章屬選中
    /// 類別即整筆記錄通過，見 RecordFilterMatcher），但依問題視角把記錄的全部簽章都攤開分組——
    /// 修正前，篩「安全」時同一天裡的「其他」類問題（因為同記錄有安全類簽章而讓記錄通過過濾）
    /// 仍會混入清單。與上面嚴重度過濾（RiskLevels）同一種漏法，修法也相同：疊加問題層過濾。
    /// </summary>
    [Fact]
    public void SearchByIssue_篩安全類型_其他類型問題不應出現()
    {
        var host = AddHost("HOST-A");
        AddRecord(host, Yesterday, "高", issues: new[]
        {
            Issue("security", 4625, IssueSeverity.High, IssueCategory.Security),
            Issue("other", 9999, IssueSeverity.Medium, IssueCategory.Other)
        });

        var filtered = _service.SearchByIssue(new RecordSearchRequest { Categories = new List<string> { "Security" } });

        var group = Assert.Single(filtered.Items);
        Assert.Equal("Security", group.Category);
    }

    [Fact]
    public void SearchByIssue_依主機數排序()
    {
        var issueA = DiskIssue();
        AddRecord(AddHost("HOST-A1"), Yesterday, "高", issues: new[] { issueA });
        AddRecord(AddHost("HOST-A2"), Yesterday, "高", issues: new[] { issueA });

        var issueB = new LogIssueSignature
        {
            LogName = "Application", Source = "other", EventId = 999,
            EntryType = LogForesight.Core.Models.LogEntryType.Warning, Severity = IssueSeverity.High
        };
        AddRecord(AddHost("HOST-B1"), Yesterday, "高", issues: new[] { issueB });

        var result = _service.SearchByIssue(new RecordSearchRequest { SortKey = "hostCount", Ascending = true });

        Assert.Equal("other", result.Items[0].Source);   // 1 台，排最前（升冪）
        Assert.Equal("disk", result.Items[1].Source);    // 2 台
    }


    // ── ClusterSignatures（回饋十九輪批次E6：改走 Aggregate 子集）──────────────────

    [Fact]
    public void ClusterSignatures_只保留跨主機的問題()
    {
        var a = AddHost("HOST-A");
        var b = AddHost("HOST-B");
        var shared = DiskIssue();
        var soloIssue = Issue("app", 999, IssueSeverity.Medium, IssueCategory.Resource);
        AddRecord(a, Yesterday, "高", issues: new[] { shared });
        AddRecord(b, Yesterday, "高", issues: new[] { shared });
        AddRecord(a, Yesterday.AddDays(-1), "中", issues: new[] { soloIssue });   // 單機問題

        var clusters = _service.ClusterSignatures(new RecordSearchRequest());

        var cluster = Assert.Single(clusters);
        Assert.Equal("disk", cluster.Source);
        Assert.Equal(153, cluster.EventId);
        Assert.Equal(2, cluster.HostCount);
    }

    [Fact]
    public void ClusterSignatures_總次數超過整數上限時夾在上限而不是回繞成負數()
    {
        var a = AddHost("HOST-A");
        var b = AddHost("HOST-B");
        var huge = new LogIssueSignature
        {
            LogName = "System", Source = "disk", EventId = 153, Severity = IssueSeverity.High,
            Category = IssueCategory.Resource, Count = int.MaxValue
        };
        AddRecord(a, Yesterday, "高", issues: new[] { huge });
        AddRecord(b, Yesterday, "高", issues: new[] { huge });

        var cluster = Assert.Single(_service.ClusterSignatures(new RecordSearchRequest()));

        Assert.Equal(int.MaxValue, cluster.TotalCount);
    }

    [Fact]
    public void ClusterSignatures_總次數在整數範圍內時原值回傳()
    {
        var a = AddHost("HOST-A");
        var b = AddHost("HOST-B");
        AddRecord(a, Yesterday, "高", issues: new[] { Issue("disk", 153, IssueSeverity.High, IssueCategory.Resource) });
        AddRecord(b, Yesterday, "高", issues: new[] { Issue("disk", 153, IssueSeverity.High, IssueCategory.Resource) });

        var cluster = Assert.Single(_service.ClusterSignatures(new RecordSearchRequest()));

        Assert.Equal(2, cluster.TotalCount);
    }

    [Fact]
    public void ClusterSignatures_與主清單共用後段篩選_來源與事件都套用()
    {
        var a = AddHost("HOST-A");
        var b = AddHost("HOST-B");
        foreach (var host in new[] { a, b })
            AddRecord(host, Yesterday, "高", issues: new[]
            {
                Issue("disk", 153, IssueSeverity.High, IssueCategory.Resource),
                Issue("app", 999, IssueSeverity.High, IssueCategory.Resource)
            });

        var onlyDisk = _service.ClusterSignatures(new RecordSearchRequest { Source = "disk" });
        var onlyEvent = _service.ClusterSignatures(new RecordSearchRequest { EventId = 999 });

        Assert.Equal("disk", Assert.Single(onlyDisk).Source);
        Assert.Equal(999, Assert.Single(onlyEvent).EventId);
    }

    [Fact]
    public void ClusterSignatures_依主機數排序_取前五()
    {
        var issues = Enumerable.Range(0, 6)
            .Select(i => Issue($"src{i}", 100 + i, IssueSeverity.High, IssueCategory.Other))
            .ToList();

        // 第 0 個問題影響 3 台，其餘各影響 2 台——第 0 個應該排最前面
        var hosts = Enumerable.Range(0, 3).Select(i => AddHost($"HOST-{i}")).ToList();
        foreach (var host in hosts) AddRecord(host, Yesterday, "高", issues: new[] { issues[0] });
        for (var i = 1; i < issues.Count; i++)
        {
            AddRecord(hosts[0], Yesterday, "高", issues: new[] { issues[i] });
            AddRecord(hosts[1], Yesterday, "高", issues: new[] { issues[i] });
        }

        var clusters = _service.ClusterSignatures(new RecordSearchRequest());

        Assert.Equal(5, clusters.Count);   // 6 個跨主機問題只取前 5
        Assert.Equal("src0", clusters[0].Source);
        Assert.Equal(3, clusters[0].HostCount);
        Assert.All(clusters.Skip(1), c => Assert.Equal(2, c.HostCount));
    }

    [Fact]
    public void ClusterSignatures_套用風險類型過濾()
    {
        var a = AddHost("HOST-A");
        var b = AddHost("HOST-B");
        var storage = DiskIssue();
        var security = Issue("Defender", 1116, IssueSeverity.High, IssueCategory.Security);
        AddRecord(a, Yesterday, "高", issues: new[] { storage });
        AddRecord(b, Yesterday, "高", issues: new[] { storage });
        AddRecord(a, Yesterday.AddDays(-1), "高", issues: new[] { security });
        AddRecord(b, Yesterday.AddDays(-1), "高", issues: new[] { security });

        var clusters = _service.ClusterSignatures(new RecordSearchRequest { Categories = new List<string> { "Security" } });

        var cluster = Assert.Single(clusters);
        Assert.Equal("Defender", cluster.Source);
    }

    [Fact]
    public void SearchByIssue_同一主機命中多個問題_去重主機總數不重複計算()
    {
        var a = AddHost("HOST-A");
        var b = AddHost("HOST-B");

        var issue1 = Issue("disk", 153, IssueSeverity.High, IssueCategory.Storage);
        var issue2 = Issue("Ntfs", 55, IssueSeverity.High, IssueCategory.Storage);

        // HOST-A 同時命中 issue1 與 issue2；HOST-B 只命中 issue1
        AddRecord(a, Yesterday, "高", issues: new[] { issue1, issue2 });
        AddRecord(b, Yesterday, "高", issues: new[] { issue1 });

        var result = _service.SearchByIssue(new RecordSearchRequest());

        Assert.Equal(2, result.Items.Count);
        // 各問題各自的主機數：issue1 有 2 台，issue2 有 1 台（加總 = 3）
        var g1 = result.Items.First(i => i.Source == "disk");
        var g2 = result.Items.First(i => i.Source == "Ntfs");
        Assert.Equal(2, g1.HostCount);
        Assert.Equal(1, g2.HostCount);

        // 跨問題去重後的主機總數為 2 台（HOST-A、HOST-B），不重複計算 HOST-A
        // ——各列 HostCount 加總是 3，去重後才是可以跟風險類型卡對照的數字
        Assert.Equal(2, result.DistinctHostCount);
    }

    /// <summary>
    /// 依問題端點的宣告回傳型別要是 <see cref="IssueSearchResultDto"/>：JSON 依宣告型別序列化，
    /// 寫成父型別 <c>PagedResult</c> 會把去重主機數與靜音未列出數静默吊掉，
    /// 而服務層測試（上一條）看不到——只有實際打 API 才發現。
    /// </summary>
    [Fact]
    public void 依問題端點_序列化後仍帶去重主機數與靜音未列出數()
    {
        var method = typeof(LogForesight.Web.Controllers.Api.RecordsController)
            .GetMethod(nameof(LogForesight.Web.Controllers.Api.RecordsController.ByIssue))!;
        var payloadType = method.ReturnType.GetGenericArguments()[0];
        Assert.Equal(typeof(IssueSearchResultDto), payloadType);

        var dto = new IssueSearchResultDto { DistinctHostCount = 7, MutedIssueCount = 3 };
        var json = System.Text.Json.JsonSerializer.Serialize(
            LogForesight.Web.Models.ApiResponse<object>.Ok(dto));
        Assert.Contains("distinctHostCount", json, System.StringComparison.OrdinalIgnoreCase);
        Assert.Contains("mutedIssueCount", json, System.StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SearchByIssue_命中規則帶得出白話說明_未命中為null()
    {
        var a = AddHost("HOST-A");
        var diskIssue = Issue("disk", 153, IssueSeverity.High, IssueCategory.Storage);
        var unknownIssue = Issue("CustomApp", 9999, IssueSeverity.High, IssueCategory.Other);

        AddRecord(a, Yesterday, "高", issues: new[] { diskIssue, unknownIssue });

        var result = _service.SearchByIssue(new RecordSearchRequest());

        var disk = result.Items.Single(i => i.Source == "disk" && i.EventId == 153);
        Assert.Equal("這台伺服器的硬碟出現讀寫錯誤，是硬碟即將故障最直接的警訊。", disk.PlainExplanation);

        var unknown = result.Items.Single(i => i.Source == "CustomApp" && i.EventId == 9999);
        Assert.Null(unknown.PlainExplanation);
    }

    // ── 回饋二十六輪 E3：Linux 問題的白話說明與分類取最近一天 ──────────────────

    [Fact]
    public void SearchByIssue_Linux問題帶得出Linux規則的白話說明()
    {
        var a = AddHost("HOST-LINUX");
        // Linux 事件的 EventId 恆為 0、Source 是 program（SentinelEventMapper.MapLinux）
        var linuxIssue = Issue("chronyd", 0, IssueSeverity.Medium, IssueCategory.Config);

        AddRecord(a, Yesterday, "中", issues: new[] { linuxIssue });

        var result = _service.SearchByIssue(new RecordSearchRequest());

        var issue = result.Items.Single(i => i.Source == "chronyd");
        Assert.False(string.IsNullOrWhiteSpace(issue.PlainExplanation));
    }

    [Fact]
    public void SearchByIssue_同一program命中多條Linux規則時不給說明()
    {
        var a = AddHost("HOST-LINUX2");
        // sshd 同時對應「暴力破解」與「登入成功」兩條規則，聚合層沒有訊息內容可判斷是哪一種
        var sshIssue = Issue("sshd", 0, IssueSeverity.High, IssueCategory.Security);

        AddRecord(a, Yesterday, "高", issues: new[] { sshIssue });

        var result = _service.SearchByIssue(new RecordSearchRequest());

        Assert.Null(result.Items.Single(i => i.Source == "sshd").PlainExplanation);
    }

    [Fact]
    public void SearchByIssue_分類取最近一天_不再黏在字典序最小的其他()
    {
        var a = AddHost("HOST-CAT");
        // 同一簽章：較早那天分析時沒命中規則（其他），最近一天已能正確分類為儲存裝置
        AddRecord(a, Yesterday.AddDays(-3), "高",
            issues: new[] { Issue("disk", 153, IssueSeverity.High, IssueCategory.Other) });
        AddRecord(a, Yesterday, "高",
            issues: new[] { Issue("disk", 153, IssueSeverity.High, IssueCategory.Storage) });

        var result = _service.SearchByIssue(new RecordSearchRequest());

        var disk = result.Items.Single(i => i.Source == "disk" && i.EventId == 153);
        Assert.Equal(IssueCategory.Storage.ToString(), disk.Category);
    }

    [Fact]
    public void SearchByIssue_處理概況三個整數與既有HandlingSummary字串一致()
    {
        var processingHost = AddHost("HOST-PROCESSING");
        var resolvedHost = AddHost("HOST-RESOLVED");
        var unhandledHost = AddHost("HOST-UNHANDLED");
        var handler = _users.Upsert(new WebUser { Account = "DOMAIN\\h", DisplayName = "小陳" });
        var issue = DiskIssue();

        AddRecord(processingHost, Yesterday, "高", issues: new[] { issue });
        _caseStore.Save(new IssueCase
        {
            CaseId = "case-1", HostName = processingHost.HostName, IssueKey = IssueSignatureKey.For(issue),
            IssueLabel = "disk 153", Status = IssueHandlingStatuses.InProgress, HandlerId = handler.UserId,
            FirstLinkedDate = Yesterday, LastLinkedDate = Yesterday,
            CreatedAt = DateTime.Now, CreatedByAccount = "a", UpdatedAt = DateTime.Now
        });

        AddRecord(resolvedHost, Yesterday, "高", issues: new[] { issue });
        _issueHandlingStore.Save(new IssueHandling
        {
            HostName = resolvedHost.HostName, Date = Yesterday, IssueKey = IssueSignatureKey.For(issue),
            Status = IssueHandlingStatuses.Resolved, UpdatedAt = DateTime.Now
        });

        AddRecord(unhandledHost, Yesterday, "高", issues: new[] { issue });

        var result = _service.SearchByIssue(new RecordSearchRequest());

        var group = Assert.Single(result.Items);
        Assert.Equal(1, group.UnhandledCount);
        Assert.Equal(1, group.InProgressCount);
        Assert.Equal(1, group.ResolvedCount);
        Assert.Equal("1 台未處理／1 台處理中／1 台已處理", group.HandlingSummary);
    }

    /// <summary>
    /// A14：處理概況把「預設不處理」分開算。預設不處理＝這台主機這個問題沒有任何標記（沒有案件、沒有逐日標記），
    /// 只因嚴重度不在「需處理」名單而被視為已處理；已處理＝有人標了結案類。兩者不合計。
    /// 邊界：同嚴重度（高）沒標記是未處理，不是預設不處理；低嚴重度被標了已處理仍是已處理。
    /// </summary>
    [Fact]
    public void SearchByIssue_處理概況把預設不處理與已處理分開算()
    {
        var marked = AddHost("HOST-MARKED");
        var defaultLow = AddHost("HOST-DEFAULT");
        var openHigh = AddHost("HOST-OPEN");
        var markedLow = AddHost("HOST-MARKED-LOW");
        var high = DiskIssue();
        var low = DiskIssue(IssueSeverity.Low);

        AddRecord(marked, Yesterday, "高", issues: new[] { high });
        _issueHandlingStore.Save(new IssueHandling
        {
            HostName = marked.HostName, Date = Yesterday, IssueKey = IssueSignatureKey.For(high),
            Status = IssueHandlingStatuses.Resolved, UpdatedAt = DateTime.Now
        });
        AddRecord(defaultLow, Yesterday, "高", issues: new[] { low });
        AddRecord(openHigh, Yesterday, "高", issues: new[] { high });
        AddRecord(markedLow, Yesterday, "高", issues: new[] { low });
        _issueHandlingStore.Save(new IssueHandling
        {
            HostName = markedLow.HostName, Date = Yesterday, IssueKey = IssueSignatureKey.For(low),
            Status = IssueHandlingStatuses.Resolved, UpdatedAt = DateTime.Now
        });

        var group = Assert.Single(_service.SearchByIssue(new RecordSearchRequest()).Items);

        Assert.Equal(1, group.UnhandledCount);
        Assert.Equal(2, group.ResolvedCount);          // 有標記的已處理（含低嚴重度被標已處理的那台）
        Assert.Equal(1, group.DefaultIgnoredCount);    // 沒有任何標記、只因嚴重度不在需處理名單
        Assert.Equal("1 台未處理／2 台已處理／1 台預設不處理", group.HandlingSummary);
    }

    /// <summary>
    /// 依問題視角的母體＝全站「日風險等級顯示」設定允許的主機日（WEB-SPEC §10）：
    /// 隱藏低風險日時，只出現在低風險日的問題查不到；高風險日上的問題不受影響。
    /// </summary>
    [Fact]
    public void SearchByIssue_全站隱藏低風險日_只出現在低風險日的問題不列入母體()
    {
        var host = AddHost("HOST-A");
        var onHighDay = new LogIssueSignature
        {
            LogName = "System", Source = "on-high", EventId = 101,
            EntryType = LogForesight.Core.Models.LogEntryType.Error, Severity = IssueSeverity.High
        };
        var onLowDay = new LogIssueSignature
        {
            LogName = "System", Source = "on-low", EventId = 102,
            EntryType = LogForesight.Core.Models.LogEntryType.Error, Severity = IssueSeverity.High
        };
        AddRecord(host, Yesterday, "高", issues: new[] { onHighDay });
        AddRecord(host, Yesterday.AddDays(-1), "低", issues: new[] { onLowDay });

        _severityVisibility.VisibleDayRiskLevels = new HashSet<string> { "高", "中" };

        var result = _service.SearchByIssue(new RecordSearchRequest());

        Assert.Single(result.Items);
        Assert.Equal("on-high", result.Items[0].Source);
    }

    /// <summary>
    /// 隱藏低風險**日**不可以連帶取消依問題視角的「低」篩選——那裡的 chip 是**問題嚴重度**。
    /// 勾「低」時，高風險日上的低嚴重度問題仍要查得到（儀表板風險類型卡下鑽的路徑）。
    /// </summary>
    [Fact]
    public void SearchByIssue_全站隱藏低風險日_勾低嚴重度仍查得到高風險日上的低嚴重度問題()
    {
        var host = AddHost("HOST-A");
        var lowSeverity = new LogIssueSignature
        {
            LogName = "System", Source = "noisy", EventId = 111,
            EntryType = LogForesight.Core.Models.LogEntryType.Information, Severity = IssueSeverity.Low
        };
        AddRecord(host, Yesterday, "高", issues: new[] { lowSeverity });

        _severityVisibility.VisibleDayRiskLevels = new HashSet<string> { "高", "中" };

        var withLow = _service.SearchByIssue(
            new RecordSearchRequest { RiskLevels = new List<string> { "高", "中", "低" } });
        Assert.Single(withLow.Items);

        var highMediumOnly = _service.SearchByIssue(
            new RecordSearchRequest { RiskLevels = new List<string> { "高", "中" } });
        Assert.Empty(highMediumOnly.Items);
    }
}

/// <summary>永遠回 null——Search 不會實際讀報告全文，這裡只是滿足建構式依賴</summary>
internal class NullReportReader : IReportReader
{
    public ReportContent? Read(HostKey host, DateTime date, string kind) => null;
    public bool Exists(HostKey host, DateTime date, string kind) => false;
}
