using Xunit;

namespace LogForesight.Tests;

/// <summary>
/// 驗證 2026-07-20 體檢重設計的兩個確定性行為：due-date 到期判斷（ShouldRun）與
/// 窗口內三層皆無訊號時的閘門（RunAsync 早退路徑）。這裡用「有訊號時會嘗試呼叫 AI（因而在
/// 無法連線時失敗）」間接驗證閘門正確地沒有短路——這個寫法早於 IAiService 抽出
/// （docs/archive/FEEDBACK-12-PLAN.md §3.8-1），改用 <see cref="FakeAiService"/> 亦可，此處維持
/// 原寫法不重工，兩者驗證的斷言相同。
/// </summary>
public class WeeklyCheckupServiceTests
{
    // FakeReader／FakeReportSink 已搬到 TestDoubles\ReportingFakes.cs（FakeReportSink 與
    // RiskReportServiceTests 共用）。

    private static WeeklyCheckupService MakeService(FakeReader reader, out FakeReportSink sink)
    {
        sink = new FakeReportSink();
        // RetryDelaySeconds=1（預設 10 秒）：這裡只需要驗證「有沒有嘗試呼叫」，不需要等完整的
        // 正式重試延遲，避免測試套件被這幾個必然失敗的網路呼叫拖慢
        var aiService = new AIService(new AiSettings
        {
            BaseUrl = "http://localhost:1", RetryCount = 1, RetryDelaySeconds = 1, TimeoutSeconds = 1
        }, NullAiRequestGate.Instance);
        return new WeeklyCheckupService(aiService, reader, sink);
    }

    // ── ShouldRun：due-date 到期判斷 ──────────────────────────────────

    [Fact]
    public void 尚無任何分析紀錄時不執行()
    {
        var service = MakeService(new FakeReader(new List<DailyAnalysisRecord>()), out _);

        Assert.False(service.ShouldRun(DateTime.Today, intervalDays: 7));
    }

    [Fact]
    public void 有紀錄但從未體檢過時立即執行以建立基準()
    {
        var reader = new FakeReader(new List<DailyAnalysisRecord> { new() { Date = DateTime.Today, RiskLevel = "低" } }, lastCheckup: null);
        var service = MakeService(reader, out _);

        Assert.True(service.ShouldRun(DateTime.Today, intervalDays: 7));
    }

    [Fact]
    public void 距上次體檢未達間隔天數時不執行()
    {
        var reader = new FakeReader(
            new List<DailyAnalysisRecord> { new() { Date = DateTime.Today, RiskLevel = "低" } },
            lastCheckup: DateTime.Today.AddDays(-3));
        var service = MakeService(reader, out _);

        Assert.False(service.ShouldRun(DateTime.Today, intervalDays: 7));
    }

    [Fact]
    public void 距上次體檢達間隔天數時執行()
    {
        var reader = new FakeReader(
            new List<DailyAnalysisRecord> { new() { Date = DateTime.Today, RiskLevel = "低" } },
            lastCheckup: DateTime.Today.AddDays(-7));
        var service = MakeService(reader, out _);

        Assert.True(service.ShouldRun(DateTime.Today, intervalDays: 7));
    }

    // ── RunAsync：確定性閘門 ──────────────────────────────────────────

    [Fact]
    public async Task 窗口內三層皆無訊號時不呼叫AI直接寫固定結論()
    {
        var window = Enumerable.Range(1, 7)
            .Select(d => new DailyAnalysisRecord { Date = DateTime.Today.AddDays(-d), RiskLevel = "低" })
            .ToList();
        var service = MakeService(new FakeReader(window), out var sink);

        var outcome = await service.RunAsync(DateTime.Today, intervalDays: 7);

        Assert.True(outcome.Completed);
        Assert.False(outcome.HasFindings);
        Assert.Equal("本期無累積性異常，程式比對通過。", outcome.Conclusion);
        Assert.Null(outcome.ReportFile);
        Assert.False(sink.Called); // 沒有輸出報告檔——不消耗任何 I/O 或 AI 資源
    }

    /// <summary>只有 PRTG 訊號的主機日（當日沒有日誌分析）不算體檢窗口：它的高風險不能觸發 AI 敘事</summary>
    [Fact]
    public async Task 窗口內只有PRTG獨立主機日的高風險_視為無訊號()
    {
        var window = new List<DailyAnalysisRecord>
        {
            new() { Date = DateTime.Today.AddDays(-1), RiskLevel = "高", LogSource = AnalysisLogSource.Prtg }
        };
        var service = MakeService(new FakeReader(window), out var sink);

        var outcome = await service.RunAsync(DateTime.Today, intervalDays: 7);

        Assert.True(outcome.Completed);
        Assert.Equal("本期無累積性異常，程式比對通過。", outcome.Conclusion);
        Assert.False(sink.Called);
    }

    [Fact]
    public async Task 窗口內有風險日時嘗試呼叫AI而非直接判定無訊號()
    {
        var window = new List<DailyAnalysisRecord> { new() { Date = DateTime.Today.AddDays(-1), RiskLevel = "高" } };
        var service = MakeService(new FakeReader(window), out _);

        var outcome = await service.RunAsync(DateTime.Today, intervalDays: 7);

        // AIService 指向不可達位址，呼叫必定失敗——但重點是「有嘗試」而非被閘門短路成無訊號結論
        Assert.False(outcome.Completed);
        Assert.DoesNotContain("本期無累積性異常", outcome.Conclusion);
    }

    [Fact]
    public async Task 窗口內有關聯訊號時也視為有訊號()
    {
        var window = new List<DailyAnalysisRecord>
        {
            new() { Date = DateTime.Today.AddDays(-1), RiskLevel = "低", CorrelationAlerts = new List<string> { "測試關聯訊號" } }
        };
        var service = MakeService(new FakeReader(window), out _);

        var outcome = await service.RunAsync(DateTime.Today, intervalDays: 7);

        Assert.False(outcome.Completed); // 同上：進入 AI 呼叫分支後因無法連線而失敗，證明閘門判定為「有訊號」
    }

    // ── RunAsync：useAi 短路（docs/archive/FEEDBACK-7-PLAN.md，AI 未設定時的行為）───────

    [Fact]
    public async Task 有訊號且AI未設定_不嘗試呼叫且未完成待補跑()
    {
        var window = new List<DailyAnalysisRecord> { new() { Date = DateTime.Today.AddDays(-1), RiskLevel = "高" } };
        var service = MakeService(new FakeReader(window), out var sink);

        var outcome = await service.RunAsync(DateTime.Today, intervalDays: 7, useAi: false);

        Assert.False(outcome.Completed);
        Assert.False(outcome.HasFindings);
        Assert.Contains("AI 未設定", outcome.Conclusion);
        Assert.Null(outcome.ReportFile);
        Assert.False(sink.Called); // 不嘗試呼叫 AI，也不產生報告檔
    }

    [Fact]
    public async Task 無訊號且AI未設定_不受影響照常完成()
    {
        var window = Enumerable.Range(1, 7)
            .Select(d => new DailyAnalysisRecord { Date = DateTime.Today.AddDays(-d), RiskLevel = "低" })
            .ToList();
        var service = MakeService(new FakeReader(window), out var sink);

        var outcome = await service.RunAsync(DateTime.Today, intervalDays: 7, useAi: false);

        Assert.True(outcome.Completed);
        Assert.False(outcome.HasFindings);
        Assert.Equal("本期無累積性異常，程式比對通過。", outcome.Conclusion);
        Assert.False(sink.Called);
    }

    // ── BuildPrompt：AiAnalyzed 守衛（回饋十四輪 B2）───────────────────────

    /// <summary>
    /// AiPending／統計模式的樣板 Summary（如「（統計已完成，AI 分析排隊中）」）不是真正的 AI
    /// 判讀，不該被當成「當日結論」引用進體檢 prompt——否則模型會把程式寫的佔位字串當成
    /// 先前已有的敘事脈絡來延續。比照 AnalysisPromptBuilder 對每日 prompt 的同一道守衛
    /// （<c>h.AiAnalyzed &amp;&amp; h.Summary.Length &gt; 0</c>）。
    /// </summary>
    [Fact]
    public async Task 非AI判讀的樣板摘要不會被引用進體檢prompt()
    {
        var window = new List<DailyAnalysisRecord>
        {
            new()
            {
                Date = DateTime.Today.AddDays(-2), RiskLevel = "高", AiAnalyzed = false,
                Summary = "（統計已完成，AI 分析排隊中）"
            },
            new()
            {
                Date = DateTime.Today.AddDays(-1), RiskLevel = "高", AiAnalyzed = true,
                Summary = "偵測到真正的AI判讀內容"
            }
        };
        var ai = new FakeAiService { NextContent = """{"conclusion":"測試結論"}""" };
        var service = new WeeklyCheckupService(ai, new FakeReader(window), new FakeReportSink());

        var outcome = await service.RunAsync(DateTime.Today, intervalDays: 7);

        Assert.True(outcome.Completed);
        var prompt = Assert.Single(ai.Prompts);
        Assert.DoesNotContain("AI 分析排隊中", prompt);
        Assert.Contains("偵測到真正的AI判讀內容", prompt);
    }

    // ── BuildPrompt：PRTG 段（task-46-C2）──────────────────────────────

    private static LogIssueSignature Prtg(string code, int objid, IssueSeverity severity, string detail, bool suppressed = false) => new()
    {
        LogName = "PRTG", Source = $"PRTG:{code}", EventId = 0, EventKey = $"prtg:{code}:{objid}", Count = 1,
        Severity = severity, KnownIssue = $"規則描述-{code}-{objid}", SampleMessages = new List<string> { detail },
        Suppressed = suppressed
    };

    private static async Task<string> CapturePrompt(List<DailyAnalysisRecord> window)
    {
        var ai = new FakeAiService { NextContent = """{"conclusion":"測試結論"}""" };
        var service = new WeeklyCheckupService(ai, new FakeReader(window), new FakeReportSink());
        var outcome = await service.RunAsync(DateTime.Today, intervalDays: 7);
        Assert.True(outcome.Completed);
        return Assert.Single(ai.Prompts);
    }

    private static List<DailyAnalysisRecord> MixedPrtgWindow() => new()
    {
        new()
        {
            Date = DateTime.Today.AddDays(-2), RiskLevel = "高",
            TopIssues = new List<LogIssueSignature>
            {
                Prtg("warning", 5, IssueSeverity.Medium, "舊的明細"),
                new() { LogName = "System", Source = "Disk", EventId = 7, Count = 3, Severity = IssueSeverity.High }
            }
        },
        new()
        {
            Date = DateTime.Today.AddDays(-1), RiskLevel = "中",
            TopIssues = new List<LogIssueSignature>
            {
                Prtg("warning", 5, IssueSeverity.Medium, "最新的明細"),
                Prtg("down", 7, IssueSeverity.High, "已抑制的明細", suppressed: true)
            }
        }
    };

    [Fact]
    public async Task PRTG_finding不混進事件簽章列()
    {
        var prompt = await CapturePrompt(MixedPrtgWindow());

        int start = prompt.IndexOf("【本期各問題簽章的逐日次數】", StringComparison.Ordinal);
        int end = prompt.IndexOf("【PRTG 監控訊號】", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var eventSection = prompt[start..end];
        Assert.Contains("Disk EventId 7", eventSection);
        Assert.DoesNotContain("PRTG", eventSection);
    }

    [Fact]
    public async Task PRTG段依EventKey分組列命中天數與最近明細且排除已抑制()
    {
        var prompt = await CapturePrompt(MixedPrtgWindow());

        var section = prompt[prompt.IndexOf("【PRTG 監控訊號】", StringComparison.Ordinal)..];
        Assert.Contains("獨立來源 finding", section);
        Assert.Contains("同一觀察期出現不表示資源或時間相符", section);
        Assert.DoesNotContain("互為佐證", section);
        Assert.Contains("- [Medium] 規則描述-warning-5：窗口內 2 天（warning），最近一次：最新的明細", section);
        Assert.DoesNotContain("舊的明細", prompt);
        Assert.DoesNotContain("規則描述-down-7", prompt);
        Assert.DoesNotContain("已抑制的明細", prompt);
        Assert.DoesNotContain("prtg:down:7", prompt);
    }

    [Fact]
    public async Task 無未抑制PRTG_finding時不出現PRTG段()
    {
        var window = new List<DailyAnalysisRecord>
        {
            new()
            {
                Date = DateTime.Today.AddDays(-1), RiskLevel = "高",
                TopIssues = new List<LogIssueSignature> { Prtg("down", 7, IssueSeverity.High, "x", suppressed: true) }
            }
        };

        var prompt = await CapturePrompt(window);

        Assert.DoesNotContain("【PRTG 監控訊號】", prompt);
    }

    [Fact]
    public async Task PRTG段超過20組只列20行並註明其餘數量且依嚴重度與天數排序()
    {
        var day1 = new DailyAnalysisRecord { Date = DateTime.Today.AddDays(-2), RiskLevel = "高" };
        var day2 = new DailyAnalysisRecord { Date = DateTime.Today.AddDays(-1), RiskLevel = "高" };
        for (int objid = 1; objid <= 24; objid++)
        {
            day2.TopIssues.Add(Prtg("warning", objid, IssueSeverity.Medium, $"d{objid}"));
        }
        // 兩天皆命中者排在單天者之前；High 排在 Medium 之前
        day1.TopIssues.Add(Prtg("warning", 24, IssueSeverity.Medium, "d24"));
        day2.TopIssues.Add(Prtg("down", 99, IssueSeverity.High, "d99"));

        var prompt = await CapturePrompt(new List<DailyAnalysisRecord> { day1, day2 });

        var lines = prompt.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        int header = lines.FindIndex(l => l.StartsWith("【PRTG 監控訊號】", StringComparison.Ordinal));
        // 標題下方是資料界線（聲明＋開始標記）；PRTG 名稱在界線內，「另有 N 項」是程式寫的句子、在界線外
        var firstItem = lines.FindIndex(header + 1, l => l.StartsWith("- [", StringComparison.Ordinal));
        var prtgLines = lines.Skip(firstItem).TakeWhile(l => l.StartsWith("- [", StringComparison.Ordinal)).ToList();
        Assert.Equal(20, prtgLines.Count);
        Assert.StartsWith("- [High] 規則描述-down-99", prtgLines[0]);
        Assert.StartsWith("- [Medium] 規則描述-warning-24：窗口內 2 天", prtgLines[1]);
        Assert.StartsWith("<<<資料結束 ", lines[firstItem + 20]);
        Assert.Equal("另有 5 項 PRTG 訊號未列出", lines[firstItem + 21]);
    }

    // ── 7 天內到期的靜音段（批次 B-2b）─────────────────────────────────────

    private const string ExpiringHeader = "■ 7 天內到期的靜音（到期後恢復告警，請確認問題是否已排除）";

    private static RuleSuppression MuteItem(string source, int eventId, DateTime from, DateTime to, string reason) => new()
    {
        TargetType = SuppressionTargetTypes.IssueMute, Scope = SuppressionScopes.Site,
        SourceName = source, EventId = eventId, MuteFrom = from, MuteTo = to, Reason = reason
    };

    private static List<DailyAnalysisRecord> DiskWindow() => new()
    {
        new() { Date = DateTime.Today.AddDays(-2), RiskLevel = "高", TopIssues = new() { new() { LogName = "System", Source = "Disk", EventId = 7, Count = 3, Severity = IssueSeverity.High } } },
        new() { Date = DateTime.Today.AddDays(-1), RiskLevel = "高", TopIssues = new() { new() { LogName = "System", Source = "DISK", EventId = 7, Count = 2, Severity = IssueSeverity.High } } }
    };

    private static async Task<string> CaptureReport(List<DailyAnalysisRecord> window, params RuleSuppression[] suppressions)
    {
        var ai = new FakeAiService { NextContent = """{"conclusion":"測試結論"}""" };
        var store = new FakeSuppressionStore();
        store.SaveAll(suppressions.ToList());
        var sink = new FakeReportSink();
        var service = new WeeklyCheckupService(ai, new FakeReader(window), sink, store, Array.Empty<long>());

        var outcome = await service.RunAsync(DateTime.Today, intervalDays: 7);

        Assert.True(outcome.Completed);
        Assert.Equal(1, store.LoadAllCallCount);   // 兩段共用同一次讀取
        return sink.LastContent!;
    }

    [Fact]
    public async Task 靜音到期段_7天內到期且本期有發生_列出次數()
    {
        var today = DateTime.Today;
        var report = await CaptureReport(DiskWindow(),
            MuteItem("Disk", 7, today.AddDays(-3), today.AddDays(6), "等候換碟"),
            MuteItem("disk", 7, today.AddDays(-9), today, "當天到期"));

        Assert.Contains(ExpiringHeader, report);
        Assert.Contains($"  - Disk/7：靜音至 {today.AddDays(6):yyyy-MM-dd}，本期仍發生 5 次｜原因：等候換碟", report);
        Assert.Contains($"  - disk/7：靜音至 {today:yyyy-MM-dd}，本期仍發生 5 次｜原因：當天到期", report);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    public async Task 抑制段的期限寫最後一個有效的日子(int days)
    {
        var suppression = new RuleSuppression
        {
            RuleId = "r1", Scope = SuppressionScopes.Site, Reason = "r", ExpiresAt = DateTime.Today.AddDays(days)
        };

        var report = await CaptureReport(DiskWindow(), suppression);

        Assert.Contains($"至 {DateTime.Today.AddDays(days - 1):yyyy-MM-dd}", report);
    }

    [Fact]
    public async Task 靜音到期段_到期日在8天後不列()
    {
        var today = DateTime.Today;
        var report = await CaptureReport(DiskWindow(), MuteItem("Disk", 7, today.AddDays(-3), today.AddDays(7), "還早"));

        Assert.DoesNotContain(ExpiringHeader, report);
        Assert.DoesNotContain("還早", report);
    }

    [Fact]
    public async Task 靜音到期段_本期沒發生不列_尚未開始不列()
    {
        var today = DateTime.Today;
        var report = await CaptureReport(DiskWindow(),
            MuteItem("Net", 99, today.AddDays(-3), today.AddDays(2), "沒發生"),
            MuteItem("Disk", 7, today.AddDays(1), today.AddDays(3), "未開始"));

        Assert.DoesNotContain(ExpiringHeader, report);
    }

    [Fact]
    public async Task 靜音到期段_無任何靜音無段落()
    {
        var report = await CaptureReport(DiskWindow());

        Assert.DoesNotContain(ExpiringHeader, report);
        Assert.DoesNotContain("生效中的抑制設定", report);
    }

    [Fact]
    public async Task 靜音到期段_既有抑制段輸出不變且放在其後()
    {
        var today = DateTime.Today;
        var rule = new RuleSuppression { RuleId = "R-DISK", Scope = SuppressionScopes.Site, Reason = "維護中" };

        var ruleOnly = await CaptureReport(DiskWindow(), rule);
        var withMute = await CaptureReport(DiskWindow(), rule, MuteItem("Disk", 7, today.AddDays(-3), today.AddDays(2), "等候換碟"));

        static string Section(string report)
        {
            var start = report.IndexOf("■ 生效中的抑制設定", StringComparison.Ordinal);
            var end = report.IndexOf(ExpiringHeader, StringComparison.Ordinal);
            return (end < 0 ? report[start..] : report[start..end]).TrimEnd();
        }

        Assert.Contains("  - R-DISK（永久）：本期共發生 0 次｜原因：維護中", ruleOnly);
        Assert.Equal(Section(ruleOnly), Section(withMute));
        Assert.True(withMute.IndexOf(ExpiringHeader, StringComparison.Ordinal) > withMute.IndexOf("■ 生效中的抑制設定", StringComparison.Ordinal));
    }
}
