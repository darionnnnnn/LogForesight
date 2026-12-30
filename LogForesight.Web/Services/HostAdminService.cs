using LogForesight.Core.Models;
using LogForesight.Core.Persistence;
using LogForesight.Core.Persistence.Sql;
using LogForesight.Core.Service;
using LogForesight.Web.Auth;
using LogForesight.Web.Models;
using LogForesight.Web.Models.Dto;

namespace LogForesight.Web.Services;

/// <summary>與 hosts.js 既有的狀態 chip 值一一對應——後端篩選語意搬過來，前端不用改 chip 定義</summary>
public class HostSearchRequest
{
    public string? Query { get; set; }

    /// <summary>空字串=全部；local | netiq | pending | conflict | silent | ungrouped | inactive</summary>
    public string Status { get; set; } = "";

    public string? Sentinel { get; set; }
    public List<long>? GroupIds { get; set; }

    /// <summary>空白＝全部；'windows' | 'linux'（docs/LINUX-RULES.md）</summary>
    public string? Os { get; set; }

    /// <summary>空白＝全部；'mapped' | 'conflict' | 'unmatched'</summary>
    public string? PrtgMap { get; set; }

    /// <summary>name | source | ip | os | roleDesc | lastReport</summary>
    public string Sort { get; set; } = "name";

    /// <summary>asc | desc</summary>
    public string Dir { get; set; } = "asc";

    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 50;
}

/// <summary>主機維護（docs/WEB-SPEC.md §9.8 主機頁）</summary>
public class HostAdminService
{
    private readonly IHostStore _hosts;
    private readonly IHostGroupStore _hostGroups;
    private readonly IUserStore _users;
    private readonly INetiqServerCatalog _servers;
    private readonly INetiqHostService _netiqHosts;
    private readonly IAuditService _audit;
    private readonly IUserDisplayNameService _userDisplayNames;
    private readonly EfPrtgStore _prtgStore;
    private readonly ISystemSettingsStore _settings;

    /// <summary>未回報定義與儀表板「未回報主機」計數卡同一套規則（§5.4 D-4），兩邊數字才不會對不上</summary>
    private static readonly TimeSpan SilentCutoff = TimeSpan.FromDays(2);

    /// <summary>
    /// 新主機豁免無回報告警的寬限期（docs/archive/HISTORY.md 定案 9）：一個批次週期
    /// （批次通常每天跑一次）。剛匯入的主機在第一次批次跑完前 LastReportAt 必為空，
    /// 沒有寬限期的話一次匯入一批就會立刻在儀表板與這裡的「未回報」篩選觸發告警洪水。
    /// public 讓 DashboardService 引用同一個值——兩邊都用這個定義,不是各自寫一份數字。
    /// </summary>
    public static readonly TimeSpan NewHostGracePeriod = TimeSpan.FromHours(24);

    /// <summary>PRTG 結構鏡像超過這個時間沒同步，提示就標為可能過時</summary>
    private static readonly TimeSpan PrtgHintStaleAfter = TimeSpan.FromDays(2);

    /// <summary>
    /// 「未回報」全站唯一判定（主機頁 silent 篩選與儀表板計數卡共用）：
    /// 啟用中、沒有併入別台的主機，從未回報者建立超過 <see cref="NewHostGracePeriod"/>、
    /// 回報過者最後回報超過 <see cref="SilentCutoff"/>。
    /// </summary>
    public static bool IsSilent(WebHost h, DateTime now) =>
        h.Active && h.MergedInto == null && (h.LastReportAt == null
            ? now - h.CreatedAt > NewHostGracePeriod
            : now - h.LastReportAt.Value > SilentCutoff);

    /// <summary>
    /// 對 <paramref name="hosts"/> 中未回報的主機計算 PRTG 現況提示（主機頁與儀表板共用的唯一一份）。
    /// 呼叫端負責先確認 PRTG 已啟用。回傳的 Hints 只含未回報主機：
    /// 有 ok 對應者依其全部 device 的未暫停 sensor 合併判定，無 ok 對應者為 <see cref="PrtgPresenceHint.NoMap"/>。
    /// sensor 狀態只查一次資料庫（不逐台查）。
    /// </summary>
    public static (Dictionary<long, string> Hints, bool Stale) ComputeSilentPrtgHints(
        EfPrtgStore prtgStore, IEnumerable<WebHost> hosts, DateTime now)
    {
        var silentIds = hosts.Where(h => IsSilent(h, now)).Select(h => h.HostId).Distinct().ToList();
        var hints = new Dictionary<long, string>();
        if (silentIds.Count == 0)
        {
            return (hints, false);
        }

        // 只查本頁未回報主機的對應列，不讀回整日對應表
        var devicesByHost = prtgStore.GetLatestHostMapForHosts(silentIds)
            .Where(m => m.MapStatus == PrtgMapStatus.Ok && m.HostId.HasValue)
            .GroupBy(m => m.HostId!.Value)
            .ToDictionary(g => g.Key, g => g.Select(m => m.DeviceObjid).Distinct().ToList());

        var sensorsByDevice = devicesByHost.Count == 0
            ? new Dictionary<long, List<(string? Status, string? Category)>>()
            : prtgStore.GetSensorStatesForDevices(devicesByHost.Values.SelectMany(d => d).Distinct().ToList())
                .GroupBy(s => s.DeviceObjid)
                .ToDictionary(g => g.Key, g => g.Select(s => (s.Status, s.Category)).ToList());

        foreach (var hostId in silentIds)
        {
            if (!devicesByHost.TryGetValue(hostId, out var devices))
            {
                hints[hostId] = PrtgPresenceHint.NoMap;
                continue;
            }

            var sensors = devices
                .Where(sensorsByDevice.ContainsKey)
                .SelectMany(d => sensorsByDevice[d])
                .ToList();
            hints[hostId] = PrtgPresenceHint.Classify(sensors);
        }

        var syncedAt = prtgStore.GetLatestStructureSyncedAt();
        var stale = syncedAt == null || now - syncedAt.Value > PrtgHintStaleAfter;
        return (hints, stale);
    }

    private readonly IPrtgAddressResolver _addressResolver;

    public HostAdminService(
        IHostStore hosts,
        IHostGroupStore hostGroups,
        IUserStore users,
        INetiqServerCatalog servers,
        INetiqHostService netiqHosts,
        IAuditService audit,
        IUserDisplayNameService userDisplayNames,
        EfPrtgStore prtgStore,
        IPrtgHostMapRefresher mapRefresher,
        ISystemSettingsStore settings,
        PermissionVersionStamp permissionVersion,
        PrtgSnapshotHostedService snapshotService,
        IPrtgAddressResolver addressResolver,
        DispatchReadinessService? readiness = null)
    {
        _readiness = readiness;
        _permissionVersion = permissionVersion;
        _addressResolver = addressResolver;
        _settings = settings;
        _mapRefresher = mapRefresher;
        _hosts = hosts;
        _hostGroups = hostGroups;
        _users = users;
        _servers = servers;
        _netiqHosts = netiqHosts;
        _audit = audit;
        _userDisplayNames = userDisplayNames;
        _prtgStore = prtgStore;
        _snapshotService = snapshotService ?? throw new ArgumentNullException(nameof(snapshotService));
    }

    private readonly IPrtgHostMapRefresher _mapRefresher;
    private readonly PermissionVersionStamp _permissionVersion;
    private readonly DispatchReadinessService? _readiness;
    private readonly PrtgSnapshotHostedService _snapshotService;

    public PagedResult<HostDto> GetHosts(HostSearchRequest request)
    {
        var groups = _hostGroups.GetAll().ToDictionary(g => g.GroupId);
        var users = _users.GetAll().ToDictionary(u => u.UserId);

        var all = SortHosts(FilterHosts(request), request).ToList();
        var (page, pageSize) = Paging.Normalize(request.Page, request.PageSize);

        var pageHosts = all.Skip((page - 1) * pageSize).Take(pageSize).ToList();
        var items = pageHosts.Select(h => HostDtoMapper.ToDto(h, groups, users, _userDisplayNames)).ToList();
        var now = DateTime.Now;
        for (var i = 0; i < items.Count; i++)
            items[i].IsSilent = IsSilent(pageHosts[i], now);

        // 未回報主機的 PRTG 現況提示：只算本頁，PRTG 未啟用時整段不算（PrtgHint 維持 null）
        if (_settings.Get().PrtgEnabled)
        {
            var hints = ComputeSilentPrtgHints(_prtgStore, pageHosts, now);
            foreach (var dto in items)
            {
                if (hints.Hints.TryGetValue(dto.HostId, out var hint))
                {
                    dto.PrtgHint = hint;
                    dto.PrtgHintStale = hints.Stale;
                }
            }
        }

        return new PagedResult<HostDto>
        {
            Items = items,
            Page = page,
            PageSize = pageSize,
            Total = all.Count
        };
    }

    /// <summary>
    /// 「全選符合目前篩選的主機」（體檢 X3）。
    ///
    /// 為什麼需要一支專門的端點：批次改群組過去**只能逐筆勾**，而勾選狀態雖然跨頁保留，
    /// 「把某個網段的 500 台加進新群組」仍然是翻 50 頁、勾 500 次。實務上使用者會放棄，
    /// 改回去用 CSV——但 hosts.csv 已於回饋第十一輪 §2a 退役，退路被拿掉了。
    ///
    /// **與清單頁共用同一份 <see cref="FilterHosts"/>**：畫面說「符合 N 台」與實際選到的
    /// 必須是同一批，兩邊各寫一份篩選遲早漂移成不同結果。
    /// </summary>
    public HostIdListDto MatchingHostIds(HostSearchRequest request)
    {
        // 已併入其他主機的主機不能改群組（SetGroupsBatch 會略過並回報），
        // 全選時就先排除——讓「選了 N 台」與「實際會改 N 台」對得起來
        var matched = FilterHosts(request).Where(h => h.MergedInto == null).ToList();

        var selected = SortHosts(matched, request).Take(MaxSelectAllHosts).ToList();
        return new HostIdListDto
        {
            Total = matched.Count,
            Truncated = matched.Count > MaxSelectAllHosts,
            HostIds = selected.Select(h => h.HostId).ToList(),
            OwnerUserIds = selected.Where(h => h.OwnerUserIds.Count > 0).ToDictionary(h => h.HostId, h => h.OwnerUserIds)
        };
    }

    /// <summary>
    /// 單次「全選」的上限，與站台主機上限同一個數（<see cref="ScaleLimits.MaxHosts"/>）：3000 台站台要一次改全部時不必分批。
    /// 上限存在的理由是讓請求主體與單次寫入量有界，超過時明確告知要分批，
    /// 而不是讓一次操作把整個機房掃進去卻沒人知道範圍。
    /// </summary>
    public const int MaxSelectAllHosts = ScaleLimits.MaxHosts;

    private IEnumerable<WebHost> FilterHosts(HostSearchRequest request)
    {
        IEnumerable<WebHost> filtered = _hosts.GetAll();

        if (!string.IsNullOrWhiteSpace(request.Query))
        {
            var keyword = request.Query.Trim();
            filtered = filtered.Where(h =>
                h.HostName.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                (h.DisplayName ?? "").Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                (h.IpAddress ?? "").Contains(keyword, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(request.Sentinel))
        {
            // 依 SentinelId 比對而不是名稱字串——篩選條件在 Sentinel 改名後仍要選得到同一批主機。
            // 名稱對不到任何現存 Sentinel 時查無資料，而不是意外落回「SentinelId==null」比對到待歸屬主機
            var sentinelId = _servers.GetServer(request.Sentinel)?.Id;
            filtered = sentinelId.HasValue
                ? filtered.Where(h => h.SentinelId == sentinelId.Value)
                : Enumerable.Empty<WebHost>();
        }

        if (request.GroupIds is { Count: > 0 })
        {
            var wantedGroups = request.GroupIds.ToHashSet();
            filtered = filtered.Where(h => h.GroupIds.Any(wantedGroups.Contains));
        }

        // 篩選值不合法時（前端沒有這種按鈕，但 API 是公開的）當作沒篩，不是回空清單——
        // 「打錯字就看不到任何主機」比忽略無效條件更難察覺
        var osFilter = WebHost.NormalizeOs(request.Os);
        if (osFilter != null)
        {
            filtered = filtered.Where(h => string.Equals(h.Os, osFilter, StringComparison.OrdinalIgnoreCase));
        }

        if (request.Status == "conflict")
        {
            // IP 衝突需要跨主機比對，沿用既有的 NetiqHostList 衝突偵測（NetiqHostService.GetOverview 已算好）
            var conflictIds = _netiqHosts.GetOverview().IpConflicts
                .SelectMany(g => g.Hosts.Select(h => h.HostId))
                .ToHashSet();
            filtered = filtered.Where(h => conflictIds.Contains(h.HostId));
        }
        else if (!string.IsNullOrWhiteSpace(request.Status))
        {
            filtered = request.Status switch
            {
                "local" => filtered.Where(h => h.Source == "local" && h.Active),
                "netiq" => filtered.Where(h => h.Source == "netiq" && h.Active),
                "pending" => filtered.Where(h => h.Source == "netiq" && h.Active && h.MergedInto == null && h.SentinelId == null),
                "silent" => filtered.Where(h => IsSilent(h, DateTime.Now)),
                "ungrouped" => NetiqHostList.Ungrouped(filtered),   // 未分組的唯一判定（管理者待辦、就緒檢查共用）
                "inactive" => filtered.Where(h => !h.Active),
                // 指派下拉與勾選清單用：啟用且未合併（合併進別台的主機不是指派目標）
                "assignable" => filtered.Where(h => h.Active && h.MergedInto == null),
                _ => filtered
            };
        }

        if (!string.IsNullOrWhiteSpace(request.PrtgMap))
        {
            var prtgFilter = request.PrtgMap.Trim().ToLowerInvariant();
            var mapRows = _prtgStore.GetLatestHostMap();
            if (prtgFilter == "mapped")
            {
                var mappedIds = PrtgHostCoverage.MappedHostIds(mapRows);
                filtered = filtered.Where(h => mappedIds.Contains(h.HostId));
            }
            else if (prtgFilter == "conflict")
            {
                var conflictIds = mapRows
                    .Where(m => m.MapStatus == PrtgMapStatus.Conflict && m.HostId.HasValue)
                    .Select(m => m.HostId!.Value)
                    .ToHashSet();
                filtered = filtered.Where(h => conflictIds.Contains(h.HostId));
            }
            else if (prtgFilter == "unmatched")
            {
                // 對主機清單而言，unmatched＝啟用、未合併、目前沒有任何成功（ok）的 PRTG 對應；
                // 與 PRTG 維護頁「未對應主機」清單同一份集合（PrtgHostCoverage.Unmapped），停用與已合併主機不算
                var unmappedIds = PrtgHostCoverage.Unmapped(_hosts.GetAll(), mapRows, Array.Empty<string>(), _addressResolver)
                    .Select(h => h.HostId).ToHashSet();
                filtered = filtered.Where(h => unmappedIds.Contains(h.HostId));
            }
            // 無效篩選值依既有慣例當作沒篩，不回空清單
        }

        return filtered;
    }

    /// <summary>清單頁與「全選符合篩選」共用同一份排序——全選的截斷順序才與畫面一致</summary>
    private static IEnumerable<WebHost> SortHosts(IEnumerable<WebHost> filtered, HostSearchRequest request)
    {
        // 一律先建升冪排序，Dir=desc 時整體 Reverse——單一比較邏輯，不必每個欄位各寫一份升冪/降冪
        IOrderedEnumerable<WebHost> sorted = request.Sort switch
        {
            "source" => filtered.OrderBy(h => h.Source, StringComparer.OrdinalIgnoreCase),
            "ip" => filtered.OrderBy(h => h.IpAddress ?? "", StringComparer.OrdinalIgnoreCase),
            "os" => filtered.OrderBy(h => h.Os, StringComparer.OrdinalIgnoreCase),
            "roleDesc" => filtered.OrderBy(h => h.RoleDesc, StringComparer.OrdinalIgnoreCase),
            "lastReport" => filtered.OrderBy(h => h.LastReportAt ?? DateTime.MinValue),
            _ => filtered.OrderBy(h => h.HostName, StringComparer.OrdinalIgnoreCase)
        };

        return request.Dir == "desc" ? sorted.Reverse() : sorted;
    }

    public HostDto SaveHost(SaveHostRequest request)
    {
        var hostName = request.HostName.Trim();
        if (string.IsNullOrWhiteSpace(hostName))
            throw DomainException.Validation("主機名稱不可為空。");

        // 這是**同一份資料的另一條寫入路徑**（NetIQ 清單走 NetiqHostService）。
        // 驗證只掛在其中一條的話，從編輯表單就能繞過去存進不合格的值——
        // 而不合格的 IP／Sentinel 的後果是這台主機永遠查無資料，且完全沒有跡象
        if (!string.IsNullOrWhiteSpace(request.IpAddress) && !NetiqHostList.IsValidIp(request.IpAddress))
            throw DomainException.Validation($"「{request.IpAddress.Trim()}」不是有效的 IP 位址。");

        // 查不到時先不擋：原值送回要看現有主機（在臨界區內判斷）
        SentinelServer? sentinel = null;
        string? sentinelError = null;
        if (!string.IsNullOrWhiteSpace(request.NetiqServer))
        {
            sentinel = _servers.GetServer(request.NetiqServer);
            if (sentinel == null)
            {
                var known = _servers.GetServerNames();
                sentinelError =
                    $"「{request.NetiqServer.Trim()}」不在已設定的 Sentinel 名單中" +
                    (known.Count == 0
                        ? "（尚未於 Sentinel 管理頁新增任何 Sentinel）。"
                        : $"，可選：{string.Join("、", known)}。");
            }
        }

        var os = WebHost.NormalizeOs(request.Os)
                 ?? throw DomainException.Validation($"作業系統類型「{request.Os}」不合法，僅接受 windows 或 linux。");

        var tier = WebHost.NormalizeTier(request.Tier)
                   ?? throw DomainException.Validation($"主機分級「{request.Tier}」不合法，僅接受「核心」、「一般」或「測試」。");

        var allGroups = _hostGroups.GetAll().ToDictionary(g => g.GroupId);
        var allUsers = _users.GetAll().ToDictionary(u => u.UserId);
        var requestedGroups = request.GroupIds?.Distinct().ToList();
        var requestedOwners = request.OwnerUserIds?.Distinct().ToList();
        if (requestedGroups != null) NameFormat.EnsureAllKnown(requestedGroups, allGroups, "主機群組");
        if (requestedOwners != null) NameFormat.EnsureAllKnown(requestedOwners, allUsers, "使用者");

        // 撞名、版本比對與寫入在同一個臨界區：先讀再寫的話，兩個人同時送出會互相蓋掉
        var result = _hosts.SaveByName(hostName, (existing, all) =>
        {
            // 畫面送的是「新增」、名稱卻已存在：照舊更新會蓋掉舊主機。併入的主機同時是停用，所以先判斷併入
            if (request.IsNew && existing != null)
            {
                if (existing.MergedInto != null)
                    throw new DomainException(ApiErrorCodes.NameTaken,
                        $"「{existing.HostName}」已併入「{HostIdentityResolver.Surviving(all, existing).HostName}」，不能重新新增；要分開使用請先在主機清單解除合併。");
                throw new DomainException(ApiErrorCodes.NameTaken, existing.Active
                    ? $"「{existing.HostName}」已存在；請在主機清單按「編輯」修改。"
                    : $"「{existing.HostName}」已存在但目前停用；請在主機清單按「編輯」重新啟用。");
            }
            if (existing != null && !string.Equals(request.Version, HostVersion.Of(existing), StringComparison.Ordinal))
                throw ConcurrentUpdateException.StaleVersion();
            if (requestedOwners != null)
                NameFormat.EnsureNoNewInactive(requestedOwners, existing?.OwnerUserIds ?? new List<long>(), allUsers);

            // 原值送回、但這台 Sentinel 已被刪除：保留原歸屬與孤兒標記，否則這種主機連描述都改不了
            var keepSentinel = sentinelError != null &&
                string.Equals(existing?.NetiqServer, request.NetiqServer!.Trim(), StringComparison.OrdinalIgnoreCase);
            if (sentinelError != null && !keepSentinel)
            {
                // 本來就掛著 Sentinel 的主機送回查不到的名稱：多半是表單開著時那台改了名，讓使用者重新載入
                if (existing?.SentinelId != null) throw ConcurrentUpdateException.StaleVersion();
                throw DomainException.Validation(sentinelError);
            }
            // 名稱不列入版本（Sentinel 改名時同步寫入）：沒換 Sentinel 就沿用臨界區內的現有名稱
            var sameSentinel = sentinel != null && existing?.SentinelId == sentinel.Id;

            return new WebHost
            {
                HostName = existing?.HostName ?? hostName,
                IpAddress = string.IsNullOrWhiteSpace(request.IpAddress) ? null : request.IpAddress.Trim(),
                IpUpdatedAt = existing?.IpAddress != request.IpAddress ? DateTime.Now : existing?.IpUpdatedAt,
                SentinelId = keepSentinel ? existing!.SentinelId : sentinel?.Id,
                NetiqServer = keepSentinel || sameSentinel ? existing!.NetiqServer : sentinel?.Name,
                RoleDesc = request.RoleDesc?.Trim() ?? "",
                Source = existing?.Source ?? "local",
                Os = os,
                Tier = tier,
                Active = request.Active,
                GroupIds = requestedGroups ?? existing?.GroupIds ?? new List<long>(),
                OwnerUserIds = requestedOwners ?? existing?.OwnerUserIds ?? new List<long>(),
                // 換了 Sentinel 或改成沒有歸屬＝人已表態，孤兒標記的使命結束
                OrphanedFromSentinel = keepSentinel ? existing!.OrphanedFromSentinel : null
            };
        });

        var before = result.Before;
        var saved = result.After;
        var isNew = before == null;

        var ipChanged = before?.IpAddress != request.IpAddress;
        // PRTG 對應的另一半來自主機主檔：IP 或啟用狀態一改，今天的對應就過期了
        // （docs/PRTG-SPEC.md §4）。新增有 IP 的主機同理。
        var activeChanged = before != null && before.Active != request.Active;
        var needsRemap = ipChanged || activeChanged ||
                         (isNew && !string.IsNullOrWhiteSpace(request.IpAddress));

        var beforeGroups = before?.GroupIds ?? new List<long>();
        var beforeOwners = before?.OwnerUserIds ?? new List<long>();
        var groupsChanged = !beforeGroups.ToHashSet().SetEquals(saved.GroupIds);
        var ownersChanged = !beforeOwners.ToHashSet().SetEquals(saved.OwnerUserIds);
        // 主機負責人隱含 User 角色能力（UserCapabilityResolver）：負責人一變，或啟用狀態變了而新舊任一方有負責人
        if (ownersChanged || (activeChanged && (beforeOwners.Count > 0 || saved.OwnerUserIds.Count > 0)))
            _permissionVersion.Bump();

        _audit.Record(
            action: AuditActions.HostUpdate,
            summary: isNew
                ? $"新增主機 {saved.HostName}（{saved.RoleDesc}）"
                : $"更新主機 {saved.HostName}：角色描述「{saved.RoleDesc}」、分級「{HostDtoMapper.TierText(saved.Tier)}」、狀態「{(saved.Active ? "啟用" : "停用")}」",
            targetKind: "host",
            targetId: saved.HostId.ToString(),
            detail: new { saved.HostName, saved.IpAddress, saved.NetiqServer, saved.RoleDesc, saved.Os, saved.Tier, saved.Active });

        if (groupsChanged)
        {
            var from = beforeGroups.Select(id => allGroups.TryGetValue(id, out var g) ? g.GroupName : id.ToString()).ToList();
            var to = saved.GroupIds.Select(id => allGroups.TryGetValue(id, out var g) ? g.GroupName : id.ToString()).ToList();
            _audit.Record(
                action: AuditActions.HostUpdate,
                summary: $"變更主機 {saved.HostName} 的群組：由「{NameFormat.Join(from)}」改為「{NameFormat.Join(to)}」" +
                         "（會影響哪些使用者看得到這台主機）",
                targetKind: "host",
                targetId: saved.HostId.ToString(),
                detail: new { Before = from, After = to });
        }
        if (ownersChanged)
        {
            var from = beforeOwners.Select(id => allUsers.TryGetValue(id, out var u) ? u.Account : id.ToString()).ToList();
            var to = saved.OwnerUserIds.Select(id => allUsers.TryGetValue(id, out var u) ? u.Account : id.ToString()).ToList();
            _audit.Record(
                action: AuditActions.HostUpdate,
                summary: $"變更主機 {saved.HostName} 的負責人：由「{NameFormat.Join(from)}」改為「{NameFormat.Join(to)}」",
                targetKind: "host",
                targetId: saved.HostId.ToString(),
                detail: new { Before = from, After = to });
        }

        // 在主機寫入**之後**才重算，且失敗不影響儲存結果——只把警告帶進回應
        // （比照人工對應端點的 RemapWarning，見 PrtgHostMapRefresher 的說明）
        var remapWarning = needsRemap ? _mapRefresher.TryRefreshToday() : null;

        if (needsRemap && remapWarning == null)
        {
            var isNewWithIp = isNew && !string.IsNullOrWhiteSpace(request.IpAddress);
            var isIpChanged = !isNew && ipChanged;
            var becameActive = activeChanged && request.Active;
            if (isNewWithIp || isIpChanged || becameActive)
            {
                _snapshotService.RequestScopeRefresh();
            }
        }

        var dto = HostDtoMapper.ToDto(saved, allGroups, allUsers, _userDisplayNames);
        dto.RemapWarning = remapWarning;
        return dto;
    }

    /// <summary>單台讀取（編輯視窗「重新載入」用）</summary>
    public HostDto GetHost(long hostId)
    {
        var host = _hosts.Get(hostId) ?? throw DomainException.NotFound("找不到這台主機。");
        return HostDtoMapper.ToDto(host, _hostGroups.GetAll().ToDictionary(g => g.GroupId), _users.GetAll().ToDictionary(u => u.UserId), _userDisplayNames);
    }

    /// <summary>
    /// 批次改群組（docs/archive/FEEDBACK-5-PLAN.md §8）：一次 Mutate 完成，不逐台呼叫
    /// 單台儲存——50 台就是 50 個請求＋50 次 blob 讀改寫。
    /// 已併入其他主機的主機由 <see cref="IHostStore.SetGroupsBatch"/> 略過並回報。
    /// </summary>
    public HostGroupsBatchResultDto SetGroupsBatch(IEnumerable<long> hostIds, IEnumerable<long> groupIds, string mode)
    {
        if (mode != "add" && mode != "replace")
            throw DomainException.Validation($"批次模式「{mode}」不合法，僅接受 add 或 replace。");

        var requestedHostIds = hostIds.Distinct().ToList();
        if (requestedHostIds.Count == 0)
            throw DomainException.Validation("請至少選擇一台主機。");

        var allGroups = _hostGroups.GetAll().ToDictionary(g => g.GroupId);
        var requestedGroupIds = groupIds.Distinct().ToList();
        NameFormat.EnsureAllKnown(requestedGroupIds, allGroups, "主機群組");

        var replace = mode == "replace";
        var result = _hosts.SetGroupsBatch(requestedHostIds, requestedGroupIds, replace);

        if (result.Updated.Count > 0)
        {
            var groupNames = requestedGroupIds.Select(id => allGroups[id].GroupName).ToList();
            var hostNames = result.Updated.Select(h => h.HostName).ToList();

            _audit.Record(
                action: AuditActions.HostUpdate,
                summary: $"批次{(replace ? "取代" : "加入")}群組「{NameFormat.Join(groupNames)}」：" +
                         $"共 {result.Updated.Count} 台主機（{NameFormat.Join(hostNames)}）" +
                         "（會影響哪些使用者看得到這些主機）",
                targetKind: "host",
                targetId: "batch",
                detail: new
                {
                    Mode = mode,
                    GroupIds = requestedGroupIds,
                    GroupNames = groupNames,
                    HostIds = result.Updated.Select(h => h.HostId),
                    HostNames = hostNames
                });
        }

        // 設定完之後才評估（群組內剛加入的主機也要算進去）；沒有更新任何主機就沒有新的影響，不提示
        var noPool = result.Updated.Count > 0 && _readiness != null
            ? _readiness.GetHostGroupSights()
                .Where(s => requestedGroupIds.Contains(s.GroupId) && s.Evaluated && s.PoolGroups == 0)
                .Select(s => new HostGroupNoPoolDto { GroupId = s.GroupId, GroupName = s.GroupName })
                .ToList()
            : new List<HostGroupNoPoolDto>();

        return new HostGroupsBatchResultDto
        {
            UpdatedCount = result.Updated.Count,
            Skipped = result.Skipped.Select(h => new SkippedHostDto { HostName = h.HostName, Reason = "已併入其他主機" }).ToList(),
            NoPoolGroups = noPool
        };
    }

    /// <summary>
    /// 批次設定分級（回饋十九輪批次G）：一次 <see cref="IHostStore.MutateBatch{TResult}"/> 完成，
    /// 與 <see cref="SetGroupsBatch"/> 同一個理由——勾選 N 台要的是一次寫入，不是 N 次
    /// FindByName+Upsert 各自整份 blob 讀改寫。已併入其他主機的主機略過（分級對墓碑紀錄無意義，
    /// 同群組批次設定的既有慣例）。
    /// </summary>
    public HostTierBatchResultDto SetTierBatch(IEnumerable<long> hostIds, string tier)
    {
        var normalizedTier = WebHost.NormalizeTier(tier)
                              ?? throw DomainException.Validation($"主機分級「{tier}」不合法，僅接受「核心」、「一般」或「測試」。");

        var requestedHostIds = hostIds.Distinct().ToList();
        if (requestedHostIds.Count == 0)
            throw DomainException.Validation("請至少選擇一台主機。");

        var updated = new List<WebHost>();
        var skipped = new List<WebHost>();
        _hosts.MutateBatch(list =>
        {
            var wanted = requestedHostIds.ToHashSet();
            foreach (var host in list.Where(h => wanted.Contains(h.HostId)))
            {
                if (host.MergedInto != null) { skipped.Add(host); continue; }
                host.Tier = normalizedTier;
                updated.Add(host);
            }
        });

        if (updated.Count > 0)
        {
            _audit.Record(
                action: AuditActions.HostUpdate,
                summary: $"批次設定分級「{HostDtoMapper.TierText(normalizedTier)}」：" +
                         $"共 {updated.Count} 台主機（{NameFormat.Join(updated.Select(h => h.HostName).ToList())}）",
                targetKind: "host",
                targetId: "batch",
                detail: new { Tier = normalizedTier, HostIds = updated.Select(h => h.HostId), HostNames = updated.Select(h => h.HostName) });
        }

        return new HostTierBatchResultDto
        {
            UpdatedCount = updated.Count,
            Skipped = skipped.Select(h => new SkippedHostDto { HostName = h.HostName, Reason = "已併入其他主機" }).ToList()
        };
    }

    /// <summary>
    /// 批次指派負責人（回饋第 50 輪批次F-2）：驗證同 <see cref="SetGroupsBatch"/>——模式不合、
    /// 使用者不存在 → 400；加入與取代帶已停用的使用者 → 400（移除不擋，停用的人正是要拿掉的對象）；主機任一台不存在或已併入其他主機 → 整批拒絕、零寫入。
    /// 寫入後推進權限版本，稽核整批一筆。
    /// </summary>
    public HostOwnersBatchResultDto SetOwnersBatch(IEnumerable<long> hostIds, IEnumerable<long> ownerUserIds, string mode)
    {
        if (mode != "replace" && mode != "add" && mode != "remove")
            throw DomainException.Validation($"批次模式「{mode}」不合法，僅接受 replace、add 或 remove。");

        var requestedHostIds = hostIds.Distinct().ToList();
        if (requestedHostIds.Count == 0)
            throw DomainException.Validation("請至少選擇一台主機。");

        var allUsers = _users.GetAll().ToDictionary(u => u.UserId);
        var requestedUserIds = ownerUserIds.Distinct().ToList();
        NameFormat.EnsureAllKnown(requestedUserIds, allUsers, "使用者");
        var inactive = requestedUserIds.Where(id => !allUsers[id].Active).Select(id => allUsers[id].Account).ToList();
        if (mode != "remove" && inactive.Count > 0)
            throw DomainException.Validation($"指定的使用者已停用：{NameFormat.Join(inactive)}。");
        if (mode != "replace" && requestedUserIds.Count == 0)
            throw DomainException.Validation("請至少選擇一位使用者。");

        var hosts = requestedHostIds.Select(id => (Id: id, Host: _hosts.Get(id))).ToList();
        var missing = hosts.Where(h => h.Host == null).Select(h => h.Id).ToList();
        if (missing.Count > 0)
            throw DomainException.Validation($"指定的主機不存在（ID：{string.Join("、", missing)}），整批未套用。");
        var merged = hosts.Where(h => h.Host!.MergedInto != null).Select(h => h.Host!.HostName).ToList();
        if (merged.Count > 0)
            throw DomainException.Validation($"已併入其他主機，不能指派負責人：{NameFormat.Join(merged)}，整批未套用。");

        // 加入／移除依臨界區內的最新清單計算，別人剛加的負責人才不會被蓋掉
        var targets = requestedHostIds.ToHashSet();
        _hosts.MutateBatch(list =>
        {
            foreach (var host in list.Where(h => targets.Contains(h.HostId)))
                host.OwnerUserIds = (mode switch
                {
                    "replace" => requestedUserIds,
                    "add" => host.OwnerUserIds.Union(requestedUserIds),
                    _ => host.OwnerUserIds.Except(requestedUserIds)
                }).Distinct().ToList();
        });
        // 主機負責人隱含 User 角色能力：負責人一變，相關的人能力就變
        _permissionVersion.Bump();

        var userNames = requestedUserIds.Select(id => allUsers[id].Account).ToList();
        var hostNames = hosts.Select(h => h.Host!.HostName).ToList();
        var modeText = mode switch { "replace" => "取代", "add" => "加入", _ => "移除" };
        _audit.Record(
            action: AuditActions.HostUpdate,
            summary: $"批次{modeText}負責人「{NameFormat.Join(userNames)}」：共 {hosts.Count} 台主機（{NameFormat.Join(hostNames)}）",
            targetKind: "host",
            targetId: "batch",
            detail: new
            {
                Mode = mode,
                OwnerUserIds = requestedUserIds,
                OwnerAccounts = userNames,
                HostIds = requestedHostIds,
                HostNames = hostNames
            });

        var groups = _hostGroups.GetAll().ToDictionary(g => g.GroupId);
        return new HostOwnersBatchResultDto
        {
            UpdatedCount = hosts.Count,
            Hosts = requestedHostIds.Select(id => HostDtoMapper.ToDto(_hosts.Get(id)!, groups, allUsers, _userDisplayNames)).ToList()
        };
    }

    public void MergeHost(long sourceHostId, long targetHostId)
    {
        if (sourceHostId == targetHostId)
            throw DomainException.Validation("來源與目標是同一台主機。");

        var source = _hosts.Get(sourceHostId) ?? throw DomainException.NotFound("找不到來源主機。");
        var target = _hosts.Get(targetHostId) ?? throw DomainException.NotFound("找不到目標主機。");

        if (source.MergedInto != null)
            throw DomainException.Conflict($"{source.HostName} 已經併入其他主機，請先解除原本的綁定。");

        // 目標本身是墓碑就會形成 A→B→C 的鏈。查詢的別名展開認得整條鏈（歷史不會掉），
        // 但鏈對使用者是純粹的困惑——併入一台已經停用的主機，畫面上看不出資料最後去了哪。
        // 擋在這裡，要求指向最終那台
        if (target.MergedInto != null)
            throw DomainException.Conflict(
                $"{target.HostName} 本身已併入其他主機，不能作為併入目標；請改以最終的那台主機為目標。");

        _hosts.Merge(sourceHostId, targetHostId);
        if (source.OwnerUserIds.Count > 0)
            _permissionVersion.Bump();

        _audit.Record(
            action: AuditActions.HostMerge,
            summary: $"將主機 {source.HostName} 併入 {target.HostName}" +
                     $"（{source.HostName} 保留為墓碑紀錄並停用，綁錯可反向修復）",
            targetKind: "host",
            targetId: sourceHostId.ToString(),
            detail: new { Source = source.HostName, Target = target.HostName });

        // 已合併（有墓碑）的主機不參與 PRTG 對應，今天那筆要跟著消失（docs/PRTG-SPEC.md §4）
        _mapRefresher.TryRefreshToday();
    }

    public void UnmergeHost(long hostId)
    {
        var host = _hosts.Get(hostId) ?? throw DomainException.NotFound("找不到這台主機。");

        if (host.MergedInto == null)
            throw DomainException.Validation($"{host.HostName} 沒有併入任何主機，不需要解除。");

        var mergedIntoId = host.MergedInto.Value;
        var target = _hosts.Get(mergedIntoId);

        _hosts.Unmerge(hostId);
        if (host.OwnerUserIds.Count > 0)
            _permissionVersion.Bump();

        _audit.Record(
            action: AuditActions.HostUnmerge,
            summary: $"解除主機 {host.HostName} 與 {NameFormat.OrDeleted(target?.HostName, mergedIntoId)} 的綁定" +
                     $"（{host.HostName} 恢復啟用；合併時帶入對方的群組/負責人等設定不會自動收回，請一併確認）",
            targetKind: "host",
            targetId: hostId.ToString(),
            detail: new { Source = host.HostName, Target = target?.HostName });

        // 解除合併後這台恢復啟用，重新有資格參與對應（docs/PRTG-SPEC.md §4）
        _mapRefresher.TryRefreshToday();
    }
}
