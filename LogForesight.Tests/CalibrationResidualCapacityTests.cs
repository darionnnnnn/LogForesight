using System.Data.Common;
using System.Text;
using System.Text.Json;
using LogForesight.Core.Analysis;
using LogForesight.Core.Models;
using LogForesight.Core.Persistence;
using LogForesight.Core.Persistence.Sql;
using LogForesight.Core.Service;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace LogForesight.Tests;

/// <summary>
/// 殘留判定的容量行為（docs/archive/FEEDBACK-84-PLAN.md 批次 C1）：歷史只留判定需要的精簡內容、
/// 超過上限時由新到舊停在整日邊界並排除回看窗不完整的候選、候選逐頁處理、單筆超限略過、揭露四欄。
/// </summary>
[Collection("CalibrationCacheState")]
public sealed class CalibrationResidualCapacityTests : IDisposable
{
    private readonly EfSqliteFixture _fx = new();
    private readonly FakeSystemSettingsStore _settingsStore = new();
    private readonly FakeRuleStore _ruleStore = new();
    private readonly ITestOutputHelper _output;
    private static readonly DateTime Anchor = new(2026, 12, 13);
    private static readonly string LinuxRuleId = LinuxAuthParser.LoginFailureRuleIds.OrderBy(id => id, StringComparer.Ordinal).First();

    public CalibrationResidualCapacityTests(ITestOutputHelper output)
    {
        _output = output;
        _ruleStore.Content = new RuleFileContent { Rules = KnownIssueSeed.CreateRules() };
        _settingsStore.Update(s =>
        {
            s.PrtgEnabled = true;
            s.PrtgRetentionDays = 180;
            s.RawEventRetentionDays = 200;
            s.PrtgSensorTypeWhitelist = new List<string> { "SNMP Disk Free" };
        });
    }

    public void Dispose() => _fx.Dispose();

    // ── 測試資料 ──────────────────────────────────────────────────────

    private sealed record Seed(long HostId, DateTime Date, string ContentJson, bool Candidate,
        bool DetailPruned = false, bool LinuxCandidate = false);

    private CalibrationService CreateService(long? retainedLimit = null, int? rowLimit = null, TimeProvider? clock = null)
    {
        CalibrationService.ClearAssessmentCache();
        return new CalibrationService(_fx.NewContext, new EfPrtgStore(_fx.NewContext),
            new EfIssueAggregateQuery(_fx.NewContext, new FakeHostStore()), _settingsStore, _ruleStore, clock: clock)
        {
            ResidualHistoryRetainedBytesLimit = retainedLimit ?? CalibrationConstants.ResidualHistoryObjectGraphBudgetBytes,
            ResidualHistoryRowLimit = rowLimit ?? CalibrationConstants.ResidualHistoryMaxRows
        };
    }

    private List<DailyRecordRow> Insert(IEnumerable<Seed> seeds)
    {
        var rows = new List<(DailyRecordRow Row, Seed Seed)>();
        using var ctx = _fx.NewContext();
        foreach (var seed in seeds)
        {
            var row = new DailyRecordRow
            {
                HostId = seed.HostId, HostName = $"HOST-{seed.HostId}", RecordDate = seed.Date,
                DetailPruned = seed.DetailPruned, ContentJson = seed.ContentJson
            };
            ctx.DailyRecords.Add(row);
            rows.Add((row, seed));
        }
        ctx.SaveChanges();
        foreach (var (row, seed) in rows.Where(pair => pair.Seed.Candidate))
        {
            ctx.TopIssues.Add(seed.LinuxCandidate
                ? new TopIssueRow
                {
                    RecordId = row.RecordId, HostId = seed.HostId, RecordDate = seed.Date,
                    SourceName = "sshd", LogName = "Linux", EventKey = LinuxRuleId, EventId = 0
                }
                : new TopIssueRow
                {
                    RecordId = row.RecordId, HostId = seed.HostId, RecordDate = seed.Date,
                    SourceName = "Microsoft-Windows-Security-Auditing", EventId = 4625
                });
        }
        ctx.SaveChanges();
        return rows.Select(pair => pair.Row).ToList();
    }

    private static LogIssueSignature LoginIssue(int eventId, IEnumerable<LoginFailureDetail> details, int totalCount = -1)
    {
        var list = details.ToList();
        return new LogIssueSignature
        {
            LogName = "Security", Source = "Microsoft-Windows-Security-Auditing", EventId = eventId,
            LoginFailureDetails = list,
            LoginFailureTotalCount = totalCount >= 0 ? totalCount : list.Sum(d => d.Count)
        };
    }

    private static LoginFailureDetail Detail(string account, string source, int count, int? logonType = 3,
        string reason = "bad_password") => new()
    {
        Account = account, Source = source, Count = count, LogonType = logonType, ReasonCode = reason
    };

    private static string Json(long hostId, DateTime date, params LogIssueSignature[] issues) =>
        JsonSerializer.Serialize(new DailyAnalysisRecord
        {
            HostId = hostId, Host = $"HOST-{hostId}", Date = date, RiskLevel = "中", TopIssues = issues.ToList()
        });

    /// <summary>簡單候選：同一組帳號來源，讓跨日重現與命中都有值。</summary>
    private static string SimpleCandidate(long hostId, DateTime date, int salt = 0) => Json(hostId, date,
        LoginIssue(4625, [Detail("svc_backup", "10.0.0.5", 9 + salt % 3), Detail($"user{salt % 4}", "10.0.0.9", 1)]));

    private static List<CalibrationResidualCandidateRow> RowsFor(CalibrationService service, int retentionDays = 200,
        PrtgCalibrationCaptureBudget? budget = null) => Capture(service, retentionDays, budget).Rows;

    private static CalibrationService.ResidualCandidateCapture Capture(CalibrationService service, int retentionDays = 200,
        PrtgCalibrationCaptureBudget? budget = null, CancellationToken cancellationToken = default)
    {
        var ownBudget = budget is null;
        budget ??= new PrtgCalibrationCaptureBudget();
        try
        {
            return service.ExecuteResidualSnapshot(budget, cancellationToken,
                ctx => service.BuildResidualCandidateRowsCore(ctx, Anchor, retentionDays, cancellationToken, budget));
        }
        finally
        {
            if (ownBudget) budget.Dispose();
        }
    }

    /// <summary>
    /// 修改前（929e677f）的殘留候選計算，以純記憶體重現：候選由新到舊取 5000 筆、回看歷史為候選主機在
    /// [最早候選日−6, 最晚候選日) 的未精簡紀錄完整反序列化，逐候選判定、輸出滿 5000 列截止。
    /// </summary>
    private static List<CalibrationResidualCandidateRow> Oracle(IReadOnlyList<DailyRecordRow> rows,
        IReadOnlySet<long> candidateRecordIds, DateTime anchor, int retentionDays)
    {
        var cutoff = anchor.Date.AddDays(-retentionDays);
        var candidateRuleIds = LinuxAuthParser.LoginFailureRuleIds;
        var candidates = rows
            .Where(r => !r.DetailPruned && r.RecordDate >= cutoff && r.RecordDate <= anchor.Date &&
                        candidateRecordIds.Contains(r.RecordId))
            .OrderByDescending(r => r.RecordDate).ThenByDescending(r => r.RecordId)
            .Take(CalibrationConstants.ResidualCandidateMaxCount).ToList();

        var historyByHost = new Dictionary<long, List<DailyAnalysisRecord>>();
        if (candidates.Count > 0)
        {
            var hosts = candidates.Select(r => r.HostId).ToHashSet();
            var from = candidates.Min(r => r.RecordDate).Date.AddDays(-(ResidualCredentialDetector.HistoryWindowDaysForCalibration - 1));
            var toExclusive = candidates.Max(r => r.RecordDate).Date;
            foreach (var row in rows.Where(r => hosts.Contains(r.HostId) && !r.DetailPruned &&
                                                r.RecordDate >= from && r.RecordDate < toExclusive).OrderBy(r => r.RecordId))
            {
                if (string.IsNullOrWhiteSpace(row.ContentJson)) continue;
                var record = JsonSerializer.Deserialize<DailyAnalysisRecord>(row.ContentJson);
                if (record == null) continue;
                if (!historyByHost.TryGetValue(row.HostId, out var list)) historyByHost[row.HostId] = list = new();
                list.Add(record);
            }
        }

        var result = new List<CalibrationResidualCandidateRow>();
        foreach (var row in candidates)
        {
            if (string.IsNullOrWhiteSpace(row.ContentJson)) continue;
            var record = JsonSerializer.Deserialize<DailyAnalysisRecord>(row.ContentJson);
            if (record?.TopIssues == null || record.TopIssues.Count == 0) continue;
            foreach (var issue in record.TopIssues)
            {
                bool isCandidate = (issue.EventId == 4625 || issue.EventId == 4771) ||
                                   (string.Equals(issue.LogName, "Linux", StringComparison.OrdinalIgnoreCase) && candidateRuleIds.Contains(issue.EventKey));
                if (!isCandidate || issue.LoginFailureDetails == null || issue.LoginFailureDetails.Count == 0) continue;
                List<DailyAnalysisRecord> history = new();
                if (historyByHost.TryGetValue(row.HostId, out var all))
                {
                    var from = record.Date.Date.AddDays(-(ResidualCredentialDetector.HistoryWindowDaysForCalibration - 1));
                    history = all.Where(r => r.Date.Date >= from && r.Date.Date < record.Date.Date).ToList();
                }
                var metrics = ResidualCredentialDetector.EvaluateMetrics(issue, history, record.Date);
                if (metrics == null) continue;
                result.Add(new CalibrationResidualCandidateRow(record.HostId, record.Host, record.Date, metrics.EventId,
                    issue.LoginFailureDetails.Count, metrics.TotalDetailCount, metrics.ConcentrationRatio,
                    metrics.MechanicalLogonTypeRatio, metrics.SingleGroupRatio, metrics.CrossDayDistinctDays,
                    metrics.IsTruncated, metrics.IsMatch, metrics.RecurringGroupCount, metrics.RecurringGroupShare));
                if (result.Count >= CalibrationConstants.ResidualCandidateMaxCount) return result;
            }
        }
        return result;
    }

    private static HashSet<long> CandidateIds(IEnumerable<DailyRecordRow> rows, IEnumerable<Seed> seeds) =>
        rows.Zip(seeds).Where(pair => pair.Second.Candidate).Select(pair => pair.First.RecordId).ToHashSet();

    private static void AssertSameRows(IReadOnlyList<CalibrationResidualCandidateRow> expected,
        IReadOnlyList<CalibrationResidualCandidateRow> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (var i = 0; i < expected.Count; i++)
            Assert.True(expected[i] == actual[i], $"第 {i} 列不同：期望 {expected[i]}，實際 {actual[i]}");
    }

    private static long CompactBytes(string json) =>
        CalibrationService.EstimateCompactResidualHistoryBytes(
            CalibrationService.CompactResidualHistoryRecord(JsonSerializer.Deserialize<DailyAnalysisRecord>(json)!));

    /// <summary>每台主機每天 <paramref name="perDay"/> 筆候選，日期 D0..D(days−1)，最後一天為 Anchor。</summary>
    private static List<Seed> DenseSeeds(int hosts, int days, int perDay = 1)
    {
        var seeds = new List<Seed>();
        var d0 = Anchor.AddDays(-(days - 1));
        for (var day = 0; day < days; day++)
            for (var host = 1; host <= hosts; host++)
                for (var k = 0; k < perDay; k++)
                    seeds.Add(new Seed(host, d0.AddDays(day), SimpleCandidate(host, d0.AddDays(day), day + k), true));
        return seeds;
    }

    // ── C1-1 ──────────────────────────────────────────────────────

    [Fact]
    public void C1_1_未觸及上限時新實作與修改前實作輸出逐欄逐列相同()
    {
        var random = new Random(84);
        var accounts = new[] { "svc_backup", "SVC_BACKUP", "admin", "Admin", "sqlagent", "user1", "" };
        var sources = new[] { "10.0.0.5", "10.0.0.6", "WS-01", "ws-01", "-" };
        var seeds = new List<Seed>();
        var d0 = Anchor.AddDays(-39);
        for (var day = 0; day < 40; day++)
        {
            for (long host = 1; host <= 10; host++)
            {
                if (random.NextDouble() < 0.15) continue;
                var records = random.NextDouble() < 0.25 ? 2 : 1; // 同主機同日多筆
                for (var n = 0; n < records; n++)
                {
                    var date = d0.AddDays(day);
                    var issues = new List<LogIssueSignature>();
                    var kind = random.Next(4);
                    var detailCount = random.Next(0, 6);
                    var details = Enumerable.Range(0, detailCount).Select(_ => Detail(
                        accounts[random.Next(accounts.Length)], sources[random.Next(sources.Length)],
                        random.Next(1, 30), random.NextDouble() < 0.7 ? new[] { 2, 3, 4, 5, 10 }[random.Next(5)] : null,
                        random.NextDouble() < 0.1 ? "unknown_user" : "bad_password")).ToList();
                    if (kind == 0) issues.Add(LoginIssue(4625, details, random.NextDouble() < 0.2 ? 0 : -1));
                    else if (kind == 1) issues.Add(LoginIssue(4771, details));
                    else if (kind == 2)
                    {
                        var linux = LoginIssue(0, details);
                        linux.LogName = "Linux";
                        linux.EventKey = LinuxRuleId;
                        issues.Add(linux);
                    }
                    else issues.Add(LoginIssue(4625, [])); // 明細為空的問題
                    if (random.NextDouble() < 0.3) issues.Add(LoginIssue(4625, details.Take(1)));
                    if (random.NextDouble() < 0.3) issues.Add(new LogIssueSignature { LogName = "System", EventId = 7036, Count = 3 });
                    if (random.NextDouble() < 0.05) issues.Add(new LogIssueSignature { EventId = 4625, LoginFailureDetails = null });
                    var candidate = random.NextDouble() < 0.85;
                    seeds.Add(new Seed(host, date, Json(host, date, issues.ToArray()), candidate,
                        DetailPruned: random.NextDouble() < 0.08, LinuxCandidate: kind == 2));
                }
            }
        }
        var rows = Insert(seeds);
        var candidateIds = CandidateIds(rows, seeds);
        var hostDays = rows.Where(r => candidateIds.Contains(r.RecordId) && !r.DetailPruned)
            .Select(r => (r.HostId, r.RecordDate)).Distinct().Count();
        Assert.True(hostDays >= 200, $"候選主機日只有 {hostDays}");

        var expected = Oracle(rows, candidateIds, Anchor, 200);
        var capture = Capture(CreateService());

        Assert.True(expected.Count >= 200, $"對照輸出只有 {expected.Count} 列");
        AssertSameRows(expected, capture.Rows);
        Assert.Null(capture.HistoryCoverageFrom);
        Assert.Equal(0, capture.CandidatesExcludedByCapacity);
        Assert.Equal(0, capture.CandidatesBeyondCountLimit);
        Assert.Equal(0, capture.RecordsSkippedOversize);
        Assert.Contains(capture.Rows, r => r.IsMatch);
        Assert.Contains(capture.Rows, r => !r.IsMatch && r.CrossDayDistinctDays > 1);
    }

    // ── C1-3 ──────────────────────────────────────────────────────

    /// <summary>每列約 16,700 字：一個 4625 問題（20 組明細）＋一個填充問題的訊息樣本。</summary>
    private static string SiteScaleJson(long hostId, DateTime date, int day)
    {
        LogIssueSignature Login() => LoginIssue(4625, Enumerable.Range(0, 20)
            .Select(k => Detail($"svc{k}", $"10.0.{hostId}.{(k + day) % 25}", k + 1)));
        string Build(int padding) => Json(hostId, date, Login(),
            new LogIssueSignature
            {
                LogName = "System", Source = "Service Control Manager", EventId = 7036, Count = 5,
                SampleMessages = Enumerable.Range(0, 8).Select(i => new string((char)('a' + i), padding)).ToList()
            });
        var basis = Build(0).Length;
        return Build(Math.Max(0, (16_700 - basis) / 8));
    }

    private sealed class FixedClock(DateTime localNow) : TimeProvider
    {
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Local;
        public override DateTimeOffset GetUtcNow() =>
            new(TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(localNow, DateTimeKind.Unspecified)), TimeSpan.Zero);
    }

    [Theory]
    [InlineData(77)]
    [InlineData(180)]
    public void C1_3_站台規模與保留期滿規模四項都有結果且排除計數為零(int days)
    {
        var seeds = new List<Seed>();
        var d0 = Anchor.AddDays(-(days - 1));
        for (var day = 0; day < days; day++)
            for (long host = 1; host <= 14; host++)
            {
                // 站台規模：77 天 980 列（每台主機有 7 天沒有紀錄）；保留期滿規模每天都有
                if (days == 77 && (host + day) % 11 == 0) continue;
                seeds.Add(new Seed(host, d0.AddDays(day), SiteScaleJson(host, d0.AddDays(day), day), true));
            }
        if (days == 77) Assert.Equal(980, seeds.Count);
        Insert(seeds);
        var totalCharacters = seeds.Sum(s => (long)s.ContentJson.Length);
        _output.WriteLine($"資料集：{seeds.Count} 列、JSON 共 {totalCharacters:N0} 字、平均 {totalCharacters / seeds.Count:N0} 字");

        var summary = CreateService().AssessStatus(Anchor, forceRefresh: true);
        foreach (var item in new[] { summary.PrtgValueBaseline, summary.PrtgRuleThresholds, summary.TriggeredFetchMagnitude, summary.ResidualCredentialThresholds })
            Assert.False(string.IsNullOrEmpty(item.ItemName));
        var metrics = summary.ResidualCredentialThresholds.KeyMetrics;
        Assert.Null(metrics["HistoryCoverageFrom"]);
        Assert.Equal(0, Convert.ToInt32(metrics["CandidatesExcludedByCapacity"]));
        Assert.Equal(0, Convert.ToInt32(metrics["CandidatesBeyondCountLimit"]));
        Assert.Equal(0, Convert.ToInt32(metrics["RecordsSkippedOversize"]));
        Assert.Equal(seeds.Count, Convert.ToInt32(metrics["CandidateHostDays"]));
        Assert.Equal(seeds.Count, Convert.ToInt32(metrics["SampledCandidates"]));

        long peak = 0;
        var service = CreateService(clock: new FixedClock(Anchor.AddHours(12)));
        var viaWith = service.WithAssessment(forceRefresh: true, (status, budget) =>
        {
            peak = budget.PeakReservedBytes;
            return status;
        });
        Assert.Equal(summary.ResidualCredentialThresholds.Status, viaWith.ResidualCredentialThresholds.Status);
        _output.WriteLine($"作業預算最高用量 {peak:N0} bytes（{peak / 1024.0 / 1024.0:F1} MiB），上限 {PrtgCalibrationCaptureBudget.DefaultMaximumBytes / 1024 / 1024} MiB");
        Assert.True(peak < PrtgCalibrationCaptureBudget.DefaultMaximumBytes / 2, $"作業預算最高用量 {peak:N0} bytes");
    }

    [Fact]
    public void C1_3_精簡內容估算不低於實際配置量()
    {
        var json = SiteScaleJson(3, Anchor, 1);
        var full = JsonSerializer.Deserialize<DailyAnalysisRecord>(json)!;
        // 留存的是精簡物件本身與它引用的帳號、來源字串（字串在反序列化時配置，精簡後仍被引用）
        var before = GC.GetAllocatedBytesForCurrentThread();
        var compact = CalibrationService.CompactResidualHistoryRecord(full);
        var objects = GC.GetAllocatedBytesForCurrentThread() - before;
        // 字串物件：標頭約 22 bytes＋2 × 字數，取 24
        var strings = compact.TopIssues.SelectMany(i => i.LoginFailureDetails!)
            .Sum(d => 24 + 2L * d.Account.Length + 24 + 2L * d.Source.Length);
        var estimate = CalibrationService.EstimateCompactResidualHistoryBytes(compact);
        _output.WriteLine($"精簡物件配置 {objects:N0} bytes＋字串約 {strings:N0} bytes；估算 {estimate:N0} bytes");
        Assert.True(estimate >= objects + strings, $"估算 {estimate} 低於實測 {objects + strings}");

        var emptySource = new DailyAnalysisRecord { Date = Anchor };
        before = GC.GetAllocatedBytesForCurrentThread();
        var empty = CalibrationService.CompactResidualHistoryRecord(emptySource);
        var emptyObjects = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(CalibrationService.EstimateCompactResidualHistoryBytes(empty) >= emptyObjects,
            $"空紀錄估算低於實測 {emptyObjects}");
    }

    // ── C1-4／C1-5 ────────────────────────────────────────────────

    /// <summary>2 台主機 × 20 天、每主機日 2 筆候選；回傳各資料日的精簡估算總量。</summary>
    private (List<Seed> Seeds, Dictionary<DateTime, long> BytesByDay, DateTime D0) SeedTwentyDays()
    {
        var seeds = DenseSeeds(hosts: 2, days: 20, perDay: 2);
        Insert(seeds);
        var bytesByDay = seeds.GroupBy(s => s.Date).ToDictionary(g => g.Key, g => g.Sum(s => CompactBytes(s.ContentJson)));
        return (seeds, bytesByDay, Anchor.AddDays(-19));
    }

    [Fact]
    public void C1_4_歷史超過留存上限時停在整日邊界且只判定回看完整的候選()
    {
        var (seeds, bytesByDay, d0) = SeedTwentyDays();
        // 歷史範圍 [D0−6, D19)；上限放得下 D18..D9 整日，再加 D8 的一半——D8 必須整日不收
        var limit = Enumerable.Range(9, 10).Sum(i => bytesByDay[d0.AddDays(i)]) + bytesByDay[d0.AddDays(8)] / 2;
        var full = Capture(CreateService());
        var capture = Capture(CreateService(retainedLimit: limit));

        Assert.Equal(d0.AddDays(9), capture.HistoryCoverageFrom);
        Assert.Equal(d0.AddDays(15), capture.JudgedFrom);
        Assert.DoesNotContain(capture.Rows, r => r.Date < d0.AddDays(15));
        Assert.Contains(capture.Rows, r => r.Date == d0.AddDays(15));
        Assert.Equal(seeds.Count(s => s.Date < d0.AddDays(15)), capture.CandidatesExcludedByCapacity);
        Assert.Equal(0, capture.RecordsSkippedOversize);
        AssertSameRows(full.Rows.Where(r => r.Date >= d0.AddDays(15)).ToList(), capture.Rows);
    }

    [Fact]
    public void C1_5_上限邊界兩側與一天都收不進()
    {
        var (seeds, bytesByDay, d0) = SeedTwentyDays();
        var historyTotal = Enumerable.Range(0, 19).Sum(i => bytesByDay[d0.AddDays(i)]);
        var full = Capture(CreateService());

        var exact = Capture(CreateService(retainedLimit: historyTotal));
        Assert.Null(exact.HistoryCoverageFrom);
        Assert.Equal(0, exact.CandidatesExcludedByCapacity);
        AssertSameRows(full.Rows, exact.Rows);

        var short1 = Capture(CreateService(retainedLimit: historyTotal - 1));
        Assert.Equal(d0.AddDays(1), short1.HistoryCoverageFrom);
        Assert.Equal(seeds.Count(s => s.Date < d0.AddDays(7)), short1.CandidatesExcludedByCapacity);

        // 一天都收不進：沒有判定列、狀態不足、說明指出原因，回應不是失敗
        var none = CreateService(retainedLimit: 1);
        var capture = Capture(none);
        Assert.Empty(capture.Rows);
        Assert.Equal(Anchor, capture.HistoryCoverageFrom);
        Assert.Equal(seeds.Count, capture.CandidatesExcludedByCapacity);
        var item = CreateService(retainedLimit: 1).AssessStatus(Anchor, forceRefresh: true).ResidualCredentialThresholds;
        Assert.Equal(CalibrationStatus.Insufficient, item.Status);
        Assert.Equal(0, Convert.ToInt32(item.KeyMetrics["CandidateHostDays"]));
        Assert.Equal(0, Convert.ToInt32(item.KeyMetrics["SampledCandidates"]));
        Assert.Equal(Anchor.ToString("yyyy-MM-dd"), item.KeyMetrics["HistoryCoverageFrom"]);
        Assert.Contains(item.Explanations, text => text.StartsWith("資料量超過上限，殘留判定只納入", StringComparison.Ordinal) &&
                                                   text.Contains($"有 {seeds.Count} 筆候選因此未判定", StringComparison.Ordinal));
        Assert.DoesNotContain(item.Explanations, text => text.Contains("物件圖") || text.Contains("反序列化"));
        // 全部候選本來就不到門檻（40 個主機日）：規則與累積的提示照舊
        Assert.Contains(item.Explanations, text => text.Contains("規則為啟用狀態"));

        // 列數上限同樣走排除：每天 4 列，40 列放得下 D18..D9
        var rows40 = Capture(CreateService(rowLimit: 40));
        Assert.Equal(d0.AddDays(9), rows40.HistoryCoverageFrom);
        var rows41 = Capture(CreateService(rowLimit: 41));
        Assert.Equal(d0.AddDays(9), rows41.HistoryCoverageFrom);
        var rows3 = Capture(CreateService(rowLimit: 3));
        Assert.Equal(Anchor, rows3.HistoryCoverageFrom);
        Assert.Empty(rows3.Rows);
        var rowsAll = Capture(CreateService(rowLimit: 19 * 4));
        Assert.Null(rowsAll.HistoryCoverageFrom);
    }

    /// <summary>
    /// 候選夠多（11 台 × 20 天＝220 個主機日，過「可用」門檻）、只是因資料量全數沒納入判定：
    /// 說明不得叫人檢查規則是否啟用或等資料累積（那不是原因），只講納入了多少與容量原因。
    /// </summary>
    [Fact]
    public void C1_5_候選足夠但因容量全數未納入時說明不叫人檢查規則()
    {
        Insert(DenseSeeds(hosts: 11, days: 20));
        var item = CreateService(retainedLimit: 1).AssessStatus(Anchor, forceRefresh: true).ResidualCredentialThresholds;

        Assert.Equal(CalibrationStatus.Insufficient, item.Status);
        Assert.Equal(0, Convert.ToInt32(item.KeyMetrics["CandidateHostDays"]));
        Assert.DoesNotContain(item.Explanations, text => text.Contains("規則為啟用狀態") || text.Contains("等待資料累積"));
        Assert.Contains(item.Explanations, text => text.StartsWith("納入判定的只有 0 個候選主機日", StringComparison.Ordinal));
        Assert.Contains(item.Explanations, text => text.StartsWith("資料量超過上限，殘留判定只納入", StringComparison.Ordinal));
    }

    // ── C1-6 ──────────────────────────────────────────────────────

    [Fact]
    public void C1_6_候選累計超過32MiB但單頁不超時仍有結果()
    {
        var seeds = new List<Seed>();
        for (long host = 1; host <= 40; host++)
        {
            var issue = LoginIssue(4625, [Detail("svc_backup", "10.0.0.5", 10)]);
            var filler = new LogIssueSignature
            {
                LogName = "System", EventId = 7036,
                SampleMessages = Enumerable.Range(0, 10).Select(i => new string('x', 50_000)).ToList()
            };
            seeds.Add(new Seed(host, Anchor, Json(host, Anchor, issue, filler), true));
        }
        var rows = Insert(seeds);
        Assert.True(seeds.Sum(s => 128L + 2L * ("HOST-xx".Length + s.ContentJson.Length)) > CalibrationConstants.ResidualCandidateJsonMaxBytes);

        var capture = Capture(CreateService());
        AssertSameRows(Oracle(rows, CandidateIds(rows, seeds), Anchor, 200), capture.Rows);
        Assert.Equal(40, capture.Rows.Count);
        Assert.Equal(0, capture.RecordsSkippedOversize);
    }

    // ── C1-7 ──────────────────────────────────────────────────────

    [Fact]
    public void C1_7_候選超過5000筆時輸出與原實作相同且揭露未取筆數()
    {
        var seeds = DenseSeeds(hosts: 100, days: 51);
        var rows = Insert(seeds);
        var capture = Capture(CreateService());
        AssertSameRows(Oracle(rows, CandidateIds(rows, seeds), Anchor, 200), capture.Rows);
        Assert.Equal(seeds.Count - CalibrationConstants.ResidualCandidateMaxCount, capture.CandidatesBeyondCountLimit);
        Assert.Equal(0, capture.CandidatesExcludedByCapacity);
    }

    [Fact]
    public void C1_7_輸出滿5000列時截止位置與原實作相同()
    {
        var seeds = new List<Seed>();
        var d0 = Anchor.AddDays(-25);
        for (var day = 0; day < 26; day++)
            for (long host = 1; host <= 100; host++)
            {
                var date = d0.AddDays(day);
                seeds.Add(new Seed(host, date, Json(host, date,
                    LoginIssue(4625, [Detail("svc_backup", "10.0.0.5", 9), Detail("a", "b", 1)]),
                    LoginIssue(4771, [Detail($"u{day % 3}", "10.0.0.7", 4)])), true));
            }
        var rows = Insert(seeds);
        var capture = Capture(CreateService());
        var expected = Oracle(rows, CandidateIds(rows, seeds), Anchor, 200);
        Assert.Equal(CalibrationConstants.ResidualCandidateMaxCount, expected.Count);
        AssertSameRows(expected, capture.Rows);
        Assert.Equal(0, capture.CandidatesBeyondCountLimit);
    }

    // ── C1-8 ──────────────────────────────────────────────────────

    private static string OversizeJson(string kind, long hostId, DateTime date) => kind switch
    {
        "characters" => Json(hostId, date, LoginIssue(4625, [Detail("svc_backup", "10.0.0.5", 9)]),
            new LogIssueSignature { EventId = 7036, SampleMessages = [new string('x', CalibrationConstants.ResidualCandidateJsonMaxCharacters)] }),
        "tokens" => Json(hostId, date, LoginIssue(4625, [Detail("svc_backup", "10.0.0.5", 9)])).TrimEnd('}') +
            ",\"Padding\":{" + string.Join(',', Enumerable.Range(0, 16_000).Select(i => $"\"p{i}\":0")) + "}}",
        "array" => Json(hostId, date, LoginIssue(4625, Enumerable.Range(0, PrtgCalibrationCaptureBudget.MaximumLoginFailureDetails + 1)
            .Select(i => Detail($"a{i}", "10.0.0.5", 1)))),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    [Theory]
    [InlineData("characters")]
    [InlineData("tokens")]
    [InlineData("array")]
    public void C1_8_候選單筆超限時略過該筆其餘照常(string kind)
    {
        var seeds = DenseSeeds(hosts: 2, days: 11);
        var normalRows = Insert(seeds);
        var expected = Oracle(normalRows, CandidateIds(normalRows, seeds), Anchor, 200);
        var oversize = new Seed(3, Anchor, OversizeJson(kind, 3, Anchor), true);
        Insert([oversize]);

        var capture = Capture(CreateService());
        AssertSameRows(expected, capture.Rows);
        Assert.Equal(1, capture.RecordsSkippedOversize);
        Assert.Equal(0, capture.CandidatesExcludedByCapacity);
        Assert.Null(capture.HistoryCoverageFrom);
    }

    [Theory]
    [InlineData("characters")]
    [InlineData("tokens")]
    [InlineData("array")]
    public void C1_8_歷史單筆超限時回看窗含該筆的候選不輸出(string kind)
    {
        var seeds = DenseSeeds(hosts: 2, days: 11);
        var normalRows = Insert(seeds);
        var expectedAll = Oracle(normalRows, CandidateIds(normalRows, seeds), Anchor, 200);
        var d0 = Anchor.AddDays(-10);
        // 主機 1 的 D3 有一筆超限的非候選紀錄：主機 1 的 D4..D9 回看窗含它
        Insert([new Seed(1, d0.AddDays(3), OversizeJson(kind, 1, d0.AddDays(3)), false)]);

        var capture = Capture(CreateService());
        bool Affected(CalibrationResidualCandidateRow r) => r.HostId == 1 && r.Date > d0.AddDays(3) && r.Date <= d0.AddDays(9);
        AssertSameRows(expectedAll.Where(r => !Affected(r)).ToList(), capture.Rows);
        Assert.Contains(capture.Rows, r => r.HostId == 1 && r.Date == d0.AddDays(10));
        Assert.Contains(capture.Rows, r => r.HostId == 1 && r.Date == d0.AddDays(3));
        Assert.Equal(1, capture.RecordsSkippedOversize);
        Assert.Equal(6, capture.CandidatesExcludedByCapacity);
        Assert.Null(capture.HistoryCoverageFrom);

        var item = CreateService().AssessStatus(Anchor, forceRefresh: true).ResidualCredentialThresholds;
        Assert.Equal(22 - 6, Convert.ToInt32(item.KeyMetrics["CandidateHostDays"]));
        Assert.Equal(11, Convert.ToInt32(item.KeyMetrics["DistinctCoverageDays"]));
        Assert.Equal(1, Convert.ToInt32(item.KeyMetrics["RecordsSkippedOversize"]));
    }

    // ── C1-9 ──────────────────────────────────────────────────────

    [Fact]
    public void C1_9_全範圍充足但納入範圍只到可用時狀態為可用()
    {
        var seeds = DenseSeeds(hosts: 40, days: 30);
        Insert(seeds);
        var d0 = Anchor.AddDays(-29);
        Assert.Equal(CalibrationStatus.Sufficient,
            CreateService().AssessStatus(Anchor, forceRefresh: true).ResidualCredentialThresholds.Status);

        var bytesByDay = seeds.GroupBy(s => s.Date).ToDictionary(g => g.Key, g => g.Sum(s => CompactBytes(s.ContentJson)));
        var limit = Enumerable.Range(10, 19).Sum(i => bytesByDay[d0.AddDays(i)]); // D28..D10
        var item = CreateService(retainedLimit: limit).AssessStatus(Anchor, forceRefresh: true).ResidualCredentialThresholds;

        Assert.Equal(d0.AddDays(10).ToString("yyyy-MM-dd"), item.KeyMetrics["HistoryCoverageFrom"]);
        Assert.Equal(CalibrationStatus.Available, item.Status);
        Assert.Equal(40 * 14, Convert.ToInt32(item.KeyMetrics["CandidateHostDays"]));
        Assert.Equal(14, Convert.ToInt32(item.KeyMetrics["DistinctCoverageDays"]));
        Assert.Equal(40 * 16, Convert.ToInt32(item.KeyMetrics["CandidatesExcludedByCapacity"]));
    }

    [Fact]
    public void C1_9_只超過筆數上限時狀態只算已取的候選()
    {
        // 100 台 × 51 天＝5,100 筆候選，由新到舊取 5,000 筆：最舊一天的 100 筆未取，狀態不得把它們算進去
        var seeds = DenseSeeds(hosts: 100, days: 51);
        Insert(seeds);
        var item = CreateService().AssessStatus(Anchor, forceRefresh: true).ResidualCredentialThresholds;

        Assert.Equal(100, Convert.ToInt32(item.KeyMetrics["CandidatesBeyondCountLimit"]));
        Assert.Equal(0, Convert.ToInt32(item.KeyMetrics["CandidatesExcludedByCapacity"]));
        Assert.Equal(CalibrationConstants.ResidualCandidateMaxCount, Convert.ToInt32(item.KeyMetrics["CandidateHostDays"]));
        Assert.Equal(50, Convert.ToInt32(item.KeyMetrics["DistinctCoverageDays"]));
    }

    // ── C1-10／C1-11 ──────────────────────────────────────────────

    [Fact]
    public void C1_10_關鍵數字與匯出摘要含揭露四欄且全為零時說明不變()
    {
        Insert(DenseSeeds(hosts: 1, days: 3));
        var item = CreateService().AssessStatus(Anchor, forceRefresh: true).ResidualCredentialThresholds;
        Assert.Null(item.KeyMetrics["HistoryCoverageFrom"]);
        Assert.Equal(0, Convert.ToInt32(item.KeyMetrics["CandidatesExcludedByCapacity"]));
        Assert.Equal(0, Convert.ToInt32(item.KeyMetrics["CandidatesBeyondCountLimit"]));
        Assert.Equal(0, Convert.ToInt32(item.KeyMetrics["RecordsSkippedOversize"]));
        Assert.Equal(new List<string>
        {
            "請確認 4625／4771 與 Linux 登入失敗規則為啟用狀態、分析排程正常執行",
            $"目前只有 3 個候選主機日，需要 {CalibrationConstants.ResidualAvailableHostDays} 個；可擴大分析天數或等待資料累積",
            $"目前最長涵蓋 3 天，還需要約 {CalibrationConstants.ResidualAvailableDays - 3} 天"
        }, item.Explanations);

        var package = CreateService().BuildExportPackage(Anchor);
        var exported = package.Summary.ResidualCredentialThresholds.KeyMetrics;
        foreach (var key in new[] { "HistoryCoverageFrom", "CandidatesExcludedByCapacity", "CandidatesBeyondCountLimit", "RecordsSkippedOversize" })
            Assert.True(exported.ContainsKey(key), key);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(package));
        var metrics = doc.RootElement.GetProperty("Summary").GetProperty("ResidualCredentialThresholds").GetProperty("KeyMetrics");
        Assert.Equal(JsonValueKind.Null, metrics.GetProperty("HistoryCoverageFrom").ValueKind);
        Assert.Equal(0, metrics.GetProperty("RecordsSkippedOversize").GetInt32());
    }

    [Fact]
    public void C1_10_任一揭露值非零時說明多一句白話()
    {
        Insert(DenseSeeds(hosts: 1, days: 3));
        Insert([new Seed(2, Anchor, OversizeJson("array", 2, Anchor), true)]);
        var item = CreateService().AssessStatus(Anchor, forceRefresh: true).ResidualCredentialThresholds;
        Assert.Equal(1, Convert.ToInt32(item.KeyMetrics["RecordsSkippedOversize"]));
        Assert.Equal(4, item.Explanations.Count);
        Assert.Equal("有 1 筆紀錄內容過大，已略過", item.Explanations[^1]);
    }

    [Fact]
    public void C1_11_匯出格式版本為5且有排除時照常產生()
    {
        var seeds = DenseSeeds(hosts: 2, days: 10);
        Insert(seeds);
        var package = CreateService(retainedLimit: 1).BuildExportPackage(Anchor);
        Assert.Equal(5, package.FormatVersion);
        Assert.Equal(5, CalibrationConstants.CurrentFormatVersion);
        Assert.Empty(package.ResidualCandidates);
        var metrics = package.Summary.ResidualCredentialThresholds.KeyMetrics;
        Assert.Equal(Anchor.ToString("yyyy-MM-dd"), metrics["HistoryCoverageFrom"]);
        Assert.Equal(seeds.Count, Convert.ToInt32(metrics["CandidatesExcludedByCapacity"]));
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(package));
        Assert.Equal(5, doc.RootElement.GetProperty("FormatVersion").GetInt32());
    }

    // ── C1-12 ─────────────────────────────────────────────────────

    [Fact]
    public void C1_12_另一個擷取進行中仍整體失敗()
    {
        Insert(DenseSeeds(hosts: 1, days: 3));
        var service = CreateService(clock: new FixedClock(Anchor.AddHours(12)));
        var exception = Assert.Throws<CalibrationCapacityException>(() =>
            service.WithAssessment(forceRefresh: true, (_, _) => service.AssessStatus(Anchor, forceRefresh: true)));
        Assert.True(exception.Retryable);
    }

    [Fact]
    public void C1_12_殘留歷史讀取中取消仍整體失敗()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var cts = new CancellationTokenSource();
        var interceptor = new CancelOnContentReadInterceptor(cts);
        var options = new DbContextOptionsBuilder<LfDbContext>().UseSqlite(connection).AddInterceptors(interceptor).Options;
        LfDbContext NewContext() => new(options);
        using (var ctx = NewContext())
        {
            ctx.Database.EnsureCreated();
            var row = new DailyRecordRow { HostId = 1, HostName = "HOST-1", RecordDate = Anchor.AddDays(-1), ContentJson = SimpleCandidate(1, Anchor.AddDays(-1)) };
            var latest = new DailyRecordRow { HostId = 1, HostName = "HOST-1", RecordDate = Anchor, ContentJson = SimpleCandidate(1, Anchor) };
            ctx.DailyRecords.AddRange(row, latest);
            ctx.SaveChanges();
            ctx.TopIssues.Add(new TopIssueRow { RecordId = latest.RecordId, HostId = 1, RecordDate = Anchor, SourceName = "x", EventId = 4625 });
            ctx.SaveChanges();
        }
        CalibrationService.ClearAssessmentCache();
        var service = new CalibrationService(NewContext, new EfPrtgStore(NewContext),
            new EfIssueAggregateQuery(NewContext, new FakeHostStore()), _settingsStore, _ruleStore);
        Assert.ThrowsAny<OperationCanceledException>(() => service.AssessStatus(Anchor, forceRefresh: true, cts.Token));
        Assert.True(interceptor.Cancelled);
    }

    [Fact]
    public void C1_12_作業總預算不足不當成單筆超限略過()
    {
        Insert([new Seed(1, Anchor, Json(1, Anchor, LoginIssue(4625, [Detail("svc", "10.0.0.5", 9)]),
            new LogIssueSignature { EventId = 7036, SampleMessages = [new string('x', 100_000)] }), true)]);
        using var budget = new PrtgCalibrationCaptureBudget(600 * 1024);
        var exception = Assert.Throws<CalibrationCapacityException>(() => Capture(CreateService(), budget: budget));
        Assert.False(exception.SingleRecordLimit);
        Assert.Contains("總記憶體預算", exception.Message, StringComparison.Ordinal);
    }

    private sealed class CancelOnContentReadInterceptor(CancellationTokenSource cts) : DbCommandInterceptor
    {
        public bool Cancelled { get; private set; }

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result)
        {
            var sql = command.CommandText;
            if (!Cancelled && sql.Contains("lf_daily_records", StringComparison.OrdinalIgnoreCase) &&
                sql.Contains("record_id\" IN (", StringComparison.OrdinalIgnoreCase))
            {
                Cancelled = true;
                cts.Cancel();
            }
            return result;
        }
    }

    // ── C1-13 ─────────────────────────────────────────────────────

    [Fact]
    public void C1_13_歷史與候選新查詢在SQLServer與SQLite都能產生SQL()
    {
        using var sqlServer = new LfDbContext(new DbContextOptionsBuilder<LfDbContext>()
            .UseSqlServer("Server=.;Database=x;Trusted_Connection=True").Options);
        using var sqlite = _fx.NewContext();
        foreach (var ctx in new[] { sqlServer, sqlite })
        {
            var hostScope = ctx.Database.SqlQueryRaw<long>(ctx.Database.IsSqlite()
                ? "SELECT CAST(value AS INTEGER) AS Value FROM json_each('[1,2]')"
                : "SELECT Id AS Value FROM #CalibrationResidualHostsIds");
            var sqls = new[]
            {
                CalibrationService.ResidualCandidateMetadataPageQuery(ctx, Anchor.AddDays(-120), Anchor, null, null, 500).ToQueryString(),
                CalibrationService.ResidualCandidateMetadataPageQuery(ctx, Anchor.AddDays(-120), Anchor, Anchor, 99, 500).ToQueryString(),
                CalibrationService.ResidualCandidateCountQuery(ctx, Anchor.AddDays(-120), Anchor).ToQueryString(),
                CalibrationService.ResidualHistoryMetadataPageQuery(ctx, hostScope, Anchor.AddDays(-30), Anchor, null, null, 500).ToQueryString(),
                CalibrationService.ResidualHistoryMetadataPageQuery(ctx, hostScope, Anchor.AddDays(-30), Anchor, Anchor.AddDays(-1), 7, 500).ToQueryString(),
                CalibrationService.ResidualContentByIdsQuery(ctx, [1L, 2L, 3L], CalibrationConstants.ResidualHistoryJsonMaxCharacters).ToQueryString()
            };
            foreach (var sql in sqls)
            {
                Assert.Contains("lf_daily_records", sql, StringComparison.OrdinalIgnoreCase);
                _output.WriteLine(sql);
            }
            Assert.Contains("DESC", sqls[3], StringComparison.OrdinalIgnoreCase);
        }

        // SQLite 實際執行一次（翻譯之外確認可跑）
        using var run = _fx.NewContext();
        var scope = run.Database.SqlQueryRaw<long>("SELECT CAST(value AS INTEGER) AS Value FROM json_each('[1,2]')");
        Assert.Empty(CalibrationService.ResidualHistoryMetadataPageQuery(run, scope, Anchor.AddDays(-30), Anchor, Anchor.AddDays(-1), 7, 500).ToList());
        Assert.Equal(0, CalibrationService.ResidualCandidateCountQuery(run, Anchor.AddDays(-120), Anchor).Count());
    }
}
