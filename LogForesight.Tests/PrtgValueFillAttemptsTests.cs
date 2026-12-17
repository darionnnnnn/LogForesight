using System.Data.Common;
using System.Diagnostics;
using LogForesight.Core.Models;
using LogForesight.Core.Persistence;
using LogForesight.Core.Persistence.Sql;
using LogForesight.Core.Service;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace LogForesight.Tests;

/// <summary>
/// 第 82 輪批次 B1：補抓紀錄表、已結算可用小時查詢、連帶清除、門檻版本。
/// </summary>
public sealed class PrtgValueFillAttemptsTests : IDisposable
{
    private readonly EfSqliteFixture _fx = new();
    private readonly ITestOutputHelper _out;
    private static readonly DateTime Day1 = new(2026, 11, 10);
    private static readonly DateTime Day2 = new(2026, 11, 11);

    public PrtgValueFillAttemptsTests(ITestOutputHelper output) => _out = output;

    public void Dispose() => _fx.Dispose();

    private EfPrtgStore Store() => new(_fx.NewContext);

    private void Seed(params PrtgValueRow[] rows)
    {
        using var ctx = _fx.NewContext();
        ctx.PrtgValues.AddRange(rows);
        ctx.SaveChanges();
    }

    private static PrtgValueRow Row(long sensor, DateTime periodStart, string quality, double? coverage = null) => new()
    {
        SensorObjid = sensor, PeriodStart = periodStart, AvgValue = 1, Quality = quality,
        Coverage = coverage, CreatedAt = periodStart
    };

    // ── 可用小時查詢 ─────────────────────────────────────────

    [Fact]
    public void 可用判定_ok與達標sampled計入_邊界兩側與其他品質不計()
    {
        Seed(
            Row(1, Day1.AddHours(0), PrtgDataQuality.Ok),
            Row(1, Day1.AddHours(1), PrtgDataQuality.Sampled, 75),
            Row(1, Day1.AddHours(2), PrtgDataQuality.Sampled, 74),
            Row(1, Day1.AddHours(3), PrtgDataQuality.NoData),
            Row(1, Day1.AddHours(4), PrtgDataQuality.Unknown));
        var r = Store().GetSettledUsableHours(new long[] { 1 }, Day1, Day1.AddDays(1), Day1.AddDays(2));
        Assert.Equal(2, r[(1, Day1)]);
    }

    [Fact]
    public void 已結算邊界_等於settledBefore不計_前一分鐘計入()
    {
        var settled = Day1.AddHours(10);
        Seed(
            Row(1, settled, PrtgDataQuality.Ok),
            Row(1, settled.AddMinutes(-1), PrtgDataQuality.Ok));
        var r = Store().GetSettledUsableHours(new long[] { 1 }, Day1, Day1.AddDays(1), settled);
        Assert.Equal(1, r[(1, Day1)]);
    }

    [Fact]
    public void 日期邊界_起日零點計入_迄日零點不計()
    {
        Seed(
            Row(1, Day1, PrtgDataQuality.Ok),
            Row(1, Day1.AddDays(1), PrtgDataQuality.Ok),
            Row(1, Day1.AddMinutes(-60), PrtgDataQuality.Ok));
        var r = Store().GetSettledUsableHours(new long[] { 1 }, Day1, Day1.AddDays(1), Day1.AddDays(5));
        Assert.Single(r);
        Assert.Equal(1, r[(1, Day1)]);
    }

    [Fact]
    public void 跨sensor與跨日_各自分開計_沒有可用列的不出現()
    {
        Seed(
            Row(1, Day1.AddHours(1), PrtgDataQuality.Ok), Row(1, Day1.AddHours(2), PrtgDataQuality.Ok),
            Row(1, Day2.AddHours(1), PrtgDataQuality.Ok),
            Row(2, Day1.AddHours(1), PrtgDataQuality.Ok),
            Row(2, Day2.AddHours(1), PrtgDataQuality.NoData),
            Row(3, Day1.AddHours(1), PrtgDataQuality.Ok));
        var r = Store().GetSettledUsableHours(new long[] { 1, 2 }, Day1, Day2.AddDays(1), Day2.AddDays(1));
        Assert.Equal(2, r[(1, Day1)]);
        Assert.Equal(1, r[(1, Day2)]);
        Assert.Equal(1, r[(2, Day1)]);
        Assert.False(r.ContainsKey((2, Day2)));
        Assert.False(r.Keys.Any(k => k.SensorObjid == 3));
        Assert.Equal(3, r.Count);
    }

    [Fact]
    public void sensor超過一批_結果正確()
    {
        const int sensors = 1_200;
        var rows = new List<PrtgValueRow>();
        for (var s = 1; s <= sensors; s++)
        {
            rows.Add(Row(s, Day1.AddHours(1), PrtgDataQuality.Ok));
            if (s % 2 == 0) rows.Add(Row(s, Day1.AddHours(2), PrtgDataQuality.Ok));
        }
        Seed(rows.ToArray());
        var ids = Enumerable.Range(1, sensors).Select(i => (long)i).ToArray();
        // 預設批次（500）與刻意縮小的批次都要得到同樣結果
        foreach (var batch in new[] { 500, 7 })
        {
            var r = Store().GetSettledUsableHours(ids, Day1, Day1.AddDays(1), Day1.AddDays(2), batch);
            Assert.Equal(sensors, r.Count);
            Assert.Equal(1, r[(1, Day1)]);
            Assert.Equal(2, r[(1_200, Day1)]);
            Assert.Equal(sensors / 2 * 2 + sensors / 2, r.Values.Sum());
        }
        Assert.Equal(sensors, Store().GetSettledUsableHours(ids, Day1, Day1.AddDays(1), Day1.AddDays(2)).Count);
    }

    [Fact]
    public void 空集合與空範圍_回空結果()
    {
        Seed(Row(1, Day1, PrtgDataQuality.Ok));
        Assert.Empty(Store().GetSettledUsableHours(Array.Empty<long>(), Day1, Day2, Day2));
        Assert.Empty(Store().GetSettledUsableHours(new long[] { 1 }, Day2, Day1, Day2));
    }

    [Fact]
    public void SQLServer翻譯_產生SQL且含GROUPBY()
    {
        var options = new DbContextOptionsBuilder<LfDbContext>()
            .UseSqlServer("Server=.;Database=LfTranslateOnly;Trusted_Connection=True;").Options;
        using var ctx = new LfDbContext(options);
        var sql = EfPrtgStore.BuildSettledUsableHoursQuery(ctx.PrtgValues, new long[] { 1, 2 },
            Day1, Day2, Day2).ToQueryString();
        Assert.Contains("GROUP BY", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("sensor_objid", sql);
        Assert.Contains("period_start", sql);
    }

    // ── 紀錄讀寫 ─────────────────────────────────────────────

    private static PrtgValueFillAttempt Attempt(long sensor, DateTime day, string result = PrtgFillAttemptResults.StillShort,
        DateTime? askedAt = null, int before = 3, int after = 5, bool settled = true) =>
        new(sensor, day, askedAt ?? day.AddDays(1).AddHours(2), result, settled, before, after);

    [Fact]
    public void 紀錄_寫入後讀得回_同主鍵第二次覆蓋()
    {
        var store = Store();
        store.SaveFillAttempt(Attempt(1, Day1, PrtgFillAttemptResults.StillShort, before: 3, after: 5, settled: false));
        store.SaveFillAttempt(Attempt(2, Day1));
        var first = store.GetFillAttempts(new long[] { 1 }, Day1, Day2);
        Assert.Equal(PrtgFillAttemptResults.StillShort, first[(1, Day1)].Result);
        Assert.False(first[(1, Day1)].DaySettled);
        Assert.Equal(3, first[(1, Day1)].UsableBefore);
        Assert.Equal(5, first[(1, Day1)].UsableAfter);

        var second = new PrtgValueFillAttempt(1, Day1, Day1.AddDays(2), PrtgFillAttemptResults.Filled, true, 5, 14);
        store.SaveFillAttempt(second);
        var all = store.GetFillAttempts(new long[] { 1, 2 }, Day1, Day2);
        Assert.Equal(2, all.Count);
        Assert.Equal(second, all[(1, Day1)]);
        using var ctx = _fx.NewContext();
        Assert.Equal(2, ctx.PrtgValueFillAttempts.Count());
    }

    [Fact]
    public void 紀錄_讀取依sensor與日期範圍篩選()
    {
        var store = Store();
        store.SaveFillAttempt(Attempt(1, Day1));
        store.SaveFillAttempt(Attempt(1, Day2));
        store.SaveFillAttempt(Attempt(2, Day1));
        var r = store.GetFillAttempts(new long[] { 1 }, Day1, Day2);
        Assert.Single(r);
        Assert.True(r.ContainsKey((1, Day1)));
    }

    [Fact]
    public void 紀錄_結果值不合法被拒()
    {
        Assert.Throws<ArgumentException>(() => Store().SaveFillAttempt(Attempt(1, Day1, "bogus")));
    }

    [Fact]
    public void PurgeFillAttemptsBefore_只刪之前的日子_邊界那天保留()
    {
        var store = Store();
        store.SaveFillAttempt(Attempt(1, Day1.AddDays(-2)));
        store.SaveFillAttempt(Attempt(2, Day1.AddDays(-1)));
        store.SaveFillAttempt(Attempt(1, Day1));
        store.SaveFillAttempt(Attempt(1, Day2));
        Assert.Equal(2, store.PurgeFillAttemptsBefore(Day1));
        var left = store.GetFillAttempts(new long[] { 1, 2 }, Day1.AddDays(-10), Day2.AddDays(1));
        Assert.Equal(new[] { Day1, Day2 }, left.Keys.Select(k => k.Day).OrderBy(d => d).ToArray());
    }

    [Fact]
    public void PurgeFillAttemptsBefore_分批與上限()
    {
        var store = Store();
        for (var i = 0; i < 10; i++) store.SaveFillAttempt(Attempt(i + 1, Day1.AddDays(-1)));
        Assert.Equal(6, store.PurgeFillAttemptsBefore(Day1, maxRows: 6, batchSize: 4));
        Assert.Equal(4, store.PurgeFillAttemptsBefore(Day1, maxRows: 100, batchSize: 3));
        using var ctx = _fx.NewContext();
        Assert.Empty(ctx.PrtgValueFillAttempts);
    }

    // ── 連帶清除 ─────────────────────────────────────────────

    [Fact]
    public void 保留期清除_過期日的紀錄消失_未過期的保留()
    {
        var store = Store();
        var expired = DateTime.Today.AddDays(-30);
        var kept = DateTime.Today.AddDays(-5);
        store.SaveFillAttempt(Attempt(1, expired));
        store.SaveFillAttempt(Attempt(1, kept));
        store.Prune(7);
        var left = store.GetFillAttempts(new long[] { 1 }, DateTime.Today.AddDays(-60), DateTime.Today);
        Assert.Equal(kept, Assert.Single(left).Key.Day);
    }

    [Fact]
    public void 範圍清除_該sensor的紀錄消失_其他sensor保留()
    {
        var dir = Path.Combine(Path.GetTempPath(), "lf-fill-purge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var backend = new StorageBackend(new StorageSettings
            {
                Type = "Sqlite", ConnectionString = $"Data Source={Path.Combine(dir, "t.db")}"
            }, dir);
            var now = new DateTimeOffset(2026, 10, 14, 8, 0, 0, TimeSpan.Zero);
            var prtg = backend.PrtgStore();
            prtg.UpsertDevices(new[]
            {
                new PrtgDeviceRow { Objid = 1, Name = "kept", Ip = "10.0.0.1" },
                new PrtgDeviceRow { Objid = 2, Name = "purged", Ip = "10.0.0.2" }
            }, now.LocalDateTime);
            prtg.UpsertSensors(new[]
            {
                new PrtgSensorRow { Objid = 11, DeviceObjid = 1, Name = "k" },
                new PrtgSensorRow { Objid = 22, DeviceObjid = 2, Name = "p" }
            }, now.LocalDateTime);
            using (var c = backend.CreateContext())
            {
                foreach (var s in new long[] { 11, 22 })
                    c.PrtgValues.Add(new PrtgValueRow
                    {
                        SensorObjid = s, PeriodStart = new DateTime(2026, 10, 1, 1, 0, 0), AvgValue = 1,
                        Quality = PrtgDataQuality.Ok, CreatedAt = now.LocalDateTime
                    });
                c.SaveChanges();
            }
            foreach (var s in new long[] { 11, 22 })
                prtg.SaveFillAttempt(Attempt(s, new DateTime(2026, 10, 1)));

            var jobs = prtg.ScopePurgeJobs();
            var keep = new HashSet<long> { 1 };
            var preview = jobs.CreatePreview(7, 3, null, "fp", keep, 1, now);
            var accepted = jobs.Accept(preview.JobId, 7, 3, null, "fp", now.AddMinutes(1));
            var done = jobs.RunBatch(accepted.JobId, accepted.Revision, "fp", now.AddMinutes(2));
            Assert.Equal("complete", done.Status);

            var left = prtg.GetFillAttempts(new long[] { 11, 22 }, new DateTime(2026, 9, 1), new DateTime(2026, 11, 1));
            Assert.Equal(11L, Assert.Single(left).Key.SensorObjid);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    // ── 門檻版本 ─────────────────────────────────────────────

    [Fact]
    public void 門檻版本_首次升級寫入存值_相同時表不動_不同時清空並更新()
    {
        var thresholdText = $"{PrtgValueAssessment.MinDailyUsableHours}/{PrtgValueGap.SettledFillTargetHours}";
        Assert.Equal(thresholdText, SchemaUpgrader.FillAttemptThresholdText);
        using (var ctx = _fx.NewContext()) SchemaUpgrader.Upgrade(ctx);
        Assert.Equal(thresholdText, ReadStored());

        Store().SaveFillAttempt(Attempt(1, Day1));
        using (var ctx = _fx.NewContext()) SchemaUpgrader.Upgrade(ctx);
        using (var ctx = _fx.NewContext()) Assert.Single(ctx.PrtgValueFillAttempts);

        using (var ctx = _fx.NewContext())
        {
            ctx.Blobs.Single(b => b.BlobKey == SchemaUpgrader.FillAttemptThresholdBlobKey).Content = "999";
            ctx.SaveChanges();
        }
        using (var ctx = _fx.NewContext()) SchemaUpgrader.Upgrade(ctx);
        using (var ctx = _fx.NewContext()) Assert.Empty(ctx.PrtgValueFillAttempts);
        Assert.Equal(thresholdText, ReadStored());
    }

    [Fact]
    public void C3_升級自只記有效日門檻的存值_清空紀錄_已結算日的補齊目標改變也要重問()
    {
        using (var ctx = _fx.NewContext()) SchemaUpgrader.Upgrade(ctx);
        Store().SaveFillAttempt(Attempt(1, Day1));
        using (var ctx = _fx.NewContext())
        {
            // 補齊目標進存值之前的格式：只有有效日門檻
            ctx.Blobs.Single(b => b.BlobKey == SchemaUpgrader.FillAttemptThresholdBlobKey).Content =
                PrtgValueAssessment.MinDailyUsableHours.ToString(System.Globalization.CultureInfo.InvariantCulture);
            ctx.SaveChanges();
        }
        using (var ctx = _fx.NewContext()) SchemaUpgrader.Upgrade(ctx);
        using (var ctx = _fx.NewContext()) Assert.Empty(ctx.PrtgValueFillAttempts);
        Assert.Equal(SchemaUpgrader.FillAttemptThresholdText, ReadStored());
    }

    private string? ReadStored()
    {
        using var ctx = _fx.NewContext();
        return ctx.Blobs.AsNoTracking().SingleOrDefault(b => b.BlobKey == SchemaUpgrader.FillAttemptThresholdBlobKey)?.Content;
    }

    [Fact]
    public void 升級自沒有這張表的資料庫_表存在且為空()
    {
        using (var ctx = _fx.NewContext())
            ctx.Database.ExecuteSqlRaw("DROP TABLE IF EXISTS lf_prtg_value_fill_attempts");
        using (var ctx = _fx.NewContext()) SchemaUpgrader.Upgrade(ctx);
        using var verify = _fx.NewContext();
        Assert.Empty(verify.PrtgValueFillAttempts);
    }

    // ── 不進診斷資料傳輸 ─────────────────────────────────────

    [Fact]
    public void 診斷匯出與匯入_不包含補抓紀錄表_本站台的作業狀態不是量測資料()
    {
        var root = AppContext.BaseDirectory;
        var dir = new DirectoryInfo(root);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var service = Path.Combine(dir!.FullName, "LogForesight.Core", "Service");
        var files = Directory.GetFiles(service, "PrtgDiagnostic*.cs")
            .Concat(Directory.GetFiles(service, "PrtgDataTransfer*.cs"))
            .Concat(Directory.GetFiles(service, "PrtgLegacyJsonTransfer*.cs"))
            .Concat(Directory.GetFiles(Path.Combine(dir.FullName, "LogForesight.Core", "Persistence", "Sql"), "EfPrtgTransferStore.cs"))
            .ToList();
        Assert.NotEmpty(files);
        foreach (var f in files)
        {
            var text = File.ReadAllText(f);
            Assert.DoesNotContain("PrtgValueFillAttempt", text);
            Assert.DoesNotContain("fill_attempts", text);
        }
    }

    // ── 規模壓測（LF_SCALE_BENCH=1 才跑）──────────────────────

    private sealed class CountingInterceptor : DbCommandInterceptor
    {
        public int Reads;
        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Interlocked.Increment(ref Reads);
            return result;
        }
    }

    [ScaleFact]
    public void 規模_一萬五千顆sensor_三十五天_已結算可用小時查詢()
    {
        const int sensors = 15_000, days = 35;
        var dir = Path.Combine(Path.GetTempPath(), "lf-fill-scale-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "scale.db");
        var counter = new CountingInterceptor();
        try
        {
            var plain = new DbContextOptionsBuilder<LfDbContext>().UseSqlite($"Data Source={dbPath}").Options;
            using (var ctx = new LfDbContext(plain)) { ctx.Database.EnsureCreated(); }
            var start = new DateTime(2026, 10, 1);
            var sw = Stopwatch.StartNew();
            using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                conn.Open();
                using var tx = conn.BeginTransaction();
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO lf_prtg_values (sensor_objid, period_start, avg_value, quality, created_at) VALUES ($s,$p,1,'ok',$c)";
                var ps = cmd.Parameters.Add("$s", SqliteType.Integer);
                var pp = cmd.Parameters.Add("$p", SqliteType.Text);
                var pc = cmd.Parameters.Add("$c", SqliteType.Text);
                for (var s = 1; s <= sensors; s++)
                    for (var d = 0; d < days; d++)
                    {
                        ps.Value = s;
                        pp.Value = start.AddDays(d).AddHours(d % 24).ToString("yyyy-MM-dd HH:mm:ss");
                        pc.Value = "2026-11-30 00:00:00";
                        cmd.ExecuteNonQuery();
                    }
                tx.Commit();
            }
            _out.WriteLine($"布置 {sensors * days:N0} 列耗時 {sw.Elapsed.TotalSeconds:F1} 秒");

            var tracked = new DbContextOptionsBuilder<LfDbContext>().UseSqlite($"Data Source={dbPath}")
                .AddInterceptors(counter).Options;
            var store = new EfPrtgStore(() => new LfDbContext(tracked));
            var ids = Enumerable.Range(1, sensors).Select(i => (long)i).ToArray();
            sw.Restart();
            var r = store.GetSettledUsableHours(ids, start, start.AddDays(days), start.AddDays(days + 1));
            sw.Stop();
            _out.WriteLine($"查詢耗時 {sw.Elapsed.TotalSeconds:F2} 秒；送出 SQL {counter.Reads} 次；結果 {r.Count:N0} 個 sensor 日");
            Assert.Equal(sensors * days, r.Count);
            Assert.True(sw.Elapsed.TotalSeconds < 60, $"查詢 {sw.Elapsed.TotalSeconds:F1} 秒，超過 60 秒");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [ScaleFact]
    public void 規模_一萬五千顆sensor_整窗缺口掃描()
    {
        // 補抓服務每小時重掃整個範圍（docs/PRTG-SPEC.md §3d），這裡量整個 Scan：
        // 逐日目標解析（36 天）＋可用小時與紀錄查詢＋規劃。每個 sensor 日只有 1 個可用小時，全部都是缺口（最壞情況）。
        const int sensors = 15_000, perDevice = 10;
        var dir = Path.Combine(Path.GetTempPath(), "lf-scan-scale-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "scale.db");
        var counter = new CountingInterceptor();
        try
        {
            var plain = new DbContextOptionsBuilder<LfDbContext>().UseSqlite($"Data Source={dbPath}").Options;
            using (var ctx = new LfDbContext(plain)) { ctx.Database.EnsureCreated(); }
            var now = new DateTime(2026, 12, 1, 15, 0, 0);
            var today = now.Date;
            var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(now, TimeSpan.Zero));
            clock.SetLocalTimeZone(TimeZoneInfo.Utc);
            var setupStore = new EfPrtgStore(() => new LfDbContext(plain));
            var devices = sensors / perDevice;
            setupStore.ReplaceHostMapForDate(today, Enumerable.Range(1, devices).Select(d => new PrtgHostMapRow
                { DeviceObjid = d, HostId = d, MapStatus = PrtgMapStatus.Ok }).ToArray());
            setupStore.UpsertSensors(Enumerable.Range(1, sensors).Select(s => new PrtgSensorRow
                { Objid = s, DeviceObjid = (s - 1) / perDevice + 1, Name = $"s{s}", SensorType = "diskfree" }).ToArray(), DateTime.Now);
            using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                conn.Open();
                using var tx = conn.BeginTransaction();
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO lf_prtg_values (sensor_objid, period_start, avg_value, quality, created_at) VALUES ($s,$p,1,'ok',$c)";
                var ps = cmd.Parameters.Add("$s", SqliteType.Integer);
                var pp = cmd.Parameters.Add("$p", SqliteType.Text);
                var pc = cmd.Parameters.Add("$c", SqliteType.Text);
                for (var s = 1; s <= sensors; s++)
                    for (var d = 1; d <= 35; d++)
                    {
                        ps.Value = s;
                        pp.Value = today.AddDays(-d).AddHours(3).ToString("yyyy-MM-dd HH:mm:ss");
                        pc.Value = "2026-11-30 00:00:00";
                        cmd.ExecuteNonQuery();
                    }
                tx.Commit();
            }

            var tracked = new DbContextOptionsBuilder<LfDbContext>().UseSqlite($"Data Source={dbPath}")
                .AddInterceptors(counter).Options;
            var store = new EfPrtgStore(() => new LfDbContext(tracked));
            var records = new EfAnalysisRecordStore(() => new LfDbContext(tracked), "test");
            var managedBefore = GC.GetTotalAllocatedBytes(precise: true);
            var sw = Stopwatch.StartNew();
            var plan = PrtgValueGapScanner.Scan(store, records, ["diskfree"], 180, Array.Empty<KnownIssueRule>(), clock);
            sw.Stop();
            var allocatedMb = (GC.GetTotalAllocatedBytes(precise: true) - managedBefore) / (1024 * 1024);
            _out.WriteLine($"整窗掃描耗時 {sw.Elapsed.TotalSeconds:F2} 秒；送出 SQL {counter.Reads} 次；配置約 {allocatedMb:N0} MiB；缺口總數 {plan.TotalGaps:N0}；清單 {plan.Items.Count} 筆");
            Assert.Equal(sensors * 36, plan.TotalGaps);
            Assert.True(sw.Elapsed.TotalSeconds < 60, $"整窗掃描 {sw.Elapsed.TotalSeconds:F1} 秒，超過 60 秒");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [ScaleFact]
    public void 規模_一萬五千顆sensor_整窗缺口掃描_紀錄表滿載()
    {
        // 紀錄表上限「感測器數 × 範圍天數」：每顆 sensor 過去 35 天都有一筆「補抓後 0」的紀錄（525,000 筆），
        // 掃描要把範圍內紀錄全部讀進來判定「最多問兩次」與「停止回報」。結果應是全部停止回報、沒有可挑的缺口。
        const int sensors = 15_000, perDevice = 10;
        var dir = Path.Combine(Path.GetTempPath(), "lf-scan-scale-att-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "scale.db");
        var counter = new CountingInterceptor();
        try
        {
            var plain = new DbContextOptionsBuilder<LfDbContext>().UseSqlite($"Data Source={dbPath}").Options;
            using (var ctx = new LfDbContext(plain)) { ctx.Database.EnsureCreated(); }
            var now = new DateTime(2026, 12, 1, 15, 0, 0);
            var today = now.Date;
            var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(now, TimeSpan.Zero));
            clock.SetLocalTimeZone(TimeZoneInfo.Utc);
            var setupStore = new EfPrtgStore(() => new LfDbContext(plain));
            var devices = sensors / perDevice;
            setupStore.ReplaceHostMapForDate(today, Enumerable.Range(1, devices).Select(d => new PrtgHostMapRow
                { DeviceObjid = d, HostId = d, MapStatus = PrtgMapStatus.Ok }).ToArray());
            setupStore.UpsertSensors(Enumerable.Range(1, sensors).Select(s => new PrtgSensorRow
                { Objid = s, DeviceObjid = (s - 1) / perDevice + 1, Name = $"s{s}", SensorType = "diskfree" }).ToArray(), DateTime.Now);
            using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                conn.Open();
                using var tx = conn.BeginTransaction();
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO lf_prtg_value_fill_attempts (sensor_objid, day, asked_at, result, day_settled, usable_before, usable_after) VALUES ($s,$d,$a,'still_short',1,0,0)";
                var ps = cmd.Parameters.Add("$s", SqliteType.Integer);
                var pd = cmd.Parameters.Add("$d", SqliteType.Text);
                var pa = cmd.Parameters.Add("$a", SqliteType.Text);
                for (var s = 1; s <= sensors; s++)
                    for (var d = 1; d <= 35; d++)
                    {
                        ps.Value = s;
                        pd.Value = today.AddDays(-d).ToString("yyyy-MM-dd HH:mm:ss");
                        pa.Value = today.AddDays(-d + 1).ToString("yyyy-MM-dd HH:mm:ss");
                        cmd.ExecuteNonQuery();
                    }
                tx.Commit();
            }

            var tracked = new DbContextOptionsBuilder<LfDbContext>().UseSqlite($"Data Source={dbPath}")
                .AddInterceptors(counter).Options;
            var store = new EfPrtgStore(() => new LfDbContext(tracked));
            var records = new EfAnalysisRecordStore(() => new LfDbContext(tracked), "test");
            var managedBefore = GC.GetTotalAllocatedBytes(precise: true);
            var sw = Stopwatch.StartNew();
            var plan = PrtgValueGapScanner.Scan(store, records, ["diskfree"], 180, Array.Empty<KnownIssueRule>(), clock);
            sw.Stop();
            var allocatedMb = (GC.GetTotalAllocatedBytes(precise: true) - managedBefore) / (1024 * 1024);
            _out.WriteLine($"紀錄表滿載整窗掃描耗時 {sw.Elapsed.TotalSeconds:F2} 秒；送出 SQL {counter.Reads} 次；配置約 {allocatedMb:N0} MiB；缺口總數 {plan.TotalGaps:N0}；停止回報 {plan.StoppedSensors:N0} 顆");
            Assert.Equal(0, plan.TotalGaps);
            Assert.Equal(sensors, plan.StoppedSensors);
            Assert.True(sw.Elapsed.TotalSeconds < 60, $"整窗掃描 {sw.Elapsed.TotalSeconds:F1} 秒，超過 60 秒");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }
}
