using LogForesight.Core.Analysis;
using LogForesight.Core.Models;
using LogForesight.Core.Persistence;
using LogForesight.Core.Persistence.Sql;
using LogForesight.Core.Service;
using LogForesight.Web.Models;
using LogForesight.Web.Models.Dto;
using LogForesight.Web.Repositories;

namespace LogForesight.Web.Services;

/// <summary>報表（docs/WEB-SPEC.md §9.6）——主管的主要畫面</summary>
public class ReportService
{
    private readonly IRecordRepository _repository;
    private readonly IHostStore _hosts;
    private readonly IVisibilityService _visibility;
    private readonly HandlingHistoryQueryService _handling;
    private readonly IssueRankingBuilder _issueRanking;
    private readonly ISystemSettingsStore _settings;
    private readonly IIssueAggregateQuery _aggregates;
    private readonly ISystemSettingsService _systemSettings;

    private readonly SummaryCache _summaryCache;
    private readonly IIssueExclusionSource _exclusions;
    private readonly SqlPerformanceMonitor _performance;
    private readonly ScheduleOptionsStore? _scheduleOptions;

    public ReportService(
        IRecordRepository repository, IHostStore hosts, IVisibilityService visibility,
        HandlingHistoryQueryService handling, IssueRankingBuilder issueRanking, ISystemSettingsStore settings,
        IIssueAggregateQuery aggregates, ISystemSettingsService systemSettings,
        SummaryCache summaryCache, IIssueExclusionSource exclusions, SqlPerformanceMonitor performance,
        ScheduleOptionsStore? scheduleOptions = null)
    {
        _repository = repository;
        _hosts = hosts;
        _visibility = visibility;
        _handling = handling;
        _issueRanking = issueRanking;
        _settings = settings;
        _aggregates = aggregates;
        _systemSettings = systemSettings;
        _summaryCache = summaryCache;
        _exclusions = exclusions;
        _performance = performance;
        // 資料完整度「應有資料的最後一天」依排程窗口判定；沒給（測試）時退回「昨天」
        _scheduleOptions = scheduleOptions;
    }

    public ReportSummaryDto GetSummary(DateTime from, DateTime to, string? handlingScope = null, string? compare = null)
    {
        if (to < from) (from, to) = (to, from);

        // 整包回應快取（批次F）：鍵含可見主機集合，不同授權範圍各自一份。
        // 可見主機在這裡取一次就傳給 BuildSummary——為了組鍵而多走訪一次整份主機表
        // 會撞破 GetAllCallCount 的效能契約（ReportServiceTests 有測試釘住）。
        var visibleHosts = _visibility.GetVisibleHosts();
        // 靜音排除條件本次請求只取一次：快取鍵與 BuildSummary 內全部查詢共用同一份
        var exclusion = _exclusions.Current();
        return _summaryCache.GetOrAdd(
            SummaryCache.KeyOf("report", $"{from:yyyyMMdd}|{to:yyyyMMdd}|{handlingScope}|{compare}|{exclusion.CacheToken}",
                visibleHosts.Select(h => h.HostId).ToList()),
            () => BuildSummary(from, to, handlingScope, compare, visibleHosts, exclusion, out _, out _));
    }

    /// <summary>
    /// 報表 CSV 匯出（F20-4）：各表的完整資料，不是畫面上的 Top 10。
    /// 走與 <see cref="GetSummary"/> 同一段 <c>BuildSummary</c>（同一組查詢、同一份可見範圍與靜音排除、同一個排序），
    /// 只是多取出沒被截成 Top 10 的完整排行；不經快取（匯出少見，且要拿到完整清單）。
    /// 列數超過 <see cref="ReportCsv.MaxRows"/> 擲驗證錯誤，要求縮小期間。
    /// </summary>
    public ReportCsvTable GetCsvTable(string table, DateTime from, DateTime to, string? handlingScope = null, string? compare = null)
    {
        if (to < from) (from, to) = (to, from);
        var visibleHosts = _visibility.GetVisibleHosts();
        var exclusion = _exclusions.Current();
        var summary = BuildSummary(from, to, handlingScope, compare, visibleHosts, exclusion, out var fullHosts, out var fullIssues);

        ReportCsvTable result;
        switch (table)
        {
            case ReportCsv.TableTrend:
                result = new ReportCsvTable(
                    new[] { "日期", "高風險", "中風險", "錯誤數" },
                    summary.Trend.Select(p => (IReadOnlyList<object?>)new object?[] { p.Date, p.HighRisk, p.MediumRisk, p.ErrorCount }).ToList());
                break;
            case ReportCsv.TableHosts:
                result = new ReportCsvTable(
                    new[] { "主機", "顯示名稱", "高風險日", "中風險日", "關聯訊號日", "最新風險等級", "最新狀況" },
                    fullHosts.Select(h => (IReadOnlyList<object?>)new object?[]
                        { h.HostName, h.DisplayName, h.HighRiskDays, h.MediumRiskDays, h.CorrelationDays, h.LatestRiskLevel, AiOutputSanitizer.ReplaceLatex(h.LatestHeadline) }).ToList());
                break;
            case ReportCsv.TableIssues:
                result = new ReportCsvTable(
                    new[] { "問題", "來源", "事件編號", "分數", "分類", "最高嚴重度", "主機數", "vs 基準", "風險日數", "事件次數", "首見", "最近出現" },
                    fullIssues.Select(i => (IReadOnlyList<object?>)new object?[]
                        { i.IssueLabel, i.Source, i.EventId, Math.Round(i.PriorityScore, 0), i.Category, i.MaxSeverity,
                          i.HostCount, ReportCsv.BaselineText(i), i.DayCount, i.TotalCount, string.IsNullOrEmpty(i.FleetFirstSeen) ? i.FirstSeen : i.FleetFirstSeen, i.LastSeen }).ToList());
                break;
            default:
                throw DomainException.Validation($"沒有這張報表表格：{table}。可用：{ReportCsv.TableTrend}、{ReportCsv.TableHosts}、{ReportCsv.TableIssues}。");
        }

        ReportCsv.RequireWithinLimit(result.Rows.Count);
        return result;
    }

    private ReportSummaryDto BuildSummary(
        DateTime from, DateTime to, string? handlingScope, string? compare, List<WebHost> visibleHosts,
        IssueExclusion exclusion, out List<DashboardHostDto> fullHostRanking, out IReadOnlyList<IssueRankingDto> fullIssueRanking)
    {

        var (previousFrom, previousTo, actualComparisonMode) = CalculateComparisonPeriod(from, to, compare);
        var retentionDays = _settings.Get().RetentionDays;
        var retentionThreshold = DateTime.Today.AddDays(-retentionDays);
        // 兩種超出互斥：終點都早於保留線＝整段都沒資料；只有起點超出＝被截掉一截。
        // 後者以往沒申報，而它比前者更危險——比較期有數字、只是偏低，畫面上看起來完全正常。
        bool outOfRetention = previousTo < retentionThreshold;
        bool partiallyOutOfRetention = !outOfRetention && previousFrom < retentionThreshold;

        var scope = HandlingHistoryQueryService.HandlingScopes.Normalize(handlingScope);

        List<DailyAnalysisRecord>? recordsForTodo = null;
        var hostIds = visibleHosts.Select(h => h.HostId).ToList();

        ReportKpiDto kpi;
        List<ReportTrendPointDto> trend;
        List<ReportTrendPointDto> previousTrend;
        // 前期逐日長度與本期相同（去年同期跨閏日時兩期天數可能差一天，以本期為準）
        var trendLength = (to.Date - from.Date).Days + 1;
        var previousTrendTo = previousFrom.Date.AddDays(trendLength - 1);
        List<DashboardHostDto> ranked;
        HandlingTodoDto? handlingDto = null;

        var (riskLevels, visibleSeverities, nothingVisible) = RecordRepository.ResolveVisibility(
            _systemSettings.GetVisibleDayRiskLevels(), _systemSettings.GetVisibleSeverities());

        if (scope == HandlingHistoryQueryService.HandlingScopes.All)
        {
            if (nothingVisible)
            {
                kpi = new ReportKpiDto();
                trend = BuildTrendFromAggregate(new List<TrendAggregate>(), from, to);
                previousTrend = BuildTrendFromAggregate(new List<TrendAggregate>(), previousFrom, previousTrendTo);
                ranked = new List<DashboardHostDto>();
                handlingDto = new HandlingTodoDto();
            }
            else
            {
                // 本期＋前期一次取回（回饋二十七輪作業 F3）：EF 端是合併查詢，
                // 少一半的 KPI 往返；測試替身走介面預設實作（呼叫兩次單期），語意相同
                var (kpiAgg, kpiAggPrev) = _aggregates.AggregateReportKpiPair(
                    exclusion, from, to, previousFrom, previousTo, hostIds, riskLevels, visibleSeverities);

                kpi = new ReportKpiDto
                {
                    TotalIssues = kpiAgg.TotalIssues,
                    TotalIssuesPrevious = kpiAggPrev.TotalIssues,
                    HighRiskDays = kpiAgg.HighRiskDays,
                    HighRiskDaysPrevious = kpiAggPrev.HighRiskDays,
                    AffectedHosts = kpiAgg.AffectedHosts,
                    AffectedHostsPrevious = kpiAggPrev.AffectedHosts,
                    CoverageGapDays = kpiAgg.CoverageGapDays
                };

                var trendAgg = _aggregates.AggregateReportTrend(exclusion, from, to, hostIds, riskLevels, visibleSeverities);
                trend = BuildTrendFromAggregate(trendAgg, from, to);
                // 前期沿用同一個聚合查詢；整段超出保留期時不查（下方統一清成空陣列）
                previousTrend = outOfRetention
                    ? new List<ReportTrendPointDto>()
                    : BuildTrendFromAggregate(
                        _aggregates.AggregateReportTrend(exclusion, previousFrom, previousTrendTo, hostIds, riskLevels, visibleSeverities),
                        previousFrom, previousTrendTo);

                // 排序規則與 BuildHostRanking 一致：高風險日 → 關聯日 → 中風險日。
                var hostRiskAgg = _aggregates.AggregateByHost(exclusion, from, to, hostIds, riskLevels: riskLevels, visibleSeverities: visibleSeverities);
                // 用手上這份 visibleHosts 建索引，不再多打一次整份主機表（回饋二十七輪作業 F）：
                // 聚合本身就是以 hostIds（＝可見主機）為範圍查的，索引不可能需要範圍外的主機
                var hostsById = visibleHosts.ToDictionary(h => h.HostId);
                ranked = RecordStatsBuilder.BuildHostRanking(hostRiskAgg, hostsById);
                handlingDto = _handling.GetTodoByRange(exclusion, from, to, riskLevels);
            }
            // 待辦走 GetTodoByRange（見下方 Handling 欄位），這條分支從頭到尾不載入任何紀錄
        }
        else
        {
            // 風險等級下推 SQL（回饋二十七輪作業 F5）：scope != All 時 FilterByScope 一律丟棄
            // 非 actionable（低風險）紀錄，先在 SQL 端濾掉就不必把整段期間載進記憶體——
            // 90 天區間下低風險列占絕大多數。與可見等級的交集由 QueryLightweight 既有機制處理。
            var actionableLevels = new[] { RiskLevels.High, RiskLevels.Medium };
            // 非全部範圍是報表最慢的一段（載紀錄＋三張處理表＋逐日推導），埋點讓系統健康頁的慢查詢清單看得到它
            using var scopeFilterTiming = _performance.Measure("report:scope-filter");
            // 兩期相鄰（預設的「前一段等長期間」）時合併成一次查詢再依日期切開，處理表也只載入一次、兩期共用；
            // 兩期之間有空隔（「去年同期」）時合併會把中間整年一起撈回，反而更慢，維持兩期各查各的。
            List<DailyAnalysisRecord> current, previous;
            if (previousTo.Date >= from.Date.AddDays(-1))
            {
                var minFrom = previousFrom < from ? previousFrom : from;
                var merged = _repository.QueryLightweight(new RecordQueryFilter { From = minFrom, To = to, RiskLevels = actionableLevels });
                current = merged.Where(r => r.Date.Date >= from.Date && r.Date.Date <= to.Date).ToList();
                previous = merged.Where(r => r.Date.Date >= previousFrom.Date && r.Date.Date <= previousTo.Date).ToList();
            }
            else
            {
                current = _repository.QueryLightweight(new RecordQueryFilter { From = from, To = to, RiskLevels = actionableLevels });
                previous = _repository.QueryLightweight(new RecordQueryFilter { From = previousFrom, To = previousTo, RiskLevels = actionableLevels });
            }
            var ctx = _handling.LoadScopeContext(current.Concat(previous).ToList());   // 只含高／中風險
            var records = MergeByHost(_handling.FilterByScope(exclusion, current, scope, ctx), ctx.Lookup);
            var previousRecords = MergeByHost(_handling.FilterByScope(exclusion, previous, scope, ctx), ctx.Lookup);
            recordsForTodo = records;

            // 同上：QueryLightweight 已套可見範圍（RecordRepository.ApplyVisibility），
            // 撈回來的紀錄其主機必然在 visibleHosts 裡，不必再載一次整份主機表
            var hostsByName = visibleHosts.ToDictionary(h => h.HostName, StringComparer.OrdinalIgnoreCase);
            ranked = RecordStatsBuilder.BuildHostRanking(records, hostsByName);
            kpi = BuildKpi(exclusion, records, previousRecords);
            trend = BuildTrend(records, from, to);
            previousTrend = BuildTrend(previousRecords, previousFrom, previousTrendTo);
        }

        var allIssueRanked = _issueRanking.Build(
            exclusion, from, to, hostIds, visibleHosts.Count, visibleHosts);
        // §10.6：全部主機都已有結論的問題不佔用排行版面（與儀表板重點問題卡同一套規則）
        var (issueRanked, concludedIssueCount) = IssueRankingBuilder.ExcludeConcluded(allIssueRanked);

        var statsPending = _issueRanking.StatsPending();
        fullHostRanking = ranked;
        fullIssueRanking = issueRanked;
        var coverage = BuildCoverage(exclusion, from, to, visibleHosts, out var firstData);
        // 前期數字是 0 才需要分辨「沒有風險」與「沒有紀錄」，有數字就不多查
        var comparisonNoData = kpi.HighRiskDaysPrevious == 0 && kpi.AffectedHostsPrevious == 0
            && _aggregates.AggregateReportCoverage(exclusion, previousFrom, previousTo, ActiveHostIds(visibleHosts)).NoData;
        // 前期從中間才開始有資料（剛上線的站台）：拿完整的一期去比只有幾天的前期，差額全是假的
        var partiallyNoData = !comparisonNoData && !outOfRetention && !partiallyOutOfRetention && firstData > previousFrom.Date;

        var dto = new ReportSummaryDto
        {
            From = from.ToString("yyyy-MM-dd"),
            To = to.ToString("yyyy-MM-dd"),
            HandlingScope = scope,
            ComparisonMode = actualComparisonMode,
            ComparisonOutOfRetention = outOfRetention,
            ComparisonPartiallyOutOfRetention = partiallyOutOfRetention,
            ComparisonNoData = comparisonNoData,
            ComparisonPartiallyNoData = partiallyNoData,
            RetentionDays = retentionDays,
            Kpi = kpi,
            Trend = trend,
            PreviousTrend = outOfRetention ? new List<ReportPreviousTrendPointDto>() : ToPreviousTrend(previousTrend, firstData > retentionThreshold ? firstData.Value : retentionThreshold),
            HostRanking = ranked.Take(HostRankingLimit).ToList(),
            RankedHostCount = ranked.Count,
            Others = BuildOthers(ranked),
            // 問題排行（§8-2）：同一份聚合投影（儀表板也用它），兩頁的數字因此必然一致。上限與主機排行同 10 筆
            IssueRanking = issueRanked.Take(HostRankingLimit).ToList(),
            RankedIssueCount = issueRanked.Count,
            ConcludedIssueCount = concludedIssueCount,
            // 「N 個靜音中的問題未列出」：與問題排行同一段期間與可見主機
            MutedIssueCount = _aggregates.CountCurrentlyMutedIssues(exclusion, from, to, hostIds, null, null),
            // #6 管理者指標：與儀表板同一來源（IVisibilityService／HandlingHistoryQueryService.GetTodo），
            // 兩頁的「主機總數」「處理進度」數字才不會各算各的
            // 可見主機（VisibilityService 只回啟用中的主機，被合併的來源一律已停用，不會重複計）
            TotalHosts = visibleHosts.Count,
            // 背景整理中時問題排行的數字會偏低但看起來正常——必須說出來（G2）
            IssueStatsPending = statsPending.Pending,
            IssueStatsPendingHint = statsPending.Hint,
            Handling = scope == HandlingHistoryQueryService.HandlingScopes.All
                ? handlingDto ?? new HandlingTodoDto()
                : _handling.GetTodo(exclusion, recordsForTodo!),
            Coverage = coverage
        };

        var days = (to.Date - from.Date).Days + 1;
        // 「本期新出現」比的是前面等長的那一段（與比較模式無關）；那一段不完整或沒資料時，每個問題都會像新的
        var equalFrom = from.Date.AddDays(-days);
        dto.PreviousIssuesComparable = equalFrom >= retentionThreshold && !(firstData > equalFrom) && dto.IssueRanking.Count > 0
            // 有問題在那一段出現過就一定有資料，不必再查
            && (dto.IssueRanking.Any(issue => !issue.IsNew) || !_aggregates.AggregateReportCoverage(exclusion, equalFrom, from.Date.AddDays(-1), ActiveHostIds(visibleHosts)).NoData);
        var comparable = !dto.ComparisonNoData && !outOfRetention && !partiallyOutOfRetention && !partiallyNoData
            && !nothingVisible && !ReportVerdict.NoData(dto.Coverage.NoData, dto.Handling.TotalCount);
        if (comparable)
        {
            dto.ComparisonLabel = ReportVerdict.PeriodLabel(actualComparisonMode, days);
            dto.HighRiskDaysDelta = kpi.HighRiskDays - kpi.HighRiskDaysPrevious;
            dto.AffectedHostsDelta = kpi.AffectedHosts - kpi.AffectedHostsPrevious;
        }
        dto.Verdict = ReportVerdict.Build(new ReportVerdictInput(
            scope, dto.Coverage.NoData, nothingVisible, dto.Handling, days,
            ReportVerdict.DailyHighRiskHosts(ranked, days), dto.HighRiskDaysDelta, dto.ComparisonLabel,
            outOfRetention, partiallyOutOfRetention, partiallyNoData, dto.Coverage.MissingHostDays, dto.Coverage.Lagging, dto.Coverage.DataThrough));

        return dto;
    }

    /// <summary>
    /// 合併過的主機併回存活的那一台（紀錄帶的是舊名稱），排行與台數才不會把同一台算兩次。
    /// 同一天兩筆照算兩筆：明細清單與「全部」範圍都不去重。紀錄是本次請求自己讀出來的，直接改寫主機識別。
    /// </summary>
    private static List<DailyAnalysisRecord> MergeByHost(List<DailyAnalysisRecord> records, HostLookup lookup)
    {
        foreach (var record in records)
        {
            if (lookup.For(record) is not { } host) continue;
            record.HostId = host.HostId;
            record.Host = host.HostName;
        }
        return records;
    }

    private static List<long> ActiveHostIds(List<WebHost> visibleHosts) =>
        visibleHosts.Where(h => h.Active && h.MergedInto == null).Select(h => h.HostId).ToList();

    /// <summary>
    /// 資料完整度：不論顯示範圍、風險等級篩選都算同一份（完整度與處理狀態無關）。
    /// 缺漏主機日與缺口紀錄由同一個聚合、同一個母體（啟用、未合併主機的日誌分析紀錄）一次算出。
    /// <paramref name="firstData"/> 是這些主機最早一筆紀錄的日期，給「前期能不能比」用；沒查到時 null。
    /// </summary>
    private ReportCoverageDto BuildCoverage(
        IssueExclusion exclusion, DateTime from, DateTime to, List<WebHost> visibleHosts, out DateTime? firstData)
    {
        firstData = null;
        var activeIds = ActiveHostIds(visibleHosts);
        // 不看 nothingVisible：管理者把風險等級全部隱藏時，資料有沒有收齊仍是同一個答案
        if (activeIds.Count == 0) return new ReportCoverageDto { NoData = true };

        // 應有資料的最後一天＝ min(期間終點, 最近一個已結束窗口的目標日)：窗口跑完之前昨天本來就不該有資料，
        // 缺漏只算到這一天、落後也以它判斷（窗口跑到一半時，還沒輪到的主機不算缺漏）
        var schedule = _scheduleOptions?.Get();
        var expectedDay = ScheduleCalculator.ExpectedLastDataDay(DateTime.Now, schedule?.Enabled == true, schedule?.Windows ?? new List<ScheduleWindow>());
        var expectedLast = to.Date < expectedDay ? to.Date : expectedDay;
        var nothingDue = expectedLast < from.Date;   // 期間內還沒有任何一天應該有資料

        // 最早一筆的日期不受期間限制，就算期間內還不該有資料也要知道：前期能不能比看的是它
        var agg = _aggregates.AggregateReportCoverage(exclusion, from, nothingDue ? from.Date : expectedLast, activeIds);
        firstData = agg.FirstData?.Date;
        if (nothingDue) return new ReportCoverageDto { NoData = true };

        return new ReportCoverageDto
        {
            MissingHostDays = agg.MissingHostDays + agg.GapRecords,
            DataThrough = agg.DataThrough?.ToString("yyyy-MM-dd"),
            Lagging = agg.DataThrough != null && agg.DataThrough.Value.Date < expectedLast,
            NoData = agg.NoData
        };
    }

    /// <summary>前期逐日點轉成帶 DayIndex 的形狀（第 0 天＝前期起日，與本期 Trend 同索引對齊）</summary>
    /// <remarks>
    /// 起始日之前（早於保留線，或還沒開始收資料）輸出 null 而不是 0（0 會讓前期線畫成「沒有高風險」）；
    /// 起始日當天算有資料。Date 為 yyyy-MM-dd，字串比較即日期比較。
    /// </remarks>
    private static List<ReportPreviousTrendPointDto> ToPreviousTrend(List<ReportTrendPointDto> points, DateTime dataFrom)
    {
        var dataFromKey = dataFrom.ToString("yyyy-MM-dd");
        return points.Select((p, i) =>
        {
            var outside = string.CompareOrdinal(p.Date, dataFromKey) < 0;
            return new ReportPreviousTrendPointDto
            {
                DayIndex = i, Date = p.Date,
                HighRisk = outside ? null : p.HighRisk,
                MediumRisk = outside ? null : p.MediumRisk
            };
        }).ToList();
    }

    private (DateTime previousFrom, DateTime previousTo, string comparisonMode) CalculateComparisonPeriod(DateTime from, DateTime to, string? compare)
    {
        if (string.Equals(compare, "yoy", StringComparison.OrdinalIgnoreCase))
        {
            return (from.AddYears(-1), to.AddYears(-1), "yoy");
        }

        var span = (to.Date - from.Date).Days + 1;
        var previousTo = from.Date.AddDays(-1);
        var previousFrom = previousTo.AddDays(-span + 1);
        return (previousFrom, previousTo, "previous");
    }


    private static List<ReportTrendPointDto> BuildTrendFromAggregate(List<TrendAggregate> aggregates, DateTime from, DateTime to)
    {
        var byDate = aggregates.ToDictionary(a => a.Date.Date);
        var points = new List<ReportTrendPointDto>();
        for (var date = from.Date; date <= to.Date; date = date.AddDays(1))
        {
            byDate.TryGetValue(date, out var agg);
            points.Add(new ReportTrendPointDto
            {
                Date = date.ToString("yyyy-MM-dd"),
                HighRisk = agg?.HighRisk ?? 0,
                MediumRisk = agg?.MediumRisk ?? 0,
                ErrorCount = agg?.ErrorCount ?? 0
            });
        }
        return points;
    }

    /// <summary>回應帶出的排行上限——超過的主機另給合計（<see cref="BuildOthers"/>）</summary>
    private const int HostRankingLimit = 10;

    private static HostRankingOthersDto? BuildOthers(List<DashboardHostDto> ranked)
    {
        var others = ranked.Skip(HostRankingLimit).ToList();
        if (others.Count == 0) return null;

        return new HostRankingOthersDto
        {
            HostCount = others.Count,
            HighRiskDays = others.Sum(h => h.HighRiskDays),
            MediumRiskDays = others.Sum(h => h.MediumRiskDays)
        };
    }

    private static int CountUnmutedIssues(IssueExclusion exclusion, List<DailyAnalysisRecord> records) =>
        records.Sum(r => r.TopIssues.Count(i => !exclusion.IsMuted(i.Source, i.EventId, r.Date)));

    /// <summary>
    /// 問題總數與 scope=all 的 SQL 聚合（<c>IssueExclusionSql</c>）同口徑：靜音中的問題不計入，
    /// 讓同一份資料切換顯示範圍時「問題總數」不變。日數與主機數不受靜音影響，維持原本計算。
    /// </summary>
    private static ReportKpiDto BuildKpi(
        IssueExclusion exclusion, List<DailyAnalysisRecord> records, List<DailyAnalysisRecord> previous)
    {
        return new ReportKpiDto
        {
            TotalIssues = CountUnmutedIssues(exclusion, records),
            TotalIssuesPrevious = CountUnmutedIssues(exclusion, previous),
            HighRiskDays = records.Count(r => r.RiskLevel == RiskLevels.High),
            HighRiskDaysPrevious = previous.Count(r => r.RiskLevel == RiskLevels.High),
            AffectedHosts = records
                .Where(r => RiskLevels.IsActionable(r.RiskLevel))
                .Select(r => r.Host)
                .Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            AffectedHostsPrevious = previous
                .Where(r => RiskLevels.IsActionable(r.RiskLevel))
                .Select(r => r.Host)
                .Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            CoverageGapDays = records.Count(r => r.HasCoverageGap)
        };
    }

    /// <summary>逐日趨勢。**沒有紀錄的日子補 0 而不是略過**，否則折線圖會把空白日連成一條斜線，看起來像平滑變化</summary>
    private static List<ReportTrendPointDto> BuildTrend(
        List<DailyAnalysisRecord> records, DateTime from, DateTime to)
    {
        var byDate = records.GroupBy(r => r.Date.Date).ToDictionary(g => g.Key, g => g.ToList());

        var points = new List<ReportTrendPointDto>();
        for (var date = from.Date; date <= to.Date; date = date.AddDays(1))
        {
            byDate.TryGetValue(date, out var dayRecords);
            points.Add(new ReportTrendPointDto
            {
                Date = date.ToString("yyyy-MM-dd"),
                HighRisk = dayRecords?.Count(r => r.RiskLevel == RiskLevels.High) ?? 0,
                MediumRisk = dayRecords?.Count(r => r.RiskLevel == RiskLevels.Medium) ?? 0,
                ErrorCount = dayRecords?.Sum(r => r.ErrorCount) ?? 0
            });
        }

        return points;
    }

}
