using LogForesight.Core.Persistence;
using LogForesight.Web.Auth;
using LogForesight.Web.Models;
using LogForesight.Web.Models.Dto;

namespace LogForesight.Web.Services;

/// <summary>
/// 處理人撤回自己當天最近一次結案（/api/work-orders/{id}/undo-close）。能不能撤回由 Core 的
/// <see cref="WorkOrderUndoClosePlan"/> 判定，寫入走 <see cref="WorkOrderCoordinator.UndoClose"/>；這裡只做授權、算新期限、
/// 收回那次結案寫下的已知雜訊記憶、稽核。不寄信：處理人回覆結案本來就不通知任何人，沒有要更正的信。
/// </summary>
public class WorkOrderUndoCloseService
{
    private readonly WorkOrderCoordinator _coordinator;
    private readonly WorkOrderQueryService _query;
    private readonly IWorkOrderStore _orders;
    private readonly INoiseMarkStore _noiseMarks;
    private readonly IKnownIssueRuleStore _rules;
    private readonly ICurrentUser _currentUser;
    private readonly IAuditService _audit;
    private readonly TimeProvider _clock;

    public WorkOrderUndoCloseService(
        WorkOrderCoordinator coordinator,
        WorkOrderQueryService query,
        IWorkOrderStore orders,
        INoiseMarkStore noiseMarks,
        IKnownIssueRuleStore rules,
        ICurrentUser currentUser,
        IAuditService audit,
        TimeProvider clock)
    {
        _coordinator = coordinator;
        _query = query;
        _orders = orders;
        _noiseMarks = noiseMarks;
        _rules = rules;
        _currentUser = currentUser;
        _audit = audit;
        _clock = clock;
    }

    public WorkOrderUndoCloseResultDto UndoClose(long id, WorkOrderUndoCloseRequest req)
    {
        var order = _orders.Get(id) ?? throw DomainException.NotFound($"找不到交辦單 #{id}。");
        if (order.HandlerId != _currentUser.UserId)
            throw DomainException.Forbidden($"交辦單 #{id} 不是指派給您的，只有處理人本人可以撤回結案。");

        var dueDate = _query.UndoClosePlanOf(order).NewDueDate;
        var result = _coordinator.UndoClose(id, req.ClosedAt, dueDate, _currentUser.ToWorkOrderActor(_clock));
        var forgotten = ForgetNoiseMarks(result);

        _audit.Record(
            action: AuditActions.WorkOrderUndoClose,
            summary: $"撤回交辦單 #{id}「{order.DisplayLabel(KnownIssueCatalog.ResolveRules(_rules))}」的結案："
                     + $"{result.Members.Count} 件由「{HandlingTextHelpers.IssueStatusText(result.ClosedStatus)}」改回處理中",
            targetKind: "work_order",
            targetId: id.ToString(),
            detail: new
            {
                WorkOrderId = id, Cases = result.Members.Count, result.ClosedStatus, result.ClosedAt,
                result.WorkOrderReopened, NewDueDate = dueDate, NoiseMarksRemoved = forgotten
            });

        return new WorkOrderUndoCloseResultDto
        {
            WorkOrderId = id,
            Cases = result.Members.Count,
            WorkOrderReopened = result.WorkOrderReopened,
            NewDueDate = dueDate,
            DaySyncPendingCases = result.DaySync.PendingCases
        };
    }

    /// <summary>
    /// 在風險日詳情標「已知雜訊」結案時會寫下雜訊記憶，之後同主機同問題自動判成雜訊。撤回要一併刪除，否則問題照樣不再出現。
    /// 只刪那一次結案寫的（同一個人、同一個時間）；更早或別人寫的記憶不動。
    /// </summary>
    private int ForgetNoiseMarks(WorkOrderUndoCloseResult result)
    {
        if (result.ClosedStatus != IssueHandlingStatuses.KnownNoise) return 0;

        var count = 0;
        foreach (var (hostName, issueKey) in result.Members)
        {
            var mark = _noiseMarks.Get(hostName, issueKey);
            if (mark == null || mark.MarkedAt != result.ClosedAt || mark.MarkedByAccount != _currentUser.Account) continue;
            _noiseMarks.Delete(hostName, issueKey);
            count++;
        }
        return count;
    }
}
