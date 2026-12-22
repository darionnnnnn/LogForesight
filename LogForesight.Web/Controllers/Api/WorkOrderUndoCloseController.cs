using LogForesight.Web.Auth;
using LogForesight.Web.Filters;
using LogForesight.Web.Models;
using LogForesight.Web.Models.Dto;
using LogForesight.Web.Services;
using Microsoft.AspNetCore.Mvc;

namespace LogForesight.Web.Controllers.Api;

/// <summary>撤回結案：能力＝<c>Handle</c>（同回覆）；只准該單處理人本人、當天，由服務與 Core 判定</summary>
[ApiController]
[Route("api/work-orders")]
[Permission(Capability.Handle)]
public class WorkOrderUndoCloseController : ControllerBase
{
    private readonly WorkOrderUndoCloseService _service;

    public WorkOrderUndoCloseController(WorkOrderUndoCloseService service)
    {
        _service = service;
    }

    [HttpPost("{id:long}/undo-close")]
    public ApiResponse<WorkOrderUndoCloseResultDto> UndoClose(long id, [FromBody] WorkOrderUndoCloseRequest request) =>
        ApiResponse<WorkOrderUndoCloseResultDto>.Ok(_service.UndoClose(id, request));
}
