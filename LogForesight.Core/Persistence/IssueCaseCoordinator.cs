using LogForesight.Core.Service;

namespace LogForesight.Core.Persistence;

/// <summary>狀態同步結果：Applied=false 代表該問題目前沒有進行中案件，呼叫端應走既有的單日寫入</summary>
public readonly record struct CaseSyncResult(bool Applied, int SyncedDayCount, bool CaseClosed);

/// <summary>
/// 批次掛接結果：AttachedCount 供 runRecorder / log 顯示掛接了幾個問題；
/// Unassigned 為本次結束後當日仍無標記、也無進行中案件的問題，交給夜間派工
/// </summary>
public readonly record struct CaseAttachResult(int AttachedCount, IReadOnlyList<LogIssueSignature> Unassigned);

/// <summary>批次逐日寫入的送出結果：Inline=false 代表已存意圖交給背景，Rows 為（冪等跳過後的）目標列數</summary>
public readonly record struct CaseDaySubmitResult(bool Inline, int Rows, int PendingCases);

/// <summary>
/// 問題案件的建案／同步／掛接規則單點定義（docs/archive/FEEDBACK-4-PLAN.md §0.4）。
///
/// 放 Core 而非 Web：console 批次（Program.cs 本機路徑、NetiqPipelineService）與 Web
/// （HandlingService）都要呼叫同一套規則——理由同 <c>DayHandlingDerivation</c>，
/// 語意分散在兩處遲早漂移。
///
/// 建案入口不在這個類別：任何建案路徑（交辦、日層級指派、夜間派工）一律經 <see cref="WorkOrderCoordinator"/>，
/// 才不會產生沒有交辦單的散案（<c>IssueCaseCreationGuardTests</c> 守門）。這裡只負責既有案件的兩個觸發點：
///   - <see cref="SyncStatus"/>：標記問題狀態當下（2.2/2.3），若該問題已有進行中案件，
///     **整個狀態寫入（含觸發日）改由這裡統一處理**，呼叫端不再自己寫 IssueHandling
///   - <see cref="AttachNewDay"/>：批次排程每天寫入新紀錄後（2.4），把新的一天掛進進行中案件
///
/// 兩者與 <see cref="SubmitCaseDays"/> 共用同一條「合格日」規則（<see cref="ResolveEligibleDays"/>）：**只排除已被使用者
/// 明確標成結案類的日子**（不論該列 CaseId 是否屬於較早、已結案的舊案件——結案就是結案，
/// 不因為案件重開而復活）。未標記、標記但未結案（含孤兒的舊案件殘留列）一律視為合格、
/// 可被目前的案件狀態覆蓋。
/// </summary>
public class IssueCaseCoordinator
{
    private static readonly NLog.Logger Log = NLog.LogManager.GetCurrentClassLogger();

    private readonly IIssueCaseStore _cases;
    private readonly IIssueHandlingStore _issueHandlings;
    private readonly IRecordHandlingStore _handlingLog;
    private readonly IAnalysisRecordQuery _records;
    private readonly IHostStore _hosts;
    private readonly IIssueOwnerStore _issueProfiles;

    public PrtgCaseEvidence? CapturePrtgEvidence(string hostName, DateTime day, string issueKey)
    {
        var signature = IssueSignatureKey.TryParseFull(issueKey);
        if (signature == null || signature.Value.LogName != PrtgFindingMapper.PrtgLogName) return null;
        var host = _hosts.FindByName(hostName);
        if (host == null) return null;
        var record = _records.GetOne([new HostKey { HostId = host.HostId, HostName = hostName }], day);
        var issue = record?.TopIssues.FirstOrDefault(i => IssueSignatureKey.For(i) == issueKey);
        if (issue == null) return null;
        var text = issue.SampleMessages.FirstOrDefault() ?? issue.KnownIssue ?? "";
        var quality = PrtgFindingMapper.TryGetRuleCode(issue.Source, out var code) && PrtgRuleCatalog.IsValueTrend(code)
            ? "value-trend-v1"
            : "state-change-v1";
        return new(day.Date, issue.EventKey, quality, text.Length <= 1000 ? text : text[..1000]);
    }

    public IssueCaseCoordinator(
        IIssueCaseStore cases,
        IIssueHandlingStore issueHandlings,
        IRecordHandlingStore handlingLog,
        IAnalysisRecordQuery records,
        IHostStore hosts,
        IIssueOwnerStore issueProfiles)
    {
        _cases = cases;
        _issueHandlings = issueHandlings;
        _handlingLog = handlingLog;
        _records = records;
        _hosts = hosts;
        _issueProfiles = issueProfiles;
    }

    /// <summary>
    /// 狀態同步（§0.4-B）：Applied=false 代表該問題目前沒有進行中案件，呼叫端（IssueHandlingCommandService.
    /// ApplyIssueStatus）應維持既有的「只寫觸發日」行為不變。Applied=true 時**這裡取得觸發日
    /// 寫入的完整主導權**——呼叫端不應該再自己寫 IssueHandling／歷程，包含觸發日本身：
    /// 觸發日與其餘合格日一起走同一份 <see cref="ResolveEligibleDays"/>，只是動作名稱不同
    /// （觸發日記「標記問題／清除問題標記」，其餘合格日記「案件同步」）——這樣使用者在
    /// 畫面上看到的仍是自己按下的那個動作，其餘天數才標「案件同步」的連動語意。
    ///
    /// clearing（調回未處理）時**不缺列清除**，一律落盤明確 open（既有 IssueHandlingStatuses.Open
    /// 的設計理由同構：缺列語意會讓下一次批次掛接把它自動蓋回 in_progress，操作等於沒發生）。
    ///
    /// 標成結案類時案件本身同步結案（ClosedAt=occurredAt）——之後同問題再出現即為全新的
    /// 未處理問題，不會被這個已結案的案件靜默吃掉（下次經 WorkOrderCoordinator 指派會開一個新案件）。
    /// </summary>
    public CaseSyncResult SyncStatus(
        string hostName, string issueKey, string issueLabel, DateTime triggerDate,
        string status, string? note, DateTime? dueDate, bool clearing,
        long? actorId, string actorAccount, DateTime occurredAt)
    {
        var openCase = _cases.GetOpen(hostName, issueKey);
        if (openCase == null) return new CaseSyncResult(Applied: false, SyncedDayCount: 0, CaseClosed: false);
        FinishPendingUndo(new[] { openCase });

        var host = _hosts.FindByName(hostName)
                   ?? throw new WorkOrderRuleException($"找不到主機「{hostName}」。");

        var effectiveStatus = clearing ? IssueHandlingStatuses.Open : status;
        var effectiveNote = clearing ? null : note;
        // DueDate 只在 InProgress／Observing 才有意義（後者是「觀察至」，docs/archive/FEEDBACK-8-PLAN.md #4）。
        // 案件目前就是處理中、又標處理中且沒帶日期＝保留案件原有的期限（回覆不清掉期限，P-1；與 WorkOrderCoordinator.ApplyStatus 同一條規則，兩邊要一起改）；
        // 目前是觀察中（存的是「觀察至」）切回處理中沒帶日期＝沒有期限，不沿用觀察至；
        // 觀察中語意不變，沒帶就是沒有
        var effectiveDueDate = effectiveStatus is IssueHandlingStatuses.InProgress or IssueHandlingStatuses.Observing
            ? (effectiveStatus == IssueHandlingStatuses.InProgress
                ? dueDate ?? (openCase.Status == IssueHandlingStatuses.InProgress ? openCase.DueDate : null)
                : dueDate)
            : null;

        var eligibleDays = ResolveEligibleDays(host, hostName, issueKey);
        if (!eligibleDays.Contains(triggerDate.Date)) eligibleDays.Add(triggerDate.Date);

        var toSave = new List<IssueHandling>(eligibleDays.Count);
        foreach (var date in eligibleDays)
        {
            var isTrigger = date.Date == triggerDate.Date;

            toSave.Add(new IssueHandling
            {
                HostName = hostName, Date = date, IssueKey = issueKey, Status = effectiveStatus,
                Note = effectiveNote, DueDate = effectiveDueDate, CaseId = openCase.CaseId,
                ActorId = actorId, ActorAccount = actorAccount, UpdatedAt = occurredAt
            });

            var action = isTrigger
                ? (clearing ? HandlingActions.IssueStatusCleared : HandlingActions.IssueStatus)
                : HandlingActions.CaseSync;

            _handlingLog.AppendLog(new RecordHandlingLog
            {
                HostName = hostName, Date = date, Status = effectiveStatus, IssueKey = issueKey, IssueLabel = issueLabel,
                Note = IssueHandlingStatuses.ComposeLogNote(effectiveStatus, effectiveNote, effectiveDueDate),
                ActorId = actorId, ActorAccount = actorAccount,
                Action = action, CreatedAt = occurredAt
            });
        }
        _issueHandlings.SaveMany(toSave);

        var closing = !clearing && IssueHandlingStatuses.IsClosed(status);

        openCase.ApplyStatus(effectiveStatus, occurredAt);
        openCase.Note = effectiveNote;
        openCase.DueDate = effectiveDueDate;
        openCase.UpdatedAt = occurredAt;
        if (closing) openCase.ClosedAt = occurredAt;
        _cases.Save(openCase);

        // SyncedDayCount 不含觸發日本身——呼叫端（HandlingService）用這個數字組「已同步案件涵蓋的
        // N 天」提示，使用者剛剛標記的那一天不該算進「連動」的天數裡，否則單一問題、無案件回溯
        // 涵蓋的最簡單情境也會顯示「已同步 1 天」，看起來像多做了什麼事
        var syncedOtherDays = eligibleDays.Count(d => d.Date != triggerDate.Date);
        return new CaseSyncResult(Applied: true, SyncedDayCount: syncedOtherDays, CaseClosed: closing);
    }

    /// <summary>
    /// 批次逐日掛接（§0.4-C，回饋十九輪批次F 擴充機房結論自動套用，回饋二十一輪擴充問題負責人自動建案）：
    /// console 排程每天寫入新的 DailyAnalysisRecord 後呼叫，依優先序把當日 TopIssues 掛上狀態：
    ///   1. 該日該問題已有標記時不覆蓋（防禦性，理論上不會發生，或已掛過——內建冪等）。
    ///   2. 有進行中案件（既有行為）：掛進案件狀態，記 <see cref="HandlingActions.CaseAttach"/>。
    ///   3. 沒有進行中案件，但問題檔案（<see cref="IssueProfile"/>）有機房結論且
    ///      <see cref="IssueProfile.AutoApply"/>＝true：自動套用該結論，記
    ///      <see cref="HandlingActions.FleetApply"/>——這正是機房結論存在的主要情境
    ///      （多數問題從沒建過案件，不會走到分支 2）。
    /// 其餘問題回傳在 <see cref="CaseAttachResult.Unassigned"/>，由呼叫端交給夜間派工（NightlyDispatch：
    /// 負責人規則、續掛、自動派工皆走交辦單）。
    /// 只掛進行中案件／有 AutoApply 結論的問題（已結案案件見 <see cref="SyncStatus"/> 的重現語意），
    /// 失敗由呼叫端決定是否吞掉（不擋分析主流程）。
    /// </summary>
    public CaseAttachResult AttachNewDay(string hostName, DateTime date, IReadOnlyCollection<LogIssueSignature> issues, DateTime occurredAt)
    {
        if (issues.Count == 0) return new CaseAttachResult(0, Array.Empty<LogIssueSignature>());

        var openCases = _cases.GetOpenForHost(hostName);
        var casesByIssueKey = openCases
            .GroupBy(c => c.IssueKey, IssueSignatureKeyComparer.Instance)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(c => c.UpdatedAt)
                    .ThenBy(c => c.IssueKey, StringComparer.Ordinal)
                    .ThenBy(c => c.CaseId, StringComparer.Ordinal)
                    .First(),
                IssueSignatureKeyComparer.Instance);

        var existingForDay = _issueHandlings.GetForDay(hostName, date)
            .GroupBy(h => h.IssueKey, IssueSignatureKeyComparer.Instance)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(h => h.UpdatedAt)
                    .ThenBy(h => h.IssueKey, StringComparer.Ordinal)
                    .First(),
                IssueSignatureKeyComparer.Instance);

        // fleet 結論索引：批次每天呼叫一次，profiles 整份 blob 讀本來就輕（一次性載入，
        // 不是逐問題查）。負責人派工改由交辦單派工（NightlyDispatch）處理，這裡只收 AutoApply 結論
        var profilesByKey = _issueProfiles.GetAll()
            .Where(p => p.AutoApply && p.ConclusionStatus != null)
            .GroupBy(p => IssueProfile.KeyOf(p.SourceName, p.EventId))
            .ToDictionary(g => g.Key, g => g.First());

        var toSave = new List<IssueHandling>();
        var casesToSave = new List<IssueCase>();
        var logsToAppend = new List<RecordHandlingLog>();   // 歷程累積後一次寫（內容與順序同逐筆寫入）
        foreach (var issue in issues)
        {
            var key = IssueSignatureKey.For(issue);
            if (existingForDay.ContainsKey(key)) continue;   // 已有標記（防禦性）或已掛過（冪等）→ 不覆蓋

            if (casesByIssueKey.TryGetValue(key, out var openCase))
            {
                if (openCase.PrtgEvidence == null && issue.LogName == PrtgFindingMapper.PrtgLogName)
                {
                    openCase.PrtgEvidence = CapturePrtgEvidence(hostName, date, key);
                    if (openCase.PrtgEvidence != null) casesToSave.Add(openCase);
                }
                toSave.Add(new IssueHandling
                {
                    HostName = hostName, Date = date, IssueKey = key, Status = openCase.Status,
                    Note = openCase.Note, DueDate = openCase.DueDate, CaseId = openCase.CaseId,
                    ActorId = null, ActorAccount = string.Empty, UpdatedAt = occurredAt
                });

                logsToAppend.Add(new RecordHandlingLog
                {
                    HostName = hostName, Date = date, Status = openCase.Status, IssueKey = key, IssueLabel = openCase.IssueLabel,
                    Note = IssueHandlingStatuses.ComposeLogNote(openCase.Status, openCase.Note, openCase.DueDate),
                    ActorId = null, ActorAccount = string.Empty,
                    Action = HandlingActions.CaseAttach, CreatedAt = occurredAt
                });

                if (date.Date > openCase.LastLinkedDate.Date)
                {
                    openCase.LastLinkedDate = date.Date;
                    openCase.UpdatedAt = occurredAt;
                    // **累積後一次寫**（體檢 S4／docs/archive/SCALE-ISSUE-FIRST-PLAN.md P3）：
                    // 原本在迴圈內逐案 Save，2000 台每晚約 4000 次寫入——blob 時代那是
                    // 4000 次整份讀改寫，且與 Web 端的標記操作搶同一把鎖
                    casesToSave.Add(openCase);
                }
                existingForDay[key] = toSave[^1];
                continue;
            }

            if (!profilesByKey.TryGetValue(IssueProfile.KeyOf(issue.Source, issue.EventId), out var profile)) continue;

            if (profile.AutoApply && profile.ConclusionStatus != null)
            {
                var note = $"〔機房結論〕{profile.ConclusionNote}";
                toSave.Add(new IssueHandling
                {
                    HostName = hostName, Date = date, IssueKey = key, Status = profile.ConclusionStatus!,
                    Note = note, DueDate = null, CaseId = null,
                    ActorId = null, ActorAccount = string.Empty, UpdatedAt = occurredAt
                });

                logsToAppend.Add(new RecordHandlingLog
                {
                    HostName = hostName, Date = date, Status = profile.ConclusionStatus!, IssueKey = key,
                    IssueLabel = issue.SourceEventLabel, Note = note,
                    ActorId = null, ActorAccount = string.Empty,
                    Action = HandlingActions.FleetApply, CreatedAt = occurredAt
                });
                existingForDay[key] = toSave[^1];
            }
        }

        if (logsToAppend.Count > 0) _handlingLog.AppendLogs(logsToAppend);
        _issueHandlings.SaveMany(toSave);
        _cases.SaveMany(ReloadCasesForAttach(casesToSave, occurredAt));

        // 仍沒有當日列、也沒有進行中案件的問題交給派工（依問題鍵去重、保持輸入順序）
        var unassigned = new List<LogIssueSignature>();
        var seen = new HashSet<string>(IssueSignatureKeyComparer.Instance);
        foreach (var issue in issues)
        {
            var key = IssueSignatureKey.For(issue);
            if (!seen.Add(key) || existingForDay.ContainsKey(key) || casesByIssueKey.ContainsKey(key)) continue;
            unassigned.Add(issue);
        }

        return new CaseAttachResult(toSave.Count, unassigned);
    }

    /// <summary>
    /// 夜間掛接存檔前的重讀（同 <see cref="ApplyPendingCaseDays"/> 的手法）：開頭讀到的案件快照可能已過時
    /// （處理人在窗口內結案或回覆），整列覆寫會把 ClosedAt 寫回 null。這裡對每個案件重讀最新物件，
    /// 只把 LastLinkedDate 與 PrtgEvidence 套上去；重讀時已結案（或已不存在）的案件跳過、不再掛新日。
    /// </summary>
    private List<IssueCase> ReloadCasesForAttach(List<IssueCase> snapshots, DateTime occurredAt)
    {
        var result = new List<IssueCase>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var snapshot in snapshots)
        {
            if (!seen.Add(snapshot.CaseId)) continue;
            var fresh = _cases.Get(snapshot.CaseId);
            if (fresh == null || fresh.ClosedAt != null || IssueHandlingStatuses.IsClosed(fresh.Status)) continue;

            var changed = false;
            if (snapshot.LastLinkedDate.Date > fresh.LastLinkedDate.Date)
            {
                fresh.LastLinkedDate = snapshot.LastLinkedDate.Date;
                changed = true;
            }
            if (fresh.PrtgEvidence == null && snapshot.PrtgEvidence != null)
            {
                fresh.PrtgEvidence = snapshot.PrtgEvidence;
                changed = true;
            }
            if (!changed) continue;
            fresh.UpdatedAt = occurredAt;
            result.Add(fresh);
        }
        return result;
    }

    /// <summary>
    /// 合格日：主機全部留存歷史中含此問題簽章的風險日（<see cref="FindCandidateDays"/>），
    /// 扣掉已被使用者明確標成結案類的日子——結案就是結案，不論該列的 CaseId 是否屬於
    /// 更早、已經結案的舊案件（同問題重現後開新案件不該讓舊案件的結案紀錄復活）。
    /// 未標記、標記但未結案（含孤兒殘留列）一律視為合格，可被目前案件狀態覆蓋。
    /// </summary>
    private List<DateTime> ResolveEligibleDays(WebHost host, string hostName, string issueKey)
    {
        var candidates = FindCandidateDays(host, issueKey);
        if (candidates.Count == 0) return candidates;

        var existingByDate = _issueHandlings
            .GetMany(new[] { hostName }, candidates.Min(), candidates.Max())
            .Where(h => IssueSignatureKeyComparer.Instance.Equals(h.IssueKey, issueKey))
            .GroupBy(h => h.Date.Date)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(h => h.UpdatedAt)
                    .ThenBy(h => h.IssueKey, StringComparer.Ordinal)
                    .First());

        return candidates
            .Where(d => IsOverwritable(existingByDate.GetValueOrDefault(d)))
            .ToList();
    }

    /// <summary>
    /// 合格判定的唯一一份：該日此鍵沒有列，或有列但不是結案類——單案件方法（<see cref="ResolveEligibleDays"/>）
    /// 與批次逐日寫入（<see cref="SubmitCaseDays"/>／<see cref="ApplyPendingCaseDays"/>）共用。
    /// </summary>
    private static bool IsOverwritable(IssueHandling? existing) =>
        existing == null || !IssueHandlingStatuses.IsClosed(existing.Status);

    /// <summary>該主機（含已併入它的墓碑列別名展開）全部留存歷史中，TopIssues 含此問題簽章的風險日</summary>
    // 口徑：走 lf_top_issues 事實表，詳情已清除（PruneDetails 只清 ContentJson、事實表列保留）的日子也算候選日——
    // 與依問題視角／儀表板／待辦的 SQL 聚合同一口徑，案件標記才不會比畫面上看到的風險日少幾天。
    private List<DateTime> FindCandidateDays(WebHost host, string issueKey)
    {
        var hostKeys = HostIdentityResolver.Expand(_hosts.GetAll(), host.HostId);

        return _records.IssueDaysFor(hostKeys, new[] { issueKey })
            .Select(h => h.Date)
            .Distinct()
            .ToList();
    }

    // ── 批次逐日寫入（交辦單底層）─────────────────────────────────────────────

    /// <summary>就地寫入的逐日列數門檻（暫定）：超過就改存意圖交給背景服務分批寫</summary>
    public const int CaseDayInlineRowLimit = 5000;

    /// <summary>逐日列 GetMany 的主機名分批大小（避免 IN 清單過長）</summary>
    private const int CaseDayHostBatchSize = 500;

    /// <summary>取消模式 GetByCases 的案件 id 分批大小</summary>
    private const int CaseDayCaseIdBatchSize = 500;

    /// <summary>逐日列 SaveMany 的每批列數</summary>
    private const int CaseDaySaveBatchSize = 5000;

    /// <summary>
    /// 一次把多個案件的狀態展開到各自的合格日（各模式見 <see cref="CaseDayModes"/>）。
    /// 預估列數 ≤ <paramref name="inlineRowLimit"/> 當場寫完；否則只把意圖存在案件上，由背景
    /// （<see cref="ApplyPendingCaseDays"/>）分批寫。兩條路都會把傳入的案件物件原樣存回。
    /// 冪等：既有列內容與目標相同且 UpdatedAt 等於 OccurredAt 的日子不寫列、不記歷程、不計列數。
    /// </summary>
    public CaseDaySubmitResult SubmitCaseDays(IReadOnlyList<IssueCase> cases, CaseDayIntent intent, int inlineRowLimit)
    {
        if (cases.Count == 0) return new CaseDaySubmitResult(Inline: true, Rows: 0, PendingCases: 0);
        FinishPendingUndo(cases);

        var plans = PlanCaseDays(cases.Select(c => (c, intent)).ToList());
        var rows = plans.Sum(p => p.Rows.Count);

        if (rows <= inlineRowLimit)
        {
            WritePlans(plans);
            foreach (var plan in plans)
            {
                ApplyLinkedDates(plan.Case, plan);
                plan.Case.DaySyncPending = false;
                plan.Case.DaySyncIntent = null;
            }
            _cases.SaveMany(cases);
            return new CaseDaySubmitResult(Inline: true, Rows: rows, PendingCases: 0);
        }

        foreach (var issueCase in cases)
        {
            issueCase.DaySyncPending = true;
            issueCase.DaySyncIntent = intent;
        }
        _cases.SaveMany(cases);
        return new CaseDaySubmitResult(Inline: false, Rows: rows, PendingCases: cases.Count);
    }

    /// <summary>
    /// 案件上還有沒寫完的撤回結案時，先把它寫完再接新的動作。其他模式的意圖可以被新意圖直接取代（都只寫沒有結論的日子），
    /// 撤回不行：只有它會改掉舊結案留下的結案列，被取代掉那些日子就停在結案、案件卻是進行中。
    /// </summary>
    private void FinishPendingUndo(IReadOnlyList<IssueCase> cases)
    {
        var pending = cases
            .Where(c => c.DaySyncPending && c.DaySyncIntent?.Mode == CaseDayModes.UndoClose)
            .ToList();
        if (pending.Count == 0) return;

        WritePlans(PlanCaseDays(pending.Select(c => (c, c.DaySyncIntent!)).ToList()));
        foreach (var issueCase in pending)
        {
            issueCase.DaySyncPending = false;
            issueCase.DaySyncIntent = null;
        }
    }

    /// <summary>
    /// 回傳這批案件中「指派時沒有任何可寫入逐日列」的案件（只讀、不寫）：用 <see cref="PlanCaseDays"/> 以指派模式、
    /// 不帶觸發日試算，合格日（候選日扣掉已結案類，<see cref="IsOverwritable"/>）為零的就是——
    /// 照建的話會得到「處理中、卻沒有任何逐日列」的案件。判定不複製合格日規則，直接取計畫結果。
    /// 傳入的案件只需要主機名稱與問題鍵。
    /// 只有「有候選日、但全是結案類」才算：完全沒有留存歷史的成員（候選日為零）維持原行為照常建案，
    /// 它不是「被人結案」，而是沒有可展開的歷史（出現點一律來自歷史，正式路徑不會遇到）。
    /// </summary>
    public List<IssueCase> CasesWithoutWritableDays(IReadOnlyList<IssueCase> cases)
    {
        if (cases.Count == 0) return new List<IssueCase>();

        var intent = new CaseDayIntent { Mode = CaseDayModes.Assign, Status = IssueHandlingStatuses.InProgress, TriggerDate = null };
        return PlanCaseDays(cases.Select(c => (c, intent)).ToList())
            .Where(p => p.LinkedMin == null && p.CandidateDayCount > 0)
            .Select(p => p.Case)
            .ToList();
    }

    /// <summary>
    /// 背景一批：取待同步案件，依各自的意圖寫入（同一批合併查詢），寫完以「意圖未變更才清」清旗標。
    /// 指派模式要推進的 First/LastLinkedDate 以 store 讀新值後只改這兩欄再存——批次開頭讀到的
    /// 物件可能已經過時，整列覆寫會蓋掉使用者期間做的變更。回傳本批處理的案件數。
    /// </summary>
    public int ApplyPendingCaseDays(int take)
    {
        var pending = _cases.GetDaySyncPending(take);
        if (pending.Count == 0) return 0;

        var work = new List<(IssueCase Case, CaseDayIntent Intent)>();
        foreach (var issueCase in pending)
        {
            if (issueCase.DaySyncIntent != null)
            {
                work.Add((issueCase, issueCase.DaySyncIntent));
                continue;
            }

            // 髒列：旗標在但沒有意圖，無從寫起——清旗標免得每一批都撿到它
            Log.Warn("[案件逐日同步] 案件 {CaseId}（{Host}）待同步旗標為真但沒有意圖，清除旗標、不寫入",
                issueCase.CaseId, issueCase.HostName);
            var fresh = _cases.Get(issueCase.CaseId);
            if (fresh != null && fresh.DaySyncPending && fresh.DaySyncIntent == null)
            {
                fresh.DaySyncPending = false;
                _cases.Save(fresh);
            }
        }

        var plans = PlanCaseDays(work);
        WritePlans(plans);

        foreach (var plan in plans)
        {
            if (plan.LinkedMin != null)
            {
                var fresh = _cases.Get(plan.Case.CaseId);
                if (fresh != null && ApplyLinkedDates(fresh, plan)) _cases.Save(fresh);
            }
            _cases.ClearDaySyncPendingIfUnchanged(plan.Case.CaseId, plan.Intent);
        }

        return pending.Count;
    }

    /// <summary>單一案件的展開結果：要寫的逐日列與歷程（已排除冪等跳過的日子）</summary>
    private sealed class CaseDayPlan
    {
        public required IssueCase Case { get; init; }
        public required CaseDayIntent Intent { get; init; }
        public List<IssueHandling> Rows { get; } = new();
        public List<RecordHandlingLog> Logs { get; } = new();

        /// <summary>指派模式的合格日範圍（含冪等跳過的日子）；null＝不推進案件的關聯日期</summary>
        public DateTime? LinkedMin { get; set; }
        public DateTime? LinkedMax { get; set; }

        /// <summary>候選日（留存歷史中含此簽章的風險日，扣除已結案前）的天數；0＝沒有任何歷史可展開</summary>
        public int CandidateDayCount { get; set; }
    }

    /// <summary>
    /// 批次算出每個案件的目標列。查詢次數與案件數無關：主機清單讀一次、候選日一次
    /// <see cref="IAnalysisRecordQuery.IssueDaysFor"/>、既有逐日列依主機名分批 GetMany。
    /// </summary>
    private List<CaseDayPlan> PlanCaseDays(IReadOnlyList<(IssueCase Case, CaseDayIntent Intent)> work)
    {
        var plans = new List<CaseDayPlan>(work.Count);
        if (work.Count == 0) return plans;

        var allHosts = _hosts.GetAll();
        var aliasIndex = new HostAliasIndex(allHosts);
        var hostsByName = new Dictionary<string, WebHost>(StringComparer.OrdinalIgnoreCase);
        foreach (var host in allHosts) hostsByName.TryAdd(host.HostName, host);

        // 候選日（取消模式不查）：全部案件主機的別名合併成一次查詢，命中再依別名 id 歸回案件主機
        var hostKeys = new Dictionary<long, HostKey>();
        var ownerIdsByAliasId = new Dictionary<long, HashSet<long>>();
        var issueKeys = new HashSet<string>(IssueSignatureKeyComparer.Instance);
        foreach (var (issueCase, intent) in work)
        {
            if (intent.Mode == CaseDayModes.Cancel) continue;
            issueKeys.Add(issueCase.IssueKey);
            if (!hostsByName.TryGetValue(issueCase.HostName, out var host)) continue;
            foreach (var alias in aliasIndex.Aliases(host.HostId))
            {
                hostKeys.TryAdd(alias.HostId, alias);
                if (!ownerIdsByAliasId.TryGetValue(alias.HostId, out var owners))
                    ownerIdsByAliasId[alias.HostId] = owners = new HashSet<long>();
                owners.Add(host.HostId);
            }
        }

        // （案件主機 id, 問題鍵）→ 候選日。host_id=0 的舊列無法歸回特定主機，批次路徑不採用
        var candidatesByOwner = new Dictionary<(long HostId, string IssueKey), HashSet<DateTime>>(HostIssueIdKeyComparer.Instance);
        if (hostKeys.Count > 0 && issueKeys.Count > 0)
        {
            foreach (var hit in _records.IssueDaysFor(hostKeys.Values.ToList(), issueKeys.ToList()))
            {
                if (!ownerIdsByAliasId.TryGetValue(hit.HostId, out var owners)) continue;
                foreach (var ownerId in owners)
                {
                    if (!candidatesByOwner.TryGetValue((ownerId, hit.IssueKey), out var days))
                        candidatesByOwner[(ownerId, hit.IssueKey)] = days = new HashSet<DateTime>();
                    days.Add(hit.Date.Date);
                }
            }
        }

        // 每個案件的候選日（指派／同步含觸發日；取消不查候選日）
        var candidateDays = new List<List<DateTime>>(work.Count);
        DateTime? from = null, to = null;
        void Widen(DateTime d)
        {
            if (from == null || d < from) from = d;
            if (to == null || d > to) to = d;
        }
        foreach (var (issueCase, intent) in work)
        {
            var days = new List<DateTime>();
            if (intent.Mode != CaseDayModes.Cancel)
            {
                if (hostsByName.TryGetValue(issueCase.HostName, out var host)
                    && candidatesByOwner.TryGetValue((host.HostId, issueCase.IssueKey), out var found))
                    days.AddRange(found);
                if (intent.TriggerDate != null) Widen(intent.TriggerDate.Value.Date);
                foreach (var d in days) Widen(d);
            }
            candidateDays.Add(days);
        }

        // 取消與撤回模式改的是本案件自己寫的列：依案件 id 精確查——觸發日可能落在 First/LastLinkedDate 範圍外
        // （SyncStatus 會寫觸發日但不推進關聯日期），用日期範圍查會漏
        var ownedByCaseId = new Dictionary<string, List<IssueHandling>>(StringComparer.Ordinal);
        var ownedIds = work.Where(w => w.Intent.Mode is CaseDayModes.Cancel or CaseDayModes.UndoClose)
            .Select(w => w.Case.CaseId).Distinct(StringComparer.Ordinal).ToList();
        foreach (var batch in ownedIds.Chunk(CaseDayCaseIdBatchSize))
        {
            foreach (var row in _issueHandlings.GetByCases(batch))
            {
                if (!ownedByCaseId.TryGetValue(row.CaseId!, out var owned))
                    ownedByCaseId[row.CaseId!] = owned = new List<IssueHandling>();
                owned.Add(row);
            }
        }

        // 既有逐日列：主機名分批，記憶體依（主機, 鍵）→ 日 配對
        var existing = new Dictionary<(string HostName, string IssueKey), Dictionary<DateTime, IssueHandling>>(ExistingKeyComparer.Instance);
        if (from != null)
        {
            var names = work.Where(w => w.Intent.Mode != CaseDayModes.Cancel)
                .Select(w => w.Case.HostName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var batch in names.Chunk(CaseDayHostBatchSize))
            {
                foreach (var row in _issueHandlings.GetMany(batch, from.Value, to!.Value))
                {
                    if (!existing.TryGetValue((row.HostName, row.IssueKey), out var byDate))
                        existing[(row.HostName, row.IssueKey)] = byDate = new Dictionary<DateTime, IssueHandling>();
                    byDate[row.Date.Date] = row;
                }
            }
        }

        for (var i = 0; i < work.Count; i++)
        {
            var (issueCase, intent) = work[i];
            var existingByDate = intent.Mode == CaseDayModes.Cancel
                ? OwnedByDate(ownedByCaseId.GetValueOrDefault(issueCase.CaseId), issueCase)
                : existing.GetValueOrDefault((issueCase.HostName, issueCase.IssueKey)) ?? new Dictionary<DateTime, IssueHandling>();
            // 撤回：那一次結案由本案件寫的結案列。結案後手動改過的日子不在內——改過的列不再帶案件編號、時間也不同
            var undoneByDate = intent.Mode == CaseDayModes.UndoClose
                ? OwnedByDate(ownedByCaseId.GetValueOrDefault(issueCase.CaseId), issueCase)
                    .Where(e => e.Value.UpdatedAt == intent.UndoneClosedAt && !IsOverwritable(e.Value))
                    .ToDictionary(e => e.Key, e => e.Value)
                : new Dictionary<DateTime, IssueHandling>();
            IssueHandling? Existing(DateTime d) => undoneByDate.GetValueOrDefault(d.Date) ?? existingByDate.GetValueOrDefault(d.Date);

            var plan = new CaseDayPlan { Case = issueCase, Intent = intent, CandidateDayCount = candidateDays[i].Count };
            plans.Add(plan);

            List<DateTime> days;
            if (intent.Mode == CaseDayModes.Cancel)
            {
                days = existingByDate
                    .Where(e => e.Value.CaseId == issueCase.CaseId && IsOverwritable(e.Value))
                    .Select(e => e.Key)
                    .ToList();
            }
            else
            {
                // 撤回也要接上沒有結論的日子（結案後手動清掉或改成未結案的、撤回寫到一半的）：
                // 案件回到進行中就擁有這些日子，留著不接會有案件沒有任何逐日列、或同一問題各日狀態對不起來
                days = candidateDays[i].Where(d => IsOverwritable(Existing(d))).Union(undoneByDate.Keys).ToList();
                if (intent.TriggerDate != null && !days.Contains(intent.TriggerDate.Value.Date))
                    days.Add(intent.TriggerDate.Value.Date);
            }
            days.Sort();

            if (intent.Mode == CaseDayModes.Assign && days.Count > 0)
            {
                plan.LinkedMin = days[0];
                plan.LinkedMax = days[^1];
            }

            foreach (var date in days)
            {
                var current = Existing(date);
                var target = TargetRow(issueCase, intent, date, current);
                if (current != null
                    && current.Status == target.Status && current.Note == target.Note
                    && current.DueDate == target.DueDate && current.CaseId == target.CaseId
                    && current.UpdatedAt == intent.OccurredAt)
                    continue;

                plan.Rows.Add(target);
                plan.Logs.Add(new RecordHandlingLog
                {
                    HostName = issueCase.HostName, Date = date, Status = target.Status,
                    IssueKey = issueCase.IssueKey, IssueLabel = issueCase.IssueLabel,
                    Note = LogNote(intent, target),
                    ActorId = intent.ActorId, ActorAccount = intent.ActorAccount,
                    Action = LogAction(issueCase, intent, date),
                    CreatedAt = intent.OccurredAt
                });
            }
        }

        return plans;
    }

    /// <summary>取消與撤回模式：案件擁有的列（限本案件主機與問題鍵）依日期索引</summary>
    private static Dictionary<DateTime, IssueHandling> OwnedByDate(List<IssueHandling>? owned, IssueCase issueCase)
    {
        var byDate = new Dictionary<DateTime, IssueHandling>();
        if (owned == null) return byDate;
        foreach (var row in owned)
        {
            if (!string.Equals(row.HostName, issueCase.HostName, StringComparison.OrdinalIgnoreCase)
                || !IssueSignatureKeyComparer.Instance.Equals(row.IssueKey, issueCase.IssueKey)) continue;

            if (!byDate.TryGetValue(row.Date.Date, out var current)
                || row.UpdatedAt > current.UpdatedAt
                || (row.UpdatedAt == current.UpdatedAt
                    && string.CompareOrdinal(row.IssueKey, current.IssueKey) < 0))
                byDate[row.Date.Date] = row;
        }
        return byDate;
    }

    private static IssueHandling TargetRow(IssueCase issueCase, CaseDayIntent intent, DateTime date, IssueHandling? current)
    {
        var row = new IssueHandling
        {
            HostName = issueCase.HostName, Date = date, IssueKey = issueCase.IssueKey,
            CaseId = issueCase.CaseId,
            ActorId = intent.ActorId, ActorAccount = intent.ActorAccount, UpdatedAt = intent.OccurredAt
        };

        switch (intent.Mode)
        {
            case CaseDayModes.Assign:
            case CaseDayModes.UndoClose:
                row.Status = intent.Status;
                row.Note = intent.Note;
                row.DueDate = intent.DueDate;
                break;
            case CaseDayModes.Sync:
                row.Status = intent.Clearing ? IssueHandlingStatuses.Open : intent.Status;
                row.Note = intent.Clearing ? null : intent.Note;
                // 同 SyncStatus：DueDate 只在 InProgress／Observing 才有意義
                row.DueDate = row.Status is IssueHandlingStatuses.InProgress or IssueHandlingStatuses.Observing
                    ? intent.DueDate : null;
                break;
            case CaseDayModes.Cancel:
                row.Status = IssueHandlingStatuses.Open;
                row.Note = null;
                row.DueDate = null;
                // 取消只調回 open，列的出處保留原值（合格日本來就限定 CaseId＝本案件）
                row.CaseId = current!.CaseId;
                break;
            default:
                throw new InvalidOperationException($"不支援的逐日同步模式「{intent.Mode}」。");
        }
        return row;
    }

    private static string? LogNote(CaseDayIntent intent, IssueHandling target) => intent.Mode switch
    {
        CaseDayModes.Sync => IssueHandlingStatuses.ComposeLogNote(target.Status, target.Note, target.DueDate),
        CaseDayModes.UndoClose => intent.DueDate is { } due ? $"新期限 {due:yyyy-MM-dd}" : null,
        _ => intent.Note
    };

    private static string LogAction(IssueCase issueCase, CaseDayIntent intent, DateTime date)
    {
        switch (intent.Mode)
        {
            case CaseDayModes.Assign:
                var assignDay = (intent.TriggerDate ?? issueCase.LastLinkedDate).Date;
                return date == assignDay ? HandlingActions.CaseAssign : HandlingActions.CaseSync;
            case CaseDayModes.Sync:
                if (intent.TriggerDate != null && date == intent.TriggerDate.Value.Date)
                    return intent.Clearing ? HandlingActions.IssueStatusCleared : HandlingActions.IssueStatus;
                return HandlingActions.CaseSync;
            case CaseDayModes.UndoClose:
                return HandlingActions.CaseCloseUndone;
            default:
                return HandlingActions.IssueStatusCleared;
        }
    }

    private void WritePlans(List<CaseDayPlan> plans)
    {
        var rows = plans.SelectMany(p => p.Rows).ToList();
        foreach (var batch in rows.Chunk(CaseDaySaveBatchSize)) _issueHandlings.SaveMany(batch);
        _handlingLog.AppendLogs(plans.SelectMany(p => p.Logs).ToList());
    }

    /// <summary>指派模式推進案件的 First/LastLinkedDate（原值與合格日取最小／最大），回傳是否有變</summary>
    private static bool ApplyLinkedDates(IssueCase issueCase, CaseDayPlan plan)
    {
        if (plan.LinkedMin == null || plan.LinkedMax == null) return false;
        var first = plan.LinkedMin.Value < issueCase.FirstLinkedDate ? plan.LinkedMin.Value : issueCase.FirstLinkedDate;
        var last = plan.LinkedMax.Value > issueCase.LastLinkedDate ? plan.LinkedMax.Value : issueCase.LastLinkedDate;
        if (first == issueCase.FirstLinkedDate && last == issueCase.LastLinkedDate) return false;
        issueCase.FirstLinkedDate = first;
        issueCase.LastLinkedDate = last;
        return true;
    }

    /// <summary>既有逐日列的配對鍵：主機名不分大小寫（同 store 的 host_name_key 語意），問題鍵 Ordinal</summary>
    private sealed class ExistingKeyComparer : IEqualityComparer<(string HostName, string IssueKey)>
    {
        public static readonly ExistingKeyComparer Instance = new();

        public bool Equals((string HostName, string IssueKey) x, (string HostName, string IssueKey) y) =>
            StringComparer.OrdinalIgnoreCase.Equals(x.HostName, y.HostName)
            && IssueSignatureKeyComparer.Instance.Equals(x.IssueKey, y.IssueKey);

        public int GetHashCode((string HostName, string IssueKey) key) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(key.HostName),
                IssueSignatureKeyComparer.Instance.GetHashCode(key.IssueKey));
    }

    private sealed class HostIssueIdKeyComparer : IEqualityComparer<(long HostId, string IssueKey)>
    {
        public static readonly HostIssueIdKeyComparer Instance = new();

        public bool Equals((long HostId, string IssueKey) x, (long HostId, string IssueKey) y) =>
            x.HostId == y.HostId && IssueSignatureKeyComparer.Instance.Equals(x.IssueKey, y.IssueKey);

        public int GetHashCode((long HostId, string IssueKey) key) =>
            HashCode.Combine(key.HostId, IssueSignatureKeyComparer.Instance.GetHashCode(key.IssueKey));
    }
}
