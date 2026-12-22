using LogForesight.Web.Auth;

namespace LogForesight.Web.Services;

/// <summary>
/// <see cref="IDispatchCandidateSource"/> 的 Web 實作：每趟執行前把「誰具處理能力」「誰看得到哪些主機」
/// 算成一份資料快照交給 Core 的派工決策（可見主機不含案件授與）。兩條規則本身只在
/// <see cref="UserCapabilityResolver"/> 與 <see cref="HostVisibilityResolver"/>，這裡只呼叫、不複製。
///
/// Singleton：相依全是 Singleton store。<see cref="UserCapabilityResolver"/> 在 DI 註冊為 Scoped，
/// 不能注入 Singleton，所以呼叫它的靜態入口。
/// </summary>
public sealed class DispatchCandidateSource : IDispatchCandidateSource
{
    private readonly IUserStore _users;
    private readonly IUserGroupStore _userGroups;
    private readonly IHostStore _hosts;
    private readonly IGroupAccessStore _access;
    private readonly IIssueOwnerStore _issueOwners;
    private readonly IIssueAggregateQuery _issueAggregates;
    private readonly ISystemSettingsStore _settings;
    private readonly IWorkOrderStore _orders;

    public DispatchCandidateSource(
        IUserStore users, IUserGroupStore userGroups, IHostStore hosts, IGroupAccessStore access,
        IIssueOwnerStore issueOwners, IIssueAggregateQuery issueAggregates, ISystemSettingsStore settings,
        IWorkOrderStore orders)
    {
        _users = users;
        _userGroups = userGroups;
        _hosts = hosts;
        _access = access;
        _issueOwners = issueOwners;
        _issueAggregates = issueAggregates;
        _settings = settings;
        _orders = orders;
    }

    public DispatchCandidatePool Build()
    {
        var retentionDays = _settings.Get().RetentionDays;
        // 每份資料只讀一次再逐人判定：每次讀取都要探測版本，乘上人數就是就緒檢查與初始設定狀態端點的主要成本
        var userGroups = _userGroups.GetAll();
        var hosts = _hosts.GetAll();
        var hostSnapshot = _hosts.CapturePrtgSnapshot();
        var access = _access.GetAll();
        var issueOwners = _issueOwners.GetAll();

        var poolGroupIds = userGroups
            .Where(g => g.Active && g.DispatchPool)
            .Select(g => g.GroupId)
            .ToHashSet();

        // 有進行中可續掛單的處理人：即使不在派工池，看得到的新主機也要能續掛進他的單，所以也要算可見主機
        var continuationHandlerIds = _orders.GetAllActive()
            .Where(o => o.AutoAttach)
            .Select(o => o.HandlerId)
            .ToHashSet();

        var byUserId = new Dictionary<long, DispatchCandidate>();
        foreach (var user in _users.GetAll().Where(u => u.Active))
        {
            if (!UserCapabilityResolver.Resolve(user, userGroups, hosts, issueOwners).Contains(Capability.Handle)) continue;

            var inPool = user.GroupIds.Any(poolGroupIds.Contains);
            // 可見主機只用於資格判定：群組授權、主機負責人、問題負責人；案件授與不在 HostVisibilityResolver 內，
            // 也不得加進來（案件授與只讓處理人打開自己的處理紀錄，不代表可以再派新問題給他）
            var visible = (inPool || continuationHandlerIds.Contains(user.UserId)) && !user.DispatchPaused
                ? HostVisibilityResolver.GetVisibleHostIds(hostSnapshot, user, userGroups, access,
                    issueOwners, _issueAggregates, retentionDays)
                : new HashSet<long>();

            byUserId[user.UserId] = new DispatchCandidate
            {
                UserId = user.UserId,
                Account = user.Account,
                Paused = user.DispatchPaused,
                InPool = inPool,
                VisibleHostIds = visible
            };
        }

        return new DispatchCandidatePool
        {
            ByUserId = byUserId,
            PoolMemberCount = byUserId.Values.Count(c => c.InPool),
            ActivePoolMemberCount = byUserId.Values.Count(c => c.InPool && !c.Paused)
        };
    }
}
