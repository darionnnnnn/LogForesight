namespace LogForesight.Core.Persistence;

/// <summary>
/// 主機的讀寫（↔ lf_hosts ＋ lf_host_group_members ＋ lf_host_owners）。
///
/// **這是唯一由批次與 Web 共同寫入的 store**（docs/WEB-SPEC.md §10.2），
/// 因此職責切得很清楚：
/// - 批次只呼叫 <see cref="Touch"/>（登記主機存在、更新最近回報時間）
/// - Web 呼叫 <see cref="SaveByName"/>／<see cref="SetOwners"/> 維護其餘欄位
///
/// 分開的理由：批次每晚執行，如果它走一般的 Upsert，就會用自己不知道的空值
/// 蓋掉 Web 維護的角色描述、群組與負責人。
/// </summary>
public interface IHostStore
{
    List<WebHost> GetAll();

    /// <summary>Capture a bounded immutable catalogue view for PRTG and visibility consumers.</summary>
    PrtgHostSnapshot CapturePrtgSnapshot()
    {
        var before = DataVersion;
        var hosts = GetAll();
        var after = DataVersion;
        if (before != after)
            throw new InvalidDataException("Host catalogue changed while its compatibility snapshot was being captured.");
        return PrtgHostSnapshot.FromWebHosts(hosts, after);
    }

    /// <summary>Capacity-aware snapshot hook. Production HostStore reserves and validates raw JSON before materializing it.</summary>
    PrtgHostSnapshot CapturePrtgSnapshot(LogForesight.Core.Service.PrtgCalibrationCaptureBudget budget)
    {
        var snapshot = CapturePrtgSnapshot();
        budget.Charge(snapshot.Hosts.Count * 1024L, "bounded compatibility host snapshot");
        return snapshot;
    }

    /// <summary>
    /// 主機資料的版本；內容每被寫入一次就前進（回饋二十七輪作業 F）。
    /// 供上層快取判定「用主機清單建出來的索引要不要重建」——刻意探測版本而不設 TTL：
    /// 主機清單是授權可見範圍的來源，過期快取會讓人看到不該看的主機
    /// （與 JsonBlobCollection 的讀取快取同一個理由、同一個探測點）。
    /// </summary>
    long DataVersion { get; }

    WebHost? Get(long hostId);

    /// <summary>依主機名稱查詢（不分大小寫）</summary>
    WebHost? FindByName(string hostName);

    /// <summary>
    /// 依 HostName 自然鍵新增或更新，會覆寫描述性欄位、不比對版本，只供測試準備資料；
    /// 正式碼走 <see cref="SaveByName"/>（臨界區內取最新值再改，不會蓋掉別人剛存的）。
    /// </summary>
    WebHost Upsert(WebHost host);

    /// <summary>
    /// 「查同名、判斷、寫入」在同一個臨界區內完成。<paramref name="build"/> 收到同名的現有列（沒有為 null）
    /// 與整份清單，回傳要寫入的內容；擲例外＝什麼都不寫。臨界區內不得再讀任何 store。
    /// 寫入欄位的保留規則同 <see cref="WebHost.CopyEditableFrom"/>。
    /// </summary>
    HostSaveResult SaveByName(string hostName, Func<WebHost?, IReadOnlyList<WebHost>, WebHost> build) =>
        MutateBatch(hosts =>
        {
            var existing = hosts.FirstOrDefault(h => string.Equals(h.HostName, hostName, StringComparison.OrdinalIgnoreCase));
            var before = existing?.Copy();
            var host = build(existing, hosts);
            if (existing == null)
            {
                host.HostId = hosts.Count == 0 ? 1 : hosts.Max(h => h.HostId) + 1;
                if (host.CreatedAt == default) host.CreatedAt = DateTime.Now;
                hosts.Add(host);
                return new HostSaveResult(null, host);
            }
            existing.CopyEditableFrom(host);
            return new HostSaveResult(before, existing);
        });

    /// <summary>
    /// 批次專用：登記主機存在並更新最近回報時間。
    /// 主機不存在則建立（只填 HostName／Source／LastReportAt），存在則**只更新
    /// LastReportAt**，不動 Web 維護的任何欄位。
    /// </summary>
    WebHost Touch(string hostName, DateTime reportedAt, string source = "local");

    /// <summary>
    /// 批次專用（NetIQ 來源）：更新最近回報時間與 Sentinel 回報的顯示名稱。
    ///
    /// 與 <see cref="Touch"/> 分開的兩個理由：NetIQ 主機由 Web 清單維護、**必定已經存在**，
    /// 所以以 HostId 定位而不是用名稱建立（用名稱建立會在 admin 打錯字時默默多出一台幽靈主機）；
    /// 以及它多回填一個 <see cref="WebHost.DisplayName"/>。同樣不動任何 Web 維護欄位。
    ///
    /// 主機不存在時回 null 並安靜略過——清單項目剛被刪除的競態，不該讓當晚分析中斷。
    /// </summary>
    WebHost? TouchNetiq(long hostId, string? displayName, DateTime reportedAt);

    /// <summary>
    /// 批次專用（回饋十四輪 B1）：更新 <see cref="WebHost.IsHighVolume"/> 跨日記憶旗標。
    /// 主機不存在時安靜略過——旗標本來就是最佳化提示，不是必須成立的不變量。
    /// </summary>
    void SetHighVolume(long hostId, bool isHighVolume);

    /// <summary>
    /// 批次專用：一次 Mutate 完成多台主機的群組指派（docs/archive/FEEDBACK-5-PLAN.md §8）。
    /// <paramref name="replace"/>=true 時整批改為僅 <paramref name="groupIds"/>；
    /// false 時與既有群組取聯集（加入）。已併入其他主機（MergedInto 非 null）的
    /// 主機略過（群組對墓碑紀錄無意義），回傳於結果的 Skipped。
    ///
    /// 不是逐台儲存的原因：那是 N 次獨立的 blob 讀改寫，
    /// 批次端點要的是勾選 50 台時只有一次寫入。
    /// </summary>
    HostGroupsBatchResult SetGroupsBatch(IEnumerable<long> hostIds, IEnumerable<long> groupIds, bool replace);

    void SetOwners(long hostId, IEnumerable<long> userIds);

    /// <summary>
    /// 人工綁定：把 <paramref name="sourceHostId"/> 併入 <paramref name="targetHostId"/>。
    /// 來源主機標記 MergedInto＋停用（留墓碑，不刪除），綁錯時可用 <see cref="Unmerge"/> 修復。
    ///
    /// **描述性欄位搬移**：目標的角色描述／群組／負責人／顯示名／IP／Sentinel 若是空的，
    /// 自來源帶入；目標已有值則保留目標的，不覆蓋。沒有這一步的話，把「CSV 預先登錄、
    /// 已設好群組與負責人的那一列」併入「NetIQ 剛回報、什麼都還沒設的那一列」，
    /// 結果會是群組全掉——而且要等到有人發現「怎麼大家都看不到這台主機了」才知道。
    ///
    /// 搬移是**複製不是移動**：來源保留自己的值，所以 <see cref="Unmerge"/> 能完整還原來源；
    /// 目標則保留當時帶入的值（解除後若不合適，由人工再調整）。
    /// </summary>
    void Merge(long sourceHostId, long targetHostId);

    /// <summary>
    /// 解除人工綁定：清除墓碑標記並恢復啟用。綁錯時的反向修復路徑——
    /// 「留墓碑不刪除」的設計要能真的救得回來，才不只是一句安慰。
    /// </summary>
    void Unmerge(long hostId);

    /// <summary>
    /// 批次專用（回饋十七輪批次D）：一次 Mutate 完成任意一批主機異動，取代逐台呼叫
    /// <see cref="Upsert"/>／<see cref="Get"/> 各自整份 blob 讀改寫——與 <see cref="SetGroupsBatch"/>
    /// 同一個理由（勾選／匯入 N 台主機時，要的是一次寫入而非 N 次）。
    /// <paramref name="mutation"/> 直接對傳入的清單就地操作（新增用 <c>list.Add</c>，
    /// 修改既有項用 <c>FirstOrDefault</c> 找到後改欄位，不必呼叫 Upsert）。
    /// </summary>
    TResult MutateBatch<TResult>(Func<List<WebHost>, TResult> mutation);

    /// <summary>同上，無回傳值版本（呼叫端不需要結果時不必自己塞假的 TResult）</summary>
    void MutateBatch(Action<List<WebHost>> mutation);
}

/// <summary><see cref="IHostStore.SetGroupsBatch"/> 的結果：實際套用與略過的主機各自清單</summary>
public class HostGroupsBatchResult
{
    public List<WebHost> Updated { get; set; } = new();
    public List<WebHost> Skipped { get; set; } = new();
}

/// <summary>主機群組的讀寫（↔ lf_host_groups）</summary>
public interface IHostGroupStore
{
    List<HostGroup> GetAll();

    HostGroup? Get(long groupId);

    HostGroup? FindByName(string groupName);

    HostGroup Upsert(HostGroup group);

    void Delete(long groupId);
}

/// <summary>
/// 授權對應的讀寫（↔ lf_group_access）。
/// 授權筆數少、查詢一律整份讀出後在記憶體比對，介面因此保持極簡。
/// </summary>
public interface IGroupAccessStore
{
    List<GroupAccess> GetAll();

    /// <summary>整組取代某使用者群組可存取的主機群組</summary>
    void SetForUserGroup(long userGroupId, IEnumerable<long> hostGroupIds);

    /// <summary>
    /// 增減式寫入：在同一次讀改寫內，以「當下」的授權狀態套用 <paramref name="grant"/> 與 <paramref name="revoke"/>。
    /// 不吃整份清單，兩個各持舊畫面的管理員才不會互相覆蓋。已存在的再授權、本來沒有的再收回都不算變更。
    /// </summary>
    GroupAccessChange ApplyChange(long userGroupId, IReadOnlyCollection<long> grant, IReadOnlyCollection<long> revoke);

    /// <summary>整份取代（CSV 匯入 group_access.csv 的全量取代語意）</summary>
    void ReplaceAll(IEnumerable<GroupAccess> accesses);
}

/// <summary><see cref="IGroupAccessStore.ApplyChange"/> 的結果：實際增加、實際收回與套用後的完整清單</summary>
public sealed record GroupAccessChange(List<long> Added, List<long> Removed, List<long> Final);

/// <summary><see cref="IHostStore.SaveByName"/> 的結果：寫入前的快照（新增時為 null）與寫入後的物件。</summary>
public sealed record HostSaveResult(WebHost? Before, WebHost After);

/// <summary>
/// 單一主機的版本：使用者改得到的欄位的雜湊，不新增欄位。
/// 回報時間、顯示名稱、是否大量由批次改動，IP 更新時間跟著 IP 走，Sentinel 名稱隨 Sentinel 改名同步，都不參與。
/// </summary>
public static class HostVersion
{
    public static string Of(WebHost host)
    {
        static string Ids(IEnumerable<long> ids) => string.Join(',', ids.Distinct().OrderBy(id => id));
        var text = string.Join('\n',
            host.IpAddress ?? "", host.SentinelId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "",
            host.RoleDesc ?? "", host.Os ?? "", host.Tier ?? "", host.Active ? "1" : "0",
            host.MergedInto?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "",
            Ids(host.GroupIds), Ids(host.OwnerUserIds));
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(text)), 0, 8);
    }
}
