using LogForesight.Core.Persistence.Sql;
using LogForesight.Core.Persistence;
using LogForesight.Core.Service;
using LogForesight.Web.Configuration;
using LogForesight.Web.Services.Mail;
using NLog;

namespace LogForesight.Web.Services;

/// <summary>
/// 排程引擎（docs/archive/WEB-SCHEDULER-PLAN.md §1.4.3／§1.4.4）：週期輪詢
/// <see cref="ScheduleOptionsStore"/>，命中執行窗口且該窗口本次尚未觸發過
/// （<see cref="ScheduleCalculator.ShouldTriggerNow"/>，只在重新啟動時仍落在窗口內才會補觸發；錯過整個窗口不會補——
/// 啟動後第一次輪詢就是在檢查「現在是否該觸發」，跟平常輪詢問的是同一個問題）時觸發一次
/// <see cref="AnalysisOrchestrator"/> 完整執行。也是手動觸發 API（<see cref="TriggerRunAsync"/>）
/// 的執行載體，兩種觸發來源共用同一個 <see cref="SchedulerRunState"/> 單一執行 gate與
/// <see cref="NamedMutexGate"/> 跨行程互斥。
///
/// <see cref="ScheduleOptions.Enabled"/>＝false（預設）時輪詢直接跳過，schtasks／console 手動
/// 執行行為不受影響——這是本功能上線時零行為變化的保證。
/// </summary>
public class SchedulerHostedService : BackgroundService
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MutexTimeout = TimeSpan.FromSeconds(5);

    /// <summary>排程觸發只看近 2 天的執行紀錄找「這個窗口本次是否已觸發」——跨午夜窗口最多回看到昨天，2 天足夠、不必整表掃</summary>
    private const int RecentRunsLookbackDays = 2;

    private readonly WebAppSettings _webSettings;
    private readonly ScheduleOptionsStore _scheduleOptionsStore;
    private readonly ISystemSettingsStore _systemSettingsStore;
    private readonly BatchRunStore _batchRunStore;
    private readonly SchedulerRunState _runState;
    private readonly DataVersionStamp _dataVersion;
    private readonly AnalysisOrchestrator _orchestrator;
    private readonly IPrtgManualWorkGate _prtgManualWork;
    private readonly PrtgBackfillService _prtgBackfill;
    private readonly NamedMutexGate _mutexGate;
    private readonly MailNotificationService _mail;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly Func<DateTime, CancellationToken, Task> _sendDailyWeeklyMail;
    private readonly Func<DateTime, CancellationToken, Task> _sendWorkOrderDigest;
    private readonly AdminReminderService? _adminReminders;

    /// <summary>站台啟動後讓其餘啟動流程先完成的等待時間（測試可縮短）</summary>
    internal TimeSpan StartupDelay { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>停跑日補評估的下限（首次成功對應日）來源；測試建構可省略，省略時停跑日不列入待補。</summary>
    private readonly EfPrtgStore? _prtgStore;

    public SchedulerHostedService(
        WebAppSettings webSettings,
        ScheduleOptionsStore scheduleOptionsStore,
        ISystemSettingsStore systemSettingsStore,
        BatchRunStore batchRunStore,
        SchedulerRunState runState,
        AnalysisOrchestrator orchestrator,
        IPrtgManualWorkGate prtgManualWork,
        PrtgBackfillService prtgBackfill,
        NamedMutexGate mutexGate,
        MailNotificationService mail,
        IHostApplicationLifetime lifetime,
        DataVersionStamp dataVersion,
        Func<DateTime, CancellationToken, Task>? sendDailyWeeklyMail = null,
        Func<DateTime, CancellationToken, Task>? sendWorkOrderDigest = null,
        AdminReminderService? adminReminders = null,
        EfPrtgStore? prtgStore = null)
    {
        _adminReminders = adminReminders;
        _prtgStore = prtgStore;
        // 寄信入口可注入，測試才能驗證「先判斷窗口、後寄信」的順序；預設包 _mail 的兩個方法
        _sendDailyWeeklyMail = sendDailyWeeklyMail ?? ((t, ct) => mail.CheckAndSendDailyWeeklyAsync(t, ct));
        _sendWorkOrderDigest = sendWorkOrderDigest ?? ((t, ct) => mail.CheckAndSendWorkOrderDigestAsync(t, ct));
        _webSettings = webSettings;
        _scheduleOptionsStore = scheduleOptionsStore;
        _systemSettingsStore = systemSettingsStore;
        _batchRunStore = batchRunStore;
        _runState = runState;
        _dataVersion = dataVersion;
        _orchestrator = orchestrator;
        _prtgManualWork = prtgManualWork;
        _prtgBackfill = prtgBackfill;
        _mutexGate = mutexGate;
        _mail = mail;
        _lifetime = lifetime;

        // 站台關閉時比照「使用者手動停止」：優雅停在主機日邊界，不留執行中的殘留紀錄
        lifetime.ApplicationStopping.Register(() => _runState.TryCancel());
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // 讓站台其餘啟動流程（規則庫初始化等，見 Program.cs「啟動時的資料準備」）先完成，避免搶跑
        try
        {
            await Task.Delay(StartupDelay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            var closed = CloseInterruptedRuns(_mutexGate, _batchRunStore, DateTime.Now,
                System.Diagnostics.Process.GetCurrentProcess().StartTime, _systemSettingsStore.Get().RunLogRetentionDays);
            if (closed == null)
            {
                Log.Info("另一個執行個體仍持有執行鎖，略過中斷執行的關閉");
            }
            else if (closed > 0)
            {
                Log.Warn("站台啟動時關閉了 {Count} 筆未正常結束的執行（標記為異常中斷）", closed.Value);
            }
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "關閉中斷執行時發生例外（不影響排程）");
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break; // 站台停機：不是錯誤
            }
            catch (Exception ex)
            {
                Log.Error(ex, "排程輪詢發生未預期錯誤（不影響下次輪詢）");
            }

            // 排程判斷之後（不論排程是否啟用）：分析當天沒跑時單獨補做保留清除；內部自行 try/catch
            await RunRetentionIfDueAsync();

            try
            {
                await Task.Delay(PollInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    internal async Task TickAsync(CancellationToken stoppingToken)
    {
        // 先做窗口 End 的優雅停止與觸發判斷，再寄信：寄信不在輪詢路徑等待（只檢查上一次是否完成），
        // 但仍排在判斷之後。判斷段有多個 return，所以寄信放在 finally，每條路徑都會執行。
        try
        {
            await EvaluateScheduleAsync();
        }
        finally
        {
            SendDigests(stoppingToken);
        }
    }

    private void SendDigests(CancellationToken stoppingToken)
    {
        // 每日／每週定時彙總（回饋十五輪批次D）：獨立於排程分析窗口之外，即使排程本身未啟用
        // 也照常檢查——通知的時間軸是「使用者想幾點收到摘要」，不是「排程窗口設在幾點」。
        // 輪詢路徑只做 IsCompleted 檢查、不 await：上一次寄送還沒結束就跳過本次，寄信卡住不會拖延下一輪判斷。
        // 寄信 Task 的例外在 ObserveMailAsync 內觀察並記 Log；超過 5 分鐘未返回時，於下一輪檢查記一次警告。
        PollMailSlot(_dailyWeeklyMail, _sendDailyWeeklyMail, "每日／每週彙總", stoppingToken);

        // 交辦摘要（第 55 輪 C-1b）：寄出 outbox 內到期的交辦通知，節流與上限同上。
        PollMailSlot(_workOrderMail, _sendWorkOrderDigest, "交辦摘要", stoppingToken);
    }

    /// <summary>單一寄信通道的狀態：上一次的 Task、開始時間、是否已記過逾時警告</summary>
    private sealed class MailSlot
    {
        public Task? Task;
        public DateTime StartedAt;
        public bool TimeoutWarned;
    }

    private static readonly TimeSpan MailStuckWarnAfter = TimeSpan.FromMinutes(5);

    private readonly MailSlot _dailyWeeklyMail = new();
    private readonly MailSlot _workOrderMail = new();

    private static void PollMailSlot(MailSlot slot, Func<DateTime, CancellationToken, Task> send, string name,
        CancellationToken stoppingToken)
    {
        if (slot.Task != null && !slot.Task.IsCompleted)
        {
            if (!slot.TimeoutWarned && DateTime.Now - slot.StartedAt > MailStuckWarnAfter)
            {
                slot.TimeoutWarned = true;
                Log.Warn("{Name}寄送超過 5 分鐘未返回，輪詢不等待也不重複啟動", name);
            }
            return;
        }

        slot.StartedAt = DateTime.Now;
        slot.TimeoutWarned = false;
        slot.Task = ObserveMailAsync(send, name, stoppingToken);
    }

    /// <summary>啟動一次寄送並觀察結果：同步或非同步擲出的例外都記 Log，不會成為未觀察例外</summary>
    private static async Task ObserveMailAsync(Func<DateTime, CancellationToken, Task> send, string name,
        CancellationToken stoppingToken)
    {
        try
        {
            await send(DateTime.Now, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // 站台停機：不是錯誤
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "{Name}寄送發生例外（不影響排程輪詢）", name);
        }
    }

    private async Task EvaluateScheduleAsync()
    {
        var options = _scheduleOptionsStore.Get();

        if (_runState.IsRunning)
        {
            // 窗口 End 到點（docs/archive/WEB-SCHEDULER-PLAN.md §1.4.3）：對「排程觸發」的進行中執行發
            // 優雅停止（停在主機日邊界）。手動觸發不受時間窗限制（§1.4.4），不在這裡停。
            // 刻意放在 Enabled 檢查之前——執行中途被關掉 Enabled，這次排程執行仍該按窗口停。
            var running = _runState.Snapshot();
            if (running.Trigger == BatchRunTriggers.Schedule &&
                ScheduleCalculator.ShouldStopScheduledRun(DateTime.Now, options.Windows, running.CatchUpDeadline ?? running.WindowEnd) &&
                _runState.TryCancel())
            {
                Log.Info("執行窗口或補跑停止點已到，對排程觸發的執行發出優雅停止（停在主機日邊界）。");
            }
            // 手動執行佔住 gate 時，這個窗口的自動觸發會靜默消失——手動觸發不受窗口 End 停止
            // （§1.4.4），一趟大回填可以吃掉整段窗口。畫面上看起來就是「排程沒跑，也沒說為什麼」。
            // 這裡把它說出來：狀態卡顯示、里程碑進那次手動執行的紀錄，每個窗口只記一次。
            if (OccupiesScheduleWindow(running.Trigger, running.CatchUpDeadline))
            {
                NoteSkippedScheduleWindow(options, running.CatchUpDeadline);
            }

            return; // 執行中不再觸發新的執行，不排隊
        }

        if (!options.Enabled) return;

        var now = DateTime.Now;
        var recentRuns = _batchRunStore.GetRecentRuns(RecentRunsLookbackDays, null);
        var recentScheduleTriggerTimes = GetScheduleTriggerTimes(recentRuns, _runState.RecentScheduleAttempts, options.Windows);

        if (ScheduleCalculator.ShouldTriggerNow(now, options.Windows, recentScheduleTriggerTimes))
        {
            // 這個窗口原本跑過、但那趟被站台重啟標成異常中斷時，執行紀錄與狀態卡要看得到「為什麼又跑一次」
            var interruptedAt = ScheduleCalculator.InterruptedRunAllowingCatchUp(now, ScheduledRunTimes(recentRuns), options.Windows);
            await TriggerRunAsync(ComposeScheduledRequest(
                interruptedAt is { } at ? $"補跑：上一趟排程執行（{at:HH:mm} 開始）異常中斷" : null,
                DescribeWindowRun(now, options.Windows, recentRuns),
                ScheduleCalculator.CurrentWindowInstance(now, options.Windows)));
            return;
        }

        // 同一窗口續跑：上一趟提早結束、還留著失敗或待補。不帶 CatchUpNote：那會放大回望並被統計成補跑
        if (ScheduleCalculator.RunToContinue(now, options.Windows, recentRuns) is { } previous)
        {
            var request = ComposeContinueRequest(previous, ScheduleCalculator.CurrentWindowInstance(now, options.Windows),
                ContinueRunNumber(now, options.Windows, recentRuns));
            Log.Info(request.WindowNote);
            await TriggerRunAsync(request);
            return;
        }

        // 補跑只在「剛過完一個窗口的 N 小時內」才有可能：先用不讀資料庫的條件擋掉一天中絕大多數的輪詢，
        // 才去讀涵蓋回望上限的長期紀錄（算缺口天數需要找到窗口之前最後一次觸發，可能是好幾天前）
        var lastEnded = ScheduleCalculator.LastEndedWindowInstance(now, options.Windows);
        if (options.AutoCatchUp && lastEnded != null && now - lastEnded.Value.End <= ScheduleCalculator.AutoCatchUpMaxDelay)
        {
            var effectiveLimit = NetiqOptions.GetEffectiveBackfillDaysLimit(_systemSettingsStore.Get().RetentionDays);
            var longTriggerTimes = GetScheduleTriggerTimes(
                    _batchRunStore.GetRecentRuns(effectiveLimit + 1, null),
                    _runState.RecentScheduleAttempts,
                    options.Windows)
                .ToList();
            recentScheduleTriggerTimes = longTriggerTimes;
            var missed = ScheduleCalculator.FindMissedWindow(now, options.Windows, longTriggerTimes, ScheduleCalculator.AutoCatchUpMaxDelay);
            if (missed.HasValue)
            {
                var (start, end) = missed.Value;
                var triggerTimes = recentScheduleTriggerTimes as IReadOnlyCollection<DateTime> ?? recentScheduleTriggerTimes.ToList();
                var earlier = triggerTimes
                    .Where(t => t < start)
                    .OrderByDescending(t => t)
                    .Cast<DateTime?>()
                    .FirstOrDefault();

                var days = earlier.HasValue
                    ? Math.Clamp((now.Date - earlier.Value.Date).Days, 1, effectiveLimit)
                    : 1;

                // 補跑在窗口外開跑：給它原窗口長度的時間，到點優雅停止，不會一路跑進上班時間
                var deadline = now + (end - start);
                var catchUpNote = $"補跑：上一個排程窗口（{start:MM-dd HH:mm}～{end:MM-dd HH:mm}）未執行，本趟回望 {days} 天，{deadline:HH:mm} 停止";
                Log.Info(catchUpNote);

                var scheduledReq = ComposeScheduledRequest();
                var catchUpReq = new RunRequest
                {
                    Scope = scheduledReq.Scope,
                    HostIds = scheduledReq.HostIds,
                    BackfillOverride = days,
                    CatchUpNote = catchUpNote,
                    CatchUpDeadline = deadline,
                    Trigger = scheduledReq.Trigger
                };

                await TriggerRunAsync(catchUpReq);
            }
        }
    }

    /// <summary>
    /// 手動執行佔住排程窗口時記一次（每個窗口實例只記一次，靠窗口起始時刻去重）。
    /// 少了這個訊號，管理者只會看到「排程設了卻沒跑」，而原因（有人按了立即執行）完全不在畫面上。
    ///
    /// 訊息進狀態卡的「最新訊息」與 NLog；**不進里程碑**——里程碑屬於某一次執行的紀錄，
    /// 而這件事發生在輪詢執行緒、拿不到那次執行的 recorder。事後追查走 NLog。
    /// </summary>
    /// <summary>會佔住窗口、讓窗口自動觸發消失的趟：手動趟，以及在窗口外開跑、可能跑進下一個窗口的自動補跑</summary>
    internal static bool OccupiesScheduleWindow(string? trigger, DateTime? catchUpDeadline) =>
        trigger != null && (trigger != BatchRunTriggers.Schedule || catchUpDeadline != null);

    private void NoteSkippedScheduleWindow(ScheduleOptions options, DateTime? catchUpDeadline)
    {
        if (!options.Enabled) return;

        var now = DateTime.Now;
        var windowStart = options.Windows
            .Select(w => ScheduleCalculator.CurrentWindowInstanceStart(now, w))
            .FirstOrDefault(t => t.HasValue);

        // 現在不在任何窗口內就沒有「被佔用的窗口」可講
        if (windowStart == null) return;

        // **這個窗口已經跑過就不算被佔用**：22:00 觸發、22:40 跑完，23:00 有人按立即執行——
        // 少了這道判定會報「22:00 的自動觸發被佔用」，但它明明跑完了。
        var scheduledTriggerTimes = GetScheduleTriggerTimes(
            _batchRunStore.GetRecentRuns(RecentRunsLookbackDays, null),
            _runState.RecentScheduleAttempts,
            options.Windows);

        if (ScheduleCalculator.WindowAlreadyTriggered(now, windowStart.Value, scheduledTriggerTimes)) return;

        if (_runState.NoteSkippedSchedule(windowStart.Value))
        {
            // 補跑時機要說準：手動執行結束時若仍在窗口內，ShouldTriggerNow 會判定「這個實例尚未觸發過」
            // 而立刻補觸發；只有手動執行跨過窗口 End 才會等到下一個窗口。
            var text = catchUpDeadline is { } deadline
                ? $"排程窗口（{windowStart.Value:HH:mm}）的自動觸發已被進行中的補跑佔用（補跑最晚 {deadline:HH:mm} 停止）；" +
                  "補跑結束後若仍在窗口內會立即補觸發，否則等下一個窗口。"
                : $"排程窗口（{windowStart.Value:HH:mm}）的自動觸發已被進行中的手動執行佔用；" +
                  "手動執行結束後若仍在窗口內會立即補跑，否則等下一個窗口。";
            Log.Info(text);
            _runState.ReportMessage(text);
        }
    }

    /// <summary>
    /// 站台啟動時嘗試取得執行鎖並關閉未正常結束的執行。
    /// 拿不到鎖（例如另一個執行個體正在跑）時回傳 null；拿到鎖時回傳關閉筆數。
    /// 只關 <paramref name="processStartedAt"/> 之前開始的執行——本行程自己的執行仍在跑。
    /// </summary>
    internal static int? CloseInterruptedRuns(NamedMutexGate gate, BatchRunStore store, DateTime now, DateTime processStartedAt,
        int lookbackDays = SystemSettings.DefaultRunLogRetentionDays)
    {
        int? closedCount = null;
        var acquired = gate.RunExclusive(() =>
        {
            // 回看到保留期：站台停機超過一週時，更早的未結束紀錄不能永遠卡在執行中
            closedCount = store.CloseUnfinishedRuns(now, lookbackDays, processStartedAt);
        }, TimeSpan.Zero, runActionWhenNotAcquired: false);

        return acquired ? closedCount : null;
    }

    /// <summary>
    /// 取數排程的觸發時間查詢（單一查詢點）：篩選持久紀錄中 Trigger == schedule 且 JobType != BatchRun.JobTypeAi 的執行（<see cref="BatchRunExtensions.IsScheduledFetch"/>），
    /// 交由 <see cref="ScheduleCalculator.EffectiveScheduleTriggerTimes"/> 計算有效觸發時間（中斷執行允許同窗口補跑一次），
    /// 並與記憶體中最近的排程觸發嘗試時間聯集。
    /// </summary>
    internal static IEnumerable<DateTime> GetScheduleTriggerTimes(
        IEnumerable<BatchRun> runs,
        IEnumerable<DateTime> inMemoryTriggerTimes,
        IEnumerable<ScheduleWindow> windows)
        => ScheduleCalculator.EffectiveScheduleTriggerTimes(ScheduledRunTimes(runs), inMemoryTriggerTimes, windows);

    /// <summary>手動回填執行中（接續回填不算）：立即執行的 PRTG 日路徑會先等它，狀態 API 據此顯示提示。</summary>
    public bool PrtgBackfillWaiting => _prtgManualWork.Running == PrtgManualWork.Backfill;

    internal static IEnumerable<(DateTime StartedAt, bool Interrupted)> ScheduledRunTimes(IEnumerable<BatchRun> runs) =>
        runs.Where(r => r.IsScheduledFetch()).Select(r => (r.StartedAt, r.Interrupted));

    /// <summary>
    /// 最近一趟已結束、有逐日 PRTG 統計的排程取數，取它處理的最新資料日（PRTG 維護頁「最近一次排程驗收」）。
    /// 立即執行不計入：驗收要回答的是「無人看管的夜間排程有沒有跑對」。沒有符合的執行回 null，不得當成通過。
    /// </summary>
    internal static (long RunId, PrtgDayStat Day)? LastScheduledPrtgDay(IEnumerable<BatchRun> runs)
    {
        var run = runs
            .Where(r => r.IsScheduledFetch() && r.FinishedAt.HasValue && r.PrtgDays is { Count: > 0 })
            .OrderByDescending(r => r.StartedAt)
            .ThenByDescending(r => r.RunId)
            .FirstOrDefault();
        return run == null ? null : (run.RunId, run.PrtgDays!.MaxBy(d => d.Date)!);
    }

    /// <summary>
    /// 排程輪詢自己組的請求。**永遠不帶重新分析模式**（<see cref="RerunMode.None"/>）——
    /// 刪除既有分析結果重跑是破壞性動作，只在有人看著的手動觸發發生，不在無人看管的夜間排程。
    /// 抽成獨立函式是為了讓這條契約測得到。
    /// </summary>
    internal static RunRequest ComposeScheduledRequest(string? catchUpNote = null, string? windowNote = null,
        (DateTime Start, DateTime End)? window = null, bool netiqLedgerRetryOnly = false) =>
        new()
        {
            Scope = RunScope.Full, Trigger = BatchRunTriggers.Schedule, CatchUpNote = catchUpNote, WindowNote = windowNote,
            WindowInstanceStart = window?.Start, WindowEnd = window?.End, NetiqLedgerRetryOnly = netiqLedgerRetryOnly
        };

    /// <summary>
    /// 同窗口續跑的請求。不帶 CatchUpNote：那會放大回望並被統計成補跑（<c>BatchRun.CatchUp</c>）。
    /// </summary>
    internal static RunRequest ComposeContinueRequest(BatchRun previous, (DateTime Start, DateTime End)? window, int runNumber = 2)
    {
        var resume = RunResume.Of(previous);
        var note = resume.OnlyEmptyPending
            ? $"本趟為窗口內空資料複查（上一趟 #{previous.RunId} 留下：{resume.Describe()}）"
            : $"本趟為窗口內續跑（第 {runNumber} 趟，上一趟 #{previous.RunId} 留下：{resume.Describe()}）";
        // 排程請求只有 ComposeScheduledRequest 一個組裝點：這裡不逐欄重抄（漏抄的欄位會靜默失效）
        return ComposeScheduledRequest(null, note, window, netiqLedgerRetryOnly: resume.OnlyEmptyPending);
    }

    /// <summary>續跑這一趟是實例內第幾趟（已有排程取數趟數＋1）。</summary>
    internal static int ContinueRunNumber(DateTime now, IEnumerable<ScheduleWindow> windows, IEnumerable<BatchRun> recentRuns)
    {
        if (ScheduleCalculator.CurrentWindowInstance(now, windows) is not { } instance) return 2;
        return recentRuns.Count(r => r.JobType != BatchRun.JobTypeAi && r.Trigger == BatchRunTriggers.Schedule && r.WindowInstanceStart == instance.Start) + 1;
    }

    /// <summary>趟首里程碑：第幾個窗口，加上今天上一趟排程留下的失敗或待補（看得出這趟要接什麼）。</summary>
    internal static string? DescribeWindowRun(DateTime now, IEnumerable<ScheduleWindow> windows, IEnumerable<BatchRun> recentRuns)
    {
        var note = ScheduleCalculator.DescribeCurrentWindow(now, windows);
        // 跨午夜窗口（23:00～01:00）00:30 才觸發的趟也要看得到 23:00 那趟留下什麼：下界取今天 0 點與本實例起點較早者
        var since = ScheduleCalculator.CurrentWindowInstance(now, windows) is { } instance && instance.Start < now.Date ? instance.Start : now.Date;
        var previous = recentRuns
            .Where(r => r.JobType != BatchRun.JobTypeAi && r.Trigger == BatchRunTriggers.Schedule && r.StartedAt >= since && r.FinishedAt.HasValue)
            .OrderByDescending(r => r.StartedAt).ThenByDescending(r => r.RunId)
            .FirstOrDefault();
        if (note == null || previous == null) return note;
        var resume = RunResume.Of(previous);
        if (resume.HasWork) return $"{note}；續跑：上一趟 #{previous.RunId} 留下 {resume.Describe()}";
        return previous.Stopped ? $"{note}；續跑：上一趟 #{previous.RunId} 被停止，接著處理未完成的部分" : note;
    }

    /// <summary>
    /// 把呼叫端的請求與目前排程設定合成實際執行用的請求（<see cref="TriggerRunAsync"/> 的純函式部分）。
    ///
    /// **新增 <see cref="RunRequest"/> 欄位時必須同步這裡**：這是逐欄重建而非複製，漏抄的欄位會
    /// 靜默失效——`OnlyMissingOrFailed` 曾因此從未生效（API 設了、稽核訊息也印了，執行端卻收不到）。
    /// 抽成獨立函式就是為了讓「欄位有沒有全部帶到」測得到。
    /// </summary>
    internal static RunRequest ComposeEffectiveRequest(RunRequest request, ScheduleOptions scheduleOptions) => new()
    {
        Scope = request.Scope,
        HostIds = request.HostIds,
        BackfillOverride = request.BackfillOverride,
        OnlyMissingOrFailed = request.OnlyMissingOrFailed,
        RerunMode = request.RerunMode,
        DebugDump = scheduleOptions.DebugDump,
        IncludeLocal = scheduleOptions.LocalAnalysisEnabled,
        Trigger = request.Trigger,
        CatchUpNote = request.CatchUpNote,
        WindowNote = request.WindowNote,
        NetiqLedgerRetryOnly = request.NetiqLedgerRetryOnly,
        CatchUpDeadline = request.CatchUpDeadline,
        WindowInstanceStart = request.WindowInstanceStart,
        WindowEnd = request.WindowEnd,
        PrtgBackfillDays = request.PrtgBackfillDays
    };

    /// <summary>
    /// 觸發一次執行（排程輪詢與手動觸發 API 共用）。已有執行中時回 false（拒絕，不排隊）；
    /// 跨行程 Mutex 逾時內拿不到（有 console 執行個體正在跑）也回 false。
    ///
    /// **只等到「確定開始」就返回**（最久 <see cref="MutexTimeout"/>）：分析本身在背景繼續，
    /// 進度由 <see cref="SchedulerRunState"/> 供狀態 API 輪詢。不能等整趟跑完——手動觸發的
    /// HTTP 請求會被掛住數小時，排程輪詢迴圈也會被卡死（窗口 End 的優雅停止就永遠輪不到）。
    /// 背景工作只碰 Singleton 依賴（store／設定／run state），與 NetiqProbeService 同一套作法。
    /// </summary>
    public async Task<bool> TriggerRunAsync(RunRequest request)
    {
        // AI 診斷傾印一律以目前的排程設定為準（docs/archive/WEB-SCHEDULER-PLAN.md §1.4.10）：
        // 排程輪詢與手動觸發共用同一個開關，這裡統一覆寫呼叫端傳入的值，
        // 不然「排程開了傾印、手動觸發卻沒開」的不一致會讓人以為傾印沒生效。
        // IncludeLocal 同一套作法（回饋十八輪批次D）：本機分析停用開關與排程設定同一生命週期，
        // 統一在這裡覆寫，不由呼叫端各自決定。
        var scheduleOptions = _scheduleOptionsStore.Get();
        var effectiveRequest = ComposeEffectiveRequest(request, scheduleOptions);

        if (!_runState.TryBeginRun(effectiveRequest.Trigger ?? "manual", out var runCts, effectiveRequest.CatchUpDeadline, effectiveRequest.WindowEnd, effectiveRequest.WindowNote))
        {
            return false;
        }

        // 只回報「有沒有真的開始」：進到 mutex 保護區＝開始（set true）；逾時拿不到鎖＝沒開始（set false）
        var startSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        _ = Task.Run(async () =>
        {
            // 給使用者「看得見」的失敗回饋（docs/archive/FEEDBACK-7-PLAN.md）：原本失敗只寫 NLog，
            // 狀態 API／畫面只在 IsRunning=true 時顯示訊息，執行一旦炸掉，使用者看到的最後
            // 印象停留在「已開始執行」的 toast，只能翻 log 檔才知道其實失敗了。
            // null＝這次沒有真的開始過（mutex 逾時），不覆蓋上一筆真正跑過的結果。
            RunOutcome? outcome = null;
            NightlyDispatchSummary? dispatchSummary = null;
            try
            {
                var acquired = await _mutexGate.RunExclusiveAsync(async () =>
                {
                    startSignal.TrySetResult(true);

                    var (settings, dataRoot, retention) = ResolveRunSettings();

                    var console = new WebRunConsole(_runState);
                    var progress = new WebRunProgress(_runState);
                    var result = await _orchestrator.RunAsync(
                        effectiveRequest, settings, dataRoot, retention, console, runCts.Token, progress,
                        manualWorkGate: _prtgManualWork, prtgBackfillTail: _prtgBackfill);

                    if (!result.Success)
                        Log.Warn("觸發來源 {Trigger} 的執行未成功：{Message}", effectiveRequest.Trigger, result.FailureMessage);

                    // 有沒有任何主機日真的寫入分析結果（回饋十八輪批次B）：本機與 NetIQ 並行執行後
                    // （批次十七E），本機出問題會讓 result.Success=false（維持既有嚴格語意，見
                    // AnalysisOrchestrator 的說明），但 NetIQ 那一路可能已經對數百上千台主機完成
                    // 分析並寫入——下面的通知閘門要用這個欄位區分「整趟真的什麼都沒做」與
                    // 「一路失敗、另一路已有真實產出」，見 RunOutcome.AnyRecordsWritten 的說明。
                    dispatchSummary = result.DispatchSummary;
                    outcome = new RunOutcome(result.Success, result.Success ? null : result.FailureMessage,
                        effectiveRequest.Trigger ?? "manual", DateTime.Now, RunOutcome.ComputeAnyRecordsWritten(result), result.BatchRunId);
                }, MutexTimeout);

                if (!acquired)
                {
                    Log.Warn("取得執行鎖逾時（可能有 console 執行個體正在跑），本次觸發（{Trigger}）略過。", effectiveRequest.Trigger);
                    startSignal.TrySetResult(false);
                }
            }
            catch (OperationCanceledException ex) when (runCts.IsCancellationRequested)
            {
                // 站台停機或使用者停止造成的取消，不是未預期錯誤
                Log.Info("觸發來源 {Trigger} 的執行已被取消", effectiveRequest.Trigger);
                startSignal.TrySetResult(false);
                outcome = new RunOutcome(false, "執行已取消。", effectiveRequest.Trigger ?? "manual", DateTime.Now);
            }
            catch (Exception ex)
            {
                // orchestrator 內部已有全域 catch，會走到這裡的是執行環境層級的意外（儲存初始化失敗等）
                Log.Error(ex, "觸發來源 {Trigger} 的執行發生未預期錯誤", effectiveRequest.Trigger);
                startSignal.TrySetResult(false);
                outcome = new RunOutcome(false, "執行發生未預期的錯誤；詳細原因見記錄檔。", effectiveRequest.Trigger ?? "manual", DateTime.Now);
            }
            finally
            {
                _runState.EndRun(outcome);
                // 分析落地了新資料，儀表板／報表的整包快取要失效（批次F）。
                // 背景執行不走 HTTP 管線，因此不會被那條中介軟體涵蓋，得自己推進。
                _dataVersion.Bump();
            }

            // 郵件通知（回饋十五輪批次D，回饋十六輪批次A-4 移出執行鎖）：執行摘要與高風險
            // 即時通知同一個掛載點。
            //
            // **閘門＝成功或有產出**（回饋十八輪批次B，取代原本「只在 Success 時判定」）：本機與
            // NetIQ 並行執行後，本機出問題會讓整趟 Success=false（維持批次E既有的嚴格語意），
            // 但 NetIQ 那一路（2000 台等級）可能已經完整跑完並寫入——原本的閘門會讓「本機這台
            // 環境性小問題」把已完成的全機房高風險通知一起靜音，且因為 UrgentSentKeys 沒被
            // 標記、隔天成功執行會補寄，症狀是「通知延遲一天」而非永久漏，難以察覺（見
            // docs/archive/FEEDBACK-18-PLAN.md 批次B）。改成「成功或有任何主機日寫入」就通知，
            // 執行監控頁的失敗訊號不受影響（outcome.Success 已經定案並交給上面的 EndRun）。
            //
            // **移出 RunExclusiveAsync 區塊、放在 EndRun 之後**（回饋十六輪體檢發現1）：分析結果
            // 已經落地，通知不需要持有執行鎖；原本寄信（可能上百封、每封 30 秒逾時）卡在鎖內，
            // 會讓 UI 的「執行中」狀態一路延伸到寄信結束，且鎖住排程/手動觸發整段期間。
            // 不能沿用 runCts.Token——EndRun 已經把它 Dispose 掉；改用站台停止權杖，
            // 站台正常關閉時通知會被取消（對稱於分析本身經 TryCancel 的優雅停止），
            // 平時 ApplicationStopping 未觸發，等同不取消。內部自行 try/catch 到底，
            // 不影響本次執行的成敗判定。
            if (outcome is { ShouldNotify: true })
            {
                await _mail.NotifyAfterRunAsync(_lifetime.ApplicationStopping);
            }

            // 夜間交辦摘要信（回饋第 47 輪 E-1）：與 ShouldNotify 無關，只要本趟有派工（PerHandler.Count > 0）就寄；
            // 每位處理人一封列出各自的單，無派工不寄。
            // 郵件方法內部自行 try/catch 到底，不影響本次執行的成敗判定。
            if (dispatchSummary is { PerHandler.Count: > 0 })
            {
                _mail.EnqueueNightlyDispatch(dispatchSummary);
            }

            // 夜間派工結束後的管理者提醒（C-2）：彙整上報逾期、派不出去、上報沒有收件人三類，進管理者的交辦摘要；
            // 內部自行 try/catch 到底，不影響本次執行的成敗判定。dispatchSummary 為 null（這趟沒有派工結果）時不動派不出去的清單；任何範圍的趟都以合併方式更新。
            _adminReminders?.RunAfterNightly(dispatchSummary);
        });

        return await startSignal.Task;
    }

    /// <summary>
    /// 每次執行重建設定（docs/archive/WEB-SCHEDULER-PLAN.md §1.4.2）。§12 起 Ai／Analysis／
    /// Permissions 不再來自 appsettings——這裡帶的是程式內建出廠值，實際生效值由
    /// <see cref="RuntimeSettingsResolver.ApplySystemSettingsOverrides"/> 從 DB（設定頁）疊上去；
    /// Storage 仍來自 appsettings（DB 的位置不可能存在 DB 裡）。
    /// </summary>
    private AppSettings BuildAppSettings() => new()
    {
        Storage = _webSettings.Storage
    };

    /// <summary>分析執行與單獨保留清除共用的設定組裝：出廠值＋DB 覆寫、資料根目錄、保留期</summary>
    private (AppSettings Settings, string DataRoot, RetentionOptions Retention) ResolveRunSettings()
    {
        var settings = BuildAppSettings();
        var dataRoot = settings.Storage.ResolveDataRoot();
        var retention = RuntimeSettingsResolver.ApplySystemSettingsOverrides(settings, _systemSettingsStore);
        return (settings, dataRoot, retention);
    }

    /// <summary>單獨保留清除的起始時刻：過了中午當天仍沒有任何保留清除（分析沒跑）才補做</summary>
    private static readonly TimeSpan RetentionOnlyNotBefore = TimeSpan.FromHours(12);

    /// <summary>
    /// 單獨保留清除當天的確認與重試狀態。記在記憶體是為了不必每分鐘都建一次 StorageBackend
    /// （建構時會做 schema 確認）去讀 retention_state；確認過一次當天就不再讀。
    /// 失敗不算確認，依 <see cref="RetentionRetryGate"/> 隔一段時間重試、當天有次數上限。
    /// </summary>
    private readonly RetentionRetryState _retention = new();

    /// <summary>「現在」的來源（測試可替換）</summary>
    internal Func<DateTime> Clock { get; init; } = () => DateTime.Now;

    /// <summary>單獨保留清除的執行入口（測試可替換；預設呼叫 orchestrator）</summary>
    internal Func<AppSettings, string, RetentionOptions, Task<RetentionRunResult>>? RetentionOnlyRunner { get; init; }

    /// <summary>
    /// 分析沒跑的日子單獨執行保留清除（排程停用、停擺、錯過窗口時保留期仍要生效）。
    /// 條件：沒有執行中、現在已過中午、今天還沒做過保留清除。拿不到執行鎖就這次略過，下次輪詢再試。
    /// 訊息只寫 NLog，不進執行狀態卡（這不是一趟分析執行）。例外只記警告，不影響下一次輪詢。
    /// </summary>
    internal async Task RunRetentionIfDueAsync()
    {
        var now = Clock();
        if (_runState.IsRunning || now.TimeOfDay < RetentionOnlyNotBefore || !_retention.ShouldRun(now)) return;

        try
        {
            var (settings, dataRoot, retention) = ResolveRunSettings();
            var lastRun = RetentionPruner.LastRunDate(new StorageBackend(settings.Storage, dataRoot));
            // 24 小時內有取數執行開始過＝它本身就會（或已經）做保留清除（例如昨晚 22:00 的排程），
            // 今天不必另外單獨清一次；排程停擺或停用時這個條件不成立，才由這裡接手
            var fetchRanRecently = _batchRunStore.GetRecentRuns(RecentRunsLookbackDays, null)
                .Any(r => r.JobType != BatchRun.JobTypeAi && r.StartedAt >= now.AddHours(-24));
            if (lastRun == now.Date || fetchRanRecently)
            {
                _retention.RecordSuccess(now);
                return;
            }

            var acquired = await _mutexGate.RunExclusiveAsync(async () =>
            {
                Log.Info("今天尚未執行保留清除（分析未執行），開始單獨執行保留清除。");
                var result = RetentionOnlyRunner != null
                    ? await RetentionOnlyRunner(settings, dataRoot, retention)
                    : await _orchestrator.RunRetentionOnlyAsync(settings, dataRoot, retention, new NLogRunConsole());
                if (result.Succeeded)
                {
                    _retention.RecordSuccess(now);
                }
                else
                {
                    _retention.RecordFailure(now);
                    Log.Warn("單獨保留清除有段失敗（{0}），今天不記為完成，稍後重試。", result.Note);
                }
            }, MutexTimeout);

            if (!acquired)
                Log.Info("單獨保留清除取得執行鎖逾時（可能有其他執行個體正在跑），本次略過。");
        }
        catch (Exception ex)
        {
            _retention.RecordFailure(now);
            Log.Warn(ex, "單獨保留清除失敗（隔一段時間再試，當天有次數上限）：{0}", ex.Message);
        }
    }

    /// <summary>
    /// PRTG 運作健全度摘要（供 DevMonitor 檢視待補評估日與上一趟異常）。
    /// </summary>
    public (IReadOnlyList<DateTime> PendingDays, PrtgDayStat? LastIssue, (long RunId, PrtgDayStat Day)? LastScheduled, int? PendingDevices) PrtgRunHealth()
    {
        var settings = _systemSettingsStore.Get();
        if (!settings.PrtgEnabled)
        {
            return (Array.Empty<DateTime>(), null, null, null);
        }

        try
        {
            var runs = _batchRunStore.GetRecentRuns(PrtgReevaluationPlanner.LookbackDays + 1, null);
            var pending = PrtgReevaluationPlanner.Select(runs, DateTime.Today, settings.RetentionDays,
                _prtgStore?.GetEarliestOkHostMapDate());
            var lastIssue = PrtgReevaluationPlanner.LastRunIssue(runs);
            return (pending, lastIssue, LastScheduledPrtgDay(runs), PrtgReevaluationPlanner.PendingDeviceCount(runs));
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "讀取 PRTG 運作健全度失敗");
            return (Array.Empty<DateTime>(), null, null, null);
        }
    }

    /// <summary>只寫 NLog 的 console：單獨保留清除的訊息不進執行狀態卡</summary>
    private sealed class NLogRunConsole : IRunConsole
    {
        public void WriteLine(string message = "")
        {
            if (!string.IsNullOrWhiteSpace(message)) Log.Info(message.Trim());
        }
    }
}
