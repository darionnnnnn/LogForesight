using LogForesight.Core;
using LogForesight.Core.Analysis;
using LogForesight.Core.Models;
using LogForesight.Core.Persistence;
using LogForesight.Core.Persistence.Sql;
using LogForesight.Core.Service;
using LogForesight.Web.Services;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// PRTG 每日路徑（docs/PRTG-SPEC.md §3）的**就緒保底**：
/// 不論走哪條路離開（PRTG 未啟用、初始化失敗、取消），都必須發佈 finding 登錄簿並送
/// `prtg-findings-ready`。少了這道，AI 分析排程會一路等到整趟取數結束——等於這個機制沒做，
/// 而症狀只是「AI 晚了幾小時」，不會有任何錯誤訊息。
/// </summary>
[Collection("KnownIssueCatalogState")]
public class PrtgDailyPipelineTests : IDisposable
{
    private readonly string _dir;
    private readonly StorageBackend _backend;

    public PrtgDailyPipelineTests()
    {
        KnownIssueCatalog.Initialize(KnownIssueSeed.CreateRules());
        _dir = Path.Combine(Path.GetTempPath(), "lf-test-prtg-pipeline-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _backend = new StorageBackend(
            new StorageSettings { Type = "Sqlite", ConnectionString = $"Data Source={Path.Combine(_dir, "test.db")}" },
            _dir);
    }

    public void Dispose()
    {
        KnownIssueCatalog.Initialize(KnownIssueSeed.CreateRules());
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        GC.SuppressFinalize(this);
    }

    private sealed class CollectingConsole : IRunConsole
    {
        public List<string> Lines { get; } = new();
        public Action<string>? OnWriteLine { get; set; }
        public void WriteLine(string message = "")
        {
            Lines.Add(message);
            OnWriteLine?.Invoke(message);
        }
    }

    private sealed class CollectingProgress : IRunProgress
    {
        public List<string> Phases { get; } = new();
        public List<(string Phase, int Done, int Total)> Reports { get; } = new();
        public Action<string, int, int>? OnReport { get; set; }
        public void Report(string phase, int done, int total)
        {
            Phases.Add(phase);
            Reports.Add((phase, done, total));
            OnReport?.Invoke(phase, done, total);
        }
    }

    private sealed class TrackingHostStore(IHostStore inner) : IHostStore
    {
        private readonly Dictionary<string, int> _getAllCallsByCaller = new(StringComparer.Ordinal);
        public int GetAllCalls { get; private set; }
        public int CapturePrtgSnapshotCalls { get; private set; }
        public IReadOnlyDictionary<string, int> GetAllCallsByCaller => _getAllCallsByCaller;
        public List<WebHost> GetAll()
        {
            GetAllCalls++;
            var method = new StackTrace().GetFrame(1)?.GetMethod();
            var declaringType = method?.DeclaringType;
            var callerType = declaringType?.DeclaringType ?? declaringType;
            var callerMethod = method?.Name;
            if (callerMethod == "MoveNext" && declaringType?.Name is { } stateMachine && stateMachine.StartsWith('<'))
            {
                var stateMachineEnd = stateMachine.IndexOf('>');
                if (stateMachineEnd > 1) callerMethod = stateMachine[1..stateMachineEnd];
            }
            var caller = $"{callerType?.Name}.{callerMethod}";
            _getAllCallsByCaller[caller] = _getAllCallsByCaller.GetValueOrDefault(caller) + 1;
            return inner.GetAll();
        }
        public PrtgHostSnapshot CapturePrtgSnapshot()
        { CapturePrtgSnapshotCalls++; return inner.CapturePrtgSnapshot(); }
        public long DataVersion => inner.DataVersion;
        public WebHost? Get(long hostId) => inner.Get(hostId);
        public WebHost? FindByName(string hostName) => inner.FindByName(hostName);
        public WebHost Upsert(WebHost host) => inner.Upsert(host);
        public WebHost Touch(string hostName, DateTime reportedAt, string source = "local") => inner.Touch(hostName, reportedAt, source);
        public WebHost? TouchNetiq(long hostId, string? displayName, DateTime reportedAt) => inner.TouchNetiq(hostId, displayName, reportedAt);
        public void SetGroups(long hostId, IEnumerable<long> groupIds) => inner.SetGroups(hostId, groupIds);
        public void SetHighVolume(long hostId, bool isHighVolume) => inner.SetHighVolume(hostId, isHighVolume);
        public HostGroupsBatchResult SetGroupsBatch(IEnumerable<long> hostIds, IEnumerable<long> groupIds, bool replace) =>
            inner.SetGroupsBatch(hostIds, groupIds, replace);
        public void SetOwners(long hostId, IEnumerable<long> userIds) => inner.SetOwners(hostId, userIds);
        public void Merge(long sourceHostId, long targetHostId) => inner.Merge(sourceHostId, targetHostId);
        public void Unmerge(long hostId) => inner.Unmerge(hostId);
        public TResult MutateBatch<TResult>(Func<List<WebHost>, TResult> mutation) => inner.MutateBatch(mutation);
        public void MutateBatch(Action<List<WebHost>> mutation) => inner.MutateBatch(mutation);
    }

    private (AnalysisRunContext Ctx, CollectingConsole Console, CollectingProgress Progress, PrtgFindingsRegistry Registry)
        CreateContext(CancellationToken ct = default, HostDayWorkflowService? workflow = null)
    {
        // 監看政策兩份清單都空＝全部已對應主機；fixture 只需要套用自動分類。
        var prtgStore = _backend.PrtgStore();
        var fixtureSettings = new SystemSettingsStore(_backend.Blob("system_settings")).Get();
        if (prtgStore.GetSensorStatuses().Count > 0)
            prtgStore.ApplyAutoCategories(PrtgSensorTypeCategoryMap.ParseOverrides(
                fixtureSettings.PrtgSensorTypeCategoryOverrides).Map);
        var console = new CollectingConsole();
        var progress = new CollectingProgress();
        var registry = new PrtgFindingsRegistry();

        var caseCoordinator = new IssueCaseCoordinator(
            _backend.IssueCaseStore(),
            _backend.IssueHandlingStore(),
            _backend.RecordHandlingStore(),
            _backend.RecordStore(),
            new HostStore(_backend.Blob("hosts")),
            new IssueOwnerStore(_backend.Blob("issue_owners")));
        var dispatch = NightlyDispatchFakes.Create(
            _backend.IssueCaseStore(), _backend.IssueHandlingStore(), _backend.RecordHandlingStore(),
            new HostStore(_backend.Blob("hosts")), new IssueOwnerStore(_backend.Blob("issue_owners")), caseCoordinator);

        var recorder = new BatchRunRecorder(
            new BatchRunStore(_backend.LogStore("batch_runs"), _backend.LogStore("batch_run_logs")),
            "test-host", Array.Empty<string>());

        var ctx = new AnalysisRunContext(
            new RunRequest(), new AppSettings(), new RetentionOptions(), console, ct,
            new EventLogService(), caseCoordinator, _backend.RiskyEventStore(), recorder,
            new OrchestratorResult(), UseAi: false, progress, registry, dispatch,
            PrtgEnabled: fixtureSettings.PrtgEnabled, Workflow: workflow);

        return (ctx, console, progress, registry);
    }

    private void SeedNetiqParent(WebHost host, DateTime day, IReadOnlyList<LogIssueSignature>? issues = null,
        bool aiAnalyzed = true)
    {
        _backend.RecordStore(new HostKey { HostId = host.HostId, HostName = host.HostName }).Append(new DailyAnalysisRecord
        {
            LogSource = AnalysisLogSource.Netiq,
            Date = day.Date,
            HostId = host.HostId,
            Host = host.HostName,
            RiskLevel = RiskLevels.Low,
            AiAnalyzed = aiAnalyzed,
            RiskBasis = "NetIQ fixture baseline",
            PrtgBaselineRiskLevel = RiskLevels.Low,
            PrtgBaselineRiskBasis = "NetIQ fixture baseline",
            TopIssues = issues?.ToList() ?? []
        });
    }

    private static string PrtgEventKey(string ruleCode, long sensorId) => $"prtg:{ruleCode}:{sensorId}";

    /// <summary>
    /// PRTG 未啟用時整條路徑短路，但**仍要宣告就緒**——
    /// 「算不出東西」與「還沒算完」必須分得出來，否則 AI 會空等一整晚。
    /// </summary>
    [Fact]
    public void 整趟階段失敗的逐日說明講出是哪個階段()
    {
        Assert.Equal("整趟擷取階段失敗：[階段 3/4] 狀態變更同步失敗：逾時",
            PrtgDailyPipeline.StageFailureNote(new[] { "[階段 3/4] 狀態變更同步失敗：逾時" }));
        Assert.StartsWith("整趟擷取 2 個階段失敗，第一個：[階段 2/4]",
            PrtgDailyPipeline.StageFailureNote(new[] { "[階段 2/4] ✗ 3 台裝置的感測器取得失敗：1、2、3", "[階段 3/4] x" }));
        Assert.Equal(120, PrtgDailyPipeline.StageFailureNote(new[] { new string('長', 300) }).Length - "整趟擷取階段失敗：".Length);
        Assert.Contains("重要紀錄", PrtgDailyPipeline.StageFailureNote(Array.Empty<string>()));
    }

    [Fact]
    public async Task PRTG未啟用時仍宣告就緒並送出訊號()
    {
        // 預設設定即為 PrtgEnabled = false
        var (ctx, console, progress, registry) = CreateContext();

        await PrtgDailyPipeline.RunAsync(
            ctx, _backend, new HostStore(_backend.Blob("hosts")),
            new[] { DateTime.Today.AddDays(-1) }, Task.CompletedTask, hostIds: null, guard: null);

        Assert.True(registry.IsReady);
        Assert.Contains(RunPhases.PrtgFindingsReady, progress.Phases);
        Assert.Contains(RunPhases.PrtgDone, progress.Phases);
        Assert.Contains(console.Lines, l => l.Contains("PRTG 未啟用"));
    }

    [Fact]
    public async Task 執行中停用PRTG_逐日開始前停止且不取消其他分析()
    {
        new SystemSettingsStore(_backend.Blob("system_settings")).Update(s =>
        {
            s.PrtgEnabled = true;
            s.PrtgUrl = "https://127.0.0.1:1";
            s.PrtgAuthMode = PrtgAuthModes.Token;
            s.PrtgApiTokenEnc = CryptoHelper.Encrypt("token");
            s.PrtgTimeoutSeconds = 1;
        });
        var (ctx, console, progress, registry) = CreateContext();
        progress.OnReport = (phase, _, total) =>
        {
            if (phase == RunPhases.PrtgDateRange && total == 0)
                new SystemSettingsStore(_backend.Blob("system_settings")).Update(s => s.PrtgEnabled = false);
        };
        var otherAnalysis = Task.CompletedTask;

        await PrtgDailyPipeline.RunAsync(ctx, _backend, new HostStore(_backend.Blob("hosts")),
            new[] { DateTime.Today.AddDays(-1), DateTime.Today.AddDays(-2) }, otherAnalysis, hostIds: null);

        Assert.True(otherAnalysis.IsCompletedSuccessfully);
        Assert.True(registry.IsReady);
        Assert.Contains(console.Lines, line => line.Contains("停止後續 PRTG 工作"));
        Assert.DoesNotContain(progress.Reports, report => report.Phase == RunPhases.PrtgDateRange && report.Total > 0);
        ctx.RunRecorder.Finish(0);
        var run = new BatchRunStore(_backend.LogStore("batch_runs"), _backend.LogStore("batch_run_logs"))
            .GetRun(ctx.RunRecorder.RunId);
        Assert.Equal(BatchRun.PrtgOutcomePartial, run!.PrtgOutcome);
        Assert.Equal(new[] { DateTime.Today.AddDays(-1), DateTime.Today.AddDays(-2) }, run.PrtgDays!.Select(stat => stat.Date));
        Assert.All(run.PrtgDays!, stat =>
        {
            Assert.Equal(BatchRun.PrtgOutcomePartial, stat.Outcome);
            Assert.Equal(0, stat.Findings);
            Assert.Contains("未完成評估", stat.Note);
        });
    }

    [Fact]
    public async Task 執行中修改非PRTG設定_不中斷PRTG逐日分析()
    {
        new SystemSettingsStore(_backend.Blob("system_settings")).Update(s =>
        {
            s.PrtgEnabled = true;
            s.PrtgUrl = "https://127.0.0.1:1";
            s.PrtgAuthMode = PrtgAuthModes.Token;
            s.PrtgApiTokenEnc = CryptoHelper.Encrypt("token");
            s.PrtgTimeoutSeconds = 1;
        });
        var (ctx, console, progress, _) = CreateContext();
        progress.OnReport = (phase, _, total) =>
        {
            if (phase == RunPhases.PrtgDateRange && total == 0)
                new SystemSettingsStore(_backend.Blob("system_settings")).Update(s => s.MailEnabled = !s.MailEnabled);
        };

        await PrtgDailyPipeline.RunAsync(ctx, _backend, new HostStore(_backend.Blob("hosts")),
            new[] { DateTime.Today.AddDays(-1), DateTime.Today.AddDays(-2) }, Task.CompletedTask, hostIds: null);

        Assert.DoesNotContain(console.Lines, line => line.Contains("停止後續 PRTG 工作"));
        Assert.Equal(2, progress.Reports.Count(report => report.Phase == RunPhases.PrtgDateRange && report.Total > 0));
    }

    [Fact]
    public async Task 逐日開始前取消_保留取消訊號且每個未評估日期明示部分完成()
    {
        EnableConservativePrtgWithDefaultWhitelist();
        using var cancellation = new CancellationTokenSource();
        var (ctx, _, progress, registry) = CreateContext(cancellation.Token);
        progress.OnReport = (phase, _, total) =>
        {
            if (phase == RunPhases.PrtgDateRange && total == 0) cancellation.Cancel();
        };
        var days = new[] { DateTime.Today.AddDays(-1), DateTime.Today.AddDays(-2) };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PrtgDailyPipeline.RunAsync(ctx, _backend,
            new HostStore(_backend.Blob("hosts")), days, Task.CompletedTask, hostIds: null));
        Assert.True(registry.IsReady);
        ctx.RunRecorder.Finish(1);
        var run = new BatchRunStore(_backend.LogStore("batch_runs"), _backend.LogStore("batch_run_logs"))
            .GetRun(ctx.RunRecorder.RunId)!;
        Assert.Equal(BatchRun.PrtgOutcomePartial, run.PrtgOutcome);
        Assert.Equal(days, run.PrtgDays!.Select(stat => stat.Date));
        Assert.All(run.PrtgDays!, stat =>
        {
            Assert.Equal(BatchRun.PrtgOutcomePartial, stat.Outcome);
            Assert.Contains("作業已取消", stat.Note);
        });
    }

    /// <summary>
    /// 設定了啟用但連線位址無效（初始化就失敗）時同樣要就緒——
    /// 失敗隔離的另一面：PRTG 壞掉不能讓 AI 跟著卡住。
    /// </summary>
    [Fact]
    public async Task 初始化失敗時仍宣告就緒()
    {
        new SystemSettingsStore(_backend.Blob("system_settings")).Update(s =>
        {
            s.PrtgEnabled = true;
            // 非 http/https 的 scheme 讓 PrtgClient 在建構時就擲例外——這才是「初始化失敗」，
            // 走的是最外層 catch → finally 的保底；連不上的位址只會讓階段 1 失敗、流程照常往下走。
            s.PrtgUrl = "ftp://prtg.example";
            s.PrtgAuthMode = PrtgAuthModes.Token;
            s.PrtgApiTokenEnc = CryptoHelper.Encrypt("token");
            s.PrtgTimeoutSeconds = 5;
            s.PrtgFetchStrategy = PrtgFetchStrategy.Aggressive;
        });

        var (ctx, _, progress, registry) = CreateContext();
        var days = new[] { DateTime.Today.AddDays(-1), DateTime.Today.AddDays(-2) };

        await PrtgDailyPipeline.RunAsync(
            ctx, _backend, new HostStore(_backend.Blob("hosts")), days, Task.CompletedTask, hostIds: null, guard: null);

        Assert.True(registry.IsReady);
        Assert.Contains(RunPhases.PrtgFindingsReady, progress.Phases);
        Assert.Contains(RunPhases.PrtgDone, progress.Phases);

        // 逐日迴圈之前就失敗：每一天都要記成 failed，總表才不會把這幾天當成沒有逐日統計的舊紀錄去猜
        ctx.RunRecorder.Finish(0);
        var run = new BatchRunStore(_backend.LogStore("batch_runs"), _backend.LogStore("batch_run_logs"))
            .GetRun(ctx.RunRecorder.RunId);
        Assert.NotNull(run!.PrtgDays);
        Assert.Equal(days.Select(d => d.Date), run.PrtgDays!.Select(s => s.Date));
        Assert.All(run.PrtgDays, s => Assert.Equal(BatchRun.PrtgOutcomeFailed, s.Outcome));
    }

    /// <summary>
    /// 就緒訊號**必須排在 `prtg-done` 之前**：AI 排程據此決定「當日待補現在可不可以判讀」，
    /// 排在收尾之後等於白做——那時整條路徑已經結束了。
    /// </summary>
    [Fact]
    public async Task 就緒訊號排在收尾訊號之前()
    {
        var (ctx, _, progress, _) = CreateContext();

        await PrtgDailyPipeline.RunAsync(
            ctx, _backend, new HostStore(_backend.Blob("hosts")),
            new[] { DateTime.Today.AddDays(-1) }, Task.CompletedTask, hostIds: null, guard: null);

        var readyAt = progress.Phases.IndexOf(RunPhases.PrtgFindingsReady);
        var doneAt = progress.Phases.IndexOf(RunPhases.PrtgDone);

        Assert.True(readyAt >= 0 && doneAt >= 0);
        Assert.True(readyAt < doneAt, "prtg-findings-ready 必須早於 prtg-done");
    }

    [Fact]
    public async Task 停用磁碟趨勢規則時不產生正式finding且仍正常宣告就緒()
    {
        Assert.DoesNotContain(KnownIssueCatalog.Rules, r =>
            r.PrtgRuleCode == PrtgRuleEvaluator.RuleDiskFreeTrend && r.PrtgSensorCategory == PrtgSensorCategories.Disk);
        Assert.Contains(KnownIssueSeed.CreateRules(), r =>
            r.PrtgRuleCode == PrtgRuleEvaluator.RuleDiskFreeTrend && r.PrtgSensorCategory == PrtgSensorCategories.Disk && !r.Enabled);

        // 無效 scheme 讓結構擷取階段立即失敗，後續規則與發布流程仍會繼續，不呼叫 PRTG。
        new SystemSettingsStore(_backend.Blob("system_settings")).Update(s =>
        {
            s.PrtgEnabled = true;
            s.PrtgUrl = "ftp://invalid.example";
            s.PrtgAuthMode = PrtgAuthModes.Token;
            s.PrtgApiTokenEnc = CryptoHelper.Encrypt("token");
        });

        var (ctx, console, progress, registry) = CreateContext();
        await PrtgDailyPipeline.RunAsync(ctx, _backend, new HostStore(_backend.Blob("hosts")),
            new[] { DateTime.Today.AddDays(-1) }, Task.CompletedTask, hostIds: null);

        Assert.True(registry.IsReady);
        Assert.DoesNotContain(console.Lines, line => line.Contains("磁碟趨勢正式評估完成"));
        Assert.True(progress.Phases.IndexOf(RunPhases.PrtgFindingsReady) < progress.Phases.IndexOf(RunPhases.PrtgDone));
    }

    /// <summary>可控的手動作業閘門：回報指定作業執行中，被等待後轉為閒置並記錄呼叫次數。</summary>
    private sealed class FakeManualWorkGate : IPrtgManualWorkGate
    {
        private PrtgManualWork _running;
        private readonly PrtgManualWaitOutcome _outcome;

        public FakeManualWorkGate(PrtgManualWork running, PrtgManualWaitOutcome outcome = PrtgManualWaitOutcome.MirrorFresh)
        {
            _running = running;
            _outcome = outcome;
        }

        public int WaitCalls { get; private set; }

        public PrtgManualWork Running => _running;

        public Task<PrtgManualWaitOutcome> WaitUntilIdleAsync(PrtgManualWork observed, CancellationToken ct)
        {
            WaitCalls++;
            Assert.Equal(_running, observed);
            _running = PrtgManualWork.None;
            return Task.FromResult(_outcome);
        }
    }

    private (WebHost Host, DateTime Day, HostStore Hosts) SeedDownSensorForYesterday()
    {
        EnableUnreachablePrtg();
        var day = DateTime.Today.AddDays(-1);
        var hostStore = new HostStore(_backend.Blob("hosts"));
        var host = hostStore.Upsert(new WebHost { Source = "netiq", HostName = "SRV-RESUME", Active = true, IpAddress = "192.168.1.1" });
        var prtgStore = _backend.PrtgStore();
        var now = DateTime.Now;
        prtgStore.UpsertDevices(new[] { new PrtgDeviceRow { Objid = 1, Name = "SRV-RESUME", Ip = "192.168.1.1" } }, now);
        prtgStore.UpsertSensors(new[] { new PrtgSensorRow { Objid = 2001, DeviceObjid = 1, Name = "Disk", SensorType = "SNMP Disk Free" } }, now);
        prtgStore.AppendStateChanges(new[] { new PrtgStateChangeRow { SensorObjid = 2001, ChangedAt = day.AddHours(2), Status = "Down" } });
        MapDeviceToHost(day, 1, host);
        SeedNetiqParent(host, day);
        return (host, day, hostStore);
    }

    /// <summary>
    /// B-1（每日管線收尾）：腿由父紀錄決定的主機日（本機來源＝不適用、NetIQ 部分取得＝等重查），
    /// 收尾對帳不以該日評估結果覆寫，版本不推進；適用的 NetIQ 主機日照舊寫成功。
    /// </summary>
    [Fact]
    public async Task 收尾對帳_腿由父紀錄決定的主機日不被評估結果覆寫()
    {
        var (_, day, hostStore) = SeedDownSensorForYesterday();
        var workflow = new HostDayWorkflowService(new HostDayWorkflowStore(_backend));
        DailyAnalysisRecord Parent(long hostId, AnalysisLogSource source, string? attempt) => new()
        {
            HostId = hostId, Host = "B1-" + hostId, Date = day, RiskLevel = RiskLevels.Low,
            LogSource = source, LatestNetiqAttemptStatus = attempt
        };
        var local = Parent(9801, AnalysisLogSource.Local, null);
        var partial = Parent(9802, AnalysisLogSource.Netiq, NetiqAttemptStatus.Partial);
        var netiq = Parent(9803, AnalysisLogSource.Netiq, NetiqAttemptStatus.Success);
        foreach (var record in new[] { local, partial, netiq })
        {
            workflow.ParentSucceeded(record.HostId, record.Host, day, "run-1", 0,
                HostDayWorkflowFingerprint.ForParentRecord(record), prtgEnabled: true, aiEnabled: false);
            workflow.RecordParentDecidedPrtg(record);
        }
        var versions = new[] { local, partial }.ToDictionary(r => r.HostId, r => workflow.Get(r.HostId, day)!.DecisionVersion);
        var (ctx, _, _, registry) = CreateContext(workflow: workflow);

        await PrtgDailyPipeline.RunAsync(ctx, _backend, hostStore, new[] { day }, Task.CompletedTask, hostIds: null, guard: null);

        Assert.True(registry.IsEvaluated(day));
        var localLeg = workflow.Get(local.HostId, day)!;
        Assert.Equal(WorkflowLegState.Disabled, localLeg.Prtg);
        Assert.Equal(HostDayWorkflowState.PrtgNotApplicableReason, localLeg.PrtgFailure);
        Assert.Equal(versions[local.HostId], localLeg.DecisionVersion);
        var partialLeg = workflow.Get(partial.HostId, day)!;
        Assert.Equal(WorkflowLegState.Waiting, partialLeg.Prtg);
        Assert.Equal(HostDayWorkflowState.PrtgAwaitingParentReason, partialLeg.PrtgFailure);
        Assert.Equal(versions[partial.HostId], partialLeg.DecisionVersion);
        Assert.Equal(WorkflowLegState.Succeeded, workflow.Get(netiq.HostId, day)!.Prtg);
    }

    /// <summary>
    /// 第二個窗口沿用同步：不打 PRTG，但規則評估與發佈照跑——登錄簿要有內容，
    /// 否則這一趟才落地的主機日拿不到 finding，workflow 也會記成等待。
    /// </summary>
    [Fact]
    public async Task 沿用本日同步_不打PRTG但登錄簿仍有finding且下一窗口可再沿用()
    {
        var (host, day, hostStore) = SeedDownSensorForYesterday();
        var (ctx, console, progress, registry) = CreateContext();

        await PrtgDailyPipeline.RunAsync(ctx, _backend, hostStore, new[] { day }, Task.CompletedTask,
            hostIds: null, guard: null, reuseSyncFrom: DateTime.Today.AddHours(1));

        Assert.DoesNotContain(console.Lines, l => l.Contains("開始同步 PRTG 裝置結構鏡像"));
        Assert.Contains(console.Lines, l => l.Contains("沿用本日 01:00"));
        Assert.True(registry.IsEvaluated(day));
        Assert.NotEmpty(registry.For(host.HostId, day));
        Assert.Contains(RunPhases.PrtgFindingsReady, progress.Phases);

        ctx.RunRecorder.Finish(0);
        var run = new BatchRunStore(_backend.LogStore("batch_runs"), _backend.LogStore("batch_run_logs")).GetRun(ctx.RunRecorder.RunId)!;
        var stat = run.PrtgDays!.Single();
        Assert.Contains("沿用本日 01:00", stat.Note);
        Assert.True(stat.SourceSynced);
        Assert.Equal(DateTime.Today.AddHours(1), stat.SourceSyncedAt);
        Assert.False(stat.NeedsReevaluation);
        Assert.Equal(RunPhaseOutcomes.Skipped, run.Phases!.Single(p => p.Key == RunTimingPhases.PrtgSync).Outcome);
    }

    [Fact]
    public async Task 沿用同步有待補裝置_補不到仍記待補並標重評()
    {
        var (_, day, hostStore) = SeedDownSensorForYesterday();
        // 保守策略不做夜間逐顆取數：否則連不到 PRTG 的失敗顆數也會讓 Outcome 變 partial，這案就驗不到「待補本身」
        new SystemSettingsStore(_backend.Blob("system_settings")).Update(x => x.PrtgFetchStrategy = PrtgFetchStrategy.Conservative);
        var (ctx, console, _, _) = CreateContext();

        await PrtgDailyPipeline.RunAsync(ctx, _backend, hostStore, new[] { day }, Task.CompletedTask,
            hostIds: null, guard: null, reuseSyncFrom: DateTime.Today.AddHours(1),
            reusePending: (new long[] { 1 }, new long[] { 1 }));

        Assert.DoesNotContain(console.Lines, l => l.Contains("開始同步 PRTG 裝置結構鏡像"));
        Assert.Contains(console.Lines, l => l.Contains("續補上一趟的待補裝置"));
        ctx.RunRecorder.Finish(0);
        var stat = new BatchRunStore(_backend.LogStore("batch_runs"), _backend.LogStore("batch_run_logs")).GetRun(ctx.RunRecorder.RunId)!.PrtgDays!.Single();
        Assert.Equal(new long[] { 1 }, stat.PendingSensorDevices);
        Assert.Equal(new long[] { 1 }, stat.PendingMessageDevices);
        Assert.Equal(BatchRun.PrtgOutcomePartial, stat.Outcome);
        Assert.Contains("台待補", stat.Note);
        Assert.True(stat.NeedsReevaluation);
        Assert.True(stat.SourceSynced);
    }

    [Fact]
    public async Task 沿用同步的續補被窗口結束取消_統計仍標已同步並保留待補清單()
    {
        var (_, day, hostStore) = SeedDownSensorForYesterday();
        using var cancellation = new CancellationTokenSource();
        var (ctx, _, progress, _) = CreateContext(cancellation.Token);
        // 續補第一台一回報就取消：模擬窗口到點
        progress.OnReport = (phase, _, _) =>
        {
            if (phase == PrtgFetchService.PrtgSyncSensorsPhase) cancellation.Cancel();
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PrtgDailyPipeline.RunAsync(ctx, _backend, hostStore, new[] { day }, Task.CompletedTask,
            hostIds: null, guard: null, reuseSyncFrom: DateTime.Today.AddHours(1),
            reusePending: (new long[] { 1 }, new long[] { 1 })));

        ctx.RunRecorder.Finish(1);
        var stat = new BatchRunStore(_backend.LogStore("batch_runs"), _backend.LogStore("batch_run_logs")).GetRun(ctx.RunRecorder.RunId)!.PrtgDays!.Single();
        // 同步沒壞：下一窗口照樣沿用、只補這兩台；寫成未同步會整段重做
        Assert.True(stat.SourceSynced);
        Assert.Equal(DateTime.Today.AddHours(1), stat.SourceSyncedAt);
        Assert.Equal(new long[] { 1 }, stat.PendingSensorDevices);
        Assert.Equal(new long[] { 1 }, stat.PendingMessageDevices);
        Assert.Contains("作業已取消", stat.Note);
    }

    [Fact]
    public async Task 來源同步失敗_統計標示未同步_下一窗口不會沿用()
    {
        var (_, day, hostStore) = SeedDownSensorForYesterday();
        var (ctx, console, _, _) = CreateContext();

        await PrtgDailyPipeline.RunAsync(ctx, _backend, hostStore, new[] { day }, Task.CompletedTask, hostIds: null, guard: null);

        Assert.Contains(console.Lines, l => l.Contains("開始同步 PRTG 裝置結構鏡像"));
        ctx.RunRecorder.Finish(0);
        var run = new BatchRunStore(_backend.LogStore("batch_runs"), _backend.LogStore("batch_run_logs")).GetRun(ctx.RunRecorder.RunId)!;
        Assert.False(run.PrtgDays!.Single().SourceSynced);
    }

    /// <summary>續補待補清單只留當前取數範圍內的裝置：範圍外的不補、也不再列為待補（範圍兩側各一案）。</summary>
    [Fact]
    public async Task 沿用同步續補_待補清單與當前範圍取交集_範圍外的裝置被捨棄且範圍內的保留()
    {
        var (_, day, hostStore) = SeedDownSensorForYesterday();
        new SystemSettingsStore(_backend.Blob("system_settings")).Update(x => x.PrtgFetchStrategy = PrtgFetchStrategy.Conservative);
        var (ctx, console, _, _) = CreateContext();

        await PrtgDailyPipeline.RunAsync(ctx, _backend, hostStore, new[] { day }, Task.CompletedTask,
            hostIds: null, guard: null, reuseSyncFrom: DateTime.Today.AddHours(1),
            reusePending: (new long[] { 1, 9999 }, new long[] { 1, 8888 }));

        ctx.RunRecorder.Finish(0);
        var stat = new BatchRunStore(_backend.LogStore("batch_runs"), _backend.LogStore("batch_run_logs")).GetRun(ctx.RunRecorder.RunId)!.PrtgDays!.Single();
        // 連不上 PRTG：範圍內的 1 補不到、仍待補；範圍外的 9999／8888 不再出現
        Assert.Equal(new long[] { 1 }, stat.PendingSensorDevices);
        Assert.Equal(new long[] { 1 }, stat.PendingMessageDevices);
        Assert.Contains(console.Lines, l => l.Contains("不在目前的取數範圍內"));
    }

    [Fact]
    public async Task 沿用同步續補_主機被移出範圍後待補清單清空_不再續補也不標部分完成()
    {
        var (_, day, hostStore) = SeedDownSensorForYesterday();
        new SystemSettingsStore(_backend.Blob("system_settings")).Update(x => x.PrtgFetchStrategy = PrtgFetchStrategy.Conservative);
        // 範圍縮小：最近一份對應裡這台裝置不再是 ok（改成 unmatched），它不再屬於取數範圍
        _backend.PrtgStore().ReplaceHostMapForDate(day, new[]
        {
            new PrtgHostMapRow { MapDate = day, DeviceObjid = 1, MapStatus = PrtgMapStatus.Unmatched, CreatedAt = DateTime.Now }
        });
        var (ctx, console, _, _) = CreateContext();

        await PrtgDailyPipeline.RunAsync(ctx, _backend, hostStore, new[] { day }, Task.CompletedTask,
            hostIds: null, guard: null, reuseSyncFrom: DateTime.Today.AddHours(1),
            reusePending: (new long[] { 1 }, new long[] { 1 }));

        ctx.RunRecorder.Finish(0);
        var run = new BatchRunStore(_backend.LogStore("batch_runs"), _backend.LogStore("batch_run_logs")).GetRun(ctx.RunRecorder.RunId)!;
        var stat = run.PrtgDays!.Single();
        Assert.Empty(stat.PendingSensorDevices ?? Array.Empty<long>());
        Assert.Empty(stat.PendingMessageDevices ?? Array.Empty<long>());
        Assert.Equal(RunPhaseOutcomes.Success, run.Phases!.Single(p => p.Key == RunTimingPhases.PrtgSync).Outcome);
    }

    /// <summary>
    /// 續補的取數範圍算不出來：不續補、待補清單原樣保留、整趟標部分完成，規則評估照常執行（不退回「全部補」）。
    /// </summary>
    [Fact]
    public async Task 沿用同步續補_範圍計算失敗時待補清單保留且標部分完成_規則評估照常執行()
    {
        var (host, day, innerHostStore) = SeedDownSensorForYesterday();
        new SystemSettingsStore(_backend.Blob("system_settings")).Update(x => x.PrtgFetchStrategy = PrtgFetchStrategy.Conservative);
        var hostStore = new ScopeBreakingHostStore(innerHostStore);
        var (ctx, console, _, registry) = CreateContext();
        // 續補開始前才讓範圍計算（讀主機主檔）失敗：之前的步驟照常
        console.OnWriteLine = line => { if (line.Contains("續補上一趟的待補裝置")) hostStore.Armed = true; };

        await PrtgDailyPipeline.RunAsync(ctx, _backend, hostStore, new[] { day }, Task.CompletedTask,
            hostIds: null, guard: null, reuseSyncFrom: DateTime.Today.AddHours(1),
            reusePending: (new long[] { 1 }, new long[] { 1 }));

        Assert.Contains(console.Lines, l => l.Contains("取數範圍計算失敗，本趟不續補"));
        // 例外原文（含標記）只進記錄檔，不進維護主控台與執行里程碑
        Assert.DoesNotContain(console.Lines, l => l.Contains("主機主檔暫時讀不到"));
        // 規則評估照常執行
        Assert.True(registry.IsEvaluated(day));
        Assert.NotEmpty(registry.For(host.HostId, day));
        ctx.RunRecorder.Finish(0);
        var run = new BatchRunStore(_backend.LogStore("batch_runs"), _backend.LogStore("batch_run_logs")).GetRun(ctx.RunRecorder.RunId)!;
        var stat = run.PrtgDays!.Single();
        Assert.Equal(new long[] { 1 }, stat.PendingSensorDevices);
        Assert.Equal(new long[] { 1 }, stat.PendingMessageDevices);
        Assert.Equal(BatchRun.PrtgOutcomePartial, stat.Outcome);
        Assert.True(stat.NeedsReevaluation);
        Assert.DoesNotContain("主機主檔暫時讀不到", System.Text.Json.JsonSerializer.Serialize(run));
        Assert.Equal(RunPhaseOutcomes.Partial, run.Phases!.Single(p => p.Key == RunTimingPhases.PrtgSync).Outcome);
    }

    /// <summary>啟動（Armed）後 GetAll 擲例外，其餘轉送：用來讓續補的取數範圍計算失敗、其他步驟不受影響。</summary>
    private sealed class ScopeBreakingHostStore(IHostStore inner) : IHostStore
    {
        public bool Armed { get; set; }
        public List<WebHost> GetAll() => Armed ? throw new InvalidOperationException("主機主檔暫時讀不到") : inner.GetAll();
        public PrtgHostSnapshot CapturePrtgSnapshot() => inner.CapturePrtgSnapshot();
        public long DataVersion => inner.DataVersion;
        public WebHost? Get(long hostId) => inner.Get(hostId);
        public WebHost? FindByName(string hostName) => inner.FindByName(hostName);
        public WebHost Upsert(WebHost host) => inner.Upsert(host);
        public WebHost Touch(string hostName, DateTime reportedAt, string source = "local") => inner.Touch(hostName, reportedAt, source);
        public WebHost? TouchNetiq(long hostId, string? displayName, DateTime reportedAt) => inner.TouchNetiq(hostId, displayName, reportedAt);
        public void SetGroups(long hostId, IEnumerable<long> groupIds) => inner.SetGroups(hostId, groupIds);
        public void SetHighVolume(long hostId, bool isHighVolume) => inner.SetHighVolume(hostId, isHighVolume);
        public HostGroupsBatchResult SetGroupsBatch(IEnumerable<long> hostIds, IEnumerable<long> groupIds, bool replace) =>
            inner.SetGroupsBatch(hostIds, groupIds, replace);
        public void SetOwners(long hostId, IEnumerable<long> userIds) => inner.SetOwners(hostId, userIds);
        public void Merge(long sourceHostId, long targetHostId) => inner.Merge(sourceHostId, targetHostId);
        public void Unmerge(long hostId) => inner.Unmerge(hostId);
        public TResult MutateBatch<TResult>(Func<List<WebHost>, TResult> mutation) => inner.MutateBatch(mutation);
        public void MutateBatch(Action<List<WebHost>> mutation) => inner.MutateBatch(mutation);
    }

    private void EnableUnreachablePrtg() =>
        new SystemSettingsStore(_backend.Blob("system_settings")).Update(s =>
        {
            s.PrtgEnabled = true;
            s.PrtgUrl = "https://prtg.invalid.example";
            s.PrtgAuthMode = PrtgAuthModes.Token;
            s.PrtgApiTokenEnc = CryptoHelper.Encrypt("token");
            s.PrtgTimeoutSeconds = 5;
            s.PrtgFetchStrategy = PrtgFetchStrategy.Aggressive;
        });

    /// <summary>
    /// 回填進行中時 PRTG 日路徑先等它（docs/PRTG-SPEC.md §5a），回填結束後**不跳過**結構同步——
    /// 回填不更新結構鏡像，沿用的話這一晚的鏡像就是舊的。
    /// </summary>
    [Fact]
    public async Task 回填進行中先等待並說明_結束後照常自行同步結構()
    {
        EnableUnreachablePrtg();
        var (ctx, console, progress, _) = CreateContext();
        var gate = new FakeManualWorkGate(PrtgManualWork.Backfill, PrtgManualWaitOutcome.BackfillEnded);

        await PrtgDailyPipeline.RunAsync(
            ctx, _backend, new HostStore(_backend.Blob("hosts")),
            new[] { DateTime.Today.AddDays(-1) }, Task.CompletedTask, hostIds: null, guard: null, manualWorkGate: gate);

        Assert.Equal(1, gate.WaitCalls);
        Assert.Contains(RunPhases.PrtgWaitSync, progress.Phases);
        Assert.Contains(console.Lines, l => l.Contains("PRTG 歷史回填進行中") && l.Contains("最多等 30 分鐘"));
        Assert.Contains(console.Lines, l => l.Contains("歷史回填已結束"));
        Assert.Contains(console.Lines, l => l.Contains("開始同步 PRTG 裝置結構鏡像"));
    }

    /// <summary>回填等到上限仍在跑：本趟照常同步並明講會與回填同時查詢，不假裝等到了。</summary>
    [Fact]
    public async Task 回填等到上限仍在執行_本趟照常同步並警告()
    {
        EnableUnreachablePrtg();
        var (ctx, console, _, _) = CreateContext();
        var gate = new FakeManualWorkGate(PrtgManualWork.Backfill, PrtgManualWaitOutcome.BackfillStillRunning);

        await PrtgDailyPipeline.RunAsync(
            ctx, _backend, new HostStore(_backend.Blob("hosts")),
            new[] { DateTime.Today.AddDays(-1) }, Task.CompletedTask, hostIds: null, guard: null, manualWorkGate: gate);

        Assert.Contains(console.Lines, l => l.Contains("仍在執行，PRTG 查詢將與它同時進行"));
        Assert.DoesNotContain(console.Lines, l => l.Contains("沿用剛更新的鏡像結構"));
        Assert.Contains(console.Lines, l => l.Contains("開始同步 PRTG 裝置結構鏡像"));
    }

    /// <summary>
    /// 等到上限對方仍未結束時，本趟**不得**跳過結構同步——鏡像不是新的。
    /// 少了這條，PRTG 卡住的那一晚鏡像沒更新，畫面與執行紀錄卻都顯示正常。
    /// </summary>
    [Fact]
    public async Task 等待手動同步逾時則本趟自行同步結構()
    {
        new SystemSettingsStore(_backend.Blob("system_settings")).Update(s =>
        {
            s.PrtgEnabled = true;
            s.PrtgUrl = "https://prtg.invalid.example";
            s.PrtgAuthMode = PrtgAuthModes.Token;
            s.PrtgApiTokenEnc = CryptoHelper.Encrypt("token");
            s.PrtgTimeoutSeconds = 5;
            s.PrtgFetchStrategy = PrtgFetchStrategy.Aggressive;
        });

        var (ctx, console, _, _) = CreateContext();
        var gate = new FakeManualWorkGate(PrtgManualWork.StructureSync, PrtgManualWaitOutcome.SyncNotFresh);

        await PrtgDailyPipeline.RunAsync(
            ctx, _backend, new HostStore(_backend.Blob("hosts")),
            new[] { DateTime.Today.AddDays(-1) }, Task.CompletedTask, hostIds: null, guard: null, manualWorkGate: gate);

        Assert.Equal(1, gate.WaitCalls);
        Assert.Contains(console.Lines, l => l.Contains("手動同步未成功結束"));
        Assert.DoesNotContain(console.Lines, l => l.Contains("沿用剛更新的鏡像結構"));
        // 真的去爬結構了（第一階段的開場訊息在 HTTP 呼叫之前就印）
        Assert.Contains(console.Lines, l => l.Contains("開始同步 PRTG 裝置結構鏡像"));
    }

    /// <summary>
    /// 手動同步進行中時，PRTG 日路徑要先等它，並在執行輸出說明原因、送出等待 phase
    /// （docs/PRTG-SPEC.md §5a）。畫面上看不到原因的話，那條軌會像是卡死。
    /// </summary>
    [Fact]
    public async Task 手動同步進行中時先等待並送出等待訊號()
    {
        new SystemSettingsStore(_backend.Blob("system_settings")).Update(s =>
        {
            s.PrtgEnabled = true;
            s.PrtgUrl = "https://prtg.example";
            s.PrtgAuthMode = PrtgAuthModes.Token;
            s.PrtgApiTokenEnc = CryptoHelper.Encrypt("token");
            s.PrtgTimeoutSeconds = 5;
            s.PrtgFetchStrategy = PrtgFetchStrategy.Aggressive;
        });

        var (ctx, console, progress, _) = CreateContext();
        var gate = new FakeManualWorkGate(PrtgManualWork.StructureSync);

        await PrtgDailyPipeline.RunAsync(
            ctx, _backend, new HostStore(_backend.Blob("hosts")),
            new[] { DateTime.Today.AddDays(-1) }, Task.CompletedTask, hostIds: null, guard: null, manualWorkGate: gate);

        Assert.Equal(1, gate.WaitCalls);
        Assert.Contains(RunPhases.PrtgWaitSync, progress.Phases);
        Assert.Contains(console.Lines, l => l.Contains("等它完成後再繼續"));
        Assert.Contains(console.Lines, l => l.Contains("沿用剛更新的鏡像結構"));

        // 等完之後**真的沒有重新爬結構**：結構同步的第一階段會印「開始同步 PRTG 裝置結構鏡像」，
        // 跳過時走的是讀鏡像那條路，完全不進那三個階段。
        Assert.DoesNotContain(console.Lines, l => l.Contains("開始同步 PRTG 裝置結構鏡像"));
        // 鏡像剛由手動同步更新並做過對應：本趟沒有新的裝置結構，不另產生新的一份對應
        Assert.DoesNotContain(console.Lines, l => l.Contains("對應完成"));
        Assert.Empty(_backend.PrtgStore().GetHostMapForDate(DateTime.Today.AddDays(-1)));
    }

    /// <summary>閘門閒置（或根本沒接上）時行為與沒有這個機制時完全相同。</summary>
    [Fact]
    public async Task 手動同步未執行時不等待也不送等待訊號()
    {
        var (ctx, console, progress, _) = CreateContext();
        var gate = new FakeManualWorkGate(PrtgManualWork.None);

        await PrtgDailyPipeline.RunAsync(
            ctx, _backend, new HostStore(_backend.Blob("hosts")),
            new[] { DateTime.Today.AddDays(-1) }, Task.CompletedTask, hostIds: null, guard: null, manualWorkGate: gate);

        Assert.Equal(0, gate.WaitCalls);
        Assert.DoesNotContain(RunPhases.PrtgWaitSync, progress.Phases);
        Assert.DoesNotContain(console.Lines, l => l.Contains("等它完成後再繼續"));
    }

    /// <summary>
    /// 對照組：沒有手動同步時本趟照常爬結構，因此連不上的位址會印出擷取失敗。
    /// 少了這一條，上面那條的「沒有失敗訊息」可能只是因為整段根本沒跑到。
    /// </summary>
    [Fact]
    public async Task 沒有手動同步時仍會嘗試結構同步()
    {
        new SystemSettingsStore(_backend.Blob("system_settings")).Update(s =>
        {
            s.PrtgEnabled = true;
            s.PrtgUrl = "https://prtg.invalid.example";
            s.PrtgAuthMode = PrtgAuthModes.Token;
            s.PrtgApiTokenEnc = CryptoHelper.Encrypt("token");
            s.PrtgTimeoutSeconds = 5;
            s.PrtgFetchStrategy = PrtgFetchStrategy.Aggressive;
        });

        var (ctx, console, _, _) = CreateContext();

        await PrtgDailyPipeline.RunAsync(
            ctx, _backend, new HostStore(_backend.Blob("hosts")),
            new[] { DateTime.Today.AddDays(-1) }, Task.CompletedTask, hostIds: null, guard: null, manualWorkGate: null);

        Assert.Contains(console.Lines, l => l.Contains("開始同步 PRTG 裝置結構鏡像"));
    }

    /// <summary>裝置結構本趟沒有成功更新：不產生新的一份對應，之後仍採用最近一份有效對應（與手動同步同一判定）。</summary>
    [Fact]
    public async Task 裝置同步失敗時不產生新的對應_最近一份有效對應仍被採用()
    {
        new SystemSettingsStore(_backend.Blob("system_settings")).Update(s =>
        {
            s.PrtgEnabled = true;
            s.PrtgUrl = "https://prtg.invalid.example";
            s.PrtgAuthMode = PrtgAuthModes.Token;
            s.PrtgApiTokenEnc = CryptoHelper.Encrypt("token");
            s.PrtgTimeoutSeconds = 5;
            s.PrtgFetchStrategy = PrtgFetchStrategy.Aggressive;
        });

        var hostStore = new HostStore(_backend.Blob("hosts"));
        var host = hostStore.Upsert(new WebHost { Source = "netiq", HostName = "SRV-MIRROR", Active = true, IpAddress = "192.168.1.150" });
        _backend.PrtgStore().UpsertDevices(new[] { new PrtgDeviceRow { Objid = 77, Name = "SRV-MIRROR", Ip = "192.168.1.150" } }, DateTime.Now);

        var (ctx, console, _, _) = CreateContext();
        var newest = DateTime.Today.AddDays(-1);
        // 先前一次成功的對應（三天前）：本趟沒有新的一份，讀取時仍要採用它
        var older = newest.AddDays(-2);
        _backend.PrtgStore().ReplaceHostMapForDate(older, new[]
        {
            new PrtgHostMapRow { MapDate = older, DeviceObjid = 77, HostId = host.HostId, HostName = host.HostName, MapStatus = PrtgMapStatus.Ok, CreatedAt = DateTime.Now }
        });

        await PrtgDailyPipeline.RunAsync(
            ctx, _backend, hostStore,
            new[] { newest }, Task.CompletedTask, hostIds: null, guard: null, manualWorkGate: null);

        Assert.Contains(console.Lines, l => l.Contains(PrtgHostMapper.SkipRecomputeNotice));
        Assert.Empty(_backend.PrtgStore().GetHostMapForDate(newest));
        var (mapDate, rows) = _backend.PrtgStore().GetHostMapForDay(newest, PrtgHostMapLookup.LookbackDays);
        Assert.Equal(older, mapDate);
        Assert.Equal(host.HostId, Assert.Single(rows, r => r.DeviceObjid == 77).HostId);
    }

    /// <summary>對照組：裝置結構本趟成功更新時照常重算最新日對應（判定的另一側）。</summary>
    [Fact]
    public void 裝置結構成功更新時才重算對應_共用判定兩側()
    {
        Assert.True(PrtgHostMapper.ShouldRecompute(devicesRefreshed: true));
        Assert.False(PrtgHostMapper.ShouldRecompute(devicesRefreshed: false));
    }

    /// <summary>手動同步剛成功更新鏡像（本趟跳過結構同步）：對應已由那趟做過，本趟不另產生新的一份，也不印「未成功更新」。</summary>
    [Fact]
    public async Task 跳過結構同步時不另產生新的對應()
    {
        new SystemSettingsStore(_backend.Blob("system_settings")).Update(s =>
        {
            s.PrtgEnabled = true;
            s.PrtgUrl = "https://prtg.invalid.example";
            s.PrtgAuthMode = PrtgAuthModes.Token;
            s.PrtgApiTokenEnc = CryptoHelper.Encrypt("token");
            s.PrtgTimeoutSeconds = 5;
            s.PrtgFetchStrategy = PrtgFetchStrategy.Aggressive;
        });

        var (ctx, console, _, _) = CreateContext();
        var gate = new FakeManualWorkGate(PrtgManualWork.StructureSync);

        await PrtgDailyPipeline.RunAsync(
            ctx, _backend, new HostStore(_backend.Blob("hosts")),
            new[] { DateTime.Today.AddDays(-1) }, Task.CompletedTask, hostIds: null, guard: null, manualWorkGate: gate);

        Assert.DoesNotContain(console.Lines, l => l.Contains("對應完成"));
        Assert.DoesNotContain(console.Lines, l => l.Contains(PrtgHostMapper.SkipRecomputeNotice));
        Assert.Empty(_backend.PrtgStore().GetHostMapForDate(DateTime.Today.AddDays(-1)));
    }

    /// <summary>
    /// 保守策略下：不執行觸發式取數、印出保守說明與策略狀態，其餘階段（finding、done）照跑。
    /// </summary>
    [Fact]
    public async Task 保守策略_不執行觸發式取數_印出策略狀態與略過說明()
    {
        new SystemSettingsStore(_backend.Blob("system_settings")).Update(s =>
        {
            s.PrtgEnabled = true;
            s.PrtgUrl = "https://prtg.invalid.example";
            s.PrtgAuthMode = PrtgAuthModes.Token;
            s.PrtgApiTokenEnc = CryptoHelper.Encrypt("token");
            s.PrtgTimeoutSeconds = 5;
            s.PrtgFetchStrategy = PrtgFetchStrategy.Conservative;
        });

        var (ctx, console, progress, registry) = CreateContext();

        await PrtgDailyPipeline.RunAsync(
            ctx, _backend, new HostStore(_backend.Blob("hosts")),
            new[] { DateTime.Today.AddDays(-1) }, Task.CompletedTask, hostIds: null, guard: null);

        Assert.True(registry.IsReady);
        // 印出策略狀態行
        Assert.Contains(console.Lines, l => l.Contains("PRTG 取數策略：保守（快照間隔 15 分鐘）。"));
        // 印出保守策略略過說明
        Assert.Contains(console.Lines, l => l.Contains("取數策略為保守，夜間不逐顆查詢歷史值，數值由快照供應。"));
        // 不應包含觸發式取數階段
        Assert.DoesNotContain(RunPhases.PrtgTriggered, progress.Phases);
        // 其餘階段照常完成
        Assert.Contains(RunPhases.PrtgFindingsReady, progress.Phases);
        Assert.Contains(RunPhases.PrtgDone, progress.Phases);
    }

    /// <summary>快照因待寫檔停止時的閘門替身：沒有手動作業，只回報快照停止原因。</summary>
    private sealed class SnapshotStoppedGate(string? reason) : IPrtgManualWorkGate
    {
        public PrtgManualWork Running => PrtgManualWork.None;
        public string? SnapshotStoppedReason => reason;
        public Task<PrtgManualWaitOutcome> WaitUntilIdleAsync(PrtgManualWork observed, CancellationToken ct) =>
            Task.FromResult(PrtgManualWaitOutcome.BackfillEnded);
    }

    [Fact]
    public async Task 保守策略且快照已停止_夜間輸出改寫為沒有數值來源_不再說數值由快照供應()
    {
        new SystemSettingsStore(_backend.Blob("system_settings")).Update(s =>
        {
            s.PrtgEnabled = true;
            s.PrtgUrl = "https://prtg.invalid.example";
            s.PrtgAuthMode = PrtgAuthModes.Token;
            s.PrtgApiTokenEnc = CryptoHelper.Encrypt("token");
            s.PrtgTimeoutSeconds = 5;
            s.PrtgFetchStrategy = PrtgFetchStrategy.Conservative;
        });
        var (ctx, console, _, _) = CreateContext();

        await PrtgDailyPipeline.RunAsync(
            ctx, _backend, new HostStore(_backend.Blob("hosts")),
            new[] { DateTime.Today.AddDays(-1) }, Task.CompletedTask, hostIds: null, guard: null,
            manualWorkGate: new SnapshotStoppedGate("資料庫識別不符"));

        Assert.Contains(console.Lines, l => l.Contains("取數策略為保守，但數值快照已停止（原因：資料庫識別不符），今晚沒有數值來源"));
        Assert.DoesNotContain(console.Lines, l => l.Contains("數值由快照供應"));
    }

    [Fact]
    public async Task 保守策略且快照正常_閘門有接上也維持原說明()
    {
        new SystemSettingsStore(_backend.Blob("system_settings")).Update(s =>
        {
            s.PrtgEnabled = true;
            s.PrtgUrl = "https://prtg.invalid.example";
            s.PrtgAuthMode = PrtgAuthModes.Token;
            s.PrtgApiTokenEnc = CryptoHelper.Encrypt("token");
            s.PrtgTimeoutSeconds = 5;
            s.PrtgFetchStrategy = PrtgFetchStrategy.Conservative;
        });
        var (ctx, console, _, _) = CreateContext();

        await PrtgDailyPipeline.RunAsync(
            ctx, _backend, new HostStore(_backend.Blob("hosts")),
            new[] { DateTime.Today.AddDays(-1) }, Task.CompletedTask, hostIds: null, guard: null,
            manualWorkGate: new SnapshotStoppedGate(null));

        Assert.Contains(console.Lines, l => l.Contains("取數策略為保守，夜間不逐顆查詢歷史值，數值由快照供應。"));
        Assert.DoesNotContain(console.Lines, l => l.Contains("今晚沒有數值來源"));
    }

    /// <summary>
    /// 激進策略下：進入觸發式取數階段、印出激進策略狀態。
    /// </summary>
    [Fact]
    public async Task 激進策略_進入觸發式取數_印出激進策略狀態()
    {
        new SystemSettingsStore(_backend.Blob("system_settings")).Update(s =>
        {
            s.PrtgEnabled = true;
            s.PrtgUrl = "https://prtg.invalid.example";
            s.PrtgAuthMode = PrtgAuthModes.Token;
            s.PrtgApiTokenEnc = CryptoHelper.Encrypt("token");
            s.PrtgTimeoutSeconds = 5;
            s.PrtgFetchStrategy = PrtgFetchStrategy.Aggressive;
        });

        var (ctx, console, progress, _) = CreateContext();

        await PrtgDailyPipeline.RunAsync(
            ctx, _backend, new HostStore(_backend.Blob("hosts")),
            new[] { DateTime.Today.AddDays(-1) }, Task.CompletedTask, hostIds: null, guard: null);

        // 印出激進策略狀態行
        Assert.Contains(console.Lines, l => l.Contains("PRTG 取數策略：激進（快照間隔 5 分鐘）。"));
        // 激進策略會進入觸發式取數階段
        Assert.Contains(RunPhases.PrtgTriggered, progress.Phases);
        // 不含保守策略跳過訊息
        Assert.DoesNotContain(console.Lines, l => l.Contains("取數策略為保守"));
    }

    [Fact]
    public void 夜間同步狀態_全部成功_回傳夜間來源的完整狀態()
    {
        var fetchResult = new PrtgFetchResult(12, 34, 0, 0, 0);
        var mapResult = new PrtgHostMapResult(
            Ok: 5,
            Conflict: 1,
            Unmatched: 2,
            SkippedNoIp: 3,
            Manual: 4,
            SkippedExcluded: 6,
            SkippedManualSibling: 7);
        var day = new DateTime(2026, 9, 15);
        var elapsed = TimeSpan.FromSeconds(42.5);
        var now = new DateTime(2026, 9, 15, 3, 30, 0);

        var status = PrtgDailyPipeline.BuildNightlySyncStatus(
            structureSyncSkipped: false,
            fetchResult: fetchResult,
            fetchThrew: false,
            mapResult: mapResult,
            day: day,
            elapsed: elapsed,
            now: now);

        Assert.NotNull(status);
        Assert.Equal("nightly", status.Source);
        Assert.True(status.Success);
        Assert.Null(status.ErrorMessage);
        Assert.Equal(day, status.MapDate);
        Assert.Equal(now, status.CompletedAt);
        Assert.Equal(42.5, status.ElapsedSeconds);
        Assert.Equal(12, status.Devices);
        Assert.Equal(34, status.Sensors);
        Assert.Equal(5, status.MapOk);
        Assert.Equal(4, status.MapManual);
        Assert.Equal(1, status.MapConflict);
        Assert.Equal(2, status.MapUnmatched);
        Assert.Equal(3, status.MapSkippedNoIp);
        Assert.Equal(6, status.MapSkippedExcluded);
        Assert.Equal(7, status.MapSkippedManualSibling);
    }

    [Fact]
    public void 夜間同步狀態_有失敗階段_回傳null()
    {
        var fetchResult = new PrtgFetchResult(12, 34, 0, 0, 1);
        var mapResult = new PrtgHostMapResult(5, 1, 2, 3, 4, 6, 7);
        var day = new DateTime(2026, 9, 15);
        var elapsed = TimeSpan.FromSeconds(42.5);
        var now = new DateTime(2026, 9, 15, 3, 30, 0);

        var status = PrtgDailyPipeline.BuildNightlySyncStatus(
            structureSyncSkipped: false,
            fetchResult: fetchResult,
            fetchThrew: false,
            mapResult: mapResult,
            day: day,
            elapsed: elapsed,
            now: now);

        Assert.Null(status);
    }

    [Fact]
    public void 夜間同步狀態_擷取擲例外_回傳null()
    {
        var fetchResult = new PrtgFetchResult(12, 34, 0, 0, 0);
        var mapResult = new PrtgHostMapResult(5, 1, 2, 3, 4, 6, 7);
        var day = new DateTime(2026, 9, 15);
        var elapsed = TimeSpan.FromSeconds(42.5);
        var now = new DateTime(2026, 9, 15, 3, 30, 0);

        var status = PrtgDailyPipeline.BuildNightlySyncStatus(
            structureSyncSkipped: false,
            fetchResult: fetchResult,
            fetchThrew: true,
            mapResult: mapResult,
            day: day,
            elapsed: elapsed,
            now: now);

        Assert.Null(status);
    }

    [Fact]
    public void 夜間同步狀態_跳過結構同步_回傳null()
    {
        var fetchResult = new PrtgFetchResult(12, 34, 0, 0, 0);
        var mapResult = new PrtgHostMapResult(5, 1, 2, 3, 4, 6, 7);
        var day = new DateTime(2026, 9, 15);
        var elapsed = TimeSpan.FromSeconds(42.5);
        var now = new DateTime(2026, 9, 15, 3, 30, 0);

        var status = PrtgDailyPipeline.BuildNightlySyncStatus(
            structureSyncSkipped: true,
            fetchResult: fetchResult,
            fetchThrew: false,
            mapResult: mapResult,
            day: day,
            elapsed: elapsed,
            now: now);

        Assert.Null(status);
    }

    [Fact]
    public void 夜間同步狀態_對應失敗_回傳null()
    {
        var fetchResult = new PrtgFetchResult(12, 34, 0, 0, 0);
        var day = new DateTime(2026, 9, 15);
        var elapsed = TimeSpan.FromSeconds(42.5);
        var now = new DateTime(2026, 9, 15, 3, 30, 0);

        var status = PrtgDailyPipeline.BuildNightlySyncStatus(
            structureSyncSkipped: false,
            fetchResult: fetchResult,
            fetchThrew: false,
            mapResult: null,
            day: day,
            elapsed: elapsed,
            now: now);

        Assert.Null(status);
    }

    [Fact]
    public async Task 夜間取數連不上PRTG_不覆寫既有同步狀態()
    {
        var store = new PrtgStructureSyncStatusStore(_backend.Blob(PrtgStructureSyncStatusStore.BlobKey));
        var fixedTime = new DateTime(2026, 3, 31, 12, 0, 0);
        store.Update(s =>
        {
            s.CompletedAt = fixedTime;
            s.Success = true;
            s.Source = PrtgStructureSyncStatus.SourceManual;
            s.Devices = 10;
            s.Sensors = 50;
            s.MapOk = 8;
        });

        new SystemSettingsStore(_backend.Blob("system_settings")).Update(s =>
        {
            s.PrtgEnabled = true;
            s.PrtgUrl = "https://prtg.invalid.example";
            s.PrtgAuthMode = PrtgAuthModes.Token;
            s.PrtgApiTokenEnc = CryptoHelper.Encrypt("token");
            s.PrtgTimeoutSeconds = 5;
            s.PrtgFetchStrategy = PrtgFetchStrategy.Conservative;
        });

        var (ctx, _, _, _) = CreateContext();

        await PrtgDailyPipeline.RunAsync(
            ctx, _backend, new HostStore(_backend.Blob("hosts")),
            new[] { DateTime.Today.AddDays(-1) }, Task.CompletedTask, hostIds: null, guard: null, manualWorkGate: null);

        var after = store.GetOrNull();
        Assert.NotNull(after);
        Assert.Equal(fixedTime, after.CompletedAt);
        Assert.True(after.Success);
        Assert.Equal("manual", after.Source);
        Assert.Equal(10, after.Devices);
        Assert.Equal(50, after.Sensors);
        Assert.Equal(8, after.MapOk);
    }

    [Fact]
    public void BuildPrtgDays_回望天數與範圍決定PRTG處理哪些天()
    {
        var today = new DateTime(2026, 9, 15);
        var retention = new RetentionOptions { RetentionDays = 30 };

        // request.BackfillOverride = null 時回傳 [today.AddDays(-1)]
        var daysNull = AnalysisOrchestrator.BuildPrtgDays(new RunRequest { BackfillOverride = null }, retention, today);
        Assert.Equal(new[] { today.AddDays(-1) }, daysNull);

        // request.BackfillOverride = 1 時回傳 [today.AddDays(-1)]
        var days1 = AnalysisOrchestrator.BuildPrtgDays(new RunRequest { BackfillOverride = 1 }, retention, today);
        Assert.Equal(new[] { today.AddDays(-1) }, days1);

        // request.BackfillOverride = 5 時回傳由近到遠 5 天
        var days5 = AnalysisOrchestrator.BuildPrtgDays(new RunRequest { BackfillOverride = 5 }, retention, today);
        Assert.Equal(5, days5.Count);
        Assert.Equal(today.AddDays(-1), days5[0]);
        Assert.Equal(today.AddDays(-2), days5[1]);
        Assert.Equal(today.AddDays(-3), days5[2]);
        Assert.Equal(today.AddDays(-4), days5[3]);
        Assert.Equal(today.AddDays(-5), days5[4]);

        // request.BackfillOverride 超過保留期上限時截斷至保留天數上限
        var expectedMax = LogForesight.Core.Models.NetiqOptions.GetEffectiveBackfillDaysLimit(retention.RetentionDays);
        var daysExceed = AnalysisOrchestrator.BuildPrtgDays(new RunRequest { BackfillOverride = 50 }, retention, today);
        Assert.Equal(expectedMax, daysExceed.Count);
        Assert.Equal(today.AddDays(-1), daysExceed[0]);
        Assert.Equal(today.AddDays(-expectedMax), daysExceed[^1]);

        // request.Scope = NetiqHosts 時回傳 [today-1]（指定主機更新只查昨天）
        var daysNetiq = AnalysisOrchestrator.BuildPrtgDays(
            new RunRequest { Scope = RunScope.NetiqHosts, BackfillOverride = 5 }, retention, today);
        Assert.Equal(new[] { today.AddDays(-1) }, daysNetiq);

        // 只跑本機（LocalOnly）與指定主機更新一樣只處理昨天：對一台主機的更新不該觸發全機房 N 天的 PRTG 查詢
        var localOnly = AnalysisOrchestrator.BuildPrtgDays(
            new RunRequest { Scope = RunScope.LocalOnly, BackfillOverride = 30 }, new RetentionOptions(), today);
        Assert.Single(localOnly);
        Assert.Equal(today.AddDays(-1), localOnly[0]);
    }

    [Fact]
    public async Task 多日執行逐日發佈與單一FindingsReady()
    {
        new SystemSettingsStore(_backend.Blob("system_settings")).Update(s =>
        {
            s.PrtgEnabled = true;
            s.PrtgUrl = "https://prtg.invalid.example";
            s.PrtgAuthMode = PrtgAuthModes.Token;
            s.PrtgApiTokenEnc = CryptoHelper.Encrypt("token");
            s.PrtgTimeoutSeconds = 5;
            s.PrtgFetchStrategy = PrtgFetchStrategy.Conservative;
        });

        var (ctx, _, progress, registry) = CreateContext();
        var day3 = DateTime.Today.AddDays(-3);
        var day2 = DateTime.Today.AddDays(-2);
        var day1 = DateTime.Today.AddDays(-1);

        await PrtgDailyPipeline.RunAsync(
            ctx, _backend, new HostStore(_backend.Blob("hosts")),
            new[] { day1, day2, day3 }, Task.CompletedTask, hostIds: null, guard: null);

        // progress 收到 RunPhases.PrtgDateRange
        Assert.Contains(progress.Reports, r => r.Phase == RunPhases.PrtgDateRange && r.Done == 3 && r.Total == 0);

        // 登錄簿逐日已發佈
        Assert.True(registry.IsPublished(day1));
        Assert.True(registry.IsPublished(day2));
        Assert.True(registry.IsPublished(day3));

        // RunPhases.PrtgFindingsReady 只出現一次
        Assert.Equal(1, progress.Phases.Count(p => p == RunPhases.PrtgFindingsReady));

        // 且在 DateRange 之後
        var rangeIndex = progress.Phases.IndexOf(RunPhases.PrtgDateRange);
        var readyIndex = progress.Phases.IndexOf(RunPhases.PrtgFindingsReady);
        Assert.True(readyIndex > rangeIndex);
    }

    [Fact]
    public async Task 過去日之前沒有對應時沿用之後的對應並註明()
    {
        new SystemSettingsStore(_backend.Blob("system_settings")).Update(s =>
        {
            s.PrtgEnabled = true;
            s.PrtgUrl = "https://prtg.invalid.example";
            s.PrtgAuthMode = PrtgAuthModes.Token;
            s.PrtgApiTokenEnc = CryptoHelper.Encrypt("token");
            s.PrtgTimeoutSeconds = 5;
            s.PrtgFetchStrategy = PrtgFetchStrategy.Conservative;
            s.PrtgSensorTypeWhitelist = new List<string>();
        });

        var day1 = DateTime.Today.AddDays(-2);
        var day2 = DateTime.Today.AddDays(-1);

        var hostStore = new HostStore(_backend.Blob("hosts"));
        var host = hostStore.Upsert(new WebHost { Source = "netiq", HostName = "SRV-TEST", Active = true, IpAddress = "192.168.1.101" });

        var prtgStore = _backend.PrtgStore();
        var now = DateTime.Now;
        prtgStore.UpsertDevices(new[] { new PrtgDeviceRow { Objid = 1, Name = "SRV-TEST", Ip = "192.168.1.101" } }, now);
        prtgStore.UpsertSensors(new[] { new PrtgSensorRow { Objid = 2001, DeviceObjid = 1, Name = "Disk", SensorType = "SNMP Disk Free", Status = "Down" } }, now);

        // 兩天都有 state change
        prtgStore.AppendStateChanges(new[]
        {
            new PrtgStateChangeRow { SensorObjid = 2001, ChangedAt = day1.Date.AddHours(2), Status = "Down" },
            new PrtgStateChangeRow { SensorObjid = 2001, ChangedAt = day2.Date.AddHours(2), Status = "Down" }
        });
        // day2 有當日鏡像對應，day1 刻意沒有；讓正例的可信來源與「較早日期無對應」分開。
        MapDeviceToHost(day2, 1, host);
        SeedNetiqParent(host, day2);

        var (ctx, console, _, registry) = CreateContext();

        await PrtgDailyPipeline.RunAsync(
            ctx, _backend, hostStore,
            new[] { day2, day1 }, Task.CompletedTask, hostIds: null, guard: null);

        // day1 之前沒有對應 → 沿用 day2 的對應（docs/PRTG-SPEC.md §4），輸出與逐日說明都註明
        Assert.Contains(console.Lines, l => l.Contains($"沿用 {day2:yyyy-MM-dd} 的對應"));
        Assert.NotEmpty(registry.For(host.HostId, day1));
        Assert.NotEmpty(registry.For(host.HostId, day2));

        ctx.RunRecorder.Finish(1);
        var run = new BatchRunStore(_backend.LogStore("batch_runs"), _backend.LogStore("batch_run_logs"))
            .GetRun(ctx.RunRecorder.RunId)!;
        var day1Stat = run.PrtgDays!.Single(s => s.Date.Date == day1.Date);
        Assert.True(day1Stat.MapAvailable);
        Assert.Contains($"沿用 {day2:yyyy-MM-dd} 的主機對應", day1Stat.Note);
        Assert.DoesNotContain("沿用", run.PrtgDays!.Single(s => s.Date.Date == day2.Date).Note ?? "");
    }

    [Fact]
    public void 過去日當天只有unmatched且隔天有ok_ResolveHostMapRows回隔天的列()
    {
        var day = DateTime.Today.AddDays(-3);
        var next = day.AddDays(1);
        var store = _backend.PrtgStore();
        store.ReplaceHostMapForDate(day, new[]
        {
            new PrtgHostMapRow { MapDate = day, DeviceObjid = 5, MapStatus = PrtgMapStatus.Unmatched, CreatedAt = DateTime.Now }
        });
        store.ReplaceHostMapForDate(next, new[]
        {
            new PrtgHostMapRow { MapDate = next, DeviceObjid = 5, HostId = 9, HostName = "SRV-X", MapStatus = PrtgMapStatus.Ok, CreatedAt = DateTime.Now }
        });

        var (mapDate, rows) = PrtgValueAssessment.ResolveHostMapRows(store, day, DateTime.Today.AddDays(-1));

        Assert.Equal(next, mapDate);
        Assert.Contains(rows, r => r.MapStatus == PrtgMapStatus.Ok && r.HostId == 9);
    }

    [Fact]
    public async Task 同主機兩台裝置各一顆sensor同時Down_同主機日兩筆finding不合併()
    {
        EnableConservativePrtgWithDefaultWhitelist();
        var day = DateTime.Today.AddDays(-1);
        var hostStore = new HostStore(_backend.Blob("hosts"));
        var host = hostStore.Upsert(new WebHost { Source = "netiq", HostName = "SRV-TWO", Active = true, IpAddress = "192.168.7.7" });
        var prtgStore = _backend.PrtgStore();
        var now = DateTime.Now;
        prtgStore.UpsertDevices(new[]
        {
            new PrtgDeviceRow { Objid = 71, Name = "SRV-TWO ping", Ip = "192.168.7.7" },
            new PrtgDeviceRow { Objid = 72, Name = "SRV-TWO wmi", Ip = "192.168.7.7" }
        }, now);
        prtgStore.UpsertSensors(new[]
        {
            new PrtgSensorRow { Objid = 7101, DeviceObjid = 71, Name = "Ping", SensorType = "Ping", Status = "Down" },
            new PrtgSensorRow { Objid = 7201, DeviceObjid = 72, Name = "Disk", SensorType = "SNMP Disk Free", Status = "Down" }
        }, now);
        prtgStore.AppendStateChanges(new[]
        {
            new PrtgStateChangeRow { SensorObjid = 7101, ChangedAt = day.Date.AddHours(2), Status = "Down" },
            new PrtgStateChangeRow { SensorObjid = 7201, ChangedAt = day.Date.AddHours(3), Status = "Down" }
        });
        // 同一天的對應整份替換：兩台裝置要在同一次寫入
        prtgStore.ReplaceHostMapForDate(day, new[]
        {
            new PrtgHostMapRow { MapDate = day, DeviceObjid = 71, HostId = host.HostId, HostName = host.HostName, MapStatus = PrtgMapStatus.Ok, CreatedAt = DateTime.Now },
            new PrtgHostMapRow { MapDate = day, DeviceObjid = 72, HostId = host.HostId, HostName = host.HostName, MapStatus = PrtgMapStatus.Ok, CreatedAt = DateTime.Now }
        });
        SeedNetiqParent(host, day);
        var (ctx, _, _, registry) = CreateContext();

        await PrtgDailyPipeline.RunAsync(ctx, _backend, hostStore, new[] { day }, Task.CompletedTask, hostIds: null, guard: null);

        // 簽章帶 sensor objid：兩顆 sensor 各自一筆，不會互相覆蓋或合併
        var findings = registry.For(host.HostId, day);
        Assert.Contains(findings, f => f.EventKey.EndsWith(":7101", StringComparison.Ordinal));
        Assert.Contains(findings, f => f.EventKey.EndsWith(":7201", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 最新一天這趟沒算出對應時退回前一份_不當成沒有對應()
    {
        EnableConservativePrtgWithDefaultWhitelist();
        var newest = DateTime.Today.AddDays(-1);
        var hostStore = new HostStore(_backend.Blob("hosts"));
        var host = hostStore.Upsert(new WebHost { Source = "netiq", HostName = "SRV-FALLBACK", Active = true, IpAddress = "192.168.8.8" });
        var prtgStore = _backend.PrtgStore();
        // 裝置鏡像是空的：這趟對應寫出空的一天；感測器與前天的對應還在
        prtgStore.UpsertSensors(new[] { new PrtgSensorRow { Objid = 8101, DeviceObjid = 81, Name = "Ping", SensorType = "Ping", Status = "Down" } }, DateTime.Now);
        prtgStore.AppendStateChanges(new[] { new PrtgStateChangeRow { SensorObjid = 8101, ChangedAt = newest.Date.AddHours(2), Status = "Down" } });
        MapDeviceToHost(newest.AddDays(-1), 81, host);
        SeedNetiqParent(host, newest);
        var (ctx, _, _, registry) = CreateContext();

        await PrtgDailyPipeline.RunAsync(ctx, _backend, hostStore, new[] { newest }, Task.CompletedTask, hostIds: null, guard: null);

        Assert.NotEmpty(registry.For(host.HostId, newest));
    }

    [Fact]
    public async Task 最新一天的對應全是unmatched時退回前一份有ok的對應()
    {
        EnableConservativePrtgWithDefaultWhitelist();
        var newest = DateTime.Today.AddDays(-1);
        var hostStore = new HostStore(_backend.Blob("hosts"));
        // 主機主檔暫時沒有 IP：管線以鏡像重算最新日的對應會寫出一整天 unmatched，不能把它當成「有對應」
        var host = hostStore.Upsert(new WebHost { Source = "netiq", HostName = "SRV-UNMATCHED-TODAY", Active = true, IpAddress = null });
        var prtgStore = _backend.PrtgStore();
        prtgStore.UpsertDevices(new[] { new PrtgDeviceRow { Objid = 91, Name = "dev-91", Ip = "192.168.9.9" } }, DateTime.Now);
        prtgStore.UpsertSensors(new[] { new PrtgSensorRow { Objid = 9101, DeviceObjid = 91, Name = "Ping", SensorType = "Ping", Status = "Down" } }, DateTime.Now);
        prtgStore.AppendStateChanges(new[] { new PrtgStateChangeRow { SensorObjid = 9101, ChangedAt = newest.Date.AddHours(2), Status = "Down" } });
        MapDeviceToHost(newest.AddDays(-1), 91, host);
        SeedNetiqParent(host, newest);
        var (ctx, _, _, registry) = CreateContext();

        await PrtgDailyPipeline.RunAsync(ctx, _backend, hostStore, new[] { newest }, Task.CompletedTask, hostIds: null, guard: null);

        Assert.NotEmpty(registry.For(host.HostId, newest));
    }

    [Fact]
    public async Task 完全沒有主機對應的日子算評估完成_不再每晚重評()
    {
        EnableConservativePrtgWithDefaultWhitelist();
        var days = new[] { DateTime.Today.AddDays(-1), DateTime.Today.AddDays(-2) };
        var (ctx, _, _, registry) = CreateContext();

        await PrtgDailyPipeline.RunAsync(ctx, _backend, new HostStore(_backend.Blob("hosts")), days, Task.CompletedTask, hostIds: null);

        ctx.RunRecorder.Finish(1);
        var run = new BatchRunStore(_backend.LogStore("batch_runs"), _backend.LogStore("batch_run_logs"))
            .GetRun(ctx.RunRecorder.RunId)!;
        Assert.All(days, d => Assert.True(registry.IsEvaluated(d)));
        // 執行紀錄記下這趟的策略，畫面據此不顯示保守策略恆為 0 的 sensor 數
        Assert.Equal(PrtgFetchStrategy.Conservative, run.PrtgStrategy);
        // 假位址讓擷取失敗或部分失敗，這些日子照規則隔晚重評；「沒有對應」本身只會落成無產出，不再造成重評
        Assert.All(run.PrtgDays!, stat => Assert.Equal(
            stat.Outcome is BatchRun.PrtgOutcomeFailed or BatchRun.PrtgOutcomePartial, stat.NeedsReevaluation));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 過去日沿用最新歷史對應表(bool hostActive)
    {
        new SystemSettingsStore(_backend.Blob("system_settings")).Update(s =>
        {
            s.PrtgEnabled = true;
            s.PrtgUrl = "https://prtg.invalid.example";
            s.PrtgAuthMode = PrtgAuthModes.Token;
            s.PrtgApiTokenEnc = CryptoHelper.Encrypt("token");
            s.PrtgTimeoutSeconds = 5;
            s.PrtgFetchStrategy = PrtgFetchStrategy.Conservative;
            s.PrtgSensorTypeWhitelist = new List<string>();
        });

        var day3 = DateTime.Today.AddDays(-3);
        var day1 = DateTime.Today.AddDays(-2);
        var day = DateTime.Today.AddDays(-1);
        var hostStore = new HostStore(_backend.Blob("hosts"));
        var host = hostStore.Upsert(new WebHost { Source = "netiq", HostName = "SRV-TEST", Active = hostActive, IpAddress = "192.168.1.101" });

        var prtgStore = _backend.PrtgStore();
        var now = DateTime.Now;
        prtgStore.UpsertDevices(new[] { new PrtgDeviceRow { Objid = 1, Name = "SRV-TEST", Ip = "192.168.1.101" } }, now);
        prtgStore.UpsertSensors(new[] { new PrtgSensorRow { Objid = 2001, DeviceObjid = 1, Name = "Disk", SensorType = "SNMP Disk Free", Status = "Down" } }, now);

        // 準備 day-3 的 HostMap，但無 day-1 的 HostMap
        prtgStore.ReplaceHostMapForDate(day3, new[]
        {
            new PrtgHostMapRow
            {
                MapDate = day3,
                DeviceObjid = 1,
                HostId = host.HostId,
                HostName = "SRV-TEST",
                MapStatus = PrtgMapStatus.Ok,
                CreatedAt = DateTime.Now
            }
        });

        // day-1 發生持續 Down
        prtgStore.AppendStateChanges(new[]
        {
            new PrtgStateChangeRow
            {
                SensorObjid = 2001,
                ChangedAt = day1.Date.AddHours(2),
                Status = "Down"
            }
        });
        SeedNetiqParent(host, day1);

        var (ctx, _, _, registry) = CreateContext();

        await PrtgDailyPipeline.RunAsync(
            ctx, _backend, hostStore,
            new[] { day, day1 }, Task.CompletedTask, hostIds: null, guard: null);

        // day-1 評估時成功取用 day-3 的對應表，找到主機並完成 finding 歸屬
        var findings = registry.For(host.HostId, day1);
        if (!hostActive)
        {
            Assert.Empty(findings);
            return;
        }
        Assert.Single(findings);
        Assert.Equal(PrtgEventKey("down", 2001), findings[0].EventKey);
    }

    [Fact]
    public async Task 鏡像Unknown不能冒稱可信沉默故障()
    {
        new SystemSettingsStore(_backend.Blob("system_settings")).Update(s =>
        {
            s.PrtgEnabled = true;
            s.PrtgUrl = "https://prtg.invalid.example";
            s.PrtgAuthMode = PrtgAuthModes.Token;
            s.PrtgApiTokenEnc = CryptoHelper.Encrypt("token");
            s.PrtgTimeoutSeconds = 5;
            s.PrtgFetchStrategy = PrtgFetchStrategy.Conservative;
            s.PrtgSensorTypeWhitelist = new List<string>();
        });

        var day1 = DateTime.Today.AddDays(-1);
        var day2 = DateTime.Today;

        var hostStore = new HostStore(_backend.Blob("hosts"));
        var host = hostStore.Upsert(new WebHost { Source = "netiq", HostName = "SRV-UNKNOWN", Active = true, IpAddress = "192.168.1.102" });

        var prtgStore = _backend.PrtgStore();
        var now = DateTime.Now;
        // 準備未暫停且全 Unknown 的 device 2
        prtgStore.UpsertDevices(new[] { new PrtgDeviceRow { Objid = 2, Name = "SRV-UNKNOWN", Ip = "192.168.1.102" } }, now);
        prtgStore.UpsertSensors(new[]
        {
            new PrtgSensorRow { Objid = 3001, DeviceObjid = 2, Name = "Disk", SensorType = "SNMP Disk Free", Status = "Unknown" }
        }, now);

        // 過去日 day1 的 HostMap
        prtgStore.ReplaceHostMapForDate(day1, new[]
        {
            new PrtgHostMapRow
            {
                MapDate = day1,
                DeviceObjid = 2,
                HostId = host.HostId,
                HostName = "SRV-UNKNOWN",
                MapStatus = PrtgMapStatus.Ok,
                CreatedAt = DateTime.Now
            }
        });

        var (ctx, _, _, registry) = CreateContext();

        await PrtgDailyPipeline.RunAsync(
            ctx, _backend, hostStore,
            new[] { day2, day1 }, Task.CompletedTask, hostIds: null, guard: null);

        // day1 不產生 silent finding
        Assert.DoesNotContain(registry.For(host.HostId, day1), f => f.EventKey.StartsWith("prtg:silent"));

        // 鏡像 Unknown 只表示資料品質，不能據此發布故障。
        Assert.Empty(registry.For(host.HostId, day2));
    }

    [Fact]
    public async Task Daily正式靜默finding只附掛一次並持久化一筆TopIssue()
    {
        EnableConservativePrtgWithDefaultWhitelist();
        var day = DateTime.Today.AddDays(-1);
        var hostStore = new HostStore(_backend.Blob("hosts"));
        var host = hostStore.Upsert(new WebHost { Source = "netiq", HostName = "SRV-SILENT-ONCE", Active = true, IpAddress = "192.168.1.151" });
        const long deviceId = 151;
        const long availabilitySensorId = 5151;
        const long unknownSensorId = 5152;
        var prtgStore = _backend.PrtgStore();
        var now = DateTime.Now;
        prtgStore.UpsertDevices([new PrtgDeviceRow { Objid = deviceId, Name = host.HostName, Ip = host.IpAddress }], now);
        prtgStore.UpsertSensors([
            new PrtgSensorRow
            {
                Objid = availabilitySensorId, DeviceObjid = deviceId, Name = "Ping", SensorType = "Ping",
                Status = "Up", Category = PrtgSensorCategories.Availability
            },
            new PrtgSensorRow
            {
                Objid = unknownSensorId, DeviceObjid = deviceId, Name = "Custom", SensorType = "Custom Sensor",
                Status = "Unknown", Category = PrtgSensorCategories.Hardware
            }
        ], now);
        prtgStore.AppendStateChanges([
            new PrtgStateChangeRow { SensorObjid = availabilitySensorId, ChangedAt = day.Date.AddDays(-5), Status = "Up" },
            new PrtgStateChangeRow { SensorObjid = unknownSensorId, ChangedAt = day.Date.AddHours(1), Status = "Unknown" }
        ]);
        MapDeviceToHost(day, deviceId, host);
        SeedNetiqParent(host, day);

        var (ctx, _, _, registry) = CreateContext();
        await PrtgDailyPipeline.RunAsync(ctx, _backend, hostStore, [day], Task.CompletedTask, hostIds: null, guard: null);

        var silentFindings = registry.For(host.HostId, day)
            .Where(finding => finding.EventKey == $"prtg:{PrtgRuleEvaluator.RuleSilent}:{deviceId}")
            .ToArray();
        var finding = Assert.Single(silentFindings);
        var persisted = Assert.Single(_backend.RecordStore(new HostKey { HostId = host.HostId, HostName = host.HostName })
            .ReadRecent(day, 1));
        var persistedSilent = Assert.Single(persisted.TopIssues, issue =>
            issue.EventKey == $"prtg:{PrtgRuleEvaluator.RuleSilent}:{deviceId}");
        Assert.Equal(finding.EventKey, persistedSilent.EventKey);
        Assert.Equal(1, persistedSilent.Count);
    }

    [Fact]
    public async Task 保守策略多日提示回填()
    {
        new SystemSettingsStore(_backend.Blob("system_settings")).Update(s =>
        {
            s.PrtgEnabled = true;
            s.PrtgUrl = "https://prtg.invalid.example";
            s.PrtgAuthMode = PrtgAuthModes.Token;
            s.PrtgApiTokenEnc = CryptoHelper.Encrypt("token");
            s.PrtgTimeoutSeconds = 5;
            s.PrtgFetchStrategy = PrtgFetchStrategy.Conservative;
        });

        var (ctx, console, _, _) = CreateContext();
        var days = new[]
        {
            DateTime.Today.AddDays(-1),
            DateTime.Today.AddDays(-2),
            DateTime.Today.AddDays(-3)
        };

        await PrtgDailyPipeline.RunAsync(
            ctx, _backend, new HostStore(_backend.Blob("hosts")),
            days, Task.CompletedTask, hostIds: null, guard: null);

        Assert.Contains(console.Lines, l => l.Contains("其餘 2 天的 PRTG 數值不在立即執行內取，請用排程作業頁的「開始回填」。"));
    }

    [Fact]
    public async Task 多日執行逐日回報PRTG日期範圍與當前天次()
    {
        new SystemSettingsStore(_backend.Blob("system_settings")).Update(s =>
        {
            s.PrtgEnabled = true;
            s.PrtgUrl = "https://prtg.invalid.example";
            s.PrtgAuthMode = PrtgAuthModes.Token;
            s.PrtgApiTokenEnc = CryptoHelper.Encrypt("token");
            s.PrtgTimeoutSeconds = 5;
            s.PrtgFetchStrategy = PrtgFetchStrategy.Conservative;
        });

        var (ctx, _, progress, _) = CreateContext();
        var days = new[]
        {
            DateTime.Today.AddDays(-1),
            DateTime.Today.AddDays(-2),
            DateTime.Today.AddDays(-3)
        };

        await PrtgDailyPipeline.RunAsync(
            ctx, _backend, new HostStore(_backend.Blob("hosts")),
            days, Task.CompletedTask, hostIds: null, guard: null);

        var dateRangeReports = progress.Reports.Where(r => r.Phase == RunPhases.PrtgDateRange).ToList();
        Assert.Equal(4, dateRangeReports.Count);
        // 第一次為迴圈前：(3, 0)
        Assert.Equal(3, dateRangeReports[0].Done);
        Assert.Equal(0, dateRangeReports[0].Total);
        // 後三次為逐日迴圈開始時：(3, 1), (3, 2), (3, 3)
        Assert.Equal(3, dateRangeReports[1].Done);
        Assert.Equal(1, dateRangeReports[1].Total);
        Assert.Equal(3, dateRangeReports[2].Done);
        Assert.Equal(2, dateRangeReports[2].Total);
        Assert.Equal(3, dateRangeReports[3].Done);
        Assert.Equal(3, dateRangeReports[3].Total);
    }

    [Fact]
    public async Task 評估同代碼多條規則時在Console輸出警告()
    {
        var rules = KnownIssueSeed.CreateRules().ToList();
        rules.Add(new KnownIssueRule
        {
            Id = "a-custom-down",
            Platform = "prtg",
            PrtgRuleCode = "down",
            PrtgThreshold = 60,
            Enabled = true,
            Severity = IssueSeverity.Critical,
            ElevatesDayRisk = true,
            Description = "Custom duplicate down rule"
        });
        KnownIssueCatalog.Initialize(rules);

        new SystemSettingsStore(_backend.Blob("system_settings")).Update(s =>
        {
            s.PrtgEnabled = true;
            s.PrtgUrl = "https://prtg.invalid.example";
            s.PrtgAuthMode = PrtgAuthModes.Token;
            s.PrtgApiTokenEnc = CryptoHelper.Encrypt("token");
            s.PrtgTimeoutSeconds = 5;
            s.PrtgFetchStrategy = PrtgFetchStrategy.Conservative;
        });

        var day = DateTime.Today.AddDays(-1);
        var hostStore = new HostStore(_backend.Blob("hosts"));
        var host = hostStore.Upsert(new WebHost { Source = "netiq", HostName = "DUPLICATE-RULE", Active = true, IpAddress = "192.168.1.150" });
        var prtgStore = _backend.PrtgStore();
        var now = DateTime.Now;
        prtgStore.UpsertDevices([new PrtgDeviceRow { Objid = 150, Name = host.HostName, Ip = host.IpAddress }], now);
        prtgStore.UpsertSensors([new PrtgSensorRow
        { Objid = 1501, DeviceObjid = 150, Name = "Ping", SensorType = "Ping", Status = "Down", Category = PrtgSensorCategories.Availability }], now);
        prtgStore.AppendStateChanges([new PrtgStateChangeRow
        { SensorObjid = 1501, ChangedAt = day.Date.AddHours(1), Status = "Down" }]);
        MapDeviceToHost(day, 150, host);
        _backend.RecordStore(new HostKey { HostId = host.HostId, HostName = host.HostName }).Append(new DailyAnalysisRecord
        {
            LogSource = AnalysisLogSource.Netiq, Date = day, HostId = host.HostId, Host = host.HostName,
            RiskLevel = RiskLevels.Low, RiskBasis = "fixture-parent"
        });

        var (ctx, console, _, _) = CreateContext();
        await PrtgDailyPipeline.RunAsync(
            ctx, _backend, hostStore,
            new[] { day }, Task.CompletedTask, hostIds: null, guard: null);

        Assert.Contains(console.Lines, l => l.Contains("規則代碼 down 有多條啟用規則，採用 a-custom-down"));
    }

    [Fact]
    public async Task Site範圍規則型抑制使PRTG發佈簽章Suppressed且追加後不拉高日風險()
    {
        new SystemSettingsStore(_backend.Blob("system_settings")).Update(s =>
        {
            s.PrtgEnabled = true;
            s.PrtgUrl = "https://prtg.invalid.example";
            s.PrtgAuthMode = PrtgAuthModes.Token;
            s.PrtgApiTokenEnc = CryptoHelper.Encrypt("token");
            s.PrtgTimeoutSeconds = 5;
            s.PrtgFetchStrategy = PrtgFetchStrategy.Conservative;
            s.PrtgSensorTypeWhitelist = new List<string>();
        });

        var day = DateTime.Today.AddDays(-1);

        var hostStore = new HostStore(_backend.Blob("hosts"));
        var host = hostStore.Upsert(new WebHost { Source = "netiq", HostName = "SRV-TEST", Active = true, IpAddress = "192.168.1.101" });

        var prtgStore = _backend.PrtgStore();
        var now = DateTime.Now;
        prtgStore.UpsertDevices(new[] { new PrtgDeviceRow { Objid = 1, Name = "SRV-TEST", Ip = "192.168.1.101" } }, now);
        prtgStore.UpsertSensors(new[] { new PrtgSensorRow { Objid = 2001, DeviceObjid = 1, Name = "Disk", SensorType = "SNMP Disk Free", Status = "Down" } }, now);

        prtgStore.ReplaceHostMapForDate(day, new[]
        {
            new PrtgHostMapRow
            {
                MapDate = day,
                DeviceObjid = 1,
                HostId = host.HostId,
                HostName = "SRV-TEST",
                MapStatus = PrtgMapStatus.Ok,
                CreatedAt = DateTime.Now
            }
        });

        prtgStore.AppendStateChanges(new[]
        {
            new PrtgStateChangeRow
            {
                SensorObjid = 2001,
                ChangedAt = day.Date.AddHours(2),
                Status = "Down"
            }
        });

        var hostRecordStore = _backend.RecordStore(new HostKey { HostId = host.HostId, HostName = host.HostName });
        hostRecordStore.Append(new DailyAnalysisRecord
        {
            LogSource = AnalysisLogSource.Netiq,
            Date = day,
            HostId = host.HostId,
            Host = host.HostName,
            RiskLevel = RiskLevels.Low,
            RiskBasis = "baseline"
        });

        var suppressionStore = new SuppressionStore(_backend.Blob("suppressions"));
        suppressionStore.SaveAll(new List<RuleSuppression>
        {
            new()
            {
                RuleId = "builtin-prtg-down",
                Scope = SuppressionScopes.Site,
                Reason = "測試抑制"
            }
        });

        var (ctx, console, _, registry) = CreateContext();

        await PrtgDailyPipeline.RunAsync(
            ctx, _backend, hostStore,
            new[] { day }, Task.CompletedTask, hostIds: null, guard: null);

        var findings = registry.For(host.HostId, day);
        var downSig = Assert.Single(findings);
        Assert.Equal("builtin-prtg-down", downSig.RuleId);
        Assert.True(downSig.Suppressed);

        var record = Assert.Single(hostRecordStore.ReadRecent(day, 1));
        Assert.Contains(record.TopIssues, i => i.EventKey == PrtgEventKey("down", 2001));
        Assert.Equal(RiskLevels.Low, record.RiskLevel);
        Assert.DoesNotContain("prtg:down", record.RiskBasis ?? string.Empty);
        Assert.Contains(console.Lines, l => l.Contains("已抑制 1 筆"));
    }

    /// <summary>問題靜音經包裝層在 PRTG 路徑生效：紀錄日（day）落在靜音區間→finding Suppressed、不拉高日風險；
    /// 區間只涵蓋今天（不含 day）→不標（以紀錄日判定，不以執行時間）</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 問題靜音以紀錄日判定_PRTG發佈簽章Suppressed與否(bool dayInInterval)
    {
        new SystemSettingsStore(_backend.Blob("system_settings")).Update(s =>
        {
            s.PrtgEnabled = true;
            s.PrtgUrl = "https://prtg.invalid.example";
            s.PrtgAuthMode = PrtgAuthModes.Token;
            s.PrtgApiTokenEnc = CryptoHelper.Encrypt("token");
            s.PrtgTimeoutSeconds = 5;
            s.PrtgFetchStrategy = PrtgFetchStrategy.Conservative;
            s.PrtgSensorTypeWhitelist = new List<string>();
        });

        var day = DateTime.Today.AddDays(-1);

        var hostStore = new HostStore(_backend.Blob("hosts"));
        var host = hostStore.Upsert(new WebHost { Source = "netiq", HostName = "SRV-TEST", Active = true, IpAddress = "192.168.1.101" });

        var prtgStore = _backend.PrtgStore();
        var now = DateTime.Now;
        prtgStore.UpsertDevices(new[] { new PrtgDeviceRow { Objid = 1, Name = "SRV-TEST", Ip = "192.168.1.101" } }, now);
        prtgStore.UpsertSensors(new[] { new PrtgSensorRow { Objid = 2001, DeviceObjid = 1, Name = "Disk", SensorType = "SNMP Disk Free", Status = "Down" } }, now);
        prtgStore.ReplaceHostMapForDate(day, new[]
        {
            new PrtgHostMapRow
            {
                MapDate = day, DeviceObjid = 1, HostId = host.HostId, HostName = "SRV-TEST",
                MapStatus = PrtgMapStatus.Ok, CreatedAt = DateTime.Now
            }
        });
        prtgStore.AppendStateChanges(new[]
        {
            new PrtgStateChangeRow { SensorObjid = 2001, ChangedAt = day.Date.AddHours(2), Status = "Down" }
        });

        var hostRecordStore = _backend.RecordStore(new HostKey { HostId = host.HostId, HostName = host.HostName });
        hostRecordStore.Append(new DailyAnalysisRecord
        {
            LogSource = AnalysisLogSource.Netiq,
            Date = day, HostId = host.HostId, Host = host.HostName, RiskLevel = RiskLevels.Low, RiskBasis = "baseline"
        });

        // Source 以不同大小寫存入，驗證不分大小寫比對
        new IssueOwnerStore(_backend.Blob("issue_owners")).Upsert(new IssueProfile
        {
            SourceName = "prtg:down", EventId = 0,
            Mutes = new List<MuteInterval>
            {
                new() { From = dayInInterval ? day : DateTime.Today, To = DateTime.Today, Reason = "機房搬遷", ByAccount = "admin" }
            }
        });

        var (ctx, _, _, registry) = CreateContext();

        await PrtgDailyPipeline.RunAsync(ctx, _backend, hostStore, new[] { day }, Task.CompletedTask, hostIds: null, guard: null);

        var downSig = Assert.Single(registry.For(host.HostId, day));
        Assert.Equal("PRTG:down", downSig.Source);
        Assert.Equal(0, downSig.EventId);
        Assert.Equal(dayInInterval, downSig.Suppressed);

        var record = Assert.Single(hostRecordStore.ReadRecent(day, 1));
        if (dayInInterval)
            Assert.Equal(RiskLevels.Low, record.RiskLevel);
        else
            Assert.NotEqual(RiskLevels.Low, record.RiskLevel);
        // 靜音不寫進抑制 blob
        Assert.DoesNotContain(new SuppressionStore(_backend.Blob("suppressions")).LoadAll(),
            s => s.TargetType == SuppressionTargetTypes.IssueMute);
    }

    [Fact]
    public async Task Group範圍規則型抑制當主機不在群組時不抑制且日風險上調()
    {
        new SystemSettingsStore(_backend.Blob("system_settings")).Update(s =>
        {
            s.PrtgEnabled = true;
            s.PrtgUrl = "https://prtg.invalid.example";
            s.PrtgAuthMode = PrtgAuthModes.Token;
            s.PrtgApiTokenEnc = CryptoHelper.Encrypt("token");
            s.PrtgTimeoutSeconds = 5;
            s.PrtgFetchStrategy = PrtgFetchStrategy.Conservative;
            s.PrtgSensorTypeWhitelist = new List<string>();
        });

        var day = DateTime.Today.AddDays(-1);

        var hostStore = new HostStore(_backend.Blob("hosts"));
        var host = hostStore.Upsert(new WebHost
        {
            Source = "netiq",
            HostName = "SRV-TEST",
            Active = true,
            IpAddress = "192.168.1.101",
            GroupIds = new List<long> { 101 }
        });

        var prtgStore = _backend.PrtgStore();
        var now = DateTime.Now;
        prtgStore.UpsertDevices(new[] { new PrtgDeviceRow { Objid = 1, Name = "SRV-TEST", Ip = "192.168.1.101" } }, now);
        prtgStore.UpsertSensors(new[] { new PrtgSensorRow { Objid = 2001, DeviceObjid = 1, Name = "Disk", SensorType = "SNMP Disk Free", Status = "Down" } }, now);

        prtgStore.ReplaceHostMapForDate(day, new[]
        {
            new PrtgHostMapRow
            {
                MapDate = day,
                DeviceObjid = 1,
                HostId = host.HostId,
                HostName = "SRV-TEST",
                MapStatus = PrtgMapStatus.Ok,
                CreatedAt = DateTime.Now
            }
        });

        prtgStore.AppendStateChanges(new[]
        {
            new PrtgStateChangeRow
            {
                SensorObjid = 2001,
                ChangedAt = day.Date.AddHours(2),
                Status = "Down"
            }
        });

        var hostRecordStore = _backend.RecordStore(new HostKey { HostId = host.HostId, HostName = host.HostName });
        hostRecordStore.Append(new DailyAnalysisRecord
        {
            LogSource = AnalysisLogSource.Netiq,
            Date = day,
            HostId = host.HostId,
            Host = host.HostName,
            RiskLevel = RiskLevels.Low,
            RiskBasis = "baseline"
        });

        var suppressionStore = new SuppressionStore(_backend.Blob("suppressions"));
        suppressionStore.SaveAll(new List<RuleSuppression>
        {
            new()
            {
                RuleId = "builtin-prtg-down",
                Scope = SuppressionScopes.Group,
                HostGroupId = 999,
                Reason = "群組 999 抑制"
            }
        });

        var (ctx, _, _, registry) = CreateContext();

        await PrtgDailyPipeline.RunAsync(
            ctx, _backend, hostStore,
            new[] { day }, Task.CompletedTask, hostIds: null, guard: null);

        var findings = registry.For(host.HostId, day);
        var downSig = Assert.Single(findings);
        Assert.False(downSig.Suppressed);

        // 磁碟 sensor 的 down 走不限分類規則（seed v7 非重大、嚴重度高）→ 日風險上調到「中」
        var record = Assert.Single(hostRecordStore.ReadRecent(day, 1));
        Assert.Equal(RiskLevels.Medium, record.RiskLevel);
        Assert.Equal("prtg:down", record.RiskBasis);
    }

    [Fact]
    public async Task 簽章型抑制只抑制該sensor同規則另一sensor不受影響()
    {
        new SystemSettingsStore(_backend.Blob("system_settings")).Update(s =>
        {
            s.PrtgEnabled = true;
            s.PrtgUrl = "https://prtg.invalid.example";
            s.PrtgAuthMode = PrtgAuthModes.Token;
            s.PrtgApiTokenEnc = CryptoHelper.Encrypt("token");
            s.PrtgTimeoutSeconds = 5;
            s.PrtgFetchStrategy = PrtgFetchStrategy.Conservative;
            s.PrtgSensorTypeWhitelist = new List<string>();
        });

        var day = DateTime.Today.AddDays(-1);

        var hostStore = new HostStore(_backend.Blob("hosts"));
        var host = hostStore.Upsert(new WebHost { Source = "netiq", HostName = "SRV-TEST", Active = true, IpAddress = "192.168.1.101" });

        var prtgStore = _backend.PrtgStore();
        var now = DateTime.Now;
        prtgStore.UpsertDevices(new[] { new PrtgDeviceRow { Objid = 1, Name = "SRV-TEST", Ip = "192.168.1.101" } }, now);
        prtgStore.UpsertSensors(new[]
        {
            new PrtgSensorRow { Objid = 2001, DeviceObjid = 1, Name = "Disk C", SensorType = "SNMP Disk Free", Status = "Down" },
            new PrtgSensorRow { Objid = 2002, DeviceObjid = 1, Name = "Disk D", SensorType = "SNMP Disk Free", Status = "Down" }
        }, now);

        prtgStore.ReplaceHostMapForDate(day, new[]
        {
            new PrtgHostMapRow
            {
                MapDate = day,
                DeviceObjid = 1,
                HostId = host.HostId,
                HostName = "SRV-TEST",
                MapStatus = PrtgMapStatus.Ok,
                CreatedAt = DateTime.Now
            }
        });

        prtgStore.AppendStateChanges(new[]
        {
            new PrtgStateChangeRow { SensorObjid = 2001, ChangedAt = day.Date.AddHours(2), Status = "Down" },
            new PrtgStateChangeRow { SensorObjid = 2002, ChangedAt = day.Date.AddHours(2), Status = "Down" }
        });
        var (ctx, _, _, registry) = CreateContext();

        var targetSig = new LogIssueSignature
        {
            LogName = PrtgFindingMapper.PrtgLogName,
            Source = "PRTG:down",
            EventId = 0,
            EntryType = LogForesight.Core.Models.LogEntryType.Warning,
            EventKey = PrtgEventKey("down", 2001)
        };
        var targetKey = IssueSignatureKey.For(targetSig);

        var suppressionStore = new SuppressionStore(_backend.Blob("suppressions"));
        suppressionStore.SaveAll(new List<RuleSuppression>
        {
            new()
            {
                TargetType = SuppressionTargetTypes.Signature,
                SignatureKey = targetKey,
                Scope = SuppressionScopes.Site,
                Reason = "僅抑制 sensor 2001"
            }
        });
        SeedNetiqParent(host, day);

        await PrtgDailyPipeline.RunAsync(
            ctx, _backend, hostStore,
            new[] { day }, Task.CompletedTask, hostIds: null, guard: null);

        var findings = registry.For(host.HostId, day);
        Assert.Equal(2, findings.Count);
        var sig2001 = findings.Single(f => f.EventKey == PrtgEventKey("down", 2001));
        var sig2002 = findings.Single(f => f.EventKey == PrtgEventKey("down", 2002));

        Assert.True(sig2001.Suppressed);
        Assert.False(sig2002.Suppressed);
    }

    private void EnableConservativePrtgWithDefaultWhitelist()
    {
        new SystemSettingsStore(_backend.Blob("system_settings")).Update(s =>
        {
            s.PrtgEnabled = true;
            s.PrtgUrl = "https://prtg.invalid.example";
            s.PrtgAuthMode = PrtgAuthModes.Token;
            s.PrtgApiTokenEnc = CryptoHelper.Encrypt("token");
            s.PrtgTimeoutSeconds = 5;
            s.PrtgFetchStrategy = PrtgFetchStrategy.Conservative;
            s.PrtgSensorTypeWhitelist = new List<string>(SystemSettings.DefaultPrtgSensorTypeWhitelist);
        });
    }

    private void MapDeviceToHost(DateTime day, long deviceObjid, WebHost host)
    {
        _backend.PrtgStore().ReplaceHostMapForDate(day, new[]
        {
            new PrtgHostMapRow
            {
                MapDate = day,
                DeviceObjid = deviceObjid,
                HostId = host.HostId,
                HostName = host.HostName,
                MapStatus = PrtgMapStatus.Ok,
                CreatedAt = DateTime.Now
            }
        });
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task 預設白名單含Ping_PingDown仍進規則評估產生Down(bool hasLogRecord, bool outsideSelectedScope)
    {
        EnableConservativePrtgWithDefaultWhitelist();
        Assert.Contains(SystemSettings.DefaultPrtgSensorTypeWhitelist,
            t => string.Equals(t, "Ping", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(SystemSettings.DefaultPrtgSensorTypeWhitelist,
            t => t.Contains("Traffic", StringComparison.OrdinalIgnoreCase));

        var today = DateTime.Today;
        var day = today.AddDays(-1);
        var hostStore = new HostStore(_backend.Blob("hosts"));
        var host = hostStore.Upsert(new WebHost { Source = "netiq", HostName = "SRV-PING", Active = true, IpAddress = "192.168.1.111" });

        var prtgStore = _backend.PrtgStore();
        var now = DateTime.Now;
        prtgStore.UpsertDevices(new[] { new PrtgDeviceRow { Objid = 1, Name = "SRV-PING", Ip = "192.168.1.111" } }, now);
        prtgStore.UpsertSensors(new[]
        {
            new PrtgSensorRow { Objid = 2001, DeviceObjid = 1, Name = "Ping", SensorType = "Ping", Status = "Down", Category = PrtgSensorCategories.Availability }
        }, now);
        // 22:30 進入 Down，持續到午夜 90 分鐘（預設門檻 60）
        prtgStore.AppendStateChanges(new[]
        {
            new PrtgStateChangeRow { SensorObjid = 2001, ChangedAt = day.Date.AddHours(22).AddMinutes(30), Status = "Down" }
        });
        MapDeviceToHost(day, 1, host);

        var hostRecordStore = _backend.RecordStore(new HostKey { HostId = host.HostId, HostName = host.HostName });
        if (hasLogRecord) hostRecordStore.Append(new DailyAnalysisRecord
        {
            LogSource = AnalysisLogSource.Netiq,
            Date = day, HostId = host.HostId, Host = host.HostName, RiskLevel = RiskLevels.Low, RiskBasis = "baseline"
        });

        var (ctx, _, _, registry) = CreateContext();
        await PrtgDailyPipeline.RunAsync(
            ctx, _backend, hostStore,
            new[] { today, day }, Task.CompletedTask, hostIds: outsideSelectedScope ? Array.Empty<long>() : null, guard: null);

        if (outsideSelectedScope)
        {
            Assert.Empty(registry.For(host.HostId, day));
            Assert.Empty(hostRecordStore.ReadRecent(day, 1));
            return;
        }

        if (!hasLogRecord)
        {
            // 當日沒有日誌分析：PRTG 自己成立一筆主機日（LogSource=Prtg），風險依 PRTG 規則；日誌分析晚到時原地更新。
            Assert.Single(registry.For(host.HostId, day), f => f.EventKey == PrtgEventKey("down", 2001));
            var prtgOnly = Assert.Single(hostRecordStore.ReadRecent(day, 1));
            Assert.Equal(AnalysisLogSource.Prtg, prtgOnly.LogSource);
            Assert.Equal(RiskLevels.High, prtgOnly.RiskLevel);
            Assert.Contains(prtgOnly.TopIssues, issue => issue.EventKey == PrtgEventKey("down", 2001));
            return;
        }

        // 連通性分類 → 挑到 availability 規則（門檻 30、重大）→ 日風險「高」
        var sig = Assert.Single(registry.For(host.HostId, day), f => f.EventKey == PrtgEventKey("down", 2001));
        Assert.Equal("builtin-prtg-down-availability", sig.RuleId);
        var persisted = Assert.Single(hostRecordStore.ReadRecent(day, 1));
        Assert.Equal(RiskLevels.High, persisted.RiskLevel);
        Assert.Contains(persisted.TopIssues, issue => issue.EventKey == PrtgEventKey("down", 2001));
    }

    [Fact]
    public async Task 非連通性sensorDown_走不限分類規則_日風險只到中()
    {
        EnableConservativePrtgWithDefaultWhitelist();

        var day = DateTime.Today.AddDays(-1);
        var hostStore = new HostStore(_backend.Blob("hosts"));
        var host = hostStore.Upsert(new WebHost { Source = "netiq", HostName = "SRV-TRAFFIC", Active = true, IpAddress = "192.168.1.112" });

        var prtgStore = _backend.PrtgStore();
        var now = DateTime.Now;
        prtgStore.UpsertDevices(new[] { new PrtgDeviceRow { Objid = 1, Name = "SRV-TRAFFIC", Ip = "192.168.1.112" } }, now);
        prtgStore.UpsertSensors(new[]
        {
            new PrtgSensorRow { Objid = 2001, DeviceObjid = 1, Name = "Traffic", SensorType = "SNMP Traffic 64bit", Status = "Down", Category = PrtgSensorCategories.Traffic }
        }, now);
        prtgStore.AppendStateChanges(new[]
        {
            new PrtgStateChangeRow { SensorObjid = 2001, ChangedAt = day.Date.AddHours(22).AddMinutes(30), Status = "Down" }
        });
        MapDeviceToHost(day, 1, host);

        var hostRecordStore = _backend.RecordStore(new HostKey { HostId = host.HostId, HostName = host.HostName });
        hostRecordStore.Append(new DailyAnalysisRecord
        {
            LogSource = AnalysisLogSource.Netiq,
            Date = day, HostId = host.HostId, Host = host.HostName, RiskLevel = RiskLevels.Low, RiskBasis = "baseline"
        });

        var (ctx, _, _, registry) = CreateContext();
        await PrtgDailyPipeline.RunAsync(
            ctx, _backend, hostStore,
            new[] { day }, Task.CompletedTask, hostIds: null, guard: null);

        var sig = Assert.Single(registry.For(host.HostId, day), f => f.EventKey == PrtgEventKey("down", 2001));
        Assert.Equal("builtin-prtg-down", sig.RuleId);
        Assert.False(sig.ElevatesDayRisk);
        // 完整評估的那天要標記，分析路徑才會把 PRTG 腿記為成功（與每日管線同一個判準）。
        Assert.True(registry.IsEvaluated(day));
        Assert.Equal(RiskLevels.Medium, Assert.Single(hostRecordStore.ReadRecent(day, 1)).RiskLevel);
    }

    [Fact]
    public async Task 同裝置Ping與TrafficDown_TrafficDown併入連通性Down()
    {
        EnableConservativePrtgWithDefaultWhitelist();

        var today = DateTime.Today;
        var day = today.AddDays(-1);
        var hostStore = new HostStore(_backend.Blob("hosts"));
        var host = hostStore.Upsert(new WebHost { Source = "netiq", HostName = "SRV-FOLD", Active = true, IpAddress = "192.168.1.112" });

        var prtgStore = _backend.PrtgStore();
        var now = DateTime.Now;
        prtgStore.UpsertDevices(new[] { new PrtgDeviceRow { Objid = 1, Name = "SRV-FOLD", Ip = "192.168.1.112" } }, now);
        prtgStore.UpsertSensors(new[]
        {
            new PrtgSensorRow { Objid = 2001, DeviceObjid = 1, Name = "Ping", SensorType = "Ping", Status = "Down", Category = PrtgSensorCategories.Availability },
            new PrtgSensorRow { Objid = 2002, DeviceObjid = 1, Name = "Port 1", SensorType = "SNMP Traffic 64bit", Status = "Down", Category = PrtgSensorCategories.Traffic },
            new PrtgSensorRow { Objid = 2003, DeviceObjid = 1, Name = "Port 2", SensorType = "SNMP Traffic 64bit", Status = "Down", Category = PrtgSensorCategories.Traffic }
        }, now);
        var downAt = day.Date.AddHours(22).AddMinutes(30);
        prtgStore.AppendStateChanges(new[]
        {
            new PrtgStateChangeRow { SensorObjid = 2001, ChangedAt = downAt, Status = "Down" },
            new PrtgStateChangeRow { SensorObjid = 2002, ChangedAt = downAt, Status = "Down" },
            new PrtgStateChangeRow { SensorObjid = 2003, ChangedAt = downAt, Status = "Down" }
        });
        MapDeviceToHost(day, 1, host);
        SeedNetiqParent(host, day);

        var (ctx, console, _, registry) = CreateContext();
        await PrtgDailyPipeline.RunAsync(
            ctx, _backend, hostStore,
            new[] { today, day }, Task.CompletedTask, hostIds: null, guard: null);

        var signatures = registry.For(host.HostId, day);
        var anchor = Assert.Single(signatures, f => f.EventKey == PrtgEventKey("down", 2001));
        Assert.Contains("同裝置另有 2 顆 sensor 同時 Down 或震盪（已合併）", string.Join(" ", anchor.SampleMessages));
        Assert.DoesNotContain(signatures, f => f.EventKey == PrtgEventKey("down", 2002));
        Assert.DoesNotContain(signatures, f => f.EventKey == PrtgEventKey("down", 2003));
        Assert.Contains(console.Lines, l => l.Contains($"PRTG 規則評估完成（{day:yyyy-MM-dd}）") && l.Contains("已合併 2 筆"));
    }

    /// <summary>
    /// 兩段式的核心：回望 3 天、同一 sensor 三天都 Warning、資料庫沒有任何歷史。
    /// 最新一天處理的當下，較舊兩天還沒寫進資料庫，只靠第一段保存的本趟簽章才數得到第 3 次。
    /// </summary>
    [Fact]
    public async Task 多日回望同sensor連續Warning_最新日跨日標註並升級且就緒只送一次()
    {
        EnableConservativePrtgWithDefaultWhitelist();

        var day1 = DateTime.Today.AddDays(-1);
        var day2 = DateTime.Today.AddDays(-2);
        var day3 = DateTime.Today.AddDays(-3);

        var hostStore = new HostStore(_backend.Blob("hosts"));
        var host = hostStore.Upsert(new WebHost { Source = "netiq", HostName = "SRV-WARN", Active = true, IpAddress = "192.168.1.121" });

        var prtgStore = _backend.PrtgStore();
        var now = DateTime.Now;
        prtgStore.UpsertDevices(new[] { new PrtgDeviceRow { Objid = 1, Name = "SRV-WARN", Ip = "192.168.1.121" } }, now);
        prtgStore.UpsertSensors(new[]
        {
            new PrtgSensorRow { Objid = 2001, DeviceObjid = 1, Name = "CPU", SensorType = "WMI CPU Load", Status = "Warning" }
        }, now);
        prtgStore.AppendStateChanges(new[]
        {
            new PrtgStateChangeRow { SensorObjid = 2001, ChangedAt = day3.Date.AddMinutes(30), Status = "Warning" },
            new PrtgStateChangeRow { SensorObjid = 2001, ChangedAt = day2.Date.AddMinutes(30), Status = "Warning" },
            new PrtgStateChangeRow { SensorObjid = 2001, ChangedAt = day1.Date.AddMinutes(30), Status = "Warning" }
        });
        MapDeviceToHost(day3, 1, host);
        MapDeviceToHost(day2, 1, host);
        MapDeviceToHost(day1, 1, host);
        SeedNetiqParent(host, day1);
        SeedNetiqParent(host, day2);
        SeedNetiqParent(host, day3);

        var (ctx, console, progress, registry) = CreateContext();
        await PrtgDailyPipeline.RunAsync(
            ctx, _backend, hostStore,
            new[] { day1, day2, day3 }, Task.CompletedTask, hostIds: null, guard: null);

        var newestSig = Assert.Single(registry.For(host.HostId, day1), f => f.EventKey == PrtgEventKey("warning", 2001));
        Assert.Contains("第 3 次，連續第 3 日", newestSig.SampleMessages[0]);
        Assert.Equal(IssueSeverity.High, newestSig.Severity);

        var middleSig = Assert.Single(registry.For(host.HostId, day2), f => f.EventKey == PrtgEventKey("warning", 2001));
        Assert.Contains("第 2 次，連續第 2 日", middleSig.SampleMessages[0]);
        Assert.Equal(IssueSeverity.Medium, middleSig.Severity);

        var oldestSig = Assert.Single(registry.For(host.HostId, day3), f => f.EventKey == PrtgEventKey("warning", 2001));
        Assert.DoesNotContain("近 14 日", oldestSig.SampleMessages[0]);

        Assert.Equal(1, progress.Phases.Count(p => p == RunPhases.PrtgFindingsReady));
        Assert.Contains(console.Lines, l => l.Contains($"PRTG 規則評估完成（{day1:yyyy-MM-dd}）") && l.Contains("跨日升級 1 筆、持平降級 0 筆、長期 Down 0 筆"));
    }

    /// <summary>
    /// 重跑時本趟重評的日期只認本趟結果：資料庫裡前一天留有上一趟寫入的 warning（這一趟那天已不成立），
    /// 不得被算成歷史，最新一天不應出現「第 2 次」。
    /// </summary>
    [Fact]
    public async Task 回望重跑時本趟重評日期不採用資料庫的舊命中()
    {
        EnableConservativePrtgWithDefaultWhitelist();

        var day1 = DateTime.Today.AddDays(-1);
        var day2 = DateTime.Today.AddDays(-2);

        var hostStore = new HostStore(_backend.Blob("hosts"));
        var host = hostStore.Upsert(new WebHost { Source = "netiq", HostName = "SRV-RERUN", Active = true, IpAddress = "192.168.1.123" });

        var prtgStore = _backend.PrtgStore();
        var now = DateTime.Now;
        prtgStore.UpsertDevices(new[] { new PrtgDeviceRow { Objid = 1, Name = "SRV-RERUN", Ip = "192.168.1.123" } }, now);
        prtgStore.UpsertSensors(new[]
        {
            new PrtgSensorRow { Objid = 2001, DeviceObjid = 1, Name = "CPU", SensorType = "WMI CPU Load", Status = "Warning" }
        }, now);
        prtgStore.AppendStateChanges(new[]
        {
            new PrtgStateChangeRow { SensorObjid = 2001, ChangedAt = day2.Date.AddMinutes(10), Status = "Up" },
            new PrtgStateChangeRow { SensorObjid = 2001, ChangedAt = day1.Date.AddMinutes(30), Status = "Warning" }
        });
        MapDeviceToHost(day2, 1, host);
        MapDeviceToHost(day1, 1, host);
        var (ctx, _, _, registry) = CreateContext();

        // 上一趟在 day2 留下的 warning（門檻或狀態改過後這一趟已不成立）
        var hostRecordStore = _backend.RecordStore(new HostKey { HostId = host.HostId, HostName = host.HostName });
        SeedNetiqParent(host, day1);
        hostRecordStore.Append(new DailyAnalysisRecord
        {
            LogSource = AnalysisLogSource.Netiq,
            Date = day2, HostId = host.HostId, Host = host.HostName, RiskLevel = RiskLevels.Low,
            TopIssues = new List<LogIssueSignature>
            {
                new()
                {
                    LogName = PrtgFindingMapper.PrtgLogName, Source = "PRTG:warning", EventId = 0,
                    EntryType = LogForesight.Core.Models.LogEntryType.Warning, EventKey = PrtgEventKey("warning", 2001),
                    Count = 1, Severity = IssueSeverity.Medium
                }
            }
        });

        await PrtgDailyPipeline.RunAsync(
            ctx, _backend, hostStore,
            new[] { day1, day2 }, Task.CompletedTask, hostIds: null, guard: null);

        Assert.Empty(registry.For(host.HostId, day2));
        var sig = Assert.Single(registry.For(host.HostId, day1), f => f.EventKey == PrtgEventKey("warning", 2001));
        Assert.DoesNotContain("近 14 日", sig.SampleMessages[0]);
    }

    // ---- 持平降級對日風險的影響（整條每日管線，G-2 驗收）

    /// <summary>磁碟 Warning 已連續 8 日（前 8 日各有一筆歷史命中）；freeByDaysAgo 為 d 日前的可用百分比，null 表示不灌數值。</summary>
    private (WebHost Host, DateTime Day, IAnalysisRecordStore Store) SeedDiskWarningStreak(Func<int, double>? freeByDaysAgo, bool withDownPing)
    {
        EnableConservativePrtgWithDefaultWhitelist();
        var day = DateTime.Today.AddDays(-1);
        var hostStore = new HostStore(_backend.Blob("hosts"));
        var host = hostStore.Upsert(new WebHost { Source = "netiq", HostName = "SRV-STEADY", Active = true, IpAddress = "192.168.1.131" });

        var prtgStore = _backend.PrtgStore();
        var now = DateTime.Now;
        prtgStore.UpsertDevices(new[] { new PrtgDeviceRow { Objid = 1, Name = "SRV-STEADY", Ip = "192.168.1.131" } }, now);
        var sensors = new List<PrtgSensorRow>
        {
            new() { Objid = 2001, DeviceObjid = 1, Name = "Disk C", SensorType = "SNMP Disk Free",
                Category = PrtgSensorCategories.Disk, Status = "Warning" }
        };
        // 磁碟 Warning 每日 00:00 起記一筆（沿用既有跨日測試的造法），評估日整天都在 Warning（超過 240 分鐘門檻）
        var changes = new List<PrtgStateChangeRow>();
        for (var d = 0; d <= 9; d++)
            changes.Add(new PrtgStateChangeRow { SensorObjid = 2001, ChangedAt = day.Date.AddDays(-d).AddMinutes(30), Status = "Warning" });
        if (withDownPing)
        {
            sensors.Add(new PrtgSensorRow { Objid = 2002, DeviceObjid = 1, Name = "Ping", SensorType = "Ping",
                Category = PrtgSensorCategories.Availability, Status = "Down" });
            // 22:30 進入 Down，到午夜 90 分鐘（超過連通性 down 門檻）
            changes.Add(new PrtgStateChangeRow { SensorObjid = 2002, ChangedAt = day.Date.AddHours(22).AddMinutes(30), Status = "Down" });
        }
        prtgStore.UpsertSensors(sensors, now);
        prtgStore.AppendStateChanges(changes);
        for (var d = 0; d <= 10; d++) MapDeviceToHost(day.AddDays(-d), 1, host);

        if (freeByDaysAgo != null)
        {
            var rows = new List<PrtgValueRow>();
            for (var d = 0; d < 7; d++)
            for (var h = 0; h < 24; h++)
                rows.Add(new PrtgValueRow
                {
                    SensorObjid = 2001, PeriodStart = day.AddDays(-d).AddHours(h), AvgValue = freeByDaysAgo(d),
                    Coverage = 100, Quality = PrtgDataQuality.Ok, CreatedAt = DateTime.Now
                });
            prtgStore.UpsertValues(rows);
        }

        var store = _backend.RecordStore(new HostKey { HostId = host.HostId, HostName = host.HostName });
        SeedNetiqParent(host, day);
        for (var n = 1; n <= 8; n++)
        {
            store.Append(new DailyAnalysisRecord
            {
                LogSource = AnalysisLogSource.Netiq,
                Date = day.AddDays(-n), HostId = host.HostId, Host = host.HostName, RiskLevel = RiskLevels.Medium,
                TopIssues = new List<LogIssueSignature>
                {
                    new()
                    {
                        LogName = PrtgFindingMapper.PrtgLogName, Source = "PRTG:warning", EventId = 0,
                        EntryType = LogForesight.Core.Models.LogEntryType.Warning, EventKey = PrtgEventKey("warning", 2001),
                        Count = 1, Severity = IssueSeverity.Medium
                    }
                }
            });
        }
        return (host, day, store);
    }

    [Theory]
    [InlineData("持平", true)]
    [InlineData("下降5點", false)]
    [InlineData("沒有數值", false)]
    public async Task 磁碟Warning連續7日以上_持平降級後主機日為低風險_否則維持中以上(string scenario, bool expectLow)
    {
        Func<int, double>? free = scenario switch
        {
            "持平" => d => 18 + d * 0.1,          // 可用約 18%，近 7 日已用上升不到 1 點
            "下降5點" => d => 18 + d * 5.0 / 6,   // 7 日內可用率下降 5 個百分點（已用上升 5 點）
            _ => null
        };
        var (host, day, store) = SeedDiskWarningStreak(free, withDownPing: false);
        var hostStore = new HostStore(_backend.Blob("hosts"));
        var (ctx, _, _, registry) = CreateContext();

        await PrtgDailyPipeline.RunAsync(ctx, _backend, hostStore, new[] { day }, Task.CompletedTask, hostIds: null, guard: null);

        var sig = Assert.Single(registry.For(host.HostId, day), f => f.EventKey == PrtgEventKey("warning", 2001));
        var record = Assert.Single(store.ReadRecent(day, 1));
        if (expectLow)
        {
            Assert.Contains("數值持平", sig.SampleMessages[0]);
            Assert.Equal(RiskLevels.Low, record.RiskLevel);
        }
        else
        {
            Assert.DoesNotContain("數值持平", sig.SampleMessages[0]);
            Assert.Equal(RiskLevels.Medium, record.RiskLevel);
        }
    }

    [Fact]
    public async Task 磁碟Warning持平降級_同日有連通性Down仍為高風險()
    {
        var (host, day, store) = SeedDiskWarningStreak(d => 18 + d * 0.1, withDownPing: true);
        var hostStore = new HostStore(_backend.Blob("hosts"));
        var (ctx, _, _, registry) = CreateContext();

        await PrtgDailyPipeline.RunAsync(ctx, _backend, hostStore, new[] { day }, Task.CompletedTask, hostIds: null, guard: null);

        var disk = Assert.Single(registry.For(host.HostId, day), f => f.EventKey == PrtgEventKey("warning", 2001));
        Assert.Contains("數值持平", disk.SampleMessages[0]);   // 磁碟 warning 確實被降級
        var down = Assert.Single(registry.For(host.HostId, day), f => f.EventKey == PrtgEventKey("down", 2002));
        Assert.True(down.ElevatesDayRisk);
        Assert.Equal(RiskLevels.High, Assert.Single(store.ReadRecent(day, 1)).RiskLevel);
    }

    /// <summary>
    /// 長期 Down 仍維持故障風險：資料庫已有連續 13 天的 down（重大規則 availability），
    /// 當日第 14 天仍帶重大旗標，執行輸出計入長期 Down。
    /// </summary>
    [Fact]
    public async Task 資料庫已有連續13日Down_當日仍維持故障風險()
    {
        EnableConservativePrtgWithDefaultWhitelist();

        var day = DateTime.Today.AddDays(-1);
        var hostStore = new HostStore(_backend.Blob("hosts"));
        var host = hostStore.Upsert(new WebHost { Source = "netiq", HostName = "SRV-DEAD", Active = true, IpAddress = "192.168.1.122" });

        var prtgStore = _backend.PrtgStore();
        var now = DateTime.Now;
        prtgStore.UpsertDevices(new[] { new PrtgDeviceRow { Objid = 1, Name = "SRV-DEAD", Ip = "192.168.1.122" } }, now);
        prtgStore.UpsertSensors(new[]
        {
            new PrtgSensorRow { Objid = 2001, DeviceObjid = 1, Name = "Ping", SensorType = "Ping", Status = "Down", Category = PrtgSensorCategories.Availability }
        }, now);
        prtgStore.AppendStateChanges(new[]
        {
            new PrtgStateChangeRow { SensorObjid = 2001, ChangedAt = day.Date.AddHours(1), Status = "Down" }
        });
        MapDeviceToHost(day, 1, host);
        var (ctx, console, _, registry) = CreateContext();

        var hostRecordStore = _backend.RecordStore(new HostKey { HostId = host.HostId, HostName = host.HostName });
        for (var n = 1; n <= 13; n++)
        {
            hostRecordStore.Append(new DailyAnalysisRecord
            {
            LogSource = AnalysisLogSource.Netiq,
                Date = day.AddDays(-n),
                HostId = host.HostId,
                Host = host.HostName,
                RiskLevel = RiskLevels.High,
                TopIssues = new List<LogIssueSignature>
                {
                    new()
                    {
                        LogName = PrtgFindingMapper.PrtgLogName, Source = "PRTG:down", EventId = 0,
                        EntryType = LogForesight.Core.Models.LogEntryType.Warning, EventKey = PrtgEventKey("down", 2001),
                        Count = 1, Severity = IssueSeverity.High, ElevatesDayRisk = true
                    }
                }
            });
        }
        hostRecordStore.Append(new DailyAnalysisRecord
        {
            LogSource = AnalysisLogSource.Netiq,
            Date = day, HostId = host.HostId, Host = host.HostName, RiskLevel = RiskLevels.Low, RiskBasis = "baseline"
        });

        await PrtgDailyPipeline.RunAsync(
            ctx, _backend, hostStore,
            new[] { day }, Task.CompletedTask, hostIds: null, guard: null);

        var sig = Assert.Single(registry.For(host.HostId, day), f => f.EventKey == PrtgEventKey("down", 2001));
        Assert.Equal("builtin-prtg-down-availability", sig.RuleId);
        Assert.True(sig.ElevatesDayRisk);
        Assert.Contains("已連續 14 日，故障尚未恢復，請確認處置狀態", sig.SampleMessages[0]);

        var record = Assert.Single(hostRecordStore.ReadRecent(day, 1));
        Assert.Equal(RiskLevels.High, record.RiskLevel);
        Assert.Contains(console.Lines, l => l.Contains("長期 Down 1 筆"));
    }

    /// <summary>
    /// 端到端：評估帶出 sensor 分類 → 映射進簽章 → 補追加時與事件日誌的非預期關機佐證，
    /// 執行輸出計入「跨來源佐證（補追加階段）」。
    /// </summary>
    [Fact]
    public async Task 補追加時事件日誌非預期關機與PingDown佐證_寫入關聯欄位並計入執行輸出()
    {
        EnableConservativePrtgWithDefaultWhitelist();

        var day = DateTime.Today.AddDays(-1);
        var hostStore = new HostStore(_backend.Blob("hosts"));
        var host = hostStore.Upsert(new WebHost { Source = "netiq", HostName = "SRV-OUTAGE", Active = true, IpAddress = "192.168.1.123" });

        var prtgStore = _backend.PrtgStore();
        var now = DateTime.Now;
        prtgStore.UpsertDevices(new[] { new PrtgDeviceRow { Objid = 1, Name = "SRV-OUTAGE", Ip = "192.168.1.123" } }, now);
        prtgStore.UpsertSensors(new[]
        {
            new PrtgSensorRow { Objid = 2001, DeviceObjid = 1, Name = "Ping", SensorType = "Ping", Status = "Down", Category = PrtgSensorCategories.Availability }
        }, now);
        prtgStore.AppendStateChanges(new[]
        {
            new PrtgStateChangeRow { SensorObjid = 2001, ChangedAt = day.Date.AddHours(22).AddMinutes(30), Status = "Down" }
        });
        MapDeviceToHost(day, 1, host);

        var hostRecordStore = _backend.RecordStore(new HostKey { HostId = host.HostId, HostName = host.HostName });
        hostRecordStore.Append(new DailyAnalysisRecord
        {
            LogSource = AnalysisLogSource.Netiq,
            Date = day, HostId = host.HostId, Host = host.HostName, RiskLevel = RiskLevels.Low,
            TopIssues = new List<LogIssueSignature>
            {
                new() { LogName = "System", Source = "Microsoft-Windows-Kernel-Power", EventId = 41, Count = 1 }
            }
        });

        var (ctx, console, _, registry) = CreateContext();
        await PrtgDailyPipeline.RunAsync(
            ctx, _backend, hostStore,
            new[] { day }, Task.CompletedTask, hostIds: null, guard: null);

        var sig = Assert.Single(registry.For(host.HostId, day), f => f.EventKey == PrtgEventKey("down", 2001));
        Assert.Equal(PrtgSensorCategories.Availability, sig.PrtgSensorCategory);

        var record = Assert.Single(hostRecordStore.ReadRecent(day, 1));
        Assert.Equal(CorrelationPatternIds.PrtgOutageCorroborated, Assert.Single(record.CorrelationAlertRefs).PatternId);
        Assert.StartsWith("【關機與監測異常同日訊號】", Assert.Single(record.CorrelationAlerts));
        Assert.Contains(console.Lines, l => l.Contains($"PRTG 規則評估完成（{day:yyyy-MM-dd}）") && l.Contains("跨來源佐證（補追加階段）1 筆"));
    }

    /// <summary>
    /// 關聯抑制（TargetType=Correlation）在 PRTG 路徑發佈時一併算進登錄簿：
    /// 佐證模式被抑制時只進已抑制清單、不進關聯告警、不計入執行輸出。
    /// </summary>
    [Fact]
    public async Task 佐證模式被關聯抑制時登錄簿帶出集合且補追加只進已抑制清單()
    {
        EnableConservativePrtgWithDefaultWhitelist();

        var day = DateTime.Today.AddDays(-1);
        var hostStore = new HostStore(_backend.Blob("hosts"));
        var host = hostStore.Upsert(new WebHost { Source = "netiq", HostName = "SRV-OUTAGE2", Active = true, IpAddress = "192.168.1.124" });

        var prtgStore = _backend.PrtgStore();
        var now = DateTime.Now;
        prtgStore.UpsertDevices(new[] { new PrtgDeviceRow { Objid = 1, Name = "SRV-OUTAGE2", Ip = "192.168.1.124" } }, now);
        prtgStore.UpsertSensors(new[]
        {
            new PrtgSensorRow { Objid = 2001, DeviceObjid = 1, Name = "Ping", SensorType = "Ping", Status = "Down", Category = PrtgSensorCategories.Availability }
        }, now);
        prtgStore.AppendStateChanges(new[]
        {
            new PrtgStateChangeRow { SensorObjid = 2001, ChangedAt = day.Date.AddHours(22).AddMinutes(30), Status = "Down" }
        });
        MapDeviceToHost(day, 1, host);

        var hostRecordStore = _backend.RecordStore(new HostKey { HostId = host.HostId, HostName = host.HostName });
        hostRecordStore.Append(new DailyAnalysisRecord
        {
            LogSource = AnalysisLogSource.Netiq,
            Date = day, HostId = host.HostId, Host = host.HostName, RiskLevel = RiskLevels.Low,
            TopIssues = new List<LogIssueSignature>
            {
                new() { LogName = "System", Source = "Microsoft-Windows-Kernel-Power", EventId = 41, Count = 1 }
            }
        });

        new SuppressionStore(_backend.Blob("suppressions")).SaveAll(new List<RuleSuppression>
        {
            new()
            {
                TargetType = SuppressionTargetTypes.Correlation,
                CorrelationPatternId = CorrelationPatternIds.PrtgOutageCorroborated,
                Scope = SuppressionScopes.Site,
                Reason = "機房例行斷電演練"
            }
        });

        var (ctx, console, _, registry) = CreateContext();
        await PrtgDailyPipeline.RunAsync(
            ctx, _backend, hostStore,
            new[] { day }, Task.CompletedTask, hostIds: null, guard: null);

        Assert.Contains(CorrelationPatternIds.PrtgOutageCorroborated, registry.SuppressedPatternIdsFor(host.HostId, day));

        var record = Assert.Single(hostRecordStore.ReadRecent(day, 1));
        Assert.Empty(record.CorrelationAlerts);
        Assert.StartsWith("【關機與監測異常同日訊號】", Assert.Single(record.SuppressedCorrelationAlerts));
        Assert.Contains(console.Lines, l => l.Contains($"PRTG 規則評估完成（{day:yyyy-MM-dd}）") && l.Contains("跨來源佐證（補追加階段）0 筆"));
    }

    [Fact]
    public async Task 每日管線執行時輸出數值資料就緒度且與Compute計算結果一致()
    {
        new SystemSettingsStore(_backend.Blob("system_settings")).Update(s =>
        {
            s.PrtgEnabled = true;
            s.PrtgUrl = "https://127.0.0.1:1";
            s.PrtgAuthMode = PrtgAuthModes.Token;
            s.PrtgApiTokenEnc = CryptoHelper.Encrypt("token");
            s.PrtgTimeoutSeconds = 1;
        });

        var day = DateTime.Today.AddDays(-1);
        var hostStore = new HostStore(_backend.Blob("hosts"));
        var host = hostStore.Upsert(new WebHost { Source = "netiq", HostName = "SRV-READY", Active = true, IpAddress = "192.168.1.123" });

        var prtgStore = _backend.PrtgStore();
        var now = DateTime.Now;
        prtgStore.UpsertDevices(new[] { new PrtgDeviceRow { Objid = 1, Name = "SRV-READY", Ip = "192.168.1.123" } }, now);
        prtgStore.UpsertSensors(new[]
        {
            new PrtgSensorRow { Objid = 3001, DeviceObjid = 1, Name = "CPU", SensorType = "SNMP CPU Load", Status = "Up", Category = PrtgSensorCategories.Cpu }
        }, now);
        MapDeviceToHost(day, 1, host);

        var (ctx, console, _, _) = CreateContext();
        await PrtgDailyPipeline.RunAsync(ctx, _backend, hostStore, new[] { day }, Task.CompletedTask, hostIds: null, guard: null);

        var line = Assert.Single(console.Lines, l => l.Contains("數值資料就緒度（"));

        var assessment = new PrtgValueAssessment(prtgStore, new Dictionary<string, PrtgValueSemantic>());
        var deviceToHost = new Dictionary<long, long> { [1] = host.HostId };
        var evaluationHostIds = new HashSet<long> { host.HostId };
        var policySensorIds = new HashSet<long>();
        var expectedSummary = PrtgValueReadiness.Compute(assessment, deviceToHost, evaluationHostIds, policySensorIds, DateOnly.FromDateTime(day), CancellationToken.None);
        var expectedLine = PrtgValueReadiness.FormatLine(expectedSummary);

        Assert.Equal($"[PRTG] {expectedLine}", line);
    }

    [Fact]
    public async Task 啟用Memory規則且28個完整日可用下降時輸出記憶體使用趨勢評估且產生Finding()
    {
        new SystemSettingsStore(_backend.Blob("system_settings")).Update(s =>
        {
            s.PrtgEnabled = true;
            s.PrtgUrl = "https://127.0.0.1:1";
            s.PrtgAuthMode = PrtgAuthModes.Token;
            s.PrtgApiTokenEnc = CryptoHelper.Encrypt("token");
            s.PrtgTimeoutSeconds = 1;
        });

        var rules = KnownIssueSeed.CreateRules().ToList();
        var memRule = rules.Single(r => r.Id == "builtin-prtg-memory-used-trend");
        rules.Remove(memRule);
        rules.Add(memRule.CloneForSeedOverwrite(enabled: true));
        KnownIssueCatalog.Initialize(rules);

        var day = DateTime.Today.AddDays(-1);
        var hostStore = new HostStore(_backend.Blob("hosts"));
        var host = hostStore.Upsert(new WebHost { Source = "netiq", HostName = "SRV-MEM-TREND", Active = true, IpAddress = "192.168.1.124" });

        var prtgStore = _backend.PrtgStore();
        var now = DateTime.Now;
        const long deviceId = 10;
        const long sensorId = 4001;

        prtgStore.UpsertDevices(new[] { new PrtgDeviceRow { Objid = deviceId, Name = "SRV-MEM-TREND", Ip = "192.168.1.124" } }, now);
        prtgStore.UpsertSensors(new[]
        {
            new PrtgSensorRow
            {
                Objid = sensorId,
                DeviceObjid = deviceId,
                Name = "Memory",
                SensorType = "SNMP Memory",
                Status = "Up",
                Category = PrtgSensorCategories.Memory
            }
        }, now);

        var valueRows = new List<PrtgValueRow>();
        for (var d = 0; d < 28; d++)
        {
            var date = day.AddDays(-d);
            MapDeviceToHost(date, deviceId, host);
            var availPercent = 25.0 - (27 - d) * 0.5;
            for (var h = 0; h < 24; h++)
            {
                valueRows.Add(new PrtgValueRow
                {
                    SensorObjid = sensorId,
                    PeriodStart = date.Date.AddHours(h),
                    AvgValue = availPercent,
                    Coverage = 100,
                    Quality = PrtgDataQuality.Ok,
                    CreatedAt = now
                });
            }
        }
        prtgStore.UpsertValues(valueRows);

        var (ctx, console, _, registry) = CreateContext();
        await PrtgDailyPipeline.RunAsync(ctx, _backend, hostStore, new[] { day }, Task.CompletedTask, hostIds: null, guard: null);

        Assert.Contains(console.Lines, l => l.Contains("記憶體使用趨勢評估"));

        var findings = registry.For(host.HostId, day);
        var expectedEventKey = $"prtg:memory_used_trend:{sensorId}";
        Assert.Contains(findings, f => f.EventKey == expectedEventKey);
    }
    [Fact]
    public void ResolvePrtgDays_ScheduleFullPrtgEnabled_含待補日且順序由近到遠()
    {
        var today = new DateTime(2026, 10, 20);
        var retention = new RetentionOptions { RetentionDays = 180 };
        var request = new RunRequest { Trigger = "schedule", Scope = RunScope.Full };

        var d2 = today.AddDays(-2);
        var d4 = today.AddDays(-4);
        var recentRuns = new[]
        {
            new BatchRun
            {
                RunId = 1,
                StartedAt = today.AddDays(-1),
                Trigger = "schedule",
                FinishedAt = today.AddDays(-1).AddMinutes(30),
                PrtgDays = new List<PrtgDayStat>
                {
                    new(d4, BatchRun.PrtgOutcomePartial, 0, 0, false, 0, 0, 0, NeedsReevaluation: true),
                    new(d2, BatchRun.PrtgOutcomePartial, 0, 0, false, 0, 0, 0, NeedsReevaluation: true)
                }
            }
        };

        var resolved = AnalysisOrchestrator.ResolvePrtgDays(request, retention, today, recentRuns, prtgEnabled: true, firstMappedDate: null);

        Assert.Equal(new[] { today.AddDays(-1), d2, d4 }, resolved);
    }

    [Fact]
    public void ResolvePrtgDays_手動觸發_不含待補日()
    {
        var today = new DateTime(2026, 10, 20);
        var retention = new RetentionOptions { RetentionDays = 180 };
        var request = new RunRequest { Trigger = "manual:admin", Scope = RunScope.Full };

        var d2 = today.AddDays(-2);
        var recentRuns = new[]
        {
            new BatchRun
            {
                RunId = 1,
                StartedAt = today.AddDays(-1),
                PrtgDays = new List<PrtgDayStat>
                {
                    new(d2, BatchRun.PrtgOutcomePartial, 0, 0, false, 0, 0, 0, NeedsReevaluation: true)
                }
            }
        };

        var resolved = AnalysisOrchestrator.ResolvePrtgDays(request, retention, today, recentRuns, prtgEnabled: true, firstMappedDate: null);

        Assert.Equal(new[] { today.AddDays(-1) }, resolved);
        Assert.DoesNotContain(d2, resolved);
    }

    [Fact]
    public void ResolvePrtgDays_Prtg停用_不含待補日()
    {
        var today = new DateTime(2026, 10, 20);
        var retention = new RetentionOptions { RetentionDays = 180 };
        var request = new RunRequest { Trigger = "schedule", Scope = RunScope.Full };

        var d2 = today.AddDays(-2);
        var recentRuns = new[]
        {
            new BatchRun
            {
                RunId = 1,
                StartedAt = today.AddDays(-1),
                PrtgDays = new List<PrtgDayStat>
                {
                    new(d2, BatchRun.PrtgOutcomePartial, 0, 0, false, 0, 0, 0, NeedsReevaluation: true)
                }
            }
        };

        var resolved = AnalysisOrchestrator.ResolvePrtgDays(request, retention, today, recentRuns, prtgEnabled: false, firstMappedDate: null);

        Assert.Equal(new[] { today.AddDays(-1) }, resolved);
        Assert.DoesNotContain(d2, resolved);
    }

    [Fact]
    public void ResolvePrtgDays_RecentRuns為Null_不含待補日()
    {
        var today = new DateTime(2026, 10, 20);
        var retention = new RetentionOptions { RetentionDays = 180 };
        var request = new RunRequest { Trigger = "schedule", Scope = RunScope.Full };

        var resolved = AnalysisOrchestrator.ResolvePrtgDays(request, retention, today, recentRuns: null, prtgEnabled: true, firstMappedDate: null);

        Assert.Equal(new[] { today.AddDays(-1) }, resolved);
        // 讀不到執行紀錄時即使有首次對應日也不補：不能把讀取失敗當成整週停跑
        Assert.Equal(new[] { today.AddDays(-1) },
            AnalysisOrchestrator.ResolvePrtgDays(request, retention, today, recentRuns: null, prtgEnabled: true, firstMappedDate: today.AddDays(-30)));
    }

    [Fact]
    public async Task 取消情境下尚未評估的日子_NeedsReevaluation為True()
    {
        EnableConservativePrtgWithDefaultWhitelist();
        using var cancellation = new CancellationTokenSource();
        var (ctx, _, progress, _) = CreateContext(cancellation.Token);
        progress.OnReport = (phase, _, total) =>
        {
            if (phase == RunPhases.PrtgDateRange && total == 0) cancellation.Cancel();
        };
        var days = new[] { DateTime.Today.AddDays(-1), DateTime.Today.AddDays(-2) };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PrtgDailyPipeline.RunAsync(ctx, _backend,
            new HostStore(_backend.Blob("hosts")), days, Task.CompletedTask, hostIds: null));
        ctx.RunRecorder.Finish(1);
        var run = new BatchRunStore(_backend.LogStore("batch_runs"), _backend.LogStore("batch_run_logs"))
            .GetRun(ctx.RunRecorder.RunId)!;
        Assert.NotNull(run.PrtgDays);
        Assert.Equal(2, run.PrtgDays!.Count);
        Assert.All(run.PrtgDays, stat =>
        {
            Assert.True(stat.NeedsReevaluation);
        });
    }

    [Fact]
    public async Task 逐日評估完但發佈前被取消_已進入評估的日子仍標NeedsReevaluation()
    {
        // 第一段逐日評估在最後一天回報進度時觸發取消：兩天都已進入 dayStates（評估過），
        // 但第二段發佈與 MarkEvaluated 還沒做——這兩天必須標記需要重評，不能被當成完成。
        EnableConservativePrtgWithDefaultWhitelist();
        using var cancellation = new CancellationTokenSource();
        var (ctx, _, progress, _) = CreateContext(cancellation.Token);
        var days = new[] { DateTime.Today.AddDays(-1), DateTime.Today.AddDays(-2) };
        progress.OnReport = (phase, _, total) =>
        {
            if (phase == RunPhases.PrtgDateRange && total == days.Length) cancellation.Cancel();
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PrtgDailyPipeline.RunAsync(ctx, _backend,
            new HostStore(_backend.Blob("hosts")), days, Task.CompletedTask, hostIds: null));
        ctx.RunRecorder.Finish(1);
        var run = new BatchRunStore(_backend.LogStore("batch_runs"), _backend.LogStore("batch_run_logs"))
            .GetRun(ctx.RunRecorder.RunId)!;
        Assert.NotNull(run.PrtgDays);
        Assert.Equal(2, run.PrtgDays!.Count);
        // 兩天都走 dayStates 路徑（不是「尚未進入評估」的補列），原因欄不是中斷補列的文字
        Assert.All(run.PrtgDays, stat => Assert.DoesNotContain("未完成評估", stat.Note ?? string.Empty));
        Assert.All(run.PrtgDays, stat => Assert.True(stat.NeedsReevaluation));
    }

    // ---- 趨勢評估失敗一律標 Partial ----

    private static KnownIssueRule TrendRule(string ruleCode, string category, PrtgTrendThresholds? trend, PrtgDiskTrendThresholds? disk) => new()
    {
        Id = "t-trend-" + ruleCode, Platform = "prtg", PrtgRuleCode = ruleCode, PrtgThreshold = 0,
        PrtgTrendThresholds = trend, PrtgDiskTrendThresholds = disk, PrtgSensorCategory = category,
        Enabled = true, Severity = IssueSeverity.Medium, ElevatesDayRisk = false, Description = "trend fixture"
    };

    /// <summary>四類趨勢規則（磁碟／記憶體／CPU／Ping）各自的規則、sensor 類型與標籤。</summary>
    private static readonly (string Code, string Category, string SensorType, string Label)[] TrendKinds =
    [
        (PrtgRuleEvaluator.RuleDiskFreeTrend, PrtgSensorCategories.Disk, "SNMP Disk Free", "磁碟"),
        (PrtgRuleEvaluator.RuleMemoryUsedTrend, PrtgSensorCategories.Memory, "SNMP Memory", "記憶體使用"),
        (PrtgRuleEvaluator.RuleCpuLoadTrend, PrtgSensorCategories.Cpu, "SNMP CPU Load", "CPU 負載"),
        (PrtgRuleEvaluator.RulePingLatencyTrend, PrtgSensorCategories.Availability, "Ping", "Ping 延遲"),
    ];

    private static KnownIssueRule TrendRuleOf((string Code, string Category, string SensorType, string Label) kind, bool invalid)
    {
        if (kind.Code == PrtgRuleEvaluator.RuleDiskFreeTrend)
        {
            var disk = PrtgDiskTrendThresholds.Provisional;
            // 最少有效日大於觀察窗：AssessPage 擲 ArgumentOutOfRangeException
            return TrendRule(kind.Code, kind.Category, null, invalid ? disk with { MinimumValidDays = disk.RecentWindowDays + 5 } : disk);
        }
        var trend = PrtgTrendThresholds.ProvisionalFor(kind.Code);
        return TrendRule(kind.Code, kind.Category, invalid ? trend with { MinimumValidDays = trend.WindowDays + 5 } : trend, null);
    }

    private async Task<(BatchRun Run, PrtgDayStat Day)> RunTrendScenarioAsync(
        IReadOnlyList<(string Code, string Category, string SensorType, string Label)> enabledKinds,
        IReadOnlyCollection<string> failingCodes, bool withSensors)
    {
        EnableConservativePrtgWithDefaultWhitelist();
        var rules = KnownIssueSeed.CreateRules().Where(r => !TrendKinds.Any(k => k.Code == r.PrtgRuleCode)).ToList();
        rules.AddRange(enabledKinds.Select(k => TrendRuleOf(k, failingCodes.Contains(k.Code))));
        KnownIssueCatalog.Initialize(rules);

        var day = DateTime.Today.AddDays(-1);
        var hostStore = new HostStore(_backend.Blob("hosts"));
        var host = hostStore.Upsert(new WebHost { Source = "netiq", HostName = "SRV-TREND", Active = true, IpAddress = "192.168.60.1" });
        var prtgStore = _backend.PrtgStore();
        prtgStore.UpsertDevices([new PrtgDeviceRow { Objid = 601, Name = "SRV-TREND", Ip = "192.168.60.1" }], DateTime.Now);
        if (withSensors)
        {
            prtgStore.UpsertSensors(TrendKinds.Select((k, i) => new PrtgSensorRow
            { Objid = 6010 + i, DeviceObjid = 601, Name = k.Label, SensorType = k.SensorType, Status = "Up" }).ToArray(), DateTime.Now);
        }
        MapDeviceToHost(day, 601, host);
        SeedNetiqParent(host, day);
        var (ctx, _, _, _) = CreateContext();

        await PrtgDailyPipeline.RunAsync(ctx, _backend, hostStore, new[] { day }, Task.CompletedTask, hostIds: null, guard: null);

        ctx.RunRecorder.Finish(1);
        var run = new BatchRunStore(_backend.LogStore("batch_runs"), _backend.LogStore("batch_run_logs"))
            .GetRun(ctx.RunRecorder.RunId)!;
        return (run, run.PrtgDays!.Single(s => s.Date.Date == day.Date));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task 任一類趨勢評估擲例外_整趟Partial且說明講出類別(int kindIndex)
    {
        var kind = TrendKinds[kindIndex];

        var (run, dayStat) = await RunTrendScenarioAsync([kind], [kind.Code], withSensors: true);

        Assert.Equal(BatchRun.PrtgOutcomePartial, run.PrtgOutcome);
        Assert.Equal(BatchRun.PrtgOutcomePartial, dayStat.Outcome);
        Assert.Contains($"{kind.Label}趨勢證據未完整；尚未完成風險判定。", dayStat.Note);
    }

    [Fact]
    public async Task 多類趨勢評估同時失敗_說明列出全部類別()
    {
        var (_, dayStat) = await RunTrendScenarioAsync(TrendKinds, TrendKinds.Select(k => k.Code).ToArray(), withSensors: true);

        Assert.Contains("磁碟、記憶體使用、CPU 負載、Ping 延遲趨勢證據未完整；尚未完成風險判定。", dayStat.Note);
    }

    [Fact]
    public async Task 趨勢評估沒有失敗_規則缺失或無候選sensor都不算失敗()
    {
        // 規則存在、門檻合法、有候選 sensor（數值不足只是原因，不是失敗）
        var (_, ok) = await RunTrendScenarioAsync(TrendKinds, [], withSensors: true);
        Assert.DoesNotContain("趨勢證據未完整", ok.Note ?? "");
    }

    [Fact]
    public async Task 趨勢規則門檻非法但沒有候選sensor_不算失敗()
    {
        var (_, noCandidates) = await RunTrendScenarioAsync(TrendKinds, TrendKinds.Select(k => k.Code).ToArray(), withSensors: false);
        Assert.DoesNotContain("趨勢證據未完整", noCandidates.Note ?? "");
    }

    [Fact]
    public async Task 趨勢規則不存在或停用_不算失敗()
    {
        var (_, none) = await RunTrendScenarioAsync([], [], withSensors: true);
        Assert.DoesNotContain("趨勢證據未完整", none.Note ?? "");
    }

    [Fact]
    public async Task 最新日整天unmatched時_數值就緒度與AssessPage走同一個退路()
    {
        EnableConservativePrtgWithDefaultWhitelist();
        var newest = DateTime.Today.AddDays(-1);
        var hostStore = new HostStore(_backend.Blob("hosts"));
        // 主機主檔暫時沒有 IP：管線重算最新日的對應會寫出一整天 unmatched
        var host = hostStore.Upsert(new WebHost { Source = "netiq", HostName = "SRV-VALUE-FALLBACK", Active = true, IpAddress = null });
        var prtgStore = _backend.PrtgStore();
        prtgStore.UpsertDevices([new PrtgDeviceRow { Objid = 93, Name = "dev-93", Ip = "192.168.9.93" }], DateTime.Now);
        prtgStore.UpsertSensors(
        [
            new PrtgSensorRow { Objid = 9301, DeviceObjid = 93, Name = "Ping", SensorType = "Ping", Status = "Down" },
            new PrtgSensorRow { Objid = 9302, DeviceObjid = 93, Name = "Disk", SensorType = "SNMP Disk Free", Status = "Up" }
        ], DateTime.Now);
        prtgStore.AppendStateChanges([new PrtgStateChangeRow { SensorObjid = 9301, ChangedAt = newest.Date.AddHours(2), Status = "Down" }]);
        MapDeviceToHost(newest.AddDays(-1), 93, host);
        SeedNetiqParent(host, newest);
        var (ctx, _, _, registry) = CreateContext();

        await PrtgDailyPipeline.RunAsync(ctx, _backend, hostStore, new[] { newest }, Task.CompletedTask, hostIds: null, guard: null);

        // 狀態型 finding 歸戶（既有行為），且最新日的對應確實全是 unmatched
        Assert.NotEmpty(registry.For(host.HostId, newest));
        Assert.DoesNotContain(prtgStore.GetHostMapForDate(newest), r => r.MapStatus == PrtgMapStatus.Ok);

        var assessment = new PrtgValueAssessment(prtgStore, new Dictionary<string, PrtgValueSemantic>());
        var day = DateOnly.FromDateTime(newest);
        var deviceToHost = assessment.DeviceToHostOn(day, day, new HashSet<long> { host.HostId });
        Assert.Equal(host.HostId, Assert.Single(deviceToHost).Value);

        var sensor = new PrtgValueSensor(9302, 93, host.HostId, "Disk", "SNMP Disk Free", PrtgSensorCategories.Disk);
        var row = Assert.Single(assessment.AssessPage([sensor], day, 1, 1));
        Assert.NotEqual(PrtgValueReason.MappingInvalid, row.Reason);
    }
}
