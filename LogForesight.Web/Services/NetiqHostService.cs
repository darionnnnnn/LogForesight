using LogForesight.Web.Auth;
using LogForesight.Web.Models;
using LogForesight.Web.Models.Dto;

namespace LogForesight.Web.Services;

/// <summary>
/// NetIQ 主機清單維護（docs/archive/HISTORY.md 決策 A）。
///
/// **清單項目就是 <see cref="WebHost"/> 列**（`Source='netiq'`），不另建實體：
/// 群組、負責人、合併、CSV 匯入、授權全部直接重用，也不會多出一層
/// 「清單項目 ↔ 主機」的配對狀態機要維護。
/// </summary>
public interface INetiqHostService
{
    NetiqOverviewDto GetOverview();

    HostDto AddHost(AddNetiqHostRequest request);

    BulkAddResultDto BulkAddHosts(BulkAddNetiqHostsRequest request);

    HostDto SetActive(long hostId, bool active);
}

public class NetiqHostService : INetiqHostService
{
    private readonly IHostStore _hosts;
    private readonly IHostGroupStore _hostGroups;
    private readonly IUserStore _users;
    private readonly INetiqServerCatalog _servers;
    private readonly IAuditService _audit;
    private readonly IUserDisplayNameService _userDisplayNames;
    private readonly PermissionVersionStamp _permissionVersion;

    public NetiqHostService(
        IHostStore hosts,
        IHostGroupStore hostGroups,
        IUserStore users,
        INetiqServerCatalog servers,
        IAuditService audit,
        IUserDisplayNameService userDisplayNames,
        IPrtgHostMapRefresher mapRefresher,
        PermissionVersionStamp permissionVersion)
    {
        _mapRefresher = mapRefresher;
        _hosts = hosts;
        _hostGroups = hostGroups;
        _users = users;
        _servers = servers;
        _audit = audit;
        _userDisplayNames = userDisplayNames;
        _permissionVersion = permissionVersion;
    }

    /// <summary>停用／啟用會改變主機是否參與 PRTG 對應（docs/PRTG-SPEC.md §4）。</summary>
    private readonly IPrtgHostMapRefresher _mapRefresher;

    public NetiqOverviewDto GetOverview()
    {
        var allHosts = _hosts.GetAll();
        var conflicts = NetiqHostList.IpConflicts(allHosts);

        return new NetiqOverviewDto
        {
            SentinelNames = _servers.GetServerNames(),
            PendingAssignmentCount = NetiqHostList.PendingAssignment(allHosts).Count(),
            IpConflictCount = conflicts.Count,
            UngroupedCount = NetiqHostList.Ungrouped(allHosts).Count(),
            IpConflicts = conflicts.Select(group => new IpConflictGroupDto
            {
                IpAddress = group[0].IpAddress ?? "",
                Hosts = group.Select((h, index) => new IpConflictHostDto
                {
                    HostId = h.HostId,
                    HostName = h.HostName,
                    NetiqServer = h.NetiqServer,
                    RoleDesc = h.RoleDesc,
                    // 每組只有最早建立的那台會被輪巡（NetiqHostList.Pollable 的規則）
                    IsPolled = index == 0
                }).ToList()
            }).ToList()
        };
    }

    public HostDto AddHost(AddNetiqHostRequest request)
    {
        var ip = request.IpAddress?.Trim() ?? "";
        if (!NetiqHostList.IsValidIp(ip))
            throw DomainException.Validation($"「{ip}」不是有效的 IP 位址。");

        var os = WebHost.NormalizeOs(request.Os)
                 ?? throw DomainException.Validation($"作業系統類型「{request.Os}」不合法，僅接受 windows 或 linux。");

        // 分級選填，而且只給新主機：留空退回一般（分級的預設本來就是「一般」，不像 Os 沒有合法空值可退）；
        // 既有主機一律沿用原值，送了也只驗合法性
        string? tier = null;
        if (!string.IsNullOrWhiteSpace(request.Tier))
        {
            tier = WebHost.NormalizeTier(request.Tier)
                   ?? throw DomainException.Validation($"主機分級「{request.Tier}」不合法，僅接受「核心」、「一般」或「測試」。");
        }

        var (sentinelId, sentinel) = ResolveSentinel(request.NetiqServer);

        // IP 重複刻意**不擋**：改用衝突佇列處理（決策：軟處理）。
        // 擋下來的話，汰換交接期間「新舊兩台短暫共用同一個 IP 紀錄」就無法登錄，
        // 反而逼使用者先破壞既有資料才能繼續。
        // 省略（null 或空白）＝沿用既有值，與 BulkAddHosts 同一判定（F4 契約 1）；明確提供才覆寫
        var roleDesc = request.RoleDesc?.Trim() ?? "";

        // 是否已存在在臨界區內判斷：同時送出的兩筆，後到的以先到的最新值合併
        var result = _hosts.SaveByName(ip, (existing, all) =>
        {
            if (MergedReason(existing, all) is { } merged) throw DomainException.Validation($"{merged}。");
            return Registered(existing, ip, sentinelId, sentinel, roleDesc, os, tier);
        });
        var saved = result.After;
        var before = result.Before;
        var permissionChanged = before != null && !before.Active && before.OwnerUserIds.Count > 0;

        if (permissionChanged)
            _permissionVersion.Bump();

        _audit.Record(
            action: AuditActions.HostUpdate,
            summary: before == null
                ? $"新增 NetIQ 主機 {ip}（Sentinel：{saved.NetiqServer ?? "待歸屬"}、OS：{saved.Os}）"
                : $"更新 NetIQ 主機 {ip}（Sentinel：{saved.NetiqServer ?? "待歸屬"}、OS：{saved.Os}）",
            targetKind: "host",
            targetId: saved.HostId.ToString(),
            detail: new { saved.HostName, saved.NetiqServer, saved.RoleDesc });

        return ToDto(saved);
    }

    public BulkAddResultDto BulkAddHosts(BulkAddNetiqHostsRequest request)
    {
        var os = WebHost.NormalizeOs(request.Os)
                 ?? throw DomainException.Validation($"作業系統類型「{request.Os}」不合法，僅接受 windows 或 linux。");

        string? tier = null;
        if (!string.IsNullOrWhiteSpace(request.Tier))
        {
            tier = WebHost.NormalizeTier(request.Tier)
                   ?? throw DomainException.Validation($"主機分級「{request.Tier}」不合法，僅接受「核心」、「一般」或「測試」。");
        }

        var (sentinelId, sentinel) = ResolveSentinel(request.NetiqServer);

        var result = new BulkAddResultDto();
        var permissionChanged = false;
        var seenIps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lines = (request.Lines ?? "").Split('\n');

        for (int i = 0; i < lines.Length; i++)
        {
            var parsed = NetiqHostList.ParseLine(lines[i], i + 1);
            if (parsed == null) continue;   // 空行或註解

            if (parsed.Error != null)
            {
                result.Skipped.Add(Skip(parsed, parsed.Error));
                continue;
            }

            // 同一批貼上內部的重複：靜默匯入兩次會讓使用者以為兩台都建立了
            if (!seenIps.Add(parsed.IpAddress))
            {
                result.Skipped.Add(Skip(parsed, "這一批貼上的內容中已出現過同一個 IP"));
                continue;
            }

            string? mergedReason = null;
            HostSaveResult saved;
            try
            {
                saved = _hosts.SaveByName(parsed.IpAddress, (existing, all) =>
                {
                    mergedReason = MergedReason(existing, all);
                    if (mergedReason != null) throw new MergedHostSkip();
                    return Registered(existing, parsed.IpAddress, sentinelId, sentinel, parsed.RoleDesc, os, tier);
                });
            }
            catch (MergedHostSkip)
            {
                result.Skipped.Add(Skip(parsed, mergedReason!));
                continue;
            }

            var before = saved.Before;
            permissionChanged |= before != null && !before.Active && before.OwnerUserIds.Count > 0;
            if (before is { Active: false }) result.Reactivated.Add(before.HostName);
            if (before == null) result.AddedCount++;
            else result.UpdatedCount++;
        }

        if (permissionChanged)
            _permissionVersion.Bump();

        _audit.Record(
            action: AuditActions.HostUpdate,
            summary: $"批次登錄 NetIQ 主機（Sentinel：{sentinel ?? "待歸屬"}）：" +
                     $"新增 {result.AddedCount} 台、更新 {result.UpdatedCount} 台、略過 {result.Skipped.Count} 行",
            targetKind: "host",
            targetId: null,
            detail: new { Sentinel = sentinel, result.AddedCount, result.UpdatedCount, result.Reactivated, result.Skipped });

        return result;
    }

    /// <summary>
    /// 人工啟用／停用主機。以既有主機的複本改 <c>Active</c> 後走 <c>SaveByName</c>，其餘欄位（含
    /// <c>OrphanedFromSentinel</c>）原樣保留（F4 契約 2）。
    ///
    /// **孤兒標記只在人工重新啟用時清除**：停用時保留（仍是原屬某台已移除 Sentinel 的孤兒），
    /// 重新啟用代表人已表態、標記使命結束（設計定案，見 docs/archive/HISTORY.md「2026-07-23」段 §1.7）。
    /// 孤兒標記的用途只是讓汰換 Sentinel 時能在掃描精靈裡認出「這台原屬某台已移除的 Sentinel」。
    /// </summary>
    public HostDto SetActive(long hostId, bool active)
    {
        var name = (_hosts.Get(hostId) ?? throw DomainException.NotFound("找不到這台主機。")).HostName;

        // 只改啟用狀態：其餘欄位取臨界區內的最新值，不把別人剛改的內容寫回舊的
        var result = _hosts.SaveByName(name, (existing, _) =>
        {
            var copy = (existing ?? throw DomainException.NotFound("找不到這台主機。")).Copy();
            copy.Active = active;
            // 停用保留孤兒標記；人工重新啟用才清除（見上方 XML 註解）
            if (active) copy.OrphanedFromSentinel = null;
            return copy;
        });
        var host = result.Before!;
        var permissionChanged = host.Active != active && host.OwnerUserIds.Count > 0;

        if (permissionChanged)
            _permissionVersion.Bump();

        _audit.Record(
            action: AuditActions.HostUpdate,
            summary: active
                ? $"啟用主機 {host.HostName}（恢復每日分析）"
                : $"停用主機 {host.HostName}（停止分析，既有歷史紀錄保留）",
            targetKind: "host",
            targetId: hostId.ToString(),
            detail: new { host.HostName, Active = active });

        // 已停用的主機不參與 PRTG 對應，今天那筆要跟著變（docs/PRTG-SPEC.md §4）。
        // 重算失敗不影響停用本身，但要帶進回應——與改 IP 那條路徑同一種失敗、同一個 DTO 欄位。
        var remapWarning = _mapRefresher.TryRefreshToday();

        var dto = ToDto(_hosts.Get(hostId)!);
        dto.RemapWarning = remapWarning;
        return dto;
    }

    /// <summary>
    /// 登錄要寫入的內容（單筆與批次同一份）：群組、負責人沿用既有值；角色描述、Sentinel 留空時也沿用——
    /// 重貼一次清單不該把已經填好的內容洗掉。作業系統與分級只給新主機：改既有主機的 OS 等於換掉整套偵測規則，
    /// 分級下拉恆送具體值，寫成「送來的優先」會把已設好的分級靜默洗掉。
    /// </summary>
    private static WebHost Registered(WebHost? existing, string ip, long? sentinelId, string? sentinel,
        string roleDesc, string os, string? tier) => new()
    {
        HostName = ip,
        IpAddress = ip,
        IpUpdatedAt = existing?.IpAddress == ip ? existing.IpUpdatedAt : DateTime.Now,
        SentinelId = sentinelId ?? existing?.SentinelId,
        NetiqServer = sentinel ?? existing?.NetiqServer,
        RoleDesc = string.IsNullOrWhiteSpace(roleDesc) ? existing?.RoleDesc ?? "" : roleDesc,
        Source = NetiqHostList.NetiqSource,
        Os = existing?.Os ?? os,
        Tier = existing?.Tier ?? tier ?? WebHost.TierStandard,
        Active = true,
        GroupIds = existing?.GroupIds ?? new List<long>(),
        OwnerUserIds = existing?.OwnerUserIds ?? new List<long>()
    };

    /// <summary>已併入別台的主機不能再登錄（啟用它只會多出一台不會被輪巡的主機）；單筆與批次同一句</summary>
    private static string? MergedReason(WebHost? existing, IReadOnlyList<WebHost> all) => existing?.MergedInto == null
        ? null
        : $"這台已併入「{HostIdentityResolver.Surviving(all, existing).HostName}」；要分開使用請先在主機清單解除合併";

    /// <summary>
    /// 解析 Sentinel 名稱成 (SentinelId, 正規化名稱)：空白＝待歸屬（允許），有填則必須是
    /// 已存在的 Sentinel。識別鍵是 PK（定案 4），這裡順便把名稱換成 Sentinel 現存的正確大小寫。
    /// 打錯名字的後果是這台主機永遠不會被任何一輪查詢帶到——擋在輸入端比事後查「為什麼沒資料」便宜得多。
    /// </summary>
    private (long? SentinelId, string? Name) ResolveSentinel(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return (null, null);

        var name = value.Trim();
        var server = _servers.GetServer(name);
        if (server == null)
        {
            var known = _servers.GetServerNames();
            throw DomainException.Validation(
                $"「{name}」不在已設定的 Sentinel 名單中" +
                (known.Count == 0
                    ? "（尚未於 Sentinel 管理頁新增任何 Sentinel）。"
                    : $"，可選：{string.Join("、", known)}。"));
        }

        return (server.Id, server.Name);
    }

    /// <summary>批次登錄在臨界區內發現該列已併入別台：中止這一筆、不寫入</summary>
    private sealed class MergedHostSkip : Exception;

    private static BulkAddLineDto Skip(NetiqHostLine line, string reason) => new()
    {
        LineNumber = line.LineNumber,
        RawLine = line.RawLine,
        Reason = reason
    };

    private HostDto ToDto(WebHost host)
    {
        // 每次呼叫都重查 store（既有效能議題，記入 BACKLOG，取數策略此次不動）
        var groups = _hostGroups.GetAll().ToDictionary(g => g.GroupId);
        var users = _users.GetAll().ToDictionary(u => u.UserId);
        return HostDtoMapper.ToDto(host, groups, users, _userDisplayNames);
    }
}
