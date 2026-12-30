using System.Diagnostics;
using LogForesight.Core.Models;
using LogForesight.Core.Persistence;
using LogForesight.Web.Auth;
using LogForesight.Web.Models;
using LogForesight.Web.Models.Dto;
using LogForesight.Web.Services;
using LogForesight.Web.Services.Mail;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 問題靜音（回饋第 47 輪 B-1）：判定邊界、合成與包裝層、提示詞排除、派工脈絡、設定／解除 API、Maintain 服務層檢查。
/// 分析側（LogAnalysisService／PRTG）的端到端測試分別在 LogAnalysisServiceSplitTests／PrtgDailyPipelineTests。
/// </summary>
public sealed class IssueMuteTests : IDisposable
{
    private const string Source = "disk";
    private const int EventId = 153;

    private static DateTime Today => DateTime.Today;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lf-issue-mute-" + Guid.NewGuid().ToString("N"));
    private StorageBackend? _backend;

    // 設定／解除 API 的組裝
    private readonly FakeIssueOwnerStore _owners = new();
    private readonly FakeUserStore _users = new();
    private readonly RecordingAuditService _audit = new();
    private readonly FakeHostStore _hosts = new();
    private readonly FakeIssueCaseStore _cases = new();
    private readonly FakeIssueHandlingStore _issueHandlings = new();
    private readonly FakeHandlingStore _handlings = new();
    private readonly FakeWorkOrderStore _orders;
    private readonly WorkOrderCoordinator _coordinator;

    public IssueMuteTests()
    {
        _orders = new FakeWorkOrderStore(_cases);
        var caseCoordinator = new IssueCaseCoordinator(_cases, _issueHandlings, _handlings, new FakeRecordRepository(_hosts), _hosts, _owners);
        _coordinator = new WorkOrderCoordinator(_orders, _cases, _issueHandlings, caseCoordinator, _handlings, _hosts);
    }

    public void Dispose()
    {
        if (_backend != null)
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(_dir, recursive: true); } catch (IOException) { /* 暫存目錄刪不掉不影響結論 */ }
        }
        GC.SuppressFinalize(this);
    }

    private IssueOwnerAdminService Admin(ICurrentUser user, IIssueOwnerStore? store = null) =>
        new(store ?? _owners, new FakeIssueAggregateQuery(), _users, _audit, user,
            new UserDisplayNameService(new FakeSystemSettingsStore()), _orders, _coordinator, TestPermissionStamps.Shared, new FakeRuleStore());

    private static ICurrentUser Maintainer() => FakeCurrentUser.ForUser(5, Capability.Maintain);

    private IssueOwnerStore RealStore()
    {
        Directory.CreateDirectory(_dir);
        _backend ??= new StorageBackend(
            new StorageSettings { Type = "Sqlite", ConnectionString = $"Data Source={Path.Combine(_dir, "m.db")}" }, _dir);
        return new IssueOwnerStore(_backend.Blob("issue_owners"));
    }

    private static IssueProfile Profile(params (DateTime From, DateTime To)[] intervals) => new()
    {
        SourceName = Source, EventId = EventId,
        Mutes = intervals.Select(i => new MuteInterval { From = i.From, To = i.To, Reason = "r", ByAccount = "a" }).ToList()
    };

    private static LogIssueSignature Issue(string source = Source, int eventId = EventId) => new()
    {
        LogName = "System", Source = source, EventId = eventId, EntryType = LogEntryType.Error,
        Severity = IssueSeverity.High, Count = 3
    };

    // ── 判定邊界（IssueProfile helper）────────────────────────────────────

    [Fact]
    public void 判定_今天設1天_今天靜音中明天不是()
    {
        var admin = Admin(Maintainer());
        admin.SetMute(Source, EventId, new SetIssueMuteRequest { Days = 1, Reason = "測試", ExistingOrders = "pause" });

        var p = _owners.Get(Source, EventId)!;
        Assert.True(IssueProfile.IsMutedOn(p, Today));
        Assert.True(IssueProfile.IsMutedOn(p, Today.AddHours(23)));
        Assert.False(IssueProfile.IsMutedOn(p, Today.AddDays(1)));
        Assert.False(IssueProfile.IsMutedOn(p, Today.AddDays(-1)));
    }

    [Fact]
    public void 判定_迄日為昨天_今天不是且CurrentMute為null()
    {
        var p = Profile((Today.AddDays(-3), Today.AddDays(-1)));

        Assert.True(IssueProfile.IsMutedOn(p, Today.AddDays(-1)));
        Assert.False(IssueProfile.IsMutedOn(p, Today));
        Assert.Null(IssueProfile.CurrentMute(p, Today));
    }

    [Fact]
    public void 判定_不重疊區間_跨區間日只命中一個()
    {
        var p = Profile((Today.AddDays(-10), Today.AddDays(-6)), (Today.AddDays(-5), Today.AddDays(-1)));

        foreach (var d in Enumerable.Range(-10, 10).Select(i => Today.AddDays(i)))
            Assert.Single(p.Mutes, m => MuteInterval.Covers(m.From, m.To, d));
        Assert.Equal(Today.AddDays(-6), p.Mutes.Single(m => MuteInterval.Covers(m.From, m.To, Today.AddDays(-6))).To);
        Assert.Equal(Today.AddDays(-5), p.Mutes.Single(m => MuteInterval.Covers(m.From, m.To, Today.AddDays(-5))).From);
    }

    [Fact]
    public void 判定_延長同一區間_不新增()
    {
        var admin = Admin(Maintainer());
        admin.SetMute(Source, EventId, new SetIssueMuteRequest { Days = 1, Reason = "第一次", ExistingOrders = "pause" });
        admin.SetMute(Source, EventId, new SetIssueMuteRequest { Days = 7, Reason = "延長", ExistingOrders = "pause" });

        var p = _owners.Get(Source, EventId)!;
        var interval = Assert.Single(p.Mutes);
        Assert.Equal(Today, interval.From);
        Assert.Equal(Today.AddDays(6), interval.To);
        Assert.Equal("延長", interval.Reason);
        Assert.Same(interval, IssueProfile.CurrentMute(p, Today));
    }

    // ── 合成與包裝 ─────────────────────────────────────────────────────────

    [Fact]
    public void 包裝層_LoadAll含合成靜音項目()
    {
        var inner = new FakeSuppressionStore();
        inner.SaveAll(new List<RuleSuppression> { new() { RuleId = "rule-x", Scope = SuppressionScopes.Site, Reason = "既有" } });
        var owners = new FakeIssueOwnerStore();
        owners.Upsert(Profile((Today.AddDays(-1), Today.AddDays(2))));

        var all = new MuteAwareSuppressionStore(inner, owners).LoadAll();

        Assert.Equal(2, all.Count);
        var mute = Assert.Single(all, s => s.TargetType == SuppressionTargetTypes.IssueMute);
        Assert.Equal((Source, (int?)EventId, (DateTime?)Today.AddDays(-1), (DateTime?)Today.AddDays(2), SuppressionScopes.Site),
            (mute.SourceName, mute.EventId, mute.MuteFrom, mute.MuteTo, mute.Scope));
        Assert.Equal("r", mute.Reason);
        Assert.Equal("a", mute.SuppressedBy);
        Assert.DoesNotContain(inner.LoadAll(), s => s.TargetType == SuppressionTargetTypes.IssueMute);
    }

    [Fact]
    public void 包裝層_SaveAll濾掉IssueMute後交給內層()
    {
        var inner = new FakeSuppressionStore();
        var owners = new FakeIssueOwnerStore();
        owners.Upsert(Profile((Today, Today)));
        var store = new MuteAwareSuppressionStore(inner, owners);

        var list = store.LoadAll();
        list.Add(new RuleSuppression { RuleId = "rule-new", Scope = SuppressionScopes.Site });
        Assert.Contains(list, s => s.TargetType == SuppressionTargetTypes.IssueMute);
        store.SaveAll(list);

        var saved = Assert.Single(inner.LoadAll());
        Assert.Equal("rule-new", saved.RuleId);
    }

    [Fact]
    public void 篩選_ActiveForHost與ExpiredForHost與StillSuppressedElsewhere不含IssueMute()
    {
        var all = new List<RuleSuppression>
        {
            new() { RuleId = "rule-a", Scope = SuppressionScopes.Site },
            new() { RuleId = "rule-b", Scope = SuppressionScopes.Site, ExpiresAt = DateTime.Now.AddDays(-1) }
        };
        // 一筆涵蓋今天、一筆已過去（若誤當一般抑制，ExpiresAt 為 null 會被當成永久生效）
        all.AddRange(MuteSuppressions.From(new[] { Profile((Today, Today.AddDays(1)), (Today.AddDays(-9), Today.AddDays(-8))) }));

        var active = SuppressionFilter.ActiveForHost(all, "SRV-01", Array.Empty<long>(), DateTime.Now);
        var expired = SuppressionFilter.ExpiredForHost(all, "SRV-01", Array.Empty<long>(), DateTime.Now);
        var elsewhere = SuppressionFilter.StillSuppressedElsewhere(all, "SRV-01", Array.Empty<long>(), DateTime.Now);

        Assert.Equal("rule-a", Assert.Single(active).RuleId);
        Assert.Equal("rule-b", Assert.Single(expired).RuleId);
        Assert.Empty(elsewhere);
        Assert.Equal(2, SuppressionFilter.MutesOf(all).Count);
    }

    /// <summary>單點：合成項目經 MarkSuppressed 的比對與 IssueProfile.IsMutedOn 對每一天結論一致（含首尾、大小寫）</summary>
    [Fact]
    public void 一致性_MarkSuppressed靜音比對與IsMutedOn同規則()
    {
        var profile = Profile((Today.AddDays(-6), Today.AddDays(-4)), (Today.AddDays(-1), Today.AddDays(1)));
        var mutes = SuppressionFilter.MutesOf(MuteSuppressions.From(new[] { profile }));

        foreach (var d in Enumerable.Range(-8, 11).Select(i => Today.AddDays(i).AddHours(13)))
        {
            var issue = Issue(source: "DISK");
            SuppressionFilter.MarkSuppressed(new[] { issue }, new List<RuleSuppression>(), mutes, d);
            Assert.Equal(IssueProfile.IsMutedOn(profile, d), issue.Suppressed);
        }
    }

    [Fact]
    public void MarkSuppressed_靜音只比對同Source與EventId()
    {
        var mutes = MuteSuppressions.From(new[] { Profile((Today, Today)) });
        var same = Issue();
        var otherEvent = Issue(eventId: 154);
        var otherSource = Issue(source: "Ntfs");

        var marked = SuppressionFilter.MarkSuppressed(new[] { same, otherEvent, otherSource }, new List<RuleSuppression>(), mutes, Today);

        Assert.Equal(1, marked);
        Assert.True(same.Suppressed);
        Assert.False(otherEvent.Suppressed);
        Assert.False(otherSource.Suppressed);
    }

    // ── AI 提示詞 ─────────────────────────────────────────────────────────

    [Fact]
    public void 提示詞_被抑制的事件問題不出現()
    {
        var muted = Issue(source: "MutedAppZq");
        muted.Suppressed = true;
        var mutedFlagged = Issue(source: "MutedRuleAppZq");
        mutedFlagged.KnownIssue = "已知問題描述";
        mutedFlagged.Suppressed = true;
        var visible = Issue(source: "VisibleAppZq");

        var prompt = AnalysisPromptBuilder.BuildPrompt(
            Today, new List<LogIssueSignature> { muted, mutedFlagged, visible }, errorCount: 3, warningCount: 0, auditCount: 0,
            history: new List<DailyAnalysisRecord>(), trendAlerts: new List<string>(),
            correlations: new List<CorrelationFinding>(),
            dataIncomplete: false, uncoveredChecks: new List<string>(), serverDescription: "測試主機");

        Assert.Contains("VisibleAppZq", prompt);
        Assert.DoesNotContain("MutedAppZq", prompt);
        Assert.DoesNotContain("MutedRuleAppZq", prompt);
    }

    // ── 派工脈絡 ───────────────────────────────────────────────────────────

    [Fact]
    public void 派工脈絡_Build由問題負責與靜音填入區間_IsMuted對區間內日期為真()
    {
        var owners = new FakeIssueOwnerStore();
        owners.Upsert(Profile((Today.AddDays(-3), Today.AddDays(-2)), (Today, Today.AddDays(1))));
        var pool = new DispatchCandidatePool
        {
            ByUserId = new Dictionary<long, DispatchCandidate>(), PoolMemberCount = 0, ActivePoolMemberCount = 0
        };

        // 現在不在任何區間內，只驗紀錄日的判定；目前靜音中的規則見下一條測試
        var ctx = DispatchContext.Build(pool, owners, _orders, _cases, new FakeNoiseMarkStore(), new SystemSettings(), DateTime.Now.AddDays(10), TestRules.None);

        Assert.True(ctx.IsMuted("DISK", EventId, Today.AddDays(-3)));
        Assert.True(ctx.IsMuted(Source, EventId, Today.AddDays(-2).AddHours(20)));
        Assert.False(ctx.IsMuted(Source, EventId, Today.AddDays(-1)));
        Assert.True(ctx.IsMuted(Source, EventId, Today.AddDays(1)));
        Assert.False(ctx.IsMuted(Source, EventId, Today.AddDays(2)));
        Assert.False(ctx.IsMuted(Source, 154, Today));
    }

    [Fact]
    public void 派工脈絡_今天在區間內時區間外的紀錄日也算靜音()
    {
        var owners = new FakeIssueOwnerStore();
        owners.Upsert(Profile((Today, Today.AddDays(1))));
        var pool = new DispatchCandidatePool
        {
            ByUserId = new Dictionary<long, DispatchCandidate>(), PoolMemberCount = 0, ActivePoolMemberCount = 0
        };

        var ctx = DispatchContext.Build(pool, owners, _orders, _cases, new FakeNoiseMarkStore(), new SystemSettings(), DateTime.Now, TestRules.None);

        Assert.True(ctx.IsMuted(Source, EventId, Today.AddDays(-5)));
        Assert.False(ctx.IsMuted(Source, 154, Today.AddDays(-5)));
    }

    // ── 設定／解除 API ─────────────────────────────────────────────────────

    public static IEnumerable<object?[]> InvalidRequests()
    {
        yield return new object?[] { 0, null };
        yield return new object?[] { 366, null };
        yield return new object?[] { 3, DateTime.Today.AddDays(3) };
        yield return new object?[] { null, null };
        yield return new object?[] { null, DateTime.Today.AddDays(-1) };
        // MemberData 可能在午夜前探索、午夜後才執行；用明確超出上限的 400 天，
        // 避免原本 366 天在跨日時縮成合法的 365 天而偶發失敗。
        yield return new object?[] { null, DateTime.Today.AddDays(400) };
    }

    [Theory]
    [MemberData(nameof(InvalidRequests))]
    public void SetMute_天數與截止日驗證失敗_Validation且零寫入(int? days, DateTime? until)
    {
        var ex = Assert.Throws<DomainException>(() => Admin(Maintainer()).SetMute(Source, EventId,
            new SetIssueMuteRequest { Days = days, Until = until, Reason = "原因", ExistingOrders = "pause" }));

        Assert.Equal(ApiErrorCodes.ValidationFailed, ex.Code);
        Assert.Null(_owners.Get(Source, EventId));
        Assert.Empty(_audit.Entries);
    }

    [Fact]
    public void SetMute_邊界值365天與截止日今天加365可通過()
    {
        Admin(Maintainer()).SetMute(Source, EventId, new SetIssueMuteRequest { Days = 365, Reason = "r", ExistingOrders = "pause" });
        Assert.Equal(Today.AddDays(364), _owners.Get(Source, EventId)!.Mutes.Single().To);

        Admin(Maintainer()).SetMute("Ntfs", 55, new SetIssueMuteRequest { Until = Today.AddDays(365), Reason = "r", ExistingOrders = "pause" });
        Assert.Equal(Today.AddDays(365), _owners.Get("Ntfs", 55)!.Mutes.Single().To);
    }

    [Theory]
    [InlineData("")]
    [InlineData("other")]
    public void SetMute_原因或交辦單處置不合法_Validation(string mode)
    {
        Assert.Throws<DomainException>(() => Admin(Maintainer()).SetMute(Source, EventId,
            new SetIssueMuteRequest { Days = 1, Reason = "  ", ExistingOrders = "pause" }));
        Assert.Throws<DomainException>(() => Admin(Maintainer()).SetMute(Source, EventId,
            new SetIssueMuteRequest { Days = 1, Reason = new string('x', 501), ExistingOrders = "pause" }));
        Assert.Throws<DomainException>(() => Admin(Maintainer()).SetMute(Source, EventId,
            new SetIssueMuteRequest { Days = 1, Reason = "r", ExistingOrders = mode }));
        Assert.Null(_owners.Get(Source, EventId));
    }

    /// <summary>Get 一律回傳凍結的舊快照（模擬另一位管理者在本次讀取之後才寫入）；Update 轉給內層。</summary>
    private sealed class StaleGetStore : IIssueOwnerStore
    {
        private readonly FakeIssueOwnerStore _inner;
        private readonly IssueProfile? _frozen;

        public StaleGetStore(FakeIssueOwnerStore inner)
        {
            _inner = inner;
            var p = inner.Get(Source, EventId);
            _frozen = p == null ? null : new IssueProfile
            {
                SourceName = p.SourceName, EventId = p.EventId, OwnerUserIds = p.OwnerUserIds.ToList(),
                Note = p.Note, ConclusionStatus = p.ConclusionStatus, ConclusionNote = p.ConclusionNote,
                AutoApply = p.AutoApply, Mutes = p.Mutes.ToList()
            };
        }

        public List<IssueProfile> GetAll() => _inner.GetAll();
        public IssueProfile? Get(string source, int eventId) => _frozen;
        public IssueProfile Update(string source, int eventId, Action<IssueProfile> apply) => _inner.Update(source, eventId, apply);
        public void Delete(string source, int eventId) => _inner.Delete(source, eventId);
    }

    [Fact]
    public void SetMute後SetConclusion_中間不重讀_兩者並存()
    {
        var admin = Admin(Maintainer());
        admin.SetMute(Source, EventId, new SetIssueMuteRequest { Days = 2, Reason = "搬機房", ExistingOrders = "pause" });
        admin.SetConclusion(Source, EventId, new SetIssueConclusionRequest { Status = "wont_fix", Note = "已知雜訊", AutoApply = true });

        var p = _owners.Get(Source, EventId)!;
        Assert.Equal("wont_fix", p.ConclusionStatus);
        Assert.True(p.AutoApply);
        Assert.Equal("搬機房", Assert.Single(p.Mutes).Reason);
    }

    [Fact]
    public void SetConclusion_讀到舊快照時_不洗掉別人剛寫的靜音()
    {
        _owners.Upsert(new IssueProfile { SourceName = Source, EventId = EventId });
        var stale = new StaleGetStore(_owners);                        // 管理者 B 的讀在此凍結
        _owners.Update(Source, EventId, p => p.Mutes = new List<MuteInterval>
            { new() { From = Today, To = Today.AddDays(1), Reason = "A先靜音", ByAccount = "a" } });

        Admin(Maintainer(), stale).SetConclusion(Source, EventId,
            new SetIssueConclusionRequest { Status = "wont_fix", Note = "B後結論", AutoApply = false });

        var p = _owners.Get(Source, EventId)!;
        Assert.Equal("wont_fix", p.ConclusionStatus);
        Assert.Equal("A先靜音", Assert.Single(p.Mutes).Reason);
    }

    [Fact]
    public void SetMute_讀到舊快照時_不洗掉別人剛寫的結論()
    {
        _owners.Upsert(new IssueProfile { SourceName = Source, EventId = EventId });
        var stale = new StaleGetStore(_owners);
        _owners.Update(Source, EventId, p => { p.ConclusionStatus = "wont_fix"; p.ConclusionNote = "A先結論"; });

        Admin(Maintainer(), stale).SetMute(Source, EventId,
            new SetIssueMuteRequest { Days = 2, Reason = "B後靜音", ExistingOrders = "pause" });

        var p = _owners.Get(Source, EventId)!;
        Assert.Equal("wont_fix", p.ConclusionStatus);
        Assert.Equal("A先結論", p.ConclusionNote);
        Assert.Equal("B後靜音", Assert.Single(p.Mutes).Reason);
    }

    [Fact]
    public void SetMute_問題設定不存在時建立_無負責人無結論()
    {
        var dto = Admin(Maintainer()).SetMute(Source, EventId,
            new SetIssueMuteRequest { Until = Today.AddDays(2), Reason = "搬機房", ExistingOrders = "pause" });

        var p = _owners.Get(Source, EventId)!;
        Assert.Empty(p.OwnerUserIds);
        Assert.Null(p.ConclusionStatus);
        var m = Assert.Single(p.Mutes);
        Assert.Equal((Today, Today.AddDays(2), "搬機房", (long?)5), (m.From, m.To, m.Reason, m.ById));
        Assert.NotNull(dto.CurrentMute);
        Assert.Equal(Today.AddDays(2), dto.CurrentMute!.To);
        Assert.Single(dto.MuteHistory);
    }

    [Fact]
    public void SetMute_close無指派加處理權限_Forbidden且零寫入()
    {
        var order = CreateActiveOrder();

        var ex = Assert.Throws<DomainException>(() => Admin(FakeCurrentUser.ForUser(5, Capability.Maintain, Capability.Handle))
            .SetMute(Source, EventId, new SetIssueMuteRequest { Days = 3, Reason = "r", ExistingOrders = "close" }));

        Assert.Equal(ApiErrorCodes.Forbidden, ex.Code);
        Assert.Null(_owners.Get(Source, EventId));
        Assert.Null(_orders.Get(order)!.ClosedAt);
        Assert.Empty(_audit.Entries);
    }

    [Fact]
    public void SetMute_close_B1_代為結案的案件欄位為否()
    {
        CreateActiveOrder();

        Admin(FakeCurrentUser.ForUser(5, Capability.Maintain, Capability.Assign, Capability.Handle))
            .SetMute(Source, EventId, new SetIssueMuteRequest { Days = 3, Reason = "換硬體", ExistingOrders = "close" });

        var cases = _cases.GetMany(new[] { "SRV-01" });
        Assert.NotEmpty(cases);
        Assert.All(cases, c => Assert.False(c.BlocksRedispatch));
    }

    [Fact]
    public void SetMute_close有能力_進行中單以wont_fix代為結案()
    {
        var order = CreateActiveOrder();

        var result = Admin(FakeCurrentUser.ForUser(5, Capability.Maintain, Capability.Assign, Capability.Handle))
            .SetMute(Source, EventId, new SetIssueMuteRequest { Days = 3, Reason = "換硬體", ExistingOrders = "close" });

        var closed = _orders.Get(order)!;
        Assert.NotNull(closed.ClosedAt);
        Assert.Equal(WorkOrderCloseReasons.AdminClosed, closed.ClosedReason);
        Assert.Empty(_orders.GetActiveByIssue(Source, EventId));
        Assert.All(_cases.GetMany(new[] { "SRV-01" }), c => Assert.Equal(IssueHandlingStatuses.WontFix, c.Status));
        Assert.Equal(new[] { order }, result.MuteCloseOutcome!.Succeeded);
        Assert.Null(result.MuteCloseOutcome.FailedWorkOrderId);
        Assert.Equal(2, _audit.Entries.Count);
        Assert.Contains(_audit.Entries, e => e.Action == AuditActions.WorkOrderAdminClose && e.TargetId == order.ToString());
        Assert.Contains(_audit.Entries, e => e.Action == AuditActions.IssueMute && e.Summary.Contains("代為結案進行中交辦單 1 張"));
    }

    [Fact]
    public void SetMute_代為結案中途失敗_已結案的發代為結案通知_仍進行中的單補發靜音暫停通知()
    {
        using var fx = new EfSqliteFixture();
        var settings = new FakeSystemSettingsStore();
        settings.Update(s => { s.MailEnabled = true; s.MailNotifyWorkOrders = true; });
        var outbox = new WorkOrderOutboxStore(fx.Blob(WorkOrderOutboxStore.BlobKey));
        var mail = NewMail(fx, settings, outbox);

        var first = CreateActiveOrder("SRV-01", 9);
        var second = CreateActiveOrder("SRV-02", 10);
        var third = CreateActiveOrder("SRV-03", 11);
        _orders.FailSaveForId = second;

        var admin = new IssueOwnerAdminService(_owners, new FakeIssueAggregateQuery(), _users, _audit,
            FakeCurrentUser.ForUser(5, Capability.Maintain, Capability.Assign, Capability.Handle),
            new UserDisplayNameService(new FakeSystemSettingsStore()), _orders, _coordinator, TestPermissionStamps.Shared, new FakeRuleStore(), mail: mail);
        admin.SetMute(Source, EventId, new SetIssueMuteRequest { Days = 3, Reason = "設備維護", ExistingOrders = "close" });

        var items = outbox.Get().Items.Values.ToList();
        Assert.Equal(WorkOrderOutboxKinds.AdminClosed, Assert.Single(items, i => i.WorkOrderId == first).Kind);
        // 失敗那張與未處理的單仍進行中：處理人要知道這張單暫停了，不是被結案
        Assert.Equal(WorkOrderOutboxKinds.MutePaused, Assert.Single(items, i => i.WorkOrderId == second).Kind);
        Assert.Equal(WorkOrderOutboxKinds.MutePaused, Assert.Single(items, i => i.WorkOrderId == third).Kind);
    }

    private MailNotificationService NewMail(EfSqliteFixture fx, FakeSystemSettingsStore settings, WorkOrderOutboxStore outbox) => new(
        settings, new FakeSmtpMailSender(), _hosts, _users, new FakeUserGroupStore(), new FakeGroupAccessStore(),
        new FakeAnalysisRecordQuery(), _handlings, new MailNotifyStateStore(fx.Blob("mail_notify_state")),
        new ScheduleFreshnessService(
            new BatchRunStore(fx.LogStore("batch_runs"), fx.LogStore("batch_run_logs")),
            new ScheduleOptionsStore(fx.Blob("schedule_options"))),
        outbox, new FakeWorkOrderStore(new FakeIssueCaseStore()), new FakeIssueCaseStore(), new FakeRuleStore(), new FakeIssueOwnerStore());

    [Theory]
    [InlineData(false, 1, 1, 1)]
    [InlineData(true, 0, 0, 0)]
    public void 管理者提醒_目前靜音中的問題不列入_上報逾期_沒有收件人_派不出去三類(bool muted, int escalated, int noRecipient, int unassignable)
    {
        using var fx = new EfSqliteFixture();
        var settings = new FakeSystemSettingsStore();
        settings.Update(s => { s.MailEnabled = true; s.MailNotifyWorkOrders = true; s.EscalationReminderDays = 3; });
        var mail = NewMail(fx, settings, new WorkOrderOutboxStore(fx.Blob(WorkOrderOutboxStore.BlobKey)));
        var state = new MailNotifyStateStore(fx.Blob("admin_reminder_state"));

        var orderId = CreateActiveOrder("SRV-01", 9);
        var member = _cases.GetMany(new[] { "SRV-01" }).Single();
        member.Status = IssueHandlingStatuses.Escalated;
        member.EscalatedAt = DateTime.Now.AddDays(-10);
        _cases.Save(member);
        state.Update(st =>
        {
            st.NoRecipientEscalations.Add(new NoRecipientEscalation { WorkOrderId = orderId, At = DateTime.Now.AddDays(-9) });
            st.LastUnassignable.Add(new UnassignableIssue { IssueLabel = $"{Source} {EventId}", Reason = "no_pool", Hosts = 1 });
        });

        var profiles = muted
            ? new[] { Profile((Today.AddDays(-1), Today.AddDays(2))) }
            : Array.Empty<IssueProfile>();
        var service = new AdminReminderService(settings, _orders, _cases, _hosts, _users, new FakeUserGroupStore(), state, mail,
            new FakeRuleStore(), new FixedIssueExclusionSource(IssueExclusion.From(profiles, Today)));

        var dto = service.Compute();

        Assert.Equal((escalated, noRecipient, unassignable), (dto.EscalatedCount, dto.NoRecipientCount, dto.UnassignableCount));
    }

    [Fact]
    public void SetMute_第二張代為結案失敗_回報已完成與失敗且逐張留稽核()
    {
        var first = CreateActiveOrder();
        var second = CreateActiveOrder("SRV-02", 10);
        _orders.FailSaveForId = second;

        var result = Admin(FakeCurrentUser.ForUser(5, Capability.Maintain, Capability.Assign, Capability.Handle))
            .SetMute(Source, EventId, new SetIssueMuteRequest { Days = 3, Reason = "設備維護", ExistingOrders = "close" });

        Assert.NotNull(result.CurrentMute);
        Assert.Equal(new[] { first }, result.MuteCloseOutcome!.Succeeded);
        Assert.Equal(second, result.MuteCloseOutcome.FailedWorkOrderId);
        Assert.Empty(result.MuteCloseOutcome.NotProcessed);
        Assert.NotNull(_orders.Get(first)!.ClosedAt);
        Assert.Null(_orders.Get(second)!.ClosedAt);
        Assert.Contains(_audit.Entries, e => e.Action == AuditActions.WorkOrderAdminClose && e.TargetId == first.ToString());
        Assert.DoesNotContain(_audit.Entries, e => e.Action == AuditActions.WorkOrderAdminClose && e.TargetId == second.ToString());
        Assert.Contains(_audit.Entries, e => e.Action == AuditActions.IssueMute);
    }

    [Fact]
    public void SetMute_pause_不動交辦單()
    {
        var order = CreateActiveOrder();

        Admin(FakeCurrentUser.ForUser(5, Capability.Maintain)).SetMute(Source, EventId,
            new SetIssueMuteRequest { Days = 3, Reason = "r", ExistingOrders = "pause" });

        Assert.Null(_orders.Get(order)!.ClosedAt);
    }

    [Fact]
    public void ClearMute_今天才開始_刪除該區間()
    {
        var admin = Admin(Maintainer());
        admin.SetMute(Source, EventId, new SetIssueMuteRequest { Days = 5, Reason = "r", ExistingOrders = "pause" });

        var dto = admin.ClearMute(Source, EventId);

        Assert.Empty(_owners.Get(Source, EventId)!.Mutes);
        Assert.Null(dto.CurrentMute);
    }

    [Fact]
    public void ClearMute_較早開始_迄日改為昨天()
    {
        _owners.Upsert(Profile((Today.AddDays(-3), Today.AddDays(4))));

        Admin(Maintainer()).ClearMute(Source, EventId);

        var m = Assert.Single(_owners.Get(Source, EventId)!.Mutes);
        Assert.Equal((Today.AddDays(-3), Today.AddDays(-1)), (m.From, m.To));
    }

    [Fact]
    public void ClearMute_沒有進行中的靜音_Validation()
    {
        Assert.Throws<DomainException>(() => Admin(Maintainer()).ClearMute(Source, EventId));
        _owners.Upsert(Profile((Today.AddDays(-5), Today.AddDays(-1))));
        var ex = Assert.Throws<DomainException>(() => Admin(Maintainer()).ClearMute(Source, EventId));
        Assert.Equal(ApiErrorCodes.ValidationFailed, ex.Code);
    }

    [Fact]
    public void 無Maintain_四個方法皆Forbidden且零寫入()
    {
        _owners.Upsert(Profile((Today.AddDays(-1), Today.AddDays(1))));
        var before = _owners.Get(Source, EventId)!.Mutes.Single();
        var admin = Admin(FakeCurrentUser.ForUser(5, Capability.Assign, Capability.Handle));

        var calls = new Action[]
        {
            () => admin.SetConclusion(Source, EventId, new SetIssueConclusionRequest { Status = IssueHandlingStatuses.KnownNoise, Note = "n" }),
            () => admin.ClearConclusion(Source, EventId),
            () => admin.SetMute(Source, EventId, new SetIssueMuteRequest { Days = 3, Reason = "r", ExistingOrders = "pause" }),
            () => admin.ClearMute(Source, EventId)
        };
        foreach (var call in calls)
            Assert.Equal(ApiErrorCodes.Forbidden, Assert.Throws<DomainException>(call).Code);

        var p = _owners.Get(Source, EventId)!;
        Assert.Null(p.ConclusionStatus);
        Assert.Same(before, p.Mutes.Single());
        Assert.Equal(Today.AddDays(1), p.Mutes.Single().To);
        Assert.Empty(_audit.Entries);
    }

    [Fact]
    public void 稽核_兩個動作有中文名稱且各寫一筆()
    {
        var admin = Admin(Maintainer());
        admin.SetMute(Source, EventId, new SetIssueMuteRequest { Days = 2, Reason = "維護窗", ExistingOrders = "pause" });
        admin.ClearMute(Source, EventId);

        Assert.Equal(new[] { AuditActions.IssueMute, AuditActions.IssueUnmute }, _audit.Entries.Select(e => e.Action));
        Assert.Contains("維護窗", _audit.Entries[0].Summary);
        Assert.Contains($"{Today:yyyy-MM-dd}～{Today.AddDays(1):yyyy-MM-dd}", _audit.Entries[0].Summary);

        var names = new AuditQueryService(null!, _users, new UserDisplayNameService(new FakeSystemSettingsStore())).GetActionNames();
        Assert.Equal("靜音問題", names[AuditActions.IssueMute]);
        Assert.Equal("解除靜音", names[AuditActions.IssueUnmute]);
    }

    [Fact]
    public void Dto_MuteHistory最近10筆新到舊()
    {
        var profile = Profile(Enumerable.Range(1, 12).Select(i => (Today.AddDays(-i * 3), Today.AddDays(-i * 3 + 1))).ToArray());
        _owners.Upsert(profile);

        var dto = Admin(Maintainer()).List().Single();

        Assert.Null(dto.CurrentMute);
        Assert.Equal(10, dto.MuteHistory.Count);
        Assert.Equal(Today.AddDays(-3), dto.MuteHistory[0].From);
        Assert.Equal(dto.MuteHistory.Select(m => m.From).OrderByDescending(d => d), dto.MuteHistory.Select(m => m.From));
    }

    // ── 真實 IssueOwnerStore：重讀驗證寫入（逐欄複製不漏 Mutes）───────────────

    [Fact]
    public void 真實store_編輯負責人存回後靜音仍在()
    {
        var store = RealStore();
        var admin = Admin(Maintainer(), store);
        admin.SetMute(Source, EventId, new SetIssueMuteRequest { Days = 3, Reason = "r", ExistingOrders = "pause" });
        var user = _users.Upsert(new WebUser { Account = "owner1", DisplayName = "負責人", Active = true });

        admin.Upsert(new SaveIssueOwnerRequest { SourceName = Source, EventId = EventId, OwnerUserIds = new List<long> { user.UserId } });

        var reread = RealStore().Get(Source, EventId)!;
        Assert.Equal(new[] { user.UserId }, reread.OwnerUserIds);
        var m = Assert.Single(reread.Mutes);
        Assert.Equal((Today, Today.AddDays(2)), (m.From, m.To));
    }

    [Fact]
    public void 真實store_問題負責與靜音已存在時_延長確實寫入()
    {
        var store = RealStore();
        store.Upsert(new IssueProfile { SourceName = Source, EventId = EventId, Note = "既有" });
        var admin = Admin(Maintainer(), store);

        admin.SetMute(Source, EventId, new SetIssueMuteRequest { Days = 1, Reason = "第一次", ExistingOrders = "pause" });
        Assert.Equal(Today, Assert.Single(RealStore().Get(Source, EventId)!.Mutes).To);

        admin.SetMute(Source, EventId, new SetIssueMuteRequest { Days = 10, Reason = "延長", ExistingOrders = "pause" });

        var reread = RealStore().Get(Source, EventId)!;
        var m = Assert.Single(reread.Mutes);
        Assert.Equal((Today, Today.AddDays(9), "延長"), (m.From, m.To, m.Reason));
        Assert.Equal("既有", reread.Note);
    }

    [Fact]
    public void 真實store_問題負責與靜音已存在時_解除確實寫入()
    {
        var store = RealStore();
        store.Upsert(new IssueProfile { SourceName = Source, EventId = EventId });
        var existing = store.Get(Source, EventId)!;
        store.Upsert(new IssueProfile
        {
            SourceName = existing.SourceName, EventId = existing.EventId,
            Mutes = new List<MuteInterval> { new() { From = Today.AddDays(-2), To = Today.AddDays(3), Reason = "r", ByAccount = "a" } }
        });
        Assert.Single(RealStore().Get(Source, EventId)!.Mutes);

        Admin(Maintainer(), store).ClearMute(Source, EventId);

        var m = Assert.Single(RealStore().Get(Source, EventId)!.Mutes);
        Assert.Equal((Today.AddDays(-2), Today.AddDays(-1)), (m.From, m.To));
    }

    private long CreateActiveOrder(string hostName = "SRV-01", long handlerId = 9)
    {
        _hosts.Upsert(new WebHost { HostName = hostName, Active = true });
        var issue = Issue();
        return _coordinator.Create(new WorkOrderCreateRequest
        {
            Source = Source, EventId = EventId, IssueLabel = "disk 153", HandlerId = handlerId,
            Members = new List<WorkOrderMember>
            {
                new() { HostName = hostName, IssueKey = IssueSignatureKey.For(issue), IssueLabel = "disk 153", TriggerDate = Today.AddDays(-1) }
            },
            Actor = new WorkOrderActor { ActorAccount = "boss", OccurredAt = DateTime.Now.AddHours(-1) }
        }).WorkOrderId;
    }

    // ── 再次靜音的稽核依實際情形寫，並帶舊期限 ────────────────────────────

    [Theory]
    [InlineData(7, "縮短", false)]
    [InlineData(120, "延長", true)]
    [InlineData(90, "期限不變", false)]
    public void 靜音中再次靜音_稽核寫出期限怎麼變並帶舊期限(int days, string word, bool extended)
    {
        var admin = Admin(Maintainer());
        admin.SetMute(Source, EventId, new SetIssueMuteRequest { Days = 90, Reason = "第一次", ExistingOrders = "pause" });
        admin.SetMute(Source, EventId, new SetIssueMuteRequest { Days = days, Reason = "再一次", ExistingOrders = "pause" });

        var entry = _audit.Entries.Last(e => e.Action == AuditActions.IssueMute);
        var oldTo = Today.AddDays(89).ToString("yyyy-MM-dd");
        Assert.Contains($"（{word}進行中的靜音，原到 {oldTo}）", entry.Summary);
        var detail = System.Text.Json.JsonDocument.Parse(entry.DetailJson!).RootElement;
        Assert.Equal(oldTo, detail.GetProperty("PreviousTo").GetString());
        Assert.Equal(extended, detail.GetProperty("Extended").GetBoolean());
    }

    // ── 第 81 輪批次 F（CU-9）：靜音中計數端點 ─────────────────────────────

    [Fact]
    public void CU9_靜音中計數只算今天落在區間內的問題_與清單的CurrentMute同一個判定()
    {
        _owners.Upsert(new IssueProfile { SourceName = "a", EventId = 1, Mutes = new List<MuteInterval> { new() { From = Today.AddDays(-1), To = Today, Reason = "r", ByAccount = "x" } } });   // 今天最後一天：算
        _owners.Upsert(new IssueProfile { SourceName = "b", EventId = 1, Mutes = new List<MuteInterval> { new() { From = Today.AddDays(-5), To = Today.AddDays(-1), Reason = "r", ByAccount = "x" } } });   // 昨天到期：不算
        _owners.Upsert(new IssueProfile { SourceName = "c", EventId = 1, Mutes = new List<MuteInterval> { new() { From = Today.AddDays(1), To = Today.AddDays(3), Reason = "r", ByAccount = "x" } } });   // 明天才開始：不算
        _owners.Upsert(new IssueProfile { SourceName = "d", EventId = 1 });                                                                                                                         // 從未靜音：不算
        var admin = Admin(Maintainer());

        var count = admin.CountMuted();

        Assert.Equal(1, count.Count);
        Assert.Equal(admin.List().Count(o => o.CurrentMute != null), count.Count);
        Assert.Equal(0, new IssueMuteTests().Admin(Maintainer()).CountMuted().Count);
    }
}
