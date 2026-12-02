using System.Text.Json;
using LogForesight.Core;
using LogForesight.Core.Persistence;
using LogForesight.Core.Persistence.Sql;
using LogForesight.Tests.TestDoubles;
using LogForesight.Web.Controllers.Api;
using LogForesight.Web.Models;
using LogForesight.Web.Models.Dto;
using LogForesight.Web.Services;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 數值缺口補抓的維護頁狀態與診斷匯出（第 82 輪批次 B4a）：
/// 鏡像狀態回應的 valueGapFill 各欄（運作中／暫停／沒有缺口／尚未掃描／量大邊界）、近 24 小時計數邊界、
/// 序列化後欄位都在（宣告型別不吃欄位）、診斷匯出與狀態回應同一份組裝。
/// </summary>
public sealed class PrtgValueGapFillStatusTests : IDisposable
{
    // 固定「現在」：12/01 15:00（時區 UTC，本地時間＝同一個數字）
    private static readonly DateTime Now = new(2026, 12, 1, 15, 0, 0);

    private readonly string _dir;
    private readonly StorageBackend _backend;
    private readonly FakeTimeProvider _clock;
    private readonly PrtgValueGapFillState _state = new();
    private readonly PrtgValueGapFillStatusProvider _provider;
    private readonly PrtgScopeEstimateController _controller;

    public PrtgValueGapFillStatusTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "lf-test-gap-status-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _backend = new StorageBackend(
            new StorageSettings { Type = "Sqlite", ConnectionString = $"Data Source={Path.Combine(_dir, "test.db")}" }, _dir);
        _clock = new FakeTimeProvider(new DateTimeOffset(Now, TimeSpan.Zero));
        _clock.SetLocalTimeZone(TimeZoneInfo.Utc);
        _provider = new PrtgValueGapFillStatusProvider(_state, _backend, _clock);
        _controller = PrtgControllerFactory.ScopeEstimate(new StubSettings(), _backend, valueGapFill: _provider);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        GC.SuppressFinalize(this);
    }

    private sealed class StubSettings : LogForesight.Web.Services.ISystemSettingsService
    {
        public SystemSettingsDto Get() => new();
        public SystemSettingsDto Update(UpdateSystemSettingsRequest request) => throw new NotSupportedException();
        public SystemSettingsDto UpdatePrtg(UpdatePrtgSettingsRequest request) => throw new NotSupportedException();
        public HashSet<string>? GetVisibleSeverities() => null;
        public IReadOnlySet<string>? GetVisibleDayRiskLevels() => null;
        public TestAdConnectionResultDto TestAdConnection(TestAdConnectionRequest request) => throw new NotSupportedException();
        public Task<TestMailResultDto> TestMail(TestMailRequest request) => throw new NotSupportedException();
        public Task<TestPrtgConnectionResultDto> TestPrtgAsync(TestPrtgConnectionRequest request, CancellationToken ct) => throw new NotSupportedException();
    }

    private void SetState(string code, bool paused, int? pending, int stopped = 0, DateTime? pausedSince = null, DateTime? lastScan = null) =>
        _state.Replace(new PrtgValueGapFillStatus(paused, code, PrtgValueGapFillCodes.TextOf(code),
            pausedSince, lastScan, pending, stopped, 1));

    private void Attempt(long sensor, DateTime askedAt, string result) =>
        _backend.PrtgStore().SaveFillAttempt(new PrtgValueFillAttempt(sensor, askedAt.Date, askedAt, result, true, 3, 5));

    private PrtgValueGapFillDto Status() => _controller.GetPrtgMirrorStatus().Data!.ValueGapFill;

    [Fact]
    public void 運作中有缺口_帶出狀態_待補_最近掃描_停止回報()
    {
        SetState(PrtgValueGapFillCodes.Working, paused: false, pending: 37, stopped: 4, lastScan: Now.AddMinutes(-20));

        var g = Status();

        Assert.False(g.Paused);
        Assert.Equal("working", g.Code);
        Assert.Equal("補抓中", g.Text);
        Assert.Equal(37, g.PendingGaps);
        Assert.Equal(4, g.StoppedSensors);
        Assert.Equal(Now.AddMinutes(-20), g.LastScanAt);
        Assert.Null(g.PausedSince);
        Assert.False(g.IsHeavy);
        Assert.Null(g.EstimatedHours);
    }

    [Fact]
    public void 暫停_退避_帶出代碼_原因文字_暫停起始()
    {
        SetState(PrtgValueGapFillCodes.Backoff, paused: true, pending: 12, pausedSince: Now.AddHours(-3), lastScan: Now.AddMinutes(-5));

        var g = Status();

        Assert.True(g.Paused);
        Assert.Equal("backoff", g.Code);
        Assert.Equal("PRTG 請求失敗，稍後自動再試", g.Text);
        Assert.Equal(Now.AddHours(-3), g.PausedSince);
        Assert.Equal(12, g.PendingGaps);
    }

    [Fact]
    public void 沒有缺口_待補是0_不算暫停()
    {
        SetState(PrtgValueGapFillCodes.NoGaps, paused: false, pending: 0, lastScan: Now);

        var g = Status();

        Assert.False(g.Paused);
        Assert.Equal("no-gaps", g.Code);
        Assert.Equal(0, g.PendingGaps);
        Assert.False(g.IsHeavy);
    }

    [Fact]
    public void 尚未掃描_待補是null_不是0()
    {
        // 狀態物件的初始值：剛啟動、尚未掃描
        var g = Status();

        Assert.Equal("starting", g.Code);
        Assert.Null(g.PendingGaps);
        Assert.Null(g.LastScanAt);
        Assert.False(g.IsHeavy);
        Assert.Null(g.EstimatedHours);
    }

    [Theory]
    [InlineData(1440, false, null)]
    [InlineData(1441, true, 25)]
    [InlineData(1500, true, 25)]
    [InlineData(3600, true, 60)]
    [InlineData(3601, true, 61)]
    [InlineData(0, false, null)]
    public void 量大門檻_超過1440才算量大_預估時數無條件進位(int pending, bool heavy, int? hours)
    {
        SetState(PrtgValueGapFillCodes.Working, paused: false, pending: pending, lastScan: Now);

        var g = Status();

        Assert.Equal(heavy, g.IsHeavy);
        Assert.Equal(hours, g.EstimatedHours);
    }

    [Fact]
    public void 近24小時計數_邊界兩側_剛好24小時前計入_多一秒不計()
    {
        // 定義：詢問時刻 >= 現在 - 24 小時（含邊界）才計；Rejected 不計
        Attempt(1, Now.AddHours(-24), PrtgFillAttemptResults.Filled);              // 剛好 24 小時前：計
        Attempt(2, Now.AddHours(-24).AddSeconds(-1), PrtgFillAttemptResults.Filled);   // 多 1 秒：不計
        Attempt(3, Now.AddHours(-24), PrtgFillAttemptResults.StillShort);          // 計
        Attempt(4, Now.AddHours(-24).AddSeconds(-1), PrtgFillAttemptResults.StillShort); // 不計
        Attempt(5, Now.AddMinutes(-1), PrtgFillAttemptResults.Filled);             // 計
        Attempt(6, Now.AddMinutes(-1), PrtgFillAttemptResults.Rejected);           // 不計入兩者
        SetState(PrtgValueGapFillCodes.Working, paused: false, pending: 1, lastScan: Now);

        var g = Status();

        Assert.Equal(2, g.FilledLast24h);
        Assert.Equal(1, g.StillShortLast24h);
    }

    [Fact]
    public void 近24小時計數隨注入時鐘移動()
    {
        Attempt(1, Now.AddHours(-2), PrtgFillAttemptResults.Filled);
        SetState(PrtgValueGapFillCodes.NoGaps, paused: false, pending: 0, lastScan: Now);
        Assert.Equal(1, Status().FilledLast24h);

        _clock.Advance(TimeSpan.FromHours(23)); // 該筆已是 25 小時前
        Assert.Equal(0, Status().FilledLast24h);
    }

    [Fact]
    public void 序列化後valueGapFill各欄都在_宣告型別沒有吃掉欄位()
    {
        SetState(PrtgValueGapFillCodes.Working, paused: false, pending: 2000, stopped: 3, lastScan: Now);
        Attempt(1, Now.AddHours(-1), PrtgFillAttemptResults.Filled);

        var json = JsonSerializer.Serialize(_controller.GetPrtgMirrorStatus(), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var doc = JsonDocument.Parse(json);
        var g = doc.RootElement.GetProperty("data").GetProperty("valueGapFill");

        foreach (var name in new[]
                 {
                     "paused", "code", "text", "pausedSince", "lastScanAt", "pendingGaps", "stoppedSensors",
                     "intervalMinutes", "filledLast24h", "stillShortLast24h", "isHeavy", "estimatedHours"
                 })
            Assert.True(g.TryGetProperty(name, out _), $"缺欄位 {name}");
        Assert.Equal(2000, g.GetProperty("pendingGaps").GetInt32());
        Assert.True(g.GetProperty("isHeavy").GetBoolean());
        Assert.Equal(34, g.GetProperty("estimatedHours").GetInt32());
        Assert.Equal(1, g.GetProperty("filledLast24h").GetInt32());
        Assert.Equal(3, g.GetProperty("stoppedSensors").GetInt32());
    }

    // ── 診斷匯出 ──────────────────────────────────────────────────────────

    [Fact]
    public void 匯出_補抓節存在_數字與狀態回應同一份_通過結果掃描()
    {
        SetState(PrtgValueGapFillCodes.Backoff, paused: true, pending: 1500, stopped: 2,
            pausedSince: Now.AddHours(-2), lastScan: Now.AddMinutes(-10));
        _backend.PrtgStore().SaveFillAttempt(new PrtgValueFillAttempt(7, Now.Date, Now.AddHours(-1), PrtgFillAttemptResults.Filled, true, 3, 5));
        _backend.PrtgStore().SaveFillAttempt(new PrtgValueFillAttempt(8, Now.Date, Now.AddHours(-1), PrtgFillAttemptResults.StillShort, true, 3, 3));

        using var h = new RunExportHarness();
        var service = new RunExportService(h.Runs, h.Monitor, h.Settings, h.Schedule, h.Hosts, h.Records,
            () => h.Factory.Create(), valueGapFill: _provider);
        var result = service.Build(14, CancellationToken.None); // 結果掃描失敗會擲例外
        using var doc = JsonDocument.Parse(result.Bytes);
        var section = doc.RootElement.GetProperty("prtgValueGapFill");

        // 與狀態回應是同一個組裝函式的結果（Get 兩次的差別只有時鐘，這裡時鐘固定）
        var expected = _controller.GetPrtgMirrorStatus().Data!.ValueGapFill;
        Assert.True(section.GetProperty("attached").GetBoolean());
        Assert.Equal(expected.Paused, section.GetProperty("paused").GetBoolean());
        Assert.Equal(expected.Code, section.GetProperty("code").GetString());
        Assert.Equal(expected.Text, section.GetProperty("text").GetString());
        Assert.Equal(expected.PendingGaps, section.GetProperty("pendingGaps").GetInt32());
        Assert.Equal(expected.StoppedSensors, section.GetProperty("stoppedSensors").GetInt32());
        Assert.Equal(expected.FilledLast24h, section.GetProperty("filledLast24h").GetInt32());
        Assert.Equal(expected.StillShortLast24h, section.GetProperty("stillShortLast24h").GetInt32());
        Assert.Equal(expected.IsHeavy, section.GetProperty("isHeavy").GetBoolean());
        Assert.Equal(expected.EstimatedHours, section.GetProperty("estimatedHours").GetInt32());
        Assert.Equal(1, section.GetProperty("filledLast24h").GetInt32());
        Assert.Equal(1, section.GetProperty("stillShortLast24h").GetInt32());
        Assert.Equal("2026-12-01T13:00:00", section.GetProperty("pausedSince").GetString());
        Assert.Equal("2026-12-01T14:50:00", section.GetProperty("lastScanAt").GetString());

        // 不含感測器編號或名稱的欄位
        var names = section.EnumerateObject().Select(p => p.Name).ToList();
        Assert.DoesNotContain(names, n => n.Contains("sensor", StringComparison.OrdinalIgnoreCase) && n != "stoppedSensors");
        Assert.Contains(doc.RootElement.GetProperty("guide").EnumerateArray(), e => (e.GetString() ?? "").Contains("prtgValueGapFill"));
    }

    [Fact]
    public void 匯出_沒接補抓狀態時節仍在且標示未接上()
    {
        using var h = new RunExportHarness();
        var service = new RunExportService(h.Runs, h.Monitor, h.Settings, h.Schedule, h.Hosts, h.Records, () => h.Factory.Create());
        var result = service.Build(14, CancellationToken.None);
        using var doc = JsonDocument.Parse(result.Bytes);

        var section = doc.RootElement.GetProperty("prtgValueGapFill");
        Assert.False(section.GetProperty("attached").GetBoolean());
        Assert.Equal(JsonValueKind.Null, section.GetProperty("pendingGaps").ValueKind);
    }
}
