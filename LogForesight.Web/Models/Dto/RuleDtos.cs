using System.ComponentModel.DataAnnotations;
using LogForesight.Core.Service;

namespace LogForesight.Web.Models.Dto;

public class RuleDto
{
    public string Id { get; set; } = string.Empty;

    /// <summary>
    /// 這條規則目前的版本（內容雜湊）。開啟編輯時帶著它，儲存時放進 <see cref="SaveRuleRequest.Version"/>；
    /// 伺服器當下的版本不同就整筆拒絕（409）。只有這條規則自己的內容變動才會改版本。
    /// </summary>
    public string Version { get; set; } = string.Empty;

    public string Origin { get; set; } = string.Empty;
    public bool Enabled { get; set; }

    /// <summary>規則代碼已移除時的說明（只能保持停用）；一般規則為 null。</summary>
    public string? RetiredNote { get; set; }

    /// <summary>'windows'（預設）| 'linux'——決定下面用哪組比對欄位（docs/LINUX-RULES.md）</summary>
    public string Platform { get; set; } = "windows";

    /// <summary>
    /// 比對順序（回饋十五輪 B-1）：同平台規則在儲存清單中的序位（1-based，含停用規則）——
    /// FindRule／FindLinuxRule 依清單順序取第一個命中的規則，這是唯讀顯示值，本頁不支援調整
    /// （新規則一律加在最後，見 RuleAdminService 的 Save 邏輯）。
    /// </summary>
    public int MatchOrder { get; set; }

    public string SourcePattern { get; set; } = string.Empty;
    public List<int> EventIds { get; set; } = new();
    public bool MatchAllEventIds { get; set; }

    // ── Linux 專用比對欄位 ─────────────────────────────────────────────
    public string ProgramPattern { get; set; } = string.Empty;
    public string EventNamePattern { get; set; } = string.Empty;
    public List<string> MessagePatterns { get; set; } = new();

    // ── PRTG 專用比對欄位 ─────────────────────────────────────────────
    public string? PrtgRuleCode { get; set; }
    public int PrtgThreshold { get; set; }
    /// <summary>PRTG 規則適用的 sensor 分類；null＝不限分類</summary>
    public string? PrtgSensorCategory { get; set; }
    public PrtgDiskTrendThresholds? PrtgDiskTrendThresholds { get; set; }
    public PrtgTrendThresholds? PrtgTrendThresholds { get; set; }

    public string Category { get; set; } = string.Empty;
    public string Severity { get; set; } = string.Empty;

    /// <summary>命中即列為高風險日（docs/archive/HISTORY.md #1，B1 三級化，取代原「嚴重」等級）</summary>
    public bool ElevatesDayRisk { get; set; }

    public string Description { get; set; } = string.Empty;
    public int CountThreshold { get; set; }

    public string PlainExplanation { get; set; } = string.Empty;
    public string Impact { get; set; } = string.Empty;
    public List<string> LikelyCauses { get; set; } = new();
    public List<string> NextSteps { get; set; } = new();

    /// <summary>true = 這條 builtin 規則被人改過（清單顯示「已修改」徽章）</summary>
    public bool IsModified { get; set; }
    public string? ModifiedByName { get; set; }
    public DateTime? ModifiedAt { get; set; }

    /// <summary>true = 內建種子有比目前版本更新的內容可回復（程式改版後出現）</summary>
    public bool SeedHasNewerVersion { get; set; }

    /// <summary>true = 有原廠種子可回復（builtin 且鏡像存在）</summary>
    public bool CanRestore { get; set; }

    /// <summary>true = 可刪除（僅 custom 規則）</summary>
    public bool CanDelete { get; set; }

    /// <summary>本機對此規則生效中的抑制設定——多筆並存時取「最寬範圍優先」的代表筆
    /// （回饋十五輪 R3，見 RuleAdminService.ScopeWidthRank），不是任意第一筆。</summary>
    public RuleSuppressionDto? Suppression { get; set; }

    /// <summary>這條規則目前生效中的抑制筆數。1 筆時就是 <see cref="Suppression"/> 本身；
    /// 大於 1 筆代表同時有多個範圍在抑制這條規則（如 Host＋Site 並存），畫面徽章需要誠實
    /// 顯示「已抑制 ×N」而不是讓人誤以為只抑制了一台。</summary>
    public int SuppressionCount { get; set; }

    /// <summary>抑制徽章 tooltip 用的前 3 筆明細（已按 <see cref="Suppression"/> 同一套「最寬範圍優先」
    /// 排序）；筆數更多時畫面提示「其餘 N 筆見『告警抑制』分頁」。</summary>
    public List<RuleSuppressionDto> SuppressionPreview { get; set; } = new();
}

public class SaveRuleRequest
{
    [Required(ErrorMessage = "請輸入規則 Id")]
    [StringLength(100)]
    public string Id { get; set; } = string.Empty;

    /// <summary>
    /// 開啟編輯時讀到的 <see cref="RuleDto.Version"/>。編輯既有規則必填（空白或與伺服器當下不同＝409，資料不變）；
    /// 新增規則（Id 尚不存在）不需要。
    /// </summary>
    [StringLength(64)]
    public string? Version { get; set; }

    /// <summary>
    /// true＝這次是「新增規則」（畫面的新增與以此為範本）。伺服器看到此旗標且該編號已存在時回「規則編號已存在」的驗證錯誤，
    /// 而不是版本衝突（409）；未帶（false）＝編輯，沒帶版本就是衝突。
    /// </summary>
    public bool IsNew { get; set; }

    public bool Enabled { get; set; } = true;

    /// <summary>'windows'（預設）| 'linux' | 'prtg'。是否合法、與其他欄位是否互相對應
    /// 由 RuleValidator 在儲存前把關（§1.3），這裡不重複驗證。</summary>
    public string Platform { get; set; } = "windows";

    [StringLength(255)]
    public string SourcePattern { get; set; } = string.Empty;

    public List<int> EventIds { get; set; } = new();
    public bool MatchAllEventIds { get; set; }

    [StringLength(255)]
    public string ProgramPattern { get; set; } = string.Empty;

    [StringLength(255)]
    public string EventNamePattern { get; set; } = string.Empty;

    public List<string> MessagePatterns { get; set; } = new();

    public string? PrtgRuleCode { get; set; }
    public int PrtgThreshold { get; set; }
    /// <summary>PRTG 規則適用的 sensor 分類；null＝不限分類</summary>
    public string? PrtgSensorCategory { get; set; }
    public PrtgDiskTrendThresholds? PrtgDiskTrendThresholds { get; set; }
    public PrtgTrendThresholds? PrtgTrendThresholds { get; set; }

    [Required]
    public string Category { get; set; } = string.Empty;

    [Required]
    public string Severity { get; set; } = string.Empty;

    /// <summary>命中即列為高風險日（docs/archive/HISTORY.md #1，B1 三級化，取代原「嚴重」等級）</summary>
    public bool ElevatesDayRisk { get; set; }

    [Required(ErrorMessage = "請輸入規則說明")]
    [StringLength(500)]
    public string Description { get; set; } = string.Empty;

    [Range(1, 100000)]
    public int CountThreshold { get; set; } = 1;

    public string PlainExplanation { get; set; } = string.Empty;
    public string Impact { get; set; } = string.Empty;
    public List<string> LikelyCauses { get; set; } = new();
    public List<string> NextSteps { get; set; } = new();
}

/// <summary>
/// 「AI 草擬說明」的輸入：規則表單當下用來描述這條規則的欄位（不含四個知識庫欄位本身）。
/// </summary>
public class RuleDraftRequest
{
    [StringLength(100)]
    public string RuleId { get; set; } = string.Empty;

    [StringLength(20)]
    public string Platform { get; set; } = "windows";

    [StringLength(255)]
    public string SourcePattern { get; set; } = string.Empty;

    [MaxLength(200, ErrorMessage = "Event ID 最多 200 個")]
    public List<int> EventIds { get; set; } = new();

    public bool MatchAllEventIds { get; set; }

    [StringLength(255)]
    public string ProgramPattern { get; set; } = string.Empty;

    [StringLength(255)]
    public string EventNamePattern { get; set; } = string.Empty;

    [MaxLength(50, ErrorMessage = "訊息子字串最多 50 項")]
    public List<string> MessagePatterns { get; set; } = new();

    [StringLength(50)]
    public string? PrtgRuleCode { get; set; }

    public int PrtgThreshold { get; set; }

    [StringLength(50)]
    public string? PrtgSensorCategory { get; set; }

    [StringLength(30)]
    public string Category { get; set; } = string.Empty;

    [StringLength(30)]
    public string Severity { get; set; } = string.Empty;

    public bool ElevatesDayRisk { get; set; }

    public int CountThreshold { get; set; } = 1;

    [StringLength(500)]
    public string Description { get; set; } = string.Empty;
}

/// <summary>「AI 草擬說明」回應：一律 HTTP 200，由旗標區分結果；AI 沒有把握的欄位是空字串／空清單</summary>
public class RuleDraftResponseDto
{
    public string PlainExplanation { get; set; } = string.Empty;
    public string Impact { get; set; } = string.Empty;
    public List<string> LikelyCauses { get; set; } = new();
    public List<string> NextSteps { get; set; } = new();
    public bool Unavailable { get; set; }
    public bool Failed { get; set; }
}

public class SetRuleEnabledRequest
{
    public bool Enabled { get; set; }
}

public sealed class DiskTrendRulePreviewRequest
{
    public DateOnly FromDate { get; set; }
    public DateOnly ThroughDate { get; set; }
    public int Offset { get; set; }
    public int Limit { get; set; } = 100;
    [Required] public SaveRuleRequest Rule { get; set; } = new();
}

public sealed class DiskTrendRulePreviewDto
{
    public DateOnly FromDate { get; set; }
    public DateOnly ThroughDate { get; set; }
    public int Offset { get; set; }
    public int Limit { get; set; }
    /// <summary>展平日期×sensor 後的總評估列數，不是唯一 sensor 數。</summary>
    public int DateSensorAssessmentRowCount { get; set; }
    /// <summary>以下計數只涵蓋本頁 Rows，避免把逐日分頁誤讀成全區間去重數。</summary>
    public int AssessedCount { get; set; }
    public int UniqueSensorCount { get; set; }
    public int VerifiedCandidateCount { get; set; }
    public int DataReadyCount { get; set; }
    public int SemanticReadyCount { get; set; }
    public int ApplicableCount { get; set; }
    public int EligibleCount { get; set; }
    public int HitCount { get; set; }
    /// <summary>本頁命中列去重後的主機數；只代表目前樣本頁。</summary>
    public int UniqueHitHostCount { get; set; }
    /// <summary>本頁未被現行抑制的命中配對列數；受分頁影響且一列可能涉及多位負責人，不能推算實際交辦量。</summary>
    public int UnsuppressedHitRowCount { get; set; }
    /// <summary>本頁草稿命中中，符合目前規則／簽章抑制的列數；非歷史交辦量。</summary>
    public int? SuppressedCount { get; set; }
    public bool SuppressionEstimateAvailable { get; set; } = true;
    public string SuppressionEstimateNote { get; set; } = "當前設定估計：依本頁每列命中、主機與完整簽章套用目前抑制；不含靜音／派工閘門。";
    public bool HasMore { get; set; }
    public DateTime? LatestPreviewAt { get; set; }
    public Dictionary<string, int> ExclusionCounts { get; set; } = new();
    public List<DiskTrendPreviewSensorDto> Rows { get; set; } = new();
    public List<DiskTrendPreviewSensorDto> SampleHits { get; set; } = new();
}

public sealed class DiskTrendPreviewSensorDto
{
    public long SensorObjid { get; set; }
    public long DeviceObjid { get; set; }
    public long HostId { get; set; }
    public DateOnly CompletedDate { get; set; }
    public bool VerifiedCandidate { get; set; }
    public bool DataReady { get; set; }
    public bool SemanticReady { get; set; }
    public bool Applicable { get; set; }
    public bool Eligible { get; set; }
    public bool WouldHit { get; set; }
    public bool SuppressedByCurrentSettings { get; set; }
    public string? ExclusionReason { get; set; }
    public string Reason { get; set; } = string.Empty;
    public double? CurrentAvailablePercent { get; set; }
    public double? CurrentValue { get; set; }
    public string? ValueUnit { get; set; }
    public int ValidDayCount { get; set; }
    public int UsableHours { get; set; }
    public double? EstimatedDaysToDepletion { get; set; }
    public double? EstimatedDaysToLowWater { get; set; }
    public IReadOnlyList<string> Reasons { get; set; } = [];
}

/// <summary>儲存前驗證的結果——不合格時逐條回報，不寫入任何資料</summary>
public class RuleValidationDto
{
    public bool IsValid { get; set; }
    public List<string> Errors { get; set; } = new();

    /// <summary>不阻擋但需要注意的事項（如規則被前面的規則遮蔽，永遠不會命中）</summary>
    public List<string> Warnings { get; set; } = new();
}

public class RuleSuppressionDto
{
    public string RuleId { get; set; } = string.Empty;

    /// <summary>Rule（預設）｜Signature｜Correlation｜Volume（回饋十五輪 A，見 SuppressionTargetTypes）</summary>
    public string TargetType { get; set; } = "Rule";

    /// <summary>TargetType=Signature 時的簽章鍵；其餘為 null</summary>
    public string? SignatureKey { get; set; }

    /// <summary>TargetType=Correlation 時的關聯模式 Id；其餘為 null</summary>
    public string? CorrelationPatternId { get; set; }

    /// <summary>TargetType=Volume 時的總量類別（error｜audit）；其餘為 null</summary>
    public string? VolumeKind { get; set; }

    /// <summary>非 Rule 目標的人話標籤，畫面直接顯示；TargetType=Rule 時為 null（用 RuleId 查）</summary>
    public string? TargetLabel { get; set; }

    /// <summary>TargetType=Correlation 且該關聯模式已不存在（已移除）時為 true；這筆抑制不再有作用，可刪除</summary>
    public bool Retired { get; set; }

    /// <summary>Host（預設）｜Group｜Site（回饋十三輪 F，見 SuppressionScopes）</summary>
    public string Scope { get; set; } = "Host";

    /// <summary>Scope=Host 時的目標主機；其餘 Scope 為空字串</summary>
    public string Host { get; set; } = string.Empty;

    /// <summary>Scope=Group 時的目標主機群組 Id；其餘 Scope 為 null</summary>
    public long? HostGroupId { get; set; }

    /// <summary>Scope=Group 時的群組名稱（由 HostGroupId 反查帶出，供畫面直接顯示）</summary>
    public string? HostGroupName { get; set; }

    public string Reason { get; set; } = string.Empty;
    public DateTime? ExpiresAt { get; set; }
    /// <summary>最後一個仍有效的日子。畫面寫期限用它，前端不自己由 <see cref="ExpiresAt"/> 換算</summary>
    public DateTime? LastValidDate { get; set; }
    /// <summary>建立人帳號</summary>
    public string SuppressedBy { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    /// <summary>「原因，有效到日期（建立人 建立）」。清單、視窗、確認框與衝突訊息共用這一句</summary>
    public string Summary { get; set; } = string.Empty;
    public bool IsExpired { get; set; }

    /// <summary>平台（'windows'/'linux'）：TargetType=Rule 時由 RuleId 反查帶出；Signature／
    /// Correlation 由建立時記錄／模式 Id 推導；Volume 不分平台，恆為 null——
    /// 抑制清單依平台篩選、「抑制此規則」的主機下拉也依此過濾（docs/LINUX-RULES.md §5.1）</summary>
    public string? Platform { get; set; } = "windows";
}

public class AddSuppressionRequest
{
    /// <summary>Rule（預設，對應既有規則抑制路徑）｜Signature｜Correlation｜Volume
    /// （回饋十五輪 A，見 SuppressionTargetTypes）</summary>
    public string TargetType { get; set; } = "Rule";

    /// <summary>TargetType=Rule 時必填；經 POST /api/rules/{ruleId}/suppressions 呼叫時
    /// 由路由參數帶入，不需要在 body 重複填寫</summary>
    public string? RuleId { get; set; }

    /// <summary>TargetType=Signature 時必填（IssueSignatureKey.For 產生的鍵，由前端從
    /// 問題的 LogName/Source/EventId/EntryType 組出）</summary>
    public string? SignatureKey { get; set; }

    /// <summary>TargetType=Correlation 時必填，須為已知模式 Id（CorrelationPatternIds.All 之一）</summary>
    public string? CorrelationPatternId { get; set; }

    /// <summary>TargetType=Volume 時必填（error｜audit，見 VolumeKinds）</summary>
    public string? VolumeKind { get; set; }

    /// <summary>非 Rule 目標的人話標籤，管理頁直接顯示。Signature／Correlation 建議由前端帶入
    /// （前端當下有問題描述文字）；Volume 留空時後端自動帶入固定文字。</summary>
    public string? TargetLabel { get; set; }

    /// <summary>非 Rule 目標的平台（'windows'/'linux'），供清單頁篩選——Signature 由前端帶入
    /// （前端當下知道問題所屬主機的 OS）；Correlation／Volume 留空時後端自動推導或留空。</summary>
    public string? Platform { get; set; }

    /// <summary>Host（預設，對應既有欄位）｜Group｜Site（回饋十三輪 F）</summary>
    public string Scope { get; set; } = "Host";

    /// <summary>Scope=Host 時必填</summary>
    public string? Host { get; set; }

    /// <summary>Scope=Group 時必填</summary>
    public long? HostGroupId { get; set; }

    [Required(ErrorMessage = "請說明抑制原因")]
    [StringLength(500)]
    public string Reason { get; set; } = string.Empty;

    /// <summary>null = 永久生效直到手動解除</summary>
    public int? Days { get; set; }

    /// <summary>要取代的那一筆的 <see cref="RuleSuppressionDto.CreatedAt"/>；沒帶就是新增。
    /// 同一目標與範圍現有未到期的一筆和它不同時回 409，不覆蓋沒看過的內容</summary>
    public DateTime? ReplacesCreatedAt { get; set; }
}

/// <summary>
/// Group／Site 抑制的送出前影響面預覽（回饋十四輪 C1）：一鍵讓一條規則在大量主機上噤聲，
/// 送出前先讓人看清楚規模。Host 範圍只影響單台主機，不需要這道關卡（見
/// <see cref="RuleAdminService.PreviewSuppression"/> 的守衛）。
/// </summary>
public class SuppressionPreviewDto
{
    /// <summary>此抑制範圍目前涵蓋的存活主機數</summary>
    public int AffectedHostCount { get; set; }

    /// <summary><see cref="WindowDays"/> 天內，這條規則在 <see cref="AffectedHostCount"/> 台主機上的命中次數合計</summary>
    public long RecentHitCount { get; set; }

    public int WindowDays { get; set; }

    /// <summary>true＝這條規則是 Linux 規則，<see cref="RecentHitCount"/> 是以「同來源程式」
    /// 合計而非精準對應這條規則（lf_top_issues 沒有存 Linux 的 EventKey，無法區分「同 program
    /// 命中不同規則」的情況），畫面應標註可能略高於實際數字</summary>
    public bool ApproximateForLinux { get; set; }

    /// <summary>PRTG 歷史只按規則代碼聚合，缺少分類、sensor 與品質維度；數字是同代碼粗略估算。</summary>
    public bool ApproximateForPrtg { get; set; }
}

/// <summary>規則的回復預設預覽：目前內容 vs 原廠種子</summary>
public class RuleRestorePreviewDto
{
    public RuleDto Current { get; set; } = new();
    public RuleDto Seed { get; set; } = new();
    public List<RuleFieldDiffDto> Differences { get; set; } = new();
}

public class RuleFieldDiffDto
{
    public string Field { get; set; } = string.Empty;
    public string Current { get; set; } = string.Empty;
    public string Seed { get; set; } = string.Empty;
}

/// <summary>內建規則升級（docs/archive/WEB-SCHEDULER-PLAN.md §1.4.9，承接 --import-rules）</summary>
public class RuleImportStatusDto
{
    public int CurrentSeedVersion { get; set; }
    public int LatestSeedVersion { get; set; }
    public bool HasUpdate { get; set; }
}

public class RuleImportItemDto
{
    public string Id { get; set; } = string.Empty;

    /// <summary>added | updated | skipped_unchanged | skipped_modified | conflict</summary>
    public string Action { get; set; } = string.Empty;

    public string ActionText { get; set; } = string.Empty;
    public string Detail { get; set; } = string.Empty;
}

public class RuleImportPreviewDto
{
    public int Added { get; set; }
    public int Updated { get; set; }
    public int Skipped { get; set; }
    public int Conflicts { get; set; }
    public List<RuleImportItemDto> Items { get; set; } = new();
}

public class ApplyRuleImportRequest
{
    /// <summary>連同已修改的內建規則一併覆蓋（保留 Enabled 設定）</summary>
    public bool OverwriteBuiltin { get; set; }
}

public class RuleImportApplyResultDto
{
    public int Added { get; set; }
    public int Updated { get; set; }

    /// <summary>套用後重新驗證的警告（遮蔽偵測＋不合格被跳過的規則），非阻斷性</summary>
    public List<string> Warnings { get; set; } = new();
}


/// <summary>
/// 規則試算結果（F19-2）：把編輯中的草稿規則套在近 <see cref="WindowDays"/> 天既有的問題子列上，與目前生效的規則對照。
/// 只讀問題子列（不重讀原始事件），不寫入任何資料。
/// </summary>
public sealed class RuleTrialDto
{
    /// <summary>false＝這條規則無法試算（PRTG 規則的門檻是分鐘／次數，不是問題子列的發生次數），原因在 <see cref="UnsupportedReason"/></summary>
    public bool Supported { get; set; } = true;
    public string? UnsupportedReason { get; set; }

    /// <summary>試算涵蓋的天數（含今天往前）</summary>
    public int WindowDays { get; set; }

    /// <summary>草稿是新規則（目前沒有這條）：「現在」一欄恆為 0</summary>
    public bool IsNewRule { get; set; }

    /// <summary>
    /// 命中主機日：近 <see cref="WindowDays"/> 天內，至少一列問題子列被這條規則比對到、且當日發生次數達到規則門檻的（主機, 日）數。
    /// 現在＝目前儲存的規則，試算＝草稿。Windows 以規則表的先後順序取第一條命中（與正式分析同一個 <c>FindRule</c>），
    /// Linux 以問題子列記下的命中規則 Id 為準（訊息內容條件不重算）。
    /// </summary>
    public int HitHostDaysBefore { get; set; }
    public int HitHostDaysAfter { get; set; }

    /// <summary>命中且帶「重大」旗標（會把當天判成高風險日）的主機日數；判定與正式分析同一份（<c>KnownIssueCatalog.OutcomeFor</c>）</summary>
    public int ElevatedHostDaysBefore { get; set; }
    public int ElevatedHostDaysAfter { get; set; }

    /// <summary>
    /// 會被派工的（主機, 問題）數：命中這條規則、套上規則嚴重度（未達門檻降一級）後落在系統設定「未處理嚴重度」集合內的
    /// 相異（主機, 問題）。只算派工閘門的嚴重度那一關；靜音、不再打擾、負責人、可派候選人另有判定，這裡不重算，
    /// 所以是「規則面最多會有幾組」。
    /// </summary>
    public int DispatchPairsBefore { get; set; }
    public int DispatchPairsAfter { get; set; }

    /// <summary>
    /// true＝試算結果是「下限」：草稿比現行規則更寬（門檻調低、嚴重度或重大旗標調高、停用改啟用、比對範圍變大）時，
    /// 低於舊門檻或舊嚴重度而沒被記進問題子列的事件看不到，真實命中只會多、不會少。
    /// </summary>
    public bool IsLowerBound { get; set; }

    /// <summary>Linux 規則的訊息內容條件是分析當下才比對，試算沿用問題子列記下的命中結果；改了訊息條件時這裡為 true，數字僅供參考</summary>
    public bool MessageConditionNotRecomputed { get; set; }
}
