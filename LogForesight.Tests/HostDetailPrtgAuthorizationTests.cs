using LogForesight.Core.Models;
using LogForesight.Core.Persistence.Sql;
using LogForesight.Core.Service;
using LogForesight.Web.Controllers.Api;
using LogForesight.Web.Models;
using LogForesight.Web.Services;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// PRTG 第 4 輪體檢抓到的授權缺口：<c>GET /api/host-detail/{id}/prtg</c> 原本不做可見性檢查，
/// 任何登入者都能用任意 hostId 列出別人主機的 PRTG device 與 sensor。
/// 同 controller 的另外兩個端點是在 RecordDetailQueryService 內做 EnsureVisible，
/// 這支不經 service，必須在 controller 自己檢查——本測試釘住這一條。
/// </summary>
public class HostDetailPrtgAuthorizationTests : IDisposable
{
    private readonly EfSqliteFixture _fx = new();

    public void Dispose() { _fx.Dispose(); GC.SuppressFinalize(this); }

    /// <summary>只放行指定主機的可見性替身；其餘成員本測試用不到</summary>
    private sealed class OnlyVisible : IVisibilityService
    {
        private readonly long _visibleHostId;
        private readonly string? _ipAddress;
        private readonly bool _caseGrantOnly;
        public OnlyVisible(long visibleHostId, string? ipAddress = null, bool caseGrantOnly = false)
        {
            _visibleHostId = visibleHostId;
            _ipAddress = ipAddress;
            _caseGrantOnly = caseGrantOnly;
        }

        public void EnsureVisible(long hostId)
        {
            if (hostId != _visibleHostId)
                throw DomainException.NotFound("找不到這台主機，或您沒有檢視權限。");
        }

        public IReadOnlySet<long> GetVisibleHostIds() => new HashSet<long> { _visibleHostId };
        public IReadOnlySet<long> GetOwnedHostIdsFor(long userId) => throw new NotSupportedException("測試未使用此方法");
        public IReadOnlySet<long> GetGroupVisibleHostIdsFor(long userId) => throw new NotSupportedException("測試未使用此方法");
        public List<WebHost> GetVisibleHosts() => new() { new WebHost { HostId = _visibleHostId, IpAddress = _ipAddress } };
        public IReadOnlyList<string> GetCaseGrantHostNames() => throw new NotSupportedException("測試未使用此方法");
        public bool IsCaseGrantOnly(long hostId) => _caseGrantOnly && hostId == _visibleHostId;
        public IReadOnlySet<string>? GetIssueKeyRestriction(long hostId) => null;
        public IReadOnlySet<long> GetVisibleHostIdsFor(long userId) => GetVisibleHostIds();
    }

    private HostDetailController CreateController(long visibleHostId, string? ipAddress = null, bool caseGrantOnly = false)
    {
        var store = new EfPrtgStore(_fx.NewContext);
        var assessment = new PrtgValueAssessment(store, new Dictionary<string, PrtgValueSemantic>());
        return new(null!, new HostPrtgDetailService(store, new OnlyVisible(visibleHostId, ipAddress, caseGrantOnly), assessment, new FakeRuleStore(), FakeCurrentUser.WithCapabilities()));
    }

    [Fact]
    public void 不可見的主機_查詢PRTG對應擲NotFound()
    {
        var controller = CreateController(visibleHostId: 10);

        var ex = Assert.Throws<DomainException>(() => controller.Prtg(999));
        Assert.Equal(ApiErrorCodes.NotFound, ex.Code);
    }

    [Fact]
    public void 僅有案件授與的主機_查詢PRTG對應擲Forbidden()
    {
        var controller = CreateController(visibleHostId: 10, caseGrantOnly: true);

        var ex = Assert.Throws<DomainException>(() => controller.Prtg(10));

        Assert.Equal(ApiErrorCodes.Forbidden, ex.Code);
    }

    [Fact]
    public void 一般可見主機_查詢PRTG對應仍回傳裝置與感測器()
    {
        var now = DateTime.UtcNow;
        using (var ctx = _fx.NewContext())
        {
            ctx.PrtgDevices.Add(new PrtgDeviceRow
            {
                Objid = 1001, Name = "SW-A", Ip = "10.0.0.1", SyncedAt = now, CreatedAt = now
            });
            ctx.PrtgSensors.Add(new PrtgSensorRow
            {
                Objid = 2001, DeviceObjid = 1001, Name = "Ping", SensorType = "ping",
                Category = "network", Paused = false, SyncedAt = now, CreatedAt = now
            });
            ctx.PrtgHostMaps.Add(new PrtgHostMapRow
            {
                MapDate = DateTime.Today, DeviceObjid = 1001, Ip = "10.0.0.1", HostId = 10,
                HostName = "SRV-10", MapStatus = PrtgMapStatus.Ok, CreatedAt = now
            });
            ctx.SaveChanges();
        }

        var response = CreateController(visibleHostId: 10).Prtg(10);

        var device = Assert.Single(response.Data!.Devices);
        Assert.Equal(1001, device.DeviceObjid);
        var sensor = Assert.Single(device.Sensors);
        Assert.Equal(2001, sensor.Objid);
        Assert.Equal("Ping", sensor.Name);
    }

    [Fact]
    public void 可見的主機_無對應資料時回空物件不擲例外()
    {
        var controller = CreateController(visibleHostId: 10);

        var response = controller.Prtg(10);

        Assert.NotNull(response.Data);
        Assert.Empty(response.Data!.Devices);
    }

    [Fact]
    public void 主機IP在排除清單內_鏡像無對應列時仍回報IpExcluded為true()
    {
        var excludedIp = "192.168.1.100";
        var store = new EfPrtgStore(_fx.NewContext);
        store.UpsertIpExclude(new PrtgIpExcludeRow { Ip = excludedIp, CreatedAt = DateTime.Now });

        var controller = CreateController(visibleHostId: 10, ipAddress: excludedIp);

        var response = controller.Prtg(10);

        Assert.NotNull(response.Data);
        Assert.True(response.Data!.IpExcluded);
        Assert.Equal(excludedIp, response.Data.ExcludedIp);
        Assert.Empty(response.Data.Devices);
    }
}
