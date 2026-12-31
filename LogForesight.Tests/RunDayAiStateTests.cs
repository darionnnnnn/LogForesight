using System.Reflection;
using LogForesight.Core.Models;
using LogForesight.Core.Persistence;
using LogForesight.Core.Persistence.Sql;
using LogForesight.Core.Service;
using LogForesight.Web.Models;
using LogForesight.Web.Models.Dto;
using LogForesight.Web.Repositories;
using LogForesight.Web.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 執行總表主機列的 AI 狀態、處理進度、警告原因與 PRTG 逐日說明，以及五個 DTO 的 AI 狀態一致。
/// </summary>
public sealed class RunDayAiStateTests : IDisposable
{
    private readonly EfSqliteFixture _fx = new();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lf-dayai-" + Guid.NewGuid().ToString("N"));
    private readonly StorageBackend _backend;
    private readonly FakeHostStore _hosts = new();
    private readonly HostDayWorkflowStore _workflows;
    private readonly EfAnalysisRecordStore _records;
    private static readonly DateTime Day = DateTime.Today.AddDays(-1);

    public RunDayAiStateTests()
    {
        Directory.CreateDirectory(_dir);
        _backend = new StorageBackend(new StorageSettings
        {
            Type = "Sqlite", ConnectionString = $"Data Source={Path.Combine(_dir, "wf.db")};Pooling=False"
        }, _dir);
        _workflows = new HostDayWorkflowStore(_backend);
        _records = new EfAnalysisRecordStore(_fx.NewContext, "test");
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _fx.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
        GC.SuppressFinalize(this);
    }

    private BatchRunStore Runs() => new(_fx.LogStore("runs"), _fx.LogStore("run_logs"));

    private RunMonitorService Service(IAnalysisRecordQuery? records = null) => new(
        Runs(), _hosts, records ?? _records, new FakeUserStore(), new ScheduleOptionsStore(_fx.Blob("schedule_options")),
        new UserDisplayNameService(new FakeSystemSettingsStore()),
        workflow: new HostDayWorkflowService(_workflows), backend: _backend);

    private WebHost Host(string name, string source = "netiq") => _hosts.Upsert(new WebHost { HostName = name, Source = source });

    private void Seed(WebHost host, string risk, bool analyzed = false, bool pending = false, int degraded = 0,
        string headline = "磁碟錯誤偏多", bool pruned = false, DateTime? date = null)
    {
        var day = (date ?? Day).Date;
        _records.Append(new DailyAnalysisRecord
        {
            HostId = host.HostId, Host = host.HostName, Date = day, RiskLevel = risk, Headline = headline,
            AiAnalyzed = analyzed, TopIssues = new List<LogIssueSignature> { TestData.Issue("disk", 153) }
        });
        using var ctx = _fx.NewContext();
        ctx.DailyRecords.Where(r => r.HostId == host.HostId && r.RecordDate == day)
            .ExecuteUpdate(s => s.SetProperty(r => r.AiAnalyzed, analyzed).SetProperty(r => r.AiPending, pending)
                .SetProperty(r => r.AiDegradedAttempts, degraded).SetProperty(r => r.DetailPruned, pruned)
                .SetProperty(r => r.Headline, headline));
    }

    /// <summary>每一步都做完或不需要做的工作流，再由各案例改其中一步。</summary>
    private void Workflow(WebHost host, Action<HostDayWorkflowState>? change = null) => _workflows.Update(host.HostId, Day, s =>
    {
        s.Parent = WorkflowLegState.Succeeded; s.Prtg = WorkflowLegState.Disabled; s.Ai = WorkflowLegState.Disabled;
        s.CasePlanClosed = true; s.MailPlanClosed = true;
        change?.Invoke(s);
    });

    private RunDayHostStatusDto Row(WebHost host) =>
        Assert.Single(Service().AllDayRows(Day), r => r.HostName == host.HostName);

    /// <summary>不排序（只讀當頁）與以處理進度排序（讀全部）兩條路徑都要給同一個結果。</summary>
    private RunDayHostStatusDto[] BothPaths(WebHost host) => new[]
    {
        Row(host),
        Assert.Single(Service().GetDayDetailPage(Day, 1, 200, "workflowComplete", "asc").Items, r => r.HostName == host.HostName)
    };

    private static void SendMail(HostDayWorkflowState s, string[] delivered, string[] failed)
    {
        s.MailRequiredLanes = ["urgent"];
        s.MailIntents = ["urgent:a"];
        s.MailExpectedPartsByIntent = new(StringComparer.Ordinal) { ["urgent:a"] = ["p1", "p2"] };
        s.MailDeliveredPartsByIntent = new(StringComparer.Ordinal) { ["urgent:a"] = delivered };
        s.MailFailedPartsByIntent = new(StringComparer.Ordinal) { ["urgent:a"] = failed };
        s.MailDeliveredParts = delivered;
        s.MailFailedParts = failed;
    }

    // ── AI 狀態與整體判斷 ─────────────────────────

    [Theory]
    // 風險、已分析、待補、格式異常次數、標題、工作流 AI → aiState、做完沒、整體
    [InlineData("低", false, true, 0, "標題", WorkflowLegState.Waiting, "pending", false, "pending")]
    [InlineData("低", false, false, 0, "今日狀況正常", WorkflowLegState.Waiting, "not-needed", true, "complete")]
    [InlineData("中", false, true, 0, "標題", WorkflowLegState.Waiting, "pending", false, "pending")]
    [InlineData("高", true, false, 3, "標題", WorkflowLegState.Succeeded, "abandoned", true, "partial")]
    [InlineData("中", false, true, 2, "標題", WorkflowLegState.Waiting, "retry", false, "pending")]
    [InlineData("低", true, false, 0, "", WorkflowLegState.Succeeded, "not-needed", true, "complete")]
    [InlineData("高", true, false, 0, "", WorkflowLegState.Succeeded, "none", true, "complete")]
    [InlineData("高", true, false, 0, "AI 補完的摘要", WorkflowLegState.Succeeded, "done", true, "complete")]
    [InlineData("中", false, true, 0, "標題", WorkflowLegState.Failed, "pending", false, "pending")]
    public void AI步驟依分析紀錄推導(string risk, bool analyzed, bool pending, int degraded, string headline,
        WorkflowLegState leg, string aiState, bool complete, string outcome)
    {
        var host = Host("10.9.0.1");
        Seed(host, risk, analyzed, pending, degraded, headline);
        Workflow(host, s => s.Ai = leg);

        foreach (var row in BothPaths(host))
        {
            Assert.Equal(aiState, row.AiState);
            Assert.Equal(degraded, row.AiDegradedAttempts);
            Assert.Equal(leg.ToString().ToLowerInvariant(), row.AiWorkflowState);
            Assert.Equal(complete, row.WorkflowComplete);
            Assert.Equal(outcome, row.WorkflowOutcome);
        }
        // 推導只在讀取時做，不寫回工作流
        Assert.Equal(leg, _workflows.Get(host.HostId, Day)!.Ai);
    }

    [Fact]
    public void 沒有分析紀錄時由工作流反推_兩者都沒有則為空_本機旗標依來源()
    {
        var workflowOnly = Host("10.9.0.2");
        Workflow(workflowOnly, s => s.Ai = WorkflowLegState.Failed);
        var nothing = Host("10.9.0.3");
        var local = Host("SITE-LOCAL", "local");
        Seed(local, "中", pending: true);

        Assert.Equal("pending", Row(workflowOnly).AiState);
        Assert.Equal("pending", Row(workflowOnly).WorkflowOutcome);
        Assert.Null(Row(nothing).AiState);
        Assert.False(Row(nothing).IsLocal);
        Assert.True(Row(local).IsLocal);
        Assert.Equal("pending", Row(local).AiState);   // 有紀錄、沒有工作流也給狀態
        Assert.Null(Row(local).WorkflowOutcome);
    }

    public static TheoryData<string, string> Problems => new()
    {
        { "分析部分失敗", "partial" }, { "分析失敗", "failed" },
        { "分析等待", "pending" }, { "分析執行中", "pending" }, { "分析延後", "pending" }, { "分析逾期", "pending" },
        { "PRTG部分失敗", "partial" }, { "PRTG失敗", "partial" },
        { "PRTG等待", "pending" }, { "PRTG延後", "pending" }, { "PRTG執行中", "pending" }, { "PRTG逾期", "pending" },
        { "案件部分失敗", "partial" }, { "案件失敗", "partial" }, { "案件等待", "pending" },
        { "案件執行中", "pending" }, { "案件延後", "pending" }, { "案件逾期", "pending" },
        { "郵件部分寄出", "partial" }, { "郵件寄送失敗", "partial" }, { "郵件待寄", "pending" },
        { "資料內容無效", "partial" }, { "主機識別無效", "partial" }, { "內容過大", "partial" },
        { "內容過大而PRTG失敗", "partial" },
        // 系統排隊恢復本身只是等，其他步驟的失敗仍要看得到
        { "排隊恢復", "pending" }, { "排隊恢復而PRTG失敗", "partial" }
    };

    private static Action<HostDayWorkflowState> Apply(string name) => s =>
    {
        void Waiting(string reason) { s.RecoveryWaitingRecordId = 9; s.RecoveryWaitingWriteRevision = 1; s.RecoveryWaitingReason = reason; }
        switch (name)
        {
            case "分析部分失敗": s.Parent = WorkflowLegState.Degraded; break;
            case "分析失敗": s.Parent = WorkflowLegState.Failed; break;
            case "分析等待": s.Parent = WorkflowLegState.Waiting; break;
            case "分析執行中": s.Parent = WorkflowLegState.Running; break;
            case "分析延後": s.Parent = WorkflowLegState.Deferred; break;
            case "分析逾期": s.Parent = WorkflowLegState.Overdue; break;
            case "PRTG部分失敗": s.Prtg = WorkflowLegState.Degraded; break;
            case "PRTG失敗": s.Prtg = WorkflowLegState.Failed; break;
            case "PRTG等待": s.Prtg = WorkflowLegState.Waiting; break;
            case "PRTG延後": s.Prtg = WorkflowLegState.Deferred; break;
            case "PRTG執行中": s.Prtg = WorkflowLegState.Running; break;
            case "PRTG逾期": s.Prtg = WorkflowLegState.Overdue; break;
            case "案件部分失敗": s.CaseState = WorkflowLegState.Degraded; break;
            case "案件失敗": s.CaseState = WorkflowLegState.Failed; break;
            case "案件等待": s.CasePlanClosed = false; break;
            case "案件執行中": s.CasePlanClosed = false; s.CaseState = WorkflowLegState.Running; break;
            case "案件延後": s.CasePlanClosed = false; s.CaseState = WorkflowLegState.Deferred; break;
            case "案件逾期": s.CasePlanClosed = false; s.CaseState = WorkflowLegState.Overdue; break;
            case "郵件部分寄出": SendMail(s, ["p2"], ["p1"]); break;
            case "郵件寄送失敗": SendMail(s, [], ["p1", "p2"]); break;
            case "郵件待寄": SendMail(s, [], []); break;
            case "資料內容無效": Waiting("recovery-payload-invalid"); break;
            case "主機識別無效": Waiting("recovery-host-id-invalid"); break;
            case "內容過大": Waiting("recovery-payload-over-limit"); break;
            case "內容過大而PRTG失敗": Waiting("recovery-payload-over-limit"); s.Prtg = WorkflowLegState.Failed; break;
            case "排隊恢復": Waiting("recovery-queued"); break;
            case "排隊恢復而PRTG失敗": Waiting("recovery-queued"); s.Prtg = WorkflowLegState.Failed; break;
            default: throw new ArgumentOutOfRangeException(nameof(name), name, null);
        }
    };

    [Theory]
    [MemberData(nameof(Problems))]
    public void 有問題的步驟整體一定是部分失敗或失敗_只在等的是待補(string name, string outcome)
    {
        var host = Host("10.9.0.4");
        Workflow(host, Apply(name));

        foreach (var row in BothPaths(host)) Assert.Equal(outcome, row.WorkflowOutcome);
    }

    [Theory]
    [InlineData("郵件寄送失敗", "failed")]
    [InlineData("郵件部分寄出", "partial")]
    [InlineData("郵件待寄", "pending")]
    public void 郵件狀態分得出一封都沒寄到(string name, string expected)
    {
        var host = Host("10.9.0.5");
        Workflow(host, Apply(name));

        Assert.Equal(expected, Row(host).MailWorkflowState);
    }

    [Fact]
    public void 依處理進度排序_沒有紀錄最前_接著有問題_待補_完成()
    {
        string[] names = ["完成", "分析等待", "郵件寄送失敗", "PRTG等待", "資料內容無效", "無紀錄", "分析失敗", "完成", "內容過大"];
        for (var i = 0; i < names.Length; i++)
        {
            var host = Host($"10.9.1.{i}");
            if (names[i] == "無紀錄") continue;
            Workflow(host, names[i] == "完成" ? null : Apply(names[i]));
        }

        var rows = Service().GetDayDetailPage(Day, 1, 200, "workflowComplete", "asc").Items;

        Assert.Equal(new string?[] { null, "partial", "partial", "failed", "partial", "pending", "pending", "complete", "complete" },
            rows.Select(r => r.WorkflowOutcome));
    }

    public class CountingProxy : DispatchProxy
    {
        public IAnalysisRecordQuery Target = null!;
        public List<string> Calls = new();

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            Calls.Add(method!.Name);
            return method.Invoke(Target, args);
        }
    }

    [Theory]
    [InlineData("hostName")]
    [InlineData("workflowComplete")]
    public void 一頁主機的風險與AI欄位只查一次_不隨主機數成長(string sort)
    {
        var proxy = DispatchProxy.Create<IAnalysisRecordQuery, CountingProxy>();
        var counting = (CountingProxy)proxy;
        counting.Target = _records;

        List<string> Measure(int from, int to)
        {
            for (var i = from; i < to; i++) Seed(Host($"10.9.2.{i}"), "中", pending: true);
            counting.Calls.Clear();
            var page = Service(proxy).GetDayDetailPage(Day, 1, 200, sort, "asc");
            Assert.Equal(to, page.Items.Count(r => r.AiState == "pending"));
            return counting.Calls.ToList();
        }

        var few = Measure(0, 20);
        var many = Measure(20, 200);

        Assert.Equal(few, many);
        Assert.Single(many, name => name == nameof(IAnalysisRecordQuery.QueryDayStatusLightweight));
    }

    // ── 第一步與狀態欄一致 ─────────────────────────

    private void SeedPrtgOnly(WebHost host)
    {
        var rule = KnownIssueSeed.CreateRules().Single(r => r.Id == "builtin-prtg-down-availability");
        var finding = PrtgFindingMapper.ToSignature(new PrtgFinding(10, 2001, "down", "Ping down", 90, rule), Day);
        Assert.True(_records.AppendPrtgOnlyIfAbsent(host.HostId, host.HostName, Day, [finding], aiConfigured: false));
    }

    private void Attempt(WebHost host, string status)
    {
        // 回執要指向一趟真的執行，RunId 為 0 的回執會被判成不可信
        var runId = Runs().StartRun(new BatchRun { HostName = host.HostName, StartedAt = Day.AddDays(1).AddHours(1) });
        NetiqSourceAttempt.RecordBatch(_backend, new[] { host.HostId }, Day, runId, status);
    }

    [Theory]
    [InlineData(NetiqAttemptStatus.Failed, "failed", "failed", "failed")]
    [InlineData(null, "none", "disabled", "complete")]
    [InlineData(NetiqAttemptStatus.Success, "warning", "disabled", "complete")]
    [InlineData(NetiqAttemptStatus.EmptyOnce, "recheck", "disabled", "complete")]
    public void 只有PRTG資料的主機日第一步跟著狀態欄(string? attempt, string status, string step, string outcome)
    {
        var host = Host("10.9.5.1");
        SeedPrtgOnly(host);
        Workflow(host);   // 恢復時 PRTG 紀錄也會把第一步寫成成功
        if (attempt != null) Attempt(host, attempt);

        foreach (var row in BothPaths(host))
        {
            Assert.Equal(status, row.Status);
            Assert.Equal(step, row.ParentWorkflowState);
            Assert.Equal(outcome, row.WorkflowOutcome);
        }
        // 只改回給畫面的值，工作流不動
        Assert.Equal(WorkflowLegState.Succeeded, _workflows.Get(host.HostId, Day)!.Parent);
    }

    [Fact]
    public void 只有PRTG資料而第一步真的還沒做完時照工作流寫()
    {
        var waiting = Host("10.9.5.6");
        SeedPrtgOnly(waiting);
        Workflow(waiting);
        new HostDayWorkflowService(_workflows).ParentDeleted(waiting.HostId, Day);
        var failed = Host("10.9.5.7");
        SeedPrtgOnly(failed);
        Workflow(failed);
        new HostDayWorkflowService(_workflows).ParentFailed(failed.HostId, failed.HostName, Day, runId: null);

        foreach (var (host, step) in new[] { (waiting, "waiting"), (failed, "failed") })
            foreach (var row in BothPaths(host))
                Assert.Equal(("none", step), (row.Status, row.ParentWorkflowState));
    }

    [Fact]
    public void 取數失敗而工作流重設為待補時第一步仍是失敗_排序歸在有問題()
    {
        var waiting = Host("10.9.5.2");
        var done = Host("10.9.5.3");
        var failed = Host("10.9.5.4");
        var workflow = new HostDayWorkflowService(_workflows);
        workflow.ParentFailed(failed.HostId, failed.HostName, Day, runId: null);
        workflow.ParentDeleted(failed.HostId, Day);   // 沒有分析紀錄的工作流被孤兒清掃重設
        Attempt(failed, NetiqAttemptStatus.Failed);
        Workflow(waiting, Apply("分析等待"));
        Workflow(done);

        foreach (var row in BothPaths(failed))
            Assert.Equal(("failed", "failed", "failed"), (row.Status, row.ParentWorkflowState, row.WorkflowOutcome));
        var sorted = Service().GetDayDetailPage(Day, 1, 200, "workflowComplete", "asc").Items;
        Assert.Equal(new[] { failed.HostName, waiting.HostName, done.HostName }, sorted.Select(r => r.HostName));
        Assert.Equal(WorkflowLegState.Waiting, _workflows.Get(failed.HostId, Day)!.Parent);
    }

    [Fact]
    public void 有日誌分析的成功主機與本機主機第一步照工作流()
    {
        var analyzed = Host("10.9.5.5");
        Seed(analyzed, "低");
        Workflow(analyzed);
        Attempt(analyzed, NetiqAttemptStatus.Success);
        var localFailed = Host("SITE-FAILED", "local");
        SeedPrtgOnly(localFailed);
        Workflow(localFailed);
        Run(localFailed.HostName, localPhase: RunPhaseOutcomes.Failed);
        var localIdle = Host("SITE-IDLE", "local");
        SeedPrtgOnly(localIdle);
        Workflow(localIdle);

        foreach (var (host, status) in new[] { (analyzed, "success"), (localFailed, "failed"), (localIdle, "none") })
            foreach (var row in BothPaths(host))
                Assert.Equal((status, "succeeded", "complete"), (row.Status, row.ParentWorkflowState, row.WorkflowOutcome));
    }

    // ── 警告的原因 ─────────────────────────

    private void Run(string host, int warn = 0, int localFailed = 0, string? localPhase = null)
    {
        var runs = Runs();
        var started = Day.AddDays(1).AddHours(1);
        var id = runs.StartRun(new BatchRun { HostName = host, StartedAt = started });
        runs.FinishRun(new BatchRun
        {
            RunId = id, HostName = host, StartedAt = started, FinishedAt = started.AddMinutes(1),
            ExitCode = 0, WarnCount = warn, LocalDaysFailed = localFailed,
            Phases = localPhase == null ? null : [new RunPhaseRecord(RunTimingPhases.Local, started) { FinishedAt = started.AddMinutes(1), Outcome = localPhase }]
        });
    }

    [Fact]
    public void NetIQ的每一種警告都寫出原因()
    {
        var finished = Host("10.9.3.1");
        var partial = Host("10.9.3.2");
        var noRecord = Host("10.9.3.3");
        var unknown = Host("10.9.3.4");
        var ok = Host("10.9.3.5");
        var runs = Runs();
        var runId = runs.StartRun(new BatchRun { HostName = "SITE", StartedAt = Day.AddDays(1).AddHours(1) });
        runs.FinishRun(new BatchRun { RunId = runId, HostName = "SITE", StartedAt = Day.AddDays(1).AddHours(1), FinishedAt = Day.AddDays(1).AddHours(2), ExitCode = 0 });
        NetiqSourceAttempt.RecordBatch(_backend, new[] { finished.HostId }, Day, runId, NetiqAttemptStatus.Running);
        NetiqSourceAttempt.RecordBatch(_backend, new[] { partial.HostId }, Day, runId, NetiqAttemptStatus.Partial);
        NetiqSourceAttempt.RecordBatch(_backend, new[] { noRecord.HostId }, Day, runId, NetiqAttemptStatus.Success);
        NetiqSourceAttempt.RecordBatch(_backend, new[] { unknown.HostId }, Day, 0, NetiqAttemptStatus.Running);
        Seed(ok, "低");
        NetiqSourceAttempt.RecordBatch(_backend, new[] { ok.HostId }, Day, runId, NetiqAttemptStatus.Success);

        var rows = Service().AllDayRows(Day).ToDictionary(r => r.HostName, r => (r.Status, r.StatusNote));

        Assert.Equal(("warning", "執行已結束，這台沒有留下結果"), rows[finished.HostName]);
        Assert.Equal(("warning", "只取到部分資料"), rows[partial.HostName]);
        Assert.Equal(("warning", "取數成功，但沒有分析紀錄"), rows[noRecord.HostName]);
        Assert.Equal(("warning", "取數紀錄不完整，無法確認這天的結果"), rows[unknown.HostName]);
        Assert.Equal(("success", (string?)null), rows[ok.HostName]);
    }

    [Fact]
    public void 取數紀錄讀不出來時寫出原因()
    {
        var host = Host("10.9.3.9");
        using (var ctx = _backend.CreateContext())
        {
            ctx.LogLines.Add(new LogLineRow { LogKey = NetiqSourceAttempt.LogKey(Day, host.HostId), Line = "不是 JSON", CreatedAt = DateTime.Now });
            ctx.SaveChanges();
        }

        var row = Row(host);

        Assert.Equal(("warning", "取數紀錄讀不到，無法確認這天的結果"), (row.Status, row.StatusNote));
    }

    [Theory]
    [InlineData(RunPhaseOutcomes.Success, 1, 0, "warning", "本機分析有部分日子失敗")]
    [InlineData(RunPhaseOutcomes.Partial, 0, 0, "warning", "本機分析部分失敗")]
    [InlineData(null, 0, 1, "warning", "這次執行有警告，請看「檢視執行」")]
    [InlineData(RunPhaseOutcomes.Success, 0, 0, "success", null)]
    public void 本機的每一種警告都寫出原因(string? phase, int localFailed, int warn, string status, string? note)
    {
        var host = Host("SITE-REASON", "local");
        Run(host.HostName, warn: warn, localFailed: localFailed, localPhase: phase);

        var row = Row(host);

        Assert.Equal((status, note), (row.Status, row.StatusNote));
    }

    // ── PRTG 逐日說明 ─────────────────────────

    [Theory]
    [InlineData("數值由快照供應；沿用本日 09:00 的結構同步", null)]
    [InlineData("數值由快照供應；沿用 2026-12-29 的主機對應；沿用本日 09:00 的結構同步", "沿用 2026-12-29 的主機對應")]
    [InlineData("3 台待補（下一個窗口續補）", "3 台待補（下一個窗口續補）")]
    [InlineData(null, null)]
    public void 資料日列的PRTG說明拿掉例行句(string? stored, string? expected)
    {
        var runs = Runs();
        var run = new BatchRun { HostName = "SITE-PRTG", StartedAt = DateTime.Today.AddMinutes(1) };
        run.RunId = runs.StartRun(run);
        run.FinishedAt = run.StartedAt.AddMinutes(1);
        run.PrtgDays = [new PrtgDayStat(Day, BatchRun.PrtgOutcomeSuccess, 0, 0, true, 0, 0, 0, stored)];
        runs.FinishRun(run);

        var row = Assert.Single(Service().GetDaySummaries(1, 1, 30), s => s.Date == Day.ToString("yyyy-MM-dd"));

        Assert.Equal(expected, row.PrtgNote);
    }

    [Theory]
    [InlineData("數值由快照供應", null)]
    [InlineData("數值由快照供應；沿用本日 09:00 的結構同步", "沿用本日 09:00 的結構同步")]
    [InlineData("3 台待補（下一個窗口續補）", "3 台待補（下一個窗口續補）")]
    public void 執行詳情的PRTG逐日說明略過快照供應(string stored, string? expected)
    {
        var runs = Runs();
        var run = new BatchRun { HostName = "SITE-DETAIL", StartedAt = DateTime.Today.AddMinutes(1) };
        run.RunId = runs.StartRun(run);
        run.FinishedAt = run.StartedAt.AddMinutes(1);
        run.PrtgDays = [new PrtgDayStat(Day, BatchRun.PrtgOutcomeSuccess, 0, 0, true, 0, 0, 0, stored)];
        runs.FinishRun(run);

        var day = Assert.Single(Service().GetDetail(run.RunId).PrtgDays!);

        Assert.Equal(expected, day.Note);
    }

    // ── 五個 DTO 一致 ─────────────────────────

    [Theory]
    [InlineData("retry", "中", false, true, 1, "標題", false)]
    [InlineData("pending", "中", false, true, 0, "標題", false)]
    [InlineData("abandoned", "中", true, false, 3, "標題", false)]
    [InlineData("done", "中", true, false, 0, "標題", false)]
    [InlineData("not-needed", "低", false, false, 0, "標題", false)]
    [InlineData("none", "中", false, false, 0, "標題", false)]
    [InlineData("none", "高", true, false, 0, "", false)]        // 只有 PRTG 資料：清單會把空白標題換成最重的問題
    [InlineData("done", "高", true, false, 0, "標題", true)]     // 詳情已清除：已寫好的摘要仍算完成
    public void 清單詳情主機彙總儀表板與執行總表給同一個AI狀態(string expected, string risk, bool analyzed, bool pending,
        int degraded, string headline, bool pruned)
    {
        var host = Host("10.9.4.1");
        Seed(host, "中", date: Day.AddDays(-1));   // 儀表板主機排行只列有中高風險日的主機
        Seed(host, risk, analyzed, pending, degraded, headline, pruned);
        var visibility = new AlwaysVisibleService(_hosts);
        var repository = new RecordRepository(_records, _hosts, visibility, new FakeSystemSettingsService());
        var settings = new FakeSystemSettingsStore();
        var issueHandlings = new FakeIssueHandlingStore();
        var cases = new FakeIssueCaseStore();
        var aggregates = new EfIssueAggregateQuery(_fx.NewContext, _hosts);
        var list = new RecordListQueryService(
            repository, _hosts, new FakeUserStore(), new FakeHandlingStore(), issueHandlings, cases, settings,
            new FakeSystemSettingsService(), visibility, aggregates,
            new OccurrenceStatusResolver(_hosts, issueHandlings, cases, settings), new UserDisplayNameService(settings),
            new NextUnhandledSequenceCache(new DataVersionStamp()), new FixedIssueExclusionSource(IssueExclusion.None));
        var detail = new RecordDetailQueryService(
            repository, new NullReportReader(), _hosts, new FakeUserStore(), new FakeHostGroupStore(), visibility,
            issueHandlings, cases, new FakeNoiseMarkStore(), new FakeRuleStore(), FakeCurrentUser.WithCapabilities(),
            new FakeSystemSettingsStore(), new FixedIssueExclusionSource(IssueExclusion.None), new FakeIssueOwnerStore());
        var byName = new Dictionary<string, WebHost>(StringComparer.OrdinalIgnoreCase) { [host.HostName] = host };
        var byId = new Dictionary<long, WebHost> { [host.HostId] = host };
        var ids = new List<long> { host.HostId };
        var date = Day.ToString("yyyy-MM-dd");
        var levels = new List<string> { "高", "中", "低" };   // 清單預設不列低風險日

        Assert.Equal(expected, Assert.Single(list.Search(new RecordSearchRequest { HostIds = ids, RiskLevels = levels }).Items, i => i.Date == date).AiState);
        Assert.Equal(expected, Assert.Single(
            list.Search(new RecordSearchRequest { HostIds = ids, RiskLevels = levels, Statuses = ["open"] }).Items, i => i.Date == date).AiState);
        Assert.Equal(expected, detail.GetDetail(host.HostId, Day).AiState);
        Assert.Equal(expected, Assert.Single(list.SearchByHost(new RecordSearchRequest { HostIds = ids, RiskLevels = levels }).Items).AiState);
        Assert.Equal(expected, Assert.Single(RecordStatsBuilder.BuildHostRanking(
            _records.QueryLightweight(new RecordQueryFilter { From = Day.AddDays(-7), To = Day }), byName, IssueExclusion.None)).AiState);
        Assert.Equal(expected, Assert.Single(RecordStatsBuilder.BuildHostRanking(
            aggregates.AggregateByHost(IssueExclusion.None, Day.AddDays(-7), Day, ids, null, null, null, null, null, null), byId)).AiState);
        Assert.Equal(expected, Row(host).AiState);
    }
}
