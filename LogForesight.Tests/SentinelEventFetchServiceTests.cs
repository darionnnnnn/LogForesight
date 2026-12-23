using LogForesight.Web.Services;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 詢問 AI 現場取數的節流閘（docs/archive/FEEDBACK-4-PLAN.md §5）：這裡只釘住「不符資格時
/// 提早回 null、完全不嘗試連線」的三道防線——開關關閉、非 NetIQ 主機（無 NetiqServer／
/// IpAddress）、Sentinel 設定查無資料。實際的 Sentinel HTTP 查詢行為由
/// <see cref="SentinelClient"/> 自己的測試（SentinelClientTests）覆蓋，這裡不重複。
/// </summary>
[Collection("SentinelLiveFetchCacheState")]
public class SentinelEventFetchServiceTests : IDisposable
{
    private readonly EfSqliteFixture _fixture = new();
    private readonly NetiqOptionsStore _optionsStore;
    private readonly FakeNetiqServerCatalog _catalog = new(Array.Empty<string>());
    private readonly SentinelEventFetchService _service;

    public SentinelEventFetchServiceTests()
    {
        _optionsStore = new NetiqOptionsStore(_fixture.Blob("netiq_options"));
        _service = new SentinelEventFetchService(_catalog, _optionsStore, new FakeRuleStore());
    }

    public void Dispose() => _fixture.Dispose();

    private static WebHost Host(string? netiqServer, string? ip) => new()
    {
        HostName = "SRV-A", NetiqServer = netiqServer, IpAddress = ip
    };

    [Fact]
    public async Task 開關預設關閉時回null()
    {
        var result = await _service.FetchAsync(Host("S1", "10.0.0.1"), DateTime.Today, "disk", 153, null);
        Assert.Null(result);
    }

    [Fact]
    public async Task 開關開啟但無NetiqServer時回null_本機直讀主機沒有這條路徑()
    {
        _optionsStore.Update(o => o.ChatLiveFetchEnabled = true);

        var result = await _service.FetchAsync(Host(null, "10.0.0.1"), DateTime.Today, "disk", 153, null);

        Assert.Null(result);
    }

    [Fact]
    public async Task 開關開啟但無IP時回null()
    {
        _optionsStore.Update(o => o.ChatLiveFetchEnabled = true);

        var result = await _service.FetchAsync(Host("S1", null), DateTime.Today, "disk", 153, null);

        Assert.Null(result);
    }

    [Fact]
    public async Task 開關開啟且是NetIQ主機但Sentinel設定查無資料時回null()
    {
        _optionsStore.Update(o => o.ChatLiveFetchEnabled = true);
        // _catalog 沒有註冊任何 Sentinel，GetServer("UNKNOWN") 回 null → 不嘗試連線

        var result = await _service.FetchAsync(Host("UNKNOWN", "10.0.0.1"), DateTime.Today, "disk", 153, null);

        Assert.Null(result);
    }

    /// <summary>Linux 只能以程式名稱（前綴）查，取回的是同一支程式的全部事件；要依規則挑出這個問題的，停用的規則不算</summary>
    [Fact]
    public void 挑出這個問題的訊息_Linux依規則_由新到舊()
    {
        KnownIssueRule Rule(string id, string pattern, bool enabled = true) => new()
        {
            Id = id, Platform = "linux", ProgramPattern = "sshd", MessagePatterns = new[] { pattern }, Enabled = enabled
        };
        var rules = new[] { Rule("off", "Failed", enabled: false), Rule("brute", "Failed password"), Rule("accept", "Accepted") };
        SentinelEvent Event(string time, string message, string program = "sshd") => new(new Dictionary<string, string>
        {
            [SentinelFieldMap.Timestamp] = time, [SentinelFieldMap.LinuxProgram] = program, [SentinelFieldMap.Message] = message
        });
        var events = new[]
        {
            Event("2026-12-22T01:00:00Z", "Failed password for root"), Event("2026-12-22T03:00:00Z", "Failed password for bob"),
            Event("2026-12-22T02:00:00Z", "Accepted password for bob"), Event("2026-12-22T04:00:00Z", "Connection closed"),
            Event("2026-12-22T05:00:00Z", "Failed password for eve", program: "sshd-session")
        };
        List<string> Pick(string? ruleId, IReadOnlyList<KnownIssueRule>? linuxRules) =>
            SentinelEventFetchService.PickMessages(events, SentinelFieldMap.LinuxProgram, "sshd", ruleId, linuxRules);

        Assert.Equal(new[] { "Failed password for bob", "Failed password for root" }, Pick("brute", rules));
        Assert.Equal(new[] { "Connection closed" }, Pick(null, rules));
        Assert.Empty(Pick("off", rules));
        // Windows 以事件編號查，取回的就是這個問題的
        Assert.Equal(4, Pick("brute", linuxRules: null).Count);
    }

    // ── BuildQuery：現場取數的 filter／投影欄位（docs/archive/FEEDBACK-12-PLAN.md §4.6 體檢揪出）──
    // 純函數，不需要架假 Sentinel 伺服器——這裡驗證的正是「查詢本身怎麼組」，之前完全沒被測過。

    [Theory]
    [InlineData("2001:db8::1")]
    [InlineData("10.1")]
    [InlineData("")]
    public void BuildQuery_位址不是IPv4_回不查詢的空Filter而非擲例外(string ip)
    {
        var query = SentinelEventFetchService.BuildQuery(WebHost.OsWindows, ip, "disk", 153);

        Assert.Equal(string.Empty, query.Filter);
        Assert.Empty(query.ProjectionFields);
    }

    [Fact]
    public void BuildQuery_Windows主機用EventId子句()
    {
        var query = SentinelEventFetchService.BuildQuery(WebHost.OsWindows, "10.0.0.1", "disk", 153);

        Assert.Contains($"{SentinelFieldMap.EventId}:\"153\"", query.Filter);
        Assert.Contains("repip:10.0.0.1", query.Filter);
        Assert.DoesNotContain(SentinelFieldMap.LinuxProgram + ":", query.Filter);
        Assert.Equal(SentinelFieldMap.Source, query.SourceField);
        Assert.Contains(SentinelFieldMap.Source, query.ProjectionFields);
    }

    [Fact]
    public void BuildQuery_Linux主機改用program子句不含EventId()
    {
        var query = SentinelEventFetchService.BuildQuery(WebHost.OsLinux, "10.0.0.9", "sshd", eventId: 0);

        // 不能沿用 rv40（EventId）——Linux 事件沒有這個欄位，查了只會恆 0 筆
        Assert.DoesNotContain(SentinelFieldMap.EventId, query.Filter);
        Assert.Contains($"{SentinelFieldMap.LinuxProgram}:sshd*", query.Filter);
        Assert.Contains("repip:10.0.0.9", query.Filter);
        Assert.Equal(SentinelFieldMap.LinuxProgram, query.SourceField);
        Assert.Contains(SentinelFieldMap.LinuxProgram, query.ProjectionFields);
        Assert.DoesNotContain(SentinelFieldMap.Source, query.ProjectionFields);
    }

    [Fact]
    public void BuildQuery_os比對不分大小寫()
    {
        var query = SentinelEventFetchService.BuildQuery("LINUX", "10.0.0.9", "sshd", 0);

        Assert.Contains(SentinelFieldMap.LinuxProgram, query.ProjectionFields);
    }

    [Theory]
    [InlineData("sshd (x)")]
    [InlineData("a OR b")]
    [InlineData("x*")]
    [InlineData("")]
    [InlineData("sshd\n")]
    [InlineData("sshd\r\n")]
    public void BuildQuery_Linux不安全的program不產生查詢(string source)
    {
        var query = SentinelEventFetchService.BuildQuery(WebHost.OsLinux, "10.0.0.9", source, 0);

        Assert.True(string.IsNullOrEmpty(query.Filter));
    }

    [Fact]
    public void BuildQuery_Linux安全的program含連字號與點仍產生查詢()
    {
        var query = SentinelEventFetchService.BuildQuery(WebHost.OsLinux, "10.0.0.9", "systemd-logind.x_1", 0);

        Assert.Contains($"{SentinelFieldMap.LinuxProgram}:systemd-logind.x_1*", query.Filter);
    }
}
