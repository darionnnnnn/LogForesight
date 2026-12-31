using System.Reflection;
using System.Text.RegularExpressions;
using LogForesight.Core.Models;
using LogForesight.Core.Persistence;
using LogForesight.Core.Persistence.Sql;
using LogForesight.Web.Models;
using LogForesight.Web.Models.Dto;
using LogForesight.Web.Repositories;
using LogForesight.Web.Services;
using LogForesight.Web.Services.Mail;
using Microsoft.AspNetCore.WebUtilities;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 週報的「全站還沒結案」那一句：數字出自 <see cref="DayTodoCalculator"/>（與報表同一份），
/// 連結帶的條件在問題查詢查得到同樣的筆數。處理狀態與聚合走 SQLite 真實查詢。
/// </summary>
public sealed class DayTodoMailTests : IDisposable
{
    private static readonly DateTime Today = DateTime.Today;

    private readonly EfSqliteFixture _fx = new();
    private readonly EfAnalysisRecordStore _records;
    private readonly EfRecordHandlingStore _handlings;
    private readonly EfIssueHandlingStore _issueHandlings;
    private readonly FakeHostStore _hosts = new();
    private readonly FakeUserStore _users = new();
    private readonly FakeIssueCaseStore _cases = new();
    private readonly FakeSystemSettingsStore _settings = new();
    private readonly FakeSystemSettingsService _visibleSettings = new();
    private readonly FakeSmtpMailSender _sender = new();
    private readonly EfIssueAggregateQuery _aggregates;
    private readonly IIssueExclusionSource _exclusions;

    public DayTodoMailTests()
    {
        _records = new EfAnalysisRecordStore(_fx.NewContext, "test");
        _handlings = new EfRecordHandlingStore(_fx.NewContext, new EfJsonLogStore(_fx.NewContext, "handling"));
        _issueHandlings = new EfIssueHandlingStore(_fx.NewContext);
        _aggregates = new EfIssueAggregateQuery(_fx.NewContext, _hosts);
        _exclusions = new FixedIssueExclusionSource(IssueExclusion.From(new[]
        {
            new IssueProfile
            {
                SourceName = "muted", EventId = 9,
                Mutes = [new MuteInterval { From = Today.AddDays(-800), To = Today.AddDays(5) }]
            }
        }, Today));
    }

    public void Dispose() { _fx.Dispose(); GC.SuppressFinalize(this); }

    private DayTodoCalculator Calculator(IIssueAggregateQuery? aggregates = null) =>
        new(_handlings, _issueHandlings, _hosts, _settings, _records, aggregates ?? _aggregates, _exclusions);

    private static LogIssueSignature Issue(string source, int eventId) => new()
    {
        LogName = "System", Source = source, EventId = eventId, EventKey = $"{source}/{eventId}",
        Category = IssueCategory.Other, Severity = IssueSeverity.High, Count = 1
    };

    private void Add(WebHost host, int daysAgo, string risk, params LogIssueSignature[] issues) =>
        _records.Append(new DailyAnalysisRecord
        {
            HostId = host.HostId, Host = host.HostName, Date = Today.AddDays(-daysAgo), RiskLevel = risk,
            TopIssues = issues.Length > 0 ? issues.ToList() : [Issue("disk", 1)]
        });

    private WebHost AddHost(string name, bool active = true) =>
        _hosts.Upsert(new WebHost { HostName = name, Active = active });

    /// <summary>每種情況各一筆；應算進去的是：沒人動過的高、處理中的高、合併主機的舊紀錄、80 天前的中（共 4 筆）。</summary>
    private void SeedMixed()
    {
        var alive = AddHost("ALIVE");
        var old = AddHost("OLD");
        var disabled = AddHost("DISABLED", active: false);

        Add(alive, 1, RiskLevels.High);                       // 沒人動過
        Add(alive, 2, RiskLevels.High);                       // 已結案
        Add(alive, 6, RiskLevels.High);                       // 處理中
        foreach (var (daysAgo, status) in new[] { (2, IssueHandlingStatuses.Resolved), (6, IssueHandlingStatuses.InProgress) })
            _issueHandlings.Save(new IssueHandling
            {
                HostName = "ALIVE", Date = Today.AddDays(-daysAgo), IssueKey = IssueSignatureKey.For(Issue("disk", 1)),
                Status = status, UpdatedAt = DateTime.Now
            });
        Add(alive, 3, RiskLevels.Low);                        // 低風險
        Add(alive, 4, RiskLevels.High, Issue("muted", 9));    // 靜音中
        Add(disabled, 1, RiskLevels.High);                    // 停用主機
        Add(old, 5, RiskLevels.High);                         // 合併主機
        Add(alive, 80, RiskLevels.Medium);
        _hosts.Merge(old.HostId, alive.HostId);
    }

    private async Task<string> SendWeekly(Action<SystemSettings>? configure = null)
    {
        await Mail(configure).CheckAndSendDailyWeeklyAsync(Today.AddHours(9));
        return Assert.Single(_sender.Sent).Message.Body;
    }

    /// <summary>週報今天到期的通知信服務；給 aggregates 時待辦計算器改用它做聚合查詢。</summary>
    private MailNotificationService Mail(Action<SystemSettings>? configure = null, IIssueAggregateQuery? aggregates = null)
    {
        _users.Upsert(new WebUser { Account = "ops", Email = "ops@test.local", Active = true });
        var now = Today.AddHours(9);
        _settings.Update(s =>
        {
            s.MailEnabled = true;
            s.SmtpServer = "smtp.test.local";
            s.MailFrom = "logforesight@test.local";
            s.MailRecipients = new List<string> { "ops@test.local" };
            s.MailWeeklyEnabled = true;
            s.MailWeeklyDayOfWeek = now.DayOfWeek.ToString();
            s.MailWeeklyTime = "08:00";
            s.SiteBaseUrl = "https://lf.example.test/lf";
            configure?.Invoke(s);
        });
        var batchRuns = new BatchRunStore(_fx.LogStore("batch_runs"), _fx.LogStore("batch_run_logs"));
        return new MailNotificationService(_settings, _sender, _hosts, _users, new FakeUserGroupStore(), new FakeGroupAccessStore(),
            _records, new MailNotifyStateStore(_fx.Blob("mail_notify_state")),
            new ScheduleFreshnessService(batchRuns, new ScheduleOptionsStore(_fx.Blob("schedule_options"))),
            new WorkOrderOutboxStore(_fx.Blob(WorkOrderOutboxStore.BlobKey)), new FakeWorkOrderStore(_cases), _cases,
            new FakeRuleStore(), dayTodo: Calculator(aggregates));
    }

    public class FailingDayTodo : DispatchProxy
    {
        public IIssueAggregateQuery Target = null!;
        public Func<Exception> Failure = null!;

        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            method!.Name == nameof(IIssueAggregateQuery.AggregateDayTodo) ? throw Failure() : method.Invoke(Target, args);
    }

    /// <summary>只有全站待辦聚合會擲例外的查詢。</summary>
    private IIssueAggregateQuery Failing(Func<Exception> failure)
    {
        var proxy = DispatchProxy.Create<IIssueAggregateQuery, FailingDayTodo>();
        ((FailingDayTodo)proxy).Target = _aggregates;
        ((FailingDayTodo)proxy).Failure = failure;
        return proxy;
    }

    private string? LastWeeklySentDate() =>
        new MailNotifyStateStore(_fx.Blob("mail_notify_state")).Get().LastWeeklySentDate;

    private static string Sentence(string body) =>
        Assert.Single(body.Split('\n'), line => line.Contains("全站還沒結案")).TrimEnd('\r');

    private static int Count(string body) =>
        int.Parse(Regex.Match(Sentence(body), @"風險共 (\d+) 筆").Groups[1].Value);

    private static string Link(string body) =>
        Regex.Match(body, @"https://lf\.example\.test/lf/records\?\S+").Value;

    private IVisibilityService ViewAll() => new VisibilityService(
        FakeCurrentUser.ForUser(1, LogForesight.Web.Auth.Capability.ViewAll), _users, new FakeUserGroupStore(),
        new FakeGroupAccessStore(), _hosts, _cases, _settings);

    [Fact]
    public async Task 週報未結案數含沒人動過的風險日_不含結案低風險靜音停用_合併主機算一次()
    {
        SeedMixed();

        var body = await SendWeekly();

        Assert.Equal(4, Count(body));
    }

    [Theory]
    [InlineData(90, 4)]
    [InlineData(730, 5)]
    public async Task 信上的筆數點連結進去找得到(int retentionDays, int expected)
    {
        SeedMixed();
        Add(_hosts.FindByName("ALIVE")!, 400, RiskLevels.High);

        var body = await SendWeekly(s => s.RetentionDays = retentionDays);

        Assert.Equal(expected, Count(body));
        var query = QueryHelpers.ParseQuery(new Uri(Link(body)).Query);
        Assert.Equal("detail", query["view"].ToString());
        var visibility = ViewAll();
        var repository = new RecordRepository(_records, _hosts, visibility, _visibleSettings);
        var list = new RecordListQueryService(
            repository, _hosts, _users, _handlings, _issueHandlings, _cases, _settings, _visibleSettings, visibility, _aggregates,
            new OccurrenceStatusResolver(_hosts, _issueHandlings, _cases, _settings), new UserDisplayNameService(_settings),
            new NextUnhandledSequenceCache(new DataVersionStamp()), _exclusions);
        var result = list.Search(new RecordSearchRequest
        {
            Statuses = query["statuses"].ToString().Split(',').ToList(),
            RiskLevels = query["riskLevels"].ToString().Split(',').ToList(),
            From = DateTime.Parse(query["from"].ToString()),
            To = DateTime.Parse(query["to"].ToString())
        });
        Assert.Equal(expected, result.Total);
    }

    [Theory]
    [InlineData("高")]
    [InlineData("高,低")]
    public async Task 週報數字與報表還沒結案相同_低風險日不算(string shown)
    {
        SeedMixed();
        var levels = shown.Split(',').ToList();
        _visibleSettings.VisibleDayRiskLevels = levels.ToHashSet();

        var body = await SendWeekly(s => s.VisibleDayRiskLevels = levels);

        var visibility = ViewAll();
        var repository = new RecordRepository(_records, _hosts, visibility, _visibleSettings);
        var report = new HandlingHistoryQueryService(
            _handlings, _issueHandlings, _cases, _hosts, _users, visibility, _settings, repository,
            new HandlingProgressCalculator(_issueHandlings, _handlings, _cases, _settings, _exclusions),
            Calculator(), new UserDisplayNameService(_settings), _exclusions);
        var todo = report.GetTodoByRange(Today.AddDays(-_settings.Get().RetentionDays), Today, levels.ToHashSet());

        Assert.Equal(todo.OpenCount + todo.InProgressCount, Count(body));
        // 只顯示高、高與低都一樣：只算高風險的三筆
        Assert.Equal(3, Count(body));
    }

    [Fact]
    public async Task 零筆時照樣寫全站與起訖日期()
    {
        var body = await SendWeekly();

        var retention = _settings.Get().RetentionDays;
        Assert.Contains("全站還沒結案的風險共 0 筆（一台主機一天算一筆", Sentence(body));
        Assert.Contains($"{Today.AddDays(-retention):yyyy-MM-dd}～{Today:yyyy-MM-dd}", Sentence(body));
        Assert.DoesNotContain("目前沒有未處理", body);
    }

    [Theory]
    [InlineData("高,中,低", "高、中風險", "高,中")]
    [InlineData("高", "高風險", "高")]
    public async Task 句子與連結寫實際算進去的風險等級(string shown, string inSentence, string inLink)
    {
        var body = await SendWeekly(s => s.VisibleDayRiskLevels = shown.Split(',').ToList());

        var retention = _settings.Get().RetentionDays;
        Assert.Contains($"；{inSentence}，{Today.AddDays(-retention):yyyy-MM-dd}～{Today:yyyy-MM-dd}，含沒人處理過的日子，不含靜音中的問題）", Sentence(body));
        Assert.EndsWith("你在站台上只會看到自己可見的主機，數字可能較小。", Sentence(body));
        var query = QueryHelpers.ParseQuery(new Uri(Link(body)).Query);
        Assert.Equal(inLink, query["riskLevels"].ToString());
        Assert.Equal("open,in_progress", query["statuses"].ToString());
    }

    [Theory]
    [InlineData(typeof(TimeoutException))]
    [InlineData(typeof(TaskCanceledException))]   // 查詢自己逾時也是取消型別，執行權杖沒被取消就照寄
    public async Task 全站未結案統計算不出來時週報照寄_當天不重寄(Type failure)
    {
        SeedMixed();
        var mail = Mail(aggregates: Failing(() => (Exception)Activator.CreateInstance(failure)!));

        await mail.CheckAndSendDailyWeeklyAsync(Today.AddHours(9));
        await mail.CheckAndSendDailyWeeklyAsync(Today.AddHours(9).AddMinutes(1));

        var body = Assert.Single(_sender.Sent).Message.Body;
        Assert.Equal("這次沒有算出全站還沒結案的數量，請到站台的問題查詢查看。", Sentence(body));
        Assert.DoesNotContain("statuses=", body);
        Assert.Contains("個主機日達", body);   // 週報其他內容照寫
        Assert.Equal(Today.ToString("yyyy-MM-dd"), LastWeeklySentDate());
    }

    [Fact]
    public async Task 統計途中執行被取消時週報不寄也不記為已寄()
    {
        SeedMixed();
        // 排程已啟用又沒有執行紀錄：寄得下去的週報會在統計之後記下「已警示過排程逾期」
        new ScheduleOptionsStore(_fx.Blob("schedule_options")).Update(o => o.Enabled = true);
        using var cts = new CancellationTokenSource();
        var mail = Mail(aggregates: Failing(() =>
        {
            cts.Cancel();
            return new OperationCanceledException(cts.Token);
        }));

        await mail.CheckAndSendDailyWeeklyAsync(Today.AddHours(9), cts.Token);

        Assert.Empty(_sender.Sent);
        Assert.Null(LastWeeklySentDate());
        // 取消在統計那一步就往外擲，後面的步驟都不做
        Assert.False(new MailNotifyStateStore(_fx.Blob("mail_notify_state")).Get().FreshnessAlertActive);
    }

    [Fact]
    public async Task 沒有設定站台網址時句子照寫_不附連結()
    {
        var body = await SendWeekly(s => s.SiteBaseUrl = "");

        Assert.Contains("全站還沒結案的風險共 0 筆", body);
        Assert.DoesNotContain("records?", body);
    }
}
