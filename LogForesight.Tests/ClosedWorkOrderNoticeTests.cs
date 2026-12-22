using LogForesight.Web.Auth;
using LogForesight.Web.Models;
using LogForesight.Web.Models.Dto;
using Xunit;

namespace LogForesight.Tests;

/// <summary>在風險日詳情改了屬於已結案交辦單的某一天：回應帶出那張單，讓畫面說明「只改了這一天」</summary>
public class ClosedWorkOrderNoticeTests
{
    private readonly UndoCloseWorld _w = new();
    private ICurrentUser Alice => UndoCloseWorld.As(_w.Alice, Capability.Handle);
    private ICurrentUser Boss => UndoCloseWorld.As(_w.Bob, Capability.Handle, Capability.Assign, Capability.ViewAll);

    private List<ClosedWorkOrderNoticeDto> Mark(string status, ICurrentUser? user = null, int eventId = 153, DateTime? day = null) =>
        _w.Marks(user ?? Alice).SetIssueStatus(_w.Host("H1").HostId, day ?? UndoCloseWorld.D2,
            new SetIssueStatusRequest { IssueKey = UndoCloseWorld.Key(eventId), Status = status, Note = "n" }).ClosedWorkOrders;

    private long ClosedOrder(int eventId = 153, string status = IssueHandlingStatuses.FalsePositive, params string[] hosts)
    {
        var order = _w.Order(_w.Alice, eventId, IssueSeverity.High, hosts.Length == 0 ? new[] { "H1" } : hosts);
        _w.Reply(order, _w.Alice, status);
        _w.Tick();
        return order;
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public void 單筆_帶單號與結案狀態_過了當天不能撤回_案件與單不變(int daysLater, bool canUndo)
    {
        var order = ClosedOrder();
        _w.Clock.Advance(TimeSpan.FromDays(daysLater));

        var notice = Assert.Single(Mark(IssueHandlingStatuses.InProgress));

        Assert.Equal((order, true, IssueHandlingStatuses.FalsePositive, "誤報", canUndo),
            (notice.WorkOrderId, notice.WorkOrderClosed, notice.ClosedStatus, notice.ClosedStatusText, notice.CanUndo));
        Assert.NotNull(_w.Orders.Get(order)!.ClosedAt);
        Assert.Null(_w.Cases.GetOpen("H1", UndoCloseWorld.Key()));
    }

    [Theory]
    [InlineData("")]
    [InlineData(IssueHandlingStatuses.Resolved)]
    public void 清除標記或改成別的結案狀態也帶(string status)
    {
        ClosedOrder();
        Assert.Single(Mark(status));
    }

    [Fact]
    public void 改成同一結案狀態_沒有案件_有進行中案件_已取消_都不帶()
    {
        ClosedOrder();
        Assert.Empty(Mark(IssueHandlingStatuses.FalsePositive));
        Assert.Empty(Mark(IssueHandlingStatuses.InProgress, eventId: 154));   // 沒有任何案件

        var open = _w.Order(_w.Alice, 154, IssueSeverity.High, "H1");
        Assert.Empty(Mark(IssueHandlingStatuses.Escalated, eventId: 154));
        _w.Coordinator.Cancel(open, "派錯", new WorkOrderActor { ActorAccount = "boss", OccurredAt = _w.Tick() });
        Assert.Empty(Mark(IssueHandlingStatuses.InProgress, eventId: 154));
    }

    [Fact]
    public void 結案後同問題又有新的進行中案件_不帶()
    {
        ClosedOrder();
        _w.Cases.Save(new IssueCase { CaseId = "new", HostName = "H1", IssueKey = UndoCloseWorld.Key(), Status = IssueHandlingStatuses.InProgress,
            HandlerId = _w.Alice.UserId, CreatedAt = _w.Tick(), FirstLinkedDate = UndoCloseWorld.Today, LastLinkedDate = UndoCloseWorld.Today });
        Assert.Empty(Mark(IssueHandlingStatuses.InProgress));
    }

    [Fact]
    public void 看不到單的人不帶單號_管理者帶但不能撤回()
    {
        ClosedOrder();
        Assert.Empty(Mark(IssueHandlingStatuses.InProgress, UndoCloseWorld.As(_w.Bob, Capability.Handle), day: UndoCloseWorld.D1));
        Assert.False(Assert.Single(Mark(IssueHandlingStatuses.InProgress, Boss)).CanUndo);
    }

    [Fact]
    public void 單還在進行只有這台結案_標明不是整張單()
    {
        var order = _w.Order(_w.Alice, 153, IssueSeverity.High, "H1", "H2");
        _w.Coordinator.Reply(order, new[] { _w.Cases.GetOpen("H1", UndoCloseWorld.Key())!.CaseId }, IssueHandlingStatuses.Resolved, "n", null,
            new WorkOrderActor { ActorId = _w.Alice.UserId, ActorAccount = _w.Alice.Account, OccurredAt = _w.Tick() });
        _w.Tick();
        var notice = Assert.Single(Mark(IssueHandlingStatuses.InProgress));
        Assert.Equal((order, false, true), (notice.WorkOrderId, notice.WorkOrderClosed, notice.CanUndo));
    }

    [Fact]
    public void 批次_各張單各帶一筆()
    {
        var a = ClosedOrder(153);
        var b = ClosedOrder(154, IssueHandlingStatuses.Resolved);

        var result = _w.Marks(Alice).SetIssueStatusBatch(_w.Host("H1").HostId, UndoCloseWorld.D2, new BatchSetIssueStatusRequest
        {
            IssueKeys = new() { UndoCloseWorld.Key(153), UndoCloseWorld.Key(154) }, Status = IssueHandlingStatuses.InProgress
        });

        Assert.Equal(new[] { (a, "誤報", true), (b, "已處理", true) },
            result.ClosedWorkOrders.Select(x => (x.WorkOrderId, x.ClosedStatusText, x.CanUndo)));
    }

    [Fact]
    public void 控制器宣告的型別就是帶單號的實際型別()
    {
        var types = typeof(LogForesight.Web.Services.IssueHandlingCommandService).Assembly.GetTypes()
            .Where(t => t.Name.EndsWith("Controller", StringComparison.Ordinal))
            .SelectMany(t => t.GetMethods()).Where(m => m.Name is "SetIssueStatus" or "SetIssueStatusBatch")
            .Select(m => m.ReturnType.ToString()).ToList();
        Assert.Contains(types, t => t.Contains(nameof(IssueStatusResultDto)) && !t.Contains(nameof(BatchIssueStatusResultDto)));
        Assert.Contains(types, t => t.Contains(nameof(BatchIssueStatusResultDto)));
    }
}
