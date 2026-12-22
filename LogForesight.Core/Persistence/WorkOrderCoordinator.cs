using Microsoft.EntityFrameworkCore;
using NLog;

namespace LogForesight.Core.Persistence;

/// <summary>
/// 交辦單的唯一寫入入口：建單、追加、改派、拆單、取消、代為結案、回覆、撤回結案、結案推導。
/// Web API 只做授權、解析與稽核，所有「動到交辦單」的操作都呼叫這裡。
///
/// 已確認的事實（不要寫出相反的邏輯）：
///   - 案件重開只有一條路徑：處理人當天撤回自己最近一次結案（<see cref="UndoClose"/>），單已結案時一併重開。
///     其他地方不得把 <see cref="IssueCase.ClosedAt"/> 清回 null（<see cref="IssueCaseCoordinator.SyncStatus"/> 只作用於進行中案件）。
///   - <see cref="IWorkOrderStore.Save"/> 是整列覆寫＋UpdatedAt 併發檢查：一律 Get 讀新值→改→Save，
///     衝突時重讀重做一次，再衝突就讓例外往上拋（<see cref="UpdateOrder"/>）。
///   - 案件 store 的 Save 只在 WorkOrderId 非 null 時寫該欄：連結只會換單、不會清成 null。
///   - 整併完成前可能有 WorkOrderId == null 的進行中案件：一律當「無單」處理。
///   - 詳情頁逐筆標記走 <see cref="IssueCaseCoordinator.SyncStatus"/>，只由呼叫端以 <see cref="TouchReply"/>
///     推進回覆時間，不推導結案；成員因此全結案的單由 <see cref="SweepClosures"/>（背景掃描）補結案。
///   - 授權（回覆只准該單處理人本人）不在這裡，由 Web 層負責。
/// </summary>
public class WorkOrderCoordinator
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    /// <summary>取單成員的分頁大小（暫定）</summary>
    private const int MemberPageSize = 500;

    private const string ReassignLogNote = "變更交辦處理人";

    /// <summary>夜間派工略過原因：交辦單在派工途中已結案（取消、代為結案、移入他單）</summary>
    public const string SkipOrderClosedMidrun = "order_closed_midrun";

    /// <summary>夜間派工略過原因：（主機,問題）在決策後已被別人建了進行中案件，不重複建案</summary>
    public const string SkipOpenCaseExists = "open_case_exists";

    /// <summary>夜間派工計數：交辦單在派工途中已改派，成員依單目前的處理人掛入</summary>
    public const string HandlerChangedMidrun = "handler_changed_midrun";

    /// <summary>
    /// 行程內互斥：Web 操作與夜間派工在同一行程、都經過本類別。會改變單狀態（結案）或處理人的公開方法，
    /// 以及夜間寫成員，「讀單狀態→寫入」整段在鎖內，避免夜間把成員掛進剛被取消／結案的單或以舊處理人寫入。
    /// Monitor 可重入（Reply 內呼叫 RecomputeClosure 不會自鎖）。
    /// </summary>
    private static readonly object OrderMutationLock = new();

    private readonly IWorkOrderStore _orders;
    private readonly IIssueCaseStore _cases;
    private readonly IIssueHandlingStore _issueHandlings;
    private readonly IssueCaseCoordinator _caseCoordinator;
    private readonly IRecordHandlingStore _handlingLog;
    private readonly IHostStore _hosts;
    private readonly int _caseDayInlineRowLimit;

    public WorkOrderCoordinator(
        IWorkOrderStore orders,
        IIssueCaseStore cases,
        IIssueHandlingStore issueHandlings,
        IssueCaseCoordinator caseCoordinator,
        IRecordHandlingStore handlingLog,
        IHostStore hosts)
    {
        _orders = orders;
        _cases = cases;
        _issueHandlings = issueHandlings;
        _caseCoordinator = caseCoordinator;
        _handlingLog = handlingLog;
        _hosts = hosts;
        _caseDayInlineRowLimit = IssueCaseCoordinator.CaseDayInlineRowLimit;
    }

    /// <summary>Internal-only seam for tiny producer/consumer contract fixtures; production callers use the fixed public default.</summary>
    internal WorkOrderCoordinator(
        IWorkOrderStore orders,
        IIssueCaseStore cases,
        IIssueHandlingStore issueHandlings,
        IssueCaseCoordinator caseCoordinator,
        IRecordHandlingStore handlingLog,
        IHostStore hosts,
        int caseDayInlineRowLimit)
        : this(orders, cases, issueHandlings, caseCoordinator, handlingLog, hosts)
    {
        if (caseDayInlineRowLimit < 0 || caseDayInlineRowLimit >= IssueCaseCoordinator.CaseDayInlineRowLimit)
            throw new ArgumentOutOfRangeException(nameof(caseDayInlineRowLimit));
        _caseDayInlineRowLimit = caseDayInlineRowLimit;
    }

    // ── 建單／追加 ───────────────────────────────────────────────────────────

    /// <summary>
    /// 建單（2.1）：同處理人同問題已有進行中單時不新建、改為併入（範圍聯集、續掛取 OR、備註與期限不覆蓋）。
    /// 兩人同時建同一張單撞部分唯一索引時，重查後改走併入（只重試一次）。
    /// 新建的單在成員處理失敗且零成員時自動以 cancelled 關閉，再重拋。
    /// </summary>
    public WorkOrderMemberOutcome Create(WorkOrderCreateRequest req)
    {
        lock (OrderMutationLock) return CreateLocked(req);
    }

    private WorkOrderMemberOutcome CreateLocked(WorkOrderCreateRequest req)
    {
        if (req.Members.Count == 0)
            throw new WorkOrderRuleException("交辦單至少要有一個成員。");

        var actor = req.Actor;

        // 有效成員（新案件＋改連＋改派）為零時不建單、不併入、不寫事件：全被略過的指派
        // 若照建，會留下零成員的進行中空單。預判與寫入共用同一份分類（ClassifyMembers）
        var preview = ClassifyMembers(req.Members, req.Source, req.EventId, req.HandlerId, null, req.ReassignConflicts);
        if (preview.EffectiveCount == 0)
        {
            ValidateMembers(req.Members, req.Source, req.EventId, "（未建立）");
            return new WorkOrderMemberOutcome
            {
                WorkOrderId = 0, CreatedOrder = false, SkippedConflicts = preview.Skipped, SkippedOverlong = preview.Overlong,
                SkippedClosed = preview.Closed,
                DaySync = new CaseDaySubmitResult(Inline: true, Rows: 0, PendingCases: 0)
            };
        }

        var draft = new WorkOrder
        {
            SourceName = req.Source, EventId = req.EventId, IssueLabel = req.IssueLabel,
            HandlerId = req.HandlerId, Origin = req.Origin,
            ScopeKind = req.ScopeKind, ScopeGroupIds = req.ScopeGroupIds.ToList(), AutoAttach = req.AutoAttach,
            Note = req.Note, DueDate = req.DueDate,
            CreatedById = actor.ActorId, CreatedByAccount = actor.ActorAccount, CreatedAt = actor.OccurredAt,
            LastAppendedAt = actor.OccurredAt
        };
        var (order, created) = InsertOrAdopt(draft);

        WorkOrderMemberOutcome outcome;
        HashSet<long> sourceOrders;
        try
        {
            (outcome, sourceOrders) = MembersInto(order, req.Members, req.ReassignConflicts, actor);
        }
        catch when (created && CountOf(order.WorkOrderId).Total == 0)
        {
            UpdateOrder(order.WorkOrderId, o =>
            {
                o.ClosedAt = actor.OccurredAt;
                o.ClosedReason = WorkOrderCloseReasons.Cancelled;
                return true;
            });
            AppendEvent(order.WorkOrderId, WorkOrderEventActions.Cancelled, actor, 0, "建單失敗自動關閉");
            throw;
        }

        var added = outcome.NewCases + outcome.LinkedExisting + outcome.Reassigned;
        if (created)
        {
            AppendEvent(order.WorkOrderId, WorkOrderEventActions.Created, actor, added, null);
        }
        else if (added > 0)
        {
            // 併入但沒有東西進來（成員早已在這張單上）：不寫 merged_in、不動範圍與 LastAppendedAt
            UpdateOrder(order.WorkOrderId, o =>
            {
                MergeScope(o, req.ScopeKind, req.ScopeGroupIds, req.AutoAttach);
                o.LastAppendedAt = actor.OccurredAt;
                return true;
            });
            AppendEvent(order.WorkOrderId, WorkOrderEventActions.MergedIn, actor, added, null);
        }

        outcome.CreatedOrder = created;
        RecomputeSources(sourceOrders, order.WorkOrderId, actor.OccurredAt);
        return outcome;
    }

    /// <summary>追加成員（2.2）：單不存在或已結案擲 InvalidOperationException</summary>
    public WorkOrderMemberOutcome Append(long workOrderId, List<WorkOrderMember> members, bool reassignConflicts, WorkOrderActor actor)
    {
        lock (OrderMutationLock) return AppendLocked(workOrderId, members, reassignConflicts, actor);
    }

    private WorkOrderMemberOutcome AppendLocked(long workOrderId, List<WorkOrderMember> members, bool reassignConflicts, WorkOrderActor actor)
    {
        var order = GetActive(workOrderId);

        var (outcome, sourceOrders) = MembersInto(order, members, reassignConflicts, actor);
        var added = outcome.NewCases + outcome.LinkedExisting + outcome.Reassigned;
        if (added > 0)
        {
            // 零有效成員（全被略過或早已在單上）：沒有追加任何東西，不寫事件、不推進 LastAppendedAt
            UpdateOrder(workOrderId, o =>
            {
                o.LastAppendedAt = actor.OccurredAt;
                return true;
            });
            AppendEvent(workOrderId, WorkOrderEventActions.Appended, actor, added, null);
        }

        RecomputeSources(sourceOrders, workOrderId, actor.OccurredAt);
        return outcome;
    }

    /// <summary>成員改連／改派走後的原單逐一重算結案（本單自己不算）</summary>
    private void RecomputeSources(HashSet<long> sourceOrders, long selfId, DateTime occurredAt)
    {
        foreach (var id in sourceOrders.Where(id => id != selfId).OrderBy(id => id))
            RecomputeClosure(id, occurredAt);
    }

    /// <summary>
    /// 成員處理的唯一一份（建單與追加共用）：一次 GetOpenMany 取既有進行中案件配對，
    /// 新案件一次 SubmitCaseDays（指派模式，它會存案件），改連／改派的既有案件一次 SaveMany。
    /// </summary>
    private (WorkOrderMemberOutcome Outcome, HashSet<long> SourceOrders) MembersInto(WorkOrder order, List<WorkOrderMember> members, bool reassignConflicts, WorkOrderActor actor)
    {
        if (order.SourceName == null || order.EventId == null)
            throw new WorkOrderRuleException($"交辦單 {order.WorkOrderId} 不是單一問題單，不能以問題成員追加。");

        var source = order.SourceName;
        var eventId = order.EventId.Value;

        ValidateMembers(members, source, eventId, order.WorkOrderId.ToString());
        var plan = ClassifyMembers(members, source, eventId, order.HandlerId, order.WorkOrderId, reassignConflicts);

        var outcome = new WorkOrderMemberOutcome
        {
            WorkOrderId = order.WorkOrderId, SkippedConflicts = plan.Skipped, SkippedOverlong = plan.Overlong,
            SkippedClosed = plan.Closed
        };
        var sourceOrders = new HashSet<long>();

        var newCases = new List<IssueCase>(plan.New.Count);
        // 要求重開的成員：觸發日要寫成處理中（即使該日已結案），依觸發日分組各送一次逐日同步
        var reopenDays = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        foreach (var member in plan.New)
        {
            var day = member.TriggerDate.Date;
            var caseId = Guid.NewGuid().ToString("n");
            if (member.Reopen) reopenDays[caseId] = day;
            newCases.Add(new IssueCase
            {
                CaseId = caseId,
                HostName = member.HostName, IssueKey = member.IssueKey, IssueLabel = member.IssueLabel,
                PrtgEvidence = _caseCoordinator.CapturePrtgEvidence(member.HostName, day, member.IssueKey),
                Status = IssueHandlingStatuses.InProgress, HandlerId = order.HandlerId,
                Note = order.Note, DueDate = order.DueDate,
                FirstLinkedDate = day, LastLinkedDate = day,
                CreatedAt = actor.OccurredAt, CreatedByAccount = actor.ActorAccount, UpdatedAt = actor.OccurredAt,
                WorkOrderId = order.WorkOrderId
            });
        }

        var relinked = plan.Relink;
        foreach (var existing in relinked)
        {
            if (existing.WorkOrderId != null) sourceOrders.Add(existing.WorkOrderId.Value);
            existing.WorkOrderId = order.WorkOrderId;
            existing.UpdatedAt = actor.OccurredAt;
        }

        var reassigned = plan.Reassign;
        foreach (var existing in reassigned)
        {
            if (existing.WorkOrderId != null) sourceOrders.Add(existing.WorkOrderId.Value);
        }

        CaseDayIntent AssignIntent(DateTime? triggerDate) => new()
        {
            Mode = CaseDayModes.Assign, Status = IssueHandlingStatuses.InProgress,
            Note = order.Note, DueDate = order.DueDate,
            ActorId = actor.ActorId, ActorAccount = actor.ActorAccount, OccurredAt = actor.OccurredAt,
            TriggerDate = triggerDate
        };

        // 一般成員一次送出（與重開前相同）；重開成員依觸發日分組，各送一次
        var normalCases = newCases.Where(c => !reopenDays.ContainsKey(c.CaseId)).ToList();
        var daySync = _caseCoordinator.SubmitCaseDays(normalCases, AssignIntent(null), _caseDayInlineRowLimit);
        foreach (var group in newCases.Where(c => reopenDays.ContainsKey(c.CaseId))
                     .GroupBy(c => reopenDays[c.CaseId]).OrderBy(g => g.Key))
        {
            var part = _caseCoordinator.SubmitCaseDays(group.ToList(), AssignIntent(group.Key), _caseDayInlineRowLimit);
            daySync = new CaseDaySubmitResult(daySync.Inline && part.Inline, daySync.Rows + part.Rows, daySync.PendingCases + part.PendingCases);
        }
        outcome.DaySync = daySync;

        // 改連不動逐日列（狀態沒變），只存案件
        if (relinked.Count > 0) _cases.SaveMany(relinked);
        ReassignCases(reassigned, order.HandlerId, order.WorkOrderId, actor);

        outcome.NewCases = newCases.Count;
        outcome.LinkedExisting = relinked.Count;
        outcome.Reassigned = reassigned.Count;
        return (outcome, sourceOrders);
    }

    /// <summary>成員驗證：主機存在、簽章與單的問題相符（orderLabel 只用於訊息）</summary>
    private void ValidateMembers(List<WorkOrderMember> members, string source, int eventId, string orderLabel)
    {
        // 主機驗證一次取整份主機表：逐成員 FindByName 會讓查詢次數隨成員數線性增長
        var knownHosts = _hosts.GetAll().Select(h => h.HostName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var member in members)
        {
            if (!knownHosts.Contains(member.HostName))
                throw new WorkOrderRuleException($"找不到主機「{member.HostName}」。");

            var parsed = IssueSignatureKey.TryParseSignature(member.IssueKey);
            if (parsed == null || parsed.Value.EventId != eventId
                || !SourceKeyComparer.Instance.Equals(parsed.Value.Source, source))
                throw new WorkOrderRuleException(
                    $"成員「{member.HostName}」的問題簽章與交辦單 {orderLabel} 的問題不符。");
        }
    }

    /// <summary>成員分類的結果：只讀不寫（案件物件尚未被修改）</summary>
    private sealed record MemberPlan(
        List<WorkOrderMember> New, List<IssueCase> Relink, List<IssueCase> Reassign, List<WorkOrderConflict> Skipped,
        List<WorkOrderOverlongMember> Overlong, List<WorkOrderClosedMember> Closed)
    {
        public int EffectiveCount => New.Count + Relink.Count + Reassign.Count;
    }

    /// <summary>
    /// 成員分類的唯一一份（建單前的預判與寫入共用）：一次 GetOpenMany 取既有進行中案件配對。
    /// 無進行中案件＝新案件；同處理人＝改連（已在 workOrderId 這張單上的不算）；
    /// 他人且 reassignConflicts＝改派；他人未要求改派＝略過。workOrderId 為 null＝尚未有單。
    /// 新案件中沒有任何可寫入逐日列（候選日全是結案類）、又沒要求重開（<see cref="WorkOrderMember.Reopen"/>）的，
    /// 歸入「已結案」略過、不計入有效成員——任何呼叫端都不會因此建出沒有逐日列的案件。
    /// </summary>
    private MemberPlan ClassifyMembers(List<WorkOrderMember> members, string source, int eventId, long handlerId, long? workOrderId, bool reassignConflicts)
    {
        var existingByKey = new Dictionary<(string HostName, string IssueKey), IssueCase>(MemberKeyComparer.Instance);
        foreach (var openCase in _cases.GetOpenMany(members.Select(m => m.HostName).Distinct(StringComparer.OrdinalIgnoreCase).ToList(), source, eventId))
            existingByKey.TryAdd((openCase.HostName, openCase.IssueKey), openCase);

        var plan = new MemberPlan(new List<WorkOrderMember>(), new List<IssueCase>(), new List<IssueCase>(), new List<WorkOrderConflict>(),
            new List<WorkOrderOverlongMember>(), new List<WorkOrderClosedMember>());
        var newMembers = new List<WorkOrderMember>();
        var seen = new HashSet<(string HostName, string IssueKey)>(MemberKeyComparer.Instance);

        foreach (var member in members)
        {
            if (!seen.Add((member.HostName, member.IssueKey))) continue;

            // 問題鍵超過欄位上限：案件與逐日處理列的 store 都會拒寫（截斷會撞鍵），在分類就排除，
            // 才不會替沒有落庫的案件寫處理紀錄、也不會把它算進成員數與事件
            if (IssueKeyLimit.Exceeds(member.IssueKey, out var maxLength))
            {
                Log.Warn("[交辦] 問題鍵超過 {Max} 字（{Len}），不建立案件：{Host} {Key}",
                    maxLength, member.IssueKey.Length, member.HostName, member.IssueKey[..Math.Min(80, member.IssueKey.Length)]);
                plan.Overlong.Add(new WorkOrderOverlongMember
                {
                    HostName = member.HostName, IssueLabel = member.IssueLabel,
                    KeyLength = member.IssueKey.Length, MaxLength = maxLength
                });
                continue;
            }

            if (!existingByKey.TryGetValue((member.HostName, member.IssueKey), out var existing))
            {
                newMembers.Add(member);
                continue;
            }

            if (existing.HandlerId == handlerId)
            {
                if (workOrderId != null && existing.WorkOrderId == workOrderId) continue;
                plan.Relink.Add(existing);
                continue;
            }

            if (!reassignConflicts)
            {
                plan.Skipped.Add(new WorkOrderConflict
                {
                    HostName = existing.HostName, IssueKey = existing.IssueKey, HandlerId = existing.HandlerId
                });
                continue;
            }

            plan.Reassign.Add(existing);
        }

        // 新成員的逐日列預判：只對沒要求重開的成員試算（重開成員的觸發日一定會寫），一次批次試算
        var probes = newMembers
            .Where(m => !m.Reopen)
            .Select(m => new IssueCase { CaseId = string.Empty, HostName = m.HostName, IssueKey = m.IssueKey })
            .ToList();
        var closed = new HashSet<(string HostName, string IssueKey)>(MemberKeyComparer.Instance);
        foreach (var dead in _caseCoordinator.CasesWithoutWritableDays(probes))
            closed.Add((dead.HostName, dead.IssueKey));
        foreach (var member in newMembers)
        {
            if (!member.Reopen && closed.Contains((member.HostName, member.IssueKey)))
                plan.Closed.Add(new WorkOrderClosedMember { HostName = member.HostName, IssueKey = member.IssueKey });
            else
                plan.New.Add(member);
        }

        return plan;
    }

    /// <summary>
    /// 一批（主機, 問題鍵）中「指派時沒有任何可寫入逐日列」的鍵（只讀、批次一次）：與建單前預判（<see cref="ClassifyMembers"/>）
    /// 同一份判定（<see cref="IssueCaseCoordinator.CasesWithoutWritableDays"/>）——期間內每個出現日都是結案類才在集合內。
    /// 人工交辦預覽與待派試跑用它確認「已結案」與建案時的略過一致，不另寫第二份合格日判定。
    /// </summary>
    public HashSet<(string HostName, string IssueKey)> KeysWithoutWritableDays(IEnumerable<(string HostName, string IssueKey)> keys)
    {
        var result = new HashSet<(string HostName, string IssueKey)>(MemberKeyComparer.Instance);
        var probes = keys
            .Distinct(MemberKeyComparer.Instance)
            .Select(k => new IssueCase { CaseId = string.Empty, HostName = k.HostName, IssueKey = k.IssueKey })
            .ToList();
        foreach (var dead in _caseCoordinator.CasesWithoutWritableDays(probes))
            result.Add((dead.HostName, dead.IssueKey));
        return result;
    }

    /// <summary>
    /// 指派預覽（只讀）：與建單前預判、實際寫入共用 <see cref="ClassifyMembers"/>，
    /// 不要求改派（reassignConflicts＝false）時：無進行中案件＝新案件、同處理人＝改連、他人進行中＝衝突。
    /// 不鎖、不寫任何資料。
    /// </summary>
    public WorkOrderMemberPreview PreviewMembers(List<WorkOrderMember> members, string source, int eventId, long handlerId)
    {
        var plan = ClassifyMembers(members, source, eventId, handlerId, null, false);
        return new WorkOrderMemberPreview(plan.New.Count, plan.Relink.Count, plan.Skipped, plan.Closed);
    }

    // ── 改派／拆單 ───────────────────────────────────────────────────────────

    /// <summary>
    /// 整張單改派（2.4）：新處理人對同問題已有進行中單時，成員併入該單、原單以 moved 結案；
    /// 否則成員與單一起換處理人。已結案成員不動。
    /// </summary>
    public WorkOrderMoveResult Reassign(long workOrderId, long newHandlerId, WorkOrderActor actor)
    {
        lock (OrderMutationLock) return ReassignLocked(workOrderId, newHandlerId, actor);
    }

    private WorkOrderMoveResult ReassignLocked(long workOrderId, long newHandlerId, WorkOrderActor actor)
    {
        var order = GetActive(workOrderId);
        var previous = order.HandlerId;
        if (newHandlerId == previous)
            return new WorkOrderMoveResult { TargetWorkOrderId = workOrderId, PreviousHandlerId = previous };

        var members = ActiveMembers(workOrderId);
        var target = order.SourceName != null && order.EventId != null
            ? _orders.GetActiveFor(newHandlerId, order.SourceName, order.EventId.Value)
            : null;

        if (target != null && target.WorkOrderId != workOrderId)
        {
            ReassignCases(members, newHandlerId, target.WorkOrderId, actor);

            UpdateOrder(workOrderId, o =>
            {
                // 併入既有單、原單結案：原處理人開的是原單，唯讀存取記在原單
                o.PreviousHandlerId = previous;
                o.ClosedAt = actor.OccurredAt;
                o.ClosedReason = WorkOrderCloseReasons.Moved;
                return true;
            });
            AppendEvent(workOrderId, WorkOrderEventActions.Reassigned, actor, -members.Count, $"移入單號 {target.WorkOrderId}");

            UpdateOrder(target.WorkOrderId, o =>
            {
                MergeScope(o, order.ScopeKind, order.ScopeGroupIds, order.AutoAttach);
                o.LastAppendedAt = actor.OccurredAt;
                return true;
            });
            AppendEvent(target.WorkOrderId, WorkOrderEventActions.MergedIn, actor, members.Count, null);

            return new WorkOrderMoveResult
            {
                TargetWorkOrderId = target.WorkOrderId, MergedIntoExisting = true,
                MovedCases = members.Count, PreviousHandlerId = previous
            };
        }

        ReassignCases(members, newHandlerId, workOrderId, actor);
        UpdateOrder(workOrderId, o =>
        {
            // 先記下舊處理人再換人（只記最近一位，再次改派時覆寫）
            o.PreviousHandlerId = o.HandlerId;
            o.HandlerId = newHandlerId;
            return true;
        });
        AppendEvent(workOrderId, WorkOrderEventActions.Reassigned, actor, 0, $"{previous}→{newHandlerId}");

        return new WorkOrderMoveResult
        {
            TargetWorkOrderId = workOrderId, MergedIntoExisting = false,
            MovedCases = members.Count, PreviousHandlerId = previous
        };
    }

    /// <summary>
    /// 拆單（2.5）：選中的進行中成員改派給新處理人，併入其同問題進行中單（沒有就新建）。
    /// 任一選中案件不屬於本單或已結案→整筆不做。
    /// </summary>
    public WorkOrderMoveResult Split(long workOrderId, IReadOnlyCollection<string> caseIds, long newHandlerId, WorkOrderActor actor)
    {
        lock (OrderMutationLock) return SplitLocked(workOrderId, caseIds, newHandlerId, actor);
    }

    private WorkOrderMoveResult SplitLocked(long workOrderId, IReadOnlyCollection<string> caseIds, long newHandlerId, WorkOrderActor actor)
    {
        if (caseIds.Count == 0)
            throw new WorkOrderRuleException("拆單至少要選一個案件。");

        var order = GetActive(workOrderId);
        if (newHandlerId == order.HandlerId)
            throw new WorkOrderRuleException("拆單的新處理人與目前處理人相同。");

        var selected = SelectMembers(workOrderId, caseIds);

        var (target, created) = InsertOrAdopt(new WorkOrder
        {
            SourceName = order.SourceName, EventId = order.EventId, IssueLabel = order.IssueLabel,
            HandlerId = newHandlerId, Origin = order.Origin,
            ScopeKind = WorkOrderScopes.Hosts, ScopeGroupIds = new List<long>(), AutoAttach = false,
            Note = order.Note, DueDate = order.DueDate,
            CreatedById = actor.ActorId, CreatedByAccount = actor.ActorAccount, CreatedAt = actor.OccurredAt,
            LastAppendedAt = actor.OccurredAt
        });
        if (created)
        {
            AppendEvent(target.WorkOrderId, WorkOrderEventActions.Created, actor, 0, null);
        }
        else
        {
            UpdateOrder(target.WorkOrderId, o =>
            {
                o.LastAppendedAt = actor.OccurredAt;
                return true;
            });
        }

        ReassignCases(selected, newHandlerId, target.WorkOrderId, actor);
        AppendEvent(workOrderId, WorkOrderEventActions.SplitOut, actor, -selected.Count, null);
        AppendEvent(target.WorkOrderId, WorkOrderEventActions.SplitIn, actor, selected.Count, null);
        RecomputeClosure(workOrderId, actor.OccurredAt);

        return new WorkOrderMoveResult
        {
            TargetWorkOrderId = target.WorkOrderId, MergedIntoExisting = !created,
            MovedCases = selected.Count, PreviousHandlerId = order.HandlerId
        };
    }

    /// <summary>
    /// 批次改派的唯一一份（改派、拆單、成員改派共用）：
    /// 只改處理人（與所屬單），逐日列不動，在 LastLinkedDate 那天記一筆 CaseReassign 歷程。
    /// 案件一次 SaveMany，不逐案讀取（逐案 GetOpen 會讓查詢次數隨案件數線性增長）。
    /// </summary>
    private void ReassignCases(IReadOnlyList<IssueCase> cases, long newHandlerId, long workOrderId, WorkOrderActor actor)
    {
        if (cases.Count == 0) return;
        var previousHandlers = cases.ToDictionary(c => c.CaseId, c => c.HandlerId);

        foreach (var issueCase in cases)
        {
            issueCase.HandlerId = newHandlerId;
            issueCase.WorkOrderId = workOrderId;
            issueCase.UpdatedAt = actor.OccurredAt;
        }
        _cases.SaveMany(cases);

        foreach (var issueCase in cases)
        {
            _handlingLog.AppendLog(new RecordHandlingLog
            {
                HostName = issueCase.HostName, Date = issueCase.LastLinkedDate, Status = issueCase.Status,
                IssueKey = issueCase.IssueKey, IssueLabel = issueCase.IssueLabel, Note = ReassignLogNote,
                CaseId = issueCase.CaseId, PreviousHandlerId = previousHandlers[issueCase.CaseId], HandlerId = newHandlerId,
                ActorId = actor.ActorId, ActorAccount = actor.ActorAccount,
                Action = HandlingActions.CaseReassign, CreatedAt = actor.OccurredAt
            });
        }
    }

    // ── 夜間派工 ─────────────────────────────────────────────────────────────

    /// <summary>
    /// 夜間派工建單：決策必須是 CreateFor。一律 Hosts＋不續掛——之後同問題的新主機由派工的
    /// 「該人此問題已有進行中單→掛入」接上，不靠範圍續掛（自動派工的處理人不一定看得到全部主機）。
    /// 撞部分唯一索引時採用既有單、不寫 created；成員數由 <see cref="RecordNightlyAppended"/> 記。
    /// </summary>
    public (WorkOrder Order, bool Created) EnsureNightlyOrder(DispatchDecision decision, LogIssueSignature issue, DateTime occurredAt)
    {
        lock (OrderMutationLock) return EnsureNightlyOrderLocked(decision, issue, occurredAt);
    }

    private (WorkOrder Order, bool Created) EnsureNightlyOrderLocked(DispatchDecision decision, LogIssueSignature issue, DateTime occurredAt)
    {
        if (decision.Kind != DispatchDecisionKind.CreateFor)
            throw new ArgumentException("夜間建單的決策必須是 CreateFor。", nameof(decision));

        var (order, created) = InsertOrAdopt(new WorkOrder
        {
            SourceName = issue.Source, EventId = issue.EventId, IssueLabel = issue.SourceEventLabel,
            HandlerId = decision.HandlerId!.Value, Origin = decision.Origin!,
            ScopeKind = WorkOrderScopes.Hosts, ScopeGroupIds = new List<long>(), AutoAttach = false,
            // 預設期限（P-1）：依該問題嚴重度自建立日起算（高 3 天、中 7 天、低不帶），常數來源 DefaultDueDays；
            // 只影響這次建的單，既有單不回填
            Note = NightlyNoteOf(decision.Origin!), DueDate = DefaultDueDays.DueDateFor(issue.Severity, occurredAt),
            CreatedById = null, CreatedByAccount = AuditActions.SystemAccount, CreatedAt = occurredAt,
            LastAppendedAt = occurredAt
        });
        if (created)
            AppendEvent(order.WorkOrderId, WorkOrderEventActions.Created, NightlyActor(occurredAt), 0, null);
        return (order, created);
    }

    /// <summary>
    /// 夜間派工寫成員：每個成員建一件進行中案件與當日一列（只掛當日，不回溯歷史——不走
    /// <see cref="IssueCaseCoordinator.SubmitCaseDays"/>），歷程動作依決策步驟。案件、逐日列各一次 SaveMany。
    ///
    /// 派工脈絡是開跑時的快照，途中管理者可能取消／代為結案／改派。鎖內先一次查出目前進行中的單再逐一判斷：
    ///   - 單已不在進行中（結案、取消、移入他單）→ 該成員不寫入（回傳 null，呼叫端計 <see cref="SkipOrderClosedMidrun"/>）。
    ///     不必另外補救：問題沒被寫成案件，下一次夜間派工會把它當成未指派的問題重新評估。
    ///   - 單的處理人與成員記錄的不同（途中改派）→ 照寫入該單，但以單目前的處理人為準
    ///     （回傳新處理人，呼叫端計 <see cref="HandlerChangedMidrun"/>）。
    /// 回傳與 members 等長：每個成員實際寫入的處理人，null＝未寫入。
    ///
    /// 另回報「（主機,問題）已有進行中案件而略過」的成員索引。
    /// 鎖內建案前重查該主機的進行中案件，決策之後才被別人（Web 路徑）建出的案件不再重複插入。
    /// </summary>
    public NightlyWriteOutcome WriteNightlyMembersDetailed(
        WebHost host, DateTime date,
        IReadOnlyList<(LogIssueSignature Issue, long WorkOrderId, long HandlerId, string Step)> members,
        DateTime occurredAt)
    {
        lock (OrderMutationLock) return WriteNightlyMembersLocked(host, date, members, occurredAt);
    }

    private NightlyWriteOutcome WriteNightlyMembersLocked(
        WebHost host, DateTime date,
        IReadOnlyList<(LogIssueSignature Issue, long WorkOrderId, long HandlerId, string Step)> members,
        DateTime occurredAt)
    {
        var written = new List<long?>(members.Count);
        var existingOpen = new HashSet<int>();
        if (members.Count == 0) return new NightlyWriteOutcome(written, existingOpen);

        var openKeys = new HashSet<string>(
            _cases.GetOpenForHost(host.HostName).Select(c => c.IssueKey), IssueSignatureKeyComparer.Instance);

        // 只重讀本批成員涉及的單（一個主機日通常只有個位數張）：每個主機日都讀全部進行中的單，
        // 在數千台×數百張進行中單的站台上是整晚重複的全表讀
        var activeOrders = members.Select(m => m.WorkOrderId).Distinct()
            .Select(id => _orders.Get(id))
            .Where(o => o != null && o.ClosedAt == null)
            .ToDictionary(o => o!.WorkOrderId, o => o!);

        var day = date.Date;
        var cases = new List<IssueCase>(members.Count);
        var rows = new List<IssueHandling>(members.Count);
        var logs = new List<RecordHandlingLog>(members.Count);
        var index = -1;
        foreach (var (issue, workOrderId, _, step) in members)
        {
            index++;
            if (!activeOrders.TryGetValue(workOrderId, out var activeOrder))
            {
                written.Add(null);
                continue;
            }
            var handlerId = activeOrder.HandlerId;

            var key = IssueSignatureKey.For(issue);
            // 超長的鍵 store 會拒寫：不建案件也不寫逐日列與處理紀錄（回報為未寫入，與無有效單同一個出口）
            if (IssueKeyLimit.Exceeds(key, out var keyMax))
            {
                Log.Warn("[交辦] 夜間派工的問題鍵超過 {Max} 字（{Len}），不建立案件：{Host} {Date:yyyy-MM-dd}",
                    keyMax, key.Length, host.HostName, day);
                written.Add(null);
                continue;
            }
            // 同批重複的鍵也算：第一件建出後第二件不可再插第二件進行中案件
            if (!openKeys.Add(key))
            {
                written.Add(null);
                existingOpen.Add(index);
                continue;
            }
            written.Add(handlerId);
            var note = NightlyNoteOf(step);
            var caseId = Guid.NewGuid().ToString("n");
            // 期限（P-1）：所屬單的期限還沒過就沿用；單沒有期限（上線前建的舊單）或已早於續掛當天，
            // 改依這個成員的嚴重度自續掛當天起算預設期限（新成員不出生即逾期）。既有案件不回填，所以舊成員期限不變
            var dueDate = DefaultDueDays.MemberDueDate(activeOrder.DueDate, issue.Severity, occurredAt);

            cases.Add(new IssueCase
            {
                CaseId = caseId, HostName = host.HostName, IssueKey = key, IssueLabel = issue.SourceEventLabel,
                PrtgEvidence = _caseCoordinator.CapturePrtgEvidence(host.HostName, day, key),
                Status = IssueHandlingStatuses.InProgress, HandlerId = handlerId, Note = note, DueDate = dueDate,
                FirstLinkedDate = day, LastLinkedDate = day,
                CreatedAt = occurredAt, UpdatedAt = occurredAt, CreatedByAccount = string.Empty,
                WorkOrderId = workOrderId
            });
            rows.Add(new IssueHandling
            {
                HostName = host.HostName, Date = day, IssueKey = key, Status = IssueHandlingStatuses.InProgress,
                Note = note, DueDate = dueDate, CaseId = caseId,
                ActorId = null, ActorAccount = string.Empty, UpdatedAt = occurredAt
            });
            logs.Add(new RecordHandlingLog
            {
                HostName = host.HostName, Date = day, Status = IssueHandlingStatuses.InProgress, IssueKey = key,
                IssueLabel = issue.SourceEventLabel, Note = note,
                ActorId = null, ActorAccount = string.Empty,
                Action = NightlyActionOf(step), CreatedAt = occurredAt
            });
        }

        if (cases.Count > 0)
        {
            _cases.SaveMany(cases);
            _issueHandlings.SaveMany(rows);
            _handlingLog.AppendLogs(logs);
        }
        return new NightlyWriteOutcome(written, existingOpen);
    }

    /// <summary>夜間派工一趟結束：對本趟有新增成員的單記一筆 appended 並推進 LastAppendedAt</summary>
    public void RecordNightlyAppended(long workOrderId, int memberDelta, DateTime occurredAt)
    {
        AppendEvent(workOrderId, WorkOrderEventActions.Appended, NightlyActor(occurredAt), memberDelta, "夜間派工");
        UpdateOrder(workOrderId, o =>
        {
            o.LastAppendedAt = occurredAt;
            return true;
        });
    }

    /// <summary>
    /// 夜間派工一趟結束：本趟有「先前判定不處理、已滿 30 天」而放行重新派工的成員時，在該單歷程記一筆系統事件
    /// （同一張單同一趟合併成一筆，成員數記在 MemberDelta）。
    /// </summary>
    public void RecordDismissalReleased(long workOrderId, int hosts, DateTime occurredAt) =>
        AppendEvent(workOrderId, WorkOrderEventActions.DismissalReleased, NightlyActor(occurredAt), hosts,
            $"{hosts} 件先前判定不處理已滿 {DismissalRelease.Days} 天，重新派工");

    /// <summary>夜間派工一趟結束：寫入（或清除）續掛停止標示；只寫標示欄位，不動單的其他欄位與併發權杖</summary>
    public void RecordContinuationStops(IReadOnlyCollection<ContinuationStopUpdate> updates)
    {
        if (updates.Count == 0) return;
        _orders.SetContinuationStops(updates);
    }

    private static WorkOrderActor NightlyActor(DateTime occurredAt) =>
        new() { ActorId = null, ActorAccount = AuditActions.SystemAccount, OccurredAt = occurredAt };

    /// <summary>夜間派工系統說明的唯一一份（建單備註、案件與逐日列備註共用）</summary>
    internal static string NightlyNoteOf(string step) => step switch
    {
        WorkOrderOrigins.OwnerRule => "系統依問題檔案自動派送",
        WorkOrderOrigins.AutoDispatch => "系統自動派工",
        WorkOrderDispatcher.StepAttach => "系統依交辦單續掛",
        _ => throw new ArgumentException($"不支援的夜間派工步驟「{step}」。", nameof(step))
    };

    /// <summary>夜間派工歷程動作的唯一一份</summary>
    private static string NightlyActionOf(string step) => step switch
    {
        WorkOrderOrigins.OwnerRule => HandlingActions.OwnerAutoAssign,
        WorkOrderOrigins.AutoDispatch => HandlingActions.AutoDispatch,
        WorkOrderDispatcher.StepAttach => HandlingActions.WorkOrderAttach,
        _ => throw new ArgumentException($"不支援的夜間派工步驟「{step}」。", nameof(step))
    };

    // ── 取消／代為結案／回覆 ─────────────────────────────────────────────────

    /// <summary>取消（2.6）：進行中成員標取消並結案，逐日列只把本案件擁有、未結案的日子調回 open</summary>
    public WorkOrderCloseResult Cancel(long workOrderId, string reason, WorkOrderActor actor)
    {
        lock (OrderMutationLock) return CancelLocked(workOrderId, reason, actor);
    }

    private WorkOrderCloseResult CancelLocked(long workOrderId, string reason, WorkOrderActor actor)
    {
        if (string.IsNullOrWhiteSpace(reason))
            throw new WorkOrderRuleException("取消交辦單要填原因。");

        var order = GetActive(workOrderId);
        var members = ActiveMembers(workOrderId);
        var daySync = CancelMembers(members, reason, actor);

        CloseOrder(workOrderId, WorkOrderCloseReasons.Cancelled, WorkOrderEventActions.Cancelled, actor, -members.Count, reason);
        return new WorkOrderCloseResult { ClosedCases = members.Count, DaySync = daySync, HandlerId = order.HandlerId };
    }

    /// <summary>
    /// 退回處理人：把單上 escalated（處理人標了「無法處理」）的進行中成員改回 in_progress，逐日歷程同步沿用既有機制；
    /// 寫一筆 <see cref="WorkOrderEventActions.Returned"/> 事件、<paramref name="note"/> 進事件說明並成為成員處理說明。
    /// 不推進 LastReplyAt（退回不是處理人的回覆，不可讓單變成「有未讀回覆」）。
    /// 單已結案、不存在，或沒有 escalated 成員 → <see cref="InvalidOperationException"/>；說明空白 → <see cref="ArgumentException"/>。
    /// </summary>
    public WorkOrderReturnResult Return(long workOrderId, WorkOrderActor actor, string note)
    {
        lock (OrderMutationLock) return ReturnLocked(workOrderId, actor, note);
    }

    private WorkOrderReturnResult ReturnLocked(long workOrderId, WorkOrderActor actor, string note)
    {
        if (string.IsNullOrWhiteSpace(note))
            throw new WorkOrderRuleException("退回處理人要填說明。");

        var order = GetActive(workOrderId);
        var members = ActiveMembers(workOrderId).Where(c => c.Status == IssueHandlingStatuses.Escalated).ToList();
        if (members.Count == 0)
            throw new WorkOrderRuleException($"交辦單 {workOrderId} 沒有處於「無法處理」的成員可退回。");

        // 退回只改狀態與說明，不動成員原本的預計完成日（逾期判定要繼續有效）：
        // ApplyStatus 的期限是整批同一個值，依期限分組逐批套用
        var daySync = new CaseDaySubmitResult(Inline: true, Rows: 0, PendingCases: 0);
        foreach (var group in members.GroupBy(m => m.DueDate))
        {
            var part = ApplyStatus(group.ToList(), IssueHandlingStatuses.InProgress, note, group.Key, actor);
            daySync = new CaseDaySubmitResult(daySync.Inline && part.Inline, daySync.Rows + part.Rows, daySync.PendingCases + part.PendingCases);
        }
        AppendEvent(workOrderId, WorkOrderEventActions.Returned, actor, 0, EventNoteOf("", note, ""));

        return new WorkOrderReturnResult { ReturnedCases = members.Count, DaySync = daySync, HandlerId = order.HandlerId };
    }

    /// <summary>成員取消的唯一一份（整張單取消與單獨移出成員共用）：標取消並結案，逐日列調回 open</summary>
    private CaseDaySubmitResult CancelMembers(List<IssueCase> members, string reason, WorkOrderActor actor)
    {
        foreach (var member in members)
        {
            member.Cancelled = true;
            member.ApplyStatus(IssueHandlingStatuses.Open, actor.OccurredAt);
            member.Note = null;
            member.DueDate = null;
            member.ClosedAt = actor.OccurredAt;
            member.UpdatedAt = actor.OccurredAt;
        }

        return _caseCoordinator.SubmitCaseDays(members, new CaseDayIntent
        {
            Mode = CaseDayModes.Cancel, Status = IssueHandlingStatuses.Open, Note = reason,
            ActorId = actor.ActorId, ActorAccount = actor.ActorAccount, OccurredAt = actor.OccurredAt
        }, _caseDayInlineRowLimit);
    }

    /// <summary>
    /// 收回某主機的日層級指派交辦單（取消日層級指派用）：<paramref name="issueKeys"/> 是該日的問題鍵。
    /// 對每張「origin＝day_assign、進行中、成員含此主機該日問題案件」的單：
    ///   - 單上進行中成員全都是這台主機 → 整張單取消（<see cref="WorkOrderCloseReasons.Cancelled"/>），
    ///     呼叫端據此入列 cancelled 通知；
    ///   - 單上還有其他主機的進行中成員 → 只把這台主機該日問題的成員取消移出，單與其他成員不動
    ///     （移出後若單已無進行中成員，照一般推導結案）。
    /// 「是否只剩這台主機」的判斷只寫在這一處；經協調器鎖，與建單／改派互斥。
    /// </summary>
    public IReadOnlyList<DayOrderRetraction> RetractDayAssignments(
        string hostName, IReadOnlyCollection<string> issueKeys, string reason, WorkOrderActor actor)
    {
        if (string.IsNullOrWhiteSpace(reason))
            throw new WorkOrderRuleException("收回日層級交辦單要填原因。");
        lock (OrderMutationLock) return RetractDayAssignmentsLocked(hostName, issueKeys, reason, actor);
    }

    private IReadOnlyList<DayOrderRetraction> RetractDayAssignmentsLocked(
        string hostName, IReadOnlyCollection<string> issueKeys, string reason, WorkOrderActor actor)
    {
        var keys = new HashSet<string>(issueKeys, IssueSignatureKeyComparer.Instance);
        var result = new List<DayOrderRetraction>();
        var orderIds = _cases.GetOpenForHost(hostName)
            .Where(c => c.WorkOrderId != null && keys.Contains(c.IssueKey))
            .Select(c => c.WorkOrderId!.Value)
            .Distinct()
            .ToList();

        foreach (var orderId in orderIds)
        {
            var order = _orders.Get(orderId);
            if (order == null || order.ClosedAt != null || order.Origin != WorkOrderOrigins.DayAssign) continue;

            var active = ActiveMembers(orderId);
            var mine = active
                .Where(c => string.Equals(c.HostName, hostName, StringComparison.OrdinalIgnoreCase) && keys.Contains(c.IssueKey))
                .ToList();
            if (mine.Count == 0) continue;

            var onlyThisHost = active.All(c => string.Equals(c.HostName, hostName, StringComparison.OrdinalIgnoreCase));
            if (onlyThisHost)
            {
                var closed = CancelLocked(orderId, reason, actor);
                result.Add(new DayOrderRetraction(orderId, order.HandlerId, WholeOrderCancelled: true, closed.ClosedCases));
                continue;
            }

            CancelMembers(mine, reason, actor);
            AppendEvent(orderId, WorkOrderEventActions.Cancelled, actor, -mine.Count, reason);
            RecomputeClosureLocked(orderId, actor.OccurredAt);
            result.Add(new DayOrderRetraction(orderId, order.HandlerId, WholeOrderCancelled: false, mine.Count));
        }

        return result;
    }

    /// <summary>
    /// 代為結案（2.7）：<paramref name="caseIds"/> 為 null 或空＝進行中成員全部標成指定的結案狀態、整張單結案；
    /// 帶了案件清單＝只結案這些成員（任一不是本單進行中成員→整筆不做），結案後單上沒有進行中成員才由推導結案，否則單繼續進行。
    /// </summary>
    public WorkOrderCloseResult AdminClose(long workOrderId, string status, string reason, WorkOrderActor actor, bool blocksRedispatch,
        IReadOnlyCollection<string>? caseIds = null)
    {
        lock (OrderMutationLock) return AdminCloseLocked(workOrderId, status, reason, actor, blocksRedispatch, caseIds);
    }

    private WorkOrderCloseResult AdminCloseLocked(long workOrderId, string status, string reason, WorkOrderActor actor, bool blocksRedispatch,
        IReadOnlyCollection<string>? caseIds)
    {
        if (!IssueHandlingStatuses.IsClosed(status))
            throw new WorkOrderRuleException($"代為結案的狀態「{status}」不是結案類。");
        if (string.IsNullOrWhiteSpace(reason))
            throw new WorkOrderRuleException("代為結案要填原因。");

        var order = GetActive(workOrderId);
        var partial = caseIds is { Count: > 0 };
        var members = partial ? SelectMembers(workOrderId, caseIds!) : ActiveMembers(workOrderId);
        // 先標記再套狀態：ApplyStatus 會連同成員一起存檔，欄位要跟結案狀態同一次寫入
        foreach (var member in members) member.BlocksRedispatch = blocksRedispatch;
        var daySync = ApplyStatus(members, status, reason, null, actor);

        var note = EventNoteOf($"{status}：", reason, "");
        if (!partial)
        {
            CloseOrder(workOrderId, WorkOrderCloseReasons.AdminClosed, WorkOrderEventActions.AdminClosed, actor, -members.Count, note);
        }
        else
        {
            // 範圍內結案：只記一筆代為結案事件（成員數變化），單是否結案交給結案推導（全部成員都結案才會）
            AppendEvent(workOrderId, WorkOrderEventActions.AdminClosed, actor, -members.Count, note);
            RecomputeClosureLocked(workOrderId, actor.OccurredAt);
        }
        return new WorkOrderCloseResult { ClosedCases = members.Count, DaySync = daySync, HandlerId = order.HandlerId };
    }

    /// <summary>
    /// 處理人回覆（2.8）：授權（只有處理人本人）由呼叫端負責，這裡只驗資料。
    /// caseIds 為 null 或空＝全部進行中成員；任一不屬於本單或已結案→整筆不做。
    /// 成功後寫一筆 replied 事件（時間軸用；逐日明細仍由逐日歷程提供）。
    /// </summary>
    public WorkOrderReplyResult Reply(long workOrderId, IReadOnlyCollection<string>? caseIds, string status, string? note, DateTime? dueDate, WorkOrderActor actor)
    {
        lock (OrderMutationLock) return ReplyLocked(workOrderId, caseIds, status, note, dueDate, actor);
    }

    private WorkOrderReplyResult ReplyLocked(long workOrderId, IReadOnlyCollection<string>? caseIds, string status, string? note, DateTime? dueDate, WorkOrderActor actor)
    {
        if (!IssueHandlingStatuses.IsValid(status))
            throw new WorkOrderRuleException($"不支援的處理狀態「{status}」。");

        GetActive(workOrderId);
        var members = caseIds == null || caseIds.Count == 0
            ? ActiveMembers(workOrderId)
            : SelectMembers(workOrderId, caseIds);

        var daySync = ApplyStatus(members, status, note, dueDate, actor);

        UpdateOrder(workOrderId, o =>
        {
            o.LastReplyAt = actor.OccurredAt;
            return true;
        });
        // 先寫回覆事件再推導結案：同一時間點的 closed 事件依事件序排在回覆之後
        AppendEvent(workOrderId, WorkOrderEventActions.Replied, actor, 0, ReplyNoteOf(status, note, members.Count));
        var closed = RecomputeClosure(workOrderId, actor.OccurredAt);

        return new WorkOrderReplyResult
        {
            Cases = members.Count, WorkOrderClosed = closed, DaySync = daySync,
            HostKeys = members.Select(m => HostNameKey.Of(m.HostName)).Distinct(StringComparer.Ordinal).ToList()
        };
    }

    /// <summary>
    /// 撤回結案：把處理人自己當天最近一次結案的那一批成員改回處理中，單已結案時一併重開。能不能撤回只由
    /// <see cref="WorkOrderUndoClosePlan"/> 判定，這裡在鎖內重算；<paramref name="expectedClosedAt"/> 是畫面看到的那一批的結案時間，
    /// 對不上代表那一批已經被撤回或又有新的結案，擋下——連按兩下或另一個分頁不會撤到使用者沒看過的一批。
    ///
    /// 期限由呼叫端依嚴重度算好（<see cref="DefaultDueDays"/>）傳入：成員一律用新期限；單只在重開時換成新期限，
    /// 沒有新期限（低嚴重度）就保留單上還沒過的期限。
    ///
    /// 先重開單再改成員：中途失敗時單是「進行中但沒有進行中成員」，由結案掃描補回結案；成員的結案時間沒動，可以再撤回一次。
    /// </summary>
    public WorkOrderUndoCloseResult UndoClose(long workOrderId, DateTime expectedClosedAt, DateTime? dueDate, WorkOrderActor actor)
    {
        lock (OrderMutationLock) return UndoCloseLocked(workOrderId, expectedClosedAt, dueDate, actor);
    }

    /// <summary>已結案（非取消）的成員所屬的單，與 <paramref name="userId"/> 現在能否撤回它；案件不存在、進行中、已取消或沒有單回 null。只讀</summary>
    public ClosedCaseOrder? ClosedOrderOfCase(string caseId, long userId, DateTime now)
    {
        var issueCase = _cases.Get(caseId);
        if (issueCase is not { ClosedAt: not null, Cancelled: false, WorkOrderId: { } orderId }) return null;
        var order = _orders.Get(orderId);
        if (order == null) return null;

        var plan = WorkOrderUndoClosePlan.For(order, userId, now, _orders, _cases);
        return new ClosedCaseOrder(order, issueCase.Status, plan.Batch.Any(c => c.CaseId == caseId));
    }

    private WorkOrderUndoCloseResult UndoCloseLocked(long workOrderId, DateTime expectedClosedAt, DateTime? dueDate, WorkOrderActor actor)
    {
        var order = _orders.Get(workOrderId)
                    ?? throw new WorkOrderRuleException($"找不到交辦單 {workOrderId}。");
        // 畫面那一批已不存在（多半是另一個分頁撤回了）：單上還有更早的結案時，往下會得到「只有結案當天可以撤回」，反而誤導
        var closedTimes = _cases.GetMemberSummaries(new[] { workOrderId }).Where(c => c.ClosedAt != null).Select(c => c.ClosedAt).ToList();
        if (closedTimes.Count > 0 && !closedTimes.Contains(expectedClosedAt))
            throw new WorkOrderRuleException("這張單的結案內容已經變動（可能已在別處撤回），請重新整理。");
        var plan = WorkOrderUndoClosePlan.For(order, actor.ActorId ?? 0, actor.OccurredAt, _orders, _cases);
        if (plan.BlockedReason != null) throw new WorkOrderRuleException(plan.BlockedReason);
        if (plan.ClosedAt != expectedClosedAt)
            throw new WorkOrderRuleException("這張單的結案內容已經變動，請重新整理後再撤回。");

        var closedStatus = plan.Batch[0].Status;
        var ids = plan.Batch.Select(c => c.CaseId).ToHashSet(StringComparer.Ordinal);
        var members = Members(workOrderId, c => ids.Contains(c.CaseId));

        var reopened = UpdateOrder(workOrderId, o =>
        {
            if (o.ClosedAt == null) return false;
            o.ClosedAt = null;
            o.ClosedReason = null;
            o.DueDate = dueDate ?? (o.DueDate?.Date >= actor.OccurredAt.Date ? o.DueDate : null);
            return true;
        });

        foreach (var member in members)
        {
            member.ApplyStatus(IssueHandlingStatuses.InProgress, actor.OccurredAt);
            member.Note = null;
            member.DueDate = dueDate;
            member.ClosedAt = null;
            member.BlocksRedispatch = null;
            member.UpdatedAt = actor.OccurredAt;
        }
        var daySync = _caseCoordinator.SubmitCaseDays(members, new CaseDayIntent
        {
            Mode = CaseDayModes.UndoClose, Status = IssueHandlingStatuses.InProgress, DueDate = dueDate,
            ActorId = actor.ActorId, ActorAccount = actor.ActorAccount, OccurredAt = actor.OccurredAt,
            UndoneClosedAt = expectedClosedAt
        }, _caseDayInlineRowLimit);

        AppendEvent(workOrderId, WorkOrderEventActions.CloseUndone, actor, 0,
            $"{closedStatus}（{members.Count} 件），新期限 {DueDateText(dueDate)}");

        return new WorkOrderUndoCloseResult
        {
            Members = members.Select(c => (c.HostName, c.IssueKey)).ToList(),
            ClosedStatus = closedStatus, ClosedAt = expectedClosedAt, WorkOrderReopened = reopened, DaySync = daySync
        };
    }

    /// <summary>
    /// 只推進 LastReplyAt、不寫事件：詳情頁逐筆標記用——逐筆各寫一筆事件會淹沒時間軸。
    /// 單不存在或已結案→直接回傳（不擲）；成員因此全結案的單仍由 <see cref="SweepClosures"/> 補結案。
    /// </summary>
    public void TouchReply(long workOrderId, DateTime occurredAt) => TryMarkReplied(workOrderId, occurredAt);

    /// <summary>
    /// 修改單的期限：只改單的 DueDate，不動任何成員狀態與說明；寫一筆 <see cref="WorkOrderEventActions.DueDateChanged"/> 事件。
    /// 期限沒變回 false、不寫事件。單不存在或已結案擲 <see cref="InvalidOperationException"/>。
    /// </summary>
    public bool ChangeDueDate(long workOrderId, DateTime? dueDate, WorkOrderActor actor)
    {
        lock (OrderMutationLock) return ChangeDueDateLocked(workOrderId, dueDate, actor);
    }

    private bool ChangeDueDateLocked(long workOrderId, DateTime? dueDate, WorkOrderActor actor)
    {
        var newDate = dueDate?.Date;
        DateTime? previous = null;
        var changed = UpdateOrder(workOrderId, o =>
        {
            if (o.ClosedAt != null)
                throw new WorkOrderRuleException($"交辦單 #{workOrderId} 已結案，無法修改期限。");
            previous = o.DueDate;
            if (o.DueDate?.Date == newDate) return false;
            o.DueDate = newDate;
            return true;
        });
        if (!changed) return false;

        AppendEvent(workOrderId, WorkOrderEventActions.DueDateChanged, actor, 0,
            $"期限 {DueDateText(previous)}→{DueDateText(newDate)}");
        return true;
    }

    private static string DueDateText(DateTime? date) => date?.ToString("yyyy-MM-dd") ?? "無";

    /// <summary>推進 LastReplyAt（經併發重試）；單不存在或已結案回 false、不寫</summary>
    private bool TryMarkReplied(long workOrderId, DateTime occurredAt)
    {
        var order = _orders.Get(workOrderId);
        if (order == null || order.ClosedAt != null) return false;

        return UpdateOrder(workOrderId, o =>
        {
            if (o.ClosedAt != null) return false;
            o.LastReplyAt = occurredAt;
            return true;
        });
    }

    /// <summary>回覆事件說明的唯一一份（<see cref="Reply"/> 用）</summary>
    internal static string ReplyNoteOf(string status, string? note, int caseCount) =>
        string.IsNullOrWhiteSpace(note)
            ? $"{status}（{caseCount} 件）"
            : EventNoteOf($"{status}：", note, $"（{caseCount} 件）");

    /// <summary>
    /// 事件說明組字的唯一一份（回覆與代為結案共用）：先保留使用者原文，
    /// 空間不足時依序省略台數與狀態前綴，避免時間軸比成員說明少字。
    /// </summary>
    private static string EventNoteOf(string prefix, string note, string suffix)
    {
        var limit = EfWorkOrderStore.NoteMaxLength;
        if (prefix.Length + note.Length + suffix.Length <= limit)
            return prefix + note + suffix;
        if (prefix.Length + note.Length <= limit)
            return prefix + note;
        return note.Length <= limit ? note : note[..limit];
    }

    /// <summary>
    /// 目標值規則的唯一一份（回覆與代為結案共用），與 <see cref="IssueCaseCoordinator.SyncStatus"/> 相同：
    /// open 視為 clearing（備註清空）；期限只在 in_progress／observing 保留；結案四態→案件結案。
    /// 逐日列以同步模式一次展開。
    /// </summary>
    private CaseDaySubmitResult ApplyStatus(List<IssueCase> members, string status, string? note, DateTime? dueDate, WorkOrderActor actor)
    {
        var clearing = status == IssueHandlingStatuses.Open;
        var effectiveNote = clearing ? null : note;
        var closing = IssueHandlingStatuses.IsClosed(status);

        // 期限（P-1，與 IssueCaseCoordinator.SyncStatus 同一條規則，兩邊要一起改）：
        // 只有成員「目前狀態就是處理中」且請求是處理中、沒帶日期時，才保留成員原有的期限（回覆不清掉期限）；帶了以新日期為準。
        // 目前是觀察中（存的是「觀察至」）或其他狀態切到處理中且沒帶日期＝沒有期限，不能把觀察至當期限帶回去而立刻逾期。
        // 觀察中存的是「觀察至」，語意不變（沒帶就是沒有）；結案類與 open 一律清空。
        // 保留時每個成員的期限可能不同，逐日列的意圖只有單一期限值，所以依各成員（保留的）原期限分組、逐組寫入。
        // 分組必須在下面 member.ApplyStatus 改掉狀態之前算好。
        var requestedDue = status is IssueHandlingStatuses.InProgress or IssueHandlingStatuses.Observing ? dueDate : null;
        var preserving = status == IssueHandlingStatuses.InProgress && dueDate == null;
        var groups = preserving
            ? members
                .GroupBy(m => m.Status == IssueHandlingStatuses.InProgress ? m.DueDate : null)
                .Select(g => (Due: g.Key, Members: g.ToList())).ToList()
            : new List<(DateTime? Due, List<IssueCase> Members)> { (requestedDue, members) };

        var result = new CaseDaySubmitResult(Inline: true, Rows: 0, PendingCases: 0);
        foreach (var (due, group) in groups)
        {
            foreach (var member in group)
            {
                member.ApplyStatus(status, actor.OccurredAt);
                member.Note = effectiveNote;
                member.DueDate = due;
                member.UpdatedAt = actor.OccurredAt;
                if (closing) member.ClosedAt = actor.OccurredAt;
            }

            var part = _caseCoordinator.SubmitCaseDays(group, new CaseDayIntent
            {
                Mode = CaseDayModes.Sync, Status = status, Note = effectiveNote, DueDate = due, Clearing = clearing,
                ActorId = actor.ActorId, ActorAccount = actor.ActorAccount, OccurredAt = actor.OccurredAt,
                TriggerDate = null
            }, _caseDayInlineRowLimit);
            result = new CaseDaySubmitResult(result.Inline && part.Inline, result.Rows + part.Rows, result.PendingCases + part.PendingCases);
        }
        return result;
    }

    // ── 結案推導 ─────────────────────────────────────────────────────────────

    /// <summary>
    /// 結案推導（2.9）：零成員→moved；成員全結案→all_closed；否則不動。
    /// 單不存在或已結案回 false（不重複記事件）。
    /// </summary>
    public bool RecomputeClosure(long workOrderId, DateTime occurredAt)
    {
        lock (OrderMutationLock) return RecomputeClosureLocked(workOrderId, occurredAt);
    }

    /// <summary>
    /// 夜間派工收尾：本趟新建的單鎖內重查，仍沒有任何成員才以 <see cref="WorkOrderCloseReasons.EmptyDispatch"/> 結案
    /// （不是併入或改派，不能記成 moved）。單不存在、已結案或已有成員回 false。
    /// </summary>
    public bool CloseEmptyDispatchOrder(long workOrderId, DateTime occurredAt)
    {
        lock (OrderMutationLock)
        {
            var order = _orders.Get(workOrderId);
            if (order == null || order.ClosedAt != null) return false;
            if (CountOf(workOrderId).Total != 0) return false;
            return CloseBySystemLocked(workOrderId, WorkOrderCloseReasons.EmptyDispatch, occurredAt);
        }
    }

    private bool RecomputeClosureLocked(long workOrderId, DateTime occurredAt)
    {
        var order = _orders.Get(workOrderId);
        if (order == null || order.ClosedAt != null) return false;

        var counts = CountOf(workOrderId);
        string reason;
        if (counts.Total == 0) reason = WorkOrderCloseReasons.Moved;
        else if (counts.Active == 0) reason = WorkOrderCloseReasons.AllClosed;
        else return false;

        return CloseBySystemLocked(workOrderId, reason, occurredAt);
    }

    private bool CloseBySystemLocked(long workOrderId, string reason, DateTime occurredAt)
    {
        var saved = UpdateOrder(workOrderId, o =>
        {
            if (o.ClosedAt != null) return false;
            o.ClosedAt = occurredAt;
            o.ClosedReason = reason;
            return true;
        });
        if (!saved) return false;

        _orders.AppendEvent(new WorkOrderEvent
        {
            WorkOrderId = workOrderId, Action = WorkOrderEventActions.Closed,
            ActorId = null, ActorAccount = AuditActions.SystemAccount, MemberDelta = 0, Note = reason, CreatedAt = occurredAt
        });
        return true;
    }

    /// <summary>
    /// 結案掃描（2.10）：補上「成員在交辦單以外的路徑（詳情頁逐筆標記）全結案」的單。回傳結案數。
    /// </summary>
    public int SweepClosures(int take, DateTime occurredAt)
    {
        var closed = 0;
        foreach (var id in _orders.FindActiveWithoutActiveMembers(take))
        {
            if (RecomputeClosure(id, occurredAt)) closed++;
        }
        return closed;
    }

    // ── 共用 ────────────────────────────────────────────────────────────────

    /// <summary>
    /// 範圍聯集的唯一一份：All 優先；否則任一為 Groups 就取群組聯集（Hosts 不貢獻群組）；兩者皆 Hosts 維持 Hosts。
    /// 續掛旗標取 OR。備註與期限不在這裡（併入時不覆蓋既有單）。
    /// </summary>
    private static void MergeScope(WorkOrder target, string incomingKind, IReadOnlyCollection<long> incomingGroupIds, bool incomingAutoAttach)
    {
        target.AutoAttach = target.AutoAttach || incomingAutoAttach;

        if (target.ScopeKind == WorkOrderScopes.All || incomingKind == WorkOrderScopes.All)
        {
            target.ScopeKind = WorkOrderScopes.All;
            target.ScopeGroupIds = new List<long>();
            return;
        }

        var groups = new SortedSet<long>();
        if (target.ScopeKind == WorkOrderScopes.Groups) groups.UnionWith(target.ScopeGroupIds);
        if (incomingKind == WorkOrderScopes.Groups) groups.UnionWith(incomingGroupIds);

        if (target.ScopeKind == WorkOrderScopes.Groups || incomingKind == WorkOrderScopes.Groups)
        {
            target.ScopeKind = WorkOrderScopes.Groups;
            target.ScopeGroupIds = groups.ToList();
        }
    }

    /// <summary>新增單；同處理人同問題已有進行中單（事先查到或撞部分唯一索引後重查）則改用該單</summary>
    private (WorkOrder Order, bool Created) InsertOrAdopt(WorkOrder draft)
    {
        if (draft.SourceName != null && draft.EventId != null)
        {
            var existing = _orders.GetActiveFor(draft.HandlerId, draft.SourceName, draft.EventId.Value);
            if (existing != null) return (existing, false);
        }

        try
        {
            _orders.Insert(draft);
            return (draft, true);
        }
        catch (DbUpdateException) when (draft.SourceName != null && draft.EventId != null)
        {
            // 兩人同時建同一張：部分唯一索引擋下，重查一次改走併入；查不到就不是這個原因，原例外上拋
            var existing = _orders.GetActiveFor(draft.HandlerId, draft.SourceName, draft.EventId.Value);
            if (existing == null) throw;
            return (existing, false);
        }
    }

    private WorkOrder GetActive(long workOrderId)
    {
        var order = _orders.Get(workOrderId)
                    ?? throw new WorkOrderRuleException($"找不到交辦單 {workOrderId}。");
        if (order.ClosedAt != null)
            throw new WorkOrderRuleException($"交辦單 {workOrderId} 已結案。");
        return order;
    }

    /// <summary>單的全部進行中成員（分頁取完）</summary>
    private List<IssueCase> ActiveMembers(long workOrderId) => Members(workOrderId, c => c.ClosedAt == null);

    /// <summary>單上符合條件的成員（分頁取完）</summary>
    private List<IssueCase> Members(long workOrderId, Func<IssueCase, bool> predicate)
    {
        var result = new List<IssueCase>();
        for (var skip = 0; ; skip += MemberPageSize)
        {
            var page = _cases.GetByWorkOrder(workOrderId, skip, MemberPageSize);
            result.AddRange(page.Where(predicate));
            if (page.Count < MemberPageSize) break;
        }
        return result;
    }

    /// <summary>指定的案件必須全是本單進行中成員，否則整筆不做</summary>
    private List<IssueCase> SelectMembers(long workOrderId, IReadOnlyCollection<string> caseIds)
    {
        var byId = ActiveMembers(workOrderId).ToDictionary(c => c.CaseId, StringComparer.Ordinal);
        var selected = new List<IssueCase>();
        foreach (var caseId in caseIds.Distinct(StringComparer.Ordinal))
        {
            if (!byId.TryGetValue(caseId, out var member))
            {
                // 給使用者看的訊息以主機名稱表達（案件編號是內部 GUID）；案件已被清除查不到時只提示重新整理
                var hostName = _cases.Get(caseId)?.HostName;
                var who = hostName == null ? "選取的成員中有主機" : $"主機 {hostName} ";
                throw new WorkOrderRuleException($"{who}已不是交辦單 {workOrderId} 的進行中成員（可能已改派、結案或移走），請重新整理成員清單。");
            }
            selected.Add(member);
        }
        return selected;
    }

    /// <summary>單張單的成員計數；store 對零成員的單不回鍵，視為全零</summary>
    private WorkOrderMemberCounts CountOf(long workOrderId) =>
        _orders.CountMembers(new[] { workOrderId }).TryGetValue(workOrderId, out var counts) ? counts : new WorkOrderMemberCounts();

    private void CloseOrder(long workOrderId, string closeReason, string action, WorkOrderActor actor, int memberDelta, string note)
    {
        UpdateOrder(workOrderId, o =>
        {
            o.ClosedAt = actor.OccurredAt;
            o.ClosedReason = closeReason;
            return true;
        });
        AppendEvent(workOrderId, action, actor, memberDelta, note);
    }

    /// <summary>
    /// 讀新值→改→存；併發衝突時重讀重做一次，再衝突讓例外上拋。
    /// mutate 回 false 代表讀到的新值已不需要變更（不存）。回傳是否有存。
    /// </summary>
    private bool UpdateOrder(long workOrderId, Func<WorkOrder, bool> mutate)
    {
        for (var attempt = 0; ; attempt++)
        {
            var fresh = _orders.Get(workOrderId)
                        ?? throw new WorkOrderRuleException($"找不到交辦單 {workOrderId}。");
            if (!mutate(fresh)) return false;
            try
            {
                _orders.Save(fresh);
                return true;
            }
            catch (DbUpdateConcurrencyException) when (attempt == 0)
            {
                // 重讀重做一次
            }
        }
    }

    private void AppendEvent(long workOrderId, string action, WorkOrderActor actor, int memberDelta, string? note) =>
        _orders.AppendEvent(new WorkOrderEvent
        {
            WorkOrderId = workOrderId, Action = action,
            ActorId = actor.ActorId, ActorAccount = actor.ActorAccount,
            MemberDelta = memberDelta, Note = note, CreatedAt = actor.OccurredAt
        });

    /// <summary>成員配對鍵：主機名不分大小寫、問題鍵 Ordinal（同案件 store 語意）</summary>
    private sealed class MemberKeyComparer : IEqualityComparer<(string HostName, string IssueKey)>
    {
        public static readonly MemberKeyComparer Instance = new();

        public bool Equals((string HostName, string IssueKey) x, (string HostName, string IssueKey) y) =>
            StringComparer.OrdinalIgnoreCase.Equals(x.HostName, y.HostName)
            && IssueSignatureKeyComparer.Instance.Equals(x.IssueKey, y.IssueKey);

        public int GetHashCode((string HostName, string IssueKey) key) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(key.HostName),
                IssueSignatureKeyComparer.Instance.GetHashCode(key.IssueKey));
    }
}

/// <summary><see cref="WorkOrderCoordinator.PreviewMembers"/> 的結果：新案件數、改連數、被他人進行中案件占用的衝突、沒有可寫入逐日列而略過的已結案成員</summary>
public sealed record WorkOrderMemberPreview(
    int NewCases, int LinkedExisting, IReadOnlyList<WorkOrderConflict> Conflicts, IReadOnlyList<WorkOrderClosedMember> Closed);

/// <summary><see cref="WorkOrderCoordinator.RetractDayAssignments"/> 對單張單的處理結果</summary>
public sealed record DayOrderRetraction(long WorkOrderId, long HandlerId, bool WholeOrderCancelled, int CancelledCases);

/// <summary>夜間寫成員結果：每成員實際寫入的處理人（null＝未寫入）與「已有進行中案件而略過」的成員索引</summary>
public sealed record NightlyWriteOutcome(IReadOnlyList<long?> Handlers, IReadOnlySet<int> ExistingOpenIndexes);
