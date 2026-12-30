using LogForesight.Core.Models;
using LogForesight.Core.Persistence;
using LogForesight.Core.Persistence.Sql;
using LogForesight.Core.Service;
using LogForesight.Web.Models.Dto;

namespace LogForesight.Web.Services;

/// <summary>
/// 「裝置目前對到哪台」：人工對應（主機仍啟用才算）優先，其次最近一次對應。
/// 建立時把對應與主機讀一次，之後逐裝置查；裝置鏡像只有問到同 IP 時才需要。指派前的畫面與稽核的「原主機」共用。
/// </summary>
public sealed class PrtgCurrentAssignments
{
    public const string Manual = "manual";
    public const string Auto = "auto";
    public const string Conflict = "conflict";
    public const string None = "none";

    private readonly Dictionary<long, PrtgManualMapRow> _manual;
    private readonly ILookup<long, PrtgHostMapRow> _latest;
    private readonly Dictionary<long, WebHost> _hosts;
    private readonly Dictionary<string, List<WebHost>> _hostsByIp;
    private readonly EfPrtgStore _store;
    private List<PrtgDeviceRow>? _devices;
    private readonly IPrtgAddressResolver _resolver;
    private ILookup<string, PrtgDeviceRow>? _devicesByIp;

    public PrtgCurrentAssignments(EfPrtgStore store, IHostStore hosts, IPrtgAddressResolver resolver,
        List<PrtgDeviceRow>? devices = null)
    {
        _manual = store.GetManualMaps().ToDictionary(m => m.DeviceObjid);
        _latest = store.GetLatestHostMapWithDate(PrtgHostMapLookup.LatestLookbackDays).Rows.ToLookup(r => r.DeviceObjid);
        _hosts = hosts.GetAll().ToDictionary(h => h.HostId);
        _hostsByIp = PrtgHostMapper.BuildActiveHostIpLookup(hosts, resolver);
        _store = store;
        _devices = devices;
        _resolver = resolver;
    }

    public PrtgCurrentAssignmentDto Of(long deviceObjid)
    {
        if (_manual.TryGetValue(deviceObjid, out var manual) &&
            _hosts.TryGetValue(manual.HostId, out var target) && target.Active && target.MergedInto == null)
            return new() { Source = Manual, HostId = target.HostId, HostName = target.HostName };

        var row = _latest[deviceObjid].FirstOrDefault();
        if (row == null) return new() { Source = None };
        if (string.Equals(row.MapStatus, PrtgMapStatus.Conflict, StringComparison.OrdinalIgnoreCase))
        {
            // 衝突列可能帶著主機編號（最小的那台），但資料沒有歸到任何一台
            var ip = _resolver.Resolve(row.Ip);
            var shared = ip != null && _hostsByIp.TryGetValue(ip, out var list) ? list.Count : 0;
            return new() { Source = Conflict, SharedHostCount = shared };
        }

        // 人工指定的那筆已移除、今天還沒重新對應時，最近一次對應仍是那台：資料確實歸在那裡
        return string.Equals(row.MapStatus, PrtgMapStatus.Ok, StringComparison.OrdinalIgnoreCase) && row.HostId is { } id
            ? new() { Source = Auto, HostId = id, HostName = _hosts.TryGetValue(id, out var host) ? host.HostName : row.HostName }
            : new() { Source = None };
    }

    /// <summary>同 IP 的其他裝置與它們目前的對應（沒有可解析 IP 的裝置回空清單）</summary>
    public List<PrtgSameIpAssignmentDto> SameIp(long deviceObjid)
    {
        _devices ??= _store.GetAllDevices();
        var self = _devices.FirstOrDefault(d => d.Objid == deviceObjid);
        var ip = self == null ? null : _resolver.Resolve(self.Ip);
        if (ip == null) return new();
        _devicesByIp ??= _devices.Select(d => (Device: d, Ip: _resolver.Resolve(d.Ip)))
            .Where(x => x.Ip != null).ToLookup(x => x.Ip!, x => x.Device, StringComparer.OrdinalIgnoreCase);
        return _devicesByIp[ip].Where(d => d.Objid != deviceObjid)
            .Select(d => new PrtgSameIpAssignmentDto { Objid = d.Objid, Name = d.Name, Current = Of(d.Objid) })
            .ToList();
    }
}
