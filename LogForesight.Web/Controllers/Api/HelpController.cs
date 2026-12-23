using LogForesight.Web.Auth;
using LogForesight.Web.Models;
using LogForesight.Web.Models.Dto;
using LogForesight.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace LogForesight.Web.Controllers.Api;

/// <summary>
/// 操作說明書。全登入使用者皆可見公開章節，管理員章節依能力過濾；問操作走 api/ai/questions。
/// </summary>
[ApiController]
[Route("api/help")]
[Authorize]
public class HelpController : ControllerBase
{
    private readonly HelpContentService _content;
    private readonly SetupWizardStateStore _setupState;
    private readonly ICurrentUser _currentUser;

    public HelpController(HelpContentService content, SetupWizardStateStore setupState, ICurrentUser currentUser)
    {
        _content = content;
        _setupState = setupState;
        _currentUser = currentUser;
    }

    /// <summary>manifest＋全部章節內容一次取回（總量 &lt;200KB，不值得做分節載入）。
    /// 依使用者 Capabilities 過濾可見章節；啟動精靈全部步驟完成後使用者選擇隱藏時（回饋十八輪批次H），濾掉精靈導引卡章節。</summary>
    [HttpGet("manual")]
    public ApiResponse<HelpManualDto> Manual() => ApiResponse<HelpManualDto>.Ok(_content.GetManual(_currentUser.Capabilities, _setupState.Get().Hidden));
}
