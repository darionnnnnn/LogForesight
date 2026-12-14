using System.Text.Json;
using LogForesight.Core.Models;
using LogForesight.Core.Persistence;
using LogForesight.Core.Service;
using LogForesight.Web.Services;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 復原服務補回被重設的主機日（第 84 輪 A2）：父紀錄沒變、追蹤狀態卻在取數趟之外被重設成待補時，
/// 依已持久化的逐日評估結果把 PRTG 腿補成成功、案件意圖記為略過（<c>tracking_reset</c>）。
/// 全部經 <see cref="HostDayWorkflowRecoveryHostedService.RunSliceAsync"/> 走完整路徑。
/// </summary>
public sealed class PrtgTrackingBackfillRecoveryTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "lf-backfill-" + Guid.NewGuid().ToString("N"));
    private readonly StorageBackend _backend;
    private readonly HostDayWorkflowService _workflow;
    private readonly FakeSystemSettingsStore _settings = new();
    private readonly DateTime _today = DateTime.Today;
    private DateTime Day => _today.AddDays(-1);

    public PrtgTrackingBackfillRecoveryTests()
    {
        Directory.CreateDirectory(_directory);
        _backend = new StorageBackend(new StorageSettings
        {
            Type = "Sqlite",
            ConnectionString = $"Data Source={Path.Combine(_directory, "records.sqlite")};Pooling=False"
        }, _directory);
        _workflow = new HostDayWorkflowService(new HostDayWorkflowStore(_backend));
        _settings.Update(value => { value.RetentionDays = 10; value.PrtgEnabled = true; });
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_directory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private HostDayWorkflowRecoveryHostedService Service() => new(_backend.RecordStore(), _backend, _settings,
        new NoAi(), _workflow, new HostDayWorkflowRecoveryHostedService.RecoveryBudget(100, 2, 1, 0,
            TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(30)), NullAiRequestGate.Instance);

    private static LogIssueSignature Issue(int eventId) => new()
    {
        LogName = "System", Source = "Disk", EventId = eventId, EntryType = LogEntryType.Error, Count = 2
    };

    /// <summary>
    /// 站台帳本的形狀：父紀錄成功、`DecisionVersion` 2、PRTG 腿待補且沒有原因與嘗試時間、案件計畫未結。
    /// 以「先存一份舊指紋，再以目前紀錄還原」重現（與 AI 寫回改到父指紋後的還原同一條分支）。
    /// </summary>
    private DailyAnalysisRecord SeedReset(long hostId, AnalysisLogSource source = AnalysisLogSource.Netiq)
    {
        var record = new DailyAnalysisRecord
        {
            HostId = hostId, Host = "BF-" + hostId, Date = Day, RiskLevel = RiskLevels.Low, LogSource = source,
            LatestNetiqAttemptStatus = source == AnalysisLogSource.Netiq ? NetiqAttemptStatus.Success : null,
            LatestNetiqAttemptAtUtc = DateTime.UtcNow.AddHours(-5), AuditEventCount = 4, AiAnalyzed = false,
            TopIssues = [Issue(7), Issue(153)]
        };
        _backend.RecordStore(new HostKey { HostId = hostId, HostName = record.Host }).Append(record);
        var persisted = Assert.Single(_backend.RecordStore().QueryWorkflowRecoveryPage(Day, Day, 0, 50).Records,
            r => r.HostId == hostId);
        _workflow.ParentSucceeded(hostId, persisted.Host, Day, "run-0", 4, "fingerprint-before-ai-writeback",
            prtgEnabled: true, aiEnabled: false, parentRecordId: persisted.RecordId);
        _workflow.SetPrtg(hostId, Day, WorkflowLegState.Succeeded, evidenceReady: true);
        _workflow.RestoreFromRecord(persisted, aiEnabled: false);
        var state = _workflow.Get(hostId, Day)!;
        Assert.Equal(2, state.DecisionVersion);
        Assert.Equal(WorkflowLegState.Waiting, state.Prtg);
        Assert.Null(state.PrtgFailure);
        Assert.Null(state.PrtgAttemptAtUtc);
        Assert.False(state.CasePlanClosed);
        return persisted;
    }

    private void SeedDayStat(DateTime day, string outcome = BatchRun.PrtgOutcomeSuccess, bool needsReevaluation = false)
    {
        var store = new BatchRunStore(_backend.LogStore("batch_runs"), _backend.LogStore("batch_run_logs"));
        var run = new BatchRun
        {
            HostName = "test", StartedAt = day.AddDays(1).AddHours(1), FinishedAt = day.AddDays(1).AddHours(2),
            ExitCode = 0, PrtgDays = [new PrtgDayStat(day, outcome, 0, 0, true, 0, 0, 0, NeedsReevaluation: needsReevaluation)]
        };
        store.StartRun(run);
        store.FinishRun(run);
    }

    private DateTime QuietNow(long hostId, double minutes) => _workflow.Get(hostId, Day)!.UpdatedAt.AddMinutes(minutes);

    private Task<HostDayWorkflowRecoveryHostedService.RecoverySliceResult> RunSlice(DateTime localNow) =>
        Service().RunSliceAsync(CancellationToken.None, _today, localNow);

    private string Snapshot(long hostId) => JsonSerializer.Serialize(_workflow.Get(hostId, Day));

    // ── A2-1、A2-3 ──────────────────────────────────────────

    [Fact]
    public async Task 符合全部條件_一輪後PRTG腿成功案件腿完成且版本不變()
    {
        var record = SeedReset(8401);
        SeedDayStat(Day);

        var result = await RunSlice(QuietNow(8401, 31));

        Assert.Equal(1, result.BackfilledRows);
        var state = _workflow.Get(8401, Day)!;
        Assert.Equal(WorkflowLegState.Succeeded, state.Prtg);
        Assert.Equal(2, state.DecisionVersion);
        Assert.True(state.CasePlanClosed);
        Assert.True(state.CaseIsComplete);
        Assert.Equal(WorkflowLegState.Succeeded, state.CaseState);
        Assert.Equal(WorkflowLegState.Disabled, state.Ai);
        Assert.False(state.MailPlanClosed);   // 郵件腿不動，由郵件服務結案

        // A2-3：意圖＝目前紀錄的問題鍵，全部略過、原因 tracking_reset
        var expected = record.TopIssues.Select(IssueSignatureKey.For)
            .Select(HostDayWorkflowService.CaseIntentId).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        Assert.Equal(expected, state.CaseIntents.OrderBy(x => x, StringComparer.Ordinal));
        Assert.Equal(expected, state.CaseSkippedIntents.OrderBy(x => x, StringComparer.Ordinal));
        Assert.Empty(state.CaseDeliveredIntents);
        Assert.All(expected, intent => Assert.Equal(HostDayWorkflowService.TrackingResetReason, state.CaseDispositionReasons[intent]));

        // 郵件服務結案後整體完成
        _workflow.CloseMailPlan(8401, Day, _workflow.CaptureDeliveryVersion(8401, Day, record.RecordId)!, [], "no-recipients");
        Assert.True(_workflow.Get(8401, Day)!.IsComplete);
    }

    /// <summary>
    /// AI 已寫回的主機日（站台的 9 台）：重設後 AI 腿是待補，復原第一輪把它校正為成功（狀態不是現況、不補回），
    /// 帳本靜置 30 分鐘後的下一輪才補回；兩輪 `DecisionVersion` 都不變。
    /// </summary>
    [Fact]
    public async Task AI已分析的主機日_第一輪校正AI腿_靜置後下一輪補回()
    {
        var record = new DailyAnalysisRecord
        {
            HostId = 8402, Host = "BF-8402", Date = Day, RiskLevel = RiskLevels.Medium, LogSource = AnalysisLogSource.Netiq,
            LatestNetiqAttemptStatus = NetiqAttemptStatus.Success, LatestNetiqAttemptAtUtc = DateTime.UtcNow.AddHours(-5),
            AiAnalyzed = true, TopIssues = [Issue(7)]
        };
        _backend.RecordStore(new HostKey { HostId = 8402, HostName = record.Host }).Append(record);
        var persisted = Assert.Single(_backend.RecordStore().QueryWorkflowRecoveryPage(Day, Day, 0, 50).Records, r => r.HostId == 8402);
        _workflow.ParentSucceeded(8402, persisted.Host, Day, "run-0", 0, "fingerprint-before-ai-writeback",
            prtgEnabled: true, aiEnabled: true, parentRecordId: persisted.RecordId);
        _workflow.RestoreFromRecord(persisted, aiEnabled: true);
        SeedDayStat(Day);

        var first = await RunSlice(QuietNow(8402, 31));
        Assert.Equal(0, first.BackfilledRows);
        Assert.Equal(WorkflowLegState.Succeeded, _workflow.Get(8402, Day)!.Ai);
        Assert.Equal(WorkflowLegState.Waiting, _workflow.Get(8402, Day)!.Prtg);

        var second = await RunSlice(QuietNow(8402, 31));
        Assert.Equal(1, second.BackfilledRows);
        var state = _workflow.Get(8402, Day)!;
        Assert.Equal(WorkflowLegState.Succeeded, state.Prtg);
        Assert.Equal(WorkflowLegState.Succeeded, state.Ai);
        Assert.Equal(2, state.DecisionVersion);
        Assert.True(state.CaseIsComplete);
    }

    // ── A2-2：每個條件的反例 ─────────────────────────────────

    [Fact]
    public async Task 查不到逐日統計_不補()
    {
        SeedReset(8411);
        SeedDayStat(Day.AddDays(-1));
        await AssertUntouched(8411, QuietNow(8411, 31));
    }

    [Fact]
    public async Task 最新統計需重新評估_不補()
    {
        SeedReset(8412);
        SeedDayStat(Day);
        SeedDayStat(Day, BatchRun.PrtgOutcomePartial, needsReevaluation: true);   // 較晚一趟
        await AssertUntouched(8412, QuietNow(8412, 31));
    }

    [Fact]
    public async Task 最新統計是失敗_不補()
    {
        SeedReset(8413);
        SeedDayStat(Day, BatchRun.PrtgOutcomeFailed);
        await AssertUntouched(8413, QuietNow(8413, 31));
    }

    [Fact]
    public async Task PrtgFailure有值_不補()
    {
        SeedReset(8414);
        SeedDayStat(Day);
        _workflow.SetPrtg(8414, Day, WorkflowLegState.Waiting, evidenceReady: false, failure: "prtg-day-not-evaluated");
        await AssertUntouched(8414, QuietNow(8414, 31));
    }

    [Fact]
    public async Task DecisionVersion為1_不補()
    {
        var record = new DailyAnalysisRecord
        {
            HostId = 8415, Host = "BF-8415", Date = Day, RiskLevel = RiskLevels.Low, LogSource = AnalysisLogSource.Netiq,
            LatestNetiqAttemptStatus = NetiqAttemptStatus.Success, LatestNetiqAttemptAtUtc = DateTime.UtcNow.AddHours(-5),
            AiAnalyzed = false
        };
        _backend.RecordStore(new HostKey { HostId = 8415, HostName = record.Host }).Append(record);
        var persisted = Assert.Single(_backend.RecordStore().QueryWorkflowRecoveryPage(Day, Day, 0, 50).Records, r => r.HostId == 8415);
        _workflow.RestoreFromRecord(persisted, aiEnabled: false);
        Assert.Equal(1, _workflow.Get(8415, Day)!.DecisionVersion);
        SeedDayStat(Day);
        await AssertUntouched(8415, QuietNow(8415, 31));
    }

    /// <summary>
    /// NetIQ 部分取得的主機日（PRTG 腿等父紀錄）之後紀錄的嘗試狀態改為成功、沒有經過分析後處理：
    /// 第一輪復原放開等父紀錄的腿（不帶原因與嘗試時間），靜置後下一輪依評估完成的逐日統計補回成功、版本不再推進。
    /// </summary>
    [Fact]
    public async Task 等父紀錄的腿在父紀錄轉為適用後_先放開_靜置後補回()
    {
        var record = new DailyAnalysisRecord
        {
            HostId = 8416, Host = "BF-8416", Date = Day, RiskLevel = RiskLevels.Low, LogSource = AnalysisLogSource.Netiq,
            LatestNetiqAttemptStatus = NetiqAttemptStatus.Partial, LatestNetiqAttemptAtUtc = DateTime.UtcNow.AddHours(-5),
            AiAnalyzed = false
        };
        _backend.RecordStore(new HostKey { HostId = 8416, HostName = record.Host }).Append(record);
        var persisted = Assert.Single(_backend.RecordStore().QueryWorkflowRecoveryPage(Day, Day, 0, 50).Records, r => r.HostId == 8416);
        _workflow.RestoreFromRecord(persisted, aiEnabled: false);
        Assert.True(_workflow.RecordParentDecidedPrtg(persisted));
        _workflow.RecordCases(8416, Day, [], delivered: true);
        var seeded = _workflow.Get(8416, Day)!;
        Assert.Equal(1, seeded.DecisionVersion);
        Assert.True(seeded.CasePlanClosed);
        Assert.Equal(HostDayWorkflowState.PrtgAwaitingParentReason, seeded.PrtgFailure);
        SeedDayStat(Day);

        // 紀錄的 NetIQ 嘗試狀態就地改為成功（同一列、內容與父指紋不變），沒有經過分析後處理
        using (var context = _backend.CreateContext())
        {
            var row = context.DailyRecords.Single(r => r.HostId == 8416 && r.RecordDate == Day);
            Assert.Contains("\"partial\"", row.ContentJson, StringComparison.Ordinal);
            row.ContentJson = row.ContentJson.Replace("\"partial\"", "\"success\"", StringComparison.Ordinal);
            row.WriteRevision++;
            context.SaveChanges();
        }

        var first = await RunSlice(QuietNow(8416, 31));
        Assert.Equal(0, first.BackfilledRows);
        var released = _workflow.Get(8416, Day)!;
        Assert.Equal(WorkflowLegState.Waiting, released.Prtg);
        Assert.Null(released.PrtgFailure);
        Assert.Null(released.PrtgAttemptAtUtc);
        Assert.False(released.PrtgDecidedByParent);

        var second = await RunSlice(QuietNow(8416, 31));
        Assert.Equal(1, second.BackfilledRows);
        var state = _workflow.Get(8416, Day)!;
        Assert.Equal(WorkflowLegState.Succeeded, state.Prtg);
        Assert.Equal(released.DecisionVersion, state.DecisionVersion);
    }

    [Theory]
    [InlineData(29, false)]
    [InlineData(30, false)]
    [InlineData(31, true)]
    public async Task 帳本更新時間_30分鐘兩側(double minutes, bool backfilled)
    {
        SeedReset(8416);
        SeedDayStat(Day);

        var result = await RunSlice(QuietNow(8416, minutes));

        Assert.Equal(backfilled ? 1 : 0, result.BackfilledRows);
        Assert.Equal(backfilled ? WorkflowLegState.Succeeded : WorkflowLegState.Waiting, _workflow.Get(8416, Day)!.Prtg);
    }

    [Fact]
    public async Task 指紋與紀錄不符_不補而是照舊重設()
    {
        SeedReset(8417);
        SeedDayStat(Day);
        // 紀錄在帳本之後被真的改寫（重新分析）：統計段內容不同
        using (var context = _backend.CreateContext())
        {
            var row = context.DailyRecords.Single(r => r.HostId == 8417 && r.RecordDate == Day);
            var content = JsonSerializer.Deserialize<DailyAnalysisRecord>(row.ContentJson)!;
            content.TopIssues.Add(Issue(51));
            row.ContentJson = JsonSerializer.Serialize(content);
            context.SaveChanges();
        }
        var before = _workflow.Get(8417, Day)!;

        var result = await RunSlice(QuietNow(8417, 31));

        Assert.Equal(0, result.BackfilledRows);
        var after = _workflow.Get(8417, Day)!;
        Assert.Equal(WorkflowLegState.Waiting, after.Prtg);
        Assert.True(after.DecisionVersion > before.DecisionVersion);
    }

    [Fact]
    public async Task 紀錄不適用PRTG_不補而是記為不適用()
    {
        SeedReset(8418, AnalysisLogSource.Local);
        SeedDayStat(Day);

        var result = await RunSlice(QuietNow(8418, 31));

        Assert.Equal(0, result.BackfilledRows);
        var state = _workflow.Get(8418, Day)!;
        Assert.Equal(WorkflowLegState.Disabled, state.Prtg);
        Assert.Equal(HostDayWorkflowState.PrtgNotApplicableReason, state.PrtgFailure);
        Assert.False(state.CasePlanClosed);
    }

    [Fact]
    public async Task 全站未啟用PRTG_不補()
    {
        SeedReset(8419);
        SeedDayStat(Day);
        _settings.Update(value => value.PrtgEnabled = false);

        var result = await RunSlice(QuietNow(8419, 31));

        Assert.Equal(0, result.BackfilledRows);
        Assert.Equal(WorkflowLegState.Disabled, _workflow.Get(8419, Day)!.Prtg);
        Assert.False(_workflow.Get(8419, Day)!.CasePlanClosed);
    }

    private async Task AssertUntouched(long hostId, DateTime localNow)
    {
        var before = Snapshot(hostId);
        var result = await RunSlice(localNow);
        Assert.Equal(0, result.BackfilledRows);
        var after = _workflow.Get(hostId, Day)!;
        Assert.Equal(WorkflowLegState.Waiting, after.Prtg);
        Assert.False(after.CasePlanClosed);
        Assert.Equal(StripUpdatedAt(before), StripUpdatedAt(Snapshot(hostId)));
    }

    private static string StripUpdatedAt(string json)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        node.Remove(nameof(HostDayWorkflowState.UpdatedAt));
        return node.ToJsonString();
    }

    // ── A2-4：零副作用 ──────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 補回前後案件交辦單與其他資料不變(bool mailEnabled)
    {
        _settings.Update(value => { value.MailEnabled = mailEnabled; value.MailOnRunCompleted = mailEnabled; value.MailUrgentEnabled = mailEnabled; });
        SeedReset(8421);
        SeedDayStat(Day);
        var before = Tables();

        var result = await RunSlice(QuietNow(8421, 31));

        Assert.Equal(1, result.BackfilledRows);
        Assert.Equal(before, Tables());
    }

    /// <summary>案件、交辦單、交辦事件與工作流以外的 blob（通知待送、去重鍵、設定…）逐列內容</summary>
    private string Tables()
    {
        using var context = _backend.CreateContext();
        return JsonSerializer.Serialize(new
        {
            Cases = context.IssueCases.OrderBy(r => r.CaseId).ToList(),
            Orders = context.WorkOrders.OrderBy(r => r.WorkOrderId).ToList(),
            Events = context.WorkOrderEvents.OrderBy(r => r.EventId).ToList(),
            Blobs = context.Blobs.Where(r => !r.BlobKey.StartsWith("workflow_")).OrderBy(r => r.BlobKey)
                .Select(r => new { r.BlobKey, r.Content }).ToList()
        });
    }

    // ── A2-5、A2-6 ──────────────────────────────────────────

    [Fact]
    public async Task 第二輪不再補回且帳本不變()
    {
        SeedReset(8431);
        SeedReset(8432);
        SeedDayStat(Day);
        var now = QuietNow(8432, 31);

        Assert.Equal(2, (await RunSlice(now)).BackfilledRows);
        var first = (Snapshot(8431), Snapshot(8432));

        var second = await RunSlice(now.AddMinutes(45));

        Assert.Equal(0, second.BackfilledRows);
        Assert.Equal(StripUpdatedAt(first.Item1), StripUpdatedAt(Snapshot(8431)));
        Assert.Equal(StripUpdatedAt(first.Item2), StripUpdatedAt(Snapshot(8432)));
    }

    private sealed class NoAi : IWebAiService
    {
        public bool Available => false;
        public Task<T?> GenerateAsync<T>(string cacheKey, string systemPrompt, string userPrompt) where T : class =>
            Task.FromResult<T?>(null);
        public Task<string?> ChatOnceAsync(string systemPrompt, string userPrompt) => Task.FromResult<string?>(null);
    }
}
