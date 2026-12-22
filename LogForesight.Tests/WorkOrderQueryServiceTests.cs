using System.Diagnostics;
using LogForesight.Core.Analysis;
using LogForesight.Core.Models;
using LogForesight.Web.Auth;
using LogForesight.Web.Models;
using LogForesight.Web.Models.Dto;
using LogForesight.Web.Controllers.Api;
using LogForesight.Web.Services;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 交辦單查詢服務（<see cref="WorkOrderQueryService"/>）：逐單授權、成員可見範圍過濾、清單篩選與分頁、
/// 計數、時間軸、未回覆天數。store 用記憶體替身；時間軸走真的 <see cref="WorkOrderCoordinator"/>。
/// </summary>
public class WorkOrderQueryServiceTests
{
    private const string Source = "disk";
    private const int EventId = 153;
    private static readonly string IssueKey = IssueSignatureKey.For("System", Source, EventId, LogEntryType.Error);
    private static readonly DateTime D2 = DateTime.Today.AddDays(-2);

    private readonly FakeHostStore _hosts = new();
    private readonly FakeHostGroupStore _hostGroups = new();
    private readonly FakeUserStore _users = new();
    private readonly FakeUserGroupStore _userGroups = new();
    private readonly FakeIssueCaseStore _cases = new();
    private readonly FakeIssueHandlingStore _issueHandlings = new();
    private readonly FakeHandlingStore _handlingLog = new();
    private readonly FakeAnalysisRecordQuery _records = new();
    private readonly TrackingWorkOrderStore _orders;
    private readonly FakeSystemSettingsStore _settings = new();
    private readonly WorkOrderCoordinator _coordinator;
    /// <summary>靜音排除來源：暫停相關測試於呼叫 Service() 前替換</summary>
    private FixedIssueExclusionSource _exclusionSource = new(IssueExclusion.None);

    private readonly WebUser _alice;
    private readonly WebUser _bob;
    private readonly WebUser _stranger;

    public WorkOrderQueryServiceTests()
    {
        _orders = new TrackingWorkOrderStore(new FakeWorkOrderStore(_cases));
        var caseCoordinator = new IssueCaseCoordinator(_cases, _issueHandlings, _handlingLog, _records, _hosts, new FakeIssueOwnerStore());
        _coordinator = new WorkOrderCoordinator(_orders, _cases, _issueHandlings, caseCoordinator, _handlingLog, _hosts);

        _alice = _users.Upsert(new WebUser { Account = "DOMAIN\\alice", DisplayName = "愛麗絲" });
        _bob = _users.Upsert(new WebUser { Account = "DOMAIN\\bob", DisplayName = "鮑伯" });
        _stranger = _users.Upsert(new WebUser { Account = "DOMAIN\\x", DisplayName = "路人" });
    }

    private WorkOrderQueryService Service(ICurrentUser user, params long[] visibleHostIds) => new(
        _orders, _cases, _users, _hosts, _hostGroups, new FakeRuleStore(), new ScopedVisibility(visibleHostIds), user,
        new UserDisplayNameService(_settings), _exclusionSource, _userGroups, _records);

    private static ICurrentUser As(long userId, params Capability[] caps) => FakeCurrentUser.ForUser(userId, caps);

    private sealed class TrackingWorkOrderStore : IWorkOrderStore
    {
        private readonly IWorkOrderStore _inner;
        public TrackingWorkOrderStore(IWorkOrderStore inner) => _inner = inner;
        public bool ThrowOnGetAllActive { get; set; }
        public List<long> GetActiveByHandlerCalls { get; } = new();
        public WorkOrder? Get(long workOrderId) => _inner.Get(workOrderId);
        public WorkOrder? GetActiveFor(long handlerId, string source, int eventId) => _inner.GetActiveFor(handlerId, source, eventId);
        public List<WorkOrder> GetActiveByIssue(string source, int eventId) => _inner.GetActiveByIssue(source, eventId);
        public List<WorkOrder> GetActiveByHandler(long handlerId)
        {
            GetActiveByHandlerCalls.Add(handlerId);
            return _inner.GetActiveByHandler(handlerId);
        }
        public List<WorkOrder> GetAllActive() => ThrowOnGetAllActive
            ? throw new InvalidOperationException("GetAllActive must not be used in this test.")
            : _inner.GetAllActive();
        public long Insert(WorkOrder order) => _inner.Insert(order);
        public void Save(WorkOrder order) => _inner.Save(order);
        public void MarkAdminSeen(long workOrderId, DateTime seenAt) => _inner.MarkAdminSeen(workOrderId, seenAt);
        public void SetContinuationStops(IReadOnlyCollection<ContinuationStopUpdate> updates) => _inner.SetContinuationStops(updates);
        public int CountUnreadReplies() => _inner.CountUnreadReplies();
        public int CountUnreadRepliesWithEscalated() => _inner.CountUnreadRepliesWithEscalated();
        public void AppendEvent(WorkOrderEvent evt) => _inner.AppendEvent(evt);
        public List<WorkOrderEvent> ListEvents(long workOrderId) => _inner.ListEvents(workOrderId);
        public Dictionary<long, WorkOrderMemberCounts> CountMembers(IReadOnlyCollection<long> workOrderIds, IReadOnlyCollection<string>? excludedHostKeys = null) => _inner.CountMembers(workOrderIds, excludedHostKeys);
        public WorkOrderPage QueryOrders(WorkOrderQuery q) => _inner.QueryOrders(q);
        public List<WorkOrderHandlerSummary> HandlerSummaries(IReadOnlyCollection<string> pausedKeys, IReadOnlyCollection<string>? excludedHostKeys = null) =>
            _inner.HandlerSummaries(pausedKeys, excludedHostKeys);
        public List<HandlerLoad> LoadBoard(IReadOnlyCollection<string>? excludedHostKeys = null) => _inner.LoadBoard(excludedHostKeys);
        public WorkOrderHandlerSummary HandlerSummary(long handlerId, IReadOnlyCollection<string> pausedKeys, IReadOnlyCollection<string>? excludedHostKeys = null) => _inner.HandlerSummary(handlerId, pausedKeys, excludedHostKeys);
        public List<long> FindActiveWithoutActiveMembers(int take) => _inner.FindActiveWithoutActiveMembers(take);
        public int PruneClosed(int retentionDays) => _inner.PruneClosed(retentionDays);
    }

    private long AddOrder(long handler, string source = Source, int eventId = EventId, DateTime? createdAt = null,
        DateTime? replied = null, DateTime? closed = null) =>
        _orders.Insert(new WorkOrder
        {
            SourceName = source, EventId = eventId, IssueLabel = $"{source} {eventId}", HandlerId = handler,
            Origin = WorkOrderOrigins.Manual, ScopeKind = WorkOrderScopes.Hosts, CreatedByAccount = "admin",
            CreatedAt = createdAt ?? DateTime.Today.AddHours(-1), LastReplyAt = replied, ClosedAt = closed
        });

    private IssueCase AddMember(long orderId, string host, string status, DateTime? due = null, DateTime? closed = null, bool pending = false)
    {
        if (_hosts.FindByName(host) == null) _hosts.Upsert(new WebHost { HostName = host });
        var c = new IssueCase
        {
            CaseId = $"{orderId}-{host}", HostName = host, IssueKey = IssueKey, IssueLabel = "disk 153", Status = status,
            HandlerId = _orders.Get(orderId)!.HandlerId, DueDate = due, FirstLinkedDate = D2, LastLinkedDate = D2,
            CreatedAt = D2, CreatedByAccount = "admin", UpdatedAt = D2, ClosedAt = closed, WorkOrderId = orderId,
            DaySyncPending = pending
        };
        _cases.Save(c);
        return c;
    }

    private IssueCase AddPrtgMember(long orderId, string host, string code, string sensor, DateTime? closed = null)
    {
        if (_hosts.FindByName(host) == null) _hosts.Upsert(new WebHost { HostName = host });
        var issueKey = IssueSignatureKey.For("PRTG", $"PRTG:{code}", 0, LogEntryType.Warning,
            $"prtg:{code}:{sensor}");
        var c = new IssueCase
        {
            CaseId = $"{orderId}-{host}-{code}-{sensor}", HostName = host, IssueKey = issueKey,
            IssueLabel = code, Status = IssueHandlingStatuses.InProgress,
            HandlerId = _orders.Get(orderId)!.HandlerId, FirstLinkedDate = D2, LastLinkedDate = D2,
            CreatedAt = D2, CreatedByAccount = "admin", UpdatedAt = D2, ClosedAt = closed,
            WorkOrderId = orderId
        };
        _cases.Save(c);
        return c;
    }

    private static List<long> Ids(WorkOrderListDto dto) => dto.Items.Select(i => i.WorkOrderId).ToList();

    // ── C12：頁碼為整數最大值回空頁（不擲例外、也不退回第一頁）──────────────────

    [Fact]
    public void C12_交辦清單頁碼為整數最大值_回空頁且總數照舊()
    {
        AddOrder(_alice.UserId);
        AddOrder(_bob.UserId);

        var dto = Service(As(1, Capability.Assign)).List(new WorkOrderListRequest { Page = int.MaxValue, PageSize = 50 });

        Assert.Empty(dto.Items);
        Assert.Equal(2, dto.Total);
    }

    [Fact]
    public void C12_交辦成員清單頁碼為整數最大值_回空頁且總數照舊()
    {
        var order = AddOrder(_alice.UserId);
        AddMember(order, "H1", IssueHandlingStatuses.InProgress);
        AddMember(order, "H2", IssueHandlingStatuses.InProgress);

        var dto = Service(As(1, Capability.Assign)).Members(order, "all", int.MaxValue, 50);

        Assert.Empty(dto.Items);
        Assert.Equal(2, dto.Total);
    }

    // ── 授權 ────────────────────────────────────────────────────────────────

    [Fact]
    public void 授權_Assign看得到任一單()
    {
        var id = AddOrder(_alice.UserId);
        var dto = Service(As(_stranger.UserId, Capability.Assign)).Get(id);
        Assert.Equal(id, dto.WorkOrderId);
        Assert.True(dto.ViewerCanAssign);
        Assert.False(dto.ViewerIsHandler);
    }

    [Fact]
    public void 授權_ViewAll看得到任一單()
    {
        var id = AddOrder(_alice.UserId);
        var svc = Service(As(_stranger.UserId, Capability.ViewAll, Capability.Handle));
        Assert.Equal(id, svc.Get(id).WorkOrderId);
        Assert.NotNull(svc.Timeline(id));
        Assert.False(svc.Get(id).ViewerCanAssign);
    }

    [Fact]
    public void 授權_處理人看得到自己的單_看不到別人的單()
    {
        var mine = AddOrder(_alice.UserId);
        var others = AddOrder(_bob.UserId);
        var svc = Service(As(_alice.UserId, Capability.Handle));

        var dto = svc.Get(mine);
        Assert.True(dto.ViewerIsHandler);
        Assert.Equal(0, svc.Members(mine, "all", 1, 50).HiddenMemberCount);

        var ex = Assert.Throws<DomainException>(() => svc.Get(others));
        Assert.Equal(ApiErrorCodes.Forbidden, ex.Code);
    }

    [Fact]
    public void 授權_一般使用者非處理人_詳情成員時間軸都403()
    {
        var id = AddOrder(_alice.UserId);
        var svc = Service(As(_stranger.UserId, Capability.Handle));

        Assert.Equal(ApiErrorCodes.Forbidden, Assert.Throws<DomainException>(() => svc.Get(id)).Code);
        Assert.Equal(ApiErrorCodes.Forbidden, Assert.Throws<DomainException>(() => svc.Members(id, "all", 1, 50)).Code);
        Assert.Equal(ApiErrorCodes.Forbidden, Assert.Throws<DomainException>(() => svc.Timeline(id)).Code);
    }

    [Fact]
    public void ViewerCanReply_本人有Handle且進行中_為true()
    {
        var id = AddOrder(_alice.UserId);
        var dto = Service(As(_alice.UserId, Capability.Handle)).Get(id);
        Assert.True(dto.ViewerCanReply);
        Assert.False(dto.ViewerIsPreviousHandler);
    }

    [Fact]
    public void ViewerCanReply_本人無Handle_為false()
    {
        var id = AddOrder(_alice.UserId);
        var dto = Service(As(_alice.UserId, Capability.ViewAll)).Get(id);
        Assert.True(dto.ViewerIsHandler);
        Assert.False(dto.ViewerCanReply);
    }

    [Fact]
    public void ViewerCanReply_單已結案_為false()
    {
        var id = AddOrder(_alice.UserId, closed: DateTime.Today.AddHours(-2));
        var dto = Service(As(_alice.UserId, Capability.Handle)).Get(id);
        Assert.True(dto.ViewerIsHandler);
        Assert.False(dto.ViewerCanReply);
    }

    [Fact]
    public void 授權_原處理人改派後唯讀可開_再改派一次更早那位403()
    {
        var id = AddOrder(_alice.UserId);
        AddMember(id, "H1", IssueHandlingStatuses.InProgress);
        var actor = new WorkOrderActor { ActorId = _stranger.UserId, ActorAccount = "DOMAIN\\x", OccurredAt = DateTime.Today };
        _coordinator.Reassign(id, _bob.UserId, actor);

        var dto = Service(As(_alice.UserId, Capability.Handle)).Get(id);
        Assert.True(dto.ViewerIsPreviousHandler);
        Assert.False(dto.ViewerIsHandler);
        Assert.False(dto.ViewerCanReply);
        Assert.Equal(_bob.UserId, dto.HandlerId);

        var third = _users.Upsert(new WebUser { Account = "DOMAIN\\carol", DisplayName = "卡蘿" });
        _coordinator.Reassign(id, third.UserId, actor);

        // 只記最近一位：bob 可看，更早的 alice 403
        Assert.True(Service(As(_bob.UserId, Capability.Handle)).Get(id).ViewerIsPreviousHandler);
        var ex = Assert.Throws<DomainException>(() => Service(As(_alice.UserId, Capability.Handle)).Get(id));
        Assert.Equal(ApiErrorCodes.Forbidden, ex.Code);
    }

    [Fact]
    public void 授權_不存在404()
    {
        var svc = Service(As(_stranger.UserId, Capability.Assign));
        Assert.Equal(ApiErrorCodes.NotFound, Assert.Throws<DomainException>(() => svc.Get(999)).Code);
    }

    [Fact]
    public void 詳情_同處理人同主機同Sensor且兩單進行中_雙向顯示關聯單號()
    {
        var trendId = AddOrder(_alice.UserId, "PRTG:disk_free_trend", 0);
        var warningId = AddOrder(_alice.UserId, "PRTG:warning", 0);
        AddPrtgMember(trendId, "HOST-A", "disk_free_trend", "123");
        AddPrtgMember(warningId, "HOST-A", "warning", "123");

        var svc = Service(As(_alice.UserId, Capability.Handle));
        var trendMember = Assert.Single(svc.Members(trendId, "all", 1, 50).Items);
        var warningMember = Assert.Single(svc.Members(warningId, "all", 1, 50).Items);

        Assert.Equal(warningId, trendMember.RelatedWorkOrderId);
        Assert.Equal(trendId, warningMember.RelatedWorkOrderId);
    }

    [Fact]
    public void 詳情_關聯單只查目前處理人且不洩露其他處理人的單號()
    {
        var trendId = AddOrder(_alice.UserId, "PRTG:disk_free_trend", 0);
        var aliceWarningId = AddOrder(_alice.UserId, "PRTG:warning", 0);
        var bobWarningId = AddOrder(_bob.UserId, "PRTG:warning", 0);
        AddPrtgMember(trendId, "HOST-A", "disk_free_trend", "123");
        AddPrtgMember(aliceWarningId, "HOST-A", "warning", "456");
        AddPrtgMember(bobWarningId, "HOST-A", "warning", "123");

        _orders.ThrowOnGetAllActive = true;
        var service = Service(As(_alice.UserId, Capability.Handle));

        var member = Assert.Single(service.Members(trendId, "all", 1, 50).Items);

        Assert.Equal(new[] { _alice.UserId }, _orders.GetActiveByHandlerCalls);
        Assert.Null(member.RelatedWorkOrderId);
        Assert.NotEqual(bobWarningId, member.RelatedWorkOrderId);
    }

    [Fact]
    public void 詳情_警告單結案或主機Sensor處理人不同_不顯示關聯()
    {
        var trendId = AddOrder(_alice.UserId, "PRTG:disk_free_trend", 0);
        var warningId = AddOrder(_alice.UserId, "PRTG:warning", 0);
        var otherHandlerWarningId = AddOrder(_bob.UserId, "PRTG:warning", 0);
        AddPrtgMember(trendId, "HOST-A", "disk_free_trend", "123");
        AddPrtgMember(warningId, "HOST-A", "warning", "123", closed: DateTime.Now);
        AddPrtgMember(warningId, "HOST-B", "warning", "123");
        AddPrtgMember(warningId, "HOST-A", "warning", "456");
        AddPrtgMember(otherHandlerWarningId, "HOST-A", "warning", "123");

        var member = Assert.Single(Service(As(_alice.UserId, Capability.Handle))
            .Members(trendId, "all", 1, 50).Items);

        Assert.Null(member.RelatedWorkOrderId);
    }

    [Fact]
    public void 成員_警告單即使沒有趨勢單仍顯示同主機同Sensor最近Finding()
    {
        var warningId = AddOrder(_alice.UserId, "PRTG:warning", 0);
        var memberCase = AddPrtgMember(warningId, "HOST-TREND", "warning", "123");
        var host = _hosts.FindByName("HOST-TREND")!;
        var sample = "目前剩餘 12%，預估 8 天後耗盡";
        _records.Add(new DailyAnalysisRecord
        {
            HostId = host.HostId, Host = host.HostName, Date = DateTime.Today.AddDays(-1),
            TopIssues = new() { new LogIssueSignature { LogName = "PRTG", Source = "PRTG:disk_free_trend", EventId = 0,
                EntryType = LogEntryType.Warning, EventKey = "prtg:disk_free_trend:123", SampleMessages = new() { sample } } }
        });
        var otherHost = _hosts.Upsert(new WebHost { HostName = "HOST-OTHER" });
        _records.Add(new DailyAnalysisRecord
        {
            HostId = otherHost.HostId, Host = otherHost.HostName, Date = DateTime.Today,
            TopIssues = new() { new LogIssueSignature { EventKey = "prtg:disk_free_trend:123", SampleMessages = new() { "不可洩漏" } } }
        });

        var member = Assert.Single(Service(As(_alice.UserId, Capability.Handle)).Members(warningId, "all", 1, 50).Items);

        Assert.Equal(memberCase.CaseId, member.CaseId);
        Assert.Equal(host.HostId, member.HostId);
        Assert.Equal(DateTime.Today.AddDays(-1), member.DiskTrend!.RecordDate);
        Assert.Equal("123", member.DiskTrend.SensorId);
        Assert.Equal(sample, member.DiskTrend.Detail);
        Assert.Null(member.RelatedWorkOrderId);
    }

    [Fact]
    public void 成員_無Finding或已結案警告單不顯示趨勢證據()
    {
        var activeWarning = AddOrder(_alice.UserId, "PRTG:warning", 0);
        AddPrtgMember(activeWarning, "HOST-NO-TREND", "warning", "123");
        var closedWarning = AddOrder(_alice.UserId, "PRTG:warning", 0, closed: DateTime.Today);
        AddPrtgMember(closedWarning, "HOST-NO-TREND", "warning", "123");

        Assert.Null(Assert.Single(Service(As(_alice.UserId, Capability.Handle))
            .Members(activeWarning, "all", 1, 50).Items).DiskTrend);
        Assert.Null(Assert.Single(Service(As(_alice.UserId, Capability.Handle))
            .Members(closedWarning, "all", 1, 50).Items).DiskTrend);
    }

    [Fact]
    public void 成員_Prtg案件證據只由精確主機日期與EventKey解析()
    {
        var orderId = AddOrder(_alice.UserId, "PRTG:warning", 0);
        var issueCase = AddPrtgMember(orderId, "HOST-EVIDENCE", "warning", "sensor-1");
        const string expectedEventKey = "prtg:warning:sensor-1";
        issueCase.PrtgEvidence = new PrtgCaseEvidence(D2, expectedEventKey, "state-change-v1", "bounded summary");
        _cases.Save(issueCase);
        var host = _hosts.FindByName("HOST-EVIDENCE")!;

        // A matching EventKey on an adjacent day and a different key on the pinned day are not the exact pointer.
        _records.Add(new DailyAnalysisRecord
        {
            HostId = host.HostId, Host = host.HostName, Date = D2.AddDays(1),
            TopIssues = new() { new LogIssueSignature { EventKey = expectedEventKey } }
        });
        var targetDay = new DailyAnalysisRecord
        {
            HostId = host.HostId, Host = host.HostName, Date = D2,
            TopIssues = new() { new LogIssueSignature { EventKey = "prtg:warning:other-sensor" } }
        };
        _records.Add(targetDay);

        var service = Service(As(_alice.UserId, Capability.Handle), host.HostId);
        var member = Assert.Single(service.Members(orderId, "all", 1, 50).Items);
        Assert.Equal("state-change-v1", member.PrtgEvidence!.Quality);
        Assert.Equal("reanalysed-without-finding", member.PrtgEvidenceParentStatus);
        Assert.Equal($"/records/{host.HostId}/{D2:yyyy-MM-dd}", member.PrtgEvidenceRecordPath);

        targetDay.TopIssues.Add(new LogIssueSignature { EventKey = expectedEventKey });
        member = Assert.Single(service.Members(orderId, "all", 1, 50).Items);
        Assert.Equal("available", member.PrtgEvidenceParentStatus);
    }

    [Fact]
    public void 成員_相同EventKey但來源不符不算趨勢證據()
    {
        var warningId = AddOrder(_alice.UserId, "PRTG:warning", 0);
        AddPrtgMember(warningId, "HOST-FORGED", "warning", "123");
        var host = _hosts.FindByName("HOST-FORGED")!;
        _records.Add(new DailyAnalysisRecord
        {
            HostId = host.HostId, Host = host.HostName, Date = DateTime.Today,
            TopIssues = new() { new LogIssueSignature
            {
                LogName = "PRTG", Source = "PRTG:warning", EventId = 0,
                EntryType = LogEntryType.Warning, EventKey = "prtg:disk_free_trend:123",
                SampleMessages = new() { "must not attach" }
            } }
        });

        var member = Assert.Single(Service(As(_alice.UserId, Capability.Handle))
            .Members(warningId, "all", 1, 50).Items);

        Assert.Null(member.DiskTrend);
    }

    [Fact]
    public void 詳情_僅在可見成員主機上解析關聯()
    {
        var trendId = AddOrder(_alice.UserId, "PRTG:disk_free_trend", 0);
        var warningId = AddOrder(_alice.UserId, "PRTG:warning", 0);
        AddPrtgMember(trendId, "HOST-A", "disk_free_trend", "123");
        AddPrtgMember(trendId, "HOST-HIDDEN", "disk_free_trend", "456");
        AddPrtgMember(warningId, "HOST-HIDDEN", "warning", "456");
        var hostA = _hosts.FindByName("HOST-A")!;

        var page = Service(As(_stranger.UserId, Capability.Assign), hostA.HostId)
            .Members(trendId, "all", 1, 50);

        Assert.Equal(1, page.HiddenMemberCount);
        Assert.Null(Assert.Single(page.Items).RelatedWorkOrderId);
    }

    // ── 成員可見範圍 ─────────────────────────────────────────────────────────

    [Fact]
    public void 成員_Assign非ViewAll非處理人只看可見主機_回報隱藏數()
    {
        var id = AddOrder(_alice.UserId);
        AddMember(id, "H1", IssueHandlingStatuses.InProgress);
        AddMember(id, "H2", IssueHandlingStatuses.InProgress);
        AddMember(id, "H3", IssueHandlingStatuses.Resolved, closed: D2);
        var visible = _hosts.FindByName("H2")!.HostId;

        var page = Service(As(_stranger.UserId, Capability.Assign), visible).Members(id, "all", 1, 50);

        Assert.Equal(new[] { "H2" }, page.Items.Select(i => i.HostName));
        Assert.Equal(visible, page.Items[0].HostId);
        Assert.Equal(1, page.Total);
        Assert.Equal(2, page.HiddenMemberCount);

        var active = Service(As(_stranger.UserId, Capability.Assign), visible).Members(id, "active", 1, 50);
        Assert.Equal(1, active.HiddenMemberCount);
    }

    // ── 成員主機名篩選（E-2）────────────────────────────────────────────────

    private (long Id, WorkOrderQueryService Svc) HostNameFilterFixture()
    {
        var id = AddOrder(_alice.UserId);
        AddMember(id, "SRV-A", IssueHandlingStatuses.InProgress);
        AddMember(id, "SRV-B", IssueHandlingStatuses.InProgress);
        AddMember(id, "SRV-C", IssueHandlingStatuses.Resolved, closed: D2);
        return (id, Service(As(_alice.UserId, Capability.Handle)));
    }

    [Fact]
    public void 成員主機名篩選_命中_不分大小寫_多個名稱取聯集()
    {
        var (id, svc) = HostNameFilterFixture();

        Assert.Equal(new[] { "SRV-B" }, svc.Members(id, "all", 1, 50, new[] { "srv-b" }).Items.Select(i => i.HostName));
        var many = svc.Members(id, "all", 1, 50, new[] { "SRV-A", " srv-c ", "SRV-A" });
        Assert.Equal(new[] { "SRV-A", "SRV-C" }, many.Items.Select(i => i.HostName));
        Assert.Equal(2, many.Total);
        // 與狀態篩選同時成立：C 已結案，「進行中」就只剩 A
        Assert.Equal(new[] { "SRV-A" }, svc.Members(id, "active", 1, 50, new[] { "SRV-A", "SRV-C" }).Items.Select(i => i.HostName));
    }

    [Fact]
    public void 成員主機名篩選_找不到回空_部分相符不算_空白與空集合等於不篩選()
    {
        var (id, svc) = HostNameFilterFixture();

        var none = svc.Members(id, "all", 1, 50, new[] { "NOPE" });
        Assert.Empty(none.Items);
        Assert.Equal(0, none.Total);
        Assert.Empty(svc.Members(id, "all", 1, 50, new[] { "SRV" }).Items);   // 完全相符，不是包含
        Assert.Equal(3, svc.Members(id, "all", 1, 50, new[] { "  ", "" }).Total);
        Assert.Equal(3, svc.Members(id, "all", 1, 50, Array.Empty<string>()).Total);
        Assert.Equal(3, svc.Members(id, "all", 1, 50).Total);
    }

    [Fact]
    public void 成員主機名篩選_五百個可以_五百零一個回驗證錯誤()
    {
        var (id, svc) = HostNameFilterFixture();
        var names500 = Enumerable.Range(0, 500).Select(i => $"H{i}").ToList();
        Assert.Empty(svc.Members(id, "all", 1, 50, names500).Items);

        var ex = Assert.Throws<DomainException>(() => svc.Members(id, "all", 1, 50, names500.Append("H500").ToList()));
        Assert.Equal(ApiErrorCodes.ValidationFailed, ex.Code);
        // 重複與空白不計入個數：501 個但去空白後只有 500 個仍可通過
        Assert.Empty(svc.Members(id, "all", 1, 50, names500.Append("  ").ToList()).Items);
    }

    [Fact]
    public void Authorization_成員主機名篩選_受限使用者的可見範圍不變_名稱不能擴大範圍()
    {
        var id = AddOrder(_alice.UserId);
        AddMember(id, "H1", IssueHandlingStatuses.InProgress);
        AddMember(id, "H2", IssueHandlingStatuses.InProgress);
        AddMember(id, "H3", IssueHandlingStatuses.InProgress);
        var visible = _hosts.FindByName("H2")!.HostId;
        var restricted = Service(As(_stranger.UserId, Capability.Assign), visible);

        // 名稱指到看不見的 H1：什麼都不回，隱藏數一律 0——回報數字會讓人探測不可見主機是否在單內
        var hiddenOnly = restricted.Members(id, "all", 1, 50, new[] { "H1" });
        Assert.Empty(hiddenOnly.Items);
        Assert.Equal(0, hiddenOnly.HiddenMemberCount);
        // 名稱含可見與不可見：只回可見的那台
        var mixed = restricted.Members(id, "all", 1, 50, new[] { "H1", "H2" });
        Assert.Equal(new[] { "H2" }, mixed.Items.Select(i => i.HostName));
        Assert.Equal(0, mixed.HiddenMemberCount);
        // 不帶名稱：與原行為一致
        var plain = restricted.Members(id, "all", 1, 50);
        Assert.Equal(new[] { "H2" }, plain.Items.Select(i => i.HostName));
        Assert.Equal(2, plain.HiddenMemberCount);
    }

    [Fact]
    public void Authorization_成員主機名篩選_只看得到自己的單_別人的單仍403()
    {
        var mine = AddOrder(_alice.UserId);
        var others = AddOrder(_bob.UserId);
        AddMember(mine, "SRV-A", IssueHandlingStatuses.InProgress);
        AddMember(others, "SRV-A", IssueHandlingStatuses.InProgress);
        var svc = Service(As(_alice.UserId, Capability.Handle));

        Assert.Single(svc.Members(mine, "all", 1, 50, new[] { "srv-a" }).Items);
        Assert.Equal(ApiErrorCodes.Forbidden, Assert.Throws<DomainException>(() => svc.Members(others, "all", 1, 50, new[] { "SRV-A" })).Code);
    }

    [Fact]
    public void 成員_ViewAll與處理人看全部_隱藏數為0()
    {
        var id = AddOrder(_alice.UserId);
        AddMember(id, "H1", IssueHandlingStatuses.InProgress);
        AddMember(id, "H2", IssueHandlingStatuses.InProgress);

        var viewAll = Service(As(_stranger.UserId, Capability.ViewAll)).Members(id, "all", 1, 50);
        var handler = Service(As(_alice.UserId, Capability.Handle)).Members(id, "all", 1, 50);

        Assert.Equal((2, 0), (viewAll.Total, viewAll.HiddenMemberCount));
        Assert.Equal((2, 0), (handler.Total, handler.HiddenMemberCount));
    }

    [Fact]
    public void 成員_主機已不存在HostId為null_逾期旗標()
    {
        var id = AddOrder(_alice.UserId);
        var c = new IssueCase
        {
            CaseId = "gone", HostName = "GONE", IssueKey = IssueKey, IssueLabel = "disk 153",
            Status = IssueHandlingStatuses.InProgress, HandlerId = _alice.UserId, DueDate = DateTime.Today.AddDays(-1),
            FirstLinkedDate = D2, LastLinkedDate = D2, CreatedAt = D2, CreatedByAccount = "admin", UpdatedAt = D2,
            WorkOrderId = id
        };
        _cases.Save(c);   // 主機表沒有這台＝主機已不存在

        var item = Assert.Single(Service(As(_alice.UserId)).Members(id, "overdue", 1, 50).Items);

        Assert.Equal(c.CaseId, item.CaseId);
        Assert.Null(item.HostId);
        Assert.True(item.Overdue);
    }

    // ── 清單篩選 ────────────────────────────────────────────────────────────

    [Fact]
    public void 清單_escalated正反例()
    {
        var yes = AddOrder(_alice.UserId, eventId: 1);
        AddMember(yes, "H1", IssueHandlingStatuses.Escalated);
        var no = AddOrder(_alice.UserId, eventId: 2);
        AddMember(no, "H2", IssueHandlingStatuses.Escalated, closed: D2);
        AddMember(no, "H3", IssueHandlingStatuses.InProgress);

        Assert.Equal(new[] { yes }, Ids(Service(As(1, Capability.Assign)).List(new WorkOrderListRequest { Status = "escalated" })));
    }

    [Fact]
    public void 清單_overdue正反例()
    {
        var yes = AddOrder(_alice.UserId, eventId: 1);
        AddMember(yes, "H1", IssueHandlingStatuses.Observing, due: DateTime.Today.AddDays(-1));
        var no = AddOrder(_alice.UserId, eventId: 2);
        AddMember(no, "H2", IssueHandlingStatuses.InProgress, due: DateTime.Today);
        AddMember(no, "H3", IssueHandlingStatuses.Escalated, due: DateTime.Today.AddDays(-3));

        Assert.Equal(new[] { yes }, Ids(Service(As(1, Capability.Assign)).List(new WorkOrderListRequest { Status = "overdue" })));
    }

    [Fact]
    public void 清單_unreplied正反例()
    {
        var yes = AddOrder(_alice.UserId, eventId: 1);
        AddOrder(_alice.UserId, eventId: 2, replied: DateTime.Now);
        AddOrder(_alice.UserId, eventId: 3, closed: DateTime.Now);

        Assert.Equal(new[] { yes }, Ids(Service(As(1, Capability.Assign)).List(new WorkOrderListRequest { Status = "unreplied" })));
    }

    [Fact]
    public void 清單_closed正反例()
    {
        AddOrder(_alice.UserId, eventId: 1);
        var yes = AddOrder(_alice.UserId, eventId: 2, closed: DateTime.Now);

        Assert.Equal(new[] { yes }, Ids(Service(As(1, Capability.ViewAll)).List(new WorkOrderListRequest { Status = "closed" })));
    }

    [Fact]
    public void 清單_群組篩選_只列該群組成員的單()
    {
        var gA = _userGroups.Upsert(new UserGroup { GroupName = "甲組", Active = true });
        var gB = _userGroups.Upsert(new UserGroup { GroupName = "乙組", Active = true });
        _users.SetGroups(_alice.UserId, new[] { gA.GroupId });
        _users.SetGroups(_bob.UserId, new[] { gB.GroupId });
        var alices = AddOrder(_alice.UserId);
        var bobs = AddOrder(_bob.UserId);
        var svc = Service(As(1, Capability.Assign));

        Assert.Equal(new[] { alices }, Ids(svc.List(new WorkOrderListRequest { GroupId = gA.GroupId })));
        Assert.Equal(new[] { bobs }, Ids(svc.List(new WorkOrderListRequest { GroupId = gB.GroupId })));
        Assert.Equal(2, svc.List(new WorkOrderListRequest()).Total);
    }

    /// <summary>F14-1：交辦總覽的處理人篩選只回該人的單；不帶篩選時全部都在（兩側各一例）</summary>
    [Fact]
    public void 清單_處理人篩選_只回該人的單_不帶篩選回全部()
    {
        var alice1 = AddOrder(_alice.UserId, eventId: 1);
        var alice2 = AddOrder(_alice.UserId, eventId: 2);
        var bob1 = AddOrder(_bob.UserId, eventId: 3);
        var svc = Service(As(1, Capability.Assign));

        Assert.Equal(new[] { alice1, alice2 }.OrderBy(x => x), Ids(svc.List(new WorkOrderListRequest { HandlerId = _alice.UserId })).OrderBy(x => x));
        Assert.Equal(new[] { bob1 }, Ids(svc.List(new WorkOrderListRequest { HandlerId = _bob.UserId })));
        Assert.Equal(3, svc.List(new WorkOrderListRequest()).Total);
        Assert.Equal(0, svc.List(new WorkOrderListRequest { HandlerId = 424242 }).Total);
    }

    [Fact]
    public void 清單_群組篩選與處理人篩選取交集()
    {
        var gA = _userGroups.Upsert(new UserGroup { GroupName = "甲組", Active = true });
        _users.SetGroups(_alice.UserId, new[] { gA.GroupId });
        var alices = AddOrder(_alice.UserId);
        AddOrder(_bob.UserId);
        var svc = Service(As(1, Capability.ViewAll));

        Assert.Equal(0, svc.List(new WorkOrderListRequest { GroupId = gA.GroupId, HandlerId = _bob.UserId }).Total);
        Assert.Equal(new[] { alices }, Ids(svc.List(new WorkOrderListRequest { GroupId = gA.GroupId, HandlerId = _alice.UserId })));
    }

    [Fact]
    public void 清單_群組不存在或無成員_查無不擲()
    {
        var empty = _userGroups.Upsert(new UserGroup { GroupName = "空組", Active = true });
        AddOrder(_alice.UserId);
        var svc = Service(As(1, Capability.Assign));

        Assert.Equal(0, svc.List(new WorkOrderListRequest { GroupId = empty.GroupId }).Total);
        Assert.Equal(0, svc.List(new WorkOrderListRequest { GroupId = 9999 }).Total);
    }

    [Fact]
    public void 群組選項_只列啟用中且派工池旗標正確()
    {
        _userGroups.Upsert(new UserGroup { GroupName = "b 值班", Active = true });
        var pool = _userGroups.Upsert(new UserGroup { GroupName = "A 派工", Active = true });
        _userGroups.SetDispatchPool(pool.GroupId, true);
        _userGroups.Upsert(new UserGroup { GroupName = "C 停用", Active = false });

        var options = Service(As(1, Capability.Assign)).ListHandlerGroups();

        Assert.Equal(new[] { "A 派工", "b 值班" }, options.Select(o => o.GroupName));
        Assert.True(options[0].DispatchPool);
        Assert.Equal(pool.GroupId, options[0].GroupId);
        Assert.False(options[1].DispatchPool);
    }

    [Fact]
    public void 清單_HandlerInactive也包含失去處理能力者_與續掛停止原因同義()
    {
        var handleGroup = _userGroups.Upsert(new UserGroup { GroupName = "處理組", Role = UserRole.User, Active = true });
        var viewGroup = _userGroups.Upsert(new UserGroup { GroupName = "主管組", Role = UserRole.Manager, Active = true });
        _alice.GroupIds = new List<long> { handleGroup.GroupId };
        _bob.GroupIds = new List<long> { viewGroup.GroupId };   // 帳號啟用但角色不含處理能力
        _users.Upsert(_alice);
        _users.Upsert(_bob);
        _stranger.Active = false;
        var alices = AddOrder(_alice.UserId);
        var bobs = AddOrder(_bob.UserId);
        var strangers = AddOrder(_stranger.UserId);
        var svc = new WorkOrderQueryService(
            _orders, _cases, _users, _hosts, _hostGroups, new FakeRuleStore(), new ScopedVisibility(Array.Empty<long>()), As(1, Capability.Assign),
            new UserDisplayNameService(_settings), _exclusionSource, _userGroups, _records,
            capabilities: new UserCapabilityResolver(_userGroups, _hosts));

        var ids = Ids(svc.List(new WorkOrderListRequest { HandlerInactive = true }));

        Assert.Equal(new[] { strangers, bobs }.OrderBy(i => i), ids.OrderBy(i => i));
        Assert.DoesNotContain(alices, ids);
    }

    [Fact]
    public void 清單_HandlerInactive只列停用者的單_與HandlerId取交集()
    {
        _bob.Active = false;
        _stranger.Active = false;
        AddOrder(_alice.UserId);
        var bobs = AddOrder(_bob.UserId);
        var strangers = AddOrder(_stranger.UserId);
        var svc = Service(As(1, Capability.Assign));

        Assert.Equal(new[] { strangers, bobs }, Ids(svc.List(new WorkOrderListRequest { HandlerInactive = true })));
        Assert.Equal(new[] { bobs }, Ids(svc.List(new WorkOrderListRequest { HandlerInactive = true, HandlerId = _bob.UserId })));
        Assert.Empty(Ids(svc.List(new WorkOrderListRequest { HandlerInactive = true, HandlerId = _alice.UserId })));
        var row = svc.List(new WorkOrderListRequest { HandlerId = _bob.UserId }).Items.Single();
        Assert.False(row.HandlerActive);
        Assert.Equal("鮑伯(DOMAIN\\bob)", row.HandlerName);
    }

    [Fact]
    public void 清單_Source大小寫不敏感()
    {
        var id = AddOrder(_alice.UserId, source: "Disk");
        AddOrder(_alice.UserId, source: "ntfs", eventId: 55);

        Assert.Equal(new[] { id }, Ids(Service(As(1, Capability.Assign)).List(new WorkOrderListRequest { Source = "DISK" })));
    }

    [Fact]
    public void 清單_分頁穩定_同建立時間依單號降冪()
    {
        var at = DateTime.Today.AddHours(-2);
        var ids = Enumerable.Range(1, 5).Select(i => AddOrder(_alice.UserId, eventId: i, createdAt: at)).ToList();
        var svc = Service(As(1, Capability.Assign));

        var p1 = svc.List(new WorkOrderListRequest { Page = 1, PageSize = 2 });
        var p2 = svc.List(new WorkOrderListRequest { Page = 2, PageSize = 2 });
        var p3 = svc.List(new WorkOrderListRequest { Page = 3, PageSize = 2 });

        Assert.Equal(5, p1.Total);
        Assert.Equal(ids.OrderByDescending(x => x), Ids(p1).Concat(Ids(p2)).Concat(Ids(p3)));
    }

    [Fact]
    public void 清單_不合法狀態回Validation_每頁上限100()
    {
        var svc = Service(As(1, Capability.Assign));
        Assert.Equal(ApiErrorCodes.ValidationFailed,
            Assert.Throws<DomainException>(() => svc.List(new WorkOrderListRequest { Status = "bogus" })).Code);
        Assert.Equal(100, svc.List(new WorkOrderListRequest { PageSize = 1000 }).PageSize);
    }

    [Fact]
    public void 清單_已刪除處理人顯示已刪除()
    {
        AddOrder(424242);
        var row = Service(As(1, Capability.Assign)).List(new WorkOrderListRequest()).Items.Single();
        Assert.Equal("（已刪除）", row.HandlerName);
        Assert.False(row.HandlerActive);
    }

    // ── 計數 ────────────────────────────────────────────────────────────────

    [Fact]
    public void 計數_各欄正確()
    {
        var id = AddOrder(_alice.UserId);
        AddMember(id, "H1", IssueHandlingStatuses.InProgress, due: DateTime.Today.AddDays(-1));   // 逾期
        AddMember(id, "H2", IssueHandlingStatuses.InProgress, pending: true);                     // 待逐日同步
        AddMember(id, "H3", IssueHandlingStatuses.Observing);
        AddMember(id, "H4", IssueHandlingStatuses.Escalated);
        AddMember(id, "H5", IssueHandlingStatuses.Resolved, closed: D2);

        var c = Service(As(1, Capability.Assign)).Get(id).Counts;

        Assert.Equal(5, c.Total);
        Assert.Equal(4, c.Active);
        Assert.Equal(1, c.Closed);
        Assert.Equal(2, c.InProgress);
        Assert.Equal(1, c.Observing);
        Assert.Equal(1, c.Escalated);
        Assert.Equal(0, c.Open);
        Assert.Equal(1, c.Overdue);
        Assert.Equal(1, c.DaySyncPending);
    }

    // ── 詳情 ────────────────────────────────────────────────────────────────

    [Fact]
    public void 詳情_範圍群組名稱_已刪除群組顯示已刪除()
    {
        var group = _hostGroups.Upsert(new HostGroup { GroupName = "機房A" });
        var order = _orders.Get(AddOrder(_alice.UserId))!;
        order.ScopeKind = WorkOrderScopes.Groups;
        order.ScopeGroupIds = new List<long> { group.GroupId, 777 };
        order.Note = "備註";
        _orders.Save(order);

        var dto = Service(As(1, Capability.Assign)).Get(order.WorkOrderId);

        Assert.Equal(new[] { "機房A", "（已刪除）" }, dto.ScopeGroups.Select(g => g.GroupName));
        Assert.Equal("備註", dto.Note);
        Assert.Equal("admin", dto.CreatedByAccount);
    }

    // ── 時間軸 ──────────────────────────────────────────────────────────────

    [Fact]
    public void 時間軸_建立追加回覆改派依序_系統事件顯示系統()
    {
        foreach (var h in new[] { "H1", "H2" })
        {
            var host = _hosts.Upsert(new WebHost { HostName = h });
            _records.Add(new DailyAnalysisRecord
            {
                Date = D2, HostId = host.HostId, Host = h,
                TopIssues = new List<LogIssueSignature> { new() { LogName = "System", Source = Source, EventId = EventId, EntryType = LogEntryType.Error } }
            });
        }
        var t0 = DateTime.Today.AddHours(8);
        WorkOrderActor Boss(int hours) => new() { ActorId = _stranger.UserId, ActorAccount = "DOMAIN\\x", OccurredAt = t0.AddHours(hours) };
        WorkOrderMember M(string host) => new() { HostName = host, IssueKey = IssueKey, IssueLabel = "disk 153", TriggerDate = D2 };

        var id = _coordinator.Create(new WorkOrderCreateRequest
        {
            Source = Source, EventId = EventId, IssueLabel = "disk 153", HandlerId = _alice.UserId,
            Origin = WorkOrderOrigins.Manual, ScopeKind = WorkOrderScopes.Hosts, ScopeGroupIds = new List<long>(),
            Members = new List<WorkOrderMember> { M("H1") }, Actor = Boss(0)
        }).WorkOrderId;
        _coordinator.Append(id, new List<WorkOrderMember> { M("H2") }, false, Boss(1));
        _coordinator.Reply(id, null, IssueHandlingStatuses.InProgress, "處理中", null,
            new WorkOrderActor { ActorId = _alice.UserId, ActorAccount = "DOMAIN\\alice", OccurredAt = t0.AddHours(2) });
        _coordinator.Reassign(id, _bob.UserId, Boss(3));
        _orders.AppendEvent(new WorkOrderEvent
        {
            WorkOrderId = id, Action = WorkOrderEventActions.Appended, ActorId = null, ActorAccount = "system",
            MemberDelta = 0, CreatedAt = t0.AddHours(4)
        });

        var timeline = Service(As(1, Capability.Assign)).Timeline(id);

        Assert.Equal(new[] { "建立", "追加主機", "已回覆", "改派", "追加主機" }, timeline.Select(e => e.ActionText));
        Assert.Equal("in_progress：處理中（2 台）", timeline[2].Note);
        Assert.Equal("愛麗絲(DOMAIN\\alice)", timeline[2].ActorName);
        // 改派註記存的是 id→id，對外換成「名稱(帳號) → 名稱(帳號)」，前端不必再查人（含已停用者）
        Assert.Matches(@"^.+\(.+\) → .+\(.+\)$", timeline[3].Note);
        Assert.DoesNotMatch(@"^\d+→\d+$", timeline[3].Note);
        Assert.Equal("路人(DOMAIN\\x)", timeline[0].ActorName);
        Assert.Equal("系統", timeline[4].ActorName);
        Assert.Equal(timeline.Select(e => e.CreatedAt).OrderBy(x => x), timeline.Select(e => e.CreatedAt));
    }

    // ── 未回覆天數 ───────────────────────────────────────────────────────────

    [Fact]
    public void UnrepliedDays_建立3天前未回覆為3_已回覆為null()
    {
        var unreplied = AddOrder(_alice.UserId, eventId: 1, createdAt: DateTime.Today.AddDays(-3).AddHours(15));
        var replied = AddOrder(_alice.UserId, eventId: 2, createdAt: DateTime.Today.AddDays(-3), replied: DateTime.Today.AddDays(-1));
        var svc = Service(As(1, Capability.Assign));

        Assert.Equal(3, svc.Get(unreplied).UnrepliedDays);
        Assert.Null(svc.Get(replied).UnrepliedDays);
    }

    // ── 處理人清單／摘要／徽章（回饋第 47 輪 D-1）────────────────────────────────────

    [Fact]
    public void ListForHandler_本人可看_處理人固定為本人_忽略請求帶的HandlerId()
    {
        var mine = AddOrder(_alice.UserId, eventId: 1);
        AddOrder(_bob.UserId, eventId: 2);
        var svc = Service(As(_alice.UserId, Capability.Handle));

        var dto = svc.ListForHandler(_alice.UserId, new WorkOrderListRequest { HandlerId = _bob.UserId });

        Assert.Equal(new[] { mine }, Ids(dto));
        Assert.Equal(1, dto.Total);
    }

    /// <summary>處理人工作頁頁頭的「目前暫停接單」直接讀摘要，不靠清單列推測（從沒被派過單的人也要標得出來）</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void HandlerSummary_帶出處理人是否暫停接單_沒有任何單也一樣(bool paused)
    {
        _bob.DispatchPaused = paused;
        _users.Upsert(_bob);
        var svc = Service(As(_stranger.UserId, Capability.Assign));

        var summary = svc.HandlerSummary(_bob.UserId);

        Assert.Equal(0, summary.ActiveWorkOrders);
        Assert.Equal(paused, summary.HandlerPaused);
    }

    [Theory]
    [InlineData(Capability.Assign)]
    [InlineData(Capability.ViewAll)]
    public void ListForHandler與HandlerSummary_Assign或ViewAll可看他人(Capability capability)
    {
        var bobs = AddOrder(_bob.UserId);
        AddMember(bobs, "H1", IssueHandlingStatuses.InProgress);
        var svc = Service(As(_stranger.UserId, capability));

        Assert.Equal(new[] { bobs }, Ids(svc.ListForHandler(_bob.UserId, new WorkOrderListRequest())));
        Assert.Equal(1, svc.HandlerSummary(_bob.UserId).ActiveMembers);
    }

    [Fact]
    public void ListForHandler與HandlerSummary_他人無Assign或ViewAll_403()
    {
        AddOrder(_bob.UserId);
        var svc = Service(As(_alice.UserId, Capability.Handle));

        Assert.Equal(ApiErrorCodes.Forbidden,
            Assert.Throws<DomainException>(() => svc.ListForHandler(_bob.UserId, new WorkOrderListRequest())).Code);
        Assert.Equal(ApiErrorCodes.Forbidden, Assert.Throws<DomainException>(() => svc.HandlerSummary(_bob.UserId)).Code);
        // workload 與摘要同一道授權：控制器先過 AuthorizeHandlerView 才查工作量（403 在查詢之前擲出，所以不需要真的工作量服務）
        Assert.Equal(ApiErrorCodes.Forbidden,
            Assert.Throws<DomainException>(() => new HandlersController(null!, svc).Workload(_bob.UserId)).Code);
    }

    [Fact]
    public void MyBadge與HandlerSummary數字一致()
    {
        var a = AddOrder(_alice.UserId, eventId: 1);
        var b = AddOrder(_alice.UserId, eventId: 2, replied: DateTime.Today);
        AddMember(a, "H1", IssueHandlingStatuses.InProgress, due: DateTime.Today.AddDays(-1));
        AddMember(a, "H2", IssueHandlingStatuses.Observing, due: DateTime.Today.AddDays(3));
        AddMember(b, "H3", IssueHandlingStatuses.Escalated);
        AddMember(b, "H4", IssueHandlingStatuses.Resolved, closed: DateTime.Today);
        var svc = Service(As(_alice.UserId, Capability.Handle));

        var badge = svc.MyBadge();
        var summary = svc.HandlerSummary(_alice.UserId);

        Assert.Equal(2, badge.ActiveWorkOrders);
        Assert.Equal(3, badge.ActiveMembers);
        Assert.Equal(1, badge.OverdueMembers);
        Assert.Equal(1, badge.UnrepliedWorkOrders);
        Assert.Equal(
            (summary.ActiveWorkOrders, summary.ActiveMembers, summary.OverdueMembers, summary.UnrepliedWorkOrders),
            (badge.ActiveWorkOrders, badge.ActiveMembers, badge.OverdueMembers, badge.UnrepliedWorkOrders));
    }

    [Fact]
    public void 今天要處理的件數_摘要_徽章_待我處理清單三者相同_逾期是其中一部分()
    {
        var a = AddOrder(_alice.UserId, eventId: 1);
        var b = AddOrder(_alice.UserId, eventId: 2);
        var c = AddOrder(_alice.UserId, eventId: 3);
        AddMember(a, "H1", IssueHandlingStatuses.InProgress, due: DateTime.Today.AddDays(-1));
        AddMember(a, "H2", IssueHandlingStatuses.Observing, due: DateTime.Today.AddDays(-1));   // 觀察到期：待處理且逾期
        AddMember(a, "H3", IssueHandlingStatuses.Observing, due: DateTime.Today.AddDays(3));
        AddMember(b, "H4", IssueHandlingStatuses.Open);
        AddMember(b, "H5", IssueHandlingStatuses.Escalated);
        AddMember(c, "H6", IssueHandlingStatuses.Observing, due: DateTime.Today);   // 只剩觀察中的單不在待我處理
        var svc = Service(As(_alice.UserId, Capability.Handle));

        var summary = svc.HandlerSummary(_alice.UserId);
        var list = svc.ListForHandler(_alice.UserId, new WorkOrderListRequest { Status = "todo" });

        Assert.Equal(3, summary.TodoCases);
        Assert.Equal(summary.TodoCases, svc.MyBadge().TodoCases);
        Assert.Equal(summary.TodoCases, list.Items.Sum(r => r.TodoHosts));
        Assert.Equal(2, summary.OverdueMembers);
    }

    /// <summary>台＝不重複主機、件＝一台主機的一個問題：40 台 × 5 個問題的單，摘要是 200 件、清單列是 40 台</summary>
    [Fact]
    public void 摘要以件計_清單列以台計()
    {
        var order = AddOrder(_alice.UserId);
        for (var host = 1; host <= 40; host++)
            for (var sensor = 1; sensor <= 5; sensor++)
                AddPrtgMember(order, $"H{host:00}", "sensor-down", $"s{sensor}");
        var svc = Service(As(_alice.UserId, Capability.Handle));

        var summary = svc.HandlerSummary(_alice.UserId);
        var row = Assert.Single(svc.ListForHandler(_alice.UserId, new WorkOrderListRequest()).Items);

        Assert.Equal(200, summary.TodoCases);
        Assert.Equal(200, svc.MyBadge().TodoCases);
        Assert.Equal(40, row.TodoHosts);
        Assert.Equal(40, row.ReplyableHosts);
    }

    /// <summary>可回覆主機數含停用主機上的進行中成員（回覆端點涵蓋它們），進行中主機數不含</summary>
    [Fact]
    public void 可回覆主機數含停用主機上的成員()
    {
        var order = AddOrder(_alice.UserId);
        AddMember(order, "H1", IssueHandlingStatuses.InProgress);
        AddMember(order, "H2", IssueHandlingStatuses.InProgress);
        var h2 = _hosts.FindByName("H2")!;
        h2.Active = false;
        _hosts.Upsert(h2);
        var svc = Service(As(_alice.UserId, Capability.Handle));

        var row = Assert.Single(svc.ListForHandler(_alice.UserId, new WorkOrderListRequest()).Items);

        Assert.Equal(1, row.ActiveHosts);
        Assert.Equal(2, row.ReplyableHosts);
        Assert.Equal(2, svc.Get(order).ReplyableHosts);
    }

    /// <summary>摘要的今天新增也以件計：同一台主機兩個問題是 2 件；清單列仍是 1 台</summary>
    [Fact]
    public void 摘要今天新增以件計()
    {
        var order = AddOrder(_alice.UserId);
        foreach (var sensor in new[] { "s1", "s2" })
        {
            var c = AddPrtgMember(order, "H1", "sensor-down", sensor);
            c.CreatedAt = DateTime.Now;
            _cases.Save(c);
        }
        var svc = Service(As(_alice.UserId, Capability.Handle));

        Assert.Equal(2, svc.HandlerSummary(_alice.UserId).NewTodayCases);
        Assert.Equal(1, Assert.Single(svc.ListForHandler(_alice.UserId, new WorkOrderListRequest()).Items).NewTodayHosts);
    }

    [Fact]
    public void MyBadge_ServerAdmin回全0不擲()
    {
        AddOrder(0);
        var badge = Service(FakeCurrentUser.ServerAdmin()).MyBadge();

        Assert.Equal(0, badge.ActiveWorkOrders);
        Assert.Equal(0, badge.ActiveMembers);
        Assert.Equal(0, badge.OverdueMembers);
        Assert.Equal(0, badge.UnrepliedWorkOrders);
    }

    // ── 暫停單（回饋第 47 輪 B-2b）──────────────────────────────────────────────────

    /// <summary>以今天為基準設定靜音：每筆 (來源, 事件編號, 起日, 迄日)</summary>
    private void Mute(params (string Source, int EventId, DateTime From, DateTime To)[] mutes) =>
        _exclusionSource = new FixedIssueExclusionSource(IssueExclusion.From(
            mutes.GroupBy(m => (m.Source, m.EventId)).Select(g => new IssueProfile
            {
                SourceName = g.Key.Source, EventId = g.Key.EventId,
                Mutes = g.Select(m => new MuteInterval { From = m.From, To = m.To }).ToList()
            }).ToList(),
            DateTime.Today));

    private static readonly DateTime Today = DateTime.Today;

    [Fact]
    public void 處理人清單預設排除暫停單_HandlerSummary另計PausedWorkOrders()
    {
        var paused = AddOrder(_alice.UserId);
        var normal = AddOrder(_alice.UserId, source: "net", eventId: 99);
        Mute((Source, EventId, Today.AddDays(-1), Today.AddDays(3)));
        var svc = Service(As(_alice.UserId, Capability.Handle));

        var list = svc.ListForHandler(_alice.UserId, new WorkOrderListRequest());
        var summary = svc.HandlerSummary(_alice.UserId);
        var badge = svc.MyBadge();

        Assert.Equal(new[] { normal }, Ids(list));
        Assert.Equal(1, list.Total);
        Assert.Equal(1, summary.ActiveWorkOrders);
        Assert.Equal(1, summary.PausedWorkOrders);
        Assert.Equal(1, badge.PausedWorkOrders);
        Assert.Equal(1, badge.ActiveWorkOrders);
        Assert.NotEqual(paused, normal);
    }

    [Fact]
    public void HandlerSummary四個數字排除暫停單的成員()
    {
        var paused = AddOrder(_alice.UserId);
        var normal = AddOrder(_alice.UserId, source: "net", eventId: 99, replied: Today);
        AddMember(paused, "H1", IssueHandlingStatuses.InProgress, due: Today.AddDays(-1));
        AddMember(paused, "H2", IssueHandlingStatuses.Open);
        AddMember(normal, "H3", IssueHandlingStatuses.Open);
        Mute((Source, EventId, Today, Today));
        var svc = Service(As(_alice.UserId, Capability.Handle));

        var s = svc.HandlerSummary(_alice.UserId);

        Assert.Equal(1, s.ActiveWorkOrders);
        Assert.Equal(1, s.ActiveMembers);
        Assert.Equal(0, s.OverdueMembers);
        Assert.Equal(0, s.UnrepliedWorkOrders);
        Assert.Equal(1, s.PausedWorkOrders);
    }

    /// <summary>
    /// K2：我的交辦（處理人頁）排除靜音暫停的單，負載看板不扣。同一份資料下兩個數字的差，單數等於 PausedWorkOrders、
    /// 台數等於暫停單底下的進行中成員數；沒有暫停單時兩邊相等（邊界另一側）。
    /// </summary>
    [Fact]
    public void 我的交辦與負載看板的差等於靜音暫停的單()
    {
        var paused = AddOrder(_alice.UserId);
        var normal = AddOrder(_alice.UserId, source: "net", eventId: 99);
        AddMember(paused, "H1", IssueHandlingStatuses.InProgress);
        AddMember(paused, "H2", IssueHandlingStatuses.Open);
        AddMember(normal, "H3", IssueHandlingStatuses.Open);

        var svc = Service(As(_alice.UserId, Capability.Handle));
        var boardBefore = _orders.LoadBoard().Single(l => l.HandlerId == _alice.UserId);
        var before = svc.HandlerSummary(_alice.UserId);
        Assert.Equal(boardBefore.ActiveWorkOrders, before.ActiveWorkOrders);   // 沒有靜音：相等
        Assert.Equal(boardBefore.ActiveMembers, before.ActiveMembers);

        Mute((Source, EventId, Today.AddDays(-1), Today.AddDays(3)));
        svc = Service(As(_alice.UserId, Capability.Handle));
        var board = _orders.LoadBoard().Single(l => l.HandlerId == _alice.UserId);
        var mine = svc.HandlerSummary(_alice.UserId);

        Assert.Equal(2, board.ActiveWorkOrders);
        Assert.Equal(1, mine.ActiveWorkOrders);
        Assert.Equal(board.ActiveWorkOrders - mine.ActiveWorkOrders, mine.PausedWorkOrders);
        Assert.Equal(3, board.ActiveMembers);
        Assert.Equal(1, mine.ActiveMembers);
        Assert.Equal(2, board.ActiveMembers - mine.ActiveMembers);   // 暫停單底下的 H1、H2
    }

    [Fact]
    public void 處理人清單Paused_only只列暫停單_include全列()
    {
        var paused = AddOrder(_alice.UserId);
        var normal = AddOrder(_alice.UserId, source: "net", eventId: 99);
        Mute((Source, EventId, Today.AddDays(-1), Today.AddDays(3)));
        var svc = Service(As(_alice.UserId, Capability.Handle));

        var only = svc.ListForHandler(_alice.UserId, new WorkOrderListRequest { Paused = "only" });
        var include = svc.ListForHandler(_alice.UserId, new WorkOrderListRequest { Paused = "include" });

        Assert.Equal(new[] { paused }, Ids(only));
        Assert.True(only.Items.Single().Paused);
        Assert.Equal(new[] { normal, paused }.OrderBy(x => x), Ids(include).OrderBy(x => x));
    }

    [Fact]
    public void 總覽預設列出暫停單_Paused與MutedUntil正確()
    {
        var paused = AddOrder(_alice.UserId);
        var normal = AddOrder(_bob.UserId, source: "net", eventId: 99);
        Mute((Source, EventId, Today.AddDays(-1), Today.AddDays(3)));
        var svc = Service(As(_stranger.UserId, Capability.ViewAll));

        var list = svc.List(new WorkOrderListRequest());
        var pausedRow = list.Items.Single(i => i.WorkOrderId == paused);
        var normalRow = list.Items.Single(i => i.WorkOrderId == normal);

        Assert.Equal(2, list.Total);
        Assert.True(pausedRow.Paused);
        Assert.Equal(Today.AddDays(3).ToString("yyyy-MM-dd"), pausedRow.MutedUntil);
        Assert.False(normalRow.Paused);
        Assert.Null(normalRow.MutedUntil);
        // 詳情 DTO 繼承列 DTO，同樣帶出
        var detail = svc.Get(paused);
        Assert.True(detail.Paused);
        Assert.Equal(pausedRow.MutedUntil, detail.MutedUntil);
    }

    [Fact]
    public void ResumedFromMute_到期昨天列出_8天前不列_目前又靜音中不列_已結案不列()
    {
        var yesterday = AddOrder(_alice.UserId);                                            // disk/153 迄日昨天
        var longAgo = AddOrder(_alice.UserId, source: "net", eventId: 99);                  // 迄日 8 天前
        var mutedAgain = AddOrder(_alice.UserId, source: "cron", eventId: 7);               // 曾到期、目前又靜音
        AddOrder(_bob.UserId, closed: Today.AddDays(-1));                                    // 同問題但已結案
        Mute((Source, EventId, Today.AddDays(-5), Today.AddDays(-1)),
             ("net", 99, Today.AddDays(-12), Today.AddDays(-8)),
             ("cron", 7, Today.AddDays(-6), Today.AddDays(-2)),
             ("cron", 7, Today, Today.AddDays(2)));
        var svc = Service(As(_stranger.UserId, Capability.ViewAll));

        var resumed = svc.List(new WorkOrderListRequest { ResumedFromMute = true, Status = "all" });
        var all = svc.List(new WorkOrderListRequest { Status = "all" });

        Assert.Equal(new[] { yesterday }, Ids(resumed));
        Assert.Equal(1, resumed.Total);
        Assert.Equal(Today.ToString("yyyy-MM-dd"), resumed.Items.Single().ResumedFromMuteAt);
        Assert.Null(all.Items.Single(i => i.WorkOrderId == longAgo).ResumedFromMuteAt);
        Assert.Null(all.Items.Single(i => i.WorkOrderId == mutedAgain).ResumedFromMuteAt);
        Assert.True(all.Items.Single(i => i.WorkOrderId == mutedAgain).Paused);
    }

    [Fact]
    public void ResumedFromMute_迄日7天前仍列出_分頁總數正確()
    {
        var a = AddOrder(_alice.UserId);
        var b = AddOrder(_bob.UserId);
        var c = AddOrder(_stranger.UserId);
        AddOrder(_alice.UserId, source: "net", eventId: 99);
        Mute((Source, EventId, Today.AddDays(-9), Today.AddDays(-7)));
        var svc = Service(As(_stranger.UserId, Capability.ViewAll));

        var page1 = svc.List(new WorkOrderListRequest { ResumedFromMute = true, PageSize = 2, Page = 1 });
        var page2 = svc.List(new WorkOrderListRequest { ResumedFromMute = true, PageSize = 2, Page = 2 });

        Assert.Equal(3, page1.Total);
        Assert.Equal(2, page1.Items.Count);
        Assert.Single(page2.Items);
        Assert.Equal(new[] { a, b, c }.OrderBy(x => x), Ids(page1).Concat(Ids(page2)).OrderBy(x => x));
        Assert.All(page1.Items, i => Assert.Equal(Today.AddDays(-6).ToString("yyyy-MM-dd"), i.ResumedFromMuteAt));
    }

    [Fact]
    public void 處理人清單排除暫停單後分頁總數正確()
    {
        AddOrder(_alice.UserId);
        AddOrder(_alice.UserId, source: "net", eventId: 99);
        AddOrder(_alice.UserId, source: "cron", eventId: 7);
        Mute((Source, EventId, Today, Today.AddDays(1)));
        var svc = Service(As(_alice.UserId, Capability.Handle));

        var page = svc.ListForHandler(_alice.UserId, new WorkOrderListRequest { PageSize = 1 });

        Assert.Equal(2, page.Total);
        Assert.Single(page.Items);
        Assert.False(page.Items.Single().Paused);
    }

    [Fact]
    public void 問題欄為null的單不受暫停影響()
    {
        var multi = _orders.Insert(new WorkOrder
        {
            SourceName = null, EventId = null, IssueLabel = "多問題", HandlerId = _alice.UserId,
            Origin = WorkOrderOrigins.Manual, ScopeKind = WorkOrderScopes.Hosts, CreatedByAccount = "admin",
            CreatedAt = Today.AddHours(-1)
        });
        AddOrder(_alice.UserId);
        Mute((Source, EventId, Today, Today.AddDays(1)));
        var svc = Service(As(_alice.UserId, Capability.Handle));

        var list = svc.ListForHandler(_alice.UserId, new WorkOrderListRequest());
        var only = svc.ListForHandler(_alice.UserId, new WorkOrderListRequest { Paused = "only" });

        Assert.Equal(new[] { multi }, Ids(list));
        Assert.False(list.Items.Single().Paused);
        Assert.Null(list.Items.Single().MutedUntil);
        Assert.DoesNotContain(multi, Ids(only));
        Assert.Equal(1, svc.HandlerSummary(_alice.UserId).ActiveWorkOrders);
    }

    // ── 未讀回覆（WorkOrder.HasUnreadReply／seen／unread-count／UnreadOnly）────────────────

    private void ReplyAt(long orderId, DateTime at)
    {
        var order = _orders.Get(orderId)!;
        order.LastReplyAt = at;
        _orders.Save(order);
    }

    [Fact]
    public void 未讀回覆_回覆後為未讀_Assign開啟後清空_再回覆又變未讀()
    {
        var id = AddOrder(_alice.UserId, createdAt: DateTime.Now.AddHours(-3), replied: DateTime.Now.AddHours(-1));
        var svc = Service(As(_bob.UserId, Capability.Assign));

        Assert.True(_orders.Get(id)!.HasUnreadReply);
        Assert.True(svc.List(new WorkOrderListRequest()).Items.Single().UnreadReply);
        Assert.Equal(1, svc.UnreadCount().Count);

        svc.MarkSeen(id);

        Assert.NotNull(_orders.Get(id)!.AdminSeenAt);
        Assert.False(_orders.Get(id)!.HasUnreadReply);
        Assert.False(svc.List(new WorkOrderListRequest()).Items.Single().UnreadReply);
        Assert.Equal(0, svc.UnreadCount().Count);

        ReplyAt(id, DateTime.Now.AddMinutes(5));

        Assert.True(_orders.Get(id)!.HasUnreadReply);
        Assert.True(svc.List(new WorkOrderListRequest()).Items.Single().UnreadReply);
        Assert.Equal(1, svc.UnreadCount().Count);
    }

    [Fact]
    public void 未讀回覆_上報數只計含上報中進行中成員的未讀單()
    {
        var svc = Service(As(_bob.UserId, Capability.Assign));
        // 未讀且有上報中成員（另有一個處理中成員，同一張單只算一張）
        var escalated = AddOrder(_alice.UserId, source: "Disk", eventId: 1, createdAt: DateTime.Now.AddHours(-3), replied: DateTime.Now.AddHours(-1));
        AddMember(escalated, "HOST-A", IssueHandlingStatuses.Escalated);
        AddMember(escalated, "HOST-B", IssueHandlingStatuses.Escalated);
        AddMember(escalated, "HOST-C", IssueHandlingStatuses.InProgress);
        // 未讀但沒有上報中成員
        var plain = AddOrder(_alice.UserId, source: "Disk", eventId: 2, createdAt: DateTime.Now.AddHours(-3), replied: DateTime.Now.AddHours(-1));
        AddMember(plain, "HOST-D", IssueHandlingStatuses.InProgress);
        // 上報中成員已結案：不算上報
        var closedMember = AddOrder(_alice.UserId, source: "Disk", eventId: 3, createdAt: DateTime.Now.AddHours(-3), replied: DateTime.Now.AddHours(-1));
        AddMember(closedMember, "HOST-E", IssueHandlingStatuses.Escalated, closed: DateTime.Now.AddMinutes(-30));

        var result = svc.UnreadCount();

        Assert.Equal(3, result.Count);
        Assert.Equal(1, result.Escalated);
    }

    [Fact]
    public void 未讀回覆_有上報但已讀不算_沒有任何上報時為0()
    {
        var svc = Service(As(_bob.UserId, Capability.Assign));
        var id = AddOrder(_alice.UserId, createdAt: DateTime.Now.AddHours(-3), replied: DateTime.Now.AddHours(-1));
        AddMember(id, "HOST-A", IssueHandlingStatuses.Escalated);
        Assert.Equal(1, svc.UnreadCount().Escalated);

        svc.MarkSeen(id);

        var seen = svc.UnreadCount();
        Assert.Equal(0, seen.Count);
        Assert.Equal(0, seen.Escalated);

        var none = AddOrder(_alice.UserId, source: "Disk", eventId: 9, createdAt: DateTime.Now.AddHours(-3), replied: DateTime.Now.AddHours(-1));
        AddMember(none, "HOST-Z", IssueHandlingStatuses.InProgress);
        Assert.Equal(1, svc.UnreadCount().Count);
        Assert.Equal(0, svc.UnreadCount().Escalated);
    }

    [Fact]
    public void 未讀回覆_ViewAll無Assign呼叫seen_不寫入AdminSeenAt()
    {
        var id = AddOrder(_alice.UserId, createdAt: DateTime.Now.AddHours(-3), replied: DateTime.Now.AddHours(-1));

        Service(As(_bob.UserId, Capability.ViewAll)).MarkSeen(id);

        Assert.Null(_orders.Get(id)!.AdminSeenAt);
        Assert.True(_orders.Get(id)!.HasUnreadReply);
    }

    [Fact]
    public void 未讀回覆_處理人本人開自己的單呼叫seen_不寫入且不擲()
    {
        var id = AddOrder(_alice.UserId, createdAt: DateTime.Now.AddHours(-3), replied: DateTime.Now.AddHours(-1));

        Service(As(_alice.UserId, Capability.Handle)).MarkSeen(id);

        Assert.Null(_orders.Get(id)!.AdminSeenAt);
    }

    [Fact]
    public void 未讀回覆_詳情GET不寫入任何已讀()
    {
        var id = AddOrder(_alice.UserId, createdAt: DateTime.Now.AddHours(-3), replied: DateTime.Now.AddHours(-1));

        var detail = Service(As(_bob.UserId, Capability.Assign)).Get(id);

        Assert.True(detail.UnreadReply);
        Assert.Null(_orders.Get(id)!.AdminSeenAt);
    }

    [Fact]
    public void 未讀回覆_seen對不存在的單404_無權檢視403()
    {
        var id = AddOrder(_alice.UserId, createdAt: DateTime.Now.AddHours(-3), replied: DateTime.Now.AddHours(-1));

        Assert.Equal(ApiErrorCodes.NotFound,
            Assert.Throws<DomainException>(() => Service(As(_bob.UserId, Capability.Assign)).MarkSeen(9999)).Code);
        Assert.Equal(ApiErrorCodes.Forbidden,
            Assert.Throws<DomainException>(() => Service(As(_stranger.UserId)).MarkSeen(id)).Code);
    }

    [Fact]
    public void 未讀回覆_UnreadOnly只回未讀的單_已結案與未回覆都不算()
    {
        var unread = AddOrder(_alice.UserId, "disk", 1, DateTime.Now.AddHours(-3), DateTime.Now.AddHours(-1));
        var seen = AddOrder(_alice.UserId, "disk", 2, DateTime.Now.AddHours(-3), DateTime.Now.AddHours(-2));
        _orders.MarkAdminSeen(seen, DateTime.Now.AddHours(-1));
        AddOrder(_alice.UserId, "disk", 3, DateTime.Now.AddHours(-3));
        AddOrder(_alice.UserId, "disk", 4, DateTime.Now.AddHours(-3), DateTime.Now.AddHours(-1), closed: DateTime.Now);
        var svc = Service(As(_bob.UserId, Capability.Assign));

        var list = svc.List(new WorkOrderListRequest { Status = "all", UnreadOnly = true });

        Assert.Equal(new[] { unread }, Ids(list));
        Assert.Equal(1, svc.UnreadCount().Count);
        Assert.Equal(4, svc.List(new WorkOrderListRequest { Status = "all" }).Total);
    }

    [Fact]
    public void 未讀回覆_從未開啟過時以建立時間為基準_回覆晚於建立才算未讀()
    {
        var created = DateTime.Now.AddHours(-3);
        var replyEqualsCreated = AddOrder(_alice.UserId, "disk", 1, created, created);

        Assert.False(_orders.Get(replyEqualsCreated)!.HasUnreadReply);
        Assert.Equal(0, Service(As(_bob.UserId, Capability.Assign)).UnreadCount().Count);
    }

    // ── 停用主機（第 76-2 輪批次 D-2）──────────────────────────────────────────

    private void SetHostActive(string name, bool active)
    {
        var host = _hosts.FindByName(name)!;
        host.Active = active;
        _hosts.Upsert(host);
    }

    [Fact]
    public void 停用主機_摘要與總覽台數不含它_成員列標記_重新啟用後恢復()
    {
        var id = AddOrder(_alice.UserId);
        AddMember(id, "HOST-A", IssueHandlingStatuses.InProgress);
        AddMember(id, "HOST-B", IssueHandlingStatuses.Escalated);
        var svc = Service(As(_alice.UserId, Capability.Handle));
        Assert.Equal(2, svc.HandlerSummary(_alice.UserId).ActiveMembers);

        SetHostActive("HOST-B", false);

        Assert.Equal(1, svc.HandlerSummary(_alice.UserId).ActiveMembers);
        Assert.Equal(1, svc.MyBadge().ActiveMembers);
        var row = Assert.Single(svc.ListForHandler(_alice.UserId, new WorkOrderListRequest { Status = "all" }).Items);
        Assert.Equal((2, 1, 1, 0), (row.Counts.Total, row.Counts.Active, row.Counts.ActiveOnDisabledHosts, row.Counts.Escalated));
        var detail = svc.Get(id);
        Assert.Equal(1, detail.Counts.ActiveOnDisabledHosts);
        var members = svc.Members(id, "all", 1, 50).Items;
        Assert.Equal(new[] { "HOST-B" }, members.Where(m => m.HostDisabled).Select(m => m.HostName));

        SetHostActive("HOST-B", true);

        Assert.Equal(2, svc.HandlerSummary(_alice.UserId).ActiveMembers);
        Assert.DoesNotContain(svc.Members(id, "all", 1, 50).Items, m => m.HostDisabled);
        Assert.Equal(0, svc.Get(id).Counts.ActiveOnDisabledHosts);
    }

    // ── 處理人看不到的台數（D8）────────────────────────────────────────────────

    [Fact]
    public void 詳情_處理人看不到的台數以讀取時的可見範圍計算_都看得到為0()
    {
        var id = AddOrder(_alice.UserId);
        AddMember(id, "HOST-A", IssueHandlingStatuses.InProgress);
        AddMember(id, "HOST-B", IssueHandlingStatuses.Open);
        var closedMember = AddMember(id, "HOST-C", IssueHandlingStatuses.Resolved, closed: DateTime.Now);
        var a = _hosts.FindByName("HOST-A")!.HostId;
        var b = _hosts.FindByName("HOST-B")!.HostId;
        var c = _hosts.FindByName("HOST-C")!.HostId;

        // 處理人（visibility 替身對任何人都回這份集合）看得到 A、B → 0；已結案成員不算
        Assert.Equal(0, Service(As(_stranger.UserId, Capability.Assign), a, b, c).Get(id).HandlerUnseenMemberCount);
        // 只看得到 A → B 看不到＝1
        Assert.Equal(1, Service(As(_stranger.UserId, Capability.Assign), a).Get(id).HandlerUnseenMemberCount);
        // 什麼都看不到 → 兩台進行中都看不到＝2（HOST-C 已結案不算）
        Assert.Equal(2, Service(As(_stranger.UserId, Capability.Assign)).Get(id).HandlerUnseenMemberCount);
        Assert.NotNull(closedMember);
    }

    [Fact]
    public void 詳情_停用主機與已結案單不算進處理人看不到的台數()
    {
        var id = AddOrder(_alice.UserId);
        AddMember(id, "HOST-A", IssueHandlingStatuses.InProgress);
        AddMember(id, "HOST-B", IssueHandlingStatuses.Open);
        SetHostActive("HOST-B", false);
        var a = _hosts.FindByName("HOST-A")!.HostId;

        // 看得到 A；B 已停用不計入台數 → 0
        Assert.Equal(0, Service(As(_stranger.UserId, Capability.Assign), a).Get(id).HandlerUnseenMemberCount);

        var closedId = AddOrder(_bob.UserId, "other", 7, closed: DateTime.Now);
        Assert.Equal(0, Service(As(_stranger.UserId, Capability.Assign)).Get(closedId).HandlerUnseenMemberCount);
    }

    [Fact]
    public void Paused值域外回Validation()
    {
        var svc = Service(As(_alice.UserId, Capability.Handle));

        Assert.Equal(ApiErrorCodes.ValidationFailed,
            Assert.Throws<DomainException>(() => svc.List(new WorkOrderListRequest { Paused = "bogus" })).Code);
        Assert.Equal(ApiErrorCodes.ValidationFailed,
            Assert.Throws<DomainException>(() => svc.ListForHandler(_alice.UserId, new WorkOrderListRequest { Paused = "bogus" })).Code);
    }
}
