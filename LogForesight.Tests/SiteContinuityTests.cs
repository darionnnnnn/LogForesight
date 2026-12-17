using LogForesight.Core.Persistence;
using LogForesight.Core.Persistence.Sql;
using LogForesight.Web.Services;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace LogForesight.Tests;

/// <summary>站台心跳與停機紀錄（第 85 輪 C1）。</summary>
public sealed class SiteContinuityTests : IDisposable
{
    private readonly EfSqliteFixture _fx = new();
    private static readonly DateTime T0 = new(2026, 12, 10, 8, 0, 0);
    private const string Tz = "Taipei Standard Time";

    public void Dispose() => _fx.Dispose();

    private sealed class MutableClock(DateTime localNow) : TimeProvider
    {
        public DateTime Now { get; set; } = localNow;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Local;
        public override DateTimeOffset GetUtcNow() =>
            new(TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(Now, DateTimeKind.Unspecified), TimeZoneInfo.Local));
    }

    private SiteContinuityStore Store() => new(new EfJsonBlobStore(_fx.NewContext, SiteContinuityStore.BlobKey));

    private static SiteContinuityState Beaten(DateTime at) =>
        new() { LastHeartbeatAt = at, MachineName = "SRV", TimeZoneId = Tz };

    [Fact]
    public void 事件分鐘數以UTC間隔計算_無條件捨去()
    {
        // 兩端時區標記不同時，本地時間相減會差一個位移；換成 UTC 才是實際間隔
        var utcFrom = new DateTime(2026, 12, 10, 1, 0, 0, DateTimeKind.Utc);
        var e = new SiteContinuityEvent { From = utcFrom, Through = utcFrom.AddSeconds(90 * 60 + 59).ToLocalTime() };
        Assert.Equal(90, SiteContinuity.Minutes(e));
        Assert.DoesNotContain("(e.Through - e.From)", File.ReadAllText(SourcePath("LogForesight.Web", "Services", "RunExportService.cs")));
        Assert.DoesNotContain("(e.Through - e.From)", File.ReadAllText(SourcePath("LogForesight.Web", "Models", "Dto", "HealthDtos.cs")));
        Assert.DoesNotContain("(e.Through - e.From)", File.ReadAllText(SourcePath("LogForesight.Web", "Services", "SiteContinuityHostedService.cs")));
    }

    private static string SourcePath(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        return Path.Combine(new[] { dir!.FullName }.Concat(parts).ToArray());
    }

    [Theory]
    [InlineData(15, false)]
    [InlineData(16, true)]
    public void C1_1_距上次心跳超過15分鐘記一筆停機_起訖正確(int gapMinutes, bool expected)
    {
        var state = Beaten(T0);
        var now = T0.AddMinutes(gapMinutes);
        var added = SiteContinuity.Beat(state, now, "SRV", Tz);
        Assert.Equal(expected, added.Count == 1);
        if (expected)
        {
            Assert.Equal(SiteContinuityEvent.KindDowntime, added[0].Kind);
            Assert.Equal(T0, added[0].From);
            Assert.Equal(now, added[0].Through);
        }
        Assert.Equal(now, state.LastHeartbeatAt);
    }

    [Fact]
    public void C1_2_第一次啟用沒有心跳_不記停機()
    {
        var state = new SiteContinuityState();
        Assert.Empty(SiteContinuity.Beat(state, T0, "SRV", Tz));
        Assert.Empty(state.Events);
        Assert.Equal(T0, state.LastHeartbeatAt);
    }

    [Fact]
    public void C1_3_C1_4_正常關機後2小時重啟與主機睡眠3小時_各記一筆停機()
    {
        var store = Store();
        var clock = new MutableClock(T0);
        var first = new SiteContinuityHostedService(store, clock, () => "SRV", () => Tz);
        first.Beat();
        clock.Now = T0.AddMinutes(5);
        first.Beat();   // 關機時寫的最後一次
        clock.Now = T0.AddMinutes(125);
        var second = new SiteContinuityHostedService(store, clock, () => "SRV", () => Tz);
        second.Beat();
        // 同一個行程，兩次心跳相隔 3 小時（主機睡眠）
        clock.Now = clock.Now.AddHours(3);
        second.Beat();

        var downtimes = store.GetState().Events.Where(e => e.Kind == SiteContinuityEvent.KindDowntime).ToList();
        Assert.Equal(new[] { 120, 180 }, downtimes.Select(e => (int)(e.Through - e.From).TotalMinutes));
    }

    [Fact]
    public void C1_5_主機名稱與時區識別碼改變各記一筆_同時區不記()
    {
        var state = Beaten(T0);
        var added = SiteContinuity.Beat(state, T0.AddMinutes(5), "SRV2", "UTC");
        Assert.Equal(2, added.Count);
        Assert.All(added, e => Assert.Equal(SiteContinuityEvent.KindEnvironment, e.Kind));
        Assert.Contains(added, e => e.Detail!.Contains("SRV → SRV2"));
        Assert.Contains(added, e => e.Detail!.Contains($"{Tz} → UTC"));
        // 只比對識別碼：同一識別碼在日光節約切換時位移會變，但識別碼不變，不記
        Assert.Empty(SiteContinuity.Beat(state, T0.AddMinutes(10), "srv2", "UTC"));
    }

    [Fact]
    public void C1_5_資料庫搬到另一台主機_空窗併進環境變更不記停機_同一台的空窗照記()
    {
        var state = Beaten(T0);
        var moved = SiteContinuity.Beat(state, T0.AddDays(3), "SRV-NEW", Tz);
        var e = Assert.Single(moved);
        Assert.Equal(SiteContinuityEvent.KindEnvironment, e.Kind);
        Assert.Contains("SRV → SRV-NEW", e.Detail);
        Assert.Contains($"前一台最後心跳 {T0:yyyy-MM-dd HH:mm}", e.Detail);
        Assert.Equal(0, SiteContinuity.DowntimeMinutes(state.Events, T0.AddDays(3), TimeSpan.FromDays(7)));

        // 對照：同一台主機停 3 天照記停機
        var same = Beaten(T0);
        Assert.Equal(SiteContinuityEvent.KindDowntime, Assert.Single(SiteContinuity.Beat(same, T0.AddDays(3), "SRV", Tz)).Kind);
    }

    [Fact]
    public void C1_5_同一時區的Windows與IANA識別碼視為相同_不記環境變更()
    {
        Assert.True(SiteContinuity.SameTimeZone("Taipei Standard Time", "Asia/Taipei"));
        Assert.False(SiteContinuity.SameTimeZone("Taipei Standard Time", "Tokyo Standard Time"));
        var state = Beaten(T0);
        Assert.Empty(SiteContinuity.Beat(state, T0.AddMinutes(5), "SRV", "Asia/Taipei"));
    }

    [Fact]
    public void C1_6_超過30天或200筆丟最舊的()
    {
        var state = Beaten(T0);
        state.Events.Add(new SiteContinuityEvent { From = T0.AddDays(-31).AddHours(-1), Through = T0.AddDays(-31) });
        for (var i = 0; i < 210; i++)
            state.Events.Add(new SiteContinuityEvent { From = T0.AddMinutes(-1000 + i), Through = T0.AddMinutes(-999 + i) });
        SiteContinuity.Prune(state, T0);
        Assert.Equal(SiteContinuity.MaxEvents, state.Events.Count);
        Assert.Equal(T0.AddMinutes(-999 + 10), state.Events[0].Through);
        Assert.Equal(T0.AddMinutes(-999 + 209), state.Events[^1].Through);
    }

    [Theory]
    [InlineData(29, false)]
    [InlineData(30, true)]
    public void C1_7_近24小時停機合計達30分進健康原因(int minutes, bool expected)
    {
        var now = T0;
        var events = new List<SiteContinuityEvent>
        {
            new() { From = now.AddHours(-2), Through = now.AddHours(-2).AddMinutes(minutes) },
            new() { From = now.AddHours(-26), Through = now.AddHours(-25) },   // 24 小時窗外
            new() { Kind = SiteContinuityEvent.KindEnvironment, From = now.AddHours(-1), Through = now.AddHours(-1) }
        };
        var total = SiteContinuity.DowntimeMinutes(events, now, SiteContinuity.AlertWindow);
        Assert.Equal(minutes, total);
        var reasons = HealthAttention.Evaluate(new HealthAttentionInput { SiteDowntimeMinutes24h = total }, now);
        Assert.Equal(expected, reasons.Any(r => r.Key == HealthAttentionKeys.SiteDowntime));
    }

    [Fact]
    public void C1_7_跨越24小時窗起點的停機只算窗內的部分()
    {
        var events = new List<SiteContinuityEvent> { new() { From = T0.AddHours(-25), Through = T0.AddHours(-23) } };
        Assert.Equal(60, SiteContinuity.DowntimeMinutes(events, T0, SiteContinuity.AlertWindow));
    }

    [Fact]
    public void C1_8_警示文字含停機時長_自動補齊與常駐設定指引()
    {
        var text = HealthAttention.Evaluate(new HealthAttentionInput { SiteDowntimeMinutes24h = 95 }, T0)
            .Single(r => r.Key == HealthAttentionKeys.SiteDowntime).Text;
        Assert.Contains("95 分鐘", text);
        Assert.Contains("自動補齊", text);
        Assert.Contains("AlwaysRunning", text);
    }

    [Fact]
    public void C1_9_心跳寫入擲例外_服務不中止_下一輪照常寫()
    {
        var broken = new SiteContinuityStore(new EfJsonBlobStore(() => throw new InvalidOperationException("內部細節"), SiteContinuityStore.BlobKey));
        var service = new SiteContinuityHostedService(broken, new MutableClock(T0), () => "SRV", () => Tz);
        service.Beat();   // 不擲出

        var store = Store();
        var ok = new SiteContinuityHostedService(store, new MutableClock(T0), () => "SRV", () => Tz);
        ok.Beat();
        Assert.Equal(T0, store.GetState().LastHeartbeatAt);
    }

    [Fact]
    public void 兩個行程重疊回收_較舊的心跳不把時間拉回_不產生停機()
    {
        var state = Beaten(T0.AddMinutes(4));
        Assert.Empty(SiteContinuity.Beat(state, T0.AddMinutes(2), "SRV", Tz));
        Assert.Equal(T0.AddMinutes(4), state.LastHeartbeatAt);
    }

    private static FakeTimeProvider FakeLocal(DateTime localNow)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(
            TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(localNow, DateTimeKind.Unspecified), TimeZoneInfo.Local), TimeSpan.Zero));
        clock.SetLocalTimeZone(TimeZoneInfo.Local);
        return clock;
    }

    private static async Task<bool> Eventually(Func<bool> condition)
    {
        for (var i = 0; i < 200; i++)
        {
            if (condition()) return true;
            await Task.Delay(10);
        }
        return condition();
    }

    [Fact]
    public async Task C1_3_正常關機經StopAsync寫最後一次心跳()
    {
        var store = Store();
        var clock = FakeLocal(T0);
        var service = new SiteContinuityHostedService(store, clock, () => "SRV", () => Tz);
        await service.StartAsync(CancellationToken.None);
        // ExecuteAsync 在背景執行（.NET 10 BackgroundService），等第一次心跳落地
        Assert.True(await Eventually(() => store.GetState().LastHeartbeatAt == T0), "啟動後沒有寫心跳");

        clock.Advance(TimeSpan.FromMinutes(3));               // 未到下一輪
        await service.StopAsync(CancellationToken.None);
        Assert.Equal(T0.AddMinutes(3), store.GetState().LastHeartbeatAt);
    }

    [Fact]
    public async Task C1_9_心跳寫入擲例外後常駐迴圈繼續_下一輪照常寫()
    {
        var calls = 0;
        var store = new SiteContinuityStore(new EfJsonBlobStore(
            () => Interlocked.Increment(ref calls) == 1 ? throw new InvalidOperationException("內部細節") : _fx.NewContext(),
            SiteContinuityStore.BlobKey));
        var clock = FakeLocal(T0);
        var service = new SiteContinuityHostedService(store, clock, () => "SRV", () => Tz);
        await service.StartAsync(CancellationToken.None);    // 第一輪寫入失敗，只記錄
        Assert.True(await Eventually(() => Volatile.Read(ref calls) >= 1), "第一輪沒有嘗試寫入");
        Assert.Null(Store().GetState().LastHeartbeatAt);

        // 迴圈的等待以注入時鐘計時；等待登記的時點在背景，逐輪推進一個間隔直到下一輪寫入
        DateTime? written = null;
        for (var i = 0; i < 100 && written == null; i++)
        {
            clock.Advance(SiteContinuity.HeartbeatInterval);
            await Task.Delay(20);
            written = Store().GetState().LastHeartbeatAt;
        }
        Assert.NotNull(written);
        Assert.True(written >= T0.Add(SiteContinuity.HeartbeatInterval), "下一輪寫入的時間應晚於第一輪");
        await service.StopAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData("LogForesight.Core/Service/SiteContinuity.cs")]
    [InlineData("LogForesight.Core/Persistence/SiteContinuityStore.cs")]
    [InlineData("LogForesight.Web/Services/SiteContinuityHostedService.cs")]
    public void C1_12_站台連續性的時間一律取自注入時鐘(string relativePath)
    {
        // 判準與交辦路徑的時鐘守門同一份（HandoffClockGuardTests.DirectClockLines）
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        var source = File.ReadAllText(Path.Combine(dir!.FullName, relativePath));
        Assert.Empty(HandoffClockGuardTests.DirectClockLines(source));
    }
}
