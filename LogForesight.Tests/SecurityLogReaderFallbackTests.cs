using System.Runtime.Versioning;
using System.Security;
using LogForesight.Core.Models;
using LogForesight.Core.Service;
using Xunit;
using Xunit.Abstractions;

namespace LogForesight.Tests;

/// <summary>
/// Security 以傳統 API 讀取被登錄權限擋下時改用 EventLogReader。條件只有這一種：
/// System／Application 的來源名稱在兩套 API 不同，換 API 會讓趨勢比對斷掉。
/// </summary>
public class SecurityLogReaderFallbackTests
{
    private readonly ITestOutputHelper _output;

    public SecurityLogReaderFallbackTests(ITestOutputHelper output) => _output = output;

    public static TheoryData<string, Exception, bool> Cases => new()
    {
        { "Security", new SecurityException("登錄存取被拒"), true },
        { "security", new SecurityException("登錄存取被拒"), true },
        { "System", new SecurityException("登錄存取被拒"), false },
        { "Application", new SecurityException("登錄存取被拒"), false },
        { "Security", new InvalidOperationException("記錄檔不存在"), false },
        { "Security", new UnauthorizedAccessException("頻道存取被拒"), false }
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void 只有Security被登錄權限擋下時才改用EventLogReader(string logName, Exception ex, bool expected)
        => Assert.Equal(expected, EventLogService.ShouldRetryWithReader(logName, ex));

    [Theory]
    [InlineData(typeof(SecurityException))]
    [InlineData(typeof(UnauthorizedAccessException))]
    public void 被拒的警告只要求加入群組並重新啟動(Type type)
    {
        var text = EventLogService.ReadFailureTemplate((Exception)Activator.CreateInstance(type)!);
        Assert.Contains("「Event Log Readers」群組，加入後重新啟動站台服務", text);
        Assert.DoesNotContain("登錄機碼", text);
        Assert.DoesNotContain("系統管理員", text);
    }

    /// <summary>
    /// 走得到備援的只有「不是管理員、在 Event Log Readers」的帳號，CI 與開發機都不是，執行期測試永遠碰不到這條路；
    /// 所以接線守在原始碼：被擋下時要改走 EventLogReader，而且要在一般例外之前接住。
    /// </summary>
    [Fact]
    public void 傳統讀取被擋下時改走EventLogReader()
    {
        var source = File.ReadAllText(Path.Combine(FindRepoRoot(), "LogForesight.Core", "Service", "EventLogService.cs")).Replace("\r\n", "\n");
        var start = source.IndexOf("EventLogScanResult ScanRangeClassic(", StringComparison.Ordinal);
        var retry = source.IndexOf("catch (Exception ex) when (ShouldRetryWithReader(logName, ex))", start, StringComparison.Ordinal);
        var general = source.IndexOf("catch (Exception ex)\n", start, StringComparison.Ordinal);

        Assert.True(retry > start && general > retry, "被擋下的例外要在一般例外之前接住");
        Assert.Contains("return ScanRangeModern(startDate, endDateExclusive, logName, securityExtraEventIds, keep, ct);", source[retry..general]);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        Assert.True(dir != null, "找不到 LogForesight.sln，無法定位專案根目錄");
        return dir!.FullName;
    }

    /// <summary>
    /// 換 API 的前提：同一段時間、同一份 Security，兩套 API 收進來的筆數與識別鍵完全相同。
    /// 多收 4624／4672／4634 這類每台機器都有的成功稽核，避免比到空集合。
    /// </summary>
    [SecurityLogFact]
    [SupportedOSPlatform("windows")]
    public void Security_兩套API收進來的事件與識別鍵相同()
    {
        var end = DateTime.Now.AddSeconds(-5);
        end = new DateTime(end.Year, end.Month, end.Day, end.Hour, end.Minute, end.Second, DateTimeKind.Local);
        var start = end.AddHours(-6);
        var extra = new[] { 4624, 4634, 4648, 4672, 4688, 4798, 4799, 5058, 5059, 5061 };
        var service = new EventLogService();

        var classic = service.ScanRangeClassic(start, end, "Security", extra);
        // 比對的一邊必須真的是傳統 API：被擋下時會自動改走備援，那就變成自己跟自己比
        Assert.All(classic.Entries, e => Assert.Equal(SourceEvidenceKind.LocalClassicEventLog, e.SourceEvidence!.SourceKind));
        var modern = service.ScanRangeModern(start, end, "Security", extra);

        Assert.False(modern.ReadFailed);
        var a = Keys(classic);
        var b = Keys(modern);
        _output.WriteLine($"傳統 {a.Sum(x => x.Value)} 筆、EventLogReader {b.Sum(x => x.Value)} 筆，識別鍵 {a.Count} 種");
        foreach (var x in a.OrderByDescending(x => x.Value)) _output.WriteLine($"  {x.Value} × {x.Key}");
        Assert.True(a.Count > 0, "這段時間沒有任何 Security 事件，比對沒有意義");
        Assert.Equal(a, b);
    }

    private static SortedDictionary<string, int> Keys(EventLogScanResult result) =>
        new(result.Entries.GroupBy(e => $"{e.LogName}|{e.Source}|{e.EventId}|{e.EntryType}|{e.TimeGenerated:yyyy-MM-dd HH}")
            .ToDictionary(g => g.Key, g => g.Count()), StringComparer.Ordinal);
}
