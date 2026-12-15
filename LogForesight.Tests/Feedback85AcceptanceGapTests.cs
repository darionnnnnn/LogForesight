using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LogForesight.Core;
using LogForesight.Core.Analysis;
using LogForesight.Core.Models;
using LogForesight.Core.Persistence;
using LogForesight.Core.Persistence.Sql;
using LogForesight.Core.Service;
using LogForesight.Tests.TestDoubles;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace LogForesight.Tests;

/// <summary>
/// 第 85 輪批次 A 驗收表（docs/archive/FEEDBACK-85-PLAN.md §5）原先只以讀碼帶過的列，補上測試：
/// A3-14（持續 Warning 逐日走真實管線與資料庫歷史）、A3-8（校準重放與每日管線同日同命中）、A3-7、A3-2（五天版）、
/// A2-10、A2-9（校準匯出摘要）、A1-9（兩個寫回同時）、A1-10（守門＋讀寫次數不隨裝置數成長）、A3-12（規模計時）。
/// 時間以 <see cref="PrtgBatch4Rig"/> 的相對日（最新日＝昨天）表示，不依賴固定日期。
/// </summary>
[Collection("KnownIssueCatalogState")]
public sealed class Feedback85AcceptanceGapTests : IDisposable
{
    private readonly PrtgBatch4Rig _rig = new();
    private readonly ITestOutputHelper _output;

    public Feedback85AcceptanceGapTests(ITestOutputHelper output)
    {
        _output = output;
        KnownIssueCatalog.Initialize(KnownIssueSeed.CreateRules());
    }

    public void Dispose()
    {
        _rig.Dispose();
        KnownIssueCatalog.Initialize(KnownIssueSeed.CreateRules());
        GC.SuppressFinalize(this);
    }

    // ───────────────────────────────────────────────────────────────
    // 共用輔助
    // ───────────────────────────────────────────────────────────────

    private PrtgStateCoverageStore Coverage() => new(_rig.Backend.Blob(PrtgStateCoverageStore.BlobKey));

    private void Cover(DateTime from, DateTime through, params long[] devices) =>
        Coverage().Apply(devices.ToDictionary(d => d, _ => new PrtgCoverageSpan(from, through)), DateTime.Now);

    private void Add(long sensor, DateTime at, string status, string quality = PrtgDataQuality.Ok) =>
        _rig.Backend.PrtgStore().AppendStateChanges(new[]
        {
            new PrtgStateChangeRow { SensorObjid = sensor, ChangedAt = at, Status = status, Quality = quality, CreatedAt = DateTime.Now }
        });

    /// <summary>以每日管線同一份輸入（ForDay → Evaluate）評估某日。</summary>
    private List<PrtgFinding> Evaluate(DateTime day, bool withCoverage)
    {
        var store = _rig.Backend.PrtgStore();
        var statuses = store.GetSensorStatuses();
        var inputs = statuses.Select(s => new PrtgSensorStatusInput(s.Objid, s.DeviceObjid, s.Status, s.SensorType, s.Category)).ToList();
        var window = new PrtgStateChangeWindow(store, null, withCoverage ? Coverage() : null);
        return PrtgRuleEvaluator.Evaluate(day, window.ForDay(day), statuses.ToDictionary(s => s.Objid, s => s.DeviceObjid), inputs,
            KnownIssueCatalog.Rules.Where(r => r.Platform == "prtg" && r.Enabled).ToList(),
            statuses.ToDictionary(s => s.Objid, s => s.SensorName), store.GetDeviceIdNames(),
            includeSilent: false, lookups: PrtgSensorLookups.Build(inputs)).ToList();
    }

    private static PrtgFinding? Hit(IEnumerable<PrtgFinding> findings, long sensor, string rule) =>
        findings.FirstOrDefault(f => f.SensorObjid == sensor && f.RuleCode == rule);

    private sealed class NullConsole : IRunConsole
    {
        public void WriteLine(string message = "") { }
    }

    /// <summary>補上 Seed 只涵蓋 D0～D6 的主機對應到 D12，讓較早的日子不必沿用「之後最早的一份」。</summary>
    private void ExtendHostMaps(int toOffset)
    {
        var store = _rig.Backend.PrtgStore();
        for (var n = 7; n <= toOffset; n++)
            store.ReplaceHostMapForDate(_rig.D(n), _rig.HostRows.Select((host, i) => new PrtgHostMapRow
            {
                MapDate = _rig.D(n), DeviceObjid = i + 1, HostId = host.HostId, HostName = host.HostName,
                Ip = host.IpAddress, MapStatus = PrtgMapStatus.Ok, CreatedAt = DateTime.Now
            }).ToList());
    }

    private void SeedParent(DateTime day)
    {
        foreach (var host in _rig.HostRows)
            _rig.Backend.RecordStore(new HostKey { HostId = host.HostId, HostName = host.HostName }).Append(new DailyAnalysisRecord
            {
                LogSource = AnalysisLogSource.Netiq, Date = day.Date, HostId = host.HostId, Host = host.HostName,
                RiskLevel = RiskLevels.Low, AiAnalyzed = true, RiskBasis = "fixture", PrtgBaselineRiskLevel = RiskLevels.Low,
                PrtgBaselineRiskBasis = "fixture", TopIssues = []
            });
    }

    /// <summary>跑每日管線（沿用本日同步、不打 PRTG）。<paramref name="days"/> 須由近到遠。回傳登錄簿。</summary>
    private async Task<PrtgFindingsRegistry> RunPipelineAsync(params DateTime[] days)
    {
        var registry = new PrtgFindingsRegistry();
        var settings = new SystemSettingsStore(_rig.Backend.Blob("system_settings")).Get();
        var caseCoordinator = new IssueCaseCoordinator(
            _rig.Backend.IssueCaseStore(), _rig.Backend.IssueHandlingStore(), _rig.Backend.RecordHandlingStore(), _rig.Backend.RecordStore(),
            _rig.Hosts, new IssueOwnerStore(_rig.Backend.Blob("issue_owners")));
        var dispatch = NightlyDispatchFakes.Create(
            _rig.Backend.IssueCaseStore(), _rig.Backend.IssueHandlingStore(), _rig.Backend.RecordHandlingStore(),
            _rig.Hosts, new IssueOwnerStore(_rig.Backend.Blob("issue_owners")), caseCoordinator);
        var recorder = new BatchRunRecorder(
            new BatchRunStore(_rig.Backend.LogStore("batch_runs"), _rig.Backend.LogStore("batch_run_logs")), "test-host", Array.Empty<string>());
        var ctx = new AnalysisRunContext(
            new RunRequest(), new AppSettings(), new RetentionOptions(), new NullConsole(), default,
            new EventLogService(), caseCoordinator, _rig.Backend.RiskyEventStore(), recorder,
            new OrchestratorResult(), UseAi: false, null, registry, dispatch, PrtgEnabled: settings.PrtgEnabled);
        await PrtgDailyPipeline.RunAsync(ctx, _rig.Backend, _rig.Hosts, days, Task.CompletedTask, hostIds: null, guard: null,
            reuseSyncFrom: DateTime.Today.AddHours(1));
        return registry;
    }

    private static readonly Regex MinutesOrCount = new(@"達 (\d+) (分鐘|次)", RegexOptions.Compiled);
    private static readonly Regex ConsecutiveText = new(@"連續第 (\d+) 日", RegexOptions.Compiled);

    // ───────────────────────────────────────────────────────────────
    // A3-14 持續 Warning 10 天：逐夜單日趟（歷史來自資料庫）走真實管線與跨日判定
    // ───────────────────────────────────────────────────────────────

    private sealed record WarningDay(int Index, bool Hit, IssueSeverity? Severity, int? Minutes, int? Consecutive, string? EventKey);

    private async Task<List<WarningDay>> RunTenNightsAsync(bool withCoverage)
    {
        _rig.EnablePrtg(seedPolicy: false);
        _rig.Seed();
        ExtendHostMaps(12);
        if (withCoverage) Cover(_rig.D(12), DateTime.Now, 1, 2, 3);
        // 302（SNMP CPU Load，裝置 3）：D10 08:00 進入 Warning，之後 PRTG 沒有任何訊息
        Add(302, _rig.D(10).AddHours(8), "Warning");
        var host = _rig.HostRows[2];
        var result = new List<WarningDay>();
        for (var i = 1; i <= 10; i++)
        {
            var day = _rig.D(11 - i);
            SeedParent(day);
            var registry = await RunPipelineAsync(day);   // 每夜一趟，只含當天：跨日歷史只能從資料庫讀
            var sig = registry.For(host.HostId, day).FirstOrDefault(s => s.EventKey.EndsWith(":302", StringComparison.Ordinal)
                                                                         && s.EventKey.StartsWith("prtg:warning:", StringComparison.Ordinal));
            if (sig == null) { result.Add(new WarningDay(i, false, null, null, null, null)); continue; }
            var text = string.Join(" ## ", sig.SampleMessages);
            result.Add(new WarningDay(i, true, sig.Severity,
                int.Parse(MinutesOrCount.Match(text).Groups[1].Value),
                ConsecutiveText.Match(text) is { Success: true } m ? int.Parse(m.Groups[1].Value) : null,
                sig.EventKey));
        }
        return result;
    }

    [Fact]
    public async Task A3_14_持續Warning十天_每天命中_連續日數逐日加一_第3日起升級_問題鍵相同()
    {
        // 門檻本身以設計值釘住（規劃：連續 3 日升級）；下面的逐日斷言引用常數，常數被改動時這一行會先紅
        Assert.Equal(3, PrtgRuleCatalog.EscalateConsecutiveDays);
        Assert.Equal(3, PrtgRuleCatalog.EscalateHitsInWindow);
        var days = await RunTenNightsAsync(withCoverage: true);
        foreach (var d in days) _output.WriteLine($"第 {d.Index} 日：命中={d.Hit} 嚴重度={d.Severity} 分鐘={d.Minutes} 連續={d.Consecutive} 鍵={d.EventKey}");

        Assert.All(days, d => Assert.True(d.Hit, $"第 {d.Index} 日沒有命中"));
        // 首日自 08:00 進入（960 分），其後每日整天（1440 分）
        Assert.Equal(960, days[0].Minutes);
        Assert.All(days.Skip(1), d => Assert.Equal(1440, d.Minutes));
        // 連續日數逐日加一不中斷（第 1 日只有一次，不標註）
        Assert.Null(days[0].Consecutive);
        for (var i = 2; i <= 10; i++) Assert.Equal(i, days[i - 1].Consecutive);
        // 各日問題鍵相同：同一 sensor 同一規則，交辦與靜音沿用既有續掛
        Assert.Single(days.Select(d => d.EventKey).Distinct());
        Assert.Equal("prtg:warning:302", days[0].EventKey);
        // 跨日升級：連續達 EscalateConsecutiveDays 起升一級（基準 Medium → High），之前維持基準
        var baseline = days[0].Severity!.Value;
        Assert.Equal(baseline, days[1].Severity);
        var raised = baseline switch { IssueSeverity.Low => IssueSeverity.Medium, IssueSeverity.Medium => IssueSeverity.High, _ => baseline };
        Assert.NotEqual(baseline, raised);   // 基準不是 High，否則升級觀察不到
        for (var i = PrtgRuleCatalog.EscalateConsecutiveDays; i <= 10; i++) Assert.Equal(raised, days[i - 1].Severity);
        for (var i = 1; i < PrtgRuleCatalog.EscalateConsecutiveDays; i++) Assert.Equal(baseline, days[i - 1].Severity);
    }

    [Fact]
    public async Task A3_14_對照_沒有涵蓋紀錄不延續_第3天起不命中_連續日數中斷()
    {
        var days = await RunTenNightsAsync(withCoverage: false);
        // 首日與第二日各自有進入列（前一天或當天），第 3 天起兩天內沒有任何列
        Assert.True(days[0].Hit);
        Assert.True(days[1].Hit);
        Assert.Equal(2, days[1].Consecutive);
        Assert.All(days.Skip(2), d => Assert.False(d.Hit, $"第 {d.Index} 日不該命中"));
    }

    // ───────────────────────────────────────────────────────────────
    // A3-2 Down 持續 5 天
    // ───────────────────────────────────────────────────────────────

    [Fact]
    public void A3_2_Down持續五天只有首日一筆_每天命中且明細起點是真實進入時間_不延續時第3天起漏()
    {
        _rig.EnablePrtg(seedPolicy: false);
        _rig.Seed();
        Cover(_rig.D(14), DateTime.Now, 1, 2, 3);
        var entered = _rig.D(9).AddHours(20);
        Add(301, entered, "Down");   // 301 Ping（availability，門檻 30 分），Seed 沒有任何列
        var enteredText = $"自 {entered:yyyy-MM-dd HH:mm:ss} 起";

        for (var i = 0; i < 5; i++)
        {
            var day = _rig.D(9 - i);
            var hit = Hit(Evaluate(day, withCoverage: true), 301, PrtgRuleEvaluator.RuleDown);
            Assert.True(hit != null, $"第 {i + 1} 天沒有命中");
            Assert.Equal(i == 0 ? 240 : 1440, hit!.Magnitude);   // 首日 20:00 進入 → 240 分
            Assert.Contains(enteredText, hit.Detail);
            Assert.DoesNotContain("觀測到", hit.Detail);
        }
        // 對照：不延續時，第 1、2 天（進入列在視窗內）命中，第 3 天起漏
        Assert.NotNull(Hit(Evaluate(_rig.D(9), withCoverage: false), 301, PrtgRuleEvaluator.RuleDown));
        Assert.NotNull(Hit(Evaluate(_rig.D(8), withCoverage: false), 301, PrtgRuleEvaluator.RuleDown));
        for (var i = 2; i < 5; i++)
            Assert.Null(Hit(Evaluate(_rig.D(9 - i), withCoverage: false), 301, PrtgRuleEvaluator.RuleDown));
    }

    // ───────────────────────────────────────────────────────────────
    // A3-7 flapping 次數不因延續列改變
    // ───────────────────────────────────────────────────────────────

    [Fact]
    public void A3_7_flapping次數不因延續列改變()
    {
        _rig.EnablePrtg(seedPolicy: false);
        _rig.Seed();
        Cover(_rig.D(14), DateTime.Now, 1, 2, 3);
        // 301 自 D9 20:00 起 Down（延續列）。D6 當天：00:30 先 Up（若延續列被當成當日的列，這一筆會多算一次往返），
        // 之後 6 組 Down→Up 往返。
        Add(301, _rig.D(9).AddHours(20), "Down");
        Add(301, _rig.D(6).AddMinutes(30), "Up");
        for (var k = 0; k < 6; k++)
        {
            Add(301, _rig.D(6).AddHours(2 + k * 2), "Down");
            Add(301, _rig.D(6).AddHours(2 + k * 2).AddMinutes(20), "Up");
        }

        // 確認有延續列確實被帶進去（沒帶就失去比較意義）
        var store = _rig.Backend.PrtgStore();
        var rows = new PrtgStateChangeWindow(store, null, Coverage()).ForDay(_rig.D(6));
        Assert.Contains(rows, r => r.SensorObjid == 301 && r.ChangedAt == _rig.D(9).AddHours(20));
        var noCarry = new PrtgStateChangeWindow(store, null, null).ForDay(_rig.D(6));
        Assert.DoesNotContain(noCarry, r => r.SensorObjid == 301 && r.ChangedAt == _rig.D(9).AddHours(20));

        var with = Hit(Evaluate(_rig.D(6), withCoverage: true), 301, PrtgRuleEvaluator.RuleFlapping);
        var without = Hit(Evaluate(_rig.D(6), withCoverage: false), 301, PrtgRuleEvaluator.RuleFlapping);
        Assert.NotNull(with);
        Assert.NotNull(without);
        Assert.Equal(6, without!.Magnitude);
        Assert.Equal(without.Magnitude, with!.Magnitude);
    }

    // ───────────────────────────────────────────────────────────────
    // A3-8 校準重放與每日管線對同一個過去日得到相同命中
    // ───────────────────────────────────────────────────────────────

    private sealed record Hit3(string Rule, long Sensor, int Magnitude);

    [Fact]
    public async Task A3_8_校準重放與每日管線對同一過去日命中相同_含延續的長期Down與Warning()
    {
        _rig.EnablePrtg(seedPolicy: false);
        var store = _rig.Backend.PrtgStore();
        var now = DateTime.Now;
        for (var i = 0; i < 3; i++)
            _rig.HostRows.Add(_rig.Hosts.Upsert(new WebHost { Source = "netiq", HostName = $"SRV-{(char)('A' + i)}", Active = true, IpAddress = $"192.168.9.{i + 1}" }));
        store.UpsertDevices(
        [
            new PrtgDeviceRow { Objid = 1, Name = "DEV-A", Ip = "192.168.9.1" },
            new PrtgDeviceRow { Objid = 2, Name = "DEV-B", Ip = "192.168.9.2" },
            new PrtgDeviceRow { Objid = 3, Name = "DEV-C", Ip = "192.168.9.3" }
        ], now);
        store.UpsertSensors(
        [
            new PrtgSensorRow { Objid = 501, DeviceObjid = 1, Name = "Ping-A", SensorType = "Ping", Status = "Down" },
            new PrtgSensorRow { Objid = 502, DeviceObjid = 2, Name = "Disk-B", SensorType = "SNMP Disk Free", Status = "Warning" },
            new PrtgSensorRow { Objid = 503, DeviceObjid = 3, Name = "Cpu-C", SensorType = "SNMP CPU Load", Status = "Up" }
        ], now);
        store.ApplyAutoCategories(PrtgSensorTypeCategoryMap.ParseOverrides(
            new SystemSettingsStore(_rig.Backend.Blob("system_settings")).Get().PrtgSensorTypeCategoryOverrides).Map);
        for (var n = 0; n <= 12; n++)
            store.ReplaceHostMapForDate(_rig.D(n), _rig.HostRows.Select((host, i) => new PrtgHostMapRow
            {
                MapDate = _rig.D(n), DeviceObjid = i + 1, HostId = host.HostId, HostName = host.HostName,
                Ip = host.IpAddress, MapStatus = PrtgMapStatus.Ok, CreatedAt = now
            }).ToList());
        Cover(_rig.D(14), DateTime.Now, 1, 2, 3);
        // 501 長期 Down、502 持續 Warning：D9 20:00 進入後 PRTG 沒有任何訊息；503 在 D4 震盪 6 次
        Add(501, _rig.D(9).AddHours(20), "Down");
        Add(502, _rig.D(9).AddHours(20), "Warning");
        for (var k = 0; k < 6; k++)
        {
            Add(503, _rig.D(4).AddHours(1 + k * 2), "Down");
            Add(503, _rig.D(4).AddHours(1 + k * 2).AddMinutes(20), "Up");
        }

        // 每日管線：D2～D8 一趟評估（由近到遠）
        var offsets = Enumerable.Range(2, 7).ToArray();
        foreach (var n in offsets) SeedParent(_rig.D(n));
        var registry = await RunPipelineAsync(offsets.Select(_rig.D).ToArray());
        var daily = new Dictionary<DateTime, List<Hit3>>();
        foreach (var n in offsets)
        {
            var day = _rig.D(n);
            daily[day] = _rig.HostRows.SelectMany(h => registry.For(h.HostId, day))
                .Where(s => s.EventKey.StartsWith("prtg:down:", StringComparison.Ordinal)
                            || s.EventKey.StartsWith("prtg:flapping:", StringComparison.Ordinal)
                            || s.EventKey.StartsWith("prtg:warning:", StringComparison.Ordinal))
                .Select(s =>
                {
                    var parts = s.EventKey.Split(':');
                    return new Hit3(parts[1], long.Parse(parts[2]), int.Parse(MinutesOrCount.Match(string.Join(" ", s.SampleMessages)).Groups[1].Value));
                })
                .OrderBy(h => h.Rule, StringComparer.Ordinal).ThenBy(h => h.Sensor).ToList();
        }

        // 校準重放：同一份資料庫、同一批規則，錨定日 D0（過去日，不受 asOf 影響）
        CalibrationService.ClearAssessmentCache();
        var settings = new FakeSystemSettingsStore();
        settings.Update(s =>
        {
            s.PrtgEnabled = true;
            s.PrtgUrl = "https://prtg.example.invalid/";
            s.PrtgRetentionDays = 180;
            s.RawEventRetentionDays = 120;
        });
        new PrtgMonitoringPolicyStore(_rig.Backend.Blob(PrtgMonitoringPolicyStore.BlobKey)).Update(p => p.SensorIds = [501, 502, 503]);
        var ruleStore = new FakeRuleStore { Content = new RuleFileContent { Rules = KnownIssueSeed.CreateRules() } };
        var service = new CalibrationService(_rig.Backend.CreateContext, store,
            new EfIssueAggregateQuery(_rig.Backend.CreateContext, new FakeHostStore()), settings, ruleStore, null);
        var samples = service.BuildExportPackage(_rig.D(0)).RuleThresholds.MagnitudeSamples;

        foreach (var (day, pipelineHits) in daily)
        {
            var replay = samples.Where(s => s.Date.Date == day.Date)
                .Select(s => new Hit3(s.RuleCode, s.SensorObjid ?? 0, s.Magnitude))
                .OrderBy(h => h.Rule, StringComparer.Ordinal).ThenBy(h => h.Sensor).ToList();
            _output.WriteLine($"D-{(_rig.Newest - day).Days}：管線 {string.Join("、", pipelineHits.Select(h => $"{h.Rule}/{h.Sensor}/{h.Magnitude}"))}"
                              + $"｜重放 {string.Join("、", replay.Select(h => $"{h.Rule}/{h.Sensor}/{h.Magnitude}"))}");
            Assert.Equal(pipelineHits, replay);
        }
        // 兩邊都得命中到「只靠延續」的日子（D8 起進入列已在兩天視窗之外）；沒有的話這個比較沒有意義
        foreach (var n in offsets)
        {
            Assert.Contains(new Hit3("down", 501, 1440), daily[_rig.D(n)]);
            Assert.Contains(new Hit3("warning", 502, 1440), daily[_rig.D(n)]);
        }
        Assert.Contains(new Hit3("flapping", 503, 6), daily[_rig.D(4)]);
    }

    // ───────────────────────────────────────────────────────────────
    // A2-10 診斷匯出原樣帶出品質 observed
    // ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task A2_10_診斷匯出的狀態變更區段原樣帶出品質observed()
    {
        using var fx = new EfSqliteFixture();
        var from = new DateTime(2026, 10, 1);
        var through = new DateTime(2026, 10, 3);
        using (var seed = fx.NewContext())
        {
            seed.PrtgStateChanges.AddRange(
                new PrtgStateChangeRow { SensorObjid = 7, ChangedAt = from.AddHours(5), Status = "Warning", Quality = PrtgDataQuality.Observed, Message = "obs", CreatedAt = from },
                new PrtgStateChangeRow { SensorObjid = 8, ChangedAt = from.AddHours(6), Status = "Down", Quality = PrtgDataQuality.Ok, Message = "ok", CreatedAt = from });
            seed.SaveChanges();
        }

        using var context = fx.NewContext();
        await using var transaction = await context.Database.BeginTransactionAsync();
        var rows = new List<PrtgStateChangeRow>();
        await foreach (var item in new PrtgDiagnosticExportSource().EnumerateRowsAsync(
                           context, from, through, new PrtgMonitoringPolicy(), 0, CancellationToken.None))
            if (item.PropertyName == "StateChanges")
                rows.Add(JsonSerializer.Deserialize<PrtgStateChangeRow>(item.JsonUtf8)!);

        Assert.Equal(2, rows.Count);
        Assert.Equal(PrtgDataQuality.Observed, rows.Single(r => r.SensorObjid == 7).Quality);
        Assert.Equal(PrtgDataQuality.Ok, rows.Single(r => r.SensorObjid == 8).Quality);
    }

    // ───────────────────────────────────────────────────────────────
    // A2-9 校準匯出摘要的「最後狀態變更時間」不計觀測列
    // ───────────────────────────────────────────────────────────────

    [Fact]
    public void A2_9_校準匯出摘要的最後狀態變更時間不計觀測列()
    {
        var store = _rig.Backend.PrtgStore();
        var anchor = _rig.Newest;
        store.UpsertSensors([new PrtgSensorRow { Objid = 1, DeviceObjid = 10, Name = "P", SensorType = "Ping", Status = "Up" }], DateTime.Now);
        var okAt = anchor.AddHours(3);
        Add(1, okAt, "Down");
        Add(1, anchor.AddHours(9), "Down", PrtgDataQuality.Observed);   // 觀測列較晚
        var capture = store.CaptureCalibrationData(anchor.AddDays(-5), anchor.AddDays(1), Array.Empty<string>(), anchor);
        Assert.Equal(okAt, capture.MirrorSummary.LastStateChangeAt);
    }

    // ───────────────────────────────────────────────────────────────
    // A1-9 兩個寫回同時、寫不同裝置：兩台的區間都在
    // ───────────────────────────────────────────────────────────────

    private const int ConcurrentRounds = 25;

    private static void RunConcurrentApplies(PrtgStateCoverageStore a, PrtgStateCoverageStore b)
    {
        var now = DateTime.Now;
        for (var round = 0; round < ConcurrentRounds; round++)
        {
            var devA = 1000 + round * 2L;
            var devB = devA + 1;
            using var barrier = new Barrier(2);
            var ta = Task.Run(() =>
            {
                barrier.SignalAndWait();
                a.Apply(new Dictionary<long, PrtgCoverageSpan> { [devA] = new(now.Date.AddDays(-1), now) }, now);
            });
            var tb = Task.Run(() =>
            {
                barrier.SignalAndWait();
                b.Apply(new Dictionary<long, PrtgCoverageSpan> { [devB] = new(now.Date.AddDays(-2), now) }, now);
            });
            Task.WaitAll(ta, tb);
        }
    }

    private static void AssertAllCovered(PrtgStateCoverageStore reader)
    {
        var all = reader.GetAll();
        for (var round = 0; round < ConcurrentRounds; round++)
        {
            Assert.True(all.ContainsKey(1000 + round * 2L), $"第 {round} 輪的裝置 A 區間遺失");
            Assert.True(all.ContainsKey(1001 + round * 2L), $"第 {round} 輪的裝置 B 區間遺失");
        }
        Assert.Equal(ConcurrentRounds * 2, all.Count);
    }

    [Fact]
    public void A1_9_同一個後端兩個寫回同時執行_兩台裝置的區間都在()
    {
        RunConcurrentApplies(Coverage(), Coverage());
        AssertAllCovered(Coverage());
    }

    [Fact]
    public void A1_9_兩個不同的StorageBackend指向同一檔案_模擬重疊回收的兩個行程_兩台區間都在()
    {
        var other = new StorageBackend(
            new StorageSettings { Type = "Sqlite", ConnectionString = $"Data Source={Path.Combine(_rig.Dir, "t.db")}" }, _rig.Dir);
        RunConcurrentApplies(
            new PrtgStateCoverageStore(_rig.Backend.Blob(PrtgStateCoverageStore.BlobKey)),
            new PrtgStateCoverageStore(other.Blob(PrtgStateCoverageStore.BlobKey)));
        AssertAllCovered(Coverage());
    }

    // ───────────────────────────────────────────────────────────────
    // A1-10 守門：content=messages 的取數查詢只出現在 FetchStateChangesRangeAsync
    // ───────────────────────────────────────────────────────────────

    /// <summary>送出 messages 表查詢的寫法：URL 字串 <c>content=messages</c>，或呼叫 FetchTablePagedAsync 的 <c>content: "messages"</c>。</summary>
    private static readonly Regex MessagesQuery = new(@"content\s*=\s*messages|content\s*:\s*""messages""", RegexOptions.Compiled);

    /// <summary>
    /// 探測診斷的允許例外：PrtgProbeRunner、PrtgProbeSiteCheck 對單一裝置、近 7 天、count=50 做一次性的分頁／objid 語意診斷，
    /// 不寫入狀態變更、不更新涵蓋區間，不是取數路徑。
    /// </summary>
    private static readonly string[] ProbeDiagnosticFiles = ["PrtgProbeRunner.cs", "PrtgProbeSiteCheck.cs"];

    private const string FetchService = "PrtgFetchService.cs";
    private const string FetchMethod = "FetchStateChangesRangeAsync(";

    private static string StripCommentLines(string text) =>
        string.Join("\n", text.Split('\n').Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));

    /// <summary>回傳違規描述；空＝通過。<paramref name="files"/> 為（路徑, 內容）。</summary>
    internal static List<string> MessagesQueryViolations(IEnumerable<(string Path, string Text)> files)
    {
        var violations = new List<string>();
        foreach (var (path, raw) in files)
        {
            var name = System.IO.Path.GetFileName(path);
            var text = StripCommentLines(raw);
            var matches = MessagesQuery.Matches(text);
            if (matches.Count == 0 || ProbeDiagnosticFiles.Contains(name)) continue;
            if (name != FetchService)
            {
                violations.Add($"{path}：{matches.Count} 處");
                continue;
            }
            // PrtgFetchService：必須恰一處，且在 FetchStateChangesRangeAsync 的宣告到下一個成員之間
            var start = text.IndexOf("Task<PrtgStateChangeRangeResult> " + FetchMethod, StringComparison.Ordinal);
            var next = start < 0 ? -1 : Regex.Match(text[(start + 10)..], @"\n    (///|public |private |internal |protected )").Index;
            var end = start < 0 ? -1 : start + 10 + next;
            var outside = matches.Count(m => start < 0 || m.Index < start || m.Index > end);
            if (matches.Count != 1 || outside > 0) violations.Add($"{path}：{matches.Count} 處，其中 {outside} 處在 {FetchMethod} 之外");
        }
        return violations;
    }

    private static IEnumerable<(string Path, string Text)> ProductionSources()
    {
        var root = RepoRoot();
        return new[] { "LogForesight.Core", "LogForesight.Web" }
            .SelectMany(p => Directory.EnumerateFiles(Path.Combine(root, p), "*.cs", SearchOption.AllDirectories))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Select(f => (f, File.ReadAllText(f)));
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("找不到 LogForesight.sln");
    }

    [Fact]
    public void A1_10_守門_messages取數查詢只出現在FetchStateChangesRangeAsync_探測診斷為允許例外()
    {
        var sources = ProductionSources().ToList();
        // 確認掃得到（沒掃到任何命中代表判準或路徑壞了）
        Assert.Contains(sources, s => System.IO.Path.GetFileName(s.Path) == FetchService && MessagesQuery.IsMatch(s.Text));
        Assert.Contains(sources, s => System.IO.Path.GetFileName(s.Path) == "PrtgProbeRunner.cs" && MessagesQuery.IsMatch(s.Text));
        Assert.Empty(MessagesQueryViolations(sources));
    }

    [Fact]
    public void A1_10_守門_判準抓得到反例()
    {
        var real = ProductionSources().ToList();
        var fetchPath = real.Single(s => System.IO.Path.GetFileName(s.Path) == FetchService);
        // 1) 別的檔案另起一條 messages 取數
        var rogueFile = real.Append(("LogForesight.Core/Service/PrtgRogueFetch.cs", "var u = \"/api/table.json?content=messages&id=0\";"));
        Assert.Contains(MessagesQueryViolations(rogueFile), v => v.Contains("PrtgRogueFetch.cs"));
        // 2) 同檔案內、FetchStateChangesRangeAsync 之外多一條
        var extra = fetchPath.Text.Replace("    private static IReadOnlyList<long> StateChangeQueryObjects(",
            "    private Task Rogue() => FetchTablePagedAsync<int>(content: \"messages\", columns: \"x\");\n\n    private static IReadOnlyList<long> StateChangeQueryObjects(");
        Assert.NotEqual(fetchPath.Text, extra);
        Assert.Contains(MessagesQueryViolations(real.Where(s => s.Path != fetchPath.Path).Append((fetchPath.Path, extra))),
            v => v.Contains("之外"));
        // 3) 註解不算
        Assert.Empty(MessagesQueryViolations(new[] { ("LogForesight.Core/Service/X.cs", "// content=messages 的說明") }));
    }

    // ───────────────────────────────────────────────────────────────
    // A1-10 行為：一次取數對涵蓋 blob 的讀寫次數不隨裝置數成長
    // ───────────────────────────────────────────────────────────────

    private sealed class BlobCounter(string key) : DbCommandInterceptor
    {
        public int Reads;
        public int Writes;

        private void Count(DbCommand command)
        {
            var text = command.CommandText.TrimStart();
            if (!text.Contains("lf_blobs", StringComparison.Ordinal)) return;
            if (!command.Parameters.Cast<DbParameter>().Any(p => string.Equals(p.Value as string, key, StringComparison.Ordinal))) return;
            if (text.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)) Interlocked.Increment(ref Reads);
            else if (text.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase) || text.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase))
                Interlocked.Increment(ref Writes);
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        { Count(command); return base.ReaderExecuting(command, eventData, result); }

        public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        { Count(command); return base.NonQueryExecuting(command, eventData, result); }

        public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
        { Count(command); return base.ScalarExecuting(command, eventData, result); }
    }

    private sealed class EmptyMessagesHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"treesize\":0,\"messages\":[]}", Encoding.UTF8, "application/json")
            });
    }

    private async Task<(int Reads, int Writes, int Covered)> FetchWithDevicesAsync(int deviceCount)
    {
        var dir = Path.Combine(Path.GetTempPath(), "lf-a110-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var counter = new BlobCounter(PrtgStateCoverageStore.BlobKey);
            var backend = new StorageBackend(
                new StorageSettings { Type = "Sqlite", ConnectionString = $"Data Source={Path.Combine(dir, "t.db")}" }, dir, counter);
            var coverage = new PrtgStateCoverageStore(backend.Blob(PrtgStateCoverageStore.BlobKey));
            var client = new PrtgClient("https://prtg.example.com", "token123", 30, true, new EmptyMessagesHandler(), PrtgAuthModes.Token, "", "", "",
                new PrtgRequestBudget(new AcceleratedPrtgClock()));
            var service = new PrtgFetchService(client, backend.PrtgStore(),
                new PrtgFreshnessStore(backend.Blob(PrtgFreshnessStore.BlobKey)), new NullConsole(),
                new Dictionary<string, string>(), guard: null, retryTransientPaging: false, coverage: coverage);
            var devices = Enumerable.Range(1, deviceCount).Select(i => (long)i).ToList();
            var today = DateTime.Today;

            var result = await service.FetchStateChangesRangeAsync(today.AddDays(-1), today, devices, 4, CancellationToken.None);

            Assert.True(result.Converged);
            var covered = coverage.GetAll().Count;
            var counts = (counter.Reads, counter.Writes, covered);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            return counts;
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task A1_10_一次取數對涵蓋紀錄只讀寫各一次_1台與50台次數相同()
    {
        var one = await FetchWithDevicesAsync(1);
        var many = await FetchWithDevicesAsync(50);
        _output.WriteLine($"1 台：讀 {one.Reads}、寫 {one.Writes}、涵蓋 {one.Covered}；50 台：讀 {many.Reads}、寫 {many.Writes}、涵蓋 {many.Covered}");
        Assert.Equal(1, one.Covered);
        Assert.Equal(50, many.Covered);
        Assert.Equal(1, one.Writes);
        Assert.True(one.Reads >= 1);
        Assert.Equal(one.Reads, many.Reads);
        Assert.Equal(one.Writes, many.Writes);
    }

    // ───────────────────────────────────────────────────────────────
    // A3-12 規模：20 萬筆狀態列、2,000 顆 sensor 的單日 ForDay（LF_SCALE_BENCH=1 才跑）
    // ───────────────────────────────────────────────────────────────

    [ScaleFact]
    public void A3_12_20萬筆狀態列_2000顆sensor_單日ForDay在1秒內()
    {
        const int sensors = 2000;
        const int perSensor = 100;                // 共 20 萬筆
        const int devices = 200;                  // 每台 10 顆
        var store = _rig.Backend.PrtgStore();
        var now = DateTime.Now;
        var start = _rig.D(60);
        store.UpsertDevices(Enumerable.Range(1, devices).Select(d => new PrtgDeviceRow { Objid = d, Name = $"DEV-{d}", Ip = $"10.9.{d / 250}.{d % 250}" }).ToList(), now);
        store.UpsertSensors(Enumerable.Range(1, sensors).Select(s => new PrtgSensorRow
        {
            Objid = 10_000 + s, DeviceObjid = (s - 1) % devices + 1, Name = $"S-{s}", SensorType = s % 3 == 0 ? "SNMP Disk Free" : "Ping", Status = "Up"
        }).ToList(), now);
        Coverage().Apply(Enumerable.Range(1, devices).ToDictionary(d => (long)d, _ => new PrtgCoverageSpan(start.AddDays(-1), now)), now);

        var sw = Stopwatch.StartNew();
        using (var ctx = _rig.Backend.CreateContext())
        {
            ctx.ChangeTracker.AutoDetectChangesEnabled = false;
            var batch = new List<PrtgStateChangeRow>(10_000);
            for (var s = 1; s <= sensors; s++)
                for (var k = 0; k < perSensor; k++)
                {
                    batch.Add(new PrtgStateChangeRow
                    {
                        SensorObjid = 10_000 + s, ChangedAt = start.AddMinutes(k * 840 + s % 600),   // 約 58 天，每天約 1.7 筆／sensor
                        Status = k % 2 == 0 ? "Warning" : "Up", Quality = PrtgDataQuality.Ok, CreatedAt = now
                    });
                    if (batch.Count == 10_000) { ctx.PrtgStateChanges.AddRange(batch); ctx.SaveChanges(); ctx.ChangeTracker.Clear(); batch.Clear(); }
                }
            if (batch.Count > 0) { ctx.PrtgStateChanges.AddRange(batch); ctx.SaveChanges(); }
        }
        _output.WriteLine($"建資料 {sw.Elapsed.TotalSeconds:F1} 秒");
        using (var ctx = _rig.Backend.CreateContext())
            Assert.Equal(sensors * perSensor, ctx.PrtgStateChanges.Count());

        var day = _rig.D(30);
        var window = new PrtgStateChangeWindow(store, null, Coverage());
        sw.Restart();
        var rows = window.ForDay(day);
        var cold = sw.Elapsed;
        // 第二次（涵蓋紀錄與裝置對照已在視窗內）；另量一個全新視窗的冷啟動
        sw.Restart();
        var warm = new PrtgStateChangeWindow(store, null, Coverage()).ForDay(day.AddDays(1));
        var second = sw.Elapsed;

        using var probe = _rig.Backend.CreateContext();
        var sqliteVersion = probe.Database.SqlQueryRaw<string>("SELECT sqlite_version() AS Value").AsEnumerable().First();
        _output.WriteLine($"SQLite {sqliteVersion}；{RuntimeInformation()}；列 {sensors * perSensor:N0}、sensor {sensors:N0}、涵蓋裝置 {devices}");
        _output.WriteLine($"單日 ForDay（新視窗、冷）：{cold.TotalMilliseconds:F0} ms，回 {rows.Count:N0} 列；另一個新視窗的隔日：{second.TotalMilliseconds:F0} ms，回 {warm.Count:N0} 列");
        Assert.True(rows.Count > 0);
        Assert.True(cold < TimeSpan.FromSeconds(1), $"單日 ForDay {cold.TotalMilliseconds:F0} ms，超過 1 秒");
        Assert.True(second < TimeSpan.FromSeconds(1), $"單日 ForDay {second.TotalMilliseconds:F0} ms，超過 1 秒");
    }

    private static string RuntimeInformation() =>
        $"{System.Runtime.InteropServices.RuntimeInformation.OSDescription}／{System.Runtime.InteropServices.RuntimeInformation.OSArchitecture}／{Environment.ProcessorCount} 核／.NET {Environment.Version}";
}
