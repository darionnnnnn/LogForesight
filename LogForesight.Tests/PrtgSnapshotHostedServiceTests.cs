using System.Net;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using LogForesight.Core;
using LogForesight.Core.Models;
using LogForesight.Core.Persistence;
using LogForesight.Core.Persistence.Sql;
using LogForesight.Core.Service;
using LogForesight.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Hosting;
using Xunit;
using Xunit.Abstractions;

namespace LogForesight.Tests;

/// <summary>
/// PRTG 數值快照背景服務單元測試（docs/PRTG-SPEC.md §3b）。
/// </summary>
[CollectionDefinition("PrtgSnapshotSharedBudget", DisableParallelization = true)]
public sealed class PrtgSnapshotSharedBudgetCollection {
 }

[Collection("PrtgSnapshotSharedBudget")]
public partial class PrtgSnapshotHostedServiceTests : IDisposable
{
    private const string FixtureNowMarker = "__FIXTURE_NOW__";
    private readonly string _dir;
    private readonly SnapshotSqlDiagnosticRecorder _sqlDiagnostics = new();
    private readonly ITestOutputHelper _output;
    private readonly StorageBackend _backend;
    private readonly List<PrtgSnapshotHostedService> _services = [];
    private readonly List<PrtgRequestBudget> _fixtureBudgets = [];
    private readonly SystemSettingsStore _settingsStore;
    private readonly SchedulerRunState _schedulerRunState;
    private readonly PrtgStructureSyncRunState _syncState;
    private readonly PrtgStructureSyncService _structureSync;
    private readonly PrtgBackfillRunState _backfillState;
    private readonly PrtgProbeRunState _probeState;
    private readonly PrtgBackfillService _backfill;
    private readonly FakeHostApplicationLifetime _lifetime;
    private readonly StubHandler _stubHandler;
    private readonly HostStore _hostStore;

    public PrtgSnapshotHostedServiceTests(ITestOutputHelper output)
    {
        _output = output;
        _dir = Path.Combine(Path.GetTempPath(), "lf-test-prtg-snapshot-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _backend = new StorageBackend(
            new StorageSettings { Type = "Sqlite", ConnectionString = $"Data Source={Path.Combine(_dir, "test.db")}" },
            _dir, _sqlDiagnostics);
        _settingsStore = new SystemSettingsStore(_backend.Blob("system_settings"));
        _schedulerRunState = new SchedulerRunState();
        _syncState = new PrtgStructureSyncRunState();
        _lifetime = new FakeHostApplicationLifetime();

        var hostStore = new HostStore(_backend.Blob("hosts"));
        _hostStore = hostStore;
        var statusStore = new PrtgStructureSyncStatusStore(_backend.Blob(PrtgStructureSyncStatusStore.BlobKey));
        _backfillState = new PrtgBackfillRunState();
        _structureSync = new PrtgStructureSyncService(_settingsStore, _backend, _syncState, _schedulerRunState, hostStore, statusStore, _backfillState, new FakeSentinelStore(), new DataVersionStamp(), new LogForesight.Core.Service.PrtgAddressResolver(), _lifetime);

        _probeState = new PrtgProbeRunState();
        _backfill = new PrtgBackfillService(_settingsStore, _backend, _backfillState, _probeState, hostStore, _schedulerRunState, _syncState, new FakeSentinelStore(), _structureSync, new LogForesight.Core.Service.PrtgAddressResolver());

        _stubHandler = new StubHandler();

        _settingsStore.Update(s =>
        {
            s.PrtgEnabled = true;
            s.PrtgUrl = "https://prtg.example.com";
            s.PrtgAuthMode = PrtgAuthModes.Token;
            s.PrtgApiTokenEnc = CryptoHelper.Encrypt("token123");
            s.PrtgTimeoutSeconds = 30;
            s.PrtgFetchStrategy = PrtgFetchStrategy.Conservative;
            s.PrtgSensorTypeWhitelist = new List<string>();
        });
    }

    public void Dispose()
    {
        foreach (var service in _services) service.Dispose();
        _stubHandler.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        GC.SuppressFinalize(this);
    }

    // ---- 第 67 輪 C-2：快照目標不再每個 tick 整表重載 ----

    private static readonly DateTime TargetRefreshBase = new(2026, 11, 9, 10, 5, 0);

    [Fact]
    public void 目標刷新_同小時連續三次只刷新一次()
    {
        var service = CreateService();
        var settings = _settingsStore.Get();

        service.ResolveTargets(settings, TargetRefreshBase);
        service.ResolveTargets(settings, TargetRefreshBase.AddMinutes(10));
        service.ResolveTargets(settings, TargetRefreshBase.AddMinutes(20));

        Assert.Equal(1, service.TargetRefreshCount);
    }

    [Fact]
    public void 目標刷新_換小時刷新_跳過數小時後下一次也刷新一次()
    {
        var service = CreateService();
        var settings = _settingsStore.Get();

        service.ResolveTargets(settings, TargetRefreshBase);
        service.ResolveTargets(settings, TargetRefreshBase.AddHours(1));
        Assert.Equal(2, service.TargetRefreshCount);

        // 服務暫停數小時、中間沒有 tick：回來的第一個 tick 必須刷新，之後同小時不再刷新。
        service.ResolveTargets(settings, TargetRefreshBase.AddHours(5));
        service.ResolveTargets(settings, TargetRefreshBase.AddHours(5).AddMinutes(3));
        Assert.Equal(3, service.TargetRefreshCount);
    }

    [Theory]
    [InlineData("whitelist")]
    [InlineData("overrideObjids")]
    [InlineData("guardEnabled")]
    [InlineData("hostsBlob")]
    [InlineData("sentinelsBlob")]
    public void 目標刷新_輸入改變時下一次立即刷新(string change)
    {
        var service = CreateService();
        service.ResolveTargets(_settingsStore.Get(), TargetRefreshBase);
        service.ResolveTargets(_settingsStore.Get(), TargetRefreshBase.AddMinutes(1));
        Assert.Equal(1, service.TargetRefreshCount);

        switch (change)
        {
            case "whitelist":
                _settingsStore.Update(s => s.PrtgSensorTypeWhitelist = new List<string> { "cpuload" });
                break;
            case "overrideObjids":
                _settingsStore.Update(s => s.PrtgResourceGuardSensorObjids = new List<string> { "9001" });
                break;
            case "guardEnabled":
                _settingsStore.Update(s => s.PrtgResourceGuardEnabled = !s.PrtgResourceGuardEnabled);
                break;
            case "hostsBlob":
                _hostStore.Upsert(new WebHost { HostName = "Server-X", IpAddress = "192.168.1.99", Active = false });
                break;
            case "sentinelsBlob":
                new SentinelStore(_backend.Blob("sentinels")).Upsert(new Sentinel { Name = "s-c2", BaseUrl = "http://10.9.9.9" });
                break;
        }

        service.ResolveTargets(_settingsStore.Get(), TargetRefreshBase.AddMinutes(2));
        Assert.Equal(2, service.TargetRefreshCount);
        // 刷新後指紋追上，同小時再來不重複刷新。
        service.ResolveTargets(_settingsStore.Get(), TargetRefreshBase.AddMinutes(3));
        Assert.Equal(2, service.TargetRefreshCount);
    }

    [Fact]
    public void 目標刷新_RequestScopeRefresh後下一次立即刷新()
    {
        var service = CreateService();
        var settings = _settingsStore.Get();
        service.ResolveTargets(settings, TargetRefreshBase);
        service.ResolveTargets(settings, TargetRefreshBase.AddMinutes(1));
        Assert.Equal(1, service.TargetRefreshCount);

        service.RequestScopeRefresh();
        service.ResolveTargets(settings, TargetRefreshBase.AddMinutes(2));

        Assert.Equal(2, service.TargetRefreshCount);
    }

    [Fact]
    public async Task 範圍補抓_單趟sensor整表只讀一次()
    {
        _backend.PrtgStore().UpsertSensors(new List<PrtgSensorRow>
        {
            new() { Objid = 5001, DeviceObjid = 10, Name = "CPU", SensorType = "cpuload" }
        }, DateTime.Now);
        var service = CreateService();
        var context = new PrtgSnapshotHostedService.RecentStateChangeScopeContext(
            new HashSet<long>(), "id", "ver", DateTime.Today, DateTime.UtcNow);
        _sqlDiagnostics.Reset();

        await service.BackfillScopeSensorsAsync(_settingsStore.Get(), context, CancellationToken.None);

        Assert.Equal(1, _sqlDiagnostics.SensorSelectCount);
    }

    private PrtgSnapshotHostedService CreateService(TestConsole? console = null, TimeSpan? pollInterval = null)
    {
        var service = new PrtgSnapshotHostedService(
            _settingsStore,
            _backend,
            _schedulerRunState,
            _structureSync,
            _backfill,
            _hostStore,
            new FakeSentinelStore(),
            _probeState,
            _lifetime, pollInterval ?? TimeSpan.FromSeconds(60));

        service.ClientFactory = () => new PrtgClient("https://prtg.example.com", "token123", 30, true, _stubHandler, PrtgAuthModes.Token, "", "", "", CreateFixtureBudget());
        service.Console = console ?? new TestConsole();
        _services.Add(service);
        return service;
    }

    /// <summary>服務寫進執行輸出的文字（測試掛上的 console 收集）。</summary>
    private static List<string> Outputs(PrtgSnapshotHostedService service) => ((TestConsole)service.Console!).Lines;

    private PrtgRequestBudget CreateFixtureBudget()
    {
        // 每個測試 client 用自己的加速時鐘配額，避免共用 Shared 讓請求數或取消案例互相等待。
        var budget = new PrtgRequestBudget(new SnapshotFixtureBudgetClock());
        _fixtureBudgets.Add(budget);
        return budget;
    }

    private sealed class SnapshotFixtureBudgetClock : IPrtgClock
    {
        private readonly DateTimeOffset start = DateTimeOffset.UtcNow;
        private long elapsedTicks;
        public TimeSpan Elapsed => TimeSpan.FromTicks(Interlocked.Read(ref elapsedTicks));
        public DateTimeOffset UtcNow => start + Elapsed;
        public async Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
            if (delay > TimeSpan.Zero) Interlocked.Add(ref elapsedTicks, delay.Ticks);
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private static bool RestoreJournal(PrtgSnapshotHostedService service, SystemSettings settings) =>
        (bool)typeof(PrtgSnapshotHostedService)
            .GetMethod("RestoreJournal", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(service, new object[] { settings })!;

    private static bool SaveJournal(PrtgSnapshotHostedService service) =>
        (bool)typeof(PrtgSnapshotHostedService)
            .GetMethod("SaveJournal", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(service, null)!;

    private static PrtgSnapshotJournal ServiceJournal(PrtgSnapshotHostedService service) =>
        (PrtgSnapshotJournal)typeof(PrtgSnapshotHostedService)
            .GetField("_journal", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(service)!;

    private static PrtgSnapshotAccumulator ServiceAccumulator(PrtgSnapshotHostedService service) =>
        (PrtgSnapshotAccumulator)typeof(PrtgSnapshotHostedService)
            .GetField("_accumulator", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(service)!;

    private static string JournalEndpoint(PrtgSnapshotHostedService service) =>
        (string)typeof(PrtgSnapshotHostedService)
            .GetField("_journalEndpoint", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(service)!;

    private PrtgRecentStateChangeQueueItem NewRecentStateQueueItem(long deviceObjid, DateTime localToday)
    {
        var sourceHash = (string)typeof(PrtgSnapshotHostedService)
            .GetMethod("SourceIdentityHash", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(null, new object[] { _settingsStore.Get() })!;
        var revision = new PrtgScopeRevisionReader(_backend, _hostStore).Read();
        var scopeHash = (string)typeof(PrtgSnapshotHostedService)
            .GetMethod("ScopeVersionHash", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(null, new object[] { revision })!;
        var now = DateTime.UtcNow;
        return new PrtgRecentStateChangeQueueItem(deviceObjid, localToday.Date.AddDays(-1), localToday.Date,
            sourceHash, scopeHash, now, now, 0, null, null, null);
    }

    private void SeedCompletedMappedQueueRows(DateTime localToday)
    {
        var store = _backend.PrtgStore();
        var (_, mapRows) = store.GetLatestHostMapWithDate(30, localToday.Date);
        var mappedBusinessDevices = mapRows.Where(row => row.MapStatus is PrtgMapStatus.Ok or PrtgMapStatus.Conflict)
            .Select(row => row.DeviceObjid).ToHashSet();
        foreach (var sensor in store.GetAllSensors().Where(sensor => mappedBusinessDevices.Contains(sensor.DeviceObjid))
                     .GroupBy(sensor => sensor.DeviceObjid).Select(group => group.First()))
        {
            store.UpsertSensorsAndEnqueueRecentStateChanges(new[] { sensor }, DateTime.Now,
                NewRecentStateQueueItem(sensor.DeviceObjid, localToday) with { CompletedAtUtc = DateTime.UtcNow });
        }
    }

    private PrtgRecentStateChangeQueueItem QueueItemForDevice(long deviceObjid) =>
        Assert.Single(_backend.PrtgStore().ReadRecentStateChangeQueue(),
            item => item.DeviceObjid == deviceObjid);

    private WebHost SeedManualBusinessDevice(long deviceObjid)
    {
        var host = _hostStore.Upsert(new WebHost { HostName = $"queue-host-{deviceObjid}", Active = true });
        _backend.PrtgStore().UpsertManualMap(new PrtgManualMapRow { DeviceObjid = deviceObjid, HostId = host.HostId });
        return host;
    }

    private void SeedCurrentMappedSensors(long? witnessDeviceObjid = null)
    {
        var store = _backend.PrtgStore();
        var (_, mapRows) = store.GetLatestHostMapWithDate(30, DateTime.Today);
        var todayMaps = mapRows.Where(row => row.MapStatus == PrtgMapStatus.Ok && row.HostId > 0 &&
            _hostStore.Get(row.HostId!.Value) is { Active: true }).ToArray();
        if (todayMaps.Length == 0) return;

        foreach (var map in todayMaps)
        {
            var host = _hostStore.Get(map.HostId!.Value)!;
            if (string.IsNullOrWhiteSpace(host.IpAddress) && !string.IsNullOrWhiteSpace(map.Ip))
            {
                host.IpAddress = map.Ip;
                _hostStore.Upsert(host);
            }
        }

        var mappedDevices = todayMaps.Select(row => row.DeviceObjid).ToHashSet();
        var eligibleSensors = store.GetAllSensors().Where(sensor => mappedDevices.Contains(sensor.DeviceObjid) &&
            !sensor.Paused && !string.Equals(sensor.Status, "Paused", StringComparison.OrdinalIgnoreCase)).ToList();
        if (eligibleSensors.Count == 0)
        {
            var deviceObjid = witnessDeviceObjid ?? todayMaps.Min(row => row.DeviceObjid);
            var map = todayMaps.First(row => row.DeviceObjid == deviceObjid);
            var sensorObjid = 9_000_000L + Math.Abs(deviceObjid % 900_000L);
            var witness = new PrtgSensorRow
            {
                Objid = sensorObjid,
                DeviceObjid = deviceObjid,
                Name = $"Snapshot fixture witness {deviceObjid}",
                SensorType = "ping",
                Status = "Up",
                Paused = false
            };
            store.UpsertSensors(new[] { witness }, DateTime.Now);
            eligibleSensors.Add(witness);
        }

    }


    [Fact]
    public async Task 快照未到整點強制重建服務_恢復累積樣本且停用後仍可寫回()
    {
        SetupTargetSensors(new[] { (501L, "Ping") });
        _stubHandler.OnSend = (_, _) => Task.FromResult(JsonResponse(
            "{\"sensors\":[{\"objid\":501,\"lastvalue_raw\":10,\"interval\":\"60 s\",\"status\":\"Up\",\"lastcheck\":\"__FIXTURE_NOW__\"}]}"));
        var hour = DateTime.Today.AddHours(10);
        var first = CreateService();
        first.Now = () => hour.AddMinutes(5);
        await first.TickAsync();
        Assert.Empty(_backend.PrtgStore().GetValues(hour, hour.AddHours(1)));

        // 不呼叫 ApplicationStopping，等同程序在本小時內中斷。
        first.Dispose(); // 模擬程序退出釋放 OS 擁有權；不做關閉時結算。
        _settingsStore.Update(s => { s.PrtgEnabled = false; s.PrtgFetchStrategy = PrtgFetchStrategy.Aggressive; });
        _stubHandler.OnSend = (_, _) => throw new InvalidOperationException("停用後不得開新請求");
        var restarted = CreateService();
        restarted.Now = () => hour.AddHours(1);
        await restarted.TickAsync();
        var value = Assert.Single(_backend.PrtgStore().GetValues(hour, hour.AddHours(1)));
        Assert.Equal(10, value.AvgValue);
        Assert.Equal(25, value.Coverage);
        Assert.Equal(0, restarted.GetStatus().PendingSamples);
    }

    [Fact]
    public async Task 停用期間每輪推後可採集起點_重新啟用後逾時警示不從停用前起算()
    {
        _settingsStore.Update(s => { s.PrtgEnabled = false; s.PrtgFetchStrategy = PrtgFetchStrategy.Conservative; });
        _stubHandler.OnSend = (_, _) => throw new InvalidOperationException("停用時不得開新請求");
        var service = CreateService();
        var now = DateTime.Today.AddHours(20);
        service.StartedAt = now.AddDays(-2);
        service.Now = () => now;
        await service.TickAsync();

        Assert.Equal(now, service.GetStatus().StartedAt);
        // 重新啟用、尚未成功取樣時，判定點只過了 1 小時，不警示
        var alert = PrtgSnapshotAlert.Evaluate(true, PrtgFetchStrategy.Conservative,
            service.GetStatus() with { TargetCount = 5 }, now.AddHours(1), Array.Empty<PrtgSnapshotHourDiagnostic>(), firstRecordedHour: null);
        Assert.False(alert.NoRecentSuccess);
    }

    [Fact]
    public async Task HostedServiceRestart_鏡像與Queue同交易提交後_下次ScopeRefresh仍取回近期狀態()
    {
        const long deviceId = 702;
        SeedManualBusinessDevice(deviceId);
        SetupOkDevices(new long[] { 10 });
        SeedCurrentMappedSensors();
        var today = DateTime.Today;
        var store = _backend.PrtgStore();
        // Reconciliation creates a queue row for every mirrored business device. Seed
        // mapped-device rows as completed so only the intended pending event is drained.
        SeedCompletedMappedQueueRows(today);
        var sensor = new PrtgSensorRow { Objid = 703, DeviceObjid = deviceId, Name = "Ping", SensorType = "ping" };
        store.UpsertSensorsAndEnqueueRecentStateChanges(new[] { sensor }, DateTime.Now,
            NewRecentStateQueueItem(deviceId, today));

        // This models the process stopping after the atomic database commit but before any HTTP request.
        CreateService().Dispose();
        _stubHandler.OnSend = (request, _) => Task.FromResult(JsonResponse(
            request.RequestUri!.Query.Contains("content=messages", StringComparison.Ordinal)
                ? "{\"treesize\":0,\"messages\":[]}"
                : "{\"treesize\":0,\"sensors\":[]}"));
        var restarted = CreateService();
        restarted.Now = () => today.AddHours(12);
        await restarted.ScopeRefreshTickAsync();

        Assert.Contains(_stubHandler.RequestedUrls, url => url.Contains("content=messages", StringComparison.Ordinal) &&
            url.Contains($"id={deviceId}", StringComparison.Ordinal));
        var queueRows = _backend.PrtgStore().ReadRecentStateChangeQueue();
        Assert.Equal(2, queueRows.Count);
        var queued = Assert.Single(queueRows, item => item.DeviceObjid == deviceId);
        Assert.NotNull(queued.CompletedAtUtc);
        Assert.Equal(today.AddDays(-1), queued.FromLocalDate);
        Assert.Equal(today, queued.ToLocalDate);
    }

    [Fact]
    public async Task 狀態補抓一台逾時_其餘裝置照常補抓_不中止整輪()
    {
        // 第 79 輪批次 B7：逾時（權杖未取消）是單一裝置的失敗，不能被當成使用者取消而放掉其餘 lease
        const long slowDevice = 711, nextDevice = 712;
        SeedManualBusinessDevice(slowDevice);
        SeedManualBusinessDevice(nextDevice);
        SetupOkDevices(new long[] { 10 });
        SeedCurrentMappedSensors();
        var today = DateTime.Today;
        SeedCompletedMappedQueueRows(today);
        var store = _backend.PrtgStore();
        foreach (var device in new[] { slowDevice, nextDevice })
            store.UpsertSensorsAndEnqueueRecentStateChanges(
                new[] { new PrtgSensorRow { Objid = device * 10, DeviceObjid = device, Name = "Ping", SensorType = "ping" } },
                DateTime.Now, NewRecentStateQueueItem(device, today));
        _stubHandler.OnSend = (request, _) =>
        {
            var url = request.RequestUri!.ToString();
            if (url.Contains("content=messages", StringComparison.Ordinal) && url.Contains($"id={slowDevice}", StringComparison.Ordinal))
                throw new TaskCanceledException("模擬 HttpClient 逾時");
            return Task.FromResult(JsonResponse(url.Contains("content=messages", StringComparison.Ordinal)
                ? "{\"treesize\":0,\"messages\":[]}" : "{\"treesize\":0,\"sensors\":[]}"));
        };
        var service = CreateService();
        service.Now = () => today.AddHours(12);
        await service.ScopeRefreshTickAsync();

        Assert.Contains(_stubHandler.RequestedUrls, url => url.Contains("content=messages", StringComparison.Ordinal) &&
            url.Contains($"id={nextDevice}", StringComparison.Ordinal));
        var queue = store.ReadRecentStateChangeQueue();
        Assert.NotNull(Assert.Single(queue, item => item.DeviceObjid == nextDevice).CompletedAtUtc);
        Assert.Null(Assert.Single(queue, item => item.DeviceObjid == slowDevice).CompletedAtUtc);
    }

    [Fact]
    public async Task Queue資格按businessDevice映射列_同host多device含conflict_排除guardOnly()
    {
        var hostA = _hostStore.Upsert(new WebHost { HostName = "queue-map-a", Active = true });
        var hostB = _hostStore.Upsert(new WebHost { HostName = "queue-map-b", Active = true });
        var today = DateTime.Today;
        var store = _backend.PrtgStore();
        store.ReplaceHostMapForDate(today, new[]
        {
            new PrtgHostMapRow { MapDate = today, DeviceObjid = 810, HostId = hostA.HostId, MapStatus = PrtgMapStatus.Ok },
            new PrtgHostMapRow { MapDate = today, DeviceObjid = 811, HostId = hostA.HostId, MapStatus = PrtgMapStatus.Ok },
            new PrtgHostMapRow { MapDate = today, DeviceObjid = 820, HostId = hostB.HostId, MapStatus = PrtgMapStatus.Ok },
            new PrtgHostMapRow { MapDate = today, DeviceObjid = 821, HostId = hostB.HostId, MapStatus = PrtgMapStatus.Conflict }
        });
        store.UpsertSensors(new[] { 810L, 811L, 820L, 821L, 899L }.Select(id => new PrtgSensorRow
        { Objid = id + 10_000, DeviceObjid = id, Name = "Ping", SensorType = "ping" }).ToArray(), DateTime.Now);
        // Deliberately do not seed admission here: local business-scope reconciliation
        // must still persist these four queue rows while HTTP stays blocked.
        _settingsStore.Update(settings =>
        {
            settings.PrtgResourceGuardEnabled = true;
            settings.PrtgResourceGuardSensorObjids = new List<string> { "10899" };
        });

        await CreateService().ScopeRefreshTickAsync();

        Assert.Empty(_stubHandler.RequestedUrls);
        Assert.Equal(new long[] { 810, 811, 820, 821 },
            store.ReadRecentStateChangeQueue().Select(item => item.DeviceObjid).Order().ToArray());
    }

    [Fact]
    public async Task Queue逐裝置隔離失敗_第一台失敗時第二台仍完成()
    {
        const long firstDevice = 720;
        const long secondDevice = 721;
        SeedManualBusinessDevice(firstDevice);
        SeedManualBusinessDevice(secondDevice);
        SetupOkDevices(new long[] { 10 });
        SeedCurrentMappedSensors();
        SeedCompletedMappedQueueRows(DateTime.Today);
        var today = DateTime.Today;
        var items = new[] { NewRecentStateQueueItem(firstDevice, today), NewRecentStateQueueItem(secondDevice, today) };
        _backend.PrtgStore().UpsertSensorsAndEnqueueRecentStateChanges(new[]
        {
            new PrtgSensorRow { Objid = 722, DeviceObjid = firstDevice, Name = "Ping", SensorType = "ping" }
        }, DateTime.Now, items[0]);
        _backend.PrtgStore().UpsertSensorsAndEnqueueRecentStateChanges(new[]
        {
            new PrtgSensorRow { Objid = 723, DeviceObjid = secondDevice, Name = "Ping", SensorType = "ping" }
        }, DateTime.Now, items[1]);
        _stubHandler.OnSend = (request, _) =>
        {
            var query = request.RequestUri!.Query;
            if (!query.Contains("content=messages", StringComparison.Ordinal))
                return Task.FromResult(JsonResponse("{\"treesize\":0,\"sensors\":[]}"));
            if (query.Contains($"id={firstDevice}", StringComparison.Ordinal))
                return Task.FromResult(JsonResponse("{}", HttpStatusCode.InternalServerError));
            return Task.FromResult(JsonResponse("{\"treesize\":0,\"messages\":[]}"));
        };

        await CreateService().ScopeRefreshTickAsync();

        var rows = _backend.PrtgStore().ReadRecentStateChangeQueue().ToDictionary(x => x.DeviceObjid);
        Assert.Null(rows[firstDevice].CompletedAtUtc);
        Assert.Null(rows[firstDevice].LeaseOwner);
        Assert.NotNull(rows[secondDevice].CompletedAtUtc);
        Assert.Contains(_stubHandler.RequestedUrls, url => url.Contains($"id={secondDevice}", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 範圍移除後Queue明確停止清理_重新進入時由既有鏡像重建()
    {
        const long deviceId = 730;
        var host = SeedManualBusinessDevice(deviceId);
        SetupOkDevices(new long[] { 10 });
        SeedCurrentMappedSensors();
        SeedCompletedMappedQueueRows(DateTime.Today);
        _backend.PrtgStore().UpsertSensorsAndEnqueueRecentStateChanges(new[]
        {
            new PrtgSensorRow { Objid = 731, DeviceObjid = deviceId, Name = "Ping", SensorType = "ping" }
        }, DateTime.Now, NewRecentStateQueueItem(deviceId, DateTime.Today));
        host.Active = false;
        _hostStore.Upsert(host);
        _stubHandler.OnSend = (_, _) => Task.FromResult(JsonResponse("{\"treesize\":0,\"messages\":[]}"));

        await CreateService().ScopeRefreshTickAsync();

        Assert.Empty(_stubHandler.RequestedUrls);
        Assert.DoesNotContain(_backend.PrtgStore().ReadRecentStateChangeQueue(), item => item.DeviceObjid == deviceId);
        var stopped = Assert.IsType<PrtgRecentStateChangeQueueStopSummary>(
            _backend.PrtgStore().ReadRecentStateChangeQueueStopSummary());
        Assert.Equal("business-scope-removed", stopped.Reason);
        Assert.Equal(1, stopped.StoppedCount);

        host.Active = true;
        _hostStore.Upsert(host);
        SeedCurrentMappedSensors();
        SeedCompletedMappedQueueRows(DateTime.Today);
        var service = CreateService();
        _stubHandler.OnSend = (_, _) => Task.FromResult(JsonResponse("{\"treesize\":0,\"messages\":[]}"));
        await service.ScopeRefreshTickAsync(); // Rebuilds a new row from the still-present sensor mirror and defers HTTP.
        Assert.Empty(_stubHandler.RequestedUrls);
        Assert.Null(QueueItemForDevice(deviceId).CompletedAtUtc);
        await service.ScopeRefreshTickAsync();
        Assert.Contains(_stubHandler.RequestedUrls, url => url.Contains("content=messages", StringComparison.Ordinal));
        Assert.NotNull(QueueItemForDevice(deviceId).CompletedAtUtc);
    }

    [Fact]
    public async Task 來源切換前已有排隊項_該pass不發HTTP_重新識別後下一pass才重建()
    {
        const long deviceId = 750;
        SeedManualBusinessDevice(deviceId);
        SetupOkDevices(new long[] { 10 });
        SeedCurrentMappedSensors();
        SeedCompletedMappedQueueRows(DateTime.Today);
        _backend.PrtgStore().UpsertSensorsAndEnqueueRecentStateChanges(new[]
        {
            new PrtgSensorRow { Objid = 751, DeviceObjid = deviceId, Name = "Ping", SensorType = "ping" }
        }, DateTime.Now, NewRecentStateQueueItem(deviceId, DateTime.Today));
        _settingsStore.Update(s => s.PrtgUrl = "https://new-source.example.com");
        SeedCurrentMappedSensors(); // Explicitly re-identify the synthetic source for the next two passes.
        SeedCompletedMappedQueueRows(DateTime.Today);
        _stubHandler.OnSend = (_, _) => Task.FromResult(JsonResponse("{\"treesize\":0,\"messages\":[]}"));
        var service = CreateService();
        service.ClientFactory = () => new PrtgClient(_settingsStore.Get().PrtgUrl!, "token123", 30, true,
            _stubHandler, PrtgAuthModes.Token, "", "", "", CreateFixtureBudget());

        await service.ScopeRefreshTickAsync();
        Assert.Empty(_stubHandler.RequestedUrls);
        Assert.Null(QueueItemForDevice(deviceId).CompletedAtUtc);

        await service.ScopeRefreshTickAsync();
        Assert.Contains(_stubHandler.RequestedUrls, url => url.Contains("content=messages", StringComparison.Ordinal));
        Assert.Contains(_stubHandler.RequestedUrls, url => url.StartsWith("https://new-source.example.com", StringComparison.Ordinal));
        Assert.NotNull(QueueItemForDevice(deviceId).CompletedAtUtc);
    }

    [Fact]
    public async Task 來源在狀態HTTP期間改變_回應後版本checkpoint取消且Queue保留()
    {
        const long deviceId = 740;
        SeedManualBusinessDevice(deviceId);
        SetupOkDevices(new long[] { 10 });
        SeedCurrentMappedSensors();
        SeedCompletedMappedQueueRows(DateTime.Today);
        _backend.PrtgStore().UpsertSensorsAndEnqueueRecentStateChanges(new[]
        {
            new PrtgSensorRow { Objid = 741, DeviceObjid = deviceId, Name = "Ping", SensorType = "ping" }
        }, DateTime.Now, NewRecentStateQueueItem(deviceId, DateTime.Today));
        _stubHandler.OnSend = (request, _) =>
        {
            if (request.RequestUri!.Query.Contains("content=messages", StringComparison.Ordinal))
            {
                _settingsStore.Update(s => s.PrtgUrl = "https://changed.example.com");
                return Task.FromResult(JsonResponse("{\"treesize\":0,\"messages\":[]}"));
            }
            return Task.FromResult(JsonResponse("{\"treesize\":0,\"sensors\":[]}"));
        };

        await CreateService().ScopeRefreshTickAsync();

        Assert.Contains(_stubHandler.RequestedUrls, url => url.Contains("content=messages", StringComparison.Ordinal));
        var row = QueueItemForDevice(deviceId);
        Assert.Null(row.CompletedAtUtc);
        Assert.Null(row.LeaseOwner);
    }

    [Fact]
    public async Task 業務範圍在狀態HTTP期間移除_回應後版本checkpoint取消且Queue保留()
    {
        const long deviceId = 760;
        var host = SeedManualBusinessDevice(deviceId);
        SetupOkDevices(new long[] { 10 });
        SeedCurrentMappedSensors();
        SeedCompletedMappedQueueRows(DateTime.Today);
        _backend.PrtgStore().UpsertSensorsAndEnqueueRecentStateChanges(new[]
        {
            new PrtgSensorRow { Objid = 761, DeviceObjid = deviceId, Name = "Ping", SensorType = "ping" }
        }, DateTime.Now, NewRecentStateQueueItem(deviceId, DateTime.Today));
        _stubHandler.OnSend = (request, _) =>
        {
            if (request.RequestUri!.Query.Contains("content=messages", StringComparison.Ordinal))
            {
                host.Active = false;
                _hostStore.Upsert(host);
                return Task.FromResult(JsonResponse("{\"treesize\":0,\"messages\":[]}"));
            }
            return Task.FromResult(JsonResponse("{\"treesize\":0,\"sensors\":[]}"));
        };

        await CreateService().ScopeRefreshTickAsync();

        Assert.Contains(_stubHandler.RequestedUrls, url => url.Contains("content=messages", StringComparison.Ordinal));
        var row = QueueItemForDevice(deviceId);
        Assert.Null(row.CompletedAtUtc);
        Assert.Null(row.LeaseOwner);
    }

    [Fact]
    public async Task 第一頁已寫入第二頁HTTP取消_狀態列保留且Queue不Ack並可重試()
    {
        const long deviceId = 770;
        SeedManualBusinessDevice(deviceId);
        SetupOkDevices(new long[] { 10 });
        SeedCurrentMappedSensors();
        SeedCompletedMappedQueueRows(DateTime.Today);
        _backend.PrtgStore().UpsertSensorsAndEnqueueRecentStateChanges(new[]
        {
            new PrtgSensorRow { Objid = 771, DeviceObjid = deviceId, Name = "Ping", SensorType = "ping" }
        }, DateTime.Now, NewRecentStateQueueItem(deviceId, DateTime.Today));
        var secondPage = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecondPage = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = string.Join(",", Enumerable.Range(0, 5000).Select(i =>
        {
            var changed = DateTime.Today.AddSeconds(i).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            return $"{{\"objid\":771,\"datetime\":\"{changed}\",\"status\":\"Up\",\"message\":\"event-{i}\"}}";
        }));
        _stubHandler.OnSend = async (request, token) =>
        {
            var query = request.RequestUri!.Query;
            if (!query.Contains("content=messages", StringComparison.Ordinal))
                return JsonResponse("{\"treesize\":0,\"sensors\":[]}");
            if (query.Contains("start=0", StringComparison.Ordinal))
                return JsonResponse($"{{\"treesize\":5001,\"messages\":[{events}]}}");
            secondPage.TrySetResult(true);
            await releaseSecondPage.Task.WaitAsync(token);
            token.ThrowIfCancellationRequested();
            return JsonResponse("{\"treesize\":5001,\"messages\":[]}");
        };

        using var cancel = new CancellationTokenSource();
        var service = CreateService();
        var operation = service.ScopeRefreshTickAsync(cancel.Token);
        try
        {
            await secondPage.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(_backend.PrtgStore().GetStateChanges(DateTime.Today.AddDays(-1), DateTime.Today.AddDays(1)).Count > 0);
            cancel.Cancel();
            releaseSecondPage.TrySetResult(true);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await operation.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            cancel.Cancel();
            releaseSecondPage.TrySetResult(true);
            try { await operation.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        }

        var row = QueueItemForDevice(deviceId);
        Assert.Null(row.CompletedAtUtc);
        Assert.Null(row.LeaseOwner);
        Assert.True(row.Attempts > 0);
    }

    [Fact]
    public async Task 提交後未清復原檔即中斷_重播沿用批次識別不重複加涵蓋率()
    {
        var hour = DateTime.Today.AddHours(10);
        var batch = new PrtgSnapshotJournal.Batch(Guid.NewGuid().ToString("N"), new[]
        {
            new PrtgValueRow { SensorObjid = 501, PeriodStart = hour, AvgValue = 10, MinValue = 10,
                MaxValue = 10, Coverage = 25, Quality = PrtgDataQuality.Sampled, CreatedAt = hour }
        });
        var journal = new PrtgSnapshotJournal(_backend);
        journal.Save(PrtgSnapshotJournal.Endpoint(_settingsStore.Get().PrtgUrl),
            Array.Empty<PrtgSnapshotAccumulator.CheckpointRow>(), new[] { batch }, hour);
        _backend.PrtgStore().MergeSampledValues(batch.Rows, batch.Id);
        _settingsStore.Update(s => s.PrtgEnabled = false);
        var restarted = CreateService();
        restarted.Now = () => hour.AddHours(1);
        await restarted.TickAsync();
        await restarted.TickAsync();
        Assert.Equal(25, Assert.Single(_backend.PrtgStore().GetValues(hour, hour.AddHours(1))).Coverage);
        Assert.Empty(journal.Load(PrtgSnapshotJournal.Endpoint(_settingsStore.Get().PrtgUrl), hour)!.Pending);
    }

    [Fact]
    public async Task 復原檔損壞_不覆寫不開取數請求且顯示停止原因()
    {
        var journal = new PrtgSnapshotJournal(_backend);
        Directory.CreateDirectory(Path.GetDirectoryName(journal.FilePath)!);
        File.WriteAllText(journal.FilePath, "broken");
        _stubHandler.OnSend = (_, _) => throw new InvalidOperationException("復原失敗不得開新請求");
        var service = CreateService();
        await service.TickAsync();
        Assert.Contains("復原檔", service.GetStatus().LastSkipReason);
        Assert.Contains("先備份並檢查", service.GetStatus().LastSkipReason);
        Assert.DoesNotContain("BytePositionInLine", service.GetStatus().LastSkipReason);
        Assert.Equal("broken", File.ReadAllText(journal.FilePath));
        Assert.Equal(0, service.GetStatus().ConsecutiveFailures);
    }

    [Fact]
    public async Task 復原檔無法原子寫入_停止後續取數且不誤報PRTG失敗()
    {
        SetupTargetSensors(new[] { (501L, "Ping") });
        var journal = new PrtgSnapshotJournal(_backend);
        var hour = DateTime.Today.AddHours(10);
        var service = CreateService();
        service.Now = () => hour;
        _stubHandler.OnSend = (_, _) =>
        {
            // 本輪初始 checkpoint 已寫入；模擬回應期間暫存路徑失去寫入能力。
            Directory.CreateDirectory(journal.ManifestFilePath + ".tmp");
            return Task.FromResult(JsonResponse("{\"sensors\":[{\"objid\":501,\"lastvalue_raw\":10,\"status\":\"Up\",\"lastcheck\":\"__FIXTURE_NOW__\"}]}"));
        };
        await service.TickAsync();
        Assert.Null(service.GetStatus().LastSuccessAt);
        Assert.Equal(0, service.GetStatus().ConsecutiveFailures);
        Assert.Contains("停止採集", service.GetStatus().LastSkipReason);
        service.Now = () => hour.AddMinutes(20);
        await service.TickAsync();
        Assert.Single(_stubHandler.RequestedUrls);
        Assert.Equal(1, service.GetStatus().PendingSamples);
    }

    [Fact]
    public async Task 快照後沒有補到新sensor_同小時連續三次tick只重算一次目標()
    {
        SetupTargetSensors(new[] { (501L, "Ping") });
        _stubHandler.OnSend = (_, _) => Task.FromResult(JsonResponse("{\"sensors\":[{\"objid\":501,\"lastvalue_raw\":10,\"status\":\"Up\",\"lastcheck\":\"__FIXTURE_NOW__\"}]}"));
        var hour = DateTime.Today.AddHours(10);
        var service = CreateService();

        service.Now = () => hour;
        await service.TickAsync();
        service.Now = () => hour.AddMinutes(20);
        await service.TickAsync();
        service.Now = () => hour.AddMinutes(40);
        await service.TickAsync();

        // 快照後的範圍補抓沒有補到任何 sensor，不得清掉目標快取；三個 tick 走真實路徑只整表重算一次
        Assert.Equal(1, service.TargetRefreshCount);
    }

    [Fact]
    public void 目標重算期間被請求重設_不標本小時已算過_下一次仍重算()
    {
        var service = CreateService();
        var settings = _settingsStore.Get();
        var requested = false;
        _sqlDiagnostics.OnSensorSelect = () =>
        {
            if (requested) return;
            requested = true;
            service.RequestScopeRefresh(); // 模擬請求執行緒在重算進行中要求重設
        };

        service.ResolveTargets(settings, TargetRefreshBase);
        Assert.True(requested);
        service.ResolveTargets(settings, TargetRefreshBase.AddMinutes(10));

        // 沒有世代防護的話，重算收尾會把「本小時已算過」蓋回去，第二次就不會重算
        Assert.Equal(2, service.TargetRefreshCount);
    }

    [Fact]
    public async Task 有舊來源待寫樣本時改網址_不重播不取數且保留原檔()
    {
        SetupTargetSensors(new[] { (501L, "Ping") });
        _stubHandler.OnSend = (_, _) => Task.FromResult(JsonResponse("{\"sensors\":[{\"objid\":501,\"lastvalue_raw\":10,\"status\":\"Up\",\"lastcheck\":\"__FIXTURE_NOW__\"}]}"));
        var hour = DateTime.Today.AddHours(10);
        var service = CreateService();
        service.Now = () => hour;
        await service.TickAsync();
        var journal = new PrtgSnapshotJournal(_backend);
        var journalRoot = Path.GetDirectoryName(journal.FilePath)!;
        var original = Directory.GetFiles(journalRoot, "*", SearchOption.AllDirectories).Where(path => !path.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(path => Path.GetRelativePath(journalRoot, path), path => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))));
        _settingsStore.Update(s => s.PrtgUrl = "https://new-source.example.com");
        service.Now = () => hour.AddHours(1);
        await service.TickAsync();
        Assert.Single(_stubHandler.RequestedUrls);
        Assert.Contains("來源位址或來源世代變更", service.GetStatus().LastSkipReason);
        Assert.Empty(_backend.PrtgStore().GetValues(hour, hour.AddHours(1)));
        var after = Directory.GetFiles(journalRoot, "*", SearchOption.AllDirectories).Where(path => !path.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(path => Path.GetRelativePath(journalRoot, path), path => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))));
        Assert.Equal(original, after);
    }

    [Fact]
    public async Task 另一工作者持有復原佇列鎖時_該輪不取數並說明原因_釋放後下一輪恢復()
    {
        SetupTargetSensors(new[] { (501L, "Ping") });
        _stubHandler.OnSend = (_, _) => Task.FromResult(JsonResponse("{\"sensors\":[{\"objid\":501,\"lastvalue_raw\":10,\"status\":\"Up\",\"lastcheck\":\"__FIXTURE_NOW__\"}]}"));
        var hour = DateTime.Today.AddHours(10);
        var service = CreateService();
        service.Now = () => hour;
        using var other = new PrtgSnapshotJournal(_backend);
        other.AcquireOwnership();

        await service.TickAsync();

        Assert.Empty(_stubHandler.RequestedUrls);
        Assert.Contains("另一個快照工作者", service.GetStatus().LastSkipReason);

        other.Dispose();
        service.Now = () => hour.AddMinutes(10);
        await service.TickAsync();

        Assert.Single(_stubHandler.RequestedUrls);
        Assert.DoesNotContain("另一個快照工作者", service.GetStatus().LastSkipReason ?? "");
    }

    private void SetupTargetSensors(
        IEnumerable<(long Objid, string SensorType)> targets,
        IEnumerable<(long Objid, string SensorType)>? nonTargets = null)
    {
        var store = _backend.PrtgStore();
        var today = DateTime.Today;

        // Target resolution now requires a real active host behind each OK host-map row.
        // Seed the fixture's canonical HostId only when absent; tests that deliberately
        // deactivate or merge it retain that negative condition.
        if (_hostStore.Get(1) == null)
            _hostStore.Upsert(new WebHost { HostName = "Server-01", IpAddress = "192.168.1.10", Active = true });

        store.ReplaceHostMapForDate(today, new[]
        {
            new PrtgHostMapRow
            {
                DeviceObjid = 10,
                HostId = 1,
                HostName = "Server-01",
                Ip = "192.168.1.10",
                MapStatus = PrtgMapStatus.Ok,
                MapDate = today
            }
        });

        var targetSensors = targets.Select(t => new PrtgSensorRow
        {
            Objid = t.Objid,
            DeviceObjid = 10,
            Name = $"Sensor-{t.Objid}",
            SensorType = t.SensorType,
            Status = "Up",
            Paused = false
        }).ToList();
        var sensors = targetSensors.ToList();

        if (nonTargets != null)
        {
            sensors.AddRange(nonTargets.Select(t => new PrtgSensorRow
            {
                Objid = t.Objid,
                DeviceObjid = 99,
                Name = $"Sensor-{t.Objid}",
                SensorType = t.SensorType,
                Status = "Up",
                Paused = false
            }));
        }

        store.UpsertSensors(sensors, DateTime.Now);
        // 監看政策可選縮圈：明列主機 1 與目標 sensor，非目標裝置本來就沒有對應。
        new PrtgMonitoringPolicyStore(_backend.Blob(PrtgMonitoringPolicyStore.BlobKey)).Update(policy =>
        {
            policy.Revision = Guid.NewGuid().ToString("N");
            policy.HostIds = [1];
            policy.SensorIds = targetSensors.Select(sensor => sensor.Objid).Distinct().Order().ToList();
        });
    }

    [Fact]
    public async Task Snapshot_refresh_excludes_ok_mapping_for_inactive_catalogue_host()
    {
        SetupTargetSensors(new[] { (501L, "Ping") });
        var inactive = _hostStore.Get(1)!;
        inactive.Active = false;
        _hostStore.Upsert(inactive);
        _stubHandler.OnSend = (_, _) => Task.FromResult(JsonResponse("{\"sensors\":[]}"));

        await CreateService().TickAsync();

        Assert.Empty(SnapshotUrls());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 快照回應時停用或改對應_停止後續批次且不誤記成功或連線失敗(bool changeMapping)
    {
        // Three snapshot transports may be in flight. Change scope before any response;
        // already admitted requests may finish, but the three queued batches must not start.
        SetupTargetSensors(Enumerable.Range(1, 351).Select(id => ((long)id, "ping")).ToArray());
        var threeAdmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseResponses = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        _stubHandler.OnSend = async (request, token) =>
        {
            if (Interlocked.Increment(ref started) == 3) threeAdmitted.TrySetResult();
            await releaseResponses.Task.WaitAsync(token);
            return FilteredValues(request.RequestUri!.ToString());
        };
        using var parent = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var service = CreateService();
        var tick = service.TickAsync(parent.Token);
        try
        {
            await threeAdmitted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(3, started);
            if (changeMapping) _backend.PrtgStore().UpsertManualMap(new PrtgManualMapRow { DeviceObjid = 10, HostId = 2 });
            else _settingsStore.Update(s => s.PrtgEnabled = false);
            releaseResponses.TrySetResult();
            await tick.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            releaseResponses.TrySetResult();
            if (!tick.IsCompleted) parent.Cancel();
            try { await tick.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) when (parent.IsCancellationRequested) { }
        }
        Assert.Equal(3, _stubHandler.RequestedUrls.Count);
        var admittedBatches = _stubHandler.RequestedUrls.Select(FilterObjids).ToArray();
        Assert.All(admittedBatches, batch => Assert.Equal(100, batch.Count));
        var admittedIds = admittedBatches.SelectMany(ids => ids).ToArray();
        Assert.Equal(300, admittedIds.Distinct().Count());
        Assert.All(admittedIds, id => Assert.InRange(id, 1L, 351L));
        Assert.Null(service.GetStatus().LastSuccessAt);
        Assert.Equal(0, service.GetStatus().ConsecutiveFailures);
        Assert.Equal(0, service.Accumulator.SampleCount);
        Assert.False(parent.IsCancellationRequested);
        Assert.Contains("設定已變更", service.GetStatus().LastSkipReason);
    }

    [Fact]
    public void 範圍版本_一般回報不變更_停用主機及人工對應會變更()
    {
        var host = _hostStore.Upsert(new WebHost { HostName = "scope-host", Active = true });
        var reader = new PrtgScopeRevisionReader(_backend, _hostStore);
        var original = reader.Read();
        _hostStore.TouchNetiq(host.HostId, "更新顯示名稱", DateTime.Now);
        Assert.Equal(original, reader.Read());
        host.Active = false;
        _hostStore.Upsert(host);
        var inactive = reader.Read();
        Assert.NotEqual(original, inactive);
        _backend.PrtgStore().UpsertManualMap(new PrtgManualMapRow { DeviceObjid = 10, HostId = host.HostId });
        Assert.NotEqual(inactive, reader.Read());
    }

    [Theory]
    [InlineData("hosts")]
    [InlineData("sentinels")]
    [InlineData("prtg_scope_revision")]
    [InlineData("prtg_monitoring_policy")]
    [InlineData("rules")]
    public void 範圍版本_五個來源blob版本變更都會被偵測(string key)
    {
        var host = _hostStore.Upsert(new WebHost { HostName = "scope-host", Active = true });
        var sentinels = new SentinelStore(_backend.Blob("sentinels"));
        var sentinel = sentinels.Upsert(new Sentinel { Name = "scope-sentinel", BaseUrl = "https://sentinel.example" });
        var reader = new PrtgScopeRevisionReader(_backend, _hostStore);
        var original = reader.Read();

        switch (key)
        {
            case "hosts":
                host.Active = false;
                _hostStore.Upsert(host);
                break;
            case "sentinels":
                sentinel.BaseUrl = "https://sentinel-updated.example";
                sentinels.Upsert(sentinel);
                break;
            default:
                _backend.Blob(key).Mutate(current => ((current ?? string.Empty) + "changed", true));
                break;
        }

        Assert.NotEqual(original, reader.Read());
    }

    [Fact]
    public void 範圍版本_固定五個blob只執行一次版本欄位查詢並記錄一次效能操作()
    {
        var reader = new PrtgScopeRevisionReader(_backend, _hostStore);
        _ = reader.Read(); // Warm the host/sentinel fingerprints so the measured read is only the five-key query.
        _sqlDiagnostics.Reset();
        var operationsBefore = _backend.Performance.Snapshot().TotalOperations;

        _ = reader.Read();

        Assert.Equal(operationsBefore + 1, _backend.Performance.Snapshot().TotalOperations);
        var commands = _sqlDiagnostics.BlobSelectCommands;
        var sql = Assert.Single(commands);
        Assert.Contains("lf_blobs", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("blob_key", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("version", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("content", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("openjson", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("hosts")]
    [InlineData("sentinels")]
    [InlineData("prtg_scope_revision")]
    [InlineData("prtg_monitoring_policy")]
    [InlineData("rules")]
    public void 範圍版本_資料庫不分大小寫時沿用舊鍵名仍偵測變更(string key)
    {
        // Only this test's owned database is changed. Exercise database equality semantics,
        // rather than changing the application's dictionary comparer or pretending SQLite is SQL Server.
        using (var context = _backend.CreateContext())
        {
            context.Database.ExecuteSqlRaw("""
                CREATE TABLE lf_blobs_scope_test (
                    blob_key TEXT COLLATE NOCASE NOT NULL PRIMARY KEY,
                    content TEXT NOT NULL, updated_at TEXT NOT NULL, version INTEGER NOT NULL);
                INSERT INTO lf_blobs_scope_test SELECT blob_key, content, updated_at, version FROM lf_blobs;
                DROP TABLE lf_blobs;
                ALTER TABLE lf_blobs_scope_test RENAME TO lf_blobs;
                """);
        }
        var host = _hostStore.Upsert(new WebHost { HostName = "scope-case-host", Active = true });
        var sentinels = new SentinelStore(_backend.Blob("sentinels"));
        var sentinel = sentinels.Upsert(new Sentinel { Name = "scope-case-source", BaseUrl = "https://source.example" });
        if (key is not ("hosts" or "sentinels"))
            _backend.Blob(key).Mutate(_ => ("initial", true));
        using (var context = _backend.CreateContext())
            context.Database.ExecuteSqlInterpolated($"UPDATE lf_blobs SET blob_key={key.ToUpperInvariant()} WHERE blob_key={key}");
        var reader = new PrtgScopeRevisionReader(_backend, _hostStore);
        var before = reader.Read();
        var version = _backend.Blob(key).ReadVersion();
        if (key == "hosts") { host.Active = false; _hostStore.Upsert(host); }
        else if (key == "sentinels") { sentinel.BaseUrl = "https://changed.example"; sentinels.Upsert(sentinel); }
        else _backend.Blob(key).Mutate(_ => ("changed", true));
        Assert.True(_backend.Blob(key).ReadVersion() > version);
        Assert.NotEqual(before, reader.Read());
    }

    private static HttpResponseMessage XmlResponse(string xml) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(xml, Encoding.UTF8, "application/xml")
    };

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode code = HttpStatusCode.OK)
    {
        var responseNow = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        var responseJson = json.Replace(FixtureNowMarker, responseNow, StringComparison.Ordinal);
        return new HttpResponseMessage(code)
        {
            Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
        };
    }

    private sealed class SnapshotSqlDiagnosticRecorder : DbCommandInterceptor
    {
        private const int MaximumCapturedBlobSelects = 16;
        private readonly List<string> _blobSelectCommands = [];
        private readonly object _commandsGate = new();
        private long _sensorSelectCount;
        private long _identityBatchSelectCount;
        private long _sensorWriteCount;
        private long _blobWriteCount;
        private long _sensorSelectMs;
        private long _identityBatchSelectMs;
        private long _sensorWriteMs;
        private long _blobWriteMs;

        public long SensorSelectCount => Interlocked.Read(ref _sensorSelectCount);

        /// <summary>每次 sensor 表 SELECT 開始時呼叫（測試用：在整表重算途中插入其他動作）</summary>
        public Action? OnSensorSelect { get; set; }

        public IReadOnlyList<string> BlobSelectCommands
        {
            get { lock (_commandsGate) return _blobSelectCommands.ToArray(); }
        }

        public void Reset()
        {
            Interlocked.Exchange(ref _sensorSelectCount, 0);
            Interlocked.Exchange(ref _identityBatchSelectCount, 0);
            Interlocked.Exchange(ref _sensorWriteCount, 0);
            Interlocked.Exchange(ref _blobWriteCount, 0);
            Interlocked.Exchange(ref _sensorSelectMs, 0);
            Interlocked.Exchange(ref _identityBatchSelectMs, 0);
            Interlocked.Exchange(ref _sensorWriteMs, 0);
            Interlocked.Exchange(ref _blobWriteMs, 0);
            lock (_commandsGate) _blobSelectCommands.Clear();
        }

        public string ReadAndReset()
        {
            var summary = string.Format(CultureInfo.InvariantCulture,
                "sensor_selects={0}/{1}ms; identity_batch_selects={2}/{3}ms; sensor_writes={4}/{5}ms; blob_writes={6}/{7}ms",
                Interlocked.Read(ref _sensorSelectCount), Interlocked.Read(ref _sensorSelectMs),
                Interlocked.Read(ref _identityBatchSelectCount), Interlocked.Read(ref _identityBatchSelectMs),
                Interlocked.Read(ref _sensorWriteCount), Interlocked.Read(ref _sensorWriteMs),
                Interlocked.Read(ref _blobWriteCount), Interlocked.Read(ref _blobWriteMs));
            Reset();
            return summary;
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            CountStarted(command.CommandText);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            CountStarted(command.CommandText);
            return ValueTask.FromResult(result);
        }

        public override DbDataReader ReaderExecuted(DbCommand command, CommandExecutedEventData eventData,
            DbDataReader result)
        {
            AddElapsed(command.CommandText, eventData.Duration);
            return result;
        }

        public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command,
            CommandExecutedEventData eventData, DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            AddElapsed(command.CommandText, eventData.Duration);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<int> NonQueryExecuting(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result)
        {
            CountStarted(command.CommandText);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            CountStarted(command.CommandText);
            return ValueTask.FromResult(result);
        }

        public override int NonQueryExecuted(DbCommand command, CommandExecutedEventData eventData, int result)
        {
            AddElapsed(command.CommandText, eventData.Duration);
            return result;
        }

        public override ValueTask<int> NonQueryExecutedAsync(DbCommand command,
            CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            AddElapsed(command.CommandText, eventData.Duration);
            return ValueTask.FromResult(result);
        }

        private void CountStarted(string sql)
        {
            if (sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) &&
                sql.Contains("lf_blobs", StringComparison.OrdinalIgnoreCase))
            {
                lock (_commandsGate)
                {
                    if (_blobSelectCommands.Count < MaximumCapturedBlobSelects)
                        _blobSelectCommands.Add(sql);
                }
            }
            var kind = Classify(sql);
            switch (kind)
            {
                case CommandKind.SensorSelect: Interlocked.Increment(ref _sensorSelectCount); OnSensorSelect?.Invoke(); break;
                case CommandKind.IdentityBatchSelect: Interlocked.Increment(ref _identityBatchSelectCount); break;
                case CommandKind.SensorWrite: Interlocked.Increment(ref _sensorWriteCount); break;
                case CommandKind.BlobWrite: Interlocked.Increment(ref _blobWriteCount); break;
            }
        }

        private void AddElapsed(string sql, TimeSpan duration)
        {
            var milliseconds = (long)Math.Ceiling(duration.TotalMilliseconds);
            var kind = Classify(sql);
            switch (kind)
            {
                case CommandKind.SensorSelect: Interlocked.Add(ref _sensorSelectMs, milliseconds); break;
                case CommandKind.IdentityBatchSelect: Interlocked.Add(ref _identityBatchSelectMs, milliseconds); break;
                case CommandKind.SensorWrite: Interlocked.Add(ref _sensorWriteMs, milliseconds); break;
                case CommandKind.BlobWrite: Interlocked.Add(ref _blobWriteMs, milliseconds); break;
            }
        }

        private static CommandKind Classify(string sql)
        {
            var isSelect = sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase);
            if (isSelect && sql.Contains("lf_prtg_sensors", StringComparison.OrdinalIgnoreCase))
                return CommandKind.SensorSelect;
            if (isSelect && sql.Contains("lf_blobs", StringComparison.OrdinalIgnoreCase) &&
                sql.Contains(" IN (", StringComparison.OrdinalIgnoreCase) &&
                (sql.Contains("substr(", StringComparison.OrdinalIgnoreCase) ||
                 sql.Contains("substring(", StringComparison.OrdinalIgnoreCase)))
                return CommandKind.IdentityBatchSelect;
            if (!isSelect && sql.Contains("lf_prtg_sensors", StringComparison.OrdinalIgnoreCase))
                return CommandKind.SensorWrite;
            if (!isSelect && sql.Contains("lf_blobs", StringComparison.OrdinalIgnoreCase))
                return CommandKind.BlobWrite;
            return CommandKind.Other;
        }

        private enum CommandKind { Other, SensorSelect, IdentityBatchSelect, SensorWrite, BlobWrite }
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> OnSend { get; set; } =
            (_, _) => throw new InvalidOperationException("測試未設定 OnSend");

        public List<string> RequestedUrls { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            lock (RequestedUrls)
            {
                RequestedUrls.Add(url);
            }
            return await OnSend(request, cancellationToken);
        }
    }

    private sealed class TestConsole : IRunConsole
    {
        public List<string> Lines { get; } = new();
        public void WriteLine(string message = "") => Lines.Add(message);
    }

    private sealed class FakeHostApplicationLifetime : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource _stoppingCts = new();
        private readonly CancellationTokenSource _startedCts = new();
        private readonly CancellationTokenSource _stoppedCts = new();

        public CancellationToken ApplicationStarted => _startedCts.Token;
        public CancellationToken ApplicationStopping => _stoppingCts.Token;
        public CancellationToken ApplicationStopped => _stoppedCts.Token;

        public void StopApplication() => _stoppingCts.Cancel();
    }

    [Fact]
    public async Task TickAsync_PrtgEnabled為false_不發送請求()
    {
        _settingsStore.Update(s => s.PrtgEnabled = false);
        _stubHandler.OnSend = (_, _) => Task.FromResult(JsonResponse("{}"));

        var service = CreateService();
        await service.TickAsync();

        Assert.Empty(_stubHandler.RequestedUrls);
    }

    [Fact]
    public async Task 同一小時縮小白名單_下一輪不再查已移除感測器()
    {
        SetupTargetSensors(new[] { (101L, "Ping"), (102L, "SNMP Traffic 64bit") });
        _settingsStore.Update(s => s.PrtgSensorTypeWhitelist = new List<string> { "Ping", "SNMP Traffic 64bit" });
        _stubHandler.OnSend = (req, _) => Task.FromResult(FilteredValues(req.RequestUri!.ToString()));
        var service = CreateService();
        var clock = DateTime.Today.AddHours(10);
        service.Now = () => clock;

        await service.TickAsync();
        Assert.Contains(102L, FilterObjids(SnapshotUrls().Last()));

        _settingsStore.Update(s => s.PrtgSensorTypeWhitelist = new List<string> { "ping" });
        // A settings revision changes the immutable admission contract. Rebuild matching
        // synthetic evidence for the narrowed target scope before exercising the next tick.
        clock = clock.AddMinutes(15);
        await service.TickAsync();

        Assert.Equal(new[] { 101L }, FilterObjids(SnapshotUrls().Last()));
    }

    [Fact]
    public async Task TickAsync_結構同步執行中_不發請求且解除後第一次仍發()
    {
        var tableJson = "{\"treesize\":1,\"sensors\":[{\"objid\":101,\"lastvalue_raw\":10,\"interval\":\"60 s\",\"status\":\"Up\",\"lastcheck\":\"__FIXTURE_NOW__\"}]}";
        _stubHandler.OnSend = (_, _) => Task.FromResult(JsonResponse(tableJson));

        SetupTargetSensors(new[] { (101L, "Ping") });

        var service = CreateService();

        Assert.True(_syncState.TryBegin());
        Assert.True(_structureSync.IsRunning);

        // 第 1 次 tick：結構同步執行中，不發請求
        await service.TickAsync();
        Assert.Empty(_stubHandler.RequestedUrls);
        Assert.Null(service.GetStatus().LastSuccessAt);

        // 第 2 次 tick：依然在執行中，不發請求且不改變狀態
        await service.TickAsync();
        Assert.Empty(_stubHandler.RequestedUrls);
        Assert.Null(service.GetStatus().LastSuccessAt);

        // 結構同步結束
        _syncState.EndRun(true);
        Assert.False(_structureSync.IsRunning);

        // 旗標解除後第 1 次 tick：發送請求並成功
        await service.TickAsync();
        Assert.Single(_stubHandler.RequestedUrls);
        Assert.NotNull(service.GetStatus().LastSuccessAt);
    }

    [Fact]
    public async Task 暫停超過15分鐘後恢復_寫出暫停時長()
    {
        var tableJson = "{\"treesize\":1,\"sensors\":[{\"objid\":101,\"lastvalue_raw\":10,\"interval\":\"60 s\",\"status\":\"Up\",\"lastcheck\":\"__FIXTURE_NOW__\"}]}";
        _stubHandler.OnSend = (_, _) => Task.FromResult(JsonResponse(tableJson));
        SetupTargetSensors(new[] { (101L, "Ping") });

        var service = CreateService();
        var clock = DateTime.Today.AddHours(10);
        service.Now = () => clock;

        Assert.True(_syncState.TryBegin());
        await service.TickAsync();

        clock = DateTime.Today.AddHours(10).AddMinutes(40);
        _syncState.EndRun(true);
        await service.TickAsync();

        Assert.Contains(Outputs(service), l =>
            l == "快照已恢復：因「結構同步執行中，暫停快照」暫停 40 分鐘（10:00～10:40），這段期間的取樣列 coverage 會偏低");

        // 已清掉暫停開始時間：之後正常 tick 不再重複寫
        clock = clock.AddMinutes(20);
        await service.TickAsync();
        Assert.Single(Outputs(service), l => l.StartsWith("快照已恢復"));
    }

    [Fact]
    public async Task 暫停不到15分鐘_不寫()
    {
        var tableJson = "{\"treesize\":1,\"sensors\":[{\"objid\":101,\"lastvalue_raw\":10,\"interval\":\"60 s\",\"status\":\"Up\",\"lastcheck\":\"__FIXTURE_NOW__\"}]}";
        _stubHandler.OnSend = (_, _) => Task.FromResult(JsonResponse(tableJson));
        SetupTargetSensors(new[] { (101L, "Ping") });

        var service = CreateService();
        var clock = DateTime.Today.AddHours(10);
        service.Now = () => clock;

        Assert.True(_syncState.TryBegin());
        await service.TickAsync();

        clock = DateTime.Today.AddHours(10).AddMinutes(10);
        _syncState.EndRun(true);
        await service.TickAsync();

        Assert.DoesNotContain(Outputs(service), l => l.StartsWith("快照已恢復"));
        Assert.Single(_stubHandler.RequestedUrls); // 恢復後照常快照，不是整條沒走到
    }

    [Fact]
    public async Task 暫停中原因改變_不重設開始時間且印最後原因()
    {
        var tableJson = "{\"treesize\":1,\"sensors\":[{\"objid\":101,\"lastvalue_raw\":10,\"interval\":\"60 s\",\"status\":\"Up\",\"lastcheck\":\"__FIXTURE_NOW__\"}]}";
        _stubHandler.OnSend = (_, _) => Task.FromResult(JsonResponse(tableJson));
        SetupTargetSensors(new[] { (101L, "Ping") });

        var service = CreateService();
        var clock = DateTime.Today.AddHours(10);
        service.Now = () => clock;

        Assert.True(_syncState.TryBegin());
        await service.TickAsync();

        // 10:10 同步結束但回填開始：原因換了，開始時間仍是 10:00
        clock = DateTime.Today.AddHours(10).AddMinutes(10);
        _syncState.EndRun(true);
        Assert.True(_backfillState.TryBeginRun(out _));
        await service.TickAsync();

        clock = DateTime.Today.AddHours(10).AddMinutes(30);
        _backfillState.FinishRun(true, cancelled: false);
        await service.TickAsync();

        Assert.Contains(Outputs(service), l =>
            l.Contains("因「歷史回填執行中，暫停快照」暫停 30 分鐘（10:00～10:30）"));
    }

    [Fact]
    public async Task TickAsync_正常一次快照_僅目標集合內感測器進累積器()
    {
        SetupTargetSensors(new[] { (101L, "Ping"), (102L, "Ping") }, nonTargets: new[] { (103L, "Ping") });

        var json = "{\"treesize\":3,\"sensors\":[" +
                    "{\"objid\":101,\"lastvalue_raw\":10,\"interval\":\"60 s\",\"status\":\"Up\",\"lastcheck\":\"__FIXTURE_NOW__\"}," +
                    "{\"objid\":102,\"lastvalue_raw\":20,\"interval\":\"60 s\",\"status\":\"Up\",\"lastcheck\":\"__FIXTURE_NOW__\"}" +
                   "]}";
        _stubHandler.OnSend = (_, _) => Task.FromResult(JsonResponse(json));

        var service = CreateService();
        await service.TickAsync();

        var status = service.GetStatus();
        Assert.Equal(2, status.PendingSamples);
        Assert.Equal(2, status.LastSensorCount);
    }

    [Fact]
    public async Task TickAsync_流量類正規化換算_非流量類維持原值()
    {
        SetupTargetSensors(new[] { (201L, "SNMP Traffic 64bit"), (202L, "Ping") });

        var json = "{\"treesize\":2,\"sensors\":[" +
                   "{\"objid\":201,\"lastvalue_raw\":100,\"interval\":\"60 s\",\"status\":\"Up\",\"lastcheck\":\"__FIXTURE_NOW__\"}," +
                   "{\"objid\":202,\"lastvalue_raw\":100,\"interval\":\"60 s\",\"status\":\"Up\",\"lastcheck\":\"__FIXTURE_NOW__\"}" +
                   "]}";
        _stubHandler.OnSend = (_, _) => Task.FromResult(JsonResponse(json));

        var service = CreateService();
        await service.TickAsync();

        var rows = service.Accumulator.DrainAll(1, DateTime.Now);
        var row201 = rows.Single(r => r.SensorObjid == 201);
        var row202 = rows.Single(r => r.SensorObjid == 202);

        Assert.Equal(6000.0, row201.AvgValue); // 100 * 3600 / 60
        Assert.Equal(100.0, row202.AvgValue);  // 100
    }

    [Fact]
    public async Task TickAsync_取樣途中目標快取被重設_流量類仍依同輪類型表換算()
    {
        SetupTargetSensors(new[] { (211L, "SNMP Traffic 64bit"), (212L, "Ping") });
        var json = "{\"treesize\":2,\"sensors\":[" +
                   "{\"objid\":211,\"lastvalue_raw\":100,\"interval\":\"60 s\",\"status\":\"Up\",\"lastcheck\":\"__FIXTURE_NOW__\"}," +
                   "{\"objid\":212,\"lastvalue_raw\":100,\"interval\":\"60 s\",\"status\":\"Up\",\"lastcheck\":\"__FIXTURE_NOW__\"}" +
                   "]}";
        var service = CreateService();
        _stubHandler.OnSend = (_, _) =>
        {
            // 目標已解析、回應尚未處理時，請求執行緒要求重設（清掉目標與類型表）
            service.RequestScopeRefresh();
            return Task.FromResult(JsonResponse(json));
        };

        await service.TickAsync();

        var rows = service.Accumulator.DrainAll(1, DateTime.Now);
        Assert.Equal(6000.0, rows.Single(r => r.SensorObjid == 211).AvgValue);
        Assert.Equal(100.0, rows.Single(r => r.SensorObjid == 212).AvgValue);
    }

    [Fact]
    public void 目標解析_類型表與目標來自同一份讀取_重設後下一次才整份換新()
    {
        SetupTargetSensors(new[] { (221L, "SNMP Traffic 64bit") });
        var service = CreateService();
        var settings = _settingsStore.Get();
        var now = DateTime.Now;

        Assert.Equal(new long[] { 221 }, service.ResolveTargets(settings, now, out var types));
        Assert.Equal("SNMP Traffic 64bit", types[221]);

        service.RequestScopeRefresh();
        // 已取得的類型表不受重設影響（本輪換算用的是這一份）
        Assert.Equal("SNMP Traffic 64bit", types[221]);
        Assert.Equal(new long[] { 221 }, service.ResolveTargets(settings, now, out var next));
        Assert.Equal("SNMP Traffic 64bit", next[221]);
    }

    [Fact]
    public void 結構同步完成後_同一小時內下一次解析就採用新的感測器集合()
    {
        SetupTargetSensors(new[] { (231L, "Ping") });
        var service = CreateService();
        var settings = _settingsStore.Get();
        var now = DateTime.Now;
        Assert.Equal(new long[] { 231 }, service.ResolveTargets(settings, now));

        // 結構同步把新感測器寫進鏡像（監看政策也納入它）
        SetupTargetSensors(new[] { (231L, "Ping"), (232L, "Ping") });

        // 沒有結構同步完成：同小時沿用快取，不整表重算
        Assert.Equal(new long[] { 231 }, service.ResolveTargets(settings, now));

        _structureSync.RecordCompletion();

        Assert.Equal(new long[] { 231, 232 }, service.ResolveTargets(settings, now).OrderBy(x => x).ToArray());
        // 同一次完成只重算一次
        var count = service.TargetRefreshCount;
        service.ResolveTargets(settings, now);
        Assert.Equal(count, service.TargetRefreshCount);
    }

    [Fact]
    public async Task TickAsync_Interval無法解析_以60秒計且記錄警告()
    {
        SetupTargetSensors(new[] { (301L, "SNMP Traffic 64bit") });

        var json = "{\"treesize\":1,\"sensors\":[" +
                   "{\"objid\":301,\"lastvalue_raw\":100,\"interval\":\"abc\",\"status\":\"Up\",\"lastcheck\":\"__FIXTURE_NOW__\"}" +
                   "]}";
        _stubHandler.OnSend = (_, _) => Task.FromResult(JsonResponse(json));

        var console = new TestConsole();
        var service = CreateService(console);
        await service.TickAsync();

        var rows = service.Accumulator.DrainAll(1, DateTime.Now);
        var row301 = rows.Single(r => r.SensorObjid == 301);
        Assert.Equal(6000.0, row301.AvgValue);

        Assert.Contains(console.Lines, l => l.Contains("無法解析") && l.Contains("以 60 秒計"));
        Assert.Contains(Outputs(service), l => l.Contains("無法解析") && l.Contains("以 60 秒計"));
    }

    /// <summary>
    /// PRTG 呼叫成功但整點寫入資料庫失敗：取出的列已不在累積器，必須留著下次再寫，
    /// 而且這不是 PRTG 的失敗，不能推進退避。
    /// </summary>
    [Fact]
    public async Task TickAsync_整點寫入資料庫失敗_列留待下次重試且不計為PRTG失敗()
    {
        SetupTargetSensors(new[] { (501L, "Ping") });
        var json = "{\"treesize\":1,\"sensors\":[{\"objid\":501,\"lastvalue_raw\":10,\"interval\":\"60 s\",\"status\":\"Up\",\"lastcheck\":\"__FIXTURE_NOW__\"}]}";
        _stubHandler.OnSend = (_, _) => Task.FromResult(JsonResponse(json));

        var console = new TestConsole();
        var service = CreateService(console);
        var clock = DateTime.Today.AddHours(10).AddMinutes(5);
        service.Now = () => clock;

        // 10:05 取到一筆樣本，留在 10 點桶
        await service.TickAsync();
        Assert.Equal(1, service.GetStatus().PendingSamples);

        // 讓數值表暫時不存在：跨到 11 點後的整點寫入會失敗
        var dbPath = Path.Combine(_dir, "test.db");
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "ALTER TABLE lf_prtg_values RENAME TO lf_prtg_values_hidden";
            cmd.ExecuteNonQuery();
        }

        clock = clock.AddHours(1);
        await service.TickAsync();
        var status = service.GetStatus();
        Assert.NotNull(status.LastSuccessAt);
        Assert.Equal(0, status.ConsecutiveFailures);
        Assert.Equal(15, status.IntervalMinutes);
        Assert.Contains(console.Lines, l => l.Contains("寫入資料庫失敗") && l.Contains("留待下次重試"));

        // 表回來後，下一次快照把留著的列補寫進去
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "ALTER TABLE lf_prtg_values_hidden RENAME TO lf_prtg_values";
            cmd.ExecuteNonQuery();
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

        clock = clock.AddMinutes(15);
        await service.TickAsync();

        var written = _backend.PrtgStore().GetDailyValueAggregations(DateTime.Today, DateTime.Today.AddDays(1));
        var row = Assert.Single(written, a => a.SensorObjid == 501);
        // 只有 1 個樣本（coverage 25），是一列 sampled 但不可用：總數 1、可用 0
        Assert.Equal(1, row.TotalCount);
        Assert.Equal(0, row.UsableCount);
    }

    /// <summary>
    /// 退避期間取到的樣本本來就少，coverage 要照策略設定的間隔算（15 分鐘＝一小時 4 個），
    /// 不能照拉長後的間隔算——否則 1 個樣本會被算成滿涵蓋，通過可用門檻進基線。
    /// </summary>
    [Fact]
    public async Task TickAsync_退避期間的coverage_以策略間隔而非生效間隔計算()
    {
        SetupTargetSensors(new[] { (601L, "Ping") });
        var service = CreateService();
        var clock = DateTime.Today.AddHours(10);
        service.Now = () => clock;

        _stubHandler.OnSend = (_, _) => throw new HttpRequestException("Simulated HTTP failure");
        for (var i = 0; i < 3; i++)
        {
            await service.TickAsync();
            // The failed transport invalidates the prior capacity proof. Supply fresh
            // synthetic pilot evidence so the next scheduled attempt reaches backoff logic.
            clock = clock.AddMinutes(15);
        }
        Assert.Equal(30, service.GetStatus().IntervalMinutes);

        // 失敗在 10:00／10:15／10:30，退避後間隔 30 分鐘；11:00 成功一次：11 點桶只有 1 個樣本
        var successJson = "{\"treesize\":1,\"sensors\":[{\"objid\":601,\"lastvalue_raw\":50,\"interval\":\"60 s\",\"status\":\"Up\",\"lastcheck\":\"__FIXTURE_NOW__\"}]}";
        _stubHandler.OnSend = (_, _) => Task.FromResult(JsonResponse(successJson));
        clock = DateTime.Today.AddHours(11);
        await service.TickAsync();
        Assert.Equal(0, service.GetStatus().ConsecutiveFailures);

        // 跨到 12 點，整點寫出 11 點桶
        clock = DateTime.Today.AddHours(12);
        await service.TickAsync();

        var rows = _backend.PrtgStore().GetDailyValueAggregations(DateTime.Today, DateTime.Today.AddDays(1));
        var agg = Assert.Single(rows, a => a.SensorObjid == 601);
        // 1 個樣本 ÷ 期望 4 個 ＝ 25，coverage 不足 75 → 不算可用列
        Assert.Equal(0, agg.UsableCount);
        Assert.Equal(1, agg.OtherCount);
    }

    /// <summary>
    /// 退避必須真的讓出 PRTG：失敗之後，未到生效間隔的 tick 不能再發請求。
    /// 以「上次成功」量間隔的話，PRTG 一直回不來時上次成功永遠停在過去（或根本沒有），
    /// 間隔條件恆成立，服務會每一輪都打一次全量快照——正好是退避要防止的事。
    /// 用 ConsecutiveFailures 當訊號：被跳過的 tick 不會增加它，真的去打而失敗才會。
    /// </summary>
    [Fact]
    public async Task TickAsync_失敗後未到間隔_不重打PRTG()
    {
        SetupTargetSensors(new[] { (501L, "Ping") });
        var service = CreateService();
        var clock = DateTime.Today.AddHours(10);
        service.Now = () => clock;

        _stubHandler.OnSend = (_, _) => throw new HttpRequestException("Simulated HTTP failure");

        await service.TickAsync();
        Assert.Equal(1, service.GetStatus().ConsecutiveFailures);

        // 一分鐘後，遠小於保守策略的 15 分鐘：不得再打
        clock = clock.AddMinutes(1);
        await service.TickAsync();
        Assert.Equal(1, service.GetStatus().ConsecutiveFailures);

        // 距上次嘗試滿 15 分鐘：可以再試
        clock = clock.AddMinutes(14);
        await service.TickAsync();
        Assert.Equal(2, service.GetStatus().ConsecutiveFailures);
    }

    [Fact]
    public async Task TickAsync_整點寫出_累積器上一小時資料寫入lf_prtg_values()
    {
        SetupTargetSensors(new[] { (501L, "Ping") });

        var now = DateTime.Now;
        var prevHour = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0).AddHours(-1);

        var successJson = "{\"treesize\":1,\"sensors\":[{\"objid\":501,\"lastvalue_raw\":50,\"interval\":\"60 s\",\"status\":\"Up\",\"lastcheck\":\"__FIXTURE_NOW__\"}]}";
        _stubHandler.OnSend = (_, _) => Task.FromResult(JsonResponse(successJson));

        var service = CreateService();
        service.Accumulator.Add(501L, prevHour.AddMinutes(15), 88.0);
        service.Accumulator.Add(501L, prevHour.AddMinutes(30), 92.0);

        await service.TickAsync();

        var store = _backend.PrtgStore();
        var values = store.GetValues(prevHour, prevHour.AddHours(1));
        Assert.Single(values);
        var row = values[0];
        Assert.Equal(501L, row.SensorObjid);
        Assert.Equal(prevHour, row.PeriodStart);
        Assert.Equal(PrtgDataQuality.Sampled, row.Quality);
        Assert.Equal(90.0, row.AvgValue);
    }


    [Fact]
    public void ApplicationStopping_站台關閉時寫出當前小時殘存樣本()
    {
        SetupTargetSensors(new[] { (701L, "Ping") });
        var service = CreateService();

        var now = DateTime.Now;
        var currentHour = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0);

        service.Accumulator.Add(701L, currentHour.AddMinutes(5), 75.0);
        Assert.Equal(1, service.GetStatus().PendingSamples);

        _lifetime.StopApplication();

        Assert.Equal(0, service.GetStatus().PendingSamples);

        var store = _backend.PrtgStore();
        var values = store.GetValues(currentHour, currentHour.AddHours(1));
        Assert.Single(values);
        Assert.Equal(701L, values[0].SensorObjid);
        Assert.Equal(PrtgDataQuality.Sampled, values[0].Quality);
        Assert.Equal(75.0, values[0].AvgValue);
    }

    [Fact]
    public async Task 待寫樣本_資料庫恢復後即使停用PRTG仍補寫且狀態如實顯示()
    {
        var service = CreateService();
        var hour = DateTime.Today.AddHours(8);
        var rows = new[] { new PrtgValueRow
        {
            SensorObjid = 701,
            PeriodStart = hour,
            AvgValue = 42,
            Coverage = 25,
            Quality = PrtgDataQuality.Sampled,
            CreatedAt = hour.AddMinutes(15)
        } };
        var dbOptions = new DbContextOptionsBuilder<LfDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_dir, "test.db")}").Options;
        using (var ctx = new LfDbContext(dbOptions))
            ctx.Database.ExecuteSqlRaw("DROP TABLE lf_prtg_values");

        typeof(PrtgSnapshotHostedService)
            .GetMethod("WriteSampledRows", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(service, new object[] { rows });
        Assert.Equal(1, service.GetStatus().PendingSamples);

        using (var ctx = new LfDbContext(dbOptions)) SchemaUpgrader.Upgrade(ctx);
        _settingsStore.Update(s => s.PrtgEnabled = false);
        await service.TickAsync();

        Assert.Equal(0, service.GetStatus().PendingSamples);
        Assert.Single(_backend.PrtgStore().GetValues(hour, hour.AddHours(1)));
        Assert.Empty(_stubHandler.RequestedUrls);
    }

    [Fact]
    public async Task SQL已提交但ack段尚未發布_恢復以同一GUID重試且coverage不重複()
    {
        var service = CreateService();
        var now = DateTime.Today.AddHours(8);
        service.Now = () => now;
        var journal = (PrtgSnapshotJournal)typeof(PrtgSnapshotHostedService)
            .GetField("_journal", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(service)!;
        var durableWrites = 0;
        journal.FaultPoint = point =>
        {
            if (point == "after-segment-flush" && ++durableWrites == 2)
                throw new IOException("simulated crash before ack manifest");
        };
        var row = new PrtgValueRow
        {
            SensorObjid = 801,
            PeriodStart = now,
            AvgValue = 12,
            MinValue = 12,
            MaxValue = 12,
            Coverage = 50,
            Quality = PrtgDataQuality.Sampled,
            CreatedAt = now
        };
        typeof(PrtgSnapshotHostedService)
            .GetMethod("WriteSampledRows", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(service, new object[] { new[] { row } });
        Assert.Equal(1, service.GetStatus().PendingSamples);
        var endpoint = PrtgSnapshotJournal.Binding(_backend, _settingsStore.Get().PrtgUrl);
        var queued = new PrtgSnapshotJournal(_backend).Load(endpoint, now)!.Pending;
        var batch = Assert.Single(queued);
        var saved = Assert.Single(_backend.PrtgStore().GetValues(now, now.AddHours(1)));
        Assert.Equal(50, saved.Coverage);

        journal.FaultPoint = null;
        _settingsStore.Update(settings => settings.PrtgEnabled = false);
        service.Now = () => now.AddMinutes(20);
        await service.TickAsync();

        Assert.Equal(0, service.GetStatus().PendingSamples);
        Assert.Empty(new PrtgSnapshotJournal(_backend).Load(endpoint, now)!.Pending);
        using var verify = new LfDbContext(new DbContextOptionsBuilder<LfDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_dir, "test.db")}").Options);
        Assert.Contains(batch.Id, verify.PrtgSampledBatches.Select(entry => entry.BatchId).ToArray());
        var final = Assert.Single(_backend.PrtgStore().GetValues(now, now.AddHours(1)));
        Assert.Equal(50, final.Coverage);
    }

    [Fact]
    public async Task TickAsync_取數執行PRTG階段_不發送請求()
    {
        SetupTargetSensors(new[] { (801L, "Ping") });
        var json = "{\"treesize\":1,\"sensors\":[{\"objid\":801,\"lastvalue_raw\":10,\"interval\":\"60 s\",\"status\":\"Up\",\"lastcheck\":\"__FIXTURE_NOW__\"}]}";
        _stubHandler.OnSend = (_, _) => Task.FromResult(JsonResponse(json));

        var service = CreateService();

        Assert.True(_schedulerRunState.TryBeginRun("schedule", out _));
        _schedulerRunState.ReportProgress("prtg-sync", 5, 10);

        await service.TickAsync();

        Assert.Empty(_stubHandler.RequestedUrls);
        Assert.Null(service.GetStatus().LastSuccessAt);

        _schedulerRunState.ReportProgress(SchedulerRunState.PrtgDonePhase, 10, 10);

        await service.TickAsync();
        Assert.Single(_stubHandler.RequestedUrls);
    }

    [Fact]
    public async Task 前置條件不成立時記錄暫停原因()
    {
        SetupTargetSensors(new[] { (901L, "Ping") });
        var service = CreateService();

        Assert.True(_syncState.TryBegin());
        Assert.True(_structureSync.IsRunning);

        await service.TickAsync();

        Assert.Empty(_stubHandler.RequestedUrls);
        var status = service.GetStatus();
        Assert.NotNull(status.LastSkipReason);
        Assert.Contains("結構同步", status.LastSkipReason);
    }

    [Fact]
    public async Task 前置條件恢復後清除暫停原因()
    {
        var tableJson = "{\"treesize\":1,\"sensors\":[{\"objid\":902,\"lastvalue_raw\":10,\"interval\":\"60 s\",\"status\":\"Up\",\"lastcheck\":\"__FIXTURE_NOW__\"}]}";
        _stubHandler.OnSend = (_, _) => Task.FromResult(JsonResponse(tableJson));
        SetupTargetSensors(new[] { (902L, "Ping") });
        var service = CreateService();

        Assert.True(_syncState.TryBegin());
        await service.TickAsync();
        Assert.Contains("結構同步", service.GetStatus().LastSkipReason);

        _syncState.EndRun(true);
        Assert.False(_structureSync.IsRunning);

        await service.TickAsync();
        var resumed = service.GetStatus();
        Assert.NotNull(resumed.LastSuccessAt);
        Assert.DoesNotContain("結構同步", resumed.LastSkipReason);
        Assert.Contains("狀態補抓 Queue", resumed.LastSkipReason);
    }

    [Fact]
    public async Task 未到間隔不設暫停原因()
    {
        var tableJson = "{\"treesize\":1,\"sensors\":[{\"objid\":903,\"lastvalue_raw\":10,\"interval\":\"60 s\",\"status\":\"Up\",\"lastcheck\":\"__FIXTURE_NOW__\"}]}";
        _stubHandler.OnSend = (_, _) => Task.FromResult(JsonResponse(tableJson));
        SetupTargetSensors(new[] { (903L, "Ping") });
        var service = CreateService();

        await service.TickAsync();
        Assert.NotNull(service.GetStatus().LastSuccessAt);
        Assert.DoesNotContain("暫停快照", service.GetStatus().LastSkipReason);

        var firstSuccessAt = service.GetStatus().LastSuccessAt;
        var requestsBeforeIntervalTick = SnapshotUrls().Count;
        await service.TickAsync();
        var intervalStatus = service.GetStatus();
        Assert.Equal(firstSuccessAt, intervalStatus.LastSuccessAt);
        Assert.Equal(requestsBeforeIntervalTick, SnapshotUrls().Count);
        // An interval-only idle tick clears the prior operational queue note;
        // it must neither send HTTP nor report a maintenance pause.
        Assert.Null(intervalStatus.LastSkipReason);
    }

    [Theory]
    [InlineData("structure")]
    [InlineData("backfill")]
    [InlineData("nightly")]
    public async Task 長維護仍保留三輪採樣且不擴張補抓(string kind)
    {
        SetupTargetSensors(new[] { (903L, "Ping") });
        _stubHandler.OnSend = (request, _) => Task.FromResult(FilteredValues(request.RequestUri!.ToString()));
        if (kind == "structure") Assert.True(_syncState.TryBegin());
        else if (kind == "backfill") Assert.True(_backfillState.TryBeginRun(out _));
        else
        {
            Assert.True(_schedulerRunState.TryBeginRun("schedule", out _));
            _schedulerRunState.ReportProgress("prtg-sync", 0, 10);
        }
        var clock = DateTime.Today.AddHours(8);
        var service = CreateService();
        service.Now = () => clock;
        await service.TickAsync();
        Assert.Empty(SnapshotUrls());
        for (var round = 1; round <= 3; round++)
        {
            clock = clock.AddMinutes(15);
            await service.TickAsync();
            Assert.Equal(round, SnapshotUrls().Count);
            Assert.Equal(clock, service.GetStatus().LastSuccessAt);
            Assert.Null(service.GetStatus().LastSkipReason);
        }
        Assert.Empty(BackfillUrls());
        Assert.Equal(0, service.GetStatus().ConsecutiveFailures);
        Assert.True(kind == "structure" ? _structureSync.IsRunning
            : kind == "backfill" ? _backfill.GetStatus().IsRunning : _schedulerRunState.IsRunning);
    }

    [Fact]
    public async Task 維護原因變更不會重新延長採樣等待期限()
    {
        SetupTargetSensors(new[] { (906L, "Ping") });
        _stubHandler.OnSend = (request, _) => Task.FromResult(FilteredValues(request.RequestUri!.ToString()));
        var clock = DateTime.Today.AddHours(8);
        var service = CreateService();
        service.Now = () => clock;
        Assert.True(_syncState.TryBegin());
        await service.TickAsync();
        clock = clock.AddMinutes(8);
        _syncState.EndRun(true);
        Assert.True(_backfillState.TryBeginRun(out _));
        await service.TickAsync();
        Assert.Empty(SnapshotUrls());
        clock = clock.AddMinutes(7);
        await service.TickAsync();
        Assert.Single(SnapshotUrls());
        Assert.Equal(clock, service.GetStatus().LastSuccessAt);
    }

    [Fact]
    public async Task 真實服務迴圈有待處理範圍更新時仍按期限採樣()
    {
        SetupTargetSensors(new[] { (904L, "Ping") });
        _stubHandler.OnSend = (request, _) => Task.FromResult(FilteredValues(request.RequestUri!.ToString()));
        Assert.True(_syncState.TryBegin());
        var initial = DateTime.Today.AddHours(8);
        var clockTicks = initial.Ticks;
        var service = CreateService(pollInterval: TimeSpan.FromMilliseconds(10));
        service.Now = () => new DateTime(Interlocked.Read(ref clockTicks));
        // 每輪的範圍補抓有真實時間預算（預設 30 秒），比等待上限長；全量負載下補抓變慢時迴圈會卡在補抓裡，
        // 採樣輪不到。與同檔其他真實迴圈案例一致設為 2 秒。
        service.ScopeWorkBudget = TimeSpan.FromSeconds(2);
        service.RequestScopeRefresh();
        await service.StartAsync(CancellationToken.None);
        // 每輪採樣都會寫本機日誌（含落盤）：Windows CI 全量時比 macOS 慢數倍，5 秒不夠；
        // 範圍更新與採樣交錯的競態已在正式碼修掉（ResolveTargets），這裡放寬的只是慢機器的時間
        var roundBudget = TimeSpan.FromSeconds(30);
        try
        {
            await WaitUntilAsync(() => service.GetStatus().LastSkipReason?.Contains("結構同步") == true, roundBudget,
                () => Describe(service, "等待結構同步略過"));
            for (var round = 1; round <= 3; round++)
            {
                var expected = initial.AddMinutes(round * 15);
                Interlocked.Exchange(ref clockTicks, expected.Ticks);
                service.RequestScopeRefresh();
                var currentRound = round;
                await WaitUntilAsync(() => service.GetStatus().LastSuccessAt == expected, roundBudget,
                    () => Describe(service, $"第 {currentRound} 輪採樣（期望 {expected:O}）"));
                Assert.Equal(round, SnapshotUrls().Count);
            }
            Assert.True(_structureSync.IsRunning);
            Assert.Empty(BackfillUrls());
        }
        finally
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await service.StopAsync(stop.Token);
        }
    }

    [Fact]
    public async Task 補抓逾期會讓出採樣且取消的補抓不標記裝置為空()
    {
        SetupOkDevices(new long[] { 10, 20 });
        _backend.PrtgStore().UpsertSensors(new[]
        {
            new PrtgSensorRow { Objid = 101, DeviceObjid = 10, Name = "S", SensorType = "ping", Status = "Up" }
        }, DateTime.Now);
        SeedCurrentMappedSensors();
        _stubHandler.OnSend = async (request, ct) =>
        {
            if (IsBackfillUrl(request.RequestUri!.ToString()))
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return FilteredValues(request.RequestUri!.ToString());
        };
        var clock = DateTime.Today.AddHours(8);
        var service = CreateService();
        service.Now = () => clock;
        service.ScopeWorkBudget = TimeSpan.FromSeconds(2);
        await service.TickAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(clock, service.GetStatus().LastSuccessAt);
        Assert.Single(SnapshotUrls());
        Assert.Single(BackfillUrls());
        Assert.Contains(Outputs(service), line => line.Contains("補抓已達期限"));
        clock = clock.AddMinutes(15);
        await service.TickAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, SnapshotUrls().Count);
        Assert.Equal(2, BackfillUrls().Count);
        Assert.Equal(0, service.GetStatus().ConsecutiveFailures);
    }

    [Fact]
    public async Task 真實服務迴圈補抓持續逾期後仍恢復下一輪採樣()
    {
        SetupOkDevices(new long[] { 10, 20 });
        _backend.PrtgStore().UpsertSensors(new[]
        {
            new PrtgSensorRow { Objid = 101, DeviceObjid = 10, Name = "S", SensorType = "ping", Status = "Up" }
        }, DateTime.Now);
        SeedCurrentMappedSensors();
        _stubHandler.OnSend = async (request, ct) =>
        {
            if (IsBackfillUrl(request.RequestUri!.ToString()))
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return FilteredValues(request.RequestUri!.ToString());
        };
        var initial = DateTime.Today.AddHours(8);
        var clockTicks = initial.Ticks;
        var service = CreateService(pollInterval: TimeSpan.FromMilliseconds(10));
        service.Now = () => new DateTime(Interlocked.Read(ref clockTicks));
        service.ScopeWorkBudget = TimeSpan.FromSeconds(2);
        service.RequestScopeRefresh();
        await service.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => service.GetStatus().LastSuccessAt == initial, TimeSpan.FromSeconds(15));
            Assert.Single(SnapshotUrls());
            var next = initial.AddMinutes(15);
            Interlocked.Exchange(ref clockTicks, next.Ticks);
            service.RequestScopeRefresh();
            await WaitUntilAsync(() => service.GetStatus().LastSuccessAt == next, TimeSpan.FromSeconds(15));
            Assert.Equal(2, SnapshotUrls().Count);
            Assert.True(BackfillUrls().Count >= 2);
            Assert.DoesNotContain(_backend.PrtgStore().GetAllSensors(), row => row.DeviceObjid == 20);
            Assert.Equal(0, service.GetStatus().ConsecutiveFailures);
        }
        finally
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await service.StopAsync(stop.Token);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 補抓第一頁完成後取消不留下部分鏡像且重啟後仍重試(bool restart)
    {
        SetupOkDevices(new long[] { 10, 20 });
        _backend.PrtgStore().UpsertSensors(new[]
        {
            new PrtgSensorRow { Objid = 101, DeviceObjid = 10, Name = "S", SensorType = "ping", Status = "Up" }
        }, DateTime.Now);
        SeedCurrentMappedSensors();
        var backfilledSensorIds = Enumerable.Range(2000, 5000).Select(id => (long)id)
            .Append(9001L).ToArray();
        var policyStore = new PrtgMonitoringPolicyStore(_backend.Blob(PrtgMonitoringPolicyStore.BlobKey));
        policyStore.Update(policy =>
        {
            policy.Revision = Guid.NewGuid().ToString("N");
            policy.SensorIds = policy.SensorIds.Concat(_backend.PrtgStore().GetAllSensors().Select(sensor => sensor.Objid))
                .Concat(backfilledSensorIds).Distinct().Order().ToList();
        });
        // 第一輪仍只快照已有鏡像的 device 10 sensor；尚未鏡像的政策 ID 由補抓帶進來。
        var clock = DateTime.Today.AddHours(8);
        var pageTwoReached = false;
        var first = true;
        var pageOne = System.Text.Json.JsonSerializer.Serialize(new
        {
            treesize = 5001,
            sensors = Enumerable.Range(2000, 5000).Select(id => new
            { objid = id, parentid = 20, sensor = "S", type = "ping", status = "Up", paused = false })
        });
        var pageTwo = "{\"treesize\":5001,\"sensors\":[{\"objid\":9001,\"parentid\":20,\"sensor\":\"S\",\"type\":\"ping\",\"status\":\"Up\",\"paused\":false}]}";
        _stubHandler.OnSend = async (request, ct) =>
        {
            var url = request.RequestUri!.ToString();
            if (!IsBackfillUrl(url)) return FilteredValues(url);
            if (url.Contains("start=0")) return JsonResponse(pageOne);
            pageTwoReached = true;
            if (first) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return JsonResponse(pageTwo);
        };
        var service = CreateService();
        service.Now = () => clock;
        service.ScopeWorkBudget = TimeSpan.FromSeconds(2);
        _sqlDiagnostics.Reset();
        var firstTickTimer = Stopwatch.StartNew();
        await service.TickAsync().WaitAsync(TimeSpan.FromSeconds(8));
        firstTickTimer.Stop();
        var firstTickSql = _sqlDiagnostics.ReadAndReset();
        Assert.True(pageTwoReached, "必須先完整讀到第一頁，再於第二頁等待時取消。");
        Assert.DoesNotContain(_backend.PrtgStore().GetAllSensors(), row => row.DeviceObjid == 20);
        Assert.Equal(clock, service.GetStatus().LastSuccessAt);
        Assert.Single(SnapshotUrls()); // The initial one-sensor snapshot completed before backfill cancellation.
        first = false;
        if (restart)
        {
            service.Dispose();
            service = CreateService();
            service.Now = () => clock;
        }
        service.ScopeWorkBudget = TimeSpan.FromSeconds(30);
        clock = clock.AddMinutes(15);
        _sqlDiagnostics.Reset();
        var secondTickTimer = Stopwatch.StartNew();
        try
        {
            await service.TickAsync().WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            secondTickTimer.Stop();
            var secondTickSql = _sqlDiagnostics.ReadAndReset();
            _output.WriteLine("R05 backfill diagnostic: first_tick_ms={0}; {1}",
                firstTickTimer.ElapsedMilliseconds, firstTickSql);
            _output.WriteLine("R05 backfill diagnostic: second_tick_ms={0}; {1}",
                secondTickTimer.ElapsedMilliseconds, secondTickSql);
        }
        Assert.Equal(5001, _backend.PrtgStore().GetAllSensors().Count(row => row.DeviceObjid == 20));
        Assert.Equal(4, BackfillUrls().Count);
        Assert.Equal(clock, service.GetStatus().LastSuccessAt);
        Assert.Equal(2, SnapshotUrls().Count); // This pass sampled the current small scope before backfill expanded to 5002 sensors.
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 完整裝置補抓超額或跨裝置回應拒絕整批且下輪可重試(bool oversized)
    {
        SetupOkDevices(new long[] { 10, 20 });
        _backend.PrtgStore().UpsertSensors(new[]
        {
            new PrtgSensorRow { Objid = 101, DeviceObjid = 10, Name = "S", SensorType = "ping", Status = "Up" }
        }, DateTime.Now);
        SeedCurrentMappedSensors();
        var invalid = oversized
            ? System.Text.Json.JsonSerializer.Serialize(new { treesize = 1, sensors = new[]
                { new { objid = 201, parentid = 20, sensor = "S", type = "ping", tags = new string('x', 4 * 1024 * 1024 + 1) } } })
            : "{\"treesize\":1,\"sensors\":[{\"objid\":201,\"parentid\":999,\"sensor\":\"S\",\"type\":\"ping\"}]}";
        var first = true;
        _stubHandler.OnSend = (request, _) =>
        {
            var url = request.RequestUri!.ToString();
            return Task.FromResult(IsBackfillUrl(url)
                ? first ? JsonResponse(invalid) : DeviceSensors(url, new Dictionary<long, long> { [20] = 201 })
                : FilteredValues(url));
        };
        var clock = DateTime.Today.AddHours(8);
        var service = CreateService();
        service.Now = () => clock;
        await service.TickAsync();
        Assert.DoesNotContain(_backend.PrtgStore().GetAllSensors(), row => row.DeviceObjid != 10);
        Assert.Contains(Outputs(service), line => line.Contains("感測器補抓失敗"));
        first = false;
        clock = clock.AddMinutes(15);
        await service.TickAsync();
        Assert.Contains(_backend.PrtgStore().GetAllSensors(), row => row.Objid == 201 && row.DeviceObjid == 20);
        Assert.Equal(2, BackfillUrls().Count);
    }

    [Fact]
    public async Task 補抓第二批SQL失敗不留下部分鏡像且下一輪重試全部裝置()
    {
        SetupOkDevices(new long[] { 10, 20 });
        var store = _backend.PrtgStore();
        store.UpsertSensors(new[]
        {
            new PrtgSensorRow { Objid = 101, DeviceObjid = 10, Name = "S", SensorType = "ping", Status = "Up" }
        }, DateTime.Now);
        SeedCurrentMappedSensors();
        store.ApplyAutoCategories(new Dictionary<string, string>());
        var revision = store.ReadCatalogueDataRevision();
        using (var context = _backend.CreateContext())
            context.Database.ExecuteSqlRaw("""
                CREATE TRIGGER fail_scope_sensor_second_batch BEFORE INSERT ON lf_prtg_sensors
                WHEN NEW.objid = 2500
                BEGIN SELECT RAISE(ABORT, 'injected scope second-batch failure'); END;
                """);
        var response = System.Text.Json.JsonSerializer.Serialize(new
        {
            treesize = 501,
            sensors = Enumerable.Range(2000, 501).Select(id => new
            { objid = id, parentid = 20, sensor = "S", type = "ping", status = "Up", paused = false })
        });
        _stubHandler.OnSend = (request, _) =>
        {
            var url = request.RequestUri!.ToString();
            return Task.FromResult(IsBackfillUrl(url) ? JsonResponse(response) : FilteredValues(url));
        };
        var clock = DateTime.Today.AddHours(8);
        var service = CreateService();
        service.Now = () => clock;
        await service.TickAsync();
        Assert.DoesNotContain(store.GetAllSensors(), sensor => sensor.DeviceObjid == 20);
        Assert.Equal(revision, store.ReadCatalogueDataRevision());
        Assert.Single(BackfillUrls());
        Assert.Equal(clock, service.GetStatus().LastSuccessAt);
        Assert.Single(SnapshotUrls());
        using (var context = _backend.CreateContext())
            context.Database.ExecuteSqlRaw("DROP TRIGGER fail_scope_sensor_second_batch;");
        clock = clock.AddMinutes(15);
        await service.TickAsync().WaitAsync(TimeSpan.FromSeconds(35));
        Assert.Equal(501, store.GetAllSensors().Count(sensor => sensor.DeviceObjid == 20));
        Assert.Equal(2, BackfillUrls().Count);
        var retryStatus = service.GetStatus();
        var snapshotUrlsAfterRetry = SnapshotUrls();
        var snapshotIdsAfterRetry = snapshotUrlsAfterRetry.SelectMany(FilterObjids).Order().ToArray();
        var retryDiagnostic = $"snapshotHttpCount={snapshotUrlsAfterRetry.Count}; snapshotIds=[{string.Join(",", snapshotIdsAfterRetry)}]; " +
            $"mirroredDevice20={store.GetAllSensors().Count(sensor => sensor.DeviceObjid == 20)}; backfillHttpCount={BackfillUrls().Count}; " +
            $"lastSensorCount={retryStatus.LastSensorCount}; lastSkip={SafeBoundedDiagnostic(retryStatus.LastSkipReason)}";
        // Backfill changes the mirror, not the explicit selected policy. The second
        // snapshot still requests only the previously admitted sensor 101.
        Assert.True(clock == retryStatus.LastSuccessAt, retryDiagnostic);
        Assert.Equal(2, snapshotUrlsAfterRetry.Count);
        Assert.Equal(new long[] { 101, 101 }, snapshotIdsAfterRetry);
        Assert.DoesNotContain(snapshotIdsAfterRetry, id => id >= 2000);
    }

    [Fact]
    public async Task 父工作取消停止已開始採樣且不開補抓或誤判補抓期限()
    {
        SetupOkDevices(new long[] { 10, 20 });
        _backend.PrtgStore().UpsertSensors(new[]
        {
            new PrtgSensorRow { Objid = 101, DeviceObjid = 10, Name = "S", SensorType = "ping", Status = "Up" }
        }, DateTime.Now);
        SeedCurrentMappedSensors();
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _stubHandler.OnSend = async (_, ct) =>
        {
            requestStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return JsonResponse("{}");
        };
        var service = CreateService();
        service.ScopeWorkBudget = TimeSpan.FromSeconds(5);
        using var cancelled = new CancellationTokenSource();
        var tick = service.TickAsync(cancelled.Token);
        try
        {
            await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await tick.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            cancelled.Cancel();
            try { await tick.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) when (cancelled.IsCancellationRequested) { }
        }
        // Tick-first legitimately admitted one snapshot before the caller cancelled it.
        Assert.Single(SnapshotUrls());
        Assert.Empty(BackfillUrls());
        Assert.Single(_stubHandler.RequestedUrls);
        Assert.Null(service.GetStatus().LastSuccessAt);
        Assert.DoesNotContain(Outputs(service), line => line.Contains("補抓已達期限"));
    }

    private static async Task WaitUntilAsync(Func<bool> ready, TimeSpan? timeout = null, Func<string>? diagnostics = null)
    {
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        while (!ready() && deadline.Elapsed < (timeout ?? TimeSpan.FromSeconds(5)))
            await Task.Delay(10);
        Assert.True(ready(), "服務迴圈沒有在有界等待內完成預期採樣。" + (diagnostics == null ? "" : Environment.NewLine + diagnostics()));
    }

    /// <summary>逾時時印出服務狀態與最後幾行輸出：只在特定平台重現的失敗，CI 記錄要看得出卡在哪一步</summary>
    private static string Describe(PrtgSnapshotHostedService service, string step)
    {
        var status = service.GetStatus();
        var tail = Outputs(service).TakeLast(15);
        return $"步驟：{step}；LastSuccessAt={status.LastSuccessAt:O}；LastSkipReason={status.LastSkipReason}；" +
               $"ConsecutiveFailures={status.ConsecutiveFailures}；PendingSamples={status.PendingSamples}；JournalStopCode={status.JournalStopCode}；TargetCount={status.TargetCount}{Environment.NewLine}" +
               "最後輸出：" + Environment.NewLine + string.Join(Environment.NewLine, tail);
    }

    // ── 分批快照與範圍補抓 ──

    private static IEnumerable<(long Objid, string SensorType)> ManyTargets(long start, int count) =>
        Enumerable.Range(0, count).Select(i => (start + i, "Ping"));

    /// <summary>快照請求（查目前值）；補抓請求帶 parentid 欄位，兩者以欄位區分。</summary>
    private static bool IsSnapshotUrl(string url) => url.Contains("columns=" + PrtgSnapshotTargetResolver.SnapshotColumns + "&");

    private static bool IsBackfillUrl(string url) => url.Contains("content=sensors") && url.Contains("parentid");

    private static string SafeBoundedDiagnostic(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "<none>";
        var safe = System.Text.RegularExpressions.Regex.Replace(value, @"https?://\S+", "<url-redacted>",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return safe.Length <= 240 ? safe : safe[..240];
    }

    private List<string> SnapshotUrls() { lock (_stubHandler.RequestedUrls) return _stubHandler.RequestedUrls.Where(IsSnapshotUrl).ToList(); }

    private List<string> BackfillUrls() { lock (_stubHandler.RequestedUrls) return _stubHandler.RequestedUrls.Where(IsBackfillUrl).ToList(); }

    private static List<long> FilterObjids(string url) =>
        System.Text.RegularExpressions.Regex.Matches(url, @"filter_objid=(\d+)")
            .Select(m => long.Parse(m.Groups[1].Value))
            .ToList();

    /// <summary>分批請求照 filter_objid 回對應的感測器值（可指定要漏掉的 objid）。</summary>
    private static HttpResponseMessage FilteredValues(string url, ISet<long>? omit = null)
    {
        var ids = FilterObjids(url).Where(id => omit == null || !omit.Contains(id)).ToList();
        var lastCheck = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        var rows = string.Join(",", ids.Select(id => $"{{\"objid\":{id},\"lastvalue_raw\":1,\"interval\":\"60 s\",\"status\":\"Up\",\"lastcheck\":\"{lastCheck}\",\"primarychannel\":1}}"));
        return JsonResponse($"{{\"treesize\":{ids.Count},\"sensors\":[{rows}]}}");
    }

    /// <summary>補抓的逐台回應：指定裝置回一顆感測器，其他裝置回空。</summary>
    private static HttpResponseMessage DeviceSensors(string url, IReadOnlyDictionary<long, long> sensorByDevice)
    {
        var m = System.Text.RegularExpressions.Regex.Match(url, @"[?&]id=(\d+)");
        var deviceId = long.Parse(m.Groups[1].Value);
        if (url.Contains("start=0") && sensorByDevice.TryGetValue(deviceId, out var sensorId))
        {
            return JsonResponse($"{{\"treesize\":1,\"sensors\":[{{\"objid\":{sensorId},\"parentid\":{deviceId},\"sensor\":\"S\",\"type\":\"ping\",\"status\":\"Up\",\"paused\":false}}]}}");
        }
        return JsonResponse("{\"treesize\":0,\"sensors\":[]}");
    }

    private void SetupOkDevices(IEnumerable<long> deviceObjids)
    {
        var today = DateTime.Today;
        _backend.PrtgStore().ReplaceHostMapForDate(today, deviceObjids.Select((id, i) =>
        {
            // An OK map must reference a real host. Preserve an existing inactive host
            // so this helper cannot accidentally bypass the runtime eligibility guard.
            var host = _hostStore.Get(i + 1) ?? _hostStore.Upsert(new WebHost
            {
                HostName = $"Server-{id}", IpAddress = $"192.168.{id / 250}.{id % 250 + 1}", Active = true
            });
            Assert.Equal(i + 1, host.HostId);
            return new PrtgHostMapRow
            {
                DeviceObjid = id,
                HostId = host.HostId,
                HostName = host.HostName,
                Ip = $"192.168.{id / 250}.{id % 250 + 1}",
                MapStatus = PrtgMapStatus.Ok,
                MapDate = today
            };
        }).ToArray());
    }

    [Fact]
    public async Task 分批快照_目標120顆_恰3個filter請求且無全站查詢()
    {
        SetupTargetSensors(ManyTargets(1001, 120));
        _stubHandler.OnSend = (req, _) => Task.FromResult(FilteredValues(req.RequestUri!.ToString()));

        var service = CreateService();
        await service.TickAsync();

        var snapshots = SnapshotUrls();
        Assert.Equal(2, snapshots.Count);
        Assert.All(snapshots, u => Assert.Contains("filter_objid=", u));
        Assert.All(snapshots, u => Assert.Contains("count=", u));
        Assert.All(snapshots, u => Assert.True(System.Text.Encoding.UTF8.GetByteCount(new Uri(u).PathAndQuery.TrimStart('/')) <= 4096));
        Assert.DoesNotContain(_stubHandler.RequestedUrls, u => u.Contains("count=50000"));
        // Sorted 100-ID batches with one extra response row available to detect ignored filters.
        // Three concurrent requests may arrive in a different order. Assert exact
        // batches and target coverage without treating arrival order as batch order.
        var batches = snapshots.Select(FilterObjids).OrderBy(ids => ids.First()).ToArray();
        Assert.Equal(Enumerable.Range(1001, 100).Select(i => (long)i), batches[0]);
        Assert.Equal(Enumerable.Range(1101, 20).Select(i => (long)i), batches[1]);
        Assert.Equal(120, service.GetStatus().PendingSamples);
        Assert.Equal(120, service.GetStatus().LastSensorCount);
    }

    [Fact]
    public async Task 分批快照_三批同時等待且第四批僅在名額釋放後開始()
    {
        SetupTargetSensors(ManyTargets(1001, 350));
        var threeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var inFlight = 0;
        var maximumInFlight = 0;
        _stubHandler.OnSend = async (request, token) =>
        {
            var current = Interlocked.Increment(ref inFlight);
            int observed;
            do { observed = maximumInFlight; }
            while (current > observed && Interlocked.CompareExchange(ref maximumInFlight, current, observed) != observed);
            if (Interlocked.Increment(ref started) == 3) threeStarted.TrySetResult();
            try
            {
                await release.Task.WaitAsync(token);
                return FilteredValues(request.RequestUri!.ToString());
            }
            finally { Interlocked.Decrement(ref inFlight); }
        };
        var service = CreateService();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var tick = service.TickAsync(deadline.Token);
        try
        {
            await threeStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(3, started);
            Assert.Equal(3, inFlight);
            Assert.False(tick.IsCompleted);
            release.TrySetResult();
            await tick.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            release.TrySetResult();
            if (!tick.IsCompleted) deadline.Cancel();
            try { await tick.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
        }
        Assert.Equal(4, started);
        Assert.Equal(3, maximumInFlight);
        Assert.Equal(0, inFlight);
        Assert.Equal(350, service.GetStatus().PendingSamples);
        Assert.Equal(350, service.GetStatus().LastSensorCount);
    }

    [Fact]
    public async Task 分批快照_取消會等待三個在途請求退出且不開始剩餘批次()
    {
        SetupTargetSensors(ManyTargets(1001, 350));
        var threeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var exited = 0;
        _stubHandler.OnSend = async (_, token) =>
        {
            if (Interlocked.Increment(ref started) == 3) threeStarted.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { Interlocked.Increment(ref exited); }
            throw new InvalidOperationException("Cancelled request unexpectedly continued.");
        };
        var service = CreateService();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var tick = service.TickAsync(cancellation.Token);
        try
        {
            await threeStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            _sqlDiagnostics.Reset();
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await tick.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            cancellation.Cancel();
            try { await tick.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        }
        Assert.Equal(3, started);
        Assert.Equal(3, exited);
        Assert.Equal(0, service.GetStatus().PendingSamples);
        Assert.Equal(0, _sqlDiagnostics.SensorSelectCount);
    }

    [Fact]
    public async Task 分批快照_超過單批512KiB拒絕解析且其餘批次繼續保存()
    {
        SetupTargetSensors(ManyTargets(1001, 150));
        _stubHandler.OnSend = (request, _) =>
        {
            var url = request.RequestUri!.ToString();
            return Task.FromResult(FilterObjids(url).Contains(1001)
                ? JsonResponse(new string(' ', PrtgSnapshotHostedService.MaximumSnapshotBatchResponseBytes + 1))
                : FilteredValues(url));
        };
        var console = new TestConsole();
        var service = CreateService(console);
        await service.TickAsync();
        Assert.Equal(2, SnapshotUrls().Count);
        Assert.Equal(50, service.GetStatus().PendingSamples);
        Assert.Equal(50, service.GetStatus().LastSensorCount);
        Assert.Equal(0, service.GetStatus().ConsecutiveFailures);
        Assert.Contains(console.Lines, line => line.Contains("1 批查詢失敗"));
    }

    [Fact]
    public async Task 分批快照_目標2001顆_恰41個filter請求且無全站查詢()
    {
        SetupTargetSensors(ManyTargets(1001, 2001));
        _stubHandler.OnSend = (req, _) => Task.FromResult(FilteredValues(req.RequestUri!.ToString()));

        var service = CreateService();
        await service.TickAsync();

        var snapshots = SnapshotUrls();
        Assert.Equal(21, snapshots.Count);
        Assert.All(snapshots, u => Assert.Contains("filter_objid=", u));
        Assert.All(snapshots, u => Assert.Contains($"count={FilterObjids(u).Count + 1}", u));
        Assert.All(snapshots, u => Assert.True(System.Text.Encoding.UTF8.GetByteCount(new Uri(u).PathAndQuery.TrimStart('/')) <= 4096));
        Assert.DoesNotContain(_stubHandler.RequestedUrls, u => u.Contains("count=50000"));
        var batches = snapshots.Select(FilterObjids).OrderBy(ids => ids.First()).ToArray();
        for (var index = 0; index < batches.Length; index++)
            Assert.Equal(Enumerable.Range(1001 + index * 100, Math.Min(100, 2001 - index * 100))
                .Select(id => (long)id), batches[index]);
        Assert.Equal(2001, service.GetStatus().PendingSamples);
        Assert.Equal(2001, service.GetStatus().LastSensorCount);
    }


    [Fact]
    public async Task 分批快照_目標50顆_恰1個filter請求且無全站查詢()
    {
        SetupTargetSensors(ManyTargets(1001, 50));
        _stubHandler.OnSend = (req, _) => Task.FromResult(FilteredValues(req.RequestUri!.ToString()));

        var service = CreateService();
        await service.TickAsync();

        var snapshots = SnapshotUrls();
        var single = Assert.Single(snapshots);
        Assert.Contains("filter_objid=", single);
        Assert.DoesNotContain(_stubHandler.RequestedUrls, u => u.Contains("count=50000"));
        Assert.Equal(50, FilterObjids(single).Count);
        Assert.Equal(50, service.GetStatus().PendingSamples);
        Assert.Equal(50, service.GetStatus().LastSensorCount);
    }

    [Fact]
    public async Task 分批快照_目標2000顆_恰40個filter請求且無全站查詢()
    {
        SetupTargetSensors(ManyTargets(1001, 2000));
        _stubHandler.OnSend = (req, _) => Task.FromResult(FilteredValues(req.RequestUri!.ToString()));

        var service = CreateService();
        await service.TickAsync();

        var snapshots = SnapshotUrls();
        Assert.Equal(20, snapshots.Count);
        Assert.All(snapshots, u => Assert.Contains("filter_objid=", u));
        Assert.All(snapshots, u => Assert.Contains("count=101", u));
        Assert.DoesNotContain(_stubHandler.RequestedUrls, u => u.Contains("count=50000"));
        var batches = snapshots.Select(FilterObjids).OrderBy(ids => ids.First()).ToArray();
        for (var index = 0; index < batches.Length; index++)
            Assert.Equal(Enumerable.Range(1001 + index * 100, 100).Select(id => (long)id), batches[index]);
        Assert.Equal(2000, service.GetStatus().PendingSamples);
        Assert.Equal(2000, service.GetStatus().LastSensorCount);
    }

    [Fact]
    public async Task 分批快照_目標0顆_不發請求且不記成功_診斷含取數範圍為空()
    {
        _stubHandler.OnSend = (_, _) => Task.FromResult(JsonResponse("{}"));

        var service = CreateService();
        await service.TickAsync();

        Assert.True(_stubHandler.RequestedUrls.Count == 0, string.Join(" | ", _stubHandler.RequestedUrls));
        // 範圍為空不是成功：不推進最近成功、不重設失敗、不寫新鮮度。
        Assert.Null(service.GetStatus().LastSuccessAt);
        Assert.Equal(0, service.GetStatus().ConsecutiveFailures);
        Assert.Contains("目前快照範圍為空", service.GetStatus().LastSkipReason);
        var hours = new PrtgSnapshotDiagnosticsStore(_backend.Blob("prtg_snapshot_diagnostics_v1")).ReadHours();
        Assert.Contains(hours, h => h.Reasons.Keys.Any(k => k.Contains("取數範圍為空")));
        Assert.False(new PrtgFreshnessStore(_backend.Blob(PrtgFreshnessStore.BlobKey)).GetAll().ContainsKey(PrtgFreshnessStore.Snapshot));
    }

    [Fact]
    public async Task 分批快照_零有效sensor時只補抓未鏡像裝置_不發快照與狀態請求()
    {
        SetupOkDevices(new long[] { 10, 20 });
        _settingsStore.Update(settings => settings.PrtgSensorTypeWhitelist = new List<string> { "Ping" });
        _backend.PrtgStore().UpsertSensorsAndEnqueueRecentStateChanges(
            new[] { new PrtgSensorRow { Objid = 901, DeviceObjid = 10, Name = "Other", SensorType = "other", Status = "Up" } },
            DateTime.Now, NewRecentStateQueueItem(20, DateTime.Today));
        _stubHandler.OnSend = (_, _) => throw new InvalidOperationException("模擬 PRTG 無回應");
        var service = CreateService();

        await service.TickAsync();

        // 有效範圍為空時不快照、不查狀態變更；但已對應卻尚未鏡像 sensor 的裝置仍要補抓，
        // 否則新進範圍的裝置永遠沒有 sensor、範圍永遠是空的。
        Assert.All(_stubHandler.RequestedUrls, url => Assert.True(IsBackfillUrl(url) && url.Contains("id=20"), url));
        Assert.Null(service.GetStatus().LastSuccessAt);
        Assert.Equal(0, service.GetStatus().LastSensorCount);
        var pending = _backend.PrtgStore().ReadRecentStateChangeQueue()
            .OrderBy(item => item.DeviceObjid).ToArray();
        Assert.Equal(new long[] { 10, 20 }, pending.Select(item => item.DeviceObjid));
        Assert.All(pending, item => Assert.Null(item.CompletedAtUtc));
    }

    [Fact]
    public async Task 分批快照_缺少要求sensor時收下其餘並出缺顆警告()
    {
        SetupTargetSensors(ManyTargets(1001, 50));
        var omit = new HashSet<long> { 1010, 1020 };
        _stubHandler.OnSend = (req, _) => Task.FromResult(FilteredValues(req.RequestUri!.ToString(), omit));

        var service = CreateService();
        await service.TickAsync();

        // 回應是請求集合的真子集（PRTG 刪了幾顆 sensor）：其餘照收，缺的由「缺 N 顆」警告出聲。
        Assert.Equal(0, service.GetStatus().ConsecutiveFailures);
        Assert.Equal(48, service.GetStatus().PendingSamples);
        Assert.Contains(Outputs(service), l => l.Contains("缺 2 顆"));
    }

    [Fact]
    public async Task 分批快照_回應含請求外sensor時拒絕整批且不寫部分資料()
    {
        SetupTargetSensors(ManyTargets(1001, 50));
        _stubHandler.OnSend = (req, _) =>
        {
            var url = req.RequestUri!.ToString();
            var ids = FilterObjids(url).Append(9999).ToList();
            var rows = string.Join(",", ids.Select(id => $"{{\"objid\":{id},\"lastvalue_raw\":1,\"interval\":\"60 s\",\"status\":\"Up\",\"lastcheck\":\"now\"}}"));
            return Task.FromResult(JsonResponse($"{{\"treesize\":{ids.Count},\"sensors\":[{rows}]}}"));
        };

        var service = CreateService();
        await service.TickAsync();

        Assert.Equal(1, service.GetStatus().ConsecutiveFailures);
        Assert.Equal(0, service.GetStatus().PendingSamples);
    }

    [Fact]
    public void 快照_讀取sensorTypes與targetObjids欄位處一律經區域副本()
    {
        // RequestScopeRefresh 在請求執行緒把兩個欄位設 null，輪詢執行緒的「判 null 再取值」之間會 NRE。
        // 競態無法穩定重現，改守原始碼：解參考（.TryGetValue／.Count／.Contains 等）只准發生在區域副本上。
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var source = File.ReadAllText(Path.Combine(dir!.FullName, "LogForesight.Web", "Services", "PrtgSnapshotHostedService.cs"));
        foreach (var field in new[] { "_targetState" })
        {
            var unsafeDeref = System.Text.RegularExpressions.Regex.Matches(source,
                field + @"(?!\s*(=|\?\.|\?\?))\s*\.(?!\s*$)");
            Assert.True(unsafeDeref.Count == 0,
                $"{field} 不得直接解參考（請先取區域副本）：{string.Join(" | ", unsafeDeref.Select(m => source.Substring(m.Index, Math.Min(40, source.Length - m.Index))))}");
        }
    }

    [Fact]
    public async Task 分批快照_取齊時不出缺顆警告()
    {
        SetupTargetSensors(ManyTargets(1001, 50));
        _stubHandler.OnSend = (req, _) => Task.FromResult(FilteredValues(req.RequestUri!.ToString()));

        var service = CreateService();
        await service.TickAsync();

        Assert.DoesNotContain(Outputs(service), l => l.Contains("缺"));
    }

    [Fact]
    public async Task 分批快照_兩批中一批500_其餘照累積且不進退避()
    {
        SetupTargetSensors(ManyTargets(1001, 150));
        _stubHandler.OnSend = (req, _) =>
        {
            var url = req.RequestUri!.ToString();
            return Task.FromResult(FilterObjids(url).Contains(1051)
                ? JsonResponse("{}", HttpStatusCode.InternalServerError)
                : FilteredValues(url));
        };

        var service = CreateService();
        await service.TickAsync();

        Assert.Equal(2, SnapshotUrls().Count);
        Assert.Contains(Outputs(service), l => l.Contains("1 批查詢失敗"));
        // 失敗批次不重複算成「缺」
        Assert.DoesNotContain(Outputs(service), l => l.Contains("缺"));
        var status = service.GetStatus();
        Assert.Equal(50, status.PendingSamples);
        Assert.Equal(0, status.ConsecutiveFailures);
        Assert.NotNull(status.LastSuccessAt);
    }

    [Fact]
    public void 組filter查詢字串_共用方法格式()
    {
        Assert.Equal("&filter_objid=3&filter_objid=12", PrtgResourceGuardProbe.BuildObjidFilter(new long[] { 3, 12 }));
        Assert.Equal("", PrtgResourceGuardProbe.BuildObjidFilter(Array.Empty<long>()));
    }

    [Fact]
    public async Task 範圍補抓_鏡像無感測器的裝置_恰對它發一個請求並寫入鏡像()
    {
        SetupOkDevices(new long[] { 10, 20 });
        _backend.PrtgStore().UpsertSensors(new[]
        {
            new PrtgSensorRow { Objid = 101, DeviceObjid = 10, Name = "S", SensorType = "ping", Status = "Up" }
        }, DateTime.Now);
        SeedCurrentMappedSensors();
        _stubHandler.OnSend = (req, _) =>
        {
            var url = req.RequestUri!.ToString();
            if (IsBackfillUrl(url)) return Task.FromResult(DeviceSensors(url, new Dictionary<long, long> { [20] = 201 }));
            return Task.FromResult(FilteredValues(url));
        };

        var service = CreateService();
        await service.TickAsync();

        var backfill = Assert.Single(BackfillUrls());
        Assert.Matches(@"[?&]id=20(&|$)", backfill);
        var sensor = Assert.Single(_backend.PrtgStore().GetAllSensors(), s => s.Objid == 201);
        Assert.Equal(20, sensor.DeviceObjid);
        Assert.Contains(Outputs(service), l => l.Contains("已為 1 台新進取數範圍的裝置補上 1 個感測器"));
        // 補抓不影響快照本身
        Assert.NotNull(service.GetStatus().LastSuccessAt);
    }

    [Fact]
    public async Task 範圍補抓_回0顆的裝置下一輪不再請求_結構同步寫過鏡像後再試()
    {
        SetupOkDevices(new long[] { 10, 20 });
        var store = _backend.PrtgStore();
        store.UpsertSensors(new[]
        {
            new PrtgSensorRow { Objid = 101, DeviceObjid = 10, Name = "S", SensorType = "ping", Status = "Up" }
        }, DateTime.Now.AddMinutes(-30));
        SeedCurrentMappedSensors();
        _stubHandler.OnSend = (req, _) =>
        {
            var url = req.RequestUri!.ToString();
            if (IsBackfillUrl(url)) return Task.FromResult(DeviceSensors(url, new Dictionary<long, long>()));
            return Task.FromResult(FilteredValues(url));
        };

        var service = CreateService();
        var clock = DateTime.Today.AddHours(10);
        service.Now = () => clock;

        await service.TickAsync();
        var first = BackfillUrls().Count;
        Assert.True(first >= 1);
        Assert.All(BackfillUrls(), u => Assert.Matches(@"[?&]id=20(&|$)", u));
        Assert.DoesNotContain(Outputs(service), l => l.Contains("補上"));

        clock = clock.AddMinutes(15);
        await service.TickAsync();
        Assert.Equal(first, BackfillUrls().Count);

        // 結構同步寫過鏡像（裝置表 synced_at 最大值變新）→ 「已確認為空」清空，再試一次
        store.UpsertDevices(new[]
        {
            new PrtgDeviceRow { Objid = 10, Name = "D" }
        }, DateTime.Now.AddMinutes(5));
        clock = clock.AddMinutes(15);
        await service.TickAsync();
        Assert.Equal(first * 2, BackfillUrls().Count);
    }

    [Fact]
    public async Task 範圍補抓_補抓自己寫入的列不觸發清空已確認為空()
    {
        // 20 補到感測器（推高 synced_at）、30 確認為空；下一輪不能因為 synced_at 變新就重打 30
        SetupOkDevices(new long[] { 10, 20, 30 });
        _backend.PrtgStore().UpsertSensors(new[]
        {
            new PrtgSensorRow { Objid = 101, DeviceObjid = 10, Name = "S", SensorType = "ping", Status = "Up" }
        }, DateTime.Now.AddMinutes(-30));
        SeedCurrentMappedSensors();
        _stubHandler.OnSend = (req, _) =>
        {
            var url = req.RequestUri!.ToString();
            if (IsBackfillUrl(url)) return Task.FromResult(DeviceSensors(url, new Dictionary<long, long> { [20] = 201 }));
            return Task.FromResult(FilteredValues(url));
        };

        var service = CreateService();
        var clock = DateTime.Today.AddHours(10);
        service.Now = () => clock;

        await service.TickAsync();
        var first = BackfillUrls().Count;
        Assert.Contains(BackfillUrls(), u => System.Text.RegularExpressions.Regex.IsMatch(u, @"[?&]id=30(&|$)"));

        clock = clock.AddMinutes(15);
        await service.TickAsync();
        Assert.Equal(first, BackfillUrls().Count);
    }

    [Fact]
    public async Task 範圍補抓_結構同步執行中_零補抓請求()
    {
        SetupOkDevices(new long[] { 20 });
        _stubHandler.OnSend = (req, _) => Task.FromResult(DeviceSensors(req.RequestUri!.ToString(), new Dictionary<long, long>()));

        var service = CreateService();
        Assert.True(_syncState.TryBegin());
        await service.TickAsync();

        Assert.Empty(BackfillUrls());
    }

    [Fact]
    public async Task 範圍補抓_環境探測執行中_零補抓請求但快照照常()
    {
        SetupOkDevices(new long[] { 10, 20 });
        SeedCurrentMappedSensors(10);
        _stubHandler.OnSend = (req, _) =>
        {
            var url = req.RequestUri!.ToString();
            if (IsBackfillUrl(url)) return Task.FromResult(DeviceSensors(url, new Dictionary<long, long> { [10] = 101, [20] = 201 }));
            return Task.FromResult(FilteredValues(url));
        };
        Assert.True(_probeState.TryBegin());

        var service = CreateService();
        await service.TickAsync();

        Assert.Empty(BackfillUrls());

        _probeState.EndRun(true);
        service.Now = () => DateTime.Now.AddMinutes(20);
        await service.TickAsync();
        Assert.NotEmpty(BackfillUrls());
    }

    [Fact]
    public async Task 分批快照_PRTG忽略filter且回傳foreign_sentinel時_整批拒絕且不發布()
    {
        SetupTargetSensors(ManyTargets(1001, 120));
        // 不論 filter 帶什麼，一律回全部 120 顆；每個 request 只容許預期 ID 加一個 sentinel。
        _stubHandler.OnSend = (req, _) =>
        {
            var url = req.RequestUri!.ToString();
            if (IsBackfillUrl(url)) return Task.FromResult(DeviceSensors(url, new Dictionary<long, long>()));
            var rows = string.Join(",", Enumerable.Range(0, 120).Select(i => $"{{\"objid\":{1001 + i},\"lastvalue_raw\":1,\"interval\":\"60 s\",\"status\":\"Up\",\"lastcheck\":\"__FIXTURE_NOW__\"}}"));
            return Task.FromResult(JsonResponse($"{{\"treesize\":120,\"sensors\":[{rows}]}}"));
        };

        var service = CreateService();
        await service.TickAsync();

        Assert.Equal(2, SnapshotUrls().Count);
        Assert.Equal(0, service.GetStatus().PendingSamples);
        Assert.Equal(0, service.GetStatus().LastSensorCount);
        Assert.Equal(1, service.GetStatus().ConsecutiveFailures);
    }

    [Fact]
    public async Task 範圍補抓_待補60台_本輪恰50個補抓請求()
    {
        var devices = Enumerable.Range(1, 60).Select(i => (long)(5000 + i)).ToList();
        SetupOkDevices(devices);
        SeedCurrentMappedSensors(5_060);
        _stubHandler.OnSend = (req, _) =>
        {
            var url = req.RequestUri!.ToString();
            if (IsBackfillUrl(url)) return Task.FromResult(DeviceSensors(url, new Dictionary<long, long>()));
            return Task.FromResult(FilteredValues(url));
        };

        var service = CreateService();
        await service.TickAsync();

        var urls = BackfillUrls();
        Assert.Equal(PrtgSnapshotHostedService.MaxBackfillDevicesPerTick, urls.Count);
        // 由小到大取前 50 台
        Assert.DoesNotContain(urls, u => System.Text.RegularExpressions.Regex.IsMatch(u, @"[?&]id=5051(&|$)"));
        Assert.Contains(urls, u => System.Text.RegularExpressions.Regex.IsMatch(u, @"[?&]id=5050(&|$)"));
    }

    // ── 守門覆寫清單的感測器不在鏡像：查所在裝置後補抓 ──

    /// <summary>parentid 查詢：只要 objid,parentid 兩欄且帶 filter_objid（逐台補抓的欄位清單同樣以 objid,parentid 開頭，要排除）。</summary>
    private static bool IsParentLookupUrl(string url) =>
        url.Contains("columns=objid,parentid&") && url.Contains("filter_objid=");

    private List<string> ParentLookupUrls() { lock (_stubHandler.RequestedUrls) return _stubHandler.RequestedUrls.Where(IsParentLookupUrl).ToList(); }

    /// <summary>逐台補抓請求（排除 parentid 查詢本身）。</summary>
    private List<string> DeviceBackfillUrls() { lock (_stubHandler.RequestedUrls) return _stubHandler.RequestedUrls.Where(u => IsBackfillUrl(u) && !IsParentLookupUrl(u)).ToList(); }

    /// <summary>範圍內只有裝置 10、且鏡像已有它的感測器 101：範圍本身沒有待補，只剩覆寫清單這條路。</summary>
    private void SetupScopeWithoutPending(params string[] overrideObjids)
    {
        SetupOkDevices(new long[] { 10 });
        _backend.PrtgStore().UpsertSensors(new[]
        {
            new PrtgSensorRow { Objid = 101, DeviceObjid = 10, Name = "S", SensorType = "ping", Status = "Up" }
        }, DateTime.Now.AddMinutes(-30));
        _settingsStore.Update(s => s.PrtgResourceGuardSensorObjids = overrideObjids.ToList());
        SeedCurrentMappedSensors();
    }

    [Fact]
    public async Task ScopeBackfillUsesResidualLaneWithoutSpendingTheNextSnapshotSlot()
    {
        SetupScopeWithoutPending("9001");
        var service = CreateService();
        var purposes = new List<(string Url, PrtgRequestPurpose Purpose)>();
        _stubHandler.OnSend = (request, _) =>
        {
            var url = request.RequestUri!.ToString();
            purposes.Add((url, Assert.IsType<PrtgClient>(service.CurrentClient).RequestPurpose));
            if (IsParentLookupUrl(url)) return Task.FromResult(JsonResponse(
                "{\"treesize\":1,\"sensors\":[{\"objid\":9001,\"parentid\":77}]}"));
            if (IsBackfillUrl(url)) return Task.FromResult(JsonResponse("{\"treesize\":0,\"sensors\":[]}"));
            return Task.FromResult(FilteredValues(url));
        };
        await service.TickAsync();
        Assert.Single(purposes, p => IsSnapshotUrl(p.Url));
        Assert.All(purposes.Where(p => IsSnapshotUrl(p.Url)), p => Assert.Equal(PrtgRequestPurpose.Snapshot, p.Purpose));
        var backfill = purposes.Where(p => IsParentLookupUrl(p.Url) || IsBackfillUrl(p.Url)).ToArray();
        Assert.True(backfill.Length >= 2);
        Assert.All(backfill, p => Assert.Equal(PrtgRequestPurpose.General, p.Purpose));
        Assert.True(Assert.Single(_fixtureBudgets).Clock.Elapsed < TimeSpan.FromSeconds(30),
            "Bounded scope work must use residual quota instead of spending several minutes of reserved snapshot cadence.");
    }

    [Fact]
    public async Task RecentMessagesUseResidualLaneAndTheReusedClientReturnsToSnapshotPurpose()
    {
        const long deviceId = 702;
        SeedManualBusinessDevice(deviceId);
        SetupOkDevices([10]);
        SeedCurrentMappedSensors();
        var today = DateTime.Today;
        SeedCompletedMappedQueueRows(today);
        _backend.PrtgStore().UpsertSensorsAndEnqueueRecentStateChanges(
            [new PrtgSensorRow { Objid = 703, DeviceObjid = deviceId, Name = "Ping", SensorType = "ping" }],
            DateTime.Now, NewRecentStateQueueItem(deviceId, today));
        var service = CreateService();
        service.Now = () => today.AddHours(12);
        var purposes = new List<PrtgRequestPurpose>();
        var snapshotPurposes = new List<PrtgRequestPurpose>();
        _stubHandler.OnSend = (request, _) =>
        {
            if (request.RequestUri!.ToString().Contains("columns=" + PrtgSnapshotTargetResolver.SnapshotColumns, StringComparison.Ordinal))
                snapshotPurposes.Add(Assert.IsType<PrtgClient>(service.CurrentClient).RequestPurpose);
            if (request.RequestUri!.Query.Contains("content=messages", StringComparison.Ordinal))
                purposes.Add(Assert.IsType<PrtgClient>(service.CurrentClient).RequestPurpose);
            return Task.FromResult(JsonResponse("{\"treesize\":0,\"sensors\":[],\"messages\":[]}"));
        };
        await service.ScopeRefreshTickAsync();
        Assert.NotEmpty(purposes);
        Assert.All(purposes, purpose => Assert.Equal(PrtgRequestPurpose.General, purpose));
        Assert.NotNull(QueueItemForDevice(deviceId).CompletedAtUtc);
        Assert.True(Assert.Single(_fixtureBudgets).Clock.Elapsed < TimeSpan.FromSeconds(30));
        await service.TickAsync();
        Assert.NotEmpty(snapshotPurposes);
        Assert.All(snapshotPurposes, purpose => Assert.Equal(PrtgRequestPurpose.Snapshot, purpose));
    }

    [Fact]
    public async Task 覆寫補抓_鏡像沒有的覆寫感測器_查到所在裝置後補抓並進入範圍()
    {
        SetupScopeWithoutPending("9001");
        _stubHandler.OnSend = (req, _) =>
        {
            var url = req.RequestUri!.ToString();
            if (IsParentLookupUrl(url))
            {
                return Task.FromResult(FilterObjids(url).Contains(9001)
                    ? JsonResponse("{\"treesize\":1,\"sensors\":[{\"objid\":9001,\"parentid\":77}]}")
                    : JsonResponse("{\"treesize\":0,\"sensors\":[]}"));
            }
            if (System.Text.RegularExpressions.Regex.IsMatch(url, @"[?&]id=77(&|$)"))
            {
                return Task.FromResult(url.Contains("start=0")
                    ? JsonResponse("{\"treesize\":2,\"sensors\":[" +
                                   "{\"objid\":9001,\"parentid\":77,\"sensor\":\"Core Health\",\"type\":\"corehealth\",\"status\":\"Up\",\"paused\":false}," +
                                   "{\"objid\":9002,\"parentid\":77,\"sensor\":\"CPU\",\"type\":\"cpu\",\"status\":\"Up\",\"paused\":false}]}")
                    : JsonResponse("{\"treesize\":2,\"sensors\":[]}"));
            }
            return Task.FromResult(FilteredValues(url));
        };

        var service = CreateService();
        await service.TickAsync();

        var lookup = Assert.Single(ParentLookupUrls());
        Assert.Equal(new long[] { 9001 }, FilterObjids(lookup));
        Assert.Contains(DeviceBackfillUrls(), u => System.Text.RegularExpressions.Regex.IsMatch(u, @"[?&]id=77(&|$)"));
        var store = _backend.PrtgStore();
        var sensor = Assert.Single(store.GetAllSensors(), s => s.Objid == 9001);
        Assert.Equal(77, sensor.DeviceObjid);
        Assert.DoesNotContain(store.ReadRecentStateChangeQueue(), item => item.DeviceObjid == 77);

        var settings = _settingsStore.Get();
        var scope = PrtgScopeDevices.Compute(store, _hostStore, new PrtgMirrorGuardSource(store), settings,
            Array.Empty<Sentinel>(), new TestConsole(), new PrtgAddressResolver(), hostIds: null);
        // 本測試未啟用資源守門：守門裝置不入監看，但在清除時的保留集合裡
        Assert.Contains(77L, scope.PreserveDeviceObjids);
    }

    [Fact]
    public async Task 覆寫補抓_待補超過上限時覆寫裝置優先()
    {
        // 範圍待補 60 台（objid 5001～5060），覆寫感測器所在裝置 99999 objid 最大：由小到大截 50 台時它會被擠掉，必須排在最前面
        var devices = Enumerable.Range(1, 60).Select(i => (long)(5000 + i)).ToList();
        SetupOkDevices(devices);
        _settingsStore.Update(s => s.PrtgResourceGuardSensorObjids = new List<string> { "9001" });
        SeedCurrentMappedSensors(5_060);
        _stubHandler.OnSend = (req, _) =>
        {
            var url = req.RequestUri!.ToString();
            if (IsParentLookupUrl(url))
                return Task.FromResult(JsonResponse("{\"treesize\":1,\"sensors\":[{\"objid\":9001,\"parentid\":99999}]}"));
            if (IsBackfillUrl(url)) return Task.FromResult(DeviceSensors(url, new Dictionary<long, long>()));
            return Task.FromResult(FilteredValues(url));
        };

        var service = CreateService();
        await service.TickAsync();

        var urls = DeviceBackfillUrls();
        Assert.Equal(PrtgSnapshotHostedService.MaxBackfillDevicesPerTick, urls.Count);
        Assert.Contains(urls, u => System.Text.RegularExpressions.Regex.IsMatch(u, @"[?&]id=99999(&|$)"));
        Assert.DoesNotContain(urls, u => System.Text.RegularExpressions.Regex.IsMatch(u, @"[?&]id=5050(&|$)"));
    }

    [Fact]
    public async Task 覆寫補抓_覆寫感測器已在鏡像_零個parentid請求()
    {
        SetupScopeWithoutPending("101");
        _stubHandler.OnSend = (req, _) => Task.FromResult(FilteredValues(req.RequestUri!.ToString()));

        var service = CreateService();
        await service.TickAsync();

        Assert.Empty(ParentLookupUrls());
        Assert.Empty(DeviceBackfillUrls());
    }

    [Fact]
    public async Task 覆寫補抓_查不到的objid下一輪不再查_結構同步後再查()
    {
        SetupScopeWithoutPending("9001");
        _stubHandler.OnSend = (req, _) =>
        {
            var url = req.RequestUri!.ToString();
            if (IsParentLookupUrl(url)) return Task.FromResult(JsonResponse("{\"treesize\":0,\"sensors\":[]}"));
            return Task.FromResult(FilteredValues(url));
        };

        var service = CreateService();
        var clock = DateTime.Today.AddHours(10);
        service.Now = () => clock;

        await service.TickAsync();
        Assert.Single(ParentLookupUrls());
        Assert.Empty(DeviceBackfillUrls());

        clock = clock.AddMinutes(15);
        await service.TickAsync();
        Assert.Single(ParentLookupUrls());

        // 結構同步寫過鏡像（裝置表 synced_at 最大值變新）→ 「已查過找不到」清空，再查一次
        _backend.PrtgStore().UpsertDevices(new[]
        {
            new PrtgDeviceRow { Objid = 10, Name = "D" }
        }, DateTime.Now.AddMinutes(5));
        clock = clock.AddMinutes(15);
        await service.TickAsync();
        Assert.Equal(2, ParentLookupUrls().Count);
    }

    [Fact]
    public async Task 範圍補抓_擲例外_快照照常完成且退避計數不變()
    {
        SetupOkDevices(new long[] { 10, 20 });
        _backend.PrtgStore().UpsertSensors(new[]
        {
            new PrtgSensorRow { Objid = 101, DeviceObjid = 10, Name = "S", SensorType = "ping", Status = "Up" }
        }, DateTime.Now);
        SeedCurrentMappedSensors();
        _stubHandler.OnSend = (req, _) => IsBackfillUrl(req.RequestUri!.ToString())
            ? throw new InvalidOperationException("模擬補抓失敗")
            : Task.FromResult(FilteredValues(req.RequestUri!.ToString()));

        var service = CreateService();
        // 快照與補抓重用同一 client；在真正的補抓 HTTP 邊界失敗，驗採樣及退避不受影響。
        var calls = 0;
        service.ClientFactory = () =>
        {
            Interlocked.Increment(ref calls);
            return new PrtgClient("https://prtg.example.com", "token123", 30, true, _stubHandler, PrtgAuthModes.Token, "", "", "", CreateFixtureBudget());
        };

        await service.TickAsync();

        Assert.Equal(1, calls);
        Assert.Single(DeviceBackfillUrls());
        Assert.Contains(Outputs(service), l => l.Contains("感測器補抓失敗"));
        var status = service.GetStatus();
        Assert.NotNull(status.LastSuccessAt);
        Assert.Equal(0, status.ConsecutiveFailures);
        Assert.Single(SnapshotUrls());
    }

    // ---- H7：設定指紋改變才換 client，換掉的舊 client 釋放 ----

    private PrtgClient InvokeGetClient(PrtgSnapshotHostedService service, SystemSettings settings) =>
        (PrtgClient)typeof(PrtgSnapshotHostedService)
            .GetMethod("GetClient", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(service, [settings, PrtgRequestPurpose.Snapshot])!;

    // ---- 第 86 輪 A2：client 存活範圍＝一次作業 ----

    private List<PrtgClient> CountingClients(PrtgSnapshotHostedService service)
    {
        var created = new List<PrtgClient>();
        service.ClientFactory = () =>
        {
            var client = new PrtgClient("https://prtg.example.com", "token123", 30, true, _stubHandler, PrtgAuthModes.Token, "", "", "", CreateFixtureBudget());
            lock (created) created.Add(client);
            return client;
        };
        return created;
    }

    private static async Task AssertDisposedAsync(PrtgClient client)
    {
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => client.GetJsonAsync("api/table.json?content=devices", CancellationToken.None));
        Assert.True(IsDisposedFailure(ex), ex.ToString());
    }

    [Fact]
    public async Task A2_每輪建立新的client_一輪結束就釋放()
    {
        SetupTargetSensors(new[] { (501L, "Ping") });
        _stubHandler.OnSend = (req, _) => Task.FromResult(FilteredValues(req.RequestUri!.ToString()));
        var hour = DateTime.Today.AddHours(10);
        var service = CreateService();
        service.Now = () => hour;
        var created = CountingClients(service);

        await service.TickAsync();
        Assert.Single(created);
        Assert.Null(service.CurrentClient);
        await AssertDisposedAsync(created[0]);

        // 下一輪（同一份設定）建立另一個 client
        service.Now = () => hour.AddMinutes(20);
        await service.TickAsync();
        Assert.Equal(2, created.Count);
        Assert.NotSame(created[0], created[1]);
        Assert.Null(service.CurrentClient);
        await AssertDisposedAsync(created[1]);
    }

    [Fact]
    public async Task A2_一輪內只建立一個client_失敗的一輪結束後同樣釋放()
    {
        SetupTargetSensors(new[] { (501L, "Ping") });
        _stubHandler.OnSend = (_, _) => Task.FromResult(JsonResponse("{}", HttpStatusCode.InternalServerError));
        var service = CreateService();
        var created = CountingClients(service);

        await service.TickAsync();

        Assert.Equal(1, service.GetStatus().ConsecutiveFailures);
        Assert.Single(created);
        Assert.Null(service.CurrentClient);
        await AssertDisposedAsync(created[0]);
    }

    [Fact]
    public async Task A2_作業中途取消_client仍被釋放()
    {
        SetupTargetSensors(new[] { (501L, "Ping") });
        using var cts = new CancellationTokenSource();
        _stubHandler.OnSend = async (_, ct) =>
        {
            cts.Cancel();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("不會到這裡");
        };
        var service = CreateService();
        var created = CountingClients(service);

        try { await service.TickAsync(cts.Token); }
        catch (OperationCanceledException) { }

        Assert.Single(created);
        Assert.Null(service.CurrentClient);
        await AssertDisposedAsync(created[0]);
    }

    [Fact]
    public async Task A2_輪外範圍工作結束後client已釋放()
    {
        const long device = 740;
        SeedManualBusinessDevice(device);
        SetupOkDevices(new long[] { 10 });
        SeedCurrentMappedSensors();
        SeedCompletedMappedQueueRows(DateTime.Today);
        _backend.PrtgStore().UpsertSensorsAndEnqueueRecentStateChanges(new[]
        {
            new PrtgSensorRow { Objid = 741, DeviceObjid = device, Name = "Ping", SensorType = "ping" }
        }, DateTime.Now, NewRecentStateQueueItem(device, DateTime.Today));
        _stubHandler.OnSend = (request, _) => Task.FromResult(request.RequestUri!.Query.Contains("content=messages", StringComparison.Ordinal)
            ? JsonResponse("{\"treesize\":0,\"messages\":[]}")
            : JsonResponse("{\"treesize\":0,\"sensors\":[]}"));
        var service = CreateService();
        var created = CountingClients(service);

        await service.ScopeRefreshTickAsync();

        Assert.Contains(_stubHandler.RequestedUrls, url => url.Contains($"id={device}", StringComparison.Ordinal));
        Assert.Single(created);
        Assert.Null(service.CurrentClient);
        await AssertDisposedAsync(created[0]);
    }

    [Fact]
    public async Task A2_站台關閉時釋放作業外遺留的client()
    {
        var service = CreateService();
        var created = CountingClients(service);
        var client = InvokeGetClient(service, _settingsStore.Get());
        Assert.Same(client, service.CurrentClient);

        await service.StopAsync(CancellationToken.None);

        Assert.Null(service.CurrentClient);
        await AssertDisposedAsync(Assert.Single(created));
    }

    // ---- 第 75 輪 G-4：待寫檔停擺的自動封存、手動封存與診斷 ----

    private string Endpoint => PrtgSnapshotJournal.Endpoint(_settingsStore.Get().PrtgUrl);

    private string JournalRoot => Path.GetDirectoryName(new PrtgSnapshotJournal(_backend).FilePath)!;

    private string ArchiveRoot => Path.Combine(Path.GetDirectoryName(JournalRoot)!, "prtg-snapshot-archive");

    /// <summary>目錄內每個檔案的相對路徑與雜湊（不含擁有權鎖定檔）。</summary>
    private static Dictionary<string, string> Hashes(string root) =>
        !Directory.Exists(root) ? new()
            : Directory.GetFiles(root, "*", SearchOption.AllDirectories)
                .Where(path => !path.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
                .ToDictionary(path => Path.GetRelativePath(root, path),
                    path => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))));

    /// <summary>
    /// 在資料目錄放一份待寫檔；<paramref name="foreignDatabase"/> 為 true 時把資料庫識別換掉，模擬資料庫被重建。
    /// </summary>
    private void SeedJournal(DateTime? sampleHour, DateTime writeNow, bool foreignDatabase, string? endpoint = null)
    {
        endpoint ??= Endpoint;
        using (var journal = new PrtgSnapshotJournal(_backend))
        {
            journal.EnableIncremental(endpoint, writeNow);
            if (sampleHour.HasValue)
                journal.AppendDelta(endpoint, new PrtgSnapshotAccumulator.CheckpointDelta(
                    new[] { new PrtgSnapshotAccumulator.CheckpointRow(sampleHour.Value, 1, 12, 1, 12, 12) },
                    Array.Empty<PrtgSnapshotAccumulator.CheckpointKey>()), null, null, writeNow);
        }
        if (foreignDatabase)
            _backend.Blob("prtg_snapshot_database_id").Mutate(_ => ("\"other-database\"", 0));
    }

    private static string[] ArchiveDirectories(string archiveRoot) =>
        Directory.Exists(archiveRoot) ? Directory.GetDirectories(archiveRoot) : Array.Empty<string>();

    [Fact]
    public void 資料庫識別不符且沒有樣本_自動封存並恢復採集且封存內容與原檔逐檔相同()
    {
        var now = new DateTime(2026, 11, 10, 12, 0, 0);
        SeedJournal(null, now, foreignDatabase: true);
        var before = Hashes(JournalRoot);
        Assert.NotEmpty(before);
        var service = CreateService();
        service.Now = () => now;
        var audits = new List<(string Action, string Summary)>();
        service.SystemAudit = (action, summary, _) => audits.Add((action, summary));

        Assert.True(RestoreJournal(service, _settingsStore.Get()));

        var archive = Assert.Single(ArchiveDirectories(ArchiveRoot));
        Assert.EndsWith("-database-mismatch", archive);
        Assert.StartsWith("20261110-120000", Path.GetFileName(archive));
        Assert.Equal(before, Hashes(archive));
        Assert.Null(service.GetStatus().JournalStopCode);
        Assert.True(File.Exists(ServiceJournal(service).ManifestFilePath));
        // 恢復後可以正常寫新的待寫資料
        ServiceAccumulator(service).Restore(new[] { new PrtgSnapshotAccumulator.CheckpointRow(now, 7, 1, 1, 1, 1) });
        Assert.True(SaveJournal(service));
        Assert.Contains(Outputs(service), line => line.Contains("已封存") && line.Contains("重新開始採集"));
        var audit = Assert.Single(audits);
        Assert.Equal(AuditActions.PrtgSnapshotJournalArchive, audit.Action);
    }

    [Theory]
    [InlineData(-1, false)] // 剛好還在期限內一秒
    [InlineData(0, false)]  // 邊界算期限內
    [InlineData(1, true)]   // 剛好過期一秒
    public void 資料庫識別不符_以樣本時間對照重播期限決定封存或停止(int secondsAfterWindow, bool archived)
    {
        var hour = new DateTime(2026, 9, 1, 10, 0, 0);
        SeedJournal(hour, hour.AddMinutes(5), foreignDatabase: true);
        var before = Hashes(JournalRoot);
        var service = CreateService();
        service.Now = () => hour.AddDays(PrtgSnapshotJournal.ReplayDays).AddSeconds(secondsAfterWindow);

        var restored = RestoreJournal(service, _settingsStore.Get());

        Assert.Equal(archived, restored);
        if (archived)
        {
            var archive = Assert.Single(ArchiveDirectories(ArchiveRoot));
            Assert.Equal(before, Hashes(archive));
            Assert.Null(service.GetStatus().JournalStopCode);
        }
        else
        {
            Assert.Empty(ArchiveDirectories(ArchiveRoot));
            Assert.Equal(before, Hashes(JournalRoot));
            Assert.Equal(PrtgSnapshotJournalStopCodes.DatabaseMismatch, service.GetStatus().JournalStopCode);
        }
    }

    [Fact]
    public void 資料庫識別相符_不封存照常重播()
    {
        var now = DateTime.Today.AddHours(12);
        SeedJournal(now.AddHours(-2), now, foreignDatabase: false);
        var service = CreateService();
        service.Now = () => now;

        Assert.True(RestoreJournal(service, _settingsStore.Get()));

        Assert.Empty(ArchiveDirectories(ArchiveRoot));
        Assert.Equal(1, service.Accumulator.SampleCount);
    }

    [Fact]
    public void 資料庫識別不符但後段checksum不符_停止且不封存()
    {
        var hour = new DateTime(2026, 9, 1, 10, 0, 0);
        SeedJournal(hour, hour.AddMinutes(5), foreignDatabase: true);
        var second = Directory.GetFiles(JournalRoot, "00000000000000000002.json", SearchOption.AllDirectories).Single();
        var bytes = File.ReadAllBytes(second);
        bytes[bytes.Length / 2] ^= 0x01;
        File.WriteAllBytes(second, bytes);
        var before = Hashes(JournalRoot);
        var service = CreateService();
        service.Now = () => hour.AddDays(40);

        Assert.False(RestoreJournal(service, _settingsStore.Get()));

        Assert.Empty(ArchiveDirectories(ArchiveRoot));
        Assert.Equal(before, Hashes(JournalRoot));
        var preview = service.GetJournalPreview();
        Assert.True(preview.Stopped);
        Assert.False(preview.CanArchive);
        Assert.Contains("完整性", preview.CannotArchiveReason);
    }

    [Fact]
    public void 資料庫識別相符但checksum不符_停止原因為unavailable且不可封存()
    {
        var hour = DateTime.Today.AddHours(8);
        SeedJournal(hour, hour.AddMinutes(5), foreignDatabase: false);
        var second = Directory.GetFiles(JournalRoot, "00000000000000000002.json", SearchOption.AllDirectories).Single();
        var bytes = File.ReadAllBytes(second);
        bytes[bytes.Length / 2] ^= 0x01;
        File.WriteAllBytes(second, bytes);
        var service = CreateService();
        service.Now = () => hour.AddHours(2);

        Assert.False(RestoreJournal(service, _settingsStore.Get()));

        Assert.Equal(PrtgSnapshotJournalStopCodes.Unavailable, service.GetStatus().JournalStopCode);
        Assert.Empty(ArchiveDirectories(ArchiveRoot));
        var error = Assert.Throws<LogForesight.Web.Models.DomainException>(() => service.ArchiveJournalManually());
        Assert.Equal(LogForesight.Web.Models.ApiErrorCodes.Conflict, error.Code);
    }

    [Fact]
    public void 封存搬移失敗_維持停止且原檔完整()
    {
        var now = new DateTime(2026, 11, 10, 12, 0, 0);
        SeedJournal(null, now, foreignDatabase: true);
        var before = Hashes(JournalRoot);
        var service = CreateService();
        service.Now = () => now;
        // 目的地已存在：搬移前就拒絕，不覆蓋、不動原檔
        Directory.CreateDirectory(ServiceJournal(service).ArchiveLocation(now, PrtgSnapshotJournalStopCodes.DatabaseMismatch));

        Assert.False(RestoreJournal(service, _settingsStore.Get()));

        Assert.Equal(before, Hashes(JournalRoot));
        Assert.Equal(PrtgSnapshotJournalStopCodes.DatabaseMismatch, service.GetStatus().JournalStopCode);
    }

    [Fact]
    public void 手動封存_預覽與待寫檔內容一致_執行後恢復並寫稽核()
    {
        var hour = DateTime.Today.AddHours(8);
        SeedJournal(hour, hour.AddMinutes(5), foreignDatabase: true);
        var before = Hashes(JournalRoot);
        var service = CreateService();
        service.Now = () => hour.AddHours(3);
        var audits = new List<(string Action, string Summary, object? Detail)>();
        service.SystemAudit = (action, summary, detail) => audits.Add((action, summary, detail));
        Assert.False(RestoreJournal(service, _settingsStore.Get()));

        var preview = service.GetJournalPreview();

        Assert.True(preview.Stopped);
        Assert.True(preview.CanArchive);
        Assert.Equal(PrtgSnapshotJournalStopCodes.DatabaseMismatch, preview.StopCode);
        Assert.Equal(1, preview.Rows);
        Assert.Equal(1, preview.RowsInReplayWindow);
        Assert.Equal(hour, preview.Earliest);
        Assert.Equal(hour, preview.Latest);
        Assert.StartsWith(ArchiveRoot, preview.ArchiveLocation);

        var result = service.ArchiveJournalManually();

        Assert.Equal(1, result.Rows);
        Assert.Equal(before, Hashes(result.Location));
        Assert.Null(service.GetStatus().JournalStopCode);
        Assert.False(service.GetJournalPreview().Stopped);
        Assert.StartsWith(preview.ArchiveLocation!, result.Location);
        // 手動封存的稽核由控制器以操作者帳號寫一筆；服務不得再以系統帳號重複寫
        Assert.DoesNotContain(audits, a => a.Action == AuditActions.PrtgSnapshotJournalArchive);
        // 沒有停止時再按一次回 409
        Assert.Throws<LogForesight.Web.Models.DomainException>(() => service.ArchiveJournalManually());
    }

    [Fact]
    public void 手動封存_PRTG來源位址變更後舊樣本待處理也能封存()
    {
        var now = DateTime.Today.AddHours(12);
        SeedJournal(now.AddHours(-2), now, foreignDatabase: false);
        var service = CreateService();
        service.Now = () => now;
        Assert.True(RestoreJournal(service, _settingsStore.Get()));
        Assert.Equal(1, service.Accumulator.SampleCount);
        _settingsStore.Update(s => s.PrtgUrl = "https://prtg-new.example.com");

        Assert.False(RestoreJournal(service, _settingsStore.Get()));
        Assert.Equal(PrtgSnapshotJournalStopCodes.SourceChanged, service.GetStatus().JournalStopCode);
        Assert.True(service.GetJournalPreview().CanArchive);

        var result = service.ArchiveJournalManually();

        Assert.Equal(PrtgSnapshotJournalStopCodes.SourceChanged, result.StopCode);
        Assert.EndsWith("-source-changed", result.Location);
        Assert.Equal(0, service.Accumulator.SampleCount);
        Assert.Null(service.GetStatus().JournalStopCode);
        Assert.True(RestoreJournal(service, _settingsStore.Get()));
    }

    [Fact]
    public void 重啟後來源位址已變更且待寫檔有樣本_停止原因為可封存的source_changed()
    {
        var now = DateTime.Today.AddHours(12);
        // 上一個行程以舊位址寫入樣本；重啟前管理者把 PrtgUrl 改成新位址
        SeedJournal(now.AddHours(-2), now, foreignDatabase: false);
        _settingsStore.Update(s => s.PrtgUrl = "https://prtg-new.example.com");
        var service = CreateService();
        service.Now = () => now;

        Assert.False(RestoreJournal(service, _settingsStore.Get()));

        Assert.Equal(PrtgSnapshotJournalStopCodes.SourceChanged, service.GetStatus().JournalStopCode);
        Assert.True(service.GetJournalPreview().CanArchive);
        var result = service.ArchiveJournalManually();
        Assert.Equal(PrtgSnapshotJournalStopCodes.SourceChanged, result.StopCode);
        Assert.Equal(1, result.Rows);
        Assert.True(RestoreJournal(service, _settingsStore.Get()));
    }

    [Fact]
    public void 重啟後來源位址未變更_沿用待寫檔樣本不停止()
    {
        var now = DateTime.Today.AddHours(12);
        SeedJournal(now.AddHours(-2), now, foreignDatabase: false);
        var service = CreateService();
        service.Now = () => now;

        Assert.True(RestoreJournal(service, _settingsStore.Get()));

        Assert.Null(service.GetStatus().JournalStopCode);
        Assert.Equal(1, service.Accumulator.SampleCount);
        Assert.Empty(ArchiveDirectories(ArchiveRoot));
    }

    [Fact]
    public async Task 整合_資料庫重建後舊待寫檔過期_自動封存並恢復取樣且診斷列為成功()
    {
        SetupTargetSensors(new[] { (501L, "Ping") });
        _stubHandler.OnSend = (_, _) => Task.FromResult(JsonResponse(
            "{\"sensors\":[{\"objid\":501,\"lastvalue_raw\":10,\"interval\":\"60 s\",\"status\":\"Up\",\"lastcheck\":\"__FIXTURE_NOW__\"}]}"));
        var oldNow = DateTime.Now.AddDays(-40);
        var oldHour = new DateTime(oldNow.Year, oldNow.Month, oldNow.Day, oldNow.Hour, 0, 0);
        SeedJournal(oldHour, oldNow, foreignDatabase: true);
        var service = CreateService();

        await service.TickAsync();

        Assert.Single(ArchiveDirectories(ArchiveRoot));
        var status = service.GetStatus();
        Assert.Null(status.JournalStopCode);
        Assert.NotNull(status.LastSuccessAt);
        var hours = service.Diagnostics.ReadRecent(DateTime.Now.AddHours(1), 3);
        Assert.True(hours.Sum(h => h.Successes) >= 1);
        Assert.DoesNotContain(hours, h => h.State == PrtgSnapshotHourState.Stopped);
    }

    [Fact]
    public async Task 整合_資料庫重建後舊待寫檔仍在期限內_停止且診斷為stopped_封存後恢復取樣()
    {
        SetupTargetSensors(new[] { (501L, "Ping") });
        var requests = 0;
        _stubHandler.OnSend = (_, _) =>
        {
            Interlocked.Increment(ref requests);
            return Task.FromResult(JsonResponse(
                "{\"sensors\":[{\"objid\":501,\"lastvalue_raw\":10,\"interval\":\"60 s\",\"status\":\"Up\",\"lastcheck\":\"__FIXTURE_NOW__\"}]}"));
        };
        var recent = DateTime.Now.AddHours(-3);
        var recentHour = new DateTime(recent.Year, recent.Month, recent.Day, recent.Hour, 0, 0);
        SeedJournal(recentHour, recent, foreignDatabase: true);
        var service = CreateService();

        await service.TickAsync();

        Assert.Equal(0, requests);
        Assert.Equal(PrtgSnapshotJournalStopCodes.DatabaseMismatch, service.GetStatus().JournalStopCode);
        Assert.Null(service.GetStatus().LastSuccessAt);
        var stopped = service.Diagnostics.ReadRecent(DateTime.Now.AddHours(1), 3)
            .Where(h => h.State == PrtgSnapshotHourState.Stopped).ToList();
        var hourRow = Assert.Single(stopped);
        Assert.Equal(-1, hourRow.Targets);
        Assert.True(hourRow.WriteFailures >= 1);

        service.ArchiveJournalManually();
        await service.TickAsync();

        Assert.True(requests >= 1);
        Assert.Null(service.GetStatus().JournalStopCode);
        Assert.NotNull(service.GetStatus().LastSuccessAt);
    }

    // ---- 第 78 輪批次 4：快照診斷一輪寫一次、業務範圍同一週期只算一次 ----

    private const string SnapshotDiagnosticsBlobKey = "prtg_snapshot_diagnostics_v1";

    /// <summary>以反射呼叫私有的 FetchFilteredAsync（一輪分批取樣），讓診斷寫入次數可以單獨量測。</summary>
    private static async Task InvokeFetchFilteredAsync(PrtgSnapshotHostedService service, SystemSettings settings,
        IReadOnlyList<long> targets, DateTime now, CancellationToken ct)
    {
        var type = typeof(PrtgSnapshotHostedService);
        var tally = Activator.CreateInstance(type.GetNestedType("SnapshotTally", System.Reflection.BindingFlags.NonPublic)!)!;
        var task = (Task)type.GetMethod("FetchFilteredAsync",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(service, new object[] { settings, targets, now, tally, ct })!;
        await task;
    }

    private (long Version, PrtgSnapshotDiagnosticHour? Hour) ReadSnapshotDiagnostics(DateTime now)
    {
        var hour = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0);
        var version = _backend.Blob(SnapshotDiagnosticsBlobKey).ReadVersion();
        var row = new PrtgSnapshotDiagnosticsStore(_backend.Blob(SnapshotDiagnosticsBlobKey)).ReadHours()
            .FirstOrDefault(h => h.Hour == hour);
        return (version, row);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task 診斷_一輪十批_嘗試與成功數與逐批記錄相同且整份blob只讀改寫一次(int failedBatches)
    {
        SetupTargetSensors(ManyTargets(1001, 1000));
        var failing = Enumerable.Range(0, failedBatches).Select(i => 1001L + i * 300).ToHashSet();
        _stubHandler.OnSend = (req, _) =>
        {
            var url = req.RequestUri!.ToString();
            return Task.FromResult(FilterObjids(url).Any(failing.Contains)
                ? JsonResponse("{}", HttpStatusCode.InternalServerError)
                : FilteredValues(url));
        };
        var service = CreateService();
        var now = DateTime.Now;
        var targets = Enumerable.Range(1001, 1000).Select(i => (long)i).ToList();
        var before = ReadSnapshotDiagnostics(now).Version;

        await InvokeFetchFilteredAsync(service, _settingsStore.Get(), targets, now, CancellationToken.None);

        var (after, hour) = ReadSnapshotDiagnostics(now);
        Assert.NotNull(hour);
        Assert.Equal(10, hour!.Attempts);
        Assert.Equal(10 - failedBatches, hour.Successes);
        Assert.Equal(1000, hour.Targets);
        Assert.Equal(1, after - before);   // 逐批記錄時是 20 次
    }

    [Fact]
    public async Task 診斷_輪中途取消_已嘗試的批次仍在輪末一次寫入()
    {
        SetupTargetSensors(ManyTargets(1001, 1000));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var seen = 0;
        _stubHandler.OnSend = async (req, token) =>
        {
            if (Interlocked.Increment(ref seen) == 5)
            {
                cancellation.Cancel();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            return FilteredValues(req.RequestUri!.ToString());
        };
        var service = CreateService();
        var now = DateTime.Now;
        var targets = Enumerable.Range(1001, 1000).Select(i => (long)i).ToList();
        var before = ReadSnapshotDiagnostics(now).Version;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            InvokeFetchFilteredAsync(service, _settingsStore.Get(), targets, now, cancellation.Token));

        var (after, hour) = ReadSnapshotDiagnostics(now);
        Assert.NotNull(hour);
        Assert.InRange(hour!.Attempts, 5, 10);
        Assert.InRange(hour.Successes, 1, hour.Attempts - 1);   // 取消的那一批有嘗試、沒有成功
        Assert.Equal(1000, hour.Targets);
        Assert.Equal(1, after - before);
    }

    [Fact]
    public async Task 診斷_沒有任何批次時不寫入()
    {
        var service = CreateService();
        var now = DateTime.Now;
        var before = ReadSnapshotDiagnostics(now).Version;

        await InvokeFetchFilteredAsync(service, _settingsStore.Get(), new List<long>(), now, CancellationToken.None);

        Assert.Equal(before, ReadSnapshotDiagnostics(now).Version);
    }

    [Fact]
    public void 診斷_RecordBatchCounts與逐批Record_文件內容相同()
    {
        var at = new DateTime(2026, 11, 17, 10, 30, 0);
        var perBatch = new PrtgSnapshotDiagnosticsStore(_backend.Blob("diag_per_batch"));
        for (var i = 0; i < 7; i++) perBatch.Record(at, "attempt", targets: 321);
        for (var i = 0; i < 5; i++) perBatch.Record(at, "success", targets: 321);
        var aggregated = new PrtgSnapshotDiagnosticsStore(_backend.Blob("diag_aggregated"));
        aggregated.RecordBatchCounts(at, 7, 5, 321);

        var expected = perBatch.ReadHours().Single();
        var actual = aggregated.ReadHours().Single();
        Assert.Equal(expected.Hour, actual.Hour);
        Assert.Equal((expected.Attempts, expected.Successes, expected.Targets, expected.Skips, expected.WriteFailures, expected.Sampled),
            (actual.Attempts, actual.Successes, actual.Targets, actual.Skips, actual.WriteFailures, actual.Sampled));
        // 疊加在既有小時上：與逐批記錄的累計相同
        perBatch.Record(at, "attempt", targets: 400);
        aggregated.RecordBatchCounts(at, 1, 0, 400);
        Assert.Equal((perBatch.ReadHours().Single().Attempts, perBatch.ReadHours().Single().Targets),
            (aggregated.ReadHours().Single().Attempts, aggregated.ReadHours().Single().Targets));
    }

    /// <summary>
    /// 同一週期內對帳前、領取前各取一次業務範圍：三個版本都沒變時只算一次；
    /// 第一次之後主機清單、主機對應或範圍（人工對應）有變，第二次重算。
    /// </summary>
    [Theory]
    [InlineData("none", 1)]
    [InlineData("hostmap", 2)]
    public async Task 業務範圍_同一週期版本不變只算一次_有變就重算(string change, int expectedComputes)
    {
        SetupTargetSensors(ManyTargets(1001, 50));
        var changed = 0;
        _stubHandler.OnSend = (req, _) =>
        {
            // 快照批次執行期間（兩次取業務範圍之間）發生的變更
            if (Interlocked.Exchange(ref changed, 1) == 0)
            {
                switch (change)
                {
                    case "hostmap":
                        _backend.PrtgStore().ReplaceHostMapForDate(DateTime.Today.AddDays(-3), new[]
                        {
                            new PrtgHostMapRow { DeviceObjid = 10, HostId = 1, HostName = "Server-01", Ip = "192.168.1.10",
                                MapStatus = PrtgMapStatus.Ok, MapDate = DateTime.Today.AddDays(-3) }
                        });
                        break;
                }
            }
            return Task.FromResult(FilteredValues(req.RequestUri!.ToString()));
        };
        var service = CreateService();

        await service.TickAsync();

        Assert.Equal(expectedComputes, service.BusinessScopeComputeCount);
    }

    /// <summary>主機清單或範圍版本（人工對應）改變時，第二次取業務範圍要重算（這兩種變更在真實週期裡會先讓整輪作業中止，所以直接呼叫）。</summary>
    [Theory]
    [InlineData("hosts")]
    [InlineData("manualmap")]
    [InlineData("none")]
    public void 業務範圍_主機清單或人工對應變更後重算_未變時沿用(string change)
    {
        SetupTargetSensors(ManyTargets(1001, 5));
        var service = CreateService();
        var store = _backend.PrtgStore();
        var compute = typeof(PrtgSnapshotHostedService).GetMethod("ComputeBusinessScopeDevices",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        HashSet<long> Call() => (HashSet<long>)compute.Invoke(service, new object[] { store })!;

        var first = Call();
        switch (change)
        {
            case "hosts":
                _hostStore.Upsert(new WebHost { HostName = "Server-Extra", IpAddress = "192.168.1.77", Active = true });
                break;
            case "manualmap":
                store.UpsertManualMap(new PrtgManualMapRow { DeviceObjid = 77, HostId = 1, CreatedBy = "test", CreatedAt = DateTime.Now });
                break;
        }
        var second = Call();

        Assert.Equal(change == "none" ? 1 : 2, service.BusinessScopeComputeCount);
        Assert.Equal(change == "none", ReferenceEquals(first, second));
        if (change == "manualmap") Assert.Contains(77L, second);   // 重算後看得到新的人工對應
    }

    /// <summary>只讓 <see cref="DataVersion"/> 可被推進的主機清單包裝：驗證版本比對各維度獨立生效（真實 HostStore 的版本與範圍版本同步變動）。</summary>
    private sealed class BumpableHostStore(IHostStore inner) : IHostStore
    {
        public long Bump { get; set; }
        public long DataVersion => inner.DataVersion + Bump;
        public List<WebHost> GetAll() => inner.GetAll();
        public PrtgHostSnapshot CapturePrtgSnapshot() => inner.CapturePrtgSnapshot();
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

    [Fact]
    public void 業務範圍_主機清單版本單獨改變也重算()
    {
        SetupTargetSensors(ManyTargets(1001, 5));
        var hosts = new BumpableHostStore(_hostStore);
        var service = new PrtgSnapshotHostedService(_settingsStore, _backend, _schedulerRunState, _structureSync, _backfill,
            hosts, new FakeSentinelStore(), _probeState, _lifetime, TimeSpan.FromSeconds(60));
        _services.Add(service);
        var compute = typeof(PrtgSnapshotHostedService).GetMethod("ComputeBusinessScopeDevices",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var store = _backend.PrtgStore();

        compute.Invoke(service, new object[] { store });
        compute.Invoke(service, new object[] { store });
        Assert.Equal(1, service.BusinessScopeComputeCount);   // 版本都沒變：沿用

        hosts.Bump++;                                          // 只有主機清單版本變
        compute.Invoke(service, new object[] { store });
        Assert.Equal(2, service.BusinessScopeComputeCount);
    }

    // ---- 第 86 輪 A1：建立連線逾時以一次性的新 client 重試 ----

    /// <summary>
    /// 前 <paramref name="silentClients"/> 個建立的 client 連到不回應 TLS 的本機埠（300 毫秒內建立連線逾時），之後的走一般替身。
    /// 回傳建立過的 client 清單（依建立順序）。
    /// </summary>
    private List<PrtgClient> UseSilentClients(PrtgSnapshotHostedService service, LogForesight.Tests.TestDoubles.SilentTcpListener listener,
        int silentClients, List<SocketsHttpHandler> handlers, string silentScheme = "https", int silentTimeoutSeconds = 5)
    {
        var created = new List<PrtgClient>();
        service.ClientFactory = () =>
        {
            lock (created)
            {
                PrtgClient client;
                if (created.Count < silentClients)
                {
                    var handler = LogForesight.Tests.TestDoubles.SilentTcpListener.ShortConnectTimeoutHandler(TimeSpan.FromMilliseconds(300));
                    handlers.Add(handler);
                    client = new PrtgClient($"{silentScheme}://127.0.0.1:{listener.Port}", "token123", silentTimeoutSeconds, true, handler,
                        PrtgAuthModes.Token, "", "", "", CreateFixtureBudget());
                }
                else
                {
                    client = new PrtgClient("https://prtg.example.com", "token123", 30, true, _stubHandler, PrtgAuthModes.Token, "", "", "", CreateFixtureBudget());
                }
                created.Add(client);
                return client;
            }
        };
        return created;
    }

    [Fact]
    public async Task A1_建立連線逾時_以新的client重試同一批_該輪成功且不算失敗()
    {
        SetupTargetSensors(new[] { (501L, "Ping") });
        _stubHandler.OnSend = (req, _) => Task.FromResult(FilteredValues(req.RequestUri!.ToString()));
        using var listener = new LogForesight.Tests.TestDoubles.SilentTcpListener();
        var handlers = new List<SocketsHttpHandler>();
        var service = CreateService();
        var created = UseSilentClients(service, listener, 1, handlers);

        try
        {
            await service.TickAsync();

            Assert.Equal(0, service.GetStatus().ConsecutiveFailures);
            Assert.Equal(1, service.GetStatus().LastSensorCount);
            Assert.Single(SnapshotUrls());
            Assert.Equal(1, service.ConnectRetriesSucceeded);
            Assert.True(created.Count >= 2);
            Assert.NotSame(created[0], created[1]);
            // 重試用的 client 用完就釋放
            var disposed = await Assert.ThrowsAnyAsync<Exception>(() => created[1].GetJsonAsync("api/table.json?content=devices", CancellationToken.None));
            Assert.True(IsDisposedFailure(disposed), disposed.ToString());
            Assert.Contains(Outputs(service), l => l.Contains("已改用新的連線重試成功"));
        }
        finally
        {
            foreach (var h in handlers) h.Dispose();
        }
    }

    private static bool IsDisposedFailure(Exception? ex)
    {
        for (; ex != null; ex = ex.InnerException)
            if (ex is ObjectDisposedException) return true;
        return false;
    }

    [Fact]
    public async Task A1_三批並行都建立連線逾時_各自重試成功_共用client沒有被中途釋放()
    {
        SetupTargetSensors(ManyTargets(1001, 250));
        _stubHandler.OnSend = (req, _) => Task.FromResult(FilteredValues(req.RequestUri!.ToString()));
        using var listener = new LogForesight.Tests.TestDoubles.SilentTcpListener();
        var handlers = new List<SocketsHttpHandler>();
        var service = CreateService();
        UseSilentClients(service, listener, 1, handlers);

        try
        {
            await service.TickAsync();

            Assert.Equal(3, service.ConnectRetriesSucceeded);
            Assert.Equal(3, SnapshotUrls().Count);
            Assert.Equal(250, service.GetStatus().LastSensorCount);
            Assert.Equal(0, service.GetStatus().ConsecutiveFailures);
            Assert.DoesNotContain(Outputs(service), l => l.Contains("批查詢失敗"));
        }
        finally
        {
            foreach (var h in handlers) h.Dispose();
        }
    }

    [Fact]
    public async Task A1_重試仍建立連線逾時_該輪失敗只算一次_只重試一次()
    {
        SetupTargetSensors(new[] { (501L, "Ping") });
        using var listener = new LogForesight.Tests.TestDoubles.SilentTcpListener();
        var handlers = new List<SocketsHttpHandler>();
        var service = CreateService();
        var created = UseSilentClients(service, listener, 2, handlers);

        try
        {
            await service.TickAsync();

            Assert.Equal(1, service.GetStatus().ConsecutiveFailures);
            Assert.Equal(0, service.ConnectRetriesSucceeded);
            Assert.Equal(2, created.Count);
            Assert.Empty(SnapshotUrls());
        }
        finally
        {
            foreach (var h in handlers) h.Dispose();
        }
    }

    [Fact]
    public async Task A1_建立連線途中該輪被取消_不重試()
    {
        SetupTargetSensors(new[] { (501L, "Ping") });
        using var listener = new LogForesight.Tests.TestDoubles.SilentTcpListener();
        var handlers = new List<SocketsHttpHandler>();
        var service = CreateService();
        var created = UseSilentClients(service, listener, 2, handlers);
        // 取消從 client 建立那一刻起算（早於 300 毫秒的連線逾時）：從該輪開始起算的話，慢的機器上還沒建立 client 就取消了
        using var cts = new CancellationTokenSource();
        var silentFactory = service.ClientFactory!;
        service.ClientFactory = () =>
        {
            var client = silentFactory();
            cts.CancelAfter(TimeSpan.FromMilliseconds(50));
            return client;
        };

        try
        {
            try { await service.TickAsync(cts.Token); }
            catch (OperationCanceledException) { }

            Assert.Single(created);
            Assert.Equal(0, service.ConnectRetriesSucceeded);
        }
        finally
        {
            foreach (var h in handlers) h.Dispose();
        }
    }

    [Fact]
    public async Task A1_等候回應逾時_不重試()
    {
        SetupTargetSensors(new[] { (501L, "Ping") });
        using var listener = new LogForesight.Tests.TestDoubles.SilentTcpListener();
        var handlers = new List<SocketsHttpHandler>();
        var service = CreateService();
        // http：連線一建立就算完成，之後不回應，1 秒後是等候回應逾時
        var created = UseSilentClients(service, listener, 1, handlers, silentScheme: "http", silentTimeoutSeconds: 1);

        try
        {
            await service.TickAsync();

            Assert.Equal(1, service.GetStatus().ConsecutiveFailures);
            Assert.Single(created);
            Assert.Empty(SnapshotUrls());
        }
        finally
        {
            foreach (var h in handlers) h.Dispose();
        }
    }

    [Theory]
    [InlineData(500)]
    [InlineData(401)]
    public async Task A1_HTTP錯誤狀態與認證失敗_不重試(int status)
    {
        SetupTargetSensors(new[] { (501L, "Ping") });
        _stubHandler.OnSend = (_, _) => Task.FromResult(JsonResponse("{}", (HttpStatusCode)status));
        var service = CreateService();
        var created = 0;
        service.ClientFactory = () =>
        {
            Interlocked.Increment(ref created);
            return new PrtgClient("https://prtg.example.com", "token123", 30, true, _stubHandler, PrtgAuthModes.Token, "", "", "", CreateFixtureBudget());
        };

        await service.TickAsync();

        Assert.Equal(1, service.GetStatus().ConsecutiveFailures);
        Assert.Single(SnapshotUrls());
        Assert.Equal(1, created);
        Assert.Equal(0, service.ConnectRetriesSucceeded);
    }

    [Fact]
    public async Task A1_回應格式不符_不重試()
    {
        SetupTargetSensors(new[] { (501L, "Ping") });
        _stubHandler.OnSend = (_, _) => Task.FromResult(JsonResponse("[]"));
        var service = CreateService();

        await service.TickAsync();

        Assert.Equal(1, service.GetStatus().ConsecutiveFailures);
        Assert.Single(SnapshotUrls());
        Assert.Equal(0, service.ConnectRetriesSucceeded);
    }

    [Fact]
    public async Task A1_重試成功只寫Warn不寫Error_整輪失敗仍寫Error()
    {
        var target = new NLog.Targets.MemoryTarget("a1-memory") { Layout = "${level}|${message}" };
        var config = NLog.LogManager.Configuration ?? new NLog.Config.LoggingConfiguration();
        var rule = new NLog.Config.LoggingRule("*PrtgSnapshotHostedService*", NLog.LogLevel.Warn, target);
        config.AddTarget(target);
        config.LoggingRules.Add(rule);
        NLog.LogManager.Configuration = config;
        try
        {
            SetupTargetSensors(new[] { (501L, "Ping") });
            _stubHandler.OnSend = (req, _) => Task.FromResult(FilteredValues(req.RequestUri!.ToString()));
            using var listener = new LogForesight.Tests.TestDoubles.SilentTcpListener();
            var handlers = new List<SocketsHttpHandler>();
            var service = CreateService();
            UseSilentClients(service, listener, 1, handlers);
            try
            {
                await service.TickAsync();
            }
            finally
            {
                foreach (var h in handlers) h.Dispose();
            }

            var mine = target.Logs.Where(l => l.Contains("建立連線逾時") || l.Contains("PRTG 快照執行失敗")).ToList();
            Assert.Contains(mine, l => l.StartsWith("Warn|") && l.Contains("已改用新的連線重試成功"));
            Assert.DoesNotContain(mine, l => l.StartsWith("Error|"));
        }
        finally
        {
            config.LoggingRules.Remove(rule);
            config.RemoveTarget("a1-memory");
            NLog.LogManager.Configuration = config;
        }
    }

    // ---- 第 86 輪 B1：每批失敗原因寫進該小時診斷 ----

    private IReadOnlyDictionary<string, int> HourReasonCodes(DateTime now) =>
        ReadSnapshotDiagnostics(now).Hour?.ReasonCodes ?? new Dictionary<string, int>();

    [Fact]
    public async Task B1_重試後仍建立連線逾時_該小時記建立連線逾時一次_沒有重試成功()
    {
        SetupTargetSensors(new[] { (501L, "Ping") });
        using var listener = new LogForesight.Tests.TestDoubles.SilentTcpListener();
        var handlers = new List<SocketsHttpHandler>();
        var service = CreateService();
        var now = DateTime.Now;
        service.Now = () => now;
        UseSilentClients(service, listener, 2, handlers);
        try { await service.TickAsync(); }
        finally { foreach (var h in handlers) h.Dispose(); }

        var codes = HourReasonCodes(now);
        Assert.Equal(1, codes.GetValueOrDefault(PrtgSnapshotFailureReasons.ConnectTimeout));
        Assert.False(codes.ContainsKey(PrtgSnapshotFailureReasons.ConnectRetriedOk));
        Assert.False(codes.ContainsKey(PrtgSnapshotFailureReasons.ResponseTimeout));
    }

    [Fact]
    public async Task B1_一輪兩批一批HTTP500_記錯誤狀態一次_成功一批_輸出行帶原因()
    {
        SetupTargetSensors(ManyTargets(1001, 150));
        _stubHandler.OnSend = (req, _) =>
        {
            var url = req.RequestUri!.ToString();
            return Task.FromResult(FilterObjids(url).Contains(1001L)
                ? JsonResponse("{}", HttpStatusCode.InternalServerError)
                : FilteredValues(url));
        };
        var service = CreateService();
        var now = DateTime.Now;
        var targets = Enumerable.Range(1001, 150).Select(i => (long)i).ToList();

        await InvokeFetchFilteredAsync(service, _settingsStore.Get(), targets, now, CancellationToken.None);

        var hour = ReadSnapshotDiagnostics(now).Hour!;
        Assert.Equal((2, 1), (hour.Attempts, hour.Successes));
        Assert.Equal(1, hour.ReasonCodes.GetValueOrDefault(PrtgSnapshotFailureReasons.HttpStatus));
        Assert.Single(hour.ReasonCodes);
        Assert.Contains(Outputs(service), l => l.Contains("1 批查詢失敗（PRTG 回應錯誤狀態 1 批）"));
    }

    [Fact]
    public async Task B1_重試成功_記重試成功一次_不記建立連線逾時_嘗試與成功各加一()
    {
        SetupTargetSensors(new[] { (501L, "Ping") });
        _stubHandler.OnSend = (req, _) => Task.FromResult(FilteredValues(req.RequestUri!.ToString()));
        using var listener = new LogForesight.Tests.TestDoubles.SilentTcpListener();
        var handlers = new List<SocketsHttpHandler>();
        var service = CreateService();
        var now = DateTime.Now;
        service.Now = () => now;
        UseSilentClients(service, listener, 1, handlers);
        try { await service.TickAsync(); }
        finally { foreach (var h in handlers) h.Dispose(); }

        var hour = ReadSnapshotDiagnostics(now).Hour!;
        Assert.Equal((1, 1), (hour.Attempts, hour.Successes));
        Assert.Equal(1, hour.ReasonCodes.GetValueOrDefault(PrtgSnapshotFailureReasons.ConnectRetriedOk));
        Assert.False(hour.ReasonCodes.ContainsKey(PrtgSnapshotFailureReasons.ConnectTimeout));
    }
}
