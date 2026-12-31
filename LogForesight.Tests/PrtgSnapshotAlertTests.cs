using LogForesight.Core.Service;
using LogForesight.Web.Services;
using Xunit;

namespace LogForesight.Tests;

/// <summary>第 75 輪 G-4：保守策略下快照停止或逾時沒有成功取樣的警示判定與健康摘要。</summary>
public sealed class PrtgSnapshotAlertTests
{
    private static readonly IReadOnlyList<PrtgSnapshotHourDiagnostic> NoDiagnostics = Array.Empty<PrtgSnapshotHourDiagnostic>();

    private static readonly DateTime Now = new(2026, 11, 10, 20, 0, 0);
    private static readonly DateTime LongAgo = Now.AddDays(-2);

    private static PrtgSnapshotStatus Status(DateTime? lastSuccess = null, string? stop = null, int? targets = 10, DateTime? started = null) =>
        new(lastSuccess, 10, 15, 0, 0, null, stop, targets, started ?? LongAgo);

    [Fact]
    public void 未啟用_不警示()
    {
        var alert = PrtgSnapshotAlert.Evaluate(false, PrtgFetchStrategy.Conservative, Status(stop: "database-mismatch"), Now, NoDiagnostics, firstRecordedHour: null);
        Assert.False(alert.Any);
    }

    [Fact]
    public void 激進策略_即使停止或很久沒成功也不適用()
    {
        Assert.False(PrtgSnapshotAlert.Evaluate(true, PrtgFetchStrategy.Aggressive, Status(stop: "database-mismatch"), Now, NoDiagnostics, firstRecordedHour: null).Any);
        Assert.False(PrtgSnapshotAlert.Evaluate(true, PrtgFetchStrategy.Aggressive, Status(lastSuccess: LongAgo), Now, NoDiagnostics, firstRecordedHour: null).Any);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(null)]
    public void 目標為空_不警示_維持no_targets(int? targets)
    {
        var alert = PrtgSnapshotAlert.Evaluate(true, PrtgFetchStrategy.Conservative, Status(lastSuccess: LongAgo, targets: targets), Now, NoDiagnostics, firstRecordedHour: null);
        Assert.False(alert.Any);
    }

    [Fact]
    public void 六小時內有成功_不警示()
    {
        var alert = PrtgSnapshotAlert.Evaluate(true, PrtgFetchStrategy.Conservative, Status(lastSuccess: Now.AddHours(-2)), Now, NoDiagnostics, firstRecordedHour: null);
        Assert.False(alert.Any);
    }

    [Theory]
    [InlineData(5 * 60 + 59, false)]
    [InlineData(6 * 60, false)]
    [InlineData(6 * 60 + 1, true)]
    public void 距離最近成功超過六小時才警示_兩側(int minutesSinceSuccess, bool warns)
    {
        var alert = PrtgSnapshotAlert.Evaluate(true, PrtgFetchStrategy.Conservative,
            Status(lastSuccess: Now.AddMinutes(-minutesSinceSuccess)), Now, NoDiagnostics, firstRecordedHour: null);
        Assert.Equal(warns, alert.NoRecentSuccess);
        Assert.False(alert.Stopped);
    }

    [Fact]
    public void 待寫檔停止_立即警示_不必等六小時()
    {
        var alert = PrtgSnapshotAlert.Evaluate(true, PrtgFetchStrategy.Conservative,
            Status(lastSuccess: Now.AddMinutes(-1), stop: "database-mismatch", started: Now.AddMinutes(-1)), Now, NoDiagnostics, firstRecordedHour: null);
        Assert.True(alert.Stopped);
        Assert.Equal("database-mismatch", alert.StopCode);
    }

    [Fact]
    public void 剛啟動未滿六小時_不警示_即使最近成功很久以前()
    {
        // 最近成功在 2 天前，但站台剛在 1 小時前啟動：起算點取晚者
        var alert = PrtgSnapshotAlert.Evaluate(true, PrtgFetchStrategy.Conservative,
            Status(lastSuccess: LongAgo, started: Now.AddHours(-1)), Now, NoDiagnostics, firstRecordedHour: null);
        Assert.False(alert.Any);
        // 沒有任何成功紀錄也一樣從啟動起算
        Assert.False(PrtgSnapshotAlert.Evaluate(true, PrtgFetchStrategy.Conservative,
            Status(lastSuccess: null, started: Now.AddHours(-5)), Now, NoDiagnostics, firstRecordedHour: null).Any);
        Assert.True(PrtgSnapshotAlert.Evaluate(true, PrtgFetchStrategy.Conservative,
            Status(lastSuccess: null, started: Now.AddHours(-7)), Now, NoDiagnostics, firstRecordedHour: null).NoRecentSuccess);
    }

    [Fact]
    public void 六種情境只有最後兩種警示()
    {
        var results = new[]
        {
            PrtgSnapshotAlert.Evaluate(false, PrtgFetchStrategy.Conservative, Status(stop: "x"), Now, NoDiagnostics, firstRecordedHour: null).Any,
            PrtgSnapshotAlert.Evaluate(true, PrtgFetchStrategy.Aggressive, Status(lastSuccess: LongAgo), Now, NoDiagnostics, firstRecordedHour: null).Any,
            PrtgSnapshotAlert.Evaluate(true, PrtgFetchStrategy.Conservative, Status(lastSuccess: LongAgo, targets: 0), Now, NoDiagnostics, firstRecordedHour: null).Any,
            PrtgSnapshotAlert.Evaluate(true, PrtgFetchStrategy.Conservative, Status(lastSuccess: Now.AddHours(-1)), Now, NoDiagnostics, firstRecordedHour: null).Any,
            PrtgSnapshotAlert.Evaluate(true, PrtgFetchStrategy.Conservative, Status(lastSuccess: LongAgo), Now, NoDiagnostics, firstRecordedHour: null).Any,
            PrtgSnapshotAlert.Evaluate(true, PrtgFetchStrategy.Conservative, Status(stop: "database-mismatch"), Now, NoDiagnostics, firstRecordedHour: null).Any
        };
        Assert.Equal(new[] { false, false, false, false, true, true }, results);
    }

    [Fact]
    public void 健康摘要_待寫檔停止_立即警示並指向鏡像狀態()
    {
        var alert = PrtgSnapshotAlert.Evaluate(true, PrtgFetchStrategy.Conservative, Status(stop: "database-mismatch"), Now, NoDiagnostics, firstRecordedHour: null);

        var health = HealthService.BuildPrtgSnapshotHealth(true, Array.Empty<PrtgSnapshotHourDiagnostic>(), alert);

        Assert.True(health.Warning);
        Assert.Equal("stopped", health.State);
        Assert.Contains("鏡像狀態", health.Message);
        Assert.Contains("封存", health.Message);
    }

    [Fact]
    public void 健康摘要_逾時無成功_警示_並可併入整體狀態的Warning旗標()
    {
        var alert = PrtgSnapshotAlert.Evaluate(true, PrtgFetchStrategy.Conservative, Status(lastSuccess: Now.AddHours(-7)), Now, NoDiagnostics, firstRecordedHour: null);

        var health = HealthService.BuildPrtgSnapshotHealth(true, Array.Empty<PrtgSnapshotHourDiagnostic>(), alert);

        Assert.True(health.Warning);
        Assert.Equal("no-recent-success", health.State);
    }

    [Fact]
    public void 健康摘要_沒有警示時維持原行為()
    {
        var health = HealthService.BuildPrtgSnapshotHealth(true, Array.Empty<PrtgSnapshotHourDiagnostic>(), PrtgSnapshotAlert.None);
        Assert.False(health.Warning);
        Assert.Equal("unknown", health.State);
    }

    // ---- 第 85 輪 C2：取樣不足（近 24 個完整小時，成功輪數未達期望 75% 的小時達 6 個） ----

    private static readonly DateTime FirstHour = Now.AddHours(-24);

    /// <summary>一個有紀錄的小時：目標 150 顆（每輪 2 批），成功輪數 rounds。</summary>
    private static PrtgSnapshotHourDiagnostic Hour(int offset, double rounds, PrtgSnapshotHourState state = PrtgSnapshotHourState.Insufficient,
        Dictionary<string, int>? codes = null, int skips = 0) =>
        new(FirstHour.AddHours(offset), state, 150, 0, (int)(rounds * 2), (int)(rounds * 2), skips, 0, new Dictionary<string, int>())
        { ReasonCodes = codes ?? new Dictionary<string, int>() };

    private static PrtgSnapshotHourDiagnostic Missing(int offset) =>
        new(FirstHour.AddHours(offset), PrtgSnapshotHourState.Unknown, 0, 0, 0, 0, 0, 0, new Dictionary<string, int>()) { Recorded = false };

    /// <summary>24 小時：前 short 個小時不足（各 1 輪），其餘 4 輪。</summary>
    private static List<PrtgSnapshotHourDiagnostic> Day(int shortHours, Func<int, PrtgSnapshotHourDiagnostic>? shortHour = null) =>
        Enumerable.Range(0, 24).Select(i => i < shortHours ? (shortHour?.Invoke(i) ?? Hour(i, 1)) : Hour(i, 4, PrtgSnapshotHourState.OkCovered)).ToList();

    private static PrtgSnapshotAlert Low(IReadOnlyList<PrtgSnapshotHourDiagnostic> recent, DateTime? first = null, string strategy = PrtgFetchStrategy.Conservative) =>
        PrtgSnapshotAlert.Evaluate(true, strategy, Status(lastSuccess: Now.AddMinutes(-10)), Now, recent, first ?? FirstHour.AddDays(-3));

    [Theory]
    [InlineData(5, false)]
    [InlineData(6, true)]
    public void C2_1_不足小時達6個才警示_兩側(int shortHours, bool warns)
    {
        var alert = Low(Day(shortHours));
        Assert.Equal(warns, alert.LowSampling);
        Assert.Equal(warns ? "low-sampling" : "none", alert.Code);
        if (warns) Assert.Equal(6, alert.LowSamplingHours);
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(3, false)]
    public void C2_2_期望4輪_成功2輪算不足_3輪不算(int rounds, bool isShort)
    {
        Assert.Equal(4, PrtgSnapshotHostedService.ExpectedRoundsPerHour(PrtgFetchStrategy.Conservative));
        Assert.Equal(isShort, PrtgSnapshotAlert.IsLowSampling(Hour(0, rounds), 4));
    }

    [Fact]
    public void C2_3_沒有紀錄的小時算不足_原因為站台未執行()
    {
        var alert = Low(Day(6, Missing));
        Assert.True(alert.LowSampling);
        Assert.Equal(PrtgSnapshotAlert.NotRunningReason, alert.LowSamplingReason);
    }

    [Fact]
    public void 歷史值補足的說明與徽章同詞()
    {
        var health = HealthService.BuildPrtgSnapshotHealth(true, Day(0), Low(Day(0)));

        Assert.Equal("covered", health.State);
        Assert.Equal("數值由歷史資料補足；不代表快照本身執行成功。", health.Message);
    }

    [Fact]
    public void C2_4_被歷史值覆蓋但成功輪數為0的小時算不足()
    {
        Assert.True(PrtgSnapshotAlert.IsLowSampling(Hour(0, 0, PrtgSnapshotHourState.OkCovered), 4));
    }

    [Fact]
    public void C2_5_行程每小時重啟_每小時只成功1輪_持續6小時_警示_舊判定不警示()
    {
        var recent = Day(0);
        for (var i = 18; i < 24; i++)
            recent[i] = Hour(i, 1, PrtgSnapshotHourState.Unknown) with
            {
                Reasons = new Dictionary<string, int> { ["startup-partial-hour"] = 1 }
            };
        // 每次重啟後最近成功時間都很新，逾時判定不成立；舊的健康頁判定略過啟動當小時
        var restarted = PrtgSnapshotAlert.Evaluate(true, PrtgFetchStrategy.Conservative,
            Status(lastSuccess: Now.AddMinutes(-5), started: Now.AddMinutes(-20)), Now, recent, FirstHour.AddDays(-3));
        Assert.True(restarted.LowSampling);
        Assert.False(HealthService.BuildPrtgSnapshotHealth(true, recent, alert: null).Warning);
        Assert.True(HealthService.BuildPrtgSnapshotHealth(true, recent, restarted).Warning);
    }

    [Fact]
    public void C2_6_預期暫停不算_激進策略_目標為空_首筆診斷之前_都不警示()
    {
        var paused = Day(6, i => Hour(i, 0, codes: new() { [PrtgSnapshotSkipReasonCodes.NightlyFetchPrtgPhase] = 1 }, skips: 1));
        Assert.False(Low(paused).LowSampling);
        Assert.False(Low(Day(6), strategy: PrtgFetchStrategy.Aggressive).Any);
        Assert.False(PrtgSnapshotAlert.Evaluate(true, PrtgFetchStrategy.Conservative, Status(lastSuccess: Now.AddMinutes(-10), targets: 0),
            Now, Day(6), FirstHour).Any);
        // 剛啟用：第一筆診斷在第 3 小時，前 6 個不足小時只有 3 個落在起算之後
        Assert.False(Low(Day(6), first: FirstHour.AddHours(3)).LowSampling);
        Assert.False(PrtgSnapshotAlert.Evaluate(true, PrtgFetchStrategy.Conservative, Status(lastSuccess: Now.AddMinutes(-10)),
            Now, Day(6), firstRecordedHour: null).LowSampling);
    }

    [Fact]
    public void C2_刻意停用PRTG的小時不算取樣不足_重新啟用後不誤報()
    {
        // 停用期間同一行程仍記得目標數（Targets > 0）、每輪記一次略過；連線設定不齊不是刻意停用，照算
        var disabled = Day(6, i => Hour(i, 0, codes: new() { [PrtgSnapshotSkipReasonCodes.PrtgDisabled] = 4 }, skips: 4));
        Assert.False(Low(disabled).Any);
        Assert.Equal((0, (string?)null), PrtgSnapshotAlert.LowSamplingSummary(PrtgFetchStrategy.Conservative, disabled, FirstHour));
        var notConfigured = Day(6, i => Hour(i, 0, codes: new() { [PrtgSnapshotSkipReasonCodes.ConnectionNotConfigured] = 4 }, skips: 4));
        Assert.True(Low(notConfigured).LowSampling);
    }

    [Fact]
    public void C2_維護頁鏡像狀態的取樣不足說明與健康頁同一句()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        var controller = File.ReadAllText(Path.Combine(dir!.FullName, "LogForesight.Web", "Controllers", "Api", "PrtgScopeEstimateController.cs"));
        Assert.Contains("SnapshotAlertText = snapshotAlert.LowSampling ? PrtgSnapshotAlert.LowSamplingText(snapshotAlert) : null", controller);
        var page = File.ReadAllText(Path.Combine(dir.FullName, "LogForesight.Web", "wwwroot", "js", "pages", "prtg-admin.js"));
        Assert.Contains("if (data.snapshotAlertText) {", page);
        var health = File.ReadAllText(Path.Combine(dir.FullName, "LogForesight.Web", "Services", "HealthService.cs"));
        Assert.Contains("PrtgSnapshotAlert.LowSamplingText(alert)", health);
    }

    [Fact]
    public void C2_7_HealthService不再有自己的預期暫停判斷()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        var source = File.ReadAllText(Path.Combine(dir!.FullName, "LogForesight.Web", "Services", "HealthService.cs"));
        Assert.DoesNotContain("PrtgSnapshotSkipReasonCodes.", source);
        Assert.Contains("IsExpectedPause", source);
    }

    [Fact]
    public void C2_9_匯出檔型態_每天只有少數小時達標其餘被歷史值覆蓋_警示且訊息含原因碼()
    {
        var recent = Enumerable.Range(0, 24).Select(i => i is 9 or 10 or 14
                ? Hour(i, 4, PrtgSnapshotHourState.OkCovered)
                : Hour(i, 1, PrtgSnapshotHourState.OkCovered, codes: new() { ["snapshot-window-incomplete"] = 2 }))
            .ToList();
        var alert = Low(recent);
        Assert.True(alert.LowSampling);
        Assert.Equal(21, alert.LowSamplingHours);
        var health = HealthService.BuildPrtgSnapshotHealth(true, recent, alert);
        Assert.Equal("low-sampling", health.State);
        Assert.Contains("21 個小時", health.Message);
        // 畫面顯示原因的白話說明，不是原因碼；匯出仍是原因碼
        Assert.Contains("一輪快照沒能在採樣間隔內完成", health.Message);
        Assert.DoesNotContain("snapshot-window-incomplete", health.Message);
        Assert.Equal("snapshot-window-incomplete", alert.LowSamplingReason);
        Assert.Contains("站台連續性", health.Message);
        Assert.DoesNotContain("鏡像狀態查看", health.Message);
        // 列的是不足的小時（最近 6 個），不是最近兩小時——最近兩小時（22、23 時）也不足，但 9、10、14 時達標不會出現
        Assert.Equal(HealthService.LowSamplingHoursListed, health.RecentHours.Count);
        Assert.Equal(Enumerable.Range(18, 6).Select(i => FirstHour.AddHours(i)), health.RecentHours.Select(h => h.Hour));
        Assert.All(health.RecentHours, h => Assert.Equal((2, 2), (h.Attempts, h.Successes)));
        // 維護頁鏡像狀態用同一句
        Assert.StartsWith(PrtgSnapshotAlert.LowSamplingText(alert), health.Message);
    }

    [Fact]
    public void C2_沒有原因碼但有批次查詢失敗的小時_原因記為批次失敗並以白話顯示()
    {
        var recent = Enumerable.Range(0, 24).Select(i => i < 8
                ? new PrtgSnapshotHourDiagnostic(FirstHour.AddHours(i), PrtgSnapshotHourState.Insufficient, 150, 0, 8, 2, 0, 0, new Dictionary<string, int>())
                : Hour(i, 4))
            .ToList();
        var alert = Low(recent);
        Assert.Equal(PrtgSnapshotAlert.BatchFailedReason, alert.LowSamplingReason);
        Assert.Contains("查詢 PRTG 失敗（原因未分類）", PrtgSnapshotAlert.LowSamplingText(alert));
        // 沒有失敗批次也沒有原因碼：輪數不足
        Assert.Equal(PrtgSnapshotAlert.RoundsShortReason, Low(Enumerable.Range(0, 24).Select(i => Hour(i, i < 8 ? 1 : 4)).ToList()).LowSamplingReason);
    }

    [Fact]
    public void C2_8_匯出的不足小時數不因快照停止或逾時而歸零()
    {
        // 快照停止時正是不足最多的時候：警示原因換成「停止」，但匯出要帶出的「不足小時數」這個事實不變
        var stopped = PrtgSnapshotAlert.Evaluate(true, PrtgFetchStrategy.Conservative, Status(stop: "journal-locked"), Now, Day(10), FirstHour.AddDays(-3));
        Assert.True(stopped.Stopped);
        Assert.False(stopped.LowSampling);

        var (hours, reason) = PrtgSnapshotAlert.LowSamplingSummary(PrtgFetchStrategy.Conservative, Day(10), FirstHour.AddDays(-3));
        Assert.Equal(10, hours);
        Assert.NotNull(reason);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(3, 3)]
    public void C2_8_匯出的不足小時數未達警示門檻也照實帶出(int shortHours, int expected)
    {
        var (hours, reason) = PrtgSnapshotAlert.LowSamplingSummary(PrtgFetchStrategy.Conservative, Day(shortHours), FirstHour.AddDays(-3));
        Assert.Equal(expected, hours);
        Assert.Equal(expected == 0, reason is null);
        Assert.Equal(0, PrtgSnapshotAlert.LowSamplingSummary(PrtgFetchStrategy.Conservative, Day(shortHours), null).Hours);
    }

    [Fact]
    public void C2_8_校準匯出的快照指標取自不足小時計數_不取自警示結果()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LogForesight.sln"))) dir = dir.Parent;
        var source = File.ReadAllText(Path.Combine(dir!.FullName, "LogForesight.Web", "Extensions", "ServiceCollectionExtensions.cs"));
        var start = source.IndexOf("calibration.SnapshotStateProvider", StringComparison.Ordinal);
        Assert.True(start > 0);
        var provider = source.Substring(start, source.IndexOf("return calibration;", start, StringComparison.Ordinal) - start);
        Assert.Contains("PrtgSnapshotAlert.LowSamplingSummary(", provider);
        Assert.DoesNotContain("PrtgSnapshotAlert.Evaluate(", provider);
    }

    // ---- 第 86 輪 B1：快照失敗原因碼 ----

    public static TheoryData<Exception, string> FailureCases() => new()
    {
        { new LogForesight.Core.PrtgClientException("x", null, LogForesight.Core.PrtgFailureKind.Timeout) { IsConnectPhase = true }, PrtgSnapshotFailureReasons.ConnectTimeout },
        { new LogForesight.Core.PrtgClientException("x", null, LogForesight.Core.PrtgFailureKind.Timeout), PrtgSnapshotFailureReasons.ResponseTimeout },
        { new LogForesight.Core.PrtgClientException("x", null, LogForesight.Core.PrtgFailureKind.Transport), PrtgSnapshotFailureReasons.Transport },
        { new LogForesight.Core.PrtgClientException("x", null, LogForesight.Core.PrtgFailureKind.HttpStatus, 500), PrtgSnapshotFailureReasons.HttpStatus },
        { new LogForesight.Core.PrtgClientException("x", null, LogForesight.Core.PrtgFailureKind.Credential), PrtgSnapshotFailureReasons.Credential },
        { new LogForesight.Core.PrtgClientException("x", null, LogForesight.Core.PrtgFailureKind.EmptyPage), PrtgSnapshotFailureReasons.Other },
        { new LogForesight.Core.PrtgClientException("x"), PrtgSnapshotFailureReasons.Other },
        { new InvalidDataException("回應不是要求的那一組"), PrtgSnapshotFailureReasons.Other },
        // 不是 PRTG 例外時不看 IsConnectPhase 之類的屬性
        { new TimeoutException(), PrtgSnapshotFailureReasons.Other },
    };

    [Theory]
    [MemberData(nameof(FailureCases))]
    public void B1_1_失敗原因碼由失敗種類與建立連線旗標得出(Exception ex, string expected) =>
        Assert.Equal(expected, PrtgSnapshotFailureReasons.For(ex));

    [Fact]
    public void B1_1_每個原因碼都有白話標籤()
    {
        foreach (var code in PrtgSnapshotFailureReasons.All)
            Assert.NotEqual(code, PrtgSnapshotAlert.ReasonLabel(code));
    }

    [Fact]
    public void B1_5_不足小時都是建立連線逾時_最常見原因是建立連線逾時()
    {
        var alert = Low(Day(6, i => Hour(i, 1, codes: new() { [PrtgSnapshotFailureReasons.ConnectTimeout] = 2 })));
        Assert.Equal(PrtgSnapshotFailureReasons.ConnectTimeout, alert.LowSamplingReason);
        Assert.Contains("最常見原因：與 PRTG 建立連線逾時", PrtgSnapshotAlert.LowSamplingText(alert));
    }

    [Fact]
    public void B1_6_重試成功不當最常見原因_只有它的小時改看其他原因()
    {
        // 每個不足小時重試成功 3 次（次數最多）、真正原因（等候回應逾時）各 1 次
        var withOther = Low(Day(6, i => Hour(i, 1, codes: new()
        {
            [PrtgSnapshotFailureReasons.ConnectRetriedOk] = 3,
            [PrtgSnapshotFailureReasons.ResponseTimeout] = 1
        })));
        Assert.Equal(PrtgSnapshotFailureReasons.ResponseTimeout, withOther.LowSamplingReason);

        // 只有重試成功、沒有失敗批次：退回「取樣輪數不足」，不是重試成功
        var onlyRetried = Low(Day(6, i => Hour(i, 1, codes: new() { [PrtgSnapshotFailureReasons.ConnectRetriedOk] = 2 })));
        Assert.Equal(PrtgSnapshotAlert.RoundsShortReason, onlyRetried.LowSamplingReason);
    }

    [Theory]
    [InlineData(3, false)]   // 4 輪期望的 75%＝3 輪：剛好達標不算不足
    [InlineData(2.5, true)]
    public void B1_4_重試成功的小時照成功輪數判定_邊界兩側(double rounds, bool low)
    {
        var hour = Hour(0, rounds, codes: new() { [PrtgSnapshotFailureReasons.ConnectRetriedOk] = 4 });
        Assert.Equal(low, PrtgSnapshotAlert.IsLowSampling(hour, 4));
    }
}
