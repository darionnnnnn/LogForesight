using LogForesight.Core.Models;
using LogForesight.Core.Persistence;
using LogForesight.Core.Service;
using LogForesight.Web.Models;
using LogForesight.Web.Models.Dto;

namespace LogForesight.Web.Services;

/// <summary>
/// 執行監控（docs/WEB-SPEC.md §9.10）——dev 每天早上的第一個畫面。
///
/// 回答的問題是「昨晚每台主機都跑了嗎、有沒有出問題」，
/// 而不是「分析結果是什麼」（那是儀表板的事）。
/// </summary>
public class RunMonitorService
{
    private readonly BatchRunStore _runs;
    private readonly IHostStore _hosts;
    private readonly IAnalysisRecordQuery _records;
    private readonly IUserStore _users;
    private readonly ScheduleOptionsStore _scheduleOptions;
    private readonly IUserDisplayNameService _displayNameService;
    private readonly HostDayWorkflowService? _workflow;
    private readonly StorageBackend? _backend;
    private readonly Func<BatchRun, bool> _isHeld;
    private readonly LocalSecurityLogCheck? _securityLog;
    private readonly ISentinelStore? _sentinels;

    /// <summary>本機格因 Security 記錄檔讀不到而列警告時，明細格的說明</summary>
    internal const string SecurityLogNote = "讀不到 Security 記錄檔，登入與權限類事件沒有分析";

    /// <summary>執行超過這個時數仍未回報結束，視為異常中斷（而不是還在跑）</summary>
    internal static readonly TimeSpan StuckThreshold = TimeSpan.FromHours(6);

    /// <summary>失敗主機清單的顯示上限——超過的部分只算數量，避免單一異常日把整頁撐爆</summary>
    private const int MaxFailedHostNames = 10;

    public RunMonitorService(BatchRunStore runs, IHostStore hosts, IAnalysisRecordQuery records, IUserStore users,
        ScheduleOptionsStore scheduleOptions, IUserDisplayNameService displayNameService,
        HostDayWorkflowService? workflow = null, StorageBackend? backend = null,
        SchedulerRunState? schedulerState = null, AiAnalysisRunState? aiState = null,
        LocalSecurityLogCheck? securityLog = null, ISentinelStore? sentinels = null)
    {
        _isHeld = run => (schedulerState?.HoldsRun(run) ?? false) || (aiState?.HoldsRun(run) ?? false);
        _runs = runs;
        _hosts = hosts;
        _records = records;
        _users = users;
        _scheduleOptions = scheduleOptions;
        _displayNameService = displayNameService;
        _workflow = workflow;
        _backend = backend;
        _securityLog = securityLog;
        _sentinels = sentinels;
    }

    /// <summary>主機清單以「有回報過的主機」與「已登記的主機」聯集為準：
    /// 只看已登記會漏掉尚未加入 Web 的主機，只看回報過的會漏掉「從來沒跑過」的主機——
    /// 而後者正是最需要被看到的一種。回傳 HostRef 而非純名稱：NetIQ 主機沒有個別的
    /// <see cref="BatchRun"/> 紀錄可比對（見 <see cref="StatusOf"/>），需要 HostId／Source 才能
    /// 判斷要走哪一套狀態邏輯。</summary>
    private List<HostRef> AllHosts(List<BatchRun> runs)
    {
        var allHosts = _hosts.GetAll().ToList();
        var activeHosts = allHosts.Where(h => h.Active && h.MergedInto == null).ToList();
        var byName = activeHosts
            .GroupBy(h => h.HostName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        // 停用或已併入別台的主機：每趟 BatchRun 都以站台機器名登記，只靠聯集會讓它一直回到總表、還被算成失敗。
        // 留下參照，只在它當天真的跑過本機分析時才算入（見 CountsOnDate）。
        var disabledByName = allHosts.Where(h => !h.Active || h.MergedInto != null)
            .GroupBy(h => h.HostName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        return activeHosts.Select(h => h.HostName)
            .Union(runs.Select(r => r.HostName), StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .Select(name => byName.TryGetValue(name, out var host)
                ? new HostRef(name, host.HostId, host.Source, JoinedOn: host.CreatedAt.Date)
                : disabledByName.TryGetValue(name, out var disabled)
                    ? new HostRef(name, disabled.HostId, disabled.Source, Disabled: true)
                    : new HostRef(name, 0, "local"))
            .ToList();
    }

    /// <summary>
    /// 執行總表分頁取得（批次G）：以「最新的一頁為第 1 頁」切割，
    /// 只計算當頁涵蓋日期的狀態，不先算全部再切片。
    /// 每頁內部維持舊→新排序（前端 reverse 顯示）。
    /// 每列是一個資料日 R（<see cref="RunDaySummaryDto.Date"/>）。下面的迴圈以排程處理日 D＝R+1 計算——
    /// NetIQ／本機狀態本來就核對 D-1、執行時間就是 D 當天開跑的趟——輸出時把列標成 R，
    /// PRTG 也取 R 的逐日統計，整列同一天（第 73 輪 F）。日期換算只在這個方法與 <see cref="GetDayDetailPage"/>。
    /// </summary>
    /// <param name="days">總天數（已 Clamp）</param>
    /// <param name="page">頁碼（1 起算）</param>
    /// <param name="pageSize">每頁天數（已 Clamp）</param>
    public List<RunDaySummaryDto> GetDaySummaries(int days, int page, int pageSize)
    {
        // 分頁邊界計算（新→舊切割）：第 1 頁 = 最近的日期，最後一頁 = 最舊的日期。
        // 日期範圍：[錨點日-days+1, 錨點日]，共 days 天。錨點日＝DateTime.Today.AddDays(-1)（昨天），
        // 今天不佔 days：今天已有取數趟時，第 1 頁多附一列（IsToday），否則使用者看不到今天手動或排程跑了多久；
        // 還沒有任何趟就不出現（整列都是未執行，沒有資訊）。
        // 第 page 頁涵蓋：跳過前 (page-1)*pageSize 個「最新」天後，取 pageSize 天。
        // 以索引換算：索引 0 = 錨點日（昨天），索引 days-1 = 錨點日-days+1（舊到新）。
        var anchor = DateTime.Today.AddDays(-1);
        var skipFromEnd = (page - 1) * pageSize;           // 從錨點日往前跳過幾天
        var pageCount = Math.Min(pageSize, days - skipFromEnd);  // 本頁實際天數
        if (pageCount <= 0) return new List<RunDaySummaryDto>();

        // 本頁日期區間（舊→新，對應 for 迴圈方向）
        var pageEnd = anchor.AddDays(-skipFromEnd);                          // 本頁最新日（含）
        var pageFrom = pageEnd.AddDays(-pageCount + 1);                      // 本頁最舊日（含）

        // 只取回本頁涵蓋的 BatchRun（錨點往前位移一天，需多取一天涵蓋本頁最舊日 [pageFrom, pageEnd]）
        var windowDays = skipFromEnd + pageCount + 1;
        // AI 排程的執行（JobType=ai）不進主機×日視角：它不是「哪台主機哪天跑了沒」的語意，
        // 混入會讓 AllHosts 把執行主機當成一台幽靈主機列進總表（體檢輪）
        var allRuns = _runs.GetRecentRuns(windowDays, hostNames: null);
        var runs = allRuns.Where(r => r.JobType != BatchRun.JobTypeAi).ToList();

        // 分析紀錄窗口：本頁日期 D 對應 D-1 的分析紀錄，多帶一天
        var today = DateTime.Today;
        var includeToday = page == 1 && runs.Any(r => r.StartedAt.Date == today);
        var lastDate = includeToday ? today : pageEnd;
        var recordFrom = pageFrom.AddDays(-1);
        var recordTo = lastDate.AddDays(-1);
        var recordDates = _records.ListHostDates(recordFrom, recordTo, logAnalysisOnly: true);
        var attempts = ReadAttempts(recordFrom, recordTo, out var attemptsAvailable);
        var runsById = runs.ToDictionary(run => run.RunId);
        var runsIndex = new RunsByHostDay(runs);   // 天數 × 主機數的查找一次建好

        var hosts = AllHosts(runs);
        // 補跑只能跑目前會被查詢的 NetIQ 主機（與 run-preview 同一份清單）：帶進一台不會被查詢的，整批都會被擋下
        var pollable = _sentinels == null ? null : HostListSelection.FromStore(_hosts, _sentinels)
            .ByServer.Values.SelectMany(v => v).Select(t => t.HostId).ToHashSet();
        var scheduleOptions = _scheduleOptions.Get();
        var localEnabled = scheduleOptions.LocalAnalysisEnabled;
        var security = _securityLog?.Read(recordFrom, recordTo) ?? SiteSecurityLogState.None;

        var summaries = new List<RunDaySummaryDto>();
        for (var date = pageFrom; date <= lastDate; date = date.AddDays(1))
        {
            var dateStr = date.ToString("yyyy-MM-dd");
            var isToday = date == today;
            var dataDate = date.AddDays(-1);
            var summary = new RunDaySummaryDto
            {
                Date = dataDate.ToString("yyyy-MM-dd"),
                RunDate = dateStr,
                IsToday = isToday,
                InProgress = isToday && runs.Any(r => r.StartedAt.Date == today && !r.FinishedAt.HasValue && _isHeld(r)),
                // 與主機格同一個鍵（當天開跑）；AI 趟只進這裡，不進主機×日
                Timing = RunDayTimingBuilder.Build(allRuns.Where(r => r.StartedAt.Date == date.Date).ToList())
            };
            var failedHosts = new List<string>();
            var rerunHosts = new List<HostRef>();

            // PRTG 欄取這一列的資料日 R（＝D-1）：一趟取數處理的是前一天的資料，多日回望則記在 PrtgDays 的各個資料日。
            // 規則（在取數類執行中，依 StartedAt 由新到舊找第一個符合者）：
            // 1. PrtgDays 非 null 且含 Date.Date == R 的一筆 → 用那筆的 Outcome；
            // 2. 否則，PrtgDays 為 null（舊紀錄）且 StartedAt.Date == R.AddDays(1)（＝D）→ 用該執行的 PrtgOutcome（處理前一天）；
            // 3. 都沒有 → null。
            // 注意：PrtgDays 非 null 但不含 R 的執行不得落到第 2 條。
            string? prtgOutcome = null;
            int? prtgFindings = null;
            int? prtgTargetSensors = null;
            string? prtgNote = null;
            foreach (var run in runs.Where(r => r.JobType != BatchRun.JobTypeAi).OrderByDescending(r => r.StartedAt))
            {
                if (run.PrtgDays != null)
                {
                    var dayStat = run.PrtgDays.FirstOrDefault(d => d.Date.Date == dataDate.Date);
                    if (dayStat != null)
                    {
                        prtgOutcome = dayStat.Outcome;
                        prtgFindings = dayStat.Findings;
                        prtgTargetSensors = dayStat.TargetSensors;
                        prtgNote = dayStat.Note;
                        break;
                    }
                }
                else if (run.StartedAt.Date == date.Date)
                {
                    prtgOutcome = run.PrtgOutcome;
                    // 早退（未啟用／憑證不可用）沒有逐日統計，原因在趟次層
                    prtgNote = run.PrtgOutcomeNote;
                    break;
                }
            }
            summary.PrtgOutcome = prtgOutcome;
            summary.PrtgFindings = prtgFindings;
            summary.PrtgTargetSensors = prtgTargetSensors;
            summary.PrtgNote = WithoutRoutineNotes(prtgNote);

            foreach (var host in hosts)
            {
                var dayRuns = RunsForHostOnDate(runsIndex, host.HostName, dateStr);
                if (!CountsOnDate(host, dayRuns, dataDate, recordDates, attempts, attemptsAvailable)) continue;
                summary.TotalHosts++;
                var status = StatusOf(host, dayRuns, date, recordDates, localEnabled, attempts, attemptsAvailable, runsById);
                if (MissingSecurityLog(host, status, dataDate, security)) status = BatchRunStatus.Warning;

                switch (status)
                {
                    case BatchRunStatus.Success: summary.SuccessCount++; break;
                    case "backfilled": summary.BackfilledCount++; break;
                    case BatchRunStatus.Warning: summary.WarningCount++; break;
                    case BatchRunStatus.Failed: summary.FailedCount++; failedHosts.Add(host.HostName); rerunHosts.Add(host); break;
                    case BatchRunStatus.Stuck: summary.StuckCount++; failedHosts.Add(host.HostName); rerunHosts.Add(host); break;
                    case BatchRunStatus.Running: summary.RunningCount++; break;
                    // 已停止不列失敗主機清單——那是使用者的明確操作，缺漏日下次執行自動回補
                    case BatchRunStatus.Stopped: summary.StoppedCount++; break;
                    case "local_disabled": summary.LocalDisabledCount++; break;
                    // 空資料等複查：不是漏跑，不進「未執行」
                    case "recheck": summary.RecheckCount++; break;
                    default:
                        summary.NotRunCount++;
                        // 今天那一列的未執行是「尚未處理」，不是漏跑，不列入補跑
                        if (!isToday) rerunHosts.Add(host);
                        break;
                }
            }

            if (isToday) summary.PendingSummary = BuildPendingSummary(runs, today);
            // 複查說明只寫在「還在進行的那一天」：過去的列留著待複查，代表當天沒排進窗口，寫時刻沒有意義（與逐主機明細同一判定）
            if (date.Date == ScheduleCalculator.LiveRunDay(DateTime.Now, scheduleOptions.Windows) && summary.RecheckCount > 0)
                summary.RecheckNote = RecheckTiming(scheduleOptions.Enabled,
                    scheduleOptions.Enabled ? ScheduleCalculator.NextEmptyRecheckAt(DateTime.Now, scheduleOptions.Windows, runs) : null);
            var catchUp = CatchUpRuns(runs, runsById, attempts, hosts, dataDate.Date);
            summary.CatchUpStartedAt = catchUp.Take(MaxCatchUpRuns).ToList();
            summary.CatchUpMore = Math.Max(0, catchUp.Count - MaxCatchUpRuns);
            summary.FailedHostNames = failedHosts.Take(MaxFailedHostNames).ToList();
            summary.OtherFailedCount = Math.Max(0, failedHosts.Count - MaxFailedHostNames);
            if (pollable != null) rerunHosts.RemoveAll(h => !pollable.Contains(h.HostId));
            summary.RerunHostCount = rerunHosts.Count;
            summary.RerunHostNames = rerunHosts.Count <= MaxRerunHostNames ? rerunHosts.Select(h => h.HostName).ToList() : new List<string>();
            summary.Conclusion = RunDayConclusion.Build(summary);
            summaries.Add(summary);
        }

        return summaries;
    }

    /// <summary>
    /// 資料日列的 PRTG 說明拿掉兩段每天都一樣的例行句（快照供應、沿用本日結構同步），其餘原樣；
    /// 拿掉後沒有字回 null（空字串會讓畫面多一行空白）。借用別天主機對應的那一段要保留。
    /// </summary>
    private static string? WithoutRoutineNotes(string? note) => WithoutNoteParts(note, part =>
        part == PrtgDailyPipeline.NoteSnapshotValues ||
        (part.StartsWith(PrtgDailyPipeline.NoteReusedSyncHead, StringComparison.Ordinal) &&
         part.EndsWith(PrtgDailyPipeline.NoteReusedSyncTail, StringComparison.Ordinal)));

    /// <summary>逐日說明以「；」分段：拿掉符合條件的段落，沒有剩下的回 null</summary>
    private static string? WithoutNoteParts(string? note, Func<string, bool> drop)
    {
        if (note == null) return null;
        var kept = note.Split('；').Where(part => !drop(part)).ToList();
        return kept.Count == 0 ? null : string.Join("；", kept);
    }

    /// <summary>「補跑這些主機」最多帶入幾台主機名；超過時改以全部主機＋只補跑失敗或未執行（<see cref="RunDaySummaryDto.RerunHostNames"/>）</summary>
    public const int MaxRerunHostNames = 200;

    /// <summary>總表「另於…補跑」最多列幾趟（其餘寫「等 N 趟」）</summary>
    private const int MaxCatchUpRuns = 2;

    /// <summary>
    /// 資料日 <paramref name="dataDate"/> 由「排程處理日（隔天）以外」開跑的趟：NetIQ 主機日回執指向的趟、
    /// PRTG 逐日統計含這一天的趟。只用既有的兩種連結；本機分析沒有「哪一趟處理了哪天」的紀錄，不列。
    /// 回執指向的趟不在本次讀取的執行紀錄內（已過保留期或窗口外）時略過。回傳開始時刻、新到舊、已去重。
    /// 趟屬於哪一天以所屬排程窗口的開始日為準（<see cref="BatchRun.WindowInstanceStart"/>，沒有才用開跑日）：
    /// 跨午夜窗口過了午夜的續跑與空資料複查仍是處理日那個窗口的工作，不算補跑。
    /// </summary>
    private static List<DateTime> CatchUpRuns(List<BatchRun> runs, IReadOnlyDictionary<long, BatchRun> runsById,
        IReadOnlyDictionary<(long HostId, DateTime Date), NetiqSourceAttempt.Receipt> attempts, List<HostRef> hosts, DateTime dataDate)
    {
        var scheduledDay = dataDate.AddDays(1);
        var found = new Dictionary<long, DateTime>();
        foreach (var host in hosts.Where(h => h.Source == "netiq" && h.HostId > 0))
        {
            if (attempts.TryGetValue((host.HostId, dataDate), out var receipt) &&
                runsById.TryGetValue(receipt.RunId, out var run) && WindowDay(run) != scheduledDay)
                found[run.RunId] = run.StartedAt;
        }
        foreach (var run in runs)
        {
            if (WindowDay(run) != scheduledDay && run.PrtgDays?.Any(d => d.Date.Date == dataDate) == true)
                found[run.RunId] = run.StartedAt;
        }
        return found.Values.OrderByDescending(t => t).ToList();
    }

    private static DateTime WindowDay(BatchRun run) => (run.WindowInstanceStart ?? run.StartedAt).Date;

    /// <summary>今天列的「最後一趟結束時尚有」：取今天開跑、已結束或已判定異常中斷的最後一趟；
    /// 沒有符合的趟、或最後一趟沒有待補事項時回 null。</summary>
    private static string? BuildPendingSummary(List<BatchRun> runs, DateTime today)
    {
        // 今天有新一趟還在跑（未結束也未判定異常中斷）：上一趟的「尚有」已過時，先不顯示
        if (runs.Any(r => r.JobType != BatchRun.JobTypeAi && r.StartedAt.Date == today && !r.FinishedAt.HasValue && !r.Interrupted)) return null;
        var last = runs
            .Where(r => r.JobType != BatchRun.JobTypeAi && r.StartedAt.Date == today && (r.FinishedAt.HasValue || r.Interrupted))
            .OrderByDescending(r => r.StartedAt)
            .FirstOrDefault();
        if (last == null) return null;
        if (last.Interrupted) return "最後一趟異常中斷";
        var resume = RunResume.Of(last);
        return resume.HasWork ? "最後一趟結束時尚有：" + resume.Describe() : null;
    }

    /// <summary>
    /// 單日逐主機狀態的一頁（執行總表展開某日）：排序與分頁在伺服器端，工作流狀態只讀當頁主機——
    /// 3000 台時整份回傳約數 MB、逐台讀工作流是 3000 次往返。排序鍵與語意同前端原本的表頭排序
    /// （null／沒跑過的排最前、降冪為整體反轉）；以「處理進度」排序時才需要讀全部主機的工作流。
    /// 風險與 AI 欄位一頁只查一次（排序時查當天全部主機，同樣一次）。
    /// <paramref name="status"/> 只列該狀態的主機（總數跟著篩選）；不帶時列全部。
    /// 內部以排程處理日（隔天）計算、輸出標資料日，與總表同一套換算。
    /// </summary>
    public PagedResult<RunDayHostStatusDto> GetDayDetailPage(DateTime dataDate, int? page, int? pageSize, string? sort, string? dir,
        string? status = null)
    {
        var sortKey = sort is "status" or "workflowComplete" or "daysAnalyzed" or "errorCount" ? sort : "hostName";
        var rows = BuildDayRows(dataDate, withWorkflow: sortKey == "workflowComplete");
        if (!string.IsNullOrEmpty(status)) rows = rows.Where(r => r.Dto.Status == status).ToList();
        IEnumerable<RunDayHostStatusDto> ordered = sortKey switch
        {
            "status" => rows.Select(r => r.Dto).OrderBy(d => d.Status, StringComparer.Ordinal),
            "workflowComplete" => rows.Select(r => r.Dto).OrderBy(d => ProgressRank(d.WorkflowOutcome)),
            "daysAnalyzed" => rows.Select(r => r.Dto).OrderBy(d => d.RunId != null ? d.DaysAnalyzed : -1),
            "errorCount" => rows.Select(r => r.Dto).OrderBy(d => d.RunId != null ? d.ErrorCount : -1),
            _ => rows.Select(r => r.Dto).OrderBy(d => d.HostName, StringComparer.Ordinal)
        };
        var list = ordered.ToList();
        if (string.Equals(dir, "desc", StringComparison.OrdinalIgnoreCase)) list.Reverse();

        var (p, size) = Paging.Normalize(page ?? 1, pageSize ?? 20);
        var items = list.Skip((p - 1) * size).Take(size).ToList();
        if (sortKey != "workflowComplete")
        {
            var hostIds = rows.ToDictionary(r => r.Dto, r => r.Host.HostId, ReferenceEqualityComparer.Instance);
            var recordDate = dataDate.Date;
            var hostsOnPage = items.Where(dto => hostIds[dto] > 0)
                .Select(dto => new HostKey { HostId = hostIds[dto], HostName = dto.HostName }).ToList();
            var records = ReadDayRecords(recordDate, hostsOnPage);
            foreach (var dto in items)
                if (hostIds[dto] is var hostId && hostId > 0)
                    ApplyDayState(dto, records.GetValueOrDefault(hostId), _workflow?.Get(hostId, recordDate));
        }
        return new PagedResult<RunDayHostStatusDto> { Items = items, Page = p, PageSize = size, Total = list.Count };
    }

    private List<(HostRef Host, RunDayHostStatusDto Dto)> BuildDayRows(DateTime dataDate, bool withWorkflow)
    {
        var date = dataDate.Date.AddDays(1);
        // GetRecentRuns 的窗口是 [Today-days+1, Today]；用「到這天為止經過的天數」當窗口大小，
        // 剛好含括目標日期，再於 RunsForHostOnDate 篩到那一天。日期在未來時窗口最小取 1。
        var windowDays = Math.Max(1, (DateTime.Today - date.Date).Days + 1);
        var runs = _runs.GetRecentRuns(windowDays, hostNames: null)
            .Where(r => r.JobType != BatchRun.JobTypeAi).ToList();   // 同 GetDaySummaries：AI 執行不進主機×日視角
        var dateStr = date.ToString("yyyy-MM-dd");
        var hosts = AllHosts(runs);
        var localEnabled = _scheduleOptions.Get().LocalAnalysisEnabled;
        var recordDate = date.AddDays(-1);
        var recordDates = _records.ListHostDates(recordDate, recordDate, logAnalysisOnly: true);
        var attempts = ReadAttempts(recordDate, recordDate, out var attemptsAvailable);
        var runsById = runs.ToDictionary(run => run.RunId);
        var runsIndex = new RunsByHostDay(runs);
        var histories = ReadHistories(recordDate);
        var security = _securityLog?.Read(recordDate, recordDate) ?? SiteSecurityLogState.None;
        var scheduleOptions = _scheduleOptions.Get();
        // 複查時刻只對「還在進行的那一天」的格子有意義（過去的格子留著待複查，代表當天沒排進窗口）；
        // 那一天由 LiveRunDay 判定（跨午夜窗口過了午夜仍是開跑日那一列）
        var recheckNote = EmptyRecheckNote(scheduleOptions.Enabled,
            date.Date == ScheduleCalculator.LiveRunDay(DateTime.Now, scheduleOptions.Windows) ? ScheduleCalculator.NextEmptyRecheckAt(DateTime.Now, scheduleOptions.Windows, runs) : null);

        var shown = hosts.Where(host => CountsOnDate(
            host, RunsForHostOnDate(runsIndex, host.HostName, dateStr), recordDate, recordDates, attempts, attemptsAvailable)).ToList();
        // 以處理進度排序時要每台主機的工作流：分段批次讀取（3000 台約 6 次往返），不是逐台各一次；
        // 其他排序不需要全部主機的工作流，維持只讀當頁（見 GetDayDetailPage）
        var workflows = withWorkflow && _workflow != null
            ? _workflow.GetMany(shown.Where(host => host.HostId > 0).Select(host => (host.HostId, recordDate)))
            : null;
        var records = withWorkflow
            ? ReadDayRecords(recordDate, shown.Where(host => host.HostId > 0)
                .Select(host => new HostKey { HostId = host.HostId, HostName = host.HostName }).ToList())
            : null;

        return shown.Select(host =>
        {
            var dayRuns = RunsForHostOnDate(runsIndex, host.HostName, dateStr);
            var cell = host.Source == "netiq"
                ? NetiqCell(host, date, recordDates, attempts, attemptsAvailable, runsById)
                : LocalCell(host, dateStr, dayRuns, date, recordDates, localEnabled);
            var dto = new RunDayHostStatusDto
            {
                HostName = host.HostName,
                IsLocal = host.Source != "netiq",
                Status = cell.Status,
                RunId = cell.RunId,
                StartedAt = cell.StartedAt,
                FinishedAt = cell.FinishedAt,
                DaysAnalyzed = cell.DaysAnalyzed,
                WarnCount = cell.WarnCount,
                ErrorCount = cell.ErrorCount,
                AiFailures = cell.AiFailures,
                RunCount = cell.RunCount,
                Legacy = cell.Legacy,
                StatusNote = NetiqStatusNote(host, recordDate, histories, recheckNote) ?? cell.StatusNote
            };
            if (MissingSecurityLog(host, dto.Status, recordDate, security))
            {
                dto.Status = BatchRunStatus.Warning;
                dto.StatusNote = SecurityLogNote;
            }
            if (records != null && host.HostId > 0)
                ApplyDayState(dto, records.GetValueOrDefault(host.HostId),
                    workflows != null && workflows.TryGetValue((host.HostId, recordDate.Date), out var workflow) ? workflow : null);
            return (host, dto);
        }).ToList();
    }

    /// <summary>這一天這些主機的分析紀錄（只有風險與 AI 欄位），一次查完；沒有主機識別的舊紀錄依名稱歸戶。</summary>
    private Dictionary<long, DailyAnalysisRecord> ReadDayRecords(DateTime date, IReadOnlyList<HostKey> hosts)
    {
        var result = new Dictionary<long, DailyAnalysisRecord>();
        if (hosts.Count == 0) return result;
        var rows = _records.QueryDayStatusLightweight(new RecordQueryFilter { From = date, To = date, Hosts = hosts });
        var byId = rows.Where(r => r.HostId != 0).ToLookup(r => r.HostId);
        var byName = rows.Where(r => r.HostId == 0).ToLookup(r => r.Host, StringComparer.OrdinalIgnoreCase);
        foreach (var host in hosts)
            if ((byId[host.HostId].FirstOrDefault() ?? byName[host.HostName].FirstOrDefault()) is { } record)
                result[host.HostId] = record;
        return result;
    }

    /// <summary>AI 狀態與工作流的各腿狀態填進列（兩者都沒有時維持 null）</summary>
    private static void ApplyDayState(RunDayHostStatusDto dto, DailyAnalysisRecord? record, HostDayWorkflowState? workflow)
    {
        dto.AiState = record != null ? HostDayAiStatus.Of(record)
            : workflow != null ? HostDayAiStatus.FromLeg(workflow.Ai) : null;
        dto.AiDegradedAttempts = record?.AiDegradedAttempts ?? 0;
        if (workflow == null) return;
        dto.DecisionVersion = workflow.DecisionVersion;
        dto.ParentWorkflowState = workflow.Parent.ToString().ToLowerInvariant();
        // 停用有兩種：全站未啟用 PRTG（顯示「停用」）與這個主機日永遠不會併入 PRTG（本機來源等，顯示「不適用」）
        dto.PrtgWorkflowState = workflow.Prtg == WorkflowLegState.Disabled &&
            workflow.PrtgFailure == HostDayWorkflowState.PrtgNotApplicableReason
            ? "not-required" : workflow.Prtg.ToString().ToLowerInvariant();
        dto.WorkflowRecoveryState = workflow.IsRecoveryWaiting ? "waiting" : null;
        dto.WorkflowRecoveryReason = workflow.RecoveryWaitingReason;
        dto.AiWorkflowState = workflow.Ai.ToString().ToLowerInvariant();
        // 整體是否做完、是否需注意沿用工作流的判斷，只把 AI 步驟換成分析紀錄推得的狀態（讀出來的物件，不寫回）
        workflow.Ai = HostDayAiStatus.ToLeg(dto.AiState!);
        dto.CaseWorkflowState = workflow.CaseState.ToString().ToLowerInvariant();
        dto.MailWorkflowState = !workflow.MailPlanClosed ? "pending" :
            workflow.MailIntents.Length == 0 ? "none" :
            workflow.MailIsComplete ? "smtp-accepted" :
            workflow.MailFailedParts.Length > 0 ? (workflow.MailDeliveredParts.Length > 0 ? "partial" : "failed") :
            workflow.MailDeliveredParts.Length > 0 ? "partial" : "pending";
        dto.WorkflowComplete = workflow.IsComplete;
        dto.WorkflowOutcome = workflow.WorkflowOutcome != "failed" && HasProblem(workflow, dto.MailWorkflowState)
            ? "partial" : workflow.WorkflowOutcome;

        // 非本機主機的第一步要和「狀態」欄說同一件事（只改回給畫面的值）：取數失敗時工作流的 Parent 可能是
        // PRTG 紀錄恢復出來的成功，或孤兒清掃重設的待補；只有 PRTG 資料的主機日沒有日誌分析可以寫「完成」
        // （只取代成功，待補與失敗是真的）
        if (dto.IsLocal) return;
        if (dto.Status == BatchRunStatus.Failed)
            dto.ParentWorkflowState = dto.WorkflowOutcome = "failed";
        else if (record?.LogSource == AnalysisLogSource.Prtg && workflow.Parent == WorkflowLegState.Succeeded
                 && dto.Status is not (BatchRunStatus.Success or "backfilled"))
            dto.ParentWorkflowState = "disabled";
    }

    /// <summary>郵件步驟要人注意的狀態（郵件自己的代碼，與 NetIQ 取數狀態無關）</summary>
    private static readonly string[] MailProblemStates = ["partial", "failed"];

    /// <summary>有沒有任何一步需要人注意。工作流自己的判斷在恢復等待時一律待補，也不看分析部分失敗與郵件，這裡補上。
    /// 恢復原因「內容無效、主機識別無效、內容過大」要人檢查；其他代碼是系統排隊恢復。</summary>
    private static bool HasProblem(HostDayWorkflowState workflow, string mailState) =>
        workflow.Parent is WorkflowLegState.Failed or WorkflowLegState.Degraded ||
        workflow.Prtg is WorkflowLegState.Failed or WorkflowLegState.Degraded ||
        workflow.Ai == WorkflowLegState.Failed ||
        workflow.CaseState is WorkflowLegState.Failed or WorkflowLegState.Degraded ||
        MailProblemStates.Contains(mailState) ||
        workflow.IsRecoveryWaiting &&
        workflow.RecoveryWaitingReason is "recovery-payload-invalid" or "recovery-host-id-invalid" or "recovery-payload-over-limit";

    /// <summary>處理進度的排序層級：沒有紀錄、有問題、還沒做完、做完。</summary>
    private static int ProgressRank(string? outcome) => outcome switch
    {
        "failed" or "partial" => 0,
        "pending" => 1,
        "complete" => 2,
        _ => -1
    };

    /// <summary>NetIQ 主機沒有個別 <see cref="BatchRun"/>（管線只登記彙總的一筆，見類別註解），
    /// 「該日是否有分析紀錄」是唯一可用的執行代理指標：分析紀錄的日期是「執行日前一天」
    /// （管線在晚上跑，回補的是昨天的缺漏日，見 <c>NetiqPipelineService</c>）。
    /// 最新取數狀態以持久化主機日收據為準；成功仍須有分析紀錄，失敗不製造父紀錄。
    /// 舊版沒有收據的日期沿用紀錄存在與否，損壞收據則顯示警告，不冒稱健康。</summary>
    private IReadOnlyDictionary<(long HostId, DateTime Date), NetiqSourceAttempt.Receipt> ReadAttempts(
        DateTime from, DateTime to, out bool available)
    {
        available = true;
        if (_backend == null) return new Dictionary<(long, DateTime), NetiqSourceAttempt.Receipt>();
        try { return NetiqSourceAttempt.ReadLatest(_backend, from, to); }
        catch (InvalidDataException) { available = false; return new Dictionary<(long, DateTime), NetiqSourceAttempt.Receipt>(); }
    }

    private IReadOnlyDictionary<(long HostId, DateTime Date), NetiqSourceAttempt.AttemptHistory> ReadHistories(DateTime date)
    {
        if (_backend == null) return new Dictionary<(long, DateTime), NetiqSourceAttempt.AttemptHistory>();
        try { return NetiqSourceAttempt.ReadHistory(_backend, date, date, DateTime.Today); }
        catch (InvalidDataException) { return new Dictionary<(long, DateTime), NetiqSourceAttempt.AttemptHistory>(); }
    }

    /// <summary>格子上要讓人看得懂的那句話：空資料等複查、自動重查已放棄（否則是一個永遠的黃燈，看不出該手動補跑）。</summary>
    private static string? NetiqStatusNote(HostRef host, DateTime date,
        IReadOnlyDictionary<(long HostId, DateTime Date), NetiqSourceAttempt.AttemptHistory> histories, string recheckNote)
    {
        if (host.Source != "netiq" || !histories.TryGetValue((host.HostId, date.Date), out var history)) return null;
        // 空資料待複查不受自動重查上限限制（NetiqAttemptStatus.AutoRetryExhausted），一律寫複查說明
        if (history.LatestStatus == NetiqAttemptStatus.EmptyOnce) return recheckNote;
        if (!NetiqAttemptStatus.LedgerNeedsRetry(history.LatestStatus) || !NetiqAttemptStatus.AutoRetryExhausted(history)) return null;
        // 失敗類的上限按日計，明天還會再試；只有截斷類是真的不再自動查
        return NetiqAttemptStatus.IsTruncated(history.LatestStatus) ? "已放棄自動重查，請手動補跑" : "今天的自動重查已用完，明天會再試";
    }

    /// <summary>空資料待複查何時再查：排程未啟用、同窗口內排得進（寫時刻）、排不進（等下一窗口）三種；時刻只由 NextEmptyRecheckAt 算。
    /// 總表「空資料待複查」欄直接用它（欄名已說明是空資料），逐主機明細用 <see cref="EmptyRecheckNote"/>。</summary>
    internal static string RecheckTiming(bool scheduleEnabled, DateTime? recheckAt) =>
        !scheduleEnabled ? "排程未啟用，不會自動複查"
        : recheckAt is { } at ? $"約 {at.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture)} 複查"
        : "下一窗口複查";

    /// <summary>逐主機明細的狀態說明：「空資料，」＋<see cref="RecheckTiming"/>。</summary>
    internal static string EmptyRecheckNote(bool scheduleEnabled, DateTime? recheckAt) =>
        "空資料，" + RecheckTiming(scheduleEnabled, recheckAt);

    /// <summary>本機格是成功、已回補或警告，而該資料日讀不到 Security 記錄檔：列警告並寫出原因。失敗、停止、執行中、未執行、已停用不動。</summary>
    private static bool MissingSecurityLog(HostRef host, string status, DateTime dataDate, SiteSecurityLogState security) =>
        host.Source != "netiq" && status is BatchRunStatus.Success or BatchRunStatus.Warning or "backfilled" && security.IsUnreadable(host.HostId, dataDate);

    private string StatusOf(HostRef host, List<BatchRun> dayRuns, DateTime date,
        HashSet<(long HostId, DateTime Date)> recordDates, bool localEnabled,
        IReadOnlyDictionary<(long HostId, DateTime Date), NetiqSourceAttempt.Receipt> attempts, bool attemptsAvailable,
        IReadOnlyDictionary<long, BatchRun> runsById) =>
        host.Source == "netiq" ? NetiqStatus(host, date, recordDates, attempts, attemptsAvailable, runsById).Status
            : LocalStatus(host, dayRuns, date, recordDates, localEnabled);

    /// <summary>NetIQ 格的狀態；「有警告」一併回原因（其他狀態原因為 null）。</summary>
    private (string Status, string? Reason) NetiqStatus(HostRef host, DateTime date, HashSet<(long HostId, DateTime Date)> recordDates,
        IReadOnlyDictionary<(long HostId, DateTime Date), NetiqSourceAttempt.Receipt> attempts, bool attemptsAvailable,
        IReadOnlyDictionary<long, BatchRun> runsById)
    {
        var key = (host.HostId, date.AddDays(-1).Date);
        if (!attemptsAvailable) return (BatchRunStatus.Warning, "取數紀錄讀不到，無法確認這天的結果");
        if (attempts.TryGetValue(key, out var latest))
        {
            return latest.Status switch
            {
                NetiqAttemptStatus.Failed => (BatchRunStatus.Failed, null),
                NetiqAttemptStatus.Stopped => (BatchRunStatus.Stopped, null),
                NetiqAttemptStatus.Running when runsById.TryGetValue(latest.RunId, out var run) && run.FinishedAt.HasValue =>
                    run.Stopped ? (BatchRunStatus.Stopped, null) : run.ExitCode != 0 || run.ErrorCount > 0 ? (BatchRunStatus.Failed, null)
                        : (BatchRunStatus.Warning, "執行已結束，這台沒有留下結果"),
                NetiqAttemptStatus.Running when runsById.TryGetValue(latest.RunId, out var heldRun) && _isHeld(heldRun) => (BatchRunStatus.Running, null),
                NetiqAttemptStatus.Running when DateTime.UtcNow - latest.AttemptAtUtc > StuckThreshold => (BatchRunStatus.Stuck, null),
                NetiqAttemptStatus.Running => (BatchRunStatus.Running, null),
                NetiqAttemptStatus.Partial or NetiqAttemptStatus.RetainedIncomplete => (BatchRunStatus.Warning, "只取到部分資料"),
                // 沒有分析紀錄、等下一趟複查：還沒定案，不算失敗也不算警告（說明在 StatusNote）
                NetiqAttemptStatus.EmptyOnce => ("recheck", null),
                NetiqAttemptStatus.Success when recordDates.Contains(key) => (BatchRunStatus.Success, null),
                NetiqAttemptStatus.Success => (BatchRunStatus.Warning, "取數成功，但沒有分析紀錄"),
                _ => (BatchRunStatus.Warning, "取數紀錄不完整，無法確認這天的結果")
            };
        }
        return (recordDates.Contains(key) ? BatchRunStatus.Success : "none", null);
    }

    private RunDayHostStatusDto NetiqCell(HostRef host, DateTime date, HashSet<(long HostId, DateTime Date)> recordDates,
        IReadOnlyDictionary<(long HostId, DateTime Date), NetiqSourceAttempt.Receipt> attempts, bool attemptsAvailable,
        IReadOnlyDictionary<long, BatchRun> runsById)
    {
        var (status, reason) = NetiqStatus(host, date, recordDates, attempts, attemptsAvailable, runsById);
        return new RunDayHostStatusDto { Status = status, StatusNote = reason };
    }

    /// <summary>
    /// 本機主機的執行日狀態（§3）：有 BatchRun 時照原本的 exit code／錯誤計數判定；
    /// 當天沒有 BatchRun 時，改看「D-1 的分析紀錄是否存在」——立即執行回補會把缺漏日的分析
    /// 紀錄補上（執行日 D 分析的是 D-1，與 NetIQ 同一套日期對應），但 BatchRun 只登記在觸發當天，
    /// 於是被回補的其他日期原本會誤顯示「未執行」。存在則標「backfilled」（已回補），不冒充
    /// success——「當天真的有跑」與「後來補的資料」要分得出來，符合本頁誠實原則。
    /// </summary>
    private string LocalStatus(HostRef host, List<BatchRun> dayRuns, DateTime date, HashSet<(long HostId, DateTime Date)> recordDates, bool localEnabled)
    {
        var localRuns = LocalRuns(dayRuns);
        if (localRuns.Count > 0) return StatusOf(localRuns);
        if (HasBackfilledRecord(host, date, recordDates)) return "backfilled";
        // 本機分析已停用（回饋十八輪批次D）：停用後本機主機格顯示停用狀態、不冒充「未執行」——
        // 「設定行為」與「漏跑」是完全不同的事，混在同一格會讓人每天誤判排程壞了。
        // 停用前真的有跑／有回補的日子仍照實顯示（上面兩個分支先判），只有「什麼都沒有」的
        // 空格才落到停用說明；開關是當下狀態，無從得知歷史哪天才停用，一律以現值標示。
        return localEnabled ? "none" : "local_disabled";
    }

    private RunDayHostStatusDto LocalCell(
        HostRef host, string dateStr, List<BatchRun> dayRuns, DateTime date, HashSet<(long HostId, DateTime Date)> recordDates, bool localEnabled)
    {
        // 有 BatchRun：完整 cell（含 runId／計數，供「檢視執行」）。沒有：回補 fallback 只有狀態，
        // 沒有可連到的單次執行紀錄（回補的執行紀錄掛在觸發當天那台，不是這個日期格）
        var localRuns = LocalRuns(dayRuns);
        if (localRuns.Count > 0) return BuildCell(dateStr, localRuns);
        return new RunDayHostStatusDto
        {
            Status = LocalStatus(host, dayRuns, date, recordDates, localEnabled)
        };
    }

    /// <summary>回補 fallback 的比對鍵防護：未登記主機（HostId=0，AllHosts 的 fallback 值）不走
    /// 紀錄比對——舊紀錄的 HostId 也可能是 0（Touch 失敗時以名稱歸戶），(0, date) 會跨主機誤配，
    /// 寧可顯示「未執行」也不冒認別台主機的回補。</summary>
    private static bool HasBackfilledRecord(HostRef host, DateTime date, HashSet<(long HostId, DateTime Date)> recordDates) =>
        host.HostId > 0 && recordDates.Contains((host.HostId, date.AddDays(-1).Date));

    /// <param name="JoinedOn">加入主機清單的日期；沒有加入日（很舊的資料、停用或未登記的主機）為預設值，當成一直都在</param>
    private sealed record HostRef(string HostName, long HostId, string Source, bool Disabled = false, DateTime JoinedOn = default);

    /// <summary>
    /// 這台主機的這個資料日要不要列入總表與單日明細。停用的主機只在當天真的跑過本機分析時才算入；
    /// 資料日早於加入日、而且那天沒有任何分析紀錄、取數回執或執行紀錄的不列（那時還不在清單上，不是漏跑），
    /// 回執讀不到時無從確認，照算。其他主機每天都算（「從來沒跑過」正是要被看到的）。
    /// </summary>
    private static bool CountsOnDate(HostRef host, List<BatchRun> dayRuns, DateTime dataDate,
        HashSet<(long HostId, DateTime Date)> recordDates,
        IReadOnlyDictionary<(long HostId, DateTime Date), NetiqSourceAttempt.Receipt> attempts, bool attemptsAvailable)
    {
        if (host.Disabled) return dayRuns.Any(r => !HasPhases(r) || LocalPhase(r) != null);
        var key = (host.HostId, dataDate.Date);
        return dataDate.Date >= host.JoinedOn || !attemptsAvailable || dayRuns.Count > 0
               || recordDates.Contains(key) || attempts.ContainsKey(key);
    }

    private static bool HasPhases(BatchRun run) => run.Phases is { Count: > 0 };

    private static RunPhaseRecord? LocalPhase(BatchRun run) =>
        run.Phases?.LastOrDefault(p => p.Key == RunTimingPhases.Local);

    /// <summary>
    /// 算入本機格的趟：有本機階段的、升級前沒有階段資料的、還沒結束或中斷的（階段可能還沒開始）。
    /// 只跑 NetIQ、本機被略過的趟與這台主機的本機狀態無關，不得拿它的結果蓋掉本機格。
    /// </summary>
    private static List<BatchRun> LocalRuns(List<BatchRun> dayRuns) =>
        dayRuns.Where(r => !HasPhases(r) || LocalPhase(r) != null || !r.FinishedAt.HasValue || r.Interrupted).ToList();

    /// <summary>
    /// 本機格的狀態看本機階段，不看整趟：整趟狀態含 NetIQ 與 PRTG 的錯誤（憑證解不開、Sentinel 401），
    /// 拿它當本機狀態會把沒出問題的本機算成失敗。執行中與異常中斷仍以整趟為準；升級前沒有階段資料也是。
    /// </summary>
    private (string Status, string? Reason) LocalRunStatus(BatchRun run)
    {
        var whole = BatchRunStatus.Compute(run, DateTime.Now, StuckThreshold, _isHeld(run));
        if (whole is BatchRunStatus.Running or BatchRunStatus.Stuck) return (whole, null);
        return LocalPhase(run)?.Outcome switch
        {
            RunPhaseOutcomes.Success or RunPhaseOutcomes.Skipped => run.LocalDaysFailed > 0
                ? (BatchRunStatus.Warning, "本機分析有部分日子失敗") : (BatchRunStatus.Success, null),
            RunPhaseOutcomes.Partial => (BatchRunStatus.Warning, "本機分析部分失敗"),
            RunPhaseOutcomes.Failed => (BatchRunStatus.Failed, null),
            RunPhaseOutcomes.Stopped => (BatchRunStatus.Stopped, null),
            _ => (whole, whole == BatchRunStatus.Warning ? "這次執行有警告，請看「檢視執行」" : null)
        };
    }

    /// <summary>
    /// 以（主機名不分大小寫, 處理日字串）為鍵的執行紀錄查找表，清單內依開始時間由新到舊（穩定排序，同時間維持來源順序）。
    /// 日期鍵與舊做法相同：<c>StartedAt.ToString("yyyy-MM-dd")</c>（處理日，不是資料日）。
    /// </summary>
    private sealed class RunsByHostDay
    {
        private sealed class KeyComparer : IEqualityComparer<(string Host, string Day)>
        {
            public bool Equals((string Host, string Day) a, (string Host, string Day) b) =>
                string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase) && a.Day == b.Day;
            public int GetHashCode((string Host, string Day) k) =>
                HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(k.Host ?? ""), k.Day);
        }

        private readonly Dictionary<(string Host, string Day), List<BatchRun>> _map = new(new KeyComparer());

        public RunsByHostDay(List<BatchRun> runs)
        {
            foreach (var run in runs)
            {
                var key = (run.HostName, run.StartedAt.ToString("yyyy-MM-dd"));
                if (!_map.TryGetValue(key, out var list)) _map[key] = list = new List<BatchRun>();
                list.Add(run);
            }
            foreach (var key in _map.Keys.ToList())
                _map[key] = _map[key].OrderByDescending(r => r.StartedAt).ToList();
        }

        public List<BatchRun> Get(string hostName, string dateStr) =>
            _map.TryGetValue((hostName, dateStr), out var list) ? list : new List<BatchRun>();
    }

    private static List<BatchRun> RunsForHostOnDate(RunsByHostDay index, string hostName, string dateStr) =>
        index.Get(hostName, dateStr);

    private string StatusOf(List<BatchRun> dayRuns) => BuildCell("", dayRuns).Status;

    /// <summary>
    /// 單筆執行的狀態（與列表、詳情同一份判定）。診斷匯出逐趟分類時使用，
    /// 「本行程是否仍持有這筆」的判斷在這個服務內，匯出不重寫一份。
    /// </summary>
    public string StatusOfRun(BatchRun run, DateTime now) =>
        BatchRunStatus.Compute(run, now, StuckThreshold, _isHeld(run));

    private RunDayHostStatusDto BuildCell(string date, List<BatchRun> dayRuns)
    {
        if (dayRuns.Count == 0)
        {
            // 沒有執行紀錄——排程沒跑、機器關機，或這台根本還沒部署。
            // 這與「跑了但沒問題」是完全不同的狀態，必須分得出來
            return new RunDayHostStatusDto { Status = "none" };
        }

        var latest = dayRuns[0];
        var (status, reason) = LocalRunStatus(latest);

        return new RunDayHostStatusDto
        {
            Status = status,
            StatusNote = reason,
            Legacy = !HasPhases(latest),
            RunId = latest.RunId,
            StartedAt = latest.StartedAt,
            FinishedAt = latest.FinishedAt,
            DaysAnalyzed = latest.DaysAnalyzed,
            WarnCount = latest.WarnCount,
            ErrorCount = latest.ErrorCount,
            AiFailures = latest.AiFailures,
            RunCount = dayRuns.Count
        };
    }

    public RunDetailDto GetDetail(long runId)
    {
        var run = _runs.GetRun(runId) ?? throw DomainException.NotFound("找不到這次執行紀錄。");
        // AI JSON 失敗診斷行只給匯出用（內容是整段回覆片段），不在執行詳情顯示
        var logs = _runs.GetLogs(runId).Where(l => !IsDiagnosticsOnly(l)).ToList();

        return new RunDetailDto
        {
            RunId = run.RunId,
            HostName = run.HostName,
            StartedAt = run.StartedAt,
            FinishedAt = run.FinishedAt,
            Status = BatchRunStatus.Compute(run, DateTime.Now, StuckThreshold, _isHeld(run)),
            Interrupted = run.Interrupted,
            Phases = RunPhaseDto.From(run.Phases),
            MemoryStart = RunMemoryMarkDto.From(run.MemoryStart),
            MemoryEnd = RunMemoryMarkDto.From(run.MemoryEnd),
            ExitCode = run.ExitCode,
            Stopped = run.Stopped,
            AppVersion = run.AppVersion,
            Args = run.Args,
            DaysAnalyzed = run.DaysAnalyzed,
            AiCalls = run.AiCalls,
            AiFailures = run.AiFailures,
            WarnCount = run.WarnCount,
            ErrorCount = run.ErrorCount,
            DurationSeconds = RunDurationSeconds(run),
            TriggerText = RunTriggerText.Of(run.Trigger ?? "console", _displayNameService, _users),
            LocalDaysAnalyzed = run.LocalDaysAnalyzed,
            LocalDaysFailed = run.LocalDaysFailed,
            NetiqDaysAnalyzed = run.NetiqDaysAnalyzed,
            NetiqDaysFailed = run.NetiqDaysFailed,
            NetiqHostsSkipped = run.NetiqHostsSkipped,
            Scope = run.Scope,
            PrtgOutcome = run.PrtgOutcome,
            PrtgOutcomeNote = run.PrtgOutcomeNote,
            PrtgSensorsFetched = run.PrtgSensorsFetched,
            PrtgStrategy = run.PrtgStrategy,
            PrtgSensorsFailed = run.PrtgSensorsFailed,
            PrtgTriggeredHosts = run.PrtgTriggeredHosts,
            PrtgDays = run.PrtgDays?.Select(d => new PrtgDayStatDto
            {
                Date = d.Date,
                Outcome = d.Outcome,
                Findings = d.Findings,
                AttributedHosts = d.AttributedHosts,
                MapAvailable = d.MapAvailable,
                TriggerHosts = d.TriggerHosts,
                TargetSensors = d.TargetSensors,
                FailedSensors = d.FailedSensors,
                // 快照供應那一句由畫面的 ? 說明，不逐日重複
                Note = WithoutNoteParts(d.Note, part => part == PrtgDailyPipeline.NoteSnapshotValues)
            }).ToList(),
            Logs = logs.Select(l => new RunLogDto
            {
                LoggedAt = l.LoggedAt,
                Level = l.Level,
                Logger = l.Logger,
                Message = l.Message,
                ExceptionText = l.ExceptionText
            }).ToList()
        };
    }

    /// <summary>
    /// 執行紀錄（回饋十七輪批次F-3）：每一筆 BatchRun 原始資料的扁平清單，依開始時間新到舊。
    /// 與「執行總表」（按日期彙總每台主機的最新一筆）不同——這裡逐筆列出，含同一天內的多次
    /// 手動重跑，回答的是「每一次執行本身的細節」而非「這一天整體狀況」。
    /// </summary>
    /// <summary>異常中斷的結束時刻是站台重啟時刻，算出來含整段停機，所以不給耗時</summary>
    private static int? RunDurationSeconds(BatchRun run) =>
        run.FinishedAt.HasValue && !run.Interrupted
            ? (int)(run.FinishedAt.Value - run.StartedAt).TotalSeconds
            : null;

    public List<RunListItemDto> GetRunList(int days) =>
        _runs.GetRecentRuns(days, hostNames: null)
            .Select(run => new RunListItemDto
            {
                ResumeSummary = run.JobType != BatchRun.JobTypeAi && run.FinishedAt.HasValue && RunResume.Of(run) is { HasWork: true } left
                    ? left.Describe() : null,
                RunId = run.RunId,
                HostName = run.HostName,
                StartedAt = run.StartedAt,
                FinishedAt = run.FinishedAt,
                DurationSeconds = RunDurationSeconds(run),
                Interrupted = run.Interrupted,
                Phases = RunPhaseDto.From(run.Phases),
                Status = BatchRunStatus.Compute(run, DateTime.Now, StuckThreshold, _isHeld(run)),
                JobTypeText = run.JobType == BatchRun.JobTypeAi ? "AI 分析" : "取數分析",
                TriggerText = RunTriggerText.Of(run.Trigger ?? "console", _displayNameService, _users),
                Args = run.Args,
                DaysAnalyzed = run.DaysAnalyzed,
                AiCalls = run.AiCalls,
                AiFailures = run.AiFailures,
                WarnCount = run.WarnCount,
                ErrorCount = run.ErrorCount,
                LocalDaysAnalyzed = run.LocalDaysAnalyzed,
                LocalDaysFailed = run.LocalDaysFailed,
                NetiqDaysAnalyzed = run.NetiqDaysAnalyzed,
                NetiqDaysFailed = run.NetiqDaysFailed,
                NetiqHostsSkipped = run.NetiqHostsSkipped,
                Scope = run.Scope,
                PrtgOutcome = run.PrtgOutcome,
                PrtgOutcomeNote = run.PrtgOutcomeNote,
                PrtgSensorsFetched = run.PrtgSensorsFetched,
                PrtgStrategy = run.PrtgStrategy,
                PrtgSensorsFailed = run.PrtgSensorsFailed,
                PrtgTriggeredHosts = run.PrtgTriggeredHosts
            })
            .ToList();

    /// <summary>
    /// 異常彙總：把近 N 天的 Error/Fatal 依訊息聚合。
    /// 判斷個案或通案看影響趟數（去重 RunId）。「執行站台」是跑這趟的主機，不是被分析的主機，
    /// 通常只有一個值，不能拿來判斷影響幾台。
    /// </summary>
    public RunErrorSummaryDto GetErrorSummary(int days, string minLevel = MinLevelError)
    {
        var includeWarn = ParseMinLevel(minLevel);
        // 診斷行（AiJsonDiagnostics）只給匯出用：不是這趟的新問題，也不該在彙總裡成組
        var logs = _runs.GetRecentLogs(days, includeWarn).Where(l => !IsDiagnosticsOnly(l)).ToList();
        var recentRuns = _runs.GetRecentRuns(days, null);
        var runsById = recentRuns.ToDictionary(r => r.RunId);

        // 長跑的趟次開始時間可能早於期間起點（錯誤依 LoggedAt 篩、趟次依 StartedAt 篩），
        // 缺的 RunId 一次補查，只有已被保留期清除的才顯示「（未知）」
        var missingIds = logs.Select(l => l.RunId).Where(id => !runsById.ContainsKey(id)).ToHashSet();
        if (missingIds.Count > 0)
            foreach (var (id, run) in _runs.GetRunsByIds(missingIds))
                runsById[id] = run;

        var groups = logs
            // Warn 組中來自慢 SQL 監控的另成一組：它不計入該趟警告數，畫面要能區分
            .GroupBy(e => (Key: RunMessageNormalizer.Normalize(e.Message), Exempt: IsExemptWarn(e)))
            .Select(group => new RunErrorGroupDto
            {
                Message = group.First().Message,
                // 組內最高等級：Fatal > Error > Warn
                Level = group.Any(e => e.Level == "Fatal") ? "Fatal" : group.Any(e => e.Level == "Error") ? "Error" : "Warn",
                Count = group.Count(),
                AffectedRuns = group.Select(e => e.RunId).Distinct().Count(),
                ExcludedFromWarnCount = group.Key.Exempt,
                AffectedHosts = group
                    .Select(e => runsById.TryGetValue(e.RunId, out var run) ? run.HostName : "（未知）")
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(n => n)
                    .ToList(),
                FirstSeen = group.Min(e => e.LoggedAt),
                LastSeen = group.Max(e => e.LoggedAt),
                LatestRunId = group.OrderByDescending(e => e.LoggedAt).First().RunId
            })
            .OrderByDescending(g => g.Count)
            .ToList();

        // 失敗或異常中斷、卻沒有任何 Error 行的趟次：不會出現在上面的分組裡，
        // 單看分組會以為這段期間一切正常。running／stopped／warning 不算。
        var now = DateTime.Now;
        var failedWithoutError = recentRuns.Count(r =>
            r.ErrorCount == 0
            && BatchRunStatus.Compute(r, now, StuckThreshold, _isHeld(r)) is BatchRunStatus.Failed or BatchRunStatus.Stuck);

        return new RunErrorSummaryDto { Groups = groups, FailedWithoutErrorRuns = failedWithoutError };
    }

    public const string MinLevelError = "error";
    public const string MinLevelWarn = "warn";

    /// <summary>minLevel 只接受 error（預設）與 warn；其他值一律是驗證錯誤，不靜默退回預設</summary>
    private static bool ParseMinLevel(string? minLevel)
    {
        if (string.Equals(minLevel, MinLevelError, StringComparison.OrdinalIgnoreCase)) return false;
        if (string.Equals(minLevel, MinLevelWarn, StringComparison.OrdinalIgnoreCase)) return true;
        throw DomainException.Validation("minLevel 只接受 error 或 warn。");
    }

    /// <summary>AI JSON 失敗診斷行：以 logger 名稱判定（<see cref="AiJsonDiagnostics.LoggerName"/>），不比對訊息內容</summary>
    private static bool IsDiagnosticsOnly(BatchRunLog log) =>
        string.Equals(log.Logger, AiJsonDiagnostics.LoggerName, StringComparison.Ordinal);

    /// <summary>以 logger 名稱判定（共用 <see cref="BatchRunRecorder.IsWarnCountExemptLogger"/>，與警告數同一個判定點），不比對訊息內容</summary>
    private static bool IsExemptWarn(BatchRunLog log) =>
        log.Level == "Warn" && BatchRunRecorder.IsWarnCountExemptLogger(log.Logger);
}
