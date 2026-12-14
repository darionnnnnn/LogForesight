using System.Collections.Concurrent;
using LogForesight.Core.Models;
using LogForesight.Core.Persistence;
using LogForesight.Core.Service;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 「這個主機日需不需要 PRTG 腿」只有一份判定（<see cref="DailyAnalysisRecord.PrtgApplicability"/>）：
/// 分析後處理、每日管線收尾（見 <c>PrtgDailyPipelineTests</c>）、復原對帳與復原的現況判定都依它寫腿，
/// 本機來源的主機日不再被一邊寫成功、另一邊改回待補而反覆推進版本。
/// </summary>
public sealed class PrtgApplicabilityWorkflowTests : IDisposable
{
    private static readonly DateTime Day = new(2026, 12, 13);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "lf-prtg-applicability-" + Guid.NewGuid().ToString("N"));
    private readonly StorageBackend _backend;
    private readonly HostDayWorkflowService _workflow;
    private readonly FakeHostStore _hosts = new();
    private readonly FakeIssueCaseStore _cases = new();
    private readonly FakeIssueHandlingStore _issueHandlings = new();
    private readonly FakeHandlingStore _handlingLog = new();
    private readonly FakeIssueOwnerStore _owners = new();
    private readonly FakeAnalysisRecordQuery _records = new();
    private readonly IssueCaseCoordinator _caseCoordinator;

    public PrtgApplicabilityWorkflowTests()
    {
        Directory.CreateDirectory(_root);
        _backend = new StorageBackend(new StorageSettings
        {
            Type = "Sqlite",
            ConnectionString = $"Data Source={Path.Combine(_root, "records.sqlite")};Pooling=False"
        }, _root);
        _workflow = new HostDayWorkflowService(new HostDayWorkflowStore(_backend));
        _caseCoordinator = new IssueCaseCoordinator(_cases, _issueHandlings, _handlingLog, _records, _hosts, _owners);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private NightlyDispatch Dispatch()
    {
        var orders = new FakeWorkOrderStore(_cases);
        var pool = new DispatchCandidatePool { ByUserId = new Dictionary<long, DispatchCandidate>() };
        var ctx = DispatchContext.Build(pool, _owners, orders, _cases, new FakeNoiseMarkStore(), new SystemSettings(), DateTime.Now, TestRules.None);
        var coordinator = new WorkOrderCoordinator(orders, _cases, _issueHandlings, _caseCoordinator, _handlingLog, _hosts);
        return new NightlyDispatch(coordinator, ctx, _hosts);
    }

    private static DailyAnalysisRecord Record(long hostId, AnalysisLogSource source, string? attempt = null, bool pruned = false) => new()
    {
        HostId = hostId, Host = "B-" + hostId, Date = Day, RiskLevel = RiskLevels.Low, LogSource = source,
        LatestNetiqAttemptStatus = attempt, DetailPruned = pruned,
        LatestNetiqAttemptAtUtc = attempt == null ? null : DateTime.UtcNow.AddHours(-3)
    };

    /// <summary>落庫後從復原分頁讀回權威紀錄與它的 SQL 版本</summary>
    private (DailyAnalysisRecord Record, long Revision) Persist(DailyAnalysisRecord record)
    {
        var pruned = record.DetailPruned;
        _backend.RecordStore(new HostKey { HostId = record.HostId, HostName = record.Host }).Append(record);
        if (pruned)
        {
            // 詳情清除由保留期作業直接標在資料列上，寫入不會帶這個旗標
            using var context = _backend.CreateContext();
            var row = context.DailyRecords.Single(r => r.HostId == record.HostId && r.RecordDate == Day);
            row.DetailPruned = true;
            context.SaveChanges();
        }
        var page = _backend.RecordStore().QueryWorkflowRecoveryPage(Day, Day, 0, 50);
        var persisted = Assert.Single(page.Records, r => r.HostId == record.HostId);
        Assert.Equal(pruned, persisted.DetailPruned);
        return (persisted, page.CapturedWriteRevisions![persisted.RecordId]);
    }

    /// <summary>
    /// 本機主機日除了郵件腿（由郵件服務結案，不在分析後處理）之外都已結束：PRTG 腿不再擋住「整體已完成」。
    /// 郵件以「沒有要寄的」結案後即為整體完成。
    /// </summary>
    private void AssertCompleteOnceMailClosed(long hostId)
    {
        var state = _workflow.Get(hostId, Day)!;
        Assert.True(state.CaseIsComplete);
        Assert.NotEqual(WorkflowLegState.Waiting, state.Prtg);
        _workflow.CloseMailPlan(hostId, Day, _workflow.CaptureDeliveryVersion(hostId, Day, state.ParentRecordId!.Value)!, [], "no-recipients");
        var closed = _workflow.Get(hostId, Day)!;
        Assert.True(closed.IsComplete);
        Assert.Equal("complete", closed.WorkflowOutcome);
    }

    private (DailyAnalysisRecord Record, long Revision) Recapture(long hostId)
    {
        var page = _backend.RecordStore().QueryWorkflowRecoveryPage(Day, Day, 0, 50);
        var persisted = Assert.Single(page.Records, r => r.HostId == hostId);
        return (persisted, page.CapturedWriteRevisions![persisted.RecordId]);
    }

    /// <summary>走真實的分析後處理：PRTG 啟用、該日已發佈且評估完成（適用的主機日會被寫成成功）</summary>
    private async Task PostProcess(DailyAnalysisRecord record)
    {
        var registry = new PrtgFindingsRegistry();
        registry.Publish(Day, new Dictionary<long, IReadOnlyList<LogIssueSignature>>(), new Dictionary<long, IReadOnlySet<string>>());
        registry.MarkEvaluated(Day);
        var host = _hosts.Upsert(new WebHost { HostName = record.Host });
        await HostDayPostProcessor.RunAsync(new HostDayPostRequest
        {
            Record = record, HostId = record.HostId, HostName = record.Host, Date = Day,
            Events = new List<EventLogEntryData>(), EventCount = 0, RunId = "run-1",
            PrtgEnabled = true, AiConfigured = false, NeedsAi = false,
            PrtgFindings = registry, Store = _backend.RecordStore(new HostKey { HostId = record.HostId, HostName = record.Host }),
            Workflow = _workflow, CaseCoordinator = _caseCoordinator, Dispatch = Dispatch(),
            RawEventRetentionDays = 14,
            PermissionChangeStore = null, PermissionHostDayClaims = new ConcurrentDictionary<string, byte>()
        });
        _ = host;
    }

    private void AssertNotApplicable(long hostId)
    {
        var state = _workflow.Get(hostId, Day)!;
        Assert.Equal(WorkflowLegState.Disabled, state.Prtg);
        Assert.Equal(HostDayWorkflowState.PrtgNotApplicableReason, state.PrtgFailure);
        Assert.Equal("not-required", state.PrtgReadinessState);
    }

    // ── B-8：真值表 ─────────────────────────────────────────────

    public static TheoryData<AnalysisLogSource, string?, bool, PrtgApplicability> TruthTable()
    {
        var data = new TheoryData<AnalysisLogSource, string?, bool, PrtgApplicability>();
        string?[] attempts = [null, NetiqAttemptStatus.Success, NetiqAttemptStatus.Partial, NetiqAttemptStatus.Failed,
            NetiqAttemptStatus.Running, NetiqAttemptStatus.RetainedIncomplete, NetiqAttemptStatus.Stopped, NetiqAttemptStatus.EmptyOnce];
        foreach (var source in Enum.GetValues<AnalysisLogSource>())
        foreach (var attempt in attempts)
        foreach (var pruned in new[] { false, true })
        {
            // 預期值獨立寫出（照修改前 CanSupplementWithPrtg 的條件），不從實作抄
            var oldCanSupplement = !pruned && (source == AnalysisLogSource.Prtg ||
                source == AnalysisLogSource.Netiq && (attempt == null || attempt == NetiqAttemptStatus.Success));
            var expected = oldCanSupplement ? PrtgApplicability.Applicable
                : pruned || source is AnalysisLogSource.Local or AnalysisLogSource.Unknown ? PrtgApplicability.NotApplicable
                : PrtgApplicability.AwaitingParent;
            data.Add(source, attempt, pruned, expected);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(TruthTable))]
    public void 適用性判定_真值表與CanSupplementWithPrtg一致(AnalysisLogSource source, string? attempt, bool pruned,
        PrtgApplicability expected)
    {
        var record = Record(1, source, attempt, pruned);

        Assert.Equal(expected, record.PrtgApplicability());
        Assert.Equal(expected == PrtgApplicability.Applicable, record.CanSupplementWithPrtg());
    }

    // ── B-1／B-4：分析後處理與復原 ─────────────────────────────

    [Theory]
    [InlineData(9001, AnalysisLogSource.Local)]
    [InlineData(9002, AnalysisLogSource.Unknown)]
    public async Task 本機與來源不明_分析後與復原後PRTG腿都是不適用_版本不變且整體完成(long hostId, AnalysisLogSource source)
    {
        var (record, revision) = Persist(Record(hostId, source));

        await PostProcess(record);
        AssertNotApplicable(hostId);
        var afterAnalysis = _workflow.Get(hostId, Day)!;
        Assert.True(afterAnalysis.CaseIsComplete);

        Assert.True(_workflow.ReconcileAuthorityRecord(record, revision, prtgEnabled: true, aiEnabled: false));
        AssertNotApplicable(hostId);
        var afterRecovery = _workflow.Get(hostId, Day)!;
        Assert.Equal(afterAnalysis.DecisionVersion, afterRecovery.DecisionVersion);
        AssertCompleteOnceMailClosed(hostId);
    }

    [Fact]
    public void 全站未啟用PRTG_本機主機日仍是不帶原因的停用()
    {
        var (record, revision) = Persist(Record(9011, AnalysisLogSource.Local));
        _workflow.RestoreFromRecord(record, aiEnabled: false, prtgEnabled: false);

        Assert.True(_workflow.ReconcileAuthorityRecord(record, revision, prtgEnabled: false, aiEnabled: false));

        var state = _workflow.Get(9011, Day)!;
        Assert.Equal(WorkflowLegState.Disabled, state.Prtg);
        Assert.Null(state.PrtgFailure);
    }

    // ── B-5：詳情已清除 ───────────────────────────────────────

    [Fact]
    public void 詳情已清除_腿原為成功的復原後不變()
    {
        var (record, revision) = Persist(Record(9021, AnalysisLogSource.Netiq, NetiqAttemptStatus.Success, pruned: true));
        _workflow.RestoreFromRecord(record, aiEnabled: false);
        _workflow.SetPrtg(9021, Day, WorkflowLegState.Succeeded, evidenceReady: true);
        var before = _workflow.Get(9021, Day)!;

        Assert.True(_workflow.ReconcileAuthorityRecord(record, revision, prtgEnabled: true, aiEnabled: false));

        var after = _workflow.Get(9021, Day)!;
        Assert.Equal(WorkflowLegState.Succeeded, after.Prtg);
        Assert.Null(after.PrtgFailure);
        Assert.Equal(before.DecisionVersion, after.DecisionVersion);
    }

    [Fact]
    public void 詳情已清除_腿原為待補的復原後轉為不適用()
    {
        var (record, revision) = Persist(Record(9022, AnalysisLogSource.Netiq, NetiqAttemptStatus.Success, pruned: true));
        _workflow.RestoreFromRecord(record, aiEnabled: false);
        _workflow.SetPrtg(9022, Day, WorkflowLegState.Waiting, evidenceReady: false, failure: "prtg-day-not-evaluated");
        var before = _workflow.Get(9022, Day)!;

        Assert.True(_workflow.ReconcileAuthorityRecord(record, revision, prtgEnabled: true, aiEnabled: false));

        AssertNotApplicable(9022);
        Assert.Equal(before.DecisionVersion, _workflow.Get(9022, Day)!.DecisionVersion);
    }

    // ── B-6：NetIQ ───────────────────────────────────────────

    [Fact]
    public async Task NetIQ成功_分析後PRTG腿由評估結果決定為成功()
    {
        var (record, _) = Persist(Record(9031, AnalysisLogSource.Netiq, NetiqAttemptStatus.Success));

        await PostProcess(record);

        var state = _workflow.Get(9031, Day)!;
        Assert.Equal(WorkflowLegState.Succeeded, state.Prtg);
        Assert.Null(state.PrtgFailure);
    }

    [Fact]
    public async Task NetIQ部分取得_分析後與復原後都是待補且原因不變_版本不再推進()
    {
        var (record, revision) = Persist(Record(9032, AnalysisLogSource.Netiq, NetiqAttemptStatus.Partial));

        await PostProcess(record);
        var afterAnalysis = _workflow.Get(9032, Day)!;
        Assert.Equal(WorkflowLegState.Waiting, afterAnalysis.Prtg);
        Assert.Equal(HostDayWorkflowState.PrtgAwaitingParentReason, afterAnalysis.PrtgFailure);

        Assert.True(_workflow.ReconcileAuthorityRecord(record, revision, prtgEnabled: true, aiEnabled: false));
        var afterRecovery = _workflow.Get(9032, Day)!;
        Assert.Equal(WorkflowLegState.Waiting, afterRecovery.Prtg);
        Assert.Equal(HostDayWorkflowState.PrtgAwaitingParentReason, afterRecovery.PrtgFailure);
        Assert.Equal(afterAnalysis.DecisionVersion, afterRecovery.DecisionVersion);
    }

    [Fact]
    public async Task NetIQ部分取得後重查成功_腿回到由評估結果決定()
    {
        var (partial, _) = Persist(Record(9033, AnalysisLogSource.Netiq, NetiqAttemptStatus.Partial));
        await PostProcess(partial);

        partial.LatestNetiqAttemptStatus = NetiqAttemptStatus.Success;
        await PostProcess(partial);

        var state = _workflow.Get(9033, Day)!;
        Assert.Equal(WorkflowLegState.Succeeded, state.Prtg);
        Assert.Null(state.PrtgFailure);
    }

    /// <summary>
    /// 帳本把 NetIQ 嘗試狀態就地回寫成成功、沒有經過新一輪分析後處理：復原要放開「等父紀錄」的腿，
    /// 否則每日管線收尾看到 <c>PrtgDecidedByParent</c> 會一直跳過，腿永遠停在待補。
    /// </summary>
    [Fact]
    public async Task NetIQ部分取得後帳本回寫成功_復原放開等父紀錄的腿_版本不變()
    {
        var (record, revision) = Persist(Record(9034, AnalysisLogSource.Netiq, NetiqAttemptStatus.Partial));
        await PostProcess(record);
        var before = _workflow.Get(9034, Day)!;
        Assert.True(before.PrtgDecidedByParent);

        record.LatestNetiqAttemptStatus = NetiqAttemptStatus.Success;
        _workflow.ReconcileAuthorityRecord(record, revision, prtgEnabled: true, aiEnabled: false);

        var after = _workflow.Get(9034, Day)!;
        Assert.Equal(WorkflowLegState.Waiting, after.Prtg);
        Assert.Null(after.PrtgFailure);
        Assert.False(after.PrtgDecidedByParent);
        Assert.Equal(before.DecisionVersion, after.DecisionVersion);

        // 再一輪：已是現況，不再改動
        _workflow.ReconcileAuthorityRecord(record, revision, prtgEnabled: true, aiEnabled: false);
        Assert.Equal(before.DecisionVersion, _workflow.Get(9034, Day)!.DecisionVersion);
        Assert.Null(_workflow.Get(9034, Day)!.PrtgFailure);
    }

    /// <summary>啟用期間記為不適用的本機主機日，全站停用 PRTG 後一律是不帶原因的停用（執行總表顯示「停用」）</summary>
    [Fact]
    public void 不適用的主機日在全站停用PRTG後復原為不帶原因的停用()
    {
        var (record, revision) = Persist(Record(9012, AnalysisLogSource.Local));
        _workflow.RestoreFromRecord(record, aiEnabled: false);
        Assert.True(_workflow.ReconcileAuthorityRecord(record, revision, prtgEnabled: true, aiEnabled: false));
        AssertNotApplicable(9012);
        var version = _workflow.Get(9012, Day)!.DecisionVersion;

        _workflow.ReconcileAuthorityRecord(record, revision, prtgEnabled: false, aiEnabled: false);

        var state = _workflow.Get(9012, Day)!;
        Assert.Equal(WorkflowLegState.Disabled, state.Prtg);
        Assert.Null(state.PrtgFailure);
        Assert.Equal(version, state.DecisionVersion);
    }

    // ── B-7：站台現況 ─────────────────────────────────────────

    /// <summary>
    /// 站台帳本 <c>workflow_14_20261213</c> 的形狀：本機來源、PRTG 腿待補＋<c>parent-not-eligible-for-prtg</c>、
    /// <c>DecisionVersion</c> 2、案件計畫未結。復原一輪轉為不適用；再三輪復原加一次分析後處理，版本不再增加。
    /// </summary>
    [Fact]
    public async Task 站台現況_本機主機日待補經復原轉為不適用_之後版本不再增加()
    {
        var (record, revision) = Persist(Record(14, AnalysisLogSource.Local));
        _workflow.RestoreFromRecord(record, aiEnabled: false);
        _workflow.SetPrtg(14, Day, WorkflowLegState.Succeeded, evidenceReady: true);
        _workflow.SetPrtg(14, Day, WorkflowLegState.Waiting, evidenceReady: false,
            failure: HostDayWorkflowState.PrtgAwaitingParentReason);
        var seeded = _workflow.Get(14, Day)!;
        Assert.Equal(2, seeded.DecisionVersion);
        Assert.Equal(WorkflowLegState.Waiting, seeded.Prtg);
        Assert.False(seeded.CasePlanClosed);

        Assert.True(_workflow.ReconcileAuthorityRecord(record, revision, prtgEnabled: true, aiEnabled: false));
        AssertNotApplicable(14);
        var converted = _workflow.Get(14, Day)!.DecisionVersion;
        Assert.Equal(2, converted);

        for (var round = 0; round < 3; round++)
        {
            var (current, currentRevision) = Recapture(14);
            Assert.True(_workflow.ReconcileAuthorityRecord(current, currentRevision, prtgEnabled: true, aiEnabled: false));
        }
        await PostProcess(record);
        var (last, lastRevision) = Recapture(14);
        Assert.True(_workflow.ReconcileAuthorityRecord(last, lastRevision, prtgEnabled: true, aiEnabled: false));

        AssertNotApplicable(14);
        Assert.Equal(converted, _workflow.Get(14, Day)!.DecisionVersion);
    }
}
