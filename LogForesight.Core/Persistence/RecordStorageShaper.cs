namespace LogForesight.Core.Persistence;

/// <summary>
/// 分析紀錄的儲存前整形規則：純函數，確保「無風險日精簡策略」只有一份定義
/// （docs/DB-SPEC.md 一致性機制 #4：精簡策略單點化）。
/// </summary>
internal static class RecordStorageShaper
{
    /// <summary>
    /// 無風險（低）日的精簡策略：全部簽章的次數/嚴重度/趨勢數字/發生時段完整保留
    /// （這些正是 TrendAnalyzer 計算 14 日平均與「首次出現」判定所需的基準，不可省略），
    /// 只省略體積最大的範例訊息與帳號/IP 彙總——這兩者在無風險日對基準判斷沒有價值，
    /// 需要時原始內容仍在 Sentinel／本機 Event Log 裡查得到。
    /// 風險「中」以上的日子維持完整紀錄不精簡（報告與後續調查需要範例訊息佐證）。
    /// </summary>
    public static DailyAnalysisRecord ForStorage(DailyAnalysisRecord record)
    {
        if (record.RiskLevel != RiskLevels.Low || record.TopIssues.Count == 0)
        {
            return record;
        }

        return Compact(record);
    }

    /// <summary>
    /// 精簡投影本身（不看風險等級）：<see cref="ForStorage"/> 對低風險日套用它；工作流父指紋對**每一筆**都以它計算——
    /// 同一筆紀錄的風險等級會在寫入後跨界（PRTG finding 把低風險日上調、事後複核下調），指紋若跟著「當下是不是低」
    /// 決定要不要精簡，記憶體裡的完整內容與資料庫裡寫入當下的形狀就會算出不同指紋。冪等：對精簡過的紀錄再套一次內容不變。
    /// </summary>
    public static DailyAnalysisRecord Compact(DailyAnalysisRecord record)
    {
        return new DailyAnalysisRecord
        {
            Date = record.Date,
            LogSource = record.LogSource,
            LatestNetiqAttemptStatus = record.LatestNetiqAttemptStatus,
            LatestNetiqAttemptAtUtc = record.LatestNetiqAttemptAtUtc,
            // The immutable decision manifest is parent-level metadata needed to validate later PRTG supplements.
            HostId = record.HostId,
            Host = record.Host,
            ErrorCount = record.ErrorCount,
            WarningCount = record.WarningCount,
            AuditEventCount = record.AuditEventCount,
            TrendAlerts = record.TrendAlerts,
            CorrelationAlerts = record.CorrelationAlerts,
            // 告警的結構化對應與「已抑制的告警」：體積只有文字與鍵，而且**正是低風險日最需要它們的時候**——
            // 告警被抑制後那一天通常就降成低風險，漏抄的話詳情頁「已抑制的告警」在這些日子是空的
            // （抑制關的是「要不要吵」不是「要不要記」），告警也點不到對應的問題、模式說明與「抑制此模式」出口消失；
            // PRTG 佐證判定與歷史風險複核同樣讀這幾欄。
            TrendAlertRefs = record.TrendAlertRefs,
            CorrelationAlertRefs = record.CorrelationAlertRefs,
            SuppressedTrendAlerts = record.SuppressedTrendAlerts,
            SuppressedCorrelationAlerts = record.SuppressedCorrelationAlerts,
            RiskLevel = record.RiskLevel,
            PrtgBaselineRiskLevel = record.PrtgBaselineRiskLevel,
            PrtgBaselineRiskBasis = record.PrtgBaselineRiskBasis,
            RiskReview = record.RiskReview,
            RiskBasis = record.RiskBasis,
            Headline = record.Headline,
            Brief = record.Brief,
            Summary = record.Summary,
            TrendAssessment = record.TrendAssessment,
            Action = record.Action,
            AiAnalyzed = record.AiAnalyzed,
            // AiPending（docs/archive/FEEDBACK-12-PLAN.md §3.5）：低風險日仍可能是「AI 排隊中」的暫代紀錄
            // （尾巴事件夠多時 needsAi 仍為 true），漏抄這個欄位會讓它在精簡後靜默重置為 false，
            // 排隊中的紀錄會被誤判成「AI 已定案不需要」——這是本檔逐欄手抄模式最容易踩的地雷
            // （同 FakeHostStore/FakeSentinelStore 曾漏欄的教訓）
            AiPending = record.AiPending,
            ScreenedTailCount = record.ScreenedTailCount,
            ScreeningNotes = record.ScreeningNotes,
            ReportFile = record.ReportFile,
            PrtgReportEvidenceFingerprint = record.PrtgReportEvidenceFingerprint,
            RiskReportPending = record.RiskReportPending,
            DataIncomplete = record.DataIncomplete,
            SecurityLogAvailable = record.SecurityLogAvailable,
            UncoveredChecks = record.UncoveredChecks,
            ReportNotes = record.ReportNotes,  // AI 段的報告說明；漏抄會讓精簡後的低風險日報告少掉來源說明
            ChannelsRead = record.ChannelsRead,  // 趨勢基準的頻道覆蓋判斷（ChannelCoverage.WasRead）依賴它，
                                                 // 漏掉會讓低風險日被當成舊紀錄、新頻道的暖身永遠結束不了
            AiDegradedAttempts = record.AiDegradedAttempts,  // 不進 ContentJson，但精簡後的物件要與原物件一致
            HiddenIssueCount = record.HiddenIssueCount,  // 批次寫入時恆為 0（只有 Web 的 RecordRepository
                                                          // 讀取當下會設定），複製只是維持欄位完整性
            WeeklyCheckup = record.WeeklyCheckup,
            DeepDives = record.DeepDives,       // 低風險日恆為空清單（該日從不觸發深析），原樣帶過即可
            TopIssues = record.TopIssues.Select(i => new LogIssueSignature
            {
                LogName = i.LogName,
                Source = i.Source,
                EventId = i.EventId,
                EntryType = i.EntryType,
                // Linux 完整簽章第五段（回饋十九輪批次B）：漏抄會讓低風險日的 Linux 規則命中
                // 精簡後遺失 EventKey，「同 program 不同規則」併回同一組——同 KnownIssue/RuleId
                // 那一類「新增欄位漏抄進精簡投影」的既有教訓
                EventKey = i.EventKey,
                PrtgPresenceSourceAsOf = i.PrtgPresenceSourceAsOf,
                PrtgPresenceDeviceStatusAsOf = i.PrtgPresenceDeviceStatusAsOf,
                PrtgPresenceSourceAuthorityFingerprint = i.PrtgPresenceSourceAuthorityFingerprint,
                PrtgPresenceMappingFingerprint = i.PrtgPresenceMappingFingerprint,
                PrtgPresenceInventoryFingerprint = i.PrtgPresenceInventoryFingerprint,
                SourceObservations = SourceEvidence.BoundObservations(i.SourceObservations, out var sourceEvidenceTruncated),
                SourceObservationsTruncated = i.SourceObservationsTruncated || sourceEvidenceTruncated,
                Count = i.Count,
                FirstSeen = i.FirstSeen,
                LastSeen = i.LastSeen,
                SampleMessages = new List<string>(),       // 精簡：體積大戶，無風險日的基準用不到
                DistinctMessageCount = i.DistinctMessageCount,
                KeyDetails = null,                          // 精簡：同上
                // 結構化帳號欄位（docs/archive/FEEDBACK-37-PLAN.md 批次E）：比照 KeyDetails 設為 null／false 不保留。
                // 4740 交叉比對只用「當日記憶體中的簽章」，不讀歷史紀錄的這個欄位（歷史紀錄只被用來查跨日重現，
                // 那條路徑用的是登入失敗明細 LoginFailureDetails，不是 KeyAccounts），
                // 所以精簡掉不影響判定，而 200 個帳號是體積大戶。
                KeyAccounts = null,
                KeyIps = null,
                // 登入失敗明細（A1）：跨日比對依賴此欄位，已分組封頂 50 組體積受控，完整保留不精簡
                LoginFailureDetails = i.LoginFailureDetails,
                LoginFailureTotalCount = i.LoginFailureTotalCount,
                LoginFailureDetailsTruncated = i.LoginFailureDetailsTruncated,
                // 殘留憑證判定結果（A3／A4）同樣必須保留，且**正是低風險日最需要它的時候**：
                // 判定命中會把 High 降成 Medium 並清掉 ElevatesDayRisk，這一天因此幾乎必然
                // 被判為低風險日、走這條精簡路徑。漏抄的話跨日關聯（CorrelationAnalyzer 讀
                // previousDay.TopIssues）會把昨天已判定殘留的 4625 當成暴力破解錨點，
                // 【跨日入侵鏈】【暴力破解→RDP 得手】的誤報一個都不會消掉；詳情頁的徽章與
                // 判定依據也會在最該顯示的那些日子整批消失。
                ResidualCredentialRetry = i.ResidualCredentialRetry,
                ResidualCredentialBasis = i.ResidualCredentialBasis,
                Category = i.Category,
                Severity = i.Severity,
                // 低風險日仍可能帶「重大」旗標：被抑制的簽章不拉高風險（見 ComputeRuleBasedRisk）
                // 但旗標照算，趨勢層的升級同理——漏掉這個欄位，那些日子的重大標記與頻率報表
                // 依據會靜默消失（與下方 RuleId/Suppressed 同一個理由）
                ElevatesDayRisk = i.ElevatesDayRisk,
                KnownIssue = i.KnownIssue,
                RuleId = i.RuleId,
                Suppressed = i.Suppressed,
                Trend = i.Trend,
                PreviousDayCount = i.PreviousDayCount,
                HistoryDailyAverage = i.HistoryDailyAverage,
                DaysSeenInHistory = i.DaysSeenInHistory
            }).ToList()
        };
    }
}
