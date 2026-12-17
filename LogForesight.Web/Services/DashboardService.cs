using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using LogForesight.Core.Persistence.Sql;
using LogForesight.Core.Service;
using LogForesight.Web.Auth;
using LogForesight.Web.Models.Dto;
using LogForesight.Web.Repositories;

namespace LogForesight.Web.Services;

/// <summary>
/// 待派清單試跑的取得方式（對應 <c>WorkOrderBoardService.GetGaps</c>）。儀表板只需要這一支，
/// 以委派注入（DI 於 ServiceCollectionExtensions 註冊）讓測試不必組整套交辦看板。
/// </summary>
public delegate GapsDto PendingDispatchGapsProvider(DateTime? from, DateTime? to, int page);

/// <summary>總覽儀表板（docs/WEB-SPEC.md §9.1）</summary>
public class DashboardService
{
    private readonly IVisibilityService _visibility;
    private readonly StorageBackend? _backend;
    private readonly AuditLogStore _audit;
    private readonly ICurrentUser _currentUser;
    private readonly HandlingHistoryQueryService _handling;
    private readonly PermissionChangeService _permissionChanges;
    private readonly IHostGroupStore _hostGroups;
    private readonly IssueRankingBuilder _issueRanking;
    private readonly ISystemSettingsStore _settings;
    private readonly IIssueAggregateQuery _aggregates;
    private readonly IssueTodoQuery _issueTodo;
    private readonly ISystemSettingsService _systemSettings;

    private readonly SummaryCache _summaryCache;
    private readonly EfPrtgStore _prtgStore;
    private readonly IIssueExclusionSource _exclusions;
    private readonly PendingDispatchCountsService _pendingCounts;
    private readonly AdminTodoService? _adminTodo;
    private readonly DashboardBodyTimings? _timings;

    public DashboardService(
        IVisibilityService visibility,
        AuditLogStore audit,
        ICurrentUser currentUser,
        HandlingHistoryQueryService handling,
        PermissionChangeService permissionChanges,
        IHostGroupStore hostGroups,
        IssueRankingBuilder issueRanking,
        ISystemSettingsStore settings,
        IIssueAggregateQuery aggregates,
        IssueTodoQuery issueTodo,
        ISystemSettingsService systemSettings,
        SummaryCache summaryCache,
        EfPrtgStore prtgStore,
        IIssueExclusionSource exclusions,
        PendingDispatchCountsService pendingCounts, StorageBackend? backend = null, AdminTodoService? adminTodo = null,
        DashboardBodyTimings? timings = null)
    {
        _timings = timings;
        _adminTodo = adminTodo;
        _pendingCounts = pendingCounts;
        _backend = backend;
        _prtgStore = prtgStore;
        _visibility = visibility;
        _audit = audit;
        _currentUser = currentUser;
        _handling = handling;
        _permissionChanges = permissionChanges;
        _hostGroups = hostGroups;
        _issueRanking = issueRanking;
        _settings = settings;
        _aggregates = aggregates;
        _issueTodo = issueTodo;
        _systemSettings = systemSettings;
        _summaryCache = summaryCache;
        _exclusions = exclusions;
    }

    public DashboardDto GetSummary(int days)
    {
        // 整包回應快取（批次F）：單次請求要打十支以上聚合查詢，版本戳沒推進的期間重算是純浪費。
        // 可見主機取一次就傳下去，不為了組鍵多走訪一次整份主機表（同 ReportService 的效能契約）。
        var visibleHosts = _visibility.GetVisibleHosts();
        // 靜音排除條件本次請求只取一次：快取鍵與全部查詢（含重點問題、可行動快照、待辦）用同一份，
        // 跨午夜或設定變更時同一頁不會混用兩份規則
        var exclusion = _exclusions.Current();
        var visibleHostIds = _visibility.GetVisibleHostIds();

        // 主體與個人能力分開快取：主體只由「可見主機集合＋期間＋靜音條件」決定，可見範圍相同、
        // 能力不同的帳號（管理員與主管）共用同一份，不再各算一整份。
        // 與能力有關的欄位（待派、需要你處理、權限異動待確認數、登入失敗）不進主體，
        // 在下面依呼叫者能力疊上去；疊加用複本，不改動快取內的共用實例。
        var body = _summaryCache.GetOrAdd(
            SummaryCache.KeyOf("dashboard-body", $"{days}|{exclusion.CacheToken}", visibleHostIds),
            () => BuildBody(days, visibleHosts, exclusion));
        var dto = body.ShallowCopy();

        // 待確認權限異動數依 ViewAll 分支（PermissionChangeService.CountPending）：
        // 可見集合恰好等於全站的非 ViewAll 使用者不能共用 ViewAll 那一筆，鍵含 viewall
        var canViewAll = _currentUser.Has(Auth.Capability.ViewAll);
        dto.PendingPermissionChanges = _summaryCache.GetOrAdd(
            SummaryCache.KeyOf("dashboard-perm-pending", $"viewall:{canViewAll}", visibleHostIds),
            () => new CountBox(_permissionChanges.CountPending())).Value;

        // 登入失敗卡只給看得到稽核的人（admin）——一般使用者看到這個數字沒有意義，
        // 反而洩漏了系統遭受嘗試的程度。無權者不讀、不填（保持 null／0 的預設）
        if (_currentUser.Has(Capability.ViewAudit))
        {
            dto.RecentLoginFailures = _summaryCache.GetOrAdd(
                SummaryCache.KeyOf("dashboard-login-failures", "audit", visibleHostIds),
                () => new CountBox(_audit.Count(DateTime.Now.AddHours(-24), DateTime.Now, AuditActions.LoginFailed))).Value;
        }

        // 待派卡與「需要你處理」只有具派工權限者才有，且共用同一份待派試跑計數
        // （可見範圍相同的具派工權限者共用，見 PendingDispatchCountsService）
        if (_currentUser.Has(Auth.Capability.Assign))
        {
            var pending = _pendingCounts.Get();
            dto.PendingDispatch = ToPendingDispatchDto(pending);
            // 「需要你處理」：與待派卡同一份試跑計數帶入同一個彙整函式（不再跑第二次試跑）
            if (_adminTodo != null)
                dto.AdminTodo = _adminTodo.GetForCurrentUser(new PendingDispatchCounts(pending.DispatchableIssues, pending.TooLarge, pending.UnassignableIssues));
        }
        return dto;
    }

    /// <summary>快取內的整數計數（<see cref="SummaryCache"/> 的值必須是參考型別）</summary>
    private sealed record CountBox(int Value);

    /// <summary>
    /// 待派工問題（§9.1）：期間＝昨天往前 7 天（與交辦總覽待派頁籤預設期間一致）。
    /// 卡片只計前兩段（可以派、派不出去）：嚴重度未達、不再打擾等「不會派」的問題不算待辦，
    /// 不能再把台數最多的它們排在最前面（待派頁的第三段另有總數）。
    /// 計數來自 <see cref="WorkOrderBoardService.GetGapCounts"/>，與待派頁同一份試跑。
    /// </summary>
    private static PendingDispatchDto ToPendingDispatchDto(PendingDispatchSummary pending)
    {
        var dto = new PendingDispatchDto
        {
            TooLarge = pending.TooLarge,
            From = pending.From.ToString("yyyy-MM-dd"),
            To = pending.To.ToString("yyyy-MM-dd")
        };
        if (pending.TooLarge) return dto;
        dto.DispatchableIssueCount = pending.DispatchableIssues;
        dto.UnassignableIssueCount = pending.UnassignableIssues;
        dto.IssueCount = dto.DispatchableIssueCount + dto.UnassignableIssueCount;
        return dto;
    }

    /// <summary>與個人能力無關的主體：只由可見主機、期間與靜音條件決定（能力相關欄位由 <see cref="GetSummary"/> 疊上）</summary>
    private DashboardDto BuildBody(int days, List<WebHost> visibleHosts, IssueExclusion exclusion)
    {
        // 分段耗時（診斷匯出「儀表板摘要分段耗時」）：量測在 BuildBody 內部，所以只有未命中快取才計，
        // 同鍵並發經 SingleFlight 只算一次也只計一次；沒注入統計物件時完全不做事
        var overallStart = Stopwatch.GetTimestamp();
        try
        {
            return BuildBodyCore(days, visibleHosts, exclusion);
        }
        finally
        {
            _timings?.RecordOverall(overallStart, visibleHosts.Count, days, _backend?.Performance);
        }
    }

    /// <summary>記錄一段的耗時並回傳下一段的起點（沒有統計物件時只回目前時間戳）</summary>
    private long Lap(string stage, long since) =>
        _timings?.Lap(stage, since, _backend?.Performance) ?? Stopwatch.GetTimestamp();

    private DashboardDto BuildBodyCore(int days, List<WebHost> visibleHosts, IssueExclusion exclusion)
    {
        var lap = Stopwatch.GetTimestamp();
        // 期間錨點＝昨天，不是今天（回饋十九輪批次C）：分析永遠只產到昨天
        // （AnalysisOrchestrator 固定分析 yesterday），錨在真實今天會讓「今天」按鈕查詢
        // 一個必然是空的區間，還觸發「本期無風險訊號」綠橫幅——把「沒資料」講成「沒事」。
        var anchor = DateTime.Today.AddDays(-1);
        var from = anchor.AddDays(-days + 1);
        var visibleHostIds = visibleHosts.Select(h => h.HostId).ToList();

        var dto = new DashboardDto
        {
            Days = days,
            From = from.ToString("yyyy-MM-dd"),
            To = anchor.ToString("yyyy-MM-dd"),
            TotalHosts = visibleHosts.Count
        };
        // 全部走 SQL 端聚合（SCALE-3000 S4），不再把整段期間的紀錄載入記憶體。
        // 繞過 RecordRepository 之後，它套的三層可見範圍要在這裡自己等價重現：
        // 可見主機以 hostIds 傳入；日風險等級顯示範圍由 ResolveVisibility 算出，
        // **空交集必須在這裡短路、不可下推**（底層對空集合的語意是「不限制」，會從零筆變全部）；
        // 可見嚴重度傳給有問題子列參與的聚合。
        var (riskLevels, visibleSeverities, nothingVisible) = RecordRepository.ResolveVisibility(
            _systemSettings.GetVisibleDayRiskLevels(), _systemSettings.GetVisibleSeverities());

        var hostRiskAgg = nothingVisible
            ? new List<HostRiskAggregate>()
            : _aggregates.AggregateByHost(exclusion, from, anchor, visibleHostIds, riskLevels: riskLevels, visibleSeverities: visibleSeverities);

        dto.AnalyzedHostDays = hostRiskAgg.Sum(h => h.HighRiskDays + h.MediumRiskDays + h.LowRiskDays);
        lap = Lap("hostRisk", lap);
        if (_backend != null)
        {
            var fullIds = visibleHostIds.Where(id => !_visibility.IsCaseGrantOnly(id)).ToArray();
            using var db = _backend.CreateContext();
            // 只有 PRTG finding 的主機日照常出現在風險與問題統計，但不是「日誌分析過的主機日」：另列，並自分析數扣除
            var prtgOnly = (short)AnalysisLogSource.Prtg;
            dto.PrtgOnlyHostDays = nothingVisible ? 0 : db.DailyRecords.AsNoTracking().Count(r => visibleHostIds.Contains(r.HostId) &&
                r.RecordDate >= from && r.RecordDate <= anchor && r.LogSource == prtgOnly &&
                (riskLevels == null || riskLevels.Contains(r.RiskLevel)));
            dto.AnalyzedHostDays = Math.Max(0, dto.AnalyzedHostDays - dto.PrtgOnlyHostDays);
            dto.PendingRiskReviewDays = db.DailyRecords.AsNoTracking().Count(r => fullIds.Contains(r.HostId) &&
                r.RecordDate >= from && r.RecordDate <= anchor && (r.RiskReviewStatus == "pending" || r.RiskReviewStatus == "unavailable"));
        }

        lap = Lap("dayCounts", lap);

        // 風險類型卡（回饋十九輪批次D、二十輪批次B）：SQL 端聚合，與報表共用同一個查詢方法，
        // 可見嚴重度傳入 visibleSeverities（與下鑽依問題查詢相同），並傳入 riskLevels；全部隱藏時短路為空
        dto.Categories = nothingVisible
            ? new List<DashboardCategoryDto>()
            : RecordStatsBuilder.BuildCategoryCards(
                _aggregates.AggregateByCategory(exclusion, from, anchor, visibleHostIds, visibleSeverities, riskLevels));

        lap = Lap("categories", lap);

        dto.HostRanking = RecordStatsBuilder
            .BuildHostRanking(hostRiskAgg, visibleHosts.ToDictionary(h => h.HostId))
            .Take(10)
            .ToList();
        lap = Lap("hostRanking", lap);
        // 重點問題（§8-1）：五筆足以回答「現在最該處理哪幾個問題」，再多就變成第二張清單頁。
        //
        // 自 P4 起走 SQL 端聚合（docs/archive/SCALE-ISSUE-FIRST-PLAN.md 根因 C）而不是對 records
        // 在記憶體 GroupBy——6000 台 × 7 天約 4.2 萬筆紀錄、數十萬個問題物件，
        // 每次載入都重算一遍。順帶取得「時間形狀」五個訊號（§10.3），
        // 那是「今天有什麼不一樣」的唯一來源。
        var ranked = _issueRanking.Build(exclusion, from, anchor, visibleHostIds, visibleHosts.Count, visibleHosts);
        var (openIssues, concludedCount) = IssueRankingBuilder.ExcludeConcluded(ranked);
        dto.TopIssues = openIssues.Take(5).ToList();
        dto.ConcludedTopIssueCount = concludedCount;
        lap = Lap("topIssues", lap);
        // 「N 個靜音中的問題未列出」：與重點問題排行同一段期間與可見主機（排行不套嚴重度／日風險等級母體）
        dto.MutedIssueCount = _aggregates.CountCurrentlyMutedIssues(exclusion, from, anchor, visibleHostIds, null, null);
        lap = Lap("mutedCount", lap);

        // 背景整理中時數字會偏低但看起來正常——必須說出來（G2）
        (dto.IssueStatsPending, dto.IssueStatsPendingHint) = _issueRanking.StatsPending();
        BuildSilentHosts(dto, visibleHosts);
        BuildSilentHostsPrtgDown(dto, visibleHosts);
        lap = Lap("silentHosts", lap);

        // 可行動快照對全站可見範圍**只解析一次**（回饋十九輪批次I 體檢修正）：KPI 卡與逐群組的
        // UnhandledCount 都從同一份解析結果各自彙總——原本逐群組各自呼叫 IssueTodoQuery.Build，
        // 每個群組都是一趟 SQL＋三次批次載入，群組數不設上限時就是 4×N 次查詢的 N+1
        var actionableResolved = nothingVisible
            ? new List<ResolvedOccurrence>()
            : _issueTodo.ResolveActionable(exclusion, from, anchor, visibleHostIds, riskLevels, visibleSeverities: visibleSeverities);
        lap = Lap("actionable", lap);
        BuildGroupRisk(dto, hostRiskAgg, visibleHosts, actionableResolved);
        lap = Lap("groupRisk", lap);

        // 全站三個日數從同一個 KPI 聚合取（與報表同一支查詢）。刻意**不**用 hostRiskAgg 加總——
        // 讓「群組加總 == 全站總數」那條測試真的在比對兩支不同查詢，不是同一份資料自己加自己
        if (nothingVisible)
        {
            dto.HighRiskDays = 0;
            dto.MediumRiskDays = 0;
            dto.CoverageGapDays = 0;
            dto.Todo = new HandlingTodoDto();
        }
        else
        {
            var kpi = _aggregates.AggregateReportKpi(exclusion, from, anchor, visibleHostIds, riskLevels, visibleSeverities);
            dto.HighRiskDays = kpi.HighRiskDays;
            dto.MediumRiskDays = kpi.MediumRiskDays;
            dto.CoverageGapDays = kpi.CoverageGapDays;

            // 待辦走 GetTodoByRange：它負責墓碑主機的兩段相加（SQL 經 host_name 橋接對合併主機
            // 必然落空，那些主機另行以記憶體精算），母體（高＋中風險日）也由它內部強制套用。
            // 不要直接呼叫 AggregateDayTodo——那會漏掉墓碑、也漏掉 TotalCount
            dto.Todo = _handling.GetTodoByRange(exclusion, from, anchor, riskLevels);
        }
        // 待辦的問題口徑（回饋十九輪批次D2）：KPI 卡的主要數字，Todo 只供「未處理風險日 M」副標
        lap = Lap("kpiTodo", lap);
        dto.IssueTodo = _issueTodo.Aggregate(actionableResolved);
        Lap("issueTodo", lap);

        return dto;
    }

    /// <summary>
    /// 無回報主機：批次沒跑就不會有任何風險紀錄。
    /// 「這台很安靜」與「這台根本沒在看」在畫面上必須分得出來——
    /// 這是 README「沒告警 ≠ 沒問題」在主機層級的版本。
    ///
    /// §5.4 D-4：只算數量，不逐台列出——兩千台規模下這份清單本身可能就有數百筆，
    /// 逐台渲染會把儀表板撐爆。點計數卡改導向主機頁的「未回報」篩選（Hosts.SilentThreshold）。
    ///
    /// **新主機豁免**（docs/archive/HISTORY.md 定案 9）：LastReportAt 為 null 的主機
    /// 只在建立超過 <see cref="HostAdminService.NewHostGracePeriod"/>（與該處保持一致，
    /// 兩邊數字才不會對不上）才算無回報——剛匯入的主機第一次批次還沒跑完，
    /// LastReportAt 必然是空的，不豁免的話整批匯入就會立刻觸發告警洪水。
    /// 已經回報過至少一次（LastReportAt 有值）的主機不受豁免影響，維持原本的 2 天判定。
    /// </summary>
    private static void BuildSilentHosts(DashboardDto dto, List<WebHost> visibleHosts)
    {
        var now = DateTime.Now;
        var silent = visibleHosts.Where(h => HostAdminService.IsSilent(h, now)).ToList();
        dto.SilentHostsCount = silent.Count;
        // 名稱只取可見範圍內的前幾台（已是 visibleHosts 過濾後）；數量大時完整清單走主機頁
        dto.SilentHostNames = silent
            .Select(h => h.HostName)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .Take(SilentHostNameLimit)
            .ToList();
    }

    /// <summary>儀表板摘要帶回的未回報主機名稱上限</summary>
    public const int SilentHostNameLimit = 5;

    /// <summary>
    /// 未回報主機中 PRTG 現況為 down 的台數——與主機頁的提示走同一份計算
    /// （<see cref="HostAdminService.ComputeSilentPrtgHints"/>）。PRTG 未啟用時為 0。
    /// </summary>
    private void BuildSilentHostsPrtgDown(DashboardDto dto, List<WebHost> visibleHosts)
    {
        if (!_settings.Get().PrtgEnabled)
        {
            dto.SilentHostsPrtgDownCount = 0;
            return;
        }

        var hints = HostAdminService.ComputeSilentPrtgHints(_prtgStore, visibleHosts, DateTime.Now);
        dto.SilentHostsPrtgDownCount = hints.Hints.Values.Count(v => v == PrtgPresenceHint.Down);
    }

    /// <summary>
    /// 依主機群組的風險概況（§5.4 D-4）：兩千台規模下「先看部門、再下鑽個別主機」是主要動線，
    /// 比一次攤開兩千台實際得多。只列出「至少有一台可見主機」的群組。
    /// </summary>
    private void BuildGroupRisk(
        DashboardDto dto, IReadOnlyList<HostRiskAggregate> hostRiskAgg, List<WebHost> visibleHosts,
        IReadOnlyList<ResolvedOccurrence> actionableResolved)
    {
        var aggByHost = hostRiskAgg.ToDictionary(h => h.HostId);

        // 群組 → 成員主機的索引先建一次（回饋二十七輪作業 F）：原本逐群組對 visibleHosts
        // 線性掃描，是 O(群組數 × 主機數)——50 群 × 2000 台就是 10 萬次比對。
        // 反轉成一次 O(主機數 × 每台群組數) 的走訪，結果與逐群組過濾等價（同樣只收 Active 主機）
        var hostsByGroupId = new Dictionary<long, List<WebHost>>();
        foreach (var host in visibleHosts.Where(h => h.Active))
        {
            foreach (var groupId in host.GroupIds)
            {
                if (!hostsByGroupId.TryGetValue(groupId, out var members))
                {
                    members = new List<WebHost>();
                    hostsByGroupId[groupId] = members;
                }
                members.Add(host);
            }
        }

        dto.GroupRisk = _hostGroups.GetAll()
            .Where(g => g.Active)
            .Select(group =>
            {
                var memberHosts = hostsByGroupId.TryGetValue(group.GroupId, out var m)
                    ? m
                    : new List<WebHost>();
                var memberAgg = memberHosts
                    .Select(h => aggByHost.TryGetValue(h.HostId, out var agg) ? agg : null)
                    .Where(a => a != null)
                    .Select(a => a!)
                    .ToList();

                // UnhandledCount 改問題口徑（回饋十九輪批次D2）：群組內未處理的問題數，
                // 不再是風險日數——與儀表板 KPI 卡同一套定義（只計未處理），只是把母體縮到這個群組的主機。
                // 從呼叫端已解析好的全站快照做記憶體子集彙總（回饋十九輪批次I 體檢修正），
                // 不逐群組重新查詢——群組成員 ⊆ 可見範圍，子集過濾與逐群組查詢結果等價
                var memberIds = memberHosts.Select(h => h.HostId).ToHashSet();
                var groupIssueTodo = _issueTodo.Aggregate(
                    actionableResolved.Where(r => memberIds.Contains(r.Occurrence.HostId)));

                return new DashboardGroupRiskDto
                {
                    GroupId = group.GroupId,
                    GroupName = group.GroupName,
                    HostCount = memberHosts.Count,
                    HighRiskDays = memberAgg.Sum(a => a.HighRiskDays),
                    MediumRiskDays = memberAgg.Sum(a => a.MediumRiskDays),
                    UnhandledCount = groupIssueTodo.OpenIssueCount
                };
            })
            .Where(g => g.HostCount > 0)
            .OrderByDescending(g => g.HighRiskDays)
            .ThenByDescending(g => g.MediumRiskDays)
            .ToList();
    }
}
