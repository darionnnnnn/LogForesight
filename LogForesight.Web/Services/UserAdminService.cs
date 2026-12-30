using LogForesight.Core.Models;
using LogForesight.Core.Persistence;
using LogForesight.Web.Auth;
using LogForesight.Web.Models;
using LogForesight.Web.Models.Dto;

namespace LogForesight.Web.Services;

/// <summary>
/// 使用者與群組維護（docs/WEB-SPEC.md §9.8、§9.8a 使用者詳細）。
///
/// 業務規則集中在這裡，不在 Controller 也不在 Repository：
/// builtin 群組的保護、稽核寫入、群組存在性驗證。
/// </summary>
public class UserAdminService
{
    private readonly IUserStore _users;
    private readonly IUserGroupStore _groups;
    private readonly IHostStore _hosts;
    private readonly IHostGroupStore _hostGroups;
    private readonly IIssueCaseStore _cases;
    private readonly IVisibilityService _visibility;
    private readonly IAuditService _audit;
    private readonly UserCapabilityResolver _capabilities;
    private readonly IUserDisplayNameService _userDisplayNames;
    private readonly PermissionVersionStamp _permissionVersion;
    private readonly IRecordHandlingStore _handlings;
    private readonly ISystemSettingsStore _settings;
    private readonly IWorkOrderStore? _workOrders;

    public UserAdminService(
        IUserStore users,
        IUserGroupStore groups,
        IHostStore hosts,
        IHostGroupStore hostGroups,
        IIssueCaseStore cases,
        IVisibilityService visibility,
        IAuditService audit,
        UserCapabilityResolver capabilities,
        IUserDisplayNameService userDisplayNames,
        PermissionVersionStamp permissionVersion,
        IRecordHandlingStore handlings,
        ISystemSettingsStore settings,
        IWorkOrderStore? workOrders = null)
    {
        _workOrders = workOrders;
        _permissionVersion = permissionVersion;
        _users = users;
        _groups = groups;
        _hosts = hosts;
        _hostGroups = hostGroups;
        _cases = cases;
        _visibility = visibility;
        _audit = audit;
        _capabilities = capabilities;
        _userDisplayNames = userDisplayNames;
        _handlings = handlings;
        _settings = settings;
    }

    public List<UserDto> GetUsers()
    {
        var groupsById = _groups.GetAll().ToDictionary(g => g.GroupId);

        // 負責主機數（體檢 H3）：一次掃過主機清單建索引，不要逐使用者呼叫
        // GetOwnedHostIdsFor——那是 N 次整份 hosts blob 讀取（規模化規劃根因 A）
        var ownedCounts = new Dictionary<long, int>();
        foreach (var host in _hosts.GetAll().Where(h => h.Active))
        {
            foreach (var ownerId in host.OwnerUserIds)
                ownedCounts[ownerId] = ownedCounts.GetValueOrDefault(ownerId) + 1;
        }

        // 最後登入時間整份取一次，不逐列查
        var lastLogins = _users.GetLastLogins();

        return _users.GetAll()
            .OrderBy(u => u.Account, StringComparer.OrdinalIgnoreCase)
            .Select(u => ToDto(u, groupsById, lastLogins, ownedCounts.GetValueOrDefault(u.UserId)))
            .ToList();
    }

    /// <summary>
    /// 使用者詳細（docs/archive/FEEDBACK-11-PLAN.md §3）：基本資料＋所屬群組＋**此人**的可見主機
    /// （含「為什麼看得到」）＋被指派歷程。
    ///
    /// 可見範圍以**被查看者**為準（`GetVisibleHostIdsFor`），與處理人工作頁「以檢視者為準」
    /// 的規則刻意不同——這頁要回答的是「這個人看得到什麼」，用檢視者的範圍算會答非所問。
    /// 能檢視本頁的前提是 Maintain（頁面與 API 皆標註），不會因此讓一般角色查到別人的授權面。
    /// </summary>
    public UserDetailDto GetUserDetail(long userId)
    {
        var user = _users.Get(userId)
                   ?? throw DomainException.NotFound("找不到這個使用者，可能已被刪除。");

        var allGroups = _groups.GetAll();
        var groupsById = allGroups.ToDictionary(g => g.GroupId);
        var memberGroups = allGroups.Where(g => user.GroupIds.Contains(g.GroupId)).ToList();

        // 能力來自 UserCapabilityResolver（單一事實來源，體檢 H1 抽出）——這裡原本有
        // 第三份「群組角色聯集 ∪ 負責人隱含 User 角色」的複本，H3 就是複本漂移壞掉的。
        // **停用帳號一律顯示為無能力**：它連登入都進不來（IdentityService 擋、
        // CookieSessionEvents 逐請求 401），列出「他可以標記處理狀態」是誤導；
        // 與下方可見主機為空同一個判斷，畫面上兩者要一致。停用的判斷依 resolver 的
        // 契約由呼叫端負責（登入路徑不需要它，這裡的「顯示為無能力」是本頁的呈現語意）。
        var capabilities = user.Active
            ? _capabilities.Resolve(user)
            : (IReadOnlySet<Capability>)new HashSet<Capability>();

        var hostsById = _hosts.GetAll().ToDictionary(h => h.HostId);
        var visibleHostCount = VisibleHostsOf(userId, hostsById).Count;

        return new UserDetailDto
        {
            User = ToDto(user, groupsById, _users.GetLastLogins()),
            Groups = memberGroups.Select(g => new UserGroupDto
            {
                GroupId = g.GroupId,
                GroupName = g.GroupName,
                Role = g.Role.ToString(),
                Builtin = g.Builtin,
                Active = g.Active,
                MemberCount = _users.GetAll().Count(u => u.GroupIds.Contains(g.GroupId))
            }).ToList(),
            Capabilities = UserGroupPreviewService.TextsOf(capabilities),
            VisibleHostCount = visibleHostCount,
            AssignmentHistory = BuildAssignmentHistory(userId, hostsById)
        };
    }

    /// <summary>
    /// 被查看者看得到的主機（含「為什麼看得到」），依主機名排序、伺服器端分頁——授權到大群組的人可見 3000 台，
    /// 整份放進詳情回應約半 MB 且前端一次畫完。可見範圍規則同 <see cref="GetUserDetail"/>（停用帳號為空）。
    /// </summary>
    public PagedResult<UserVisibleHostDto> GetVisibleHosts(long userId, int page, int pageSize)
    {
        if (_users.Get(userId) is null) throw DomainException.NotFound("找不到這個使用者，可能已被刪除。");
        var hostsById = _hosts.GetAll().ToDictionary(h => h.HostId);
        var hosts = VisibleHostsOf(userId, hostsById);
        var (p, size) = Paging.Normalize(page, pageSize);
        var hostGroupsById = _hostGroups.GetAll().ToDictionary(g => g.GroupId);
        var items = hosts.Skip((p - 1) * size).Take(size).Select(x => new UserVisibleHostDto
        {
            HostId = x.Host.HostId,
            HostName = x.Host.HostName,
            IpAddress = x.Host.IpAddress,
            Os = x.Host.Os,
            GroupNames = NameFormat.ResolveNames(x.Host.GroupIds, hostGroupsById, g => g.GroupName),
            ViaOwner = x.ViaOwner,
            ViaGroup = x.ViaGroup
        }).ToList();
        return new PagedResult<UserVisibleHostDto> { Items = items, Page = p, PageSize = size, Total = hosts.Count };
    }

    /// <summary>兩條路徑分開問（§2b）：一台可能既是他負責的、部門群組也被授權，「為什麼看得到」是兩個獨立的是非題</summary>
    private List<(WebHost Host, bool ViaOwner, bool ViaGroup)> VisibleHostsOf(long userId, IReadOnlyDictionary<long, WebHost> hostsById)
    {
        var ownedHostIds = _visibility.GetOwnedHostIdsFor(userId);
        var groupVisibleHostIds = _visibility.GetGroupVisibleHostIdsFor(userId);
        return ownedHostIds.Union(groupVisibleHostIds)
            .Where(hostsById.ContainsKey)
            .Select(id => hostsById[id])
            .OrderBy(h => h.HostName, StringComparer.OrdinalIgnoreCase)
            .Select(h => (h, ownedHostIds.Contains(h.HostId), groupVisibleHostIds.Contains(h.HostId)))
            .ToList();
    }

    private List<UserAssignmentHistoryDto> BuildAssignmentHistory(long userId, IReadOnlyDictionary<long, WebHost> hostsById)
    {
        var hostIdByName = hostsById.Values
            .GroupBy(h => h.HostName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().HostId, StringComparer.OrdinalIgnoreCase);

        var myCases = _cases.GetByHandler(userId);
        var myCaseIds = myCases.Select(c => c.CaseId).ToHashSet();

        var result = myCases
            .Select(c => new UserAssignmentHistoryDto
            {
                CaseId = c.CaseId,
                HostId = hostIdByName.TryGetValue(c.HostName, out var id) ? id : null,
                HostName = c.HostName,
                IssueLabel = c.IssueLabel,
                Status = c.Status,
                StatusText = HandlingTextHelpers.IssueStatusText(c.Status),
                Closed = c.ClosedAt != null,
                CreatedAt = c.CreatedAt,
                CreatedByAccount = c.CreatedByAccount,
                ClosedAt = c.ClosedAt,
                FirstLinkedDate = c.FirstLinkedDate.ToString("yyyy-MM-dd"),
                LastLinkedDate = c.LastLinkedDate.ToString("yyyy-MM-dd"),
                WorkOrderId = c.WorkOrderId
            })
            .ToList();

        // 舊紀錄沒有原處理人時不猜測；一次讀取保留期內具有明確身分的改派事件。
        var cutoff = DateTime.Today.AddDays(-Math.Max(1, _settings.Get().AuditRetentionDays));
        var reassigned = _handlings.GetReassignments(userId, cutoff)
            .Where(l => !myCaseIds.Contains(l.CaseId!))
            .GroupBy(l => l.CaseId!)
            .Select(g => g.First());
        foreach (var log in reassigned)
        {
            var next = log.HandlerId.HasValue ? _users.Get(log.HandlerId.Value) : null;
            var name = next == null ? "其他處理人" : _userDisplayNames.Of(next.DisplayName);
            result.Add(new UserAssignmentHistoryDto
            {
                CaseId = log.CaseId!,
                HostId = hostIdByName.TryGetValue(log.HostName, out var hostId) ? hostId : null,
                HostName = log.HostName,
                IssueLabel = log.IssueLabel ?? "",
                Status = "reassigned",
                StatusText = $"已改派給 {name}",
                Closed = true,
                CreatedAt = log.CreatedAt,
                CreatedByAccount = log.ActorAccount,
                ClosedAt = log.CreatedAt,
                FirstLinkedDate = log.Date.ToString("yyyy-MM-dd"),
                LastLinkedDate = log.Date.ToString("yyyy-MM-dd"),
                NewHandler = name
            });
        }
        return result.OrderByDescending(c => c.CreatedAt).ToList();
    }

    public UserDto SaveUser(SaveUserRequest request)
    {
        var account = request.Account.Trim();
        if (string.IsNullOrWhiteSpace(account))
            throw DomainException.Validation("帳號不可為空。");

        var existing = _users.FindByAccount(account);
        var isNew = existing == null;
        // 畫面送的是「新增」、帳號卻已存在：這是撞號，不是別人同時改過它——回驗證錯誤（編輯既有帳號版本不符仍是 409）
        if (request.IsNew && existing != null)
            throw DomainException.Validation($"帳號「{existing.Account}」已存在，請改用其他帳號；要修改既有使用者請從清單開啟它。");
        // 只在新增或信箱有改動時驗證：升級前存的多位址信箱不能讓管理者連停用、改名都存不了；
        // 寄信端另由 EligibleEmail 擋掉不合格信箱，不會因此寄到錯的地方
        var emailChanged = isNew || !string.Equals(request.Email?.Trim() ?? "", existing!.Email?.Trim() ?? "", StringComparison.Ordinal);
        if (emailChanged && !string.IsNullOrWhiteSpace(request.Email) && !SystemSettingsMailHelper.IsSingleBareAddress(request.Email))
            throw DomainException.Validation($"Email「{request.Email.Trim()}」不是單一的電子郵件位址（不可含逗號、分號或顯示名稱）。");

        var allGroups = _groups.GetAll().ToDictionary(g => g.GroupId);
        List<long>? requestedGroups = null;
        if (request.GroupIds != null)
        {
            requestedGroups = request.GroupIds.Distinct().ToList();
            NameFormat.EnsureAllKnown(requestedGroups, allGroups, "群組");
        }

        // 基本資料與群組同一次原子寫入、同一個版本比對（見 IUserStore.SaveIfUnchanged）；
        // 未帶群組＝不動群組，不以開啟視窗時的快照覆蓋伺服器的新值
        var saved = _users.SaveIfUnchanged(new WebUser
        {
            Account = account,
            DisplayName = string.IsNullOrWhiteSpace(request.DisplayName) ? account : request.DisplayName.Trim(),
            Email = string.IsNullOrWhiteSpace(request.Email) ? null : request.Email.Trim(),
            Active = request.Active
        }, request.Version, requestedGroups);
        var user = saved.After;
        var before = saved.Before;
        isNew = before == null;
        if (before != null && before.Active != user.Active) _permissionVersion.Bump();

        _audit.Record(
            action: isNew ? AuditActions.UserCreate : AuditActions.UserUpdate,
            summary: isNew
                ? $"新增使用者 {user.Account}（{user.DisplayName}）"
                : $"更新使用者 {user.Account}：顯示名稱「{user.DisplayName}」、狀態「{(user.Active ? "啟用" : "停用")}」",
            targetKind: "user",
            targetId: user.UserId.ToString(),
            detail: new { user.Account, user.DisplayName, user.Email, user.Active });

        // 群組有實際變動才另記一筆權限異動稽核（格式與 SetUserGroups 相同），並讓權限版號前進
        var beforeGroupIds = before?.GroupIds ?? new List<long>();
        if (requestedGroups != null && !beforeGroupIds.OrderBy(i => i).SequenceEqual(requestedGroups.OrderBy(i => i)))
        {
            _permissionVersion.Bump();
            var beforeNames = beforeGroupIds.Select(id => allGroups.TryGetValue(id, out var g) ? g.GroupName : id.ToString()).ToList();
            var afterNames = requestedGroups.Select(id => allGroups[id].GroupName).ToList();
            _audit.Record(
                action: AuditActions.UserUpdate,
                summary: $"變更使用者 {user.Account} 的群組：由「{NameFormat.Join(beforeNames)}」改為「{NameFormat.Join(afterNames)}」",
                targetKind: "user",
                targetId: user.UserId.ToString(),
                detail: new { Before = beforeNames, After = afterNames });
        }

        var dto = ToDto(user, allGroups, _users.GetLastLogins());
        // 停用帳號後單仍在他名下：回應帶進行中單數，畫面提示並連到已篩選的交辦總覽
        dto.ActiveWorkOrders = ActiveWorkOrderCount(user.UserId);
        return dto;
    }

    /// <summary>處理人名下進行中的交辦單數（含暫停單）；沒有交辦單資料來源的組裝回 0</summary>
    private int ActiveWorkOrderCount(long userId) => _workOrders?.GetActiveByHandler(userId).Count ?? 0;

    public UserDto SetUserGroups(long userId, IEnumerable<long> groupIds)
    {
        var user = _users.Get(userId)
                   ?? throw DomainException.NotFound("找不到這個使用者，可能已被刪除。");

        var allGroups = _groups.GetAll().ToDictionary(g => g.GroupId);
        var requested = groupIds.Distinct().ToList();

        NameFormat.EnsureAllKnown(requested, allGroups, "群組");

        var before = user.GroupIds.Select(id => allGroups.TryGetValue(id, out var g) ? g.GroupName : id.ToString()).ToList();
        var after = requested.Select(id => allGroups[id].GroupName).ToList();

        _users.SetGroups(userId, requested);
        _permissionVersion.Bump();

        _audit.Record(
            action: AuditActions.UserUpdate,
            summary: $"變更使用者 {user.Account} 的群組：由「{NameFormat.Join(before)}」改為「{NameFormat.Join(after)}」",
            targetKind: "user",
            targetId: userId.ToString(),
            detail: new { Before = before, After = after });

        return ToDto(_users.Get(userId)!, allGroups, _users.GetLastLogins());
    }

    /// <summary>一次新增的帳號上限，防手滑貼整份名冊——超過請分批處理</summary>
    public const int BatchCreateMaxAccounts = 100;

    public BatchCreateUsersResultDto BatchCreateUsers(BatchCreateUsersRequest request)
    {
        var allGroups = _groups.GetAll().ToDictionary(g => g.GroupId);
        var requestedGroupIds = (request.GroupIds ?? new List<long>()).Distinct().ToList();

        var unknownGroups = requestedGroupIds.Where(id => !allGroups.ContainsKey(id)).ToList();
        if (unknownGroups.Count > 0)
            throw DomainException.Validation($"指定的群組不存在（ID：{string.Join("、", unknownGroups)}）。");

        var (accounts, invalidCount) = NormalizeBatchAccounts(request.Accounts);
        if (accounts.Count == 0)
            throw DomainException.Validation("請至少輸入一個有效帳號。");
        if (accounts.Count > BatchCreateMaxAccounts)
            throw DomainException.Validation($"一次最多新增 {BatchCreateMaxAccounts} 筆帳號，請分批處理。");

        var result = new BatchCreateUsersResultDto { InvalidCount = invalidCount };

        foreach (var account in accounts)
        {
            var existing = _users.FindByAccount(account);
            WebUser? user = null;
            if (existing == null)
            {
                try
                {
                    // 版本給 null：帳號已存在就擲衝突、什麼都不寫（查詢之後別人剛建立的也算既有）
                    user = _users.SaveIfUnchanged(new WebUser
                    {
                        Account = account,
                        DisplayName = account,   // 批次新增只填帳號，顯示名稱預設＝帳號（AD 登入時可能補上真正的顯示名稱，見 #8）
                        Email = null,
                        Active = request.Active
                    }, expectedVersion: null, requestedGroupIds).After;
                }
                catch (ConcurrentUpdateException)
                {
                    existing = _users.FindByAccount(account);
                }
            }
            if (user == null)
            {
                if (request.OverwriteExisting)
                {
                    // 既有帳號的群組覆蓋走既有 SetUserGroups：同一套驗證＋Before/After 稽核，
                    // 與手動編輯使用者的群組是同一條稽核軌跡，不另外自訂一套
                    SetUserGroups(existing!.UserId, requestedGroupIds);
                    result.Overwritten.Add(account);
                }
                else
                {
                    result.Skipped.Add(account);
                }
                continue;
            }

            _audit.Record(
                action: AuditActions.UserCreate,
                summary: $"批次新增使用者 {user.Account}",
                targetKind: "user",
                targetId: user.UserId.ToString(),
                detail: new { user.Account, user.DisplayName, user.Active, GroupIds = requestedGroupIds });

            result.Created.Add(account);
        }

        _audit.Record(
            action: AuditActions.UserCreate,
            summary: $"批次新增使用者摘要：新增 {result.Created.Count} 筆、覆蓋 {result.Overwritten.Count} 筆、跳過 {result.Skipped.Count} 筆",
            targetKind: "user_batch",
            targetId: "batch",
            detail: new { result.Created, result.Overwritten, result.Skipped, result.InvalidCount });

        return result;
    }

    /// <summary>trim、去除空白行、去重（不分大小寫，帳號比對規則同 FindByAccount）、篩掉超長帳號</summary>
    private static (List<string> Accounts, int InvalidCount) NormalizeBatchAccounts(List<string>? raw)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var accounts = new List<string>();
        var invalidCount = 0;

        foreach (var line in raw ?? new List<string>())
        {
            var trimmed = line?.Trim() ?? "";
            if (trimmed.Length == 0) continue;   // 空白行是輸入排版，不是壞資料，不計入 invalid

            if (trimmed.Length > 255)
            {
                invalidCount++;
                continue;
            }

            if (seen.Add(trimmed)) accounts.Add(trimmed);
        }

        return (accounts, invalidCount);
    }

    private UserDto ToDto(
        WebUser user, IReadOnlyDictionary<long, UserGroup> groupsById,
        IReadOnlyDictionary<long, DateTime> lastLogins, int ownedHostCount = 0) => new()
    {
        UserId = user.UserId,
        Version = UserVersion.Of(user),
        Account = user.Account,
        DisplayName = _userDisplayNames.Of(user.DisplayName),
        Email = user.Email,
        Active = user.Active,
        GroupIds = user.GroupIds,
        GroupNames = NameFormat.ResolveNames(user.GroupIds, groupsById, g => g.GroupName),
        // 最後登入時間存在使用者清單之外；查不到才用升級前留在清單裡的舊值（只讀、不再寫）
        LastLoginAt = lastLogins.TryGetValue(user.UserId, out var lastLogin) ? lastLogin : user.LastLoginAt,
        OwnedHostCount = ownedHostCount,
        DispatchPaused = user.DispatchPaused
    };

    /// <returns>這位處理人名下進行中的交辦單數（暫停接單不動既有單，回應讓畫面提示管理者）</returns>
    public int SetDispatchPaused(long userId, bool paused)
    {
        var user = _users.Get(userId)
                   ?? throw DomainException.NotFound("找不到這個使用者，可能已被刪除。");

        _users.SetDispatchPaused(userId, paused);

        _audit.Record(
            action: AuditActions.UserDispatchPaused,
            summary: $"{user.Account}：{(paused ? "暫停接單" : "恢復接單")}",
            targetKind: "user",
            targetId: userId.ToString(),
            detail: new { Paused = paused });

        return ActiveWorkOrderCount(userId);
    }
}
