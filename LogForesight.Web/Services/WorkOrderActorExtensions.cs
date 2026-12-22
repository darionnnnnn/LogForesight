using LogForesight.Core.Models;
using LogForesight.Web.Auth;

namespace LogForesight.Web.Services;

/// <summary>目前使用者 → 交辦單操作者（協調器用）的唯一一份組法；系統身分（UserId 0）的 ActorId 為 null。
/// 發生時間取自 <paramref name="clock"/>（省略＝系統時鐘）。</summary>
public static class WorkOrderActorExtensions
{
    public static WorkOrderActor ToWorkOrderActor(this ICurrentUser currentUser, TimeProvider? clock = null) => new()
    {
        ActorId = currentUser.UserId > 0 ? currentUser.UserId : null,
        ActorAccount = currentUser.Account,
        OccurredAt = (clock ?? TimeProvider.System).LocalNow()
    };

    /// <summary>
    /// 能不能檢視這張單的唯一判定：具 Assign 或 ViewAll、處理人本人，或最近一次被改派走的原處理人（唯讀）。
    /// 單頁授權與「帶出相關單號」的回應共用，不得把看不到的單號帶給呼叫者。
    /// </summary>
    public static bool CanViewWorkOrder(this ICurrentUser currentUser, WorkOrder order) =>
        currentUser.Has(Capability.Assign) || currentUser.Has(Capability.ViewAll)
        || order.HandlerId == currentUser.UserId || order.PreviousHandlerId == currentUser.UserId;
}
