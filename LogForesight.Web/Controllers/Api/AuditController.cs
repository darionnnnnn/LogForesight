using LogForesight.Core.Models;
using LogForesight.Web.Auth;
using LogForesight.Web.Filters;
using LogForesight.Web.Models;
using LogForesight.Web.Models.Dto;
using LogForesight.Web.Services;
using Microsoft.AspNetCore.Mvc;
using static LogForesight.Web.Controllers.Api.QueryStringParsing;

namespace LogForesight.Web.Controllers.Api;

/// <summary>稽核紀錄查閱（docs/WEB-SPEC.md §9.11）。需 ViewAudit 能力（admin / serverAdmin）</summary>
[ApiController]
[Route("api/audit")]
[Permission(Capability.ViewAudit)]
public class AuditController : ControllerBase
{
    private readonly AuditQueryService _service;

    public AuditController(AuditQueryService service)
    {
        _service = service;
    }

    [HttpGet]
    public ApiResponse<AuditPageDto> Query(
        [FromQuery] string? from,
        [FromQuery] string? to,
        [FromQuery] long? userId,
        [FromQuery] string? actions,
        [FromQuery] string? targetKind,
        [FromQuery] string? result,
        [FromQuery] string? excludeActions = null,
        [FromQuery] string dir = "desc",
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50)
    {
        var (parsedFrom, parsedTo) = ParseDateRange(from, to);
        var query = new AuditQuery
        {
            From = parsedFrom,
            // 結束日期含當天：使用者選「到 7/21」的意思是包含 7/21 全天，
            // 不做這個處理的話當天的紀錄會全部查不到
            To = parsedTo is { } toDate ? InputParsing.EndOfDay(toDate) : null,
            UserId = userId,
            TargetKind = targetKind,
            Ascending = dir == "asc",
            Page = page,
            PageSize = pageSize
        };

        query.Actions = ParseStrings(actions);
        query.ExcludeActions = ParseStrings(excludeActions);

        if (!string.IsNullOrWhiteSpace(result) &&
            InputParsing.TryParseDefinedEnum<AuditResult>(result, out var auditResult))
        {
            query.Result = auditResult;
        }

        return ApiResponse<AuditPageDto>.Ok(_service.Query(query));
    }

    [HttpGet("actions")]
    public ApiResponse<Dictionary<string, string>> Actions() =>
        ApiResponse<Dictionary<string, string>>.Ok(_service.GetActionNames());
}
