using System.Text.Json;
using LogForesight.Core.Persistence.Sql;
using LogForesight.Core.Service;
using LogForesight.Web.Controllers.Api;
using LogForesight.Web.Models.Dto;
using LogForesight.Web.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// NetiqPipelineService 的行為基準測試（docs/archive/FEEDBACK-12-PLAN.md §3.8-3）。
///
/// 本體過去零整合測試——只測過靜態純函式（<c>ResolveLookbackDays</c>／<c>ResolveParallelism</c>）
/// 與計數器原子性，改動兩階段拆分（§3.4）之前，先對**現行為**（批次查詢→逐台分析→寫入）釘住
/// 幾個關鍵斷言，改造時才有安全網接得住。刻意選最小可行的固定裝置：
/// 一台 Sentinel、一至兩台 Windows 主機、假搜尋用戶端、假 AI，全程走真正的
/// <see cref="StorageBackend"/>（SQLite 檔案）驗證寫入端到端可讀回。
/// 其中「Sentinel 密碼解不開」案會設 <see cref="CryptoHelper"/> 的全域解密失敗旗標，整個類別放 CryptoKeyState 集合序列化。
/// </summary>
[Collection("CryptoKeyState")]
public sealed class NetiqPipelineBaselineTests : IDisposable
{
    private const string UndecryptableCipher = "enc:v2:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lf-netiq-pipeline-" + Guid.NewGuid().ToString("N"));
    private readonly StorageBackend _backend;
    private readonly FakeHostStore _hosts = new();
    private readonly FakeSentinelStore _sentinels = new();
    private readonly FakeSuppressionStore _suppressions = new();
    private readonly FakeAiService _ai = new();
    private readonly FakeSentinelSearchClient _client = new();
    private readonly List<string> _console = new();

    public NetiqPipelineBaselineTests()
    {
        CryptoHelper.ResetForTests();
        Directory.CreateDirectory(_dir);
        _backend = new StorageBackend(
            new StorageSettings { Type = "Sqlite", ConnectionString = $"Data Source={Path.Combine(_dir, "p.db")}" }, _dir);
    }

    public void Dispose()
    {
        CryptoHelper.ResetForTests();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { /* 暫存目錄刪不掉不影響結論 */ }
        GC.SuppressFinalize(this);
    }

    private Sentinel AddSentinel(string name = "S1") =>
        _sentinels.Upsert(new Sentinel { Name = name, BaseUrl = "https://x", Username = "u", PasswordEnc = "p", Active = true });

    private WebHost AddWindowsHost(Sentinel sentinel, string ip, string hostName) =>
        _hosts.Upsert(new WebHost
        {
            HostName = hostName, IpAddress = ip, Os = WebHost.OsWindows,
            SentinelId = sentinel.SentinelId, NetiqServer = sentinel.Name, Source = "netiq", Active = true
        });

    private WebHost AddLinuxHost(Sentinel sentinel, string ip, string hostName) =>
        _hosts.Upsert(new WebHost
        {
            HostName = hostName, IpAddress = ip, Os = WebHost.OsLinux,
            SentinelId = sentinel.SentinelId, NetiqServer = sentinel.Name, Source = "netiq", Active = true
        });

    /// <summary>10 筆 sshd 暴力破解樣本（docs/archive/FEEDBACK-12-PLAN.md §4.0 第四次 probe 實際樣本格式）
    /// ——10 筆剛好達 builtin-linux-ssh-bruteforce 的 CountThreshold，聚合後應命中滿嚴重度 High。</summary>
    private static SentinelEvent LinuxBruteforceEvent(string ip, int index) => new(new Dictionary<string, string>
    {
        [SentinelFieldMap.HostIp] = ip,
        [SentinelFieldMap.HostName] = "linux01",
        [SentinelFieldMap.LinuxProgram] = "sshd",
        [SentinelFieldMap.Timestamp] = DateTime.UtcNow.AddMinutes(-index).ToString("O"),
        [SentinelFieldMap.Severity] = "1",
        [SentinelFieldMap.Message] = $"Failed password for invalid user test{index} from 10.9.9.9 port 22 ssh2"
    });

    /// <summary>命中 builtin-security-audit-log-cleared-1102（ElevatesDayRisk=true）的假事件——
    /// 用來讓某個主機日落在「非低風險」，藉此驗證 useAi=true 時真的會呼叫 AI。</summary>
    private static SentinelEvent HighRiskEvent(string ip) => new(new Dictionary<string, string>
    {
        [SentinelFieldMap.HostIp] = ip,
        [SentinelFieldMap.HostName] = "dc01",
        [SentinelFieldMap.EventId] = "1102",
        [SentinelFieldMap.Source] = "Microsoft-Windows-Security-Auditing",
        [SentinelFieldMap.LogName] = "Security",
        [SentinelFieldMap.Timestamp] = DateTime.UtcNow.ToString("O"),
        [SentinelFieldMap.Severity] = "4",
        [SentinelFieldMap.Message] = "稽核記錄檔已清除",
        [SentinelFieldMap.XdasOutcome] = "1"
    });

    private NetiqPipelineService MakePipeline(bool useAi = false, NetiqOptions? options = null, IHostStore? overrideHosts = null,
        INetiqHostDayTimingCollector? hostDayTiming = null, bool onlyMissingOrFailed = false,
        Func<Sentinel, ISentinelSearchClient>? clientFactory = null, int resumeRetryDays = 0, long runSeed = 0,
        DateTime? runStartedUtc = null, bool ledgerRetryOnly = false, RerunMode rerunMode = RerunMode.None)
    {
        var netiqOptions = options ?? new NetiqOptions { BackfillDays = 1 };
        var hosts = overrideHosts ?? _hosts;
        var reportSink = new FakeReportSink();
        var reportService = new RiskReportService(_ai, reportSink);
        var batchRunStore = new BatchRunStore(_backend.LogStore("baseline_runs"), _backend.LogStore("baseline_run_logs"));
        var runRecorder = new BatchRunRecorder(batchRunStore, "test-host", Array.Empty<string>());
        hostDayTiming?.Begin(runRecorder.RunId);
        var caseCoordinator = new IssueCaseCoordinator(
            _backend.IssueCaseStore(), _backend.IssueHandlingStore(), _backend.RecordHandlingStore(),
            _backend.RecordStore(), hosts, new IssueOwnerStore(_backend.Blob("issue_owners")));
        var dispatch = NightlyDispatchFakes.Create(
            _backend.IssueCaseStore(), _backend.IssueHandlingStore(), _backend.RecordHandlingStore(), hosts,
            new IssueOwnerStore(_backend.Blob("issue_owners")), caseCoordinator);
        var console = new RecordingRunConsole(_console);

        return new NetiqPipelineService(
            _backend, netiqOptions, _sentinels, hosts, new EventLogService(),
            _ai, _suppressions, reportService, runRecorder, caseCoordinator, dispatch, console,
            riskyEventStore: null, rawEventRetentionDays: 14, useAi: useAi, progress: null,
            clientFactory: clientFactory ?? FakeSentinelSearchClientFactory.Single(_client), hostDayTiming: hostDayTiming,
            onlyMissingOrFailed: onlyMissingOrFailed, resumeRetryDays: resumeRetryDays, runStartedUtc: runStartedUtc, ledgerRetryOnly: ledgerRetryOnly,
            rerunMode: rerunMode);
    }

    /// <summary>基準 1：全程零事件的乾淨主機——統計模式寫入一筆低風險紀錄，AI 完全不被呼叫。</summary>
    // ── 排程續跑：回空複查、重查上限、舊日補回（第 64 輪 C-1、C-4、C-5）──────────

    private IReadOnlyDictionary<(long HostId, DateTime Date), NetiqSourceAttempt.AttemptHistory> History(DateTime date) =>
        NetiqSourceAttempt.ReadHistory(_backend, date, date, DateTime.Today);

    [Fact]
    public async Task 排程續跑_回空第一次不寫父紀錄_第二次仍空才定案()
    {
        var sentinel = AddSentinel();
        var host = AddWindowsHost(sentinel, "10.0.0.1", "HOST-A");
        var yesterday = DateTime.Today.AddDays(-1);
        var store = _backend.RecordStore(new HostKey { HostId = host.HostId, HostName = "HOST-A" });

        var first = await MakePipeline(resumeRetryDays: 7).RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        Assert.Equal(1, first.EmptyDeferred);
        Assert.Equal(0, first.RerunDaysRetained); // 沒有舊結果可保留，不該出現在「保留原結果」統計
        Assert.Equal(1, first.HostDaysDone);      // 進度條仍要走完
        Assert.Equal(0, first.HostDaysAnalyzed);
        Assert.Empty(store.ReadRecent(yesterday, 1));
        Assert.Equal(NetiqAttemptStatus.EmptyOnce, History(yesterday)[(host.HostId, yesterday)].LatestStatus);

        var second = await MakePipeline(resumeRetryDays: 7, runStartedUtc: DateTime.UtcNow.Add(ScheduleCalculator.EmptyRecheckGap))
            .RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        Assert.Equal(0, second.EmptyDeferred);
        Assert.Equal(1, second.HostDaysAnalyzed);
        var record = Assert.Single(store.ReadRecent(yesterday, 1));
        Assert.NotEqual(NetiqAttemptStatus.EmptyOnce, record.LatestNetiqAttemptStatus);
        Assert.Equal(NetiqAttemptStatus.Success, History(yesterday)[(host.HostId, yesterday)].LatestStatus);
    }

    /// <summary>該主機日帳本最後一次嘗試的時刻（UTC）。</summary>
    private DateTime LastAttemptUtc(long hostId, DateTime date) => History(date)[(hostId, date)].LastAttemptAtUtc;

    [Fact]
    public async Task 排程續跑_空資料待複查_未滿60分延後_滿60分才複查()
    {
        var sentinel = AddSentinel();
        var host = AddWindowsHost(sentinel, "10.0.0.1", "HOST-A");
        var yesterday = DateTime.Today.AddDays(-1);
        var store = _backend.RecordStore(new HostKey { HostId = host.HostId, HostName = "HOST-A" });

        var first = await MakePipeline(resumeRetryDays: 7).RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);
        Assert.Equal(1, first.EmptyDeferred);
        Assert.Equal(0, first.EmptyRecheckDeferred);
        var attemptAt = LastAttemptUtc(host.HostId, yesterday);
        var requestsAfterFirst = _client.Requests.Count;

        // 59 分：不在計畫、不送查詢、帳本沒有新回執
        var tooEarly = await MakePipeline(resumeRetryDays: 7, runStartedUtc: attemptAt.AddMinutes(59))
            .RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);
        Assert.Equal(1, tooEarly.EmptyRecheckDeferred);
        Assert.Equal(0, tooEarly.EmptyDeferred);
        Assert.Equal(0, tooEarly.HostDaysAnalyzed);
        Assert.Equal(requestsAfterFirst, _client.Requests.Count);
        Assert.Empty(store.ReadRecent(yesterday, 1));
        var unchanged = History(yesterday)[(host.HostId, yesterday)];
        Assert.Equal(NetiqAttemptStatus.EmptyOnce, unchanged.LatestStatus);
        Assert.Equal(attemptAt, unchanged.LastAttemptAtUtc);
        Assert.Equal(1, unchanged.RetryRunsToday);

        // 60 分：進計畫、送查詢、仍空就定案
        var due = await MakePipeline(resumeRetryDays: 7, runStartedUtc: attemptAt.AddMinutes(60))
            .RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);
        Assert.Equal(0, due.EmptyRecheckDeferred);
        Assert.Equal(1, due.HostDaysAnalyzed);
        Assert.True(_client.Requests.Count > requestsAfterFirst);
        Assert.Equal(NetiqAttemptStatus.Success, History(yesterday)[(host.HostId, yesterday)].LatestStatus);
    }

    [Fact]
    public async Task 空資料複查趟_只查帳本有待重查的主機_帳本讀不到時退回全部()
    {
        var sentinel = AddSentinel();
        var pending = AddWindowsHost(sentinel, "10.0.0.1", "HOST-A");
        var first = await MakePipeline(resumeRetryDays: 7).RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);
        Assert.Equal(1, first.EmptyDeferred);
        var attemptAt = LastAttemptUtc(pending.HostId, DateTime.Today.AddDays(-1));

        // 第一趟之後才登錄的主機：昨天缺漏、但帳本沒有它的紀錄
        AddWindowsHost(sentinel, "10.0.0.2", "HOST-B");

        var narrowed = await MakePipeline(resumeRetryDays: 7, runStartedUtc: attemptAt.AddMinutes(60), ledgerRetryOnly: true)
            .RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);
        Assert.Equal(1, narrowed.HostDaysAnalyzed);   // 只有帳本裡的 HOST-A
        Assert.Equal(0, narrowed.EmptyDeferred);      // HOST-B 沒有進計畫（進了就會因回 0 筆被記成待複查）

        // 帳本關閉（resumeRetryDays=0 → 不讀帳本）時旗標不生效：兩台都進計畫
        var fallback = await MakePipeline(ledgerRetryOnly: true)
            .RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);
        Assert.Equal(1, fallback.HostDaysAnalyzed);   // HOST-A 已定案，剩 HOST-B
    }

    [Fact]
    public async Task 空資料複查趟_Sentinel整台失敗_只把帳本主機計為失敗()
    {
        var sentinel = AddSentinel();
        var pending = AddWindowsHost(sentinel, "10.0.0.1", "HOST-A");
        await MakePipeline(resumeRetryDays: 7).RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);
        var attemptAt = LastAttemptUtc(pending.HostId, DateTime.Today.AddDays(-1));
        AddWindowsHost(sentinel, "10.0.0.2", "HOST-B");   // 不在帳本裡，本趟沒要查它

        var failed = await MakePipeline(resumeRetryDays: 7, runStartedUtc: attemptAt.AddMinutes(60), ledgerRetryOnly: true,
                clientFactory: _ => throw new InvalidOperationException("Sentinel 連不上"))
            .RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        // 收窄前的整台主機數是 2：算成 2 會把沒要查的主機灌進失敗數、並替它寫失敗回執
        Assert.Equal(1, failed.HostsFailed);
    }

    [Fact]
    public async Task 非排程_沒有帳本_不套用空資料複查間隔()
    {
        var sentinel = AddSentinel();
        AddWindowsHost(sentinel, "10.0.0.1", "HOST-A");

        // 手動趟（resumeRetryDays=0 → 不讀帳本）：就算本趟開始時刻很早也不延後
        var result = await MakePipeline(runStartedUtc: DateTime.UtcNow.AddHours(-5))
            .RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        Assert.Equal(0, result.EmptyRecheckDeferred);
        Assert.Equal(1, result.HostDaysAnalyzed);
    }

    [Fact]
    public async Task 非排程_回空照舊立刻定案()
    {
        var sentinel = AddSentinel();
        AddWindowsHost(sentinel, "10.0.0.1", "HOST-A");

        var result = await MakePipeline().RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        Assert.Equal(0, result.EmptyDeferred);
        Assert.Equal(1, result.HostDaysAnalyzed);
    }

    [Fact]
    public async Task 排程續跑_回望超過7天_窗外的回空複查也會定案()
    {
        var sentinel = AddSentinel();
        var host = AddWindowsHost(sentinel, "10.0.0.1", "HOST-A");
        var options = new NetiqOptions { BackfillDays = 9 };
        var nineDaysAgo = DateTime.Today.AddDays(-9);

        await MakePipeline(options: options, resumeRetryDays: 7).RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);
        Assert.Equal(NetiqAttemptStatus.EmptyOnce, History(nineDaysAgo)[(host.HostId, nineDaysAgo)].LatestStatus);

        var second = await MakePipeline(options: options, resumeRetryDays: 7, runStartedUtc: DateTime.UtcNow.Add(ScheduleCalculator.EmptyRecheckGap))
            .RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        // 第二趟讀得到 9 天前的 empty-once，照常定案；讀不到的話會再寫一次 empty-once，每晚空轉
        Assert.Equal(0, second.EmptyDeferred);
        Assert.Equal(NetiqAttemptStatus.Success, History(nineDaysAgo)[(host.HostId, nineDaysAgo)].LatestStatus);
    }

    [Fact]
    public async Task 排程續跑_Sentinel帳密未設定_主機日留失敗回執()
    {
        var sentinel = _sentinels.Upsert(new Sentinel { Name = "S-EMPTY", BaseUrl = "https://x", Username = "u", PasswordEnc = null, Active = true });
        var host = AddWindowsHost(sentinel, "10.0.0.1", "HOST-A");
        var yesterday = DateTime.Today.AddDays(-1);

        await MakePipeline(resumeRetryDays: 7).RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        Assert.Equal(NetiqAttemptStatus.Failed, History(yesterday)[(host.HostId, yesterday)].LatestStatus);
        Assert.Empty(_client.Requests);
    }

    [Fact]
    public async Task 排程續跑_窗外只補帳本記著失敗的日子_從沒嘗試過的不補()
    {
        var sentinel = AddSentinel();
        var host = AddWindowsHost(sentinel, "10.0.0.1", "HOST-A");
        var threeDaysAgo = DateTime.Today.AddDays(-3);
        NetiqSourceAttempt.RecordBatch(_backend, new[] { host.HostId }, threeDaysAgo, 1, NetiqAttemptStatus.Failed, DateTime.UtcNow.AddDays(-2));

        await MakePipeline(resumeRetryDays: 7).RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        var ledger = NetiqSourceAttempt.ReadLatest(_backend, DateTime.Today.AddDays(-7), DateTime.Today.AddDays(-1));
        // 昨天（常態回望）與三天前（帳本記著失敗）都查了；其他日子從沒嘗試過，一筆都不該有
        Assert.Equal(new[] { threeDaysAgo, DateTime.Today.AddDays(-1) },
            ledger.Keys.Where(k => k.HostId == host.HostId).Select(k => k.Date).OrderBy(d => d));
        Assert.NotEqual(NetiqAttemptStatus.Failed, ledger[(host.HostId, threeDaysAgo)].Status);
    }

    [Fact]
    public async Task 排程續跑_窗口到點_沒開始的主機日也留回執_已開始的不被蓋掉()
    {
        var sentinel = AddSentinel();
        var host = AddWindowsHost(sentinel, "10.0.0.1", "HOST-A");
        var options = new NetiqOptions { BackfillDays = 3 };
        using var cts = new CancellationTokenSource();
        var calls = 0;
        // 由舊到新逐日查：第 1 天回空（empty-once）、第 2 天查到一半窗口到點、第 3 天根本沒開始
        _client.Responder = _ =>
        {
            if (++calls == 1) return new SentinelSearchResult { Events = Array.Empty<SentinelEvent>(), Found = 0, State = SentinelJobState.Completed };
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            MakePipeline(options: options, resumeRetryDays: 7).RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14, cts.Token));

        var ledger = NetiqSourceAttempt.ReadLatest(_backend, DateTime.Today.AddDays(-3), DateTime.Today.AddDays(-1));
        Assert.Equal(NetiqAttemptStatus.EmptyOnce, ledger[(host.HostId, DateTime.Today.AddDays(-3))].Status);
        Assert.Equal(NetiqAttemptStatus.Stopped, ledger[(host.HostId, DateTime.Today.AddDays(-2))].Status);
        Assert.Equal(NetiqAttemptStatus.Stopped, ledger[(host.HostId, DateTime.Today.AddDays(-1))].Status);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task 排程續跑_整台Sentinel失敗_主機日留失敗回執_隔天補得回來()
    {
        var sentinel = AddSentinel();
        var host = AddWindowsHost(sentinel, "10.0.0.1", "HOST-A");
        var yesterday = DateTime.Today.AddDays(-1);

        var result = await MakePipeline(resumeRetryDays: 7, clientFactory: _ => throw new InvalidOperationException("連不上"))
            .RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        Assert.Equal(1, result.HostsFailed);
        Assert.Equal(NetiqAttemptStatus.Failed, History(yesterday)[(host.HostId, yesterday)].LatestStatus);
    }

    [Fact]
    public async Task 排程續跑_Sentinel密碼解不開_主機日留失敗回執_憑證修好後補得回來()
    {
        var sentinel = _sentinels.Upsert(new Sentinel
        {
            Name = "S-BAD", BaseUrl = "https://x", Username = "u", PasswordEnc = UndecryptableCipher, Active = true
        });
        var host = AddWindowsHost(sentinel, "10.0.0.1", "HOST-A");
        var yesterday = DateTime.Today.AddDays(-1);

        await MakePipeline(resumeRetryDays: 7).RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        Assert.Equal(NetiqAttemptStatus.Failed, History(yesterday)[(host.HostId, yesterday)].LatestStatus);
        Assert.Empty(_client.Requests);
    }

    [Fact]
    public async Task 手動趟_整台Sentinel失敗_不寫帳本()
    {
        var sentinel = AddSentinel();
        AddWindowsHost(sentinel, "10.0.0.1", "HOST-A");

        await MakePipeline(clientFactory: _ => throw new InvalidOperationException("連不上"))
            .RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        Assert.Empty(History(DateTime.Today.AddDays(-1)));
    }

    [Fact]
    public async Task 排程續跑_今天已重查兩趟失敗_不再查_隔天歸零()
    {
        var sentinel = AddSentinel();
        var host = AddWindowsHost(sentinel, "10.0.0.1", "HOST-A");
        var threeDaysAgo = DateTime.Today.AddDays(-3);
        NetiqSourceAttempt.RecordBatch(_backend, new[] { host.HostId }, threeDaysAgo, 1, NetiqAttemptStatus.Failed);
        NetiqSourceAttempt.RecordBatch(_backend, new[] { host.HostId }, threeDaysAgo, 2, NetiqAttemptStatus.Failed);
        var before = NetiqSourceAttempt.ReadLatest(_backend, threeDaysAgo, threeDaysAgo)[(host.HostId, threeDaysAgo)];

        await MakePipeline(resumeRetryDays: 7).RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        Assert.Equal(before, NetiqSourceAttempt.ReadLatest(_backend, threeDaysAgo, threeDaysAgo)[(host.HostId, threeDaysAgo)]);
        // 同一份回執換個「今天」來看：隔天計數歸零，可以再試
        var tomorrow = NetiqSourceAttempt.ReadHistory(_backend, threeDaysAgo, threeDaysAgo, DateTime.Today.AddDays(1))[(host.HostId, threeDaysAgo)];
        Assert.False(NetiqAttemptStatus.AutoRetryExhausted(tomorrow));
    }

    [Fact]
    public async Task 續跑整合_第一趟失敗的下一趟才查_已完成的不再發查詢()
    {
        var sentinel = AddSentinel();
        var done = AddWindowsHost(sentinel, "10.0.0.1", "HOST-DONE");
        var failed = AddWindowsHost(sentinel, "10.0.0.2", "HOST-FAILED");
        var yesterday = DateTime.Today.AddDays(-1);
        var doneRecord = new DailyAnalysisRecord { HostId = done.HostId, Host = done.HostName, Date = yesterday, RiskLevel = RiskLevels.Low, LogSource = AnalysisLogSource.Netiq, LatestNetiqAttemptStatus = NetiqAttemptStatus.Success };
        _backend.RecordStore(new HostKey { HostId = done.HostId, HostName = done.HostName }).Append(doneRecord);
        NetiqSourceAttempt.RecordBatch(_backend, new[] { done.HostId }, yesterday, 1, NetiqAttemptStatus.Success);
        NetiqSourceAttempt.RecordBatch(_backend, new[] { failed.HostId }, yesterday, 1, NetiqAttemptStatus.Failed);

        await MakePipeline(resumeRetryDays: 7).RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        var request = Assert.Single(_client.Requests);
        Assert.Contains("10.0.0.2", request.Filter);
        Assert.DoesNotContain("10.0.0.1", request.Filter);
    }

    [Fact]
    public void 截斷類重查上限累計_不隨日期歸零()
    {
        var exhausted = new NetiqSourceAttempt.AttemptHistory(NetiqAttemptStatus.Partial, TruncatedRuns: 2, RetryRunsToday: 0, LastAttemptAtUtc: DateTime.UtcNow);
        var notYet = new NetiqSourceAttempt.AttemptHistory(NetiqAttemptStatus.RetainedIncomplete, TruncatedRuns: 1, RetryRunsToday: 0, LastAttemptAtUtc: DateTime.UtcNow);
        Assert.True(NetiqAttemptStatus.AutoRetryExhausted(exhausted));
        Assert.False(NetiqAttemptStatus.AutoRetryExhausted(notYet));
    }

    [Fact]
    public void 同一趟多筆回執_只算一趟()
    {
        var sentinel = AddSentinel();
        var host = AddWindowsHost(sentinel, "10.0.0.1", "HOST-A");
        var day = DateTime.Today.AddDays(-2);
        NetiqSourceAttempt.RecordBatch(_backend, new[] { host.HostId }, day, 5, NetiqAttemptStatus.RetainedIncomplete);
        NetiqSourceAttempt.RecordBatch(_backend, new[] { host.HostId }, day, 5, NetiqAttemptStatus.RetainedIncomplete);

        var history = History(day)[(host.HostId, day)];

        Assert.Equal(1, history.TruncatedRuns);
        Assert.Equal(1, history.RetryRunsToday);

        // 帳本每個主機日只留一列，累計要跟著回執走；不同趟才加
        NetiqSourceAttempt.RecordBatch(_backend, new[] { host.HostId }, day, 6, NetiqAttemptStatus.Running);
        NetiqSourceAttempt.RecordBatch(_backend, new[] { host.HostId }, day, 6, NetiqAttemptStatus.Partial);
        history = History(day)[(host.HostId, day)];
        Assert.Equal(2, history.TruncatedRuns);
        Assert.Equal(2, history.RetryRunsToday);
    }

    [Fact]
    public void 同一趟的回執_跨午夜不歸零_先失敗後截斷補計截斷()
    {
        var date = new DateTime(2026, 11, 1);
        var beforeMidnight = new DateTime(2026, 11, 2, 23, 59, 0, DateTimeKind.Local).ToUniversalTime();
        var afterMidnight = new DateTime(2026, 11, 3, 0, 1, 0, DateTimeKind.Local).ToUniversalTime();

        var failed = new NetiqSourceAttempt.Receipt(7, 1, date, NetiqAttemptStatus.Failed, beforeMidnight).AfterPrevious(null);
        var partial = new NetiqSourceAttempt.Receipt(7, 1, date, NetiqAttemptStatus.Partial, afterMidnight).AfterPrevious(failed);

        Assert.Equal(1, failed.RetryRuns);
        Assert.Equal(1, partial.RetryRuns);                       // 同一趟只算一次，也不因跨午夜歸零
        Assert.Equal(failed.RetryDay, partial.RetryDay);           // 計數日跟著那趟第一筆
        Assert.Equal(1, partial.TruncatedRuns);                    // 二分重查後才知道是截斷，要補計
        var again = new NetiqSourceAttempt.Receipt(7, 1, date, NetiqAttemptStatus.Partial, afterMidnight.AddMinutes(1)).AfterPrevious(partial);
        Assert.Equal(1, again.TruncatedRuns);                      // 同趟連續兩筆截斷不重複計
    }

    [Fact]
    public void 舊回執缺累計欄位_從零開始算不擲例外()
    {
        var old = System.Text.Json.JsonSerializer.Deserialize<NetiqSourceAttempt.Receipt>(
            "{\"RunId\":3,\"HostId\":1,\"Date\":\"2026-11-01T00:00:00\",\"Status\":\"failed\",\"AttemptAtUtc\":\"2026-11-01T00:00:00Z\"}")!;
        Assert.Equal(0, old.RetryRuns);
        Assert.Equal(0, old.TruncatedRuns);
        var next = new NetiqSourceAttempt.Receipt(4, 1, old.Date, NetiqAttemptStatus.Failed, DateTime.UtcNow).AfterPrevious(old);
        Assert.Equal(1, next.RetryRuns);
    }

    /// <summary>
    /// J7（管線層）：帳本寫入本身擲例外（資料庫層級故障，不是單列損毀）時，帳本只是輔助紀錄——
    /// 本趟每台主機照常分析寫入、該台 Sentinel 不被整台記成失敗，已分析的主機日也不被重複計入失敗。
    /// 故障以 SQLite 觸發器注入：任何寫到「NetIQ 嘗試回執」鍵的 lf_log_lines 都擲例外。
    /// </summary>
    [Fact]
    public async Task J7_帳本寫入擲例外_其他主機照常處理_Sentinel不記整台失敗_不重複計失敗()
    {
        var sentinel = AddSentinel();
        var hostA = AddWindowsHost(sentinel, "10.0.0.1", "HOST-A");
        var hostB = AddWindowsHost(sentinel, "10.0.0.2", "HOST-B");
        using (var ctx = _backend.CreateContext())
            ctx.Database.ExecuteSqlRaw(
                "CREATE TRIGGER zz_ledger_fault BEFORE INSERT ON lf_log_lines WHEN NEW.log_key LIKE 'netiq_hostday_attempt_%' " +
                "BEGIN SELECT RAISE(ABORT, 'ZZ-LEDGER-FAULT 帳本資料庫故障'); END;");
        var pipeline = MakePipeline(useAi: false);

        var result = await pipeline.RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        // 兩台主機都分析並寫入父紀錄
        Assert.Equal(2, result.HostDaysAnalyzed);
        var yesterday = DateTime.Today.AddDays(-1);
        foreach (var host in new[] { hostA, hostB })
            Assert.Single(_backend.RecordStore(new HostKey { HostId = host.HostId, HostName = host.HostName }).ReadRecent(yesterday, 1));
        // Sentinel 不記整台失敗、已分析的主機日不被重複計成失敗
        Assert.Equal(0, result.HostsFailed);
        Assert.Equal(2, result.HostDaysDone);
        // 故障確實發生了：帳本一列都沒寫進去（證明上面的結果是「帳本壞了仍照常」，不是「帳本沒壞」）
        using var check = _backend.CreateContext();
        Assert.Equal(0, check.LogLines.Count(l => l.LogKey.StartsWith("netiq_hostday_attempt_")));
    }

    [Fact]
    public async Task 零事件的新主機寫入低風險統計紀錄且不呼叫AI()
    {
        var sentinel = AddSentinel();
        AddWindowsHost(sentinel, "10.0.0.1", "HOST-A");
        var pipeline = MakePipeline(useAi: false);

        var result = await pipeline.RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        Assert.Equal(1, result.HostDaysAnalyzed);
        Assert.Equal(0, result.HostsFailed);
        Assert.Empty(result.Warnings);
        Assert.Equal(0, _ai.Calls);

        var yesterday = DateTime.Today.AddDays(-1);
        var store = _backend.RecordStore(new HostKey { HostId = 1, HostName = "HOST-A" });
        var record = Assert.Single(store.ReadRecent(yesterday, 1));
        Assert.Equal(AnalysisLogSource.Netiq, record.LogSource);
        Assert.Equal(RiskLevels.Low, record.RiskLevel);
        Assert.False(record.AiAnalyzed);
    }

    [Fact]
    public async Task MissingOnly重試既有NetIQ父紀錄_空來源保留且完整來源可恢復()
    {
        var sentinel = AddSentinel();
        var host = AddWindowsHost(sentinel, "10.0.0.53", "HOST-EXISTING");
        var date = DateTime.Today.AddDays(-1);
        var store = _backend.RecordStore(new HostKey { HostId = host.HostId, HostName = host.HostName });
        store.Append(new LogForesight.Core.Models.DailyAnalysisRecord
        {
            HostId = host.HostId, Host = host.HostName, Date = date,
            LogSource = LogForesight.Core.Models.AnalysisLogSource.Netiq,
            LatestNetiqAttemptStatus = "success", LatestNetiqAttemptAtUtc = DateTime.UtcNow.AddHours(-1),
            RiskLevel = "高", ErrorCount = 1, Headline = "原本已確認的高風險分析",
            Summary = "保留既有判定，不以空來源覆蓋。", Action = "依原判定追蹤處置。",
            TopIssues = [new() { LogName = "Security", Source = "Microsoft-Windows-Security-Auditing", EventId = 1102, Count = 1 }]
        });
        // 布置「前一趟失敗」：與正式碼同一個帳本入口寫回執（runId 1、一小時前），父紀錄的嘗試狀態在同一交易內回寫
        NetiqSourceAttempt.RecordBatch(_backend, new[] { host.HostId }, date, 1, "failed", DateTime.UtcNow.AddHours(-1));
        var original = Assert.Single(store.ReadRecent(date, 1));
        Assert.False(original.CanSupplementWithPrtg());

        _client.Responder = _ => new SentinelSearchResult
        { Events = Array.Empty<SentinelEvent>(), Found = 0, State = SentinelJobState.Completed };
        var emptyRetry = await MakePipeline(useAi: false, onlyMissingOrFailed: true)
            .RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        var retained = Assert.Single(store.ReadRecent(date, 1));
        Assert.Equal(0, emptyRetry.HostDaysAnalyzed);
        Assert.Equal("高", retained.RiskLevel);
        Assert.Equal("原本已確認的高風險分析", retained.Headline);
        Assert.Equal(JsonSerializer.Serialize(original.TopIssues), JsonSerializer.Serialize(retained.TopIssues));
        Assert.Equal("retained-incomplete", retained.LatestNetiqAttemptStatus);
        Assert.False(retained.CanSupplementWithPrtg());

        _client.Responder = _ => new SentinelSearchResult
        { Events = new[] { HighRiskEvent("10.0.0.53") }, Found = 999, State = SentinelJobState.Completed };
        var truncatedRetry = await MakePipeline(useAi: false, onlyMissingOrFailed: true)
            .RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);
        var retainedAfterTruncation = Assert.Single(store.ReadRecent(date, 1));
        Assert.Equal(0, truncatedRetry.HostDaysAnalyzed);
        Assert.Equal("高", retainedAfterTruncation.RiskLevel);
        Assert.Equal("原本已確認的高風險分析", retainedAfterTruncation.Headline);
        Assert.Equal("retained-incomplete", retainedAfterTruncation.LatestNetiqAttemptStatus);
        Assert.False(retainedAfterTruncation.CanSupplementWithPrtg());

        _client.Responder = _ => new SentinelSearchResult
        {
            Events = new[] { HighRiskEvent("10.0.0.53") }, Found = 1, State = SentinelJobState.Completed
        };
        var completeRetry = await MakePipeline(useAi: false, onlyMissingOrFailed: true)
            .RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        var recovered = Assert.Single(store.ReadRecent(date, 1));
        Assert.Equal(1, completeRetry.HostDaysAnalyzed);
        Assert.Equal("success", recovered.LatestNetiqAttemptStatus);
        Assert.True(recovered.CanSupplementWithPrtg());
        Assert.NotEqual("原本已確認的高風險分析", recovered.Headline);
    }

    [Fact]
    public async Task 已Append的NetIq主機日會進入排程狀態DTO的精確計時分布()
    {
        var sentinel = AddSentinel();
        AddWindowsHost(sentinel, "10.0.0.1", "HOST-A");
        var collector = new NetiqHostDayTimingCollector();
        var pipeline = MakePipeline(hostDayTiming: collector);

        var result = await pipeline.RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);
        Assert.Equal(1, result.HostDaysAnalyzed);
        var running = Assert.IsType<NetiqHostDayTimingSnapshot>(collector.Read());
        Assert.Equal("running", running.Status);
        Assert.Equal(1, running.ExpectedHostDays);
        Assert.Equal(1, running.CommittedHostDays);
        Assert.Equal(1, running.DurationSampleCount);
        var stored = Assert.Single(_backend.RecordStore(new HostKey { HostId = 1, HostName = "HOST-A" }).ReadRecent(DateTime.Today.AddDays(-1), 1));
        Assert.Equal(AnalysisLogSource.Netiq, stored.LogSource);

        // AnalysisOrchestrator closes the run only after the whole scheduler invocation is terminal.
        collector.Complete(running.RunId, pipelineCompleted: true);
        var runState = new SchedulerRunState();
        runState.EndRun(new RunOutcome(true, null, "schedule", DateTime.Now, BatchRunId: running.RunId));
        var controller = new ScheduleController(
            new ScheduleOptionsStore(_backend.Blob("schedule_options")),
            scheduler: null!,
            runState: runState,
            hosts: null!,
            sentinels: null!,
            audit: null!,
            currentUser: null!,
            users: null!,
            records: _backend.RecordStore(),
            settingsStore: new SystemSettingsStore(_backend.Blob("system_settings")),
            userDisplayNames: null!,
            aiScheduler: null!,
            aiRunState: new AiAnalysisRunState(),
            hostDayTiming: collector);
        var response = controller.GetStatus();
        Assert.True(response.Success);
        var status = Assert.IsType<ScheduleStatusDto>(response.Data);
        var json = JsonSerializer.Serialize(status, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var document = JsonDocument.Parse(json);
        var timing = document.RootElement.GetProperty("netiqHostDayTiming");
        Assert.Equal("complete", timing.GetProperty("status").GetString());
        Assert.Equal(1, timing.GetProperty("expectedHostDays").GetInt32());
        Assert.Equal(1, timing.GetProperty("durationSampleCount").GetInt32());
        Assert.True(double.IsFinite(timing.GetProperty("p95Milliseconds").GetDouble()));
        Assert.Equal(running.RunId, timing.GetProperty("runId").GetInt64());
        Assert.Equal(running.RunId, document.RootElement.GetProperty("lastRunBatchRunId").GetInt64());
    }

    /// <summary>基準 2：命中重大規則的主機在 useAi=true 時，取數端仍零 AI 呼叫，紀錄標記 AiPending=true。</summary>
    [Fact]
    public async Task 命中重大規則且useAi為true時取數端零AI呼叫且紀錄標記AiPending()
    {
        var sentinel = AddSentinel();
        AddWindowsHost(sentinel, "10.0.0.1", "HOST-A");
        _client.Responder = _ => new SentinelSearchResult
        {
            Events = new[] { HighRiskEvent("10.0.0.1") }, Found = 1, State = SentinelJobState.Completed
        };

        var pipeline = MakePipeline(useAi: true);
        var result = await pipeline.RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        Assert.Equal(1, result.HostDaysAnalyzed);
        Assert.Equal(0, _ai.Calls);

        var yesterday = DateTime.Today.AddDays(-1);
        var store = _backend.RecordStore(new HostKey { HostId = 1, HostName = "HOST-A" });
        var record = Assert.Single(store.ReadRecent(yesterday, 1));
        Assert.Equal("高", record.RiskLevel);
        Assert.True(record.AiPending);
        Assert.False(record.AiAnalyzed);
    }

    /// <summary>
    /// 基準 3（改造迴圈前最重要的釘子）：搜尋是「按日期批次」發出、跨主機共用，不是逐主機各自查詢。
    /// 2 台主機 × 2 個缺漏日＝4 個「主機日」，但 SearchAsync 只應該被呼叫 2 次（每個日期一次，
    /// 兩台主機在同一批 IpBatchSize 內共用同一次查詢）——§3.4 拆兩階段時若不小心把批次語意拆壞
    /// （例如改成逐主機查詢），這個斷言會先炸。
    /// </summary>
    [Fact]
    public async Task 搜尋依日期批次發出_不是逐主機各自查詢()
    {
        var sentinel = AddSentinel();
        AddWindowsHost(sentinel, "10.0.0.1", "HOST-A");
        AddWindowsHost(sentinel, "10.0.0.2", "HOST-B");
        var pipeline = MakePipeline(useAi: false, options: new NetiqOptions { BackfillDays = 2 });

        var result = await pipeline.RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        Assert.Equal(4, result.HostDaysAnalyzed);   // 2 台主機 × 2 天
        Assert.Equal(2, _client.Requests.Count);    // 但只發了 2 次查詢（按日期批次，兩台共用）
    }

    /// <summary>
    /// docs/archive/FEEDBACK-12-PLAN.md §4B（拆 Windows 擋板）：同一台 Sentinel 轄下同時有 Windows 與
    /// Linux 主機時，兩者都應該被實際查詢與分析——不再是「Linux 台印警告、本次不查」。
    /// 用 filter 內容（是否含 `sp:`）分辨兩次查詢分別回什麼形狀的假事件，驗證 Linux 主機
    /// 端到端跑完整條 mapper→aggregator→classify 鏈：正確聚合成 EventKey、LogName、次數、嚴重度
    /// 都對得上，不是只有「有寫入紀錄」這種粗淺斷言。
    /// </summary>
    [Fact]
    public async Task 同一Sentinel下Windows與Linux主機皆被查詢且各自正確映射()
    {
        var sentinel = AddSentinel();
        AddWindowsHost(sentinel, "10.0.0.1", "HOST-A");
        AddLinuxHost(sentinel, "10.0.0.9", "HOST-L");

        _client.Responder = request =>
        {
            if (request.Filter.Contains($"{SentinelFieldMap.LinuxProgram}:"))
            {
                var events = Enumerable.Range(0, 10).Select(i => LinuxBruteforceEvent("10.0.0.9", i)).ToArray();
                return new SentinelSearchResult { Events = events, Found = events.Length, State = SentinelJobState.Completed };
            }
            return new SentinelSearchResult { Events = Array.Empty<SentinelEvent>(), Found = 0, State = SentinelJobState.Completed };
        };

        var pipeline = MakePipeline(useAi: false);
        var result = await pipeline.RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        Assert.Equal(2, result.HostDaysAnalyzed); // 1 Windows + 1 Linux，兩者都真的跑了
        Assert.Equal(0, result.HostsFailed);
        Assert.Empty(result.Warnings); // 不再有「Linux 主機本次不查詢」警告
        Assert.Equal(2, _client.Requests.Count); // 同一天，但 Windows/Linux 各自一次批次查詢

        var yesterday = DateTime.Today.AddDays(-1);

        var windowsStore = _backend.RecordStore(new HostKey { HostId = 1, HostName = "HOST-A" });
        Assert.Single(windowsStore.ReadRecent(yesterday, 1));

        var linuxStore = _backend.RecordStore(new HostKey { HostId = 2, HostName = "HOST-L" });
        var linuxRecord = Assert.Single(linuxStore.ReadRecent(yesterday, 1));
        var bruteforceIssue = Assert.Single(linuxRecord.TopIssues, i => i.EventKey == "builtin-linux-ssh-bruteforce");
        Assert.Equal(LogAggregator.LinuxLogName, bruteforceIssue.LogName);
        Assert.Equal("sshd", bruteforceIssue.Source);
        Assert.Equal(0, bruteforceIssue.EventId);
        Assert.Equal(10, bruteforceIssue.Count);
        Assert.Equal(IssueSeverity.High, bruteforceIssue.Severity);
    }

    [Fact]
    public async Task 帳本某主機日的回執損毀_該台自癒覆寫_兩台都照常分析不計入失敗()
    {
        var sentinel = AddSentinel();
        var a = AddLinuxHost(sentinel, "10.0.0.8", "HOST-L1");
        var b = AddLinuxHost(sentinel, "10.0.0.9", "HOST-L2");
        var yesterday = DateTime.Today.AddDays(-1);
        using (var ctx = _backend.CreateContext())
        {
            ctx.LogLines.Add(new LogLineRow { LogKey = NetiqSourceAttempt.LogKey(yesterday, b.HostId), Line = "{malformed", CreatedAt = DateTime.Now });
            ctx.SaveChanges();
        }
        _client.Responder = _ =>
        {
            var events = new[] { "10.0.0.8", "10.0.0.9" }
                .SelectMany(ip => Enumerable.Range(0, 10).Select(i => LinuxBruteforceEvent(ip, i))).ToArray();
            return new SentinelSearchResult { Events = events, Found = events.Length, State = SentinelJobState.Completed };
        };

        var result = await MakePipeline(useAi: false).RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        Assert.Equal(2, result.HostDaysAnalyzed);
        Assert.Equal(0, result.HostsFailed);
        var ledger = NetiqSourceAttempt.ReadLatest(_backend, yesterday, yesterday); // 損毀列已覆寫，讀取不再擲例外
        Assert.Equal(NetiqAttemptStatus.Success, ledger[(a.HostId, yesterday)].Status);
        Assert.Equal(NetiqAttemptStatus.Success, ledger[(b.HostId, yesterday)].Status);
    }

    /// <summary>
    /// 回饋十三輪 B2：查詢截斷時二分重查，收斂到單台才誠實標記資料不完整——不再一台吵的主機
    /// 拖垮整批的趨勢基準。4 台主機模擬「批次越大越容易撞單一 job 上限」：查詢帶 2 台以上 IP
    /// 時回傳截斷結果，只剩 1 台時查得到完整結果，藉此逼出遞迴切半的路徑（4→2+2→1+1+1+1）。
    /// </summary>
    [Fact]
    public async Task 查詢截斷時二分重查_收斂到單台才標記資料不完整()
    {
        var sentinel = AddSentinel();
        var ips = new[] { "10.0.0.1", "10.0.0.2", "10.0.0.3", "10.0.0.4" };
        var hosts = ips.Select((ip, i) => AddWindowsHost(sentinel, ip, $"HOST-{i}")).ToList();

        _client.Responder = request =>
        {
            var ipsInRequest = ips.Count(ip => request.Filter.Contains(ip));
            return ipsInRequest > 1
                // 兩台以上共用一次查詢：模擬撞到單一 job 的 MaxResultsPerJob 上限
                ? new SentinelSearchResult { Events = Array.Empty<SentinelEvent>(), Found = 1000, State = SentinelJobState.Completed }
                // 已收斂到單台：查得到完整結果，不再截斷
                : new SentinelSearchResult { Events = Array.Empty<SentinelEvent>(), Found = 0, State = SentinelJobState.Completed };
        };

        var pipeline = MakePipeline(useAi: false);
        var result = await pipeline.RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        Assert.Equal(4, result.HostDaysAnalyzed);
        Assert.Equal(0, result.HostsFailed);
        // 遞迴切半的查詢次數：1（4台）+2（各2台）+4（各1台）＝7，證明真的有切半重試，
        // 不是巧合地全部主機都沒事
        Assert.Equal(7, _client.Requests.Count);

        var yesterday = DateTime.Today.AddDays(-1);
        foreach (var host in hosts)
        {
            var store = _backend.RecordStore(new HostKey { HostId = host.HostId, HostName = host.HostName });
            var record = Assert.Single(store.ReadRecent(yesterday, 1));
            Assert.False(record.DataIncomplete,
                $"{host.HostName} 不該被連坐標記資料不完整——切到單台查詢時本身已不再截斷");
        }
    }

    /// <summary>單台查詢仍然截斷時（已無法再切），照既有行為誠實標記該台資料不完整</summary>
    [Fact]
    public async Task 單台查詢仍截斷時標記該台資料不完整()
    {
        var sentinel = AddSentinel();
        AddWindowsHost(sentinel, "10.0.0.1", "HOST-A");
        _client.Responder = _ =>
            new SentinelSearchResult { Events = Array.Empty<SentinelEvent>(), Found = 999, State = SentinelJobState.Completed };

        var pipeline = MakePipeline(useAi: false);
        var result = await pipeline.RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        Assert.Equal(1, result.HostDaysAnalyzed);
        Assert.Single(_client.Requests);   // 單台本來就切不下去，不會無窮遞迴

        var yesterday = DateTime.Today.AddDays(-1);
        var store = _backend.RecordStore(new HostKey { HostId = 1, HostName = "HOST-A" });
        var record = Assert.Single(store.ReadRecent(yesterday, 1));
        Assert.True(record.DataIncomplete);
    }

    // ── 回饋十四輪 B1：二分重查跨日記憶（WebHost.IsHighVolume）─────────────────

    /// <summary>
    /// 跨日記憶讓下次執行分批時直接把高流量主機獨立成一批，不必每天都從整批大小重新二分
    /// 收斂到它。同樣是 4 台主機各查 1 個新缺漏日：第一次執行（無人有旗標）要走完整的
    /// 二分流程（4→2+2→1+1）才收斂到單台並標記旗標；第二次執行（旗標已從第一次帶過來）
    /// 應該一開始就把高流量主機獨立成單台批次，查詢次數明顯低於第一次。
    /// </summary>
    [Fact]
    public async Task 高流量主機跨日記憶_第二次執行查詢次數明顯低於第一次()
    {
        var sentinel = AddSentinel();
        const string chattyIp = "10.0.0.1";
        var hosts = new[] { chattyIp, "10.0.0.2", "10.0.0.3", "10.0.0.4" }
            .Select((ip, i) => AddWindowsHost(sentinel, ip, $"HOST-{i}")).ToList();

        // 只要批次的查詢條件包含這台 IP 就模擬截斷——不管跟誰同批、甚至單獨查詢也一樣，
        // 模擬「這台主機本身流量就大到撞單一 job 上限」，不是批次太擁擠的偶發現象
        _client.Responder = request => request.Filter.Contains(chattyIp)
            ? new SentinelSearchResult { Events = Array.Empty<SentinelEvent>(), Found = 1000, State = SentinelJobState.Completed }
            : new SentinelSearchResult { Events = Array.Empty<SentinelEvent>(), Found = 0, State = SentinelJobState.Completed };

        // 第一次執行：昨天缺漏、無人有旗標，撞到截斷要完整走一輪二分才收斂到單台
        var pipeline1 = MakePipeline(useAi: false, options: new NetiqOptions { BackfillDays = 1 });
        var firstResult = await pipeline1.RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);
        var firstCallQueries = _client.Requests.Count;

        Assert.Equal(4, firstResult.HostDaysAnalyzed);
        Assert.True(_hosts.Get(hosts[0].HostId)!.IsHighVolume, "收斂到單台仍截斷，應該被標記為高流量主機");

        // 第二次執行：四個前天缺日加上昨日仍截斷的高流量主機日。
        // 昨日重取仍截斷，必須保留原結果而非覆寫或冒稱合格。
        var pipeline2 = MakePipeline(useAi: false, options: new NetiqOptions { BackfillDays = 2 });
        var secondResult = await pipeline2.RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);
        var secondCallQueries = _client.Requests.Count - firstCallQueries;

        Assert.Equal(4, secondResult.HostDaysAnalyzed);
        Assert.Equal(1, secondResult.RerunDaysRetained);
        Assert.Equal(5, secondResult.HostDaysDone);
        var retained = Assert.Single(_backend.RecordStore(new HostKey
            { HostId = hosts[0].HostId, HostName = hosts[0].HostName }).ReadRecent(DateTime.Today.AddDays(-1), 1));
        Assert.True(retained.DataIncomplete);
        Assert.Equal("retained-incomplete", retained.LatestNetiqAttemptStatus);
        Assert.False(retained.CanSupplementWithPrtg());
        Assert.True(secondCallQueries < firstCallQueries,
            $"第二次執行應該因為跨日記憶而少查詢很多次（第一次 {firstCallQueries} 次，第二次 {secondCallQueries} 次）");
    }

    /// <summary>
    /// 旗標清除：已標記為高流量的主機，當某次單獨查詢不再截斷、且量遠低於上限（&lt;50%）時，
    /// 旗標應自動清除，避免安靜下來的主機被永久孤立成單台批次（遲滯設計，防臨界主機
    /// 每天在「單獨成批／合批再二分」間震盪——見 RunBatchDayAsync 的清除條件註解）。
    /// </summary>
    [Fact]
    public async Task 高流量主機安靜下來後旗標自動清除()
    {
        var sentinel = AddSentinel();
        var host = AddWindowsHost(sentinel, "10.0.0.1", "HOST-A");
        _hosts.SetHighVolume(host.HostId, true); // 模擬先前執行已標記為高流量

        // 這次查詢量遠低於上限（Found=0 < MaxResultsPerJob/2），不再截斷
        _client.Responder = _ =>
            new SentinelSearchResult { Events = Array.Empty<SentinelEvent>(), Found = 0, State = SentinelJobState.Completed };

        var pipeline = MakePipeline(useAi: false, options: new NetiqOptions { BackfillDays = 1 });
        var result = await pipeline.RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        Assert.Equal(1, result.HostDaysAnalyzed);
        Assert.Single(_client.Requests); // 旗標讓它一開始就單獨成批，不需要二分
        Assert.False(_hosts.Get(host.HostId)!.IsHighVolume, "查詢已不再截斷且遠低於上限，旗標應被清除");
    }

    /// <summary>回報有資料卻取回 0 筆（結果頁讀不到）不是截斷：不二分、不設高流量旗標，該批記為失敗。</summary>
    [Fact]
    public async Task 回報有資料卻取回0筆_不二分不設高流量旗標_記為失敗()
    {
        var sentinel = AddSentinel();
        var hosts = new[] { "10.0.0.1", "10.0.0.2", "10.0.0.3", "10.0.0.4" }
            .Select((ip, i) => AddWindowsHost(sentinel, ip, $"HOST-{i}")).ToList();
        _client.Responder = _ =>
            new SentinelSearchResult { Events = Array.Empty<SentinelEvent>(), Found = 10, State = SentinelJobState.Completed, Unreadable = true };

        var pipeline = MakePipeline(useAi: false, options: new NetiqOptions { BackfillDays = 1 });
        var result = await pipeline.RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        Assert.Single(_client.Requests); // 整批只查 1 次，不二分
        Assert.Equal(4, result.HostsFailed);
        Assert.All(hosts, h => Assert.False(_hosts.Get(h.HostId)!.IsHighVolume));
    }

    // ── 回饋十三輪 D：單一 Sentinel 內部的 client pool 併發 ──────────────────────
    // 51 台主機才會跨過 IpBatchSize=50，真的切出兩個批次——這是唯一能逼出「同一天內
    // 多批次」路徑的方式，主機數不能再省。每一天的兩個查詢互相等候，確認實際重疊；
    // 不依賴執行機器能否在 20 毫秒內排入第二個查詢。

    /// <summary>MaxParallelQueriesPerServer 大於 1 時，同一天內的批次真的會平行送出查詢，
    /// 但峰值不超過設定值——client pool 正確節制並行度。不同天之間仍嚴格依序：第二天的任何
    /// 查詢都不該在第一天全部查詢完成前開始（同一台主機的趨勢比對需要前一天已寫入的歷史，
    /// 這個前提不能被批次間的平行破壞）。</summary>
    [Fact]
    public async Task 同天內多批次平行且不超過設定上限_不同天之間仍依序()
    {
        var sentinel = AddSentinel();
        for (var i = 1; i <= 51; i++)
        {
            AddWindowsHost(sentinel, $"10.0.9.{i}", $"HOST-D-{i}");
        }
        var gates = new Dictionary<DateTimeOffset, (int Arrived, TaskCompletionSource Gate)>();
        var gateLock = new object();
        _client.BeforeResponse = async (request, ct) =>
        {
            Task gate;
            lock (gateLock)
            {
                if (!gates.TryGetValue(request.Start, out var entry))
                    entry = (0, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
                entry.Arrived++;
                gates[request.Start] = entry;
                if (entry.Arrived == 2) entry.Gate.TrySetResult();
                gate = entry.Gate.Task;
            }
            // 逾時只用來讓錯誤的序列化實作明確失敗，不用耗時斷言判斷平行度。
            await gate.WaitAsync(TimeSpan.FromSeconds(60), ct);
        };
        var options = new NetiqOptions { BackfillDays = 2, MaxParallelQueriesPerServer = 2 };
        var pipeline = MakePipeline(useAi: false, options: options);

        var result = await pipeline.RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        Assert.Equal(102, result.HostDaysAnalyzed); // 51 台 × 2 天缺漏
        Assert.Equal(2, _client.PeakConcurrency);   // 51 台切成 50+1 兩批，池大小 2，兩批同時跑

        // 日期序：找出第一天最後一筆查詢的位置，必須早於第二天第一筆查詢的位置
        var byOrder = _client.Requests.Select((r, index) => (r.Start, index)).ToList();
        var firstDayStart = byOrder.Min(x => x.Start);
        var lastOfFirstDay = byOrder.Where(x => x.Start == firstDayStart).Max(x => x.index);
        var firstOfLaterDay = byOrder.Where(x => x.Start != firstDayStart).Min(x => x.index);
        Assert.True(lastOfFirstDay < firstOfLaterDay,
            "第二天的查詢不該在第一天全部查詢完成前開始——趨勢比對需要前一天已寫入的歷史。");
    }

    /// <summary>MaxParallelQueriesPerServer 預設 1（未設定）時，同一天內即使有多個批次也維持
    /// 依序處理——這是既有行為的逃生門，也是改動前的逐位行為。</summary>
    [Fact]
    public async Task 查詢平行度預設為一時_同天多批次仍依序處理()
    {
        var sentinel = AddSentinel();
        for (var i = 1; i <= 51; i++)
        {
            AddWindowsHost(sentinel, $"10.0.9.{i}", $"HOST-D-{i}");
        }
        _client.Delay = TimeSpan.FromMilliseconds(20);
        var pipeline = MakePipeline(useAi: false); // MaxParallelQueriesPerServer 未設，預設 1

        var result = await pipeline.RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        Assert.Equal(51, result.HostDaysAnalyzed);
        Assert.Equal(1, _client.PeakConcurrency); // 池只有 1 個 client，兩批依序跑，從未重疊
    }

    /// <summary>
    /// 回饋十四輪 A3：HostPlan.GroupIds 在計畫階段（RunServerOsGroupAsync）解析一次，取代原本
    /// AnalyzeHostDayAsync 每主機日各自呼叫一次 HostStore.Get（整份主機清單 JSON blob
    /// 反序列化、無快取）。2 台主機×3 個缺漏日：修復前 Get 呼叫次數等於主機日數（6），
    /// 修復後應收斂為主機數（2）。
    /// </summary>
    [Fact]
    public async Task 缺漏多天時HostStoreGet呼叫次數等於主機數而非主機日數()
    {
        var sentinel = AddSentinel();
        AddWindowsHost(sentinel, "10.0.0.1", "HOST-A");
        AddWindowsHost(sentinel, "10.0.0.2", "HOST-B");
        var beforeRun = _hosts.GetCallCount;
        var pipeline = MakePipeline(useAi: false, options: new NetiqOptions { BackfillDays = 3 });

        var result = await pipeline.RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        Assert.Equal(6, result.HostDaysAnalyzed); // 2 台 × 3 天，確認場景本身橫跨多天可比對
        Assert.Equal(2, _hosts.GetCallCount - beforeRun);
    }

    /// <summary>
    /// 回饋十四輪 A3：抑制清單在 RunAsync 開始時讀一次，往下傳給每台主機每一天共用的快照，
    /// 取代原本每主機日各自呼叫一次 LoadAll()。
    /// </summary>
    [Fact]
    public async Task 缺漏多天時抑制清單LoadAll只呼叫一次()
    {
        var sentinel = AddSentinel();
        AddWindowsHost(sentinel, "10.0.0.1", "HOST-A");
        AddWindowsHost(sentinel, "10.0.0.2", "HOST-B");
        var pipeline = MakePipeline(useAi: false, options: new NetiqOptions { BackfillDays = 3 });

        var result = await pipeline.RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        Assert.Equal(6, result.HostDaysAnalyzed); // 場景本身橫跨多主機多天，才能證明不是巧合
        Assert.Equal(1, _suppressions.LoadAllCallCount);
    }

    [Fact]
    public async Task 執行完畢且空緩衝時_不觸發主機清單全量寫入()
    {
        using var fx = new EfSqliteFixture();
        var blob = fx.Blob("hosts");
        var realHosts = new HostStore(blob);

        var sentinel = AddSentinel();
        var host = new WebHost
        {
            HostName = "HOST-A", IpAddress = "10.0.0.1", Os = WebHost.OsWindows,
            SentinelId = sentinel.SentinelId, NetiqServer = sentinel.Name, Source = "netiq", Active = true
        };
        realHosts.Upsert(host);

        var initialVersion = blob.ReadVersion();

        // 故意讓這台主機查不到任何事件，hostReported 會是 false，所以不會有任何 touch 寫入緩衝
        _client.Responder = _ => new SentinelSearchResult { Events = Array.Empty<SentinelEvent>(), Found = 0, State = SentinelJobState.Completed };

        var pipeline = MakePipeline(useAi: false, overrideHosts: realHosts);
        await pipeline.RunAsync(HostListSelection.FromStore(realHosts, _sentinels), trendWindowDays: 14);

        Assert.Equal(initialVersion, blob.ReadVersion());
    }

    [Fact]
    public async Task 批次更新主機_未帶回名稱的主機不覆蓋既有顯示名()
    {
        var sentinel = AddSentinel();
        // 刻意先建好帶有「既有顯示名」的主機
        var hostA = AddWindowsHost(sentinel, "10.0.0.1", "HOST-A");
        hostA.DisplayName = "既有顯示名-A";
        _hosts.Upsert(hostA);

        var hostB = AddWindowsHost(sentinel, "10.0.0.2", "HOST-B");
        hostB.DisplayName = "既有顯示名-B";
        _hosts.Upsert(hostB);

        _client.Responder = request =>
        {
            var isHostA = request.Filter.Contains("10.0.0.1");
            var isHostB = request.Filter.Contains("10.0.0.2");
            var events = new List<SentinelEvent>();

            if (isHostA || isHostB)
            {
                if (isHostA)
                {
                    events.Add(new SentinelEvent(new Dictionary<string, string>
                    {
                        [SentinelFieldMap.HostIp] = "10.0.0.1",
                        [SentinelFieldMap.Timestamp] = DateTime.UtcNow.ToString("O")
                    }));
                }

                if (isHostB)
                {
                    events.Add(new SentinelEvent(new Dictionary<string, string>
                    {
                        [SentinelFieldMap.HostIp] = "10.0.0.2",
                        [SentinelFieldMap.HostName] = "NEW-NAME-B",
                        [SentinelFieldMap.Timestamp] = DateTime.UtcNow.ToString("O")
                    }));
                }

                return new SentinelSearchResult { Events = events, Found = events.Count, State = SentinelJobState.Completed };
            }

            return new SentinelSearchResult { Events = Array.Empty<SentinelEvent>(), Found = 0, State = SentinelJobState.Completed };
        };

        var pipeline = MakePipeline(useAi: false);
        await pipeline.RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        var afterA = _hosts.FindByName("HOST-A")!;
        Assert.Equal("既有顯示名-A", afterA.DisplayName); // 不應該被清掉

        var afterB = _hosts.FindByName("HOST-B")!;
        Assert.Equal("NEW-NAME-B", afterB.DisplayName); // 有傳名字的應該要更新
    }

    /// <summary>
    /// 回饋二十輪 D：回報時間批次寫回失敗時，不可讓整台 Sentinel 的主機被記成失敗。
    /// hosts blob 的行程內互斥是 per-instance 的鎖，Web 端與分析端各有一份 backend，
    /// 同一份 blob 真的會在 DB 層競爭並在重試耗盡後拋出——那個例外若冒到 RunServerAsync
    /// 尾端，會被 Parallel.ForEachAsync 的 catch 記成「整台 Sentinel 失敗」，
    /// 幾百台已經分析完成的主機因此變成失敗。
    /// </summary>
    [Fact]
    public async Task 回報時間寫回失敗時_分析結果不作廢且主機不被記為失敗()
    {
        var sentinel = AddSentinel();
        AddWindowsHost(sentinel, "10.0.0.1", "HOST-A");
        // 要真的有事件才會累積回報時間（零事件刻意不 Touch，見 hostReported 的註解）
        _client.Responder = _ => new SentinelSearchResult
        {
            Events = new[] { HighRiskEvent("10.0.0.1") }, Found = 1, State = SentinelJobState.Completed
        };
        _hosts.ThrowOnMutateBatch = true;
        var pipeline = MakePipeline(useAi: false);

        var result = await pipeline.RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        Assert.True(_hosts.MutateBatchAttempts > 0);   // 真的走到了批次寫回
        Assert.Equal(0, result.HostsFailed);
        Assert.Equal(1, result.HostDaysAnalyzed);

        // 分析結果本身照樣落地
        var store = _backend.RecordStore(new HostKey { HostId = 1, HostName = "HOST-A" });
        Assert.Single(store.ReadRecent(DateTime.Today.AddDays(-1), 1));
    }

    /// <summary>位址不是合法 IPv4 的主機不進查詢子句（否則同批主機會被 Sentinel 整批 400 拒絕），
    /// 並逐台出聲；合法主機照常分析，失敗數不受影響。</summary>
    [Fact]
    public async Task 位址非IPv4的主機不進查詢且出現警告_其餘主機照常分析()
    {
        var sentinel = AddSentinel();
        AddWindowsHost(sentinel, "10.0.0.1", "HOST-OK");
        AddWindowsHost(sentinel, "2001:db8::1", "HOST-V6");
        var pipeline = MakePipeline(useAi: false);

        var result = await pipeline.RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        Assert.Contains("主機 HOST-V6 的位址 2001:db8::1 不是 IPv4，未查詢", result.Warnings);
        Assert.Equal(0, result.HostsFailed);
        Assert.Equal(1, result.HostDaysAnalyzed);
        Assert.Equal(result.HostDaysTotal, result.HostDaysDone);   // 被濾掉的主機不進分母，進度能到 100%
        var request = Assert.Single(_client.Requests);
        Assert.Contains("10.0.0.1", request.Filter);
        Assert.DoesNotContain("db8", request.Filter);
    }

    // ── 第 63-2 輪批次A：Sentinel 密碼解不開不可拿空密碼登入 ──────────────────────

    /// <summary>
    /// 密碼密文解不開：不建 client、不送任何請求（每晚拿空密碼登入會累積 401、有鎖帳號風險），
    /// 失敗數＝這一趟原本會排進計畫的主機日（回望 1 天時等於轄下台數；多天見 FEEDBACK-83 批次 B 的案例），
    /// 輸出與警告講「無法解密」而不是「未設定」。
    /// </summary>
    [Fact]
    public async Task Sentinel密碼解不開_不建client不送請求_失敗主機日等於缺漏主機日數()
    {
        var sentinel = _sentinels.Upsert(new Sentinel
        {
            Name = "S-BAD", BaseUrl = "https://x", Username = "u", PasswordEnc = UndecryptableCipher, Active = true
        });
        AddWindowsHost(sentinel, "10.0.0.1", "HOST-A");
        AddWindowsHost(sentinel, "10.0.0.2", "HOST-B");
        var clientsCreated = 0;
        var pipeline = MakePipeline(useAi: false, clientFactory: s =>
        {
            clientsCreated++;
            return _client;
        });

        var result = await pipeline.RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        Assert.Equal(0, clientsCreated);
        Assert.Empty(_client.Requests);
        Assert.Equal(2, result.HostsFailed);
        Assert.Equal(0, result.HostDaysAnalyzed);
        Assert.Contains(result.Warnings, w => w.Contains("S-BAD") && w.Contains("無法解密") && w.Contains("2 台"));
        Assert.Contains(_console, l => l.Contains("S-BAD") && l.Contains("密碼無法解密") && l.Contains("轄下 2 台主機本次不查詢"));
        Assert.DoesNotContain(_console, l => l.Contains("查詢帳密未設定"));
        Assert.True(CryptoHelper.DecryptFailureSeen);
    }

    /// <summary>一台解不開不連累其他 Sentinel：另一台照常查詢與分析。</summary>
    [Fact]
    public async Task 一台Sentinel密碼解不開_另一台照常查詢()
    {
        var bad = _sentinels.Upsert(new Sentinel
        {
            Name = "S-BAD", BaseUrl = "https://x", Username = "u", PasswordEnc = UndecryptableCipher, Active = true
        });
        var good = AddSentinel("S-OK");
        AddWindowsHost(bad, "10.0.0.1", "HOST-BAD");
        AddWindowsHost(good, "10.0.0.2", "HOST-OK");
        var clientsCreatedFor = new List<string>();
        var pipeline = MakePipeline(useAi: false, clientFactory: s =>
        {
            clientsCreatedFor.Add(s.Name);
            return _client;
        });

        var result = await pipeline.RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        Assert.Equal(new[] { "S-OK" }, clientsCreatedFor.Distinct());
        Assert.Equal(1, result.HostsFailed);
        Assert.Equal(1, result.HostDaysAnalyzed);
    }

    /// <summary>密碼欄位空白仍是既有的「查詢帳密未設定」路徑：只警告、不計失敗（行為不變）。</summary>
    [Fact]
    public async Task Sentinel密碼未填_維持既有的帳密未設定路徑()
    {
        var sentinel = _sentinels.Upsert(new Sentinel
        {
            Name = "S-EMPTY", BaseUrl = "https://x", Username = "u", PasswordEnc = "", Active = true
        });
        AddWindowsHost(sentinel, "10.0.0.1", "HOST-A");
        var pipeline = MakePipeline(useAi: false);

        var result = await pipeline.RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        Assert.Empty(_client.Requests);
        Assert.Equal(0, result.HostsFailed);
        Assert.Contains(result.Warnings, w => w.Contains("查詢帳密未設定"));
        Assert.Contains(_console, l => l.Contains("查詢帳密未設定"));
        Assert.DoesNotContain(_console, l => l.Contains("無法解密"));
    }

    // ── 第 83 輪批次 B：整台 Sentinel 不查時，失敗數以計畫內主機日計 ──────────────────

    private Sentinel AddUndecryptableSentinel(string name = "S-BAD") => _sentinels.Upsert(new Sentinel
    {
        Name = name, BaseUrl = "https://x", Username = "u", PasswordEnc = UndecryptableCipher, Active = true
    });

    /// <summary>把既有的 Sentinel 改成密碼解不開（先以正常密碼跑過一趟、留下紀錄後再壞掉）。</summary>
    private void BreakPassword(Sentinel sentinel)
    {
        sentinel.PasswordEnc = UndecryptableCipher;
        _sentinels.Upsert(sentinel);
    }

    /// <summary>B-v1：2 台、回望 3 天、都沒有紀錄 → 失敗 6 個主機日；帳本失敗回執同樣 6 筆。</summary>
    [Fact]
    public async Task 整台不查_憑證解不開_回望三天_失敗數為缺漏主機日數()
    {
        var sentinel = AddUndecryptableSentinel();
        var a = AddWindowsHost(sentinel, "10.0.0.1", "HOST-A");
        var b = AddWindowsHost(sentinel, "10.0.0.2", "HOST-B");

        var result = await MakePipeline(options: new NetiqOptions { BackfillDays = 3 }, resumeRetryDays: 7)
            .RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        Assert.Equal(6, result.HostsFailed);
        var ledger = NetiqSourceAttempt.ReadLatest(_backend, DateTime.Today.AddDays(-3), DateTime.Today.AddDays(-1));
        Assert.Equal(6, ledger.Count(pair => (pair.Key.HostId == a.HostId || pair.Key.HostId == b.HostId)
                                             && pair.Value.Status == NetiqAttemptStatus.Failed));
    }

    /// <summary>B-v3：一台回望內已完成、另一台沒有 → 只計另一台的缺漏日。</summary>
    [Fact]
    public async Task 整台不查_一台已完成_只計另一台的缺漏日()
    {
        var sentinel = AddSentinel("S-LATER-BAD");
        AddWindowsHost(sentinel, "10.0.0.1", "HOST-DONE");
        var first = await MakePipeline(options: new NetiqOptions { BackfillDays = 2 })
            .RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);
        Assert.Equal(2, first.HostDaysAnalyzed);
        AddWindowsHost(sentinel, "10.0.0.2", "HOST-NEW");
        BreakPassword(sentinel);

        var result = await MakePipeline(options: new NetiqOptions { BackfillDays = 2 })
            .RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        Assert.Equal(2, result.HostsFailed);
    }

    /// <summary>B-v4：全數已完成、非重跑模式（計畫日 0）→ 失敗 0，警告仍在。</summary>
    [Fact]
    public async Task 整台不查_計畫日為零_不計失敗但仍警告()
    {
        var sentinel = AddSentinel("S-LATER-BAD");
        AddWindowsHost(sentinel, "10.0.0.1", "HOST-A");
        await MakePipeline().RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);
        BreakPassword(sentinel);

        var result = await MakePipeline().RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        Assert.Equal(0, result.HostsFailed);
        Assert.Contains(result.Warnings, w => w.Contains("S-LATER-BAD") && w.Contains("無法解密"));
    }

    /// <summary>B-v4a：全數已完成但要求重新分析 → 失敗數＝重跑日數（不能因為沒有缺漏日就算 0）。</summary>
    [Fact]
    public async Task 整台不查_重新分析模式_重跑日也算失敗()
    {
        var sentinel = AddSentinel("S-LATER-BAD");
        AddWindowsHost(sentinel, "10.0.0.1", "HOST-A");
        await MakePipeline().RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);
        BreakPassword(sentinel);

        var result = await MakePipeline(rerunMode: RerunMode.Unhandled)
            .RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        Assert.Equal(1, result.HostsFailed);
    }

    /// <summary>只把整天標成已處理的日子，兩種重新分析模式都不重查。</summary>
    [Theory]
    [InlineData(RerunMode.Unhandled)]
    [InlineData(RerunMode.UnhandledAndAssigned)]
    public async Task 整天已處理的日子_重新分析不重查(RerunMode mode)
    {
        var sentinel = AddSentinel();
        AddWindowsHost(sentinel, "10.0.0.1", "HOST-A");
        // 要回事件：回空的話那一天會走「空資料複查」，與重新分析無關也會再查
        _client.Responder = _ => new SentinelSearchResult
        { Events = new[] { HighRiskEvent("10.0.0.1") }, Found = 1, State = SentinelJobState.Completed };
        await MakePipeline().RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        // 前提：沒有任何紀錄時會重查
        var before = _client.Requests.Count;
        await MakePipeline(rerunMode: mode).RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);
        Assert.True(_client.Requests.Count > before, "前提不成立：沒有處理紀錄時應該重查");

        _backend.RecordHandlingStore().Save(new RecordHandling
        {
            HostName = "HOST-A", Date = DateTime.Today.AddDays(-1), Status = HandlingStatuses.Resolved, UpdatedAt = DateTime.Now
        });
        before = _client.Requests.Count;
        await MakePipeline(rerunMode: mode).RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        Assert.Equal(before, _client.Requests.Count);
    }

    /// <summary>B-v4b：位址不是 IPv4 的主機正常路徑不排計畫，整台不查時也不算進失敗數。</summary>
    [Fact]
    public async Task 整台不查_無法查詢的主機不計失敗()
    {
        var sentinel = AddUndecryptableSentinel();
        AddWindowsHost(sentinel, "10.0.0.1", "HOST-A");
        AddWindowsHost(sentinel, "2001:db8::1", "HOST-V6");
        _hosts.Upsert(new WebHost
        {
            HostName = "HOST-AIX", IpAddress = "10.0.0.7", Os = "aix",
            SentinelId = sentinel.SentinelId, NetiqServer = sentinel.Name, Source = "netiq", Active = true
        });

        var result = await MakePipeline().RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        Assert.Equal(1, result.HostsFailed);
    }

    /// <summary>B-v4c：空資料待複查且未滿間隔的主機日不算失敗，「空資料複查延後」也不因這個出口增加。</summary>
    [Fact]
    public async Task 整台不查_空資料待複查未滿間隔_不計失敗也不計延後()
    {
        var sentinel = AddSentinel("S-LATER-BAD");
        var host = AddWindowsHost(sentinel, "10.0.0.1", "HOST-A");
        var first = await MakePipeline(resumeRetryDays: 7).RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);
        Assert.Equal(1, first.EmptyDeferred);
        var attemptAt = LastAttemptUtc(host.HostId, DateTime.Today.AddDays(-1));
        BreakPassword(sentinel);

        var result = await MakePipeline(resumeRetryDays: 7, runStartedUtc: attemptAt.AddMinutes(10))
            .RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        Assert.Equal(0, result.HostsFailed);
        Assert.Equal(0, result.EmptyRecheckDeferred);
    }

    /// <summary>B-v5：整台失敗發生在查詢途中——前一天已分析完成的不重複計，擲例外那一天（已開始、沒計入）算失敗。</summary>
    [Fact]
    public async Task 整台失敗發生在查詢途中_已計過的不重複_沒計入的算失敗()
    {
        var sentinel = AddSentinel();
        AddWindowsHost(sentinel, "10.0.0.1", "HOST-A");
        var throwOn = DateTime.Today.AddDays(-1);
        _client.Responder = request => request.Start.Date == throwOn.Date
            ? throw new InvalidOperationException("Sentinel 回應無法處理")
            : new SentinelSearchResult { Events = Array.Empty<SentinelEvent>(), Found = 0, State = SentinelJobState.Completed };

        var result = await MakePipeline(options: new NetiqOptions { BackfillDays = 3 })
            .RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        Assert.Equal(2, result.HostDaysAnalyzed);
        Assert.Equal(1, result.HostsFailed);
        Assert.Contains(result.Warnings, w => w.Contains("整體失敗"));
    }

    /// <summary>
    /// 自查補：同一天兩個批次並行，一批擲出未處理例外時，Parallel.ForEachAsync 會取消同時在跑的另一批；
    /// 被取消的那批走取消分支（帳本記停止）、沒有計入成功或失敗，整台失敗出口也要把它算進失敗數。
    /// </summary>
    [Fact]
    public async Task 整台失敗時並行中被連帶取消的批次_也算進失敗數()
    {
        var sentinel = AddSentinel();
        foreach (var (ip, name) in new[] { ("10.0.0.1", "HOST-THROW"), ("10.0.0.2", "HOST-WAIT") })
        {
            var host = AddWindowsHost(sentinel, ip, name);
            host.IsHighVolume = true;   // 高流量主機各自一批，同一天才會有兩個並行批次
            _hosts.Upsert(host);
        }
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _client.BeforeResponse = async (request, ct) =>
        {
            if (request.Filter.Contains("10.0.0.2"))
            {
                waiting.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
            else
            {
                await waiting.Task;   // 另一批確定在等了才擲例外
            }
        };
        _client.Responder = request => request.Filter.Contains("10.0.0.1")
            ? throw new InvalidOperationException("Sentinel 回應無法處理")
            : new SentinelSearchResult { Events = Array.Empty<SentinelEvent>(), Found = 0, State = SentinelJobState.Completed };

        var result = await MakePipeline(options: new NetiqOptions { BackfillDays = 1, MaxParallelQueriesPerServer = 2 })
            .RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        Assert.Equal(0, result.HostDaysAnalyzed);
        Assert.Equal(2, result.HostsFailed);
    }

    /// <summary>B-v6：整台失敗發生在建立用戶端階段（什麼都還沒查）→ 以缺漏主機日計。</summary>
    [Fact]
    public async Task 整台失敗發生在建立用戶端_回望三天_失敗數為缺漏主機日數()
    {
        var sentinel = AddSentinel();
        AddWindowsHost(sentinel, "10.0.0.1", "HOST-A");
        AddWindowsHost(sentinel, "10.0.0.2", "HOST-B");

        var result = await MakePipeline(options: new NetiqOptions { BackfillDays = 3 },
                clientFactory: _ => throw new InvalidOperationException("Sentinel 連不上"))
            .RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        Assert.Equal(6, result.HostsFailed);
    }

    /// <summary>
    /// 失敗隔離不因失敗計數而破：整台失敗的原因若連分析紀錄都讀不到（資料庫故障），重算計畫日會再擲一次；
    /// 這時退回以主機數計（至少讓這一趟記為失敗），不得讓例外離開這台 Sentinel 的失敗出口、拖垮其他 Sentinel。
    /// </summary>
    [Fact]
    public async Task 整台失敗且計畫日算不出來_退回主機數_例外不離開失敗出口()
    {
        var sentinel = AddSentinel();
        AddWindowsHost(sentinel, "10.0.0.1", "HOST-A");
        AddWindowsHost(sentinel, "10.0.0.2", "HOST-B");

        var result = await MakePipeline(options: new NetiqOptions { BackfillDays = 3 },
                clientFactory: _ =>
                {
                    using (var ctx = _backend.CreateContext())
                        ctx.Database.ExecuteSqlRaw("ALTER TABLE lf_daily_records RENAME TO zz_daily_records_gone");
                    throw new InvalidOperationException("Sentinel 連不上");
                })
            .RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        Assert.Equal(2, result.HostsFailed);
        Assert.Contains(result.Warnings, w => w.Contains("整體失敗"));
    }

    /// <summary>作業系統標記不是 windows／linux 的主機沒有對應查詢形狀：逐台警告、完全不查詢。</summary>
    [Fact]
    public async Task 作業系統標記無法辨識的主機出現警告且不查詢()
    {
        var sentinel = AddSentinel();
        _hosts.Upsert(new WebHost
        {
            HostName = "HOST-AIX", IpAddress = "10.0.0.7", Os = "aix",
            SentinelId = sentinel.SentinelId, NetiqServer = sentinel.Name, Source = "netiq", Active = true
        });
        var pipeline = MakePipeline(useAi: false);

        var result = await pipeline.RunAsync(HostListSelection.FromStore(_hosts, _sentinels), trendWindowDays: 14);

        Assert.Contains("主機 HOST-AIX 的作業系統標記 aix 無法辨識，未查詢", result.Warnings);
        Assert.Empty(_client.Requests);
        Assert.Equal(0, result.HostDaysAnalyzed);
        Assert.Equal(0, result.HostsFailed);
        Assert.Equal(result.HostDaysTotal, result.HostDaysDone);
    }
}

/// <summary>把輸出行存進呼叫端提供的清單，供測試檢查文字內容（如平行度、警告訊息）。</summary>
internal sealed class RecordingRunConsole : IRunConsole
{
    private readonly List<string> _lines;
    public RecordingRunConsole(List<string> lines) => _lines = lines;
    public void WriteLine(string message = "") => _lines.Add(message);
}
