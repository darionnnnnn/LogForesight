using System.ComponentModel;
using System.Diagnostics;
using System.Security;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 平台判定與略過原因的唯一點。非 Windows 時，真的呼叫 Windows 專屬 API（ACL、Event Log、AD…）的測試略過，
/// 其餘（只是 new 物件、走純邏輯或注入 isWindows 的分支）照常執行。
/// </summary>
public static class WindowsPlatform
{
    public const string SkipText = "需要 Windows 平台（此測試會呼叫 Windows 專屬 API）";

    /// <summary>非 Windows 回傳略過原因，Windows 回傳 null；<paramref name="isWindows"/> 可注入以便測試。</summary>
    internal static string? SkipReason(bool isWindows) => isWindows ? null : SkipText;
}

/// <summary>只在 Windows 執行的 <see cref="FactAttribute"/>，非 Windows 時 <c>Skip</c> 附原因。</summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        Skip = WindowsPlatform.SkipReason(OperatingSystem.IsWindows());
    }
}

/// <summary>要以傳統 API 讀得到 Security 記錄檔（系統管理員）才執行；讀不到就略過並說明，不當成通過。</summary>
public sealed class SecurityLogFactAttribute : FactAttribute
{
    public SecurityLogFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = WindowsPlatform.SkipText;
            return;
        }
        try
        {
            using var log = new EventLog("Security");
            _ = log.Entries.Count;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or InvalidOperationException or Win32Exception)
        {
            Skip = "目前的帳號以傳統 API 讀不到 Security 記錄檔（要用系統管理員執行），無法比對兩套 API";
        }
    }
}

/// <summary>只在 Windows 執行的 <see cref="TheoryAttribute"/>，非 Windows 時 <c>Skip</c> 附原因。</summary>
public sealed class WindowsTheoryAttribute : TheoryAttribute
{
    public WindowsTheoryAttribute()
    {
        Skip = WindowsPlatform.SkipReason(OperatingSystem.IsWindows());
    }
}
