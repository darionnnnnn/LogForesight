using System.Diagnostics;
using System.Text.Json;
using LogForesight.Core.Configuration;
using LogForesight.Core.Persistence;
using LogForesight.Core.Persistence.Sql;
using LogForesight.Core.Service;
using LogForesight.Web.Services;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 第 82 輪批次 D0／E0：診斷匯出的「升級期機制完成狀態」與「儀表板摘要分段耗時」兩節。
/// D0 用真的 SQLite 後端布置各機制的完成依據，讀的是既有狀態 API；E0 的服務層行為（命中快取不計）在
/// <c>DashboardServiceTests</c>，這裡只驗匯出端。
/// </summary>
public class UpgradeMechanismExportTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "lf-upgrade-mech-" + Guid.NewGuid().ToString("N"));
    private readonly StorageBackend _backend;

    public UpgradeMechanismExportTests()
    {
        Directory.CreateDirectory(_directory);
        _backend = new StorageBackend(new StorageSettings { Type = "Sqlite" }, _directory);
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch (IOException) { /* SQLite 連線池可能仍占用檔案 */ }
    }

    private static IssueFirstSeenSeedProgress SeedDone() => new() { State = IssueFirstSeenSeedStates.Completed };

    /// <summary>把八組機制的完成依據都布置成已完成（全新安裝＋跑完各回填），回傳站台用的登錄表</summary>
    private UpgradeMechanismRegistry AllDoneRegistry(Func<IssueFirstSeenSeedProgress?>? seed = null)
    {
        var ct = CancellationToken.None;
        var top = _backend.TopIssueBackfiller();
        top.Run(ct);
        top.RunRiskySourceKeys(_backend.RiskyEventStore(), ct);
        _backend.PermissionChangeReparser.Run(ct);
        _backend.PermissionLegacySummaryCleanupState.Update(s => s.Completed = true);
        _backend.PermissionChangeDedupeBackfiller().Run(ct);
        return UpgradeMechanismRegistry.ForSite(
            _backend, top, new WorkOrderBackfiller(_backend.WorkOrderStore()), _backend.DailyRecordBackfiller(),
            seed ?? SeedDone);
    }

    private static Dictionary<string, UpgradeMechanismRow> ByName(UpgradeMechanismRegistry r) =>
        r.Read().ToDictionary(x => x.Mechanism, StringComparer.Ordinal);

    [Fact]
    public void 全部完成_八列都在_第八組是no_flag且依據值是目前版本()
    {
        var rows = AllDoneRegistry().Read();

        Assert.Equal(8, rows.Count);
        var notDone = rows.Where(r => r.Status != UpgradeMechanismStatus.Completed && r.Status != UpgradeMechanismStatus.NoFlag).ToList();
        Assert.True(notDone.Count == 0, string.Join("; ", notDone.Select(r => $"{r.Mechanism}={r.Status}({r.Evidence})")));

        var eighth = Assert.Single(rows, r => r.Status == UpgradeMechanismStatus.NoFlag);
        Assert.Equal(BuildVersion.Current.Label, eighth.Evidence);
        Assert.Equal(7, rows.Count(r => r.Status == UpgradeMechanismStatus.Completed));
    }

    [Fact]
    public void 其中一組未完成_該列是pending_其他列不受影響()
    {
        var registry = AllDoneRegistry();
        // 權限異動的舊彙總清理尚未完成（旗標退回）
        _backend.PermissionLegacySummaryCleanupState.Update(s => s.Completed = false);

        var rows = ByName(registry);
        Assert.Equal(8, rows.Count);
        Assert.Equal(UpgradeMechanismStatus.Pending, rows["PermissionChangeMigrators"].Status);
        Assert.Equal(7, rows.Values.Count(r => r.Status != UpgradeMechanismStatus.Pending));
        Assert.Equal(UpgradeMechanismStatus.Completed, rows["HandlingBlobMigrator"].Status);
    }

    [Fact]
    public void 依據讀取擲例外_該列是undeterminable_不是completed()
    {
        var registry = AllDoneRegistry(seed: () => throw new InvalidOperationException("測試用：讀不到"));

        var rows = ByName(registry);
        Assert.Equal(8, rows.Count);
        var seedRow = rows["IssueFirstSeenSeedHostedService"];
        Assert.Equal(UpgradeMechanismStatus.Undeterminable, seedRow.Status);
        // 例外原文不進結果（只有型別名稱）
        Assert.DoesNotContain("讀不到", seedRow.Evidence);
        Assert.Equal(UpgradeMechanismStatus.Completed, rows["HandlingBlobMigrator"].Status);
    }

    [Fact]
    public void 首見日種子_行程重啟後尚未回報是undeterminable_失敗是pending_完成與略過是completed()
    {
        UpgradeMechanismRow Seed(string state) => ByName(AllDoneRegistry(() => new IssueFirstSeenSeedProgress { State = state }))["IssueFirstSeenSeedHostedService"];

        Assert.Equal(UpgradeMechanismStatus.Undeterminable, Seed(IssueFirstSeenSeedStates.NotStarted).Status);
        Assert.Equal(UpgradeMechanismStatus.Undeterminable, Seed(IssueFirstSeenSeedStates.Running).Status);
        Assert.Equal(UpgradeMechanismStatus.Pending, Seed(IssueFirstSeenSeedStates.Failed).Status);
        Assert.Equal(UpgradeMechanismStatus.Completed, Seed(IssueFirstSeenSeedStates.Completed).Status);
        Assert.Equal(UpgradeMechanismStatus.Completed, Seed(IssueFirstSeenSeedStates.Skipped).Status);
    }

    [Fact]
    public void 登錄表單列擲例外_不影響其他列()
    {
        var registry = new UpgradeMechanismRegistry(new[]
        {
            new UpgradeMechanismEntry("A", () => new UpgradeMechanismReading(UpgradeMechanismStatus.Completed, "ok")),
            new UpgradeMechanismEntry("B", () => throw new InvalidOperationException("boom")),
        });
        var rows = registry.Read();
        Assert.Equal(UpgradeMechanismStatus.Completed, rows[0].Status);
        Assert.Equal(UpgradeMechanismStatus.Undeterminable, rows[1].Status);
    }

    // ── 匯出端 ──────────────────────────────────────────────────────────────

    private static (JsonDocument Doc, byte[] Bytes) Export(
        UpgradeMechanismRegistry? registry, DashboardBodyTimings? timings)
    {
        using var h = new RunExportHarness();
        var service = new RunExportService(h.Runs, h.Monitor, h.Settings, h.Schedule, h.Hosts, h.Records,
            () => h.Factory.Create(), upgradeMechanisms: registry, dashboardTimings: timings);
        var result = service.Build(14, CancellationToken.None); // 結果掃描失敗會擲例外
        return (JsonDocument.Parse(result.Bytes), result.Bytes);
    }

    [Fact]
    public void 匯出_升級期機制八列_通過結果掃描()
    {
        var (doc, _) = Export(AllDoneRegistry(), new DashboardBodyTimings());
        using (doc)
        {
            var rows = doc.RootElement.GetProperty("upgradeMechanisms").EnumerateArray().ToList();
            Assert.Equal(8, rows.Count);
            Assert.All(rows, r => Assert.Contains(r.GetProperty("status").GetString(),
                new[] { "completed", "pending", "undeterminable", "no-flag" }));
            Assert.Contains(rows, r => r.GetProperty("status").GetString() == "no-flag"
                                       && r.GetProperty("evidence").GetString() == BuildVersion.Current.Label);
        }
    }

    [Fact]
    public void 匯出_沒接登錄表時機制節是空陣列_沒接統計時分段節仍在且標示未接上()
    {
        var (doc, _) = Export(null, null);
        using (doc)
        {
            Assert.Empty(doc.RootElement.GetProperty("upgradeMechanisms").EnumerateArray());
            var t = doc.RootElement.GetProperty("dashboardBodyTimings");
            Assert.False(t.GetProperty("attached").GetBoolean());
            Assert.Equal(0, t.GetProperty("misses").GetInt64());
        }
    }

    [Fact]
    public void 匯出_分段耗時一次都沒有未命中_節存在_次數0_耗時是null不是0()
    {
        var (doc, _) = Export(null, new DashboardBodyTimings());
        using (doc)
        {
            var t = doc.RootElement.GetProperty("dashboardBodyTimings");
            Assert.True(t.GetProperty("attached").GetBoolean());
            Assert.Equal(0, t.GetProperty("misses").GetInt64());
            var overall = t.GetProperty("overall");
            Assert.Equal(0, overall.GetProperty("count").GetInt64());
            Assert.Equal(JsonValueKind.Null, overall.GetProperty("maxMs").ValueKind);
            var stages = t.GetProperty("stages").EnumerateArray().ToList();
            Assert.Equal(DashboardBodyTimings.StageNames.Count, stages.Count);
            Assert.All(stages, s =>
            {
                Assert.Equal(0, s.GetProperty("count").GetInt64());
                Assert.Equal(JsonValueKind.Null, s.GetProperty("avgMs").ValueKind);
            });
        }
    }

    [Fact]
    public void 匯出_分段耗時有資料時帶出次數_最大那次的主機數與天數_通過結果掃描()
    {
        var timings = new DashboardBodyTimings();
        var start = Stopwatch.GetTimestamp();
        var lap = start;
        foreach (var stage in DashboardBodyTimings.StageNames) lap = timings.Lap(stage, lap);
        timings.RecordOverall(start, 321, 30);

        var (doc, _) = Export(null, timings);
        using (doc)
        {
            var t = doc.RootElement.GetProperty("dashboardBodyTimings");
            Assert.Equal(1, t.GetProperty("misses").GetInt64());
            var overall = t.GetProperty("overall");
            Assert.Equal(321, overall.GetProperty("maxVisibleHosts").GetInt32());
            Assert.Equal(30, overall.GetProperty("maxDays").GetInt32());
            var stageSum = t.GetProperty("stages").EnumerateArray().Sum(s => s.GetProperty("lastMs").GetDouble());
            Assert.True(stageSum <= overall.GetProperty("lastMs").GetDouble() + 0.001);
        }
    }

    [Fact]
    public void 分段耗時_並發寫入不遺失次數()
    {
        var timings = new DashboardBodyTimings();
        Parallel.For(0, 200, _ =>
        {
            var s = Stopwatch.GetTimestamp();
            timings.Lap("topIssues", s);
            timings.RecordOverall(s, 5, 7);
        });
        var snap = timings.Snapshot();
        Assert.Equal(200, snap.Misses);
        Assert.Equal(200, snap.Stages.Single(x => x.Name == "topIssues").Count);
    }
}
