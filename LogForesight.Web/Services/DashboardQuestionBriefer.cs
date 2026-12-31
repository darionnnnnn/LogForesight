using LogForesight.Core.Analysis;
using LogForesight.Core.Models;
using LogForesight.Core.Service;
using LogForesight.Web.Auth;
using LogForesight.Web.Controllers.Api;
using LogForesight.Web.Models.Dto;

namespace LogForesight.Web.Services;

/// <summary>儀表板「問這頁」：內容取自 <see cref="DashboardService.GetSummary"/>，依能力分歧的欄位只在畫面也看得到時才帶</summary>
public sealed class DashboardQuestionBriefer : PageQuestionBriefer
{
    private readonly DashboardService _dashboard;
    private readonly ICurrentUser _currentUser;
    private readonly ISystemSettingsService _settings;

    public DashboardQuestionBriefer(DashboardService dashboard, ICurrentUser currentUser, ISystemSettingsService settings)
    {
        _dashboard = dashboard;
        _currentUser = currentUser;
        _settings = settings;
    }

    protected override string PageCode => "dashboard";
    protected override string PageName => "總覽儀表板";

    /// <summary>與 <c>GET api/dashboard/summary</c> 相同的參數</summary>
    private sealed class DashboardQuery
    {
        public int? Days { get; set; }
    }

    protected override PageBriefData Read(string query)
    {
        var dto = _dashboard.GetSummary(DashboardController.ClampDays(QueryStringParsing.Bind<DashboardQuery>(query).Days));
        var data = new PageBriefData();

        data.Fact("期間", $"{dto.From}～{dto.To}（{dto.Days} 天）");
        data.Fact("監控主機數", dto.TotalHosts);
        data.Fact("高風險日", dto.HighRiskDays);
        if (!IsRiskHidden(_settings, RiskLevels.Medium)) data.Fact("中風險日", dto.MediumRiskDays);
        data.Fact("收到但不完整（主機日）", dto.CoverageGapDays);
        data.Fact("未處理問題", dto.IssueTodo.OpenIssueCount);
        data.Fact("未處理問題影響的主機", dto.IssueTodo.AffectedHostCount);
        data.Fact("逾期的問題", dto.IssueTodo.OverdueIssueCount);
        data.Fact("未處理的風險日", dto.Todo.OpenCount);
        data.Fact("處理中的風險日", dto.Todo.InProgressCount);
        data.Fact("未回報主機", dto.SilentHostsCount);
        if (dto.SilentHostsPrtgDownCount > 0) data.Fact("未回報主機中 PRTG 監測項目異常的", dto.SilentHostsPrtgDownCount);
        if (dto.ConcludedTopIssueCount > 0) data.Fact("已有結論、沒有列在重點問題的", dto.ConcludedTopIssueCount);
        if (dto.MutedIssueCount > 0) data.Fact("靜音中、沒有列在重點問題的", dto.MutedIssueCount);
        if (dto.PendingRiskReviewDays > 0)
        {
            data.Fact("風險等待重評的主機日", dto.PendingRiskReviewDays);
            data.Note("等待重評的主機日，目前的風險等級還不是最後結果。");
        }
        AddByCapability(data, dto);

        if (dto.TotalHosts == 0) data.Note("使用者看不到任何主機，數字都是 0，不代表沒有問題。");
        else if (dto.AnalyzedHostDays == 0 && dto.PrtgOnlyHostDays == 0) data.Note("這段期間沒有分析紀錄，還不能判斷有沒有風險。");
        if (dto.IssueStatsPending) data.Note(dto.IssueStatsPendingHint ?? "問題統計整理中，數字可能不完整。");
        NoteHiddenRisks(data, _settings);

        // 重點問題與主機排行的總數服務沒有提供，只寫「前 N 筆」
        data.List("重點問題（分數高的在前）", dto.TopIssues.Select(i => IssueRow(i, previousComparable: true)), null);
        data.List("主機排行（高風險日多的在前）", dto.HostRanking.Select(HostRowWithAiState), null);
        data.List("風險類型", dto.Categories.Select(c =>
            $"{IssueCategoryNames.Zh(c.Category)}：問題 {PageBriefData.Number(c.IssueTypeCount)} 種" +
            $"（高 {PageBriefData.Number(c.HighTypeCount)}、中 {PageBriefData.Number(c.MediumTypeCount)}、低 {PageBriefData.Number(c.LowTypeCount)}）" +
            $"、主機 {PageBriefData.Number(c.AffectedHosts)} 台"), dto.Categories.Count);
        if (dto.SilentHostNames.Count > 0)
            data.List("未回報主機名單", dto.SilentHostNames.Select(name => PageBriefData.Clean(name, 80)), dto.SilentHostsCount);
        data.List("主機群組（高風險日多的在前）", dto.GroupRisk.Select(g =>
            $"{PageBriefData.Clean(g.GroupName, 80)}：主機 {PageBriefData.Number(g.HostCount)} 台、高風險日 {PageBriefData.Number(g.HighRiskDays)}" +
            $"、中風險日 {PageBriefData.Number(g.MediumRiskDays)}、未處理問題 {PageBriefData.Number(g.UnhandledCount)}"), dto.GroupRisk.Count);
        return data;
    }

    /// <summary>儀表板的主機列另寫 AI 摘要有沒有做完（標題不帶狀態字樣）；報表的主機排行只回答哪台風險高，不寫。</summary>
    private static string HostRowWithAiState(DashboardHostDto host) =>
        HostDayAiStatus.UnfinishedNote(host.AiState, host.LatestAiDegradedAttempts) is { } note
            ? $"{HostRow(host)}、{note}"
            : HostRow(host);

    /// <summary>
    /// 因人而異的幾項。服務對沒有能力的人不填待派、需要你處理與登入失敗；
    /// 權限異動數每個人都會拿到，由畫面依 <see cref="Capability.ConfirmPermission"/> 決定顯不顯示，這裡用同一個條件。
    /// </summary>
    private void AddByCapability(PageBriefData data, DashboardDto dto)
    {
        if (dto.PendingDispatch is { TooLarge: true }) data.Fact("待派工問題", "超過上限，要到「交辦總覽」縮小期間");
        else if (dto.PendingDispatch is { } pending)
        {
            data.Fact("待派工問題", pending.IssueCount);
            data.Fact("待派工問題中可以派的", pending.DispatchableIssueCount);
            data.Fact("待派工問題中派不出去的", pending.UnassignableIssueCount);
            data.Note($"待派工問題的期間固定是 {pending.From}～{pending.To}。");
        }
        if (dto.AdminTodo is { TodoIncluded: true } todo) data.Fact("需要你處理", TodoText(todo, dto.PendingDispatch?.TooLarge == true));
        if (_currentUser.Has(Capability.ConfirmPermission)) data.Fact("權限異動待確認", dto.PendingPermissionChanges);
        if (dto.RecentLoginFailures is { } failures) data.Fact("24 小時登入失敗", failures);
    }

    /// <summary>畫面上「需要你處理」那一列：項目、順序與用詞同 dashboard.js 的 adminTodoItems，只列不是 0 的</summary>
    private static string TodoText(AdminReminderDto todo, bool pendingTooLarge)
    {
        var items = new List<string>();
        void Add(string label, int count, string unit)
        {
            if (count > 0) items.Add($"{label} {PageBriefData.Number(count)} {unit}");
        }
        if (todo.FetchFailedCount > 0) items.Add("最近一趟取數失敗");
        Add("今天新上報", todo.NewEscalatedCount, "筆");
        Add("上報逾期", todo.EscalatedCount, "筆");
        Add("可派未派", todo.DispatchableCount, "個問題");
        if (pendingTooLarge) items.Add("待派問題太多，請縮小期間");
        Add("派不出去", todo.UnassignableCount, "個問題");
        Add("上報沒有收件人", todo.NoRecipientCount, "筆");
        Add("處理人已停用或暫停、仍有單", todo.InactiveHandlerCount, "人");
        Add("反覆復發", todo.RecurrenceCount, "筆");
        Add("未分組主機", todo.UngroupedHostCount, "台");
        return items.Count == 0 ? "目前沒有" : string.Join("；", items);
    }
}
