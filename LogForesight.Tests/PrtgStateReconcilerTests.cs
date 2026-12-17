using LogForesight.Core.Models;
using LogForesight.Core.Persistence.Sql;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace LogForesight.Tests;

/// <summary>依 PRTG 現況對帳（第 85 輪 A2，docs/PRTG-SPEC.md §9）。</summary>
public class PrtgStateReconcilerTests : IDisposable
{
    private static readonly DateTime Synced = new(2026, 12, 15, 2, 0, 0);
    private static readonly Dictionary<long, PrtgCoverageSpan> Coverage = new()
    {
        [10] = new(Synced.Date.AddDays(-5), Synced.AddMinutes(5))
    };
    private readonly EfSqliteFixture _fx = new();

    public void Dispose()
    {
        _fx.Dispose();
        GC.SuppressFinalize(this);
    }

    private static PrtgReconcileResult Run(string? mirror, PrtgLastState? last, bool paused = false, DateTime? synced = null,
        DateTime? freshSince = null)
    {
        var sensor = new PrtgMirrorSensorState(1, 10, mirror, paused, synced ?? Synced);
        var lastStates = last == null ? new Dictionary<long, PrtgLastState>() : new() { [1] = last };
        return PrtgStateReconciler.Reconcile(new[] { sensor }, lastStates, Coverage, freshSince ?? Synced.AddMinutes(-1), Synced);
    }

    private static PrtgLastState Last(string status, DateTime? at = null) => new(1, at ?? Synced.AddDays(-1), status, PrtgDataQuality.Ok);

    [Fact]
    public void A2_1_鏡像Warning_時間軸無列_寫一筆觀測列()
    {
        var row = Assert.Single(Run("Warning", null).Rows);
        Assert.Equal(Synced, row.ChangedAt);
        Assert.Equal(PrtgDataQuality.Observed, row.Quality);
        Assert.Equal(PrtgStateReconciler.ObservedMessage, row.Message);
        Assert.Equal("Warning", row.Status);
    }

    [Fact]
    public void A2_2_鏡像Down_最後一筆Up寫_已是Down含確認不寫()
    {
        Assert.Single(Run("Down", Last("Up")).Rows);
        Assert.Empty(Run("Down", Last("Down")).Rows);
        Assert.Empty(Run("Down (Acknowledged)", Last("Down")).Rows);
    }

    [Fact]
    public void A2_3_鏡像Up_最後一筆Down寫結束列_無列不寫()
    {
        var result = Run("Up", Last("Down"));
        Assert.Equal("Up", Assert.Single(result.Rows).Status);
        Assert.Equal(1, result.Cleared);
        Assert.Empty(Run("Up", null).Rows);
    }

    [Fact]
    public void A2_4_最後一筆早於涵蓋起點_視同無列()
    {
        Assert.Single(Run("Warning", Last("Warning", Coverage[10].From.AddSeconds(-1))).Rows);
        Assert.Empty(Run("Warning", Last("Warning", Coverage[10].From)).Rows);
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(0, false)]
    [InlineData(1, false)]
    public void A2_5_最後一筆不早於鏡像同步時間_不對帳(int offsetSeconds, bool writes)
    {
        Assert.Equal(writes, Run("Down", Last("Up", Synced.AddSeconds(offsetSeconds))).Rows.Count == 1);
    }

    [Fact]
    public void A2_6_暫停的sensor_最後一筆Down_寫結束列()
    {
        var row = Assert.Single(Run("Down", Last("Down"), paused: true).Rows);
        Assert.Equal(PrtgSensorStatuses.Paused, row.Status);
    }

    [Fact]
    public void A2_7_鏡像不是本趟刷新_不處理()
    {
        Assert.Empty(Run("Warning", null, freshSince: Synced.AddMinutes(1)).Rows);
    }

    [Fact]
    public void 裝置沒有涵蓋紀錄_不處理()
    {
        var sensor = new PrtgMirrorSensorState(1, 99, "Down", false, Synced);
        Assert.Empty(PrtgStateReconciler.Reconcile(new[] { sensor }, new Dictionary<long, PrtgLastState>(), Coverage, Synced, Synced).Rows);
    }

    [Fact]
    public void A2_9_觀測列不改變最後狀態變更時間()
    {
        var store = new EfPrtgStore(_fx.NewContext);
        var ok = new DateTime(2026, 12, 10, 8, 0, 0);
        store.AppendStateChanges(new[] { new PrtgStateChangeRow { SensorObjid = 1, ChangedAt = ok, Status = "Down", Quality = PrtgDataQuality.Ok, CreatedAt = ok } });
        var before = (store.GetMirrorSummary().LastStateChangeAt, store.GetStateChangeCoverageSummary(ok.AddDays(-1), ok.AddDays(10)).LatestChangedAt);
        store.AppendStateChanges(new[] { new PrtgStateChangeRow { SensorObjid = 1, ChangedAt = ok.AddDays(2), Status = "Up", Quality = PrtgDataQuality.Observed, CreatedAt = ok } });
        var after = (store.GetMirrorSummary().LastStateChangeAt, store.GetStateChangeCoverageSummary(ok.AddDays(-1), ok.AddDays(10)).LatestChangedAt);
        Assert.Equal(before, after);
        Assert.Equal(ok, after.Item1);
    }

    [Fact]
    public void 最後一筆查詢_取每顆sensor最新一筆_兩後端翻譯得出來()
    {
        var store = new EfPrtgStore(_fx.NewContext);
        var t = new DateTime(2026, 12, 10, 8, 0, 0);
        store.AppendStateChanges(new[]
        {
            new PrtgStateChangeRow { SensorObjid = 1, ChangedAt = t, Status = "Down", Quality = PrtgDataQuality.Ok, CreatedAt = t },
            new PrtgStateChangeRow { SensorObjid = 1, ChangedAt = t.AddHours(1), Status = "Up", Quality = PrtgDataQuality.Ok, CreatedAt = t },
            new PrtgStateChangeRow { SensorObjid = 2, ChangedAt = t.AddHours(2), Status = "Warning", Quality = PrtgDataQuality.Observed, CreatedAt = t },
        });
        var last = store.GetLastStateChanges(new long[] { 1, 2, 3 }, t, t.AddDays(1));
        Assert.Equal("Up", last[1].Status);
        Assert.Equal(PrtgDataQuality.Observed, last[2].Quality);
        Assert.False(last.ContainsKey(3));
        Assert.Empty(store.GetLastStateChanges(new long[] { 1 }, t.AddHours(2), t.AddDays(1)));

        foreach (var options in new[]
                 {
                     new DbContextOptionsBuilder<LfDbContext>().UseSqlServer("Server=.;Database=LfTranslateOnly;Trusted_Connection=True;").Options,
                     new DbContextOptionsBuilder<LfDbContext>().UseSqlite("Data Source=:memory:").Options
                 })
        {
            using var ctx = new LfDbContext(options);
            var sql = EfPrtgStore.LastStateChangesQuery(ctx, new List<long> { 1, 2 }, t, t.AddDays(1)).ToQueryString();
            Assert.Contains("sensor_objid", sql, StringComparison.OrdinalIgnoreCase);
        }
    }
}
