using LogForesight.Web.Auth;
using LogForesight.Web.Models;
using LogForesight.Web.Models.Dto;

namespace LogForesight.Web.Services;

/// <summary>
/// 「找資料」的備料：一句話 → 篩選條件。句子的理解交給 AI，這裡只組提示並取好檢查用的可見範圍。
/// 稽核頁且有稽核檢視權才用稽核的條件清單，其他情況一律帶出問題查詢的條件。
/// </summary>
public class FindQuestionBriefer : IAiQuestionBriefer
{
    internal const int MaxSentenceLength = 500;

    private readonly ICurrentUser _currentUser;
    private readonly IVisibilityService _visibility;
    private readonly IHostGroupStore _groups;
    private readonly IUserStore _users;
    private readonly IUserDisplayNameService _displayNames;
    private readonly TimeProvider _clock;

    public FindQuestionBriefer(ICurrentUser currentUser, IVisibilityService visibility, IHostGroupStore groups,
        IUserStore users, IUserDisplayNameService displayNames, TimeProvider clock)
    {
        _currentUser = currentUser;
        _visibility = visibility;
        _groups = groups;
        _users = users;
        _displayNames = displayNames;
        _clock = clock;
    }

    public string Mode => AiQuestionModes.Find;
    public string? Page => null;

    public Task<AiBrief> BriefAsync(AskAiRequest request, CancellationToken ct)
    {
        // 一句話就是一組完整的條件，只看最後一句；前面的對話不影響結果
        var sentence = request.Messages.LastOrDefault()?.Content.Trim() ?? string.Empty;
        if (sentence.Length == 0) throw DomainException.Validation("請輸入要找什麼資料。");
        if (sentence.Length > MaxSentenceLength) throw DomainException.Validation($"一句話請在 {MaxSentenceLength} 字以內。");

        var audit = request.Page == "audit" && _currentUser.Has(Capability.ViewAudit);
        // 救援帳號沒有業務資料的檢視權，問題查詢頁對它是空的
        if (!audit && _currentUser.IsServerAdmin) throw DomainException.Forbidden("這個帳號看不到問題查詢的資料，請改用一般帳號登入。");

        var catalog = audit ? FindCatalogs.Audit(AuditQueryService.ActionNameMap) : FindCatalogs.Records;
        var scope = audit ? AuditScope() : RecordsScope();
        return Task.FromResult(new AiBrief(catalog.SystemPrompt(), $"使用者的句子：\n{sentence}",
            reply => FindAnswerBuilder.Build(catalog, scope, sentence, reply)));
    }

    /// <summary>主機與群組的範圍同問題查詢頁的篩選選項：本人看得到的使用中主機，以及這些主機所屬的群組</summary>
    private FindScope RecordsScope()
    {
        var hosts = _visibility.GetVisibleHosts().Where(h => h.Active)
            .OrderBy(h => h.HostName, StringComparer.OrdinalIgnoreCase).ToList();
        var groupIds = hosts.SelectMany(h => h.GroupIds).ToHashSet();
        return new FindScope(_clock.LocalToday(),
            hosts.Select(h => new FindName(h.HostId, h.HostName, NonEmpty(h.HostName, h.DisplayName, h.IpAddress))).ToList(),
            _groups.GetAll().Where(g => groupIds.Contains(g.GroupId))
                .OrderBy(g => g.GroupName, StringComparer.OrdinalIgnoreCase)
                .Select(g => new FindName(g.GroupId, g.GroupName, NonEmpty(g.GroupName))).ToList(),
            Array.Empty<FindName>(), _currentUser.UserId);
    }

    /// <summary>帳號範圍同稽核頁的帳號欄，含已停用的</summary>
    private FindScope AuditScope() => new(_clock.LocalToday(), Array.Empty<FindName>(), Array.Empty<FindName>(),
        _users.GetAll().OrderBy(u => u.Account, StringComparer.OrdinalIgnoreCase)
            .Select(u => new FindName(u.UserId, _displayNames.WithAccount(u.DisplayName, u.Account),
                NonEmpty(u.DisplayName, _displayNames.Of(u.DisplayName), u.Account, AccountNames.Canonical(u.Account)))).ToList(),
        _currentUser.UserId);

    private static List<string> NonEmpty(params string?[] names) =>
        names.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
}
