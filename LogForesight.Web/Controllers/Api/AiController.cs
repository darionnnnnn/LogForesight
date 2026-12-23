using LogForesight.Core.Analysis;
using LogForesight.Core.Configuration;
using LogForesight.Core.Models;
using LogForesight.Core.Persistence;
using LogForesight.Web.Auth;
using LogForesight.Web.Configuration;
using LogForesight.Web.Filters;
using LogForesight.Web.Models;
using LogForesight.Web.Models.Dto;
using LogForesight.Web.Services;
using Microsoft.AspNetCore.Mvc;
using static LogForesight.Web.Controllers.Api.QueryStringParsing;

namespace LogForesight.Web.Controllers.Api;

/// <summary>
/// AI 加值層（docs/archive/HISTORY.md §6）。純加值：AI 不可用或失敗時一律回 data:null，
/// 前端據此隱藏對應 UI，其餘功能不受影響。所有查詢都經既有 Service，繼承其可見範圍過濾。
/// </summary>
[ApiController]
[Route("api/ai")]
public class AiController : ControllerBase
{
    private readonly AiInsightService _ai;
    private readonly DashboardService _dashboard;
    private readonly RecordListQueryService _recordsList;
    private readonly RecordDetailQueryService _recordsDetail;
    private readonly RiskyEventLookupService _eventLookup;
    private readonly IHostStore _hosts;
    private readonly HandlingNoteAiService _noteAi;
    private readonly ManualAiThrottle _manualThrottle;
    private readonly AutoAiThrottle _autoThrottle;
    private readonly ICurrentUser _currentUser;
    private readonly IAuditService _audit;
    private readonly ISystemSettingsStore _systemSettings;
    private readonly AiAnalysisRunState _aiRunState;
    private readonly IAiRequestGate? _aiGate;

    public AiController(
        AiInsightService ai,
        DashboardService dashboard,
        RecordListQueryService recordsList,
        RecordDetailQueryService recordsDetail,
        RiskyEventLookupService eventLookup,
        IHostStore hosts,
        HandlingNoteAiService noteAi,
        ManualAiThrottle manualThrottle,
        AutoAiThrottle autoThrottle,
        ICurrentUser currentUser,
        IAuditService audit,
        ISystemSettingsStore systemSettings,
        AiAnalysisRunState aiRunState,
        IAiRequestGate? aiGate = null)
    {
        _aiGate = aiGate;
        _ai = ai;
        _dashboard = dashboard;
        _recordsList = recordsList;
        _recordsDetail = recordsDetail;
        _eventLookup = eventLookup;
        _hosts = hosts;
        _noteAi = noteAi;
        _manualThrottle = manualThrottle;
        _autoThrottle = autoThrottle;
        _currentUser = currentUser;
        _audit = audit;
        _systemSettings = systemSettings;
        _aiRunState = aiRunState;
    }

    /// <summary>AI 是否可用——前端在渲染前先問一次，避免對每個功能各發一次註定失敗的請求。
    /// External／BatchBusy 供「AI 整理」按鈕旁的提示（內容會送外部服務、排程執行中可能較慢）。</summary>
    [HttpGet("status")]
    public ApiResponse<AiStatusDto> Status() =>
        ApiResponse<AiStatusDto>.Ok(new AiStatusDto
        {
            Available = _ai.Available,
            External = AiProviders.Normalize(_systemSettings.Get().AiProvider) != AiProviders.Local,
            BatchBusy = _aiRunState.IsRunning
        });

    /// <summary>
    /// 處理說明「AI 整理」（回饋第 50 輪批次C-3）：每使用者 60 秒 6 次節流；
    /// 每次呼叫寫一筆稽核，detail 只記長度／問題名稱／結果，**不記原文與輸出**。
    /// </summary>
    [SkipDataVersionBump]
    [HttpPost("tidy-note")]
    [Permission(Capability.Handle)]
    public async Task<ActionResult<ApiResponse<TidyNoteResponseDto>>> TidyNote([FromBody] TidyNoteRequest request)
    {
        // 只有真的會呼叫 AI 的請求才扣節流額度：太短或超長在服務內直接回提示／驗證錯誤，不該讓使用者被擋
        var trimmedLength = (request.Text ?? "").Trim().Length;
        var willCallAi = trimmedLength >= HandlingNoteAiService.MinInputChars && trimmedLength <= HandlingNoteAiService.MaxInputChars;
        if (willCallAi && !_manualThrottle.TryAcquire(_currentUser.UserId, DateTime.UtcNow, out var retryAfter))
        {
            return StatusCode(StatusCodes.Status429TooManyRequests,
                AiRateLimit.Reject<TidyNoteResponseDto>(Response, retryAfter));
        }

        var inputLength = (request.Text ?? "").Trim().Length;
        var result = await _noteAi.TidyAsync(request.Text ?? "", request.IssueLabel, request.HostCount);

        var outcome = result.TooShort ? "too_short"
            : result.Unavailable ? "unavailable"
            : result.Failed ? "failed"
            : result.Truncated ? "truncated"
            : "ok";
        _audit.Record(AuditActions.AiNoteTidy, $"AI 整理處理說明（{inputLength} 字，結果 {outcome}）",
            detail: new { InputLength = inputLength, IssueLabel = request.IssueLabel, Outcome = outcome });

        return ApiResponse<TidyNoteResponseDto>.Ok(new TidyNoteResponseDto
        {
            Text = result.Text,
            Truncated = result.Truncated,
            TooShort = result.TooShort,
            Unavailable = result.Unavailable,
            Failed = result.Failed
        });
    }

    /// <summary>儀表板今日焦點（W1-1）</summary>
    [HttpGet("today-focus")]
    public async Task<ApiResponse<AiFocusDto?>> TodayFocus([FromQuery] int? days)
    {
        if (!_ai.Available) return ApiResponse<AiFocusDto?>.Ok(null);
        // 冷卻中（CU-4）：AI 剛連不上，這次一定不會送請求，不必先算整份儀表板摘要再被冷卻擋下——
        // 摘要快取未命中時要好幾秒，多人同時開儀表板就是每人各等一次。回 null 與冷卻擋下的結果相同
        if (_aiGate?.InteractiveCoolingDown == true) return ApiResponse<AiFocusDto?>.Ok(null);
        var dashboard = _dashboard.GetSummary(DashboardController.ClampDays(days));
        var gate = AiRateLimit.Gate(_autoThrottle, _currentUser.UserId);
        var focus = await _ai.TodayFocusAsync(dashboard, gate.BeforeCall);
        return gate.Rejected ? AiRateLimit.Reject<AiFocusDto?>(Response, gate.RetryAfter) : ApiResponse<AiFocusDto?>.Ok(focus);
    }

    /// <summary>查詢結果 AI 歸納（W1-2）：跨主機同簽章聚類 → AI 講白話</summary>
    [HttpGet("query-summary")]
    public async Task<ApiResponse<AiTextDto?>> QuerySummary(
        [FromQuery] string? hostIds, [FromQuery] string? from, [FromQuery] string? to,
        [FromQuery] string? riskLevels, [FromQuery] string? categories)
    {
        if (!_ai.Available) return ApiResponse<AiTextDto?>.Ok(null);

        var (parsedFrom, parsedTo) = ParseDateRange(from, to);
        var request = new RecordSearchRequest
        {
            HostIds = ParseLongs(hostIds),
            From = parsedFrom,
            To = parsedTo,
            RiskLevels = ParseStrings(riskLevels),
            Categories = ParseStrings(categories)
        };
        var clusters = _recordsList.ClusterSignatures(request);
        var salt = $"{from}|{to}|{riskLevels}|{categories}|{hostIds}";
        var gate = AiRateLimit.Gate(_autoThrottle, _currentUser.UserId);
        var summary = await _ai.SummarizeQueryAsync(clusters, salt, gate.BeforeCall);
        return gate.Rejected ? AiRateLimit.Reject<AiTextDto?>(Response, gate.RetryAfter) : ApiResponse<AiTextDto?>.Ok(summary);
    }

    /// <summary>詳情頁單一問題的 AI 判讀（W2）</summary>
    [HttpGet("interpret-issue")]
    public async Task<ApiResponse<AiTextDto?>> InterpretIssue(
        [FromQuery] long hostId, [FromQuery] string date, [FromQuery] string issueKey)
    {
        if (!_ai.Available) return ApiResponse<AiTextDto?>.Ok(null);

        var parsedDate = ParseRequiredDate(date);
        var detail = _recordsDetail.GetDetail(hostId, parsedDate);
        var issue = detail.TopIssues.FirstOrDefault(i => IssueSignatureKeyComparer.Instance.Equals(i.IssueKey, issueKey));
        if (issue == null) return ApiResponse<AiTextDto?>.Ok(null);

        var gate = AiRateLimit.Gate(_manualThrottle, _currentUser.UserId);
        var text = await _ai.InterpretIssueAsync(issue, detail.HostName, detail.Date, _hosts.Get(hostId)?.Os, gate.BeforeCall);
        return gate.Rejected ? AiRateLimit.Reject<AiTextDto?>(Response, gate.RetryAfter) : ApiResponse<AiTextDto?>.Ok(text);
    }

    /// <summary>
    /// 詳情頁對話（R7 精簡版）：單一問題為範圍，不持久化，client 每輪送完整歷史。
    /// 授權與 context 完全複用 GetDetail（同 interpret-issue），不信任 client 帶來的內容以外欄位——
    /// 輪數、角色交錯、單則長度一律伺服器端強制，不只是前端 UX 限制。
    /// </summary>
    [SkipDataVersionBump]
    [HttpPost("chat")]
    public async Task<ApiResponse<AiTextDto?>> Chat([FromBody] ChatRequest request)
    {
        if (!_ai.Available) return ApiResponse<AiTextDto?>.Ok(null);

        var parsedDate = ParseRequiredDate(request.Date);
        var detail = _recordsDetail.GetDetail(request.HostId, parsedDate);
        if (detail.TopIssues.Count == 0) return ApiResponse<AiTextDto?>.Ok(null);

        AiConversationRules.Validate(request.Messages);

        // 對話沒有快取，通過驗證、確定要呼叫 AI（含第一輪的現場事件查詢）時才扣額
        if (!_manualThrottle.TryAcquire(_currentUser.UserId, DateTime.UtcNow, out var chatRetryAfter))
            return AiRateLimit.Reject<AiTextDto?>(Response, chatRetryAfter);

        // 舊的 IssueKey 併入 FocusKeys 最前面
        var focusKeys = new List<string>();
        if (!string.IsNullOrWhiteSpace(request.IssueKey)) focusKeys.Add(request.IssueKey);
        if (request.FocusKeys != null) focusKeys.AddRange(request.FocusKeys.Where(k => !string.IsNullOrWhiteSpace(k)));

        // 焦點、報告、現場事件與提示只有一份（RecordDetailAiBriefer），與 POST /api/ai/questions 共用
        var briefer = new RecordDetailAiBriefer(_recordsDetail, _eventLookup, _hosts);
        var brief = await briefer.BriefAsync(detail, request.HostId, parsedDate, focusKeys, request.Messages, CancellationToken.None);
        return ApiResponse<AiTextDto?>.Ok(await _ai.ChatAsync(brief));
    }
}
