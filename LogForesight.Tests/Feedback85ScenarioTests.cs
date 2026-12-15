using LogForesight.Core.Models;
using LogForesight.Core.Persistence;
using LogForesight.Core.Persistence.Sql;
using LogForesight.Core.Service;
using LogForesight.Web.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 第 85 輪四個端到端情境（docs/archive/FEEDBACK-85-PLAN.md §8 Z-1～Z-4）：把涵蓋區間（A1）、現況對帳（A2）、日初延續與起點標示（A3）、
/// 停跑日補評估（A4）、站台連續性（C1）、數值缺口（C3）串起來，以「模擬 PRTG 同儕＋夜間趟」跑多日。
/// 時間全用固定日期，不依賴真實「今天」。
/// 夜間趟模擬的步驟與正式路徑一致：查詢起點（<see cref="PrtgStateCoverage.ResumeFrom"/>）→ 取回 PRTG 訊息 → 寫涵蓋區間
/// → 同步鏡像 → 依現況對帳補觀測列。HTTP 取數本身由 PrtgFetchServiceTests.A1_* 涵蓋，這裡不起 HTTP。
/// </summary>
[Collection("KnownIssueCatalogState")]
public sealed class Feedback85ScenarioTests : IDisposable
{
    private const long Device = 10;
    private const string Tz = "Taipei Standard Time";
    private readonly EfSqliteFixture _fx = new();

    public void Dispose()
    {
        _fx.Dispose();
        GC.SuppressFinalize(this);
    }

    private sealed record Msg(long Sensor, DateTime At, string Status);

    private sealed record TripResult(DateTime From, int Resets, PrtgReconcileResult Reconcile);

    /// <summary>PRTG 同儕（訊息清單與各 sensor 的起始狀態）加上站台一側的 store；Trip 是一次夜間取數。</summary>
    private sealed class Site
    {
        public readonly EfPrtgStore Store;
        public readonly PrtgStateCoverageStore Coverage;
        public readonly List<Msg> Peer = new();
        public readonly Dictionary<long, (string Name, string Type, string Initial)> Sensors = new();

        private readonly Func<LfDbContext> _factory;

        public Site(Func<LfDbContext> factory)
        {
            _factory = factory;
            Store = new EfPrtgStore(factory);
            Coverage = new PrtgStateCoverageStore(new EfJsonBlobStore(factory, PrtgStateCoverageStore.BlobKey));
        }

        public void AddSensor(long id, string name, string type, string initial) => Sensors[id] = (name, type, initial);

        /// <summary>PRTG 此刻的狀態：最後一筆不晚於 at 的訊息，沒有訊息就是起始狀態。</summary>
        private string MirrorStatus(long sensor, DateTime at) =>
            Peer.Where(m => m.Sensor == sensor && m.At <= at).OrderBy(m => m.At).LastOrDefault()?.Status ?? Sensors[sensor].Initial;

        public TripResult Trip(DateTime t)
        {
            var requested = t.Date.AddDays(-1);
            var from = PrtgStateCoverage.ResumeFrom(requested, t.Date, Coverage.GetAll().GetValueOrDefault(Device), t.Date);

            // 取回 [from, t] 的訊息（逐裝置查詢，起點由 ResumeFrom 決定）
            var fetched = Peer.Where(m => m.At >= from && m.At <= t)
                .Select(m => new PrtgStateChangeRow { SensorObjid = m.Sensor, ChangedAt = m.At, Status = m.Status, Quality = PrtgDataQuality.Ok, CreatedAt = t })
                .ToList();
            if (fetched.Count > 0) Store.AppendStateChanges(fetched);
            var resets = Coverage.Apply(new Dictionary<long, PrtgCoverageSpan>
            {
                [Device] = PrtgStateCoverage.Fetched(from, t.Date, t.AddMinutes(1), t.Date)
            }, t);

            // 結構同步：鏡像寫入 PRTG 此刻的狀態
            Store.UpsertDevices(new[] { new PrtgDeviceRow { Objid = Device, Name = "DEV-A", Ip = "192.168.9.1" } }, t);
            Store.UpsertSensors(Sensors.Select(s => new PrtgSensorRow
            {
                Objid = s.Key, DeviceObjid = Device, Name = s.Value.Name, SensorType = s.Value.Type, Status = MirrorStatus(s.Key, t)
            }).ToList(), t);

            // 依現況對帳
            var last = Store.GetLastStateChanges(Sensors.Keys.ToList(), t.AddDays(-120), t.AddDays(1))
                .ToDictionary(kv => kv.Key, kv => new PrtgLastState(kv.Key, kv.Value.ChangedAt, kv.Value.Status, kv.Value.Quality));
            var reconcile = PrtgStateReconciler.Reconcile(Store.GetMirrorSensorStates(new[] { Device }), last, Coverage.GetAll(), t.AddMinutes(-1), t);
            if (reconcile.Rows.Count > 0) Store.AppendStateChanges(reconcile.Rows);
            return new TripResult(from, resets, reconcile);
        }

        private static readonly List<KnownIssueRule> Rules = new()
        {
            new() { Id = "d", Platform = "prtg", Enabled = true, PrtgRuleCode = PrtgRuleEvaluator.RuleDown, PrtgThreshold = 1 },
            new() { Id = "w", Platform = "prtg", Enabled = true, PrtgRuleCode = PrtgRuleEvaluator.RuleWarning, PrtgThreshold = 1 }
        };

        /// <summary>以每日管線同一份輸入評估某資料日（延續列走涵蓋區間）。</summary>
        public List<PrtgFinding> Evaluate(DateTime day)
        {
            var statuses = Store.GetSensorStatuses();
            var inputs = statuses.Select(s => new PrtgSensorStatusInput(s.Objid, s.DeviceObjid, s.Status, s.SensorType, s.Category)).ToList();
            var window = new PrtgStateChangeWindow(Store, null, Coverage);
            return PrtgRuleEvaluator.Evaluate(day, window.ForDay(day), statuses.ToDictionary(s => s.Objid, s => s.DeviceObjid), inputs,
                Rules, statuses.ToDictionary(s => s.Objid, s => s.SensorName), new Dictionary<long, string> { [Device] = "DEV-A" }, false).ToList();
        }

        public PrtgFinding? Hit(DateTime day, long sensor, string rule) =>
            Evaluate(day).FirstOrDefault(f => f.SensorObjid == sensor && f.RuleCode == rule);

        public List<PrtgStateChangeRow> AllRows()
        {
            using var db = _factory();
            return db.PrtgStateChanges.AsNoTracking().ToList();
        }
    }

    private Site NewSite() => new(_fx.NewContext);

    private sealed class MutableClock(DateTime localNow) : TimeProvider
    {
        public DateTime Now { get; set; } = localNow;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Local;
        public override DateTimeOffset GetUtcNow() =>
            new(TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(Now, DateTimeKind.Unspecified), TimeZoneInfo.Local));
    }

    private SiteContinuityStore ContinuityStore() => new(new EfJsonBlobStore(_fx.NewContext, SiteContinuityStore.BlobKey));

    private static BatchRun NightlyRun(DateTime dataDay, long id) => new()
    {
        RunId = id,
        StartedAt = dataDay.AddDays(1).AddHours(2),
        Trigger = "schedule",
        FinishedAt = dataDay.AddDays(1).AddHours(2).AddMinutes(30),
        PrtgDays = new List<PrtgDayStat> { new(dataDay, BatchRun.PrtgOutcomeSuccess, 0, 0, true, 0, 0, 0, NeedsReevaluation: false) }
    };

    // ───────────────────────────────────────────────────────────────
    // Z-1 全新站台：一顆 sensor 早已 Warning 且 PRTG 沒有訊息
    // ───────────────────────────────────────────────────────────────

    [Fact]
    public void Z1_全新站台_第一趟寫觀測列且不評估啟用前_第二趟起每天命中且Down明細標起點不明()
    {
        var site = NewSite();
        site.AddSensor(1, "Disk-A", "SNMP Disk Free", "Warning");
        // 同一台裝置另有一顆早已 Down 的 sensor：Warning 的明細沒有起點標示（PLAN A3：起點標示只用於 Down），這顆驗證標示
        site.AddSensor(2, "Ping-A", "Ping", "Down");
        var first = new DateTime(2026, 12, 1, 2, 0, 0);

        // 第一趟：PRTG 沒有任何訊息 → 各補一筆觀測列
        var trip1 = site.Trip(first);
        Assert.Equal(0, trip1.Resets);
        Assert.Equal(2, trip1.Reconcile.Rows.Count);
        var rows = site.AllRows();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r =>
        {
            Assert.Equal(PrtgDataQuality.Observed, r.Quality);
            Assert.Equal(first, r.ChangedAt);
            Assert.Equal(PrtgStateReconciler.ObservedMessage, r.Message);
        });
        Assert.Equal("Warning", rows.Single(r => r.SensorObjid == 1).Status);

        // 不對啟用前的日子評估：11-29、11-30 都沒有 finding（涵蓋區間起點是 11-30，觀測列在 12-01 02:00 之後）
        Assert.Empty(site.Evaluate(new DateTime(2026, 11, 29)));
        Assert.Empty(site.Evaluate(new DateTime(2026, 11, 30)));
        // 補評估也不會往啟用前挑日子：首次成功對應是 12-01，入選的日子都不早於它
        var planned = PrtgReevaluationPlanner.Select(Array.Empty<BatchRun>(), new DateTime(2026, 12, 6), 180, firstMappedDate: first.Date);
        Assert.All(planned, d => Assert.True(d >= first.Date));

        // 第二趟起：每天命中。資料日 12-01 從 02:00 起算 22 小時，其後整天 1440 分
        var nights = new[] { first.AddDays(1), first.AddDays(2), first.AddDays(3) };
        foreach (var t in nights)
        {
            var trip = site.Trip(t);
            Assert.Empty(trip.Reconcile.Rows);   // 時間軸已與鏡像一致，不重複補列
            Assert.Equal(0, trip.Resets);
        }
        Assert.Equal(1320, site.Hit(new DateTime(2026, 12, 1), 1, PrtgRuleEvaluator.RuleWarning)?.Magnitude);
        foreach (var day in new[] { new DateTime(2026, 12, 2), new DateTime(2026, 12, 3) })
        {
            Assert.Equal(1440, site.Hit(day, 1, PrtgRuleEvaluator.RuleWarning)?.Magnitude);
            var down = site.Hit(day, 2, PrtgRuleEvaluator.RuleDown);
            Assert.NotNull(down);
            Assert.Equal(1440, down!.Magnitude);
            // 明細標示起點不明：以首次觀測時間表示，並說明實際開始時間更早
            Assert.Contains($"站台自 {first:yyyy-MM-dd HH:mm:ss} 起觀測到", down.Detail);
            Assert.Contains("實際開始時間更早", down.Detail);
        }
        // 全程只有第一趟的兩筆觀測列
        Assert.Equal(2, site.AllRows().Count);
    }

    // ───────────────────────────────────────────────────────────────
    // Z-2 停跑 3 天後恢復
    // ───────────────────────────────────────────────────────────────

    [Fact]
    public void Z2_停跑3天後恢復_查詢起點接續_停跑日補評估_持續故障有finding_停機有紀錄_缺口進補抓計畫()
    {
        var site = NewSite();
        site.AddSensor(1, "Cpu-A", "Ping", "Up");          // 持續故障：12-01 20:00 起 Down，一直沒恢復
        site.AddSensor(2, "Ping-B", "Ping", "Up");         // 停跑前已恢復
        site.AddSensor(3, "Ping-C", "Ping", "Up");         // 停跑期間才恢復（Up 訊息只能靠接續取數取回）
        site.Peer.AddRange(new[]
        {
            new Msg(1, new DateTime(2026, 12, 1, 20, 0, 0), "Down"),
            new Msg(2, new DateTime(2026, 12, 1, 10, 0, 0), "Down"),
            new Msg(2, new DateTime(2026, 12, 2, 12, 0, 0), "Up"),
            new Msg(3, new DateTime(2026, 12, 2, 22, 0, 0), "Down"),
            new Msg(3, new DateTime(2026, 12, 3, 6, 0, 0), "Up"),   // 站台停了：03 日凌晨最後一趟之後
        });

        // 12-01～12-03 的凌晨趟正常；站台 12-03 02:05 最後一次心跳後停跑，12-06 02:00 恢復
        foreach (var d in new[] { 1, 2, 3 }) site.Trip(new DateTime(2026, 12, d, 2, 0, 0));
        var lastBeat = new DateTime(2026, 12, 3, 2, 5, 0);
        var recovery = new DateTime(2026, 12, 6, 2, 0, 0);
        var coverageBefore = site.Coverage.GetAll()[Device];
        Assert.Equal(new DateTime(2026, 12, 3, 2, 1, 0), coverageBefore.Through);

        // 恢復當晚：查詢起點接續到停跑前（上次取到 12-03 → 12-02），不是只查昨天 12-05
        var trip = site.Trip(recovery);
        Assert.Equal(new DateTime(2026, 12, 2), trip.From);
        Assert.Equal(0, trip.Resets);   // 3 天沒超過 30 天，區間相接、不重設
        Assert.Equal(coverageBefore.From, site.Coverage.GetAll()[Device].From);
        Assert.Empty(trip.Reconcile.Rows);   // 接續取回訊息後時間軸與鏡像一致，不需觀測列
        Assert.DoesNotContain(site.AllRows(), r => r.Quality == PrtgDataQuality.Observed);

        // 停跑期間的日子補評估：12-03、12-04 隔天沒有排程趟（12-05 由恢復這趟自己評估）
        var runs = Enumerable.Range(0, 13).Select(i => NightlyRun(new DateTime(2026, 11, 20).AddDays(i), i + 1)).ToList();   // 11-20～12-02
        var planned = PrtgReevaluationPlanner.Select(runs, recovery.Date, 180, firstMappedDate: new DateTime(2026, 11, 20));
        Assert.Equal(new[] { new DateTime(2026, 12, 4), new DateTime(2026, 12, 3) }, planned);

        // 持續中的故障在這三天都有 finding；已恢復的沒有
        foreach (var day in new[] { new DateTime(2026, 12, 3), new DateTime(2026, 12, 4), new DateTime(2026, 12, 5) })
        {
            Assert.Equal(1440, site.Hit(day, 1, PrtgRuleEvaluator.RuleDown)?.Magnitude);
            Assert.Null(site.Hit(day, 2, PrtgRuleEvaluator.RuleDown));
        }
        // 停跑期間才恢復的（Up 訊息 12-03 06:00 在最後一趟涵蓋之後）：持續 Down 規則只看當日結束時仍 Down 的，
        // 三天都沒有 finding——前提是接續取數取回了那筆 Up；沒取回的話延續列是 Down，三天都會命中
        foreach (var day in new[] { new DateTime(2026, 12, 3), new DateTime(2026, 12, 4), new DateTime(2026, 12, 5) })
            Assert.Null(site.Hit(day, 3, PrtgRuleEvaluator.RuleDown));

        // 健康層：一筆 3 天的停機紀錄，近 24 小時合計進健康整體狀態原因
        var state = new SiteContinuityState { LastHeartbeatAt = lastBeat, ProcessStartedAt = lastBeat, MachineName = "SRV", TimeZoneId = Tz };
        var added = SiteContinuity.Beat(state, recovery, recovery, "SRV", Tz);
        var downtime = Assert.Single(added);
        Assert.Equal(SiteContinuityEvent.KindDowntime, downtime.Kind);
        Assert.Equal(lastBeat, downtime.From);
        Assert.Equal(recovery, downtime.Through);
        Assert.Equal(4315, (int)(downtime.Through - downtime.From).TotalMinutes);   // 71 小時 55 分，約 3 天
        Assert.Equal(4315, SiteContinuity.DowntimeMinutes(state.Events, recovery, TimeSpan.FromDays(4)));
        var last24 = SiteContinuity.DowntimeMinutes(state.Events, recovery, SiteContinuity.AlertWindow);
        Assert.Equal(1440, last24);
        Assert.Contains(HealthAttention.Evaluate(new HealthAttentionInput { SiteDowntimeMinutes24h = last24 }, recovery),
            r => r.Key == HealthAttentionKeys.SiteDowntime);

        // 日結算後的數值缺口進補抓計畫：停跑那三天（12-03～12-05）只有 15 小時可用數值，舊門檻（12）不算缺口、C3 的補齊門檻（20）算
        var now = new DateTime(2026, 12, 6, 8, 0, 0);
        var outageDays = new[] { new DateTime(2026, 12, 3), new DateTime(2026, 12, 4), new DateTime(2026, 12, 5) };
        var usable = new Dictionary<(long, DateTime), int> { [(1, new DateTime(2026, 12, 2))] = 22 };
        foreach (var d in outageDays) usable[(1, d)] = 15;
        var plan = PrtgValueGapPlanner.Plan(now, 35,
            d => d >= new DateTime(2026, 12, 2) && d <= new DateTime(2026, 12, 5) ? new long[] { 1 } : Array.Empty<long>(),
            usable, new Dictionary<(long, DateTime), PrtgValueFillAttempt>(), 120);
        Assert.Equal(3, plan.TotalGaps);
        Assert.Equal(outageDays.OrderBy(d => d), plan.Items.Select(i => i.Day).OrderBy(d => d));
        Assert.All(plan.Items, i => Assert.Equal(1, i.SensorObjid));
    }

    // ───────────────────────────────────────────────────────────────
    // Z-3 停跑 35 天後恢復
    // ───────────────────────────────────────────────────────────────

    [Fact]
    public void Z3_停跑35天後恢復_區間重設_已恢復的不命中_仍Down的自觀測時間起命中()
    {
        var site = NewSite();
        site.AddSensor(1, "Ping-A", "Ping", "Up");   // 停跑前 Down，停跑期間 PRTG 已恢復
        site.AddSensor(2, "Ping-B", "Ping", "Up");   // 停跑前 Down，至今仍 Down
        site.Peer.AddRange(new[]
        {
            new Msg(1, new DateTime(2026, 10, 20, 8, 0, 0), "Down"),
            new Msg(2, new DateTime(2026, 10, 25, 8, 0, 0), "Down"),
            new Msg(1, new DateTime(2026, 11, 10, 12, 0, 0), "Up"),   // 超過 30 天不追，這筆永遠取不回
        });
        // 10-18～10-27 每晚正常；最後一趟 10-27 02:00
        for (var d = new DateTime(2026, 10, 18, 2, 0, 0); d <= new DateTime(2026, 10, 27, 2, 0, 0); d = d.AddDays(1)) site.Trip(d);
        Assert.Equal(new DateTime(2026, 10, 18).AddDays(-1), site.Coverage.GetAll()[Device].From);
        Assert.Equal(2, site.AllRows().Count);   // 兩筆停跑前的 Down 訊息

        // 35 天後恢復
        var recovery = new DateTime(2026, 12, 1, 2, 0, 0);
        var trip = site.Trip(recovery);
        // 距上次取到 35 天、超過 30 天：不追，起點就是本趟要求的 11-30
        Assert.Equal(new DateTime(2026, 11, 30), trip.From);
        // 涵蓋區間重設：一台裝置中斷。這個計數大於 0 時取數服務輸出「狀態紀錄中斷超過 30 天…」那一行
        // （文字與計數由 PrtgFetchServiceTests.A1_停跑後取數自上次取到的位置接續_超過30天不追且出聲 的 31 天案例涵蓋）
        Assert.Equal(1, trip.Resets);
        Assert.Equal(new DateTime(2026, 11, 30), site.Coverage.GetAll()[Device].From);

        // 現況已恢復的：停跑前的 Down 列早於新的涵蓋起點，不被當成起始狀態，也不補觀測列
        Assert.DoesNotContain(trip.Reconcile.Rows, r => r.SensorObjid == 1);
        // 現況仍 Down 的：補一筆觀測列，時間是恢復那趟的鏡像同步時間
        var observed = Assert.Single(trip.Reconcile.Rows);
        Assert.Equal(2, observed.SensorObjid);
        Assert.Equal(PrtgDataQuality.Observed, observed.Quality);
        Assert.Equal(recovery, observed.ChangedAt);

        foreach (var d in new[] { 2, 3, 4 }) site.Trip(new DateTime(2026, 12, d, 2, 0, 0));

        // 恢復後（與停跑期間）任何一天，已恢復的 sensor 都不命中；停跑前的日子不在檢查範圍（那時它確實是 Down）
        for (var day = new DateTime(2026, 10, 28); day <= new DateTime(2026, 12, 3); day = day.AddDays(1))
        {
            Assert.Null(site.Hit(day, 1, PrtgRuleEvaluator.RuleDown));
            // 仍 Down 的：只有自觀測時間起的日子命中
            var hit = site.Hit(day, 2, PrtgRuleEvaluator.RuleDown);
            if (day < recovery.Date) Assert.Null(hit);
            else
            {
                Assert.NotNull(hit);
                Assert.Contains($"站台自 {recovery:yyyy-MM-dd HH:mm:ss} 起觀測到", hit!.Detail);
            }
        }
        Assert.Equal(1320, site.Hit(new DateTime(2026, 12, 1), 2, PrtgRuleEvaluator.RuleDown)?.Magnitude);
        Assert.Equal(1440, site.Hit(new DateTime(2026, 12, 2), 2, PrtgRuleEvaluator.RuleDown)?.Magnitude);
    }

    // ───────────────────────────────────────────────────────────────
    // Z-4 資料庫沿用、主機名稱與時區不同
    // ───────────────────────────────────────────────────────────────

    [Fact]
    public void Z4_資料庫沿用_換主機與時區記環境變更_時間軸與涵蓋區間照常接續_沒有重複狀態列()
    {
        var site = NewSite();
        site.AddSensor(1, "Ping-A", "Ping", "Up");
        site.AddSensor(2, "Ping-B", "Ping", "Up");
        site.Peer.AddRange(new[]
        {
            new Msg(1, new DateTime(2026, 12, 2, 8, 0, 0), "Down"),   // 持續中的故障
            new Msg(2, new DateTime(2026, 12, 1, 9, 0, 0), "Down"),
            new Msg(2, new DateTime(2026, 12, 1, 15, 0, 0), "Up"),
        });
        foreach (var d in new[] { 1, 2, 3 }) site.Trip(new DateTime(2026, 12, d, 2, 0, 0));
        var rowsBefore = site.AllRows();
        var coverageBefore = site.Coverage.GetAll()[Device];

        // 舊站台最後一次心跳（寫入共用的資料庫），隔 10 分鐘新主機以不同名稱、不同時區啟動——沒超過停機門檻
        var store = ContinuityStore();
        var clock = new MutableClock(new DateTime(2026, 12, 3, 2, 5, 0));
        new SiteContinuityHostedService(store, clock, clock.Now, () => "SRV-OLD", () => Tz).Beat();
        clock.Now = clock.Now.AddMinutes(10);
        new SiteContinuityHostedService(store, clock, clock.Now, () => "SRV-NEW", () => "UTC").Beat();

        var events = store.GetState().Events;
        Assert.DoesNotContain(events, e => e.Kind == SiteContinuityEvent.KindDowntime);
        Assert.Equal(0, SiteContinuity.DowntimeMinutes(events, clock.Now, SiteContinuity.AlertWindow));
        // 主機名稱與時區識別碼各改了一項，各記一筆環境變更（都是 environment 類，不是停機）
        Assert.All(events, e => Assert.Equal(SiteContinuityEvent.KindEnvironment, e.Kind));
        Assert.Contains(events, e => e.Detail!.Contains("SRV-OLD → SRV-NEW"));
        Assert.Contains(events, e => e.Detail!.Contains($"{Tz} → UTC"));
        Assert.Equal(2, events.Count);

        // 新主機的下一趟：沿用既有涵蓋區間接續（自 12-03 取到的位置往前一天）、不重設
        var trip = site.Trip(new DateTime(2026, 12, 4, 2, 0, 0));
        Assert.Equal(new DateTime(2026, 12, 2), trip.From);
        Assert.Equal(0, trip.Resets);
        var coverageAfter = site.Coverage.GetAll()[Device];
        Assert.Equal(coverageBefore.From, coverageAfter.From);
        Assert.True(coverageAfter.Through > coverageBefore.Through);
        Assert.Empty(trip.Reconcile.Rows);

        // 沒有重複的狀態列：接續區間重取到的舊訊息被 (sensor, 時間) 鍵去重，總列數仍等於訊息數，且沒有觀測列
        var rowsAfter = site.AllRows();
        Assert.Equal(rowsBefore.Count, rowsAfter.Count);
        Assert.Equal(site.Peer.Count, rowsAfter.Count);
        Assert.Equal(rowsAfter.Count, rowsAfter.Select(r => (r.SensorObjid, r.ChangedAt)).Distinct().Count());
        Assert.DoesNotContain(rowsAfter, r => r.Quality == PrtgDataQuality.Observed);

        // 時間軸照常：持續中的故障在換主機後的評估日仍每天命中，已恢復的不命中
        Assert.Equal(1440, site.Hit(new DateTime(2026, 12, 3), 1, PrtgRuleEvaluator.RuleDown)?.Magnitude);
        Assert.Null(site.Hit(new DateTime(2026, 12, 3), 2, PrtgRuleEvaluator.RuleDown));
    }
}
