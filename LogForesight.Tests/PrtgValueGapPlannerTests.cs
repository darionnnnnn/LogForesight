using LogForesight.Core.Persistence.Sql;
using LogForesight.Core.Service;
using Xunit;

namespace LogForesight.Tests;

/// <summary>數值缺口規劃（純函式）：判定式、已結算界線、日期範圍、排序與上限、最多問兩次、停止回報。</summary>
public sealed class PrtgValueGapPlannerTests
{
    // 15:00 → 已結算界線 14:00：今天 0～13 時（14 小時）已結算、14～23 時（10 小時）未結算
    private static readonly DateTime Now = new(2026, 12, 1, 15, 0, 0);
    private static readonly DateTime Today = Now.Date;

    private static Dictionary<(long, DateTime), int> NoUsable() => new();
    private static Dictionary<(long, DateTime), PrtgValueFillAttempt> NoAttempts() => new();

    private static PrtgValueGapPlan Plan(
        DateTime now, Dictionary<DateTime, long[]> targets, Dictionary<(long, DateTime), int>? usable = null,
        Dictionary<(long, DateTime), PrtgValueFillAttempt>? attempts = null, int windowDays = 35, int limit = 120) =>
        PrtgValueGapPlanner.Plan(now, windowDays, d => targets.TryGetValue(d.Date, out var t) ? t : Array.Empty<long>(),
            usable ?? NoUsable(), attempts ?? NoAttempts(), limit);

    private static Dictionary<DateTime, long[]> On(DateTime day, params long[] sensors) => new() { [day.Date] = sensors };

    private static PrtgValueFillAttempt Attempt(long sensor, DateTime day, string result, bool settled, int before = 0, int after = 0) =>
        new(sensor, day.Date, Now.AddDays(-1), result, settled, before, after);

    // ── 判定式兩側 ─────────────────────────────────────────

    // 第 85 輪 C3-1：全日結算後的門檻是補齊門檻 20，不是有效日門檻 12
    [Theory]
    [InlineData(19, true)]
    [InlineData(20, false)]
    [InlineData(12, true)]
    [InlineData(0, true)]
    public void 過去日_可用小時對照補齊門檻(int usableHours, bool isGap)
    {
        var day = Today.AddDays(-3);
        var plan = Plan(Now, On(day, 7), usableHours == 0 ? null : new() { [(7, day)] = usableHours });
        Assert.Equal(isGap ? 1 : 0, plan.TotalGaps);
        Assert.Equal(isGap ? 1 : 0, plan.Items.Count);
    }

    [Theory]
    [InlineData(1, true)]   // 1 + 未結算 10 = 11
    [InlineData(2, false)]  // 2 + 10 = 12
    public void 今天_已結算可用加未結算小時對照門檻(int usableHours, bool isGap)
    {
        var plan = Plan(Now, On(Today, 7), new() { [(7, Today)] = usableHours });
        Assert.Equal(isGap ? 1 : 0, plan.Items.Count);
        Assert.Equal(isGap ? 1 : 0, plan.TotalGaps);
    }

    [Fact]
    public void 判定式使用門檻常數_不是另寫的數字()
    {
        Assert.Equal(12, PrtgValueAssessment.MinDailyUsableHours);
        Assert.Equal(20, PrtgValueGap.SettledFillTargetHours);
        var day = Today.AddDays(-2);
        var settledBefore = PrtgValueGap.SettledBefore(Now);
        // 全日結算：恰好等於補齊門檻不是缺口、少一個才是
        Assert.False(PrtgValueGap.IsGap(PrtgValueGap.SettledFillTargetHours, day, settledBefore));
        Assert.True(PrtgValueGap.IsGap(PrtgValueGap.SettledFillTargetHours - 1, day, settledBefore));
        // 未結算（今天）：已結算可用＋未結算對照有效日門檻
        var unsettled = PrtgValueGap.UnsettledHours(Today, settledBefore);
        Assert.False(PrtgValueGap.IsGap(PrtgValueAssessment.MinDailyUsableHours - unsettled, Today, settledBefore));
        Assert.True(PrtgValueGap.IsGap(PrtgValueAssessment.MinDailyUsableHours - unsettled - 1, Today, settledBefore));
    }

    // ── 已結算界線 ─────────────────────────────────────────

    [Fact]
    public void 已結算界線_整點與整點前一分鐘()
    {
        Assert.Equal(new DateTime(2026, 12, 1, 11, 0, 0), PrtgValueGap.SettledBefore(new DateTime(2026, 12, 1, 12, 0, 0)));
        Assert.Equal(new DateTime(2026, 12, 1, 10, 0, 0), PrtgValueGap.SettledBefore(new DateTime(2026, 12, 1, 11, 59, 0)));
    }

    [Fact]
    public void 已結算界線_影響今天是否必定無效()
    {
        // 今天一列可用都沒有：未結算小時數要 >= 12 才不是缺口。
        // 14:00 時 12:00～13:00 那小時結束剛滿 1 小時，已結算 → 未結算 11 → 缺口；13:59 時還差一分鐘 → 未結算 12 → 不是缺口
        Assert.Empty(Plan(new DateTime(2026, 12, 1, 13, 59, 0), On(Today, 7)).Items);
        Assert.Single(Plan(new DateTime(2026, 12, 1, 14, 0, 0), On(Today, 7)).Items);
    }

    // ── 日期範圍 ─────────────────────────────────────────

    [Fact]
    public void 日期範圍_第35天在內_第36天不在()
    {
        var inside = Today.AddDays(-35);
        var outside = Today.AddDays(-36);
        var plan = Plan(Now, new() { [inside] = [1], [outside] = [2] });
        Assert.Equal([new PrtgValueGapItem(1, inside)], plan.Items);
        Assert.Equal(1, plan.TotalGaps);
    }

    [Fact]
    public void 日期範圍_由呼叫端給的窗長決定()
    {
        var plan = Plan(Now, new() { [Today.AddDays(-40)] = [1], [Today.AddDays(-41)] = [2] }, windowDays: 40);
        Assert.Equal([new PrtgValueGapItem(1, Today.AddDays(-40))], plan.Items);
    }

    // ── 排序與上限 ─────────────────────────────────────────

    [Fact]
    public void 排序_日期新的先_同日依objid遞增()
    {
        var d1 = Today.AddDays(-1);
        var d3 = Today.AddDays(-3);
        var plan = Plan(Now, new() { [d3] = [5, 1], [d1] = [9, 2], [Today] = [4] });
        Assert.Equal(
            [new(4, Today), new(2, d1), new(9, d1), new(1, d3), new(5, d3)],
            plan.Items.Select(i => new PrtgValueGapItem(i.SensorObjid, i.Day)).ToArray());
    }

    [Fact]
    public void 超過上限只回上限筆數_總數是全部缺口()
    {
        var targets = new Dictionary<DateTime, long[]>();
        for (var d = 1; d <= 5; d++) targets[Today.AddDays(-d)] = [10, 20, 30];
        var plan = Plan(Now, targets, limit: 4);
        Assert.Equal(4, plan.Items.Count);
        Assert.Equal(15, plan.TotalGaps);
        Assert.Equal(new PrtgValueGapItem(10, Today.AddDays(-1)), plan.Items[0]);
        Assert.Equal(new PrtgValueGapItem(10, Today.AddDays(-2)), plan.Items[3]);
    }

    // ── 最多問兩次 ─────────────────────────────────────────

    [Theory]
    [InlineData(PrtgFillAttemptResults.Filled)]
    [InlineData(PrtgFillAttemptResults.StillShort)]
    [InlineData(PrtgFillAttemptResults.Rejected)]
    public void 全日結算後問過_不再挑(string result)
    {
        var day = Today.AddDays(-2);
        var plan = Plan(Now, On(day, 7), attempts: new() { [(7, day)] = Attempt(7, day, result, settled: true) });
        Assert.Empty(plan.Items);
        Assert.Equal(0, plan.TotalGaps);
    }

    [Fact]
    public void 今天問過未結算_當天不挑()
    {
        var plan = Plan(Now, On(Today, 7), attempts: new() { [(7, Today)] = Attempt(7, Today, PrtgFillAttemptResults.StillShort, settled: false) });
        Assert.Empty(plan.Items);
    }

    [Fact]
    public void 昨天問過未結算_現在全日結算且仍是缺口_挑一次()
    {
        var yesterday = Today.AddDays(-1);
        var plan = Plan(Now, On(yesterday, 7), usable: new() { [(7, yesterday)] = 3 },
            attempts: new() { [(7, yesterday)] = Attempt(7, yesterday, PrtgFillAttemptResults.StillShort, settled: false) });
        Assert.Equal([new PrtgValueGapItem(7, yesterday)], plan.Items);
    }

    [Fact]
    public void 昨天問過未結算_隔天已補到20小時_不挑()
    {
        var yesterday = Today.AddDays(-1);
        var plan = Plan(Now, On(yesterday, 7), usable: new() { [(7, yesterday)] = PrtgValueGap.SettledFillTargetHours },
            attempts: new() { [(7, yesterday)] = Attempt(7, yesterday, PrtgFillAttemptResults.StillShort, settled: false) });
        Assert.Empty(plan.Items);
    }

    [Fact]
    public void 昨天問過未結算_但現在還沒全日結算_不挑()
    {
        // 00:30：昨天 23:00～24:00 那小時還沒滿 1 小時
        var now = new DateTime(2026, 12, 1, 0, 30, 0);
        var yesterday = now.Date.AddDays(-1);
        var plan = Plan(now, On(yesterday, 7),
            attempts: new() { [(7, yesterday)] = Attempt(7, yesterday, PrtgFillAttemptResults.StillShort, settled: false) });
        Assert.Empty(plan.Items);
    }

    // ── 停止回報 ─────────────────────────────────────────

    private static Dictionary<(long, DateTime), PrtgValueFillAttempt> Streak(long sensor, params int[] afters)
    {
        var attempts = new Dictionary<(long, DateTime), PrtgValueFillAttempt>();
        for (var i = 0; i < afters.Length; i++)
        {
            var day = Today.AddDays(-1 - i);
            attempts[(sensor, day)] = Attempt(sensor, day, PrtgFillAttemptResults.StillShort, settled: true, after: afters[i]);
        }
        return attempts;
    }

    [Fact]
    public void 停止回報_連續3筆補抓後0_第4天全空不挑_計數1()
    {
        var day4 = Today.AddDays(-4);
        var plan = Plan(Now, On(day4, 7), attempts: Streak(7, 0, 0, 0));
        Assert.Empty(plan.Items);
        Assert.Equal(0, plan.TotalGaps);
        Assert.Equal(1, plan.StoppedSensors);
    }

    [Fact]
    public void 停止回報_同一顆第4天有1個可用小時_照挑()
    {
        var day4 = Today.AddDays(-4);
        var plan = Plan(Now, On(day4, 7), usable: new() { [(7, day4)] = 1 }, attempts: Streak(7, 0, 0, 0));
        Assert.Single(plan.Items);
        Assert.Equal(0, plan.StoppedSensors);
    }

    [Fact]
    public void 停止回報_只有2筆_照挑()
    {
        var day3 = Today.AddDays(-3);
        var plan = Plan(Now, On(day3, 7), attempts: Streak(7, 0, 0));
        Assert.Single(plan.Items);
        Assert.Equal(0, plan.StoppedSensors);
    }

    [Fact]
    public void 停止回報_3筆中有一筆補抓後大於0_照挑()
    {
        var day4 = Today.AddDays(-4);
        var plan = Plan(Now, On(day4, 7), attempts: Streak(7, 0, 1, 0));
        Assert.Single(plan.Items);
        Assert.Equal(0, plan.StoppedSensors);
    }

    [Fact]
    public void 停止回報_計數是sensor數_不是日數()
    {
        var targets = new Dictionary<DateTime, long[]> { [Today.AddDays(-4)] = [7], [Today.AddDays(-5)] = [7] };
        var plan = Plan(Now, targets, attempts: Streak(7, 0, 0, 0));
        Assert.Equal(1, plan.StoppedSensors);
        Assert.Empty(plan.Items);
    }

    // ── 第 85 輪 C3：日結算後補齊 ─────────────────────────────

    [Fact]
    public void C3_2_未結算時問過_結算後可用15小時_再問一次_再問後仍不足即終局()
    {
        var yesterday = Today.AddDays(-1);
        var first = Plan(Now, On(yesterday, 7), usable: new() { [(7, yesterday)] = 15 },
            attempts: new() { [(7, yesterday)] = Attempt(7, yesterday, PrtgFillAttemptResults.StillShort, settled: false) });
        Assert.Equal([new PrtgValueGapItem(7, yesterday)], first.Items);
        var second = Plan(Now, On(yesterday, 7), usable: new() { [(7, yesterday)] = 15 },
            attempts: new() { [(7, yesterday)] = Attempt(7, yesterday, PrtgFillAttemptResults.StillShort, settled: true) });
        Assert.Empty(second.Items);
    }

    [Fact]
    public void C3_3_結算後問過_不再問()
    {
        var day = Today.AddDays(-3);
        var plan = Plan(Now, On(day, 7), usable: new() { [(7, day)] = 14 },
            attempts: new() { [(7, day)] = Attempt(7, day, PrtgFillAttemptResults.Filled, settled: true) });
        Assert.Empty(plan.Items);
        Assert.Equal(0, plan.TotalGaps);
    }

    [Fact]
    public void C3_6_快照正常_當日24個可用小時_零請求()
    {
        var days = Enumerable.Range(1, 5).Select(i => Today.AddDays(-i)).ToList();
        var usable = days.ToDictionary(d => (7L, d), _ => 24);
        var plan = Plan(Now, days.ToDictionary(d => d, _ => new long[] { 7 }), usable);
        Assert.Empty(plan.Items);
        Assert.Equal(0, plan.TotalGaps);
    }

    [Fact]
    public void C3_7_兩千個sensor日同時成為缺口_每輪計畫數不超過上限()
    {
        var day = Today.AddDays(-2);
        var sensors = Enumerable.Range(1, 2000).Select(i => (long)i).ToArray();
        var usable = sensors.ToDictionary(s => (s, day), _ => 15);
        var plan = Plan(Now, On(day, sensors), usable);
        Assert.Equal(2000, plan.TotalGaps);
        Assert.Equal(PrtgValueGap.DefaultPlanLimit, plan.Items.Count);
    }
}
