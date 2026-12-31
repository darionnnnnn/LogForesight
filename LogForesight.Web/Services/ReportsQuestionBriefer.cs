using LogForesight.Core.Analysis;
using LogForesight.Core.Models;
using LogForesight.Web.Controllers.Api;
using LogForesight.Web.Models;
using LogForesight.Web.Models.Dto;

namespace LogForesight.Web.Services;

/// <summary>
/// 報表「問這頁」：只帶目前頁籤的內容，頁籤以網址參數 <c>view</c> 表示（同 reports-common.js），
/// 其餘參數與 <c>GET api/reports/summary</c> 相同；三個頁籤各用該頁籤端點的服務。
/// </summary>
public sealed class ReportsQuestionBriefer : PageQuestionBriefer
{
    private readonly ReportService _reports;
    private readonly ReportEffectivenessService _effectiveness;
    private readonly ReportCategoryTrendService _categoryTrend;
    private readonly ISystemSettingsService _settings;

    public ReportsQuestionBriefer(ReportService reports, ReportEffectivenessService effectiveness,
        ReportCategoryTrendService categoryTrend, ISystemSettingsService settings)
    {
        _reports = reports;
        _effectiveness = effectiveness;
        _categoryTrend = categoryTrend;
        _settings = settings;
    }

    protected override string PageCode => "reports";
    protected override string PageName => "報表";

    private sealed class ReportsQuery
    {
        public string? View { get; set; }
        public string? From { get; set; }
        public string? To { get; set; }
        public string? HandlingScope { get; set; }
        public string? Compare { get; set; }
    }

    protected override PageBriefData Read(string query)
    {
        var q = QueryStringParsing.Bind<ReportsQuery>(query);
        var (from, to) = ReportsController.ParseReportRange(q.From, q.To);
        return q.View switch
        {
            null or "overview" => Overview(_reports.GetSummary(from, to, q.HandlingScope, q.Compare)),
            "effectiveness" => Effectiveness(_effectiveness.Get(from, to)),
            "category" => CategoryTrend(_categoryTrend.Get(from, to)),
            _ => throw DomainException.Validation("沒有這個報表頁籤。")
        };
    }

    // ── 總覽 ──────────────────────────────────────────────────────────

    private PageBriefData Overview(ReportSummaryDto dto)
    {
        var data = Begin("總覽", dto.From, dto.To);
        var all = dto.HandlingScope == HandlingHistoryQueryService.HandlingScopes.All;
        data.Fact("顯示範圍", dto.HandlingScope switch
        {
            HandlingHistoryQueryService.HandlingScopes.Unresolved => "只看未結案",
            HandlingHistoryQueryService.HandlingScopes.Open => "只看未處理",
            HandlingHistoryQueryService.HandlingScopes.Unassigned => "只看未指派",
            _ => "全部"
        });
        data.Fact("比較對象", dto.ComparisonMode == "yoy" ? "去年同期" : "前一期（往前同樣長的期間）");
        data.Fact("畫面上的結論", string.Concat(dto.Verdict.Lead.Select(p => p.Text)));
        if (dto.Verdict.Notes.Count > 0) data.Fact("結論下的說明", string.Join("；", dto.Verdict.Notes));
        if (dto.Verdict.DataNotes.Count > 0) data.Fact("資料狀況（缺資料含「沒收到」與「不完整」兩種）", string.Join("；", dto.Verdict.DataNotes));
        data.Fact("監控主機數", dto.TotalHosts);
        var incomparable = IncomparableReason(dto);
        Compared(data, "高風險日", dto.Kpi.HighRiskDays, dto.HighRiskDaysDelta, incomparable);
        Compared(data, "受影響主機", dto.Kpi.AffectedHosts, dto.AffectedHostsDelta, incomparable);
        data.Fact("未結案風險日", dto.Handling.OpenCount + dto.Handling.InProgressCount);
        data.Fact("未處理的風險日", dto.Handling.OpenCount);
        data.Fact("處理中的風險日", dto.Handling.InProgressCount);
        data.Fact("逾期的風險日", dto.Handling.OverdueCount);
        // 其他範圍已把結案的抽掉，畫面不顯示處理進度
        if (all)
        {
            data.Fact("已處理的風險日（含不處理、誤報、已知雜訊）", dto.Handling.ResolvedCount);
            data.Fact("高、中風險日合計", dto.Handling.TotalCount);
        }
        else
            data.Note("問題排行不受「顯示範圍」影響，列的是全部風險日的問題。");
        data.Fact("資料完整度", dto.Coverage.NoData ? "無資料"
            : dto.Coverage.MissingHostDays > 0 ? $"缺 {PageBriefData.Number(dto.Coverage.MissingHostDays)} 個主機日" : "完整");
        if (dto.ConcludedIssueCount > 0) data.Fact("已有結論、沒有列在問題排行的", dto.ConcludedIssueCount);
        if (dto.MutedIssueCount > 0) data.Fact("靜音中、沒有列在問題排行的", dto.MutedIssueCount);
        if (dto.Others is { } hosts)
            data.Fact("主機排行沒有列出的主機", $"{PageBriefData.Number(hosts.HostCount)} 台，合計高風險日 {PageBriefData.Number(hosts.HighRiskDays)}、中風險日 {PageBriefData.Number(hosts.MediumRiskDays)}");
        if (dto.Coverage.Lagging) data.Note($"資料落後，最新只到 {dto.Coverage.DataThrough}。");
        if (dto.IssueStatsPending) data.Note(dto.IssueStatsPendingHint ?? "問題統計整理中，數字可能不完整。");
        NoteHiddenRisks(data, _settings);

        data.List("問題排行（分數高的在前）", dto.IssueRanking.Select(i => IssueRow(i, dto.PreviousIssuesComparable)), dto.RankedIssueCount);
        data.List("主機排行（高風險日多的在前）", dto.HostRanking.Select(HostRow), dto.RankedHostCount);
        data.List("每日風險（新的在前）", dto.Trend.AsEnumerable().Reverse().Select(d =>
            $"{d.Date}：高風險 {PageBriefData.Number(d.HighRisk)}、中風險 {PageBriefData.Number(d.MediumRisk)}"), dto.Trend.Count, "天");
        return data;
    }

    /// <summary>
    /// 「前期」欄要寫的原因，能比時 null。能不能比由 <see cref="ReportService"/> 決定，這裡只說明是哪一種。
    /// 順序與結論句下的說明相同：整段超過保留期、完全沒有資料、一部分早於保留期、只有一部分有資料。
    /// 整段超過保留期排最前面：每日清除跑過後，那段同時也沒有紀錄。
    /// </summary>
    private static string? IncomparableReason(ReportSummaryDto dto)
    {
        if (dto.ComparisonLabel != null) return null;
        if (dto.ComparisonOutOfRetention) return Because(ReportVerdict.OutOfRetentionText);
        if (dto.ComparisonNoData) return Because(ReportVerdict.NoComparisonDataText);
        if (dto.ComparisonPartiallyOutOfRetention) return Because(ReportVerdict.PartialRetentionText);
        if (dto.ComparisonPartiallyNoData) return Because(ReportVerdict.PartialDataText);
        // 剩下的兩種（本期沒有資料、風險等級全部隱藏）就是結論句說的那一句
        return Because(string.Concat(dto.Verdict.Lead.Select(p => p.Text)).TrimEnd('。'));

        static string Because(string reason) => $"不能比較：{reason}";
    }

    /// <summary>本期、前期與增減；模型不必自己算。不能比時只給本期與原因，前期數字不給，免得模型自己相減</summary>
    private static void Compared(PageBriefData data, string label, int current, int? delta, string? incomparable)
    {
        data.Fact(label, current);
        if (delta is not { } diff)
        {
            data.Fact($"{label}（前期）", incomparable!);
            return;
        }
        var previous = current - diff;
        data.Fact($"{label}（前期）", previous);
        if (previous == 0) return;
        data.Fact($"{label}與前期相比", diff == 0 ? "持平"
            : $"{(diff > 0 ? "增加" : "減少")} {PageBriefData.Number(Math.Abs(diff))}（{Percent((double)diff / previous)}%）");
    }

    // ── 處理成效 ──────────────────────────────────────────────────────

    private PageBriefData Effectiveness(ReportEffectivenessDto dto)
    {
        var data = Begin("處理成效", dto.From, dto.To);
        data.Fact("未結案風險日", dto.UnresolvedTotal);
        var inHandlers = dto.Unresolved.InHandlers;
        var pending = dto.Unresolved.PendingDispatch;
        data.Fact("在處理人手上的主機日", inHandlers.HostDays);
        data.Fact("進行中交辦", $"{PageBriefData.Number(inHandlers.Cases)} 項{(inHandlers.OldestDays is { } days ? $"，最舊 {days} 天" : "")}");
        if (!pending.TooLarge)
        {
            data.Fact("待派的主機日", pending.HostDays ?? 0);
            data.Fact("不需處理的主機日", dto.Unresolved.NotNeeded.HostDays ?? 0);
        }
        else if (pending.UnsplitReason == "permission")
            data.Fact("待派與不需處理合計的主機日", dto.UnresolvedTotal - inHandlers.HostDays);
        else
            data.Note("期間太長，待派與不需處理的主機日無法拆開，縮短期間就看得到。");

        var recurrence = dto.Recurrence;
        data.Fact("結案後再發生", $"{PageBriefData.Number(recurrence.Recurred)} 組");
        data.Fact("觀察期滿沒有再發生", $"{PageBriefData.Number(recurrence.NotRecurred)} 組");
        data.Fact("仍在觀察期", $"{PageBriefData.Number(recurrence.Observing)} 組");
        data.Fact("再發生率", recurrence.Rate is { } rate ? $"{Percent(rate)}%" : "期間內沒有修好的問題可以評估");
        NoteDefinition("各時段的處理狀態", dto.Definitions.Resolution);
        NoteDefinition("未結案帳齡", dto.Definitions.Aging);
        NoteDefinition("再發生率", dto.Definitions.Recurrence);

        data.List($"未結案帳齡（算到 {dto.AsOf}）", dto.Aging.Select(a => $"{a.Label} 天：{PageBriefData.Number(a.Count)} 個風險日"), dto.Aging.Count, "段");
        // 服務只給前 10 名，不知道總數
        data.List("結案後再發生的問題（次數多的在前）", recurrence.TopRecurring.Select(i =>
            $"{PageBriefData.Clean(i.Label, 120)}：修好的主機 {PageBriefData.Number(i.HostCount)} 台、再發生 {PageBriefData.Number(i.RecurredCount)} 台"), null);
        data.List("各時段的處理狀態（新的在前）", dto.Buckets.AsEnumerable().Reverse().Select(b =>
            $"{Period(b)}：已處理 {PageBriefData.Number(b.Resolved)}、處理中 {PageBriefData.Number(b.InProgress)}、未處理 {PageBriefData.Number(b.Open)}、合計 {PageBriefData.Number(b.Total)}"),
            dto.Buckets.Count, "段");
        return data;

        void NoteDefinition(string name, string text)
        {
            if (!string.IsNullOrWhiteSpace(text)) data.Note($"{name}是{text}");
        }
    }

    // ── 問題類型 ──────────────────────────────────────────────────────

    private PageBriefData CategoryTrend(ReportCategoryTrendDto dto)
    {
        var data = Begin("問題類型", dto.From, dto.To);
        data.Note("單位是「問題日」：同一台主機在同一天出現的每個問題，各算一次。");
        foreach (var row in dto.Rows) data.Fact($"{IssueCategoryNames.Zh(row.Category)}合計", $"{PageBriefData.Number(row.Total)} 個問題日");
        if (dto.Rows.Count == 0) data.Note("這段期間沒有問題。");
        data.List("各時段（新的在前）", dto.Buckets.Select((bucket, i) =>
                $"{Period(bucket)}：{string.Join("、", dto.Rows.Select(r => $"{IssueCategoryNames.Zh(r.Category)} {PageBriefData.Number(r.Cells[i])}"))}")
            .Reverse(), dto.Buckets.Count, "段");
        return data;
    }

    private static PageBriefData Begin(string tab, string from, string to)
    {
        var data = new PageBriefData();
        data.Fact("頁籤", tab);
        data.Fact("期間", $"{from}～{to}");
        return data;
    }

    private static string Period(ReportBucketDto bucket) => bucket.From == bucket.To ? bucket.From : $"{bucket.From}～{bucket.To}";

    /// <summary>捨入同 JS 的 Math.round（.5 往正無限大），數字才會與畫面相同</summary>
    private static int Percent(double ratio) => Math.Abs((int)Math.Floor(ratio * 100 + 0.5));
}
