using LogForesight.Core.Models;
using LogForesight.Web.Models;
using LogForesight.Web.Models.Dto;
using LogForesight.Web.Repositories;

namespace LogForesight.Web.Services;

/// <summary>
/// 問題查詢的清單視角（docs/WEB-SPEC.md §9.2）：明細／依主機／依日期／依問題。
/// 單日詳情與主機詳情見 <see cref="RecordDetailQueryService"/>。
/// </summary>
public class RecordListQueryService
{
    /// <summary>
    /// 處理狀態類篩選（慢速路徑）的候選上限：超過就要求使用者縮小日期或主機範圍，
    /// 不靜默截斷（截斷會讓使用者的待辦無聲消失）。
    /// </summary>
    internal const int HandlingFilterCandidateLimit = 50_000;

    private readonly IRecordRepository _repository;
    private readonly IHostStore _hosts;
    private readonly IUserStore _users;
    private readonly IRecordHandlingStore _handlings;
    private readonly IIssueHandlingStore _issueHandlings;
    private readonly IIssueCaseStore _cases;
    private readonly ISystemSettingsStore _settings;
    private readonly ISystemSettingsService _settingsService;
    private readonly IVisibilityService _visibility;
    private readonly IIssueAggregateQuery _aggregates;
    private readonly OccurrenceStatusResolver _statusResolver;
    private readonly IUserDisplayNameService _displayNameService;

    /// <summary>「下一筆未處理」捷徑清單的跨請求快取（回饋四十五輪 B2）。
    /// 刻意是**必填**參數：漏注入就會變成每個請求各自重算慢路徑，而那正是這次要修的問題，
    /// 不能讓它以「可選相依」的形式安靜失效。</summary>
    private readonly NextUnhandledSequenceCache _nextUnhandledCache;

    /// <summary>讀取側靜音排除條件（回饋第 47 輪批次 B-2a）：每個公開方法只取一次，傳給該次全部查詢。</summary>
    private readonly IIssueExclusionSource _exclusions;

    /// <summary>問題負責人（回饋十八輪批次F）：「依問題」視角順帶顯示負責人 badge，
    /// 讓「這個問題歸誰」在主視角一眼可見。可為 null——測試組裝不注入時該欄位維持空清單。</summary>
    private readonly IIssueOwnerStore? _issueOwners;
    private readonly IKnownIssueRuleStore? _rules;

    private readonly TimeProvider _clock;

    /// <summary>實際生效的候選上限：正式組裝一律是 <see cref="HandlingFilterCandidateLimit"/>，測試可注入較小的值（不必建五萬筆資料）。</summary>
    private readonly int _handlingFilterCandidateLimit;

    public RecordListQueryService(
        IRecordRepository repository,
        IHostStore hosts,
        IUserStore users,
        IRecordHandlingStore handlings,
        IIssueHandlingStore issueHandlings,
        IIssueCaseStore cases,
        ISystemSettingsStore settings,
        ISystemSettingsService settingsService,
        IVisibilityService visibility,
        IIssueAggregateQuery aggregates,
        OccurrenceStatusResolver statusResolver,
        IUserDisplayNameService displayNameService,
        NextUnhandledSequenceCache nextUnhandledCache,
        IIssueExclusionSource exclusions,
        IIssueOwnerStore? issueOwners = null,
        IKnownIssueRuleStore? rules = null,
        TimeProvider? clock = null,
        int? handlingFilterCandidateLimit = null)
    {
        _clock = clock ?? TimeProvider.System;
        _handlingFilterCandidateLimit = handlingFilterCandidateLimit ?? HandlingFilterCandidateLimit;
        _repository = repository;
        _hosts = hosts;
        _users = users;
        _handlings = handlings;
        _issueHandlings = issueHandlings;
        _cases = cases;
        _settings = settings;
        _settingsService = settingsService;
        _visibility = visibility;
        _aggregates = aggregates;
        _statusResolver = statusResolver;
        _displayNameService = displayNameService;
        _nextUnhandledCache = nextUnhandledCache;
        _exclusions = exclusions;
        _issueOwners = issueOwners;
        _rules = rules;
    }

    public PagedResult<RecordListItemDto> Search(RecordSearchRequest request) => Search(request, enforceCandidateLimit: true);

    /// <summary>
    /// <paramref name="enforceCandidateLimit"/>：清單頁的狀態篩選要擋住過大的候選集（使用者可縮小日期／主機範圍）；
    /// 「下一筆未處理」捷徑的窗口是整個保留期、沒有可縮的參數，且結果跨請求快取，一律放行。
    /// </summary>
    private PagedResult<RecordListItemDto> Search(RecordSearchRequest request, bool enforceCandidateLimit)
    {
        var filter = BuildFilter(request);
        var (page, pageSize) = Paging.Normalize(request.Page, request.PageSize);
        // 靜音排除條件本次只取一次，兩條路徑的日狀態推導與逾期判定共用
        var exclusion = _exclusions.Current();

        // Statuses／Overdue／Unassigned 篩選依賴處理狀態（lf_record_handling／lf_issue_handling／
        // lf_issue_cases 三張表 join 出來的推導結果），必須先算出候選集裡**每一筆**的日狀態才能篩選
        // ——天生無法只看某一頁。沒有這三個條件時才能把排序＋分頁整個下推給 SQL
        // （docs/archive/HISTORY.md P1-2），只為「這一頁」載入處理狀態，這是 2000 台規模下清單頁
        // 最常見瀏覽情境（不勾狀態篩選）的效能關鍵路徑；三個條件任一啟用時退回 QueryLightweight
        // 整批撈回（回饋十九輪批次E3，只帶輕量欄位，不是整份 ContentJson）。
        var needsHandlingFilter = NeedsHandlingFilter(request);

        // 缺省日期下界（回饋四十五輪 B2）：呼叫端沒帶起始日期時，原本的起點是「不限」
        // ——等於每次都掃整個保留期。只在**沒有處理狀態類篩選**的路徑收斂成
        // 昨天往前 <see cref="DefaultLookbackDays"/> 天；帶處理狀態／逾期／未指派篩選時
        // 一律維持整個保留期：那條路徑是依「狀態」找案子，把窗口切掉會讓一件開了幾個月
        // 還沒結的案子從結果裡消失，那是使用者的待辦不見了，比查詢慢更嚴重。
        if (!needsHandlingFilter && filter.From == null)
        {
            filter.From = DefaultLookbackStart();
        }

        if (!needsHandlingFilter)
        {
            var paged = _repository.QueryPage(filter, page, pageSize, request.SortKey, request.Ascending);
            var pageLookup = new HostLookup(_hosts.GetAll());
            var pageHandlings = new HandlingIndex(LoadHandlings(paged.Items, pageLookup), CountProbes);
            var pageIssueHandlings = LoadIssueHandlings(paged.Items, pageLookup);
            var pageOpenCases = LoadOpenCases(paged.Items, pageLookup);
            var pageUnhandledSeverities = _settings.Get().ParseUnhandledSeverities();

            var pageProgress = MemoizedProgress(pageHandlings, pageIssueHandlings, pageLookup, pageUnhandledSeverities, exclusion);

            bool PageIsOverdue(DailyAnalysisRecord r) =>
                ComputeIsOverdue(r, pageHandlings, pageIssueHandlings, pageLookup, pageProgress, exclusion);

            return new PagedResult<RecordListItemDto>
            {
                Items = paged.Items
                    .Select(r => ToListItem(r, pageLookup, FindHandling(pageHandlings, pageLookup, r), pageProgress(r), PageIsOverdue(r), exclusion, pageOpenCases))
                    .ToList(),
                Page = page,
                PageSize = pageSize,
                Total = paged.Total
            };
        }

        var (records, lookup, handlings, progress, isOverdue) = LoadHandlingFiltered(request, filter, exclusion, enforceCandidateLimit);

        // 緊急程度排序（§DB-PLAN E 節定案）：風險層級 → 有無關聯訊號 → 日期新到舊——
        // 表頭指定排序時整段改用單欄排序（與 EfAnalysisRecordStore.QueryPage 的下推路徑同一套規則）
        var ordered = (request.SortKey switch
        {
            "date" => request.Ascending ? records.OrderBy(r => r.Date) : records.OrderByDescending(r => r.Date),
            "host" => request.Ascending
                ? records.OrderBy(r => lookup.For(r)?.HostName ?? r.Host, StringComparer.OrdinalIgnoreCase)
                : records.OrderByDescending(r => lookup.For(r)?.HostName ?? r.Host, StringComparer.OrdinalIgnoreCase),
            "risk" => request.Ascending
                ? records.OrderBy(r => RiskLevels.Rank(r.RiskLevel))
                : records.OrderByDescending(r => RiskLevels.Rank(r.RiskLevel)),
            _ => records.OrderByDescending(r => RiskLevels.Rank(r.RiskLevel))
                .ThenByDescending(r => r.CorrelationAlerts.Count > 0)
                .ThenByDescending(r => r.Date)
        }).ToList();

        var pageItems = ordered.Skip((page - 1) * pageSize).Take(pageSize).ToList();
        // 案件只為「這一頁」載入（同 handlings/issueHandlings 的既有取捨）：慢速路徑的候選集
        // 可能是全部符合篩選的紀錄，逐筆載入案件會退化成全量掃描
        var openCases = LoadOpenCases(pageItems, lookup);

        return new PagedResult<RecordListItemDto>
        {
            Items = pageItems
                .Select(r => ToListItem(r, lookup, FindHandling(handlings, lookup, r), progress(r), isOverdue(r), exclusion, openCases))
                .ToList(),
            Page = page,
            PageSize = pageSize,
            Total = ordered.Count
        };
    }

    /// <summary>這組條件要不要先算出每一筆的處理狀態才能篩（狀態／逾期／未指派）</summary>
    private static bool NeedsHandlingFilter(RecordSearchRequest request) =>
        request.Statuses is { Count: > 0 } || request.Overdue == true || request.Unassigned;

    /// <summary>已套完處理狀態類條件的候選紀錄，以及推導時用到的索引（排序與投影接著用同一份）</summary>
    private sealed record HandlingFilteredRecords(
        List<DailyAnalysisRecord> Records, HostLookup Lookup, HandlingIndex Handlings,
        Func<DailyAnalysisRecord, DayHandlingDerivation.DayProgress> Progress, Func<DailyAnalysisRecord, bool> IsOverdue);

    /// <summary>整批載入候選紀錄、推導處理狀態並套用狀態／逾期／未指派條件。清單與 AI 歸納共用，兩邊才是同一批主機日。</summary>
    private HandlingFilteredRecords LoadHandlingFiltered(
        RecordSearchRequest request, RecordQueryFilter filter, IssueExclusion exclusion, bool enforceCandidateLimit)
    {
        // 全面 SQL 化（回饋十九輪批次E3）：這條慢速路徑必須整批撈回才能逐筆算處理狀態，
        // 不能像清單的快速路徑一樣把分頁下推給 SQL——但撈回的不必是整份 ContentJson，
        // 改用 QueryLightweight 只帶處理狀態判定/分類/風險等級需要的欄位
        // 未指定風險等級時只查高／中風險日（與前端 DEFAULT_RISKS 一致），
        // 避免 API 呼叫端沒帶時把含低風險的整個保留期整批撈回
        filter.RiskLevels ??= new[] { RiskLevels.High, RiskLevels.Medium };
        // 候選上限先以一次計數擋下（同一套可見範圍與顯示設定，不載入任何紀錄內容）；計數是下界，
        // 超過上限就一定超過，不超過（或無法預先判斷）才整批載入，載入後仍照原樣檢查
        if (enforceCandidateLimit && _repository.CountLightweightAtLeast(filter) is { } atLeast &&
            atLeast > _handlingFilterCandidateLimit)
        {
            throw CandidateLimitExceeded();
        }
        var records = _repository.QueryLightweight(filter);
        if (enforceCandidateLimit && records.Count > _handlingFilterCandidateLimit)
        {
            throw CandidateLimitExceeded();
        }

        // 紀錄 → 存活主機的索引：合併過的主機，舊識別下的紀錄要歸到存活主機，
        // 處理狀態（以現行主機名稱為鍵）與清單的連結才對得上
        var lookup = new HostLookup(_hosts.GetAll());

        // 處理狀態存在另外兩份資料（日層級 handling.json、問題層級 issue_handling.json），
        // 各一次撈起來在記憶體 join——逐筆查會變成 N 次檔案解析。日狀態由兩者推導（方案 B）
        var handlings = new HandlingIndex(LoadHandlings(records, lookup), CountProbes);
        var issueHandlings = LoadIssueHandlings(records, lookup);
        var unhandledSeverities = _settings.Get().ParseUnhandledSeverities();

        // 每筆只推導一次（回饋四十五輪 B2）：同一筆紀錄的處理狀態原本在「篩選」與「投影」
        // 各算一次、逾期判定裡再算一次。改以紀錄物件（參考相等）為鍵記憶化，結果不變。
        var progress = MemoizedProgress(handlings, issueHandlings, lookup, unhandledSeverities, exclusion);

        // 逾期＝日層級 DueDate 過期且未結案，或任一問題層級「處理中」的 DueDate 過期
        // （批次套用改版後，預計完成日主要落在問題層級，逾期判定兩層都要看）
        bool IsOverdue(DailyAnalysisRecord r) =>
            ComputeIsOverdue(r, handlings, issueHandlings, lookup, progress, exclusion);

        if (request.Statuses is { Count: > 0 })
        {
            // 對外三態篩選（#12）：畫面上的「已處理」chip 要涵蓋全部結案類
            // （不處理/誤報/已知雜訊…），不能只比對到原始的 resolved
            var wanted = request.Statuses.ToHashSet(StringComparer.OrdinalIgnoreCase);
            records = records.Where(r => wanted.Contains(HandlingStatuses.ExternalOf(progress(r).DayStatus))).ToList();
        }

        if (request.Overdue == true)
        {
            records = records.Where(IsOverdue).ToList();
        }

        if (request.Unassigned)
        {
            // 未指派（§5/§10）：無有效處理人＝日層級無 HandlerId 且無案件涵蓋（與清單處理人欄
            // 的 case fallback 同語意）。案件為整個候選集載入（未指派是刻意的窄查詢，非常見瀏覽路徑）
            var allOpenCases = LoadOpenCases(records, lookup);
            records = records.Where(r => IsUnassigned(r, lookup, handlings, allOpenCases)).ToList();
        }

        return new HandlingFilteredRecords(records, lookup, handlings, progress, IsOverdue);
    }

    private DomainException CandidateLimitExceeded() =>
        DomainException.Validation($"符合條件的主機日超過 {_handlingFilterCandidateLimit:N0} 筆，請縮小日期範圍或主機範圍。");

    /// <summary>
    /// 記錄查詢在呼叫端沒指定起始日期、且沒有處理狀態類篩選時的缺省下界（回饋四十五輪 B2）：
    /// 昨天（分析錨點，分析永遠只產到昨天）往前 <see cref="DefaultLookbackDays"/> 天。
    /// </summary>
    private DateTime DefaultLookbackStart() => _clock.LocalToday().AddDays(-1).AddDays(-DefaultLookbackDays);

    /// <summary>缺省回望天數：與主機詳情頁的天數上限同值（DashboardController 的
    /// <c>Math.Clamp(days, 7, 90)</c>）——那裡是行內字面值、沒有具名常數可共用，
    /// 這裡是全站第一個具名來源，日後兩邊要一起調。</summary>
    internal const int DefaultLookbackDays = 90;

    /// <summary>
    /// 「下一筆未處理」捷徑（回饋四十五輪 B2）：回答「目前這筆之後該去哪一筆」，
    /// 只回主機與日期兩個欄位——呼叫端要的只是一個連結，不需要整份清單 DTO。
    ///
    /// 語意與改版前前端自己算的那一版完全相同：以「未結案（open／in_progress）的高＋中風險日」
    /// 依現行預設排序取前 <see cref="NextUnhandledScanSize"/> 筆，找出目前這筆的位置取它的下一筆；
    /// 目前這筆不在清單裡（例如剛結案）取第一筆；已是最後一筆時沒有下一筆。
    ///
    /// **窗口＝保留期，不得縮短**：這條捷徑是依處理狀態找案子而不是依日期，把窗口縮成近 N 天，
    /// 一件開了幾個月還沒結的案子就會從捷徑裡消失。效能由 <see cref="NextUnhandledSequenceCache"/> 吸收。
    ///
    /// 授權：可見範圍由 <see cref="IVisibilityService"/> 自己解析（不因為「內部呼叫既有服務」
    /// 就假設已經擋過），可見集合為空時直接回 null；同一份可見集合也是快取鍵的一部分。
    /// </summary>
    public NextUnhandledDto? FindNextUnhandled(long hostId, DateTime date)
    {
        var sequence = UnhandledSequence();
        if (sequence.Count == 0) return null;

        var key = date.ToString("yyyy-MM-dd");
        var index = sequence.FindIndex(x => x.HostId == hostId && x.Date == key);

        // 不在清單裡（剛結案／本來就不是未處理的高中風險日）→ 第一筆；否則取下一筆
        if (index < 0) return ToNextUnhandled(sequence[0]);
        return index + 1 < sequence.Count ? ToNextUnhandled(sequence[index + 1]) : null;
    }

    /// <summary>改版前前端送的 <c>pageSize=200</c>——沿用同一個掃描上限，捷徑語意才與改版前完全一致</summary>
    public const int NextUnhandledScanSize = 200;

    private static NextUnhandledDto ToNextUnhandled((long HostId, string Date) item) =>
        new() { HostId = item.HostId, Date = item.Date };

    /// <summary>捷徑清單的輕量序列（只有 hostId 與 date），跨請求快取；未命中時走一次慢路徑。</summary>
    private List<(long HostId, string Date)> UnhandledSequence()
    {
        var visibleHostIds = _visibility.GetVisibleHostIds();
        if (visibleHostIds.Count == 0) return new List<(long, string)>();

        var key = NextUnhandledSequenceCache.KeyOf(
            visibleHostIds.ToList(),
            ResolveVisibleSeverities()?.Select(s => s.ToString()).ToList(),
            ResolveVisibleDayRiskLevels()?.ToList());

        return _nextUnhandledCache.GetOrAdd(key, () => Search(new RecordSearchRequest
        {
            Statuses = new List<string> { HandlingStatuses.Open, HandlingStatuses.InProgress },
            RiskLevels = new List<string> { RiskLevels.High, RiskLevels.Medium },
            Page = 1,
            PageSize = NextUnhandledScanSize
        }, enforceCandidateLimit: false).Items.Select(i => (i.HostId, i.Date)).ToList());
    }

    /// <summary>
    /// 本頁涉及主機的全部進行中案件（docs/archive/FEEDBACK-4-PLAN.md §0.4-D／Q5）：清單「處理人」欄
    /// fallback 用——日層級從未指派、但當日問題屬進行中案件時，顯示案件處理人。
    /// </summary>
    private List<IssueCase> LoadOpenCases(List<DailyAnalysisRecord> records, HostLookup lookup)
    {
        if (records.Count == 0) return new List<IssueCase>();

        var hostNames = records.Select(r => HostNameOf(lookup, r))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return _cases.GetOpenMany(hostNames);
    }

    public PagedResult<RecordHostGroupDto> SearchByHost(RecordSearchRequest request)
    {
        // 全面 SQL 化（回饋十九輪批次E2）：改版前整批載入期間內全部紀錄再於記憶體 GroupBy，
        // 與 SearchByIssue 改版前同一種代價（問題數 × 主機數 × 天數）。改由
        // lf_daily_records／lf_top_issues 兩句 GROUP BY 回答，語意與篩選條件與 E1 對齊。
        var hostIds = ResolveVisibleHostIds(request);
        var (from, to) = ResolveDateRange(request);
        var (riskLevels, categories, minSeverity) = ParseAggregateFilters(request);
        var visibleSeverities = ResolveVisibleSeverities();

        var aggregates = _aggregates.AggregateByHost(
            _exclusions.Current(), from, to, hostIds, riskLevels, categories, request.EventId, request.Source, minSeverity, visibleSeverities);
        var hostsById = _hosts.GetAll().ToDictionary(h => h.HostId);

        var groups = aggregates
            .Select(a => new RecordHostGroupDto
            {
                HostId = a.HostId,
                HostName = hostsById.TryGetValue(a.HostId, out var h) ? h.HostName : string.Empty,
                HighRiskDays = a.HighRiskDays,
                MediumRiskDays = a.MediumRiskDays,
                LowRiskDays = a.LowRiskDays,
                CorrelationDays = a.CorrelationDays,
                Categories = a.Categories.ToList(),
                LatestDate = a.LatestDate.ToString("yyyy-MM-dd"),
                LatestRiskLevel = a.LatestRiskLevel,
                LatestHeadline = a.LatestHeadline,
                LatestAiPending = a.LatestAiPending,
                LatestAiDegradedAttempts = a.LatestAiDegradedAttempts,
                AiState = a.LatestAiState
            })
            .ToList();

        // 緊急程度：高風險日 → 關聯訊號日 → 中風險日（與明細排序、儀表板排行同一套）；
        // 表頭指定排序時改用單欄排序
        groups = (request.SortKey switch
        {
            "host" => request.Ascending
                ? groups.OrderBy(h => h.HostName, StringComparer.OrdinalIgnoreCase)
                : groups.OrderByDescending(h => h.HostName, StringComparer.OrdinalIgnoreCase),
            "highRisk" => request.Ascending ? groups.OrderBy(h => h.HighRiskDays) : groups.OrderByDescending(h => h.HighRiskDays),
            "mediumRisk" => request.Ascending ? groups.OrderBy(h => h.MediumRiskDays) : groups.OrderByDescending(h => h.MediumRiskDays),
            "lowRisk" => request.Ascending ? groups.OrderBy(h => h.LowRiskDays) : groups.OrderByDescending(h => h.LowRiskDays),
            "correlation" => request.Ascending ? groups.OrderBy(h => h.CorrelationDays) : groups.OrderByDescending(h => h.CorrelationDays),
            _ => groups.OrderByDescending(h => h.HighRiskDays)
                .ThenByDescending(h => h.CorrelationDays)
                .ThenByDescending(h => h.MediumRiskDays)
        }).ToList();

        return Paginate(groups, request);
    }

    public PagedResult<RecordDateGroupDto> SearchByDate(RecordSearchRequest request)
    {
        // 全面 SQL 化（回饋十九輪批次E2），語意與篩選條件與 SearchByHost／E1 對齊
        var hostIds = ResolveVisibleHostIds(request);
        var (from, to) = ResolveDateRange(request);
        var (riskLevels, categories, minSeverity) = ParseAggregateFilters(request);
        var visibleSeverities = ResolveVisibleSeverities();

        var aggregates = _aggregates.AggregateByDate(
            _exclusions.Current(), from, to, hostIds, riskLevels, categories, request.EventId, request.Source, minSeverity, visibleSeverities);

        var groups = aggregates
            .Select(a => new RecordDateGroupDto
            {
                Date = a.Date.ToString("yyyy-MM-dd"),
                HighRiskHosts = a.HighRiskHosts,
                MediumRiskHosts = a.MediumRiskHosts,
                LowRiskHosts = a.LowRiskHosts,
                CorrelationHosts = a.CorrelationHosts,
                Categories = a.Categories.ToList(),
                HostCount = a.HostCount
            })
            .ToList();

        groups = (request.SortKey switch
        {
            "hostCount" => request.Ascending ? groups.OrderBy(d => d.HostCount) : groups.OrderByDescending(d => d.HostCount),
            "highRisk" => request.Ascending ? groups.OrderBy(d => d.HighRiskHosts) : groups.OrderByDescending(d => d.HighRiskHosts),
            "mediumRisk" => request.Ascending ? groups.OrderBy(d => d.MediumRiskHosts) : groups.OrderByDescending(d => d.MediumRiskHosts),
            "lowRisk" => request.Ascending ? groups.OrderBy(d => d.LowRiskHosts) : groups.OrderByDescending(d => d.LowRiskHosts),
            "correlation" => request.Ascending ? groups.OrderBy(d => d.CorrelationHosts) : groups.OrderByDescending(d => d.CorrelationHosts),
            "date" when request.Ascending => groups.OrderBy(d => d.Date),
            _ => groups.OrderByDescending(d => d.Date)
        }).ToList();

        return Paginate(groups, request);
    }

    /// <summary>
    /// 問題查詢「依問題」視角（docs/archive/FEEDBACK-4-PLAN.md §4）：一列一個問題（Source＋EventId，
    /// 與 <see cref="RecordQueryHelpers.GroupIssuesBySignature"/> 同一個分組鍵），回答「這個問題影響
    /// 多大範圍、誰在處理」——依主機／依日期是「這台主機／這一天怎麼樣」，這裡反過來看「這個問題本身」。
    /// </summary>
    public IssueSearchResultDto SearchByIssue(RecordSearchRequest request)
    {
        // 全面 SQL 化（回饋十九輪批次E1）：改版前把期間內全部紀錄整批查回記憶體再 GroupBy——
        // 這正是需求「主視角改成問題」要用的那個畫面，卻是全站最慢的一條路徑（N3，2000 台環境下
        // 實測單次查詢超過 45 分鐘未返回）。現在改由 lf_top_issues 一次 GROUP BY 回答分組彙總，
        // 只在「最近一次出現快照」這一層（相對小的候選集：問題數 × 主機數，不是問題數 × 主機數 × 天數）
        // 才落回記憶體判定處理狀態。
        //
        // 這裡繞過 _repository.Query 的 ApplyVisibility，改直接呼叫 SQL 聚合查詢，
        // 所以可見範圍要自己算好再傳下去——空集合＝零結果，與既有的授權語意一致。
        var scope = ResolveIssueScope(request);
        var hostIds = scope.HostIds;
        var (from, to) = (scope.From, scope.To);
        var visibleSeverities = scope.VisibleSeverities;
        // 靜音排除條件隨範圍解析取一次（scope.Exclusion），本方法全部聚合共用
        var exclusion = scope.Exclusion;

        // 母體＝全站「日風險等級顯示」設定允許的主機日（**不是**畫面上的 chip——在依問題視角
        // chip 篩的是問題嚴重度，見下方）。與儀表板風險類型卡傳同一組值，兩邊才是同一個 universe，
        // 卡片數字才等於下鑽進來的筆數
        var aggregates = _aggregates.Aggregate(exclusion, from, to, hostIds, visibleSeverities, scope.DayRiskLevels);
        // 後段篩選（來源／事件／類別／問題嚴重度 chip／嚴重度門檻）只有一份：主清單與靜音清單都套它，
        // 註腳「另有 N 個問題靜音中」才是「在目前篩選下」被靜音藏起來的問題數
        var postFilter = IssuePostFilter(request);
        aggregates = aggregates
            .Where(a => postFilter((a.Source, a.EventId, a.Category, a.MaxSeverityRank)))
            .ToList();
        // 「N 個靜音中的問題未列出」：與上方主查詢同一組期間／可見主機／嚴重度／日風險等級母體，再套同一個後段篩選
        var mutedIssueCount = _aggregates
            .CurrentlyMutedIssues(exclusion, from, to, hostIds, visibleSeverities, scope.DayRiskLevels)
            .Count(m => postFilter((m.Source, m.EventId, m.Category, m.MaxSeverityRank)));

        if (aggregates.Count == 0) return WithDistinctHosts(Paginate(new List<IssueGroupDto>(), request), 0, mutedIssueCount);

        // 密度的分母＝查詢期間天數。篩選未指定日期時退回候選問題本身的跨度——
        // 「2/90 天」的意義完全取決於分母是什麼，不能讓它變成一個沒有定義的數字
        var periodDays = request.From.HasValue && request.To.HasValue
            ? Math.Max(1, (request.To.Value.Date - request.From.Value.Date).Days + 1)
            : Math.Max(1, (aggregates.Max(a => a.LastSeen.Date) - aggregates.Min(a => a.FirstSeen.Date)).Days + 1);

        // 問題負責人 badge（回饋十八輪批次F）與使用者字典：一次批次載入，避免逐群組各自查詢
        // （BuildIssueGroup 時代 N+1 的既有教訓，見批次A/D 的 issueOwnersByKey／usersById 設計）
        var issueOwnersByKey = IssueProfile.IndexByKey(_issueOwners?.GetAll() ?? new List<IssueProfile>());
        var usersById = _users.GetAll().ToDictionary(u => u.UserId);

        // 處理狀態的候選集只到「篩選後留下的問題 × 可見主機」這一層（不是問題 × 主機 × 天數），
        // 與 OccurrenceStatusResolver 共用批次D 已驗證過的骨架（IssueHandlingRollupQuery 同款）
        var issues = aggregates.Select(a => (a.Source, a.EventId)).ToList();
        var occurrences = _aggregates.LatestOccurrences(exclusion, issues, from, to, hostIds, visibleSeverities, scope.DayRiskLevels);
        var resolved = _statusResolver.Resolve(occurrences, from, to);

        // 依 (Source,EventId) 分桶——完整簽章鍵可能帶 Linux 的 EventKey 尾段（5 段），
        // 這裡刻意收斂回 4 段：Aggregate 本來就是依 (Source,EventId) 分組（未含 EventKey，
        // 見 IssueSignatureKey 的既有限制），兩邊分組粒度要對得上
        var resolvedByIssue = resolved
            .Select(r => (Sig: IssueSignatureKey.TryParseSignature(r.Occurrence.IssueKey), Resolved: r))
            .Where(x => x.Sig.HasValue)
            .GroupBy(x => x.Sig!.Value)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Resolved).ToList());

        // 機房級基準線（§G1）與 fleet 首見（§G4）：與 IssueRankingBuilder 共用同一個計算/介面，
        // 兩頁的「vs 基準」數字必然一致；只對本頁篩選後留下的問題查，不是整份表
        var (baselineFrom, baselineTo) = IssueBaselineCalculator.Window(to);
        var baselines = IssueBaselineCalculator.Compute(
            _aggregates.DailyHostCounts(exclusion, issues, baselineFrom, baselineTo, hostIds, scope.DayRiskLevels));
        // 靜音不排除：機房首見日是跨主機的機房級事實，與顯示決定無關
        var fleetFirstSeen = _aggregates.FirstSeenFor(IssueExclusion.None, issues);

        // 規則白話說明：以篩選後留下的問題為範圍批次查表（反映 Web 編輯），不在逐列時重覆讀取規則檔
        var rules = KnownIssueCatalog.ResolveRules(_rules);
        var explanations = issues
            .Distinct()
            .ToDictionary(
                i => i,
                i => KnownIssueCatalog.PlainExplanationFor(rules, i.Source, i.EventId));

        var groups = aggregates
            .Select(a => BuildIssueGroup(
                a,
                resolvedByIssue.TryGetValue((a.Source, a.EventId), out var occs) ? occs : new List<ResolvedOccurrence>(),
                periodDays, issueOwnersByKey, usersById, baselines, fleetFirstSeen,
                explanations.TryGetValue((a.Source, a.EventId), out var exp) ? exp : null,
                IssueNames.ForRules(rules, a.Source, a.EventId),
                KnownIssueCatalog.FindRuleByAggregateKey(rules, a.Source, a.EventId)?.Id))
            .ToList();

        // 處理概況三態過濾（§10）：篩的是群組層級的「處理概況」（open/in_progress/resolved）
        if (request.Statuses is { Count: > 0 } statuses)
        {
            var wanted = statuses.ToHashSet(StringComparer.OrdinalIgnoreCase);
            groups = groups.Where(g => wanted.Contains(g.GroupStatus)).ToList();
        }

        // 未指派過濾（§5/§10）：處理人清單為空＝這個問題沒有任何主機被指派
        if (request.Unassigned)
        {
            groups = groups.Where(g => g.Handlers.Count == 0).ToList();
        }

        groups = (request.SortKey switch
        {
            "severity" => request.Ascending
                ? groups.OrderBy(i => SeverityRank(i.MaxSeverity))
                : groups.OrderByDescending(i => SeverityRank(i.MaxSeverity)),
            "hostCount" => request.Ascending ? groups.OrderBy(i => i.HostCount) : groups.OrderByDescending(i => i.HostCount),
            "dayCount" => request.Ascending ? groups.OrderBy(i => i.DayCount) : groups.OrderByDescending(i => i.DayCount),
            "totalCount" => request.Ascending ? groups.OrderBy(i => i.TotalCount) : groups.OrderByDescending(i => i.TotalCount),
            "lastSeen" => request.Ascending ? groups.OrderBy(i => i.LastSeen) : groups.OrderByDescending(i => i.LastSeen),
            // 預設：影響範圍優先——最高嚴重度 → 主機數 → 總次數（§4 定案）
            _ => groups.OrderByDescending(i => SeverityRank(i.MaxSeverity))
                .ThenByDescending(i => i.HostCount)
                .ThenByDescending(i => i.TotalCount)
        }).ToList();

        // 去重主機總數（回饋二十輪 B2）：期間內符合條件的問題所影響的存活主機去重計數，
        // 定義與風險類型卡的主機數相同（同一台主機命中多個問題不重複計數）——
        // 列表各列的 HostCount 加總會大於這個值，前端要顯示的是這個才對得上卡片
        var distinctHostCount = groups
            .SelectMany(g => resolvedByIssue.TryGetValue((g.Source, g.EventId), out var occs) ? occs : Enumerable.Empty<ResolvedOccurrence>())
            .Select(r => r.Occurrence.HostId)
            .Distinct()
            .Count();

        var paged = Paginate(groups, request);
        foreach (var item in paged.Items)
        {
            // 已交辦＝檢視者範圍與查詢期間內、進行中案件已屬於交辦單的主機數——與分母（主機數）同一母體
            item.AssignedHostCount = resolvedByIssue.TryGetValue((item.Source, item.EventId), out var occs)
                ? occs.Where(r => r.OpenCase?.WorkOrderId != null).Select(r => r.Occurrence.HostId).Distinct().Count()
                : 0;
        }

        return WithDistinctHosts(paged, distinctHostCount, mutedIssueCount);
    }

    /// <summary>
    /// 出現點的「處理到哪」：交給 <see cref="OccurrenceStatusResolver"/>（唯一判定），交辦與待派試跑不另寫結案判斷。
    /// 掛在這裡是因為兩個呼叫端本來就持有它，不必為同一個判定各加一個相依。
    /// </summary>
    public List<ResolvedOccurrence> ResolveOccurrenceStatuses(
        IReadOnlyCollection<HostIssueOccurrence> occurrences, DateTime from, DateTime to) =>
        _statusResolver.Resolve(occurrences, from, to);

    /// <summary>
    /// 依問題視角的範圍解析（可見主機∩主機／群組篩選、期間、嚴重度可見性、日風險等級母體）。
    /// 公開給交辦單建單（<see cref="WorkOrderCommandService"/>）共用：建單的主機母體必須與
    /// 依問題視角該問題那一列的主機數同一口徑，所以兩邊只能經過這一份解析。
    /// 範圍一併帶上本次取得的靜音排除條件（<see cref="IssueScope.Exclusion"/>）；交辦單路徑刻意不用它（見該處註解）。
    /// </summary>
    public IssueScope ResolveIssueScope(RecordSearchRequest request)
    {
        var (from, to) = ResolveDateRange(request);
        return new IssueScope(ResolveVisibleHostIds(request), from, to, ResolveVisibleSeverities(), ResolveVisibleDayRiskLevels(),
            _exclusions.Current());
    }

    /// <summary>依問題視角的分頁結果沿用共用 Paginate，再附上去重主機總數</summary>
    private static IssueSearchResultDto WithDistinctHosts(PagedResult<IssueGroupDto> paged, int distinctHostCount, int mutedIssueCount) =>
        new()
        {
            Items = paged.Items,
            Page = paged.Page,
            PageSize = paged.PageSize,
            Total = paged.Total,
            DistinctHostCount = distinctHostCount,
            MutedIssueCount = mutedIssueCount
        };

    private static int SeverityRank(string severity) =>
        InputParsing.TryParseDefinedEnum<IssueSeverity>(severity, out var s) ? (int)s : -1;

    /// <summary>
    /// 單一問題分組的彙總 DTO（回饋十九輪批次E1，SQL 聚合結果版）。處理概況三態已由
    /// <see cref="OccurrenceStatusResolver"/> 逐主機判定好，這裡只負責彙整成三態計數與 DTO——
    /// 判定規則本身（案件優先／觀察到期／預設嚴重度）與改版前 BuildIssueGroup 完全共用
    /// <see cref="IssueGroupStatusResolver"/>，行為不變，只是資料來源從整批紀錄換成 SQL 快照。
    /// </summary>
    private IssueGroupDto BuildIssueGroup(
        IssueAggregate aggregate,
        List<ResolvedOccurrence> occurrences,
        int periodDays,
        IReadOnlyDictionary<(string SourceUpper, int EventId), List<long>> issueOwnersByKey,
        IReadOnlyDictionary<long, WebUser> usersById,
        IReadOnlyDictionary<(string SourceKey, int EventId), IssueBaselineCalculator.Baseline> baselines,
        IReadOnlyDictionary<(string SourceKey, int EventId), DateTime> fleetFirstSeen,
        string? plainExplanation,
        string issueLabel,
        string? ruleId)
    {
        // 同一台主機在這個 (Source,EventId) 底下可能有多筆快照：出現點是完整簽章鍵（含 EventKey 第五段），
        // 同主機多顆 PRTG sensor、Linux 同程式命中不同規則各自一筆。每台主機取**最差狀態**
        // （未處理 > 處理中 > 已處理，列舉順序即嚴重順序）——只要還有一筆未處理，這台就還沒處理完；
        // 取「最近出現那筆」會讓晚出現且已處理的 sensor 把另一顆未處理的蓋掉。同狀態時取最近出現者
        var perHost = WorstPerHost(occurrences).Values.ToList();

        int unhandled = 0, processing = 0, resolvedCount = 0, defaultIgnored = 0;
        // 預設不處理：這台主機所有出現點都沒有案件也沒有標記（A14），其餘已處理才算有人處理過
        var defaultHostIds = occurrences
            .GroupBy(o => o.Host.HostId)
            .Where(g => g.All(o => o.Status == HostIssueStatus.Resolved && o.OpenCase == null && o.Handling == null))
            .Select(g => g.Key)
            .ToHashSet();
        var handlerIds = new HashSet<long>();

        // 處理人仍留在 Handlers 清單（人還是那個人，只是這個問題現在該重新處理了，
        // 不是「沒人管」）——這一點與狀態判定分開處理，不受 IssueGroupStatusResolver 影響；
        // 從全部出現點收集，同主機多顆 sensor 各自有案件時不漏掉處理人
        foreach (var o in occurrences)
            if (o.OpenCase?.HandlerId.HasValue == true) handlerIds.Add(o.OpenCase.HandlerId.Value);

        foreach (var occ in perHost)
        {
            switch (occ.Status)
            {
                case HostIssueStatus.Open: unhandled++; break;
                case HostIssueStatus.Processing: processing++; break;
                case HostIssueStatus.Resolved:
                    if (defaultHostIds.Contains(occ.Host.HostId)) defaultIgnored++; else resolvedCount++;
                    break;
            }
        }

        // 已知問題說明：取整組（不分主機）最近一次出現那筆的標記，與改版前「群組內最新一筆
        // 紀錄的 KnownIssue」語意相同
        var latestKnownIssue = occurrences.OrderByDescending(o => o.Occurrence.LastSeen).FirstOrDefault()?.Occurrence.KnownIssue;

            var baselineKey = (SourceKey: WorkOrderIssueKey.SourceKeyOf(aggregate.Source), aggregate.EventId);
        baselines.TryGetValue(baselineKey, out var baseline);
        fleetFirstSeen.TryGetValue(baselineKey, out var firstSeenInFleet);

        var handlers = handlerIds
            .Select(id => new { Id = id, User = usersById.GetValueOrDefault(id) })
            .Where(x => !string.IsNullOrEmpty(x.User?.DisplayName))
            .OrderBy(x => x.User!.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(x => new IssueGroupHandlerDto { HandlerId = x.Id, DisplayName = x.User!.DisplayName, Account = x.User.Account })
            .ToList();

        return new IssueGroupDto
        {
            Source = aggregate.Source,
            EventId = aggregate.EventId,
            IssueLabel = issueLabel,
            Category = aggregate.Category,
            MaxSeverity = LegacySeverityRank.ToSeverity(aggregate.MaxSeverityRank).ToString(),
            HostCount = aggregate.HostCount,
            DayCount = aggregate.DayCount,
            // 溢位保護與排行卡（IssueRankingBuilder）同一寫法：全歷史區間的 SUM(event_count)
            // 在大規模環境可能超過 int 上限，unchecked 轉型會回繞成負數
            TotalCount = (int)Math.Min(aggregate.TotalCount, int.MaxValue),
            LastSeen = aggregate.LastSeen.ToString("yyyy-MM-dd"),

            // 時間形狀（§10.3）：全由 SQL 聚合結果既有的欄位帶出，不必額外查詢
            FirstSeen = aggregate.FirstSeen.ToString("yyyy-MM-dd"),
            ActiveDays = aggregate.ActiveDays,
            PeriodDays = periodDays,
            // 距今天數以分析資料的錨點（昨天）為準，不是真實今天（回饋十九輪批次C）：
            // 分析永遠只產到昨天，用真實今天算會讓「昨天發生的問題」顯示成「1 天前」，
            // 跟儀表板／報表的口徑（IssueRankingBuilder 同一批次的修法）對不起來
            DaysSinceLastSeen = Math.Max(0, (_clock.LocalToday().AddDays(-1) - aggregate.LastSeen.Date).Days),
            ElevatesDayRisk = aggregate.ElevatesDayRisk,

            KnownIssue = latestKnownIssue,
            PlainExplanation = plainExplanation,
            RuleId = string.IsNullOrEmpty(ruleId) ? null : ruleId,
            HandlingSummary = BuildHandlingSummary(unhandled, processing, resolvedCount, defaultIgnored),
            UnhandledCount = unhandled,
            InProgressCount = processing,
            ResolvedCount = resolvedCount,
            DefaultIgnoredCount = defaultIgnored,
            // 群組層級的處理概況三態（§10 篩選用）：有未處理→open；否則有處理中→in_progress；否則 resolved
            GroupStatus = unhandled > 0 ? HandlingStatuses.Open
                : processing > 0 ? HandlingStatuses.InProgress
                : HandlingStatuses.Resolved,
            Handlers = handlers,
            IssueOwnerNames = issueOwnersByKey.TryGetValue(IssueProfile.KeyOf(aggregate.Source, aggregate.EventId), out var ownerIds)
                ? ownerIds.Select(id => usersById.GetValueOrDefault(id))
                    .Where(u => u is { Active: true })
                    .Select(u => _displayNameService.WithAccount(u!.DisplayName, u.Account))
                    .ToList()
                : new List<string>(),

            BaselineMedianHostCount = baseline.MedianHostCount,
            BaselineLatestHostCount = baseline.LatestHostCount,
            BaselineDeviationMultiplier = baseline.DeviationMultiplier,
            BaselineOccurrenceDays = baseline.OccurrenceDays,
            FleetFirstSeen = (firstSeenInFleet == default ? aggregate.FirstSeen : firstSeenInFleet).ToString("yyyy-MM-dd")
        };
    }

    /// <summary>
    /// 依問題視角的可見主機範圍（回饋十九輪批次E1）：這裡繞過 _repository.Query，
    /// 所以要自己把 <see cref="IVisibilityService.GetVisibleHostIds"/> 與請求的 HostIds／GroupIds
    /// 交集起來——語意與 BuildFilter 的 HostIds／GroupIds 聯集邏輯相同，只是多疊一層可見範圍。
    /// 永遠回傳明確清單（空集合＝零結果），不回傳 null（與既有授權慣例一致）。
    /// </summary>
    private List<long> ResolveVisibleHostIds(RecordSearchRequest request)
    {
        var visible = _visibility.GetVisibleHostIds();
        var requested = RequestedHostIds(request);
        return requested == null ? visible.ToList() : visible.Where(requested.Contains).ToList();
    }

    /// <summary>
    /// 請求指定的主機：明確勾選的 HostIds 與群組展開的主機取聯集——兩個條件都是「我要看這些主機」，
    /// 不是互斥的兩種篩選（勾了群組又額外勾一台不在群組內的主機是常見用法）。
    /// 回傳 null＝沒有指定任何主機或群組（不限）；空集合＝指定了但一台都對不到（例如群組底下沒有主機），
    /// 呼叫端要回零筆，不能當成「不限」而列出全部可見主機。清單（BuildFilter）與依問題視角共用這一份。
    /// </summary>
    private HashSet<long>? RequestedHostIds(RecordSearchRequest request)
    {
        var hasHosts = request.HostIds is { Count: > 0 };
        var hasGroups = request.GroupIds is { Count: > 0 };
        if (!hasHosts && !hasGroups) return null;

        var hostIds = new HashSet<long>(request.HostIds ?? Enumerable.Empty<long>());
        if (hasGroups)
        {
            var wantedGroups = request.GroupIds!.ToHashSet();
            foreach (var host in _hosts.GetAll().Where(h => h.GroupIds.Any(wantedGroups.Contains)))
                hostIds.Add(host.HostId);
        }
        return hostIds;
    }

    /// <summary>期間未指定時退回全部歷史——SQL 聚合查詢需要具體的上下限，不能像 RecordQueryFilter
    /// 那樣用 null 代表不限制</summary>
    /// <summary>未帶 To 時的預設終點是**昨天**（分析錨點，回饋十九輪批次C／批次I 體檢補漏）：
    /// 分析永遠只產出到昨天，前端也一律以昨天為終點送出——預設用今天不會多查到任何紀錄
    /// （今天的紀錄不存在），但會讓基準線窗口（IssueBaselineCalculator.Window 以 to 為錨）
    /// 右移一天、實際只有 29 天樣本，與儀表板／報表的「vs 基準」數字對不起來。</summary>
    private (DateTime From, DateTime To) ResolveDateRange(RecordSearchRequest request) =>
        (request.From ?? DateTime.MinValue, request.To ?? _clock.LocalToday().AddDays(-1));

    /// <summary>
    /// SQL 聚合查詢共用的 RiskLevels／Categories／MinSeverity 解析（回饋十九輪批次E2）：
    /// 與 <see cref="BuildFilter"/> 對同一批 request 欄位的既有解析規則相同，避免兩份拷貝各自漂移。
    /// </summary>
    private static (IReadOnlySet<string>? RiskLevels, IReadOnlySet<IssueCategory>? Categories, IssueSeverity? MinSeverity)
        ParseAggregateFilters(RecordSearchRequest request)
    {
        var riskLevels = request.RiskLevels is { Count: > 0 } ? request.RiskLevels.ToHashSet() : null;

        IReadOnlySet<IssueCategory>? categories = null;
        if (request.Categories is { Count: > 0 })
        {
            var parsed = new HashSet<IssueCategory>();
            foreach (var name in request.Categories)
            {
                if (InputParsing.TryParseDefinedEnum<IssueCategory>(name, out var category)) parsed.Add(category);
            }
            if (parsed.Count > 0) categories = parsed;
        }

        IssueSeverity? minSeverity = null;
        if (!string.IsNullOrWhiteSpace(request.Severity) &&
            InputParsing.TryParseDefinedEnum<IssueSeverity>(request.Severity, out var parsedSeverity))
        {
            minSeverity = parsedSeverity;
        }

        return (riskLevels, categories, minSeverity);
    }

    /// <summary>
    /// SiteHidden 模式的問題嚴重度可見性（docs/archive/HISTORY.md S1）——這裡繞過
    /// <see cref="IRecordRepository"/> 的單一咽喉，必須自己把 <see cref="ISystemSettingsService.GetVisibleSeverities"/>
    /// 轉成 SQL 聚合查詢要的型別再傳下去，否則 SiteHidden 模式下應該被隱藏的問題會在
    /// 依問題／依主機／依日期視角重新冒出來。null＝DefaultHidden 模式，不限制。
    /// </summary>
    private IReadOnlySet<IssueSeverity>? ResolveVisibleSeverities() =>
        RecordRepository.ResolveVisibility(null, _settingsService.GetVisibleSeverities()).Severities;

    /// <summary>全站「日風險等級顯示」設定允許的等級（母體限制，與畫面 chip 無關）。
    /// 依問題視角用它當 universe，才會與儀表板風險類型卡是同一批主機日。</summary>
    private IReadOnlySet<string>? ResolveVisibleDayRiskLevels() =>
        RecordRepository.ResolveVisibility(_settingsService.GetVisibleDayRiskLevels(), null).RiskLevels;

    /// <summary>
    /// 依問題視角的後段篩選述詞（主清單與靜音清單共用，回饋第 47 輪 G-2a）。
    /// 輸入是問題層級的 (來源, 事件編號, 類別, 期間最高嚴重度)。
    /// <paramref name="riskLevelsAreIssueSeverity"/>：依問題視角的風險條件是問題嚴重度；明細的母體則是日風險等級，已在取數時套用。
    /// </summary>
    private static Func<(string Source, int EventId, string Category, int MaxSeverityRank), bool> IssuePostFilter(
        RecordSearchRequest request, bool riskLevelsAreIssueSeverity = true)
    {
        var eventId = request.EventId;
        var source = string.IsNullOrWhiteSpace(request.Source) ? null : request.Source;

        // 風險類型過濾（回饋十三輪新增項1）：這裡的 Category 已經是問題層級（一個 (Source,EventId)
        // 恆定一個類別），不像舊版 BuildFilter 的記錄層過濾需要另外疊加一層
        HashSet<string>? allowedCategories = request.Categories is { Count: > 0 } wantedCategories
            ? wantedCategories.ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;

        // 問題嚴重度過濾（docs/archive/FEEDBACK-8-PLAN.md #5）：這裡篩的是問題層級的期間內最高嚴重度
        // （聚合端已套用 LegacySeverityRank 正規化，不會再看到 Critical）。
        // 依問題視角是問題主視角，chip 一律是「問題嚴重度」語意，畫面上也這樣標示
        HashSet<IssueSeverity>? allowedSeverities = riskLevelsAreIssueSeverity && request.RiskLevels is { Count: > 0 } riskLevels
            ? riskLevels.SelectMany(MapRiskLevelToSeverities).ToHashSet()
            : null;

        // 嚴重度門檻（報表「類別×嚴重度」下鑽用，docs/WEB-SPEC.md）：語意同 RecordQueryFilter.MinSeverity
        // 「紀錄中任一問題簽章達到此嚴重度」，這裡的等價物是「問題期間內最高嚴重度達到門檻」
        int? minSeverityRank = !string.IsNullOrWhiteSpace(request.Severity) &&
            InputParsing.TryParseDefinedEnum<IssueSeverity>(request.Severity, out var minSeverity)
            ? (int)minSeverity
            : null;

        return a =>
            (!eventId.HasValue || a.EventId == eventId.Value) &&
            (source == null || SourceKeyComparer.Instance.Equals(a.Source, source)) &&
            (allowedCategories == null || allowedCategories.Contains(a.Category)) &&
            (allowedSeverities == null || allowedSeverities.Contains(LegacySeverityRank.ToSeverity(a.MaxSeverityRank))) &&
            (!minSeverityRank.HasValue || a.MaxSeverityRank >= minSeverityRank.Value);
    }

    /// <summary>
    /// 依問題視角的 chip → 問題嚴重度集合（docs/archive/FEEDBACK-8-PLAN.md #5）。Critical 併入
    /// 「高」：三級化後規則不再產出 Critical，只可能是歷史資料，概念上等同今日的「高」。
    /// </summary>
    private static IEnumerable<IssueSeverity> MapRiskLevelToSeverities(string riskLevel) => riskLevel switch
    {
        RiskLevels.High => new[] { IssueSeverity.High, IssueSeverity.Critical },
        RiskLevels.Medium => new[] { IssueSeverity.Medium },
        RiskLevels.Low => new[] { IssueSeverity.Low },
        _ => Array.Empty<IssueSeverity>()
    };

    /// <summary>「N 台未處理／M 台處理中」的三態摘要文字；全部有結論時省略未處理／處理中兩段</summary>
    private static string BuildHandlingSummary(int unhandled, int processing, int resolved, int defaultIgnored)
    {
        var parts = new List<string>();
        if (unhandled > 0) parts.Add($"{unhandled} 台未處理");
        if (processing > 0) parts.Add($"{processing} 台處理中");
        if (resolved > 0) parts.Add($"{resolved} 台已處理");
        if (defaultIgnored > 0) parts.Add($"{defaultIgnored} 台預設不處理");
        return parts.Count > 0 ? string.Join("／", parts) : "—";
    }

    /// <summary>每台主機取最差狀態的那一筆（未處理 ＞ 處理中 ＞ 已處理；同狀態取最近出現）——依問題列與展開列共用同一條規則。</summary>
    private static Dictionary<long, ResolvedOccurrence> WorstPerHost(IEnumerable<ResolvedOccurrence> occurrences) =>
        occurrences
            .GroupBy(o => o.Host.HostId)
            .ToDictionary(g => g.Key, g => g.OrderBy(o => o.Status).ThenByDescending(o => o.Occurrence.LastSeen).First());

    /// <summary>展開列最多列出幾個日期標籤；其餘以「另有 N 天」連到明細視角</summary>
    public const int IssueHostDateTagLimit = 14;

    /// <summary>
    /// 依問題視角的展開列（WEB-SPEC §10）：某個問題的受影響主機，一台一列。母體與該問題那一列相同
    /// （<see cref="ResolveIssueScope"/> 的可見主機、靜音、可見嚴重度與日風險等級），所以各列天數加總＝該列主機日數、列數＝該列主機數。
    /// 依主機分組後在伺服器端分頁；處理概況只對當頁主機判定（同 <see cref="SearchByIssue"/> 的規則：每台取最差狀態）。
    /// </summary>
    public PagedResult<IssueHostRowDto> SearchIssueHosts(RecordSearchRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Source) || request.EventId is not int eventId)
            throw DomainException.Validation("請指定問題的來源與事件 ID。");

        var scope = ResolveIssueScope(request);
        var days = _aggregates.IssueHostDays(scope.Exclusion, request.Source, eventId, scope.From, scope.To,
            scope.HostIds, scope.VisibleSeverities, scope.DayRiskLevels);
        var hosts = _hosts.GetAll().ToDictionary(h => h.HostId);

        // 排序：出現天數多的在前（越可能是持續性問題）；同天數以最近出現日新的在前；再同以主機名
        var groups = days
            .Where(d => hosts.ContainsKey(d.HostId))
            .GroupBy(d => d.HostId)
            .Select(g => (Host: hosts[g.Key], Days: g.OrderByDescending(d => d.Date).ToList()))
            .OrderByDescending(g => g.Days.Count)
            .ThenByDescending(g => g.Days[0].Date)
            .ThenBy(g => g.Host.HostName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var (page, pageSize) = Paging.Normalize(request.Page, request.PageSize);
        var pageGroups = groups.Skip((page - 1) * pageSize).Take(pageSize).ToList();

        var worst = pageGroups.Count == 0
            ? new Dictionary<long, ResolvedOccurrence>()
            : WorstPerHost(_statusResolver.Resolve(
                _aggregates.LatestOccurrences(scope.Exclusion, new[] { (request.Source, eventId) }, scope.From, scope.To,
                    pageGroups.Select(g => g.Host.HostId).ToList(), scope.VisibleSeverities, scope.DayRiskLevels),
                scope.From, scope.To));
        var usersById = _users.GetAll().ToDictionary(u => u.UserId);

        var items = pageGroups.Select(g =>
        {
            worst.TryGetValue(g.Host.HostId, out var resolved);
            var handler = resolved?.OpenCase?.HandlerId is long handlerId ? usersById.GetValueOrDefault(handlerId) : null;
            return new IssueHostRowDto
            {
                HostId = g.Host.HostId,
                HostName = g.Host.HostName,
                DayCount = g.Days.Count,
                LastSeen = g.Days[0].Date.ToString("yyyy-MM-dd"),
                OngoingAtPeriodEnd = g.Days[0].Date == scope.To.Date,
                Dates = g.Days.Take(IssueHostDateTagLimit).Select(d => d.Date.ToString("yyyy-MM-dd")).ToList(),
                MoreDays = Math.Max(0, g.Days.Count - IssueHostDateTagLimit),
                MaxSeverity = LegacySeverityRank.ToSeverity(g.Days.Max(d => d.SeverityRank)).ToString(),
                Status = resolved?.Status switch
                {
                    HostIssueStatus.Processing => HandlingStatuses.InProgress,
                    HostIssueStatus.Resolved => HandlingStatuses.Resolved,
                    _ => HandlingStatuses.Open
                },
                HandlerName = handler == null ? null : _displayNameService.WithAccount(handler.DisplayName, handler.Account)
            };
        }).ToList();

        return new PagedResult<IssueHostRowDto> { Items = items, Page = page, PageSize = pageSize, Total = groups.Count };
    }

    /// <summary>彙總視角的分頁：先群組再分頁（分頁在記憶體，資料量與明細視角同級）</summary>
    private static PagedResult<T> Paginate<T>(List<T> items, RecordSearchRequest request)
    {
        var (page, pageSize) = Paging.Normalize(request.Page, request.PageSize);

        return new PagedResult<T>
        {
            Items = items.Skip((page - 1) * pageSize).Take(pageSize).ToList(),
            Page = page,
            PageSize = pageSize,
            Total = items.Count
        };
    }

    private List<RecordHandling> LoadHandlings(List<DailyAnalysisRecord> records, HostLookup lookup)
    {
        if (records.Count == 0) return new List<RecordHandling>();

        var hostNames = records.Select(r => HostNameOf(lookup, r))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var from = records.Min(r => r.Date);
        var to = records.Max(r => r.Date);

        return _handlings.GetMany(hostNames, from, to);
    }

    private List<IssueHandling> LoadIssueHandlings(List<DailyAnalysisRecord> records, HostLookup lookup)
    {
        if (records.Count == 0) return new List<IssueHandling>();

        var hostNames = records.Select(r => HostNameOf(lookup, r))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return _issueHandlings.GetMany(hostNames, records.Min(r => r.Date), records.Max(r => r.Date));
    }

    /// <summary>本服務實例至今真正推導過幾次日狀態（回饋四十五輪 B2）。
    /// 記憶化是效能契約，沒有可觀測手段就無法守住——internal 僅供測試觀察
    /// （LogForesight.Web 已對 LogForesight.Tests 開放 InternalsVisibleTo），正式碼不消費它。</summary>
    internal int ProgressDerivationCount { get; private set; }

    /// <summary>
    /// 以紀錄物件為鍵的日狀態記憶化（回饋四十五輪 B2）：<see cref="DailyAnalysisRecord"/> 沒有覆寫
    /// Equals，字典預設就是參考相等——同一批撈回的紀錄物件在篩選／排序／投影之間一路是同一個實例。
    /// 行為與直接呼叫 <see cref="DeriveProgress"/> 完全相同，只是同一筆不再算第二次。
    /// </summary>
    private Func<DailyAnalysisRecord, DayHandlingDerivation.DayProgress> MemoizedProgress(
        HandlingIndex dayHandlings,
        List<IssueHandling> issueHandlings,
        HostLookup lookup,
        IReadOnlySet<IssueSeverity> unhandledSeverities,
        IssueExclusion exclusion)
    {
        var memo = new Dictionary<DailyAnalysisRecord, DayHandlingDerivation.DayProgress>();
        return record =>
        {
            if (memo.TryGetValue(record, out var cached)) return cached;
            var derived = DeriveProgress(record, dayHandlings, issueHandlings, lookup, unhandledSeverities, exclusion);
            memo[record] = derived;
            return derived;
        };
    }

    /// <summary>單筆紀錄的日狀態推導（方案 B）：日層級狀態 + 當日問題層級標記，走 DayHandlingDerivation 單點規則</summary>
    private DayHandlingDerivation.DayProgress DeriveProgress(
        DailyAnalysisRecord record,
        HandlingIndex dayHandlings,
        List<IssueHandling> issueHandlings,
        HostLookup lookup,
        IReadOnlySet<IssueSeverity> unhandledSeverities,
        IssueExclusion exclusion)
    {
        ProgressDerivationCount++;

        var dayStatus = FindHandling(dayHandlings, lookup, record)?.Status;
        var forDay = IssueHandlingsFor(record, issueHandlings, lookup);

        return DayHandlingDerivation.Derive(record.TopIssues, forDay, dayStatus, unhandledSeverities, exclusion, record.Date);
    }

    /// <summary>
    /// 逾期＝日層級 DueDate 過期且未結案，或任一問題層級「處理中」的 DueDate 過期
    /// （批次套用改版後，預計完成日主要落在問題層級，逾期判定兩層都要看）。
    /// Search 的分頁快速路徑與完整路徑各自傳入自己那份 handlings/issueHandlings，共用同一份判定。
    /// </summary>
    private bool ComputeIsOverdue(
        DailyAnalysisRecord record,
        HandlingIndex handlings,
        List<IssueHandling> issueHandlings,
        HostLookup lookup,
        Func<DailyAnalysisRecord, DayHandlingDerivation.DayProgress> progress,
        IssueExclusion exclusion)
    {
        var handling = FindHandling(handlings, lookup, record);
        var dayOverdue = handling?.DueDate.HasValue == true &&
                         handling.DueDate.Value.Date < _clock.LocalToday() &&
                         progress(record).IsUnresolved;
        return dayOverdue ||
               DayHandlingDerivation.HasOverdueIssue(IssueHandlingsFor(record, issueHandlings, lookup), _clock.LocalToday(), exclusion, record.Date);
    }

    /// <summary>該紀錄當日的問題層級標記（以現行主機名稱為鍵，同 HostNameOf 的合併語意）</summary>
    private static List<IssueHandling> IssueHandlingsFor(
        DailyAnalysisRecord record, List<IssueHandling> issueHandlings, HostLookup lookup)
    {
        var name = HostNameOf(lookup, record);
        return issueHandlings
            .Where(h => string.Equals(h.HostName, name, StringComparison.OrdinalIgnoreCase) &&
                        h.Date.Date == record.Date.Date)
            .ToList();
    }

    /// <summary>
    /// 紀錄對應的**現行**主機名稱——處理狀態以現行名稱為鍵（DayHandlingCommandService 一律由 hostId 解析），
    /// 所以合併前寫在舊識別下的紀錄要用存活主機的名稱去找，否則它們的處理狀態會全部看起來像未處理。
    /// 主機列查無對應時退回紀錄自帶的名稱快照。
    /// </summary>
    private static string HostNameOf(HostLookup lookup, DailyAnalysisRecord record) =>
        lookup.For(record)?.HostName ?? record.Host;

    /// <summary>
    /// 紀錄對應的日層級處理列：以現行主機名稱（不分大小寫）＋日期比對，同一鍵有多筆時取處理列清單順序中的第一筆。
    /// 查找表在 <see cref="HandlingIndex"/> 建一次，每筆紀錄一次雜湊查找，不再對每筆紀錄線性掃描全部處理列。
    /// </summary>
    private static RecordHandling? FindHandling(HandlingIndex handlings, HostLookup lookup, DailyAnalysisRecord record) =>
        handlings.Find(HostNameOf(lookup, record), record.Date.Date);

    /// <summary>本服務實例至今為處理列比對做過幾次檢視（建查找表時每列一次、每次查找一次）。
    /// 契約是「與紀錄數 × 處理列數無關」，沒有可觀測手段就無法守住——internal 僅供測試觀察，正式碼不消費它。</summary>
    internal long HandlingProbeCount => Interlocked.Read(ref _handlingProbes);

    private long _handlingProbes;

    private void CountProbes(int n) => Interlocked.Add(ref _handlingProbes, n);

    /// <summary>
    /// 日層級處理列的查找表：（主機名稱不分大小寫, 日期）→ 清單順序中的第一筆。
    /// 同一鍵有多筆時 <see cref="Dictionary{TKey,TValue}.TryAdd"/> 保留先加入的，與 <c>FirstOrDefault</c> 取到的相同。
    /// </summary>
    private sealed class HandlingIndex
    {
        private readonly Dictionary<(string Host, DateTime Date), RecordHandling> _byKey =
            new(HandlingKeyComparer.Instance);
        private readonly Action<int> _probe;

        public HandlingIndex(List<RecordHandling> handlings, Action<int> probe)
        {
            _probe = probe;
            foreach (var h in handlings)
                if (h.HostName != null) _byKey.TryAdd((h.HostName, h.Date.Date), h);
            _probe(handlings.Count);
        }

        public RecordHandling? Find(string hostName, DateTime date)
        {
            _probe(1);
            return _byKey.TryGetValue((hostName, date), out var h) ? h : null;
        }
    }

    private sealed class HandlingKeyComparer : IEqualityComparer<(string Host, DateTime Date)>
    {
        public static readonly HandlingKeyComparer Instance = new();

        public bool Equals((string Host, DateTime Date) x, (string Host, DateTime Date) y) =>
            x.Date == y.Date && string.Equals(x.Host, y.Host, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Host, DateTime Date) key) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(key.Host), key.Date);
    }

    /// <summary>
    /// 跨主機同簽章聚類（AI 歸納用）：母體是**明細清單在同一組條件下的那些主機日**，再留下符合來源、事件編號、
    /// 類別與嚴重度門檻的問題——AI 講的才是使用者正在看的那一份。風險層級因此是日風險等級，與明細清單同一語意。
    ///
    /// 沒有處理狀態類條件時由 <see cref="IIssueAggregateQuery.Aggregate"/> 一次聚合回答；
    /// 帶狀態／逾期／未指派時與清單共用 <see cref="LoadHandlingFiltered"/>，從同一批主機日的問題聚合。
    /// </summary>
    public List<IssueClusterDto> ClusterSignatures(RecordSearchRequest request)
    {
        var exclusion = _exclusions.Current();
        var postFilter = IssuePostFilter(request, riskLevelsAreIssueSeverity: false);
        var groups = NeedsHandlingFilter(request)
            ? ClustersOfHandlingFiltered(request, exclusion)
            : ClustersOfAllDays(request, exclusion);

        return groups
            .Where(g => postFilter((g.Cluster.Source, g.Cluster.EventId, g.Category, g.MaxSeverityRank)))
            .Select(g => g.Cluster)
            // 只保留跨主機的——單台出現的不叫「共通」，AI 歸納那些沒有價值
            .Where(c => c.HostCount > 1)
            .OrderByDescending(c => c.HostCount)
            .ThenByDescending(c => c.TotalCount)
            .Take(5)
            .ToList();
    }

    private IEnumerable<(IssueClusterDto Cluster, string Category, int MaxSeverityRank)> ClustersOfAllDays(
        RecordSearchRequest request, IssueExclusion exclusion)
    {
        // 沒帶起日時與明細清單同一個缺省下界；空的風險等級交集代表零筆，聚合介面對空集合就是這個語意
        var (_, to) = ResolveDateRange(request);
        var dayRiskLevels = RecordRepository.ResolveDayRiskLevels(
            ResolveVisibleDayRiskLevels(), request.RiskLevels is { Count: > 0 } levels ? levels : null);
        return _aggregates
            .Aggregate(exclusion, request.From ?? DefaultLookbackStart(), to, ResolveVisibleHostIds(request),
                ResolveVisibleSeverities(), dayRiskLevels)
            .Select(a => (Cluster(a.Source, a.EventId, a.HostCount, a.TotalCount), a.Category, a.MaxSeverityRank));
    }

    private IEnumerable<(IssueClusterDto Cluster, string Category, int MaxSeverityRank)> ClustersOfHandlingFiltered(
        RecordSearchRequest request, IssueExclusion exclusion)
    {
        var (records, lookup, _, _, _) = LoadHandlingFiltered(request, BuildFilter(request), exclusion, enforceCandidateLimit: true);
        return records
            .SelectMany(r => r.TopIssues
                .Where(i => !exclusion.IsMuted(i.Source, i.EventId, r.Date))
                .Select(i => (Host: HostNameOf(lookup, r), Issue: i)))
            .GroupBy(x => (Source: WorkOrderIssueKey.SourceKeyOf(x.Issue.Source), x.Issue.EventId))
            .Select(g => (
                Cluster(g.First().Issue.Source, g.Key.EventId,
                    g.Select(x => x.Host).Distinct(StringComparer.OrdinalIgnoreCase).Count(), g.Sum(x => (long)x.Issue.Count)),
                g.First().Issue.Category.ToString(),
                g.Max(x => (int)x.Issue.Severity)));
    }

    private static IssueClusterDto Cluster(string source, int eventId, int hostCount, long totalCount) => new()
    {
        Source = source,
        EventId = eventId,
        HostCount = hostCount,
        TotalCount = (int)Math.Min(totalCount, int.MaxValue)
    };

    /// <summary>
    /// 一組查詢條件的識別字串，供 AI 歸納組快取鍵：可見主機集合加上每一個會改變結果的條件。
    /// 排序與分頁不影響歸納內容，不列入（<c>AiQuerySummaryTests</c> 以反射檢查新增的條件有沒有漏）。
    /// </summary>
    public string ConditionKey(RecordSearchRequest request)
    {
        static string Join<T>(IEnumerable<T>? values) => values == null ? "*" : string.Join(",", values);
        return string.Join("|",
            VisibleHostKeyPart.Of(_visibility.GetVisibleHostIds()),
            Join(request.HostIds), Join(request.GroupIds),
            $"{request.From:yyyyMMdd}", $"{request.To:yyyyMMdd}",
            Join(request.RiskLevels), Join(request.Categories), request.Severity,
            request.EventId, request.Source,
            Join(request.Statuses), request.Overdue, request.Unassigned);
    }

    /// <summary>未指派（§5/§10）：日層級無處理人且無進行中案件涵蓋當日任一問題——與清單處理人欄
    /// 的案件 fallback（ToListItem）同語意，只是這裡回布林用於過濾。</summary>
    private bool IsUnassigned(DailyAnalysisRecord record, HostLookup lookup, HandlingIndex handlings, List<IssueCase> openCases)
    {
        if (FindHandling(handlings, lookup, record)?.HandlerId != null) return false;
        if (record.TopIssues.Count == 0) return true;
        var name = lookup.For(record)?.HostName ?? record.Host;
        var issueKeys = record.TopIssues.Select(IssueSignatureKey.For).ToHashSet(IssueSignatureKeyComparer.Instance);
        return !openCases.Any(c =>
            c.HandlerId.HasValue &&
            string.Equals(c.HostName, name, StringComparison.OrdinalIgnoreCase) &&
            issueKeys.Contains(c.IssueKey));
    }

    private RecordQueryFilter BuildFilter(RecordSearchRequest request)
    {
        var filter = new RecordQueryFilter
        {
            From = request.From,
            To = request.To,
            RiskLevels = request.RiskLevels is { Count: > 0 } ? request.RiskLevels : null,
            EventId = request.EventId,
            Source = request.Source
        };

        var hostIds = RequestedHostIds(request);
        if (hostIds != null)
        {
            // 每台主機展開成「本身＋已併入它的墓碑列」，篩選某台主機時才看得到它合併前的歷史；
            // 指定了卻對不到任何主機時是空清單（零筆），不是 null（不限）
            filter.Hosts = hostIds
                .SelectMany(id => _repository.ResolveHostKeys(id))
                .DistinctBy(k => k.HostId)
                .ToList();
        }

        if (request.Categories is { Count: > 0 })
        {
            var categories = new List<IssueCategory>();
            foreach (var name in request.Categories)
            {
                if (InputParsing.TryParseDefinedEnum<IssueCategory>(name, out var category))
                    categories.Add(category);
            }
            if (categories.Count > 0) filter.Categories = categories;
        }

        if (!string.IsNullOrWhiteSpace(request.Severity) &&
            InputParsing.TryParseDefinedEnum<IssueSeverity>(request.Severity, out var severity))
        {
            filter.MinSeverity = severity;
        }

        return filter;
    }

    private RecordListItemDto ToListItem(
        DailyAnalysisRecord record,
        HostLookup lookup,
        RecordHandling? handling,
        DayHandlingDerivation.DayProgress progress,
        bool isOverdue,
        IssueExclusion exclusion,
        List<IssueCase>? openCases = null)
    {
        // 顯示與連結一律指向**存活**主機：合併之後，舊識別的紀錄若還掛著舊 id，
        // 使用者點進去會落到已停用的墓碑列
        var host = lookup.For(record);
        var hostName = host?.HostName ?? record.Host;

        // 處理人 fallback（docs/archive/FEEDBACK-4-PLAN.md §0.4-D／Q5）：日層級有值時優先；否則若當日
        // 有問題屬進行中案件，顯示案件處理人（後綴「（案件）」）——否則 2.3 情境下狀態同步了、
        // 處理人卻空白，使用者會困惑。多個問題各自屬不同處理人的案件時取第一個命中的，
        // 這種混合情境本就罕見（多半是同一次指派建的案），不特別處理
        long? handlerId = handling?.HandlerId;
        var handlerFromCase = false;
        if (!handlerId.HasValue && openCases is { Count: > 0 } && record.TopIssues.Count > 0)
        {
            var issueKeys = record.TopIssues.Select(IssueSignatureKey.For).ToHashSet(IssueSignatureKeyComparer.Instance);
            var openCase = openCases.FirstOrDefault(c =>
                string.Equals(c.HostName, hostName, StringComparison.OrdinalIgnoreCase) &&
                issueKeys.Contains(c.IssueKey) && c.HandlerId.HasValue);
            if (openCase != null)
            {
                handlerId = openCase.HandlerId;
                handlerFromCase = true;
            }
        }
        var handlerUser = handlerId.HasValue ? _users.Get(handlerId.Value) : null;
        var handlerDisplayName = handlerUser?.DisplayName;

        return new RecordListItemDto
        {
            HostId = host?.HostId ?? 0,
            HostName = hostName,
            Date = record.Date.ToString("yyyy-MM-dd"),
            RiskLevel = record.RiskLevel,
            Headline = RecordStatsBuilder.HeadlineOf(record, exclusion),
            ErrorCount = record.ErrorCount,
            WarningCount = record.WarningCount,
            Categories = CategoryAggregator.Aggregate(record.TopIssues)
                .Select(c => c.Category.ToString())
                .ToList(),
            HasCorrelation = record.CorrelationAlerts.Count > 0,
            HasCoverageGap = record.HasCoverageGap,
            AiAnalyzed = record.AiAnalyzed,
            AiPending = record.AiPending,
            AiDegradedAttempts = record.AiDegradedAttempts,
            AiState = LogForesight.Core.Service.HostDayAiStatus.Of(record),
            PrtgOnly = record.LogSource == AnalysisLogSource.Prtg,
            // 對外三態（#12）：清單頁只呈現 未處理／處理中／已處理，結案類細節留給詳情頁
            HandlingStatus = HandlingStatuses.ExternalOf(progress.DayStatus),
            HandlingStatusText = HandlingStatusText(HandlingStatuses.ExternalOf(progress.DayStatus)),
            TotalIssues = progress.Total,
            ClosedIssues = progress.Closed,
            HandlerId = handlerId,
            HandlerName = handlerDisplayName,
            HandlerAccount = handlerUser?.Account,
            HandlerFromCase = handlerFromCase,
            IsOverdue = isOverdue
        };
    }

    /// <summary>對外三態文字（#12）：呼叫端一律先經 HandlingStatuses.ExternalOf，這裡只需覆蓋三態</summary>
    internal static string HandlingStatusText(string status) => status switch
    {
        HandlingStatuses.Open => "未處理",
        HandlingStatuses.InProgress => "處理中",
        HandlingStatuses.Resolved => "已處理",
        _ => status
    };

}

/// <summary>「下一筆未處理」捷徑的目標（回饋四十五輪 B2）：只有組連結需要的兩個欄位。
/// 沒有下一筆時整個回應是 null，呼叫端據此不顯示捷徑。</summary>
public class NextUnhandledDto
{
    public long HostId { get; set; }

    /// <summary>yyyy-MM-dd</summary>
    public string Date { get; set; } = string.Empty;
}

/// <summary>依問題視角的範圍（<see cref="RecordListQueryService.ResolveIssueScope"/>）</summary>
public sealed record IssueScope(
    IReadOnlyCollection<long> HostIds,
    DateTime From,
    DateTime To,
    IReadOnlySet<IssueSeverity>? VisibleSeverities,
    IReadOnlySet<string>? DayRiskLevels,
    IssueExclusion Exclusion);
