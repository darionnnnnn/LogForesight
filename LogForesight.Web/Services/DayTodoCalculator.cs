using LogForesight.Core.Models;
using LogForesight.Web.Models.Dto;
using LogForesight.Web.Repositories;
using LogForesight.Core.Persistence.Sql;

namespace LogForesight.Web.Services;

/// <summary>
/// 風險日待辦的唯一計算（一台主機一天算一筆）：逐日推導，以及「資料庫聚合＋合併主機記憶體補算」。
/// 不依賴登入者——要算哪些主機由呼叫端給：報表與儀表板給登入者看得到的主機
/// （<see cref="HandlingHistoryQueryService"/>），週報給全部啟用中的主機。
/// </summary>
public class DayTodoCalculator
{
    private readonly IRecordHandlingStore _store;
    private readonly IIssueHandlingStore _issueStore;
    private readonly IHostStore _hosts;
    private readonly ISystemSettingsStore _settings;
    private readonly IAnalysisRecordQuery _records;
    private readonly IIssueAggregateQuery _aggregates;
    private readonly IIssueExclusionSource _exclusions;
    private readonly TimeProvider _clock;

    public DayTodoCalculator(
        IRecordHandlingStore store,
        IIssueHandlingStore issueStore,
        IHostStore hosts,
        ISystemSettingsStore settings,
        IAnalysisRecordQuery records,
        IIssueAggregateQuery aggregates,
        IIssueExclusionSource exclusions,
        TimeProvider? clock = null)
    {
        _store = store;
        _issueStore = issueStore;
        _hosts = hosts;
        _settings = settings;
        _records = records;
        _aggregates = aggregates;
        _exclusions = exclusions;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>
    /// 待辦實際涵蓋的風險等級（高在前）：「高、中」與站台顯示設定、呼叫端要求的交集。
    /// 低風險日一律不算待辦；空清單＝沒有任何等級可算（不可把空集合下推給查詢，底層當成不限制）。
    /// </summary>
    public List<string> EffectiveRiskLevels(IReadOnlySet<string>? requested = null)
    {
        var visible = SystemSettingsService.ResolveVisibleDayRiskLevels(_settings.Get());
        return new[] { RiskLevels.High, RiskLevels.Medium }
            .Where(level => visible == null || visible.Contains(level))
            .Where(level => requested == null || requested.Contains(level))
            .ToList();
    }

    /// <summary>沒有請求可共用靜音排除條件的呼叫端（週報）用這個。</summary>
    public HandlingTodoDto GetTodoByRange(DateTime from, DateTime to, IReadOnlyCollection<long> hostIds) =>
        GetTodoByRange(_exclusions.Current(), from, to, hostIds, riskLevels: null);

    /// <summary>
    /// 指定主機清單在期間內的待辦。分兩段：處理狀態以主機名稱為鍵，合併後紀錄帶舊名稱、狀態掛存活名稱，
    /// SQL 經 host_name 橋接對墓碑必然落空。
    /// </summary>
    public HandlingTodoDto GetTodoByRange(
        IssueExclusion exclusion, DateTime from, DateTime to,
        IReadOnlyCollection<long> hostIds, IReadOnlySet<string>? riskLevels)
    {
        var effectiveRiskLevels = EffectiveRiskLevels(riskLevels);
        if (hostIds.Count == 0 || effectiveRiskLevels.Count == 0) return new HandlingTodoDto();

        var allHosts = _hosts.GetAll();
        var aliasIndex = new HostAliasIndex(allHosts);
        var unhandledSeverities = _settings.Get().ParseUnhandledSeverities();

        var tombstoneHostKeys = new List<HostKey>();
        var tombstoneHostIds = new List<long>();
        var survivingHostIds = new List<long>();

        foreach (var hostId in hostIds)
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

        var sqlTodo = _aggregates.AggregateDayTodo(
            exclusion, from, to, survivingHostIds, unhandledSeverities, tombstoneHostIds, _clock.LocalToday(), effectiveRiskLevels.ToHashSet());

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
            // 不走 IRecordRepository（它會再套一次登入者的可見範圍，寄信時沒有登入者）；
            // 它對清單做的三件事在這裡照做：顯示哪些風險等級、全站隱藏的嚴重度、舊資料 Critical 當 High
            var settings = _settings.Get();
            var tombstoneRecords = _records.QueryLightweight(new RecordQueryFilter
            {
                From = from,
                To = to,
                Hosts = tombstoneHostKeys,
                RiskLevels = effectiveRiskLevels
            });
            RecordRepository.ApplySeverityVisibility(tombstoneRecords, SystemSettingsService.ResolveVisibleSeverities(settings));
            var memTodo = GetTodo(exclusion, tombstoneRecords);

            todo.TotalCount += memTodo.TotalCount;
            todo.OpenCount += memTodo.OpenCount;
            todo.InProgressCount += memTodo.InProgressCount;
            todo.ResolvedCount += memTodo.ResolvedCount;
            todo.OverdueCount += memTodo.OverdueCount;
        }

        return todo;
    }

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
}
