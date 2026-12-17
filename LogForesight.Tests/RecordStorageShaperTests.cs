using Xunit;

namespace LogForesight.Tests;

public class RecordStorageShaperTests
{
    [Fact]
    public void 低風險日_保留計數與趨勢數字但砍除範例訊息與KeyDetails()
    {
        var record = LowRiskRecord();

        var shaped = RecordStorageShaper.ForStorage(record);
        var issue = Assert.Single(shaped.TopIssues);

        Assert.Equal(7, issue.Count);
        Assert.Equal(IssueSeverity.Critical, issue.Severity);
        Assert.Equal(4, issue.DistinctMessageCount);
        Assert.Equal(3.5, issue.HistoryDailyAverage);
        Assert.Equal(5, issue.DaysSeenInHistory);
        Assert.Empty(issue.SampleMessages);
        Assert.Null(issue.KeyDetails);
    }

    /// <summary>
    /// RuleId/Suppressed（2026-07-21 規則外部化＋抑制機制新增）必須在低風險日精簡時保留——
    /// 頻率報表要靠 RuleId 彙總，抑制判斷要靠 Suppressed，兩者體積都很小，沒有精簡的理由，
    /// 漏掉的話低風險日的抑制/頻率資料會靜默消失。
    /// </summary>
    [Fact]
    public void 低風險日_保留RuleId與Suppressed()
    {
        var record = LowRiskRecord();
        record.TopIssues[0].RuleId = "builtin-storage-disk-io";
        record.TopIssues[0].Suppressed = true;

        var shaped = RecordStorageShaper.ForStorage(record);
        var issue = Assert.Single(shaped.TopIssues);

        Assert.Equal("builtin-storage-disk-io", issue.RuleId);
        Assert.True(issue.Suppressed);
    }

    /// <summary>
    /// ElevatesDayRisk（docs/archive/HISTORY.md #1）必須在低風險日精簡時保留，理由同 RuleId/Suppressed。
    /// **低風險日確實可能帶這個旗標**：被抑制的簽章不參與風險判定（ComputeRuleBasedRisk 跳過
    /// Suppressed），但旗標與趨勢升級照算——所以「命中重大規則但已抑制」的日子會是低風險日、
    /// 且帶著旗標。漏掉這個欄位，那些日子的「重大」標記與頻率報表依據會靜默消失。
    /// </summary>
    [Fact]
    public void 低風險日_保留ElevatesDayRisk旗標()
    {
        var record = LowRiskRecord();
        record.TopIssues[0].ElevatesDayRisk = true;
        record.TopIssues[0].Suppressed = true;

        var shaped = RecordStorageShaper.ForStorage(record);
        var issue = Assert.Single(shaped.TopIssues);

        Assert.True(issue.ElevatesDayRisk);
    }

    /// <summary>
    /// EventKey（Linux 完整簽章第五段）必須在低風險日精簡時保留，理由同 RuleId/Suppressed——
    /// 漏抄會讓命中規則的 Linux 事件在低風險日「同 program 不同規則」併回同一組
    /// （回饋十九輪批次B 查證抓到的既有 bug）。
    /// </summary>
    [Fact]
    public void 低風險日_保留EventKey()
    {
        var record = LowRiskRecord();
        record.TopIssues[0].EventKey = "ssh-bruteforce";

        var shaped = RecordStorageShaper.ForStorage(record);
        var issue = Assert.Single(shaped.TopIssues);

        Assert.Equal("ssh-bruteforce", issue.EventKey);
    }

    [Fact]
    public void 低風險日_Host與DeepDives原樣帶過()
    {
        var record = LowRiskRecord();
        record.Host = "SRV-01";

        var shaped = RecordStorageShaper.ForStorage(record);

        Assert.Equal("SRV-01", shaped.Host);
        Assert.Empty(shaped.DeepDives); // 低風險日從不觸發深析，恆為空
    }

    [Fact]
    public void 風險中以上_完全不精簡_含DeepDives()
    {
        var record = new DailyAnalysisRecord
        {
            Date = DateTime.Today,
            Host = "SRV-02",
            RiskLevel = "高",
            TopIssues = new List<LogIssueSignature>
            {
                new()
                {
                    LogName = "System", Source = "disk", EventId = 153, Count = 7,
                    Severity = IssueSeverity.Critical, Category = IssueCategory.Storage,
                    SampleMessages = new List<string> { "sample A", "sample B" },
                    KeyDetails = "相關帳號(2個): admin, guest"
                }
            },
            DeepDives = new List<CategoryDeepDive>
            {
                new()
                {
                    Category = IssueCategory.Storage,
                    Findings = new List<DeepDiveFinding>
                    {
                        new() { Problem = "磁碟壞軌", Impact = "資料遺失風險", LikelyCauses = new() { "硬碟老化" }, NextSteps = new() { "更換硬碟" } }
                    }
                }
            }
        };

        var shaped = RecordStorageShaper.ForStorage(record);

        Assert.Same(record, shaped); // 風險中以上直接回傳原物件，不建立副本
        var issue = Assert.Single(shaped.TopIssues);
        Assert.Equal(2, issue.SampleMessages.Count);
        Assert.Equal("相關帳號(2個): admin, guest", issue.KeyDetails);
        var deepDive = Assert.Single(shaped.DeepDives);
        Assert.Equal(IssueCategory.Storage, deepDive.Category);
        Assert.Single(deepDive.Findings);
    }

    [Fact]
    public void 低風險但無TopIssues時直接回傳原物件()
    {
        var record = new DailyAnalysisRecord { Date = DateTime.Today, RiskLevel = "低", TopIssues = new List<LogIssueSignature>() };

        var shaped = RecordStorageShaper.ForStorage(record);

        Assert.Same(record, shaped);
    }

    /// <summary>
    /// 反射式防護：低風險日精簡時，除了「刻意精簡」的 TopIssues 子欄位外，DailyAnalysisRecord 的
    /// 每一個頂層欄位都必須原樣保留。手動逐欄位複製的陷阱是「未來加欄位忘了複製 → 低風險日靜默掉資料」；
    /// 這個測試把每個頂層欄位設成非預設值後比對，任何被漏掉的欄位都會讓測試失敗（而不是等上線才發現）。
    /// </summary>
    [Fact]
    public void 低風險日精簡_除刻意精簡外的每個頂層欄位都保留()
    {
        var original = new DailyAnalysisRecord
        {
            RecordId = 4201, // immutable SQL query metadata; deliberately not part of the storage payload
            Date = new DateTime(2026, 7, 20),
            HostId = 42,
            Host = "SRV-REFLECT",
            LogSource = AnalysisLogSource.Netiq,
            LatestNetiqAttemptStatus = "success",
            PrtgBaselineRiskLevel = "低",
            PrtgBaselineRiskBasis = "netiq-rule",
            LatestNetiqAttemptAtUtc = new DateTime(2026, 7, 20, 0, 0, 0, DateTimeKind.Utc),
            RiskReview = new HistoricalRiskReview { Version = 1, Reason = "review" },
            ErrorCount = 3,
            WarningCount = 2,
            AuditEventCount = 1,
            TrendAlerts = new List<string> { "trend-alert" },
            CorrelationAlerts = new List<string> { "corr-alert" },
            TrendAlertRefs = new List<TrendAlertRef> { new() { Text = "trend-alert", IssueKey = "System|disk|153|Error" } },
            CorrelationAlertRefs = new List<CorrelationAlertRef> { new() { Text = "corr-alert", PatternId = "pattern-1" } },
            SuppressedTrendAlerts = new List<string> { "suppressed-trend" },
            SuppressedCorrelationAlerts = new List<string> { "suppressed-corr" },
            RiskLevel = "低",
            RiskBasis = "rule:disk EventId 153",
            HiddenIssueCount = 2,
            Headline = "headline",
            Brief = "brief",
            Summary = "summary",
            TrendAssessment = "assessment",
            Action = "action",
            AiAnalyzed = false,
            AiPending = true,
            AiDegradedAttempts = 2,
            ScreenedTailCount = 7,
            ScreeningNotes = new List<string> { "note" },
            ReportNotes = new List<string> { "report-note" },
            ReportFile = "report/path.txt",
            PrtgReportEvidenceFingerprint = "report-evidence-fingerprint",
            RiskReportPending = true,
            DataIncomplete = true,
            SecurityLogAvailable = false,
            UncoveredChecks = new List<string> { "uncovered" },
            WeeklyCheckup = new WeeklyCheckupResult { CheckupDate = new DateTime(2026, 7, 20), HasFindings = true, Conclusion = "wc" },
            DeepDives = new List<CategoryDeepDive> { new() { Category = IssueCategory.Storage } },
            ChannelsRead = new List<string> { "System", "Security" },
            DetailPruned = true,
            TopIssues = new List<LogIssueSignature> { new() { LogName = "System", Source = "disk", EventId = 153, Count = 1, SampleMessages = new() { "x" } } }
        };

        // fixture 自我檢查：每個頂層欄位都必須被上面設成「非預設值」，否則下面的比對對該欄位是盲的
        // （original 與 shaped 兩邊都是預設值，漏複製也比不出差異——ChannelsRead 曾因此漏網，
        //  見 2026-07-22 EventLogReader 遷移的修正）。新增欄位忘了加進這個 fixture 會在這裡先失敗。
        var defaults = new DailyAnalysisRecord();
        foreach (var prop in typeof(DailyAnalysisRecord).GetProperties())
        {
            // Transient immutable draft is JsonIgnore and intentionally never persisted by the shaper.
            if (prop.Name == nameof(DailyAnalysisRecord.PendingRiskReportDraft)) continue;
            var fixtureValue = prop.GetValue(original);
            var defaultValue = prop.GetValue(defaults);
            Assert.False(Equals(fixtureValue, defaultValue),
                $"fixture 的 {prop.Name} 仍是預設值——請在本測試的 original 物件裡設定非預設值，欄位保留比對才有效力");
            // 清單欄位的預設值是「新的空清單」：兩個空清單不是同一個物件，上面的 Equals 會把它當成非預設，
            // 之後的保留比對又是空對空——沒放內容的清單欄位漏複製也比不出來（已抑制的告警兩欄因此漏網）
            if (fixtureValue is System.Collections.ICollection collection)
                Assert.True(collection.Count > 0, $"fixture 的 {prop.Name} 是空集合——請放至少一筆，漏複製才比得出來");
        }

        var shaped = RecordStorageShaper.ForStorage(original);

        foreach (var prop in typeof(DailyAnalysisRecord).GetProperties())
        {
            // Transient immutable draft is JsonIgnore and intentionally never persisted by the shaper.
            if (prop.Name == nameof(DailyAnalysisRecord.PendingRiskReportDraft)) continue;
            if (prop.Name == nameof(DailyAnalysisRecord.TopIssues) || prop.Name == nameof(DailyAnalysisRecord.DetailPruned) ||
                prop.Name == nameof(DailyAnalysisRecord.RecordId))
            {
                continue; // TopIssues is intentionally shaped; RecordId is query-only; DetailPruned is DB-only.
            }

            var expected = prop.GetValue(original);
            var actual = prop.GetValue(shaped);
            Assert.Equal(expected, actual); // 欄位若被漏複製，shaped 會是預設值 → 失敗
        }

        // TopIssues 本身：筆數保留、samples 被精簡
        Assert.Equal(original.TopIssues.Count, shaped.TopIssues.Count);
        Assert.Empty(shaped.TopIssues[0].SampleMessages);
        Assert.Equal(0, shaped.RecordId); // assigning a new shape must not carry the old SQL row identity
    }

    [Fact]
    public void 低風險日_保留LoginFailureDetails且清空SampleMessages與KeyDetails()
    {
        var record = new DailyAnalysisRecord
        {
            Date = DateTime.Today,
            RiskLevel = "低",
            ErrorCount = 3,
            TopIssues = new List<LogIssueSignature>
            {
                new()
                {
                    LogName = "Security",
                    Source = "Microsoft-Windows-Security-Auditing",
                    EventId = 4625,
                    Count = 10,
                    Severity = IssueSeverity.High,
                    Category = IssueCategory.Security,
                    SampleMessages = new List<string> { "sample 1", "sample 2" },
                    KeyDetails = "相關帳號(1個): alice",
                    // 殘留判定命中會把 High 降 Medium 並清 ElevatesDayRisk，這一天因此幾乎必然
                    // 是低風險日、走精簡路徑——正是最需要保留這兩個旗標的時候（見 ForStorage 註解）
                    ResidualCredentialRetry = true,
                    ResidualCredentialBasis = "疑似殘留憑證重試：alice 自 WKS01 重複失敗 40 次（網路登入，密碼錯誤），近 7 天已重複出現",
                    LoginFailureDetails = new List<LoginFailureDetail>
                    {
                        new()
                        {
                            Account = "alice",
                            IsComputerAccount = false,
                            Source = "WKS01",
                            LogonType = 3,
                            ReasonCode = "bad_password",
                            Count = 10
                        }
                    }
                }
            }
        };

        var shaped = RecordStorageShaper.ForStorage(record);
        var issue = Assert.Single(shaped.TopIssues);

        Assert.Empty(issue.SampleMessages);
        Assert.Null(issue.KeyDetails);
        // 跨日關聯（CorrelationAnalyzer 讀 previousDay.TopIssues）與詳情頁徽章都靠這兩個旗標；
        // 漏抄的話昨天已判定殘留的 4625 明天照樣被當成暴力破解錨點。
        Assert.True(issue.ResidualCredentialRetry);
        Assert.Contains("疑似殘留憑證重試：alice", issue.ResidualCredentialBasis);
        var detail = Assert.Single(issue.LoginFailureDetails!);
        Assert.Equal("alice", detail.Account);
        Assert.False(detail.IsComputerAccount);
        Assert.Equal("WKS01", detail.Source);
        Assert.Equal(3, detail.LogonType);
        Assert.Equal("bad_password", detail.ReasonCode);
        Assert.Equal(10, detail.Count);
    }

    private static DailyAnalysisRecord LowRiskRecord() => new()
    {
        Date = DateTime.Today,
        RiskLevel = "低",
        ErrorCount = 3,
        TopIssues = new List<LogIssueSignature>
        {
            new()
            {
                LogName = "System", Source = "disk", EventId = 153, Count = 7,
                Severity = IssueSeverity.Critical, Category = IssueCategory.Storage,
                FirstSeen = "01:00", LastSeen = "05:00",
                DistinctMessageCount = 4, HistoryDailyAverage = 3.5, DaysSeenInHistory = 5,
                SampleMessages = new List<string> { "sample A", "sample B", "sample C" },
                KeyDetails = "相關帳號(2個): admin, guest"
            }
        }
    };
}
