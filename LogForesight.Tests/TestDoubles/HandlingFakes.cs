using LogForesight.Core.Time;
using LogForesight.Web.Auth;
using LogForesight.Web.Models;
using LogForesight.Web.Models.Dto;
using LogForesight.Web.Repositories;
using LogForesight.Web.Services;

namespace LogForesight.Tests;

// ── 測試替身：HandlingService 相關 ───────────────────────────────────────────
// 原本都定義在 HandlingServiceTests.cs 檔尾，搬到這裡是因為之後 HandlingService
// 建構式改動（Phase 6-7 拆分 god class）時，改動範圍要集中在這一個檔案。

/// <summary>
/// 測試專用組裝門面：HandlingService 已依關注點拆成 DayHandlingCommandService／
/// IssueHandlingCommandService／HandlingHistoryQueryService＋共用的
/// HandlingProgressCalculator。既有測試大量呼叫「單一物件橫跨日/問題/查詢三種方法」
/// （例如同一個 fixture 先 Assign 再 GetLogs），這裡組裝成單一門面、保留原本
/// HandlingService 的建構參數與方法簽章，讓既有測試呼叫端零改動。
/// **僅供測試使用**，production 端一律直接注入拆分後的三個服務。
/// </summary>
internal class HandlingServiceFacade
{
    private readonly DayHandlingCommandService _day;
    private readonly IssueHandlingCommandService _issue;
    private readonly HandlingHistoryQueryService _history;

    /// <summary>門面內部組裝的交辦單 store：供測試斷言單與事件（日層級指派建單／收單）</summary>
    public FakeWorkOrderStore WorkOrders { get; }

    public HandlingServiceFacade(
        IRecordHandlingStore store,
        IIssueHandlingStore issueStore,
        IIssueCaseStore cases,
        IssueCaseCoordinator caseCoordinator,
        INoiseMarkStore noiseMarks,
        IRecordRepository repository,
        IHostStore hosts,
        IUserStore users,
        IVisibilityService visibility,
        ICurrentUser currentUser,
        IAuditService audit,
        ISystemSettingsStore settings,
        IUserGroupStore? groups = null,
        IIssueOwnerStore? issueOwners = null,
        LogForesight.Web.Services.Mail.MailNotificationService? mail = null,
        IIssueAggregateQuery? issueAggregates = null,
        IIssueExclusionSource? exclusions = null,
        // repository 是假倉儲時它本身就能查紀錄；給真倉儲的測試要另外傳紀錄 store
        IAnalysisRecordQuery? records = null)
    {
        var progress = new HandlingProgressCalculator(issueStore, store, cases, settings, new FixedIssueExclusionSource(IssueExclusion.None));
        // 能力解析（體檢 H1 的指派前檢查）：預設給一份空的群組 store——
        var capabilities = new LogForesight.Web.Auth.UserCapabilityResolver(groups ?? new FakeUserGroupStore(), hosts, issueOwners);
        var displayNames = new UserDisplayNameService(settings);
        var workOrderStore = new FakeWorkOrderStore(cases);
        WorkOrders = workOrderStore;
        var workOrders = new WorkOrderCoordinator(workOrderStore, cases, issueStore, caseCoordinator, store, hosts);
        var issueOwnerAdmin = new IssueOwnerAdminService(
            issueOwners ?? new FakeIssueOwnerStore(), issueAggregates ?? new FakeIssueAggregateQuery(), users,
            audit, currentUser, displayNames, workOrderStore, workOrders, TestPermissionStamps.Shared, new FakeRuleStore());
        _day = new DayHandlingCommandService(
            store, issueStore, workOrders, repository, hosts, users, visibility, currentUser, audit, settings, progress, capabilities,
            displayNames, new FakeRuleStore(), mail, issueOwners, noiseMarks, cases, exclusions);
        _issue = new IssueHandlingCommandService(
            store, issueStore, cases, caseCoordinator, workOrders, noiseMarks, repository, hosts, users, visibility, currentUser, audit, progress, capabilities,
            issueOwnerAdmin, displayNames, mail);
        _history = new HandlingHistoryQueryService(
            store, issueStore, cases, hosts, users, visibility, settings, repository, progress,
            new DayTodoCalculator(store, issueStore, hosts, settings, records ?? (IAnalysisRecordQuery)repository, issueAggregates ?? new FakeIssueAggregateQuery(), new FixedIssueExclusionSource(IssueExclusion.None)),
            displayNames, new FixedIssueExclusionSource(IssueExclusion.None), currentUser: currentUser);
    }

    public HandlingDto Get(long hostId, DateTime date) => _day.Get(hostId, date);
    public HandlingDto Update(long hostId, DateTime date, UpdateHandlingRequest request) => _day.Update(hostId, date, request);
    public HandlingDto Assign(long hostId, DateTime date, long? handlerId, bool reassign = false) => _day.Assign(hostId, date, handlerId, reassign);
    public HandlingAssignPreviewDto PreviewAssign(long hostId, DateTime date, long handlerId) => _day.PreviewAssign(hostId, date, handlerId);
    public IssueStatusResultDto SetIssueStatus(long hostId, DateTime date, SetIssueStatusRequest request) => _issue.SetIssueStatus(hostId, date, request);
    public BatchIssueStatusResultDto SetIssueStatusBatch(long hostId, DateTime date, BatchSetIssueStatusRequest request) => _issue.SetIssueStatusBatch(hostId, date, request);
    public IssueBulkClosePreviewDto PreviewBulkClose(string source, int eventId, DateTime? from, DateTime? to) => _issue.PreviewBulkClose(source, eventId, from, to);
    public BulkCloseIssueResultDto BulkCloseIssue(BulkCloseIssueRequest request) => _issue.BulkCloseIssue(request);
    public List<HandlingLogDto> GetLogs(long hostId, DateTime date) => _history.GetLogs(hostId, date);
    public HandlingTodoDto GetTodo(IReadOnlyCollection<DailyAnalysisRecord> records) => _history.GetTodo(records);
    public HandlerWorkloadDto GetHandlerWorkload(
        long userId, bool includeResolvedDays, int casesPage = 1, int daysPage = 1, int pageSize = 20, bool unresolvedOnly = false,
        string? hostNameFilter = null) =>
        _history.GetHandlerWorkload(userId, includeResolvedDays, casesPage, daysPage, pageSize, unresolvedOnly, hostNameFilter);
}

/// <summary>可見範圍固定為空——供工作頁的「檢視者可見範圍過濾」測試使用</summary>
internal class RestrictedVisibleService : IVisibilityService
{
    public IReadOnlySet<long> GetVisibleHostIds() => new HashSet<long>();
    public IReadOnlySet<long> GetVisibleHostIdsFor(long userId) => new HashSet<long>();
    public IReadOnlySet<long> GetOwnedHostIdsFor(long userId) => new HashSet<long>();
    public IReadOnlySet<long> GetGroupVisibleHostIdsFor(long userId) => new HashSet<long>();
    public IReadOnlyList<string> GetCaseGrantHostNames() => Array.Empty<string>();
    public bool IsCaseGrantOnly(long hostId) => false;
    public IReadOnlySet<string>? GetIssueKeyRestriction(long hostId) => null;
    public List<WebHost> GetVisibleHosts() => new();
    public void EnsureVisible(long hostId) => throw DomainException.NotFound("找不到這台主機。");
}

/// <summary>
/// 同時實作 <see cref="IAnalysisRecordQuery"/>（顯式介面實作）供 IssueCaseCoordinator 之類
/// 只用得到 Core 層查詢介面的呼叫端測試——**與 <see cref="IRecordRepository.Query"/> 刻意分開**：
/// 後者長期以來忽略 filter.Hosts（多個既有測試檔可能仰賴這個寬鬆行為），改動它有波及既有測試的風險；
/// 前者是全新介面、沒有既有行為要保留，直接做正確的主機過濾（HostMatcher），讓 Coordinator 的
/// 回溯關聯查詢在多主機測試情境下不會誤抓別台主機的紀錄。
/// </summary>
internal class FakeRecordRepository : IRecordRepository, IAnalysisRecordQuery
{
    private readonly FakeHostStore _hosts;
    private readonly List<DailyAnalysisRecord> _records = new();

    public FakeRecordRepository(FakeHostStore hosts) => _hosts = hosts;

    public void Add(DailyAnalysisRecord record) => _records.Add(record);

    List<DiskTrendEvidenceRecord> IAnalysisRecordQuery.QueryDiskTrendEvidence(
        IReadOnlyCollection<(long HostId, string SensorId)> hostSensors, DateTime from, DateTime to) =>
        hostSensors.Take(100).SelectMany(pair => _records.Where(r => r.HostId == pair.HostId
                && r.Date.Date >= from.Date && r.Date.Date <= to.Date
                && r.TopIssues.Any(i => i.Source == "PRTG:disk_free_trend" && i.LogName == "PRTG"
                    && i.EventId == 0 && i.EntryType == LogForesight.Core.Models.LogEntryType.Warning
                    && i.EventKey == $"prtg:disk_free_trend:{pair.SensorId}"))
            .OrderByDescending(r => r.Date).Take(1)
            .Select(r => new DiskTrendEvidenceRecord(r.HostId, r.Date, pair.SensorId,
                r.TopIssues.First(i => i.Source == "PRTG:disk_free_trend" && i.LogName == "PRTG"
                    && i.EventId == 0 && i.EntryType == LogForesight.Core.Models.LogEntryType.Warning
                    && i.EventKey == $"prtg:disk_free_trend:{pair.SensorId}")
                    .SampleMessages?.FirstOrDefault()?.Trim() is { Length: > 0 } detail
                        ? detail[..Math.Min(detail.Length, 200)] : null))).ToList();

    public DailyAnalysisRecord AddRecord(string hostName, DateTime date, params LogIssueSignature[] issues) =>
        AddRecord(hostName, date, "高", issues);

    public DailyAnalysisRecord AddRecord(string hostName, DateTime date, string risk, params LogIssueSignature[] issues)
    {
        var record = new DailyAnalysisRecord
        {
            Host = hostName,
            HostId = _hosts.FindByName(hostName)?.HostId ?? 0,
            Date = date,
            RiskLevel = risk,
            TopIssues = issues.ToList()
        };
        _records.Add(record);
        return record;
    }

    // 委派給下方 IAnalysisRecordQuery 的顯式實作（終檢輪修正）：原本這裡無視 filter 全量回傳，
    // 同一類別內的兩個 Query 各是一套語意——正是這輪在別的替身抓過的漂移家族。
    public List<DailyAnalysisRecord> Query(RecordQueryFilter filter, bool applyDayRiskVisibility = true) =>
        ((IAnalysisRecordQuery)this).Query(filter);

    /// <summary>記憶體實作沒有「整份 blob」與「輕量列」的區別，直接沿用 Query()（同 FakeAnalysisRecordQuery 的既有慣例）</summary>
    public List<DailyAnalysisRecord> QueryLightweight(RecordQueryFilter filter) =>
        ((IAnalysisRecordQuery)this).Query(filter);

    // ── IAnalysisRecordQuery（顯式實作，正確套用 filter.Hosts／From／To／RiskLevels）─────
    // RiskLevels 過濾（回饋十八輪批次A-4）：與 EfAnalysisRecordStore.ApplyPushableFilters
    // 同語意，避免與正式實作漂移（此類漂移過去曾在多個測試替身各自重演）。
    // From／To（回饋十八輪體檢輪修正）：原本漏了日期範圍過濾，與姊妹替身 FakeAnalysisRecordQuery
    // （StoreFakes.cs，同一輪已補過）不一致——同一介面的兩份替身語意要一致，不能各自漏一半。
    List<DailyAnalysisRecord> IAnalysisRecordQuery.Query(RecordQueryFilter filter)
    {
        IEnumerable<DailyAnalysisRecord> query = _records;
        if (filter.Hosts != null)
        {
            var matcher = new HostMatcher(filter.Hosts);
            query = query.Where(matcher.Matches);
        }
        if (filter.From != null)
        {
            query = query.Where(r => r.Date.Date >= filter.From.Value.Date);
        }
        if (filter.To != null)
        {
            query = query.Where(r => r.Date.Date <= filter.To.Value.Date);
        }
        if (filter.RiskLevels is { Count: > 0 })
        {
            query = query.Where(r => filter.RiskLevels.Contains(r.RiskLevel));
        }
        return query.ToList();
    }

    DailyAnalysisRecord? IAnalysisRecordQuery.GetOne(IReadOnlyCollection<HostKey> hosts, DateTime date)
    {
        var matcher = new HostMatcher(hosts);
        return _records.FirstOrDefault(r => matcher.Matches(r) && r.Date.Date == date.Date);
    }

    PagedResult<DailyAnalysisRecord> IAnalysisRecordQuery.QueryPage(RecordQueryFilter filter, int page, int pageSize, string? sortKey, bool ascending) =>
        throw new NotImplementedException();

    HashSet<(long HostId, DateTime Date)> IAnalysisRecordQuery.ListHostDates(DateTime from, DateTime to, bool logAnalysisOnly) =>
        throw new NotImplementedException();

    List<DailyAnalysisRecord> IAnalysisRecordQuery.QueryAiDegradedCases(DateTime from, DateTime to, int take) =>
        _records.Where(r => r.Date.Date >= from.Date && r.Date.Date <= to.Date
                && ((r.AiDegradedAttempts > 0 && (r.AiPending || r.AiDegradedAttempts >= AiDegradation.MaxAttempts))
                    || string.Equals(r.Headline, LogAnalysisService.AiFormatAnomalyHeadline, StringComparison.Ordinal)))
            .OrderByDescending(r => r.Date.Date).ThenBy(r => r.HostId).ThenBy(r => r.RecordId)
            .Take(Math.Max(take, 0)).ToList();

    List<DailyAnalysisRecord> IAnalysisRecordQuery.QueryPendingAi(int batchSize, PendingAiQuery? query) =>
        PendingAiFake.Query(_records, batchSize, query);

    int IAnalysisRecordQuery.CountPendingAi() => _records.Count(r => r.AiPending);

    /// <summary>批次候選日：主機比對沿用上方 Query，逐筆 TopIssues 以 IssueSignatureKey.For 組鍵（語意同 EF 實作）</summary>
    List<IssueDayHit> IAnalysisRecordQuery.IssueDaysFor(IReadOnlyCollection<HostKey> hosts, IReadOnlyCollection<string> issueKeys)
    {
        if (hosts.Count == 0 || issueKeys.Count == 0) return new List<IssueDayHit>();
        var keys = issueKeys.ToHashSet(StringComparer.Ordinal);
        return ((IAnalysisRecordQuery)this).Query(new RecordQueryFilter { Hosts = hosts })
            .SelectMany(r => r.TopIssues
                .Select(IssueSignatureKey.For)
                .Where(keys.Contains)
                .Select(key => new IssueDayHit(r.HostId, key, r.Date.Date)))
            .Distinct()
            .ToList();
    }

    /// <summary>強制重新分析：判準同正式實作——低風險日一律不標</summary>
    int IAnalysisRecordQuery.MarkAllForAiRerun()
    {
        var targets = _records.Where(r => r.RiskLevel != RiskLevels.Low).ToList();
        foreach (var r in targets) r.AiPending = true;
        return targets.Count;
    }

    public PagedResult<DailyAnalysisRecord> QueryPage(RecordQueryFilter filter, int page, int pageSize, string? sortKey = null, bool ascending = false)
    {
        var ordered = _records
            .OrderByDescending(r => r.RiskLevel == "高" ? 3 : r.RiskLevel == "中" ? 2 : r.RiskLevel == "低" ? 1 : 0)
            .ThenByDescending(r => r.CorrelationAlerts.Count > 0)
            .ThenByDescending(r => r.Date)
            .ToList();

        return new PagedResult<DailyAnalysisRecord>
        {
            Items = ordered.Skip((page - 1) * pageSize).Take(pageSize).ToList(),
            Page = page,
            PageSize = pageSize,
            Total = ordered.Count
        };
    }

    public DailyAnalysisRecord? GetOne(long hostId, DateTime date)
    {
        var host = _hosts.Get(hostId);
        return host == null
            ? null
            : _records.FirstOrDefault(r =>
                string.Equals(r.Host, host.HostName, StringComparison.OrdinalIgnoreCase) &&
                r.Date.Date == date.Date);
    }

    public List<HostKey> ResolveHostKeys(long hostId) =>
        HostIdentityResolver.Expand(_hosts.GetAll(), hostId);

    public WebHost? ResolveHost(string hostName) => _hosts.FindByName(hostName);
}

internal class FakeIssueHandlingStore : IIssueHandlingStore
{
    private readonly List<IssueHandling> _items = new();

    public List<IssueHandling> GetForDay(string hostName, DateTime date) =>
        _items.Where(h => string.Equals(h.HostName, hostName, StringComparison.OrdinalIgnoreCase) &&
                          h.Date.Date == date.Date).ToList();

    /// <summary>測試掛鉤：每次 GetMany 之前呼叫，用來模擬「計畫之後、協調器寫入之前」資料被別人改掉的競態</summary>
    public Action? BeforeGetMany { get; set; }

    public List<IssueHandling> GetMany(IEnumerable<string> hostNames, DateTime from, DateTime to)
    {
        BeforeGetMany?.Invoke();
        var names = hostNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return _items.Where(h => names.Contains(h.HostName) &&
                                 h.Date.Date >= from.Date && h.Date.Date <= to.Date).ToList();
    }

    public List<IssueHandling> GetByCase(string caseId) =>
        _items.Where(h => h.CaseId == caseId).ToList();

    public List<IssueHandling> GetByCases(IReadOnlyCollection<string> caseIds)
    {
        var ids = caseIds.ToHashSet(StringComparer.Ordinal);
        return _items.Where(h => h.CaseId != null && ids.Contains(h.CaseId)).ToList();
    }

    public void Save(IssueHandling handling) => SaveMany(new[] { handling });

    public void SaveMany(IEnumerable<IssueHandling> handlings)
    {
        foreach (var handling in handlings)
        {
            if (string.IsNullOrWhiteSpace(handling.Status))
            {
                Clear(handling.HostName, handling.Date, handling.IssueKey);
                continue;
            }

            var existing = _items.FirstOrDefault(h => Same(h, handling.HostName, handling.Date, handling.IssueKey));
            if (existing == null) { _items.Add(handling); continue; }
            existing.Status = handling.Status;
            existing.Note = handling.Note;
            existing.ActorId = handling.ActorId;
            existing.ActorAccount = handling.ActorAccount;
            existing.DueDate = handling.DueDate;
            existing.CaseId = handling.CaseId;
            existing.UpdatedAt = handling.UpdatedAt;
        }
    }

    public void Clear(string hostName, DateTime date, string issueKey) =>
        _items.RemoveAll(h => Same(h, hostName, date, issueKey));

    private static bool Same(IssueHandling h, string hostName, DateTime date, string issueKey) =>
        string.Equals(h.HostName, hostName, StringComparison.OrdinalIgnoreCase) &&
        h.Date.Date == date.Date && h.IssueKey == issueKey;
}

internal class FakeIssueCaseStore : IIssueCaseStore
{
    private readonly List<IssueCase> _items = new();

    public IssueCase? GetOpen(string hostName, string issueKey) =>
        _items.FirstOrDefault(c =>
            string.Equals(c.HostName, hostName, StringComparison.OrdinalIgnoreCase) &&
            c.IssueKey == issueKey && c.ClosedAt == null);

    public List<IssueCase> GetByHandler(long userId) => _items.Where(c => c.HandlerId == userId).ToList();

    public bool HasCaseOnHost(long handlerId, string hostName) =>
        _items.Any(c => c.HandlerId == handlerId && !c.Cancelled && HostNameKey.Of(c.HostName) == HostNameKey.Of(hostName));

    public HashSet<string> IssueKeysOnHost(long handlerId, string hostName) =>
        _items.Where(c => c.HandlerId == handlerId && !c.Cancelled && HostNameKey.Of(c.HostName) == HostNameKey.Of(hostName))
            .Select(c => c.IssueKey)
            .ToHashSet(StringComparer.Ordinal);

    public List<string> HostNamesWithCases(long handlerId) =>
        _items.Where(c => c.HandlerId == handlerId && !c.Cancelled)
            .Select(c => c.HostName)
            .Distinct()
            .ToList();

    /// <summary>同 EF 版：結案時間 &gt;= since 且狀態為 resolved</summary>
    public List<IssueCase> GetResolvedSince(DateTime since) =>
        _items.Where(c => c.ClosedAt != null && c.ClosedAt >= since && c.Status == IssueHandlingStatuses.Resolved).ToList();

    public List<IssueCase> GetOpenForHost(string hostName) =>
        _items.Where(c => string.Equals(c.HostName, hostName, StringComparison.OrdinalIgnoreCase) && c.ClosedAt == null).ToList();

    public List<IssueCase> GetMany(IEnumerable<string> hostNames)
    {
        var names = hostNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return _items.Where(c => names.Contains(c.HostName)).ToList();
    }

    public List<IssueCase> GetOpenByHandler(long userId) =>
        _items.Where(c => c.HandlerId == userId && c.ClosedAt == null).ToList();

    public int GetOpenKeysCalls { get; private set; }

    /// <summary>同 EF 版：全部進行中案件的（host_name_key, issue_key）</summary>
    public List<(string HostNameKey, string IssueKey)> GetOpenKeys()
    {
        GetOpenKeysCalls++;
        return _items.Where(c => c.ClosedAt == null).Select(c => (HostNameKey.Of(c.HostName), c.IssueKey)).ToList();
    }

    public IssueCase? Get(string caseId) => _items.FirstOrDefault(c => c.CaseId == caseId);

    /// <summary>批次入口與逐筆同語意——假實作沒有「整份讀改寫」的成本，行為一致即可</summary>
    public void SaveMany(IEnumerable<IssueCase> cases)
    {
        foreach (var issueCase in cases) Save(issueCase);
    }

    public void Save(IssueCase issueCase)
    {
        var existing = _items.FirstOrDefault(c => c.CaseId == issueCase.CaseId);
        if (existing == null)
        {
            // 同 EF 版：SourceName／EventId 由 IssueKey 算出，不採呼叫端填的值
            var parsed = IssueSignatureKey.TryParseSignature(issueCase.IssueKey);
            issueCase.SourceName = parsed?.Source;
            issueCase.EventId = parsed?.EventId;
            _items.Add(issueCase);
            return;
        }
        existing.Status = issueCase.Status;
        existing.HandlerId = issueCase.HandlerId;
        existing.Note = issueCase.Note;
        existing.DueDate = issueCase.DueDate;
        existing.FirstLinkedDate = issueCase.FirstLinkedDate;
        existing.LastLinkedDate = issueCase.LastLinkedDate;
        existing.ClosedAt = issueCase.ClosedAt;
        existing.UpdatedAt = issueCase.UpdatedAt;
        existing.WorkOrderId = issueCase.WorkOrderId;
        existing.DaySyncPending = issueCase.DaySyncPending;
        existing.Cancelled = issueCase.Cancelled;
        existing.BlocksRedispatch = issueCase.BlocksRedispatch;
        existing.DaySyncIntent = issueCase.DaySyncIntent;
    }

    private static bool SameIssue(IssueCase c, string source, int eventId) =>
        c.SourceName != null && c.EventId == eventId &&
        c.SourceName.ToUpperInvariant() == source.ToUpperInvariant();

    public List<IssueCase> GetOpenByIssue(string source, int eventId) =>
        _items.Where(c => c.ClosedAt == null && SameIssue(c, source, eventId)).ToList();

    public List<IssueCase> GetOpenMany(IEnumerable<string> hostNames, string source, int eventId)
    {
        var names = hostNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return _items.Where(c => names.Contains(c.HostName) && c.ClosedAt == null && SameIssue(c, source, eventId)).ToList();
    }

    public List<IssueCase> GetByWorkOrder(long workOrderId, int skip, int take) =>
        _items.Where(c => c.WorkOrderId == workOrderId)
            .OrderBy(c => c.HostName.ToUpperInvariant(), StringComparer.Ordinal)
            .ThenBy(c => c.CaseId, StringComparer.Ordinal)
            .Skip(skip).Take(take).ToList();

    public int CountByWorkOrder(long workOrderId) => _items.Count(c => c.WorkOrderId == workOrderId);

    /// <summary>讀取側改用的「今天」（觀察期、逾期判定）；測試注入假時鐘，沒設時用系統日期</summary>
    public TimeProvider? Clock { get; set; }

    public int GetActiveMemberSummariesCalls { get; private set; }
    public int GetClosedHistoryCalls { get; private set; }
    public int CountDistinctHostsCalls { get; private set; }

    /// <summary>同 EF 版：進行中且屬於某張單的成員；null＝全部交辦單</summary>
    public List<IssueCase> GetActiveMemberSummaries(IReadOnlyCollection<long>? workOrderIds)
    {
        GetActiveMemberSummariesCalls++;
        return _items.Where(c => c.ClosedAt == null && c.WorkOrderId != null
                                 && (workOrderIds == null || workOrderIds.Contains(c.WorkOrderId.Value))).ToList();
    }

    /// <summary>同 EF 版：已結案、未取消、指定主機與問題（來源不分大小寫）、結案時間不早於下限</summary>
    public List<IssueCase> GetClosedHistory(IEnumerable<string> hostNames, IReadOnlyCollection<(string Source, int EventId)> issues, DateTime? closedSince)
    {
        GetClosedHistoryCalls++;
        var names = hostNames.Select(HostNameKey.Of).ToHashSet(StringComparer.Ordinal);
        var wanted = issues.Select(i => (WorkOrderIssueKey.SourceKeyOf(i.Source), i.EventId)).ToHashSet();
        return _items.Where(c => c.ClosedAt != null && !c.Cancelled && c.SourceName != null && c.EventId != null
                                 && (closedSince == null || c.ClosedAt >= closedSince)
                                 && names.Contains(HostNameKey.Of(c.HostName))
                                 && wanted.Contains((WorkOrderIssueKey.SourceKeyOf(c.SourceName), c.EventId.Value))).ToList();
    }

    /// <summary>同 EF 版：每張單 host_name_key 去重的主機數，零成員的單不出現</summary>
    public Dictionary<long, int> CountDistinctHosts(IReadOnlyCollection<long> workOrderIds)
    {
        CountDistinctHostsCalls++;
        return _items.Where(c => c.WorkOrderId != null && workOrderIds.Contains(c.WorkOrderId.Value))
            .GroupBy(c => c.WorkOrderId!.Value)
            .ToDictionary(g => g.Key, g => g.Select(c => HostNameKey.Of(c.HostName)).Distinct().Count());
    }

    /// <summary>同 EF 版：狀態與主機名（大寫鍵）篩選，依主機名大寫、CaseId 排序後分頁</summary>
    public (List<IssueCase> Items, int Total) QueryMembers(WorkOrderMemberQuery q)
    {
        WorkOrderQueries.Validate(q);
        var today = Clock?.LocalToday() ?? DateTime.Today;
        var keys = q.HostNameKeys?.Select(HostNameKey.Of).ToHashSet(StringComparer.Ordinal);

        var matched = _items.Where(c => c.WorkOrderId == q.WorkOrderId)
            .Where(c => keys == null || keys.Contains(HostNameKey.Of(c.HostName)))
            .Where(c => q.Status switch
            {
                WorkOrderQueries.StatusActive => c.ClosedAt == null,
                WorkOrderQueries.StatusClosed => c.ClosedAt != null,
                WorkOrderQueries.StatusEscalated => c.ClosedAt == null && c.Status == IssueHandlingStatuses.Escalated,
                WorkOrderQueries.StatusOverdue => WorkOrderQueries.IsOverdue(c, today),
                _ => true
            })
            .ToList();

        // 同 EF 版：「全部」＝主機、建立日新到舊、案件編號；其餘＝主機、案件編號
        matched = (q.Status == WorkOrderQueries.StatusAll
                ? matched.OrderBy(c => HostNameKey.Of(c.HostName), StringComparer.Ordinal)
                    .ThenByDescending(c => c.CreatedAt).ThenBy(c => c.CaseId, StringComparer.Ordinal)
                : matched.OrderBy(c => HostNameKey.Of(c.HostName), StringComparer.Ordinal)
                    .ThenBy(c => c.CaseId, StringComparer.Ordinal))
            .ToList();

        return (matched.Skip((q.Page - 1) * q.PageSize).Take(q.PageSize).ToList(), matched.Count);
    }

    /// <summary>同 EF 版：旗標為真者依 UpdatedAt、CaseId 升冪取前 take 筆</summary>
    public List<IssueCase> GetDaySyncPending(int take) =>
        _items.Where(c => c.DaySyncPending)
            .OrderBy(c => c.UpdatedAt)
            .ThenBy(c => c.CaseId, StringComparer.Ordinal)
            .Take(take).ToList();

    public int CountDaySyncPending() => _items.Count(c => c.DaySyncPending);

    /// <summary>同 EF 版：存的意圖序列化字串與傳入者相等才清</summary>
    public bool ClearDaySyncPendingIfUnchanged(string caseId, CaseDayIntent intent)
    {
        var existing = _items.FirstOrDefault(c => c.CaseId == caseId);
        if (existing == null || existing.DaySyncIntent == null) return false;
        if (EfIssueCaseStore.SerializeIntent(existing.DaySyncIntent) != EfIssueCaseStore.SerializeIntent(intent)) return false;
        existing.DaySyncPending = false;
        existing.DaySyncIntent = null;
        return true;
    }
}

internal class FakeNoiseMarkStore : INoiseMarkStore
{
    private readonly List<NoiseMark> _items = new();

    public List<NoiseMark> GetForHost(string hostName) =>
        _items.Where(m => string.Equals(m.HostName, hostName, StringComparison.OrdinalIgnoreCase)).ToList();

    public NoiseMark? Get(string hostName, string issueKey) =>
        _items.FirstOrDefault(m => Same(m, hostName, issueKey));

    public List<NoiseMark> GetAll() => _items.ToList();

    public void Save(NoiseMark mark)
    {
        var existing = _items.FirstOrDefault(m => Same(m, mark.HostName, mark.IssueKey));
        if (existing == null) { _items.Add(mark); return; }
        existing.MarkedByAccount = mark.MarkedByAccount;
        existing.MarkedAt = mark.MarkedAt;
        existing.Note = mark.Note;
    }

    public void Delete(string hostName, string issueKey) =>
        _items.RemoveAll(m => Same(m, hostName, issueKey));

    private static bool Same(NoiseMark m, string hostName, string issueKey) =>
        string.Equals(m.HostName, hostName, StringComparison.OrdinalIgnoreCase) && m.IssueKey == issueKey;
}

internal class FakeSystemSettingsStore : ISystemSettingsStore
{
    private SystemSettings _settings = new();

    /// <summary>模擬 blob 讀取失敗／並發衝突（回饋十五輪體檢批G）：驗證「settings 讀取本身
    /// 拋例外時，呼叫端不能被弄掛」這類防線用，預設 null＝正常運作。</summary>
    public Exception? ThrowOnGet { get; set; }

    public SystemSettings Get() => ThrowOnGet != null ? throw ThrowOnGet : _settings;

    public SystemSettings Update(Action<SystemSettings> mutation)
    {
        mutation(_settings);
        return _settings;
    }
}

internal class FakeHandlingStore : IRecordHandlingStore
{
    public List<RecordHandlingLog> GetReassignments(long previousHandlerId, DateTime from) =>
        _logs.Where(l => l.Action == HandlingActions.CaseReassign && l.PreviousHandlerId == previousHandlerId &&
                         l.CaseId != null && l.CreatedAt >= from)
            .OrderByDescending(l => l.CreatedAt).ThenByDescending(l => l.LogId).ToList();
    private readonly List<RecordHandling> _handlings = new();
    private readonly List<RecordHandlingLog> _logs = new();
    private long _nextLogId = 1;

    public RecordHandling? Get(string hostName, DateTime date) =>
        _handlings.FirstOrDefault(h =>
            string.Equals(h.HostName, hostName, StringComparison.OrdinalIgnoreCase) &&
            h.Date.Date == date.Date);

    public List<RecordHandling> GetMany(IEnumerable<string> hostNames, DateTime from, DateTime to)
    {
        var names = hostNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return _handlings.Where(h => names.Contains(h.HostName)).ToList();
    }

    public List<RecordHandling> GetByHandler(long userId) =>
        _handlings.Where(h => h.HandlerId == userId).ToList();

    public void Save(RecordHandling handling)
    {
        var existing = Get(handling.HostName, handling.Date);
        if (existing == null)
        {
            _handlings.Add(handling);
            return;
        }

        existing.Status = handling.Status;
        existing.HandlerId = handling.HandlerId;
        existing.DueDate = handling.DueDate;
        existing.Note = handling.Note;
        existing.UpdatedAt = handling.UpdatedAt;
    }

    public void AppendLog(RecordHandlingLog log)
    {
        log.LogId = _nextLogId++;
        if (log.CreatedAt == default) log.CreatedAt = DateTime.Now;
        _logs.Add(log);
    }

    public void AppendLogs(IReadOnlyList<RecordHandlingLog> logs)
    {
        foreach (var log in logs)
        {
            ((IRecordHandlingStore)this).AppendLog(log);
        }
    }

    public List<RecordHandlingLog> GetLogs(string hostName, DateTime date) =>
        _logs.Where(l =>
                string.Equals(l.HostName, hostName, StringComparison.OrdinalIgnoreCase) &&
                l.Date.Date == date.Date)
            .OrderBy(l => l.LogId)
            .ToList();
}

internal class FakeAiProbeService : IAiProbeService
{
    public AiProbeResult LatestResult { get; set; } = new(false, AiProbeStatus.NotProbed, "AI 尚未探活", DateTime.MinValue);

    public Func<CancellationToken, Task<AiProbeResult>>? OnRefresh { get; set; }

    public Task<AiProbeResult> RefreshAsync(CancellationToken ct = default)
    {
        if (OnRefresh != null)
            return OnRefresh(ct);
        return Task.FromResult(LatestResult);
    }
}
