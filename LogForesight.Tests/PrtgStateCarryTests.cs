using LogForesight.Core;
using LogForesight.Core.Analysis;
using LogForesight.Core.Models;
using LogForesight.Core.Persistence;
using LogForesight.Core.Persistence.Sql;
using LogForesight.Core.Service;
using Xunit;
using Xunit.Abstractions;

namespace LogForesight.Tests;

/// <summary>日初延續與評估時刻（第 85 輪 A3，docs/PRTG-SPEC.md §9）。</summary>
[Collection("KnownIssueCatalogState")]
public sealed class PrtgStateCarryTests : IDisposable
{
    private readonly PrtgBatch4Rig _rig = new();
    private readonly ITestOutputHelper _output;

    public PrtgStateCarryTests(ITestOutputHelper output)
    {
        _output = output;
        KnownIssueCatalog.Initialize(KnownIssueSeed.CreateRules());
    }

    public void Dispose() => _rig.Dispose();

    private PrtgStateCoverageStore Coverage() => new(_rig.Backend.Blob(PrtgStateCoverageStore.BlobKey));

    private void Cover(DateTime from, DateTime through, params long[] devices) =>
        Coverage().Apply(devices.ToDictionary(d => d, _ => new PrtgCoverageSpan(from, through)), DateTime.Now);

    private void Add(long sensor, DateTime at, string status, string quality = PrtgDataQuality.Ok) =>
        _rig.Backend.PrtgStore().AppendStateChanges(new[]
        {
            new PrtgStateChangeRow { SensorObjid = sensor, ChangedAt = at, Status = status, Quality = quality, CreatedAt = DateTime.Now }
        });

    /// <summary>以每日管線同一份輸入評估某日，回傳 (sensor, 規則, 分鐘, 明細)。</summary>
    private List<PrtgFinding> Evaluate(DateTime day, bool withCoverage, IReadOnlyCollection<long>? policy = null)
    {
        var store = _rig.Backend.PrtgStore();
        var statuses = store.GetSensorStatuses();
        var inputs = statuses.Select(s => new PrtgSensorStatusInput(s.Objid, s.DeviceObjid, s.Status, s.SensorType, s.Category)).ToList();
        var window = new PrtgStateChangeWindow(store, policy, withCoverage ? Coverage() : null);
        return PrtgRuleEvaluator.Evaluate(day, window.ForDay(day), statuses.ToDictionary(s => s.Objid, s => s.DeviceObjid), inputs,
            KnownIssueCatalog.Rules.Where(r => r.Platform == "prtg" && r.Enabled).ToList(),
            statuses.ToDictionary(s => s.Objid, s => s.SensorName), store.GetDeviceIdNames(),
            includeSilent: false, lookups: PrtgSensorLookups.Build(inputs)).ToList();
    }

    private static PrtgFinding? Hit(IEnumerable<PrtgFinding> findings, long sensor, string rule) =>
        findings.FirstOrDefault(f => f.SensorObjid == sensor && f.RuleCode == rule);

    [Fact]
    public void A3_2_Down持續多日沒有新訊息_每天命中且明細是真實進入時間_不延續時第3天起漏()
    {
        _rig.EnablePrtg(seedPolicy: false);
        _rig.Seed();
        Cover(_rig.D(10), DateTime.Now, 1, 2, 3);
        // 201：D4 20:00 起 Down 到最新日 05:00；D2 的前一天與當天都沒有列
        var with = Hit(Evaluate(_rig.D(2), withCoverage: true), 201, PrtgRuleEvaluator.RuleDown);
        Assert.NotNull(with);
        Assert.Equal(1440, with!.Magnitude);
        Assert.Contains($"自 {_rig.D(4).AddHours(20):yyyy-MM-dd HH:mm:ss} 起", with.Detail);
        Assert.Null(Hit(Evaluate(_rig.D(2), withCoverage: false), 201, PrtgRuleEvaluator.RuleDown));
    }

    [Fact]
    public void A3_1_A3_6_以匯出檔型態重建_Warning三天都命中且皆為1440分()
    {
        _rig.EnablePrtg(seedPolicy: false);
        _rig.Seed();
        Cover(_rig.D(12), DateTime.Now, 1, 2, 3);
        // 102：D8 20:00 進入 Warning；D7 整天、D6 沒有訊息；D5 10:00 再一筆 Warning 訊息
        Add(102, _rig.D(8).AddHours(20), "Warning");
        Add(102, _rig.D(5).AddHours(10), "Warning");
        foreach (var offset in new[] { 7, 6, 5 })
            Assert.Equal(1440, Hit(Evaluate(_rig.D(offset), withCoverage: true), 102, PrtgRuleEvaluator.RuleWarning)?.Magnitude);
        // 不延續時：D6 漏、D5 只有 840（現況）
        Assert.Null(Hit(Evaluate(_rig.D(6), withCoverage: false), 102, PrtgRuleEvaluator.RuleWarning));
        Assert.Equal(840, Hit(Evaluate(_rig.D(5), withCoverage: false), 102, PrtgRuleEvaluator.RuleWarning)?.Magnitude);
    }

    [Fact]
    public void A3_3_延續列是Up_不命中()
    {
        _rig.EnablePrtg(seedPolicy: false);
        _rig.Seed();
        Cover(_rig.D(12), DateTime.Now, 1, 2, 3);
        Add(102, _rig.D(9).AddHours(1), "Warning");
        Add(102, _rig.D(8).AddHours(1), "Up");
        Assert.Null(Hit(Evaluate(_rig.D(6), withCoverage: true), 102, PrtgRuleEvaluator.RuleWarning));
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(1, false)]
    public void A3_4_延續列早於涵蓋起點_不延續(int fromOffsetMinutes, bool carries)
    {
        _rig.EnablePrtg(seedPolicy: false);
        _rig.Seed();
        var entered = _rig.D(8).AddHours(20);
        Add(102, entered, "Warning");
        Cover(entered.AddMinutes(fromOffsetMinutes), DateTime.Now, 1, 2, 3);
        Assert.Equal(carries, Hit(Evaluate(_rig.D(6), withCoverage: true), 102, PrtgRuleEvaluator.RuleWarning) != null);
    }

    [Fact]
    public void A3_5_涵蓋沒有延伸到評估日結束_不延續()
    {
        _rig.EnablePrtg(seedPolicy: false);
        _rig.Seed();
        Add(102, _rig.D(8).AddHours(20), "Warning");
        Cover(_rig.D(12), _rig.D(6).AddHours(23), 1);
        Assert.Null(Hit(Evaluate(_rig.D(6), withCoverage: true), 102, PrtgRuleEvaluator.RuleWarning));
        Assert.NotNull(Hit(Evaluate(_rig.D(7), withCoverage: true), 102, PrtgRuleEvaluator.RuleWarning));
    }

    [Fact]
    public void A3_13_監看政策的sensor清單下推_延續列只含清單內()
    {
        _rig.EnablePrtg(seedPolicy: false);
        _rig.Seed();
        Cover(_rig.D(10), DateTime.Now, 1, 2, 3);
        var store = _rig.Backend.PrtgStore();
        var window = new PrtgStateChangeWindow(store, new HashSet<long> { 102 }, Coverage());
        Assert.All(window.ForDay(_rig.D(2)), r => Assert.Equal(102, r.SensorObjid));
        var unrestricted = new PrtgStateChangeWindow(store, null, Coverage()).ForDay(_rig.D(2));
        Assert.Contains(unrestricted, r => r.SensorObjid == 201);
    }

    [Fact]
    public void A4_7_只靠延續列成立的sensor可計數()
    {
        _rig.EnablePrtg(seedPolicy: false);
        _rig.Seed();
        Cover(_rig.D(10), DateTime.Now, 1, 2, 3);
        var window = new PrtgStateChangeWindow(_rig.Backend.PrtgStore(), null, Coverage());
        window.ForDay(_rig.D(2));
        Assert.Contains(201L, window.LastCarriedOnly);
        Assert.DoesNotContain(202L, window.LastCarriedOnly);   // 202 在 D1 有列，但 D2 視窗是 D3～D2：沒有列
    }

    [Fact]
    public void A3_8_asOf在當日11點_Warning只算到評估時刻()
    {
        var day = new DateTime(2026, 12, 15);
        var changes = new List<PrtgStateChangeRow> { new() { SensorObjid = 1, ChangedAt = day.AddDays(-1).AddHours(8), Status = "Warning" } };
        var rules = new List<KnownIssueRule> { new() { Id = "w", Platform = "prtg", Enabled = true, PrtgRuleCode = PrtgRuleEvaluator.RuleWarning, PrtgThreshold = 1 } };
        var statuses = new List<PrtgSensorStatusInput> { new(1, 10, "Warning", "SNMP Disk Free", null) };
        var map = new Dictionary<long, long> { [1] = 10 };
        var none = new Dictionary<long, string>();
        Assert.Equal(660, PrtgRuleEvaluator.Evaluate(day, changes, map, statuses, rules, none, none, false, asOf: day.AddHours(11)).Single().Magnitude);
        Assert.Equal(1440, PrtgRuleEvaluator.Evaluate(day, changes, map, statuses, rules, none, none, false).Single().Magnitude);
    }

    [Fact]
    public void A3_10_進入列是觀測列_Down明細寫明起點不明()
    {
        var day = new DateTime(2026, 12, 15);
        var rules = new List<KnownIssueRule> { new() { Id = "d", Platform = "prtg", Enabled = true, PrtgRuleCode = PrtgRuleEvaluator.RuleDown, PrtgThreshold = 1 } };
        var statuses = new List<PrtgSensorStatusInput> { new(1, 10, "Down", "Ping", null) };
        var map = new Dictionary<long, long> { [1] = 10 };
        var none = new Dictionary<long, string>();
        string Detail(string quality) => PrtgRuleEvaluator.Evaluate(day, new List<PrtgStateChangeRow>
        {
            new() { SensorObjid = 1, ChangedAt = day.AddDays(-1).AddHours(2), Status = "Down", Quality = quality }
        }, map, statuses, rules, none, none, false).Single().Detail;

        var observed = Detail(PrtgDataQuality.Observed);
        Assert.Contains("站台自 ", observed);
        Assert.Contains("實際開始時間更早", observed);
        Assert.DoesNotContain("（自 ", observed);
        Assert.Contains("（自 ", Detail(PrtgDataQuality.Ok));
    }

    [Fact]
    public void A4_首次成功對應日_只算含ok列的那一份()
    {
        _rig.EnablePrtg(seedPolicy: false);
        var store = _rig.Backend.PrtgStore();
        Assert.Null(store.GetEarliestOkHostMapDate());
        _rig.Seed();   // D0～D6 都是 ok 對應
        store.ReplaceHostMapForDate(_rig.D(10), new List<PrtgHostMapRow>
        {
            new() { MapDate = _rig.D(10), DeviceObjid = 1, HostName = "SRV-A", MapStatus = PrtgMapStatus.Unmatched, CreatedAt = DateTime.Now }
        });
        Assert.Equal(_rig.D(6), store.GetEarliestOkHostMapDate());
    }
}
