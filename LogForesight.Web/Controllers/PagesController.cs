using LogForesight.Web.Auth;
using LogForesight.Web.Filters;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace LogForesight.Web.Controllers;

/// <summary>
/// 頁面殼（docs/WEB-SPEC.md §8.5）。**每個 Action 只回傳 View，不帶任何資料**——
/// 資料一律由前端 fetch 呼叫 API 取得。
///
/// 這不是為了時髦：View 沒有資料，就不存在「同一份資料有 Razor 與 API 兩個來源」
/// 的維護問題，頁面行為也全部可以從 API 層測試。
/// </summary>
[Authorize]
public class PagesController : Controller
{
    [HttpGet("/login")]
    [AllowAnonymous]
    public IActionResult Login() => View();

    [HttpGet("/")]
    public IActionResult Dashboard() => View();

    [HttpGet("/records")]
    public IActionResult Records() => View();

    /// <summary>風險日詳情。資源識別為 {hostId}/{date} 複合鍵（§7.2）</summary>
    [HttpGet("/records/{hostId:long}/{date}")]
    public IActionResult RecordDetail(long hostId, string date)
    {
        ViewData["HostId"] = hostId;
        ViewData["Date"] = date;
        return View();
    }

    [HttpGet("/hosts/{hostId:long}")]
    public IActionResult HostDetail(long hostId)
    {
        ViewData["HostId"] = hostId;
        return View();
    }

    /// <summary>處理人員工作頁（docs/archive/FEEDBACK-4-PLAN.md §6）：頁殼不限能力；資料端點只放行本人或具 Assign／ViewAll
    /// （WEB-SPEC §9.4a），其他人開到的是「只能檢視自己的交辦」空狀態</summary>
    [HttpGet("/handlers/{userId:long}")]
    public IActionResult HandlerDetail(long userId, [FromServices] ICurrentUser currentUser)
    {
        ViewData["UserId"] = userId;
        // 分頁標題與頁頭由伺服器端給：自己的頁叫「我的交辦」（與側欄一致），看別人的頁才是處理人員工作頁
        ViewData["Title"] = currentUser.IsAuthenticated && currentUser.UserId == userId ? "我的交辦" : "處理人員工作頁";
        return View();
    }

    /// <summary>交辦總覽（回饋第 47 輪）：進行中交辦單、處理人負載、待派；資料由前端呼叫 api/work-orders 取得</summary>
    [HttpGet("/work-orders")]
    [Permission(Capability.Assign, Capability.ViewAll)]
    public IActionResult WorkOrders() => View();

    /// <summary>交辦單詳情（回饋第 47 輪）：授權由 api/work-orders/{id} 逐單判定（處理人本人、Assign 或 ViewAll），頁面殼只要求登入</summary>
    [HttpGet("/work-orders/{id:long}")]
    public IActionResult WorkOrderDetail(long id)
    {
        ViewData["WorkOrderId"] = id;
        return View();
    }

    [HttpGet("/reports")]
    public IActionResult Reports() => View();

    [HttpGet("/permission-changes")]
    [Permission(Capability.ConfirmPermission)]
    public IActionResult PermissionChanges() => View();

    [HttpGet("/audit")]
    [Permission(Capability.ViewAudit)]
    public IActionResult Audit() => View();

    /// <summary>排程作業（docs/archive/FEEDBACK-6-PLAN.md §2）：DevMonitor 或 Maintain 任一即可進入——
    /// 排程設定與手動觸發屬 Maintain，執行紀錄唯讀屬 DevMonitor 既有範圍，serverAdmin 因此
    /// 也能看見執行紀錄佐證排程活著（頁內仍依能力分層顯示可編輯區塊）</summary>
    [HttpGet("/runs")]
    [Permission(Capability.DevMonitor, Capability.Maintain)]
    public IActionResult Runs() => View();

    [HttpGet("/admin/rules")]
    [Permission(Capability.Maintain)]
    public IActionResult Rules() => View();

    [HttpGet("/admin/users")]
    [Permission(Capability.Maintain)]
    public IActionResult Users() => View();

    /// <summary>
    /// 使用者詳細（docs/archive/FEEDBACK-11-PLAN.md §3）：管理視角的單一使用者全貌——
    /// 可見主機（含「為什麼看得到」）、上次登入、處理中／已處理項目、被指派歷程。
    /// 與 <see cref="HandlerDetail"/> 刻意分開：那頁是全角色的工作頁、資料以**檢視者**
    /// 可見範圍過濾；這頁以**被查看者**為準，是 Maintain 專屬的管理資訊。
    /// </summary>
    [HttpGet("/admin/users/{userId:long}")]
    [Permission(Capability.Maintain)]
    public IActionResult UserDetail(long userId)
    {
        ViewData["UserId"] = userId;
        return View();
    }

    [HttpGet("/admin/hosts")]
    [Permission(Capability.Maintain)]
    public IActionResult Hosts() => View();

    [HttpGet("/admin/groups")]
    [Permission(Capability.Maintain)]
    public IActionResult Groups() => View();

    /// <summary>問題負責與靜音（回饋十八輪批次F 建立「問題負責人」、回饋十九輪批次F 擴充機房結論）：
    /// 以 (Source,EventId) 為鍵指派跨主機的問題負責人，與主機負責人是相同概念、相同待遇——
    /// 優先於主機負責人（自動帶入處理人／郵件路由），並隱含具備第四條授權路徑（見
    /// VisibilityService／UserCapabilityResolver）。機房結論（§2 決策一）記錄機房對這個問題的
    /// 定論，AutoApply 開啟時之後新出現的主機日自動套用（見 IssueCaseCoordinator.AttachNewDay）。</summary>
    [HttpGet("/admin/issue-owners")]
    [Permission(Capability.Maintain)]
    public IActionResult IssueOwners() => View();

    [HttpGet("/admin/imports")]
    [Permission(Capability.Maintain)]
    public IActionResult Imports() => View();

    [HttpGet("/admin/netiq")]
    [Permission(Capability.Maintain)]
    public IActionResult Netiq() => View();

    [HttpGet("/admin/prtg")]
    [Permission(Capability.Maintain)]
    public IActionResult Prtg() => View();

    [HttpGet("/admin/calibration")]
    [Permission(Capability.Maintain)]
    public IActionResult Calibration() => RedirectPermanent(Url.Content("~/admin/prtg") + "#probe");

    [HttpGet("/admin/settings")]
    [Permission(Capability.Maintain)]
    public IActionResult Settings() => View();

    [HttpGet("/admin/health")]
    [Permission(Capability.Maintain)]
    public IActionResult Health() => View();

    /// <summary>操作說明書：全登入使用者皆可存取，章節內容由 API 依 Maintain 能力過濾。</summary>
    [HttpGet("/help/manual")]
    public IActionResult HelpManual() => View();

    /// <summary>首次啟動精靈（回饋十八輪批次H）：不進側欄——入口在教學文件清單第一項，
    /// 隱藏後仍可直接輸入網址到達。就緒度七步混合制（完成自動判定、跳過手動）。</summary>
    [HttpGet("/setup")]
    [Permission(Capability.Maintain)]
    public IActionResult Setup() => View();

    [HttpGet("/access-denied")]
    public IActionResult AccessDenied() => View();

    /// <summary>不存在的網址由 <see cref="NotFoundPage"/> 改派到這裡</summary>
    [HttpGet(NotFoundPage.Route)]
    public IActionResult Missing()
    {
        Response.StatusCode = StatusCodes.Status404NotFound;
        return View("NotFound");
    }

    [HttpGet("/error")]
    [AllowAnonymous]
    public IActionResult Error() => View();
}
