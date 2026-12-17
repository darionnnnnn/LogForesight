using LogForesight.Core.Persistence;
using LogForesight.Core.Service;
using Xunit;

namespace LogForesight.Tests;

public class PrtgReevaluationPlannerTests
{
    private static BatchRun SyncRun(DateTime startedAt, DateTime day, bool sourceSynced, long runId = 1, string? jobType = null) => new()
    {
        RunId = runId,
        StartedAt = startedAt,
        JobType = jobType,
        PrtgDays = new List<PrtgDayStat> { new(day, BatchRun.PrtgOutcomeSuccess, 0, 0, true, 0, 0, 0, SourceSynced: sourceSynced) }
    };

    [Fact]
    public void 沿用同步_排程Full且今天有完整同步才成立()
    {
        var today = new DateTime(2026, 11, 2);
        var day = today.AddDays(-1);
        var earlier = today.AddHours(1);
        var runs = new[] { SyncRun(earlier, day, sourceSynced: true) };

        Assert.Equal(earlier, PrtgReevaluationPlanner.ReusableSyncFrom(BatchRunTriggers.Schedule, RunScope.Full, runs, new[] { day }, today));
        Assert.Null(PrtgReevaluationPlanner.ReusableSyncFrom("manual:admin", RunScope.Full, runs, new[] { day }, today));
        Assert.Null(PrtgReevaluationPlanner.ReusableSyncFrom(BatchRunTriggers.Schedule, RunScope.NetiqHosts, runs, new[] { day }, today));
        Assert.Null(PrtgReevaluationPlanner.ReusableSyncFrom(BatchRunTriggers.Schedule, RunScope.Full, null, new[] { day }, today));
        // 昨天開跑的同步不能給今天沿用
        Assert.Null(PrtgReevaluationPlanner.ReusableSyncFrom(BatchRunTriggers.Schedule, RunScope.Full,
            new[] { SyncRun(today.AddHours(-3), day, sourceSynced: true) }, new[] { day }, today));
    }

    [Fact]
    public void 沿用同步_回傳來源實際同步時刻_不是沿用趟自己的開跑時間()
    {
        var today = new DateTime(2026, 11, 2);
        var day = today.AddDays(-1);
        var synced = today.AddHours(2);
        var reuseRun = SyncRun(today.AddHours(4), day, sourceSynced: true, runId: 2);
        reuseRun.PrtgDays = new List<PrtgDayStat> { reuseRun.PrtgDays![0] with { SourceSyncedAt = synced } };

        Assert.Equal(synced, PrtgReevaluationPlanner.ReusableSyncFrom(BatchRunTriggers.Schedule, RunScope.Full, new[] { reuseRun }, new[] { day }, today));
    }

    [Fact]
    public void 沿用同步_最新一筆沒有完整同步就重做_即使更早有完整的()
    {
        var today = new DateTime(2026, 11, 2);
        var day = today.AddDays(-1);
        var runs = new[]
        {
            SyncRun(today.AddHours(1), day, sourceSynced: true, runId: 1),
            // 之後有人只更新一台主機（或同步失敗）：最新的統計不完整
            SyncRun(today.AddHours(9), day, sourceSynced: false, runId: 2)
        };

        Assert.Null(PrtgReevaluationPlanner.ReusableSyncFrom(BatchRunTriggers.Schedule, RunScope.Full, runs, new[] { day }, today));
    }

    [Fact]
    public void 沿用同步_本趟每一天都要涵蓋_AI趟不算()
    {
        var today = new DateTime(2026, 11, 2);
        var yesterday = today.AddDays(-1);
        var older = today.AddDays(-3);
        var runs = new[] { SyncRun(today.AddHours(1), yesterday, sourceSynced: true) };

        Assert.Null(PrtgReevaluationPlanner.ReusableSyncFrom(BatchRunTriggers.Schedule, RunScope.Full, runs, new[] { yesterday, older }, today));
        Assert.Null(PrtgReevaluationPlanner.ReusableSyncFrom(BatchRunTriggers.Schedule, RunScope.Full,
            new[] { SyncRun(today.AddHours(1), yesterday, sourceSynced: true, jobType: BatchRun.JobTypeAi) }, new[] { yesterday }, today));
    }

    [Fact]
    public void 舊紀錄沒有SourceSynced欄位_讀出為false()
    {
        var stat = System.Text.Json.JsonSerializer.Deserialize<PrtgDayStat>(
            """{"Date":"2026-11-01T00:00:00","Outcome":"success","Findings":0,"AttributedHosts":0,"MapAvailable":true,"TriggerHosts":0,"TargetSensors":0,"FailedSensors":0}""")!;
        Assert.False(stat.SourceSynced);
    }

    private static BatchRun CreateRun(
        DateTime startedAt,
        string trigger = "schedule",
        string? jobType = null,
        DateTime? finishedAt = null,
        bool interrupted = false,
        List<PrtgDayStat>? prtgDays = null,
        long runId = 1)
    {
        return new BatchRun
        {
            RunId = runId,
            StartedAt = startedAt,
            Trigger = trigger,
            JobType = jobType,
            FinishedAt = finishedAt ?? startedAt.AddMinutes(30),
            Interrupted = interrupted,
            PrtgDays = prtgDays
        };
    }

    private static PrtgDayStat CreateStat(
        DateTime date,
        bool needsReeval,
        string outcome = BatchRun.PrtgOutcomeSuccess,
        string? note = null)
    {
        return new PrtgDayStat(
            Date: date,
            Outcome: outcome,
            Findings: 0,
            AttributedHosts: 0,
            MapAvailable: true,
            TriggerHosts: 0,
            TargetSensors: 0,
            FailedSensors: 0,
            Note: note,
            NeedsReevaluation: needsReeval);
    }

    [Fact]
    public void Select_某日NeedsReevaluation為True_入選()
    {
        var today = new DateTime(2026, 10, 20);
        var targetDate = today.AddDays(-3);
        var runs = new[]
        {
            CreateRun(today.AddDays(-2), prtgDays: new List<PrtgDayStat>
            {
                CreateStat(targetDate, needsReeval: true)
            })
        };

        var selected = PrtgReevaluationPlanner.Select(runs, today, 180, firstMappedDate: null);

        Assert.Contains(targetDate, selected);
    }

    [Fact]
    public void Select_同一日較晚一趟NeedsReevaluation為False_不入選()
    {
        var today = new DateTime(2026, 10, 20);
        var targetDate = today.AddDays(-3);
        var runs = new[]
        {
            CreateRun(today.AddDays(-2).AddHours(10), runId: 1, prtgDays: new List<PrtgDayStat>
            {
                CreateStat(targetDate, needsReeval: true)
            }),
            CreateRun(today.AddDays(-2).AddHours(14), runId: 2, prtgDays: new List<PrtgDayStat>
            {
                CreateStat(targetDate, needsReeval: false)
            })
        };

        var selected = PrtgReevaluationPlanner.Select(runs, today, 180, firstMappedDate: null);

        Assert.DoesNotContain(targetDate, selected);
    }

    [Fact]
    public void Select_同一日較早False較晚True_入選()
    {
        var today = new DateTime(2026, 10, 20);
        var targetDate = today.AddDays(-3);
        var runs = new[]
        {
            CreateRun(today.AddDays(-2).AddHours(10), runId: 1, prtgDays: new List<PrtgDayStat>
            {
                CreateStat(targetDate, needsReeval: false)
            }),
            CreateRun(today.AddDays(-2).AddHours(14), runId: 2, prtgDays: new List<PrtgDayStat>
            {
                CreateStat(targetDate, needsReeval: true)
            })
        };

        var selected = PrtgReevaluationPlanner.Select(runs, today, 180, firstMappedDate: null);

        Assert.Contains(targetDate, selected);
    }

    [Fact]
    public void Select_無PrtgDays但有ScheduleInterrupted_其前一日入選()
    {
        var today = new DateTime(2026, 10, 20);
        var runs = new[]
        {
            CreateRun(today.AddDays(-2).AddHours(22), trigger: "schedule", interrupted: true, prtgDays: null)
        };

        var selected = PrtgReevaluationPlanner.Select(runs, today, 180, firstMappedDate: null);

        // StartedAt=today-2 22:00 -> StartedAt.Date.AddDays(-1) == today-3
        Assert.Contains(today.AddDays(-3), selected);
    }

    [Theory]
    [InlineData(BatchRun.PrtgNoteUndecryptable, true)]
    [InlineData(BatchRun.PrtgNoteNotConfigured, true)]
    [InlineData(BatchRun.PrtgNoteNotEnabled, false)]
    public void Select_憑證問題早退的排程夜晚_其前一日入選_未啟用不算(string note, bool expected)
    {
        var today = new DateTime(2026, 10, 20);
        var run = CreateRun(today.AddDays(-2));
        run.PrtgOutcome = BatchRun.PrtgOutcomeDisabled;
        run.PrtgOutcomeNote = note;

        var selected = PrtgReevaluationPlanner.Select(new[] { run }, today, 180, firstMappedDate: null);

        Assert.Equal(expected, selected.Contains(today.AddDays(-3)));
    }

    [Fact]
    public void Select_AI排程的Interrupted_不當成排程日()
    {
        var today = new DateTime(2026, 10, 20);
        var runs = new[]
        {
            CreateRun(today.AddDays(-2).AddHours(22), trigger: "schedule", jobType: BatchRun.JobTypeAi, interrupted: true, prtgDays: null)
        };

        var selected = PrtgReevaluationPlanner.Select(runs, today, 180, firstMappedDate: null);

        Assert.DoesNotContain(today.AddDays(-3), selected);
    }

    [Fact]
    public void Select_手動觸發的Interrupted_不入選()
    {
        var today = new DateTime(2026, 10, 20);
        var runs = new[]
        {
            CreateRun(today.AddDays(-2).AddHours(22), trigger: "manual:admin", interrupted: true, prtgDays: null)
        };

        var selected = PrtgReevaluationPlanner.Select(runs, today, 180, firstMappedDate: null);

        Assert.Empty(selected);
    }

    [Fact]
    public void Select_Today減1永不入選()
    {
        var today = new DateTime(2026, 10, 20);
        var yesterday = today.AddDays(-1);
        var runs = new[]
        {
            CreateRun(today.AddHours(2), trigger: "schedule", prtgDays: new List<PrtgDayStat>
            {
                CreateStat(yesterday, needsReeval: true)
            }),
            CreateRun(today, trigger: "schedule", interrupted: true, prtgDays: null)
        };

        var selected = PrtgReevaluationPlanner.Select(runs, today, 180, firstMappedDate: null);

        Assert.DoesNotContain(yesterday, selected);
    }

    [Fact]
    public void Select_早於保留期不入選()
    {
        var today = new DateTime(2026, 10, 20);
        var date4DaysAgo = today.AddDays(-4);
        var runs = new[]
        {
            CreateRun(today.AddDays(-1), prtgDays: new List<PrtgDayStat>
            {
                CreateStat(date4DaysAgo, needsReeval: true)
            })
        };

        // 保留天數只有 3 天，today-4 已早於保留期起點
        var selected = PrtgReevaluationPlanner.Select(runs, today, retentionDays: 3, firstMappedDate: null);

        Assert.DoesNotContain(date4DaysAgo, selected);
    }

    [Fact]
    public void Select_回傳由近到遠()
    {
        var today = new DateTime(2026, 10, 20);
        var d2 = today.AddDays(-2);
        var d3 = today.AddDays(-3);
        var d5 = today.AddDays(-5);
        var runs = new[]
        {
            CreateRun(today.AddDays(-1), prtgDays: new List<PrtgDayStat>
            {
                CreateStat(d5, needsReeval: true),
                CreateStat(d2, needsReeval: true),
                CreateStat(d3, needsReeval: true)
            })
        };

        var selected = PrtgReevaluationPlanner.Select(runs, today, 180, firstMappedDate: null);

        Assert.Equal(new[] { d2, d3, d5 }, selected);
    }

    [Fact]
    public void Select_空輸入回空()
    {
        var today = new DateTime(2026, 10, 20);

        Assert.Empty(PrtgReevaluationPlanner.Select(Array.Empty<BatchRun>(), today, 180, firstMappedDate: null));
        Assert.Empty(PrtgReevaluationPlanner.Select(null!, today, 180, firstMappedDate: null));
    }

    [Fact]
    public void LastRunIssue_最近一趟有NoOutput日_回該日()
    {
        var today = new DateTime(2026, 10, 20);
        var targetStat = CreateStat(today.AddDays(-2), needsReeval: false, outcome: BatchRun.PrtgOutcomeNoOutput, note: "無產出");
        var runs = new[]
        {
            CreateRun(today.AddDays(-1), finishedAt: today.AddDays(-1).AddHours(1), prtgDays: new List<PrtgDayStat>
            {
                CreateStat(today.AddDays(-3), needsReeval: false, outcome: BatchRun.PrtgOutcomeSuccess),
                targetStat
            })
        };

        var issue = PrtgReevaluationPlanner.LastRunIssue(runs);

        Assert.NotNull(issue);
        Assert.Equal(targetStat.Date, issue!.Date);
        Assert.Equal(BatchRun.PrtgOutcomeNoOutput, issue.Outcome);
        Assert.Equal("無產出", issue.Note);
    }

    [Fact]
    public void LastRunIssue_全部Success_回Null()
    {
        var today = new DateTime(2026, 10, 20);
        var runs = new[]
        {
            CreateRun(today.AddDays(-1), finishedAt: today.AddDays(-1).AddHours(1), prtgDays: new List<PrtgDayStat>
            {
                CreateStat(today.AddDays(-2), needsReeval: false, outcome: BatchRun.PrtgOutcomeSuccess),
                CreateStat(today.AddDays(-3), needsReeval: false, outcome: BatchRun.PrtgOutcomeSuccess)
            })
        };

        var issue = PrtgReevaluationPlanner.LastRunIssue(runs);

        Assert.Null(issue);
    }

    [Fact]
    public void LastRunIssue_JobType為Ai被忽略()
    {
        var today = new DateTime(2026, 10, 20);
        var nonAiIssue = CreateStat(today.AddDays(-3), needsReeval: false, outcome: BatchRun.PrtgOutcomePartial, note: "部分失敗");
        var aiIssue = CreateStat(today.AddDays(-2), needsReeval: false, outcome: BatchRun.PrtgOutcomeFailed, note: "AI 失敗");

        var runs = new[]
        {
            // 較晚的 AI 執行
            CreateRun(today.AddHours(2), jobType: BatchRun.JobTypeAi, finishedAt: today.AddHours(3), prtgDays: new List<PrtgDayStat>
            {
                aiIssue
            }),
            // 較早的取數執行
            CreateRun(today.AddHours(1), jobType: null, finishedAt: today.AddHours(1).AddMinutes(30), prtgDays: new List<PrtgDayStat>
            {
                nonAiIssue
            })
        };

        var issue = PrtgReevaluationPlanner.LastRunIssue(runs);

        Assert.NotNull(issue);
        Assert.Equal(nonAiIssue.Date, issue!.Date);
        Assert.Equal(BatchRun.PrtgOutcomePartial, issue.Outcome);
    }

    [Fact]
    public void PendingDeviceCount_取最新一趟的聯集_舊紀錄為null()
    {
        var old = new BatchRun { RunId = 1, StartedAt = DateTime.Today.AddDays(-1), PrtgDays = new() { new PrtgDayStat(DateTime.Today.AddDays(-2), "success", 0, 0, true, 0, 0, 0, PendingSensorDevices: new long[] { 9 }) } };
        var latest = new BatchRun { RunId = 2, StartedAt = DateTime.Today, PrtgDays = new() { new PrtgDayStat(DateTime.Today.AddDays(-1), "partial", 0, 0, true, 0, 0, 0, PendingSensorDevices: new long[] { 1, 2 }, PendingMessageDevices: new long[] { 2, 3 }) } };
        var legacy = new BatchRun { RunId = 3, StartedAt = DateTime.Today, PrtgDays = new() { new PrtgDayStat(DateTime.Today.AddDays(-1), "success", 0, 0, true, 0, 0, 0) } };

        Assert.Equal(3, PrtgReevaluationPlanner.PendingDeviceCount(new[] { old, latest }));
        // 多天各有待補時是跨天聯集，與執行紀錄「仍待補」同一個數字
        var twoDays = new BatchRun { RunId = 4, StartedAt = DateTime.Today, PrtgDays = new()
        {
            new PrtgDayStat(DateTime.Today.AddDays(-1), "partial", 0, 0, true, 0, 0, 0, PendingSensorDevices: new long[] { 1, 2 }),
            new PrtgDayStat(DateTime.Today.AddDays(-2), "partial", 0, 0, true, 0, 0, 0, PendingSensorDevices: new long[] { 2, 3 }, PendingMessageDevices: new long[] { 4 })
        } };
        Assert.Equal(4, PrtgReevaluationPlanner.PendingDeviceCount(new[] { twoDays }));
        Assert.Equal(4, RunResume.Of(twoDays).PrtgDevices);
        Assert.Null(PrtgReevaluationPlanner.PendingDeviceCount(new[] { legacy }));
        Assert.Null(PrtgReevaluationPlanner.PendingDeviceCount(Array.Empty<BatchRun>()));
    }

    [Fact]
    public void PendingDevices_取各日最新統計的聯集_成功的那趟蓋過舊待補()
    {
        var day = DateTime.Today.AddDays(-1);
        var first = new BatchRun { RunId = 1, StartedAt = DateTime.Today.AddHours(1), PrtgDays = new() { new PrtgDayStat(day, "partial", 0, 0, true, 0, 0, 0, PendingSensorDevices: new long[] { 1, 2 }, PendingMessageDevices: new long[] { 3 }) } };
        var second = new BatchRun { RunId = 2, StartedAt = DateTime.Today.AddHours(2), PrtgDays = new() { new PrtgDayStat(day, "success", 0, 0, true, 0, 0, 0, PendingSensorDevices: Array.Empty<long>(), PendingMessageDevices: Array.Empty<long>()) } };

        var pending = PrtgReevaluationPlanner.PendingDevices(new[] { first }, new[] { day });
        Assert.Equal(new long[] { 1, 2 }, pending.Sensors);
        Assert.Equal(new long[] { 3 }, pending.Messages);

        var done = PrtgReevaluationPlanner.PendingDevices(new[] { first, second }, new[] { day });
        Assert.Empty(done.Sensors);
        Assert.Empty(done.Messages);
    }
    // ---- 第 85 輪 A4：站台停跑的日子（隔天沒有任何排程取數趟）補評估 ----

    private static BatchRun Scheduled(DateTime runDay, DateTime dataDay, long id) =>
        CreateRun(runDay.AddHours(22), prtgDays: new List<PrtgDayStat> { CreateStat(dataDay, needsReeval: false) }, runId: id);

    [Fact]
    public void A4_1_前後都有統計_中間兩天隔天沒有排程趟_兩天入選()
    {
        var today = new DateTime(2026, 10, 20);
        // 資料日 D-6、D-3、D-2 有統計；D-5、D-4 的隔天（D-4、D-3）沒有排程趟（站台停機）；D-7 的隔天也沒有
        var runs = new[] { Scheduled(today.AddDays(-5), today.AddDays(-6), 1), Scheduled(today.AddDays(-2), today.AddDays(-3), 2), Scheduled(today.AddDays(-1), today.AddDays(-2), 3) };
        var selected = PrtgReevaluationPlanner.Select(runs, today, 180, firstMappedDate: today.AddDays(-30));
        Assert.Equal(new[] { today.AddDays(-4), today.AddDays(-5), today.AddDays(-7) }, selected);
    }

    [Theory]
    [InlineData(-4, true)]
    [InlineData(-3, false)]
    public void A4_2_早於首次成功對應的日子不入選_等於入選(int mappedOffset, bool expected)
    {
        var today = new DateTime(2026, 10, 20);
        var target = today.AddDays(-4);
        var runs = new[] { Scheduled(today.AddDays(-2), today.AddDays(-3), 1) };
        var selected = PrtgReevaluationPlanner.Select(runs, today, 180, firstMappedDate: today.AddDays(mappedOffset));
        Assert.Equal(expected, selected.Contains(target));
    }

    [Fact]
    public void A4_3_沒有任何執行紀錄_首次對應在20天前_回望範圍內的日子入選()
    {
        var today = new DateTime(2026, 10, 20);
        var selected = PrtgReevaluationPlanner.Select(Array.Empty<BatchRun>(), today, 180, firstMappedDate: today.AddDays(-20));
        Assert.Equal(Enumerable.Range(2, PrtgReevaluationPlanner.LookbackDays - 1).Select(n => today.AddDays(-n)), selected);
        Assert.Empty(PrtgReevaluationPlanner.Select(Array.Empty<BatchRun>(), today, 180, firstMappedDate: null));
    }

    [Fact]
    public void A4_4_隔天的排程趟因PRTG未啟用早退_不入選()
    {
        var today = new DateTime(2026, 10, 20);
        var target = today.AddDays(-4);
        // 隔天有排程趟，但 PRTG 未啟用沒有寫任何逐日統計
        var disabled = CreateRun(target.AddDays(1).AddHours(22), prtgDays: null, runId: 1);
        var selected = PrtgReevaluationPlanner.Select(new[] { disabled }, today, 180, firstMappedDate: today.AddDays(-30));
        Assert.DoesNotContain(target, selected);
    }
}
