namespace LogForesight.Core.Models;

/// <summary>
/// 受監控的主機（↔ lf_hosts）。
///
/// **身分是 <see cref="HostId"/>**（分析紀錄以它關聯，見 <see cref="DailyAnalysisRecord.HostId"/>），
/// <see cref="HostName"/> 則是登錄用的自然鍵：CSV 匯入與批次 <see cref="IHostStore.Touch"/>
/// 以它 upsert，但改名不影響任何既有紀錄的歸戶。
/// </summary>
public class WebHost
{
    public long HostId { get; set; }

    /// <summary>
    /// 登錄識別字串：本機為 Environment.MachineName；NetIQ 來源為清單登錄時輸入的字串
    /// （通常是 IP）。upsert 與比對不分大小寫。
    /// </summary>
    public string HostName { get; set; } = string.Empty;

    /// <summary>
    /// Sentinel 事件回報的主機名稱，由批次回填（NetIQ 來源專用；本機來源為 null——
    /// 那邊的 <see cref="HostName"/> 本來就是機器名）。
    /// **純顯示屬性**：NetIQ 主機以 IP 登錄，光看清單認不出是哪台機器，這個欄位補上人看得懂的名字。
    /// </summary>
    public string? DisplayName { get; set; }

    /// <summary>
    /// 最近已知 IP。**主要是顯示用線索**，人在辨認新舊主機時最實用——
    /// 主機識別本身採純人工綁定，不靠這一欄（2026-07-21 定案）。
    ///
    /// 唯一的程式比對消費端是 PRTG device 的主機對應（<c>PrtgHostMapper</c>）：
    /// 它拿這一欄去對 PRTG 鏡像的 device IP，結果只寫進 PRTG 側的對應表，
    /// **不參與主機身分判定、也不回寫主機主檔**，所以上面那條定案不受影響。
    /// </summary>
    public string? IpAddress { get; set; }

    public DateTime? IpUpdatedAt { get; set; }

    /// <summary>
    /// 所屬 Sentinel 的 PK（識別鍵；本機來源為 null）。null 且 Source='netiq'＝待歸屬。
    /// Sentinel 改名不影響這個欄位——routing 靠 PK，同 HostId 的前例（docs/archive/HISTORY.md 定案 4）。
    /// </summary>
    public long? SentinelId { get; set; }

    /// <summary>
    /// 所屬 Sentinel 的名稱快照（**純顯示屬性**，不再是識別鍵）。
    /// 隨 <see cref="SentinelId"/> 變動同步更新，寫入端不得單獨改這個欄位而不動 SentinelId。
    /// </summary>
    public string? NetiqServer { get; set; }

    /// <summary>伺服器角色描述，同一事件在 AD 網域控制站與檔案伺服器上的嚴重性不同</summary>
    public string RoleDesc { get; set; } = string.Empty;

    /// <summary>'local'（本機直讀）| 'netiq'（自 Sentinel 取得）</summary>
    public string Source { get; set; } = "local";

    /// <summary>
    /// 'windows'（預設）| 'linux'。決定批次端套用哪個平台的規則面（docs/LINUX-RULES.md §3）：
    /// 本機來源恆 windows（行為零改變）；NetIQ 來源由匯入精靈/主機頁維護，
    /// 能從 Sentinel 事件自動判別時預填，不能判別則需人工選擇，不做猜測預設。
    /// 寫入前一律經 <see cref="NormalizeOs"/>，儲存值恆為小寫。
    /// </summary>
    public string Os { get; set; } = OsWindows;

    public const string OsWindows = "windows";
    public const string OsLinux = "linux";

    /// <summary>
    /// 把外部輸入的 OS 值正規化成儲存用的小寫值；不合法時回 null 交由呼叫端擋下。
    ///
    /// **單點正規化的理由**：OS 值有四條寫入路徑（主機頁編輯、NetIQ 單筆/批次登錄、CSV 匯入、
    /// 掃描精靈），各自比對字串就會出現「CSV 填 Windows 被拒、填 windows 才過」這種只有踩到才知道的差異；
    /// 而且儲存值大小寫不一致會讓後續 <c>Os == "linux"</c> 的比對靜默失準。
    /// </summary>
    public static string? NormalizeOs(string? value)
    {
        var normalized = value?.Trim().ToLowerInvariant();
        return normalized is OsWindows or OsLinux ? normalized : null;
    }

    public bool Active { get; set; } = true;

    /// <summary>
    /// 人工綁定新舊主機後的墓碑指標：這台已併入哪一台。
    /// 保留舊列而不刪除，歷史才追溯得到「這台曾經叫什麼」，綁錯也能反向修復。
    /// </summary>
    public long? MergedInto { get; set; }

    /// <summary>最近一次分析紀錄的寫入時間——儀表板「無回報主機」告警的依據</summary>
    public DateTime? LastReportAt { get; set; }

    /// <summary>
    /// 建立時間。用途：剛匯入的主機在第一次批次跑完前 <see cref="LastReportAt"/> 必為空，
    /// 未滿一個批次週期不列入「無回報主機」告警,避免整批匯入即告警洪水（定案 9）。
    /// </summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>所屬主機群組（↔ lf_host_group_members）</summary>
    public List<long> GroupIds { get; set; } = new();

    /// <summary>
    /// 負責人（↔ lf_host_owners，可多人）。
    /// **是第二條授權路徑**（回饋十一輪 §2b）：負責人自動取得所負責主機的檢視權（與部門群組授權
    /// 是聯集關係，見 VisibilityService.GetVisibleHostIds），並隱含具備處理狀態維護權限
    /// （見 UserCapabilityResolver.IsHostOwner）。另外的用途是處理人指派時的預設值與排序。
    /// </summary>
    public List<long> OwnerUserIds { get; set; } = new();

    /// <summary>
    /// 因所屬 Sentinel 自設定移除而被**系統**停用時，記下原本的 Sentinel 名稱（docs/archive/HISTORY.md §1.7）。
    /// null＝不是這種情況（含管理員手動停用）。
    ///
    /// 為什麼要獨立欄位而不從「Active=false ＋ NetiqServer 不在設定」推導：要把**系統停用**
    /// 與**人工停用**分開。人工停用代表人已表態不要這台，汰換 Sentinel 時不得替人反悔自動復活；
    /// 只有帶此標記的主機才進 NetIQ 匯入精靈的「重疊」分類、被建議一鍵復活重綁。
    /// </summary>
    public string? OrphanedFromSentinel { get; set; }

    /// <summary>
    /// NetIQ 批次專用（回饋十四輪 B1）：這台主機的單日事件量持續撞上單一 Sentinel job 的
    /// <see cref="NetiqOptions.MaxResultsPerJob"/> 上限，即使單獨查詢也會被截斷，需要靠
    /// <c>NetiqPipelineService</c> 的二分重查才收斂得完。標記後分批時直接讓這台主機獨立成
    /// 單台批次，不必每天都從整批大小重新二分收斂到它——省下 log₂ 深度的查詢次數。
    /// 由批次自動維護（單獨查詢仍截斷時設定；不再截斷且遠低於上限時清除），Web 不提供編輯。
    /// </summary>
    public bool IsHighVolume { get; set; }

    /// <summary>
    /// 主機分級（回饋十九輪批次G）：'core'（核心）| 'standard'（一般，預設）| 'test'（測試）。
    /// 純人工分類——不影響規則面或批次行為（不像 <see cref="Os"/> 會改套用哪個平台的規則），
    /// 只供 PriorityScore 的 tierW 權重與清單/詳情頁徽章使用。寫入前一律經
    /// <see cref="NormalizeTier"/>，儲存值恆為小寫（同 <see cref="NormalizeOs"/> 慣例）。
    /// </summary>
    public string Tier { get; set; } = TierStandard;

    public const string TierCore = "core";
    public const string TierStandard = "standard";
    public const string TierTest = "test";

    /// <summary>把外部輸入的分級值正規化成儲存用的小寫值；不合法時回 null 交由呼叫端擋下（同 <see cref="NormalizeOs"/>）</summary>
    public static string? NormalizeTier(string? value)
    {
        var normalized = value?.Trim().ToLowerInvariant();
        return normalized is TierCore or TierStandard or TierTest ? normalized : null;
    }

    /// <summary>完整複本（清單另建）：store 回傳的是共用快照，不可原地修改</summary>
    public WebHost Copy()
    {
        var copy = (WebHost)MemberwiseClone();
        copy.GroupIds = new List<long>(GroupIds);
        copy.OwnerUserIds = new List<long>(OwnerUserIds);
        return copy;
    }

    /// <summary>
    /// 把維護端寫得到的欄位套到既有列。LastReportAt、DisplayName 與 MergedInto 刻意不覆寫：
    /// 前兩者是批次的職責（Web 不知道 Sentinel 回報了什麼名字），後者只能經 Merge/Unmerge 設定。
    /// </summary>
    public void CopyEditableFrom(WebHost source)
    {
        HostName = source.HostName;
        IpAddress = source.IpAddress;
        IpUpdatedAt = source.IpUpdatedAt;
        SentinelId = source.SentinelId;
        NetiqServer = source.NetiqServer;
        RoleDesc = source.RoleDesc;
        Source = source.Source;
        Os = source.Os;
        Tier = source.Tier;
        Active = source.Active;
        GroupIds = source.GroupIds;
        OwnerUserIds = source.OwnerUserIds;
        OrphanedFromSentinel = source.OrphanedFromSentinel;
    }
}

/// <summary>主機群組（↔ lf_host_groups）。維度不限於部門，也可以是 DMZ、DB 伺服器等分類</summary>
public class HostGroup
{
    public long GroupId { get; set; }

    public string GroupName { get; set; } = string.Empty;

    public bool Active { get; set; } = true;
}

/// <summary>
/// 授權對應（↔ lf_group_access）：**使用者群組 → 主機群組**，多對多。
/// 一個主機群組可被多個使用者群組授權，一個使用者群組也可看多個主機群組。
/// </summary>
public class GroupAccess
{
    public long UserGroupId { get; set; }

    public long HostGroupId { get; set; }

    public DateTime GrantedAt { get; set; }
}
