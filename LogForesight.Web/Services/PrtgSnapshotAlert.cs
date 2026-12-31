using LogForesight.Core.Service;

namespace LogForesight.Web.Services;

/// <summary>快照警示判定結果。三種原因互斥，嚴重度依序：停止、逾時無成功、取樣不足。</summary>
/// <param name="Stopped">快照因待寫檔無法使用而停止（保守策略下立即警示）</param>
/// <param name="NoRecentSuccess">目標非空卻超過門檻沒有成功取樣</param>
/// <param name="StopCode">待寫檔停止原因碼（Stopped 時有值）</param>
/// <param name="SilentSince">NoRecentSuccess 時的起算時間</param>
public sealed record PrtgSnapshotAlert(bool Stopped, bool NoRecentSuccess, string? StopCode, DateTime? SilentSince)
{
    public static PrtgSnapshotAlert None { get; } = new(false, false, null, null);

    /// <summary>近 24 個完整小時中，取樣不足的小時達 <see cref="LowSamplingHoursThreshold"/>。</summary>
    public bool LowSampling { get; init; }

    /// <summary>取樣不足的小時數（LowSampling 時有值）</summary>
    public int LowSamplingHours { get; init; }

    /// <summary>不足小時中最常見的原因碼；沒有紀錄的小時記為 <see cref="NotRunningReason"/></summary>
    public string? LowSamplingReason { get; init; }

    /// <summary>取樣不足的小時（LowSampling 時有值，由舊到新）：健康頁列出這幾個小時，不列「最近兩小時」</summary>
    public IReadOnlyList<DateTime> ShortHours { get; init; } = Array.Empty<DateTime>();

    public bool Any => Stopped || NoRecentSuccess || LowSampling;

    /// <summary>維護頁與檢查清單用的代碼：none｜stopped｜no-recent-success｜low-sampling</summary>
    public string Code => Stopped ? "stopped" : NoRecentSuccess ? "no-recent-success" : LowSampling ? "low-sampling" : "none";

    /// <summary>超過這個長度沒有成功取樣就警示（暫定 6 小時）。</summary>
    public static readonly TimeSpan NoSuccessThreshold = TimeSpan.FromHours(6);

    /// <summary>一個小時成功輪數不到期望輪數的這個比例就算取樣不足（暫定 75%）。</summary>
    public const double LowSamplingRoundRatio = 0.75;

    /// <summary>近 24 個完整小時中取樣不足的小時達這個數就警示（暫定 6）。</summary>
    public const int LowSamplingHoursThreshold = 6;

    /// <summary>沒有診斷紀錄的小時（行程不在）顯示的原因</summary>
    public const string NotRunningReason = "站台未執行";

    /// <summary>沒有原因碼、但有批次查詢失敗的小時（嘗試批數多於成功批數；升級前留下的小時）</summary>
    public const string BatchFailedReason = "batch-failed";

    /// <summary>沒有任何原因碼也沒有失敗批次的小時</summary>
    public const string RoundsShortReason = "取樣輪數不足";

    /// <summary>原因碼的白話說明（畫面用；匯出保留原因碼）。認不得的碼原樣顯示。</summary>
    public static string ReasonLabel(string? code) => code switch
    {
        null => "不明",
        BatchFailedReason => "查詢 PRTG 失敗（原因未分類）",
        PrtgSnapshotFailureReasons.ConnectTimeout => "與 PRTG 建立連線逾時",
        PrtgSnapshotFailureReasons.ResponseTimeout => "等候 PRTG 回應逾時",
        PrtgSnapshotFailureReasons.Transport => "連不上 PRTG",
        PrtgSnapshotFailureReasons.HttpStatus => "PRTG 回應錯誤狀態",
        PrtgSnapshotFailureReasons.Credential => "PRTG 認證失敗",
        PrtgSnapshotFailureReasons.Other => "查詢 PRTG 失敗（其他原因）",
        PrtgSnapshotFailureReasons.ConnectRetriedOk => "建立連線逾時、重試成功",
        "snapshot-window-incomplete" => "一輪快照沒能在採樣間隔內完成（PRTG 回應慢）",
        PrtgSnapshotSkipReasonCodes.ConnectionNotConfigured => "PRTG 連線設定不齊",
        PrtgSnapshotSkipReasonCodes.PrtgDisabled => "PRTG 擷取未啟用",
        PrtgSnapshotSkipReasonCodes.StructureSyncActive => "結構同步執行中，暫停快照",
        PrtgSnapshotSkipReasonCodes.BackfillActive => "歷史回填執行中，暫停快照",
        PrtgSnapshotSkipReasonCodes.NightlyFetchPrtgPhase => "夜間取數正在 PRTG 階段，暫停快照",
        PrtgSnapshotSkipReasonCodes.MaintenanceWindow => "維護時段暫停快照",
        PrtgSnapshotSkipReasonCodes.MaintenanceConfirmed => "已確認維護暫停快照",
        "startup-partial-hour" => "站台啟動的那一小時，資料不滿一小時",
        "local-journal-unavailable" => "本機待寫檔無法使用",
        "database-write-failed" => "寫入資料庫失敗",
        "snapshot-empty-scope-idle" => "快照範圍為空",
        "recent-state-queue-deferred" => "近期狀態補抓佇列延後",
        PrtgSnapshotJournalStopCodes.DatabaseMismatch or PrtgSnapshotJournalStopCodes.SourceChanged or PrtgSnapshotJournalStopCodes.Unavailable
            => "待寫檔無法使用",
        _ => code
    };

    /// <summary>取樣不足的說明句（健康頁與 PRTG 維護頁鏡像狀態共用）。</summary>
    public static string LowSamplingText(PrtgSnapshotAlert alert) =>
        $"近 24 小時有 {alert.LowSamplingHours} 個小時快照取樣不足（成功輪數未達期望的 {(int)(LowSamplingRoundRatio * 100)}%），" +
        $"最常見原因：{ReasonLabel(alert.LowSamplingReason)}";

    /// <summary>
    /// 唯一判定點（系統健康與 PRTG 維護頁共用）。
    /// 只在 PRTG 擷取啟用且策略為保守時適用：激進策略夜間會逐顆查歷史值，快照缺口不構成同樣的風險。
    /// 6 小時從「站台啟動時間與最近成功時間取晚者」起算（剛啟動不警示）；目標為空不警示（維持 no-targets）。
    /// 取樣不足看 <paramref name="recent"/>（近 24 個完整小時，<see cref="PrtgSnapshotDiagnosticsService.ReadRecent"/>）：
    /// 只看輪數不看數值品質（被歷史值覆蓋的小時照算）、沒有紀錄的小時算 0 輪、不因重啟重新起算、預期暫停與 PRTG 擷取停用不算，
    /// 早於 <paramref name="firstRecordedHour"/>（快照第一筆診斷）的小時不看。
    /// </summary>
    public static PrtgSnapshotAlert Evaluate(bool prtgEnabled, string? fetchStrategy, PrtgSnapshotStatus status, DateTime now,
        IReadOnlyList<PrtgSnapshotHourDiagnostic> recent, DateTime? firstRecordedHour)
    {
        if (!prtgEnabled) return None;
        if (PrtgFetchStrategy.Normalize(fetchStrategy) != PrtgFetchStrategy.Conservative) return None;
        if (status.JournalStopCode != null) return new(true, false, status.JournalStopCode, null);
        if (status.TargetCount is not > 0) return None;
        var since = status.LastSuccessAt.HasValue && status.LastSuccessAt.Value > status.StartedAt
            ? status.LastSuccessAt.Value : status.StartedAt;
        if (now - since > NoSuccessThreshold) return new(false, true, null, since);

        var shortHours = ShortHourList(fetchStrategy, recent, firstRecordedHour);
        if (shortHours.Count < LowSamplingHoursThreshold) return None;
        return None with
        {
            LowSampling = true, LowSamplingHours = shortHours.Count, LowSamplingReason = MostCommonReason(shortHours),
            ShortHours = shortHours.Select(h => h.Hour).ToList()
        };
    }

    /// <summary>
    /// 取樣不足的小時數與最常見原因：不論是否達警示門檻、也不論停止或逾時是否成立。
    /// <see cref="Evaluate"/> 以它判門檻；校準匯出直接帶出這個事實——快照停止時正是不足最多的時候，不能因為警示原因換成「停止」就記成 0。
    /// 早於 <paramref name="firstRecordedHour"/> 的小時不看；沒有第一筆診斷時為 0。
    /// </summary>
    public static (int Hours, string? Reason) LowSamplingSummary(string? fetchStrategy,
        IReadOnlyList<PrtgSnapshotHourDiagnostic> recent, DateTime? firstRecordedHour)
    {
        var shortHours = ShortHourList(fetchStrategy, recent, firstRecordedHour);
        return shortHours.Count == 0 ? (0, null) : (shortHours.Count, MostCommonReason(shortHours));
    }

    private static List<PrtgSnapshotHourDiagnostic> ShortHourList(string? fetchStrategy,
        IReadOnlyList<PrtgSnapshotHourDiagnostic> recent, DateTime? firstRecordedHour)
    {
        if (firstRecordedHour is not { } first) return new List<PrtgSnapshotHourDiagnostic>();
        var expected = PrtgSnapshotHostedService.ExpectedRoundsPerHour(fetchStrategy);
        return recent.Where(h => h.Hour >= first && IsLowSampling(h, expected)).OrderBy(h => h.Hour).ToList();
    }

    /// <summary>
    /// 這個小時的成功輪數是否不到期望的 75%。成功輪數＝成功批數 ÷ 每輪批數（目標數按 <see cref="PrtgSnapshotTargetResolver.BatchSize"/> 分批）。
    /// 沒有紀錄＝0 輪；預期暫停、PRTG 擷取停用與該小時沒有目標不算。
    /// </summary>
    internal static bool IsLowSampling(PrtgSnapshotHourDiagnostic h, int expectedRounds)
    {
        if (!h.Recorded) return true;
        if (h.IsExpectedPause) return false;
        // 刻意停用 PRTG 擷取的時段不是故障：同一行程仍記得目標數，不排除的話重新啟用後會誤報一天
        if (h.ReasonCodes.ContainsKey(PrtgSnapshotSkipReasonCodes.PrtgDisabled)) return false;
        if (h.Targets == 0) return false;
        var batchesPerRound = h.Targets < 0 ? 1 : (h.Targets + PrtgSnapshotTargetResolver.BatchSize - 1) / PrtgSnapshotTargetResolver.BatchSize;
        var rounds = (double)h.Successes / batchesPerRound;
        return rounds < expectedRounds * LowSamplingRoundRatio;
    }

    private static string MostCommonReason(IEnumerable<PrtgSnapshotHourDiagnostic> hours)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var h in hours)
        {
            if (!h.Recorded) { counts[NotRunningReason] = counts.GetValueOrDefault(NotRunningReason) + 1; continue; }
            // 重試成功不是失敗，不當候選：只有它的小時看其他原因
            var codes = h.ReasonCodes.Where(kv => kv.Key != PrtgSnapshotFailureReasons.ConnectRetriedOk).ToList();
            var source = codes.Count > 0 ? codes : h.Reasons.ToList();
            var top = source.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Key).FirstOrDefault()
                      ?? (h.Attempts > h.Successes ? BatchFailedReason : RoundsShortReason);
            counts[top] = counts.GetValueOrDefault(top) + 1;
        }
        return counts.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal).First().Key;
    }
}
