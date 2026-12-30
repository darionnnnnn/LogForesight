using System.Security.Claims;
using LogForesight.Core.Models;
using LogForesight.Core.Persistence;
using LogForesight.Core.Persistence.Sql;
using LogForesight.Core.Service;
using LogForesight.Web.Auth;
using LogForesight.Web.Controllers.Api;
using LogForesight.Web.Models;
using LogForesight.Web.Models.Dto;
using LogForesight.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace LogForesight.Tests;

public class PrtgHostMapEndpointTests : IDisposable
{
    private readonly string _dir;
    private readonly StorageBackend _backend;
    private readonly HostStore _hosts;
    private readonly RecordingAuditService _audit = new();
    private readonly PrtgHostMappingAdminController _controller;
    private readonly PrtgScopeEstimateController _scope;

    public PrtgHostMapEndpointTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "lf-test-prtg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _backend = new StorageBackend(
            new StorageSettings { Type = "Sqlite", ConnectionString = $"Data Source={Path.Combine(_dir, "test.db")}" },
            _dir);
        _hosts = new HostStore(_backend.Blob("hosts"));

        // 重算今日對應是這些端點的既定副作用（docs/PRTG-SPEC.md §4）——
        // 不傳 refresher 的話那段會靜默跳過，「重算確實發生」那條測試就量不到東西。
        var settingsStore = new SystemSettingsStore(_backend.Blob("system_settings"));
        settingsStore.Update(x => x.PrtgEnabled = true);

        _controller = PrtgControllerFactory.HostMapping(_backend, _audit, _hosts,
            mapRefresher: new PrtgHostMapRefresher(settingsStore, new LogForesight.Core.Service.PrtgAddressResolver(), _backend));
        _scope = PrtgControllerFactory.ScopeEstimate(new StubSystemSettingsService(), _backend, _hosts,
            visibility: new FullVisibility(_hosts));

        var httpContext = new DefaultHttpContext();
        httpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.Name, "test-admin"),
            new Claim(AuthClaims.Account, "test-admin")
        }, "TestAuth"));
        _controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        GC.SuppressFinalize(this);
    }

    private sealed class NoOpRunConsole : IRunConsole
    {
        public void WriteLine(string message = "") { }
    }

    private sealed class FullVisibility(IHostStore hosts) : IVisibilityService
    {
        public IReadOnlySet<long> GetVisibleHostIds() => hosts.GetAll().Select(h => h.HostId).ToHashSet();
        public IReadOnlySet<long> GetVisibleHostIdsFor(long id) => GetVisibleHostIds();
        public IReadOnlySet<long> GetOwnedHostIdsFor(long id) => GetVisibleHostIds();
        public IReadOnlySet<long> GetGroupVisibleHostIdsFor(long id) => GetVisibleHostIds();
        public IReadOnlyList<string> GetCaseGrantHostNames() => [];
        public bool IsCaseGrantOnly(long id) => false;
        public IReadOnlySet<string>? GetIssueKeyRestriction(long id) => null;
        public List<WebHost> GetVisibleHosts() => hosts.GetAll();
        public void EnsureVisible(long id) { }
    }

    private void EnsureGuardHost()
    {
        if (_hosts.GetAll().Count == 0)
            _hosts.Upsert(new WebHost { HostName = "guard-scope-fixture", Active = false, Source = "netiq" });
    }

    private sealed class StubSystemSettingsService : ISystemSettingsService
    {
        public SystemSettingsDto Settings { get; set; } = new();
        public SystemSettingsDto Get() => Settings;
        public SystemSettingsDto Update(UpdateSystemSettingsRequest request) => throw new NotSupportedException();
        public SystemSettingsDto UpdatePrtg(UpdatePrtgSettingsRequest request) => throw new NotSupportedException();
        public HashSet<string>? GetVisibleSeverities() => null;
        public IReadOnlySet<string>? GetVisibleDayRiskLevels() => null;
        public TestAdConnectionResultDto TestAdConnection(TestAdConnectionRequest request) => throw new NotSupportedException();
        public Task<TestMailResultDto> TestMail(TestMailRequest request) => throw new NotSupportedException();
        public Task<TestPrtgConnectionResultDto> TestPrtgAsync(TestPrtgConnectionRequest request, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public void 對應與排除共用原子版本_過期寫入與刪除不覆蓋另一管理者()
    {
        var store = _backend.PrtgStore();
        var host = new HostStore(_backend.Blob("hosts")).Upsert(new() { HostName = "conflict", Active = true });
        var loaded = _backend.Blob(EfPrtgStore.ScopeRevisionBlobKey).ReadVersion();
        store.UpsertManualMap(new() { DeviceObjid = 123, HostId = host.HostId }, loaded);
        var failure = Assert.Throws<DomainException>(() => _controller.SetPrtgIpExclude(new()
        { Ip = "10.0.0.1", ExpectedScopeRevision = loaded }));
        Assert.Equal(ApiErrorCodes.Conflict, failure.Code); Assert.Empty(store.GetIpExcludes());
        Assert.Equal(ApiErrorCodes.Conflict, Assert.Throws<DomainException>(() => _controller.DeletePrtgManualMap(123, loaded)).Code);
        Assert.Single(store.GetManualMaps());
        Assert.Equal(ApiErrorCodes.ValidationFailed, Assert.Throws<DomainException>(() => _controller.SetPrtgIpExclude(new() { Ip = "10.0.0.1" })).Code);
        Assert.Throws<PrtgScopeConflictException>(() => store.UpsertManualMap(new() { DeviceObjid = 123, HostId = 999 }, loaded));
        Assert.Equal(host.HostId, Assert.Single(store.GetManualMaps()).HostId);
    }

    [Fact]
    public void 分頁total正確且不被pageSize影響()
    {
        var store = _backend.PrtgStore();
        var date = DateTime.Today;

        var rows = Enumerable.Range(1, 25).Select(i => new PrtgHostMapRow
        {
            MapDate = date,
            DeviceObjid = 1000 + i,
            Ip = $"10.0.0.{i}",
            MapStatus = PrtgMapStatus.Conflict,
            Note = $"衝突第 {i} 筆",
            CreatedAt = DateTime.Now
        }).ToList();
        store.ReplaceHostMapForDate(date, rows);

        var res = _controller.GetPrtgHostMap("conflict", page: 1, pageSize: 10);

        Assert.True(res.Success);
        Assert.NotNull(res.Data);
        Assert.Equal(25, res.Data.Total);
        Assert.Equal(1, res.Data.Page);
        Assert.Equal(10, res.Data.PageSize);
        Assert.Equal(10, res.Data.Items.Count);
        Assert.Equal(date.Date, res.Data.MapDate?.Date);
    }

    [Fact]
    public void pageSize超上限被夾()
    {
        var store = _backend.PrtgStore();
        var date = DateTime.Today;

        var rows = Enumerable.Range(1, 5).Select(i => new PrtgHostMapRow
        {
            MapDate = date,
            DeviceObjid = 1000 + i,
            Ip = $"10.0.0.{i}",
            MapStatus = PrtgMapStatus.Conflict,
            Note = $"衝突第 {i} 筆",
            CreatedAt = DateTime.Now
        }).ToList();
        store.ReplaceHostMapForDate(date, rows);

        var res = _controller.GetPrtgHostMap("conflict", page: 1, pageSize: 9999);

        Assert.True(res.Success);
        Assert.NotNull(res.Data);
        Assert.Equal(200, res.Data.PageSize);
        Assert.Equal(5, res.Data.Total);
        Assert.Equal(5, res.Data.Items.Count);
    }

    [Fact]
    public void ConflictKind判定_非名稱退路的衝突一律為multiHost_同IP裝置仍列出()
    {
        var store = _backend.PrtgStore();
        var hostStore = new HostStore(_backend.Blob("hosts"));
        var date = DateTime.Today;

        // multi-device: 同 IP 有兩台 device
        var dev1 = new PrtgDeviceRow { Objid = 2001, Name = "dev-app-1", GroupPath = "Root/App", Ip = "192.168.10.1" };
        var dev2 = new PrtgDeviceRow { Objid = 2002, Name = "dev-app-2", GroupPath = "Root/App", Ip = "192.168.10.1" };

        // multi-host: 單台 device，但 IP 對到兩台活躍主機
        var dev3 = new PrtgDeviceRow { Objid = 2003, Name = "dev-db-1", GroupPath = "Root/Db", Ip = "192.168.10.2" };

        store.UpsertDevices(new[] { dev1, dev2, dev3 }, DateTime.Now);

        var host1 = hostStore.Upsert(new WebHost { HostName = "srv-db-primary", IpAddress = "192.168.10.2", Active = true });
        var host2 = hostStore.Upsert(new WebHost { HostName = "srv-db-replica", IpAddress = "192.168.10.2", Active = true });

        var mapRows = new List<PrtgHostMapRow>
        {
            new()
            {
                MapDate = date,
                DeviceObjid = 2001,
                Ip = "192.168.10.1",
                MapStatus = PrtgMapStatus.Conflict,
                Note = "同 IP 多台裝置",
                CreatedAt = DateTime.Now
            },
            new()
            {
                MapDate = date,
                DeviceObjid = 2003,
                Ip = "192.168.10.2",
                HostId = host1.HostId,
                HostName = host1.HostName,
                MapStatus = PrtgMapStatus.Conflict,
                Note = "同 IP 多台主機",
                CreatedAt = DateTime.Now
            }
        };
        store.ReplaceHostMapForDate(date, mapRows);

        var res = _controller.GetPrtgHostMap("conflict", page: 1, pageSize: 20);

        Assert.True(res.Success);
        Assert.NotNull(res.Data);
        Assert.Equal(2, res.Data.Items.Count);

        var itemMultiDevice = res.Data.Items.First(i => i.DeviceObjid == 2001);
        // 同 IP 多 device 已不是衝突型別（docs/PRTG-SPEC.md §4）：舊資料留下的這種列歸為 multi-host，同 IP 裝置照樣列出供指派
        Assert.Equal("multi-host", itemMultiDevice.ConflictKind);
        Assert.Equal(2, itemMultiDevice.SameIpDevices.Count);
        Assert.Contains(itemMultiDevice.SameIpDevices, d => d.Objid == 2001 && d.Name == "dev-app-1");
        Assert.Contains(itemMultiDevice.SameIpDevices, d => d.Objid == 2002 && d.Name == "dev-app-2");
        Assert.Null(itemMultiDevice.HostName);

        var itemMultiHost = res.Data.Items.First(i => i.DeviceObjid == 2003);
        Assert.Equal("multi-host", itemMultiHost.ConflictKind);
        Assert.Single(itemMultiHost.SameIpDevices);
        Assert.Equal(2003, itemMultiHost.SameIpDevices[0].Objid);
        Assert.Equal(2, itemMultiHost.CandidateHosts.Count);
        Assert.Contains(itemMultiHost.CandidateHosts, h => h.HostId == host1.HostId && h.HostName == "srv-db-primary");
        Assert.Contains(itemMultiHost.CandidateHosts, h => h.HostId == host2.HostId && h.HostName == "srv-db-replica");
        Assert.Equal(host1.HostName, itemMultiHost.HostName);
    }

    private (SystemSettingsStore Settings, PrtgHostMapRefresher Refresher) CreateRefresher(bool enabled = true)
    {
        var settings = new SystemSettingsStore(_backend.Blob("system_settings"));
        settings.Update(x => x.PrtgEnabled = enabled);
        return (settings, new PrtgHostMapRefresher(settings, new LogForesight.Core.Service.PrtgAddressResolver(), _backend));
    }

    [Fact]
    public void 對應規則升級_重算今天並刪除其他日期舊對應_寫入版本後再跑不再刪()
    {
        var store = _backend.PrtgStore();
        var host = _hosts.Upsert(new WebHost { HostName = "srv-up", IpAddress = "10.70.0.1", Active = true });
        store.UpsertDevices(new[]
        {
            new PrtgDeviceRow { Objid = 7001, Name = "ping", Ip = "10.70.0.1" },
            new PrtgDeviceRow { Objid = 7002, Name = "wmi", Ip = "10.70.0.1" }
        }, DateTime.Now);
        var old = DateTime.Today.AddDays(-3);
        store.ReplaceHostMapForDate(old, new List<PrtgHostMapRow>
        {
            new() { MapDate = old, DeviceObjid = 7001, Ip = "10.70.0.1", MapStatus = PrtgMapStatus.Conflict, Note = "此 IP 同時有 2 個 PRTG device" }
        });
        var (_, refresher) = CreateRefresher();

        Assert.Null(refresher.TryApplyRuleUpgrade());

        // 舊規則的三天前那份已刪；三天前改沿用今天的新對應（兩台裝置都對到 srv-up）
        var (mapDate, rows) = store.GetLatestHostMapWithDate(31, old);
        Assert.Equal(DateTime.Today, mapDate);
        Assert.Equal(2, rows.Count(r => r.MapStatus == PrtgMapStatus.Ok && r.HostId == host.HostId));
        Assert.Equal(PrtgHostMapper.RuleVersion.ToString(), _backend.Blob(PrtgHostMapper.RuleVersionBlobKey).Read());

        // 冪等：已套用時不再動對應表
        store.ReplaceHostMapForDate(old, new List<PrtgHostMapRow>
        {
            new() { MapDate = old, DeviceObjid = 7001, Ip = "10.70.0.1", HostId = host.HostId, MapStatus = PrtgMapStatus.Ok }
        });
        Assert.Null(refresher.TryApplyRuleUpgrade());
        Assert.Equal(old, store.GetLatestHostMapWithDate(31, old).MapDate);
    }

    [Fact]
    public void 對應規則升級_鏡像沒有裝置時不刪也不記版本()
    {
        var store = _backend.PrtgStore();
        var old = DateTime.Today.AddDays(-3);
        store.ReplaceHostMapForDate(old, new List<PrtgHostMapRow>
        {
            new() { MapDate = old, DeviceObjid = 1, MapStatus = PrtgMapStatus.Ok, HostId = 1 }
        });
        var (_, refresher) = CreateRefresher();

        var warning = refresher.TryApplyRuleUpgrade();

        Assert.NotNull(warning);
        Assert.Contains("鏡像是空的", warning);
        Assert.Equal(old, store.GetLatestHostMapWithDate(31, old).MapDate);
        Assert.Null(_backend.Blob(PrtgHostMapper.RuleVersionBlobKey).Read());
    }

    [Fact]
    public void 對應規則升級_今天沒有任何主機對上時不刪舊對應也不記版本()
    {
        var store = _backend.PrtgStore();
        // 鏡像有裝置，但主機主檔沒有任何主機的 IP 對得上（例如主檔暫時讀不到）
        store.UpsertDevices(new[] { new PrtgDeviceRow { Objid = 7101, Name = "x", Ip = "10.71.0.1" } }, DateTime.Now);
        var old = DateTime.Today.AddDays(-3);
        store.ReplaceHostMapForDate(old, new List<PrtgHostMapRow>
        {
            new() { MapDate = old, DeviceObjid = 7101, HostId = 1, MapStatus = PrtgMapStatus.Ok }
        });
        var revisionBefore = store.ReadHostMapDataRevision();
        var (_, refresher) = CreateRefresher();

        var warning = refresher.TryApplyRuleUpgrade();

        Assert.NotNull(warning);
        Assert.Contains("沒有任何主機對上", warning);
        Assert.Contains(store.GetHostMapForDate(old), r => r.MapStatus == PrtgMapStatus.Ok);
        Assert.Null(_backend.Blob(PrtgHostMapper.RuleVersionBlobKey).Read());
        Assert.True(store.ReadHostMapDataRevision() >= revisionBefore);
    }

    [Fact]
    public void 對應規則升級_刪除舊對應時遞增對應資料版本()
    {
        var store = _backend.PrtgStore();
        _hosts.Upsert(new WebHost { HostName = "srv-rev", IpAddress = "10.72.0.1", Active = true });
        store.UpsertDevices(new[] { new PrtgDeviceRow { Objid = 7201, Name = "x", Ip = "10.72.0.1" } }, DateTime.Now);
        var old = DateTime.Today.AddDays(-2);
        store.ReplaceHostMapForDate(old, new List<PrtgHostMapRow>
        {
            new() { MapDate = old, DeviceObjid = 7201, MapStatus = PrtgMapStatus.Conflict }
        });
        var (_, refresher) = CreateRefresher();
        refresher.TryRefreshToday();
        var revisionBefore = store.ReadHostMapDataRevision();

        Assert.Null(refresher.TryApplyRuleUpgrade());

        Assert.Empty(store.GetHostMapForDate(old));
        Assert.True(store.ReadHostMapDataRevision() > revisionBefore, "刪除舊對應後快取要能察覺（對應資料版本遞增）");
    }

    [Fact]
    public void 對應規則升級_PRTG未啟用時不動作()
    {
        var (_, refresher) = CreateRefresher(enabled: false);
        Assert.Null(refresher.TryApplyRuleUpgrade());
        Assert.Null(_backend.Blob(PrtgHostMapper.RuleVersionBlobKey).Read());
    }

    [Fact]
    public void 一併補齊估算_只算已對應主機的白名單sensor_白名單為空時回拒絕原因()
    {
        var store = _backend.PrtgStore();
        var mapped = _hosts.Upsert(new WebHost { HostName = "srv-mapped", IpAddress = "10.80.0.1", Active = true });
        _hosts.Upsert(new WebHost { HostName = "srv-unmapped", IpAddress = "10.80.0.2", Active = true });
        store.ReplaceHostMapForDate(DateTime.Today, new List<PrtgHostMapRow>
        {
            new() { MapDate = DateTime.Today, DeviceObjid = 8001, HostId = mapped.HostId, MapStatus = PrtgMapStatus.Ok },
            new() { MapDate = DateTime.Today, DeviceObjid = 8002, MapStatus = PrtgMapStatus.Unmatched }
        });
        store.UpsertSensors(new[]
        {
            new PrtgSensorRow { Objid = 81, DeviceObjid = 8001, Name = "ping", SensorType = "Ping" },
            new PrtgSensorRow { Objid = 82, DeviceObjid = 8002, Name = "ping", SensorType = "Ping" }
        }, DateTime.Now);
        var settings = new SystemSettingsStore(_backend.Blob("system_settings"));
        settings.Update(s =>
        {
            s.PrtgFetchStrategy = PrtgFetchStrategy.Conservative;
            s.PrtgSensorTypeWhitelist = new List<string> { "Ping" };
        });

        var estimate = _scope.EstimatePrtgValues(days: 3).Data!;

        // 主機清單外的 device 8002 不算；1 台主機 × 1 顆 × 3 天
        Assert.Equal(1, estimate.Hosts);
        Assert.Equal(1, estimate.Sensors);
        Assert.Equal(3, estimate.Queries);
        Assert.False(estimate.Large);
        Assert.Null(estimate.BlockedReason);

        settings.Update(s => s.PrtgSensorTypeWhitelist = new List<string>());
        var blocked = _scope.EstimatePrtgValues(days: 3).Data!;
        Assert.Equal(0, blocked.Sensors);
        Assert.Contains("白名單", blocked.BlockedReason);
    }

    [Fact]
    public void 未對應主機清單_只列主機清單內沒有ok對應的主機並附原因()
    {
        var store = _backend.PrtgStore();
        var mapped = _hosts.Upsert(new WebHost { HostName = "srv-ok", IpAddress = "10.90.0.1", Active = true });
        var noIp = _hosts.Upsert(new WebHost { HostName = "srv-noip", Active = true });
        var missing = _hosts.Upsert(new WebHost { HostName = "srv-missing", IpAddress = "10.90.0.2", Active = true });
        store.ReplaceHostMapForDate(DateTime.Today, new List<PrtgHostMapRow>
        {
            new() { MapDate = DateTime.Today, DeviceObjid = 9001, HostId = mapped.HostId, MapStatus = PrtgMapStatus.Ok },
            new() { MapDate = DateTime.Today, DeviceObjid = 9002, Ip = "10.99.99.99", MapStatus = PrtgMapStatus.Unmatched }
        });

        var page = _controller.GetPrtgUnmappedHosts().Data!;

        Assert.Equal(DateTime.Today, page.MapDate);
        Assert.Equal(new[] { noIp.HostId, missing.HostId }.OrderBy(x => x), page.Items.Select(i => i.HostId).OrderBy(x => x));
        Assert.Equal(PrtgHostCoverage.ReasonNoIp, page.Items.Single(i => i.HostId == noIp.HostId).Reason);
        Assert.Equal(PrtgHostCoverage.ReasonNotInPrtg, page.Items.Single(i => i.HostId == missing.HostId).Reason);
    }

    [Fact]
    public void 名稱不一致清單_每台主機列一次_沒有提醒的主機不出現()
    {
        var store = _backend.PrtgStore();
        var renamed = _hosts.Upsert(new WebHost { HostName = "srv-new", IpAddress = "10.92.0.1", Active = true });
        var same = _hosts.Upsert(new WebHost { HostName = "srv-same", IpAddress = "10.92.0.2", Active = true });
        store.ReplaceHostMapForDate(DateTime.Today, new List<PrtgHostMapRow>
        {
            new() { MapDate = DateTime.Today, DeviceObjid = 1, HostId = renamed.HostId, MapStatus = PrtgMapStatus.Ok, Note = "名稱不一致：PRTG「srv-old」，主機清單「srv-new」" },
            new() { MapDate = DateTime.Today, DeviceObjid = 2, HostId = renamed.HostId, MapStatus = PrtgMapStatus.Ok, Note = "名稱不一致：PRTG「srv-old2」，主機清單「srv-new」" },
            new() { MapDate = DateTime.Today, DeviceObjid = 3, HostId = same.HostId, MapStatus = PrtgMapStatus.Ok }
        });

        var items = _controller.GetPrtgNameMismatch().Data!;

        var item = Assert.Single(items);
        Assert.Equal("srv-new", item.HostName);
        Assert.Contains("srv-old", item.Note);
        // 與鏡像狀態的計數同一口徑
        Assert.Equal(1, _scope.GetPrtgMirrorStatus().Data!.NameMismatchHosts);
    }

    [Fact]
    public void 裝置搜尋_至少兩字_IP完全相同排最前_超過上限回hasMore()
    {
        var store = _backend.PrtgStore();
        var devices = Enumerable.Range(1, PrtgHostMappingAdminController.DeviceSearchLimit + 5)
            .Select(i => new PrtgDeviceRow { Objid = 9100 + i, Name = $"web-{i:D2}", Ip = $"10.91.0.{i}" })
            .Append(new PrtgDeviceRow { Objid = 9200, Name = "zz-exact", Ip = "10.91.0.1" })
            .ToArray();
        store.UpsertDevices(devices, DateTime.Now);
        _hosts.Upsert(new WebHost { HostName = "srv-any", IpAddress = "10.91.9.9", Active = true });

        var tooShort = Assert.Throws<DomainException>(() => _controller.SearchPrtgDevices("w"));
        Assert.Contains("至少 2 個字", tooShort.Message);

        var byName = _controller.SearchPrtgDevices("web").Data!;
        Assert.Equal(PrtgHostMappingAdminController.DeviceSearchLimit, byName.Items.Count);
        Assert.True(byName.HasMore);

        var byIp = _controller.SearchPrtgDevices("10.91.0.1").Data!;
        Assert.Contains(byIp.Items.Take(2), d => d.Objid == 9200);
        Assert.Contains(byIp.Items.Take(2), d => d.Objid == 9101);
        Assert.False(byIp.HasMore);
    }

    [Fact]
    public void 衝突清單端點_受限Maintain擲403_ViewAll正常回傳()
    {
        var restrictedUser = FakeCurrentUser.WithCapabilities(Capability.Maintain);
        ViewAllGuard.AssertForbidden(_controller, nameof(_controller.GetPrtgHostMap), restrictedUser);

        var ok = _controller.GetPrtgHostMap("conflict");
        Assert.True(ok.Success);
        Assert.NotNull(ok.Data);
    }

    [Fact]
    public void status非conflict時回驗證例外()
    {
        var ex1 = Assert.Throws<DomainException>(() => _controller.GetPrtgHostMap("ok"));
        Assert.Equal(ApiErrorCodes.ValidationFailed, ex1.Code);

        var ex2 = Assert.Throws<DomainException>(() => _controller.GetPrtgHostMap("all"));
        Assert.Equal(ApiErrorCodes.ValidationFailed, ex2.Code);

        var ex3 = Assert.Throws<DomainException>(() => _controller.GetPrtgHostMap(""));
        Assert.Equal(ApiErrorCodes.ValidationFailed, ex3.Code);
    }

    [Fact]
    public void Ip排除端點_PUT讀得到且正規化_DELETE後讀不到_空白IP擲例外()
    {
        EnsureGuardHost();
        // 空白 IP 擲驗證例外
        var exEmpty = Assert.Throws<DomainException>(() =>
            _controller.SetPrtgIpExclude(new SetPrtgIpExcludeRequest { ExpectedScopeRevision = _backend.Blob(EfPrtgStore.ScopeRevisionBlobKey).ReadVersion(), Ip = "" }));
        Assert.Equal(ApiErrorCodes.ValidationFailed, exEmpty.Code);

        var exWhitespace = Assert.Throws<DomainException>(() =>
            _controller.SetPrtgIpExclude(new SetPrtgIpExcludeRequest { ExpectedScopeRevision = _backend.Blob(EfPrtgStore.ScopeRevisionBlobKey).ReadVersion(), Ip = "   " }));
        Assert.Equal(ApiErrorCodes.ValidationFailed, exWhitespace.Code);

        // PUT 之後 GET 讀得到且 IP 已正規化（前後去空白、轉小寫）
        var putRes = _controller.SetPrtgIpExclude(new SetPrtgIpExcludeRequest
        { ExpectedScopeRevision = _backend.Blob(EfPrtgStore.ScopeRevisionBlobKey).ReadVersion(),
            Ip = " 10.0.0.5 ",
            Note = "測試排除"
        });
        Assert.True(putRes.Success);
        Assert.NotNull(putRes.Data);
        Assert.Equal("10.0.0.5", putRes.Data.Ip);
        Assert.Equal("測試排除", putRes.Data.Note);
        Assert.Equal("test-admin", putRes.Data.CreatedBy);

        var getRes = _controller.GetPrtgIpExcludes();
        Assert.True(getRes.Success);
        Assert.NotNull(getRes.Data);
        var excludeItem = Assert.Single(getRes.Data);
        Assert.Equal("10.0.0.5", excludeItem.Ip);
        Assert.Equal("測試排除", excludeItem.Note);
        Assert.Equal("test-admin", excludeItem.CreatedBy);

        // 稽核有記錄
        Assert.Contains(_audit.Entries, a => a.Action == AuditActions.PrtgIpExcludeSet && a.TargetId == "10.0.0.5");

        // DELETE 之後讀不到
        var delRes = _controller.DeletePrtgIpExclude(" 10.0.0.5 ", _backend.Blob(EfPrtgStore.ScopeRevisionBlobKey).ReadVersion());
        Assert.True(delRes.Success);
        Assert.True(delRes.Data!.Deleted);
        Assert.Null(delRes.Data.RemapWarning);

        var getResAfter = _controller.GetPrtgIpExcludes();
        Assert.True(getResAfter.Success);
        Assert.Empty(getResAfter.Data!);

        Assert.Contains(_audit.Entries, a => a.Action == AuditActions.PrtgIpExcludeDelete && a.TargetId == "10.0.0.5");
    }

    [Fact]
    public void 重算確實發生_PUT排除後當日對應列已不存在()
    {
        var store = _backend.PrtgStore();
        var hostStore = new HostStore(_backend.Blob("hosts"));

        // 建立一台 device 與對應主機
        var targetIp = "192.168.50.100";
        var dev = new PrtgDeviceRow { Objid = 3001, Name = "dev-to-exclude", Ip = targetIp };
        store.UpsertDevices(new[] { dev }, DateTime.Now);

        var host = new WebHost { HostId = 201, HostName = "srv-to-exclude", IpAddress = targetIp, Active = true };
        hostStore.Upsert(host);

        // 跑一次今日對應，產生對應列
        var mapper = new PrtgHostMapper(store, hostStore, new NoOpRunConsole(), new PrtgAddressResolver());
        var initialResult = mapper.MapForDate(DateTime.Today);
        Assert.Equal(1, initialResult.Ok);

        // 確認今日對應表中確實有這台 device
        var beforeRows = store.GetHostMapForDate(DateTime.Today);
        Assert.Contains(beforeRows, r => r.DeviceObjid == 3001 && r.Ip == targetIp);

        // 透過端點 PUT 設定 IP 排除
        var putRes = _controller.SetPrtgIpExclude(new SetPrtgIpExcludeRequest
        { ExpectedScopeRevision = _backend.Blob(EfPrtgStore.ScopeRevisionBlobKey).ReadVersion(),
            Ip = targetIp,
            Note = "排除此 IP"
        });
        Assert.True(putRes.Success);

        // 直接查當日 lf_prtg_host_map，該 device 的列已不存在
        var afterRows = store.GetHostMapForDate(DateTime.Today);
        Assert.DoesNotContain(afterRows, r => r.DeviceObjid == 3001);
    }

    [Fact]
    public void 主機搜尋status_assignable_只回活躍且未合併主機並依名稱排序()
    {
        var hostStore = new HostStore(_backend.Blob("hosts"));
        hostStore.Upsert(new WebHost { HostId = 1, HostName = "Z-Server", IpAddress = "10.0.1.1", Active = true });
        hostStore.Upsert(new WebHost { HostId = 2, HostName = "A-Server", IpAddress = "10.0.1.2", Active = true });
        hostStore.Upsert(new WebHost { HostId = 3, HostName = "Inactive-Server", IpAddress = "10.0.1.3", Active = false });
        hostStore.Upsert(new WebHost { HostId = 4, HostName = "Merged-Server", IpAddress = "10.0.1.4", Active = true, MergedInto = 1 });

        var syncState = new PrtgStructureSyncRunState();
        var lifetime = new FakeHostApplicationLifetime();
        var statusStore = new PrtgStructureSyncStatusStore(_backend.Blob(PrtgStructureSyncStatusStore.BlobKey));
        var backfillState = new PrtgBackfillRunState();
        var structureSync = new PrtgStructureSyncService(new FakeSystemSettingsStore(), _backend, syncState, new SchedulerRunState(), hostStore, statusStore, backfillState, new FakeSentinelStore(), new DataVersionStamp(), new LogForesight.Core.Service.PrtgAddressResolver(), lifetime);
        var probeState = new PrtgProbeRunState();
        var backfill = new PrtgBackfillService(new FakeSystemSettingsStore(), _backend, backfillState, probeState, hostStore, new SchedulerRunState(), syncState, new FakeSentinelStore(), structureSync, new LogForesight.Core.Service.PrtgAddressResolver());
        var snapshotService = new PrtgSnapshotHostedService(new FakeSystemSettingsStore(), _backend, new SchedulerRunState(), structureSync, backfill, hostStore, new FakeSentinelStore(), probeState, lifetime);

        var service = new HostAdminService(
            hostStore,
            new FakeHostGroupStore(),
            new FakeUserStore(),
            new FakeNetiqServerCatalog("SENTINEL-A"),
            new FakeNetiqHostServiceForAdmin(),
            _audit,
            new UserDisplayNameService(new FakeSystemSettingsStore()),
            _backend.PrtgStore(),
            new PrtgHostMapRefresher(new FakeSystemSettingsStore(), new LogForesight.Core.Service.PrtgAddressResolver(), _backend),
            new FakeSystemSettingsStore(), TestPermissionStamps.Shared,
            snapshotService, new LogForesight.Core.Service.PrtgAddressResolver());

        var page = service.GetHosts(new HostSearchRequest { Status = "assignable", Page = 1, PageSize = 50 });

        Assert.Equal(2, page.Total);
        Assert.Equal("A-Server", page.Items[0].HostName);
        Assert.Equal(2, page.Items[0].HostId);
        Assert.Equal("Z-Server", page.Items[1].HostName);
        Assert.Equal(1, page.Items[1].HostId);

        // 關鍵字同樣在伺服器端篩選（PRTG 維護頁的搜尋框打的就是這個）
        var byKeyword = service.GetHosts(new HostSearchRequest { Status = "assignable", Query = "10.0.1.1", Page = 1, PageSize = 50 });
        Assert.Equal(new[] { "Z-Server" }, byKeyword.Items.Select(h => h.HostName).ToArray());
    }

    [Fact]
    public void PrtgMirrorStatus_包含IpExcludeCount且無Conflicts清單()
    {
        var store = _backend.PrtgStore();
        store.UpsertIpExclude(new PrtgIpExcludeRow { Ip = "10.0.0.1", CreatedAt = DateTime.Now });
        store.UpsertIpExclude(new PrtgIpExcludeRow { Ip = "10.0.0.2", CreatedAt = DateTime.Now });

        var res = _scope.GetPrtgMirrorStatus();

        Assert.True(res.Success);
        Assert.NotNull(res.Data);
        Assert.Equal(2, res.Data.IpExcludeCount);
    }

    [Fact]
    public void 人工對應清單_同IP略過台數正確計算()
    {
        var store = _backend.PrtgStore();
        var hostStore = new HostStore(_backend.Blob("hosts"));

        var sharedIp = "192.168.10.1";
        var dev1 = new PrtgDeviceRow { Objid = 4001, Name = "dev-shared-1", Ip = sharedIp };
        var dev2 = new PrtgDeviceRow { Objid = 4002, Name = "dev-shared-2", Ip = sharedIp };
        var dev3 = new PrtgDeviceRow { Objid = 4003, Name = "dev-shared-3", Ip = sharedIp };

        var singleIp = "192.168.10.2";
        var devSingle = new PrtgDeviceRow { Objid = 4004, Name = "dev-single", Ip = singleIp };

        store.UpsertDevices(new[] { dev1, dev2, dev3, devSingle }, DateTime.Now);

        var host1 = new WebHost { HostId = 301, HostName = "srv-1", IpAddress = sharedIp, Active = true };
        var host2 = new WebHost { HostId = 302, HostName = "srv-2", IpAddress = singleIp, Active = true };
        hostStore.Upsert(host1);
        hostStore.Upsert(host2);

        store.UpsertManualMap(new PrtgManualMapRow { DeviceObjid = 4001, HostId = 301, CreatedAt = DateTime.Now });
        store.UpsertManualMap(new PrtgManualMapRow { DeviceObjid = 4004, HostId = 302, CreatedAt = DateTime.Now });

        var res = _controller.GetPrtgManualMaps();
        Assert.True(res.Success);
        Assert.NotNull(res.Data);

        var mapShared = res.Data.FirstOrDefault(m => m.DeviceObjid == 4001);
        var mapSingle = res.Data.FirstOrDefault(m => m.DeviceObjid == 4004);

        Assert.NotNull(mapShared);
        Assert.Equal(2, mapShared!.SameIpSkippedCount);

        Assert.NotNull(mapSingle);
        Assert.Equal(0, mapSingle!.SameIpSkippedCount);
    }

    [Fact]
    public void 人工對應清單_device無IP時SameIpSkippedCount為0()
    {
        var store = _backend.PrtgStore();
        var hostStore = new HostStore(_backend.Blob("hosts"));

        var devNoIp = new PrtgDeviceRow { Objid = 4010, Name = "dev-no-ip", Ip = null };
        store.UpsertDevices(new[] { devNoIp }, DateTime.Now);

        var host = new WebHost { HostId = 310, HostName = "srv-no-ip", Active = true };
        hostStore.Upsert(host);

        store.UpsertManualMap(new PrtgManualMapRow { DeviceObjid = 4010, HostId = 310, CreatedAt = DateTime.Now });

        var res = _controller.GetPrtgManualMaps();
        Assert.True(res.Success);
        Assert.NotNull(res.Data);

        var mapItem = res.Data.FirstOrDefault(m => m.DeviceObjid == 4010);
        Assert.NotNull(mapItem);
        Assert.Equal(0, mapItem!.SameIpSkippedCount);
    }

    /// <summary>
    /// 同 IP 上另一台 device 若也有人工對應，它走的是人工分支、不是被略過——
    /// 直接用「同 IP 台數 − 1」會讓兩列都顯示「另有 1 台已略過」，使用者會去找一台不存在的裝置。
    /// </summary>
    [Fact]
    public void 人工對應清單_同IP兩台皆人工對應時略過台數各為0()
    {
        EnsureGuardHost();
        var store = _backend.PrtgStore();
        const string sharedIp = "10.9.9.9";
        store.UpsertDevices(new[]
        {
            new PrtgDeviceRow { Objid = 5001, Name = "dev-a", Ip = sharedIp },
            new PrtgDeviceRow { Objid = 5002, Name = "dev-b", Ip = sharedIp },
            new PrtgDeviceRow { Objid = 5003, Name = "dev-c", Ip = sharedIp }
        }, DateTime.Now);
        store.UpsertManualMap(new PrtgManualMapRow { DeviceObjid = 5001, HostId = 401, CreatedAt = DateTime.Now });
        store.UpsertManualMap(new PrtgManualMapRow { DeviceObjid = 5002, HostId = 402, CreatedAt = DateTime.Now });

        var res = _controller.GetPrtgManualMaps();
        Assert.True(res.Success);
        var a = res.Data!.Single(m => m.DeviceObjid == 5001);
        var bRow = res.Data!.Single(m => m.DeviceObjid == 5002);
        // 三台裡兩台人工對應，真正被略過的只有 dev-c 一台
        Assert.Equal(1, a.SameIpSkippedCount);
        Assert.Equal(1, bRow.SameIpSkippedCount);
    }

    /// <summary>
    /// 排除清單的刪除要走**真實的 API 動線**（docs/PRTG-SPEC.md §4b）。
    /// store 層的相容退路測試會綠，但使用者按的是這顆端點——正規化語意收緊後，
    /// 端點若先正規化再擋 null，舊的非 IP 排除列就永遠刪不掉，而 store 測試看不出來。
    /// </summary>
    [Fact]
    public void 刪除端點_非IP字串不會被當成驗證錯誤擋下()
    {
        EnsureGuardHost();
        // 正規化語意收緊為「只有合法 IP 才回值」之後，舊資料裡的非 IP 排除列
        // （早期 Upsert 不驗證內容時存進去的）正規化會回 null。端點若先正規化再擋 null，
        // 那些列就永遠刪不掉，而 store 層的相容測試照樣全綠——這條守的是端點這一段。
        // 現行寫入路徑已不接受非 IP，所以這裡驗的是「請求能走到 store」而非刪除筆數。
        var res = _controller.DeletePrtgIpExclude("prtg-old-name", _backend.Blob(EfPrtgStore.ScopeRevisionBlobKey).ReadVersion());

        Assert.True(res.Success);
        Assert.False(res.Data!.Deleted);   // 這個測試庫裡沒有那筆，重點是沒有擲驗證例外
    }

    [Fact]
    public void 刪除端點_空白仍然被擋下()
    {
        EnsureGuardHost();
        Assert.Throws<DomainException>(() => _controller.DeletePrtgIpExclude("   ", _backend.Blob(EfPrtgStore.ScopeRevisionBlobKey).ReadVersion()));
    }

    /// <summary>合法 IP 帶 port 也要刪得掉（清單存的是正規化後的值）。</summary>
    [Fact]
    public void 刪除端點_帶port的IP可以刪掉已正規化的列()
    {
        EnsureGuardHost();
        var store = _backend.PrtgStore();
        store.UpsertIpExclude(new PrtgIpExcludeRow { Ip = "10.8.8.9", CreatedBy = "admin", CreatedAt = DateTime.Now });

        var res = _controller.DeletePrtgIpExclude("10.8.8.9:8080", _backend.Blob(EfPrtgStore.ScopeRevisionBlobKey).ReadVersion());

        Assert.True(res.Data!.Deleted);
        Assert.DoesNotContain(store.GetIpExcludes(), e => e.Ip == "10.8.8.9");
    }

    /// <summary>
    /// 「同步結構與對應」被互斥擋下時語意是狀態衝突（409），不是輸入錯誤（400）——
    /// 呼叫端要分得出「你送錯了」與「現在不行，等一下再試」（docs/PRTG-SPEC.md §5a）。
    /// </summary>
    [Fact]
    public void 同步端點_取數執行中回衝突而非驗證錯誤()
    {
        var settingsStore = new SystemSettingsStore(_backend.Blob("system_settings"));
        settingsStore.Update(s =>
        {
            s.PrtgEnabled = true;
            s.PrtgUrl = "https://prtg.example";
            s.PrtgAuthMode = PrtgAuthModes.Token;
            s.PrtgApiTokenEnc = CryptoHelper.Encrypt("token");
        });

        var schedulerState = new SchedulerRunState();
        Assert.True(schedulerState.TryBeginRun("manual:tester", out _));

        var syncService = new PrtgStructureSyncService(
            settingsStore, _backend, new PrtgStructureSyncRunState(), schedulerState,
            new HostStore(_backend.Blob("hosts")),
            new PrtgStructureSyncStatusStore(_backend.Blob(PrtgStructureSyncStatusStore.BlobKey)),
            new PrtgBackfillRunState(), new FakeSentinelStore(), new DataVersionStamp(), new LogForesight.Core.Service.PrtgAddressResolver());

        var controller = PrtgControllerFactory.BackfillAdmin(_backend, _audit, structureSync: syncService);

        var ex = Assert.Throws<DomainException>(() => controller.StartPrtgStructureSync());
        Assert.Equal(ApiErrorCodes.Conflict, ex.Code);
        Assert.Contains("取數執行進行中", ex.Message);
    }

    private PrtgHostMappingAdminController BuildControllerWithInactiveAndMergedHosts()
    {
        var alive = _hosts.Upsert(new WebHost { HostName = "alive", Active = true });
        _hosts.Upsert(new WebHost { HostName = "disabled", Active = false });
        _hosts.Upsert(new WebHost { HostName = "merged", Active = false, MergedInto = alive.HostId });
        return PrtgControllerFactory.HostMapping(_backend, _audit, _hosts);
    }

    [Fact]
    public void 全站PRTG管理端點_持有ViewAll即使有停用與合併主機仍可操作()
    {
        var controller = BuildControllerWithInactiveAndMergedHosts();
        var res = controller.GetPrtgManualMaps();
        Assert.True(res.Success);
    }

    [Fact]
    public void 全站PRTG管理端點_無ViewAll回Forbidden()
    {
        var user = FakeCurrentUser.WithCapabilities(Capability.Maintain);
        var controller = BuildControllerWithInactiveAndMergedHosts();
        ViewAllGuard.AssertForbidden(controller, nameof(controller.GetPrtgManualMaps), user);
    }

    [Fact]
    public void 全站PRTG管理端點_serverAdmin無ViewAll回Forbidden()
    {
        var user = FakeCurrentUser.ServerAdmin();
        var controller = BuildControllerWithInactiveAndMergedHosts();
        ViewAllGuard.AssertForbidden(controller, nameof(controller.GetPrtgManualMaps), user);
    }

    // ── 裝置目前對到哪台（指派前的畫面與稽核共用）──────────────────────────────

    private WebHost SeedAssignments()
    {
        var store = _backend.PrtgStore();
        var manual = _hosts.Upsert(new WebHost { HostName = "srv-manual", IpAddress = "10.80.0.1", Active = true });
        _hosts.Upsert(new WebHost { HostName = "srv-auto", IpAddress = "10.80.0.2", Active = true });
        _hosts.Upsert(new WebHost { HostName = "srv-share-1", IpAddress = "10.80.0.3", Active = true });
        _hosts.Upsert(new WebHost { HostName = "srv-share-2", IpAddress = "10.80.0.3", Active = true });
        store.UpsertDevices(new PrtgDeviceRow[]
        {
            new() { Objid = 8001, Name = "dev-manual", Ip = "10.80.0.1" },
            new() { Objid = 8002, Name = "dev-auto", Ip = "10.80.0.2" },
            new() { Objid = 8012, Name = "dev-auto-sibling", Ip = "10.80.0.2" },
            new() { Objid = 8003, Name = "dev-conflict", Ip = "10.80.0.3" },
            new() { Objid = 8004, Name = "dev-none", Ip = "10.80.0.9" }
        }, DateTime.Now);
        store.UpsertManualMap(new() { DeviceObjid = 8001, HostId = manual.HostId, CreatedAt = DateTime.Now });
        new PrtgHostMapper(store, _hosts, new NoOpRunConsole(), new PrtgAddressResolver()).MapForDate(DateTime.Today);
        return manual;
    }

    private PrtgDeviceSearchItemDto Found(long objid) =>
        _controller.SearchPrtgDevices("dev-").Data!.Items.Single(i => i.Objid == objid);

    [Theory]
    [InlineData(8001, "manual", "srv-manual", 0)]
    [InlineData(8002, "auto", "srv-auto", 0)]
    [InlineData(8003, "conflict", null, 2)]
    [InlineData(8004, "none", null, 0)]
    public void 裝置搜尋_帶出目前對到的主機與來源(long objid, string source, string? hostName, int shared)
    {
        SeedAssignments();

        var current = Found(objid).Current;

        Assert.Equal((source, hostName, shared), (current.Source, current.HostName, current.SharedHostCount));
        Assert.Equal(hostName == null, current.HostId == null);
    }

    [Fact]
    public void 裝置搜尋_人工指定的主機已停用時不算目前的對應()
    {
        var manual = SeedAssignments();
        manual.Active = false;
        _hosts.Upsert(manual);
        Remap();

        var current = Found(8001).Current;

        Assert.Equal(("none", (string?)null), (current.Source, current.HostName));
    }

    [Fact]
    public void 裝置搜尋_附上同IP其他裝置目前的對應()
    {
        SeedAssignments();

        var other = Assert.Single(Found(8002).SameIp);

        Assert.Equal((8012L, "dev-auto-sibling", "auto", "srv-auto"), (other.Objid, other.Name, other.Current.Source, other.Current.HostName));
        Assert.Empty(Found(8004).SameIp);
    }

    [Fact]
    public void 衝突清單_沒有原對應的裝置不多帶欄位()
    {
        SeedAssignments();

        var item = Assert.Single(_controller.GetPrtgHostMap("conflict").Data!.Items);

        Assert.Null(item.Current);
        Assert.Null(item.SameIp);
    }

    [Fact]
    public void 指派_批次_移除的稽核都帶原主機()
    {
        var manual = SeedAssignments();
        var auto = _hosts.GetAll().Single(h => h.HostName == "srv-auto");
        var target = _hosts.Upsert(new WebHost { HostName = "srv-target", IpAddress = "10.80.0.100", Active = true });
        long Revision() => _backend.Blob(EfPrtgStore.ScopeRevisionBlobKey).ReadVersion();
        (long?, string?) Previous(string action, long objid)
        {
            using var detail = System.Text.Json.JsonDocument.Parse(
                _audit.Entries.Last(e => e.Action == action && e.TargetId == objid.ToString()).DetailJson!);
            var root = detail.RootElement;
            return (root.GetProperty("PreviousHostId").GetInt64(), root.GetProperty("PreviousHostName").GetString());
        }

        _controller.SetPrtgManualMapBatch(new() { DeviceObjids = new() { 8001, 8002 }, HostId = target.HostId, ExpectedScopeRevision = Revision() });
        Assert.Equal((manual.HostId, "srv-manual"), Previous(AuditActions.PrtgManualMapSet, 8001));
        Assert.Equal((auto.HostId, "srv-auto"), Previous(AuditActions.PrtgManualMapSet, 8002));

        _controller.SetPrtgManualMap(new() { DeviceObjid = 8001, HostId = auto.HostId, ExpectedScopeRevision = Revision() });
        Assert.Equal((target.HostId, "srv-target"), Previous(AuditActions.PrtgManualMapSet, 8001));

        _controller.DeletePrtgManualMap(8001, Revision());
        Assert.Equal((auto.HostId, "srv-auto"), Previous(AuditActions.PrtgManualMapDelete, 8001));
    }

    private void Remap() =>
        new PrtgHostMapper(_backend.PrtgStore(), _hosts, new NoOpRunConsole(), new PrtgAddressResolver()).MapForDate(DateTime.Today);

    [Fact]
    public void 衝突清單_同IP有自動對應的裝置時帶出它與主機()
    {
        _hosts.Upsert(new WebHost { HostName = "dup.a.local", IpAddress = "10.81.0.11", Active = true });
        _hosts.Upsert(new WebHost { HostName = "dup.b.local", IpAddress = "10.81.0.12", Active = true });
        _hosts.Upsert(new WebHost { HostName = "srv-one", IpAddress = "10.81.0.13", Active = true });
        _backend.PrtgStore().UpsertDevices(new PrtgDeviceRow[]
        {
            new() { Objid = 8101, Name = "PING (dup)", Ip = "10.81.0.1" },
            new() { Objid = 8102, Name = "SNMP (srv-one)", Ip = "10.81.0.1" }
        }, DateTime.Now);
        Remap();

        var item = Assert.Single(_controller.GetPrtgHostMap("conflict").Data!.Items);

        var other = Assert.Single(item.SameIp!);
        Assert.Equal((8102L, "auto", "srv-one"), (other.Objid, other.Current.Source, other.Current.HostName));
        Assert.Null(item.Current);
    }

    [Fact]
    public void 衝突清單_已人工指定但最近一次對應仍是衝突時帶出目前對應()
    {
        SeedAssignments();
        var target = _hosts.GetAll().Single(h => h.HostName == "srv-share-2");
        _backend.PrtgStore().UpsertManualMap(new() { DeviceObjid = 8003, HostId = target.HostId, CreatedAt = DateTime.Now });

        var item = Assert.Single(_controller.GetPrtgHostMap("conflict").Data!.Items);

        Assert.Equal(("manual", "srv-share-2"), (item.Current!.Source, item.Current.HostName));
    }

    [Fact]
    public void 靠名稱對到主機的裝置_兩個回應都帶出_指派到那台主機後它確實停止對應()
    {
        var one = _hosts.Upsert(new WebHost { HostName = "srv-one", IpAddress = "10.82.0.1", Active = true });
        _hosts.Upsert(new WebHost { HostName = "srv-two", IpAddress = "10.82.0.1", Active = true });
        _backend.PrtgStore().UpsertDevices(new PrtgDeviceRow[]
        {
            new() { Objid = 8101, Name = "dev-shared", Ip = "10.82.0.1" },
            new() { Objid = 8102, Name = "SNMP (srv-one)", Ip = "10.82.0.9" }
        }, DateTime.Now);
        Remap();

        var page = _controller.GetPrtgHostMap("conflict").Data!;
        var search = _controller.SearchPrtgDevices("dev-").Data!;
        foreach (var list in new[] { page.NameMatched, search.NameMatched })
        {
            var named = Assert.Single(list!);
            Assert.Equal((8102L, one.HostId), (named.Objid, named.Current.HostId));
        }

        _controller.SetPrtgManualMap(new()
        {
            DeviceObjid = 8101, HostId = one.HostId,
            ExpectedScopeRevision = _backend.Blob(EfPrtgStore.ScopeRevisionBlobKey).ReadVersion()
        });
        Remap();

        Assert.Equal(PrtgMapStatus.Unmatched,
            _backend.PrtgStore().GetLatestHostMapWithDate(1).Rows.Single(r => r.DeviceObjid == 8102).MapStatus);
    }

    private sealed class RecordingResolver : IPrtgAddressResolver
    {
        public List<string> Names { get; } = new();
        public string? Resolve(string? value)
        {
            var ip = PrtgHostMapper.NormalizeIp(value);
            if (ip == null && value != null) Names.Add(value);
            return ip;
        }
    }

    [Fact]
    public void 搜尋與衝突清單_不解析沒有對到主機的其他裝置()
    {
        SeedAssignments();
        _backend.PrtgStore().UpsertDevices(Enumerable.Range(1, 40)
            .Select(i => new PrtgDeviceRow { Objid = 8200 + i, Name = $"named-{i:00}", Ip = $"nodns-{i:00}" })
            .ToArray(), DateTime.Now);
        var resolver = new RecordingResolver();
        var controller = PrtgControllerFactory.HostMapping(_backend, _audit, _hosts, resolver: resolver);

        controller.GetPrtgHostMap("conflict");
        Assert.Empty(resolver.Names);

        // 被查的裝置自己要解析才知道同 IP 有誰，其他沒對到主機的不必
        var found = controller.SearchPrtgDevices("named-").Data!.Items;
        Assert.Equal(found.Select(d => d.Ip!).OrderBy(x => x), resolver.Names.OrderBy(x => x));
    }
}
