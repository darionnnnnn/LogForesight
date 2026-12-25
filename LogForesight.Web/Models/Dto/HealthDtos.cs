namespace LogForesight.Web.Models.Dto;

/// <summary>
/// 匿名可讀的存活檢查（docs/archive/SCALE-ISSUE-FIRST-PLAN.md §8.2 E5）。
/// **刻意只有三個欄位**：監控系統要的是「活著沒有」，多一個欄位就多一分把內部狀態
/// 洩漏給未登入者的風險。診斷細節在 <see cref="HealthDetailDto"/>（需 Maintain）。
/// </summary>
public class HealthDto
{
    /// <summary>ok｜degraded｜down</summary>
    public string Status { get; set; } = string.Empty;

    public string Version { get; set; } = string.Empty;

    public bool StorageOk { get; set; }
}

/// <summary>單一慢操作的累計（最慢前幾支之一）</summary>
public class SlowOperationDto
{
    /// <summary>操作名稱（<c>分類:方法名</c>，例如 <c>prtg:GetValues</c>）</summary>
    public string Operation { get; set; } = string.Empty;

    /// <summary>達到門檻的次數</summary>
    public long Count { get; set; }

    /// <summary>最大耗時（毫秒）</summary>
    public long MaxMs { get; set; }

    /// <summary>最近一次達到門檻的時間</summary>
    public DateTime LastAt { get; set; }
}

/// <summary>
/// 導覽告示列用的整體狀態：<see cref="Status"/> 不是 ok 時 <see cref="Reasons"/> 逐項一句中文。
/// 需 <c>Maintain</c> 或 <c>DevMonitor</c>；與 <see cref="HealthDetailDto.StatusReasons"/> 是同一份判定。
/// </summary>
public class HealthAttentionDto
{
    /// <summary>ok｜degraded｜down</summary>
    public string Status { get; set; } = string.Empty;

    public IReadOnlyList<LogForesight.Web.Services.HealthReason> Reasons { get; set; } = Array.Empty<LogForesight.Web.Services.HealthReason>();
}

/// <summary>維運診斷用的完整健康資訊（需 <c>Maintain</c>）</summary>
public class HealthDetailDto : HealthDto
{
    /// <summary>最近一次保留清除失敗的段名（全部成功或從未失敗為空清單）；背景工作表的「保留清除」列用</summary>
    public List<string> RetentionFailedSegments { get; set; } = new();

    /// <summary>最近一次 PRTG 同步結果的警告文字；PRTG 未啟用或沒有警告為空清單</summary>
    public List<string> PrtgSyncWarnings { get; set; } = new();

    /// <summary>整體狀態不是 ok 的原因（每項一句中文）；ok 時為空清單。判定唯一在 HealthAttention.Evaluate。</summary>
    public List<LogForesight.Web.Services.HealthReason> StatusReasons { get; set; } = new();

    /// <summary>派工就緒檢查（逐項通過／不通過）；沒有就緒服務（測試組裝）或儲存連不上時為 null。不通過且 AffectsHealth 為 true 的項目併入 <see cref="StatusReasons"/>。</summary>
    public DispatchReadinessDto? DispatchReadiness { get; set; }

    /// <summary>AI 探測的上次結果（<c>NotConfigured／NotProbed／Ready／Failed</c>）；站台沒有探測服務時為 null。只有 Failed 會進整體狀態原因。</summary>
    public string? AiProbeStatus { get; set; }

    /// <summary>AI 探測上次結果的一句中文說明（固定文字）</summary>
    public string? AiProbeDetail { get; set; }

    /// <summary>詢問 AI 自站台啟動累計的計數；儲存連不上時為 null</summary>
    public AiQuestionStatsDto? AiQuestions { get; set; }

    /// <summary>建置時有沒有取得 commit；false 時無法從版本判斷站台部署了哪一版</summary>
    public bool BuildShaKnown { get; set; }

    /// <summary>站台主機在主機清單已停用，本機日誌不再分析</summary>
    public bool LocalHostDisabled { get; set; }

    /// <summary>資料庫不可達時的錯誤訊息（正常為 null）</summary>
    public string? StorageError { get; set; }

    // ── 資料層慢操作（E5）────────────────────────────────────────────────

    public int SlowThresholdMs { get; set; }
    public long TotalOperations { get; set; }
    public long SlowOperations { get; set; }
    public long SlowestMs { get; set; }
    public string SlowestOperation { get; set; } = string.Empty;
    public DateTime? LastSlowAt { get; set; }

    /// <summary>
    /// 最慢的前幾支操作，依最大耗時由大到小（回饋四十五輪 B6）。
    /// 只有「最慢的那一筆」時，管理者知道「最慢 7 秒」卻不知道是哪幾支慢、各慢幾次；
    /// 這份清單才足以決定要去看哪一頁。沒有任何慢操作時是空清單（不是 null）。
    /// </summary>
    public List<SlowOperationDto> TopSlowOperations { get; set; } = new();

    // ── 分析執行狀態（E1：夜間分析與 Web 同行程，要看得出現在是不是正在跑）──

    public bool AnalysisRunning { get; set; }
    public string? AnalysisTrigger { get; set; }
    public DateTime? AnalysisStartedAt { get; set; }
    public string? AnalysisPhase { get; set; }
    public int AnalysisDone { get; set; }
    public int AnalysisTotal { get; set; }
    public bool? LastRunSucceeded { get; set; }
    public DateTime? LastRunEndedAt { get; set; }

    // ── 問題聚合欄的背景回填（P4）────────────────────────────────────────
    // 回填未完成時，問題排行的次數與影響範圍會偏低但看起來正常——
    // 這是唯一能發現「數字還不準」的地方

    public bool BackfillInProgress { get; set; }
    public int BackfillDone { get; set; }
    public int BackfillTotal { get; set; }

    /// <summary>來源名稱鍵背景回填；完成前查詢維持舊路徑。</summary>
    public bool SourceKeyBackfillComplete { get; set; }
    public int SourceKeyBackfillDone { get; set; }
    public int SourceKeyBackfillTotal { get; set; }
    public List<SourceMergePreviewDto> SourceMergePreview { get; set; } = new();

    /// <summary>風險事件來源名稱鍵背景回填；完成前 Web lookup 維持 legacy 查詢。</summary>
    public bool RiskySourceKeyBackfillComplete { get; set; }
    public int RiskySourceKeyBackfillDone { get; set; }
    public int RiskySourceKeyBackfillTotal { get; set; }

    // ── 處理狀態的 blob → 真表遷移（升級時才會發生一次）────────────────────
    // 未完成時處理狀態是**唯讀**的（寫入被 MigrationGateMiddleware 擋下），
    // 這是唯一能看出「為什麼標記不了」的地方

    /// <summary>unknown｜pending｜running｜completed</summary>
    public string MigrationState { get; set; } = string.Empty;

    /// <summary>未完成時處理狀態為唯讀</summary>
    public bool MigrationBlocksWrites { get; set; }

    /// <summary>三份中已完成的份數</summary>
    public int MigrationDoneParts { get; set; }

    /// <summary>最後一次搬移失敗的原因（成功為 null）</summary>
    public string? MigrationError { get; set; }

    // ── 權限異動的 log/blob → 真表遷移（升級時才會發生一次）───────────────────
    // 未完成時權限異動是唯讀的（寫入被 MigrationGateMiddleware 擋下）

    /// <summary>unknown｜pending｜running｜completed</summary>
    public string PermissionChangeMigrationState { get; set; } = string.Empty;

    /// <summary>未完成時權限異動為唯讀</summary>
    public bool PermissionChangeMigrationBlocksWrites { get; set; }

    /// <summary>已搬移的異動列數</summary>
    public int PermissionChangeMigratedRows { get; set; }

    /// <summary>最後一次搬移失敗的原因（成功為 null）</summary>
    public string? PermissionChangeMigrationError { get; set; }

    // ── 問題機房首見日的背景合併 ────────────────────────────────────────
    // 首次合併成功後會記錄浮水印，重啟時比對浮水印跳過；三次連續失敗時反映為 degraded

    /// <summary>not_started｜running｜completed｜skipped｜failed</summary>
    public string IssueFirstSeenSeedState { get; set; } = string.Empty;

    /// <summary>已失敗/重試次數（0～3）</summary>
    public int IssueFirstSeenSeedFailures { get; set; }

    /// <summary>最後一次合併失敗的原因（成功/未發生為 null）</summary>
    public string? IssueFirstSeenSeedError { get; set; }

    /// <summary>因連續寄送失敗達門檻而暫停寄送的郵件收件人（回饋十七輪批次B-1）：
    /// 通常代表地址打錯，維運人員不用翻 log 就看得到。</summary>
    public List<string> SuspendedMailRecipients { get; set; } = new();

    /// <summary>主機日恢復的等待狀態；恢復服務不在（測試）時為 null</summary>
    public HostDayRecoveryHealthDto? HostDayRecovery { get; set; }

    /// <summary>郵件貢獻帳本狀態：佔用鍵數、上限與最近一次滿載（行程內記憶）。</summary>
    public MailContributionLedgerDto MailContributionLedger { get; set; } = new();

    // ── 密碼欄位加密 ─────────────────────────────────────────────────────

    /// <summary>密文金鑰來源：env｜file｜embedded（見 CryptoHelper.KeySource）</summary>
    public string CryptoKeySource { get; set; } = string.Empty;

    /// <summary>啟動時金鑰指紋與資料庫記錄不符（還原 DB 沒一併還原金鑰檔等）</summary>
    public bool CryptoKeyMismatch { get; set; }

    /// <summary>本行程曾有密文解不開（該欄被當成未設定）</summary>
    public bool CryptoDecryptFailure { get; set; }

    /// <summary>金鑰檔位置風險提示（與部署目錄在一起、或退回內嵌金鑰）；null＝無風險。僅供顯示，不影響整體狀態。</summary>
    public string? CryptoKeyLocationWarning { get; set; }

    /// <summary>排程資料新鮮度（任務 A-3）</summary>
    public ScheduleFreshnessDto ScheduleFreshness { get; set; } = new();

    /// <summary>PRTG 各類資料的擷取新鮮度；PRTG 未啟用時為 null（畫面不顯示「PRTG 擷取」列）</summary>
    public List<PrtgFreshnessDto>? PrtgFreshness { get; set; }

    /// <summary>PRTG 快照最近完整小時摘要；PRTG 未啟用時為 null。</summary>
    public PrtgSnapshotHealthDto? PrtgSnapshot { get; set; }

    /// <summary>站台連續性（行程啟動時刻、近 30 天停機與環境變更）；儲存連不上時為 null</summary>
    public SiteContinuityDto? SiteContinuity { get; set; }

    /// <summary>行程記憶體快照（儲存探測失敗時也會填；記憶體讀取不碰資料庫）。</summary>
    public MemorySnapshotDto? Memory { get; set; }

    /// <summary>託管堆占上限比例達警戒線（<c>HealthService.DegradedMemoryUsageRatio</c>），已使整體狀態為 degraded。</summary>
    public bool MemoryWarning { get; set; }
}

/// <summary>詢問 AI 自站台啟動累計的計數。回覆時間從送出算到完成（含備料與排隊），只計成功的。</summary>
public sealed class AiQuestionStatsDto
{
    public int Asked { get; set; }

    /// <summary>送出時沒有空位、排過隊的題數</summary>
    public int Queued { get; set; }

    /// <summary>因執行與排隊都滿了而被拒絕的次數（不計入 <see cref="Asked"/>）</summary>
    public int RejectedFull { get; set; }

    public int Failed { get; set; }
    public int Within15Seconds { get; set; }

    /// <summary>超過 15 秒、30 秒以內</summary>
    public int Within30Seconds { get; set; }
    public int Over30Seconds { get; set; }
}

/// <summary>單一快取的統計（與 <c>CacheStatisticsSnapshot</c> 一一對應）。</summary>
public sealed class CacheStatisticsDto
{
    public string Name { get; set; } = string.Empty;
    public int Entries { get; set; }
    public long Elements { get; set; }
    public long Hits { get; set; }
    public long Misses { get; set; }
    public long Evictions { get; set; }
    public long OversizeRejected { get; set; }
}

/// <summary>行程記憶體快照 DTO（欄位與 <c>MemorySnapshot</c> 一一對應；可空者為 null 表示讀不到）。</summary>
public sealed class MemorySnapshotDto
{
    public DateTime CapturedAt { get; set; }
    public long? WorkingSetBytes { get; set; }
    public long? PeakWorkingSetBytes { get; set; }
    public long? PrivateBytes { get; set; }
    public long? PeakPagedBytes { get; set; }
    public long? ManagedHeapBytes { get; set; }
    public long? GcHeapSizeBytes { get; set; }
    public long? GcCommittedBytes { get; set; }
    public long? GcFragmentedBytes { get; set; }
    public long? LohSizeBytes { get; set; }
    public long? HardLimitBytes { get; set; }
    public int Gen2Collections { get; set; }
    public bool IsServerGc { get; set; }
    public long? GcConserveMemory { get; set; }
    public long? GcHeapHardLimitPercent { get; set; }
    public long? SqliteHeapBytes { get; set; }
    public long? SqliteHeapHighwaterBytes { get; set; }
    public int? NlogRuleCount { get; set; }

    /// <summary>託管堆占上限的百分比（四捨五入到 1 位）；上限未知為 null。</summary>
    public double? HardLimitUsagePercent { get; set; }

    public List<CacheStatisticsDto> Caches { get; set; } = new();
}

/// <summary>系統健康頁使用的精簡快照診斷。</summary>
public sealed class PrtgSnapshotHealthDto
{
    /// <summary>disabled｜no-targets｜healthy｜covered｜insufficient｜unknown｜paused｜stopped（待寫檔停擺）｜no-recent-success（逾時沒有成功取樣）｜low-sampling（取樣不足，RecentHours 改列不足的小時）</summary>
    public string State { get; set; } = "unknown";
    public int ConsecutiveAnomalousHours { get; set; }
    public bool Warning { get; set; }
    public string Message { get; set; } = string.Empty;
    public string NextStepUrl { get; set; } = "/admin/prtg#mirror";
    public List<PrtgSnapshotHourHealthDto> RecentHours { get; set; } = new();
}

public sealed class PrtgSnapshotHourHealthDto
{
    public DateTime Hour { get; set; }
    public string State { get; set; } = string.Empty;
    public int Targets { get; set; }
    public int AvailableValues { get; set; }
    public int WriteFailures { get; set; }
    /// <summary>快照嘗試與成功的批數（取樣不足時畫面列這兩個數）</summary>
    public int Attempts { get; set; }
    public int Successes { get; set; }
    /// <summary>false＝這個小時沒有任何診斷紀錄（站台未執行）</summary>
    public bool Recorded { get; set; } = true;
}

public class SourceMergePreviewDto
{
    public string SourceKey { get; set; } = string.Empty;
    public int EventId { get; set; }
    public List<string> Names { get; set; } = new();
}

/// <summary>排程資料新鮮度（任務 A-3）</summary>
public class ScheduleFreshnessDto
{
    public bool ScheduleEnabled { get; set; }
    public DateTime? LastSuccessAt { get; set; }
    public bool Stale { get; set; }
    public DateTime? AckedUntil { get; set; }
    public bool Acked { get; set; }
    public List<string> AdminContacts { get; set; } = new();

    /// <summary>最近一趟排程取數趟的狀態（BatchRunStatus，含進行中與卡住）；近 14 天沒有為 null</summary>
    public string? LastRunStatus { get; set; }

    /// <summary>有憑證解不開：過期很可能是這個原因，告示要指路去重新輸入</summary>
    public bool CredentialIssue { get; set; }
}

/// <summary>確認資料過期提醒請求（任務 A-3）</summary>
public class FreshnessAckRequest
{
    public DateTime Until { get; set; }
}

/// <summary>郵件貢獻帳本的健康細節。</summary>
public sealed class MailContributionLedgerDto
{
    /// <summary>目前佔用的鍵數（已寄＋舊格式保留＋寄送中預約，去重）</summary>
    public int OccupiedKeys { get; set; }

    /// <summary>已被 SMTP 接受的收據數（佔用數分項之一）</summary>
    public int AcceptedKeys { get; set; }

    /// <summary>舊格式保留的收據數</summary>
    public int HeldKeys { get; set; }

    /// <summary>已預約、尚未開始寄送的項目數</summary>
    public int ReservedKeys { get; set; }

    /// <summary>已開始寄送、結果尚未回報的項目數</summary>
    public int AttemptedKeys { get; set; }

    /// <summary>寄送結果不確定、為避免重複寄送而保留的項目數</summary>
    public int UnknownKeys { get; set; }

    /// <summary>帳本鍵數上限</summary>
    public int Limit { get; set; }

    /// <summary>最近一次因滿載而略過收件人的時間（UTC）；本行程未發生過為 null</summary>
    public DateTime? LastFullAtUtc { get; set; }

    /// <summary>最近一次因滿載而略過的收件人；未發生過為 null</summary>
    public string? LastFullRecipient { get; set; }
}

/// <summary>系統健康「主機日恢復」列：仍在等待的列數、需要人看的列數與原因分布（原因碼 → 列數）</summary>
public class HostDayRecoveryHealthDto
{
    public int Waiting { get; set; }
    public int NeedsAttention { get; set; }
    public Dictionary<string, int> ByReason { get; set; } = new();
}

/// <summary>健康頁「站台連續性」卡片的資料</summary>
public class SiteContinuityDto
{
    /// <summary>目前行程的啟動時刻（本地時間）</summary>
    public DateTime ProcessStartedAt { get; set; }

    /// <summary>最後一次心跳（本地時間）；從未寫過為 null</summary>
    public DateTime? LastHeartbeatAt { get; set; }

    /// <summary>近 24 小時停機合計分鐘數</summary>
    public int DowntimeMinutes24h { get; set; }

    /// <summary>近 30 天的事件，新到舊</summary>
    public List<SiteContinuityEventDto> Events { get; set; } = new();

    public static SiteContinuityDto From(SiteContinuityState state, DateTime processStartedAt, DateTime now) => new()
    {
        ProcessStartedAt = processStartedAt,
        LastHeartbeatAt = state.LastHeartbeatAt,
        DowntimeMinutes24h = LogForesight.SiteContinuity.DowntimeMinutes(state.Events, now, LogForesight.SiteContinuity.AlertWindow),
        Events = state.Events.OrderByDescending(e => e.Through).Select(e => new SiteContinuityEventDto
        {
            Kind = e.Kind, From = e.From, Through = e.Through,
            Minutes = LogForesight.SiteContinuity.Minutes(e), Detail = e.Detail
        }).ToList()
    };
}

public class SiteContinuityEventDto
{
    /// <summary>downtime｜environment</summary>
    public string Kind { get; set; } = string.Empty;
    public DateTime From { get; set; }
    public DateTime Through { get; set; }
    public int Minutes { get; set; }
    public string? Detail { get; set; }
}
