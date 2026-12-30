using LogForesight.Web.Models;
using LogForesight.Web.Models.Dto;
using LogForesight.Web.Repositories;
using LogForesight.Core.Persistence.Sql;

namespace LogForesight.Web.Services;

/// <summary>
/// 處理狀態的查詢面：處理歷程、全站待辦（儀表板/報表共用）、處理人員工作頁
/// （docs/WEB-SPEC.md §9.3、§9.4a）。寫入操作見 <see cref="DayHandlingCommandService"/>／
/// <see cref="IssueHandlingCommandService"/>。
///
/// <see cref="GetTodo"/>：全站待辦（儀表板 KPI／報表處理進度共用，docs/archive/HISTORY.md S3）：
/// 未處理與逾期。**母體（高＋中風險日）由本方法內部強制套用**——呼叫端傳整批候選紀錄即可，
/// 不必（也不應該）自己先過濾，否則「待辦只算高＋中風險日」這條規則遲早在某個新呼叫端漏掉。
/// 低風險日全站一律不進待辦（全塞進來待辦永遠爆量，等於沒有待辦）。
/// **沒有 handling 列的風險日也要算未處理**（與問題查詢清單同一套語意），
/// 只數 handling.json 既有列會漏掉所有「從未被動過」的新問題。
/// </summary>
public class HandlingHistoryQueryService
{
    private readonly IRecordHandlingStore _store;
    private readonly IIssueHandlingStore _issueStore;
    private readonly IIssueCaseStore _cases;
    private readonly IHostStore _hosts;
    private readonly IUserStore _users;
    private readonly IVisibilityService _visibility;
    private readonly ISystemSettingsStore _settings;
    private readonly IRecordRepository _repository;
    private readonly HandlingProgressCalculator _progress;
    private readonly IIssueAggregateQuery _aggregateQuery;
    private readonly IUserDisplayNameService _displayNameService;
    private readonly IIssueExclusionSource _exclusions;

    private readonly TimeProvider _clock;
    private readonly LogForesight.Web.Auth.ICurrentUser? _currentUser;

    public HandlingHistoryQueryService(
        IRecordHandlingStore store,
        IIssueHandlingStore issueStore,
        IIssueCaseStore cases,
        IHostStore hosts,
        IUserStore users,
        IVisibilityService visibility,
        ISystemSettingsStore settings,
        IRecordRepository repository,
        HandlingProgressCalculator progress,
        IIssueAggregateQuery aggregateQuery,
        IUserDisplayNameService displayNameService,
        IIssueExclusionSource exclusions,
        TimeProvider? clock = null,
        LogForesight.Web.Auth.ICurrentUser? currentUser = null)
    {
        _clock = clock ?? TimeProvider.System;
        _currentUser = currentUser;
        _store = store;
        _issueStore = issueStore;
        _cases = cases;
        _hosts = hosts;
        _users = users;
        _visibility = visibility;
        _settings = settings;
        _repository = repository;
        _progress = progress;
        _aggregateQuery = aggregateQuery;
        _displayNameService = displayNameService;
        _exclusions = exclusions;
    }

    public List<HandlingLogDto> GetLogs(long hostId, DateTime date)
    {
        var host = RequireVisibleHost(hostId);

        // 案件授與者只看得到自己被交辦問題的歷程（docs/archive/FEEDBACK-10-PLAN.md §7）：
        // 歷程列含 IssueLabel（「Source EventId」）與處理說明，不過濾等於把同一天其他問題的
        // 處理過程一起交出去。**日層級的列（IssueKey 為空）也一併排除**——那是整天的狀態敘事，
        // 不屬於單一問題的交辦範圍
        var allowed = _visibility.GetIssueKeyRestriction(hostId);

        return _store.GetLogs(host.HostName, date)
            .Where(log => allowed == null || (log.IssueKey != null && allowed.Contains(log.IssueKey)))
            .Select(log => new HandlingLogDto
            {
                Action = log.Action,
                ActionText = HandlingTextHelpers.ActionText(log.Action),
                Status = log.Status,
                // 歷程列同時有整天狀態與問題狀態（含「觀察中」）：問題狀態的對照表涵蓋兩者
                StatusText = HandlingTextHelpers.IssueStatusText(log.Status),
                // 純顯示字串（歷程列的「處理人：X」），走全站統一的「顯示名稱(帳號)」
                // ——docs/archive/FEEDBACK-10-PLAN.md §6
                HandlerName = log.HandlerId.HasValue ? ResolveHandlerName(log.HandlerId.Value) : null,
                Note = log.Note,
                IssueLabel = log.IssueLabel,
                ActorAccount = log.ActorAccount,
                ActorDisplayName = _users.FindByAccount(log.ActorAccount) is { } actor ? _displayNameService.Of(actor.DisplayName) : null,
                CreatedAt = log.CreatedAt
            })
            .ToList();
    }

    private string ResolveHandlerName(long userId)
    {
        var user = _users.Get(userId);
        return NameFormat.UserLabel(_displayNameService, user);
    }

    /// <summary>報表顯示範圍（§5）：單選過濾——一個母體對應一組明確語意。</summary>
    public static class HandlingScopes
    {
        public const string All = "all";               // 全部（不過濾）
        public const string Unresolved = "unresolved"; // 未結案（排除已結案）
        public const string Open = "open";             // 未處理（再排除處理中）
        public const string Unassigned = "unassigned"; // 未指派

        public static readonly string[] Valid = { All, Unresolved, Open, Unassigned };
        public static string Normalize(string? scope) =>
            scope != null && Valid.Contains(scope) ? scope : All;
    }

    /// <summary>
    /// 報表顯示範圍過濾（§5）：先過濾再聚合，KPI／趨勢／類型分布／排行／占比全部反映同一範圍。
    /// 範圍只對「需注意的」高＋中風險日有意義——scope≠all 時低風險日一律排除（它們不在待辦
    /// 語意內），使用者要看全部就選「全部」。狀態推導與 <see cref="GetTodo"/>／問題查詢清單同一套
    /// （DayHandlingDerivation），不另發明第二份語意；未指派＝日層級無處理人且無案件涵蓋。
    /// </summary>
    /// <param name="exclusion">呼叫端同一次請求取得的靜音排除條件（狀態推導用）</param>
    public List<DailyAnalysisRecord> FilterByScope(IssueExclusion exclusion, IReadOnlyCollection<DailyAnalysisRecord> records, string scope)
    {
        scope = HandlingScopes.Normalize(scope);
        if (scope == HandlingScopes.All) return records.ToList();

        var actionable = records.Where(r => RiskLevels.IsActionable(r.RiskLevel)).ToList();
        if (actionable.Count == 0) return new List<DailyAnalysisRecord>();

        return FilterByScope(exclusion, actionable, scope, LoadScopeContext(actionable));
    }

    /// <summary>
    /// 一次載入範圍過濾需要的主機索引與三張處理表。呼叫端要對多組紀錄（例如報表的本期與前期）
    /// 套同一個範圍時，先以涵蓋全部紀錄的集合載入一次，再逐組傳入多載的 FilterByScope，
    /// 避免每組各載一次處理表。<paramref name="actionable"/> 應只含高／中風險紀錄；
    /// 空集合（期間內沒有高／中風險日）回傳空的預載資料，不查處理表。
    /// </summary>
    internal ScopeContext LoadScopeContext(IReadOnlyCollection<DailyAnalysisRecord> actionable)
    {
        var lookup = new HostLookup(_hosts.GetAll());
        var unhandledSeverities = _settings.Get().ParseUnhandledSeverities();
        // 報表合併查詢的兩期可能都沒有高／中風險日（安靜的一週、新安裝）：Min／Max 對空集合會擲例外
        if (actionable.Count == 0)
            return new ScopeContext(lookup, new(), new(), new(), unhandledSeverities);

        var hostNames = actionable.Select(r => lookup.For(r)?.HostName ?? r.Host).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var from = actionable.Min(r => r.Date);
        var to = actionable.Max(r => r.Date);
        var handlings = _store.GetMany(hostNames, from, to);
        var issueHandlings = _issueStore.GetMany(hostNames, from, to);
        var openCases = _cases.GetOpenMany(hostNames).Where(c => c.HandlerId.HasValue).ToList();

        // 迴圈外先建索引：3000 台 × 366 天下，迴圈內線性搜尋是 10^10 次字串比對。
        // 鍵一律走 HostNameKey.Of——原本是 OrdinalIgnoreCase 比對，改用字典後若自己寫大小寫
        // 轉換，兩套正規化規則遲早漂移，症狀是「名稱大小寫不同的主機處理狀態突然全部對不上」。
        // ToDictionary 不怕撞鍵：lf_record_handling 對 (host_name_key, record_date) 有 unique 索引。
        var handlingDict = handlings.ToDictionary(h => (HostNameKey.Of(h.HostName), h.Date.Date));
        var issueHandlingDict = issueHandlings
            .GroupBy(h => (HostNameKey.Of(h.HostName), h.Date.Date))
            .ToDictionary(g => g.Key, g => g.ToList());
        var openCasesDict = openCases
            .GroupBy(c => HostNameKey.Of(c.HostName))
            .ToDictionary(g => g.Key, g => g.ToList());

        return new ScopeContext(lookup, handlingDict, issueHandlingDict, openCasesDict, unhandledSeverities);
    }

    /// <summary>範圍過濾所需的預載資料（見 <see cref="LoadScopeContext"/>）。</summary>
    internal sealed class ScopeContext
    {
        internal ScopeContext(
            HostLookup lookup,
            Dictionary<(string, DateTime), RecordHandling> handlingDict,
            Dictionary<(string, DateTime), List<IssueHandling>> issueHandlingDict,
            Dictionary<string, List<IssueCase>> openCasesDict,
            HashSet<IssueSeverity> unhandledSeverities)
        {
            Lookup = lookup;
            HandlingDict = handlingDict;
            IssueHandlingDict = issueHandlingDict;
            OpenCasesDict = openCasesDict;
            UnhandledSeverities = unhandledSeverities;
        }

        internal HostLookup Lookup { get; }
        internal Dictionary<(string, DateTime), RecordHandling> HandlingDict { get; }
        internal Dictionary<(string, DateTime), List<IssueHandling>> IssueHandlingDict { get; }
        internal Dictionary<string, List<IssueCase>> OpenCasesDict { get; }
        internal HashSet<IssueSeverity> UnhandledSeverities { get; }
    }

    /// <summary>以預載的 <paramref name="ctx"/> 做逐筆判定（逐筆規則只在這裡一份）；只處理高／中風險日。</summary>
    internal List<DailyAnalysisRecord> FilterByScope(
        IssueExclusion exclusion, IReadOnlyCollection<DailyAnalysisRecord> records, string scope, ScopeContext ctx)
    {
        scope = HandlingScopes.Normalize(scope);
        if (scope == HandlingScopes.All) return records.ToList();

        var actionable = records.Where(r => RiskLevels.IsActionable(r.RiskLevel)).ToList();
        if (actionable.Count == 0) return new List<DailyAnalysisRecord>();

        var lookup = ctx.Lookup;
        string NameOf(DailyAnalysisRecord record) => lookup.For(record)?.HostName ?? record.Host;
        var handlingDict = ctx.HandlingDict;
        var issueHandlingDict = ctx.IssueHandlingDict;
        var openCasesDict = ctx.OpenCasesDict;
        var unhandledSeverities = ctx.UnhandledSeverities;

        return actionable.Where(record =>
        {
            var name = NameOf(record);
            var key = (HostNameKey.Of(name), record.Date.Date);

            handlingDict.TryGetValue(key, out var handling);

            if (!issueHandlingDict.TryGetValue(key, out var forDay))
            {
                forDay = new List<IssueHandling>();
            }

            var external = HandlingStatuses.ExternalOf(
                DayHandlingDerivation.Derive(record.TopIssues, forDay, handling?.Status, unhandledSeverities, exclusion, record.Date).DayStatus);

            return scope switch
            {
                HandlingScopes.Unresolved => external != HandlingStatuses.Resolved,
                HandlingScopes.Open => external == HandlingStatuses.Open,
                HandlingScopes.Unassigned => !HasHandler(record, name, handling, openCasesDict),
                _ => true
            };
        }).ToList();
    }

    /// <summary>是否有處理人：日層級 HandlerId，或當日問題屬某進行中案件（與清單頁 fallback 同語意）。</summary>
    private static bool HasHandler(DailyAnalysisRecord record, string hostName, RecordHandling? handling, Dictionary<string, List<IssueCase>> openCasesDict)
    {
        if (handling?.HandlerId != null) return true;
        if (record.TopIssues.Count == 0) return false;
        var issueKeys = record.TopIssues.Select(IssueSignatureKey.For).ToHashSet(IssueSignatureKeyComparer.Instance);
        if (!openCasesDict.TryGetValue(HostNameKey.Of(hostName), out var hostCases))
        {
            return false;
        }
        foreach (var c in hostCases)
        {
            if (issueKeys.Contains(c.IssueKey)) return true;
        }
        return false;
    }

    /// <summary>
    /// 全站待辦（儀表板 KPI／報表處理進度共用）。
    /// 為什麼要分兩段：處理狀態以主機名稱為鍵，合併後紀錄帶舊名稱、狀態掛存活名稱，
    /// SQL 經 host_name 橋接對墓碑必然落空。
    /// </summary>
    public HandlingTodoDto GetTodoByRange(DateTime from, DateTime to, IReadOnlySet<string>? riskLevels = null) =>
        GetTodoByRange(_exclusions.Current(), from, to, riskLevels);

    /// <summary>呼叫端已在同一次請求取得靜音排除條件時用這個（儀表板／報表）。SQL 段與墓碑記憶體段共用同一份。</summary>
    public HandlingTodoDto GetTodoByRange(IssueExclusion exclusion, DateTime from, DateTime to, IReadOnlySet<string>? riskLevels)
    {
        var visibleHostIds = _visibility.GetVisibleHostIds();
        if (visibleHostIds.Count == 0) return new HandlingTodoDto();

        var allHosts = _hosts.GetAll();
        var aliasIndex = new HostAliasIndex(allHosts);
        var unhandledSeverities = _settings.Get().ParseUnhandledSeverities();

        var tombstoneHostKeys = new List<HostKey>();
        var tombstoneHostIds = new List<long>();
        var survivingHostIds = new List<long>();

        foreach (var hostId in visibleHostIds)
        {
            var aliases = aliasIndex.Aliases(hostId);
            if (aliases.Count > 0)
            {
                survivingHostIds.Add(aliases[0].HostId);
                for (int i = 1; i < aliases.Count; i++)
                {
                    tombstoneHostKeys.Add(aliases[i]);
                    tombstoneHostIds.Add(aliases[i].HostId);
                }
            }
        }

        var sqlTodo = _aggregateQuery.AggregateDayTodo(
            exclusion, from, to, survivingHostIds, unhandledSeverities, tombstoneHostIds, _clock.LocalToday(), riskLevels);

        var todo = new HandlingTodoDto
        {
            TotalCount = sqlTodo.TotalCount,
            OpenCount = sqlTodo.OpenCount,
            InProgressCount = sqlTodo.InProgressCount,
            ResolvedCount = sqlTodo.ResolvedCount,
            OverdueCount = sqlTodo.OverdueCount
        };

        if (tombstoneHostKeys.Count > 0)
        {
            var tombstoneRecords = _repository.QueryLightweight(new RecordQueryFilter
            {
                From = from,
                To = to,
                Hosts = tombstoneHostKeys
            });
            var memTodo = GetTodo(exclusion, tombstoneRecords);

            todo.TotalCount += memTodo.TotalCount;
            todo.OpenCount += memTodo.OpenCount;
            todo.InProgressCount += memTodo.InProgressCount;
            todo.ResolvedCount += memTodo.ResolvedCount;
            todo.OverdueCount += memTodo.OverdueCount;
        }

        return todo;
    }

    public HandlingTodoDto GetTodo(IReadOnlyCollection<DailyAnalysisRecord> records) =>
        GetTodo(_exclusions.Current(), records);

    /// <summary>單一風險日在「現在」的對外三態與是否逾期（<see cref="ClassifyDays"/> 的輸出）</summary>
    internal readonly record struct ClassifiedDay(DailyAnalysisRecord Record, string External, bool Overdue);

    /// <summary>
    /// 逐筆算出風險日現在的對外三態與是否逾期——待辦統計（<see cref="GetTodo"/>）與報表處理成效共用的唯一推導，
    /// 不另寫第二份判定。母體強制只取高＋中風險日（同 GetTodo）。
    /// </summary>
    /// <param name="issueHandlings">
    /// 呼叫端已載入的問題層級處理列（須涵蓋這批紀錄的主機與日期範圍）；null 時自行依紀錄範圍查一次。
    /// 報表處理成效把同一份也拿去算再發生率，整個請求因此只查一次 <see cref="IIssueHandlingStore.GetMany"/>。
    /// </param>
    internal List<ClassifiedDay> ClassifyDays(
        IssueExclusion exclusion, IReadOnlyCollection<DailyAnalysisRecord> records,
        IReadOnlyCollection<IssueHandling>? issueHandlings = null)
    {
        // 待辦母體＝高＋中風險日，全站唯一定義（S3）：呼叫端不必也不應該自己先過濾
        var actionable = records.Where(r => RiskLevels.IsActionable(r.RiskLevel)).ToList();
        var result = new List<ClassifiedDay>(actionable.Count);
        if (actionable.Count == 0) return result;

        // 紀錄 → 現行主機名稱：handling 以現行名稱為鍵（與 RecordListQueryService 同一套規則）。
        // 可見範圍不在這裡過濾——傳入的紀錄已經過 RecordRepository 的可見範圍交集
        var lookup = new HostLookup(_hosts.GetAll());
        string NameOf(DailyAnalysisRecord record) => lookup.For(record)?.HostName ?? record.Host;

        var hostNames = actionable.Select(NameOf).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var from = actionable.Min(r => r.Date);
        var to = actionable.Max(r => r.Date);
        var handlings = _store.GetMany(hostNames, from, to);
        var issueHandlingRows = issueHandlings ?? _issueStore.GetMany(hostNames, from, to);
        var unhandledSeverities = _settings.Get().ParseUnhandledSeverities();

        // 迴圈外先建索引：3000 台 × 366 天下，迴圈內線性搜尋是 10^10 次字串比對。
        // 鍵一律走 HostNameKey.Of——原本是 OrdinalIgnoreCase 比對，改用字典後若自己寫大小寫
        // 轉換，兩套正規化規則遲早漂移，症狀是「名稱大小寫不同的主機處理狀態突然全部對不上」。
        // ToDictionary 不怕撞鍵：lf_record_handling 對 (host_name_key, record_date) 有 unique 索引。
        var handlingDict = handlings.ToDictionary(h => (HostNameKey.Of(h.HostName), h.Date.Date));
        var issueHandlingDict = issueHandlingRows
            .GroupBy(h => (HostNameKey.Of(h.HostName), h.Date.Date))
            .ToDictionary(g => g.Key, g => g.ToList());

        foreach (var record in actionable)
        {
            var name = NameOf(record);
            var key = (HostNameKey.Of(name), record.Date.Date);

            handlingDict.TryGetValue(key, out var handling);

            if (!issueHandlingDict.TryGetValue(key, out var forDay))
            {
                forDay = new List<IssueHandling>();
            }

            // 日狀態由問題層級推導（方案 B，與問題清單同一套規則）——
            // 全部問題結案的風險日不再算未處理，即使日層級從沒被人動過
            var progress = DayHandlingDerivation.Derive(record.TopIssues, forDay, handling?.Status, unhandledSeverities, exclusion, record.Date);

            // 對外三態（#12）：日層級 fallback 出來的狀態可能是 wont_fix/false_positive/known_noise
            // （使用者把整天標成這些狀態、當天沒有問題層級標記時），改看 ExternalOf 前這三種狀態
            // 誰都不算，會讓 OpenCount+InProgressCount+ResolvedCount 加總小於 TotalCount，
            // 「未完成」（Total－Resolved）因此把已結案的日子誤算成未完成
            var external = HandlingStatuses.ExternalOf(progress.DayStatus);

            // 逾期兩層都看：日層級 DueDate 過期且未結案，或任一問題層級「處理中」過期
            // （與問題查詢清單的 IsOverdue 同一套語意，來源同為 DayHandlingDerivation.HasOverdueIssue）
            var dayOverdue = handling?.DueDate.HasValue == true &&
                             handling.DueDate.Value.Date < _clock.LocalToday() &&
                             progress.IsUnresolved;
            var overdue = dayOverdue || DayHandlingDerivation.HasOverdueIssue(forDay, _clock.LocalToday(), exclusion, record.Date);

            result.Add(new ClassifiedDay(record, external, overdue));
        }

        return result;
    }

    /// <summary>呼叫端已在同一次請求取得靜音排除條件時用這個。</summary>
    public HandlingTodoDto GetTodo(IssueExclusion exclusion, IReadOnlyCollection<DailyAnalysisRecord> records)
    {
        var days = ClassifyDays(exclusion, records);
        if (days.Count == 0) return new HandlingTodoDto();

        var todo = new HandlingTodoDto { TotalCount = days.Count };
        foreach (var day in days)
        {
            switch (day.External)
            {
                case HandlingStatuses.Open: todo.OpenCount++; break;
                case HandlingStatuses.InProgress: todo.InProgressCount++; break;
                default: todo.ResolvedCount++; break;
            }
            if (day.Overdue) todo.OverdueCount++;
        }

        return todo;
    }

    // ── 處理人員工作頁（docs/archive/FEEDBACK-4-PLAN.md §6）────────────────────────────

    /// <summary>
    /// 全登入角色可查看任何人的工作頁，但**資料以檢視者的可見範圍過濾**（不是被看者的）——
    /// user A 看 user B 的頁只看得到 A 授權範圍內主機上的交辦項目，與全站查詢頁一致，
    /// 處理人名字本來就全站可見，此頁未洩漏新資訊。被查看者已停用時仍顯示（歷史事實不因
    /// 停用消失），前端據 Active 後綴「（已停用）」。
    /// </summary>
    public HandlerWorkloadDto GetHandlerWorkload(
        long userId, bool includeResolvedDays, int casesPage = 1, int daysPage = 1, int pageSize = 20, bool unresolvedOnly = false,
        string? hostNameFilter = null)
    {
        var user = _users.Get(userId) ?? throw DomainException.NotFound("找不到這位使用者。");

        // 可見範圍以**檢視者**為準（§9.4a 既有規則），但要聯集檢視者自己的案件授與
        // （docs/archive/FEEDBACK-10-PLAN.md §7）：被交辦到授權範圍外的主機時，「我的交辦」
        // 若還是看不到那些案件，等於被指派了卻找不到工作在哪
        var visibleHostIds = _visibility.GetVisibleHostIds().ToHashSet();
        foreach (var hostName in _visibility.GetCaseGrantHostNames())
        {
            var granted = _hosts.FindByName(hostName);
            if (granted != null) visibleHostIds.Add(granted.HostId);
        }

        // 只靠案件授與才看得到的主機：檢視者只被授與其中某些問題（批次 G4）。
        // 案件只列被授與的問題；日層級項目是整台主機當天的狀態，只有看自己的工作量時才列。
        var viewingSelf = _currentUser?.UserId == userId;
        bool CaseAllowed(long hostId, string issueKey) =>
            _visibility.GetIssueKeyRestriction(hostId) is not { } granted || granted.Contains(issueKey);
        bool DayAllowed(long hostId) => viewingSelf || _visibility.GetIssueKeyRestriction(hostId) == null;

        var caseItems = BuildHandlerCaseItems(userId, visibleHostIds, CaseAllowed);
        // 靜音排除條件本次請求只取一次，逐筆推導共用
        var dayItems = BuildHandlerDayItems(userId, visibleHostIds, includeResolvedDays, _exclusions.Current(), DayAllowed);

        // 分頁（FEEDBACK-77 F-5）：三個計數以分頁前「全部」項目計算；unresolvedOnly 只影響 Days 清單，
        // 判定沿用 DTO 的 IsUnresolved（來源 progress.IsUnresolved 推導），不另寫狀態清單
        var (cPage, size) = Paging.Normalize(casesPage, pageSize);
        var (dPage, _) = Paging.Normalize(daysPage, pageSize);
        var listedDays = unresolvedOnly ? dayItems.Where(d => d.IsUnresolved).ToList() : dayItems;

        // 主機名搜尋（完全相符、不分大小寫，host_name_key 同口徑）只作用在兩張清單與其總數；上面的三個計數仍是全部
        var nameKey = string.IsNullOrWhiteSpace(hostNameFilter) ? null : HostNameKey.Of(hostNameFilter.Trim());
        var listedCases = nameKey == null ? caseItems : caseItems.Where(c => HostNameKey.Of(c.HostName) == nameKey).ToList();
        if (nameKey != null) listedDays = listedDays.Where(d => HostNameKey.Of(d.HostName) == nameKey).ToList();

        return new HandlerWorkloadDto
        {
            UserId = user.UserId,
            DisplayName = _displayNameService.Of(user.DisplayName),
            Account = user.Account,
            Active = user.Active,
            OpenCaseCount = caseItems.Count,
            UnresolvedDayCount = dayItems.Count(d => d.IsUnresolved),
            OverdueCount = caseItems.Count(c => c.IsOverdue) + dayItems.Count(d => d.IsOverdue),
            CasesTotal = listedCases.Count,
            DaysTotal = listedDays.Count,
            Cases = listedCases.Skip((cPage - 1) * size).Take(size).ToList(),
            Days = listedDays.Skip((dPage - 1) * size).Take(size).ToList()
        };
    }

    private List<HandlerCaseItemDto> BuildHandlerCaseItems(long userId, IReadOnlySet<long> visibleHostIds,
        Func<long, string, bool> caseAllowed)
    {
        var items = new List<HandlerCaseItemDto>();

        foreach (var c in _cases.GetOpenByHandler(userId))
        {
            var host = _hosts.FindByName(c.HostName);
            if (host == null || !visibleHostIds.Contains(host.HostId) || !caseAllowed(host.HostId, c.IssueKey)) continue;

            var isOverdue = (c.Status == IssueHandlingStatuses.InProgress &&
                              c.DueDate.HasValue && c.DueDate.Value.Date < _clock.LocalToday()) ||
                             IssueHandlingStatuses.IsObservationExpired(c.Status, c.DueDate, _clock.LocalToday());

            // 依問題視角（§7）的分組鍵與「回覆處理狀態」端點的參數，自 IssueKey 反解
            var signature = IssueSignatureKey.TryParseSignature(c.IssueKey);

            items.Add(new HandlerCaseItemDto
            {
                HostId = host.HostId,
                HostName = host.HostName,
                IssueLabel = c.IssueLabel,
                Source = signature?.Source ?? string.Empty,
                EventId = signature?.EventId ?? 0,
                Status = c.Status,
                StatusText = HandlingTextHelpers.IssueStatusText(c.Status),
                DueDate = c.DueDate?.ToString("yyyy-MM-dd"),
                IsOverdue = isOverdue,
                FirstLinkedDate = c.FirstLinkedDate.ToString("yyyy-MM-dd"),
                LastLinkedDate = c.LastLinkedDate.ToString("yyyy-MM-dd")
            });
        }

        return items
            .OrderByDescending(i => i.IsOverdue)
            .ThenByDescending(i => i.LastLinkedDate)
            .ToList();
    }

    /// <summary>
    /// 被指派的風險日：日層級快照指派後恆為 in_progress，必須看推導狀態才知道「現在真正的
    /// 狀態」——沿用詳情頁／清單頁同一套 ComputeProgress。預設只列推導後未結案；
    /// includeResolvedDays 時另外納入近 30 天內已結案的（成就感與回顧用）。
    /// </summary>
    private List<HandlerDayItemDto> BuildHandlerDayItems(
        long userId, IReadOnlySet<long> visibleHostIds, bool includeResolvedDays, IssueExclusion exclusion,
        Func<long, bool> dayAllowed)
    {
        var cutoff = _clock.LocalToday().AddDays(-30);
        var items = new List<HandlerDayItemDto>();

        foreach (var handling in _store.GetByHandler(userId))
        {
            var host = _hosts.FindByName(handling.HostName);
            if (host == null || !visibleHostIds.Contains(host.HostId) || !dayAllowed(host.HostId)) continue;

            var record = _repository.GetOne(host.HostId, handling.Date);
            if (record == null) continue;   // 分析紀錄不存在（理論上不會，防禦性——指派本身要求紀錄存在）

            var progress = _progress.ComputeProgress(exclusion, host, handling.Date, record);
            var unresolved = progress.IsUnresolved;
            if (!unresolved && (!includeResolvedDays || handling.Date.Date < cutoff)) continue;

            var forDayIssues = _issueStore.GetForDay(host.HostName, handling.Date);
            var isOverdue = (handling.DueDate.HasValue && handling.DueDate.Value.Date < _clock.LocalToday() && unresolved) ||
                            DayHandlingDerivation.HasOverdueIssue(forDayIssues, _clock.LocalToday(), exclusion, handling.Date);

            items.Add(new HandlerDayItemDto
            {
                HostId = host.HostId,
                HostName = host.HostName,
                Date = handling.Date.ToString("yyyy-MM-dd"),
                RiskLevel = record.RiskLevel,
                DerivedStatus = progress.DayStatus,
                DerivedStatusText = HandlingTextHelpers.StatusText(progress.DayStatus),
                IsUnresolved = HandlingStatuses.Unresolved.Contains(progress.DayStatus),
                DueDate = handling.DueDate?.ToString("yyyy-MM-dd"),
                IsOverdue = isOverdue
            });
        }

        return items
            .OrderByDescending(i => i.IsOverdue)
            .ThenByDescending(i => i.Date)
            .ToList();
    }

    private WebHost RequireVisibleHost(long hostId)
    {
        _visibility.EnsureVisible(hostId);
        return _hosts.Get(hostId) ?? throw DomainException.NotFound("找不到這台主機。");
    }
}
