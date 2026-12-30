using LogForesight.Core.Models;
using LogForesight.Core.Persistence;
using LogForesight.Core.Persistence.Sql;
using LogForesight.Core.Service;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Xunit;

namespace LogForesight.Tests;

/// <summary>Exercises transactional report and retention writes under a simulated lost commit acknowledgement.</summary>
public sealed class SqlRetryTransactionReplayTests
{
    [Fact]
    public void RiskReportAttachAndLowRiskClearReplayAfterCommitAcknowledgementLoss()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var commitFault = new CommitAcknowledgementLossInterceptor();
        DbContextOptions<LfDbContext> Options() => new DbContextOptionsBuilder<LfDbContext>()
            .UseSqlite(connection)
            .ReplaceService<IExecutionStrategyFactory, CommitAcknowledgementRetryStrategyFactory>()
            .AddInterceptors(commitFault)
            .Options;
        using (var initial = new LfDbContext(Options())) initial.Database.EnsureCreated();
        LfDbContext Context() => new(Options());
        var store = new EfAnalysisRecordStore(Context, "sqlite-retry-test");

        var reportDay = DateTime.Today.AddDays(-2);
        var reportParent = new DailyAnalysisRecord
        {
            HostId = 101,
            Host = "RETRY-REPORT-HOST",
            Date = reportDay,
            RiskLevel = RiskLevels.High,
            RiskReportPending = true,
            TopIssues = []
        };
        store.Append(reportParent);
        var savedParent = Assert.Single(store.ReadRecent(reportDay, 1));
        var prtgFingerprint = HostDayWorkflowFingerprint.PrtgInputFingerprint(savedParent);
        var draft = new PreparedRiskReport(reportDay,
            new HostKey { HostId = savedParent.HostId, HostName = savedParent.Host },
            $"{reportDay:yyyy-MM-dd}_高風險_服務.txt", "retry-safe report content",
            new ReportMeta(RiskLevels.High, "服務"), prtgFingerprint,
            HostDayWorkflowFingerprint.ForReportInput(savedParent));

        commitFault.RunAfterNextCommit(() =>
        {
            draft.Host.HostId = 999;
            draft.Host.HostName = "MUTATED-AFTER-COMMIT";
        });
        commitFault.FailAfterNextCommit();
        var reportRef = store.AttachDailyRiskReport(reportDay, draft, savedParent.RecordId,
            HostDayWorkflowFingerprint.ForRecord(savedParent), prtgFingerprint);

        Assert.NotNull(reportRef);
        var attached = Assert.Single(store.ReadRecent(reportDay, 1));
        Assert.False(attached.RiskReportPending);
        Assert.Equal(reportRef, attached.ReportFile);
        using (var verify = Context())
        {
            var reportRow = Assert.Single(verify.Reports.Where(row =>
                row.ReportDate == reportDay && row.Kind == ReportKinds.DailyRisk));
            Assert.Equal(savedParent.HostId, reportRow.HostId);
            Assert.Equal(savedParent.Host, reportRow.HostName);
        }

        var lowDay = reportDay.AddDays(1);
        var lowParent = new DailyAnalysisRecord
        {
            HostId = 102,
            Host = "RETRY-LOW-HOST",
            Date = lowDay,
            RiskLevel = RiskLevels.Low,
            RiskReportPending = true,
            TopIssues = []
        };
        store.Append(lowParent);
        var savedLowParent = Assert.Single(store.ReadRecent(lowDay, 1));
        commitFault.FailAfterNextCommit();

        Assert.True(store.TryClearPendingDailyRiskReport(lowDay, savedLowParent.RecordId,
            HostDayWorkflowFingerprint.ForRecord(savedLowParent),
            HostDayWorkflowFingerprint.PrtgInputFingerprint(savedLowParent)));

        Assert.False(Assert.Single(store.ReadRecent(lowDay, 1)).RiskReportPending);
    }

    /// <summary>
    /// 提交成功、回報時斷線：重試會讀到自己剛寫的那一列。「同名就擋」「版本不符就擋」的寫入不能把自己當成別人，
    /// 否則畫面說衝突、資料其實已存，後面的稽核與權限更新也不會做。
    /// </summary>
    [Theory]
    [InlineData("沒有別人")]
    [InlineData("別人接著改")]        // 照樣要回報衝突
    [InlineData("別人寫了同一版")]    // 版本號相同、內容不同：自己那次沒寫進去，要再寫一次
    public void 設定類寫入遇到提交確認遺失_認得自己剛寫的內容(string other)
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var commitFault = new CommitAcknowledgementLossInterceptor();
        DbContextOptions<LfDbContext> Options() => new DbContextOptionsBuilder<LfDbContext>()
            .UseSqlite(connection)
            .ReplaceService<IExecutionStrategyFactory, CommitAcknowledgementRetryStrategyFactory>()
            .AddInterceptors(commitFault)
            .Options;
        using (var initial = new LfDbContext(Options())) initial.Database.EnsureCreated();
        IHostStore hosts = new HostStore(new EfJsonBlobStore(() => new LfDbContext(Options()), "hosts"));
        IHostStore others = new HostStore(new EfJsonBlobStore(() => new LfDbContext(Options()), "hosts"));
        HostSaveResult Create(string name) => hosts.SaveByName(name, (existing, _) =>
            existing is null ? new WebHost { HostName = name } : throw new InvalidOperationException("已存在"));
        HostSaveResult Describe(string expected, string next) => hosts.SaveByName("NEW", (existing, _) =>
            existing?.RoleDesc == expected
                ? new WebHost { HostName = "NEW", RoleDesc = next }
                : throw new InvalidOperationException("剛被改過"));

        if (other == "別人接著改")
        {
            commitFault.RunAfterNextCommit(() => others.Upsert(new WebHost { HostName = "OTHER" }));
            commitFault.FailAfterNextCommit();
            Assert.Equal("已存在", Assert.Throws<InvalidOperationException>(() => Create("NEW")).Message);
            Assert.Equal(new[] { "NEW", "OTHER" }, hosts.GetAll().Select(h => h.HostName).Order());
            return;
        }
        if (other == "別人寫了同一版")
        {
            commitFault.RunAfterNextCommit(() =>
            {
                using var ctx = new LfDbContext(Options());
                ctx.Blobs.Where(b => b.BlobKey == "hosts")
                    .ExecuteUpdate(set => set.SetProperty(b => b.Content, b => b.Content.Replace("NEW", "OTHER")));
            });
            commitFault.FailAfterNextCommit();
            Create("NEW");
            Assert.Equal(new[] { "NEW", "OTHER" }, hosts.GetAll().Select(h => h.HostName).Order());
            return;
        }
        commitFault.FailAfterNextCommit();
        Assert.Null(Create("NEW").Before);

        commitFault.FailAfterNextCommit();
        Assert.Equal("第一版", Describe(string.Empty, "第一版").After.RoleDesc);
        commitFault.FailAfterNextCommit();
        Assert.Equal("第二版", Describe("第一版", "第二版").After.RoleDesc);

        // 只寫了三次：重試沒有多寫一版
        using var verify = new LfDbContext(Options());
        Assert.Equal(3, verify.Blobs.AsNoTracking().Single(b => b.BlobKey == "hosts").Version);
        Assert.Equal("第二版", Assert.Single(hosts.GetAll()).RoleDesc);
    }

    /// <summary>
    /// 沒寫進去就斷線、重試前別人先取走同一個號：兩邊算出的內容與版本一模一樣，不能把別人那次當成自己的，
    /// 否則兩趟執行拿到同一個編號，總表併成一列。
    /// </summary>
    [Fact]
    public void 配號提交前斷線_別人先取到號_不發出重複編號()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var commitFault = new CommitAcknowledgementLossInterceptor();
        DbContextOptions<LfDbContext> Options() => new DbContextOptionsBuilder<LfDbContext>()
            .UseSqlite(connection)
            .ReplaceService<IExecutionStrategyFactory, CommitAcknowledgementRetryStrategyFactory>()
            .AddInterceptors(commitFault)
            .Options;
        using (var initial = new LfDbContext(Options())) initial.Database.EnsureCreated();
        BatchRunStore Store() => new(new EfJsonLogStore(() => new LfDbContext(Options()), "batch_runs"),
            new EfJsonLogStore(() => new LfDbContext(Options()), "batch_run_logs"));
        var ai = Store();
        var fetch = Store();
        ai.StartRun(new BatchRun { HostName = "先前", StartedAt = DateTime.Now });

        long fetchId = 0;
        commitFault.LoseNextCommit(() => fetchId = fetch.StartRun(new BatchRun { HostName = "取數", StartedAt = DateTime.Now }));
        var aiId = ai.StartRun(new BatchRun { HostName = "AI", StartedAt = DateTime.Now });

        Assert.NotEqual(0, fetchId);   // 前提：別人真的在中間取了號
        Assert.NotEqual(fetchId, aiId);
        Assert.Equal(new[] { "AI", "先前", "取數" }, ai.GetRecentRuns(1, null).Select(r => r.HostName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void 降級寫回遇到提交確認遺失重放_次數只加一次()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var commitFault = new CommitAcknowledgementLossInterceptor();
        DbContextOptions<LfDbContext> Options() => new DbContextOptionsBuilder<LfDbContext>()
            .UseSqlite(connection)
            .ReplaceService<IExecutionStrategyFactory, CommitAcknowledgementRetryStrategyFactory>()
            .AddInterceptors(commitFault)
            .Options;
        using (var initial = new LfDbContext(Options())) initial.Database.EnsureCreated();
        LfDbContext Context() => new(Options());
        var store = new EfAnalysisRecordStore(Context, "sqlite-retry-test");

        var day = DateTime.Today.AddDays(-2);
        store.Append(new DailyAnalysisRecord
        {
            HostId = 201, Host = "RETRY-DEGRADED-HOST", Date = day, RiskLevel = RiskLevels.Medium,
            AiPending = true, TopIssues = []
        });
        var parent = Assert.Single(store.ReadRecent(day, 1));
        var prtgFingerprint = HostDayWorkflowFingerprint.PrtgInputFingerprint(parent);
        var degraded = new AiOutcome("規則層結論", "（AI 回覆經 1 次嘗試仍未通過 JSON 檢查，保留原文供參考）[]",
            string.Empty, string.Empty, RiskLevels.Medium, null, true, 0, new List<string>(), null,
            new List<CategoryDeepDive>(), InputPrtgFingerprint: prtgFingerprint, AiDegraded: true);

        // 第一次提交成功但確認遺失：策略整段重放，重放必須認得這是自己剛寫下的列，不能再 +1
        commitFault.FailAfterNextCommit();
        Assert.True(store.TryAttachAiResult(day, degraded, parent.RecordId,
            HostDayWorkflowFingerprint.ForRecord(parent), prtgFingerprint));

        using (var verify = Context())
        {
            var row = verify.DailyRecords.AsNoTracking().Single(r => r.HostId == 201);
            Assert.Equal(1, row.AiDegradedAttempts);
            Assert.True(row.AiPending);
            Assert.True(row.AiAnalyzed);
            Assert.Equal("規則層結論（AI 摘要待補，第 1 次）", row.Headline);
        }

        // 對照：沒有確認遺失時，第二次降級寫回才推進到 2
        var second = Assert.Single(store.ReadRecent(day, 1));
        var secondFingerprint = HostDayWorkflowFingerprint.PrtgInputFingerprint(second);
        Assert.True(store.TryAttachAiResult(day, degraded with { InputPrtgFingerprint = secondFingerprint }, second.RecordId,
            HostDayWorkflowFingerprint.ForRecord(second), secondFingerprint));
        using (var verify = Context())
        {
            var row = verify.DailyRecords.AsNoTracking().Single(r => r.HostId == 201);
            Assert.Equal(2, row.AiDegradedAttempts);
            Assert.Equal("規則層結論（AI 摘要待補，第 2 次）", row.Headline);
        }
    }

    [Fact]
    public void 降級寫回帶報告草稿_草稿以結論標題驗證指紋仍可寫入_且標題補後綴()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        DbContextOptions<LfDbContext> Options() => new DbContextOptionsBuilder<LfDbContext>().UseSqlite(connection).Options;
        using (var initial = new LfDbContext(Options())) initial.Database.EnsureCreated();
        LfDbContext Context() => new(Options());
        var store = new EfAnalysisRecordStore(Context, "sqlite-degraded-report");

        var day = DateTime.Today.AddDays(-2);
        store.Append(new DailyAnalysisRecord
        {
            HostId = 301, Host = "DEGRADED-REPORT-HOST", Date = day, RiskLevel = RiskLevels.High,
            AiPending = true, RiskReportPending = true, TopIssues = []
        });
        var parent = Assert.Single(store.ReadRecent(day, 1));
        var prtgFingerprint = HostDayWorkflowFingerprint.PrtgInputFingerprint(parent);

        // 報告草稿是以「結論標題、非待補、AiAnalyzed=true」的定案視角組出來的（RetryAiAsync 的 scratch）
        var scratch = new DailyAnalysisRecord
        {
            HostId = parent.HostId, Host = parent.Host, Date = parent.Date, LogSource = parent.LogSource,
            RiskLevel = parent.RiskLevel, RiskReportPending = parent.RiskReportPending, TopIssues = [],
            Headline = "規則層結論", Summary = "（AI 回覆經 1 次嘗試仍未通過 JSON 檢查，保留原文供參考）[]",
            AiAnalyzed = true, AiPending = false
        };
        var draft = new PreparedRiskReport(day, new HostKey { HostId = parent.HostId, HostName = parent.Host },
            $"{day:yyyy-MM-dd}_高風險_服務.txt", "degraded report content", new ReportMeta(RiskLevels.High, "服務"),
            prtgFingerprint, HostDayWorkflowFingerprint.ForReportInput(scratch));
        var degraded = new AiOutcome(scratch.Headline, scratch.Summary, string.Empty, string.Empty,
            RiskLevels.High, null, true, 0, new List<string>(), null, new List<CategoryDeepDive>(),
            InputPrtgFingerprint: prtgFingerprint, ReportDraft: draft, AiDegraded: true);

        Assert.True(store.TryAttachAiResult(day, degraded, parent.RecordId,
            HostDayWorkflowFingerprint.ForRecord(parent), prtgFingerprint));

        var saved = Assert.Single(store.ReadRecent(day, 1));
        Assert.Equal("規則層結論（AI 摘要待補，第 1 次）", saved.Headline);
        Assert.True(saved.AiPending);
        Assert.True(saved.AiAnalyzed);
        Assert.Equal(1, saved.AiDegradedAttempts);
        Assert.NotNull(saved.ReportFile);
        Assert.False(saved.RiskReportPending);
    }
}
