namespace LogForesight.Core.Persistence;

/// <summary>
/// 「這張單現在能不能撤回結案、撤回哪一批」的唯一判定：畫面預覽、手動改單日後的提示與
/// <see cref="WorkOrderCoordinator.UndoClose"/>（鎖內重算）共用同一份，預覽說可以的就是動作會做的。
///
/// 對象是處理人自己最近一次結案的那一批——回覆以同一個時間寫全部成員的 <see cref="IssueCase.ClosedAt"/>，
/// 所以結案時間相同的成員就是同一批。取消的成員、改派前由前一位處理人結案的成員、管理員代為結案的成員都不算；
/// 代為結案以單上 <see cref="WorkOrderEventActions.AdminClosed"/> 事件的時間辨認（與成員結案時間同一個值），
/// 不看 <see cref="IssueCase.BlocksRedispatch"/>：恢復派工也會寫它。
///
/// 靜音代為結案走同一條代為結案路徑，所以不能撤回；結案掃描（<see cref="WorkOrderCoordinator.SweepClosures"/>）只結單、
/// 成員仍是本人在詳情頁標的結論，可以撤回。
/// </summary>
public sealed record WorkOrderUndoClosePlan
{
    /// <summary>要撤回的成員（精簡欄位）；不能撤回時為空</summary>
    public IReadOnlyList<IssueCase> Batch { get; private init; } = Array.Empty<IssueCase>();

    /// <summary>這一批的結案時間；不能撤回時為 null</summary>
    public DateTime? ClosedAt { get; private init; }

    /// <summary>不能撤回的原因（給使用者看）；可以撤回時為 null</summary>
    public string? BlockedReason { get; private init; }

    /// <summary>擋下的原因值得主動告訴處理人：本人、而且這張單今天有結案。其他時候不顯示，免得每張舊單都掛一句說明</summary>
    public bool ShowBlockedReason { get; private init; }

    public bool CanUndo => BlockedReason == null;

    /// <summary>同主機查詢的分批大小（避免 IN 清單過長）</summary>
    private const int HostBatchSize = 500;

    /// <param name="now">站台時鐘的現在；「當天」是它的日曆日</param>
    public static WorkOrderUndoClosePlan For(WorkOrder order, long userId, DateTime now, IWorkOrderStore orders, IIssueCaseStore cases)
    {
        if (order.HandlerId != userId) return Blocked("只有處理人本人可以撤回結案。", show: false);

        var today = now.Date;
        var closed = cases.GetMemberSummaries(new[] { order.WorkOrderId })
            .Where(c => c.ClosedAt != null && c.HandlerId == order.HandlerId)
            .ToList();
        var closedToday = closed.Any(c => c.ClosedAt!.Value.Date == today) || order.ClosedAt?.Date == today;
        WorkOrderUndoClosePlan Stop(string reason) => Blocked(reason, show: closedToday);

        switch (order.ClosedReason)
        {
            case WorkOrderCloseReasons.AdminClosed: return Stop("這張單由管理員代為結案，不能撤回；需要繼續處理，請管理員重新交辦。");
            case WorkOrderCloseReasons.Cancelled: return Stop("這張單已由管理員取消，不能撤回；需要繼續處理，請管理員重新交辦。");
            case WorkOrderCloseReasons.Moved: return Stop("這張單的主機已移到別的交辦單，不能撤回。");
        }

        var adminClosedAt = orders.ListEventsOf(new[] { order.WorkOrderId }, new[] { WorkOrderEventActions.AdminClosed })
            .SelectMany(e => e.Value).Select(e => e.CreatedAt).ToHashSet();
        var own = closed
            .Where(c => !c.Cancelled && !adminClosedAt.Contains(c.ClosedAt!.Value))
            .ToList();
        var closedAt = own.Count == 0 ? (DateTime?)null : own.Max(c => c.ClosedAt!.Value);
        if (closedAt?.Date != today)
        {
            if (closed.Any(c => c.ClosedAt!.Value.Date == today))
                return Stop("今天的結案是管理員代為結案或取消，不能撤回；需要繼續處理，請管理員重新交辦。");
            return Stop(closedAt == null
                ? "這張單沒有可以撤回的結案。"
                : "只有結案當天可以撤回；需要繼續處理，請管理員重新交辦。");
        }

        if (orders.CountMembers(new[] { order.WorkOrderId }).GetValueOrDefault(order.WorkOrderId)?.DaySyncPending > 0)
            return Stop("這張單的每日紀錄還在寫入，請稍後再撤回結案。");

        var batch = own.Where(c => c.ClosedAt == closedAt).ToList();
        if (HostWithNewerCase(batch, cases) is { } hostName)
            return Stop($"主機 {hostName} 的同一個問題已經有新的交辦，不能撤回這次結案。");

        if (order.ClosedAt != null && order.SourceName != null && order.EventId != null
            && orders.GetActiveFor(order.HandlerId, order.SourceName, order.EventId.Value) is { } active)
            return Stop($"同一個問題已有另一張進行中的交辦單 #{active.WorkOrderId}，不能撤回這次結案。");

        return new WorkOrderUndoClosePlan { Batch = batch, ClosedAt = closedAt };
    }

    private static WorkOrderUndoClosePlan Blocked(string reason, bool show) =>
        new() { BlockedReason = reason, ShowBlockedReason = show };

    /// <summary>同主機同問題有進行中或較晚建立的案件（含已取消的：那一台後來已被重新處置過）時，回傳第一台主機名稱</summary>
    private static string? HostWithNewerCase(IReadOnlyList<IssueCase> batch, IIssueCaseStore cases)
    {
        foreach (var chunk in batch.Chunk(HostBatchSize))
        {
            var byHost = cases.GetMany(chunk.Select(c => c.HostName)).ToLookup(c => HostNameKey.Of(c.HostName), StringComparer.Ordinal);
            var hit = chunk.FirstOrDefault(member => byHost[HostNameKey.Of(member.HostName)].Any(other =>
                other.CaseId != member.CaseId
                && IssueSignatureKeyComparer.Instance.Equals(other.IssueKey, member.IssueKey)
                && (other.ClosedAt == null || other.CreatedAt > member.CreatedAt)));
            if (hit != null) return hit.HostName;
        }
        return null;
    }
}
