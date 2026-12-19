using LogForesight.Core.Persistence;
using LogForesight.Core.Persistence.Sql;
using Xunit;

namespace LogForesight.Tests;

/// <summary>PRTG 擷取新鮮度紀錄：連續取得 0 筆的累計與可疑判定</summary>
public class PrtgFreshnessTests : IDisposable
{
    private readonly EfSqliteFixture _fx = new();

    public void Dispose()
    {
        _fx.Dispose();
        GC.SuppressFinalize(this);
    }

    private PrtgFreshnessStore CreateStore() => new(new EfJsonBlobStore(_fx.NewContext, PrtgFreshnessStore.BlobKey));

    [Fact]
    public void 曾有資料後連續三次取得0筆_判定可疑()
    {
        var store = CreateStore();
        store.Record(PrtgFreshnessStore.Sensors, 5);
        store.Record(PrtgFreshnessStore.Sensors, 0);
        store.Record(PrtgFreshnessStore.Sensors, 0);
        store.Record(PrtgFreshnessStore.Sensors, 0);

        var entry = store.GetAll()[PrtgFreshnessStore.Sensors];
        Assert.Equal(3, entry.ZeroStreak);
        Assert.Equal(0, entry.LastCount);
        Assert.True(entry.EverNonZero);
        Assert.True(PrtgFreshnessStore.IsSuspicious(PrtgFreshnessStore.Sensors, entry));
    }

    [Fact]
    public void 連續兩次取得0筆_尚不可疑()
    {
        var store = CreateStore();
        store.Record(PrtgFreshnessStore.Sensors, 5);
        store.Record(PrtgFreshnessStore.Sensors, 0);
        store.Record(PrtgFreshnessStore.Sensors, 0);

        Assert.False(PrtgFreshnessStore.IsSuspicious(PrtgFreshnessStore.Sensors, store.GetAll()[PrtgFreshnessStore.Sensors]));
    }

    [Fact]
    public void 從未取得非0筆的類別_記0筆五次仍不可疑()
    {
        var store = CreateStore();
        for (var i = 0; i < 5; i++) store.Record(PrtgFreshnessStore.Values, 0);

        var entry = store.GetAll()[PrtgFreshnessStore.Values];
        Assert.Equal(5, entry.ZeroStreak);
        Assert.False(entry.EverNonZero);
        Assert.False(PrtgFreshnessStore.IsSuspicious(PrtgFreshnessStore.Values, entry));
    }

    [Fact]
    public void 取得非0筆一次_連續0筆歸零()
    {
        var store = CreateStore();
        store.Record(PrtgFreshnessStore.Devices, 3);
        for (var i = 0; i < 4; i++) store.Record(PrtgFreshnessStore.Devices, 0);
        Assert.True(PrtgFreshnessStore.IsSuspicious(PrtgFreshnessStore.Devices, store.GetAll()[PrtgFreshnessStore.Devices]));

        store.Record(PrtgFreshnessStore.Devices, 7);

        var entry = store.GetAll()[PrtgFreshnessStore.Devices];
        Assert.Equal(0, entry.ZeroStreak);
        Assert.Equal(7, entry.LastCount);
        Assert.False(PrtgFreshnessStore.IsSuspicious(PrtgFreshnessStore.Devices, entry));
    }

    [Fact]
    public void 各類別獨立累計()
    {
        var store = CreateStore();
        store.Record(PrtgFreshnessStore.Devices, 10);
        store.Record(PrtgFreshnessStore.Snapshot, 0);

        var all = store.GetAll();
        Assert.Equal(2, all.Count);
        Assert.Equal(0, all[PrtgFreshnessStore.Devices].ZeroStreak);
        Assert.Equal(1, all[PrtgFreshnessStore.Snapshot].ZeroStreak);
    }

    // ---- 第 86 輪 C1：狀態變更不參與「連續 0 筆」的可疑判定 ----

    [Fact]
    public void C1_1_狀態變更曾有資料後連續5次0筆_不可疑_筆數照記()
    {
        var store = CreateStore();
        store.Record(PrtgFreshnessStore.StateChanges, 12);
        for (var i = 0; i < 5; i++) store.Record(PrtgFreshnessStore.StateChanges, 0);

        var entry = store.GetAll()[PrtgFreshnessStore.StateChanges];
        Assert.Equal(5, entry.ZeroStreak);
        Assert.True(entry.EverNonZero);
        Assert.False(PrtgFreshnessStore.IsSuspicious(PrtgFreshnessStore.StateChanges, entry));
    }

    [Theory]
    [InlineData(PrtgFreshnessStore.Devices)]
    [InlineData(PrtgFreshnessStore.Sensors)]
    [InlineData(PrtgFreshnessStore.Snapshot)]
    [InlineData(PrtgFreshnessStore.Values)]
    public void C1_2_其他類別同樣條件仍可疑(string category)
    {
        var store = CreateStore();
        store.Record(category, 12);
        for (var i = 0; i < 5; i++) store.Record(category, 0);
        Assert.True(PrtgFreshnessStore.IsSuspicious(category, store.GetAll()[category]));
    }

    [Fact]
    public void C1_3_維護頁與健康告示讀的明細_狀態變更不可疑但連續次數照實()
    {
        // 照測試主機 blob 的形狀：狀態變更連續 4 次 0 筆、感測器正常
        var store = CreateStore();
        store.Record(PrtgFreshnessStore.Sensors, 300);
        store.Record(PrtgFreshnessStore.StateChanges, 8);
        for (var i = 0; i < 4; i++) store.Record(PrtgFreshnessStore.StateChanges, 0);

        var rows = LogForesight.Web.Models.Dto.PrtgFreshnessDto.FromStore(store);

        var state = Assert.Single(rows, r => r.Category == PrtgFreshnessStore.StateChanges);
        Assert.False(state.Suspicious);
        Assert.Equal(4, state.ZeroStreak);
        // 健康告示只取 Suspicious 的列（HealthService 的 PrtgFreshnessSuspicious）
        Assert.DoesNotContain(rows, r => r.Suspicious);
    }
}
