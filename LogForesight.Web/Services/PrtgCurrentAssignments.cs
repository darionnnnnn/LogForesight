using LogForesight.Core.Models;
using LogForesight.Core.Persistence;
using LogForesight.Core.Persistence.Sql;
using LogForesight.Core.Service;
using LogForesight.Web.Models.Dto;

namespace LogForesight.Web.Services;

/// <summary>
/// 「裝置目前對到哪台」：人工對應（主機仍啟用才算）優先，其次最近一次對應。
/// 建立時把對應與主機讀一次，之後逐裝置查。指派前的畫面與稽核的「原主機」共用。
/// <para>位址解析可能是逐台等逾時的 DNS，所以只在答案用得到時才解析：衝突列要數共用主機、同 IP 要比對對得到主機的裝置。</para>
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
    private readonly IHostStore _hostStore;
    private Dictionary<string, List<WebHost>>? _hostsByIp;
    private readonly EfPrtgStore _store;
    private IReadOnlyCollection<PrtgDeviceRow>? _devices;
    private readonly IPrtgAddressResolver _resolver;
    /// <summary>逾時不進解析器的快取，同一次請求內自己記住，同一個名稱只等一次</summary>
    private readonly Dictionary<string, string?> _resolved = new(StringComparer.OrdinalIgnoreCase);

    public PrtgCurrentAssignments(EfPrtgStore store, IHostStore hosts, IPrtgAddressResolver resolver,
        IReadOnlyCollection<PrtgDeviceRow>? devices = null)
    {
        _manual = store.GetManualMaps().ToDictionary(m => m.DeviceObjid);
        _latest = store.GetLatestHostMapWithDate(PrtgHostMapLookup.LatestLookbackDays).Rows.ToLookup(r => r.DeviceObjid);
        _hosts = hosts.GetAll().ToDictionary(h => h.HostId);
        _hostStore = hosts;
        _store = store;
        _devices = devices;
        _resolver = resolver;
    }

    private IReadOnlyCollection<PrtgDeviceRow> Devices => _devices ??= _store.GetAllDevices();

    private string? Resolve(string? value)
    {
        if (value == null) return null;
        if (!_resolved.TryGetValue(value, out var ip)) _resolved[value] = ip = _resolver.Resolve(value);
        return ip;
    }

    public PrtgCurrentAssignmentDto Of(long deviceObjid)
    {
        if (Mapped(deviceObjid) is { } mapped) return mapped;

        var row = _latest[deviceObjid].FirstOrDefault();
        if (row == null || !string.Equals(row.MapStatus, PrtgMapStatus.Conflict, StringComparison.OrdinalIgnoreCase))
            return new() { Source = None };

        // 衝突列可能帶著主機編號（最小的那台），但資料沒有歸到任何一台
        _hostsByIp ??= PrtgHostMapper.BuildActiveHostIpLookup(_hostStore, _resolver);
        var ip = Resolve(row.Ip);
        var shared = ip != null && _hostsByIp.TryGetValue(ip, out var list) ? list.Count : 0;
        return new() { Source = Conflict, SharedHostCount = shared };
    }

    /// <summary>裝置的資料目前歸到某台主機時回該對應，否則 null（不解析任何位址）</summary>
    public PrtgCurrentAssignmentDto? Mapped(long deviceObjid)
    {
        if (_manual.TryGetValue(deviceObjid, out var manual) &&
            _hosts.TryGetValue(manual.HostId, out var target) && target.Active && target.MergedInto == null)
            return new() { Source = Manual, HostId = target.HostId, HostName = target.HostName };

        // 人工指定的那筆已移除、今天還沒重新對應時，最近一次對應仍是那台：資料確實歸在那裡
        var row = _latest[deviceObjid].FirstOrDefault();
        return row != null && string.Equals(row.MapStatus, PrtgMapStatus.Ok, StringComparison.OrdinalIgnoreCase) && row.HostId is { } id
            ? new() { Source = Auto, HostId = id, HostName = _hosts.TryGetValue(id, out var host) ? host.HostName : row.HostName }
            : null;
    }

    /// <summary>同 IP、目前對得到主機的其他裝置（裝置沒有可解析 IP 時回空清單）</summary>
    public List<PrtgSameIpAssignmentDto> SameIp(long deviceObjid)
    {
        var self = Devices.FirstOrDefault(d => d.Objid == deviceObjid);
        var ip = self == null ? null : Resolve(self.Ip);
        if (ip == null) return new();
        return Devices.Where(d => d.Objid != deviceObjid)
            .Select(d => (Device: d, Current: Mapped(d.Objid)))
            .Where(x => x.Current != null && string.Equals(Resolve(x.Device.Ip), ip, StringComparison.OrdinalIgnoreCase))
            .Select(x => new PrtgSameIpAssignmentDto { Objid = x.Device.Objid, Name = x.Device.Name, Current = x.Current! })
            .ToList();
    }

    /// <summary>
    /// 靠名稱比對對到主機的裝置。名稱退路只補沒有任何對應裝置的主機（PRTG-SPEC §4），
    /// 所以那台主機一有人工指定的裝置，這些就停止對應——即使它們的 IP 與被指派的裝置無關。沒有時回 null。
    /// </summary>
    public List<PrtgSameIpAssignmentDto>? NameMatched()
    {
        var objids = _latest.SelectMany(g => g)
            .Where(r => r.Note == PrtgHostMapper.NoteHostnameOk)
            .Select(r => r.DeviceObjid)
            .ToHashSet();
        if (objids.Count == 0) return null;
        var list = Devices.Where(d => objids.Contains(d.Objid))
            .Select(d => (Device: d, Current: Mapped(d.Objid)))
            .Where(x => x.Current?.Source == Auto)
            .Select(x => new PrtgSameIpAssignmentDto { Objid = x.Device.Objid, Name = x.Device.Name, Current = x.Current! })
            .OrderBy(x => x.Objid)
            .ToList();
        return list.Count > 0 ? list : null;
    }
}
