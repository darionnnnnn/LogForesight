using LogForesight.Core.Analysis;
using LogForesight.Web.Controllers.Api;
using LogForesight.Web.Models;
using LogForesight.Web.Models.Dto;

namespace LogForesight.Web.Services;

/// <summary>
/// 問題查詢「問這頁」：只處理「依問題」檢視——只有它有全部結果的總數，其他檢視只交得出目前這一頁，
/// AI 會把「這頁沒有」說成「沒有」。條件解析與查詢和 <c>GET api/records/by-issue</c> 是同一條路。
/// </summary>
public sealed class RecordsQuestionBriefer : PageQuestionBriefer
{
    /// <summary>帶最前面的幾個問題（暫定）</summary>
    internal const int TopIssues = 20;

    private readonly RecordListQueryService _list;

    public RecordsQuestionBriefer(RecordListQueryService list) => _list = list;

    protected override string PageCode => "records";
    protected override string PageName => "問題查詢";

    /// <summary>檢視方式只在網址上，不是查詢端點的參數</summary>
    private sealed class ViewQuery
    {
        public string? View { get; set; }
    }

    protected override PageBriefData Read(string query)
    {
        if (QueryStringParsing.Bind<ViewQuery>(query).View != FindCatalogs.ViewCodes[RecordView.ByIssue])
            throw DomainException.Validation("只有依問題可以問，請先切換到「依問題」檢視。");

        var request = RecordsController.BuildRequest(QueryStringParsing.Bind<RecordQuery>(query), RecordView.ByIssue);
        request.Page = 1;
        request.PageSize = TopIssues;
        var result = _list.SearchByIssue(request);

        var data = new PageBriefData();
        data.Fact("期間", $"{Day(request.From) ?? "最早的紀錄"}～{Day(request.To) ?? "昨天"}");
        data.Fact("條件", Conditions(request));
        data.Fact("排序", SortText(request));
        data.Fact("符合條件的問題", result.Total);
        data.Fact("受影響主機（不重複）", result.DistinctHostCount);
        if (result.MutedIssueCount > 0) data.Fact("靜音中、沒有列出的問題", result.MutedIssueCount);
        data.List("問題清單", result.Items.Select(Row), result.Total);
        return data;
    }

    private static string Row(IssueGroupDto issue)
    {
        var row = $"{PageBriefData.Clean(issue.IssueLabel, 120)}：{IssueCategoryNames.Zh(issue.Category)}" +
                  $"、嚴重度{AiPromptParts.SeverityText(issue.MaxSeverity)}{(issue.ElevatesDayRisk ? "（重大）" : "")}" +
                  $"、主機 {PageBriefData.Number(issue.HostCount)} 台（未處理 {PageBriefData.Number(issue.UnhandledCount)}、處理中 {PageBriefData.Number(issue.InProgressCount)}" +
                  $"、已處理 {PageBriefData.Number(issue.ResolvedCount)}、預設不處理 {PageBriefData.Number(issue.DefaultIgnoredCount)}）" +
                  $"、總次數 {PageBriefData.Number(issue.TotalCount)}、出現 {issue.ActiveDays}/{issue.PeriodDays} 天、最近出現 {issue.LastSeen}";
        if (issue.Handlers.Count > 0) row += $"、處理人 {PageBriefData.Clean(string.Join("、", issue.Handlers.Select(h => h.DisplayName)), 60)}";
        return Explained(row, issue.PlainExplanation);
    }

    private static string? Day(DateTime? date) => date?.ToString("yyyy-MM-dd");

    private static string Conditions(RecordSearchRequest request)
    {
        var parts = new List<string>();
        void Add(string label, IEnumerable<string>? values)
        {
            if (values?.ToList() is { Count: > 0 } list) parts.Add($"{label} {PageBriefData.Clean(string.Join("、", list), 80)}");
        }
        if (request.HostIds != null) parts.Add($"指定主機 {request.HostIds.Count} 台");
        if (request.GroupIds != null) parts.Add($"指定主機群組 {request.GroupIds.Count} 個");
        Add("問題嚴重度", request.RiskLevels);
        Add("風險類型", request.Categories?.Select(IssueCategoryNames.Zh));
        Add("處理狀態", request.Statuses?.Select(RecordListQueryService.HandlingStatusText));
        if (!string.IsNullOrWhiteSpace(request.Severity)) Add("嚴重度", new[] { AiPromptParts.SeverityText(request.Severity) });
        if (request.EventId is { } eventId) parts.Add($"Event ID {eventId}");
        if (!string.IsNullOrWhiteSpace(request.Source)) Add("來源", new[] { request.Source });
        if (request.Unassigned) parts.Add("只看未指派");
        return parts.Count == 0 ? "沒有其他條件" : string.Join("；", parts);
    }

    /// <summary>名稱同畫面的排序選單與表頭；認不得的排序鍵，服務也是用預設排序</summary>
    private static string SortText(RecordSearchRequest request)
    {
        var (name, high, low) = request.SortKey switch
        {
            "severity" => ("嚴重度", "高", "低"),
            "hostCount" => ("主機數", "多", "少"),
            "dayCount" => ("出現天數", "多", "少"),
            "totalCount" => ("總次數", "多", "少"),
            "lastSeen" => ("最近出現", "新", "舊"),
            _ => (string.Empty, string.Empty, string.Empty)
        };
        if (name.Length == 0) return "預設（嚴重度高的在前，其次是主機數、總次數）";
        return request.Ascending ? $"{name} {low}到{high}" : $"{name} {high}到{low}";
    }
}
