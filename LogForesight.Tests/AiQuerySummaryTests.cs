using System.Reflection;
using LogForesight.Core.Configuration;
using LogForesight.Web.Auth;
using LogForesight.Web.Controllers.Api;
using LogForesight.Web.Models.Dto;
using LogForesight.Web.Repositories;
using LogForesight.Web.Services;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 問題查詢的「AI 歸納」：帶任何一個清單條件時，送給 AI 的只有符合條件的問題，且不會拿到別組條件或別人的快取。
/// 走真的端點、查詢服務與 WebAiService，直接檢查假 AI 收到的文字。
/// </summary>
public sealed class AiQuerySummaryTests : IDisposable
{
    private static readonly DateTime Yesterday = DateTime.Today.AddDays(-1);
    private static readonly string Range = $"{Yesterday.AddDays(-6):yyyy-MM-dd}|{Yesterday:yyyy-MM-dd}";

    private readonly EfSqliteFixture _fixture = new();
    private readonly string _directory = Directory.CreateTempSubdirectory("lf-ai-summary-").FullName;
    private readonly StorageBackend _backend;
    private readonly FakeAiServer _server = new("{\"text\":\"歸納\"}");
    private readonly FakeHostStore _hosts = new();
    private readonly FakeHandlingStore _handlings = new();
    private readonly EfAnalysisRecordStore _records;
    private readonly WebAiService _webAi;
    private readonly Dictionary<string, WebHost> _byName = new();

    public AiQuerySummaryTests()
    {
        _backend = new StorageBackend(new StorageSettings { Type = "Sqlite" }, _directory);
        _records = new EfAnalysisRecordStore(_fixture.NewContext, "test");
        var settings = new FakeSystemSettingsStore();
        settings.Update(v =>
        {
            v.AiProvider = AiProviders.Local;
            v.AiBaseUrl = _server.BaseUrl;
            v.AiModel = "test-model";
        });
        _webAi = new WebAiService(new AiCacheStore(_backend.Blob("ai_cache")), settings,
            new AiUsageStore(_backend.Blob("ai_usage")), new AiRequestGate(() => 1));

        // 業務兩台：高風險日、未處理，磁碟問題；財務兩台：中風險日、處理中，服務問題
        foreach (var (name, group) in new[] { ("SALES-1", 1L), ("SALES-2", 1L), ("FIN-1", 2L), ("FIN-2", 2L) })
        {
            _byName[name] = _hosts.Upsert(new WebHost { HostName = name, GroupIds = new List<long> { group } });
            var sales = group == 1;
            _records.Append(new DailyAnalysisRecord
            {
                HostId = _byName[name].HostId, Host = name, Date = Yesterday, RiskLevel = sales ? "高" : "中", Headline = name,
                TopIssues = new List<LogIssueSignature>
                {
                    sales
                        ? new() { LogName = "System", Source = "disk", EventId = 153, Severity = IssueSeverity.High, Category = IssueCategory.Storage, Count = 3 }
                        : new() { LogName = "System", Source = "svcmgr", EventId = 7031, Severity = IssueSeverity.Medium, Category = IssueCategory.Service, Count = 2 }
                }
            });
            if (!sales) _handlings.Save(new RecordHandling { HostName = name, Date = Yesterday, Status = HandlingStatuses.InProgress, HandlerId = 5 });
        }
    }

    public void Dispose()
    {
        _server.Dispose();
        _fixture.Dispose();
        try { Directory.Delete(_directory, recursive: true); } catch (IOException) { /* SQLite 連線池可能仍占用檔案 */ }
    }

    private RecordListQueryService ListService(params string[] visible)
    {
        var visibility = new ScopedVisibility(visible.Select(n => _byName[n].HostId).ToArray());
        var systemSettings = new FakeSystemSettingsStore();
        var cases = new FakeIssueCaseStore();
        var issueHandlings = new FakeIssueHandlingStore();
        return new RecordListQueryService(
            new RecordRepository(_records, _hosts, visibility, new FakeSystemSettingsService()), _hosts, new FakeUserStore(),
            _handlings, issueHandlings, cases, systemSettings, new FakeSystemSettingsService(), visibility,
            new EfIssueAggregateQuery(_fixture.NewContext, _hosts),
            new OccurrenceStatusResolver(_hosts, issueHandlings, cases, systemSettings),
            new UserDisplayNameService(systemSettings), new NextUnhandledSequenceCache(new DataVersionStamp()),
            new FixedIssueExclusionSource(IssueExclusion.None));
    }

    private static readonly string[] Everyone = { "SALES-1", "SALES-2", "FIN-1", "FIN-2" };

    private Task Ask(RecordQuery query, long userId = 1, string[]? visible = null)
    {
        query.From ??= Range.Split('|')[0];
        query.To ??= Range.Split('|')[1];
        var controller = new AiController(
            new AiInsightService(_webAi), null!, ListService(visible ?? Everyone), null!, null!, _hosts, null!,
            new ManualAiThrottle(), new AutoAiThrottle(), FakeCurrentUser.ForUser(userId), new RecordingAuditService(),
            new FakeSystemSettingsStore(), new AiAnalysisRunState());
        return controller.QuerySummary(query);
    }

    [Fact]
    public async Task 沒帶條件時兩個跨主機問題都送出()
    {
        await Ask(new RecordQuery());

        var prompt = Assert.Single(_server.Prompts).User;
        Assert.Contains("disk (EventId 153)：2 台主機、合計 6 次", prompt);
        Assert.Contains("svcmgr (EventId 7031)：2 台主機、合計 4 次", prompt);
    }

    public static TheoryData<string, RecordQuery, bool> Conditions() => new()
    {
        { "事件編號", new RecordQuery { EventId = 153 }, true },
        { "來源", new RecordQuery { Source = "disk" }, true },
        { "群組", new RecordQuery { GroupIds = "1" }, true },
        { "類別", new RecordQuery { Categories = "Storage" }, true },
        { "風險層級", new RecordQuery { RiskLevels = "高" }, true },
        { "嚴重度門檻", new RecordQuery { Severity = "High" }, true },
        { "未處理", new RecordQuery { Statuses = "open" }, true },
        { "未指派", new RecordQuery { Unassigned = true }, true },
        { "處理中", new RecordQuery { Statuses = "in_progress" }, false },
        { "另一個群組", new RecordQuery { GroupIds = "2" }, false },
        { "狀態加群組", new RecordQuery { Statuses = "in_progress", GroupIds = "2" }, false }
    };

    [Theory]
    [MemberData(nameof(Conditions))]
    public async Task 帶條件時只送出符合條件的問題(string label, RecordQuery query, bool expectDisk)
    {
        await Ask(query);

        var prompt = Assert.Single(_server.Prompts).User;
        Assert.True(prompt.Contains("disk") == expectDisk, $"{label}：{prompt}");
        Assert.True(prompt.Contains("svcmgr") != expectDisk, $"{label}：{prompt}");
        // 兩條取數路徑（SQL 聚合／處理狀態篩選後聚合）的台數與次數口徑相同
        Assert.Contains(expectDisk ? "2 台主機、合計 6 次" : "2 台主機、合計 4 次", prompt);
    }

    [Fact]
    public async Task 逾期條件只留下逾期的主機日()
    {
        foreach (var name in new[] { "FIN-1", "FIN-2" })
            _handlings.Save(new RecordHandling { HostName = name, Date = Yesterday, Status = HandlingStatuses.InProgress, DueDate = Yesterday.AddDays(-1) });

        await Ask(new RecordQuery { Overdue = true });

        var prompt = Assert.Single(_server.Prompts).User;
        Assert.Contains("svcmgr", prompt);
        Assert.DoesNotContain("disk", prompt);
    }

    [Fact]
    public async Task 條件篩到沒有跨主機問題時不呼叫AI()
    {
        await Ask(new RecordQuery { Statuses = "resolved" });
        await Ask(new RecordQuery { HostIds = _byName["SALES-1"].HostId.ToString() });

        Assert.Equal(0, _server.Requests);
    }

    [Fact]
    public async Task 可見範圍以外的主機不計入()
    {
        await Ask(new RecordQuery(), visible: new[] { "SALES-1", "SALES-2", "FIN-1" });

        var prompt = Assert.Single(_server.Prompts).User;
        Assert.Contains("disk", prompt);
        Assert.DoesNotContain("svcmgr", prompt);
    }

    /// <summary>同樣的條件、同樣的歸納內容，可見主機不同就不共用快取；相同的人再按一次則直接命中</summary>
    [Fact]
    public async Task 快取依可見主機分開()
    {
        await Ask(new RecordQuery { GroupIds = "1" }, visible: Everyone);
        await Ask(new RecordQuery { GroupIds = "1" }, visible: Everyone);
        Assert.Equal(1, _server.Requests);

        await Ask(new RecordQuery { GroupIds = "1" }, visible: new[] { "SALES-1", "SALES-2" });
        Assert.Equal(2, _server.Requests);
    }

    /// <summary>每一個會改變結果的條件都在快取鍵裡：新增條件忘了加進 ConditionKey 時這裡會紅</summary>
    [Fact]
    public void 快取鍵涵蓋全部條件()
    {
        var service = ListService(Everyone);
        var baseline = service.ConditionKey(new RecordSearchRequest());
        var presentation = new[] { nameof(RecordSearchRequest.SortKey), nameof(RecordSearchRequest.Ascending), nameof(RecordSearchRequest.Page), nameof(RecordSearchRequest.PageSize) };

        foreach (var property in typeof(RecordSearchRequest).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (presentation.Contains(property.Name)) continue;
            var request = new RecordSearchRequest();
            property.SetValue(request, Sample(property.PropertyType));
            Assert.True(service.ConditionKey(request) != baseline, $"條件 {property.Name} 沒有進快取鍵");
        }
    }

    private static object Sample(Type type) =>
        type == typeof(List<long>) ? new List<long> { 1 }
        : type == typeof(List<string>) ? new List<string> { "x" }
        : type == typeof(string) ? "x"
        : type == typeof(DateTime?) ? new DateTime(2026, 1, 2)
        : type == typeof(int?) ? 1
        : type == typeof(bool?) || type == typeof(bool) ? true
        : throw new InvalidOperationException($"沒有準備 {type} 的樣本值");
}
