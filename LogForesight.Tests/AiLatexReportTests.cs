using LogForesight.Core.Analysis;
using LogForesight.Core.Configuration;
using LogForesight.Core.Models;
using Xunit;

namespace LogForesight.Tests;

/// <summary>從原始回覆字串走真的 AIService，看風險報告與體檢報告裡的 LaTeX 換好了沒有</summary>
[Collection("KnownIssueCatalogState")]
public class AiLatexReportTests
{
    // 反斜線只寫一個與寫兩個（JSON 原文）
    private const string Single = """甲 $\rightarrow$ 乙 $\times$ 丙 $\leq$ 丁 $\\rightarrow$""";
    private const string Want = "甲 → 乙 × 丙 ≤ 丁 →";

    private static AIService Ai(FakeAiServer server) =>
        new(new AiSettings { BaseUrl = server.BaseUrl, RetryCount = 1, RetryDelaySeconds = 1, TimeoutSeconds = 30 }, NullAiRequestGate.Instance);

    [Fact]
    public async Task 風險報告的LaTeX換成一般字元()
    {
        using var server = new FakeAiServer("{\"analyses\":[{\"problem\":\"" + Single + "\",\"likely_causes\":[\"a\"],\"impact\":\"b\",\"next_steps\":[\"c\"]}]}");
        var issue = new LogIssueSignature
        {
            LogName = "System", Source = "zzz-unknown", EventId = 9999, EntryType = LogEntryType.Error, Count = 3,
            FirstSeen = "01:00", LastSeen = "02:00", Category = IssueCategory.Other, Severity = IssueSeverity.High
        };
        var record = new DailyAnalysisRecord
        {
            Date = DateTime.Today, Host = "h", RiskLevel = "高", AiAnalyzed = true,
            TopIssues = new List<LogIssueSignature> { issue }, Summary = "s"
        };

        var draft = await new RiskReportService(Ai(server), new FakeReportSink()).PrepareAsync(record, new List<EventLogEntryData>());

        Assert.Contains(Want, draft.Content);
    }

    [Fact]
    public async Task 體檢報告的LaTeX換成一般字元()
    {
        using var server = new FakeAiServer("{\"conclusion\":\"" + Single + "\"}");
        var sink = new FakeReportSink();
        var reader = new FakeReader(new List<DailyAnalysisRecord> { new() { Date = DateTime.Today, RiskLevel = "高" } });

        await new WeeklyCheckupService(Ai(server), reader, sink).RunAsync(DateTime.Today, 7);

        Assert.Contains(Want, sink.LastContent);
    }
}
