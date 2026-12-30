using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using NLog;

namespace LogForesight.Core.Persistence;

/// <summary>BatchRun.Trigger 的固定值（手動觸發為 "manual:{帳號}"，不在此列）。</summary>
public static class BatchRunTriggers
{
    /// <summary>排程自動觸發</summary>
    public const string Schedule = "schedule";

    /// <summary>取數完成後接續的 AI 分析（不算排程）</summary>
    public const string FetchFollowUp = "fetch-followup";

    /// <summary>手動觸發的前綴（後面接帳號）</summary>
    public const string ManualPrefix = "manual:";
}

/// <summary>BatchRun 的判定擴充：排程觸發判準的唯一出口。</summary>
public static class BatchRunExtensions
{
    /// <summary>取數排程執行的唯一判準：Trigger == schedule 且非 AI 背景工作（AI 不算取數排程的新鮮度或觸發；觸發判定、補跑說明、排程驗收共用）。</summary>
    public static bool IsScheduledFetch(this BatchRun run) =>
        run.Trigger == BatchRunTriggers.Schedule && run.JobType != BatchRun.JobTypeAi;

    /// <summary>
    /// 這一趟能不能算「資料有更新」（狀態另外判定）的唯一判準：排程取數趟，或完整範圍的手動取數趟。
    /// 憑證修好後手動跑一次完整範圍，資料就是新的，不必等到下一個排程窗口；範圍縮小的手動趟、AI 趟與 console 舊趟不算。
    /// </summary>
    public static bool CountsForFreshness(this BatchRun run) =>
        run.IsScheduledFetch() ||
        (run.JobType != BatchRun.JobTypeAi && run.Scope == BatchRunScopes.Full &&
         run.Trigger?.StartsWith(BatchRunTriggers.ManualPrefix, StringComparison.Ordinal) == true);
}

/// <summary>BatchRun.Scope 的固定值（RunScope 的落地字串；舊紀錄與 AI 趟為 null）。</summary>
public static class BatchRunScopes
{
    public const string Full = "full";
    public const string Local = "local";
    public const string NetiqHosts = "netiq-hosts";

    public static string Of(LogForesight.Core.Service.RunScope scope) => scope switch
    {
        LogForesight.Core.Service.RunScope.LocalOnly => Local,
        LogForesight.Core.Service.RunScope.NetiqHosts => NetiqHosts,
        _ => Full
    };
}

/// <summary>
/// 一次批次執行的紀錄（lf_log_lines 的 log_key=batch_runs，每列一筆 JSON、同 RunId 取最後一列）。
///
/// <see cref="FinishedAt"/> 為 null 代表「執行中或異常中斷」——這是刻意的設計：
/// 啟動時先寫一列、結束時回填，於是「掛掉的執行」變成可查詢的狀態
/// （FinishedAt IS NULL 且 StartedAt 超過合理時長），比等到「今天沒紀錄」才發現早一步。
/// </summary>
public class BatchRun
{
    public long RunId { get; set; }
    public string HostName { get; set; } = string.Empty;
    public DateTime StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public int? ExitCode { get; set; }

    /// <summary>執行檔版本——查「這台還在跑舊版」</summary>
    public string AppVersion { get; set; } = string.Empty;

    public string Args { get; set; } = string.Empty;
    public int DaysAnalyzed { get; set; }
    public int AiCalls { get; set; }
    public int AiFailures { get; set; }
    public int WarnCount { get; set; }
    public int ErrorCount { get; set; }

    /// <summary>
    /// 觸發來源（docs/archive/WEB-SCHEDULER-PLAN.md §1.4.4）：<c>schedule</c>｜<c>fetch-followup</c>（AI 跟隨取數）｜
    /// <c>manual:{帳號}</c>｜<c>console</c>（常數見 <see cref="BatchRunTriggers"/>）。舊紀錄沒有這個欄位（JSON 反序列化容忍缺欄，null），Runs 頁顯示為
    /// 「工作排程器」——那正是升級前唯一的觸發來源，語意上等價。
    /// </summary>
    public string? Trigger { get; set; }

    /// <summary>
    /// 優雅停止（docs/archive/WEB-SCHEDULER-PLAN.md §1.4.4：使用者手動停止或執行窗口 End 到點）：
    /// 是「已停止」不是「失敗」——已完成的部分照常保留，剩餘日子由下次執行的缺漏回補自癒，
    /// 執行監控頁據此顯示獨立的「已停止」狀態。舊紀錄缺欄反序列化為 false，語意正確
    /// （過去沒有停止機制）。
    /// </summary>
    public bool Stopped { get; set; }

    /// <summary>
    /// 站台重啟時發現此執行未正常結束，由啟動程序關閉；舊紀錄缺欄反序列化為 false。
    /// </summary>
    public bool Interrupted { get; set; }

    /// <summary>異常中斷關閉時的結束代碼</summary>
    public const int ExitCodeInterrupted = 2;

    /// <summary>
    /// 錯過窗口時自動補跑標示（null＝一般執行或舊紀錄，true＝補跑）。
    /// </summary>
    public bool? CatchUp { get; set; }

    /// <summary>排程趟所屬窗口實例的開始時刻（null＝手動、補跑或舊紀錄）；同一窗口續跑的趟數計數讀它。</summary>
    public DateTime? WindowInstanceStart { get; set; }

    /// <summary>
    /// 作業類型（回饋三十五輪批次D）：null＝取數／分析執行（含舊紀錄，缺欄反序列化為 null）、
    /// <see cref="JobTypeAi"/>＝AI 分析排程的執行。執行總表（主機×日視角）只統計取數執行，
    /// AI 執行走執行紀錄的逐筆視角——它不是「哪台主機哪天跑了沒」的語意。
    /// </summary>
    public string? JobType { get; set; }

    /// <summary>取數趟的範圍（<see cref="BatchRunScopes"/>）；舊紀錄與 AI 趟為 null</summary>
    public string? Scope { get; set; }

    /// <summary>AI 分析排程執行的 <see cref="JobType"/> 值</summary>
    public const string JobTypeAi = "ai";

    /// <summary>本機分析成功天數（null＝舊紀錄或本機未產出）</summary>
    public int? LocalDaysAnalyzed { get; set; }

    /// <summary>本機分析失敗天數（null＝舊紀錄或本機未產出）</summary>
    public int? LocalDaysFailed { get; set; }

    /// <summary>NetIQ 機房分析成功主機日數（null＝舊紀錄或 NetIQ 未產出）</summary>
    public int? NetiqDaysAnalyzed { get; set; }

    /// <summary>NetIQ 機房分析失敗主機日數（null＝舊紀錄或 NetIQ 未產出）</summary>
    public int? NetiqDaysFailed { get; set; }

    /// <summary>這趟結束時仍待複查（來源回 0 筆、尚未定案）的 NetIQ 主機日數＝本趟新記的＋本趟因未滿複查間隔而延後的（null＝舊紀錄）</summary>
    public int? NetiqEmptyPending { get; set; }

    /// <summary>NetIQ 機房分析已完成跳過的主機日數（null＝舊紀錄或 NetIQ 未產出）</summary>
    public int? NetiqHostsSkipped { get; set; }

    /// <summary>
    /// PRTG 擷取成果狀態：<see cref="PrtgOutcomeDisabled"/> | <see cref="PrtgOutcomeSuccess"/> |
    /// <see cref="PrtgOutcomePartial"/> | <see cref="PrtgOutcomeFailed"/> | <see cref="PrtgOutcomeNoOutput"/>。null＝舊紀錄或本次未執行 PRTG。
    /// </summary>
    public string? PrtgOutcome { get; set; }

    /// <summary>
    /// 趟次層的 PRTG 結局原因（目前只有 <see cref="PrtgOutcomeDisabled"/> 早退時寫入：未啟用／尚未設定認證資訊／憑證無法解密）。
    /// 放趟次而不放 <see cref="PrtgDays"/>：早退沒有逐日統計，硬補一筆會改變 <c>LastRunIssue</c> 與補評估判定。
    /// null＝舊紀錄或沒有原因要說明。
    /// </summary>
    public string? PrtgOutcomeNote { get; set; }

    /// <summary>PRTG 觸發式取數目標感測器數（null＝舊紀錄或 PRTG 未產出）</summary>
    public int? PrtgSensorsFetched { get; set; }

    /// <summary>這趟的取數策略（conservative | aggressive，null＝舊紀錄）；保守策略夜間不做觸發式取數，畫面不顯示 sensor 數</summary>
    public string? PrtgStrategy { get; set; }

    /// <summary>PRTG 觸發式取數失敗感測器數（null＝舊紀錄或 PRTG 未產出）</summary>
    public int? PrtgSensorsFailed { get; set; }

    /// <summary>PRTG 觸發式取數問題主機數（null＝舊紀錄或 PRTG 未產出）</summary>
    public int? PrtgTriggeredHosts { get; set; }

    /// <summary>PRTG 未啟用或憑證不可用（<see cref="PrtgOutcome"/>；原因見 <see cref="PrtgOutcomeNote"/>）</summary>
    public const string PrtgOutcomeDisabled = "disabled";

    /// <summary><see cref="PrtgOutcomeNote"/>：設定中 PRTG 整合未啟用</summary>
    public const string PrtgNoteNotEnabled = "PRTG 未啟用";

    /// <summary><see cref="PrtgOutcomeNote"/>：已啟用但連線位址或認證資訊沒填完整</summary>
    public const string PrtgNoteNotConfigured = "尚未設定認證資訊";

    /// <summary><see cref="PrtgOutcomeNote"/>：認證密文存在但解不開（金鑰檔與資料庫不相符）</summary>
    public const string PrtgNoteUndecryptable = "憑證無法解密，請到 PRTG 維護頁重新輸入";

    /// <summary>PRTG 擷取成功（<see cref="PrtgOutcome"/>）</summary>
    public const string PrtgOutcomeSuccess = "success";

    /// <summary>PRTG 擷取部分成功（<see cref="PrtgOutcome"/>）</summary>
    public const string PrtgOutcomePartial = "partial";

    /// <summary>PRTG 擷取失敗（<see cref="PrtgOutcome"/>）</summary>
    public const string PrtgOutcomeFailed = "failed";

    /// <summary>階段全部成功，但本趟沒有任何可評估的對象（<see cref="PrtgOutcome"/>；原因見 <see cref="PrtgDayStat.Note"/>）</summary>
    public const string PrtgOutcomeNoOutput = "no_output";

    /// <summary>逐日 PRTG 統計（null＝舊紀錄或未執行 PRTG）</summary>
    public List<PrtgDayStat>? PrtgDays { get; set; }

    /// <summary>各階段起訖（null＝舊紀錄，不從舊 log 推算；鍵見 <see cref="LogForesight.Core.Service.RunTimingPhases"/>）</summary>
    public List<RunPhaseRecord>? Phases { get; set; }

    /// <summary>本趟開始時的記憶體里程碑（null＝舊紀錄或讀不到）</summary>
    public RunMemoryMark? MemoryStart { get; set; }

    /// <summary>本趟結束（寫出最終列前）的記憶體里程碑（null＝舊紀錄、異常中斷或讀不到）</summary>
    public RunMemoryMark? MemoryEnd { get; set; }

    /// <summary>寫入用的獨立副本：寫入時其他路徑可能正在改階段清單，序列化不能直接讀活的物件</summary>
    public BatchRun Snapshot()
    {
        var copy = (BatchRun)MemberwiseClone();
        copy.PrtgDays = PrtgDays?.ToList();
        copy.Phases = Phases?.Select(phase => phase with { }).ToList();
        return copy;
    }
}

/// <summary>
/// 執行紀錄的記憶體里程碑（只放判斷「這趟吃了多少」的最小欄位；快取明細不進執行紀錄，避免每趟列變大）。
/// 數值單位為 bytes；null 表示讀不到。
/// </summary>
public sealed record RunMemoryMark(
    DateTime At,
    long? WorkingSetBytes,
    long? PeakWorkingSetBytes,
    long? ManagedHeapBytes,
    long? GcCommittedBytes,
    long? LohSizeBytes,
    long? HardLimitBytes,
    long? SqliteHeapHighwaterBytes,
    int? NlogRuleCount);

/// <summary>執行紀錄的單一階段。FinishedAt／Outcome 為 null＝進行中或該趟異常中斷。</summary>
public sealed record RunPhaseRecord(string Key, DateTime StartedAt)
{
    public DateTime? FinishedAt { get; set; }
    public string? Outcome { get; set; }
    public string? Note { get; set; }
}

/// <summary>PRTG 單日擷取與分析統計摘要（逐日 PRTG 統計）。</summary>
public sealed record PrtgDayStat(
    DateTime Date,
    string Outcome,
    int Findings,
    int AttributedHosts,
    bool MapAvailable,
    int TriggerHosts,
    int TargetSensors,
    int FailedSensors,
    string? Note = null,
    /// <summary>該日 PRTG 未完整評估並發佈，或結構同步失敗；排程下次自動補評估（舊 JSON 缺欄為 false）。</summary>
    bool NeedsReevaluation = false,
    /// <summary>該趟對這一天有完整的來源同步（Full 範圍、同步與主機對應都成立，或沿用同日另一趟）；同日下一個窗口據此不再同步（舊 JSON 缺欄為 false）。</summary>
    bool SourceSynced = false,
    /// <summary>來源同步實際發生的時刻；沿用趟沿用來源的值，不寫自己的開跑時間（舊 JSON 缺欄為 null）。</summary>
    DateTime? SourceSyncedAt = null,
    /// <summary>感測器沒同步到的裝置，下一個窗口只補這些（null＝舊紀錄，資訊未知；空＝全部完成）。</summary>
    IReadOnlyList<long>? PendingSensorDevices = null,
    /// <summary>狀態變更沒取到的裝置，下一個窗口只補這些（null＝舊紀錄，資訊未知；空＝全部完成）。</summary>
    IReadOnlyList<long>? PendingMessageDevices = null);

/// <summary>執行紀錄的共用查詢：同一份「最新一筆」判定，不各寫一份。</summary>
public static class BatchRunQueries
{
    /// <summary>取數類（排除 AI）中，依 StartedAt、RunId 由新到舊第一筆 PrtgDays 含該日者；沒有回 null。</summary>
    public static (BatchRun Run, PrtgDayStat Stat)? LatestPrtgDayStat(IEnumerable<BatchRun> runs, DateTime day)
    {
        var date = day.Date;
        foreach (var run in runs.Where(r => r.JobType != BatchRun.JobTypeAi && r.PrtgDays != null)
                     .OrderByDescending(r => r.StartedAt).ThenByDescending(r => r.RunId))
        {
            var stat = run.PrtgDays!.FirstOrDefault(s => s.Date.Date == date);
            if (stat != null) return (run, stat);
        }

        return null;
    }
}

/// <summary>
/// 執行期間的診斷紀錄（↔ lf_batch_run_logs）。
/// **只收 Warn 以上與固定的 Info 里程碑**，不是把整個 NLog 檔灌進來——
/// 完整診斷仍在 logs\logforesight.log，這裡負責「一眼確認有沒有問題」。
/// </summary>
public class BatchRunLog
{
    public long LogId { get; set; }
    public long RunId { get; set; }
    public DateTime LoggedAt { get; set; }

    /// <summary>Info | Warn | Error | Fatal</summary>
    public string Level { get; set; } = string.Empty;

    public string Logger { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;

    /// <summary>完整堆疊（只有 Error/Fatal 有）</summary>
    public string? ExceptionText { get; set; }

    /// <summary>寫這一行的路線（local／netiq／prtg）；不屬於任何一路、或舊紀錄為 null 且不寫出</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Route { get; set; }
}

/// <summary>
/// 一次批次執行的紀錄存取（log key=batch_runs ＋ batch_run_logs，append-only）。
///
/// 執行紀錄是 append-only 但需要「回填結束時間」——實作方式是再 append 一列同 RunId 的完整紀錄，
/// 讀取時同 RunId 取最後一列。這樣寫入端維持純附加，
/// 而批次執行中途被強制中斷時，先前寫的「開始」那一列仍然留著，正好就是我們要偵測的狀態。
/// </summary>
public class BatchRunStore
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    /// <summary>
    /// 續號探測的回看行數（docs/archive/SCALE-ISSUE-FIRST-PLAN.md N4）。
    /// 只看最後一行時，那一行剛好損毀就會讓續號從 0 重來、與既有紀錄重號；
    /// 損毀通常是連續的一小段，回看 10 行足以跨過去，而這仍是索引 (log_key, seq)
    /// 的同一次反向 seek，成本與讀一行幾乎相同——不值得為此退回全表掃描。
    ///
    /// **為什麼要取這 N 行裡的最大值、不能只取最後一筆可解析的**：執行紀錄是 append-only，
    /// 「結束」列帶的是該趟**開始時**配到的 RunId。取數與 AI 排程可以並行，附加順序可能是
    /// 「開始 100 → 開始 101 → 結束 101 → 結束 100」，尾端那一列的 RunId 是 100；只取它會把
    /// 下一趟配成 101，與既有的 101 撞號——撞號後兩趟執行被合併成一筆、診斷行整批錯掛。
    /// 32 行足以涵蓋「同時活著的執行數 × 2」再加上一段損毀容忍。
    /// </summary>
    internal const int IdProbeLines = 32;

    /// <summary>
    /// SQL 端依**附加時間**窄化時往前多放的緩衝天數。
    /// 附加時間（寫入 DB 的那一刻）與業務時間（<see cref="BatchRun.StartedAt"/>／
    /// <see cref="BatchRunLog.LoggedAt"/>）不是同一個東西：跨午夜執行、時鐘誤差、
    /// 或先寫「開始」列再回填的情境，都會出現「業務時間在範圍內、附加時間略早於 cutoff」的列。
    /// 多放一天讓這些列留在候選集裡，精確判斷仍由記憶體端的業務時間過濾負責。
    /// </summary>
    private const int AppendTimeBufferDays = 1;

    /// <summary>
    /// 單筆執行查詢（<see cref="GetRun"/>）的預設回看窗口：沿用執行紀錄保留天數的出廠預設
    /// （<see cref="SystemSettings.DefaultRunLogRetentionDays"/>）——保留期以外的列本來就會被
    /// <see cref="Prune"/> 清掉。這個 store 建構時拿不到系統設定（建構式簽章為寫入端共用），
    /// 因此保留天數被調得比預設更長時，窗口內找不到就退回全撈（見 <see cref="GetRun"/>），
    /// 對外行為與改動前完全一致。
    /// </summary>
    private const int RunLookupWindowDays = SystemSettings.DefaultRunLogRetentionDays;

    private readonly EfJsonLogStore _runs;
    private readonly EfJsonLogStore _logs;
    private readonly object _lock = new();
    private long _lastObservedRunId;
    private long _lastLogId;
    private readonly bool _runTailUnreadable;
    private readonly bool _logTailUnreadable;

    public BatchRunStore(EfJsonLogStore runs, EfJsonLogStore logs)
    {
        _runs = runs;
        _logs = logs;

        // 續號起點以反向 seek 取得，不再整份讀回——這裡是 Singleton store 的建構式，
        // 全撈等於站台啟動時同步讀十萬列並逐行解析。
        _lastObservedRunId = _runs.ProbeMaxId<BatchRun>(r => r.RunId, IdProbeLines, "執行紀錄", LfJsonOptions.Compact, out _runTailUnreadable);
        _lastLogId = _logs.ProbeMaxId<BatchRunLog>(l => l.LogId, IdProbeLines, "執行診斷紀錄", LfJsonOptions.Compact, out _logTailUnreadable);
    }

    /// <summary>啟動時登記，回傳配發的 RunId</summary>
    public long StartRun(BatchRun run)
    {
        lock (_lock)
        {
            _lastObservedRunId = run.RunId = _runs.ReserveMonotonicId(_lastObservedRunId, _runTailUnreadable);
            AppendRunLine(run);
            return run.RunId;
        }
    }

    /// <summary>結束時回填統計與結束時間</summary>
    public void FinishRun(BatchRun run)
    {
        lock (_lock)
        {
            AppendRunLine(run);
        }
    }

    /// <summary>
    /// 關閉 lookbackDays 天內、StartedAt 早於 startedBefore 且 FinishedAt 為空的執行：追加一列同 RunId 的紀錄（FinishedAt=now、ExitCode=ExitCodeInterrupted、Interrupted=true，其餘欄位沿用最後一列），
    /// 並為每筆追加一則診斷行（Level="Info"、Logger="Milestone"、Message="站台重啟時發現此執行未正常結束，標記為異常中斷"）。回傳關閉筆數。
    /// <paramref name="startedBefore"/> 傳本行程的啟動時刻：本行程自己剛開始的執行（例如 AI 排程與本程序同時在啟動後開跑）
    /// 也是 FinishedAt 為空，但它們活著，不能被當成中斷關掉。
    /// </summary>
    public int CloseUnfinishedRuns(DateTime now, int lookbackDays, DateTime startedBefore)
    {
        var unfinished = GetRecentRuns(lookbackDays, null)
            .Where(r => r.FinishedAt == null && r.StartedAt < startedBefore)
            .ToList();

        foreach (var run in unfinished)
        {
            run.FinishedAt = now;
            run.ExitCode = BatchRun.ExitCodeInterrupted;
            run.Interrupted = true;
            FinishRun(run);

            AppendLog(new BatchRunLog
            {
                RunId = run.RunId,
                LoggedAt = now,
                Level = "Info",
                Logger = "Milestone",
                Message = "站台重啟時發現此執行未正常結束，標記為異常中斷"
            });
        }

        return unfinished.Count;
    }

    public void AppendLog(BatchRunLog log)
    {
        lock (_lock)
        {
            _lastLogId = log.LogId = _logs.ReserveMonotonicId(_lastLogId, _logTailUnreadable);
            if (log.LoggedAt == default) log.LoggedAt = DateTime.Now;

            _logs.AppendLine(JsonSerializer.Serialize(log, LfJsonOptions.Compact));
        }
    }

    /// <summary>近 N 天的執行紀錄（執行監控總表）</summary>
    public List<BatchRun> GetRecentRuns(int days, IReadOnlyCollection<string>? hostNames)
    {
        var cutoff = DateTime.Today.AddDays(-days + 1);

        // SQL 端先以附加時間窄化（含緩衝，不保證精確：CreatedAt 為 null 的既存列一律留下），
        // 業務時間的精確判斷仍在記憶體端做，不可因為「SQL 已經篩過」就拿掉。
        var runs = LatestPerRunStream(_runs.EnumerateLines(cutoff.AddDays(-AppendTimeBufferDays), null)).Values
            .Where(r => r.StartedAt.Date >= cutoff);

        // hostNames 為 null = 不限；空集合 = 查不到（與其他查詢介面同一語意）
        if (hostNames != null)
        {
            var names = hostNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
            runs = runs.Where(r => names.Contains(r.HostName));
        }

        return runs.OrderByDescending(r => r.StartedAt).ToList();
    }

    /// <summary>
    /// 單筆執行。RunId 在 JSON 內容裡、不是資料表欄位，無法直接下推 SQL——
    /// 改以保留期窗口窄化候選集後在記憶體比對。
    ///
    /// 退回全撈只在**這個 runId 有可能存在於窗口之外**時發生：RunId 單調遞增，
    /// 若它小於窗口內最小的 RunId，代表是保留天數被調得比出廠預設更長時的舊列，值得全撈一次；
    /// 若它落在窗口內的 RunId 範圍之間卻沒找到（已被清除、或根本不存在——舊書籤、手改網址），
    /// 全撈也不會找到，只是把本輪要消滅的整份讀取變成每次查無此執行都付一次。
    /// 窗口內完全沒有列時無從判斷（可能是保留期拉長後長期未執行的站台），維持全撈一次。
    /// 這條規則倚賴 RunId 單調遞增；唯一的例外是尾端整段損毀讓 <see cref="EfJsonLogStore.ProbeMaxId{T}"/> 回 0
    /// 重新續號（那時已記 Warn），此後號碼較大的舊執行會被判成不存在——那是資料已損毀的後果，
    /// 不值得為它讓每次查無此執行都付整份讀取。RunId 從 1 起算，非正數直接視為不存在。
    /// </summary>
    public BatchRun? GetRun(long runId)
    {
        if (runId <= 0) return null;

        var from = DateTime.Today.AddDays(-RunLookupWindowDays - AppendTimeBufferDays);
        // 串流只保留目標列；窗口最小 RunId 要看過每一列才準，所以不提早停止
        long? minInWindow = null;
        var window = LatestPerRunStream(_runs.EnumerateLines(from, null), r => r.RunId == runId,
            r => minInWindow = minInWindow is { } m && m <= r.RunId ? m : r.RunId);
        if (window.TryGetValue(runId, out var hit)) return hit;

        var mayBeOlderThanWindow = minInWindow == null || runId < minInWindow;
        return mayBeOlderThanWindow
            ? LatestPerRunStream(_runs.EnumerateLines(null, null), r => r.RunId == runId).GetValueOrDefault(runId)
            : null;
    }

    /// <summary>
    /// 單次執行的診斷紀錄。先取得該執行的時間範圍，再以該範圍（前後各留緩衝）窄化 log 分區。
    /// 找不到該執行時與改動前同樣是空清單；**執行中**的執行（FinishedAt 為 null）上界取現在時間，
    /// 不會因為沒有結束時間就回空。
    ///
    /// **窄化的結果就是最終結果，沒有「撈不到就全撈」的退路**，依據是：診斷行的業務時間與附加時間
    /// 同源——<see cref="AppendLog"/> 把 <see cref="BatchRunLog.LoggedAt"/> 設為寫入當下，
    /// 底層 <c>AppendLine</c> 寫的附加時間也是寫入當下，兩者相差毫秒級；而診斷行必然寫在該次執行
    /// 進行中，因此一定落在 [StartedAt-緩衝, (FinishedAt ?? 現在)+緩衝] 裡。
    /// 退路唯一會被觸發的情境反而是「這趟執行一行診斷都沒有」（NLog target 只收 Warn 以上，
    /// 乾淨執行本來就是零行）——那是最常見的情況，留著退路等於把全撈變成常態路徑。
    /// 升級前寫入、沒有附加時間的既存列也不會漏：底層對這種列一律視為在範圍內。
    /// 這個前提由測試釘住（有診斷行的執行必須只靠窄化就取得全部的行）。
    /// </summary>
    public List<BatchRunLog> GetLogs(long runId)
    {
        var run = GetRun(runId);
        if (run == null) return new List<BatchRunLog>();

        var from = run.StartedAt.AddDays(-AppendTimeBufferDays);
        var until = run.FinishedAt ?? DateTime.Now;
        if (until < run.StartedAt) until = run.StartedAt;

        return SelectLogs(ReadLogs(from, until.AddDays(AppendTimeBufferDays)), runId);
    }

    private static List<BatchRunLog> SelectLogs(IEnumerable<BatchRunLog> logs, long runId) =>
        logs.Where(l => l.RunId == runId).OrderBy(l => l.LogId).ToList();

    /// <summary>近 N 天的 Error/Fatal 紀錄（異常彙總）</summary>
    public List<BatchRunLog> GetRecentErrors(int days) => GetRecentLogs(days, includeWarn: false);

    /// <summary>
    /// 近 N 天的 Error/Fatal（<paramref name="includeWarn"/> 為 true 時加上 Warn）紀錄，新到舊。
    /// 逐行讀取、逐行篩選，只把符合等級的行留在記憶體——診斷行大多是 Info（含 Output 白話訊息），
    /// 不再先整段載入再篩。
    /// </summary>
    public List<BatchRunLog> GetRecentLogs(int days, bool includeWarn)
    {
        var result = new List<BatchRunLog>();

        ForEachRecentLog(days, l =>
        {
            if (l.Level is "Error" or "Fatal" || (includeWarn && l.Level == "Warn")) result.Add(l);
        });

        return result.OrderByDescending(l => l.LoggedAt).ToList();
    }

    /// <summary>
    /// 逐筆處理近 N 天（<see cref="BatchRunLog.LoggedAt"/> 的日期不早於 [今天-N+1]）的全部診斷行，不緩衝。
    /// 與 <see cref="GetRecentRuns"/> 同一套：SQL 端粗篩（含緩衝），業務時間的判斷在記憶體端。
    /// 異常彙總與診斷匯出共用這個期間定義，兩邊的次數才對得上。
    /// </summary>
    public void ForEachRecentLog(int days, Action<BatchRunLog> action)
    {
        var cutoff = DateTime.Today.AddDays(-days + 1);
        ForEachLog(cutoff.AddDays(-AppendTimeBufferDays), null, l =>
        {
            if (l.LoggedAt.Date < cutoff) return;
            action(l);
        });
    }

    /// <summary>
    /// 依附加時間範圍逐筆處理診斷行（不緩衝；單行損毀照舊跳過）。窄化不保證精確，
    /// 業務時間的判斷由呼叫端的 <paramref name="action"/> 負責。
    /// </summary>
    public void ForEachLog(DateTime? from, DateTime? to, Action<BatchRunLog> action)
    {
        foreach (var line in _logs.EnumerateLines(from, to))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            BatchRunLog? item;
            try { item = JsonSerializer.Deserialize<BatchRunLog>(line, LfJsonOptions.Compact); }
            catch (JsonException) { continue; } // 逐行獨立：單行損毀只跳過該行
            if (item != null) action(item);
        }
    }

    /// <summary>
    /// 依 RunId 一次取回多筆執行（異常彙總解析站台用）。與 <see cref="GetRun"/> 同一套窗口規則，
    /// 但整批只讀一次窗口、最多退回全撈一次，不逐筆呼叫 GetRun。找不到的 RunId（已被保留期清除）不在結果內。
    /// </summary>
    public Dictionary<long, BatchRun> GetRunsByIds(IReadOnlyCollection<long> runIds)
    {
        var found = new Dictionary<long, BatchRun>();
        if (runIds.Count == 0) return found;

        var from = DateTime.Today.AddDays(-RunLookupWindowDays - AppendTimeBufferDays);
        long minInWindow = long.MaxValue;
        var window = LatestPerRunStream(_runs.EnumerateLines(from, null), r => runIds.Contains(r.RunId),
            r => { if (r.RunId < minInWindow) minInWindow = r.RunId; });
        foreach (var r in window.Values) found[r.RunId] = r;

        var missing = runIds.Where(id => id > 0 && !found.ContainsKey(id)).ToList();
        if (missing.Any(id => id < minInWindow))
        {
            foreach (var r in LatestPerRunStream(_runs.EnumerateLines(null, null), r => runIds.Contains(r.RunId)).Values)
                found[r.RunId] = r;
        }
        return found;
    }

    /// <summary>
    /// 清除超過保留天數的執行紀錄與診斷紀錄，回傳合計刪除筆數（docs/archive/HISTORY.md P0-3）。
    /// 依附加時間（非 StartedAt/LoggedAt 業務時間）判斷——批次每日執行，兩者實務上等價，
    /// 且直接用附加時間可讓底層 SQL 端整批刪，不必逐行反序列化 JSON 比對業務日期。
    /// </summary>
    public int Prune(int retentionDays)
    {
        var cutoff = DateTime.Today.AddDays(-retentionDays);
        return _runs.Prune(cutoff) + _logs.Prune(cutoff);
    }

    /// <summary>
    /// 同一 RunId 取最後一列——「結束」那一列會覆蓋先前的「開始」。依附加順序（升冪）逐行串流，
    /// 後到覆蓋先到；<paramref name="keep"/> 通過的列才留下，<paramref name="onEach"/> 則對每個解析成功的列都呼叫
    /// （不受 keep 影響，供呼叫端累計窗口統計）。
    /// </summary>
    private static Dictionary<long, BatchRun> LatestPerRunStream(IEnumerable<string> lines,
        Func<BatchRun, bool>? keep = null, Action<BatchRun>? onEach = null)
    {
        var latest = new Dictionary<long, BatchRun>();
        foreach (var r in JsonLogParser.ParseStream<BatchRun>(lines, LfJsonOptions.Compact))
        {
            onEach?.Invoke(r);
            if (keep == null || keep(r)) latest[r.RunId] = r;
        }
        return latest;
    }

    private void AppendRunLine(BatchRun run) =>
        _runs.AppendLine(JsonSerializer.Serialize(run, LfJsonOptions.Compact));

    /// <summary>附加時間落在範圍內的診斷紀錄行（SQL 端窄化，不保證精確）</summary>
    private List<BatchRunLog> ReadLogs(DateTime? from, DateTime? to) =>
        JsonLogParser.Parse<BatchRunLog>(_logs.ReadLines(from, to), LfJsonOptions.Compact);
}

/// <summary>
/// 批次執行狀態判定（任務 A-3：由 RunMonitorService 抽出，作為全系統唯一的狀態判定）。
/// </summary>
public static class BatchRunStatus
{
    public const string Running = "running";
    public const string Stuck = "stuck";
    public const string Stopped = "stopped";
    public const string Failed = "failed";
    public const string Warning = "warning";
    public const string Success = "success";

    /// <summary>
    /// 單筆 BatchRun 的狀態判定。
    /// Stopped 優先於 exit code／錯誤計數判定（docs/archive/WEB-SCHEDULER-PLAN.md §1.4.4）：
    /// 優雅停止是「已停止」不是「失敗」；停止前累積的警告/錯誤仍顯示在各自的計數欄，不會被藏起來。
    /// </summary>
    /// <param name="heldByThisProcess">本行程仍持有這筆執行（RunState 的目前執行）：未結束時一律視為執行中、不看逾時門檻——
    /// AI 積壓消化與大規模取數可以合理地跑超過門檻；門檻只用來判定「沒人持有卻沒結束」的孤兒紀錄。</param>
    public static string Compute(BatchRun run, DateTime now, TimeSpan stuckThreshold, bool heldByThisProcess = false)
    {
        if (run.FinishedAt == null)
            return heldByThisProcess ? Running : now - run.StartedAt > stuckThreshold ? Stuck : Running;
        if (run.Interrupted) return Stuck;
        if (run.Stopped) return Stopped;
        if (run.ExitCode != 0) return Failed;
        if (run.ErrorCount > 0) return Failed;
        if (run.WarnCount > 0 || run.AiFailures > 0) return Warning;
        return Success;
    }

    /// <summary>成功或有警告但完成，資料都確實更新了</summary>
    public static bool UpdatedData(string status) => status is Success or Warning;
}
