using System.Globalization;
using System.Security.Claims;
using LogForesight.Web.Filters;
using LogForesight.Web.Models;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace LogForesight.Web.Auth;

/// <summary>
/// 登入 cookie 的逐請求驗證與未登入／拒絕存取的回應（docs/WEB-SPEC.md §6.3）。
///
/// 為什麼每個請求重查：**停用與登出是安全事件**——「這個人不該再進來了」不能等 cookie 自然到期。
/// 逐請求檢查三件事：
/// 1. 使用者仍存在且啟用（serverAdmin 不在 lf_users，跳過；它的停用手段是改設定檔並重啟——設定戳記併在工作階段版號內，改了之後舊 cookie 在第 2 項失效）；
/// 2. 工作階段版號與使用者目前的相同（登出或停用時已遞增）；
/// 3. 權限版本號與目前相同；不同就重算能力、**就地更新主體並續發 cookie**，不是踢出登入——
///    群組編輯很頻繁，每改一次就讓全員重新登入不可接受。
/// 另外自登入起超過 <see cref="SessionCookie.AbsoluteLifetime"/> 一律失效。
/// </summary>
public sealed class CookieSessionEvents : CookieAuthenticationEvents
{
    /// <summary><c>HttpContext.Items</c> 的鍵：這次請求被拒絕的原因（可直接顯示的中文），給未登入回應用</summary>
    internal const string RejectReasonKey = "lf.auth.reject-reason";

    /// <summary>
    /// <c>HttpContext.Items</c> 的鍵：驗證時讀使用者／版號的資料庫失敗（暫時性故障，不是帳號有問題）。
    /// 這個請求視為未登入，但**不清登入 cookie**（資料庫恢復後同一個 cookie 要能直接進來）；
    /// <see cref="RedirectToLogin"/> 看到標記就擲例外，交給例外出口回站台錯誤頁／API 標準信封的 500，不轉去登入頁。
    /// 不靠清除框架快取的驗證結果：錯誤頁重跑管線時拿到的是「驗證未通過」的快取，不會再碰資料庫。
    /// </summary>
    internal const string DbFailureKey = "lf.auth.db-failure";

    /// <summary>
    /// 背景輪詢（執行告示、徽章）請求帶的標頭。這類請求不代表使用者在操作，不得滑動延長閒置時限，
    /// 否則前景分頁開著就永不閒置登出（WEB-SPEC §6.1）。
    /// </summary>
    public const string BackgroundHeader = "X-Lf-Background";

    private static readonly NLog.Logger Log = NLog.LogManager.GetCurrentClassLogger();

    private readonly IUserStore _users;
    private readonly SessionVersionStore _versions;
    private readonly PermissionVersionStamp _permissionVersion;
    private readonly Services.IdentityService _identity;
    private readonly SessionPrincipalFactory _principals;

    public CookieSessionEvents(
        IUserStore users,
        SessionVersionStore versions,
        PermissionVersionStamp permissionVersion,
        Services.IdentityService identity,
        SessionPrincipalFactory principals)
    {
        _users = users;
        _versions = versions;
        _permissionVersion = permissionVersion;
        _identity = identity;
        _principals = principals;
    }

    public override async Task ValidatePrincipal(CookieValidatePrincipalContext context)
    {
        var principal = context.Principal;
        if (principal?.Identity?.IsAuthenticated != true) return;

        var now = (context.Options.TimeProvider ?? TimeProvider.System).GetUtcNow();

        if (!TryReadLong(principal, AuthClaims.UserId, out var userId)
            || !TryReadLong(principal, AuthClaims.SessionVersion, out var sessionVersion)
            || !TryReadLong(principal, AuthClaims.SessionStartedAt, out var startedSeconds))
        {
            await Reject(context, "登入資訊無效，請重新登入。");
            return;
        }

        DateTimeOffset startedAt;
        try
        {
            startedAt = DateTimeOffset.FromUnixTimeSeconds(startedSeconds);
        }
        catch (ArgumentOutOfRangeException)
        {
            await Reject(context, "登入資訊無效，請重新登入。");
            return;
        }

        if (now - startedAt > SessionCookie.AbsoluteLifetime)
        {
            await Reject(context, "登入已逾期，請重新登入。");
            return;
        }

        var isServerAdmin = principal.FindFirst(AuthClaims.ServerAdmin)?.Value == "1";
        WebUser? user = null;
        long currentSession;
        string currentVersion;
        try
        {
            if (!isServerAdmin)
            {
                user = _users.Get(userId);
                if (user == null || !user.Active)
                {
                    await Reject(context, "您的帳號已停用或不存在，請重新登入。");
                    return;
                }
            }

            currentSession = _versions.Current(isServerAdmin, user);
            currentVersion = _permissionVersion.Current.ToString(CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 資料庫讀取失敗：原文只進記錄檔。不呼叫 SignOut（不清 cookie），只讓這個請求不通過驗證。
            Log.Error(ex, "驗證登入 cookie 時讀取使用者資料失敗，本次請求視為未登入");
            context.HttpContext.Items[DbFailureKey] = true;
            context.RejectPrincipal();
            return;
        }

        if (currentSession != sessionVersion)
        {
            await Reject(context, "您已登出，請重新登入。");
            return;
        }

        // serverAdmin 的能力固定，不需更新
        if (user == null) return;

        if (!string.Equals(principal.FindFirst(AuthClaims.PermissionVersion)?.Value, currentVersion, StringComparison.Ordinal))
        {
            // 就地更新：後段的授權判斷與 ICurrentUser 立即讀到新能力；續發 cookie 讓下一個請求版號相符
            context.ReplacePrincipal(_principals.Create(_identity.CreateSessionIdentity(user), sessionVersion, startedAt));
            context.ShouldRenew = true;
        }
    }

    /// <summary>
    /// 背景輪詢請求不續發 cookie（不滑動延長）。權限版號變更時 <see cref="ValidatePrincipal"/> 的就地更新續發
    /// 走另一條（ShouldRenew），不受這裡影響——那是必要的換主體，不是活動延長。
    /// </summary>
    public override Task CheckSlidingExpiration(CookieSlidingExpirationContext context)
    {
        if (context.HttpContext.Request.Headers.ContainsKey(BackgroundHeader)) context.ShouldRenew = false;
        return Task.CompletedTask;
    }

    public override Task RedirectToLogin(RedirectContext<CookieAuthenticationOptions> context)
    {
        var http = context.HttpContext;

        // 驗證時資料庫讀取失敗：不是未登入，不能轉登入頁（使用者登入並沒有問題）；擲固定訊息的例外，
        // 由例外出口回 /api 的 500 信封或頁面的站台錯誤頁。例外不帶資料庫原文。
        if (http.Items.ContainsKey(DbFailureKey))
            throw new InvalidOperationException("驗證登入狀態時資料庫暫時無法讀取。");

        // API 與頁面待遇不同：API 回 401 信封讓前端攔截後導頁；頁面直接 302，使用者不會先看到空殼再被踢出去
        if (ApiStatusEnvelope.IsApiRequest(http.Request))
        {
            http.Response.StatusCode = StatusCodes.Status401Unauthorized;
            var message = http.Items[RejectReasonKey] as string
                ?? ApiStatusEnvelope.For(StatusCodes.Status401Unauthorized)!.Value.Message;
            return http.Response.WriteAsJsonAsync(ApiResponse<object>.Fail(ApiErrorCodes.AuthExpired, message));
        }

        // Request.Path 已扣掉掛載前綴，returnUrl 存的是 app 內路徑（前端用 appUrl 還原）；
        // 轉址目標本身要補回前綴才到得了登入頁
        var returnUrl = Uri.EscapeDataString(http.Request.Path + http.Request.QueryString);
        http.Response.Redirect($"{http.Request.PathBase}/login?returnUrl={returnUrl}");
        return Task.CompletedTask;
    }

    /// <summary>已登入但沒有權限：交給狀態碼信封出口補本文（/api），不轉去框架預設的 AccessDenied 路徑</summary>
    public override Task RedirectToAccessDenied(RedirectContext<CookieAuthenticationOptions> context)
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    }

    private static async Task Reject(CookieValidatePrincipalContext context, string message)
    {
        context.RejectPrincipal();
        context.HttpContext.Items[RejectReasonKey] = message;
        await context.HttpContext.SignOutAsync(context.Scheme.Name);
    }

    private static bool TryReadLong(ClaimsPrincipal principal, string type, out long value)
    {
        value = 0;
        return principal.FindFirst(type) is { } claim
            && long.TryParse(claim.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }
}
