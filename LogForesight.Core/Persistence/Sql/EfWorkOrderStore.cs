using Microsoft.EntityFrameworkCore;

namespace LogForesight.Core.Persistence.Sql;

/// <summary>
/// <see cref="IWorkOrderStore"/> 的真表實作（↔ lf_work_orders ＋ lf_work_order_events）。
///
/// 問題來源一律以 <see cref="SourceKeyOf"/> 正規化後比對（同 lf_issue_first_seen 的 source_key 慣例：
/// SQLite 預設 BINARY、SQL Server 常見 CI，不正規化的話兩後端比對結果不同）。
/// <see cref="EfIssueCaseStore"/> 與 <see cref="WorkOrderBackfiller"/> 共用同一份正規化與解析。
/// </summary>
public sealed class EfWorkOrderStore : IWorkOrderStore
{
    /// <summary>事件說明的長度上限（取自模型，供組字時省略台數與狀態前綴用；落庫截斷由 PrepareForSave 負責）。</summary>
    internal static readonly int NoteMaxLength =
        ColumnClamp.For<WorkOrderEventRow>(nameof(WorkOrderEventRow.Note))!.Value;

    private readonly Func<LfDbContext> _contextFactory;
    private readonly TimeProvider _clock;

    public EfWorkOrderStore(Func<LfDbContext> contextFactory, TimeProvider? clock = null)
    {
        _contextFactory = contextFactory;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>供同組件的背景整併共用同一個連線工廠（不另開 StorageBackend 工廠方法，避免掛上啟動路徑）</summary>
    internal Func<LfDbContext> ContextFactory => _contextFactory;

    /// <summary>source_key 的唯一正規化規則</summary>
    internal static string SourceKeyOf(string source) => WorkOrderIssueKey.SourceKeyOf(source);

    /// <summary>
    /// 由案件的 issue_key 解析出（source_name, source_key, event_id）；解析失敗回 null。
    /// 解析失敗時要寫什麼由呼叫端決定（store 寫入路徑維持三欄 null；背景整併寫 source_key=''）。
    /// </summary>
    internal static (string SourceName, string SourceKey, int EventId)? ParseIssueColumns(string? issueKey)
    {
        var parsed = IssueSignatureKey.TryParseSignature(issueKey);
        if (parsed == null) return null;

        var (source, eventId) = parsed.Value;
        // 背景整併以 ExecuteUpdate 寫入這個名稱（不經 PrepareForSave），所以在解析處就依模型截斷
        return (ColumnClamp.ClampFor<IssueCaseRow>(source, nameof(IssueCaseRow.SourceName))!, SourceKeyOf(source), eventId);
    }

    public WorkOrder? Get(long workOrderId)
    {
        using var ctx = _contextFactory();
        var row = ctx.WorkOrders.AsNoTracking().FirstOrDefault(w => w.WorkOrderId == workOrderId);
        return row == null ? null : ToModel(row);
    }

    public List<WorkOrder> GetMany(IReadOnlyCollection<long> workOrderIds)
    {
        if (workOrderIds.Count == 0) return new List<WorkOrder>();
        using var ctx = _contextFactory();
        // 呼叫端上限 100 張；仍依 500 張一批，避免 IN 清單過長（SQL Server 參數上限）
        var result = new List<WorkOrder>();
        foreach (var chunk in workOrderIds.Distinct().Chunk(500))
            result.AddRange(BuildManyQuery(ctx, chunk).ToList().Select(ToModel));
        return result;
    }

    /// <summary>依單號取多張單（含已結案）；與 SQLite 共用同一個 IN 查詢，SQL Server 翻譯由測試以 ToQueryString 驗證。</summary>
    internal static IQueryable<WorkOrderRow> BuildManyQuery(LfDbContext ctx, IReadOnlyCollection<long> ids) =>
        ctx.WorkOrders.AsNoTracking().Where(w => ids.Contains(w.WorkOrderId));

    public WorkOrder? GetActiveFor(long handlerId, string source, int eventId)
    {
        var key = SourceKeyOf(source);

        using var ctx = _contextFactory();
        var row = ctx.WorkOrders.AsNoTracking().FirstOrDefault(w =>
            w.HandlerId == handlerId && w.SourceKey == key && w.EventId == eventId && w.ClosedAt == null);
        return row == null ? null : ToModel(row);
    }

    public List<WorkOrder> GetActiveByIssue(string source, int eventId)
    {
        var key = SourceKeyOf(source);

        using var ctx = _contextFactory();
        return ctx.WorkOrders.AsNoTracking()
            .Where(w => w.SourceKey == key && w.EventId == eventId && w.ClosedAt == null)
            .ToList()
            .Select(ToModel)
            .ToList();
    }

    public List<WorkOrder> GetActiveByHandler(long handlerId)
    {
        using var ctx = _contextFactory();
        return ctx.WorkOrders.AsNoTracking()
            .Where(w => w.HandlerId == handlerId && w.ClosedAt == null)
            .ToList()
            .Select(ToModel)
            .ToList();
    }

    public List<WorkOrder> GetAllActive()
    {
        using var ctx = _contextFactory();
        return ctx.WorkOrders.AsNoTracking()
            .Where(w => w.ClosedAt == null)
            .ToList()
            .Select(ToModel)
            .ToList();
    }

    public long Insert(WorkOrder order)
    {
        order.UpdatedAt = _clock.LocalNow();
        var row = new WorkOrderRow();
        CopyToRow(order, row);

        using var ctx = _contextFactory();
        ctx.WorkOrders.Add(row);
        ctx.SaveChanges();

        order.WorkOrderId = row.WorkOrderId;
        return row.WorkOrderId;
    }

    public void Save(WorkOrder order)
    {
        var now = _clock.LocalNow();
        var row = new WorkOrderRow { WorkOrderId = order.WorkOrderId };
        CopyToRow(order, row);

        using var ctx = _contextFactory();
        ctx.WorkOrders.Attach(row);
        var entry = ctx.Entry(row);
        entry.State = EntityState.Modified;
        // 併發檢查：以呼叫端讀到的 UpdatedAt 為原值，資料庫已被別人改過就影響 0 列 → DbUpdateConcurrencyException
        entry.Property(x => x.UpdatedAt).OriginalValue = order.UpdatedAt;
        // admin_seen_at 由 MarkAdminSeen 以單句 UPDATE 寫入、刻意不動併發權杖；整列 Save 不得用呼叫端讀到的舊值把它蓋回去
        entry.Property(x => x.AdminSeenAt).IsModified = false;
        // 續掛停止欄位同理：只由夜間派工的 SetContinuationStops 寫入
        entry.Property(x => x.ContinuationStoppedReason).IsModified = false;
        entry.Property(x => x.ContinuationStoppedAt).IsModified = false;
        row.UpdatedAt = now;

        ctx.SaveChanges();
        order.UpdatedAt = now;
    }

    public void MarkAdminSeen(long workOrderId, DateTime seenAt)
    {
        using var ctx = _contextFactory();
        ctx.WorkOrders.Where(w => w.WorkOrderId == workOrderId)
            .ExecuteUpdate(s => s.SetProperty(w => w.AdminSeenAt, seenAt));
    }

    public void SetContinuationStops(IReadOnlyCollection<ContinuationStopUpdate> updates)
    {
        if (updates.Count == 0) return;
        using var ctx = _contextFactory();
        foreach (var u in updates)
        {
            // ExecuteUpdate 不經 SaveChanges：依模型長度截斷（PrepareForSave 管不到這裡）
            var reason = ColumnClamp.ClampFor<WorkOrderRow>(u.Reason, nameof(WorkOrderRow.ContinuationStoppedReason));
            var at = reason == null ? (DateTime?)null : u.At;
            ctx.WorkOrders.Where(w => w.WorkOrderId == u.WorkOrderId)
                .ExecuteUpdate(s => s
                    .SetProperty(w => w.ContinuationStoppedReason, reason)
                    .SetProperty(w => w.ContinuationStoppedAt, at));
        }
    }

    public int CountUnreadReplies()
    {
        using var ctx = _contextFactory();
        return ctx.WorkOrders.AsNoTracking().Where(UnreadReplyPredicate).Count();
    }

    public int CountUnreadRepliesWithEscalated()
    {
        using var ctx = _contextFactory();
        return BuildUnreadEscalatedQuery(ctx).Count();
    }

    /// <summary>未讀回覆且含上報中進行中成員的單（EXISTS 子查詢；抽出供兩後端 SQL 翻譯測試）</summary>
    internal static IQueryable<WorkOrderRow> BuildUnreadEscalatedQuery(LfDbContext ctx) =>
        ctx.WorkOrders.AsNoTracking().Where(UnreadReplyPredicate)
            .Where(w => ctx.IssueCases.Any(c => c.WorkOrderId == w.WorkOrderId && c.ClosedAt == null
                                                && c.Status == IssueHandlingStatuses.Escalated));

    /// <summary>
    /// 未讀回覆的 SQL 條件（單點）：與 <see cref="WorkOrder.HasUnreadReply"/> 同義——
    /// closed_at IS NULL AND last_reply_at IS NOT NULL AND last_reply_at &gt; COALESCE(admin_seen_at, created_at)。
    /// 清單的 UnreadOnly 篩選與未讀計數共用這一份；改判定時兩處（C# 屬性與此條件）一起改。
    /// </summary>
    internal static readonly System.Linq.Expressions.Expression<Func<WorkOrderRow, bool>> UnreadReplyPredicate =
        w => w.ClosedAt == null && w.LastReplyAt != null && w.LastReplyAt > (w.AdminSeenAt ?? w.CreatedAt);

    public void AppendEvent(WorkOrderEvent evt)
    {
        var row = new WorkOrderEventRow
        {
            WorkOrderId = evt.WorkOrderId,
            Action = evt.Action,
            ActorId = evt.ActorId,
            ActorAccount = evt.ActorAccount,
            MemberDelta = evt.MemberDelta,
            Note = evt.Note,
            CreatedAt = evt.CreatedAt
        };

        using var ctx = _contextFactory();
        ctx.WorkOrderEvents.Add(row);
        ctx.SaveChanges();
        evt.EventId = row.EventId;
    }

    public List<WorkOrderEvent> ListEvents(long workOrderId)
    {
        using var ctx = _contextFactory();
        return ctx.WorkOrderEvents.AsNoTracking()
            .Where(e => e.WorkOrderId == workOrderId)
            .OrderBy(e => e.CreatedAt)
            .ThenBy(e => e.EventId)
            .Select(e => new WorkOrderEvent
            {
                EventId = e.EventId,
                WorkOrderId = e.WorkOrderId,
                Action = e.Action,
                ActorId = e.ActorId,
                ActorAccount = e.ActorAccount,
                MemberDelta = e.MemberDelta,
                Note = e.Note,
                CreatedAt = e.CreatedAt
            })
            .ToList();
    }

    public Dictionary<long, WorkOrderMemberCounts> CountMembers(IReadOnlyCollection<long> workOrderIds, IReadOnlyCollection<string>? excludedHostKeys = null)
    {
        if (workOrderIds.Count == 0) return new Dictionary<long, WorkOrderMemberCounts>();

        var ids = workOrderIds.Distinct().ToList();
        using var ctx = _contextFactory();

        // 單一 GROUP BY：看板一次要數幾十張單，逐張數就是 N 次往返
        return BuildCountMembersQuery(ctx, ids, _clock, excludedHostKeys).ToList().ToDictionary(r => r.WorkOrderId, r => new WorkOrderMemberCounts
        {
            Total = r.Total,
            Active = r.Active,
            ActiveOnDisabledHosts = r.ActiveOnDisabledHosts,
            Closed = r.Total - r.Active - r.ActiveOnDisabledHosts,
            Escalated = r.Escalated,
            InProgress = r.InProgress,
            Observing = r.Observing,
            Open = r.Open,
            Overdue = r.Overdue,
            DaySyncPending = r.DaySyncPending
        });
    }

    /// <summary>成員計數的查詢本體（抽出供兩後端 SQL 翻譯測試）</summary>
    internal static IQueryable<MemberCountRow> BuildCountMembersQuery(LfDbContext ctx, List<long> ids, TimeProvider? clock = null,
        IReadOnlyCollection<string>? excludedHostKeys = null)
    {
        var today = (clock ?? TimeProvider.System).LocalToday();
        // 停用主機上的進行中成員不算「進行中」：與徽章、負載看板同一口徑
        var excluded = (excludedHostKeys ?? Array.Empty<string>()).Distinct().ToList();
        return ctx.IssueCases.AsNoTracking()
            .Where(c => c.WorkOrderId != null && ids.Contains(c.WorkOrderId.Value))
            .GroupBy(c => c.WorkOrderId!.Value)
            .Select(g => new MemberCountRow
            {
                WorkOrderId = g.Key,
                Total = g.Count(),
                Active = g.Count(c => c.ClosedAt == null && !excluded.Contains(c.HostNameKey)),
                ActiveOnDisabledHosts = g.Count(c => c.ClosedAt == null && excluded.Contains(c.HostNameKey)),
                Escalated = g.Count(c => c.ClosedAt == null && !excluded.Contains(c.HostNameKey) && c.Status == IssueHandlingStatuses.Escalated),
                InProgress = g.Count(c => c.ClosedAt == null && !excluded.Contains(c.HostNameKey) && c.Status == IssueHandlingStatuses.InProgress),
                Observing = g.Count(c => c.ClosedAt == null && !excluded.Contains(c.HostNameKey) && c.Status == IssueHandlingStatuses.Observing),
                Open = g.Count(c => c.ClosedAt == null && !excluded.Contains(c.HostNameKey) && c.Status == IssueHandlingStatuses.Open),
                Overdue = g.Count(c => c.ClosedAt == null && !excluded.Contains(c.HostNameKey) && c.DueDate != null && c.DueDate < today
                                       && (c.Status == IssueHandlingStatuses.InProgress || c.Status == IssueHandlingStatuses.Observing)),
                DaySyncPending = g.Count(c => c.DaySyncPending)
            });
    }

    internal sealed class MemberCountRow
    {
        public long WorkOrderId { get; init; }
        public int Total { get; init; }
        public int Active { get; init; }
        public int ActiveOnDisabledHosts { get; init; }
        public int Escalated { get; init; }
        public int InProgress { get; init; }
        public int Observing { get; init; }
        public int Open { get; init; }
        public int Overdue { get; init; }
        public int DaySyncPending { get; init; }
    }

    public WorkOrderPage QueryOrders(WorkOrderQuery q)
    {
        WorkOrderQueries.Validate(q);
        using var ctx = _contextFactory();

        var filtered = BuildOrderFilterQuery(ctx, q, _clock.LocalToday());
        var total = filtered.Count();
        var rows = ApplyOrderSort(ctx, filtered, q.Sort, q.ExcludedHostKeys)
            .Skip((q.Page - 1) * q.PageSize)
            .Take(q.PageSize)
            .ToList();

        return new WorkOrderPage { Items = rows.Select(ToModel).ToList(), Total = total };
    }

    public List<WorkOrder> FilterOrders(WorkOrderQuery q)
    {
        using var ctx = _contextFactory();

        return BuildFilterAllQuery(ctx, q, _clock.LocalToday()).ToList().Select(ToModel).ToList();
    }

    /// <summary>「符合條件的全部單」查詢本體（抽出供 SQL 翻譯測試）：篩選同 <see cref="BuildOrderFilterQuery"/>，固定建立時間新到舊、單號降冪</summary>
    internal static IQueryable<WorkOrderRow> BuildFilterAllQuery(LfDbContext ctx, WorkOrderQuery q, DateTime today) =>
        BuildOrderFilterQuery(ctx, q, today).OrderByDescending(w => w.CreatedAt).ThenByDescending(w => w.WorkOrderId);

    public Dictionary<long, List<WorkOrderEvent>> ListEventsOf(IReadOnlyCollection<long> workOrderIds, IReadOnlyCollection<string> actions)
    {
        var result = new Dictionary<long, List<WorkOrderEvent>>();
        if (workOrderIds.Count == 0 || actions.Count == 0) return result;

        using var ctx = _contextFactory();
        var wantedActions = actions.Distinct().ToList();
        foreach (var batch in workOrderIds.Distinct().Chunk(500))
        {
            var ids = batch.ToList();
            var rows = BuildEventsOfQuery(ctx, ids, wantedActions).ToList();
            foreach (var g in rows.GroupBy(e => e.WorkOrderId))
            {
                result[g.Key] = g.Select(e => new WorkOrderEvent
                {
                    EventId = e.EventId, WorkOrderId = e.WorkOrderId, Action = e.Action, ActorId = e.ActorId,
                    ActorAccount = e.ActorAccount, MemberDelta = e.MemberDelta, Note = e.Note, CreatedAt = e.CreatedAt
                }).ToList();
            }
        }
        return result;
    }

    /// <summary>多張單指定動作的事件查詢本體（抽出供 SQL 翻譯測試）：依 CreatedAt、EventId 升冪</summary>
    internal static IQueryable<WorkOrderEventRow> BuildEventsOfQuery(LfDbContext ctx, List<long> ids, List<string> actions) =>
        ctx.WorkOrderEvents.AsNoTracking()
            .Where(e => ids.Contains(e.WorkOrderId) && actions.Contains(e.Action))
            .OrderBy(e => e.CreatedAt).ThenBy(e => e.EventId);

    /// <summary>
    /// 清單的篩選本體（抽出供 SQL 翻譯測試）：成員相關條件一律是關聯 EXISTS 子查詢，
    /// 逾期判準與 <see cref="WorkOrderQueries.IsOverdue"/> 同義。
    /// </summary>
    internal static IQueryable<WorkOrderRow> BuildOrderFilterQuery(LfDbContext ctx, WorkOrderQuery q, DateTime today)
    {
        var query = ctx.WorkOrders.AsNoTracking();
        var excluded = (q.ExcludedHostKeys ?? Array.Empty<string>()).Distinct().ToList();

        if (q.HandlerIds != null)
        {
            var handlerIds = q.HandlerIds.Distinct().ToList();
            query = query.Where(w => handlerIds.Contains(w.HandlerId));
        }
        if (q.Source != null)
        {
            var key = SourceKeyOf(q.Source);
            query = query.Where(w => w.SourceKey == key);
        }
        if (q.EventId != null)
        {
            var eventId = q.EventId.Value;
            query = query.Where(w => w.EventId == eventId);
        }

        // 暫停（問題目前靜音中）：組合鍵與 IssueExclusion.CompositeKey 同規則，source_key 已是大寫欄
        if (q.PausedKeys != null && q.PausedMode != WorkOrderQueries.PausedInclude)
        {
            var pausedKeys = q.PausedKeys.Distinct().ToList();
            query = q.PausedMode == WorkOrderQueries.PausedOnly
                ? query.Where(w => w.ClosedAt == null && w.SourceKey != null && w.EventId != null
                                   && pausedKeys.Contains(w.SourceKey + IssueExclusion.CompositeKeySeparator + w.EventId.Value.ToString()))
                : query.Where(w => w.ClosedAt != null || w.SourceKey == null || w.EventId == null
                                   || !pausedKeys.Contains(w.SourceKey + IssueExclusion.CompositeKeySeparator + w.EventId.Value.ToString()));
        }
        if (q.UnreadOnly) query = query.Where(UnreadReplyPredicate);
        if (q.OnlyKeys != null)
        {
            var onlyKeys = q.OnlyKeys.Distinct().ToList();
            query = query.Where(w => w.ClosedAt == null && w.SourceKey != null && w.EventId != null
                                     && onlyKeys.Contains(w.SourceKey + IssueExclusion.CompositeKeySeparator + w.EventId.Value.ToString()));
        }

        return q.Status switch
        {
            WorkOrderQueries.StatusActive => query.Where(w => w.ClosedAt == null),
            WorkOrderQueries.StatusEscalated => query.Where(w => w.ClosedAt == null
                && ctx.IssueCases.Any(c => c.WorkOrderId == w.WorkOrderId && c.ClosedAt == null && !excluded.Contains(c.HostNameKey)
                                           && c.Status == IssueHandlingStatuses.Escalated)),
            WorkOrderQueries.StatusOverdue => query.Where(w => w.ClosedAt == null
                && ctx.IssueCases.Any(c => c.WorkOrderId == w.WorkOrderId && c.ClosedAt == null && !excluded.Contains(c.HostNameKey)
                                           && c.DueDate != null && c.DueDate < today
                                           && (c.Status == IssueHandlingStatuses.InProgress || c.Status == IssueHandlingStatuses.Observing))),
            WorkOrderQueries.StatusUnreplied => query.Where(w => w.ClosedAt == null && w.LastReplyAt == null),
            // 待我處理：至少有一個待處理成員（進行中、不在停用主機、非上報中、非觀察期內；判準同 WorkOrderQueries.IsTodoMember）
            WorkOrderQueries.StatusTodo => query.Where(w => w.ClosedAt == null
                && ctx.IssueCases.Any(c => c.WorkOrderId == w.WorkOrderId && c.ClosedAt == null && !excluded.Contains(c.HostNameKey)
                                           && c.Status != IssueHandlingStatuses.Escalated
                                           && !(c.Status == IssueHandlingStatuses.Observing && c.DueDate != null && c.DueDate >= today))),
            WorkOrderQueries.StatusClosed => query.Where(w => w.ClosedAt != null),
            _ => query
        };
    }

    /// <summary>排序：同值一律再依 work_order_id 降冪，分頁才穩定</summary>
    private static IQueryable<WorkOrderRow> ApplyOrderSort(LfDbContext ctx, IQueryable<WorkOrderRow> query, string sort,
        IReadOnlyCollection<string>? excludedHostKeys = null)
    {
        var excluded = (excludedHostKeys ?? Array.Empty<string>()).Distinct().ToList();
        return ApplyOrderSortCore(ctx, query, sort, excluded);
    }

    private static IQueryable<WorkOrderRow> ApplyOrderSortCore(LfDbContext ctx, IQueryable<WorkOrderRow> query, string sort, List<string> excluded) => sort switch
    {
        WorkOrderQueries.SortMembersDesc => query
            .OrderByDescending(w => ctx.IssueCases.Count(c => c.WorkOrderId == w.WorkOrderId && c.ClosedAt == null && !excluded.Contains(c.HostNameKey)))
            .ThenByDescending(w => w.WorkOrderId),
        // 未回覆的單在前、依建立時間升冪；已回覆的排後（同樣依建立時間升冪）
        WorkOrderQueries.SortUnrepliedOldest => query
            .OrderBy(w => w.LastReplyAt == null ? 0 : 1)
            .ThenBy(w => w.CreatedAt)
            .ThenByDescending(w => w.WorkOrderId),
        _ => query
            .OrderByDescending(w => w.CreatedAt)
            .ThenByDescending(w => w.WorkOrderId)
    };

    /// <remarks>
    /// **刻意不排除暫停單**（問題目前靜音中的進行中單）：暫停單的主機仍在處理人名下，靜音到期即恢復，
    /// 負載若在靜音期間瞬間歸零、到期又跳回，看板與自動派工的負載計算都會跟著抖動；
    /// 而派工 ⓪ 已不會為靜音問題建單，不會因此多派。
    /// </remarks>
    public List<HandlerLoad> LoadBoard(IReadOnlyCollection<string>? excludedHostKeys = null)
    {
        using var ctx = _contextFactory();

        // 單一查詢：進行中單依處理人分組，成員數以關聯子查詢併進同一句 SQL
        return BuildLoadBoardQuery(ctx, _clock, excludedHostKeys).ToList();
    }

    public WorkOrderHandlerSummary HandlerSummary(long handlerId, IReadOnlyCollection<string> pausedKeys, IReadOnlyCollection<string>? excludedHostKeys = null)
    {
        using var ctx = _contextFactory();

        // 單一查詢：沒有進行中單時分組為空，回全 0
        return BuildHandlerSummaryQuery(ctx, handlerId, pausedKeys, _clock, excludedHostKeys).FirstOrDefault() ?? new WorkOrderHandlerSummary();
    }

    public List<WorkOrderHandlerSummary> HandlerSummaries(IReadOnlyCollection<string> pausedKeys, IReadOnlyCollection<string>? excludedHostKeys = null)
    {
        using var ctx = _contextFactory();
        return BuildHandlerSummariesQuery(ctx, pausedKeys, _clock, excludedHostKeys).ToList();
    }

    /// <summary>單一處理人版的 <see cref="BuildHandlerSummariesQuery"/></summary>
    internal static IQueryable<WorkOrderHandlerSummary> BuildHandlerSummaryQuery(LfDbContext ctx, long handlerId, IReadOnlyCollection<string> pausedKeys, TimeProvider? clock = null,
        IReadOnlyCollection<string>? excludedHostKeys = null) =>
        SummarizeByHandler(ctx, ctx.WorkOrders.AsNoTracking().Where(w => w.HandlerId == handlerId), pausedKeys, clock, excludedHostKeys);

    /// <summary>全部處理人的摘要查詢本體（抽出供兩後端 SQL 翻譯測試）</summary>
    internal static IQueryable<WorkOrderHandlerSummary> BuildHandlerSummariesQuery(LfDbContext ctx, IReadOnlyCollection<string> pausedKeys, TimeProvider? clock = null,
        IReadOnlyCollection<string>? excludedHostKeys = null) =>
        SummarizeByHandler(ctx, ctx.WorkOrders.AsNoTracking(), pausedKeys, clock, excludedHostKeys);

    /// <summary>
    /// 待處理／觀察中／上報中等進行中數字的唯一一份判定；形狀同 <see cref="BuildLoadBoardQuery"/>。
    /// 暫停單（組合鍵在 <paramref name="pausedKeys"/> 內）不計入四個既有數字，含成員子查詢。
    /// </summary>
    private static IQueryable<WorkOrderHandlerSummary> SummarizeByHandler(LfDbContext ctx, IQueryable<WorkOrderRow> orders,
        IReadOnlyCollection<string> pausedKeys, TimeProvider? clock, IReadOnlyCollection<string>? excludedHostKeys)
    {
        var today = (clock ?? TimeProvider.System).LocalToday();
        var keys = pausedKeys.Distinct().ToList();
        var excluded = (excludedHostKeys ?? Array.Empty<string>()).Distinct().ToList();

        // 逾期條件與 WorkOrderQueries.IsOverdue 同義。
        // 「非暫停」寫成 source_key 或 event_id 為 null、或組合鍵不在集合內——先擋 null，NOT IN 才不會遇到 NULL 語意
        return orders
            .Where(w => w.ClosedAt == null)
            .GroupBy(w => w.HandlerId)
            .Select(g => new WorkOrderHandlerSummary
            {
                HandlerId = g.Key,
                ActiveWorkOrders = g.Count(w => w.SourceKey == null || w.EventId == null
                    || !keys.Contains(w.SourceKey + IssueExclusion.CompositeKeySeparator + w.EventId.Value.ToString())),
                UnrepliedWorkOrders = g.Count(w => w.LastReplyAt == null && (w.SourceKey == null || w.EventId == null
                    || !keys.Contains(w.SourceKey + IssueExclusion.CompositeKeySeparator + w.EventId.Value.ToString()))),
                PausedWorkOrders = g.Count(w => w.SourceKey != null && w.EventId != null
                    && keys.Contains(w.SourceKey + IssueExclusion.CompositeKeySeparator + w.EventId.Value.ToString())),
                ActiveMembers = ctx.IssueCases.Count(c =>
                    c.ClosedAt == null && !excluded.Contains(c.HostNameKey) &&
                    ctx.WorkOrders.Any(o => o.WorkOrderId == c.WorkOrderId && o.ClosedAt == null && o.HandlerId == g.Key
                        && (o.SourceKey == null || o.EventId == null
                            || !keys.Contains(o.SourceKey + IssueExclusion.CompositeKeySeparator + o.EventId.Value.ToString())))),
                OverdueMembers = ctx.IssueCases.Count(c =>
                    c.ClosedAt == null && !excluded.Contains(c.HostNameKey) && c.DueDate != null && c.DueDate < today
                    && (c.Status == IssueHandlingStatuses.InProgress || c.Status == IssueHandlingStatuses.Observing) &&
                    ctx.WorkOrders.Any(o => o.WorkOrderId == c.WorkOrderId && o.ClosedAt == null && o.HandlerId == g.Key
                        && (o.SourceKey == null || o.EventId == null
                            || !keys.Contains(o.SourceKey + IssueExclusion.CompositeKeySeparator + o.EventId.Value.ToString())))),
                // 觀察期內（觀察中且觀察至 >= 今天，判準同 IssueHandlingStatuses.IsObservationActive）與上報中：與 ActiveMembers 同口徑，
                // 加上「待處理」（＝ActiveMembers − 這兩個）互斥相加等於進行中台數
                ObservingMembers = ctx.IssueCases.Count(c =>
                    c.ClosedAt == null && !excluded.Contains(c.HostNameKey)
                    && c.Status == IssueHandlingStatuses.Observing && c.DueDate != null && c.DueDate >= today &&
                    ctx.WorkOrders.Any(o => o.WorkOrderId == c.WorkOrderId && o.ClosedAt == null && o.HandlerId == g.Key
                        && (o.SourceKey == null || o.EventId == null
                            || !keys.Contains(o.SourceKey + IssueExclusion.CompositeKeySeparator + o.EventId.Value.ToString())))),
                EscalatedMembers = ctx.IssueCases.Count(c =>
                    c.ClosedAt == null && !excluded.Contains(c.HostNameKey) && c.Status == IssueHandlingStatuses.Escalated &&
                    ctx.WorkOrders.Any(o => o.WorkOrderId == c.WorkOrderId && o.ClosedAt == null && o.HandlerId == g.Key
                        && (o.SourceKey == null || o.EventId == null
                            || !keys.Contains(o.SourceKey + IssueExclusion.CompositeKeySeparator + o.EventId.Value.ToString())))),
                // 待處理：非上報中、非觀察期內（判準同 WorkOrderQueries.IsTodoMember；獨立計算，不由前兩者相減，三者相加才是一道可驗的恆等式）
                TodoMembers = ctx.IssueCases.Count(c =>
                    c.ClosedAt == null && !excluded.Contains(c.HostNameKey) && c.Status != IssueHandlingStatuses.Escalated
                    && !(c.Status == IssueHandlingStatuses.Observing && c.DueDate != null && c.DueDate >= today) &&
                    ctx.WorkOrders.Any(o => o.WorkOrderId == c.WorkOrderId && o.ClosedAt == null && o.HandlerId == g.Key
                        && (o.SourceKey == null || o.EventId == null
                            || !keys.Contains(o.SourceKey + IssueExclusion.CompositeKeySeparator + o.EventId.Value.ToString()))))
            });
    }

    public List<long> FindActiveWithoutActiveMembers(int take)
    {
        using var ctx = _contextFactory();

        // 單句 SQL：NOT EXISTS 關聯子查詢，不先撈單再逐張數成員
        return ctx.WorkOrders.AsNoTracking()
            .Where(w => w.ClosedAt == null
                        && !ctx.IssueCases.Any(c => c.WorkOrderId == w.WorkOrderId && c.ClosedAt == null))
            .OrderBy(w => w.WorkOrderId)
            .Select(w => w.WorkOrderId)
            .Take(take)
            .ToList();
    }

    /// <summary>負載看板的查詢本體（抽出供兩後端 SQL 翻譯測試）</summary>
    internal static IQueryable<HandlerLoad> BuildLoadBoardQuery(LfDbContext ctx, TimeProvider? clock = null,
        IReadOnlyCollection<string>? excludedHostKeys = null)
    {
        var today = (clock ?? TimeProvider.System).LocalToday();
        var excluded = (excludedHostKeys ?? Array.Empty<string>()).Distinct().ToList();
        var closedSince = today.AddDays(-HandlerLoad.ClosedWindowDays);

        // 母體＝進行中單＋近 7 日結案單，依處理人分組；進行中類計數以條件聚合、成員類以關聯子查詢併進同一句 SQL。
        // 逾期條件與 WorkOrderQueries.IsOverdue 同義
        return ctx.WorkOrders.AsNoTracking()
            .Where(w => w.ClosedAt == null || w.ClosedAt >= closedSince)
            .GroupBy(w => w.HandlerId)
            .Select(g => new HandlerLoad
            {
                HandlerId = g.Key,
                ActiveWorkOrders = g.Count(w => w.ClosedAt == null),
                UnrepliedWorkOrders = g.Count(w => w.ClosedAt == null && w.LastReplyAt == null),
                ClosedLast7Days = g.Count(w => w.ClosedAt != null),
                OldestActiveCreatedAt = g.Min(w => w.ClosedAt == null ? (DateTime?)w.CreatedAt : null),
                ActiveMembers = ctx.IssueCases.Count(c =>
                    c.ClosedAt == null && !excluded.Contains(c.HostNameKey) &&
                    ctx.WorkOrders.Any(o => o.WorkOrderId == c.WorkOrderId && o.ClosedAt == null && o.HandlerId == g.Key)),
                OverdueMembers = ctx.IssueCases.Count(c =>
                    c.ClosedAt == null && !excluded.Contains(c.HostNameKey) && c.DueDate != null && c.DueDate < today
                    && (c.Status == IssueHandlingStatuses.InProgress || c.Status == IssueHandlingStatuses.Observing) &&
                    ctx.WorkOrders.Any(o => o.WorkOrderId == c.WorkOrderId && o.ClosedAt == null && o.HandlerId == g.Key))
            });
    }

    /// <summary>
    /// 清除結案早於保留期的交辦單與其事件（形狀比照 <see cref="EfIssueCaseStore.Prune(int)"/>）。
    /// 進行中的單不論多舊都保留——判準是結案時間，理由同案件清理。
    /// </summary>
    public int PruneClosed(int retentionDays) => PruneClosed(retentionDays, BatchedPrune.MaxRowsPerRun, BatchedPrune.BatchSize);

    internal int PruneClosed(int retentionDays, int maxRows, int batchSize)
    {
        var cutoff = _clock.LocalToday().AddDays(-retentionDays);

        return BatchedPrune.Run<long>(_contextFactory,
            (ctx, take) => ctx.WorkOrders
                .Where(w => w.ClosedAt != null && w.ClosedAt < cutoff)
                .OrderBy(w => w.ClosedAt)
                .Select(w => w.WorkOrderId)
                .Take(take)
                .ToList(),
            (ctx, ids) =>
            {
                // 先刪該批單的事件，再刪單——反過來的話中途失敗會留下指向不存在單的孤兒事件
                ctx.WorkOrderEvents.Where(e => ids.Contains(e.WorkOrderId)).ExecuteDelete();
                return ctx.WorkOrders.Where(w => ids.Contains(w.WorkOrderId)).ExecuteDelete();
            },
            ctx => ctx.WorkOrders.Count(w => w.ClosedAt != null && w.ClosedAt < cutoff),
            "已結案的交辦單", maxRows, batchSize);
    }

    /// <summary>每張未結案單至少保留的最新事件筆數（依事件時間）</summary>
    internal const int OpenOrderEventsKeepLatest = 200;

    /// <summary>
    /// 清除**未結案**交辦單的過期事件：同時符合「事件時間早於 今天 − retentionDays」、
    /// 「不在該單時間最新的 <see cref="OpenOrderEventsKeepLatest"/> 筆內」、「不是建單事件」才刪。
    /// 單本身與建單事件一律保留；已結案的單由 <see cref="PruneClosed(int)"/> 整單連事件一起清。
    /// </summary>
    public int PruneOpenOrderEvents(int retentionDays) =>
        PruneOpenOrderEvents(retentionDays, BatchedPrune.MaxRowsPerRun, BatchedPrune.BatchSize);

    internal int PruneOpenOrderEvents(int retentionDays, int maxRows, int batchSize)
    {
        var cutoff = _clock.LocalToday().AddDays(-retentionDays);

        // 「比這筆新的事件」：時間較晚，或同時間但 EventId 較大（同一時間多筆時仍有確定的先後）
        IQueryable<long> Prunable(LfDbContext ctx) => ctx.WorkOrderEvents
            .Where(e => e.CreatedAt < cutoff
                        && e.Action != WorkOrderEventActions.Created
                        && ctx.WorkOrders.Any(w => w.WorkOrderId == e.WorkOrderId && w.ClosedAt == null)
                        && ctx.WorkOrderEvents.Count(n => n.WorkOrderId == e.WorkOrderId
                               && (n.CreatedAt > e.CreatedAt || (n.CreatedAt == e.CreatedAt && n.EventId > e.EventId)))
                           >= OpenOrderEventsKeepLatest)
            .OrderBy(e => e.EventId)
            .Select(e => e.EventId);

        return BatchedPrune.Run<long>(_contextFactory,
            (ctx, take) => Prunable(ctx).Take(take).ToList(),
            (ctx, ids) => ctx.WorkOrderEvents.Where(e => ids.Contains(e.EventId)).ExecuteDelete(),
            ctx => Prunable(ctx).Count(),
            "未結案交辦單的事件", maxRows, batchSize);
    }

    internal static void CopyToRow(WorkOrder order, WorkOrderRow row)
    {
        row.SourceName = order.SourceName;
        row.SourceKey = order.SourceName == null ? null : SourceKeyOf(order.SourceName);
        row.EventId = order.EventId;
        row.IssueLabel = order.IssueLabel;
        row.HandlerId = order.HandlerId;
        row.PreviousHandlerId = order.PreviousHandlerId;
        row.Origin = order.Origin;
        row.ScopeKind = order.ScopeKind;
        row.ScopeGroupIds = string.Join(",", order.ScopeGroupIds);
        row.AutoAttach = order.AutoAttach;
        row.Note = order.Note;
        row.DueDate = order.DueDate;
        row.CreatedById = order.CreatedById;
        row.CreatedByAccount = order.CreatedByAccount;
        row.CreatedAt = order.CreatedAt;
        row.LastAppendedAt = order.LastAppendedAt;
        row.LastReplyAt = order.LastReplyAt;
        row.AdminSeenAt = order.AdminSeenAt;
        row.ContinuationStoppedReason = order.ContinuationStoppedReason;
        row.ContinuationStoppedAt = order.ContinuationStoppedAt;
        row.ClosedAt = order.ClosedAt;
        row.ClosedReason = order.ClosedReason;
        row.UpdatedAt = order.UpdatedAt;
    }

    private static WorkOrder ToModel(WorkOrderRow row) => new()
    {
        WorkOrderId = row.WorkOrderId,
        SourceName = row.SourceName,
        EventId = row.EventId,
        IssueLabel = row.IssueLabel,
        HandlerId = row.HandlerId,
        PreviousHandlerId = row.PreviousHandlerId,
        Origin = row.Origin,
        ScopeKind = row.ScopeKind,
        ScopeGroupIds = row.ScopeGroupIds.Length == 0
            ? new List<long>()
            : row.ScopeGroupIds.Split(',').Select(long.Parse).ToList(),
        AutoAttach = row.AutoAttach,
        Note = row.Note,
        DueDate = row.DueDate,
        CreatedById = row.CreatedById,
        CreatedByAccount = row.CreatedByAccount,
        CreatedAt = row.CreatedAt,
        LastAppendedAt = row.LastAppendedAt,
        LastReplyAt = row.LastReplyAt,
        AdminSeenAt = row.AdminSeenAt,
        ContinuationStoppedReason = row.ContinuationStoppedReason,
        ContinuationStoppedAt = row.ContinuationStoppedAt,
        ClosedAt = row.ClosedAt,
        ClosedReason = row.ClosedReason,
        UpdatedAt = row.UpdatedAt
    };
}
