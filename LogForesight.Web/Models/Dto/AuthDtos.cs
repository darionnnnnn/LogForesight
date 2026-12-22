using System.ComponentModel.DataAnnotations;

namespace LogForesight.Web.Models.Dto;

public class LoginRequest
{
    [Required(ErrorMessage = "請輸入帳號")]
    [StringLength(256, ErrorMessage = "帳號過長")]
    public string Account { get; set; } = string.Empty;

    /// <summary>Stub 模式後端一律通過、不比對此欄位值（登入頁仍照常顯示密碼欄，只是設為選填）</summary>
    [StringLength(256, ErrorMessage = "密碼過長")]
    public string? Password { get; set; }
}

/// <summary>登入成功後回給前端的身分資訊（側欄選單與功能鈕的顯示依據）</summary>
public class CurrentUserDto
{
    public long UserId { get; set; }

    public string Account { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;

    public bool IsServerAdmin { get; set; }

    /// <summary>登入者自己的 Email（表單帶入收件人用）；沒有則 null</summary>
    public string? Email { get; set; }

    /// <summary>能力字串陣列。**前端只用來決定顯示什麼，真正的防線在後端**</summary>
    public List<string> Capabilities { get; set; } = new();

    /// <summary>是不是任一主機的負責人；前端用來決定只具 Handle 的人要不要顯示「統一標記」（只能標到自己負責的主機）。真正的範圍限制在後端</summary>
    public bool OwnsAnyHost { get; set; }

    /// <summary>尚無任何 admin 成員時為 true，前端據此提示 serverAdmin 去指派</summary>
    public bool NeedsAdminSetup { get; set; }

    /// <summary>登入後沒有 returnUrl 時的落地頁（站內相對路徑，前端以 appUrl 補前綴）</summary>
    public string LandingPath { get; set; } = "/";
}

/// <summary>登入頁初始化資訊（是否需要密碼欄）</summary>
public class LoginOptionsDto
{
    public string Provider { get; set; } = string.Empty;

    public bool RequiresPassword { get; set; }
}
