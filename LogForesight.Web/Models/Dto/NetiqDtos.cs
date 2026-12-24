using System.ComponentModel.DataAnnotations;

namespace LogForesight.Web.Models.Dto;

/// <summary>
/// NetIQ 連線與節流參數的顯示 DTO（§9）：對應 <see cref="LogForesight.Core.Models.NetiqOptions"/>
/// 的可調欄位，另補上更新者顯示名稱（即時解析，前端以 formatUserName 組「顯示名稱(帳號)」）。
/// 寫入走 <see cref="UpdateNetiqOptionsRequest"/>，與此 DTO 分開。
/// </summary>
public class NetiqOptionsDto
{
    public int QueryDelayMs { get; set; }
    public int PageSize { get; set; }
    public int MaxResultsPerJob { get; set; }
    public int TimeoutSeconds { get; set; }
    public int RetryCount { get; set; }
    public bool AllowInvalidCertificates { get; set; }
    /// <summary>信任的 Sentinel 憑證指紋（SHA-256）；空字串＝沒設</summary>
    public string TrustedCertificateSha256 { get; set; } = "";
    public int BackfillDays { get; set; }
    public int MaxParallelServers { get; set; }
    public int MaxParallelQueriesPerServer { get; set; }
    public bool ChatLiveFetchEnabled { get; set; }

    /// <summary>§13：掃描匯入使用離線示範資料（預設 false＝真實連線）</summary>
    public bool UseOfflineDemoData { get; set; }

    /// <summary>§13：此環境是否允許開啟離線示範資料（＝非 Production）。前端據此決定是否顯示開關。</summary>
    public bool CanUseOfflineDemo { get; set; }

    public DateTime? UpdatedAt { get; set; }
    public string? UpdatedByAccount { get; set; }
    public string? UpdatedByDisplayName { get; set; }

    /// <summary>回望天數有效上限（歷史資料保留天數）</summary>
    public int MaxBackfillDays { get; set; }
}

/// <summary>
/// 主機頁的 NetIQ 清單概況：可選的 Sentinel 名單，以及需要人處理的佇列數。
/// 佇列數不是統計儀表，是**待辦**——每一項都代表某些主機今晚不會被檢查、
/// 或檢查了卻沒有人看得到。
/// </summary>
public class NetiqOverviewDto
{
    public List<string> SentinelNames { get; set; } = new();

    /// <summary>尚未確定所屬 Sentinel（不進日常輪巡，待批次自動確認或人工指定）</summary>
    public int PendingAssignmentCount { get; set; }

    /// <summary>IP 衝突的組數（每組只有最早建立的那台會被輪巡）</summary>
    public int IpConflictCount { get; set; }

    /// <summary>未分組主機數（依授權模型只有 admin 看得到）</summary>
    public int UngroupedCount { get; set; }

    /// <summary>IP 衝突的明細，供畫面直接列出每組並提供處置</summary>
    public List<IpConflictGroupDto> IpConflicts { get; set; } = new();
}

public class IpConflictGroupDto
{
    public string IpAddress { get; set; } = string.Empty;

    /// <summary>依建立順序；第一台是實際會被輪巡的那台</summary>
    public List<IpConflictHostDto> Hosts { get; set; } = new();
}

public class IpConflictHostDto
{
    public long HostId { get; set; }
    public string HostName { get; set; } = string.Empty;
    public string? NetiqServer { get; set; }
    public string RoleDesc { get; set; } = string.Empty;

    /// <summary>false = 因 IP 衝突今晚不會被輪巡</summary>
    public bool IsPolled { get; set; }
}

public class AddNetiqHostRequest
{
    [Required(ErrorMessage = "請輸入 IP 位址")]
    [StringLength(45)]
    public string IpAddress { get; set; } = string.Empty;

    /// <summary>可留空＝待歸屬，由批次自動確認在哪一台 Sentinel 上</summary>
    [StringLength(50)]
    public string? NetiqServer { get; set; }

    [StringLength(500)]
    public string? RoleDesc { get; set; }

    /// <summary>'windows'（預設）| 'linux'。只套用在新增的主機，既有主機沿用原值</summary>
    public string Os { get; set; } = "windows";

    /// <summary>'core'／'standard'（預設）／'test'（回饋十九輪批次G，選填）。只套用在新增的主機，既有主機沿用原值</summary>
    public string? Tier { get; set; }
}

public class BulkAddNetiqHostsRequest
{
    /// <summary>可留空＝整批都待歸屬</summary>
    [StringLength(50)]
    public string? NetiqServer { get; set; }

    /// <summary>一行一台，格式 <c>IP[,角色描述]</c>；`#` 開頭為註解、空行忽略</summary>
    [Required(ErrorMessage = "請貼上主機清單")]
    public string Lines { get; set; } = string.Empty;

    /// <summary>'windows'（預設）| 'linux'——整批同一種作業系統，混合平台請分兩批貼上。只套用在新增的主機，既有主機沿用原值</summary>
    public string Os { get; set; } = "windows";

    /// <summary>'core'／'standard'（預設）／'test'（回饋十九輪批次G，選填）——整批同一個分級。只套用在新增的主機，既有主機沿用原值</summary>
    public string? Tier { get; set; }
}

/// <summary>
/// 批次貼上的結果。**不合法的行不會擋下整批**（沿用 txt 清單「警告並略過」的語意），
/// 但每一行為什麼被略過都要講清楚——否則使用者只知道「少了幾台」，卻不知道是哪幾台。
/// </summary>
public class BulkAddResultDto
{
    public int AddedCount { get; set; }
    public int UpdatedCount { get; set; }
    public List<BulkAddLineDto> Skipped { get; set; } = new();

    /// <summary>原本停用（含孤兒）、這次被重新啟用的主機名稱</summary>
    public List<string> Reactivated { get; set; } = new();
}

public class BulkAddLineDto
{
    public int LineNumber { get; set; }
    public string RawLine { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
}

public class SetHostActiveRequest
{
    public bool Active { get; set; }
}

// ── 主動探索匯入（docs/archive/HISTORY.md §1）───────────────────────────────

public class NetiqScanRequest
{
    [Required]
    public string Server { get; set; } = string.Empty;

    /// <summary>網段前綴（如「192.168.0」）或 CIDR（如「192.168.0.0/24」）。**必填**——
    /// 探索是「掃一個網段」而不是盲掃全站（docs/NETIQ-API-REFERENCE.md §3.4：全站事件量實測單台
    /// Sentinel 近 24h 達 2400 萬筆，任何固定窗口涵蓋率都很差）。格式規則見
    /// <c>SentinelQueryBuilder.NormalizeSubnetPrefix</c>。</summary>
    [Required(ErrorMessage = "請輸入要掃描的網段")]
    [StringLength(20)]
    public string SubnetPrefix { get; set; } = string.Empty;

    /// <summary>掃描粒度（選填）："24"（預設）、"25"、"26"（或 "/24"、"/25"、"/26"）。
    /// 無法解析或缺席時一律退回 /24。</summary>
    public string? Granularity { get; set; }

    /// <summary>同時併發幾個查詢（選填）：1（預設，單一查詢）~3。
    /// 併發會同時對這台 Sentinel 開多條查詢（各自獨立登入），只掃單一網段時沒有作用。</summary>
    [Range(1, 3, ErrorMessage = "併發查詢數必須介於 1~3")]
    public int? Concurrency { get; set; }
}

public class NetiqScanJobDto
{
    public string JobId { get; set; } = string.Empty;

    /// <summary>啟動這個掃描時鎖定的 Sentinel 與網段——前端續看前要比對「是不是同一台」，
    /// 不同台就不能接手（否則舊結果會配上新選 Sentinel 的 OS 預設值匯入）。</summary>
    public string ServerName { get; set; } = string.Empty;
    public string SubnetPrefix { get; set; } = string.Empty;
    /// <summary>running / completed / failed / canceled</summary>
    public string Status { get; set; } = string.Empty;
    public string Stage { get; set; } = string.Empty;
    public int HostsFound { get; set; }
    public NetiqScanResultDto? Result { get; set; }
    public string? Error { get; set; }
}

public class NetiqScanResultDto
{
    public string Token { get; set; } = string.Empty;
    public string Server { get; set; } = string.Empty;
    public int TotalCount { get; set; }
    public List<NetiqSubnetDto> Subnets { get; set; } = new();

    /// <summary>人看的涵蓋範圍說明，精靈直接顯示——網段範圍掃描只涵蓋「窗口內有事件回報」的主機，
    /// 這個限制必須顯性告知，不能讓人誤以為是網段的完整名單。</summary>
    public string CoverageNote { get; set; } = string.Empty;

    /// <summary>需要人工留意的異常（如查詢被截斷）。非空時精靈要以醒目樣式顯示。</summary>
    public List<string> Warnings { get; set; } = new();
}

public class NetiqSubnetDto
{
    public string Cidr { get; set; } = string.Empty;
    public int TotalCount { get; set; }
    public int ExistingCount { get; set; }

    /// <summary>與「因 Sentinel 移除而停用」的主機重疊——匯入即復活重綁</summary>
    public int OrphanOverlapCount { get; set; }

    public List<NetiqScanHostDto> Hosts { get; set; } = new();
}

public class NetiqScanHostDto
{
    public string HostName { get; set; } = string.Empty;
    public string IpAddress { get; set; } = string.Empty;

    /// <summary>已登錄的既有主機（再勾＝更新顯示名/Sentinel 歸屬）</summary>
    public bool Exists { get; set; }

    /// <summary>已登錄、但目前停用（Exists 同時為 true）；匯入會重新啟用它</summary>
    public bool Inactive { get; set; }

    /// <summary>與停用的孤兒主機重疊（原屬某 Sentinel、因移除而停用）</summary>
    public bool OrphanOverlap { get; set; }

    /// <summary>OrphanOverlap 時：原本所屬的 Sentinel 名稱</summary>
    public string? OrphanedFrom { get; set; }

    /// <summary>已併入別台主機（此時 Exists、OrphanOverlap 皆為 false；匯入會忽略它）</summary>
    public bool Merged { get; set; }
}

public class NetiqImportRequest
{
    [Required]
    public string Token { get; set; } = string.Empty;

    /// <summary>使用者勾選要匯入的 IP（＝HostName）</summary>
    public List<string> SelectedIps { get; set; } = new();

    /// <summary>
    /// 各網段的群組指派（docs/archive/HISTORY.md 定案 8）。勾選主機所在的每個網段
    /// 都要有一筆（不分組送 skip）；只影響本次新增的主機，既有主機的群組一律不動。
    /// </summary>
    public List<NetiqSubnetGroupAssignment> GroupAssignments { get; set; } = new();

    /// <summary>
    /// 本次匯入的主機作業系統（docs/LINUX-RULES.md §3）。**只套用在本次新增的主機**——
    /// 既有主機（含復活的孤兒）的 OS 一律不動，與群組指派同一原則：匯入不是隱性改設定。
    ///
    /// 目前無法自 Sentinel 事件自動判別 OS（要等 probe 確認有無可判別欄位），所以由人在精靈
    /// 上選；混合平台的網段請分兩次掃描匯入。
    /// </summary>
    public string Os { get; set; } = WebHost.OsWindows;

    /// <summary>
    /// 本次匯入的主機分級（回饋十九輪批次G，選填）。**只套用在本次新增的主機**，同 <see cref="Os"/> 原則。
    /// 省略＝standard（一般）。
    /// </summary>
    public string? Tier { get; set; }
}

/// <summary>單一網段的群組指派方式</summary>
public class NetiqSubnetGroupAssignment
{
    [Required]
    public string Cidr { get; set; } = string.Empty;

    /// <summary>skip（未分組）| existing（用 HostGroupId）| new（用 NewGroupName 建立）；必填</summary>
    public string Mode { get; set; } = "";

    public long? HostGroupId { get; set; }

    [StringLength(100)]
    public string? NewGroupName { get; set; }
}

/// <summary>NetIQ 掃描匯入的即時套用結果（定案 7：不再有排入/取消的中間狀態）</summary>
public class NetiqImportResultDto
{
    public string ServerName { get; set; } = string.Empty;
    public int Added { get; set; }
    public int Updated { get; set; }
    public int Revived { get; set; }

    /// <summary>本次勾選且已落盤的主機台數</summary>
    public int ImportedCount { get; set; }

    /// <summary>這些主機（依實際落盤狀態）分布在幾個不同群組</summary>
    public int GroupCount { get; set; }

    /// <summary>這些主機中未分組的台數</summary>
    public int UngroupedCount { get; set; }

    /// <summary>本次新增的主機被放進的主機群組（不含未分組）；精靈據此授權使用者群組</summary>
    public List<long> AssignedGroupIds { get; set; } = new();

    /// <summary>上面那些群組的名稱（完成畫面用）</summary>
    public List<string> AssignedGroupNames { get; set; } = new();
}

// ── 連線與節流參數（「系統管理 > NetIQ 維護」頁）───────────────────────────
// 讀取回傳上方的 NetiqOptionsDto（NetiqOptions 的可調欄位，另補更新者顯示名稱、
// CanUseOfflineDemo 與回望天數有效上限）；寫入走下面的 UpdateNetiqOptionsRequest。

public class UpdateNetiqOptionsRequest
{
    [Range(0, 60_000)]
    public int QueryDelayMs { get; set; }

    [Range(1, 5000)]
    public int PageSize { get; set; }

    [Range(1, 10_000_000)]
    public int MaxResultsPerJob { get; set; }

    [Range(1, 3600)]
    public int TimeoutSeconds { get; set; }

    [Range(0, 20)]
    public int RetryCount { get; set; }

    public bool AllowInvalidCertificates { get; set; }

    /// <summary>null＝沿用既有值；空字串＝清除。可填多個指紋（逗號、分號或換行分隔）；格式見 <c>ServerCertificateTrust.TryNormalize</c></summary>
    [StringLength(1200)]
    public string? TrustedCertificateSha256 { get; set; }

    /// <summary>正式環境的預期值是 1（只查前一天）；上限見
    /// <see cref="NetiqOptions.MaxBackfillDaysLimit"/>——回望窗口與趨勢基線窗口是兩件事</summary>
    [Range(1, NetiqOptions.MaxBackfillDaysLimit)]
    public int BackfillDays { get; set; }

    /// <summary>docs/archive/FEEDBACK-3-PLAN.md #2：同時處理幾台 Sentinel，1＝完全依序處理。
    /// 上限見 <see cref="NetiqOptions.MaxParallelServersLimit"/>（docs/archive/FEEDBACK-12-PLAN.md §二：
    /// 分析與站台同行程，這是行程架構上限，不是效能旋鈕）</summary>
    [Range(1, NetiqOptions.MaxParallelServersLimit)]
    public int MaxParallelServers { get; set; }

    /// <summary>回饋十三輪 D：單一 Sentinel 內部同時開幾條批次查詢，1＝完全依序處理。
    /// 上限見 <see cref="NetiqOptions.MaxParallelQueriesPerServerLimit"/>（與 MaxParallelServers
    /// 同一個「行程架構上限，不是效能旋鈕」的理由）</summary>
    [Range(1, NetiqOptions.MaxParallelQueriesPerServerLimit)]
    public int MaxParallelQueriesPerServer { get; set; }

    /// <summary>docs/archive/FEEDBACK-4-PLAN.md §5：詢問 AI 詢問當下是否向 Sentinel 即時查詢現場事件</summary>
    public bool ChatLiveFetchEnabled { get; set; }

    /// <summary>§13：掃描匯入使用離線示範資料（僅非 Production 可開，Update 在 Production 拒絕）</summary>
    public bool UseOfflineDemoData { get; set; }
}
