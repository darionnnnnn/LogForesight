using LogForesight.Core.Persistence;
using LogForesight.Core.Persistence.Sql;
using Xunit;

namespace LogForesight.Tests;

/// <summary>狀態時間軸涵蓋區間（第 85 輪 A1，docs/PRTG-SPEC.md §3）：接續、合併、過期、可信。</summary>
public class PrtgStateCoverageTests : IDisposable
{
    private static readonly DateTime Today = new(2026, 12, 15);
    private readonly EfSqliteFixture _fx = new();

    public void Dispose()
    {
        _fx.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void A1_1_沒有紀錄_以本次區間建立()
    {
        var fetched = PrtgStateCoverage.Fetched(Today.AddDays(-2), Today, Today.AddHours(3), Today);
        Assert.Equal(Today.AddDays(-2), fetched.From);
        Assert.Equal(Today.AddHours(3), fetched.Through);
        var merged = PrtgStateCoverage.Merge(null, fetched, out var reset);
        Assert.False(reset);
        Assert.Equal(fetched.From, merged.From);
        Assert.Equal(fetched.Through, merged.Through);
    }

    [Fact]
    public void A1_1_取到過去日_訖為隔天零時()
    {
        var fetched = PrtgStateCoverage.Fetched(Today.AddDays(-10), Today.AddDays(-5), Today.AddHours(3), Today);
        Assert.Equal(Today.AddDays(-4), fetched.Through);
    }

    [Fact]
    public void A1_2_上次取到3天前_起點接續到前一天()
    {
        var existing = new PrtgCoverageSpan(Today.AddDays(-20), Today.AddDays(-3).AddHours(2));
        Assert.Equal(Today.AddDays(-4), PrtgStateCoverage.ResumeFrom(Today.AddDays(-2), Today, existing, Today));
    }

    [Fact]
    public void A1_2_起點本來就較早_不往後移()
    {
        var existing = new PrtgCoverageSpan(Today.AddDays(-20), Today.AddHours(-1));
        Assert.Equal(Today.AddDays(-9), PrtgStateCoverage.ResumeFrom(Today.AddDays(-9), Today, existing, Today));
    }

    [Theory]
    [InlineData(30, true)]
    [InlineData(31, false)]
    public void A1_3_停跑30天接續_31天不追(int daysAgo, bool resumes)
    {
        var existing = new PrtgCoverageSpan(Today.AddDays(-60), Today.AddDays(-daysAgo).AddHours(2));
        var from = PrtgStateCoverage.ResumeFrom(Today.AddDays(-2), Today, existing, Today);
        Assert.Equal(resumes ? Today.AddDays(-daysAgo - 1) : Today.AddDays(-2), from);
    }

    [Fact]
    public void A1_3_不追時合併為中斷重設()
    {
        var existing = new PrtgCoverageSpan(Today.AddDays(-60), Today.AddDays(-31));
        var merged = PrtgStateCoverage.Merge(existing, new PrtgCoverageSpan(Today.AddDays(-2), Today.AddHours(1)), out var reset);
        Assert.True(reset);
        Assert.Equal(Today.AddDays(-2), merged.From);
    }

    [Fact]
    public void A1_5_取到過去日不接續()
    {
        var existing = new PrtgCoverageSpan(Today.AddDays(-5), Today.AddHours(1));
        Assert.Equal(Today.AddDays(-40), PrtgStateCoverage.ResumeFrom(Today.AddDays(-40), Today.AddDays(-20), existing, Today));
    }

    [Fact]
    public void A1_5_回填相接_聯集_較早且不相接_既有不動()
    {
        var existing = new PrtgCoverageSpan(Today.AddDays(-5), Today.AddHours(1));
        var adjacent = PrtgStateCoverage.Merge(existing, new PrtgCoverageSpan(Today.AddDays(-12), Today.AddDays(-5)), out var r1);
        Assert.False(r1);
        Assert.Equal(Today.AddDays(-12), adjacent.From);
        Assert.Equal(Today.AddHours(1), adjacent.Through);

        var gap = PrtgStateCoverage.Merge(existing, new PrtgCoverageSpan(Today.AddDays(-12), Today.AddDays(-6)), out var r2);
        Assert.False(r2);
        Assert.Equal(Today.AddDays(-5), gap.From);
        Assert.Equal(Today.AddHours(1), gap.Through);
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    public void A3_4_列早於From一秒不可信_等於From可信(int offsetSeconds, bool trusted)
    {
        var span = new PrtgCoverageSpan(Today.AddDays(-5), Today.AddHours(1));
        Assert.Equal(trusted, PrtgStateCoverage.IsTrusted(span, span.From.AddSeconds(offsetSeconds), Today));
    }

    [Fact]
    public void A3_5_涵蓋沒延伸到評估日結束_不可信()
    {
        var span = new PrtgCoverageSpan(Today.AddDays(-5), Today.AddDays(-2).AddHours(23));
        Assert.False(PrtgStateCoverage.IsTrusted(span, Today.AddDays(-4), Today.AddDays(-1)));
        Assert.True(PrtgStateCoverage.IsTrusted(span, Today.AddDays(-4), Today.AddDays(-2)));
        Assert.False(PrtgStateCoverage.IsTrusted(null, Today.AddDays(-4), Today.AddDays(-2)));
    }

    [Fact]
    public void A1_7_寫回時丟掉30天沒更新的紀錄_29天保留()
    {
        var store = new PrtgStateCoverageStore(new EfJsonBlobStore(_fx.NewContext, PrtgStateCoverageStore.BlobKey));
        var now = Today.AddHours(2);
        store.Apply(new Dictionary<long, PrtgCoverageSpan>
        {
            [1] = new(Today.AddDays(-60), now.AddDays(-31)),
            [2] = new(Today.AddDays(-60), now.AddDays(-29)),
        }, now.AddDays(-40));
        store.Apply(new Dictionary<long, PrtgCoverageSpan> { [3] = new(Today.AddDays(-1), now) }, now);
        var all = store.GetAll();
        Assert.False(all.ContainsKey(1));
        Assert.True(all.ContainsKey(2));
        Assert.True(all.ContainsKey(3));
    }

    [Fact]
    public void Apply_回傳中斷重設的裝置數()
    {
        var store = new PrtgStateCoverageStore(new EfJsonBlobStore(_fx.NewContext, PrtgStateCoverageStore.BlobKey));
        var now = Today.AddHours(2);
        store.Apply(new Dictionary<long, PrtgCoverageSpan>
        {
            [1] = new(Today.AddDays(-10), Today.AddDays(-8)),
            [2] = new(Today.AddDays(-3), Today.AddDays(-1)),
        }, now);
        var resets = store.Apply(new Dictionary<long, PrtgCoverageSpan>
        {
            [1] = new(Today.AddDays(-2), now),
            [2] = new(Today.AddDays(-2), now),
        }, now);
        Assert.Equal(1, resets);
    }
}
