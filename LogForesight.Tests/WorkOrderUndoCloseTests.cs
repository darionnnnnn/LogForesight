using LogForesight.Core.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 撤回結案（<see cref="WorkOrderCoordinator.UndoClose"/>、<see cref="WorkOrderUndoClosePlan"/>、
/// <see cref="CaseDayModes.UndoClose"/>）：交辦單、案件與逐日列用真的 SQLite store，時間一律由 <see cref="_now"/> 給定。
/// 每個成功案例收尾都執行 <c>tools/db-invariants.sql</c> 本身，十項全為 0。
/// </summary>
public sealed class WorkOrderUndoCloseTests : IDisposable
{
    private const string Source = "disk";
    private const int EventId = 153;
    private const long Alice = 1;
    private const long Bob = 2;
    private const long Boss = 9;

    private static readonly DateTime Today = new(2026, 11, 20);
    private static readonly DateTime D1 = Today.AddDays(-3);
    private static readonly DateTime D2 = Today.AddDays(-2);
    private static readonly DateTime D3 = Today.AddDays(-1);
    private static readonly DateTime NewDue = Today.AddDays(3);
    private static readonly string IssueKey = IssueSignatureKey.For("System", Source, EventId, LogEntryType.Error);

    private readonly EfSqliteFixture _fx = new();
    private readonly FakeHostStore _hosts = new();
    private readonly FakeAnalysisRecordQuery _records = new();
    private readonly EfIssueCaseStore _cases;
    private readonly EfIssueHandlingStore _rows;
    private readonly CaseDaySyncTests.RecordingHandlingStore _log = new();
    private readonly EfWorkOrderStore _orders;
    private readonly IssueCaseCoordinator _caseCoordinator;
    private readonly WorkOrderCoordinator _coordinator;
    private DateTime _now = Today.AddHours(9);

    public WorkOrderUndoCloseTests()
    {
        _cases = new EfIssueCaseStore(_fx.NewContext);
        _rows = new EfIssueHandlingStore(_fx.NewContext);
        _orders = new EfWorkOrderStore(_fx.NewContext);
        _caseCoordinator = new IssueCaseCoordinator(_cases, _rows, _log, _records, _hosts, new FakeIssueOwnerStore());
        _coordinator = new WorkOrderCoordinator(_orders, _cases, _rows, _caseCoordinator, _log, _hosts);
    }

    public void Dispose() => _fx.Dispose();

    // ── 組裝 ────────────────────────────────────────────────────────────────

    private DateTime Tick() => _now = _now.AddMinutes(1);

    private WorkOrderActor By(long user) => new() { ActorId = user, ActorAccount = "u" + user, OccurredAt = Tick() };

    private static LogIssueSignature Issue() => new()
    {
        LogName = "System", Source = Source, EventId = EventId, EntryType = LogEntryType.Error, Severity = IssueSeverity.High
    };

    private void HostDays(string host, params DateTime[] dates)
    {
        var h = _hosts.FindByName(host) ?? _hosts.Upsert(new WebHost { HostName = host });
        foreach (var date in dates)
            _records.Add(new DailyAnalysisRecord { Date = date, HostId = h.HostId, Host = host, TopIssues = new List<LogIssueSignature> { Issue() } });
    }

    private long Order(long handler, params string[] hosts)
    {
        foreach (var host in hosts.Where(h => _hosts.FindByName(h) == null)) HostDays(host, D1, D2, D3);
        return _coordinator.Create(new WorkOrderCreateRequest
        {
            Source = Source, EventId = EventId, IssueLabel = "disk 153", HandlerId = handler, DueDate = Today.AddDays(1),
            Members = hosts.Select(h => new WorkOrderMember { HostName = h, IssueKey = IssueKey, IssueLabel = "disk 153", TriggerDate = D3 }).ToList(),
            Actor = By(Boss)
        }).WorkOrderId;
    }

    private IssueCase Case(long order, string host) => _cases.GetByWorkOrder(order, 0, 500).Single(c => c.HostName == host);

    private DateTime Reply(long order, string status, params string[] hosts) => ReplyAs(Alice, order, status, hosts);

    private DateTime ReplyAs(long user, long order, string status, params string[] hosts)
    {
        var actor = By(user);
        _coordinator.Reply(order, hosts.Select(h => Case(order, h).CaseId).ToList(), status, "回覆說明", null, actor);
        return actor.OccurredAt;
    }

    private WorkOrderUndoClosePlan Plan(long order, long user = Alice) =>
        WorkOrderUndoClosePlan.For(_orders.Get(order)!, user, _now, _orders, _cases);

    private WorkOrderUndoCloseResult Undo(long order, long user = Alice) =>
        _coordinator.UndoClose(order, Plan(order, user).ClosedAt ?? default, NewDue, By(user));

    private string StatusesOf(string host) =>
        string.Join(",", _rows.GetMany(new[] { host }, D1.AddDays(-30), Today).OrderBy(r => r.Date).Select(r => r.Status));

    /// <summary>執行 db-invariants.sql 本身；回傳不為 0 的項目</summary>
    private List<string> Violations()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        var sql = File.ReadAllText(Path.Combine(dir!.FullName, "LogForesight.Tests", "tools", "db-invariants.sql"));

        var bad = new List<string>();
        var checks = 0;
        using var ctx = _fx.NewContext();
        using var command = ctx.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        do
        {
            while (reader.Read())
            {
                checks++;
                if (reader.GetInt64(1) != 0) bad.Add($"{reader.GetString(0)}={reader.GetInt64(1)}");
            }
        } while (reader.NextResult());
        Assert.Equal(10, checks);
        return bad;
    }

    private void AssertBlocked(long order, string reasonPart, bool show = true, long user = Alice)
    {
        var plan = Plan(order, user);
        Assert.False(plan.CanUndo);
        Assert.Contains(reasonPart, plan.BlockedReason);
        Assert.Equal(show, plan.ShowBlockedReason);
        Assert.Empty(plan.Batch);

        var closedAt = _cases.GetByWorkOrder(order, 0, 500).Max(c => c.ClosedAt) ?? _now;
        var before = Snapshot();
        var ex = Assert.Throws<WorkOrderRuleException>(() => _coordinator.UndoClose(order, closedAt, NewDue, By(user)));
        Assert.Contains(reasonPart, ex.Message);
        Assert.Equal(before, Snapshot());
    }

    private string Snapshot()
    {
        using var ctx = _fx.NewContext();
        return string.Join("|", ctx.IssueCases.OrderBy(c => c.CaseId).AsEnumerable().Select(c => $"{c.CaseId}{c.Status}{c.ClosedAt:o}{c.UpdatedAt:o}{c.DueDate:o}"))
               + string.Join("|", ctx.WorkOrders.OrderBy(o => o.WorkOrderId).ToList().Select(o => $"{o.WorkOrderId}{o.ClosedAt:o}{o.ClosedReason}{o.UpdatedAt:o}{o.DueDate:o}#{_orders.ListEvents(o.WorkOrderId).Count}"))
               + string.Join("|", _hosts.GetAll().Select(h => h.HostName + StatusesOf(h.HostName)));
    }

    // ── 可以撤回 ─────────────────────────────────────────────────────────────

    [Fact]
    public void 今天結案5台_前一天結案3台_只撤回5台_單重開_5台都有新期限()
    {
        var order = Order(Alice, "Y1", "Y2", "Y3", "T1", "T2", "T3", "T4", "T5");
        _now = D3.AddHours(9);
        Reply(order, IssueHandlingStatuses.Resolved, "Y1", "Y2", "Y3");
        _now = Today.AddHours(10);
        Reply(order, IssueHandlingStatuses.FalsePositive, "T1", "T2", "T3", "T4", "T5");
        Assert.NotNull(_orders.Get(order)!.ClosedAt);
        Assert.Equal(5, Plan(order).Batch.Count);

        var result = Undo(order);

        Assert.Equal(5, result.Members.Count);
        Assert.Equal(IssueHandlingStatuses.FalsePositive, result.ClosedStatus);
        Assert.True(result.WorkOrderReopened);
        var saved = _orders.Get(order)!;
        Assert.Null(saved.ClosedAt);
        Assert.Null(saved.ClosedReason);
        Assert.Equal(NewDue, saved.DueDate);
        foreach (var host in new[] { "T1", "T2", "T3", "T4", "T5" })
        {
            var c = Case(order, host);
            Assert.Equal((IssueHandlingStatuses.InProgress, (DateTime?)null, (DateTime?)NewDue, (string?)null), (c.Status, c.ClosedAt, c.DueDate, c.Note));
            Assert.Equal("in_progress,in_progress,in_progress", StatusesOf(host));
            Assert.All(_rows.GetByCase(c.CaseId), r => Assert.Equal((NewDue, null), (r.DueDate!.Value, r.Note)));
        }
        foreach (var host in new[] { "Y1", "Y2", "Y3" })
        {
            Assert.Equal(IssueHandlingStatuses.Resolved, Case(order, host).Status);
            Assert.Equal("resolved,resolved,resolved", StatusesOf(host));
        }
        Assert.Empty(Violations());
    }

    [Fact]
    public void 撤回留下單歷程與逐日歷程()
    {
        var order = Order(Alice, "H1");
        Reply(order, IssueHandlingStatuses.WontFix, "H1");

        Undo(order);

        var evt = Assert.Single(_orders.ListEvents(order), e => e.Action == WorkOrderEventActions.CloseUndone);
        Assert.Equal((Alice, 0, $"wont_fix（1 件），新期限 {NewDue:yyyy-MM-dd}"), (evt.ActorId, evt.MemberDelta, evt.Note));
        var logs = _log.Logs.Where(l => l.Action == HandlingActions.CaseCloseUndone).ToList();
        Assert.Equal(new[] { D1, D2, D3 }, logs.Select(l => l.Date).Order());
        Assert.All(logs, l => Assert.Equal((Alice, IssueHandlingStatuses.InProgress, $"新期限 {NewDue:yyyy-MM-dd}"), (l.ActorId, l.Status, l.Note)));
    }

    [Fact]
    public void 結案後又把別台更新為處理中_仍能撤回結案那一批()
    {
        var order = Order(Alice, "H1", "H2", "H3");
        Reply(order, IssueHandlingStatuses.Resolved, "H1", "H2");
        Reply(order, IssueHandlingStatuses.InProgress, "H3");
        var dueBefore = _orders.Get(order)!.DueDate;

        var result = Undo(order);

        Assert.Equal(new[] { "H1", "H2" }, result.Members.Select(m => m.HostName).Order());
        Assert.False(result.WorkOrderReopened);
        Assert.Equal(dueBefore, _orders.Get(order)!.DueDate);
        Assert.Empty(Violations());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 早就有結論的日子撤回後不變_其餘變處理中(bool writtenByThisCase)
    {
        HostDays("H1", D1, D2, D3);
        var order = Order(Alice, "H1");
        _rows.Save(new IssueHandling
        {
            HostName = "H1", Date = D1, IssueKey = IssueKey, Status = IssueHandlingStatuses.Resolved, Note = "早先處理", UpdatedAt = D2,
            CaseId = writtenByThisCase ? _cases.GetOpen("H1", IssueKey)!.CaseId : null
        });
        Reply(order, IssueHandlingStatuses.FalsePositive, "H1");
        Assert.Equal("resolved,false_positive,false_positive", StatusesOf("H1"));

        Undo(order);

        Assert.Equal("resolved,in_progress,in_progress", StatusesOf("H1"));
        Assert.Equal("早先處理", _rows.GetForDay("H1", D1).Single().Note);
        // 掛著本案件、時間卻不是這次結案的結案列是直接寫進去的異常資料（撤回前就不符一致性），這裡只看撤回不去動它
        if (!writtenByThisCase) Assert.Empty(Violations());
    }

    [Fact]
    public void 結案後手動改成別的結論的日子不動_手動清掉的日子回到處理中()
    {
        var order = Order(Alice, "H1");
        Reply(order, IssueHandlingStatuses.FalsePositive, "H1");
        _rows.Save(new IssueHandling { HostName = "H1", Date = D1, IssueKey = IssueKey, Status = IssueHandlingStatuses.KnownNoise, UpdatedAt = Tick() });
        _rows.Clear("H1", D2, IssueKey);

        Undo(order);

        Assert.Equal("known_noise,in_progress,in_progress", StatusesOf("H1"));
        Assert.Empty(Violations());
    }

    [Fact]
    public void 唯一的一天被手動清掉後撤回_案件仍有逐日列()
    {
        HostDays("H1", D3);
        var order = Order(Alice, "H1");
        Reply(order, IssueHandlingStatuses.FalsePositive, "H1");
        _rows.Clear("H1", D3, IssueKey);

        Undo(order);

        Assert.Equal("in_progress", StatusesOf("H1"));
        Assert.Empty(Violations());
    }

    [Fact]
    public void 取消的成員混在同一單_只撤回處理人結案的()
    {
        var order = Order(Alice, "H1", "H2");
        var at = Tick();
        _coordinator.Reply(order, new[] { Case(order, "H1").CaseId }, IssueHandlingStatuses.Resolved, null, null,
            new WorkOrderActor { ActorId = Alice, ActorAccount = "u1", OccurredAt = at });
        // 取消的時間刻意與結案相同：分辨靠取消旗標，不靠時間
        var cancelled = Case(order, "H2");
        cancelled.Cancelled = true;
        cancelled.Status = IssueHandlingStatuses.Open;
        cancelled.ClosedAt = at;
        _cases.Save(cancelled);

        Undo(order);

        Assert.Null(Case(order, "H1").ClosedAt);
        Assert.Equal(at, Case(order, "H2").ClosedAt);
        Assert.True(Case(order, "H2").Cancelled);
    }

    [Fact]
    public void 改派後兩人先後結案不同成員_只撤回目前處理人那一批_前手撤不了()
    {
        var order = Order(Alice, "H1", "H2");
        Reply(order, IssueHandlingStatuses.Resolved, "H1");
        _coordinator.Reassign(order, Bob, By(Boss));
        AssertBlocked(order, "只有處理人本人", show: false, user: Alice);
        AssertBlocked(order, "沒有可以撤回的結案", show: false, user: Bob);

        ReplyAs(Bob, order, IssueHandlingStatuses.WontFix, "H2");
        var result = Undo(order, Bob);

        Assert.Equal("H2", Assert.Single(result.Members).HostName);
        Assert.NotNull(Case(order, "H1").ClosedAt);
        Assert.Empty(Violations());
    }

    [Fact]
    public void 觀察期滿一鍵結案走回覆_可以撤回()
    {
        var order = Order(Alice, "H1");
        _coordinator.Reply(order, null, IssueHandlingStatuses.Observing, null, D3, By(Alice));
        _coordinator.Reply(order, null, IssueHandlingStatuses.Resolved, "觀察期滿未再發生", null, By(Alice));

        Undo(order);

        Assert.Equal((IssueHandlingStatuses.InProgress, NewDue), (Case(order, "H1").Status, Case(order, "H1").DueDate!.Value));
        Assert.Empty(Violations());
    }

    [Fact]
    public void 詳情頁逐筆標結案_由結案掃描結單_本人可以撤回()
    {
        var order = Order(Alice, "H1");
        _caseCoordinator.SyncStatus("H1", IssueKey, "disk 153", D2, IssueHandlingStatuses.KnownNoise, null, null, false, Alice, "u1", Tick());
        _coordinator.SweepClosures(50, Tick());
        Assert.Equal(WorkOrderCloseReasons.AllClosed, _orders.Get(order)!.ClosedReason);

        Undo(order);

        Assert.Equal("in_progress,in_progress,in_progress", StatusesOf("H1"));
        Assert.Empty(Violations());
    }

    [Fact]
    public void 撤回後再結案_再撤回_都只算一次結案()
    {
        var order = Order(Alice, "H1");
        Reply(order, IssueHandlingStatuses.FalsePositive, "H1");
        Undo(order);
        Assert.Equal(0, _orders.CountMembers(new[] { order })[order].Closed);
        Assert.Empty(_cases.GetResolvedSince(Today));

        Reply(order, IssueHandlingStatuses.Resolved, "H1");
        Assert.Single(_cases.GetResolvedSince(Today));
        Assert.Empty(Violations());

        Undo(order);
        Assert.Empty(Violations());
    }

    [Fact]
    public void 低嚴重度沒有新期限_成員不設期限_單保留還沒過的期限()
    {
        var order = Order(Alice, "H1");
        Reply(order, IssueHandlingStatuses.Resolved, "H1");

        _coordinator.UndoClose(order, Plan(order).ClosedAt!.Value, null, By(Alice));

        Assert.Null(Case(order, "H1").DueDate);
        Assert.Equal(Today.AddDays(1), _orders.Get(order)!.DueDate);
    }

    // ── 不再打擾與夜間派工 ───────────────────────────────────────────────────

    [Fact]
    public void 撤回後不再打擾失效_當晚派工續掛原單_不另建單()
    {
        var order = Order(Alice, "H1");
        Reply(order, IssueHandlingStatuses.FalsePositive, "H1");
        Assert.Single(DispatchContext.DismissedCases(_cases.GetMany(new[] { "H1" }), Today, TestRules.None));

        Undo(order);

        Assert.Empty(DispatchContext.DismissedCases(_cases.GetMany(new[] { "H1" }), Today, TestRules.None));
        HostDays("H1", Today);
        var owners = new FakeIssueOwnerStore();
        owners.Upsert(new IssueProfile { SourceName = Source, EventId = EventId, OwnerUserIds = new List<long> { Bob } });
        var pool = new DispatchCandidatePool
        {
            ByUserId = new[] { Alice, Bob }.ToDictionary(id => id, id => new DispatchCandidate { UserId = id, Account = "u" + id, InPool = true, VisibleHostIds = new HashSet<long> { _hosts.FindByName("H1")!.HostId } }),
            PoolMemberCount = 2, ActivePoolMemberCount = 2
        };
        var ctx = DispatchContext.Build(pool, owners, _orders, _cases, new FakeNoiseMarkStore(), new SystemSettings { AutoDispatchEnabled = true }, Tick(), TestRules.None);
        HostDayPostProcessor.AttachCase(_caseCoordinator, new NightlyDispatch(_coordinator, ctx, _hosts), "H1", Today, new List<LogIssueSignature> { Issue() });

        Assert.Equal(order, Assert.Single(_orders.GetAllActive()).WorkOrderId);
        Assert.Single(_cases.GetMany(new[] { "H1" }));
        Assert.Equal(order, _cases.GetOpen("H1", IssueKey)!.WorkOrderId);
        Assert.Equal("in_progress,in_progress,in_progress,in_progress", StatusesOf("H1"));
        Assert.Empty(Violations());
    }

    // ── 擋下 ────────────────────────────────────────────────────────────────

    [Fact]
    public void 擋下_不是本人()
    {
        var order = Order(Alice, "H1");
        Reply(order, IssueHandlingStatuses.Resolved, "H1");
        AssertBlocked(order, "只有處理人本人", show: false, user: Boss);
    }

    [Fact]
    public void 跨午夜_當天最後一刻可以_過了午夜擋下()
    {
        var order = Order(Alice, "H1");
        _now = Today.AddDays(1).AddMinutes(-10);
        Reply(order, IssueHandlingStatuses.Resolved, "H1");
        _now = Today.AddDays(1).AddTicks(-1);
        Assert.True(Plan(order).CanUndo);

        _now = Today.AddDays(1);
        Assert.False(Plan(order).CanUndo);
        _now = Today.AddDays(1).AddMinutes(-1);   // 動作自己取時間：下一分鐘剛好是午夜
        var closedAt = Plan(order).ClosedAt!.Value;
        var ex = Assert.Throws<WorkOrderRuleException>(() => _coordinator.UndoClose(order, closedAt, NewDue, By(Alice)));
        Assert.Contains("只有結案當天", ex.Message);
        AssertBlocked(order, "只有結案當天", show: false);
    }

    [Fact]
    public void 跨午夜_當天最後一分鐘的動作成功()
    {
        var order = Order(Alice, "H1");
        Reply(order, IssueHandlingStatuses.Resolved, "H1");
        _now = Today.AddDays(1).AddMinutes(-2);
        Undo(order);
        Assert.Null(Case(order, "H1").ClosedAt);
    }

    [Fact]
    public void 擋下_整張單由管理員代為結案_靜音代結走同一條路徑()
    {
        var order = Order(Alice, "H1");
        _coordinator.AdminClose(order, IssueHandlingStatuses.WontFix, "靜音", By(Boss), blocksRedispatch: false);
        AssertBlocked(order, "由管理員代為結案");
    }

    [Fact]
    public void 擋下_管理員取消整張單()
    {
        var order = Order(Alice, "H1");
        _coordinator.Cancel(order, "派錯人", By(Boss));
        AssertBlocked(order, "由管理員取消");
    }

    [Fact]
    public void 管理員部分代為結案_只有代結時擋下_處理人自己較早的那一批仍可撤回()
    {
        var order = Order(Alice, "H1", "H2", "H3");
        _coordinator.AdminClose(order, IssueHandlingStatuses.Resolved, "代結", By(Boss), true, new[] { Case(order, "H1").CaseId });
        AssertBlocked(order, "代為結案或取消");

        Reply(order, IssueHandlingStatuses.Resolved, "H2");
        _coordinator.AdminClose(order, IssueHandlingStatuses.Resolved, "代結", By(Boss), true, new[] { Case(order, "H3").CaseId });

        Assert.Equal("H2", Assert.Single(Undo(order).Members).HostName);
        Assert.NotNull(Case(order, "H1").ClosedAt);
        Assert.NotNull(Case(order, "H3").ClosedAt);
        Assert.Empty(Violations());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 擋下_同主機同問題已有新案件_後來又結案也擋(bool newerClosed)
    {
        var order = Order(Alice, "H1");
        Reply(order, IssueHandlingStatuses.Resolved, "H1");
        HostDays("H1", Today);
        var second = Order(Bob, "H1");
        Assert.NotEqual(order, second);
        if (newerClosed) ReplyAs(Bob, second, IssueHandlingStatuses.Resolved, "H1");
        AssertBlocked(order, "主機 H1 的同一個問題已經有新的交辦");
    }

    [Fact]
    public void 擋下_同處理人同問題已有另一張進行中的單()
    {
        var order = Order(Alice, "H1");
        Reply(order, IssueHandlingStatuses.Resolved, "H1");
        var second = Order(Alice, "H2");
        AssertBlocked(order, $"進行中的交辦單 #{second}");
    }

    [Fact]
    public void 擋下_沒有任何結案_不顯示原因()
    {
        var order = Order(Alice, "H1");
        AssertBlocked(order, "沒有可以撤回的結案", show: false);
    }

    [Fact]
    public void 畫面上的那一批已經變動_擋下不撤到別批()
    {
        var order = Order(Alice, "H1", "H2");
        var first = Reply(order, IssueHandlingStatuses.Resolved, "H1");
        Reply(order, IssueHandlingStatuses.Resolved, "H2");
        var before = Snapshot();

        var ex = Assert.Throws<WorkOrderRuleException>(() => _coordinator.UndoClose(order, first, NewDue, By(Alice)));

        Assert.Contains("重新整理", ex.Message);
        Assert.Equal(before, Snapshot());
    }

    /// <summary>另一個分頁已撤回：要說「已經撤回」，不能說成「只有結案當天可以撤回」（單上有前幾天的結案時就會走到那句）</summary>
    [Fact]
    public void 已經撤回過再按一次_說明可能已在別處撤回()
    {
        var order = Order(Alice, "Y1", "H1");
        _now = D3.AddHours(9);
        Reply(order, IssueHandlingStatuses.Resolved, "Y1");
        _now = Today.AddHours(10);
        var closedAt = Reply(order, IssueHandlingStatuses.Resolved, "H1");
        _coordinator.UndoClose(order, closedAt, NewDue, By(Alice));

        var ex = Assert.Throws<WorkOrderRuleException>(() => _coordinator.UndoClose(order, closedAt, NewDue, By(Alice)));

        Assert.Contains("已在別處撤回", ex.Message);
    }

    [Fact]
    public async Task 同時送出兩次撤回_只成功一次()
    {
        var order = Order(Alice, "H1");
        var closedAt = Reply(order, IssueHandlingStatuses.Resolved, "H1");
        var actors = new[] { By(Alice), By(Alice) };

        var results = await Task.WhenAll(actors.Select(a => Task.Run(() =>
        {
            try { _coordinator.UndoClose(order, closedAt, NewDue, a); return true; }
            catch (WorkOrderRuleException) { return false; }
        })));

        Assert.Single(results, ok => ok);
        Assert.Single(_orders.ListEvents(order), e => e.Action == WorkOrderEventActions.CloseUndone);
    }

    // ── 背景分批展開 ─────────────────────────────────────────────────────────

    private WorkOrderCoordinator Deferring() => new(_orders, _cases, _rows, _caseCoordinator, _log, _hosts, caseDayInlineRowLimit: 0);

    [Fact]
    public void 結案的逐日同步未寫完時擋下_寫完後可以撤回()
    {
        var order = Order(Alice, "H1");
        Deferring().Reply(order, null, IssueHandlingStatuses.Resolved, null, null, By(Alice));
        AssertBlocked(order, "還在寫入");

        _caseCoordinator.ApplyPendingCaseDays(100);
        Undo(order);
        Assert.Equal("in_progress,in_progress,in_progress", StatusesOf("H1"));
        Assert.Empty(Violations());
    }

    [Fact]
    public void 撤回走背景_與就地寫入結果相同_重跑不重複寫()
    {
        var order = Order(Alice, "H1");
        var closedAt = Reply(order, IssueHandlingStatuses.Resolved, "H1");

        var result = Deferring().UndoClose(order, closedAt, NewDue, By(Alice));

        Assert.False(result.DaySync.Inline);
        var pending = Case(order, "H1");
        Assert.True(pending.DaySyncPending);
        Assert.Equal(closedAt, pending.DaySyncIntent!.UndoneClosedAt);
        Assert.Equal("resolved,resolved,resolved", StatusesOf("H1"));

        // 寫到一半中斷：只有一天寫好
        _rows.Save(new IssueHandling
        {
            HostName = "H1", Date = D2, IssueKey = IssueKey, Status = IssueHandlingStatuses.InProgress, DueDate = NewDue, CaseId = pending.CaseId,
            ActorId = Alice, ActorAccount = "u1", UpdatedAt = pending.DaySyncIntent.OccurredAt
        });
        _caseCoordinator.ApplyPendingCaseDays(100);

        Assert.Equal("in_progress,in_progress,in_progress", StatusesOf("H1"));
        Assert.Equal(new[] { D1, D3 }, _log.Logs.Where(l => l.Action == HandlingActions.CaseCloseUndone).Select(l => l.Date).Order());
        Assert.False(Case(order, "H1").DaySyncPending);
        Assert.Empty(Violations());
    }

    [Theory]
    [InlineData("reply")]
    [InlineData("cancel")]
    [InlineData("detail")]
    [InlineData("reassign")]
    public void 撤回還沒寫完就有新動作_先寫完撤回_不留下舊結案列(string next)
    {
        var order = Order(Alice, "H1");
        var closedAt = Reply(order, IssueHandlingStatuses.Resolved, "H1");
        Deferring().UndoClose(order, closedAt, NewDue, By(Alice));

        switch (next)
        {
            case "reply": _coordinator.Reply(order, null, IssueHandlingStatuses.Escalated, "需要協助", null, By(Alice)); break;
            case "cancel": _coordinator.Cancel(order, "不用了", By(Boss)); break;
            case "detail": _caseCoordinator.SyncStatus("H1", IssueKey, "disk 153", D3, IssueHandlingStatuses.Escalated, "需要協助", null, false, Alice, "u1", Tick()); break;
            case "reassign": _coordinator.Reassign(order, Bob, By(Boss)); break;
        }
        _caseCoordinator.ApplyPendingCaseDays(100);

        var expected = next switch { "cancel" => "open", "reassign" => "in_progress", _ => "escalated" };
        Assert.Equal($"{expected},{expected},{expected}", StatusesOf("H1"));
        // 取消的案件狀態是 open、有結案時間，屬於 i 項明列以外的既有形狀；只比對其餘項目
        Assert.DoesNotContain(Violations(), v => next != "cancel" || !v.StartsWith("i ", StringComparison.Ordinal));
    }

    [Fact]
    public void 意圖JSON_沒有撤回時間時不帶欄位_既有待同步意圖仍比對得到()
    {
        Assert.DoesNotContain("UndoneClosedAt", EfIssueCaseStore.SerializeIntent(new CaseDayIntent { Mode = CaseDayModes.Sync }), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("UndoneClosedAt", EfIssueCaseStore.SerializeIntent(new CaseDayIntent { UndoneClosedAt = Today }), StringComparison.OrdinalIgnoreCase);
    }
}
