using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using LogForesight.Core.Models;

namespace LogForesight.Web.Models.Dto;

public class ScheduleOptionsDto
{
    public bool Enabled { get; set; }
    public List<ScheduleWindow> Windows { get; set; } = new();
    public bool DebugDump { get; set; }

    /// <summary>是否分析本機主機（回饋十八輪批次D）：預設 true，見 ScheduleOptions.LocalAnalysisEnabled。</summary>
    public bool LocalAnalysisEnabled { get; set; } = true;

    /// <summary>錯過窗口時是否自動補跑：預設 true，見 ScheduleOptions.AutoCatchUp。</summary>
    public bool AutoCatchUp { get; set; } = true;


    /// <summary>AI 的背景補跑窗口（跟隨取數的即時分析不受此限制）</summary>
    public List<ScheduleWindow> AiWindows { get; set; } = new();

    /// <summary>AI 分析併發數</summary>
    public int AiConcurrency { get; set; } = 1;

    /// <summary>已在背景補跑窗口內時為 null（不必說「下一次」，現在就會跑）；<b>沒有設定任何窗口時也是 null</b>，要分辨請看 <see cref="AiWindowConfigured"/></summary>
    public DateTime? NextAiTriggerTime { get; set; }

    /// <summary>是否至少設定了一個可解析的 AI 背景補跑窗口（<c>ScheduleCalculator.HasAnyWindow</c>）；false＝AI 不會自動補跑</summary>
    public bool AiWindowConfigured { get; set; }

    public DateTime? UpdatedAt { get; set; }
    public string? UpdatedByAccount { get; set; }

    /// <summary>顯示格式統一「顯示名稱(帳號)」的素材（docs/archive/FEEDBACK-8-PLAN.md #6）；
    /// 查無對應使用者時為 null，前端退回只顯示帳號</summary>
    public string? UpdatedByDisplayName { get; set; }

    /// <summary>Enabled=false 時為 null（沒有下一次）</summary>
    public DateTime? NextTriggerTime { get; set; }

    /// <summary>回望天數有效上限（歷史資料保留天數）</summary>
    public int MaxBackfillDays { get; set; }

    /// <summary>已有啟用中的 NetIQ 主機。設定從未存過（<see cref="UpdatedAt"/> 為空）時，表單據此預設不勾「分析本機主機」；不影響實際行為</summary>
    public bool HasNetiqHosts { get; set; }
}

public class SaveScheduleOptionsRequest
{
    public bool Enabled { get; set; }
    public List<ScheduleWindow> Windows { get; set; } = new();
    public bool DebugDump { get; set; }

    /// <summary>是否分析本機主機（回饋十八輪批次D）：預設 true。</summary>
    public bool LocalAnalysisEnabled { get; set; } = true;

    /// <summary>錯過窗口時是否自動補跑：預設 true。</summary>
    public bool AutoCatchUp { get; set; } = true;


    /// <summary>AI 的背景補跑窗口（跟隨取數的即時分析不受此限制）</summary>
    public List<ScheduleWindow> AiWindows { get; set; } = new();

    /// <summary>AI 分析併發數（1~8）</summary>
    [Range(1, 8)]
    public int AiConcurrency { get; set; } = 1;
}

/// <summary>最近一趟排程取數的 PRTG 逐日結果（立即執行不計入）。</summary>
public class PrtgLastScheduledDayDto
{
    /// <summary>資料日（yyyy-MM-dd）</summary>
    public string Date { get; set; } = "";

    /// <summary>該日 PRTG 結局（success / partial / failed / no_output / disabled）</summary>
    public string Outcome { get; set; } = "";

    public int Findings { get; set; }
    public int AttributedHosts { get; set; }

    /// <summary>該趟執行 id：維護頁「檢視執行」以 <c>/runs?run=id</c> 直接開該趟執行詳情</summary>
    public long RunId { get; set; }
}

/// <summary>docs/archive/WEB-SCHEDULER-PLAN.md §1.4.4：目前執行中/閒置、觸發來源、最新進度、下次觸發時刻。
/// LastRun* 系列（docs/archive/FEEDBACK-7-PLAN.md）：閒置時顯示「上次執行到底成不成功」，
/// 不然失敗只留在 log 檔，使用者只看過「已開始執行」的 toast 就再也沒有回饋。
/// 站台重啟後 LastRun* 全部為 null（行程內狀態），完整歷史請查執行總表。</summary>

public class ScheduleStatusDto
{
    public bool IsRunning { get; set; }
    public string? TriggerText { get; set; }
    public DateTime? StartedAt { get; set; }

    /// <summary>自動補跑的停止時刻（其餘趟為 null）</summary>
    public DateTime? CatchUpDeadline { get; set; }

    /// <summary>排程趟的停止時刻（所屬窗口實例的結束）；手動與補跑為 null。</summary>
    public DateTime? WindowEnd { get; set; }

    /// <summary>這趟是第幾個窗口、要接上一趟的什麼；只在執行中有值。</summary>
    public string? WindowNote { get; set; }
    public string? LatestMessage { get; set; }

    /// <summary>執行進度（docs/archive/FEEDBACK-8-PLAN.md #2）：netiq 專屬（回饋十七輪批次E 起，
    /// 本機進度改回報到 <see cref="LocalProgressPhase"/>——本機與 NetIQ 並行執行後不能再共用一組
    /// 欄位）。ProgressTotal=0 代表尚未有量化進度可畫（清理／掃描中），前端改顯示不定進度。</summary>
    public string? ProgressPhase { get; set; }
    public int ProgressDone { get; set; }
    public int ProgressTotal { get; set; }


    /// <summary>本機分析進度（回饋十七輪批次E）：與上面的 NetIQ 主／子進度完全獨立的第三條軌，
    /// 本機與 NetIQ 現在並行執行，可能同時都在回報——null＝這次執行本機階段還沒開始或已跳過
    /// （NetiqHosts 範圍），前端不畫這條軌。</summary>
    public string? LocalProgressPhase { get; set; }
    public int LocalProgressDone { get; set; }
    public int LocalProgressTotal { get; set; }

    /// <summary>PRTG 擷取進度（docs/archive/FEEDBACK-37-PLAN.md 批次G1）：與 NetIQ／本機完全獨立的第三條軌。</summary>
    public string? PrtgProgressPhase { get; set; }
    public int PrtgProgressDone { get; set; }
    public int PrtgProgressTotal { get; set; }
    public int PrtgDayCount { get; set; }
    public int PrtgDayIndex { get; set; }

    public bool LocalCompleted { get; set; }
    public bool NetiqCompleted { get; set; }
    public bool PrtgCompleted { get; set; }

    /// <summary>資源守門暫停原因（null 代表未暫停）。</summary>
    public string? PausedReason { get; set; }

    /// <summary>PRTG 暫停閘第幾次拉起；搭配 <see cref="PrtgResumeAt"/>。</summary>
    public int PrtgPausedCount { get; set; }

    /// <summary>PRTG 暫停預計放行的時刻（null＝未暫停）。</summary>
    public DateTime? PrtgResumeAt { get; set; }

    /// <summary>PRTG 停損後本趟待補的台數（0＝沒有停損）。</summary>
    public int PrtgHaltedPending { get; set; }

    /// <summary>上一趟留下的 PRTG 待補裝置數（null＝未知，不顯示）。</summary>
    public int? PrtgPendingDevices { get; set; }

    /// <summary>
    /// 被進行中的手動執行佔用掉的排程窗口起始時刻（null＝沒有）。
    /// 手動觸發不受窗口 End 停止，一趟大回填可以吃掉整段窗口——畫面上原本只看得到
    /// 「排程設了卻沒跑」，看不出原因。
    /// </summary>
    public DateTime? SkippedScheduleAt { get; set; }

    public bool CanStop { get; set; }
    public bool ScheduleEnabled { get; set; }
    public DateTime? NextTriggerTime { get; set; }

    /// <summary>PRTG 的唯讀運作摘要，提供 DevMonitor 顯示目前模組狀態；刻意不包含連線位址或憑證。</summary>
    public bool PrtgEnabled { get; set; }

    /// <summary>PRTG 認證狀態（ok／not_configured／undecryptable）；只有狀態，不含任何憑證內容。</summary>
    public string PrtgCredentialState { get; set; } = "not_configured";
    public string PrtgValueFetchScope { get; set; } = LogForesight.Core.Service.PrtgValueFetchScope.Triggered;
    public string PrtgFetchStrategy { get; set; } = LogForesight.Core.Service.PrtgFetchStrategy.Conservative;
    public int PrtgBackfillDays { get; set; } = LogForesight.Core.Models.SystemSettings.DefaultPrtgBackfillDays;

    /// <summary>PRTG 待補評估資料日清單（yyyy-MM-dd）。</summary>
    public List<string> PrtgPendingDays { get; set; } = new();

    /// <summary>最近一趟 PRTG 異常的資料日（yyyy-MM-dd）。</summary>
    public string? PrtgLastIssueDate { get; set; }

    /// <summary>最近一趟 PRTG 異常的成果狀態（failed / partial / no_output）。</summary>
    public string? PrtgLastIssueOutcome { get; set; }

    /// <summary>最近一趟 PRTG 異常的原因註記。</summary>
    public string? PrtgLastIssueNote { get; set; }

    /// <summary>最近一趟排程取數處理的最新 PRTG 資料日（PRTG 維護頁「最近一次排程驗收」）；近期沒有排程執行或取數執行中為 null。</summary>
    public PrtgLastScheduledDayDto? PrtgLastScheduledDay { get; set; }

    /// <summary>手動全量／指定主機回填執行中：這趟立即執行的 PRTG 日路徑會先等它（docs/PRTG-SPEC.md §5a）。
    /// 讀不到回填狀態端點（權限只及部分主機）的維護者也靠這個布林看到 modal 提示。</summary>
    public bool PrtgBackfillWaiting { get; set; }

    public bool? LastRunSuccess { get; set; }
    public string? LastRunMessage { get; set; }
    public string? LastRunTriggerText { get; set; }
    public DateTime? LastRunEndedAt { get; set; }
    public long? LastRunBatchRunId { get; set; }

    /// <summary>Aggregate NetIQ host-day timing for the current or most recent scheduler run; contains no host identity or source data.</summary>
    public NetiqHostDayTimingDto? NetiqHostDayTiming { get; set; }
}

public class NetiqHostDayTimingDto
{
    public static NetiqHostDayTimingDto? FromSnapshot(NetiqHostDayTimingSnapshot? value) => value is null ? null : new NetiqHostDayTimingDto
    {
        RunId = value.RunId,
        Status = value.Status,
        ExpectedHostDays = value.ExpectedHostDays,
        ObservedHostDays = value.ObservedHostDays,
        CommittedHostDays = value.CommittedHostDays,
        SourceFailedHostDays = value.SourceFailedHostDays,
        UnknownHostDays = value.UnknownHostDays,
        DuplicateHostDays = value.DuplicateHostDays,
        DurationSampleCount = value.DurationSampleCount,
        Overflow = value.Overflow,
        P95Milliseconds = value.P95Milliseconds,
        StartedAtUtc = value.StartedAtUtc,
        CompletedAtUtc = value.CompletedAtUtc
    };

    public long RunId { get; set; }
    public string Status { get; set; } = "incomplete";
    public int ExpectedHostDays { get; set; }
    public int ObservedHostDays { get; set; }
    public int CommittedHostDays { get; set; }
    public int SourceFailedHostDays { get; set; }
    public int UnknownHostDays { get; set; }
    public int DuplicateHostDays { get; set; }
    public int DurationSampleCount { get; set; }
    public bool Overflow { get; set; }
    public double? P95Milliseconds { get; set; }
    public DateTimeOffset StartedAtUtc { get; set; }
    public DateTimeOffset? CompletedAtUtc { get; set; }
}

/// <summary>
/// 給**一般使用者**看的執行中告示（docs/archive/SCALE-FIX-PLAN-2026-08-06.md S-3）。
///
/// 與 <see cref="ScheduleStatusDto"/> 刻意不共用：那個是維運視角（觸發來源、下次觸發時間、
/// 上次成敗、可否停止），需要 DevMonitor／Maintain；這個只回答「現在慢是不是因為在跑分析、
/// 跑到哪了」，任何登入者都看得到，也不透露排程設定。
///
/// 分析跑在站台同一個行程（本輪定案不拆 worker），畫面在分析期間變慢是**預期內的代價**——
/// 這一行告示是那個代價的配套，不是加值功能：使用者知道原因就不會把它當故障回報。
/// </summary>
public class RunActivityDto
{
    public bool IsRunning { get; set; }

    /// <summary>已完成／總數。Total=0＝還沒有量化進度可講（掃描中／清理中），前端只講「進行中」</summary>
    public int Done { get; set; }
    public int Total { get; set; }

    /// <summary>進度的量詞（「台」／「天」）——由後端依階段決定，前端不猜</summary>
    public string? UnitText { get; set; }

    /// <summary>
    /// 這一趟是誰觸發的（「排程」／「手動（某人）」），未執行時為 null。
    /// 文字由 <see cref="LogForesight.Web.Services.RunTriggerText"/> 產生，與排程頁共用同一份判定。
    /// </summary>
    public string? TriggerText { get; set; }

    /// <summary>
    /// 執行中的是不是**取數排程**（true＝取數，false＝只有 AI 分析排程在跑）。
    ///
    /// 這支端點的 <see cref="IsRunning"/> 是「取數或 AI 任一在跑」的聯集，因為告示只要講
    /// 「系統正忙、畫面會變慢」。但**互斥判斷不能用聯集**：主機更新只在取數執行中才會被後端擋下
    /// （`SchedulerRunState.IsRunning`），AI 單獨在跑時那個動作是允許的。
    /// 少了這個欄位，畫面會在 AI 分析期間把「指定主機更新」停用並說「排程執行中」，兩件事都不成立。
    /// 未執行時為 false。
    /// </summary>
    public bool IsFetchRun { get; set; }

    /// <summary>案件待背景逐日同步的件數（全站，與執行狀態無關；兩個分支都填）</summary>
    public int CaseDaySyncPending { get; set; }
}

/// <summary>執行前預覽：範圍實際會涵蓋幾台主機（docs/archive/WEB-SCHEDULER-PLAN.md §1.4.4，複用
/// HostListSelection 的清單語意，與主機頁「不靜默少幾台」同一原則）</summary>
public class RunPreviewDto
{
    public int HostCount { get; set; }

    /// <summary>AI 未設定時為 true（統計模式）。前端可據此在「只補跑失敗或未執行的主機」
    /// 選項旁顯示提示文字，說明此選項在 AI 未設定時的實際語意。</summary>
    public bool AiDisabled { get; set; }

    /// <summary>重新分析會刪除重建的起訖日（yyyy-MM-dd）與天數，NetIQ 與本機分開；那一邊不會跑時為 null</summary>
    public string? RerunFrom { get; set; }
    public int? RerunDays { get; set; }
    public string? LocalRerunFrom { get; set; }
    public int? LocalRerunDays { get; set; }
    public string? RerunTo { get; set; }
}

/// <summary>Scope：all（全部主機）｜segment（網段範圍，NetIQ 主機）｜host（單一主機）｜hosts（指定主機名單，NetIQ 主機）</summary>
public class TriggerRunRequest
{
    public string Scope { get; set; } = "all";
    public string? Segment { get; set; }
    public long? HostId { get; set; }

    /// <summary>Scope=hosts 時的主機名單（執行總表「補跑這些主機」帶入）；其他範圍忽略。上限同 <c>RunMonitorService.MaxRerunHostNames</c></summary>
    public List<string>? HostNames { get; set; }

    /// <summary>一次性回補天數覆寫（1..MaxBackfillDaysLimit，且不可超過 RetentionDays），不落地設定</summary>
    [Range(1, NetiqOptions.MaxBackfillDaysLimit)]
    public int? BackfillDays { get; set; }

    /// <summary>只補跑失敗或未執行的主機（略過已成功且有 AI 分析的），預設 false</summary>
    public bool OnlyMissingOrFailed { get; set; }

    /// <summary>
    /// 重新分析模式：None / Unhandled / UnhandledAndAssigned / All，預設 None。
    ///
    /// **必須標 <see cref="JsonStringEnumConverter"/>**：前端送的是字串（<c>"All"</c>），
    /// 而站台沒有全域註冊字串列舉轉換器，不標的話請求會被 System.Text.Json 擋在綁定階段
    /// （400），且後端單元測試全綠——它們直接建物件，不經過 JSON（見 TriggerRunRequestBindingTests）。
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public RerunMode RerunMode { get; set; } = RerunMode.None;

    /// <summary>
    /// 一併補齊回望期間的 PRTG 逐小時數值（立即執行確認框的勾選，預設 false）。
    /// 只在 PRTG 已啟用、取數策略為保守、回望天數 &gt; 1 時生效，見 ScheduleController.ToRunRequest。
    /// </summary>
    public bool IncludePrtgValues { get; set; }
}

/// <summary>立即執行「一併補齊 PRTG 逐小時數值」的查詢量粗估（GET api/admin/settings/prtg-estimate）。</summary>
public class PrtgValuesEstimateDto
{
    /// <summary>會補的主機數（最新對應中 ok 的清單主機；帶網段時只算那些主機）</summary>
    public int Hosts { get; set; }

    /// <summary>這些主機的裝置上符合 sensor type 白名單的感測器數</summary>
    public int Sensors { get; set; }

    /// <summary>感測器數 × 天數（每顆每天一次 historicdata 查詢）</summary>
    public long Queries { get; set; }

    /// <summary>估算分鐘數：取「查詢數 × 平均 1.5 秒 ÷ 併發設定」與「historicdata 任一 60 秒最多 5 次的配額下界（<c>PrtgFullBackfillPlan.QuotaLowerBoundSeconds</c>）」換算分鐘（皆無條件進位）兩者較大者；不含回應延遲</summary>
    public int Minutes { get; set; }

    /// <summary>查詢次數達到提醒門檻：確認框的勾選預設不勾</summary>
    public bool Large { get; set; }

    /// <summary>無法補（例如白名單為空）的原因；非 null 時確認框停用勾選並顯示原因</summary>
    public string? BlockedReason { get; set; }
}

public class TriggerRunResultDto
{
    public bool Started { get; set; }
    public string Message { get; set; } = string.Empty;
}

/// <summary>AI 分析排程狀態（執行中/閒置、本輪已處理/目標數、待補總數、最後訊息）</summary>
public class AiScheduleStatusDto
{
    public bool IsRunning { get; set; }
    public string? TriggerText { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public string? LatestMessage { get; set; }

    /// <summary>進度軌名稱：執行中為 netiq-ai，閒置為 null（沒有進度可畫）</summary>
    public string? ProgressPhase { get; set; }

    /// <summary>本輪已處理數</summary>
    public int ProgressDone { get; set; }

    /// <summary>本輪目標數</summary>
    public int ProgressTotal { get; set; }

    /// <summary>全庫待補總數</summary>
    public int PendingTotal { get; set; }

    /// <summary>進度單位：件</summary>
    public string UnitText { get; set; } = "件";

    public bool CanStop { get; set; }

    /// <summary>
    /// 閒置原因（非執行中時才有值，見 <see cref="LogForesight.Web.Services.AiIdleReasons"/>）：
    /// 畫面只顯示「閒置 + N 件待補」時，使用者無從分辨是設定沒開、不在窗口、還是真的沒事做。
    /// </summary>
    public string? IdleReason { get; set; }

    /// <summary>閒置原因為 backoff（無進度退避）時的下次自動重試時間，其餘為 null</summary>
    public DateTime? NextRetryAt { get; set; }

    public int AiConcurrency { get; set; } = 1;
    public DateTime? NextTriggerTime { get; set; }

    /// <summary>是否至少設定了一個可解析的 AI 背景補跑窗口；false 時 <see cref="NextTriggerTime"/> 的 null 不代表「在窗口內」</summary>
    public bool AiWindowConfigured { get; set; }
    public bool? LastRunSuccess { get; set; }
    public string? LastRunMessage { get; set; }
    public string? LastRunTriggerText { get; set; }
    public DateTime? LastRunEndedAt { get; set; }
}

/// <summary>手動立即執行 AI 分析請求參數</summary>
public class TriggerAiRunRequest
{
    /// <summary>強制重新分析旗標：true 時整批重標待補，全部重跑</summary>
    public bool ForceRerun { get; set; }
}
