using LogForesight.Web.Auth;
using LogForesight.Web.Repositories;
using LogForesight.Web.Models.Dto;
using LogForesight.Web.Services;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// docs/archive/HISTORY.md #6：報表新增的管理者指標（TotalHosts／Handling）。
/// 與 <see cref="RecordQueryServiceSearchTests"/> 同一套慣例——串接真正的
/// EfAnalysisRecordStore＋RecordRepository，而非重新實作一份簡化邏輯。
/// </summary>
public class ReportServiceTests : IDisposable
{
    private readonly EfSqliteFixture _fixture = new();
    private readonly EfAnalysisRecordStore _recordStore;
    private readonly FakeHostStore _hosts = new();
    private readonly FakeUserStore _users = new();
    private readonly EfRecordHandlingStore _handlingStore;
    private readonly EfIssueHandlingStore _issueHandlingStore;
    private readonly FakeIssueCaseStore _caseStore = new();
    private readonly FakeSystemSettingsStore _settingsStore = new();
    private readonly FakeSystemSettingsService _severityVisibility = new();
    private readonly RecordRepository _repository;
    private readonly HandlingHistoryQueryService _handling;
    private readonly ReportService _service;

    public ReportServiceTests()
    {
        _recordStore = new EfAnalysisRecordStore(_fixture.NewContext, "test");
        _handlingStore = new EfRecordHandlingStore(_fixture.NewContext, new EfJsonLogStore(_fixture.NewContext, "handling"));
        _issueHandlingStore = new EfIssueHandlingStore(_fixture.NewContext);
        var visibility = new AlwaysVisibleService(_hosts);
        _repository = new RecordRepository(_recordStore, _hosts, visibility, _severityVisibility);

        var progress = new HandlingProgressCalculator(_issueHandlingStore, _handlingStore, _caseStore, _settingsStore, new FixedIssueExclusionSource(IssueExclusion.None));

        // 排行／風險類型分布自 P4 起走 SQL 端投影（lf_top_issues），與儀表板查詢共用同一份
        // EF fixture。實作，讓「排行只含可見主機」這類測試測得到下推路徑
        var aggregates = new EfIssueAggregateQuery(_fixture.NewContext, _hosts);

        _handling = new HandlingHistoryQueryService(
            _handlingStore, _issueHandlingStore, _caseStore, _hosts, _users, visibility, _settingsStore, _repository, progress, new DayTodoCalculator(_handlingStore, _issueHandlingStore, _hosts, _settingsStore, _recordStore, aggregates, new FixedIssueExclusionSource(IssueExclusion.None)),
            new UserDisplayNameService(_settingsStore), new FixedIssueExclusionSource(IssueExclusion.None));

        var issueRanking = new IssueRankingBuilder(aggregates, _hosts, new FixedIssueExclusionSource(IssueExclusion.None));

        _service = new ReportService(_repository, _hosts, visibility, _handling, issueRanking, _settingsStore, aggregates, _severityVisibility, new SummaryCache(new DataVersionStamp()), new FixedIssueExclusionSource(IssueExclusion.None), new LogForesight.Core.Persistence.Sql.SqlPerformanceMonitor());
    }

    public void Dispose() => _fixture.Dispose();

    /// <summary>以指定的可見範圍組裝報表服務（其餘與建構子同一組 store 與聚合查詢）</summary>
    private ReportService ServiceWithVisibility(IVisibilityService visibility)
    {
        var repository = new RecordRepository(_recordStore, _hosts, visibility, _severityVisibility);
        var progress = new HandlingProgressCalculator(_issueHandlingStore, _handlingStore, _caseStore, _settingsStore, new FixedIssueExclusionSource(IssueExclusion.None));
        var aggregates = new EfIssueAggregateQuery(_fixture.NewContext, _hosts);
        var handling = new HandlingHistoryQueryService(
            _handlingStore, _issueHandlingStore, _caseStore, _hosts, _users, visibility, _settingsStore, repository, progress, new DayTodoCalculator(_handlingStore, _issueHandlingStore, _hosts, _settingsStore, _recordStore, aggregates, new FixedIssueExclusionSource(IssueExclusion.None)),
            new UserDisplayNameService(_settingsStore), new FixedIssueExclusionSource(IssueExclusion.None));
        var issueRanking = new IssueRankingBuilder(aggregates, _hosts, new FixedIssueExclusionSource(IssueExclusion.None));
        return new ReportService(repository, _hosts, visibility, handling, issueRanking, _settingsStore, aggregates, _severityVisibility, new SummaryCache(new DataVersionStamp()), new FixedIssueExclusionSource(IssueExclusion.None), new LogForesight.Core.Persistence.Sql.SqlPerformanceMonitor());
    }

    private WebHost AddHost(string name) => TestData.AddHost(_hosts, name);

    /// <summary>
    /// 受限可見範圍（兩台主機各有高風險紀錄、只授權其中一台）：KPI、趨勢、主機排行與問題排行只算授權那台。
    /// 用 <see cref="HostScopedVisibility"/> 而不是 <see cref="AlwaysVisibleService"/>（後者對誰都回全部主機，
    /// 這類測試用它永遠看不到洩漏）。另一台主機的紀錄刻意比授權那台多，漏套範圍時數字會明顯偏大。
    /// </summary>
    [Fact]
    public void GetSummary_受限可見範圍_KPI趨勢排行只算授權的主機()
    {
        var allowed = AddHost("ALLOWED");
        var hidden = AddHost("HIDDEN");
        var allowedIssue = new LogIssueSignature { LogName = "System", Source = "allowed-src", EventId = 11, Severity = IssueSeverity.High, Count = 1 };
        var hiddenIssue = new LogIssueSignature { LogName = "System", Source = "hidden-src", EventId = 22, Severity = IssueSeverity.High, Count = 1 };
        AddRecord(allowed, DateTime.Today, "高", allowedIssue);
        AddRecord(allowed, DateTime.Today.AddDays(-1), "高", allowedIssue);
        AddRecord(hidden, DateTime.Today, "高", hiddenIssue);
        AddRecord(hidden, DateTime.Today.AddDays(-1), "高", hiddenIssue);
        AddRecord(hidden, DateTime.Today.AddDays(-2), "高", hiddenIssue);

        // 對照組：不限範圍時兩台都算（證明資料與判準比得到東西）
        var all = _service.GetSummary(DateTime.Today.AddDays(-6), DateTime.Today);
        Assert.Equal(5, all.Kpi.HighRiskDays);
        Assert.Equal(2, all.Kpi.AffectedHosts);

        var scoped = ServiceWithVisibility(new HostScopedVisibility(_hosts, allowed.HostId))
            .GetSummary(DateTime.Today.AddDays(-6), DateTime.Today);

        Assert.Equal(2, scoped.Kpi.HighRiskDays);
        Assert.Equal(1, scoped.Kpi.AffectedHosts);
        Assert.Equal("ALLOWED", Assert.Single(scoped.HostRanking).HostName);
        Assert.Equal(2, scoped.Trend.Sum(t => t.HighRisk));
        Assert.DoesNotContain(scoped.IssueRanking, i => i.Source == "hidden-src");
        Assert.Contains(scoped.IssueRanking, i => i.Source == "allowed-src");
    }

    /// <summary>「前期沒有資料」與「前期是 0」要分得出來：前者是整段沒有分析紀錄，不是沒有風險日</summary>
    [Theory]
    [InlineData(null, "all", true)]      // 前期沒有任何紀錄
    [InlineData("低", "all", false)]     // 有紀錄、沒有高中風險日：前期 0
    [InlineData("高", "all", false)]
    [InlineData(null, "open", true)]     // 顯示範圍走記憶體路徑，判定相同
    [InlineData("低", "open", false)]
    public void GetSummary_前期有沒有資料(string? previousRiskLevel, string scope, bool noData)
    {
        var host = AddHost("H1");
        AddRecord(host, DateTime.Today, "高");
        if (previousRiskLevel != null) AddRecord(host, DateTime.Today.AddDays(-8), previousRiskLevel);

        var summary = _service.GetSummary(DateTime.Today.AddDays(-6), DateTime.Today, scope);

        Assert.Equal(noData, summary.ComparisonNoData);
    }

    // ── CSV 匯出（F20-4） ────────────────────────────────────────────────────

    [Fact]
    public void CSV_問題表有vs基準欄()
    {
        AddRecord(AddHost("HOST-A"), DateTime.Today, "高", Issue("disk", 7, IssueSeverity.High, 1));

        var table = _service.GetCsvTable(ReportCsv.TableIssues, DateTime.Today.AddDays(-6), DateTime.Today);

        var column = table.Columns.ToList().IndexOf("vs 基準");
        Assert.True(column >= 0, "缺少「vs 基準」欄");
        Assert.Equal("新問題，無基準", table.Rows.Single()[column]);
    }

    /// <summary>措辭與四捨五入和前端 issueBaselineText 共用同一份案例</summary>
    [Fact]
    public void CSV_基準說明和前端共用案例()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(
            Path.Combine(dir!.FullName, "LogForesight.Tests", "JsBehavior", "baseline-text-cases.json")));
        static double? Number(System.Text.Json.JsonElement e) => e.ValueKind == System.Text.Json.JsonValueKind.Null ? null : e.GetDouble();

        foreach (var c in doc.RootElement.EnumerateArray())
            Assert.Equal(c.GetProperty("want").GetString(), ReportCsv.BaselineText(new IssueRankingDto
            {
                BaselineOccurrenceDays = c.GetProperty("days").GetInt32(),
                BaselineMedianHostCount = Number(c.GetProperty("median")),
                BaselineLatestHostCount = (int?)Number(c.GetProperty("latest")),
                BaselineDeviationMultiplier = Number(c.GetProperty("multiplier"))
            }));
    }

    [Fact]
    public void CSV_主機排行是整份清單_不是Top10_且與總覽同一份排序()
    {
        for (var i = 1; i <= 13; i++)
            AddRecord(AddHost($"H{i:D2}"), DateTime.Today, "高");
        var from = DateTime.Today.AddDays(-6);
        var summary = _service.GetSummary(from, DateTime.Today);
        Assert.Equal(10, summary.HostRanking.Count);
        Assert.Equal(13, summary.RankedHostCount);

        var table = _service.GetCsvTable(ReportCsv.TableHosts, from, DateTime.Today);
        Assert.Equal(13, table.Rows.Count);
        // 前 10 列與總覽 Top 10 同序同內容（同一段查詢，不是第二份）
        Assert.Equal(summary.HostRanking.Select(h => h.HostName), table.Rows.Take(10).Select(r => (string)r[0]!));
    }

    [Fact]
    public void CSV_受限使用者只拿到可見範圍()
    {
        var allowed = AddHost("ALLOWED");
        var hidden = AddHost("HIDDEN");
        var allowedIssue = new LogIssueSignature { LogName = "System", Source = "allowed-src", EventId = 11, Severity = IssueSeverity.High, Count = 1 };
        var hiddenIssue = new LogIssueSignature { LogName = "System", Source = "hidden-src", EventId = 22, Severity = IssueSeverity.High, Count = 1 };
        AddRecord(allowed, DateTime.Today, "高", allowedIssue);
        AddRecord(hidden, DateTime.Today, "高", hiddenIssue);
        AddRecord(hidden, DateTime.Today.AddDays(-1), "高", hiddenIssue);

        var scoped = ServiceWithVisibility(new HostScopedVisibility(_hosts, allowed.HostId));
        var from = DateTime.Today.AddDays(-6);
        var hosts = scoped.GetCsvTable(ReportCsv.TableHosts, from, DateTime.Today);
        Assert.Equal("ALLOWED", Assert.Single(hosts.Rows)[0]);
        var issues = scoped.GetCsvTable(ReportCsv.TableIssues, from, DateTime.Today);
        Assert.DoesNotContain(issues.Rows, r => (string)r[1]! == "hidden-src");
        Assert.Contains(issues.Rows, r => (string)r[1]! == "allowed-src");
        var trend = scoped.GetCsvTable(ReportCsv.TableTrend, from, DateTime.Today);
        Assert.Equal(1, trend.Rows.Sum(r => (int)r[1]!));   // 只算授權那台的 1 個高風險日

        // 對照組：不限範圍時兩台都在（證明資料與判準比得到東西）
        Assert.Equal(2, _service.GetCsvTable(ReportCsv.TableHosts, from, DateTime.Today).Rows.Count);
    }

    [Fact]
    public void CSV_舊紀錄摘要的LaTeX輸出時轉好()
    {
        _recordStore.Append(new DailyAnalysisRecord
        {
            HostId = AddHost("H1").HostId, Host = "H1", Date = DateTime.Today, RiskLevel = "高",
            Headline = @"登入 $\rightarrow$ 鎖定"
        });

        var table = _service.GetCsvTable(ReportCsv.TableHosts, DateTime.Today.AddDays(-6), DateTime.Today);

        Assert.Equal("登入 → 鎖定", Assert.Single(table.Rows)[6]);
    }

    [Fact]
    public void CSV_未知的表名擲驗證錯誤()
    {
        Assert.Throws<LogForesight.Web.Models.DomainException>(() =>
            _service.GetCsvTable("nope", DateTime.Today.AddDays(-1), DateTime.Today));
    }

    [Fact]
    public void CSV_列數上限_50000放行_50001拒絕()
    {
        ReportCsv.RequireWithinLimit(ReportCsv.MaxRows);   // 恰好上限放行
        var ex = Assert.Throws<LogForesight.Web.Models.DomainException>(() => ReportCsv.RequireWithinLimit(ReportCsv.MaxRows + 1));
        Assert.Contains("50000", ex.Message);
        Assert.Contains("縮小期間", ex.Message);
    }

    [Fact]
    public async Task CSV_寫出_BOM_換行_引號_公式注入()
    {
        var table = new ReportCsvTable(new[] { "名稱", "數量" }, new List<IReadOnlyList<object?>>
        {
            new object?[] { "=HYPERLINK(\"http://x\")", 1 },
            new object?[] { "+cmd", -5 },
            new object?[] { "-1+1", 0 },
            new object?[] { "@SUM(A1)", 2 },
            new object?[] { "a,b\"c\nd", null },
            new object?[] { "正常 <b>文字</b>", 3.5 }
        });
        using var ms = new MemoryStream();
        await ReportCsv.WriteAsync(ms, table);
        var bytes = ms.ToArray();
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes.Take(3).ToArray());   // UTF-8 BOM
        var text = System.Text.Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        var lines = text.Split("\r\n");
        Assert.Equal("名稱,數量", lines[0]);
        Assert.StartsWith("\"'=HYPERLINK(", lines[1]);   // 前置單引號、且含逗號/引號時再加引號
        Assert.Equal("'+cmd,-5", lines[2]);              // 文字前置單引號；數字負值不動
        Assert.Equal("'-1+1,0", lines[3]);
        Assert.Equal("'@SUM(A1),2", lines[4]);
        Assert.Equal("\"a,b\"\"c\nd\",", lines[5]);     // 含逗號、引號、換行：整格加引號、內部引號重複一次（null 為空儲存格）
        Assert.Contains("正常 <b>文字</b>,3.5", text);   // 外部字串原樣輸出為文字
    }

    private void AddRecord(WebHost host, DateTime date, string risk, params LogIssueSignature[] issues) =>
        _recordStore.Append(new DailyAnalysisRecord
        {
            HostId = host.HostId, Host = host.HostName, Date = date, RiskLevel = risk, TopIssues = issues.ToList()
        });

    /// <summary>
    /// 主機排行不是只有兩個天數欄位：關聯天數、最新風險等級、最新標題也要帶回來。
    ///
    /// 這條存在的理由是實作時真的踩過：KPI 下推 SQL 之後，排行一度改用
    /// 「把聚合結果展開成每個風險日一個假紀錄、再餵回 RecordStatsBuilder」的作法——
    /// 天數對得上，但假紀錄沒有關聯訊號也沒有標題，那幾欄會**靜默變空**，
    /// 而當時的測試只驗天數所以全綠。
    /// </summary>
    [Fact]
    public void GetSummary_主機排行帶回關聯天數與最新標題()
    {
        var host = AddHost("HOST-RANK");
        _recordStore.Append(new DailyAnalysisRecord
        {
            HostId = host.HostId, Host = host.HostName, Date = DateTime.Today.AddDays(-1),
            RiskLevel = "高", Headline = "舊的標題",
            CorrelationAlerts = new List<string> { "測試用關聯訊號" }
        });
        _recordStore.Append(new DailyAnalysisRecord
        {
            HostId = host.HostId, Host = host.HostName, Date = DateTime.Today,
            RiskLevel = "中", Headline = "最新的標題"
        });

        var result = _service.GetSummary(DateTime.Today.AddDays(-6), DateTime.Today);

        var row = Assert.Single(result.HostRanking);
        Assert.Equal(1, row.HighRiskDays);
        Assert.Equal(1, row.MediumRiskDays);
        Assert.Equal(1, row.CorrelationDays);            // 假紀錄的作法這裡會是 0
        Assert.Equal("最新的標題", row.LatestHeadline);   // 假紀錄的作法這裡會是空字串
        Assert.Equal("中", row.LatestRiskLevel);
    }

    [Fact]
    public void GetSummary_TotalHosts與可見主機數一致()
    {
        AddHost("HOST-A");
        AddHost("HOST-B");

        var result = _service.GetSummary(DateTime.Today.AddDays(-6), DateTime.Today);

        Assert.Equal(2, result.TotalHosts);
    }

    /// <summary>Handling 與儀表板待辦同一套 GetTodo 規則：母體只算高＋中風險日，低風險日不進母體</summary>
    [Fact]
    public void GetSummary_Handling母體只計高中風險日()
    {
        var host = AddHost("HOST-A");
        AddRecord(host, DateTime.Today, "高");
        AddRecord(host, DateTime.Today.AddDays(-1), "低");

        var result = _service.GetSummary(DateTime.Today.AddDays(-6), DateTime.Today);

        Assert.Equal(1, result.Handling.TotalCount);
        Assert.Equal(1, result.Handling.OpenCount);
    }

    [Fact]
    public void GetSummary_顯示範圍unresolved_排除已結案的風險日()
    {
        // §5：scope=unresolved 先過濾再聚合——已結案的高風險日不進 KPI/趨勢母體
        var openHost = AddHost("HOST-OPEN");
        var resolvedHost = AddHost("HOST-RES");
        var issue = new LogIssueSignature
        {
            LogName = "System", Source = "disk", EventId = 153, Severity = IssueSeverity.High, Count = 1,
            EntryType = LogForesight.Core.Models.LogEntryType.Error
        };
        AddRecord(openHost, DateTime.Today, "高", issue);        // 未處理
        AddRecord(resolvedHost, DateTime.Today, "高", issue);    // 已結案
        _issueHandlingStore.Save(new IssueHandling
        {
            HostName = resolvedHost.HostName, Date = DateTime.Today, IssueKey = IssueSignatureKey.For(issue),
            Status = IssueHandlingStatuses.Resolved, UpdatedAt = DateTime.Now
        });

        var all = _service.GetSummary(DateTime.Today.AddDays(-6), DateTime.Today, "all");
        Assert.Equal(2, all.Kpi.HighRiskDays);

        var unresolved = _service.GetSummary(DateTime.Today.AddDays(-6), DateTime.Today, "unresolved");
        Assert.Equal("unresolved", unresolved.HandlingScope);
        Assert.Equal(1, unresolved.Kpi.HighRiskDays);   // 只剩未處理那台
    }

    /// <summary>
    /// 靜音問題不因顯示範圍而改變「問題總數」：scope=all 走 SQL 聚合（IssueExclusionSql），
    /// scope=unresolved 走記憶體 BuildKpi，兩條路徑必須同口徑、都不含靜音中的問題。
    /// </summary>
    [Fact]
    public void GetSummary_問題總數兩路徑都排除靜音問題()
    {
        var host = AddHost("HOST-MUTE");
        var muted = new LogIssueSignature
        {
            LogName = "System", Source = "disk", EventId = 153, Severity = IssueSeverity.High, Count = 1,
            EntryType = LogForesight.Core.Models.LogEntryType.Error
        };
        var normal = new LogIssueSignature
        {
            LogName = "System", Source = "netlogon", EventId = 5719, Severity = IssueSeverity.High, Count = 1,
            EntryType = LogForesight.Core.Models.LogEntryType.Error
        };
        AddRecord(host, DateTime.Today, "高", muted, normal);

        var exclusion = IssueExclusion.From(new[]
        {
            new IssueProfile
            {
                SourceName = "disk", EventId = 153,
                Mutes = new List<MuteInterval> { new() { From = DateTime.Today.AddDays(-3), To = DateTime.Today.AddDays(3), Reason = "測試" } }
            }
        }, DateTime.Today);
        var service = CreateServiceWithExclusion(exclusion);

        var all = service.GetSummary(DateTime.Today.AddDays(-6), DateTime.Today, "all");
        var unresolved = service.GetSummary(DateTime.Today.AddDays(-6), DateTime.Today, "unresolved");

        Assert.Equal(1, all.Kpi.TotalIssues);
        Assert.Equal(all.Kpi.TotalIssues, unresolved.Kpi.TotalIssues);
    }

    /// <summary>與建構子同一組相依，只把靜音排除條件換成指定的那一份（供需要靜音的測試使用）。</summary>
    private ReportService CreateServiceWithExclusion(IssueExclusion exclusion)
    {
        var aggregates = new EfIssueAggregateQuery(_fixture.NewContext, _hosts);
        var issueRanking = new IssueRankingBuilder(aggregates, _hosts, new FixedIssueExclusionSource(exclusion));
        return new ReportService(
            _repository, _hosts, new AlwaysVisibleService(_hosts), _handling, issueRanking, _settingsStore, aggregates,
            _severityVisibility, new SummaryCache(new DataVersionStamp()), new FixedIssueExclusionSource(exclusion),
            new LogForesight.Core.Persistence.Sql.SqlPerformanceMonitor());
    }

    [Fact]
    public void GetSummary_顯示範圍unassigned_只留無處理人的風險日()
    {
        var assignedHost = AddHost("HOST-ASSIGNED");
        var unassignedHost = AddHost("HOST-UNASSIGNED");
        var handler = _users.Upsert(new WebUser { Account = "DOMAIN\\h", DisplayName = "小陳" });
        AddRecord(assignedHost, DateTime.Today, "高");
        AddRecord(unassignedHost, DateTime.Today, "高");
        _handlingStore.Save(new RecordHandling
        {
            HostName = assignedHost.HostName, Date = DateTime.Today,
            Status = HandlingStatuses.InProgress, HandlerId = handler.UserId, UpdatedAt = DateTime.Now
        });

        var unassigned = _service.GetSummary(DateTime.Today.AddDays(-6), DateTime.Today, "unassigned");
        Assert.Equal(1, unassigned.Kpi.HighRiskDays);   // 只剩沒有處理人那台
    }

    /// <summary>docs/archive/FEEDBACK-3-PLAN.md #8：日風險等級顯示設定套用在 RecordRepository 單一咽喉，
    /// ReportService 不自己過濾——這裡固定住「吃 repository 結果」的契約，KPI/趨勢母體
    /// 隨顯示設定縮小，而不是報表自己額外判斷一次</summary>
    [Fact]
    public void GetSummary_中風險日被隱藏時KPI與趨勢母體縮小()
    {
        var host = AddHost("HOST-A");
        AddRecord(host, DateTime.Today, "高");
        AddRecord(host, DateTime.Today.AddDays(-1), "中");
        _severityVisibility.VisibleDayRiskLevels = new HashSet<string> { "高" };

        var result = _service.GetSummary(DateTime.Today.AddDays(-6), DateTime.Today);

        Assert.Equal(1, result.Kpi.HighRiskDays);
        // 中風險日已被顯示設定藏起來，趨勢圖對應日期的中風險計數應為 0
        var hiddenDayPoint = result.Trend.Single(p => p.Date == DateTime.Today.AddDays(-1).ToString("yyyy-MM-dd"));
        Assert.Equal(0, hiddenDayPoint.MediumRisk);
    }

    [Fact]
    public void GetSummary_問題全數結案後計入ResolvedCount()
    {
        var host = AddHost("HOST-A");
        var issue = new LogIssueSignature
        {
            LogName = "System", Source = "disk", EventId = 153, Severity = IssueSeverity.High, Count = 1
        };
        AddRecord(host, DateTime.Today, "高", issue);
        _issueHandlingStore.Save(new IssueHandling
        {
            HostName = host.HostName,
            Date = DateTime.Today,
            IssueKey = IssueSignatureKey.For(issue),
            Status = IssueHandlingStatuses.Resolved
        });

        var result = _service.GetSummary(DateTime.Today.AddDays(-6), DateTime.Today);

        Assert.Equal(1, result.Handling.ResolvedCount);
        Assert.Equal(1, result.Handling.TotalCount);
        Assert.Equal(0, result.Handling.OpenCount);
    }

    // ── 問題排行（docs/archive/FEEDBACK-11-PLAN.md §8-2）───────────────────────────────

    private static LogIssueSignature Issue(string source, int eventId, IssueSeverity severity, int count) => new()
    {
        LogName = "System", Source = source, EventId = eventId, Severity = severity, Count = count
    };

    /// <summary>
    /// 依 Source＋EventId 聚合（與依問題視角同一把鍵）：跨主機跨日的次數加總、
    /// 相異主機數、相異主機日數；排序＝最高嚴重度 → 主機數 → 總次數。
    /// </summary>
    [Fact]
    public void GetSummary_問題排行跨主機跨日聚合()
    {
        var a = AddHost("HOST-A");
        var b = AddHost("HOST-B");
        AddRecord(a, DateTime.Today, "高", Issue("disk", 153, IssueSeverity.High, 3));
        AddRecord(a, DateTime.Today.AddDays(-1), "高", Issue("disk", 153, IssueSeverity.High, 2));
        AddRecord(b, DateTime.Today, "中", Issue("disk", 153, IssueSeverity.Medium, 5),
                                           Issue("svc", 7031, IssueSeverity.Medium, 1));

        var result = _service.GetSummary(DateTime.Today.AddDays(-6), DateTime.Today);

        var top = result.IssueRanking[0];
        Assert.Equal("disk", top.Source);
        Assert.Equal(153, top.EventId);
        Assert.Equal("High", top.MaxSeverity);   // 期間內出現過的最高嚴重度
        Assert.Equal(2, top.HostCount);
        Assert.Equal(3, top.DayCount);           // 主機日：A 兩天＋B 一天
        Assert.Equal(10, top.TotalCount);
        Assert.Equal(2, result.RankedIssueCount);
    }

    /// <summary>可見範圍過濾天生繼承自 repository——排行不是另一條繞過授權的查詢路徑</summary>
    [Fact]
    public void GetSummary_問題排行只含可見主機()
    {
        var visible = AddHost("HOST-A");
        AddRecord(visible, DateTime.Today, "高", Issue("disk", 153, IssueSeverity.High, 1));

        // 未登錄於主機清單的紀錄（等同不可見）不該出現在排行中
        _recordStore.Append(new DailyAnalysisRecord
        {
            HostId = 9999, Host = "HOST-GHOST", Date = DateTime.Today, RiskLevel = "高",
            TopIssues = new List<LogIssueSignature> { Issue("ghost", 1, IssueSeverity.High, 99) }
        });

        var result = _service.GetSummary(DateTime.Today.AddDays(-6), DateTime.Today);

        Assert.DoesNotContain(result.IssueRanking, i => i.Source == "ghost");
    }

    [Fact]
    public void GetSummary_主機名稱大小寫不同時仍能正確對應到處理狀態()
    {
        var host = AddHost("HoSt-CaSe");
        AddRecord(host, DateTime.Today, "高");
        // 存檔用全小寫
        _handlingStore.Save(new RecordHandling
        {
            HostName = "host-case", Date = DateTime.Today,
            Status = HandlingStatuses.InProgress, UpdatedAt = DateTime.Now
        });

        var result = _service.GetSummary(DateTime.Today.AddDays(-6), DateTime.Today);
        // 如果有抓到狀態，就不會是 Open（預設）
        Assert.Equal(1, result.Handling.TotalCount);
        Assert.Equal(1, result.Handling.InProgressCount);
        Assert.Equal(0, result.Handling.OpenCount);
    }

    [Fact]
    public void GetSummary_同一天有多個問題層級標記時推導結果一致()
    {
        var host = AddHost("HOST-MULTI");
        var issue1 = Issue("disk", 1, IssueSeverity.High, 1);
        var issue2 = Issue("disk", 2, IssueSeverity.High, 1);
        AddRecord(host, DateTime.Today, "高", issue1, issue2);

        // 兩個問題分別有狀態
        _issueHandlingStore.Save(new IssueHandling
        {
            HostName = host.HostName, Date = DateTime.Today, IssueKey = IssueSignatureKey.For(issue1),
            Status = IssueHandlingStatuses.Resolved, UpdatedAt = DateTime.Now
        });
        _issueHandlingStore.Save(new IssueHandling
        {
            HostName = host.HostName, Date = DateTime.Today, IssueKey = IssueSignatureKey.For(issue2),
            Status = IssueHandlingStatuses.InProgress, UpdatedAt = DateTime.Now
        });

        var result = _service.GetSummary(DateTime.Today.AddDays(-6), DateTime.Today);

        Assert.Equal(1, result.Handling.TotalCount);
        Assert.Equal(1, result.Handling.InProgressCount);
    }

    [Fact]
    public void GetSummary_unassigned範圍_日層級無處理人但問題屬進行中案件時不算未指派()
    {
        var host = AddHost("HOST-CASE-ASSIGN");
        var issue = Issue("disk", 1, IssueSeverity.High, 1);
        AddRecord(host, DateTime.Today, "高", issue);

        // 日層級沒有處理人，但有一個針對該問題的案件，有指派處理人
        var handler = _users.Upsert(new WebUser { Account = "DOMAIN\\x", DisplayName = "案件負責人" });
        _caseStore.Save(new IssueCase
        {
            HostName = host.HostName, IssueKey = IssueSignatureKey.For(issue),
            Status = IssueHandlingStatuses.InProgress, HandlerId = handler.UserId,
            CreatedAt = DateTime.Now, UpdatedAt = DateTime.Now
        });

        var result = _service.GetSummary(DateTime.Today.AddDays(-6), DateTime.Today, "unassigned");
        // 有案件負責人，所以不算 unassigned，因此高風險日應為 0
        Assert.Equal(0, result.Kpi.HighRiskDays);
    }
    [Fact]
    public void GetSummary_AllScope_KPI欄位正確且包含或條件CoverageGap()
    {
        var host = AddHost("HOST-KPI");
        AddRecord(host, DateTime.Today, "高", Issue("disk", 1, IssueSeverity.High, 1));
        AddRecord(host, DateTime.Today.AddDays(-1), "中", Issue("disk", 2, IssueSeverity.Medium, 1));

        var rec1 = new DailyAnalysisRecord { HostId = host.HostId, Host = host.HostName, Date = DateTime.Today.AddDays(-2), RiskLevel = "低", DataIncomplete = true, TopIssues = new List<LogIssueSignature>() };
        var rec2 = new DailyAnalysisRecord { HostId = host.HostId, Host = host.HostName, Date = DateTime.Today.AddDays(-3), RiskLevel = "低", SecurityLogAvailable = false, TopIssues = new List<LogIssueSignature>() };
        _recordStore.Append(rec1);
        _recordStore.Append(rec2);

        var result = _service.GetSummary(DateTime.Today.AddDays(-6), DateTime.Today);

        Assert.Equal(2, result.Kpi.TotalIssues);
        Assert.Equal(1, result.Kpi.HighRiskDays);
        Assert.Equal(1, result.Kpi.AffectedHosts);
        Assert.Equal(2, result.Kpi.CoverageGapDays);
    }

    [Fact]
    public void GetSummary_AllScope_合併主機舊識別算進存活主機()
    {
        var hostA = AddHost("HOST-A-MERGE");
        var hostB = AddHost("HOST-B-MERGE");
        AddRecord(hostA, DateTime.Today, "高", Issue("disk", 1, IssueSeverity.High, 1));
        AddRecord(hostB, DateTime.Today.AddDays(-1), "高", Issue("disk", 1, IssueSeverity.High, 1));

        _hosts.Merge(hostB.HostId, hostA.HostId);

        var result = _service.GetSummary(DateTime.Today.AddDays(-6), DateTime.Today);

        Assert.Equal(1, result.Kpi.AffectedHosts); // A and B merged to A
        Assert.Single(result.HostRanking);
        Assert.Equal(2, result.HostRanking[0].HighRiskDays);
    }

    [Fact]
    public void GetSummary_AllScope_不可見主機不計入任何數字()
    {
        var visible = AddHost("HOST-VIS");
        AddRecord(visible, DateTime.Today, "高", Issue("disk", 1, IssueSeverity.High, 1));

        _recordStore.Append(new DailyAnalysisRecord
        {
            HostId = 9999, Host = "HOST-GHOST", Date = DateTime.Today, RiskLevel = "高",
            TopIssues = new List<LogIssueSignature> { Issue("ghost", 1, IssueSeverity.High, 1) }
        });

        var result = _service.GetSummary(DateTime.Today.AddDays(-6), DateTime.Today);

        Assert.Equal(1, result.Kpi.TotalIssues);
        Assert.Equal(1, result.Kpi.HighRiskDays);
        Assert.Equal(1, result.Kpi.AffectedHosts);
        Assert.Single(result.HostRanking);
        Assert.Equal(1, result.RankedHostCount);
        Assert.Equal(1, result.Trend.Count(t => t.HighRisk > 0));
    }

    [Fact]
    public void GetSummary_AllScope_日風險等級顯示範圍限制()
    {
        var host = AddHost("HOST-RISK");
        AddRecord(host, DateTime.Today, "高", Issue("disk", 1, IssueSeverity.High, 1));
        AddRecord(host, DateTime.Today.AddDays(-1), "中", Issue("disk", 2, IssueSeverity.Medium, 1));

        _severityVisibility.VisibleDayRiskLevels = new HashSet<string> { "高" };

        var result = _service.GetSummary(DateTime.Today.AddDays(-6), DateTime.Today);

        // 只顯示高，中風險日被濾掉
        Assert.Equal(1, result.Kpi.TotalIssues);
        Assert.Equal(1, result.Kpi.HighRiskDays);
        Assert.Equal(1, result.Kpi.AffectedHosts);
    }

    [Fact]
    public void GetSummary_AllScope_不可見嚴重度不計入TotalIssues但不影響風險日()
    {
        var host = AddHost("HOST-SEV");
        AddRecord(host, DateTime.Today, "高",
            Issue("disk", 1, IssueSeverity.High, 1),
            Issue("disk", 2, IssueSeverity.Low, 1));

        // SiteHidden 隱藏 Low
        _severityVisibility.VisibleSeverities = new HashSet<string> { "High", "Medium" };

        var result = _service.GetSummary(DateTime.Today.AddDays(-6), DateTime.Today);

        Assert.Equal(1, result.Kpi.TotalIssues); // Low is hidden
        Assert.Equal(1, result.Kpi.HighRiskDays); // 仍是高風險日
    }

    [Fact]
    public void GetSummary_AllScope_趨勢補零()
    {
        var host = AddHost("HOST-TREND");
        AddRecord(host, DateTime.Today, "高", Issue("disk", 1, IssueSeverity.High, 1));

        var result = _service.GetSummary(DateTime.Today.AddDays(-6), DateTime.Today);

        Assert.Equal(7, result.Trend.Count);
        Assert.Equal(1, result.Trend.Count(t => t.HighRisk == 1));
        Assert.Equal(6, result.Trend.Count(t => t.HighRisk == 0));
    }

    // ── 待辦事項 (GetTodoByRange) 測試 ─────────────────────────────────────────────

    [Fact]
    public void GetTodoByRange_與GetTodo記憶體聚合四計數等價()
    {
        var from = DateTime.Today.AddDays(-9);
        var to = DateTime.Today;

        // 建立 20 台主機
        var hosts = Enumerable.Range(1, 20).Select(i => AddHost($"HOST-EQ-{i}")).ToList();

        // 建立假資料：各種狀態組合
        foreach (var host in hosts)
        {
            for (var d = from; d <= to; d = d.AddDays(1))
            {
                var issues = new[] { Issue("disk", 1, IssueSeverity.High, 1), Issue("cpu", 2, IssueSeverity.Medium, 1) };
                AddRecord(host, d, "高", issues);

                // 隨機（依據主機跟日期分派不同狀態組合）
                int mod = (int)((host.HostId + d.DayOfYear) % 7);
                switch (mod)
                {
                    case 0: // 未標記
                        break;
                    case 1: // 問題層級結案
                        _issueHandlingStore.Save(new IssueHandling { HostName = host.HostName, Date = d, IssueKey = IssueSignatureKey.For(issues[0]), Status = IssueHandlingStatuses.Resolved, UpdatedAt = DateTime.Now });
                        _issueHandlingStore.Save(new IssueHandling { HostName = host.HostName, Date = d, IssueKey = IssueSignatureKey.For(issues[1]), Status = IssueHandlingStatuses.KnownNoise, UpdatedAt = DateTime.Now });
                        break;
                    case 2: // 部分結案
                        _issueHandlingStore.Save(new IssueHandling { HostName = host.HostName, Date = d, IssueKey = IssueSignatureKey.For(issues[0]), Status = IssueHandlingStatuses.Resolved, UpdatedAt = DateTime.Now });
                        _issueHandlingStore.Save(new IssueHandling { HostName = host.HostName, Date = d, IssueKey = IssueSignatureKey.For(issues[1]), Status = IssueHandlingStatuses.InProgress, UpdatedAt = DateTime.Now });
                        break;
                    case 3: // InProgress (問題層級)
                        _issueHandlingStore.Save(new IssueHandling { HostName = host.HostName, Date = d, IssueKey = IssueSignatureKey.For(issues[0]), Status = IssueHandlingStatuses.InProgress, UpdatedAt = DateTime.Now });
                        break;
                    case 4: // Observing (問題層級)
                        _issueHandlingStore.Save(new IssueHandling { HostName = host.HostName, Date = d, IssueKey = IssueSignatureKey.For(issues[0]), Status = IssueHandlingStatuses.Observing, DueDate = DateTime.Today.AddDays(1), UpdatedAt = DateTime.Now });
                        break;
                    case 5: // Escalated
                        _issueHandlingStore.Save(new IssueHandling { HostName = host.HostName, Date = d, IssueKey = IssueSignatureKey.For(issues[0]), Status = IssueHandlingStatuses.Escalated, UpdatedAt = DateTime.Now });
                        break;
                    case 6: // 日層級 wont_fix
                        _handlingStore.Save(new RecordHandling { HostName = host.HostName, Date = d, Status = HandlingStatuses.WontFix, UpdatedAt = DateTime.Now });
                        break;
                }
            }
        }

        var filter = new RecordQueryFilter { From = from, To = to, Hosts = hosts.Select(HostKey.Of).ToList() };
        var records = _repository.QueryLightweight(filter);
        var memTodo = _handling.GetTodo(records);
        var sqlTodo = _handling.GetTodoByRange(from, to);

        Assert.Equal(memTodo.TotalCount, sqlTodo.TotalCount);
        Assert.Equal(memTodo.OpenCount, sqlTodo.OpenCount);
        Assert.Equal(memTodo.InProgressCount, sqlTodo.InProgressCount);
        Assert.Equal(memTodo.ResolvedCount, sqlTodo.ResolvedCount);
    }

    [Fact]
    public void GetTodoByRange_墓碑主機合併後舊識別的風險日仍被正確計數()
    {
        var hostA = AddHost("HOST-A-TODO");
        var hostB = AddHost("HOST-B-TODO");
        var from = DateTime.Today.AddDays(-2);
        var to = DateTime.Today;

        AddRecord(hostB, DateTime.Today.AddDays(-1), "高", Issue("disk", 1, IssueSeverity.High, 1));

        _hosts.Merge(hostB.HostId, hostA.HostId);

        var todo = _handling.GetTodoByRange(from, to);

        Assert.Equal(1, todo.TotalCount);
        Assert.Equal(1, todo.OpenCount);
    }

    /// <summary>合併主機那一段要套用與清單查詢相同的三道過濾：風險等級、全站隱藏的嚴重度、舊資料 Critical 當 High。</summary>
    [Fact]
    public void GetTodoByRange_合併主機套用隱藏嚴重度與舊Critical正規化()
    {
        _severityVisibility.VisibleSeverities = new HashSet<string> { "High" };
        _settingsStore.Update(s =>
        {
            s.SeverityDisplayMode = "SiteHidden";
            s.UnhandledSeverities = new List<string> { "High" };
        });
        var hostA = AddHost("HOST-A-FILTER");
        var hostB = AddHost("HOST-B-FILTER");
        var day1 = DateTime.Today.AddDays(-1);
        var day2 = DateTime.Today.AddDays(-2);

        // 舊資料的 Critical 視為 High：只結掉同一天的 High，這一天仍是未處理
        var critical = Issue("disk", 1, IssueSeverity.Critical, 1);
        var high = Issue("cpu", 2, IssueSeverity.High, 1);
        AddRecord(hostB, day1, "高", critical, high);
        _issueHandlingStore.Save(new IssueHandling { HostName = hostB.HostName, Date = day1, IssueKey = IssueSignatureKey.For(high), Status = IssueHandlingStatuses.Resolved, UpdatedAt = DateTime.Now });

        // 全站隱藏的嚴重度不進推導：它的「處理中」不會讓這一天變成處理中
        var medium = Issue("net", 3, IssueSeverity.Medium, 1);
        AddRecord(hostB, day2, "高", medium);
        _issueHandlingStore.Save(new IssueHandling { HostName = hostB.HostName, Date = day2, IssueKey = IssueSignatureKey.For(medium), Status = IssueHandlingStatuses.InProgress, UpdatedAt = DateTime.Now });

        _hosts.Merge(hostB.HostId, hostA.HostId);

        var todo = _handling.GetTodoByRange(DateTime.Today.AddDays(-2), DateTime.Today);

        Assert.Equal(2, todo.TotalCount);
        Assert.Equal(2, todo.OpenCount);
        Assert.Equal(0, todo.InProgressCount);
        Assert.Equal(0, todo.ResolvedCount);
    }

    /// <summary>站台設成顯示高、低（隱藏中）時，低風險日不算待辦——資料庫聚合段與合併主機段一致。</summary>
    [Fact]
    public void GetTodoByRange_顯示高與低時低風險日不算待辦()
    {
        _severityVisibility.VisibleDayRiskLevels = new HashSet<string> { "高", "低" };
        _settingsStore.Update(s => s.VisibleDayRiskLevels = new List<string> { "高", "低" });
        var hostA = AddHost("HOST-A-RISK");
        var hostB = AddHost("HOST-B-RISK");
        AddRecord(hostA, DateTime.Today.AddDays(-1), "高", Issue("disk", 1, IssueSeverity.High, 1));
        AddRecord(hostA, DateTime.Today.AddDays(-2), "低", Issue("disk", 1, IssueSeverity.High, 1));
        AddRecord(hostB, DateTime.Today.AddDays(-1), "低", Issue("disk", 1, IssueSeverity.High, 1));
        _hosts.Merge(hostB.HostId, hostA.HostId);

        var todo = _handling.GetTodoByRange(DateTime.Today.AddDays(-2), DateTime.Today,
            new HashSet<string> { "高", "低" });

        Assert.Equal(1, todo.TotalCount);
        Assert.Equal(1, todo.OpenCount);
    }

    [Fact]
    public void GetTodoByRange_逾期規則一_日層級逾期未結案_計入OverdueCount()
    {
        var host = AddHost("HOST-OVERDUE-1");
        AddRecord(host, DateTime.Today.AddDays(-1), "高", Issue("disk", 1, IssueSeverity.High, 1));

        _handlingStore.Save(new RecordHandling
        {
            HostName = host.HostName,
            Date = DateTime.Today.AddDays(-1),
            Status = HandlingStatuses.InProgress,
            DueDate = DateTime.Today.AddDays(-1),
            UpdatedAt = DateTime.Now
        });

        var todo = _handling.GetTodoByRange(DateTime.Today.AddDays(-2), DateTime.Today);
        Assert.Equal(1, todo.OverdueCount);
    }

    [Fact]
    public void GetTodoByRange_逾期規則二_問題層級InProgress且逾期_計入OverdueCount()
    {
        var host = AddHost("HOST-OVERDUE-2");
        var issue = Issue("disk", 1, IssueSeverity.High, 1);
        AddRecord(host, DateTime.Today.AddDays(-1), "高", issue);

        _issueHandlingStore.Save(new IssueHandling
        {
            HostName = host.HostName,
            Date = DateTime.Today.AddDays(-1),
            IssueKey = IssueSignatureKey.For(issue),
            Status = IssueHandlingStatuses.InProgress,
            DueDate = DateTime.Today.AddDays(-1),
            UpdatedAt = DateTime.Now
        });

        var todo = _handling.GetTodoByRange(DateTime.Today.AddDays(-2), DateTime.Today);
        Assert.Equal(1, todo.OverdueCount);
    }

    [Fact]
    public void GetTodoByRange_逾期規則三_問題層級Observing且逾期_計入OverdueCount()
    {
        var host = AddHost("HOST-OVERDUE-3");
        var issue = Issue("disk", 1, IssueSeverity.High, 1);
        AddRecord(host, DateTime.Today.AddDays(-1), "高", issue);

        _issueHandlingStore.Save(new IssueHandling
        {
            HostName = host.HostName,
            Date = DateTime.Today.AddDays(-1),
            IssueKey = IssueSignatureKey.For(issue),
            Status = IssueHandlingStatuses.Observing,
            DueDate = DateTime.Today.AddDays(-1),
            UpdatedAt = DateTime.Now
        });

        var todo = _handling.GetTodoByRange(DateTime.Today.AddDays(-2), DateTime.Today);
        Assert.Equal(1, todo.OverdueCount);
    }

    [Fact]
    public void GetTodoByRange_逾期不重複計算_同一天多條逾期規則同時滿足時只算一次()
    {
        var host = AddHost("HOST-OVERDUE-4");
        var issue1 = Issue("disk", 1, IssueSeverity.High, 1);
        var issue2 = Issue("disk", 2, IssueSeverity.High, 1);
        AddRecord(host, DateTime.Today.AddDays(-1), "高", issue1, issue2);

        _handlingStore.Save(new RecordHandling
        {
            HostName = host.HostName,
            Date = DateTime.Today.AddDays(-1),
            Status = HandlingStatuses.InProgress,
            DueDate = DateTime.Today.AddDays(-1),
            UpdatedAt = DateTime.Now
        });

        _issueHandlingStore.Save(new IssueHandling
        {
            HostName = host.HostName,
            Date = DateTime.Today.AddDays(-1),
            IssueKey = IssueSignatureKey.For(issue1),
            Status = IssueHandlingStatuses.InProgress,
            DueDate = DateTime.Today.AddDays(-1),
            UpdatedAt = DateTime.Now
        });

        _issueHandlingStore.Save(new IssueHandling
        {
            HostName = host.HostName,
            Date = DateTime.Today.AddDays(-1),
            IssueKey = IssueSignatureKey.For(issue2),
            Status = IssueHandlingStatuses.Observing,
            DueDate = DateTime.Today.AddDays(-1),
            UpdatedAt = DateTime.Now
        });

        var todo = _handling.GetTodoByRange(DateTime.Today.AddDays(-2), DateTime.Today);
        Assert.Equal(1, todo.OverdueCount);
    }

    [Fact]
    public void ReportsController_Summary_367天丟出驗證錯誤()
    {
        var controller = new LogForesight.Web.Controllers.Api.ReportsController(_service, null!, null!);
        var from = DateTime.Today.AddDays(-366).ToString("yyyy-MM-dd");
        var to = DateTime.Today.ToString("yyyy-MM-dd");

        var ex = Assert.Throws<LogForesight.Web.Models.DomainException>(() => controller.Summary(from, to, null));
        Assert.Contains("366", ex.Message);
    }

    [Fact]
    public void ReportsController_Summary_366天可以通過()
    {
        var controller = new LogForesight.Web.Controllers.Api.ReportsController(_service, null!, null!);
        var from = DateTime.Today.AddDays(-365).ToString("yyyy-MM-dd");
        var to = DateTime.Today.ToString("yyyy-MM-dd");

        var result = controller.Summary(from, to, null);
        Assert.NotNull(result);
    }

    [Fact]
    public void GetSummary_CompareYoy_比較期為去年同期()
    {
        var host = AddHost("HOST-YOY");
        var from = DateTime.Today.AddDays(-10);
        var to = DateTime.Today;

        var prevFrom = from.AddYears(-1);
        var prevTo = to.AddYears(-1);

        AddRecord(host, prevTo, "高", Issue("disk", 1, IssueSeverity.High, 1));

        var result = _service.GetSummary(from, to, null, "yoy");

        Assert.Equal("yoy", result.ComparisonMode);
        Assert.Equal(1, result.Kpi.HighRiskDaysPrevious);
    }

    [Fact]
    public void GetSummary_ComparePrevious_維持現行緊鄰前期行為()
    {
        var host = AddHost("HOST-PREV");
        var from = DateTime.Today.AddDays(-10);
        var to = DateTime.Today;

        var prevTo = from.AddDays(-1);

        AddRecord(host, prevTo, "高", Issue("disk", 1, IssueSeverity.High, 1));

        var result1 = _service.GetSummary(from, to, null, "previous");
        var result2 = _service.GetSummary(from, to, null, null);

        Assert.Equal("previous", result1.ComparisonMode);
        Assert.Equal(1, result1.Kpi.HighRiskDaysPrevious);
        Assert.Equal("previous", result2.ComparisonMode);
        Assert.Equal(1, result2.Kpi.HighRiskDaysPrevious);
    }

    [Fact]
    public void GetSummary_CompareUnrecognized_當成previous不丟錯()
    {
        var host = AddHost("HOST-UNREC");
        var from = DateTime.Today.AddDays(-10);
        var to = DateTime.Today;

        var prevTo = from.AddDays(-1);

        AddRecord(host, prevTo, "高", Issue("disk", 1, IssueSeverity.High, 1));

        var result = _service.GetSummary(from, to, null, "invalid_mode");

        Assert.Equal("previous", result.ComparisonMode);
        Assert.Equal(1, result.Kpi.HighRiskDaysPrevious);
    }

    [Fact]
    public void GetSummary_CompareYoy_閏年2月29的去年比較期終點是2月28()
    {
        var host = AddHost("HOST-LEAP");
        var from = new DateTime(2024, 2, 29);
        var to = new DateTime(2024, 2, 29);

        AddRecord(host, new DateTime(2023, 2, 28), "高", Issue("disk", 1, IssueSeverity.High, 1));

        var result = _service.GetSummary(from, to, null, "yoy");

        Assert.Equal(1, result.Kpi.HighRiskDaysPrevious);
    }

    [Fact]
    public void GetSummary_ComparisonOutOfRetention_依比較期終點是否落在保留期之外判定()
    {
        var fromOutside = DateTime.Today.AddDays(-180);
        var toOutside = DateTime.Today.AddDays(-179);

        var fromInside = DateTime.Today.AddDays(-179);
        var toInside = DateTime.Today.AddDays(-178);

        var resultOutside = _service.GetSummary(fromOutside, toOutside, null, "previous");
        var resultInside = _service.GetSummary(fromInside, toInside, null, "previous");

        Assert.True(resultOutside.ComparisonOutOfRetention);
        Assert.False(resultInside.ComparisonOutOfRetention);
    }

    [Fact]
    public void GetSummary_比較期三態_全部超出與部分超出互斥()
    {
        // 保留線在 180 天前（FakeSystemSettingsStore 的出廠預設）。
        // previous 模式的比較期＝查詢區間往前平移一個區間長度。
        _settingsStore.Update(x => x.RetentionDays = 180);

        // (a) 全部超出：比較期終點也早於保留線
        var allOut = _service.GetSummary(DateTime.Today.AddDays(-180), DateTime.Today.AddDays(-179), null, "previous");

        // (b) 部分超出：區間 10 天，比較期跨過保留線（起點在外、終點在內）
        var partial = _service.GetSummary(DateTime.Today.AddDays(-176), DateTime.Today.AddDays(-167), null, "previous");

        // (c) 完全在保留期內
        var inside = _service.GetSummary(DateTime.Today.AddDays(-20), DateTime.Today.AddDays(-11), null, "previous");

        Assert.True(allOut.ComparisonOutOfRetention);
        Assert.False(allOut.ComparisonPartiallyOutOfRetention);   // 互斥

        Assert.False(partial.ComparisonOutOfRetention);
        Assert.True(partial.ComparisonPartiallyOutOfRetention);

        Assert.False(inside.ComparisonOutOfRetention);
        Assert.False(inside.ComparisonPartiallyOutOfRetention);
    }

    [Fact]
    public void GetSummary_帶出目前的保留天數_供前端推導比較模式門檻()
    {
        _settingsStore.Update(x => x.RetentionDays = 400);

        var result = _service.GetSummary(DateTime.Today.AddDays(-10), DateTime.Today.AddDays(-1), null, "previous");

        Assert.Equal(400, result.RetentionDays);
    }
    [Fact]
    public void GetSummary_日風險等級只顯示高時_中風險日的待辦不計入Todo()
    {
        var host = AddHost("HOST-RISK-TODO");
        AddRecord(host, DateTime.Today, "高", Issue("disk", 1, IssueSeverity.High, 1));
        AddRecord(host, DateTime.Today.AddDays(-1), "中", Issue("disk", 2, IssueSeverity.Medium, 1));

        _severityVisibility.VisibleDayRiskLevels = new HashSet<string> { "高" };

        var result = _service.GetSummary(DateTime.Today.AddDays(-6), DateTime.Today);

        Assert.Equal(1, result.Handling.TotalCount);
        Assert.Equal(1, result.Handling.OpenCount);
    }

    [Fact]
    public void GetSummary_日風險等級全部隱藏時_Todo為零()
    {
        var host = AddHost("HOST-ALL-HIDDEN");
        AddRecord(host, DateTime.Today, "高", Issue("disk", 1, IssueSeverity.High, 1));
        AddRecord(host, DateTime.Today.AddDays(-1), "中", Issue("disk", 2, IssueSeverity.Medium, 1));

        _severityVisibility.VisibleDayRiskLevels = new HashSet<string>();

        var result = _service.GetSummary(DateTime.Today.AddDays(-6), DateTime.Today);

        Assert.Equal(0, result.Kpi.HighRiskDays);
        Assert.Equal(0, result.Handling.TotalCount);
        Assert.Equal(0, result.Handling.OpenCount);
    }

    // ── 回饋二十七輪作業 F：效能驗收 ──────────────────────────────────────────
    //
    // 這兩條先於實作寫下，訂出「改完之後必須成立」的條件，之後充當回歸護欄。
    //
    // 上限 4 是實測後訂的契約值，不是理論下限：改動前是 13 次，主要來自
    // EfIssueAggregateQuery 的每個聚合方法各自重建一次主機別名索引（一次報表請求會呼叫
    // 八個以上聚合方法）。索引改為依主機資料版本快取後降到 4——剩下的四次分別來自
    // 可見性服務、處理狀態彙總的主機索引，以及索引首次建立，各自服務邊界不同，
    // 硬要收斂成一次得把主機快照穿過好幾層 API，代價大於效益。
    // **這個數字只能往下調，不能往上**：往上代表又有人在請求路徑上加了一次全表走訪。

    private const int MaxHostGetAllPerSummary = 4;

    [Fact]
    public void GetSummary_整份主機表的載入次數不得超過契約上限()
    {
        var host = AddHost("HOST-GETALL");
        AddRecord(host, DateTime.Today, "高", Issue("disk", 1, IssueSeverity.High, 1));

        _hosts.ResetCallCounts();
        _service.GetSummary(DateTime.Today.AddDays(-6), DateTime.Today);

        Assert.True(_hosts.GetAllCallCount <= MaxHostGetAllPerSummary,
            $"整份主機表被載入 {_hosts.GetAllCallCount} 次，超過契約上限 {MaxHostGetAllPerSummary} 次");
    }

    /// <summary>非 All 顯示範圍走記憶體分支，同樣受同一個上限約束。</summary>
    [Fact]
    public void GetSummary_非全部顯示範圍時載入次數同樣不得超過契約上限()
    {
        var host = AddHost("HOST-GETALL-SCOPE");
        AddRecord(host, DateTime.Today, "高", Issue("disk", 1, IssueSeverity.High, 1));

        _hosts.ResetCallCounts();
        _service.GetSummary(DateTime.Today.AddDays(-6), DateTime.Today, handlingScope: "unhandled");

        Assert.True(_hosts.GetAllCallCount <= MaxHostGetAllPerSummary,
            $"整份主機表被載入 {_hosts.GetAllCallCount} 次，超過契約上限 {MaxHostGetAllPerSummary} 次");
    }

    /// <summary>
    /// F5：非 All 顯示範圍把「只要高／中風險」下推 SQL 之後，輸出必須與下推前相同。
    /// FilterByScope 本來就會丟掉低風險列，所以下推是等值的——這條測試用「資料集裡
    /// 混著低風險列」的情況釘住這個前提，避免哪天 scope 語意改成也涵蓋低風險時
    /// 這個下推變成安靜吃資料。
    /// </summary>
    [Fact]
    public void GetSummary_非全部顯示範圍時低風險紀錄不影響輸出()
    {
        var host = AddHost("HOST-SCOPE-LOW");
        var today = DateTime.Today;
        AddRecord(host, today, "高", Issue("disk", 1, IssueSeverity.High, 1));
        AddRecord(host, today.AddDays(-1), "中", Issue("disk", 2, IssueSeverity.Medium, 1));

        var before = _service.GetSummary(today.AddDays(-6), today, handlingScope: "unhandled");

        // 再塞一批低風險紀錄——非 All 範圍下它們本來就不該影響任何數字
        var noisy = AddHost("HOST-SCOPE-LOW-2");
        AddRecord(noisy, today, "低", Issue("net", 3, IssueSeverity.Low, 1));
        AddRecord(noisy, today.AddDays(-2), "低", Issue("net", 4, IssueSeverity.Low, 1));

        var after = _service.GetSummary(today.AddDays(-6), today, handlingScope: "unhandled");

        Assert.Equal(before.Kpi.HighRiskDays, after.Kpi.HighRiskDays);
        Assert.Equal(before.Kpi.AffectedHosts, after.Kpi.AffectedHosts);
        Assert.Equal(before.Handling.TotalCount, after.Handling.TotalCount);
        Assert.Equal(before.RankedHostCount, after.RankedHostCount);
        Assert.Equal(
            before.HostRanking.Select(h => h.HostName),
            after.HostRanking.Select(h => h.HostName));
    }

    // ── D12：非「全部」範圍的本期＋前期合併查詢 ─────────────────────────────

    /// <summary>以 DispatchProxy 記錄介面方法被呼叫的次數（只用於本區的計數替身，不改共用夾具）。</summary>
    public class CountingProxy<T> : System.Reflection.DispatchProxy where T : class
    {
        public T Target { get; set; } = null!;
        public Dictionary<string, int> Calls { get; } = new();

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            Calls[targetMethod!.Name] = Calls.GetValueOrDefault(targetMethod.Name) + 1;
            try { return targetMethod.Invoke(Target, args); }
            catch (System.Reflection.TargetInvocationException ex) when (ex.InnerException != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }

        public static (T Proxy, CountingProxy<T> Counter) Wrap(T target)
        {
            var proxy = Create<T, CountingProxy<T>>();
            var counter = (CountingProxy<T>)(object)proxy;
            counter.Target = target;
            return (proxy, counter);
        }
    }

    /// <summary>
    /// 夾具：本期 D-9～D、前期 D-19～D-10，兩期交界日（D-10、D-9）與兩端點都放高／中風險日，
    /// 另有一筆已結案的本期日、一筆低風險日（scope≠all 時都不計）。
    /// </summary>
    private void SeedScopeFixture()
    {
        var d = DateTime.Today;
        var a = AddHost("HOST-S-A");
        var b = AddHost("HOST-S-B");
        var c = AddHost("HOST-S-C");
        var resolvedIssue = Issue("disk", 9, IssueSeverity.High, 1);

        AddRecord(a, d, "高", Issue("disk", 1, IssueSeverity.High, 1));                 // 本期終點
        AddRecord(a, d.AddDays(-9), "中", Issue("disk", 2, IssueSeverity.Medium, 1), Issue("net", 3, IssueSeverity.Medium, 1)); // 本期起點
        AddRecord(b, d.AddDays(-10), "高", Issue("disk", 4, IssueSeverity.High, 1));    // 前期終點（交界）
        AddRecord(b, d.AddDays(-19), "高", Issue("disk", 5, IssueSeverity.High, 1));    // 前期起點
        AddRecord(b, d.AddDays(-20), "高", Issue("disk", 6, IssueSeverity.High, 1));    // 前期之外
        AddRecord(c, d.AddDays(-5), "高", resolvedIssue);                               // 本期、已結案
        AddRecord(c, d.AddDays(-12), "中", Issue("net", 7, IssueSeverity.Medium, 1));   // 前期
        AddRecord(c, d.AddDays(-3), "低", Issue("net", 8, IssueSeverity.Low, 1));       // 低風險
        _issueHandlingStore.Save(new IssueHandling
        {
            HostName = c.HostName, Date = d.AddDays(-5), IssueKey = IssueSignatureKey.For(resolvedIssue),
            Status = IssueHandlingStatuses.Resolved, UpdatedAt = DateTime.Now
        });
    }

    [Fact]
    public void GetSummary_scope為unresolved_KPI本期與前期數字固定()
    {
        SeedScopeFixture();
        var d = DateTime.Today;

        var result = _service.GetSummary(d.AddDays(-9), d, "unresolved");

        Assert.Equal(1, result.Kpi.HighRiskDays);
        Assert.Equal(2, result.Kpi.HighRiskDaysPrevious);
        Assert.Equal(3, result.Kpi.TotalIssues);
        Assert.Equal(3, result.Kpi.TotalIssuesPrevious);
        Assert.Equal(1, result.Kpi.AffectedHosts);
        Assert.Equal(2, result.Kpi.AffectedHostsPrevious);
    }

    [Fact]
    public void GetSummary_非全部範圍_期間內沒有高中風險日_回空結果不擲例外()
    {
        // 兩期相鄰走合併查詢；資料庫沒有任何紀錄時合併結果為空，範圍過濾不得對空集合取最早／最晚日
        var d = DateTime.Today;
        foreach (var scope in new[] { "open", "unresolved", "unassigned" })
        {
            var result = _service.GetSummary(d.AddDays(-6), d, scope);
            Assert.Equal(0, result.Kpi.TotalIssues);
            Assert.Equal(0, result.Kpi.AffectedHosts);
        }
    }

    [Fact]
    public void GetSummary_非全部範圍記錄report_scope_filter耗時_全部範圍不記()
    {
        SeedScopeFixture();
        var d = DateTime.Today;
        var visibility = new AlwaysVisibleService(_hosts);
        var progress = new HandlingProgressCalculator(_issueHandlingStore, _handlingStore, _caseStore, _settingsStore, new FixedIssueExclusionSource(IssueExclusion.None));
        var aggregates = new EfIssueAggregateQuery(_fixture.NewContext, _hosts);
        var handling = new HandlingHistoryQueryService(
            _handlingStore, _issueHandlingStore, _caseStore, _hosts, _users, visibility, _settingsStore, _repository, progress, new DayTodoCalculator(_handlingStore, _issueHandlingStore, _hosts, _settingsStore, _recordStore, aggregates, new FixedIssueExclusionSource(IssueExclusion.None)),
            new UserDisplayNameService(_settingsStore), new FixedIssueExclusionSource(IssueExclusion.None));
        // 門檻 0：每次量測都進慢操作清單，才看得到操作名稱
        var monitor = new LogForesight.Core.Persistence.Sql.SqlPerformanceMonitor(thresholdMs: 0);
        var service = new ReportService(_repository, _hosts, visibility, handling,
            new IssueRankingBuilder(aggregates, _hosts, new FixedIssueExclusionSource(IssueExclusion.None)),
            _settingsStore, aggregates, _severityVisibility, new SummaryCache(new DataVersionStamp()), new FixedIssueExclusionSource(IssueExclusion.None), monitor);

        service.GetSummary(d.AddDays(-9), d, "all");
        Assert.DoesNotContain(monitor.Snapshot().TopSlowOperations, o => o.Operation == "report:scope-filter");

        service.GetSummary(d.AddDays(-9), d, "open");
        Assert.Contains(monitor.Snapshot().TopSlowOperations, o => o.Operation == "report:scope-filter");
    }

    [Fact]
    public void GetSummary_scope為open_只查一次紀錄且處理表各只載入一次()
    {
        SeedScopeFixture();
        var d = DateTime.Today;

        var (repo, repoCount) = CountingProxy<IRecordRepository>.Wrap(_repository);
        var (handlingStore, handlingCount) = CountingProxy<IRecordHandlingStore>.Wrap(_handlingStore);
        var (issueStore, issueCount) = CountingProxy<IIssueHandlingStore>.Wrap(_issueHandlingStore);
        var (caseStore, caseCount) = CountingProxy<IIssueCaseStore>.Wrap(_caseStore);

        var visibility = new AlwaysVisibleService(_hosts);
        var progress = new HandlingProgressCalculator(_issueHandlingStore, _handlingStore, _caseStore, _settingsStore, new FixedIssueExclusionSource(IssueExclusion.None));
        var aggregates = new EfIssueAggregateQuery(_fixture.NewContext, _hosts);
        var handling = new HandlingHistoryQueryService(
            handlingStore, issueStore, caseStore, _hosts, _users, visibility, _settingsStore, repo, progress, new DayTodoCalculator(handlingStore, issueStore, _hosts, _settingsStore, _recordStore, aggregates, new FixedIssueExclusionSource(IssueExclusion.None)),
            new UserDisplayNameService(_settingsStore), new FixedIssueExclusionSource(IssueExclusion.None));
        var service = new ReportService(repo, _hosts, visibility, handling,
            new IssueRankingBuilder(aggregates, _hosts, new FixedIssueExclusionSource(IssueExclusion.None)),
            _settingsStore, aggregates, _severityVisibility, new SummaryCache(new DataVersionStamp()), new FixedIssueExclusionSource(IssueExclusion.None), new LogForesight.Core.Persistence.Sql.SqlPerformanceMonitor());

        // 去年同期：兩期中間隔了將近一年，合併查詢會把整年撈回，必須維持兩期各查一次
        new ReportService(repo, _hosts, visibility, handling,
                new IssueRankingBuilder(aggregates, _hosts, new FixedIssueExclusionSource(IssueExclusion.None)),
                _settingsStore, aggregates, _severityVisibility, new SummaryCache(new DataVersionStamp()), new FixedIssueExclusionSource(IssueExclusion.None), new LogForesight.Core.Persistence.Sql.SqlPerformanceMonitor())
            .GetSummary(d.AddDays(-9), d, "open", "yoy");
        Assert.Equal(2, repoCount.Calls.GetValueOrDefault("QueryLightweight"));
        repoCount.Calls.Clear();
        handlingCount.Calls.Clear();
        issueCount.Calls.Clear();
        caseCount.Calls.Clear();

        service.GetSummary(d.AddDays(-9), d, "open");

        Assert.Equal(1, repoCount.Calls.GetValueOrDefault("QueryLightweight"));
        // 日層級與問題層級處理表：範圍過濾（兩期共用）載入 1 次，加上 Handling 待辦統計（GetTodo）自己載入 1 次；
        // 改動前是兩期各載 1 次再加待辦 1 次共 3 次。案件表只有範圍過濾會載，維持 1 次，且只讀進行中案件（不讀回已結案）。
        Assert.Equal(2, handlingCount.Calls.GetValueOrDefault("GetMany"));
        Assert.Equal(2, issueCount.Calls.GetValueOrDefault("GetMany"));
        Assert.Equal(1, caseCount.Calls.GetValueOrDefault("GetOpenMany"));
        Assert.Equal(0, caseCount.Calls.GetValueOrDefault("GetMany"));
    }

    // ── 總覽的結論與數字（WEB-SPEC §9.6）─────────────────────────────────────

    private WebHost AddMergedHost(string name, WebHost into)
    {
        var old = AddHost(name);
        old.Active = false;
        old.MergedInto = into.HostId;
        _hosts.Upsert(old);
        return old;
    }

    private RecordQueryServiceFacade RecordQueryFor(IVisibilityService visibility)
    {
        var repository = new RecordRepository(_recordStore, _hosts, visibility, _severityVisibility);
        return new RecordQueryServiceFacade(
            repository, new NullReportReader(), _hosts, _users, new FakeHostGroupStore(), visibility,
            _handlingStore, _issueHandlingStore, _caseStore, new FakeNoiseMarkStore(), new FakeRuleStore(),
            FakeCurrentUser.WithCapabilities(), _settingsStore, new EfIssueAggregateQuery(_fixture.NewContext, _hosts),
            new OccurrenceStatusResolver(_hosts, _issueHandlingStore, _caseStore, _settingsStore),
            settingsService: _severityVisibility);
    }

    [Fact]
    public void GetSummary_合併主機在縮小顯示範圍時不另算一台_排行帶存活主機的編號()
    {
        var keep = AddHost("KEEP");
        var old = AddMergedHost("OLD", keep);
        AddRecord(keep, DateTime.Today, "高");
        AddRecord(old, DateTime.Today.AddDays(-1), "高");
        AddRecord(keep, DateTime.Today.AddDays(-8), "高");    // 前期也是兩台各一筆
        AddRecord(old, DateTime.Today.AddDays(-9), "高");
        var service = ServiceWithVisibility(new HostScopedVisibility(_hosts, keep.HostId));

        var all = service.GetSummary(DateTime.Today.AddDays(-6), DateTime.Today);
        var open = service.GetSummary(DateTime.Today.AddDays(-6), DateTime.Today, "open");

        Assert.Equal(1, all.Kpi.AffectedHosts);
        Assert.Equal(1, open.Kpi.AffectedHosts);
        Assert.Equal(1, all.Kpi.AffectedHostsPrevious);
        Assert.Equal(1, open.Kpi.AffectedHostsPrevious);
        Assert.Equal(1, open.RankedHostCount);
        Assert.Equal(keep.HostId, Assert.Single(open.HostRanking).HostId);
    }

    [Fact]
    public void GetSummary_幾乎天天高風險數完整排行_不只前十名()
    {
        for (var h = 0; h < 12; h++)
        {
            var host = AddHost($"D{h:D2}");
            for (var d = 0; d < 7; d++) AddRecord(host, DateTime.Today.AddDays(-d), "高");
        }

        var summary = _service.GetSummary(DateTime.Today.AddDays(-6), DateTime.Today);

        Assert.Contains("12 台主機幾乎天天高風險", summary.Verdict.Notes);
    }

    [Theory]
    [InlineData(7)]
    [InlineData(30)]
    [InlineData(90)]
    public void GetSummary_高加中等於總數_各期間各範圍_含合併過的主機(int days)
    {
        var keep = AddHost("KEEP");
        var old = AddMergedHost("OLD", keep);
        for (var d = 0; d < 100; d += 3)
        {
            AddRecord(keep, DateTime.Today.AddDays(-d), d % 2 == 0 ? "高" : "中");
            AddRecord(old, DateTime.Today.AddDays(-d - 1), "中");
        }
        var service = ServiceWithVisibility(new HostScopedVisibility(_hosts, keep.HostId));

        foreach (var scope in new[] { "all", "unresolved", "open", "unassigned" })
        {
            var s = service.GetSummary(DateTime.Today.AddDays(1 - days), DateTime.Today, scope);
            Assert.True(s.Handling.TotalCount > 0);
            Assert.Equal(s.Handling.TotalCount, s.Trend.Sum(t => t.HighRisk + t.MediumRisk));
        }
    }

    [Fact]
    public void GetSummary_前一段有資料且在保留期內才能標本期新出現()
    {
        var host = AddHost("H1");
        AddRecord(host, DateTime.Today, "高", Issue("disk", 153, IssueSeverity.High, 1));
        var from = DateTime.Today.AddDays(-6);

        Assert.False(_service.GetSummary(from, DateTime.Today).PreviousIssuesComparable);   // 前一段沒有任何紀錄

        // 前一段從中間才開始有資料：剛上線的站台，不然每個問題都會標成新的
        AddRecord(host, DateTime.Today.AddDays(-12), "低");
        Assert.False(ServiceWithVisibility(new AlwaysVisibleService(_hosts)).GetSummary(from, DateTime.Today).PreviousIssuesComparable);

        AddRecord(host, DateTime.Today.AddDays(-13), "低");   // 前一段的第一天
        var fresh = ServiceWithVisibility(new AlwaysVisibleService(_hosts));
        Assert.True(fresh.GetSummary(from, DateTime.Today).PreviousIssuesComparable);
        // 選「去年同期」比的仍是前面等長的那一段
        Assert.True(fresh.GetSummary(from, DateTime.Today, compare: "yoy").PreviousIssuesComparable);
    }

    /// <summary>畫面上寫數字的入口：用點進去那組條件查到的總數要等於畫面上的數字</summary>
    [Theory]
    [InlineData("all")]
    [InlineData("unassigned")]
    public void GetSummary_寫數字的入口_點進去的清單總數相同(string scope)
    {
        var keep = AddHost("KEEP");
        var old = AddMergedHost("OLD", keep);
        var other = AddHost("OTHER");
        AddRecord(keep, DateTime.Today.AddDays(-1), "高");
        AddRecord(old, DateTime.Today.AddDays(-1), "高");    // 同一天兩筆
        AddRecord(other, DateTime.Today.AddDays(-2), "中");
        _handlingStore.Save(new RecordHandling
        {
            HostName = other.HostName, Date = DateTime.Today.AddDays(-2), Status = HandlingStatuses.InProgress,
            DueDate = DateTime.Today.AddDays(-1), UpdatedAt = DateTime.Now
        });
        var visibility = new HostScopedVisibility(_hosts, keep.HostId, other.HostId);
        var summary = ServiceWithVisibility(visibility).GetSummary(DateTime.Today.AddDays(-6), DateTime.Today, scope);
        var query = RecordQueryFor(visibility);

        RecordSearchRequest Ask(string risk, bool openOnly = false, bool overdue = false) => new()
        {
            From = DateTime.Today.AddDays(-6), To = DateTime.Today,
            RiskLevels = risk.Split(',').ToList(),
            Statuses = openOnly ? new() { HandlingStatuses.Open, HandlingStatuses.InProgress } : null,
            Overdue = overdue ? true : null,
            Unassigned = scope == "unassigned"
        };

        var left = summary.Handling.OpenCount + summary.Handling.InProgressCount;
        Assert.Equal(left, query.Search(Ask("高,中", openOnly: true)).Total);
        Assert.Equal(summary.Kpi.HighRiskDays, query.Search(Ask("高")).Total);
        Assert.Equal(1, summary.Handling.OverdueCount);
        Assert.Equal(summary.Handling.OverdueCount, query.Search(Ask("高,中", overdue: true)).Total);
        if (scope == "all")
        {
            Assert.Equal(summary.Kpi.AffectedHosts, query.SearchByHost(Ask("高,中")).Total);
            Assert.Equal(summary.RankedHostCount, query.SearchByHost(Ask("高,中")).Total);
        }
        else
        {
            // 依主機的視角不支援處理狀態條件，縮小範圍時第三張卡連到明細清單
            Assert.Equal(summary.Handling.TotalCount, query.Search(Ask("高,中")).Total);
        }
    }
}
