using System.Globalization;
using System.Net;
using System.Text;
using LogForesight.Core;
using LogForesight.Core.Models;
using LogForesight.Core.Persistence.Sql;
using LogForesight.Core.Service;
using LogForesight.Tests.TestDoubles;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace LogForesight.Tests;

/// <summary>單次補抓：請求只有一個、寫入範圍、結果分類與紀錄、失敗不寫紀錄、例外不往外拋。</summary>
[Collection("NLogGlobalConfig")]
public sealed class PrtgValueGapFillTests : IDisposable
{
    private const long Sensor = 4001;

    // 15:00 → 已結算界線 14:00（今天 0～13 時已結算、14～23 時未結算共 10 小時）
    private static readonly DateTime Now = new(2026, 12, 1, 15, 0, 0);
    private static readonly DateTime Today = Now.Date;

    private readonly EfSqliteFixture _fixture = new();
    private FakeTimeProvider _clock;

    public PrtgValueGapFillTests()
    {
        _clock = new FakeTimeProvider(new DateTimeOffset(Now, TimeSpan.Zero));
        _clock.SetLocalTimeZone(TimeZoneInfo.Utc);
    }

    public void Dispose()
    {
        _fixture.Dispose();
        GC.SuppressFinalize(this);
    }

    private sealed class TestConsole : IRunConsole
    {
        public void WriteLine(string message = "") { }
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.OK);
        public List<string> Urls { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Urls) Urls.Add(request.RequestUri!.ToString());
            return Task.FromResult(Respond(request));
        }
    }

    private (PrtgValueGapFiller Filler, EfPrtgStore Store, StubHandler Handler) Build()
    {
        var handler = new StubHandler();
        var client = new PrtgClient("https://prtg.example.com", "token123", 30, true, handler, PrtgAuthModes.Token, "", "", "",
            new PrtgRequestBudget(new AcceleratedPrtgClock()));
        var store = new EfPrtgStore(_fixture.NewContext);
        var fetch = new PrtgFetchService(client, store,
            new PrtgFreshnessStore(new EfJsonBlobStore(_fixture.NewContext, PrtgFreshnessStore.BlobKey)),
            new TestConsole(), new Dictionary<string, string>());
        return (new PrtgValueGapFiller(fetch, store, _clock), store, handler);
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    /// <summary>historicdata 回應：每小時一列，datetime_raw 是該小時結束時刻的 UTC OLE 日期。</summary>
    private static string Historic(DateTime day, IEnumerable<(int Hour, double? Value)> hours)
    {
        var items = hours.Select(h =>
        {
            var endLocal = DateTime.SpecifyKind(day.Date.AddHours(h.Hour + 1), DateTimeKind.Local);
            var raw = endLocal.ToUniversalTime().ToOADate().ToString(CultureInfo.InvariantCulture);
            var value = h.Value is { } v ? $"\"value_raw\":{v.ToString(CultureInfo.InvariantCulture)}" : "\"value_\":\"\"";
            return $"{{\"datetime_raw\":{raw},{value},\"coverage_raw\":10000}}";
        });
        return "{\"histdata\":[" + string.Join(",", items) + "]}";
    }

    private static IEnumerable<(int, double?)> Hours(int from, int toInclusive, double? value = 1) =>
        Enumerable.Range(from, toInclusive - from + 1).Select(h => (h, value));

    private static void SeedValues(EfPrtgStore store, DateTime day, int from, int toInclusive, string quality, double? value = 5, double coverage = 100) =>
        store.UpsertValues(Enumerable.Range(from, toInclusive - from + 1).Select(h => new PrtgValueRow
        {
            SensorObjid = Sensor, PeriodStart = day.AddHours(h), AvgValue = value, Coverage = coverage, Quality = quality
        }).ToArray());

    private List<PrtgValueRow> Rows(DateTime day)
    {
        using var ctx = _fixture.NewContext();
        return ctx.PrtgValues.AsNoTracking().Where(v => v.SensorObjid == Sensor && v.PeriodStart >= day && v.PeriodStart < day.AddDays(1))
            .OrderBy(v => v.PeriodStart).ToList();
    }

    private PrtgValueFillAttempt? Attempt(DateTime day) =>
        new EfPrtgStore(_fixture.NewContext).GetFillAttempts([Sensor], day, day.AddDays(1)).GetValueOrDefault((Sensor, day));

    // ── 結果分類 ─────────────────────────────────────────

    [Fact]
    public async Task 今天補到已結算可用加未結算剛好12_記filled()
    {
        var (filler, _, handler) = Build();
        handler.Respond = _ => Json(Historic(Today, Hours(0, 1)));

        var result = await filler.FillAsync(Sensor, Today, CancellationToken.None);

        Assert.Equal(PrtgValueFillOutcome.Filled, result.Outcome);
        Assert.Equal(0, result.UsableBefore);
        Assert.Equal(2, result.UsableAfter);
        var attempt = Attempt(Today)!;
        Assert.Equal(PrtgFillAttemptResults.Filled, attempt.Result);
        Assert.False(attempt.DaySettled);
        Assert.Equal(0, attempt.UsableBefore);
        Assert.Equal(2, attempt.UsableAfter);
        Assert.Equal(Now, attempt.AskedAt);
    }

    [Fact]
    public async Task 今天補到差一個_記still_short()
    {
        var (filler, _, handler) = Build();
        handler.Respond = _ => Json(Historic(Today, Hours(0, 0)));

        var result = await filler.FillAsync(Sensor, Today, CancellationToken.None);

        Assert.Equal(PrtgValueFillOutcome.StillShort, result.Outcome);
        Assert.Equal(PrtgFillAttemptResults.StillShort, Attempt(Today)!.Result);
    }

    [Fact]
    public async Task 過去日補到20_記filled且DaySettled為true()
    {
        var (filler, _, handler) = Build();
        var day = Today.AddDays(-2);
        handler.Respond = _ => Json(Historic(day, Hours(0, PrtgValueGap.SettledFillTargetHours - 1)));

        var result = await filler.FillAsync(Sensor, day, CancellationToken.None);

        Assert.Equal(PrtgValueFillOutcome.Filled, result.Outcome);
        Assert.True(Attempt(day)!.DaySettled);
    }

    [Fact]
    public async Task 永久拒絕404_記rejected_補抓後等於補抓前()
    {
        var (filler, store, handler) = Build();
        SeedValues(store, Today, 0, 0, PrtgDataQuality.Ok);
        handler.Respond = _ => Json("{}", HttpStatusCode.NotFound);

        var result = await filler.FillAsync(Sensor, Today, CancellationToken.None);

        Assert.Equal(PrtgValueFillOutcome.Rejected, result.Outcome);
        var attempt = Attempt(Today)!;
        Assert.Equal(PrtgFillAttemptResults.Rejected, attempt.Result);
        Assert.Equal(1, attempt.UsableBefore);
        Assert.Equal(1, attempt.UsableAfter);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task 拒絕存取401與403_不寫紀錄且回傳拒絕存取(HttpStatusCode code)
    {
        var (filler, _, handler) = Build();
        handler.Respond = _ => Json("{}", code);

        var result = await filler.FillAsync(Sensor, Today, CancellationToken.None);

        Assert.Equal(PrtgValueFillOutcome.AccessDenied, result.Outcome);
        Assert.Null(Attempt(Today));
        Assert.Single(handler.Urls);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData((HttpStatusCode)429)]
    public async Task 可重試失敗_不寫紀錄_且只送出一個請求(HttpStatusCode code)
    {
        var (filler, _, handler) = Build();
        handler.Respond = _ => Json("{}", code);

        var result = await filler.FillAsync(Sensor, Today, CancellationToken.None);

        Assert.Equal(PrtgValueFillOutcome.Retryable, result.Outcome);
        Assert.Null(Attempt(Today));
        Assert.Single(handler.Urls); // 沒有呼叫內補抓
    }

    [Fact]
    public async Task HttpClient逾時_算可重試失敗_不寫紀錄()
    {
        var (filler, _, handler) = Build();
        handler.Respond = _ => throw new TaskCanceledException("timeout");

        var result = await filler.FillAsync(Sensor, Today, CancellationToken.None);

        Assert.Equal(PrtgValueFillOutcome.Retryable, result.Outcome);
        Assert.Null(Attempt(Today));
        Assert.Single(handler.Urls);
    }

    [Fact]
    public async Task 成功時也只送出一個請求_且是該日的historicdata()
    {
        var (filler, _, handler) = Build();
        handler.Respond = _ => Json(Historic(Today, Hours(0, 3)));

        await filler.FillAsync(Sensor, Today, CancellationToken.None);

        var url = Assert.Single(handler.Urls);
        Assert.Contains("historicdata.json", url);
        Assert.Contains($"id={Sensor}", url);
        Assert.Contains("sdate=2026-12-01-00-00-00", url);
        Assert.Contains("edate=2026-12-02-00-00-00", url);
    }

    [Fact]
    public async Task 取消照常往外拋()
    {
        var (filler, _, handler) = Build();
        using var cts = new CancellationTokenSource();
        handler.Respond = _ => { cts.Cancel(); throw new OperationCanceledException(cts.Token); };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => filler.FillAsync(Sensor, Today, cts.Token));
        Assert.Null(Attempt(Today));
    }

    [Fact]
    public async Task 寫入擲例外_回傳其他失敗_不往外拋_不寫紀錄()
    {
        var (filler, _, handler) = Build();
        handler.Respond = _ => Json(Historic(Today, Hours(0, 3)));
        using (var ctx = _fixture.NewContext())
        {
            ctx.Database.ExecuteSqlRaw(
                "CREATE TRIGGER fail_values BEFORE INSERT ON lf_prtg_values BEGIN SELECT RAISE(ABORT, 'boom'); END;");
        }

        var result = await filler.FillAsync(Sensor, Today, CancellationToken.None);

        Assert.Equal(PrtgValueFillOutcome.Failed, result.Outcome);
        Assert.Null(Attempt(Today));
    }

    [Fact]
    public async Task 回應不是合法JSON_回傳其他失敗_不寫紀錄()
    {
        var (filler, _, handler) = Build();
        handler.Respond = _ => Json("not json");

        var result = await filler.FillAsync(Sensor, Today, CancellationToken.None);

        Assert.Equal(PrtgValueFillOutcome.Failed, result.Outcome);
        Assert.Null(Attempt(Today));
    }

    // ── 寫入範圍與批次 A 接線 ─────────────────────────────

    [Fact]
    public async Task 進行中與未來的小時不寫入_既有該小時的sampled值不受影響()
    {
        var (filler, store, handler) = Build();
        SeedValues(store, Today, 14, 14, PrtgDataQuality.Sampled, value: 5);
        // 回應含已結算（0～2）、進行中（14、15）與未來（20、23）的小時；14 時的值與既有不同
        handler.Respond = _ => Json(Historic(Today, new (int, double?)[]
            { (0, 1), (1, 1), (2, 1), (14, 99), (15, 99), (20, 99), (23, 99) }));

        await filler.FillAsync(Sensor, Today, CancellationToken.None);

        var rows = Rows(Today);
        Assert.Equal([0, 1, 2, 14], rows.Select(r => r.PeriodStart.Hour).ToArray());
        var kept = rows.Single(r => r.PeriodStart.Hour == 14);
        Assert.Equal(5, kept.AvgValue);
        Assert.Equal(PrtgDataQuality.Sampled, kept.Quality);
    }

    [Fact]
    public async Task 剛好結算的小時寫入_15點時13時已結算()
    {
        var (filler, _, handler) = Build();
        handler.Respond = _ => Json(Historic(Today, Hours(13, 14)));

        await filler.FillAsync(Sensor, Today, CancellationToken.None);

        Assert.Equal([13], Rows(Today).Select(r => r.PeriodStart.Hour).ToArray());
    }

    [Fact]
    public async Task 差一分鐘的小時不寫入_14點59分時13時尚未結算()
    {
        _clock = new FakeTimeProvider(new DateTimeOffset(Now.AddMinutes(-1), TimeSpan.Zero));
        _clock.SetLocalTimeZone(TimeZoneInfo.Utc);
        var (filler, _, handler) = Build();
        handler.Respond = _ => Json(Historic(Today, Hours(12, 13)));

        await filler.FillAsync(Sensor, Today, CancellationToken.None);

        Assert.Equal([12], Rows(Today).Select(r => r.PeriodStart.Hour).ToArray());
    }

    [Fact]
    public async Task 批次A接線_回應該小時是空值而資料庫是ok_ok保留()
    {
        var (filler, store, handler) = Build();
        SeedValues(store, Today, 3, 3, PrtgDataQuality.Ok, value: 7);
        handler.Respond = _ => Json(Historic(Today, new (int, double?)[] { (3, null) }));

        var result = await filler.FillAsync(Sensor, Today, CancellationToken.None);

        var row = Assert.Single(Rows(Today));
        Assert.Equal(PrtgDataQuality.Ok, row.Quality);
        Assert.Equal(7, row.AvgValue);
        Assert.Equal(1, result.UsableAfter);
    }

    [Fact]
    public async Task 補抓後可用小時變少_寫Warn()
    {
        var (filler, store, handler) = Build();
        SeedValues(store, Today, 0, 4, PrtgDataQuality.Sampled); // 空值會蓋掉 sampled（批次 A：只有 ok 受保護）
        handler.Respond = _ => Json(Historic(Today, Enumerable.Range(0, 5).Select(h => (h, (double?)null))));

        using var capture = NLogCapture.For(typeof(PrtgValueGapFiller));
        var result = await filler.FillAsync(Sensor, Today, CancellationToken.None);

        Assert.Equal(5, result.UsableBefore);
        Assert.Equal(0, result.UsableAfter);
        Assert.Contains(capture.Logs, l => l.StartsWith("Warn|"));
    }

    [Fact]
    public async Task 補抓後可用小時沒變少_沒有Warn()
    {
        var (filler, _, handler) = Build();
        handler.Respond = _ => Json(Historic(Today, Hours(0, 3)));

        using var capture = NLogCapture.For(typeof(PrtgValueGapFiller));
        await filler.FillAsync(Sensor, Today, CancellationToken.None);

        Assert.DoesNotContain(capture.Logs, l => l.StartsWith("Warn|"));
    }

    [Fact]
    public async Task 第二次詢問覆蓋第一次紀錄()
    {
        var (filler, _, handler) = Build();
        handler.Respond = _ => Json(Historic(Today, Hours(0, 0)));
        await filler.FillAsync(Sensor, Today, CancellationToken.None);
        Assert.Equal(PrtgFillAttemptResults.StillShort, Attempt(Today)!.Result);

        handler.Respond = _ => Json(Historic(Today, Hours(0, 3)));
        await filler.FillAsync(Sensor, Today, CancellationToken.None);
        Assert.Equal(PrtgFillAttemptResults.Filled, Attempt(Today)!.Result);
    }
}
