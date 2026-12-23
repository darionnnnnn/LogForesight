using LogForesight.Core.Analysis;
using LogForesight.Web.Auth;
using LogForesight.Web.Filters;
using LogForesight.Web.Models;
using LogForesight.Web.Models.Dto;
using LogForesight.Web.Services;
using Microsoft.AspNetCore.Mvc;

namespace LogForesight.Web.Controllers.Api;

/// <summary>
/// 詢問 AI：送出一題、查進度、取消（docs/WEB-SPEC.md §9.10）。任何登入者可用，能問到什麼由備料
/// （<see cref="IAiQuestionBriefer"/>）以本人權限決定；編號只對送出的人有效。
/// </summary>
[ApiController]
[Route("api/ai/questions")]
public class AiQuestionsController : ControllerBase
{
    private readonly IWebAiService _ai;
    private readonly IAiRequestGate _gate;
    private readonly AiQuestionQueue _queue;
    private readonly IEnumerable<IAiQuestionBriefer> _briefers;
    private readonly ManualAiThrottle _throttle;
    private readonly ICurrentUser _currentUser;
    private readonly TimeProvider _time;

    public AiQuestionsController(IWebAiService ai, IAiRequestGate gate, AiQuestionQueue queue,
        IEnumerable<IAiQuestionBriefer> briefers, ManualAiThrottle throttle, ICurrentUser currentUser, TimeProvider time)
    {
        _ai = ai;
        _gate = gate;
        _queue = queue;
        _briefers = briefers;
        _throttle = throttle;
        _currentUser = currentUser;
        _time = time;
    }

    /// <summary>送出一題。順序由便宜到昂貴，前面擋下就不做後面的事：備料會查資料庫，甚至即時查 Sentinel。</summary>
    [SkipDataVersionBump]
    [HttpPost]
    public async Task<ApiResponse<AiQuestionDto>> Ask([FromBody] AskAiRequest request)
    {
        if (!_ai.Available) throw new DomainException(ApiErrorCodes.AiUnavailable, "AI 服務未設定");
        if (_gate.InteractiveCoolingDown) throw new DomainException(ApiErrorCodes.AiUnavailable, AiRequestGate.CooldownMessage);

        AiConversationRules.Validate(request.Messages);
        var briefer = _briefers.FirstOrDefault(b => b.Mode == request.Mode && (b.Page == null || b.Page == request.Page))
            ?? throw DomainException.Validation("這一頁沒有提供這種問法。");

        using var place = _queue.Reserve(_currentUser.UserId, request.Id);
        if (!_throttle.TryAcquire(_currentUser.UserId, _time.GetUtcNow().UtcDateTime, out var retryAfter))
            return AiRateLimit.Reject<AiQuestionDto>(Response, retryAfter);

        try
        {
            return ApiResponse<AiQuestionDto>.Ok(place.Submit(await briefer.BriefAsync(request, place.Cancelled)));
        }
        catch (OperationCanceledException) when (place.Cancelled.IsCancellationRequested)
        {
            throw Missing();
        }
    }

    /// <summary>查進度；45 秒沒查就視為離開並取消。前端以背景請求呼叫，不延長閒置時限。</summary>
    [HttpGet("{id}")]
    public ApiResponse<AiQuestionDto> Get(string id) =>
        ApiResponse<AiQuestionDto>.Ok(_queue.Get(_currentUser.UserId, id) ?? throw Missing());

    [SkipDataVersionBump]
    [HttpDelete("{id}")]
    public ApiResponse Cancel(string id) =>
        _queue.Cancel(_currentUser.UserId, id) ? ApiResponse.Ok() : throw Missing();

    /// <summary>別人的、過期的、不存在的編號是同一個回應，不透露編號是否存在</summary>
    private static DomainException Missing() => DomainException.NotFound(AiQuestionQueue.MissingMessage);
}
