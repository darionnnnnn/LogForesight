using LogForesight.Web.Models.Dto;

namespace LogForesight.Web.Services;

/// <summary>組結論句需要的輸入；全部是已算好的數字</summary>
public sealed record ReportVerdictInput(
    string Scope, bool CoverageNoData, bool NothingVisible, HandlingTodoDto Handling,
    int Days, int DailyHighRiskHosts, int? HighRiskDaysDelta, string? ComparisonLabel,
    bool OutOfRetention, bool PartiallyOutOfRetention, bool PartiallyNoData, bool ComparisonNoData, int MissingHostDays, bool Lagging, string? DataThrough);

/// <summary>報表總覽的結論句（docs/WEB-SPEC.md §9.6）。畫面與「問這頁」共用，固定規則組句、不呼叫 AI</summary>
public static class ReportVerdict
{
    public const string OutOfRetentionText = "比較期間的資料已超過保留期，對比數字不具參考價值";
    public const string PartialRetentionText = "比較期間有一部分早於保留期，那段的資料已被清除，對比數字會偏低";
    public const string PartialDataText = "比較期間有一部分還沒有資料，先不比較增減";
    public const string NoComparisonDataText = "比較期間沒有資料，先不比較增減";

    /// <summary>比較期間的叫法：卡片與小字共用</summary>
    public static string PeriodLabel(string comparisonMode, int days) =>
        comparisonMode == "yoy" ? "去年同期" : days == 1 ? "前一天" : $"前 {days} 天";

    /// <summary>「還沒有資料」要兩個條件都成立：排程還沒跑完時完整度是「沒有資料」，但已收到的風險照樣有筆數</summary>
    public static bool NoData(bool coverageNoData, int total) => coverageNoData && total == 0;

    public static ReportVerdictDto Build(ReportVerdictInput i)
    {
        var verdict = new ReportVerdictDto();
        var open = i.Handling.OpenCount;
        var left = open + i.Handling.InProgressCount;
        var total = i.Handling.TotalCount;
        var noData = NoData(i.CoverageNoData, total);
        var scopeName = i.Scope switch
        {
            HandlingHistoryQueryService.HandlingScopes.Unresolved => "未結案",
            HandlingHistoryQueryService.HandlingScopes.Open => "未處理",
            HandlingHistoryQueryService.HandlingScopes.Unassigned => "未指派",
            _ => null
        };
        void Say(string text, bool alert = false) => verdict.Lead.Add(new ReportVerdictPartDto { Text = text, Alert = alert });
        // 有逾期才接後半句；逾期那幾個字另成一段，畫面標紅並連到明細
        void SayLeft(string head)
        {
            if (i.Handling.OverdueCount == 0) { Say(head + "。"); return; }
            Say(head + "，其中 ");
            Say($"{i.Handling.OverdueCount:N0} 筆逾期", alert: true);
            Say("。");
        }

        if (noData) Say("這段期間還沒有資料，看不出有沒有風險。");
        else if (i.NothingVisible) Say("目前的顯示設定沒有列出任何風險等級。");
        else if (scopeName != null)
        {
            if (total == 0) Say($"沒有符合「{scopeName}」的風險。");
            else if (left == 0) Say($"符合「{scopeName}」的 {total:N0} 筆風險都處理完了。");
            else SayLeft($"符合「{scopeName}」的風險有 {left:N0} 筆沒結案");
        }
        else if (total == 0) Say("這段期間沒有主機出現風險。");
        else if (left == 0) Say($"這段期間的 {total:N0} 筆風險都處理完了。");
        else if (i.Handling.OverdueCount > 0) SayLeft($"還有 {left:N0} 筆風險沒結案");
        else if (open == total) Say($"{total:N0} 筆風險都還沒處理。");
        // 「還沒開始處理」不能寫成「沒人處理」：未處理的日子可能已經指派了人
        else if (open == left) Say($"還有 {left:N0} 筆風險沒結案，都還沒開始處理。");
        else if (open > 0) Say($"還有 {left:N0} 筆風險沒結案，其中 {open:N0} 筆還沒開始處理。");
        else Say($"還有 {left:N0} 筆風險沒結案，都在處理中。");

        // 沒有資料或全部藏起來時，增減與天天高風險都沒有意義
        if (!noData && !i.NothingVisible)
        {
            if (i.DailyHighRiskHosts > 0) verdict.Notes.Add($"{i.DailyHighRiskHosts:N0} 台主機幾乎天天高風險");
            if (i.OutOfRetention) verdict.Notes.Add(OutOfRetentionText);
            // 一筆都沒有時沒有「對比數字會偏低」可言，排在「一部分早於保留期」前面
            else if (i.ComparisonNoData) verdict.Notes.Add(NoComparisonDataText);
            else if (i.PartiallyOutOfRetention) verdict.Notes.Add(PartialRetentionText);
            else if (i.PartiallyNoData) verdict.Notes.Add(PartialDataText);
            else if (i.HighRiskDaysDelta is { } delta) verdict.Notes.Add(Comparison(delta, i.ComparisonLabel!));
        }

        if (i.MissingHostDays > 0) verdict.DataNotes.Add($"有 {i.MissingHostDays:N0} 筆每日資料沒收到或不完整，實際可能更多");
        if (i.Lagging && DateTime.TryParse(i.DataThrough, out var through)) verdict.DataNotes.Add($"資料只到 {through:MM'/'dd}");
        return verdict;
    }

    /// <summary>和「高風險」卡片同一個欄位、同一個數字，不另訂「差不多」的門檻</summary>
    private static string Comparison(int delta, string label) =>
        delta == 0 ? $"高風險和{label}一樣多"
            : $"高風險比{label}{(delta > 0 ? "多" : "少")} {Math.Abs(delta):N0} 筆";

    /// <summary>高風險天數達期間八成（期間至少 5 天）的主機數；吃完整排行，不只前幾名</summary>
    public static int DailyHighRiskHosts(IEnumerable<DashboardHostDto> ranked, int days) =>
        days < 5 ? 0 : ranked.Count(h => h.HighRiskDays * 5 >= days * 4);
}
