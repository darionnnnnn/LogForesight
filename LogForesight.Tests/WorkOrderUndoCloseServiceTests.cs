using LogForesight.Core.Persistence;
using LogForesight.Core.Time;
using LogForesight.Web.Auth;
using LogForesight.Web.Models;
using LogForesight.Web.Models.Dto;
using LogForesight.Web.Services;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace LogForesight.Tests;

/// <summary>撤回結案與手動改單日提示的 Web 層共用組裝：協調器、單頁查詢、撤回服務、問題標記服務都用 production 版，store 用記憶體替身</summary>
internal sealed class UndoCloseWorld
{
    public static readonly DateTime Today = new(2026, 11, 20);
    public static readonly DateTime D1 = Today.AddDays(-2);
    public static readonly DateTime D2 = Today.AddDays(-1);

    public readonly FakeTimeProvider Clock;
    public readonly FakeHostStore Hosts = new();
    public readonly FakeUserStore Users = new();
    public readonly FakeIssueCaseStore Cases = new();
    public readonly FakeIssueHandlingStore Rows = new();
    public readonly FakeHandlingStore Log = new();
    public readonly FakeNoiseMarkStore NoiseMarks = new();
    public readonly FakeIssueAggregateQuery Aggregates = new();
    public readonly RecordingAuditService Audit = new();
    public readonly FakeSystemSettingsStore Settings = new();
    public readonly FakeRecordRepository Records;
    public readonly FakeWorkOrderStore Orders;
    public readonly IssueCaseCoordinator CaseCoordinator;
    public readonly WorkOrderCoordinator Coordinator;
    public readonly WebUser Alice;
    public readonly WebUser Bob;

    public UndoCloseWorld()
    {
        Clock = new FakeTimeProvider(new DateTimeOffset(
            TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(Today.AddHours(10), DateTimeKind.Unspecified), TimeZoneInfo.Local), TimeSpan.Zero));
        Clock.SetLocalTimeZone(TimeZoneInfo.Local);
        Records = new FakeRecordRepository(Hosts);
        Orders = new FakeWorkOrderStore(Cases, Clock);
        CaseCoordinator = new IssueCaseCoordinator(Cases, Rows, Log, Records, Hosts, new FakeIssueOwnerStore());
        Coordinator = new WorkOrderCoordinator(Orders, Cases, Rows, CaseCoordinator, Log, Hosts);
        Alice = Users.Upsert(new WebUser { Account = "DOMAIN\\alice", DisplayName = "愛麗絲", Active = true });
        Bob = Users.Upsert(new WebUser { Account = "DOMAIN\\bob", DisplayName = "鮑伯", Active = true });
    }

    public static LogIssueSignature Issue(int eventId = 153) =>
        new() { LogName = "System", Source = "disk", EventId = eventId, EntryType = LogEntryType.Error };

    public static string Key(int eventId = 153) => IssueSignatureKey.For(Issue(eventId));

    public WebHost Host(string name) => Hosts.FindByName(name)!;

    public long Order(WebUser handler, int eventId, IssueSeverity severity, params string[] hosts)
    {
        foreach (var name in hosts)
        {
            if (Hosts.FindByName(name) == null)
            {
                Hosts.Upsert(new WebHost { HostName = name });
                foreach (var day in new[] { D1, D2 }) Records.AddRecord(name, day, Issue(153), Issue(154));
            }
            Aggregates.LatestOccurrencesResult.Add(new HostIssueOccurrence
            {
                HostId = Host(name).HostId, IssueKey = Key(eventId), LastSeen = D2, SeverityRank = (int)severity
            });
        }
        return Coordinator.Create(new WorkOrderCreateRequest
        {
            Source = "disk", EventId = eventId, IssueLabel = $"disk {eventId}", HandlerId = handler.UserId,
            Members = hosts.Select(h => new WorkOrderMember { HostName = h, IssueKey = Key(eventId), IssueLabel = $"disk {eventId}", TriggerDate = D2 }).ToList(),
            Actor = new WorkOrderActor { ActorAccount = "boss", OccurredAt = Tick() }
        }).WorkOrderId;
    }

    public DateTime Tick() { Clock.Advance(TimeSpan.FromMinutes(1)); return Clock.LocalNow(); }

    public void Reply(long order, WebUser user, string status, DateTime? at = null) =>
        Coordinator.Reply(order, null, status, "說明", null, new WorkOrderActor { ActorId = user.UserId, ActorAccount = user.Account, OccurredAt = at ?? Tick() });

    public static ICurrentUser As(WebUser user, params Capability[] caps) => FakeCurrentUser.ForUser(user.UserId, caps);

    public WorkOrderQueryService Query(ICurrentUser user) => new(
        Orders, Cases, Users, Hosts, new FakeHostGroupStore(), new FakeRuleStore(), new AlwaysVisibleService(Hosts), user,
        new UserDisplayNameService(Settings), new FixedIssueExclusionSource(IssueExclusion.None), new FakeUserGroupStore(),
        Records, Clock, null, Rows, Aggregates);

    public WorkOrderUndoCloseService Undo(ICurrentUser user) =>
        new(Coordinator, Query(user), Orders, NoiseMarks, new FakeRuleStore(), user, Audit, Clock);

    public IssueHandlingCommandService Marks(ICurrentUser user)
    {
        var names = new UserDisplayNameService(Settings);
        var owners = new FakeIssueOwnerStore();
        return new IssueHandlingCommandService(
            Log, Rows, Cases, CaseCoordinator, Coordinator, NoiseMarks, Records, Hosts, Users, new AlwaysVisibleService(Hosts), user, Audit,
            new HandlingProgressCalculator(Rows, Log, Cases, Settings, new FixedIssueExclusionSource(IssueExclusion.None)),
            new UserCapabilityResolver(new FakeUserGroupStore(), Hosts, owners),
            new IssueOwnerAdminService(owners, new FakeIssueAggregateQuery(), Users, Audit, user, names, Orders, Coordinator, TestPermissionStamps.Shared, new FakeRuleStore()),
            names, clock: Clock);
    }
}

/// <summary>撤回結案的 Web 層：單頁預覽、授權、新期限、稽核、已知雜訊記憶</summary>
public class WorkOrderUndoCloseServiceTests
{
    private readonly UndoCloseWorld _w = new();
    private ICurrentUser Alice => UndoCloseWorld.As(_w.Alice, Capability.Handle);

    private WorkOrderUndoCloseDto? Preview(long order, ICurrentUser? user = null) => _w.Query(user ?? Alice).Get(order).UndoClose;

    [Theory]
    [InlineData(IssueSeverity.High, 3)]
    [InlineData(IssueSeverity.Medium, 7)]
    [InlineData(IssueSeverity.Low, null)]
    public void 預覽帶台數結論與新期限_撤回寫入同一個期限_留一筆稽核(IssueSeverity severity, int? days)
    {
        var order = _w.Order(_w.Alice, 153, severity, "H1", "H2");
        _w.Reply(order, _w.Alice, IssueHandlingStatuses.FalsePositive);
        var due = days is { } d ? UndoCloseWorld.Today.AddDays(d) : (DateTime?)null;

        var preview = Preview(order)!;
        Assert.Equal((true, 2, "誤報", due, (string?)null), (preview.CanUndo, preview.Cases, preview.StatusText, preview.NewDueDate, preview.BlockedReason));

        _w.Tick();
        var result = _w.Undo(Alice).UndoClose(order, new WorkOrderUndoCloseRequest { ClosedAt = preview.ClosedAt!.Value });

        Assert.Equal((order, 2, true, due), (result.WorkOrderId, result.Cases, result.WorkOrderReopened, result.NewDueDate));
        Assert.All(_w.Cases.GetByWorkOrder(order, 0, 10), c => Assert.Equal((IssueHandlingStatuses.InProgress, due), (c.Status, c.DueDate)));
        var audit = Assert.Single(_w.Audit.Entries);
        Assert.Equal((AuditActions.WorkOrderUndoClose, "work_order", order.ToString()), (audit.Action, audit.TargetKind, audit.TargetId));
        Assert.Equal($"撤回交辦單 #{order}「disk EventId 153」的結案：2 件由「誤報」改回處理中", audit.Summary);
        Assert.Null(Preview(order));
    }

    [Fact]
    public void 結案時間經JSON來回後仍對得上()
    {
        var order = _w.Order(_w.Alice, 153, IssueSeverity.High, "H1");
        _w.Reply(order, _w.Alice, IssueHandlingStatuses.Resolved, UndoCloseWorld.Today.AddHours(11).AddTicks(1234567));
        _w.Clock.Advance(TimeSpan.FromHours(2));
        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var json = System.Text.Json.JsonSerializer.Serialize(new { Preview(order)!.ClosedAt }, options);

        _w.Undo(Alice).UndoClose(order, System.Text.Json.JsonSerializer.Deserialize<WorkOrderUndoCloseRequest>(json, options)!);

        Assert.Null(_w.Orders.Get(order)!.ClosedAt);
    }

    [Fact]
    public void 原因只給今天結案但被擋的本人看()
    {
        var order = _w.Order(_w.Alice, 153, IssueSeverity.High, "H1");
        Assert.Null(Preview(order));   // 還沒有任何結案

        _w.Coordinator.AdminClose(order, IssueHandlingStatuses.Resolved, "代結", new WorkOrderActor { ActorAccount = "boss", OccurredAt = _w.Tick() }, false);
        var blocked = Preview(order)!;
        Assert.False(blocked.CanUndo);
        Assert.Contains("由管理員代為結案", blocked.BlockedReason);
        Assert.Null(Preview(order, UndoCloseWorld.As(_w.Bob, Capability.Assign, Capability.Handle)));

        _w.Clock.Advance(TimeSpan.FromDays(1));
        Assert.Null(Preview(order));   // 隔天不再掛說明
    }

    [Fact]
    public void 非本人_管理員也擋_403零寫入()
    {
        var order = _w.Order(_w.Alice, 153, IssueSeverity.High, "H1");
        _w.Reply(order, _w.Alice, IssueHandlingStatuses.Resolved);
        var request = new WorkOrderUndoCloseRequest { ClosedAt = Preview(order)!.ClosedAt!.Value };

        var ex = Assert.Throws<DomainException>(() => _w.Undo(UndoCloseWorld.As(_w.Bob, Capability.Assign, Capability.Handle, Capability.ViewAll)).UndoClose(order, request));

        Assert.Equal(ApiErrorCodes.Forbidden, ex.Code);
        Assert.NotNull(_w.Orders.Get(order)!.ClosedAt);
        Assert.Empty(_w.Audit.Entries);
        Assert.Equal(ApiErrorCodes.NotFound, Assert.Throws<DomainException>(() => _w.Undo(Alice).UndoClose(999, request)).Code);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("other")]
    [InlineData("test-user")]   // 同一個人（FakeCurrentUser 的帳號）後來又標了一次
    public void 詳情頁標已知雜訊結案_撤回只刪那次結案寫的記憶(string? rewrittenBy)
    {
        var order = _w.Order(_w.Alice, 153, IssueSeverity.High, "H1");
        _w.Marks(Alice).SetIssueStatus(_w.Host("H1").HostId, UndoCloseWorld.D2, new SetIssueStatusRequest
        {
            IssueKey = UndoCloseWorld.Key(), Status = IssueHandlingStatuses.KnownNoise
        });
        Assert.NotNull(_w.NoiseMarks.Get("H1", UndoCloseWorld.Key()));
        if (rewrittenBy != null)
            _w.NoiseMarks.Save(new NoiseMark { HostName = "H1", IssueKey = UndoCloseWorld.Key(), MarkedByAccount = rewrittenBy, MarkedAt = _w.Tick() });
        _w.Tick();

        _w.Undo(Alice).UndoClose(order, new WorkOrderUndoCloseRequest { ClosedAt = Preview(order)!.ClosedAt!.Value });

        Assert.Equal(rewrittenBy != null, _w.NoiseMarks.Get("H1", UndoCloseWorld.Key()) != null);
        Assert.Null(_w.Cases.GetOpen("H1", UndoCloseWorld.Key())!.ClosedAt);
    }

    [Fact]
    public void 撤回後日層級狀態由逐日列推導回處理中()
    {
        var order = _w.Order(_w.Alice, 153, IssueSeverity.High, "H1");
        var progress = new HandlingProgressCalculator(_w.Rows, _w.Log, _w.Cases, _w.Settings, new FixedIssueExclusionSource(IssueExclusion.None));
        int Closed() => progress.ComputeProgress(_w.Host("H1"), UndoCloseWorld.D2, _w.Records.GetOne(_w.Host("H1").HostId, UndoCloseWorld.D2)!).Closed;
        var before = Closed();
        _w.Reply(order, _w.Alice, IssueHandlingStatuses.Resolved);
        Assert.Equal(before + 1, Closed());

        _w.Tick();
        _w.Undo(Alice).UndoClose(order, new WorkOrderUndoCloseRequest { ClosedAt = Preview(order)!.ClosedAt!.Value });

        Assert.Equal(before, Closed());
    }
}
