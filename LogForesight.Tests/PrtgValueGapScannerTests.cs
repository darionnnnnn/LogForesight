using LogForesight.Core.Analysis;
using LogForesight.Core.Models;
using LogForesight.Core.Persistence.Sql;
using LogForesight.Core.Service;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace LogForesight.Tests;

/// <summary>缺口掃描：日期範圍（規則窗長與保留期取小）、取數範圍（全部已對應主機）、白名單。</summary>
public sealed class PrtgValueGapScannerTests : IDisposable
{
    private readonly EfSqliteFixture _fixture = new();
    private readonly FakeTimeProvider _clock = Clock(new DateTime(2026, 12, 1, 15, 0, 0));
    private DateTime Today => new(2026, 12, 1);

    private static FakeTimeProvider Clock(DateTime localAsUtc)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(localAsUtc, TimeSpan.Zero));
        clock.SetLocalTimeZone(TimeZoneInfo.Utc);
        return clock;
    }

    public void Dispose()
    {
        _fixture.Dispose();
        GC.SuppressFinalize(this);
    }

    private EfPrtgStore Store() => new(_fixture.NewContext);
    private EfAnalysisRecordStore Records() => new(_fixture.NewContext, "test");

    private static void Map(EfPrtgStore store, DateTime day, params (long Device, long Host)[] rows) =>
        store.ReplaceHostMapForDate(day, rows.Select(r => new PrtgHostMapRow
        { DeviceObjid = r.Device, HostId = r.Host, MapStatus = PrtgMapStatus.Ok }).ToArray());

    private static void Sensors(EfPrtgStore store, string type, params (long Sensor, long Device)[] rows) =>
        store.UpsertSensors(rows.Select(r => new PrtgSensorRow
        { Objid = r.Sensor, DeviceObjid = r.Device, Name = $"s{r.Sensor}", SensorType = type }).ToArray(), DateTime.Now);

    private static IReadOnlyList<KnownIssueRule> DefaultRules() => Array.Empty<KnownIssueRule>();

    private static KnownIssueRule CpuRule(int windowDays) => new()
    {
        Id = "prtg-cpu", Platform = "prtg", Enabled = true,
        PrtgRuleCode = PrtgRuleEvaluator.RuleCpuLoadTrend,
        PrtgSensorCategory = PrtgRuleCatalog.TrendSensorCategory(PrtgRuleEvaluator.RuleCpuLoadTrend)!,
        PrtgTrendThresholds = PrtgTrendThresholds.CpuProvisional with { WindowDays = windowDays }
    };

    private PrtgValueGapPlan Scan(EfPrtgStore store, string[]? whitelist = null, int retention = 180,
        IReadOnlyList<KnownIssueRule>? rules = null, int limit = 120) =>
        PrtgValueGapScanner.Scan(store, Records(), whitelist ?? ["diskfree"], retention, rules ?? DefaultRules(), _clock, limit);

    [Fact]
    public void 已對應但未觸發主機的sensor缺口會被挑_白名單外型別不在目標()
    {
        var store = Store();
        Map(store, Today, (100, 11));
        Sensors(store, "diskfree", (1001, 100));
        Sensors(store, "ping", (1002, 100));

        var plan = Scan(store);

        Assert.Contains(plan.Items, i => i.SensorObjid == 1001 && i.Day == Today);
        Assert.DoesNotContain(plan.Items, i => i.SensorObjid == 1002);
    }

    [Fact]
    public void 白名單為空_回空結果()
    {
        var store = Store();
        Map(store, Today, (100, 11));
        Sensors(store, "diskfree", (1001, 100));

        var plan = Scan(store, whitelist: Array.Empty<string>());

        Assert.Empty(plan.Items);
        Assert.Equal(0, plan.TotalGaps);
    }

    [Fact]
    public void 沒有任何規則時窗長是磁碟暫定值35_第35天在內_第36天不在()
    {
        var store = Store();
        Map(store, Today, (100, 11));
        Sensors(store, "diskfree", (1001, 100));

        var days = Scan(store).Items.Select(i => i.Day).ToHashSet();

        Assert.Contains(Today.AddDays(-35), days);
        Assert.DoesNotContain(Today.AddDays(-36), days);
    }

    [Fact]
    public void 保留期20天_取小_第20天在內_第21天不在()
    {
        var store = Store();
        Map(store, Today, (100, 11));
        Sensors(store, "diskfree", (1001, 100));

        var days = Scan(store, retention: 20).Items.Select(i => i.Day).ToHashSet();

        Assert.Contains(Today.AddDays(-20), days);
        Assert.DoesNotContain(Today.AddDays(-21), days);
    }

    [Fact]
    public void 趨勢規則窗長40_保留期180_第40天在內_窗長取自規則不是寫死35()
    {
        var store = Store();
        Map(store, Today, (100, 11));
        Sensors(store, "diskfree", (1001, 100));

        var days = Scan(store, rules: [CpuRule(40)]).Items.Select(i => i.Day).ToHashSet();

        Assert.Contains(Today.AddDays(-40), days);
        Assert.DoesNotContain(Today.AddDays(-41), days);
    }

    [Fact]
    public void 有可用小時與紀錄時照規劃器判定_已結算過的日子不再挑()
    {
        var store = Store();
        Map(store, Today, (100, 11));
        Sensors(store, "diskfree", (1001, 100));
        var yesterday = Today.AddDays(-1);
        store.UpsertValues(Enumerable.Range(0, PrtgValueGap.SettledFillTargetHours).Select(h => new PrtgValueRow
        { SensorObjid = 1001, PeriodStart = yesterday.AddHours(h), AvgValue = 1, Quality = PrtgDataQuality.Ok }).ToArray());
        var twoAgo = Today.AddDays(-2);
        store.SaveFillAttempt(new PrtgValueFillAttempt(1001, twoAgo, _clock.GetUtcNow().DateTime, PrtgFillAttemptResults.StillShort, true, 0, 0));

        var days = Scan(store, retention: 3).Items.Select(i => i.Day).ToHashSet();

        Assert.DoesNotContain(yesterday, days);
        Assert.DoesNotContain(twoAgo, days);
        Assert.Contains(Today, days);
        Assert.Contains(Today.AddDays(-3), days);
    }

    [Fact]
    public void 窗長函式_保留期與規則取小()
    {
        Assert.Equal(35, PrtgValueGapScanner.WindowDays(DefaultRules(), 180));
        Assert.Equal(20, PrtgValueGapScanner.WindowDays(DefaultRules(), 20));
        Assert.Equal(40, PrtgValueGapScanner.WindowDays([CpuRule(40)], 180));
    }
}
