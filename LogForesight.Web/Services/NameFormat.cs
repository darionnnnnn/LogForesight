using LogForesight.Core.Models;
using LogForesight.Web.Models;

namespace LogForesight.Web.Services;

/// <summary>
/// 名稱清單顯示的共用小工具（原本各 Service 各自寫一份逐字相同的版本）。
///
/// <see cref="DayHandlingCommandService"/> 的「未指定」與匯入器（UserCsvImporter／HostCsvImporter）
/// 的「(未知:{id})」是刻意不同的文字，不在此統一——那是各自情境的既有措辭，不是疏漏。
/// </summary>
internal static class NameFormat
{
    /// <summary>清單轉顯示字串：空清單顯示「（無）」，否則以「、」串接</summary>
    public static string Join(List<string> names) => names.Count == 0 ? "（無）" : string.Join("、", names);

    /// <summary>使用者（及交辦單畫面上的群組）已刪除時的唯一顯示文字。</summary>
    public const string Deleted = "（已刪除）";

    /// <summary>使用者顯示為「顯示名稱(帳號)」；查無使用者（已刪除）一律顯示 <see cref="Deleted"/>，不帶 id。</summary>
    public static string UserLabel(IUserDisplayNameService displayNames, WebUser? user) =>
        user == null ? Deleted : displayNames.WithAccount(user.DisplayName, user.Account);

    /// <summary>只含顯示名稱（不帶帳號）的版本，供兼作比對鍵的清單使用；查無使用者顯示 <see cref="Deleted"/>。</summary>
    public static string UserNameOnly(IUserDisplayNameService displayNames, WebUser? user) =>
        user == null ? Deleted : displayNames.Of(user.DisplayName);

    /// <summary>單一 id 查無對應名稱時的顯示回退</summary>
    public static string OrDeleted(string? name, long id) => name ?? $"(已刪除:{id})";


    /// <summary>id 清單逐一解析為名稱清單，查無對應項目時以「(已刪除:{id})」回退</summary>
    public static List<string> ResolveNames<T>(
        IEnumerable<long> ids, IReadOnlyDictionary<long, T> byId, Func<T, string> nameSelector) =>
        ids.Select(id => byId.TryGetValue(id, out var entity) ? nameSelector(entity) : $"(已刪除:{id})").ToList();

    /// <summary>
    /// 負責人清單只擋「這次新加入」的停用使用者（主機負責人與問題負責人共用）：原本掛著的已停用者
    /// 若也擋，改其他人時整筆會被拒，使用者無從下手。呼叫前要先以 <see cref="EnsureAllKnown{T}"/> 確認都存在。
    /// </summary>
    public static void EnsureNoNewInactive(
        List<long> requestedIds, IEnumerable<long> currentIds, IReadOnlyDictionary<long, WebUser> users)
    {
        var newlyInactive = requestedIds.Except(currentIds).Where(id => !users[id].Active)
            .Select(id => users[id].Account).ToList();
        if (newlyInactive.Count > 0)
            throw DomainException.Validation($"指定的使用者已停用：{Join(newlyInactive)}。");
    }

    /// <summary>
    /// 驗證 id 清單全部存在於 known 中，否則丟出驗證例外列出不存在的 id
    /// （4 處「SetXxx」寫入方法逐字相同的前置檢查：UserAdminService.SetUserGroups／
    /// HostAdminService.SetHostGroups／SetHostOwners／GroupAdminService.SetAccess）。
    /// </summary>
    public static void EnsureAllKnown<T>(List<long> requestedIds, IReadOnlyDictionary<long, T> known, string label)
    {
        var unknown = requestedIds.Where(id => !known.ContainsKey(id)).ToList();
        if (unknown.Count > 0)
            throw DomainException.Validation($"指定的{label}不存在（ID：{string.Join("、", unknown)}）。");
    }
}
