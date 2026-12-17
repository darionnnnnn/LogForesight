using System.Text.Json;
using LogForesight.Core.Models;
using LogForesight.Core.Persistence;
using LogForesight.Core.Service;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// AI 段的報告說明（<see cref="DailyAnalysisRecord.ReportNotes"/>）不得改到父指紋與郵件內容指紋：
/// 改到的話，工作流下一次還原會把已完成的 PRTG 腿與案件腿當成「父紀錄變了」重設，主機日停在「PRTG 待補」。
/// 兩句說明各一例、兩條還原路徑（AI 排程的 <c>RestoreFromRecord</c>、復原服務的 <c>ReconcileAuthorityRecord</c>）各跑一次。
/// </summary>
public sealed class AiReportNotesWorkflowTests : IDisposable
{
    private const string CacheNote = "本報告原始 log 來自有界風險事件暫存（每簽章至多 50 筆），不是完整原始主機日資料。";
    private const string MissingNote = "本日風險事件暫存沒有合格事件，報告的原始 log 佐證從缺";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "lf-report-notes-" + Guid.NewGuid().ToString("N"));
    private readonly StorageBackend _backend;

    public AiReportNotesWorkflowTests()
    {
        Directory.CreateDirectory(_directory);
        _backend = new StorageBackend(new StorageSettings
        {
            Type = "Sqlite",
            ConnectionString = $"Data Source={Path.Combine(_directory, "records.sqlite")};Pooling=False"
        }, _directory);
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static DailyAnalysisRecord MediumRecord(long hostId, DateTime day) => new()
    {
        HostId = hostId, Host = "notes-" + hostId, Date = day, RiskLevel = RiskLevels.Medium,
        LogSource = AnalysisLogSource.Netiq, LatestNetiqAttemptStatus = "success",
        LatestNetiqAttemptAtUtc = DateTime.UtcNow.AddHours(-2), AuditEventCount = 3, AiPending = true,
        UncoveredChecks = new List<string> { "趨勢基準建立中（歷史 3/13 天）" },
        TopIssues = new List<LogIssueSignature>
        {
            new() { LogName = "System", Source = "Disk", EventId = 7, EntryType = LogEntryType.Warning, Count = 3 }
        }
    };

    private static AiOutcome Outcome(string note, string? fingerprint) => new(
        "AI 標題", "AI 摘要", "趨勢", "處置", RiskLevels.Medium, null, AiAnalyzed: true,
        ScreenedTailCount: 0, ScreeningNotes: new List<string>(), ReportFile: null,
        DeepDives: new List<CategoryDeepDive>(), ReportNotes: new List<string> { note },
        InputPrtgFingerprint: fingerprint);

    /// <summary>統計段落庫 → PRTG 腿成功 → 案件意圖記錄 → 真實 AI 寫回 → 讀回。回傳寫回後的權威紀錄與它的 SQL 版本。</summary>
    private (HostDayWorkflowService Workflow, DailyAnalysisRecord Attached, long Revision, HostDayWorkflowState Before)
        RunToAiAttached(long hostId, string note)
    {
        var day = DateTime.Today.AddDays(-1);
        var key = new HostKey { HostId = hostId, HostName = "notes-" + hostId };
        var store = _backend.RecordStore(key);
        store.Append(MediumRecord(hostId, day));
        var parent = Assert.Single(_backend.RecordStore().QueryWorkflowRecoveryPage(day, day, 0, 10).Records,
            r => r.HostId == hostId);

        var workflow = new HostDayWorkflowService(new HostDayWorkflowStore(_backend));
        workflow.ParentSucceeded(hostId, parent.Host, day, parent.LatestNetiqAttemptAtUtc?.ToString("O"),
            parent.AuditEventCount, HostDayWorkflowFingerprint.ForParentRecord(parent), prtgEnabled: true,
            aiEnabled: true, parentRecordId: parent.RecordId);
        workflow.SetPrtg(hostId, day, WorkflowLegState.Succeeded, evidenceReady: true);
        var delivery = workflow.CaptureDeliveryVersion(hostId, day, parent.RecordId)!;
        workflow.RecordCaseIntentsAndResults(hostId, day, ["System|Disk|7"], ["System|Disk|7"], ["System|Disk|7"], [], delivery);
        var aiVersion = workflow.BeginAi(hostId, day);

        var prtgFingerprint = HostDayWorkflowFingerprint.PrtgInputFingerprint(parent);
        Assert.True(store.TryAttachAiResult(day, Outcome(note, prtgFingerprint), parent.RecordId,
            HostDayWorkflowFingerprint.ForRecord(parent), prtgFingerprint));
        Assert.True(workflow.CompleteAi(hostId, day, aiVersion, success: true));
        var before = workflow.Get(hostId, day)!;

        var page = _backend.RecordStore().QueryWorkflowRecoveryPage(day, day, 0, 10);
        var attached = Assert.Single(page.Records, r => r.HostId == hostId);
        return (workflow, attached, page.CapturedWriteRevisions![attached.RecordId], before);
    }

    private static void AssertNotReset(HostDayWorkflowState before, HostDayWorkflowState after)
    {
        Assert.Equal(WorkflowLegState.Succeeded, after.Prtg);
        Assert.Equal(before.DecisionVersion, after.DecisionVersion);
        Assert.Equal(before.CaseState, after.CaseState);
        Assert.True(after.CasePlanClosed);
        Assert.Equal(before.CaseIntents, after.CaseIntents);
        Assert.Equal(before.CaseDeliveredIntents, after.CaseDeliveredIntents);
        Assert.Equal(WorkflowLegState.Succeeded, after.Ai);
    }

    [Theory]
    [InlineData(9101, CacheNote)]
    [InlineData(9102, MissingNote)]
    public void AI寫回後AI排程還原_不重設PRTG腿與案件腿(long hostId, string note)
    {
        var (workflow, attached, _, before) = RunToAiAttached(hostId, note);

        var after = workflow.RestoreFromRecord(attached, aiEnabled: true);

        AssertNotReset(before, after);
    }

    [Theory]
    [InlineData(9111, CacheNote)]
    [InlineData(9112, MissingNote)]
    public void AI寫回後復原服務對帳_不重設PRTG腿與案件腿(long hostId, string note)
    {
        var (workflow, attached, revision, before) = RunToAiAttached(hostId, note);

        Assert.True(workflow.ReconcileAuthorityRecord(attached, revision, prtgEnabled: true, aiEnabled: true));

        AssertNotReset(before, workflow.Get(hostId, attached.Date)!);
    }

    [Fact]
    public void AI寫回後_說明在ReportNotes且統計段未涵蓋檢查不變_重複寫回不重複()
    {
        var (_, attached, _, _) = RunToAiAttached(9121, CacheNote);

        Assert.Equal(new[] { "趨勢基準建立中（歷史 3/13 天）" }, attached.UncoveredChecks);
        Assert.Equal(new[] { CacheNote }, attached.ReportNotes);

        var store = _backend.RecordStore(new HostKey { HostId = 9121, HostName = attached.Host });
        var prtgFingerprint = HostDayWorkflowFingerprint.PrtgInputFingerprint(attached);
        Assert.True(store.TryAttachAiResult(attached.Date, Outcome(CacheNote, prtgFingerprint), attached.RecordId,
            HostDayWorkflowFingerprint.ForRecord(attached), prtgFingerprint));
        var again = Assert.Single(_backend.RecordStore().QueryWorkflowRecoveryPage(attached.Date, attached.Date, 0, 10).Records,
            r => r.HostId == 9121);
        Assert.Equal(new[] { CacheNote }, again.ReportNotes);
    }

    /// <summary>邊界另一側：統計段內容真的改變時，父指紋仍會變、腿仍會重設。</summary>
    [Fact]
    public void 統計段未涵蓋檢查真的改變時_父指紋改變並重設PRTG腿()
    {
        var (workflow, attached, _, before) = RunToAiAttached(9131, CacheNote);
        var rerun = JsonSerializer.Deserialize<DailyAnalysisRecord>(JsonSerializer.Serialize(attached))!;
        rerun.RecordId = attached.RecordId;
        rerun.UncoveredChecks.Add("無 Security 權限，入侵跡象規則表未檢查");

        Assert.NotEqual(HostDayWorkflowFingerprint.ForParentRecord(attached), HostDayWorkflowFingerprint.ForParentRecord(rerun));
        var after = workflow.RestoreFromRecord(rerun, aiEnabled: true);

        Assert.Equal(WorkflowLegState.Waiting, after.Prtg);
        Assert.True(after.DecisionVersion > before.DecisionVersion);
    }

    [Fact]
    public void 報告說明不進父指紋與郵件內容指紋()
    {
        var record = MediumRecord(9141, DateTime.Today.AddDays(-1));
        var parent = HostDayWorkflowFingerprint.ForParentRecord(record);
        var mail = HostDayWorkflowFingerprint.ForMailContent(record);
        var decision = HostDayWorkflowFingerprint.ForRecord(record);

        record.ReportNotes = new List<string> { CacheNote };

        Assert.Equal(parent, HostDayWorkflowFingerprint.ForParentRecord(record));
        Assert.Equal(mail, HostDayWorkflowFingerprint.ForMailContent(record));
        Assert.Equal(decision, HostDayWorkflowFingerprint.ForRecord(record));
    }

    [Fact]
    public void 報告輸入指紋涵蓋報告說明_沒有說明時與欄位出現前的算法相同()
    {
        var record = MediumRecord(9151, DateTime.Today.AddDays(-1));
        // 欄位出現前的算法（照抄修改前的 ForReportInput）：紀錄內容＋五個敘述欄位
        var legacy = HostDayWorkflowFingerprint.HashParts([
            HostDayWorkflowFingerprint.ForRecord(record),   // RecordId 為 0：等於以身分 0 計算
            JsonSerializer.Serialize(new[] { record.Headline, record.Summary, record.TrendAssessment, record.Action, record.Brief })]);
        Assert.Equal(legacy, HostDayWorkflowFingerprint.ForReportInput(record));

        record.ReportNotes = new List<string>();
        Assert.Equal(legacy, HostDayWorkflowFingerprint.ForReportInput(record));

        record.ReportNotes = new List<string> { CacheNote };
        var withNote = HostDayWorkflowFingerprint.ForReportInput(record);
        Assert.NotEqual(legacy, withNote);
        record.ReportNotes = new List<string> { MissingNote };
        Assert.NotEqual(withNote, HostDayWorkflowFingerprint.ForReportInput(record));
    }

    [Fact]
    public void 沒有說明的紀錄序列化結果與欄位出現前相同_舊JSON讀得回來()
    {
        var record = MediumRecord(9161, DateTime.Today.AddDays(-1));
        var json = JsonSerializer.Serialize(record);
        Assert.DoesNotContain("ReportNotes", json, StringComparison.Ordinal);
        record.ReportNotes = new List<string> { CacheNote };
        Assert.Contains("ReportNotes", JsonSerializer.Serialize(record), StringComparison.Ordinal);

        var legacy = JsonSerializer.Deserialize<DailyAnalysisRecord>(json)!;
        Assert.Null(legacy.ReportNotes);
        Assert.Equal(record.UncoveredChecks, legacy.UncoveredChecksWithReportNotes());
    }

    [Fact]
    public void 合併出口_舊列說明已在未涵蓋檢查內時不重複()
    {
        var record = new DailyAnalysisRecord
        {
            UncoveredChecks = new List<string> { "既有項目", CacheNote },
            ReportNotes = new List<string> { CacheNote, MissingNote }
        };

        Assert.Equal(new[] { "既有項目", CacheNote, MissingNote }, record.UncoveredChecksWithReportNotes());
        Assert.Same(record.UncoveredChecks, new DailyAnalysisRecord { UncoveredChecks = record.UncoveredChecks }.UncoveredChecksWithReportNotes());
    }

    [Fact]
    public void 精簡投影保有報告說明()
    {
        var record = MediumRecord(9171, DateTime.Today.AddDays(-1));
        record.RiskLevel = RiskLevels.Low;
        record.ReportNotes = new List<string> { CacheNote };

        var compact = RecordStorageShaper.Compact(record);

        Assert.Equal(new[] { CacheNote }, compact.ReportNotes);
    }
}
