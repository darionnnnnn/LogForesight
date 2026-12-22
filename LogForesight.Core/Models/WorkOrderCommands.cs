namespace LogForesight.Core.Models;

/// <summary>交辦單的一個成員：一台主機 × 一個問題簽章（呼叫端已解析好主機名與完整簽章）</summary>
public sealed class WorkOrderMember
{
    public string HostName { get; set; } = string.Empty;

    /// <summary>完整四段或五段簽章（<see cref="IssueSignatureKey.For"/>）</summary>
    public string IssueKey { get; set; } = string.Empty;

    public string IssueLabel { get; set; } = string.Empty;

    /// <summary>使用者操作所在的風險日；新案件的 First/LastLinkedDate 以它的日期起算</summary>
    public DateTime TriggerDate { get; set; }

    /// <summary>
    /// 明確要求重開：這個成員的觸發日即使已被標成結案類，建案時也要改回處理中（<see cref="CaseDayIntent.TriggerDate"/>）。
    /// false（預設）時，候選日全是結案類的新成員會被協調器歸入「已結案」略過，不建出沒有逐日列的案件。
    /// </summary>
    public bool Reopen { get; set; }
}

/// <summary>操作者與操作時間（寫入案件、逐日歷程、交辦單事件共用同一份）</summary>
public sealed class WorkOrderActor
{
    public long? ActorId { get; set; }

    public string ActorAccount { get; set; } = string.Empty;

    public DateTime OccurredAt { get; set; }
}

/// <summary>建立交辦單的請求（同處理人同問題已有進行中單時改為追加）</summary>
public sealed class WorkOrderCreateRequest
{
    public string Source { get; set; } = string.Empty;

    public int EventId { get; set; }

    public string IssueLabel { get; set; } = string.Empty;

    public long HandlerId { get; set; }

    /// <summary><see cref="WorkOrderOrigins"/> 值域</summary>
    public string Origin { get; set; } = WorkOrderOrigins.Manual;

    /// <summary><see cref="WorkOrderScopes"/> 值域</summary>
    public string ScopeKind { get; set; } = WorkOrderScopes.Hosts;

    public List<long> ScopeGroupIds { get; set; } = new();

    public bool AutoAttach { get; set; }

    public string? Note { get; set; }

    public DateTime? DueDate { get; set; }

    /// <summary>成員已由他人處理中時是否改派過來；false＝略過並回報衝突</summary>
    public bool ReassignConflicts { get; set; }

    public List<WorkOrderMember> Members { get; set; } = new();

    public WorkOrderActor Actor { get; set; } = new();
}

/// <summary>成員處理時略過的衝突：該主機該問題已由他人處理中</summary>
public sealed class WorkOrderConflict
{
    public string HostName { get; set; } = string.Empty;

    public string IssueKey { get; set; } = string.Empty;

    public long? HandlerId { get; set; }
}

/// <summary>成員處理時略過的已結案成員：沒有任何可寫入的逐日列（候選日全是結案類），且呼叫端沒有要求重開</summary>
public sealed class WorkOrderClosedMember
{
    public string HostName { get; set; } = string.Empty;

    public string IssueKey { get; set; } = string.Empty;
}

/// <summary>成員處理時略過的超長問題鍵：簽章長度超過案件／逐日處理列欄位上限，不建立案件也不寫處理紀錄</summary>
public sealed class WorkOrderOverlongMember
{
    public string HostName { get; set; } = string.Empty;

    public string IssueLabel { get; set; } = string.Empty;

    /// <summary>該成員問題鍵的實際長度</summary>
    public int KeyLength { get; set; }

    /// <summary>欄位長度上限（取案件與逐日處理列兩者較小者）</summary>
    public int MaxLength { get; set; }
}

/// <summary>建單／追加的結果</summary>
public sealed class WorkOrderMemberOutcome
{
    public long WorkOrderId { get; set; }

    /// <summary>false＝同處理人同問題已有進行中單，本次併入該單</summary>
    public bool CreatedOrder { get; set; }

    public int NewCases { get; set; }

    /// <summary>同處理人既有進行中案件（原本無單或屬別張單）改連到本單的數量</summary>
    public int LinkedExisting { get; set; }

    public int Reassigned { get; set; }

    public List<WorkOrderConflict> SkippedConflicts { get; set; } = new();

    /// <summary>問題鍵超過欄位上限而未建立案件的成員（不截斷：截斷後的鍵會撞到別筆或永遠對不上）</summary>
    public List<WorkOrderOverlongMember> SkippedOverlong { get; set; } = new();

    /// <summary>沒有可寫入逐日列、也沒要求重開而略過的成員（不建案件）</summary>
    public List<WorkOrderClosedMember> SkippedClosed { get; set; } = new();

    public CaseDaySubmitResult DaySync { get; set; }
}

/// <summary>改派／拆單的結果</summary>
public sealed class WorkOrderMoveResult
{
    /// <summary>成員最後所在的單（改派無目標單時就是原單）</summary>
    public long TargetWorkOrderId { get; set; }

    public bool MergedIntoExisting { get; set; }

    public int MovedCases { get; set; }

    /// <summary>原處理人（供呼叫端寄移交信）</summary>
    public long PreviousHandlerId { get; set; }
}

/// <summary>取消／代為結案的結果</summary>
public sealed class WorkOrderCloseResult
{
    public int ClosedCases { get; set; }

    public CaseDaySubmitResult DaySync { get; set; }

    public long HandlerId { get; set; }
}

/// <summary>退回處理人的結果</summary>
public sealed class WorkOrderReturnResult
{
    public int ReturnedCases { get; set; }

    public CaseDaySubmitResult DaySync { get; set; }

    public long HandlerId { get; set; }
}

/// <summary>
/// 已結案的成員所屬的交辦單（<c>WorkOrderCoordinator.ClosedOrderOfCase</c>）：手動改單日後提示「單仍是結案」用。
/// <c>CanUndo</c>＝詢問的使用者現在能在單上撤回這個成員的結案。
/// </summary>
public sealed record ClosedCaseOrder(WorkOrder Order, string ClosedStatus, bool CanUndo);

/// <summary>撤回結案的結果</summary>
public sealed class WorkOrderUndoCloseResult
{
    /// <summary>被撤回的成員（主機, 問題鍵）</summary>
    public required IReadOnlyList<(string HostName, string IssueKey)> Members { get; init; }

    /// <summary>撤回前的結案狀態（同一批結案的狀態相同）</summary>
    public required string ClosedStatus { get; init; }

    /// <summary>被撤回的那一次結案時間</summary>
    public DateTime ClosedAt { get; init; }

    /// <summary>單因撤回由結案變回進行中</summary>
    public bool WorkOrderReopened { get; init; }

    public CaseDaySubmitResult DaySync { get; init; }
}

/// <summary>處理人回覆的結果</summary>
public sealed class WorkOrderReplyResult
{
    public int Cases { get; set; }

    /// <summary>本次寫入成員的不重複主機鍵（呼叫端算「幾台」，跨單回覆時取聯集）</summary>
    public IReadOnlyList<string> HostKeys { get; set; } = Array.Empty<string>();

    /// <summary>回覆後成員全結案、單因而結案</summary>
    public bool WorkOrderClosed { get; set; }

    public CaseDaySubmitResult DaySync { get; set; }
}
