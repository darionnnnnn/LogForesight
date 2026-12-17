using LogForesight.Core.Analysis;
using LogForesight.Core.Models;
using LogForesight.Core.Persistence;
using LogForesight.Core.Persistence.Sql;
using LogForesight.Web.Repositories;
using LogForesight.Web.Services;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 第 82 輪批次 C6 守門（原第 80 輪 X4 探針）：報表「問題類型」熱度格的數字（問題日＝主機×問題×日）與格子下鑽目的地
/// （問題查詢預設「明細」視角，一列是一個主機日）的總筆數，單位不同，同一主機同日多個同類問題時格值大於清單筆數；畫面以單位說明交代（不改數字）。
/// 下鑽參數與前端 <c>cellDrillUrl</c> 一致：categories＝該類別、riskLevels＝高,中,低、from／to＝該桶起訖。
/// </summary>
public class ReportDrillCountGuardTests : IDisposable
{
    private readonly EfSqliteFixture _fixture = new();
    private readonly EfAnalysisRecordStore _store;
    private readonly FakeHostStore _hosts = new();
    private readonly FakeSystemSettingsService _settings = new();
    private static readonly DateTime Day = DateTime.Today.AddDays(-5);

    public ReportDrillCountGuardTests() => _store = new EfAnalysisRecordStore(_fixture.NewContext, "test");

    public void Dispose() => _fixture.Dispose();

    private static LogIssueSignature Issue(string source, int id) => new()
    {
        LogName = "System", Source = source, EventId = id, EntryType = LogEntryType.Error,
        Severity = IssueSeverity.High, Category = IssueCategory.Storage, Count = 1
    };

    [Fact]
    public void 類型熱度格數字_不小於下鑽清單總筆數_單位說明存在()
    {
        var h1 = TestData.AddHost(_hosts, "H1");
        var h2 = TestData.AddHost(_hosts, "H2");
        // H1 同一天有兩個不同的儲存問題、H2 一個：問題日 3、主機日 2
        _store.Append(new DailyAnalysisRecord
        {
            HostId = h1.HostId, Host = h1.HostName, Date = Day, RiskLevel = "高",
            TopIssues = new List<LogIssueSignature> { Issue("disk", 7), Issue("ntfs", 55) }
        });
        _store.Append(new DailyAnalysisRecord
        {
            HostId = h2.HostId, Host = h2.HostName, Date = Day, RiskLevel = "高",
            TopIssues = new List<LogIssueSignature> { Issue("disk", 7) }
        });

        var repo = new RecordRepository(_store, _hosts, new AlwaysVisibleService(_hosts), _settings);
        var service = new ReportCategoryTrendService(repo, _hosts, new AlwaysVisibleService(_hosts), _settings,
            new SummaryCache(new DataVersionStamp()), new FixedIssueExclusionSource(IssueExclusion.None));
        var dto = service.Get(Day, Day);
        var row = Assert.Single(dto.Rows);
        var bucket = dto.Buckets.Single(b => row.Cells[dto.Buckets.IndexOf(b)] > 0);
        var cell = row.Cells[dto.Buckets.IndexOf(bucket)];

        // 下鑽目的地：明細視角（RecordsController.Search）依 BuildFilter 組出的條件做 QueryPage
        var listTotal = repo.QueryPage(new RecordQueryFilter
        {
            Categories = new[] { IssueCategory.Storage },
            RiskLevels = new[] { "高", "中", "低" },
            From = DateTime.Parse(bucket.From), To = DateTime.Parse(bucket.To)
        }, 1, 50, null, false).Total;

        // 格值是問題日（3）、清單是主機日（2）：格值不得小於清單筆數，差距由兩處單位說明交代
        Assert.Equal(3, cell);
        Assert.Equal(2, listTotal);
        Assert.True(cell >= listTotal);

        var reports = ReadWeb("Views", "Pages", "Reports.cshtml");
        Assert.Contains("id=\"cat-unit-note\"", reports);
        var records = ReadWeb("Views", "Pages", "Records.cshtml");
        Assert.Contains("id=\"heat-drill-note\"", records);
        Assert.Contains("showHeatDrillNote(", ReadWeb("wwwroot", "js", "pages", "records.js"));
        Assert.Contains("HEAT_UNIT_NOTE", ReadWeb("wwwroot", "js", "pages", "reports-category.js"));
    }

    private static string ReadWeb(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        Assert.True(dir != null, "找不到 LogForesight.sln");
        return File.ReadAllText(Path.Combine(new[] { dir!.FullName, "LogForesight.Web" }.Concat(parts).ToArray()));
    }
}
