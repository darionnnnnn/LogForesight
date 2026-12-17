using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using LogForesight.Core;
using LogForesight.Core.Models;
using LogForesight.Core.Persistence;
using LogForesight.Core.Persistence.Sql;
using LogForesight.Core.Service;
using LogForesight.Tests.TestDoubles;
using LogForesight.Web.Services;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 數值缺口補抓常駐服務（第 82 輪批次 B3）：速率上限、不送請求的條件、退避、清單重取、例外隔離、長時間暫停 Warn、端到端。
/// 固定時鐘逐次驅動 <c>TickAsync</c>；替身 PRTG 計 HTTP 請求數與同時在途數；並行寫入用檔案型 DB。
/// </summary>
public sealed class PrtgValueGapFillHostedServiceTests : IDisposable
{
    // 15:00 → 已結算界線 14:00
    private static readonly DateTime Start = new(2026, 12, 1, 15, 0, 0);
    private static readonly DateTime Today = Start.Date;
    private const string SensorType = "SNMP CPU Load";

    private readonly string _dir;
    private readonly ValueTableCounter _counter = new();
    private readonly StorageBackend _backend;
    private readonly SystemSettingsStore _settings;
    private readonly SchedulerRunState _scheduler = new();
    private readonly PrtgStructureSyncRunState _syncState = new();
    private readonly PrtgBackfillRunState _backfillState = new();
    private readonly PrtgProbeRunState _probeState = new();
    private readonly TimerCountingClock _clock;
    private readonly GapHandler _handler = new();
    private readonly PrtgValueGapFillState _state = new();
    private readonly List<string> _warns = [];
    private readonly List<IDisposable> _disposables = [];
    private readonly PrtgValueGapFillHostedService _service;

    public PrtgValueGapFillHostedServiceTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "lf-test-gap-fill-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _backend = new StorageBackend(
            new StorageSettings { Type = "Sqlite", ConnectionString = $"Data Source={Path.Combine(_dir, "test.db")}" },
            _dir, _counter);
        _settings = new SystemSettingsStore(_backend.Blob("system_settings"));
        _clock = new TimerCountingClock(new DateTimeOffset(Start, TimeSpan.Zero));
        _clock.SetLocalTimeZone(TimeZoneInfo.Utc);

        _settings.Update(s =>
        {
            s.PrtgEnabled = true;
            s.PrtgUrl = "https://prtg.example.com";
            s.PrtgAuthMode = PrtgAuthModes.Token;
            s.PrtgApiTokenEnc = CryptoHelper.Encrypt("token123");
            s.PrtgTimeoutSeconds = 30;
            s.PrtgSensorTypeWhitelist = [SensorType];
        });

        var hostStore = new HostStore(_backend.Blob("hosts"));
        var lifetime = new FakeLifetime();
        var structureSync = new PrtgStructureSyncService(_settings, _backend, _syncState, _scheduler, hostStore,
            new PrtgStructureSyncStatusStore(_backend.Blob(PrtgStructureSyncStatusStore.BlobKey)), _backfillState,
            new FakeSentinelStore(), new DataVersionStamp(), new LogForesight.Core.Service.PrtgAddressResolver(), lifetime);
        var backfill = new PrtgBackfillService(_settings, _backend, _backfillState, _probeState, hostStore, _scheduler, _syncState,
            new FakeSentinelStore(), structureSync, new LogForesight.Core.Service.PrtgAddressResolver());
        var exclusion = new PrtgRequestExclusion(_scheduler, structureSync, backfill, _probeState);

        _service = new PrtgValueGapFillHostedService(_settings, _backend, new FakeSentinelStore(), exclusion, _state, _clock)
        {
            ClientFactory = _ => new PrtgClient("https://prtg.example.com", "token123", 30, true, _handler, PrtgAuthModes.Token,
                "", "", "", new PrtgRequestBudget(new AcceleratedPrtgClock())),
            WarnSink = message => { lock (_warns) _warns.Add(message); }
        };
    }

    public void Dispose()
    {
        _service.Dispose();
        foreach (var d in _disposables) d.Dispose();
        _handler.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        GC.SuppressFinalize(this);
    }

    // ── 替身與布置 ───────────────────────────────────────

    private sealed class FakeLifetime : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource _cts = new();
        public CancellationToken ApplicationStarted => _cts.Token;
        public CancellationToken ApplicationStopping => _cts.Token;
        public CancellationToken ApplicationStopped => _cts.Token;
        public void StopApplication() => _cts.Cancel();
    }

    /// <summary>記下建立過幾個計時器的固定時鐘：測試據此得知背景迴圈已經進入等待。</summary>
    private sealed class TimerCountingClock(DateTimeOffset start) : FakeTimeProvider(start)
    {
        private int _timers;
        public int TimersCreated => Volatile.Read(ref _timers);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            Interlocked.Increment(ref _timers);   // 登記完成後才計數
            return timer;
        }
    }

    /// <summary>計 HTTP 請求數與同時在途數的替身 PRTG。</summary>
    private sealed class GapHandler : HttpMessageHandler
    {
        private int _inFlight;
        private int _count;
        private int _maxInFlight;
        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => Json("{\"histdata\":[]}");
        public int Count => Volatile.Read(ref _count);
        public int MaxInFlight => Volatile.Read(ref _maxInFlight);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _count);
            var now = Interlocked.Increment(ref _inFlight);
            int seen;
            while (now > (seen = Volatile.Read(ref _maxInFlight)) && Interlocked.CompareExchange(ref _maxInFlight, now, seen) != seen) { }
            try
            {
                await Task.Yield();
                return Respond(request);
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }
    }

    /// <summary>計數碰到數值表或補抓紀錄表的資料庫指令（驗證「未啟用時不查」）。</summary>
    private sealed class ValueTableCounter : DbCommandInterceptor
    {
        private int _count;
        public int Count => Volatile.Read(ref _count);

        private void Note(string sql)
        {
            if (sql.Contains("lf_prtg_values", StringComparison.OrdinalIgnoreCase) ||
                sql.Contains("lf_prtg_value_fill_attempts", StringComparison.OrdinalIgnoreCase))
                Interlocked.Increment(ref _count);
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result)
        {
            Note(command.CommandText);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Note(command.CommandText);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        {
            Note(command.CommandText);
            return result;
        }
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static string Historic(DateTime day, IEnumerable<int> hours, double value = 20) =>
        "{\"histdata\":[" + string.Join(",", hours.Select(h =>
        {
            var endLocal = DateTime.SpecifyKind(day.Date.AddHours(h + 1), DateTimeKind.Local);
            var raw = endLocal.ToUniversalTime().ToOADate().ToString(CultureInfo.InvariantCulture);
            return $"{{\"datetime_raw\":{raw},\"value_raw\":{value.ToString(CultureInfo.InvariantCulture)},\"coverage_raw\":10000}}";
        })) + "]}";

    private static DateTime RequestedDay(HttpRequestMessage request)
    {
        var match = Regex.Match(request.RequestUri!.ToString(), @"sdate=(\d{4}-\d{2}-\d{2})");
        return DateTime.ParseExact(match.Groups[1].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private EfPrtgStore Store => _backend.PrtgStore();

    private void SeedSensors(int count, long firstId = 1001)
    {
        Store.ReplaceHostMapForDate(Today, [new PrtgHostMapRow
            { DeviceObjid = 100, HostId = 11, HostName = "h11", MapStatus = PrtgMapStatus.Ok }]);
        Store.UpsertSensors(Enumerable.Range(0, count).Select(i => new PrtgSensorRow
        {
            Objid = firstId + i, DeviceObjid = 100, Name = $"S{firstId + i}", SensorType = SensorType,
            Category = PrtgSensorCategories.Cpu, Status = "Up"
        }).ToList(), DateTime.Now);
    }

    /// <summary>把 sensor 在 [fromOffset, toOffset] 天前（含）整天補滿 ok 列；今天只補已結算的 0～13 時。</summary>
    private void SeedFullDays(IEnumerable<long> sensors, int fromOffset, int toOffset, bool wholeToday = false)
    {
        var rows = new List<PrtgValueRow>();
        foreach (var sensor in sensors)
            for (var offset = fromOffset; offset <= toOffset; offset++)
            {
                var day = Today.AddDays(-offset);
                var hours = offset == 0 && !wholeToday ? 14 : 24;
                for (var h = 0; h < hours; h++)
                    rows.Add(new PrtgValueRow
                    {
                        SensorObjid = sensor, PeriodStart = day.AddHours(h), AvgValue = 20, Coverage = 100,
                        Quality = PrtgDataQuality.Ok, CreatedAt = DateTime.Now
                    });
            }
        for (var i = 0; i < rows.Count; i += 2000) Store.UpsertValues(rows.Skip(i).Take(2000).ToList());
    }

    /// <summary>推進一分鐘並驅動一次檢查；回傳這次檢查送出的 PRTG 請求數。</summary>
    private async Task<int> TickAsync(int minutes = 1)
    {
        _clock.Advance(TimeSpan.FromMinutes(minutes));
        var before = _handler.Count;
        await _service.TickAsync(CancellationToken.None);
        return _handler.Count - before;
    }

    private void Status(string code, bool paused)
    {
        var status = _state.Snapshot();
        Assert.Equal(code, status.Code);
        Assert.Equal(PrtgValueGapFillCodes.TextOf(code), status.Text);
        Assert.Equal(paused, status.Paused);
    }

    // ── 速率 ────────────────────────────────────────────

    [Fact]
    public async Task 速率_大量缺口推進10分鐘_請求數不超過10且每次檢查最多1個且在途最多1個()
    {
        SeedSensors(5);
        var perTick = new List<int>();
        for (var i = 0; i < 10; i++) perTick.Add(await TickAsync());

        Assert.True(_handler.Count <= 10, $"請求數 {_handler.Count}");
        Assert.Equal(10, _handler.Count);
        Assert.All(perTick, n => Assert.True(n <= 1));
        Assert.True(_handler.MaxInFlight <= 1);
    }

    [Fact]
    public async Task 速率_每個請求都回5xx_仍不超過10_因退避更少_沒有一次檢查送出2個()
    {
        SeedSensors(5);
        _handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError);
        var perTick = new List<int>();
        for (var i = 0; i < 10; i++) perTick.Add(await TickAsync());

        Assert.True(_handler.Count <= 10);
        Assert.True(_handler.Count < 10, $"退避下請求數應少於 10，實際 {_handler.Count}");
        Assert.All(perTick, n => Assert.True(n <= 1));
        Assert.True(_handler.MaxInFlight <= 1);
    }

    // ── 不送請求的條件 ──────────────────────────────────

    [Fact]
    public async Task 啟動當下零請求_第一次檢查在一個間隔之後()
    {
        SeedSensors(2);
        using var cts = new CancellationTokenSource();
        await _service.StartAsync(cts.Token);
        try
        {
            // 等服務的等待計時器確實登記到固定時鐘才推進：負載高時背景迴圈還沒走到等待，先推進的那一分鐘就白費了
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (_clock.TimersCreated == 0 && DateTime.UtcNow < deadline) await Task.Delay(20);
            Assert.Equal(1, _clock.TimersCreated);
            Assert.Equal(0, _handler.Count);

            _clock.Advance(TimeSpan.FromMinutes(1));
            deadline = DateTime.UtcNow.AddSeconds(30);
            while (_handler.Count == 0 && DateTime.UtcNow < deadline) await Task.Delay(20);
            Assert.Equal(1, _handler.Count);
        }
        finally
        {
            await _service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task 未啟用_零請求且不查數值表與紀錄表()
    {
        SeedSensors(2);
        _settings.Update(s => s.PrtgEnabled = false);
        var before = _counter.Count;

        var sent = await TickAsync();

        Assert.Equal(0, sent);
        Assert.Equal(before, _counter.Count);
        Status(PrtgValueGapFillCodes.PrtgDisabled, paused: true);
        Assert.Equal("PRTG 擷取未啟用", _state.Snapshot().Text);
    }

    [Fact]
    public async Task 啟用時會查數值表_對照上一例不是恆真()
    {
        SeedSensors(2);
        var before = _counter.Count;

        await TickAsync();

        Assert.True(_counter.Count > before);
    }

    [Fact]
    public async Task 憑證不齊_零請求且不查資料表()
    {
        SeedSensors(2);
        _settings.Update(s => s.PrtgApiTokenEnc = "");
        var before = _counter.Count;

        var sent = await TickAsync();

        Assert.Equal(0, sent);
        Assert.Equal(before, _counter.Count);
        Status(PrtgValueGapFillCodes.ConnectionNotConfigured, paused: true);
    }

    [Fact]
    public async Task 白名單為空_零請求()
    {
        SeedSensors(2);
        _settings.Update(s => s.PrtgSensorTypeWhitelist = []);

        var sent = await TickAsync();

        Assert.Equal(0, sent);
        Status(PrtgValueGapFillCodes.WhitelistEmpty, paused: true);
    }

    [Theory]
    [InlineData("structure", PrtgValueGapFillCodes.StructureSyncActive)]
    [InlineData("backfill", PrtgValueGapFillCodes.BackfillActive)]
    [InlineData("fetch", PrtgValueGapFillCodes.NightlyFetchPrtgPhase)]
    [InlineData("probe", PrtgValueGapFillCodes.EnvironmentProbeActive)]
    public async Task 其他PRTG作業執行中_零請求_作業結束後恢復(string kind, string code)
    {
        SeedSensors(2);
        switch (kind)
        {
            case "structure": Assert.True(_syncState.TryBegin()); break;
            case "backfill": Assert.True(_backfillState.TryBeginRun(out _)); break;
            case "fetch":
                Assert.True(_scheduler.TryBeginRun("schedule", out _));
                _scheduler.ReportProgress("prtg-sync", 0, 10);
                break;
            default: Assert.True(_probeState.TryBegin()); break;
        }

        Assert.Equal(0, await TickAsync());
        Status(code, paused: true);

        switch (kind)
        {
            case "structure": _syncState.EndRun(true); break;
            case "backfill": _backfillState.FinishRun(true, cancelled: false); break;
            case "fetch": _scheduler.EndRun(); break;
            default: _probeState.EndRun(true); break;
        }

        Assert.Equal(1, await TickAsync());
        Status(PrtgValueGapFillCodes.Working, paused: false);
    }

    [Fact]
    public async Task 未運作時不沿用上次掃描的待補數_恢復後重新掃描()
    {
        SeedSensors(2);
        _settings.Update(s => s.PrtgRetentionDays = 2);
        SeedFullDays([1001, 1002], 1, 2);
        Assert.Equal(1, await TickAsync());
        Assert.Equal(2, _state.Snapshot().PendingGaps);

        _settings.Update(s => s.PrtgEnabled = false);
        Assert.Equal(0, await TickAsync());
        Status(PrtgValueGapFillCodes.PrtgDisabled, paused: true);
        Assert.Null(_state.Snapshot().PendingGaps);
        Assert.Null(_state.Snapshot().LastScanAt);

        _settings.Update(s => s.PrtgEnabled = true);
        Assert.Equal(1, await TickAsync());
        Assert.Equal(1, _state.Snapshot().PendingGaps);   // 重新掃描：1001 已問過，只剩 1002
    }

    [Fact]
    public async Task 資源守門門檻改變_下一次檢查就用新門檻_不等每小時重建()
    {
        SeedSensors(2);
        _settings.Update(s =>
        {
            s.PrtgResourceGuardEnabled = true;
            s.PrtgResourceGuardCheckSeconds = 0;
            s.PrtgResourceGuardStrikes = 1;
            s.PrtgResourceGuardCpuPercent = 80;
        });
        var guardHandler = new GapHandler { Respond = _ => Json("{\"sensors\":[{\"objid\":9001,\"device\":\"D\",\"sensor\":\"CPU\",\"status\":\"Up\",\"lastvalue\":\"90 %\"}]}") };
        _disposables.Add(guardHandler);
        var built = 0;
        _service.GuardFactory = settings =>
        {
            built++;
            return new PrtgResourceGuard(
                new PrtgClient("https://prtg.example.com", "token123", 30, true, guardHandler, PrtgAuthModes.Token, "", "", "",
                    new PrtgRequestBudget(new AcceleratedPrtgClock())),
                settings, new PrtgResourceGuardTargetResult([9001], new Dictionary<long, string> { [9001] = "cpu" }),
                new BatchRunRecorder(null, "test", []), new Quiet(), null);
        };

        Assert.Equal(0, await TickAsync());          // 90% 超過門檻 80：忙碌
        Status(PrtgValueGapFillCodes.ResourceGuardBusy, paused: true);

        _settings.Update(s => s.PrtgResourceGuardCpuPercent = 95);
        Assert.Equal(1, await TickAsync());          // 門檻調到 95：同一個讀值不再算忙碌
        Assert.Equal(2, built);
    }

    [Fact]
    public async Task 資源守門判定忙碌_零請求_回落後恢復()
    {
        SeedSensors(2);
        _settings.Update(s =>
        {
            s.PrtgResourceGuardEnabled = true;
            s.PrtgResourceGuardCheckSeconds = 0;
            s.PrtgResourceGuardStrikes = 1;
            s.PrtgResourceGuardCpuPercent = 80;
        });
        var cpu = "95 %";
        var guardHandler = new GapHandler { Respond = _ => Json($"{{\"sensors\":[{{\"objid\":9001,\"device\":\"D\",\"sensor\":\"CPU\",\"status\":\"Up\",\"lastvalue\":\"{cpu}\"}}]}}") };
        _disposables.Add(guardHandler);
        _service.GuardFactory = settings => new PrtgResourceGuard(
            new PrtgClient("https://prtg.example.com", "token123", 30, true, guardHandler, PrtgAuthModes.Token, "", "", "",
                new PrtgRequestBudget(new AcceleratedPrtgClock())),
            settings, new PrtgResourceGuardTargetResult([9001], new Dictionary<long, string> { [9001] = "cpu" }),
            new BatchRunRecorder(null, "test", []), new Quiet(), null);

        Assert.Equal(0, await TickAsync());
        Status(PrtgValueGapFillCodes.ResourceGuardBusy, paused: true);
        Assert.Equal(0, _handler.Count);

        cpu = "10 %";
        Assert.Equal(1, await TickAsync());
        Status(PrtgValueGapFillCodes.Working, paused: false);
    }

    private sealed class Quiet : IRunConsole
    {
        public void WriteLine(string message = "") { }
    }

    [Fact]
    public async Task 沒有缺口_零請求且待補為0不是null()
    {
        SeedSensors(1);
        _settings.Update(s => s.PrtgRetentionDays = 2);
        SeedFullDays([1001], 0, 2);

        var sent = await TickAsync();

        Assert.Equal(0, sent);
        Status(PrtgValueGapFillCodes.NoGaps, paused: false);
        var status = _state.Snapshot();
        Assert.Equal(0, status.PendingGaps);
        Assert.NotNull(status.LastScanAt);
    }

    // ── 紀錄出口：範圍外的列每日清除（定案 8）──────────────

    private void SeedAttempt(long sensor, int offset) => Store.SaveFillAttempt(new PrtgValueFillAttempt(
        sensor, Today.AddDays(-offset), DateTime.Now.AddDays(-offset), PrtgFillAttemptResults.StillShort, true, 0, 0));

    private bool HasAttempt(int offset)
    {
        var day = Today.AddDays(-offset);
        using var ctx = _backend.CreateContext();
        return ctx.PrtgValueFillAttempts.Any(a => a.Day == day);
    }

    [Fact]
    public async Task 紀錄出口_早於補抓範圍的紀錄在當天第一次掃描時清除_範圍內保留()
    {
        SeedSensors(1);
        _settings.Update(s => s.PrtgRetentionDays = 20);   // 範圍＝min(趨勢窗 35, 保留期 20)＝第 0～20 天
        SeedFullDays([1001], 0, 20);
        SeedAttempt(1001, 20);   // 範圍內最早一天：保留
        SeedAttempt(1001, 21);   // 範圍外：清除
        SeedAttempt(1001, 60);   // 範圍外：清除

        await TickAsync();

        using var ctx = _backend.CreateContext();
        var days = ctx.PrtgValueFillAttempts.Select(a => a.Day).ToList();
        Assert.Equal([Today.AddDays(-20)], days);
    }

    [Fact]
    public async Task 紀錄出口_同一天只清一次_隔天第一次掃描再清()
    {
        SeedSensors(1);
        _settings.Update(s => s.PrtgRetentionDays = 20);
        SeedFullDays([1001], 0, 20);
        await TickAsync();                 // 當天第一次掃描（已清過）
        SeedAttempt(1001, 30);             // 之後才出現的範圍外紀錄
        await TickAsync(61);               // 同一天的下一次重掃：不再清
        Assert.True(HasAttempt(30));
        _clock.Advance(TimeSpan.FromDays(1));
        await TickAsync(61);               // 隔天第一次掃描：清除（隔天的今天可能另有補抓寫入的新紀錄，只看第 30 天那筆）
        Assert.False(HasAttempt(30));
    }

    // ── 退避 ────────────────────────────────────────────

    [Fact]
    public async Task 退避_連續失敗間隔1_2_4_8_16_32_60_60_成功一次回到1()
    {
        SeedSensors(3);
        _handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError);
        var minute = 0;
        var sendMinutes = new List<int>();
        var intervals = new List<int>();
        while (sendMinutes.Count < 8 && minute < 400)
        {
            minute++;
            if (await TickAsync() == 1)
            {
                sendMinutes.Add(minute);
                intervals.Add(_state.Snapshot().IntervalMinutes);
            }
        }

        // 第一次檢查在啟動後一個間隔（第 1 分鐘）；其後每次失敗，下一次的間隔依序加倍到 60
        Assert.Equal([1, 3, 7, 15, 31, 63, 123, 183], sendMinutes);
        Assert.Equal([2, 4, 8, 16, 32, 60, 60, 60], intervals);
        Status(PrtgValueGapFillCodes.Backoff, paused: true);

        // 退避期間的檢查零請求、狀態是退避中
        Assert.Equal(0, await TickAsync());
        Status(PrtgValueGapFillCodes.Backoff, paused: true);

        // 一次成功後回到 1
        _handler.Respond = _ => Json("{\"histdata\":[]}");
        _clock.Advance(TimeSpan.FromMinutes(61));
        _handler.Respond = _ => Json("{\"histdata\":[]}");
        var before = _handler.Count;
        await _service.TickAsync(CancellationToken.None);
        Assert.Equal(1, _handler.Count - before);
        Assert.Equal(1, _state.Snapshot().IntervalMinutes);
        Assert.Equal(1, await TickAsync());
    }

    [Fact]
    public async Task 退避_拒絕存取也加倍且狀態為PRTG拒絕存取()
    {
        SeedSensors(3);
        _handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized);

        Assert.Equal(1, await TickAsync());
        Status(PrtgValueGapFillCodes.AccessDenied, paused: true);
        Assert.Equal("PRTG 拒絕存取", _state.Snapshot().Text);
        Assert.Equal(2, _state.Snapshot().IntervalMinutes);

        // 退避期間仍顯示拒絕存取、零請求
        Assert.Equal(0, await TickAsync());
        Status(PrtgValueGapFillCodes.AccessDenied, paused: true);

        // 間隔到了照節奏再試，再失敗加倍
        Assert.Equal(1, await TickAsync());
        Assert.Equal(4, _state.Snapshot().IntervalMinutes);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task 退避_拒絕存取連續10次後紀錄表仍是空的(HttpStatusCode code)
    {
        SeedSensors(3);
        _handler.Respond = _ => new HttpResponseMessage(code);

        var sent = 0;
        for (var guard = 0; sent < 10 && guard < 200; guard++)
            sent += await TickAsync(60);   // 每次推進 60 分鐘，退避到上限後仍每次都送

        Assert.Equal(10, sent);
        Status(PrtgValueGapFillCodes.AccessDenied, paused: true);
        using var ctx = _backend.CreateContext();
        Assert.Equal(0, ctx.PrtgValueFillAttempts.Count());
    }

    // ── 清單與重算 ──────────────────────────────────────

    private static long RequestedSensor(HttpRequestMessage request) =>
        long.Parse(System.Text.RegularExpressions.Regex.Match(request.RequestUri!.Query, @"[?&]id=(\d+)").Groups[1].Value);

    [Fact]
    public async Task 請求失敗的缺口放回清單_退避結束後先重試同一個_不會顯示沒有缺口()
    {
        SeedSensors(2);
        _settings.Update(s => s.PrtgRetentionDays = 2);
        SeedFullDays([1001, 1002], 1, 2);           // 兩顆各缺今天：清單依 objid 是 1001、1002
        var requested = new List<long>();
        var fail = true;
        _handler.Respond = r =>
        {
            requested.Add(RequestedSensor(r));
            return fail ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                        : Json(Historic(RequestedDay(r), Enumerable.Range(0, 24)));
        };

        Assert.Equal(1, await TickAsync());          // 1001 失敗 → 退避 2 分鐘
        Assert.Equal(0, await TickAsync());          // 退避中：1001 仍在清單，不顯示「沒有缺口」
        Status(PrtgValueGapFillCodes.Backoff, paused: true);
        fail = false;
        Assert.Equal(1, await TickAsync());          // 退避結束：輪到 1002（失敗的排到清單最後）
        Assert.Equal(1, await TickAsync());          // 接著重試 1001，不必等每小時重掃
        Assert.Equal([1001L, 1002L, 1001L], requested);
        Status(PrtgValueGapFillCodes.Working, paused: false);
    }

    [Fact]
    public async Task 只有一個缺口且請求失敗_退避結束後重試同一個()
    {
        SeedSensors(1);
        _settings.Update(s => s.PrtgRetentionDays = 2);
        SeedFullDays([1001], 1, 2);
        var fail = true;
        _handler.Respond = r => fail ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                                     : Json(Historic(RequestedDay(r), Enumerable.Range(0, 24)));

        Assert.Equal(1, await TickAsync());
        Assert.Equal(0, await TickAsync());
        Status(PrtgValueGapFillCodes.Backoff, paused: true);
        fail = false;
        Assert.Equal(1, await TickAsync());
        Status(PrtgValueGapFillCodes.Working, paused: false);
    }

    [Theory]
    [InlineData(true)]    // 每次都回 500（可重試）
    [InlineData(false)]   // 每次都回不是 JSON 的內容（重試也不會變）
    public async Task 一顆感測器每次都失敗_其他缺口照常補回_不被它卡住(bool retryable)
    {
        SeedSensors(3);
        _settings.Update(s => s.PrtgRetentionDays = 2);
        SeedFullDays([1001, 1002, 1003], 1, 2);      // 三顆各缺今天；1001 排最前面
        var requested = new List<long>();
        _handler.Respond = r =>
        {
            var sensor = RequestedSensor(r);
            requested.Add(sensor);
            if (sensor != 1001) return Json(Historic(RequestedDay(r), Enumerable.Range(0, 24)));
            return retryable ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : Json("<html>不是 JSON</html>");
        };

        for (var i = 0; i < 10; i++) await TickAsync();

        Assert.Contains(1002L, requested);
        Assert.Contains(1003L, requested);
        var filled = Store.GetFillAttempts([1002, 1003], Today, Today.AddDays(1));
        Assert.Equal(2, filled.Count);
        Assert.Empty(Store.GetFillAttempts([1001], Today, Today.AddDays(1)));   // 失敗的不寫紀錄，之後仍會再試
    }

    [Fact]
    public async Task 清單處理完_下一次檢查立刻重掃_待補數與狀態反映現況()
    {
        SeedSensors(2);
        _settings.Update(s => s.PrtgRetentionDays = 2);
        SeedFullDays([1001, 1002], 1, 2);            // 兩顆各缺今天
        _handler.Respond = r => Json(Historic(RequestedDay(r), Enumerable.Range(0, 24)));

        Assert.Equal(1, await TickAsync());
        Assert.Equal(1, await TickAsync());
        Assert.Equal(2, _state.Snapshot().PendingGaps);   // 上次掃描的數字

        Assert.Equal(0, await TickAsync());          // 清單已空：立刻重掃，兩個都補過 → 沒有缺口
        Status(PrtgValueGapFillCodes.NoGaps, paused: false);
        Assert.Equal(0, _state.Snapshot().PendingGaps);
    }


    [Fact]
    public async Task 清單用完即重取_300個較早日子缺口_300分鐘送出300個請求()
    {
        const int sensors = 300;
        SeedSensors(sensors);
        _settings.Update(s => s.PrtgRetentionDays = 2);
        // 今天與昨天補滿，只剩前天（較早日子）是缺口：300 個
        SeedFullDays(Enumerable.Range(1001, sensors).Select(i => (long)i), 0, 1);

        var perTick = new List<int>();
        for (var i = 0; i < 300; i++) perTick.Add(await TickAsync());

        Assert.Equal(300, _handler.Count);
        Assert.All(perTick, n => Assert.Equal(1, n));

        // 補完之後不再送
        Assert.Equal(0, await TickAsync());
        Assert.Equal(300, _handler.Count);
        Assert.Equal(0, _state.Snapshot().PendingGaps);
    }

    [Fact]
    public async Task 狀態物件_掃描後帶待補與間隔()
    {
        SeedSensors(2);
        _settings.Update(s => s.PrtgRetentionDays = 2);
        SeedFullDays([1001, 1002], 0, 1);

        await TickAsync();

        var status = _state.Snapshot();
        Assert.Equal(2, status.PendingGaps);
        Assert.Equal(1, status.IntervalMinutes);
        Assert.Equal(Start.AddMinutes(1), status.LastScanAt);
        Assert.Equal(0, status.StoppedSensors);
        Assert.False(status.Paused);
        Assert.Null(status.PausedSince);
    }

    // ── 例外隔離 ────────────────────────────────────────

    [Fact]
    public async Task 例外隔離_單次檢查擲例外不結束服務_下一次檢查照常送出()
    {
        SeedSensors(3);
        var calls = 0;
        _service.ClientFactory = settings =>
        {
            if (Interlocked.Increment(ref calls) == 1) throw new InvalidOperationException("模擬寫入衝突");
            return new PrtgClient("https://prtg.example.com", "token123", 30, true, _handler, PrtgAuthModes.Token,
                "", "", "", new PrtgRequestBudget(new AcceleratedPrtgClock()));
        };

        var first = await TickAsync();   // 不得往外擲
        Assert.Equal(0, first);
        Status(PrtgValueGapFillCodes.Backoff, paused: true);
        Assert.Equal(2, _state.Snapshot().IntervalMinutes);

        Assert.Equal(0, await TickAsync());   // 退避中
        Assert.Equal(1, await TickAsync());   // 間隔到了照常送出
    }

    // ── 長時間暫停 ──────────────────────────────────────

    [Fact]
    public async Task 長時間暫停_可恢復的暫停連續24小時整寫1筆_48小時2筆()
    {
        SeedSensors(2);
        Assert.True(_syncState.TryBegin());

        await TickAsync();                              // T0：暫停開始
        await TickAsync(minutes: 23 * 60 + 59);        // 差 1 分鐘滿 24 小時
        Assert.Empty(_warns);

        await TickAsync(minutes: 1);                    // 滿 24 小時
        Assert.Single(_warns);
        await TickAsync(minutes: 23 * 60);
        Assert.Single(_warns);
        await TickAsync(minutes: 60);                   // 滿 48 小時
        Assert.Equal(2, _warns.Count);
        Assert.DoesNotContain(_warns, w => w.Contains("1001") || w.Contains("S1001"));
    }

    [Fact]
    public async Task 長時間暫停_沒有缺口連續48小時_不寫Warn()
    {
        SeedSensors(1);
        _settings.Update(s => s.PrtgRetentionDays = 2);
        SeedFullDays([1001], -3, 2, wholeToday: true);   // 涵蓋之後 48 小時內會用到的所有日子

        for (var i = 0; i < 4; i++) await TickAsync(minutes: 12 * 60);

        Assert.Empty(_warns);
        Status(PrtgValueGapFillCodes.NoGaps, paused: false);
    }

    [Fact]
    public async Task 長時間暫停_未啟用連續48小時_不寫Warn()
    {
        SeedSensors(1);
        _settings.Update(s => s.PrtgEnabled = false);

        for (var i = 0; i < 4; i++) await TickAsync(minutes: 12 * 60);

        Assert.Empty(_warns);
    }

    // ── 端到端 ──────────────────────────────────────────

    [Fact]
    public async Task 端到端_某過去日整天無效_逐次補抓後可用小時達12且有效日數加一()
    {
        SeedSensors(1);
        var completed = DateOnly.FromDateTime(Today.AddDays(-1));
        // 前三個已完成日：只有 11/29 整天無效
        SeedFullDays([1001], 1, 1);
        SeedFullDays([1001], 3, 3);
        Store.ReplaceHostMapForDate(Today.AddDays(-1), [new PrtgHostMapRow
            { DeviceObjid = 100, HostId = 11, HostName = "h11", MapStatus = PrtgMapStatus.Ok }]);

        PrtgValueAssessmentRow Assess()
        {
            var assessment = new PrtgValueAssessment(Store, new Dictionary<string, PrtgValueSemantic>());
            var candidates = assessment.Candidates(new Dictionary<long, long> { [100] = 11 }, new HashSet<long> { 11 }, new HashSet<long>(), null);
            return Assert.Single(assessment.AssessPage(candidates.ToList(), completed, 3, 3));
        }

        var before = Assess();
        Assert.Equal(2, before.ValidDays);

        _handler.Respond = request => Json(Historic(RequestedDay(request), Enumerable.Range(0, 24)));
        for (var i = 0; i < 45; i++) await TickAsync();

        var usable = Store.GetSettledUsableHours([1001L], Today.AddDays(-2), Today.AddDays(-1), Today).GetValueOrDefault((1001L, Today.AddDays(-2)));
        Assert.True(usable >= 12, $"補抓後可用小時 {usable}");
        Assert.Equal(3, Assess().ValidDays);
    }

    // ── 單次全窗掃描耗時（測試資料量；供回報）──────────────

    [Fact]
    public void 掃描耗時_測試資料量下很短()
    {
        SeedSensors(300);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var plan = PrtgValueGapScanner.Scan(Store, _backend.RecordStore(), [SensorType], 180, PrtgTrendWindow.EnabledPrtgRules(), _clock);
        sw.Stop();
        Assert.True(plan.TotalGaps > 0);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"掃描 {sw.ElapsedMilliseconds} ms");
    }
}
