using LogForesight.Core.Models;
using LogForesight.Core.Persistence;
using LogForesight.Web.Models.Dto;
using LogForesight.Web.Services;
using LogForesight.Web.Services.Mail;
using Xunit;

namespace LogForesight.Tests;

/// <summary>站台主機 Security 記錄檔讀不到：健康頁原因與執行總表警告共用同一個判定。</summary>
[Collection("CryptoKeyState")]
public sealed class LocalSecurityLogCheckTests : IDisposable
{
    private const string Site = "SITE-HOST";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lf-seclog-" + Guid.NewGuid().ToString("N"));
    private readonly StorageBackend _backend;
    private readonly FakeHostStore _hosts = new();
    private bool _windows = true;

    public LocalSecurityLogCheckTests()
    {
        CryptoHelper.ResetForTests();
        CryptoKeyBootstrapper.KeyMismatch = false;
        CryptoKeyBootstrapper.KeyLocationWarning = null;
        Directory.CreateDirectory(_dir);
        _backend = new StorageBackend(
            new StorageSettings { Type = "Sqlite", ConnectionString = $"Data Source={Path.Combine(_dir, "s.db")}" }, _dir);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static DateTime Day(int back) => DateTime.Today.AddDays(-back);

    private ScheduleOptionsStore Schedule() => new(_backend.Blob("schedule_options"));

    private BatchRunStore Runs() => new(_backend.LogStore("batch_runs"), _backend.LogStore("batch_run_logs"));

    private LocalSecurityLogCheck Check() =>
        new(_hosts, _backend.RecordStore(), Schedule(), () => Site.ToLowerInvariant(), () => _windows);

    private WebHost AddSite(bool active = true, string name = Site) =>
        _hosts.Upsert(new WebHost { HostName = name, Source = "local", Active = active });

    private void AddRecord(WebHost host, DateTime date, bool? available, AnalysisLogSource source = AnalysisLogSource.Local) =>
        _backend.RecordStore().Append(new DailyAnalysisRecord
        {
            HostId = host.HostId, Host = host.HostName, Date = date, RiskLevel = "低",
            SecurityLogAvailable = available, LogSource = source
        });

    /// <summary>執行日＝資料日的隔天，本機階段結果依參數。</summary>
    private void AddRun(DateTime dataDate, string outcome)
    {
        var started = dataDate.AddDays(1).AddHours(1);
        Runs().StartRun(new BatchRun
        {
            HostName = Site, StartedAt = started, FinishedAt = started.AddMinutes(5), ExitCode = 0,
            Phases = new List<RunPhaseRecord> { new(RunTimingPhases.Local, started) { Outcome = outcome } }
        });
    }

    private HealthService Health()
    {
        var freshness = new ScheduleFreshnessService(Runs(), Schedule());
        var mail = new MailNotificationService(
            new FakeSystemSettingsStore(), new FakeSmtpMailSender(), new FakeHostStore(), new FakeUserStore(),
            new FakeUserGroupStore(), new FakeGroupAccessStore(), new FakeAnalysisRecordQuery(), new FakeHandlingStore(),
            new MailNotifyStateStore(_backend.Blob("mail_notify_state")), freshness, new WorkOrderOutboxStore(_backend.Blob(WorkOrderOutboxStore.BlobKey)),
            new FakeWorkOrderStore(new FakeIssueCaseStore()), new FakeIssueCaseStore(), new FakeRuleStore());
        return new HealthService(_backend, new SchedulerRunState(), _backend.TopIssueBackfiller(), mail, freshness,
            securityLog: Check());
    }

    private RunMonitorService Monitor() => new(Runs(), _hosts, _backend.RecordStore(), new FakeUserStore(), Schedule(),
        new UserDisplayNameService(new FakeSystemSettingsStore()), securityLog: Check());

    private List<HealthReason> SecurityReasons() =>
        Health().GetDetail().StatusReasons.Where(r => r.Key == "securityLog").ToList();

    private RunDaySummaryDto Summary(DateTime dataDate) =>
        Monitor().GetDaySummaries(10, 1, 30).Single(s => s.Date == dataDate.ToString("yyyy-MM-dd"));

    private RunDayHostStatusDto Cell(DateTime dataDate) =>
        Assert.Single(Monitor().GetDayDetailPage(dataDate, 1, 50, null, null).Items, d => d.HostName == Site);

    [Fact]
    public void 輕量日狀態查詢帶出Security讀取狀況()
    {
        var host = AddSite();
        AddRecord(host, Day(2), available: false);

        var record = Assert.Single(_backend.RecordStore().QueryDayStatusLightweight(
            new RecordQueryFilter { From = Day(5), To = Day(0) }));

        Assert.False(record.SecurityLogAvailable);
    }

    [Fact]
    public void 最近一個本機日讀不到_健康原因恰一條()
    {
        var host = AddSite();
        AddRecord(host, Day(3), available: false);
        AddRecord(host, Day(2), available: false);

        var reason = Assert.Single(SecurityReasons());

        Assert.Equal(
            "站台主機讀不到 Security 記錄檔，登入與權限類事件沒有分析（最近一次 " +
            Day(2).ToString("MM/dd", System.Globalization.CultureInfo.InvariantCulture) +
            "）；請把執行站台的帳號加入「Event Log Readers」群組，並重新啟動站台服務（IIS 為應用程式集區）；下次分析讀得到後，這則提醒才會消失。" +
            "不分析這台時，到排程設定關掉「分析本機主機」。", reason.Text);
    }

    /// <summary>PRTG 紀錄沒有這一欄、NetIQ 紀錄固定寫讀得到：都不代表本機讀得到</summary>
    [Theory]
    [InlineData(AnalysisLogSource.Prtg, null)]
    [InlineData(AnalysisLogSource.Netiq, true)]
    public void 較新的其他來源紀錄不會蓋掉讀不到的本機日(AnalysisLogSource source, bool? available)
    {
        var host = AddSite();
        AddRecord(host, Day(3), available: false);
        AddRecord(host, Day(2), available, source);

        Assert.Single(SecurityReasons());
    }

    /// <summary>管理員把 Security 從掃描頻道拿掉後，那一天的紀錄沒有這一欄：已經不分析它了，提醒不該再掛 30 天</summary>
    [Fact]
    public void 較新的本機日沒有掃Security時不再提醒_執行總表照舊標讀不到的那天()
    {
        var host = AddSite();
        AddRecord(host, Day(3), available: false);
        AddRecord(host, Day(2), available: null);

        Assert.Empty(SecurityReasons());
        Assert.True(Check().Read(Day(5), Day(0)).IsUnreadable(host.HostId, Day(3)));
        Assert.False(Check().Read(Day(5), Day(0)).IsUnreadable(host.HostId, Day(2)));
    }

    [Theory]
    [InlineData(30, 1)]
    [InlineData(31, 0)]
    public void 只看最近30天的本機紀錄(int daysAgo, int expected)
    {
        AddRecord(AddSite(), Day(daysAgo), available: false);

        Assert.Equal(expected, SecurityReasons().Count);
    }

    [Theory]
    [InlineData("本機分析停用")]
    [InlineData("主機停用")]
    [InlineData("非Windows")]
    [InlineData("最近一天讀得到")]
    [InlineData("名稱不是這台")]
    [InlineData("沒有紀錄")]
    [InlineData("欄位為空")]
    public void 條件不成立時健康原因不出現(string variant)
    {
        var host = AddSite(active: variant != "主機停用", name: variant == "名稱不是這台" ? "OTHER-HOST" : Site);
        if (variant == "本機分析停用") Schedule().Update(o => o.LocalAnalysisEnabled = false);
        if (variant == "非Windows") _windows = false;
        if (variant != "沒有紀錄") AddRecord(host, Day(3), available: variant == "欄位為空" ? null : false);
        if (variant == "最近一天讀得到") AddRecord(host, Day(2), available: true);

        Assert.Empty(SecurityReasons());
    }

    [Fact]
    public void 總表_成功日讀不到變警告_明細寫出原因()
    {
        var host = AddSite();
        AddRecord(host, Day(2), available: false);
        AddRun(Day(2), RunPhaseOutcomes.Success);

        var summary = Summary(Day(2));
        Assert.Equal(1, summary.WarningCount);
        Assert.Equal(0, summary.SuccessCount);
        Assert.Equal("全部成功，其中 1 台有警告", summary.Conclusion);
        var cell = Cell(Day(2));
        Assert.Equal("warning", cell.Status);
        Assert.Equal("讀不到 Security 記錄檔，登入與權限類事件沒有分析", cell.StatusNote);
    }

    [Fact]
    public void 總表_回補日讀不到變警告()
    {
        var host = AddSite();
        AddRecord(host, Day(3), available: false);

        var summary = Summary(Day(3));
        Assert.Equal(1, summary.WarningCount);
        Assert.Equal(0, summary.BackfilledCount);
        Assert.Equal("warning", Cell(Day(3)).Status);
    }

    [Theory]
    [InlineData(RunPhaseOutcomes.Failed, "failed")]
    [InlineData(RunPhaseOutcomes.Stopped, "stopped")]
    public void 總表_失敗與停止日不動(string outcome, string expected)
    {
        var host = AddSite();
        AddRecord(host, Day(2), available: false);
        AddRun(Day(2), outcome);

        var cell = Cell(Day(2));
        Assert.Equal(expected, cell.Status);
        Assert.Null(cell.StatusNote);
        Assert.Equal(0, Summary(Day(2)).WarningCount);
    }

    /// <summary>站台主機登錄為 NetIQ 來源時，總表那一格說的是 Sentinel 的取數結果，本機讀不讀得到不改它</summary>
    [Fact]
    public void 總表_站台主機登錄為NetIQ來源時不動()
    {
        var host = AddSite();
        host.Source = "netiq";
        _hosts.Upsert(host);
        AddRecord(host, Day(2), available: false);

        var cell = Cell(Day(2));
        Assert.Equal("success", cell.Status);
        Assert.Null(cell.StatusNote);
        Assert.Equal(0, Summary(Day(2)).WarningCount);
    }

    [Theory]
    [InlineData("本機分析停用")]
    [InlineData("主機停用")]
    public void 事後關掉本機分析_健康不再提醒_總表歷史列仍是警告(string variant)
    {
        var host = AddSite();
        AddRecord(host, Day(2), available: false);
        AddRun(Day(2), RunPhaseOutcomes.Success);
        if (variant == "本機分析停用") Schedule().Update(o => o.LocalAnalysisEnabled = false);
        else { host.Active = false; _hosts.Upsert(host); }

        Assert.Empty(SecurityReasons());
        Assert.Equal("warning", Cell(Day(2)).Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 健康與總表對同一天的判定一致(bool available)
    {
        var host = AddSite();
        AddRecord(host, Day(2), available);
        AddRun(Day(2), RunPhaseOutcomes.Success);

        Assert.Equal(available ? 0 : 1, SecurityReasons().Count);
        Assert.Equal(available ? "success" : "warning", Cell(Day(2)).Status);
    }
}
