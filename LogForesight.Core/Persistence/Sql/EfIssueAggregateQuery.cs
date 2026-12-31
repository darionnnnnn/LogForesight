using System.Diagnostics;
using LogForesight.Core.Models;
using LogForesight.Core.Service;
using Microsoft.EntityFrameworkCore;
using NLog;

namespace LogForesight.Core.Persistence.Sql;

/// <summary>
/// <see cref="IIssueAggregateQuery"/> 的 SQL 實作（docs/archive/SCALE-ISSUE-FIRST-PLAN.md §4.2）。
///
/// 整個聚合是**一句 GROUP BY**，取代改版前「撈回 18 萬筆紀錄的完整 JSON 再於記憶體 GroupBy」。
/// 唯一在應用層做的是相異完整簽章的收集——一個 (Source, EventId) 底下可能有多個
/// LogName／EntryType 組合，那是 join 處理狀態的鍵，數量極少（通常 1~2 個）。
///
/// **主機合併的處理**：<c>lf_top_issues.host_id</c> 是紀錄當下的識別（歷史事實，
/// 與 blob 路徑的 <c>DailyAnalysisRecord.HostId</c> 同一個值，見 <see cref="HostMatcher"/>
/// 的 PK-first 比對規則），合併主機時**不回寫**——回寫會讓 <c>UnmergeHost</c> 失去反向依據。
/// 因此這裡跟 blob 路徑（<see cref="HostLookup"/>／<see cref="HostAliasIndex"/>）一樣，
/// 查詢當下用主機清單的合併鏈把 host_id 解析成存活主機再計數／篩選：
///   - 篩選：<paramref name="hostIds"/>（呼叫端傳入的一律是存活主機 id）先展開回涵蓋的
///     墓碑列 id，否則合併後舊識別下的歷史會被 WHERE 整段濾掉、從畫面上消失；
///   - 計數：COUNT(DISTINCT host_id) 前先把每個 host_id 解析成存活 id 再去重，
///     否則同一台實體機器合併前後的兩個 id 會被算成兩台。
/// </summary>
public sealed class EfIssueAggregateQuery : IIssueAggregateQuery
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    private readonly Func<LfDbContext> _contextFactory;
    private readonly IHostStore _hosts;
    private readonly SqlPerformanceMonitor? _performance;
    private readonly Func<bool> _sourceKeyReady;

    public EfIssueAggregateQuery(
        Func<LfDbContext> contextFactory, IHostStore hosts, SqlPerformanceMonitor? performance = null,
        Func<bool>? sourceKeyReady = null)
    {
        _contextFactory = contextFactory;
        _hosts = hosts;
        _performance = performance;
        _sourceKeyReady = sourceKeyReady ?? (() => false);
    }

    private sealed record IssueAggregateGroup(
        string SourceKey, string Source, int EventId, string? FallbackCategory,
        int MaxSeverityRank, int Elevates, int ActiveDays, DateTime FirstSeen,
        DateTime LastSeen, long TotalCount, int Rows);

    private sealed record MutedIssueGroup(
        string SourceKey, string Source, int EventId, string? FallbackCategory, int MaxSeverityRank);

    private sealed record ActionableIssueGroup(
        long HostId, string LogName, string SourceKey, string SourceName, int EventId,
        int EntryType, string EventKey, DateTime LastSeen, int MaxSeverityRank);

    private sealed record CategoryRiskItem(
        string Category, long HostId, string SourceKey, string SourceName, int EventId,
        int MaxSeverityRank, int AnyElevates, int Occurrences, long EventTotal);

    /// <summary>索引與它對應的資料版本綁在同一個不可變物件上——兩個獨立欄位的話，
    /// 讀取端可能看到「新索引配舊版本」的撕裂組合（同 JsonBlobCollection 的快照作法）。</summary>
    private sealed record AliasIndexSnapshot(HostAliasIndex Index, long Version, bool AnyMerged);

    private volatile AliasIndexSnapshot? _aliasIndexSnapshot;
    private readonly object _aliasIndexLock = new();

    /// <summary>
    /// 主機別名索引（回饋二十七輪作業 F）。
    ///
    /// 原本每個聚合方法各自 <c>new HostAliasIndex(_hosts.GetAll())</c>，而一次報表請求會呼叫
    /// 八個以上的聚合方法，等於把 3000 台主機的三張字典重建八次。清單本身早有版本快取
    /// （<see cref="JsonBlobCollection{T}"/>），但**由它建出來的索引**沒有，重建成本逐次付。
    ///
    /// 改成探測主機資料版本，版本沒變就沿用既有索引。刻意不設 TTL：別名索引決定紀錄歸屬
    /// 哪一台主機，過期索引會讓查詢結果落在錯誤的主機上——與清單快取同一個判準。
    /// </summary>
    private HostAliasIndex AliasIndex(LogForesight.Core.Service.PrtgCalibrationCaptureBudget? budget = null) =>
        AliasSnapshot(budget).Index;

    private AliasIndexSnapshot AliasSnapshot(LogForesight.Core.Service.PrtgCalibrationCaptureBudget? budget = null)
    {
        var version = _hosts.DataVersion;

        // 命中路徑不進鎖（同 JsonBlobCollection.Read 的理由：連命中都搶鎖等於換一個咽喉點）
        var snapshot = _aliasIndexSnapshot;
        if (snapshot != null && snapshot.Version == version)
        {
            if (budget != null && snapshot.Index.HostCount > 10_000)
                throw new LogForesight.Core.Service.CalibrationCapacityException("主機別名索引超過校準安全上限。");
            return snapshot;
        }

        lock (_aliasIndexLock)
        {
            var current = _aliasIndexSnapshot;
            if (current == null || current.Version != version)
            {
                // **配上去的是進來時讀到的 version，不是建完後再讀一次的新版本**：
                // 兩次讀之間主機若被改過，「新版本號配舊內容」會讓過期索引一路命中到下次寫入為止；
                // 反過來「舊版本號配新內容」只會下次比對不相等、多重建一次，是安全的失敗方向。
                HostAliasIndex index;
                long indexedVersion;
                IReadOnlyList<WebHost> indexedHosts;
                if (budget == null)
                {
                    indexedHosts = _hosts.GetAll().ToList();
                    index = new HostAliasIndex(indexedHosts);
                    indexedVersion = version;
                }
                else
                {
                    var hostSnapshot = _hosts.CapturePrtgSnapshot(budget);
                    if (hostSnapshot.Hosts.Count > 10_000)
                        throw new LogForesight.Core.Service.CalibrationCapacityException("主機別名索引超過校準安全上限。");
                    budget.Charge(hostSnapshot.Hosts.Count * 1024L, "bounded PRTG rule-hit host alias index");
                    var hosts = hostSnapshot.Hosts.Select(host => new WebHost
                    {
                        HostId = host.HostId,
                        HostName = host.HostName,
                        MergedInto = host.MergedInto
                    }).ToList();
                    indexedHosts = hosts;
                    index = new HostAliasIndex(hosts);
                    indexedVersion = hostSnapshot.Version;
                }
                // 範圍內有沒有被合併的主機（存活主機不是自己），LatestOccurrences 據此決定能不能在查詢端取最近一次
                var anyMerged = indexedHosts.Any(h => (index.Surviving(h.HostId)?.HostId ?? h.HostId) != h.HostId);
                current = new AliasIndexSnapshot(index, indexedVersion, anyMerged);
                _aliasIndexSnapshot = current;
            }
            if (budget != null && current.Index.HostCount > 10_000)
                throw new LogForesight.Core.Service.CalibrationCapacityException("主機別名索引超過校準安全上限。");
            return current;
        }
    }

    public List<IssueAggregate> Aggregate(
        IssueExclusion exclusion, DateTime from, DateTime to, IReadOnlyCollection<long>? hostIds,
        IReadOnlySet<IssueSeverity>? visibleSeverities = null,
        IReadOnlySet<string>? riskLevels = null)
    {
        // 空集合＝可見範圍為空 → 零結果（與 RecordQueryFilter.Hosts 同一套授權語意，
        // 不是「不限制」——這個慣例反過來就是授權缺口）
        if (hostIds != null && hostIds.Count == 0) return new List<IssueAggregate>();

        var sw = Stopwatch.StartNew();
        var f = from.Date;
        var t = to.Date;
        exclusion = exclusion.ForRange(f, t);
        var aliasIndex = AliasIndex();
        var visibleRanks = visibleSeverities == null ? null : LegacySeverityRank.ExpandVisibleRanks(visibleSeverities);
        var sourceKeyReady = _sourceKeyReady();

        using var ctx = _contextFactory();

        var q = ctx.TopIssues.AsNoTracking()
            // 未回填的舊列（record_date 仍是 MinValue）不參與聚合——
            // 讓它們以 0001-01-01 混進來會把 FirstSeen 拉到西元 1 年。
            // 回填未完成期間數字會偏低，由呼叫端誠實標示「統計中」（P4 的既定取捨）
            .Where(x => x.RecordDate >= f && x.RecordDate <= t);
        q = IssueExclusionSql.Apply(q, exclusion, sourceKeyReady);

        // SiteHidden 模式（RecordRepository.ApplySeverityVisibility 的 SQL 端等價物）：
        // 這裡繞過 RecordRepository 的單一咽喉，隱藏的嚴重度要在這裡自己擋掉，
        // 否則依問題視角會讓「應該被隱藏」的問題重新冒出來
        if (visibleRanks != null) q = q.Where(x => visibleRanks.Contains(x.SeverityRank));

        HashSet<long>? expandedHostIds = null;
        if (hostIds != null)
        {
            expandedHostIds = ExpandToAliasIds(aliasIndex, hostIds);
            q = q.Where(x => expandedHostIds.Contains(x.HostId));   // EF 8：單一 JSON 參數（OPENJSON／json_each）
        }

        // 日風險等級母體（見 ApplyRiskLevels）：與 AggregateByCategory 同一個 universe，
        // 儀表板風險類型卡的數字才等於下鑽到依問題視角的筆數
        q = ApplyRiskLevels(ctx, q, f, t, riskLevels);

        var grouped = GroupIssueAggregates(q, sourceKeyReady);

        // 主機數／主機日數／相異簽章各補一趟輕量查詢：主機數與主機日數需要先把 host_id
        // 解析成存活主機再去重（無法在 SQL 端表達合併鏈的 CASE 映射），相異簽章是字串集合，
        // 三者都無法併進同一句 GROUP BY，而且回傳量都遠小於原始列數
        // 主機數與主機日數共用同一批 (問題, 主機, 日) 相異列，只拉回一次
        var (hostCounts, hostDays) = SurvivingHostStats(ctx, exclusion, f, t, expandedHostIds, aliasIndex, visibleRanks, riskLevels, null, sourceKeyReady);
        var signatures = DistinctSignatures(ctx, exclusion, f, t, expandedHostIds, visibleRanks, riskLevels, sourceKeyReady);
        var latestCategories = LatestCategories(ctx, exclusion, f, t, expandedHostIds, visibleRanks, riskLevels, sourceKeyReady);

        var result = grouped.Select(g =>
        {
            var key = (SourceKeyOf(g.SourceKey, g.Source, sourceKeyReady), g.EventId);
            return new IssueAggregate
            {
                Source = g.Source,
                EventId = g.EventId,
                // 查不到時回退到組內既有類別（與 AggregateByCategory 同一個回退，
                // 兩邊回退不同會正好在異常情境下讓卡片與下鑽再度分岔）
                Category = latestCategories.TryGetValue(key, out var cat) ? cat : (g.FallbackCategory ?? string.Empty),
                // 舊資料相容（LegacySeverityRank）：SQL 端存的是三級化前寫入的原始值（Critical=3），
                // blob 路徑在讀取時正規化成 High＋elevates，這裡是同一條規則的 SQL 端版本——
                // 沒有這一步，依問題視角與重點問題卡會顯示「Critical」而報表／詳情頁顯示「高，重大」，
                // 正是這輪要解的「畫面數字/用詞對不起來」那類缺陷
                MaxSeverityRank = LegacySeverityRank.Normalize(g.MaxSeverityRank),
                ElevatesDayRisk = g.Elevates == 1 || LegacySeverityRank.ForcesElevate(g.MaxSeverityRank),
                HostCount = hostCounts.TryGetValue(key, out var hc) ? hc : 0,
                DayCount = hostDays.TryGetValue(key, out var d) ? d : g.Rows,
                ActiveDays = g.ActiveDays,
                FirstSeen = g.FirstSeen,
                LastSeen = g.LastSeen,
                TotalCount = g.TotalCount,
                IssueKeys = signatures.TryGetValue(key, out var keys) ? keys : Array.Empty<string>()
            };
        }).ToList();

        Log.Debug("[SQL] IssueAggregate（{From:yyyy-MM-dd}~{To:yyyy-MM-dd}，主機 {Hosts}）→ {Count} 種問題、{Ms}ms",
            f, t, hostIds?.Count, result.Count, sw.ElapsedMilliseconds);
        _performance?.Record("issues:Aggregate", sw.ElapsedMilliseconds);

        return result;
    }

    public List<IssueHostTotals> AggregateHostTotals(
        IssueExclusion exclusion, DateTime from, DateTime to, IReadOnlyCollection<long>? hostIds,
        IReadOnlySet<IssueSeverity>? visibleSeverities = null,
        IReadOnlySet<string>? riskLevels = null)
    {
        if (hostIds != null && hostIds.Count == 0) return new List<IssueHostTotals>();

        var sw = Stopwatch.StartNew();
        var f = from.Date;
        var t = to.Date;
        exclusion = exclusion.ForRange(f, t);
        var aliasIndex = AliasIndex();
        var visibleRanks = visibleSeverities == null ? null : LegacySeverityRank.ExpandVisibleRanks(visibleSeverities);
        var sourceKeyReady = _sourceKeyReady();

        using var ctx = _contextFactory();

        // 母體與 Aggregate 逐條相同（期間、靜音、可見嚴重度、可見主機展開別名、日風險等級）
        var q = ctx.TopIssues.AsNoTracking().Where(x => x.RecordDate >= f && x.RecordDate <= t);
        q = IssueExclusionSql.Apply(q, exclusion, sourceKeyReady);
        if (visibleRanks != null) q = q.Where(x => visibleRanks.Contains(x.SeverityRank));
        HashSet<long>? expandedHostIds = null;
        if (hostIds != null)
        {
            expandedHostIds = ExpandToAliasIds(aliasIndex, hostIds);
            q = q.Where(x => expandedHostIds.Contains(x.HostId));
        }
        q = ApplyRiskLevels(ctx, q, f, t, riskLevels);

        // 只要主機數與總次數：一趟分組取來源名與總次數，一趟取相異 (問題, 主機) 解析存活主機去重
        // （不讀日期、類別、簽章、最近類別，也不讀主機日）
        var totals = sourceKeyReady
            ? q.GroupBy(x => new { SourceKey = x.SourceKey!, x.EventId })
                .Select(g => new HostTotalsGroup(g.Key.SourceKey, g.Min(x => x.SourceName) ?? g.Key.SourceKey, g.Key.EventId, g.Sum(x => (long)x.EventCount)))
                .ToList()
            : q.GroupBy(x => new { SourceKey = x.SourceName.ToUpper(), x.EventId })
                .Select(g => new HostTotalsGroup(g.Key.SourceKey, g.Min(x => x.SourceName) ?? g.Key.SourceKey, g.Key.EventId, g.Sum(x => (long)x.EventCount)))
                .ToList();

        var hostCounts = q
            .Select(x => new { x.SourceKey, x.SourceName, x.EventId, x.HostId })
            .Distinct()
            .ToList()
            .GroupBy(x => (SourceUpper: SourceKeyOf(x.SourceKey, x.SourceName, sourceKeyReady), x.EventId))
            .ToDictionary(g => g.Key, g => g.Select(x => Surviving(aliasIndex, x.HostId)).Distinct().Count());

        var result = totals.Select(g => new IssueHostTotals(
            g.Source, g.EventId,
            hostCounts.TryGetValue((SourceKeyOf(g.SourceKey, g.Source, sourceKeyReady), g.EventId), out var hc) ? hc : 0,
            g.TotalCount)).ToList();

        _performance?.Record("issues:AggregateHostTotals", sw.ElapsedMilliseconds);
        return result;
    }

    private sealed record HostTotalsGroup(string SourceKey, string Source, int EventId, long TotalCount);

    public int CountCurrentlyMutedIssues(
        IssueExclusion exclusion, DateTime from, DateTime to, IReadOnlyCollection<long>? hostIds,
        IReadOnlySet<IssueSeverity>? visibleSeverities, IReadOnlySet<string>? riskLevels)
    {
        if (hostIds != null && hostIds.Count == 0) return 0;

        var sw = Stopwatch.StartNew();
        var f = from.Date;
        var t = to.Date;
        exclusion = exclusion.ForRange(f, t);
        if (exclusion.CurrentlyMuted.Count == 0) return 0;

        var expandedHostIds = hostIds == null ? null : ExpandToAliasIds(AliasIndex(), hostIds);
        var visibleRanks = visibleSeverities == null ? null : LegacySeverityRank.ExpandVisibleRanks(visibleSeverities);
        var sourceKeyReady = _sourceKeyReady();

        using var ctx = _contextFactory();
        var count = BuildCurrentlyMutedIssueKeysQuery(ctx, exclusion, f, t, expandedHostIds, visibleRanks, riskLevels, sourceKeyReady).Count();

        _performance?.Record("issues:CountCurrentlyMuted", sw.ElapsedMilliseconds);
        return count;
    }

    public List<MutedIssueSummary> CurrentlyMutedIssues(
        IssueExclusion exclusion, DateTime from, DateTime to, IReadOnlyCollection<long>? hostIds,
        IReadOnlySet<IssueSeverity>? visibleSeverities, IReadOnlySet<string>? riskLevels)
    {
        if (hostIds != null && hostIds.Count == 0) return new List<MutedIssueSummary>();

        var sw = Stopwatch.StartNew();
        var f = from.Date;
        var t = to.Date;
        exclusion = exclusion.ForRange(f, t);
        if (exclusion.CurrentlyMuted.Count == 0) return new List<MutedIssueSummary>();

        var expandedHostIds = hostIds == null ? null : ExpandToAliasIds(AliasIndex(), hostIds);
        var visibleRanks = visibleSeverities == null ? null : LegacySeverityRank.ExpandVisibleRanks(visibleSeverities);
        var sourceKeyReady = _sourceKeyReady();

        using var ctx = _contextFactory();
        var rows = BuildCurrentlyMutedRowsQuery(ctx, exclusion, f, t, expandedHostIds, visibleRanks, riskLevels, sourceKeyReady);

        // 來源與最高嚴重度：與 Aggregate 同一個 GROUP BY 鍵與取法（Min(SourceName)、Max(SeverityRank)）
        var grouped = GroupMutedIssues(rows, sourceKeyReady);

        // 類別：與 Aggregate 的 LatestCategories 同一個判準（最近一天、同日字典序決勝）
        var latestCategories = rows
            .Select(x => new { x.SourceKey, x.SourceName, x.EventId, x.RecordDate, x.Category })
            .Distinct()
            .ToList()
            .GroupBy(x => (SourceKey: SourceKeyOf(x.SourceKey, x.SourceName, sourceKeyReady), x.EventId))
            .ToDictionary(g => g.Key, g => PickLatestCategory(g.Select(x => (x.RecordDate, x.Category))));

        var result = grouped.Select(g =>
        {
            var key = (SourceKeyOf(g.SourceKey, g.Source, sourceKeyReady), g.EventId);
            return new MutedIssueSummary(
                g.Source,
                g.EventId,
                latestCategories.TryGetValue(key, out var cat) ? cat : (g.FallbackCategory ?? string.Empty),
                LegacySeverityRank.Normalize(g.MaxSeverityRank));
        }).ToList();

        _performance?.Record("issues:CurrentlyMuted", sw.ElapsedMilliseconds);
        return result;
    }

    public int IssueHostDayCount(
        IssueExclusion exclusion, string source, int eventId, DateTime from, DateTime to,
        IReadOnlyCollection<long>? hostIds, IReadOnlySet<IssueSeverity>? visibleSeverities, IReadOnlySet<string>? riskLevels)
    {
        if (hostIds != null && hostIds.Count == 0) return 0;

        var f = from.Date;
        var t = to.Date;
        exclusion = exclusion.ForRange(f, t);
        var aliasIndex = AliasIndex();
        var visibleRanks = visibleSeverities == null ? null : LegacySeverityRank.ExpandVisibleRanks(visibleSeverities);
        var sourceKeyReady = _sourceKeyReady();
        var expandedHostIds = hostIds == null ? null : ExpandToAliasIds(aliasIndex, hostIds);

        using var ctx = _contextFactory();
        var sourceUpper = source.ToUpperInvariant();
        var counts = SurvivingHostDayCounts(ctx, exclusion, f, t, expandedHostIds, aliasIndex, visibleRanks, riskLevels, (sourceUpper, eventId), sourceKeyReady);

        return counts.TryGetValue((sourceUpper, eventId), out var count) ? count : 0;
    }

    /// <summary>
    /// 目前靜音中、且在篩選母體下至少有一列的相異 (大寫來源, 事件編號)。
    /// 篩選順序與 <see cref="Aggregate"/> 相同（期間 → 嚴重度 → 主機（已展開墓碑）→ 日風險等級），
    /// 差別只在靜音條件換成 <see cref="IssueExclusionSql.OnlyCurrentlyMuted"/>。
    /// </summary>
    internal static IQueryable<string> BuildCurrentlyMutedIssueKeysQuery(
        LfDbContext ctx, IssueExclusion exclusion, DateTime f, DateTime t,
        IReadOnlyCollection<long>? expandedHostIds, IReadOnlySet<int>? visibleRanks, IReadOnlySet<string>? riskLevels,
        bool sourceKeyReady = false)
    {
        var rows = BuildCurrentlyMutedRowsQuery(ctx, exclusion, f, t, expandedHostIds, visibleRanks, riskLevels, sourceKeyReady);
        return sourceKeyReady
            ? rows.Select(x => x.SourceKey + IssueExclusion.CompositeKeySeparator + x.EventId.ToString()).Distinct()
            : rows.Select(x => x.SourceName.ToUpper() + IssueExclusion.CompositeKeySeparator + x.EventId.ToString()).Distinct();
    }

    /// <summary>
    /// 「目前靜音中」問題列的唯一一份篩選（<see cref="CountCurrentlyMutedIssues"/> 與
    /// <see cref="CurrentlyMutedIssues"/> 共用，兩邊只在尾端各自投影／分組，母體不會分岔）。
    /// </summary>
    private static IQueryable<TopIssueRow> BuildCurrentlyMutedRowsQuery(
        LfDbContext ctx, IssueExclusion exclusion, DateTime f, DateTime t,
        IReadOnlyCollection<long>? expandedHostIds, IReadOnlySet<int>? visibleRanks, IReadOnlySet<string>? riskLevels,
        bool sourceKeyReady)
    {
        var q = ctx.TopIssues.AsNoTracking().Where(x => x.RecordDate >= f && x.RecordDate <= t);
        q = IssueExclusionSql.OnlyCurrentlyMuted(q, exclusion, sourceKeyReady);
        if (visibleRanks != null) q = q.Where(x => visibleRanks.Contains(x.SeverityRank));
        if (expandedHostIds != null) q = q.Where(x => expandedHostIds.Contains(x.HostId));
        return ApplyRiskLevels(ctx, q, f, t, riskLevels);
    }

    /// <summary>可見範圍（存活主機 id）展開回涵蓋的墓碑列 id；索引裡找不到的 id
    /// （理論上不會發生——可見範圍本來就是從主機清單算出來的）至少保留自己，不整台消失。</summary>
    private static HashSet<long> ExpandToAliasIds(HostAliasIndex index, IReadOnlyCollection<long> hostIds)
    {
        var result = new HashSet<long>();
        foreach (var id in hostIds)
        {
            var aliases = index.Aliases(id);
            if (aliases.Count == 0) { result.Add(id); continue; }
            foreach (var alias in aliases) result.Add(alias.HostId);
        }
        return result;
    }

    /// <summary>host_id 解析成存活主機 id；索引裡找不到（合併前的舊資料、或測試未登錄主機清單）
    /// 就用原始 id 當自己的存活 id——不強求資料乾淨（同 <see cref="HostIdentityResolver"/> 慣例）。</summary>
    private static long Surviving(HostAliasIndex index, long hostId) => index.Surviving(hostId)?.HostId ?? hostId;

    public HashSet<long> HostIdsFor(IssueExclusion exclusion, IReadOnlyCollection<(string Source, int EventId)> issues, DateTime from, DateTime to)
    {
        if (issues.Count == 0) return new HashSet<long>();

        var sw = Stopwatch.StartNew();
        var f = from.Date;
        var t = to.Date;
        exclusion = exclusion.ForRange(f, t);
        var sourceKeyReady = _sourceKeyReady();
        // 大小寫不分（同 EfAnalysisRecordStore.ApplyPushableFilters 的 Source 篩選理由：
        // provider collation 不保證一致，兩邊都正規化才與比對邏輯逐位一致）
        var wanted = issues
            .Select(i => (Source: WantedKey(i.Source, sourceKeyReady), i.EventId))
            .ToHashSet();
        var eventIds = wanted.Select(w => w.EventId).ToHashSet();

        using var ctx = _contextFactory();

        // SQL 端先用 EventId 粗篩（高選擇度、可下推，Source 不分大小寫的精確比對留在記憶體），
        // 拉回的是相異三元組，數量遠小於原始列數
        var rows = IssueExclusionSql.Apply(ctx.TopIssues.AsNoTracking(), exclusion, sourceKeyReady)
            .Where(x => x.RecordDate >= f && x.RecordDate <= t && x.HostId != 0 && eventIds.Contains(x.EventId))
            .Select(x => new { x.SourceKey, x.SourceName, x.EventId, x.HostId })
            .Distinct()
            .ToList();

        var result = rows
            .Where(r => wanted.Contains((SourceKeyOf(r.SourceKey, r.SourceName, sourceKeyReady), r.EventId)))
            .Select(r => r.HostId)
            .ToHashSet();

        Log.Debug("[SQL] IssueAggregate.HostIdsFor（{From:yyyy-MM-dd}~{To:yyyy-MM-dd}，{IssueCount} 個問題）→ {HostCount} 台主機、{Ms}ms",
            f, t, issues.Count, result.Count, sw.ElapsedMilliseconds);
        _performance?.Record("issues:HostIdsFor", sw.ElapsedMilliseconds);

        return result;
    }

    public Dictionary<(string SourceKey, int EventId), HashSet<long>> HostIdsByIssue(
        IssueExclusion exclusion, IReadOnlyCollection<(string Source, int EventId)> issues, DateTime from, DateTime to,
        IReadOnlyCollection<long>? hostIds)
    {
        var empty = new Dictionary<(string, int), HashSet<long>>();
        if (issues.Count == 0) return empty;
        if (hostIds != null && hostIds.Count == 0) return empty;

        var sw = Stopwatch.StartNew();
        var f = from.Date;
        var t = to.Date;
        exclusion = exclusion.ForRange(f, t);
        var aliasIndex = AliasIndex();
        var sourceKeyReady = _sourceKeyReady();

        var wanted = issues.Select(i => (SourceKey: WantedKey(i.Source, sourceKeyReady), i.EventId)).ToHashSet();
        var eventIds = wanted.Select(w => w.EventId).ToHashSet();

        using var ctx = _contextFactory();

        var q = IssueExclusionSql.Apply(ctx.TopIssues.AsNoTracking(), exclusion, sourceKeyReady)
            .Where(x => x.RecordDate >= f && x.RecordDate <= t && x.HostId != 0 && eventIds.Contains(x.EventId));

        if (hostIds != null)
        {
            var expanded = ExpandToAliasIds(aliasIndex, hostIds);
            q = q.Where(x => expanded.Contains(x.HostId));
        }

        var rows = q
            .Select(x => new { x.SourceKey, x.SourceName, x.EventId, x.HostId })
            .Distinct()
            .ToList()
            .Where(x => wanted.Contains((SourceKeyOf(x.SourceKey, x.SourceName, sourceKeyReady), x.EventId)))
            .ToList();

        var result = rows
            .GroupBy(x => (SourceKey: SourceKeyOf(x.SourceKey, x.SourceName, sourceKeyReady), x.EventId))
            .ToDictionary(g => g.Key, g => g.Select(x => Surviving(aliasIndex, x.HostId)).ToHashSet());

        Log.Debug("[SQL] IssueAggregate.HostIdsByIssue（{From:yyyy-MM-dd}~{To:yyyy-MM-dd}，{IssueCount} 個問題）→ {Count} 種問題、{Ms}ms",
            f, t, issues.Count, result.Count, sw.ElapsedMilliseconds);
        _performance?.Record("issues:HostIdsByIssue", sw.ElapsedMilliseconds);

        return result;
    }

    public List<HostIssueOccurrence> LatestOccurrences(
        IssueExclusion exclusion, IReadOnlyCollection<(string Source, int EventId)> issues, DateTime from, DateTime to,
        IReadOnlyCollection<long>? hostIds, IReadOnlySet<IssueSeverity>? visibleSeverities = null,
        IReadOnlySet<string>? riskLevels = null)
    {
        if (issues.Count == 0) return new List<HostIssueOccurrence>();
        if (hostIds != null && hostIds.Count == 0) return new List<HostIssueOccurrence>();

        var sw = Stopwatch.StartNew();
        var f = from.Date;
        var t = to.Date;
        var snapshot = AliasSnapshot();
        var aliasIndex = snapshot.Index;
        var sourceKeyReady = _sourceKeyReady();
        var wanted = issues.Select(i => (Source: WantedKey(i.Source, sourceKeyReady), i.EventId)).ToHashSet();

        using var ctx = _contextFactory();
        var q = IssueRows(ctx, exclusion, wanted, f, t, hostIds, visibleSeverities, riskLevels, aliasIndex, sourceKeyReady);

        // 要的是每個出現點一筆，不是「出現點 × 出現天數」筆：來源鍵已就緒、而且範圍內沒有被合併的主機時，
        // 在查詢端取每個出現點的最近一天；否則（要在記憶體把合併前後的識別併起來取最近一次）走原本的路徑
        if (CanReduceOccurrencesOnServer(snapshot, hostIds, sourceKeyReady))
        {
            var reduced = LatestOccurrencesOnServer(q, wanted);
            Log.Debug("[SQL] IssueAggregate.LatestOccurrences（{From:yyyy-MM-dd}~{To:yyyy-MM-dd}，{IssueCount} 個問題，查詢端）→ {Count} 筆、{Ms}ms",
                f, t, issues.Count, reduced.Count, sw.ElapsedMilliseconds);
            _performance?.Record("issues:LatestOccurrences", sw.ElapsedMilliseconds);
            return reduced;
        }

        // 目標範圍就是呼叫端已經算出的少數幾種問題，不是整份表——與 HostIdsFor 同一個規模假設
        var rows = q
            .Select(x => new
            {
                x.HostId, x.LogName, x.SourceKey, x.SourceName, x.EventId, x.EntryType, x.EventKey, x.RecordDate, x.SeverityRank, x.KnownIssue,
                x.ElevatesDayRisk
            })
            .ToList()
            .Where(x => wanted.Contains((SourceKeyOf(x.SourceKey, x.SourceName, sourceKeyReady), x.EventId)))
            .ToList();

        var result = rows
            // host_id 先解析成存活主機再分組：合併前後兩個 id 在同一天或不同天各自出現過，
            // 併起來取真正最近的一次，不是各自留一筆。分組含 EventKey：IssueKey 是完整簽章鍵，
            // 同主機同規則的兩顆 PRTG sensor（或 Linux 命中不同規則）是兩個出現點
            .GroupBy(x => (SurvivingHostId: Surviving(aliasIndex, x.HostId), x.LogName,
                SourceKey: SourceKeyOf(x.SourceKey, x.SourceName, sourceKeyReady), x.EventId, x.EntryType, x.EventKey))
            .Select(g =>
            {
                var latest = g.OrderByDescending(x => x.RecordDate).ThenByDescending(x => x.SeverityRank).First();
                return new HostIssueOccurrence
                {
                    HostId = g.Key.SurvivingHostId,
                    IssueKey = IssueSignatureKey.For(
                        g.Key.LogName, g.Select(x => x.SourceName).Min() ?? g.Key.SourceKey, g.Key.EventId,
                        (LogForesight.Core.Models.LogEntryType)g.Key.EntryType,
                        g.Key.EventKey),
                    LastSeen = latest.RecordDate,
                    SeverityRank = latest.SeverityRank,
                    KnownIssue = latest.KnownIssue,
                    ElevatesDayRisk = g.Where(x => x.RecordDate == latest.RecordDate).Any(x => x.ElevatesDayRisk || LegacySeverityRank.ForcesElevate(x.SeverityRank))
                };
            })
            .ToList();

        Log.Debug("[SQL] IssueAggregate.LatestOccurrences（{From:yyyy-MM-dd}~{To:yyyy-MM-dd}，{IssueCount} 個問題）→ {Count} 筆、{Ms}ms",
            f, t, issues.Count, result.Count, sw.ElapsedMilliseconds);
        _performance?.Record("issues:LatestOccurrences", sw.ElapsedMilliseconds);

        return result;
    }

    /// <summary>
    /// 每個出現點的最近一次能不能在查詢端取得——**判斷只寫這一處**。兩個條件都要成立：
    /// 來源鍵已回填（查詢端才能用來源鍵分組與比對）、本次會出現在結果裡的主機沒有任何一台被合併
    /// （受限時是展開別名後的集合，不受限時是全部主機）。有被合併的主機時，同一台實體機器合併前後的兩個
    /// host_id 必須先解析成存活主機再取最近一次，那一步只能在記憶體做。
    /// </summary>
    private static bool CanReduceOccurrencesOnServer(AliasIndexSnapshot snapshot, IReadOnlyCollection<long>? hostIds, bool sourceKeyReady) =>
        sourceKeyReady && NoMergedHostsInScope(snapshot, hostIds);

    /// <summary>
    /// 本次查詢範圍內沒有任何一台被合併的主機（受限時是展開別名後的集合，不受限時是全部主機）——**判斷只寫這一處**，
    /// <see cref="LatestOccurrences"/> 與依日期視角（<see cref="AggregateByDate"/>）共用：成立時 host_id 本身就是存活主機，
    /// 「依（存活主機, 日期）去重」與「host_id 解析成存活主機」都不會改變結果，可以直接在查詢端分組。
    /// </summary>
    private static bool NoMergedHostsInScope(AliasIndexSnapshot snapshot, IReadOnlyCollection<long>? hostIds)
    {
        if (hostIds == null) return !snapshot.AnyMerged;
        foreach (var id in ExpandToAliasIds(snapshot.Index, hostIds))
            if ((snapshot.Index.Surviving(id)?.HostId ?? id) != id) return false;
        return true;
    }

    /// <summary>
    /// <see cref="LatestOccurrences"/> 的查詢端版本（只在 <see cref="CanReduceOccurrencesOnServer"/> 成立時呼叫，此時 host_id 本身就是存活主機）。
    /// 母體直接重用 <see cref="IssueRows"/> 回傳的查詢（靜音、期間、可見嚴重度、日風險等級、可見主機一條不少）；
    /// 三趟都只讀「出現點數」等級的列：最近一天的列（與同日多列時挑嚴重度最高者所需）、各出現點出現過的來源名。
    /// </summary>
    private static List<HostIssueOccurrence> LatestOccurrencesOnServer(
        IQueryable<TopIssueRow> q, IReadOnlySet<(string Source, int EventId)> wanted)
    {
        var sourceKeys = wanted.Select(w => w.Source).ToHashSet();
        var (latestQuery, namesQuery) = BuildLatestOccurrenceQueries(q, sourceKeys);

        // (來源鍵, 事件) 的精確配對對少量結果收尾：同一事件編號分屬兩個來源時只留被要求的那個
        var latestRows = latestQuery
            .ToList()
            .Where(x => wanted.Contains((x.SourceKey, x.EventId)))
            .ToList();
        if (latestRows.Count == 0) return new List<HostIssueOccurrence>();

        // IssueKey 的來源名取該出現點出現過的來源名中最小者（與舊路徑同一個字串比較）：
        // 不在查詢端用 MIN（資料庫定序與 .NET 的字串比較不一定同序），改讀相異的 (出現點, 來源名)，筆數與出現天數無關
        var names = namesQuery
            .ToList()
            .Where(x => wanted.Contains((x.SourceKey!, x.EventId)))
            .GroupBy(x => (x.HostId, x.LogName, SourceKey: x.SourceKey!, x.EventId, x.EntryType, x.EventKey))
            .ToDictionary(g => g.Key, g => g.Select(x => x.SourceName).Min());

        return latestRows
            .GroupBy(x => (x.HostId, x.LogName, x.SourceKey, x.EventId, x.EntryType, x.EventKey))
            .Select(g =>
            {
                var latestRow = g.OrderByDescending(x => x.RecordDate).ThenByDescending(x => x.SeverityRank).First();
                return new HostIssueOccurrence
                {
                    HostId = g.Key.HostId,
                    IssueKey = IssueSignatureKey.For(
                        g.Key.LogName, names.TryGetValue(g.Key, out var name) ? name ?? g.Key.SourceKey : g.Key.SourceKey,
                        g.Key.EventId, (LogForesight.Core.Models.LogEntryType)g.Key.EntryType, g.Key.EventKey),
                    LastSeen = latestRow.RecordDate,
                    SeverityRank = latestRow.SeverityRank,
                    KnownIssue = latestRow.KnownIssue,
                    ElevatesDayRisk = g.Where(x => x.RecordDate == latestRow.RecordDate).Any(x => x.ElevatesDayRisk || LegacySeverityRank.ForcesElevate(x.SeverityRank))
                };
            })
            .ToList();
    }

    internal sealed record LatestOccurrenceRow(
        long HostId, string LogName, string SourceKey, int EventId, int EntryType, string EventKey,
        DateTime RecordDate, int SeverityRank, string? KnownIssue, bool ElevatesDayRisk);

    internal sealed record OccurrenceNameRow(
        long HostId, string LogName, string? SourceKey, int EventId, int EntryType, string EventKey, string SourceName);

    /// <summary>
    /// 查詢端取每個出現點最近一次的兩道查詢（可翻譯性由測試以 SQL Server／SQLite 兩個 provider 的 <c>ToQueryString</c> 守住）：
    /// 最近一天的列（出現點分組取 MAX(record_date) 再與原列以出現點鍵＋日期相等 join）、各出現點出現過的相異來源名。
    /// <paramref name="q"/> 必須是 <see cref="IssueRows"/> 回傳的查詢，母體條件才與其他入口一致。
    /// </summary>
    internal static (IQueryable<LatestOccurrenceRow> Latest, IQueryable<OccurrenceNameRow> Names) BuildLatestOccurrenceQueries(
        IQueryable<TopIssueRow> q, IReadOnlyCollection<string> sourceKeys)
    {
        q = q.Where(x => sourceKeys.Contains(x.SourceKey!));

        var latest = q
            .GroupBy(x => new { x.HostId, x.LogName, SourceKey = x.SourceKey!, x.EventId, x.EntryType, x.EventKey })
            .Select(g => new
            {
                g.Key.HostId, g.Key.LogName, g.Key.SourceKey, g.Key.EventId, g.Key.EntryType, g.Key.EventKey,
                LastSeen = g.Max(x => x.RecordDate)
            });

        var latestRows =
            from x in q
            join l in latest
                on new { x.HostId, x.LogName, SourceKey = x.SourceKey!, x.EventId, x.EntryType, x.EventKey, x.RecordDate }
                equals new { l.HostId, l.LogName, l.SourceKey, l.EventId, l.EntryType, l.EventKey, RecordDate = l.LastSeen }
            select new LatestOccurrenceRow(
                x.HostId, x.LogName, l.SourceKey, x.EventId, x.EntryType, x.EventKey, x.RecordDate, x.SeverityRank, x.KnownIssue, x.ElevatesDayRisk);

        var names = q
            .Select(x => new OccurrenceNameRow(x.HostId, x.LogName, x.SourceKey, x.EventId, x.EntryType, x.EventKey, x.SourceName))
            .Distinct();

        return (latestRows, names);
    }

    /// <summary>
    /// 指定問題的 lf_top_issues 列，套與 <see cref="Aggregate"/> 相同的母體：靜音排除、期間、可見嚴重度、日風險等級、可見主機（含別名）。
    /// <see cref="LatestOccurrences"/> 與 <see cref="IssueHostDays"/> 共用——兩者的主機數才會與依問題視角那一列一致。
    /// 回傳的查詢只以 event_id 粗篩，來源比對要在記憶體以 <paramref name="wanted"/> 完成（來源鍵可能尚未回填）。
    /// </summary>
    private IQueryable<TopIssueRow> IssueRows(LfDbContext ctx, IssueExclusion exclusion,
        IReadOnlySet<(string Source, int EventId)> wanted, DateTime f, DateTime t, IReadOnlyCollection<long>? hostIds,
        IReadOnlySet<IssueSeverity>? visibleSeverities, IReadOnlySet<string>? riskLevels, HostAliasIndex aliasIndex, bool sourceKeyReady)
    {
        exclusion = exclusion.ForRange(f, t);
        var visibleRanks = visibleSeverities == null ? null : LegacySeverityRank.ExpandVisibleRanks(visibleSeverities);
        var eventIds = wanted.Select(w => w.EventId).ToHashSet();

        var q = IssueExclusionSql.Apply(ctx.TopIssues.AsNoTracking(), exclusion, sourceKeyReady)
            .Where(x => x.RecordDate >= f && x.RecordDate <= t && eventIds.Contains(x.EventId));

        if (visibleRanks != null) q = q.Where(x => visibleRanks.Contains(x.SeverityRank));

        // 母體與 Aggregate 一致：依問題視角的「共 N 台主機（去重）」與處理概況都由這裡來，
        // 少了這道就會出現「列表限縮在可見日風險、主機數卻含被隱藏的日子」
        q = ApplyRiskLevels(ctx, q, f, t, riskLevels);

        if (hostIds != null)
        {
            var expanded = ExpandToAliasIds(aliasIndex, hostIds);
            q = q.Where(x => expanded.Contains(x.HostId));
        }
        return q;
    }

    public List<IssueHostDay> IssueHostDays(
        IssueExclusion exclusion, string source, int eventId, DateTime from, DateTime to,
        IReadOnlyCollection<long>? hostIds, IReadOnlySet<IssueSeverity>? visibleSeverities = null,
        IReadOnlySet<string>? riskLevels = null)
    {
        if (hostIds != null && hostIds.Count == 0) return new List<IssueHostDay>();

        var sw = Stopwatch.StartNew();
        var f = from.Date;
        var t = to.Date;
        var aliasIndex = AliasIndex();
        var sourceKeyReady = _sourceKeyReady();
        var wanted = new HashSet<(string Source, int EventId)> { (WantedKey(source, sourceKeyReady), eventId) };

        using var ctx = _contextFactory();
        // 只取 (主機, 日, 嚴重度) 三欄並在 SQL 端去重：讀回量以「這一個問題」的主機日為界，與主機總數、其他問題無關
        var rows = IssueRows(ctx, exclusion, wanted, f, t, hostIds, visibleSeverities, riskLevels, aliasIndex, sourceKeyReady)
            .Select(x => new { x.HostId, x.RecordDate, x.SourceKey, x.SourceName, x.SeverityRank })
            .Distinct()
            .ToList()
            .Where(x => wanted.Contains((SourceKeyOf(x.SourceKey, x.SourceName, sourceKeyReady), eventId)));

        // 合併主機：別名與存活主機同一天各有一筆時只算一天
        var result = rows
            .GroupBy(x => (HostId: Surviving(aliasIndex, x.HostId), x.RecordDate))
            .Select(g => new IssueHostDay(g.Key.HostId, g.Key.RecordDate, g.Max(x => x.SeverityRank)))
            .ToList();

        _performance?.Record("issues:IssueHostDays", sw.ElapsedMilliseconds);
        return result;
    }

    public List<IssueDailyHostCount> DailyHostCounts(
        IssueExclusion exclusion, IReadOnlyCollection<(string Source, int EventId)> issues, DateTime from, DateTime to,
        IReadOnlyCollection<long>? hostIds, IReadOnlySet<string>? dayRiskLevels)
    {
        if (issues.Count == 0) return new List<IssueDailyHostCount>();
        if (hostIds != null && hostIds.Count == 0) return new List<IssueDailyHostCount>();

        var sw = Stopwatch.StartNew();
        var f = from.Date;
        var t = to.Date;
        exclusion = exclusion.ForRange(f, t);
        var aliasIndex = AliasIndex();
        var sourceKeyReady = _sourceKeyReady();

        var wanted = issues.Select(i => (Source: WantedKey(i.Source, sourceKeyReady), i.EventId)).ToHashSet();
        var eventIds = wanted.Select(w => w.EventId).ToHashSet();

        using var ctx = _contextFactory();

        var q = IssueExclusionSql.Apply(ctx.TopIssues.AsNoTracking(), exclusion, sourceKeyReady)
            .Where(x => x.RecordDate >= f && x.RecordDate <= t && eventIds.Contains(x.EventId));

        if (hostIds != null)
        {
            var expanded = ExpandToAliasIds(aliasIndex, hostIds);
            q = q.Where(x => expanded.Contains(x.HostId));
        }
        q = ApplyRiskLevels(ctx, q, f, t, dayRiskLevels);

        // 目標範圍是呼叫端已經算出的少數幾種問題（通常是當頁排行結果），不是整份表——
        // 與 LatestOccurrences／HostIdsFor 同一個規模假設
        var rows = q
            .Select(x => new { x.HostId, x.SourceKey, x.SourceName, x.EventId, x.RecordDate })
            .ToList()
            .Where(x => wanted.Contains((SourceKeyOf(x.SourceKey, x.SourceName, sourceKeyReady), x.EventId)))
            .ToList();

        var result = rows
            // host_id 先解析成存活主機再去重：合併前後兩個 id 同一天各自出現過要算一台，不是兩台。
            // 分組鍵的 Source 同樣要正規化大小寫（回饋十九輪批次I 體檢修正，與本檔其餘方法的
            // wanted-normalization 慣例一致）——大小寫變體會被拆成同日兩列，下游
            // IssueBaselineCalculator 的「一筆＝一天」假設被破壞：出現日數虛胖、中位數偏低、
            // 偏離倍數因此偏高，且污染 PriorityScore 的 spreadW
            .GroupBy(x => (SourceKey: SourceKeyOf(x.SourceKey, x.SourceName, sourceKeyReady), x.EventId, x.RecordDate))
            .Select(g => new IssueDailyHostCount
            {
                Source = g.Key.SourceKey,
                EventId = g.Key.EventId,
                Date = g.Key.RecordDate,
                HostCount = g.Select(x => Surviving(aliasIndex, x.HostId)).Distinct().Count()
            })
            .ToList();

        Log.Debug("[SQL] IssueAggregate.DailyHostCounts（{From:yyyy-MM-dd}~{To:yyyy-MM-dd}，{IssueCount} 個問題）→ {Count} 筆、{Ms}ms",
            f, t, issues.Count, result.Count, sw.ElapsedMilliseconds);
        _performance?.Record("issues:DailyHostCounts", sw.ElapsedMilliseconds);

        return result;
    }

    /// <summary>規則試算讀的問題子列查詢（只有投影、不含記憶體端的來源比對）；獨立成靜態方法讓兩個後端的翻譯測試走同一條查詢</summary>
    internal static IQueryable<RuleTrialProjection> RuleTrialQuery(
        LfDbContext ctx, IssueExclusion exclusion, bool sourceKeyReady, IReadOnlyCollection<int> eventIds,
        DateTime f, DateTime t, IReadOnlyCollection<long>? expandedHostIds)
    {
        var q = IssueExclusionSql.Apply(ctx.TopIssues.AsNoTracking(), exclusion, sourceKeyReady)
            .Where(x => x.RecordDate >= f && x.RecordDate <= t && eventIds.Contains(x.EventId));
        if (expandedHostIds != null) q = q.Where(x => expandedHostIds.Contains(x.HostId));
        return q.Select(x => new RuleTrialProjection
        {
            HostId = x.HostId, SourceKey = x.SourceKey, SourceName = x.SourceName, EventId = x.EventId, EventKey = x.EventKey,
            RecordDate = x.RecordDate, EventCount = x.EventCount, LogName = x.LogName, EntryType = x.EntryType
        });
    }

    internal sealed class RuleTrialProjection
    {
        public long HostId { get; init; }
        public string? SourceKey { get; init; }
        public string SourceName { get; init; } = string.Empty;
        public int EventId { get; init; }
        public string EventKey { get; init; } = string.Empty;
        public DateTime RecordDate { get; init; }
        public int EventCount { get; init; }
        public string LogName { get; init; } = string.Empty;
        public int EntryType { get; init; }
    }

    public List<RuleTrialRow> RuleTrialRows(
        IssueExclusion exclusion, IReadOnlyCollection<(string Source, int EventId)> issues, DateTime from, DateTime to,
        IReadOnlyCollection<long>? hostIds)
    {
        if (issues.Count == 0) return new List<RuleTrialRow>();
        if (hostIds != null && hostIds.Count == 0) return new List<RuleTrialRow>();

        var sw = Stopwatch.StartNew();
        var f = from.Date;
        var t = to.Date;
        exclusion = exclusion.ForRange(f, t);
        var aliasIndex = AliasIndex();
        var sourceKeyReady = _sourceKeyReady();

        var wanted = issues.Select(i => (Source: WantedKey(i.Source, sourceKeyReady), i.EventId)).ToHashSet();
        var eventIds = wanted.Select(w => w.EventId).ToHashSet();

        using var ctx = _contextFactory();

        var expanded = hostIds == null ? null : ExpandToAliasIds(aliasIndex, hostIds);

        // 目標範圍是呼叫端已依規則縮小的少數幾種問題，不是整份表（與 DailyHostCounts 同一個規模假設）
        var rows = RuleTrialQuery(ctx, exclusion, sourceKeyReady, eventIds, f, t, expanded)
            .ToList()
            .Where(x => wanted.Contains((SourceKeyOf(x.SourceKey, x.SourceName, sourceKeyReady), x.EventId)))
            .ToList();

        // 合併主機別名與存活主機同日同簽章的次數相加（與正式分析把合併主機視為一台一致）
        var result = rows
            .GroupBy(x => (HostId: Surviving(aliasIndex, x.HostId), x.RecordDate,
                Source: SourceKeyOf(x.SourceKey, x.SourceName, sourceKeyReady), x.EventId, x.EventKey, x.LogName, x.EntryType))
            .Select(g => new RuleTrialRow(g.Key.HostId, g.Key.RecordDate, g.Key.Source, g.Key.EventId, g.Key.EventKey, g.Sum(x => x.EventCount)))
            .ToList();

        _performance?.Record("issues:RuleTrialRows", sw.ElapsedMilliseconds);
        return result;
    }

    public Dictionary<(string SourceKey, int EventId), DateTime> FirstSeenFor(
        IssueExclusion exclusion, IReadOnlyCollection<(string Source, int EventId)> issues)
    {
        // 機房首見日是跨主機、跨時間的機房級事實（lf_issue_first_seen，不讀 lf_top_issues），
        // 靜音排除不作用在這裡；呼叫端一律明寫「不排除」
        _ = exclusion;
        if (issues.Count == 0) return new Dictionary<(string, int), DateTime>();

        var wanted = issues.Select(i => (SourceKey: WorkOrderIssueKey.SourceKeyOf(i.Source), i.EventId)).ToHashSet();
        var eventIds = wanted.Select(w => w.EventId).ToHashSet();

        using var ctx = _contextFactory();

        var rows = ctx.IssueFirstSeen.AsNoTracking()
            .Where(x => eventIds.Contains(x.EventId))
            .Select(x => new { x.SourceKey, x.EventId, x.FirstSeen })
            .ToList()
            .Where(x => wanted.Contains((x.SourceKey, x.EventId)))
            .ToList();

        return rows.ToDictionary(x => (x.SourceKey, x.EventId), x => x.FirstSeen);
    }

    public List<HostIssueOccurrence> ActionableOccurrences(
        IssueExclusion exclusion, DateTime from, DateTime to, IReadOnlyCollection<long>? hostIds,
        IReadOnlySet<IssueSeverity>? visibleSeverities = null,
        IReadOnlySet<string>? riskLevels = null)
    {
        if (hostIds != null && hostIds.Count == 0) return new List<HostIssueOccurrence>();

        var sw = Stopwatch.StartNew();
        var f = from.Date;
        var t = to.Date;
        exclusion = exclusion.ForRange(f, t);
        var aliasIndex = AliasIndex();
        var visibleRanks = visibleSeverities == null ? null : LegacySeverityRank.ExpandVisibleRanks(visibleSeverities);
        var sourceKeyReady = _sourceKeyReady();

        using var ctx = _contextFactory();

        // 母體與 HandlingHistoryQueryService.GetTodo 的既有定義一致：日層級 RiskLevel 為高或中
        // （不是問題自身嚴重度）——一句 join 取代「先撈整段期間紀錄、再在記憶體篩高中風險日」
        var recordsQuery = ctx.DailyRecords.AsNoTracking().Where(dr => dr.RecordDate >= f && dr.RecordDate <= t);
        if (riskLevels == null)
        {
            recordsQuery = recordsQuery.Where(dr => dr.RiskLevel == RiskLevels.High || dr.RiskLevel == RiskLevels.Medium);
        }
        else
        {
            recordsQuery = recordsQuery.Where(dr => riskLevels.Contains(dr.RiskLevel));
        }

        var q =
            from ti in IssueExclusionSql.Apply(ctx.TopIssues.AsNoTracking(), exclusion, sourceKeyReady)
            join dr in recordsQuery on ti.RecordId equals dr.RecordId
            select ti;

        if (visibleRanks != null) q = q.Where(x => visibleRanks.Contains(x.SeverityRank));

        if (hostIds != null)
        {
            var expanded = ExpandToAliasIds(aliasIndex, hostIds);
            q = q.Where(x => expanded.Contains(x.HostId));
        }

        // 每個 (主機,問題) 的最近出現日與期間內最高嚴重度：SQL 端 GROUP BY 做完，
        // 拉回的量受限於相異 (主機,問題) 組合數，不是可行動日的原始問題列數
        var grouped = GroupActionableOccurrences(q, sourceKeyReady);

        var result = grouped
            // host_id 解析成存活主機再合併：同 LatestOccurrences 的既有規則（分組同樣含 EventKey）
            .GroupBy(x => (SurvivingHostId: Surviving(aliasIndex, x.HostId), x.LogName,
                SourceKey: SourceKeyOf(x.SourceKey, x.SourceName, sourceKeyReady), x.EventId, x.EntryType, x.EventKey))
            .Select(g => new HostIssueOccurrence
            {
                HostId = g.Key.SurvivingHostId,
                IssueKey = IssueSignatureKey.For(
                    g.Key.LogName, g.Select(x => x.SourceName).Min() ?? g.Key.SourceKey, g.Key.EventId,
                    (LogForesight.Core.Models.LogEntryType)g.Key.EntryType,
                    g.Key.EventKey),
                LastSeen = g.Max(x => x.LastSeen),
                SeverityRank = g.Max(x => x.MaxSeverityRank)
            })
            .ToList();

        Log.Debug("[SQL] IssueAggregate.ActionableOccurrences（{From:yyyy-MM-dd}~{To:yyyy-MM-dd}）→ {Count} 筆、{Ms}ms",
            f, t, result.Count, sw.ElapsedMilliseconds);
        _performance?.Record("issues:ActionableOccurrences", sw.ElapsedMilliseconds);

        return result;
    }

    private sealed record TopIssueSummary(
        long RecordId, string LogName, string SourceName, int EventId,
        int EntryType, int SeverityRank, string EventKey);

    private static string IssueKeyFor(string logName, string sourceName, int eventId, int entryType, string? eventKey)
    {
        // 組鍵單點（含 EventKey 第五段）只在 IssueSignatureKey 的五參數多載，這裡不另寫一份
        return IssueSignatureKey.For(logName, sourceName, eventId, (LogForesight.Core.Models.LogEntryType)entryType, eventKey ?? string.Empty);
    }

    private sealed record DayHandlingRaw(
        long HostId, DateTime RecordDate, string? DayLevelStatus, long? DayHandlerId,
        int Total, int Closed, bool AnyInProgress, bool HasCaseHandler,
        DateTime? DayDueDate, bool AnyOverdueIssue, int MutedCounted);

    private List<DayHandlingRaw> GetDayHandlingRaw(
        LfDbContext ctx, IssueExclusion exclusion, DateTime f, DateTime t,
        HashSet<long>? expandedHostIds, IReadOnlyCollection<long> excludedHostIds,
        List<int> unhandledRanks, DateTime todayForOverdue,
        IReadOnlySet<string>? riskLevels = null, bool sourceKeyReady = false)
    {
        var sw = Stopwatch.StartNew();

        var recordsQuery = ctx.DailyRecords.AsNoTracking()
            .Where(r => r.RecordDate >= f && r.RecordDate <= t);

        if (riskLevels == null)
        {
            recordsQuery = recordsQuery.Where(r => r.RiskLevel == RiskLevels.High || r.RiskLevel == RiskLevels.Medium);
        }
        else
        {
            recordsQuery = recordsQuery.Where(r => riskLevels.Contains(r.RiskLevel));
        }

        if (expandedHostIds != null)
        {
            recordsQuery = recordsQuery.Where(r => expandedHostIds.Contains(r.HostId));
        }

        if (excludedHostIds.Count > 0)
        {
            recordsQuery = recordsQuery.Where(r => !excludedHostIds.Contains(r.HostId));
        }

        var hostDays = (from dr in recordsQuery
                        let hostNameKey = dr.HostName.ToUpper()
                        join rh in ctx.RecordHandlings.AsNoTracking()
                            on new { HostNameKey = hostNameKey, dr.RecordDate } equals new { rh.HostNameKey, rh.RecordDate } into rhs
                        from rh in rhs.DefaultIfEmpty()
                        select new
                        {
                            dr.RecordId,
                            dr.HostId,
                            dr.RecordDate,
                            HostNameKey = hostNameKey,
                            DayLevelStatus = rh.Status,
                            DayHandlerId = (long?)rh.HandlerId,
                            DayDueDate = (DateTime?)rh.DueDate
                        }).ToList();

        if (hostDays.Count == 0)
        {
            Log.Debug("[SQL] IssueAggregate.GetDayHandlingRaw（{From:yyyy-MM-dd}~{To:yyyy-MM-dd}）→ 0 筆、{Ms}ms",
                f, t, sw.ElapsedMilliseconds);
            _performance?.Record("issues:GetDayHandlingRaw", sw.ElapsedMilliseconds);
            return new List<DayHandlingRaw>();
        }

        // 2. 「嚴重度落在 unhandledRanks 的問題數」以 SQL 端 GROUP BY RecordId 直接算出
        //    靜音列不計入（IssueExclusionSql.Apply）；另以 OnlyMuted 算「原本會被計入的靜音列」數，
        //    供日狀態階梯判定「全部都靜音＝已有結論」——沒有任何區間時不查
        var unhandledCounts = (from ti in IssueExclusionSql.Apply(ctx.TopIssues.AsNoTracking(), exclusion, sourceKeyReady)
                               join dr in recordsQuery on ti.RecordId equals dr.RecordId
                               where unhandledRanks.Contains(ti.SeverityRank)
                               group ti by ti.RecordId into g
                               select new { RecordId = g.Key, Count = g.Count() })
                              .ToDictionary(x => x.RecordId, x => x.Count);

        var mutedCounts = exclusion.IsEmpty
            ? new Dictionary<long, int>()
            : (from ti in IssueExclusionSql.OnlyMuted(ctx.TopIssues.AsNoTracking(), exclusion, sourceKeyReady)
               join dr in recordsQuery on ti.RecordId equals dr.RecordId
               where unhandledRanks.Contains(ti.SeverityRank)
               group ti by ti.RecordId into g
               select new { RecordId = g.Key, Count = g.Count() })
              .ToDictionary(x => x.RecordId, x => x.Count);

        // 3. 處理狀態列與案件列：只取這批主機日／主機對應的那些
        var hostNameKeys = hostDays.Select(x => x.HostNameKey).Distinct(StringComparer.OrdinalIgnoreCase).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var issueHandlings = ctx.IssueHandlings.AsNoTracking()
            .Where(ih => ih.RecordDate >= f && ih.RecordDate <= t)
            .Where(ih => hostNameKeys.Contains(ih.HostNameKey))
            .Select(ih => new
            {
                ih.HostNameKey,
                ih.RecordDate,
                ih.IssueKey,
                ih.Status,
                ih.DueDate,
                ih.UpdatedAt
            })
            .ToList();

        var openCases = ctx.IssueCases.AsNoTracking()
            .Where(ic => ic.ClosedAt == null && ic.HandlerId != null)
            .Where(ic => hostNameKeys.Contains(ic.HostNameKey))
            .Select(ic => new
            {
                ic.HostNameKey,
                ic.IssueKey
            })
            .ToList();

        var handlingsByHostDay = issueHandlings
            .GroupBy(ih => (ih.HostNameKey.ToUpperInvariant(), ih.RecordDate))
            .ToDictionary(
                g => g.Key,
                g => g.GroupBy(x => x.IssueKey, IssueSignatureKeyComparer.Instance)
                      .ToDictionary(x => x.Key,
                          x => x.OrderByDescending(h => h.UpdatedAt)
                              .ThenBy(h => h.IssueKey, StringComparer.Ordinal).First(),
                          IssueSignatureKeyComparer.Instance)
            );

        var casesByHost = openCases
            .GroupBy(ic => ic.HostNameKey.ToUpperInvariant())
            .ToDictionary(
                g => g.Key,
                g => g.Select(x => x.IssueKey).ToHashSet(IssueSignatureKeyComparer.Instance)
            );

        // 4. 只有在該主機日真的有處理狀態列或案件列時，才需要它的 lf_top_issues 明細來比對問題鍵。
        //    **案件這一路是主機層級不是主機日層級**（案件本來就跨日，casesByHost 以主機為鍵）：
        //    一台主機只要有任何一筆未結案案件，它在查詢區間內的所有日子都會納入明細載入。
        //    投影很窄（無 ContentJson）、單次 IN 查詢，實務可接受——但別依賴「只有真的有處理
        //    狀態或案件的主機日才拉明細」這個更緊的說法。
        var hostDaysNeedingDetail = hostDays
            .Where(d => handlingsByHostDay.ContainsKey((d.HostNameKey.ToUpperInvariant(), d.RecordDate)) ||
                        casesByHost.ContainsKey(d.HostNameKey.ToUpperInvariant()))
            .ToList();

        var recordIdsNeedingDetail = hostDaysNeedingDetail.Select(d => d.RecordId).ToHashSet();

        var detailsByRecordId = new Dictionary<long, List<TopIssueSummary>>();
        if (recordIdsNeedingDetail.Count > 0)
        {
            var topIssuesDetail = ctx.TopIssues.AsNoTracking()
                .Where(ti => recordIdsNeedingDetail.Contains(ti.RecordId))
                .Select(ti => new TopIssueSummary(
                    ti.RecordId,
                    ti.LogName,
                    ti.SourceName,
                    ti.EventId,
                    ti.EntryType,
                    ti.SeverityRank,
                    ti.EventKey
                ))
                .ToList();

            detailsByRecordId = topIssuesDetail
                .GroupBy(ti => ti.RecordId)
                .ToDictionary(g => g.Key, g => g.ToList());
        }

        var unhandledRanksSet = unhandledRanks.ToHashSet();
        var result = new List<DayHandlingRaw>(hostDays.Count);

        foreach (var hd in hostDays)
        {
            var hostKey = hd.HostNameKey.ToUpperInvariant();
            var dayKey = (hostKey, hd.RecordDate);

            handlingsByHostDay.TryGetValue(dayKey, out var dayHandlings);
            casesByHost.TryGetValue(hostKey, out var hostOpenCases);

            int total;
            int closed = 0;
            int mutedCounted = 0;
            bool anyInProgress = false;
            bool anyCaseHandler = false;
            bool anyOverdueIssue = false;

            if (dayHandlings == null && hostOpenCases == null)
            {
                total = unhandledCounts.GetValueOrDefault(hd.RecordId, 0);
                mutedCounted = mutedCounts.GetValueOrDefault(hd.RecordId, 0);
            }
            else
            {
                total = 0;
                if (detailsByRecordId.TryGetValue(hd.RecordId, out var issues))
                {
                    foreach (var ti in issues)
                    {
                        var issueKey = IssueKeyFor(ti.LogName, ti.SourceName, ti.EventId, ti.EntryType, ti.EventKey);
                        var ih = dayHandlings != null && dayHandlings.TryGetValue(issueKey, out var found) ? found : null;
                        bool hasHandling = ih != null;
                        bool isCounted = unhandledRanksSet.Contains(ti.SeverityRank) || hasHandling;

                        // 靜音列（IssueExclusion.IsMuted，與 SQL 條件同一條規則）：不算 total／closed／
                        // 處理中／逾期／案件處理人，只記「原本會被計入」的數量
                        if (exclusion.IsMuted(ti.SourceName, ti.EventId, hd.RecordDate))
                        {
                            if (isCounted) mutedCounted++;
                            continue;
                        }

                        if (isCounted)
                        {
                            total++;
                            if (hasHandling && IssueHandlingStatuses.IsClosed(ih!.Status))
                            {
                                closed++;
                            }
                        }

                        if (hasHandling)
                        {
                            if (ih!.Status == HandlingStatuses.InProgress ||
                                ih.Status == IssueHandlingStatuses.Observing ||
                                ih.Status == HandlingStatuses.Escalated)
                            {
                                anyInProgress = true;
                            }

                            if (ih.DueDate.HasValue && ih.DueDate.Value.Date < todayForOverdue.Date &&
                                (ih.Status == HandlingStatuses.InProgress || ih.Status == IssueHandlingStatuses.Observing))
                            {
                                anyOverdueIssue = true;
                            }
                        }

                        if (hostOpenCases != null && hostOpenCases.Contains(issueKey))
                        {
                            anyCaseHandler = true;
                        }
                    }
                }
            }

            result.Add(new DayHandlingRaw(
                hd.HostId,
                hd.RecordDate,
                hd.DayLevelStatus,
                hd.DayHandlerId,
                total,
                closed,
                anyInProgress,
                anyCaseHandler,
                hd.DayDueDate,
                anyOverdueIssue,
                mutedCounted
            ));
        }

        Log.Debug("[SQL] IssueAggregate.GetDayHandlingRaw（{From:yyyy-MM-dd}~{To:yyyy-MM-dd}）→ {Count} 筆、{Ms}ms",
            f, t, result.Count, sw.ElapsedMilliseconds);
        _performance?.Record("issues:GetDayHandlingRaw", sw.ElapsedMilliseconds);

        return result;
    }

    public List<DayHandlingProjection> DeriveDayHandling(
        IssueExclusion exclusion, DateTime from, DateTime to,
        IReadOnlyCollection<long>? hostIds,
        IReadOnlySet<IssueSeverity> unhandledSeverities,
        IReadOnlyCollection<long> excludedHostIds)
    {
        var sw = Stopwatch.StartNew();
        var f = from.Date;
        var t = to.Date;
        exclusion = exclusion.ForRange(f, t);
        var aliasIndex = AliasIndex();
        var unhandledRanks = unhandledSeverities.Select(s => (int)s).ToList();
        var sourceKeyReady = _sourceKeyReady();

        using var ctx = _contextFactory();

        HashSet<long>? expandedHostIds = null;
        if (hostIds != null)
        {
            if (hostIds.Count == 0) return new List<DayHandlingProjection>();
            expandedHostIds = ExpandToAliasIds(aliasIndex, hostIds);
        }

        var projected = GetDayHandlingRaw(ctx, exclusion, f, t, expandedHostIds, excludedHostIds, unhandledRanks, DateTime.MinValue, sourceKeyReady: sourceKeyReady);

        var result = projected.Select(x =>
        {
            var status = DayStatusRule.Resolve(x.Total, x.Closed, x.AnyInProgress, x.MutedCounted, x.DayLevelStatus);

            return new DayHandlingProjection(
                Surviving(aliasIndex, x.HostId),
                x.RecordDate,
                status,
                x.DayHandlerId != null || x.HasCaseHandler
            );
        }).ToList();

        Log.Debug("[SQL] IssueAggregate.DeriveDayHandling（{From:yyyy-MM-dd}~{To:yyyy-MM-dd}）→ {Count} 筆、{Ms}ms",
            f, t, result.Count, sw.ElapsedMilliseconds);
        _performance?.Record("issues:DeriveDayHandling", sw.ElapsedMilliseconds);

        return result;
    }

    public DayTodoAggregate AggregateDayTodo(
        IssueExclusion exclusion, DateTime from, DateTime to,
        IReadOnlyCollection<long>? hostIds,
        IReadOnlySet<IssueSeverity> unhandledSeverities,
        IReadOnlyCollection<long> excludedHostIds,
        DateTime today,
        IReadOnlySet<string>? riskLevels = null)
    {
        var sw = Stopwatch.StartNew();
        var f = from.Date;
        var t = to.Date;
        exclusion = exclusion.ForRange(f, t);
        var aliasIndex = AliasIndex();
        var unhandledRanks = unhandledSeverities.Select(s => (int)s).ToList();
        var sourceKeyReady = _sourceKeyReady();

        using var ctx = _contextFactory();

        HashSet<long>? expandedHostIds = null;
        if (hostIds != null)
        {
            if (hostIds.Count == 0) return new DayTodoAggregate(0, 0, 0, 0, 0);
            expandedHostIds = ExpandToAliasIds(aliasIndex, hostIds);
        }

        var projected = GetDayHandlingRaw(ctx, exclusion, f, t, expandedHostIds, excludedHostIds, unhandledRanks, today.Date, riskLevels, sourceKeyReady);

        int totalCount = 0;
        int openCount = 0;
        int inProgressCount = 0;
        int resolvedCount = 0;
        int overdueCount = 0;

        foreach (var x in projected)
        {
            totalCount++;

            var status = DayStatusRule.Resolve(x.Total, x.Closed, x.AnyInProgress, x.MutedCounted, x.DayLevelStatus);

            var external = HandlingStatuses.ExternalOf(status);
            if (external == HandlingStatuses.Open) openCount++;
            else if (external == HandlingStatuses.InProgress) inProgressCount++;
            else resolvedCount++;

            bool isUnresolved = HandlingStatuses.Unresolved.Contains(status);
            bool dayOverdue = x.DayDueDate.HasValue && x.DayDueDate.Value.Date < today.Date && isUnresolved;

            if (dayOverdue || x.AnyOverdueIssue)
            {
                overdueCount++;
            }
        }

        Log.Debug("[SQL] IssueAggregate.AggregateDayTodo（{From:yyyy-MM-dd}~{To:yyyy-MM-dd}）→ {Count} 筆、{Ms}ms",
            f, t, totalCount, sw.ElapsedMilliseconds);
        _performance?.Record("issues:AggregateDayTodo", sw.ElapsedMilliseconds);

        return new DayTodoAggregate(totalCount, openCount, inProgressCount, resolvedCount, overdueCount);
    }

    public ReportKpiAggregate AggregateReportKpi(IssueExclusion exclusion, DateTime from, DateTime to, IReadOnlyCollection<long>? hostIds, IReadOnlySet<string>? riskLevels, IReadOnlySet<IssueSeverity>? visibleSeverities)
    {
        if (hostIds != null && hostIds.Count == 0) return new ReportKpiAggregate(0, 0, 0, 0, 0);

        var sw = Stopwatch.StartNew();
        var f = from.Date;
        var t = to.Date;
        exclusion = exclusion.ForRange(f, t);
        var aliasIndex = AliasIndex();
        var visibleRanks = visibleSeverities == null ? null : LegacySeverityRank.ExpandVisibleRanks(visibleSeverities);
        var sourceKeyReady = _sourceKeyReady();

        using var ctx = _contextFactory();

        var qRecords = ctx.DailyRecords.AsNoTracking().Where(r => r.RecordDate >= f && r.RecordDate <= t);
        if (hostIds != null)
        {
            var expanded = ExpandToAliasIds(aliasIndex, hostIds);
            qRecords = qRecords.Where(r => expanded.Contains(r.HostId));
        }
        if (riskLevels != null) qRecords = qRecords.Where(r => riskLevels.Contains(r.RiskLevel));

        var counts = CountRiskDays(qRecords);
        var highRiskDays = counts.High;
        var mediumRiskDays = counts.Medium;
        var coverageGapDays = counts.CoverageGap;

        var affectedHosts = qRecords.Where(r => r.RiskLevel == RiskLevels.High || r.RiskLevel == RiskLevels.Medium)
            .Select(r => r.HostId)
            .Distinct()
            .ToList()
            .Select(h => Surviving(aliasIndex, h))
            .Distinct()
            .Count();

        var qIssues = IssueExclusionSql.Apply(ctx.TopIssues.AsNoTracking(), exclusion, sourceKeyReady).Where(x => x.RecordDate >= f && x.RecordDate <= t);
        if (hostIds != null)
        {
            var expanded = ExpandToAliasIds(aliasIndex, hostIds);
            qIssues = qIssues.Where(x => expanded.Contains(x.HostId));
        }
        if (riskLevels != null)
        {
            var allowedRecordIds = qRecords.Select(r => r.RecordId);
            qIssues = qIssues.Where(x => allowedRecordIds.Contains(x.RecordId));
        }
        if (visibleRanks != null) qIssues = qIssues.Where(x => visibleRanks.Contains(x.SeverityRank));

        var totalIssues = qIssues.Count();

        Log.Debug("[SQL] IssueAggregate.AggregateReportKpi（{From:yyyy-MM-dd}~{To:yyyy-MM-dd}）→ {Ms}ms", f, t, sw.ElapsedMilliseconds);
        _performance?.Record("issues:AggregateReportKpi", sw.ElapsedMilliseconds);

        return new ReportKpiAggregate(totalIssues, highRiskDays, mediumRiskDays, affectedHosts, coverageGapDays);
    }

    /// <summary>
    /// 本期＋前期 KPI 的合併查詢（回饋二十七輪作業 F3，覆寫介面的預設實作）。
    ///
    /// 兩期共用同一個 context 與別名索引（一次請求只建一份），每期的風險日計數在查詢端用 COUNT 加條件取得
    /// （單列結果，不把主機日整批讀回），再加受影響主機的相異 host_id 與問題數兩個查詢。
    ///
    /// 契約＝與逐期呼叫逐欄位相同（riskLevels／visibleSeverities／主機合併去重語意一致），
    /// 由等值測試釘住。
    /// </summary>
    public (ReportKpiAggregate Current, ReportKpiAggregate Previous) AggregateReportKpiPair(
        IssueExclusion exclusion, DateTime from, DateTime to, DateTime previousFrom, DateTime previousTo,
        IReadOnlyCollection<long>? hostIds, IReadOnlySet<string>? riskLevels, IReadOnlySet<IssueSeverity>? visibleSeverities)
    {
        if (hostIds != null && hostIds.Count == 0)
        {
            var empty = new ReportKpiAggregate(0, 0, 0, 0, 0);
            return (empty, empty);
        }

        var sw = Stopwatch.StartNew();
        var f1 = from.Date;
        var t1 = to.Date;
        var f2 = previousFrom.Date;
        var t2 = previousTo.Date;
        var currentExclusion = exclusion.ForRange(f1, t1);
        var previousExclusion = exclusion.ForRange(f2, t2);
        var aliasIndex = AliasIndex();
        var visibleRanks = visibleSeverities == null ? null : LegacySeverityRank.ExpandVisibleRanks(visibleSeverities);
        var sourceKeyReady = _sourceKeyReady();
        var expanded = hostIds == null ? null : ExpandToAliasIds(aliasIndex, hostIds);

        using var ctx = _contextFactory();

        ReportKpiAggregate BuildPeriod(DateTime pf, DateTime pt, IssueExclusion periodExclusion)
        {
            var qRecords = ctx.DailyRecords.AsNoTracking().Where(r => r.RecordDate >= pf && r.RecordDate <= pt);
            if (expanded != null) qRecords = qRecords.Where(r => expanded.Contains(r.HostId));
            if (riskLevels != null) qRecords = qRecords.Where(r => riskLevels.Contains(r.RiskLevel));

            // 風險日計數在查詢端（每期一個單列結果）；受影響主機數與單期版同一做法：
            // 查詢端取相異 host_id 後在記憶體解析合併主機——不再把兩期的每個主機日整批讀回
            var counts = CountRiskDays(qRecords);
            var affectedHosts = qRecords.Where(r => r.RiskLevel == RiskLevels.High || r.RiskLevel == RiskLevels.Medium)
                .Select(r => r.HostId)
                .Distinct()
                .ToList()
                .Select(h => Surviving(aliasIndex, h))
                .Distinct()
                .Count();

            var qIssues = IssueExclusionSql.Apply(ctx.TopIssues.AsNoTracking(), periodExclusion, sourceKeyReady).Where(x => x.RecordDate >= pf && x.RecordDate <= pt);
            if (expanded != null) qIssues = qIssues.Where(x => expanded.Contains(x.HostId));
            if (riskLevels != null)
            {
                var allowedRecordIds = qRecords.Select(r => r.RecordId);
                qIssues = qIssues.Where(x => allowedRecordIds.Contains(x.RecordId));
            }
            if (visibleRanks != null) qIssues = qIssues.Where(x => visibleRanks.Contains(x.SeverityRank));

            return new ReportKpiAggregate(qIssues.Count(), counts.High, counts.Medium, affectedHosts, counts.CoverageGap);
        }

        var current = BuildPeriod(f1, t1, currentExclusion);
        var previous = BuildPeriod(f2, t2, previousExclusion);

        Log.Debug("[SQL] IssueAggregate.AggregateReportKpiPair（{From:yyyy-MM-dd}~{To:yyyy-MM-dd} vs {PFrom:yyyy-MM-dd}~{PTo:yyyy-MM-dd}）→ {Ms}ms",
            f1, t1, f2, t2, sw.ElapsedMilliseconds);
        _performance?.Record("issues:AggregateReportKpiPair", sw.ElapsedMilliseconds);

        return (current, previous);
    }

    /// <summary>每台主機（含別名列）有史以來第一筆日誌分析紀錄的日期</summary>
    internal sealed record CoverageFirstRow(long HostId, DateTime First);

    /// <summary>每台主機（含別名列）區間內有日誌分析紀錄的天數（不重複日期）、其中標了缺口的筆數、最後日期</summary>
    internal sealed record CoverageRangeRow(long HostId, int Rows, int Gaps, DateTime Last);

    /// <summary>有史以來最早日期：SQL 端單純 GROUP BY HostId＋MIN，不引用外層、不 HAVING（兩個 provider 都翻得出來）</summary>
    internal static IQueryable<CoverageFirstRow> BuildCoverageFirstQuery(
        IQueryable<DailyRecordRow> rows, IReadOnlyCollection<long> hostIds, short prtgSource) =>
        rows.Where(r => hostIds.Contains(r.HostId) && r.LogSource != prtgSource)
            .GroupBy(r => r.HostId)
            .Select(g => new CoverageFirstRow(g.Key, g.Min(r => r.RecordDate)));

    /// <summary>
    /// 區間內不重複天數、缺口筆數與最大日期：同樣單層 GROUP BY HostId。天數用 COUNT(DISTINCT 日期)——同主機同日多列時不會把缺漏算少。
    /// 缺口（資料不完整或 Security log 未讀取）與既有 <c>CoverageGapDays</c> 同一條件，但母體跟缺漏一致（啟用、未合併、非 PRTG），不受風險等級篩選影響。
    /// </summary>
    internal static IQueryable<CoverageRangeRow> BuildCoverageRangeQuery(
        IQueryable<DailyRecordRow> rows, IReadOnlyCollection<long> hostIds, short prtgSource, DateTime from, DateTime to) =>
        rows.Where(r => hostIds.Contains(r.HostId) && r.LogSource != prtgSource && r.RecordDate >= from && r.RecordDate <= to)
            .GroupBy(r => r.HostId)
            .Select(g => new CoverageRangeRow(g.Key,
                g.Select(r => r.RecordDate).Distinct().Count(),
                g.Count(r => r.DataIncomplete || r.SecurityLogAvailable == false),
                g.Max(r => r.RecordDate)));

    /// <summary>
    /// 報表資料完整度的缺漏主機日（定義見 <see cref="IIssueAggregateQuery.AggregateReportCoverage"/>）。
    ///
    /// 查詢數固定 2 次（有史以來最早日期、區間內筆數與最大日期，皆 SQL 端 GROUP BY HostId），
    /// 不隨主機數成長；別名併入存活主機在記憶體做（列數＝主機數，不是主機×天數）。
    /// 別名與存活主機同一天各有一筆時，區間筆數會重複計入（可能少算缺漏），
    /// 所以每台的缺漏夾在 0 到應有天數之間——寧可少報也不會報出超過應有天數的缺漏。
    /// </summary>
    public ReportCoverageAggregate AggregateReportCoverage(
        IssueExclusion exclusion, DateTime from, DateTime to, IReadOnlyCollection<long> activeHostIds)
    {
        _ = exclusion;
        if (activeHostIds.Count == 0) return ReportCoverageAggregate.Empty;

        var sw = Stopwatch.StartNew();
        var f = from.Date;
        var t = to.Date;
        var aliasIndex = AliasIndex();
        var eligible = activeHostIds.ToHashSet();
        var expanded = ExpandToAliasIds(aliasIndex, activeHostIds);
        var prtg = (short)AnalysisLogSource.Prtg;

        using var ctx = _contextFactory();
        var firstRows = BuildCoverageFirstQuery(ctx.DailyRecords.AsNoTracking(), expanded, prtg).ToList();
        var rangeRows = BuildCoverageRangeQuery(ctx.DailyRecords.AsNoTracking(), expanded, prtg, f, t).ToList();

        var firstByHost = new Dictionary<long, DateTime>();
        foreach (var row in firstRows)
        {
            var host = Surviving(aliasIndex, row.HostId);
            if (!eligible.Contains(host)) continue;
            firstByHost[host] = firstByHost.TryGetValue(host, out var cur) && cur <= row.First ? cur : row.First;
        }

        var rowsByHost = new Dictionary<long, int>();
        var gaps = 0;
        DateTime? dataThrough = null;
        foreach (var row in rangeRows)
        {
            var host = Surviving(aliasIndex, row.HostId);
            if (!eligible.Contains(host)) continue;
            rowsByHost[host] = rowsByHost.GetValueOrDefault(host) + row.Rows;
            gaps += row.Gaps;
            if (dataThrough == null || row.Last > dataThrough) dataThrough = row.Last;
        }

        var missing = 0;
        if (dataThrough != null)
        {
            foreach (var (host, first) in firstByHost)
            {
                var start = first > f ? first : f;
                if (start > dataThrough.Value) continue;
                var days = (dataThrough.Value - start).Days + 1;
                missing += Math.Clamp(days - rowsByHost.GetValueOrDefault(host), 0, days);
            }
        }

        Log.Debug("[SQL] IssueAggregate.AggregateReportCoverage（{From:yyyy-MM-dd}~{To:yyyy-MM-dd}）→ 缺漏 {Missing}、{Ms}ms",
            f, t, missing, sw.ElapsedMilliseconds);
        _performance?.Record("issues:AggregateReportCoverage", sw.ElapsedMilliseconds);

        return new ReportCoverageAggregate(missing, dataThrough, dataThrough == null, gaps,
            firstByHost.Count == 0 ? null : firstByHost.Values.Min());
    }

    public List<TrendAggregate> AggregateReportTrend(IssueExclusion exclusion, DateTime from, DateTime to, IReadOnlyCollection<long>? hostIds, IReadOnlySet<string>? riskLevels, IReadOnlySet<IssueSeverity>? visibleSeverities)
    {
        // 趨勢三欄（高／中風險日數、錯誤數）全部來自 lf_daily_records 的日層級欄位，不讀問題列，
        // 靜音排除在這裡沒有作用對象（不重算日風險等級）；參數保留是介面契約（呼叫端明寫要不要套）
        _ = exclusion;
        if (hostIds != null && hostIds.Count == 0) return new List<TrendAggregate>();

        var sw = Stopwatch.StartNew();
        var f = from.Date;
        var t = to.Date;
        var aliasIndex = AliasIndex();

        using var ctx = _contextFactory();

        var qRecords = ctx.DailyRecords.AsNoTracking().Where(r => r.RecordDate >= f && r.RecordDate <= t);
        if (hostIds != null)
        {
            var expanded = ExpandToAliasIds(aliasIndex, hostIds);
            qRecords = qRecords.Where(r => expanded.Contains(r.HostId));
        }
        if (riskLevels != null) qRecords = qRecords.Where(r => riskLevels.Contains(r.RiskLevel));

        var trend = qRecords
            .GroupBy(r => r.RecordDate)
            .Select(g => new {
                Date = g.Key,
                HighRisk = g.Count(r => r.RiskLevel == RiskLevels.High),
                MediumRisk = g.Count(r => r.RiskLevel == RiskLevels.Medium),
                ErrorCount = g.Sum(r => r.ErrorCount)
            })
            .ToList()
            .Select(x => new TrendAggregate(x.Date, x.HighRisk, x.MediumRisk, x.ErrorCount))
            .ToList();

        Log.Debug("[SQL] IssueAggregate.AggregateReportTrend（{From:yyyy-MM-dd}~{To:yyyy-MM-dd}）→ {Count} 天、{Ms}ms", f, t, trend.Count, sw.ElapsedMilliseconds);
        _performance?.Record("issues:AggregateReportTrend", sw.ElapsedMilliseconds);

        return trend;
    }

    public List<PrtgRuleHitAggregate> AggregatePrtgRuleHits(IssueExclusion exclusion, DateTime from, DateTime to, IReadOnlyCollection<long>? hostIds)
    {
        if (hostIds != null && hostIds.Count == 0) return new List<PrtgRuleHitAggregate>();

        var sw = Stopwatch.StartNew();
        var f = from.Date;
        var t = to.Date;
        exclusion = exclusion.ForRange(f, t);
        var aliasIndex = AliasIndex();
        var sourceKeyReady = _sourceKeyReady();

        using var ctx = _contextFactory();

        // SQL 端過濾來源與日期範圍（不得先撈全表）
        var q = IssueExclusionSql.Apply(ctx.TopIssues.AsNoTracking(), exclusion, sourceKeyReady)
            // 不用 ToUpper：寫入端固定是 PrtgFindingMapper.PrtgLogName，而 UPPER
            // 會讓 SQL Server 端的索引無法 seek
            .Where(x => x.RecordDate >= f && x.RecordDate <= t && x.LogName == PrtgFindingMapper.PrtgLogName);

        if (hostIds != null)
        {
            // 呼叫端傳的是存活主機 id，展開回別名 id 再於 SQL 端篩（同 Aggregate）
            var expandedHostIds = ExpandToAliasIds(aliasIndex, hostIds);
            q = q.Where(x => expandedHostIds.Contains(x.HostId));
        }

        var rows = q
            .Select(x => new
            {
                x.RecordDate,
                x.HostId,
                x.EventKey
            })
            .ToList();

        var result = rows
            .GroupBy(x => new
            {
                RuleCode = ExtractPrtgRuleCode(x.EventKey),
                Date = x.RecordDate
            })
            .Select(g => new PrtgRuleHitAggregate(
                g.Key.RuleCode,
                g.Key.Date,
                g.Count(),
                g.Select(x => Surviving(aliasIndex, x.HostId)).Distinct().Count()
            ))
            .ToList();

        Log.Debug("[SQL] IssueAggregate.AggregatePrtgRuleHits（{From:yyyy-MM-dd}~{To:yyyy-MM-dd}）→ {Count} 筆、{Ms}ms",
            f, t, result.Count, sw.ElapsedMilliseconds);
        _performance?.Record("issues:AggregatePrtgRuleHits", sw.ElapsedMilliseconds);

        return result;
    }

    /// <summary>Complete calibration projection that rejects before materializing more than the admitted source rows.</summary>
    public List<PrtgRuleHitAggregate> AggregatePrtgRuleHitsBounded(IssueExclusion exclusion, DateTime from, DateTime to,
        IReadOnlyCollection<long>? hostIds, int maximumSourceRows,
        LogForesight.Core.Service.PrtgCalibrationCaptureBudget budget)
    {
        if (maximumSourceRows is < 1 or > 200_000) throw new ArgumentOutOfRangeException(nameof(maximumSourceRows));
        ArgumentNullException.ThrowIfNull(budget);
        if (hostIds is { Count: 0 }) return [];
        var f = from.Date;
        var t = to.Date;
        exclusion = exclusion.ForRange(f, t);
        var sourceKeyReady = _sourceKeyReady();
        using var ctx = _contextFactory();
        HostAliasIndex? aliasIndexForFilter = null;
        var query = IssueExclusionSql.Apply(ctx.TopIssues.AsNoTracking(), exclusion, sourceKeyReady)
            .Where(x => x.RecordDate >= f && x.RecordDate <= t && x.LogName == PrtgFindingMapper.PrtgLogName);
        if (hostIds != null)
        {
            aliasIndexForFilter = AliasIndex(budget);
            var expandedHostIds = ExpandToAliasIds(aliasIndexForFilter, hostIds);
            query = query.Where(x => expandedHostIds.Contains(x.HostId));
        }

        var sourceRowCount = query.LongCount();
        if (sourceRowCount > maximumSourceRows)
            throw new LogForesight.Core.Service.CalibrationCapacityException(
                $"校準 PRTG 歷史命中來源超過 {maximumSourceRows} 列上限，完整統計已拒絕且未抽樣。");
        if (query.Any(x => (x.EventKey + "x").Length - 1 > 255))
            throw new LogForesight.Core.Service.CalibrationCapacityException(
                "校準 PRTG 歷史命中包含超過 255 字元的 EventKey；完整統計已拒絕，未截斷鍵值。");

        // Upper-bound each projected string plus row, grouping key/bucket and host-set overhead
        // before EF materializes source objects. EventKey has just been checked against 255 chars.
        using var sourceGraphReservation = budget.ReserveTransient(sourceRowCount * 2048L,
            "bounded PRTG rule-hit source and grouping graph");
        var aliasIndex = aliasIndexForFilter ?? AliasIndex(budget);
        var rows = query.Select(x => new
            {
                x.RecordDate,
                x.HostId,
                EventKeyLength = (x.EventKey + "x").Length - 1,
                EventKey = x.EventKey.Substring(0,
                    (x.EventKey + "x").Length - 1 > 256 ? 256 : (x.EventKey + "x").Length - 1)
            })
            .Take(maximumSourceRows + 1).ToList();
        if (rows.Count > maximumSourceRows || rows.Count != sourceRowCount)
            throw new LogForesight.Core.Service.CalibrationCapacityException(
                "校準 PRTG 歷史命中在預檢與讀取間變更，完整統計已拒絕且未抽樣。");
        if (rows.Any(x => x.EventKeyLength > 255 || x.EventKey.Length > 255))
            throw new LogForesight.Core.Service.CalibrationCapacityException(
                "校準 PRTG 歷史命中包含超過 255 字元的 EventKey；完整統計已拒絕，未截斷鍵值。");
        return rows.GroupBy(x => new { RuleCode = ExtractPrtgRuleCode(x.EventKey), x.RecordDate })
            .Select(group => new PrtgRuleHitAggregate(group.Key.RuleCode, group.Key.RecordDate, group.Count(),
                group.Select(row => Surviving(aliasIndex, row.HostId)).Distinct().Count()))
            .ToList();
    }

    /// <summary>EventKey 清單每批上限：SQL Server 單一語句參數上限 2100，留足餘裕。</summary>
    internal const int PrtgHitDateBatchSize = 500;

    /// <summary>跨日命中日期的單批查詢：SQL 端過濾來源、鍵與日期並取相異組合，不得撈整表回記憶體再篩。
    /// 抽成 builder 讓兩個後端的翻譯各有測試守住（SQL Server 的 IN 展開與日期比較）。</summary>
    internal static IQueryable<PrtgHitDateRow> BuildPrtgHitDatesQuery(
        IQueryable<TopIssueRow> topIssues, IReadOnlyCollection<string> eventKeys, DateTime fromInclusive, DateTime toExclusive) =>
        topIssues
            .Where(x => x.LogName == PrtgFindingMapper.PrtgLogName
                        && x.RecordDate >= fromInclusive && x.RecordDate < toExclusive
                        && eventKeys.Contains(x.EventKey))
            .Select(x => new PrtgHitDateRow(x.EventKey, x.RecordDate))
            .Distinct();

    public Dictionary<string, HashSet<DateTime>> GetPrtgFindingHitDates(
        IssueExclusion exclusion, IReadOnlyCollection<string> eventKeys, DateTime fromInclusive, DateTime toExclusive)
    {
        var result = new Dictionary<string, HashSet<DateTime>>(StringComparer.Ordinal);
        var keys = eventKeys.Where(k => !string.IsNullOrEmpty(k)).Distinct(StringComparer.Ordinal).ToList();
        if (keys.Count == 0 || fromInclusive >= toExclusive) return result;

        var sw = Stopwatch.StartNew();
        var f = fromInclusive.Date;
        var t = toExclusive.Date;
        exclusion = exclusion.ForRange(f, t);
        var sourceKeyReady = _sourceKeyReady();

        using var ctx = _contextFactory();
        foreach (var batch in keys.Chunk(PrtgHitDateBatchSize))
        {
            var rows = BuildPrtgHitDatesQuery(IssueExclusionSql.Apply(ctx.TopIssues.AsNoTracking(), exclusion, sourceKeyReady), batch, f, t).ToList();

            foreach (var row in rows)
            {
                if (!result.TryGetValue(row.EventKey, out var dates))
                {
                    dates = new HashSet<DateTime>();
                    result[row.EventKey] = dates;
                }
                dates.Add(row.RecordDate.Date);
            }
        }

        Log.Debug("[SQL] IssueAggregate.GetPrtgFindingHitDates（{From:yyyy-MM-dd}~{To:yyyy-MM-dd}，鍵 {Keys} 個）→ {Count} 鍵、{Ms}ms",
            f, t, keys.Count, result.Count, sw.ElapsedMilliseconds);
        _performance?.Record("issues:GetPrtgFindingHitDates", sw.ElapsedMilliseconds);

        return result;
    }

    private static string ExtractPrtgRuleCode(string? eventKey)
    {
        if (string.IsNullOrEmpty(eventKey)) return "其他";
        var parts = eventKey.Split(':');
        if (parts.Length >= 3 && string.Equals(parts[0], "prtg", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(parts[1]))
        {
            return parts[1];
        }
        return "其他";
    }

    public List<CategoryAggregate> AggregateByCategory(
        IssueExclusion exclusion, DateTime from, DateTime to, IReadOnlyCollection<long>? hostIds, IReadOnlySet<IssueSeverity>? allowedSeverities,
        IReadOnlySet<string>? riskLevels = null)
    {
        if (hostIds != null && hostIds.Count == 0) return new List<CategoryAggregate>();

        var sw = Stopwatch.StartNew();
        var f = from.Date;
        var t = to.Date;
        exclusion = exclusion.ForRange(f, t);
        var aliasIndex = AliasIndex();
        var sourceKeyReady = _sourceKeyReady();

        using var ctx = _contextFactory();

        var q = IssueExclusionSql.Apply(ctx.TopIssues.AsNoTracking(), exclusion, sourceKeyReady).Where(x => x.RecordDate >= f && x.RecordDate <= t);

        HashSet<long>? expandedHostIds = null;
        if (hostIds != null)
        {
            expandedHostIds = ExpandToAliasIds(aliasIndex, hostIds);
            q = q.Where(x => expandedHostIds.Contains(x.HostId));
        }

        q = ApplyRiskLevels(ctx, q, f, t, riskLevels);

        // 可見嚴重度**逐列**套用（與 Aggregate 同一層級）：先篩列再取 Max，兩邊對同一個問題
        // 才會得到同一個最高嚴重度；先取 Max 再篩整筆會讓「同時有 High 與 Low 列、只勾低」的
        // 問題在列表看得到、卡片卻算不到
        var visibleRanks = allowedSeverities == null ? null : LegacySeverityRank.ExpandVisibleRanks(allowedSeverities);
        if (visibleRanks != null) q = q.Where(x => visibleRanks.Contains(x.SeverityRank));

        // 風險資訊層級（去重前）：SQL 端 GROUP BY 拿到每個 (類別,主機,問題) 組合在期間內的
        // 最高嚴重度／是否曾重大／累計次數與事件數——組數受限於相異風險資訊數，不是原始列數
        var riskItems = GroupCategoryRiskItems(q, sourceKeyReady);

        // 一個問題只歸一個類別：同一個 (Source, EventId) 的列可能帶不同 category（規則調整過、
        // 或部分主機日未命中規則而落 Other）。卡片這邊若照原始列的類別各算一次，同一個問題
        // 會被兩張卡都算進去，點進去卻只出現在其中一張——卡片數字與下鑽筆數就差在這裡。
        //
        // 收斂方式必須與 Aggregate（依問題視角）**完全相同**：取該簽章最近一天的類別。
        // 兩邊用不同的收斂規則，等於卡片與下鑽各講一套。
        var canonicalCategory = LatestCategories(ctx, exclusion, f, t, expandedHostIds, visibleRanks, riskLevels, sourceKeyReady);

        var result = riskItems
            .Select(x => new
            {
                Category = canonicalCategory.TryGetValue(
                    (SourceKeyOf(x.SourceKey, x.SourceName, sourceKeyReady), x.EventId), out var cat)
                    ? cat
                    : x.Category,
                x.HostId,
                SourceKey = SourceKeyOf(x.SourceKey, x.SourceName, sourceKeyReady),
                x.SourceName,
                x.EventId,
                x.MaxSeverityRank,
                x.AnyElevates,
                x.Occurrences,
                x.EventTotal
            })
            // host_id 解析成存活主機再去重合併：合併前後的兩個 id 代表同一筆風險資訊，
            // 語意與 SurvivingHostStats 一致
            .GroupBy(x => new { x.Category, SurvivingHostId = Surviving(aliasIndex, x.HostId), x.SourceKey, x.SourceName, x.EventId })
            .Select(g => new
            {
                g.Key.Category,
                g.Key.SurvivingHostId,
                g.Key.SourceKey,
                g.Key.SourceName,
                g.Key.EventId,
                // 舊資料相容（LegacySeverityRank）：與 Aggregate 同一條規則，否則這張卡跟
                // 依問題視角／重點問題卡對同一筆資料的嚴重度用詞會對不上
                MaxSeverityRank = LegacySeverityRank.Normalize(g.Max(x => x.MaxSeverityRank)),
                Elevates = g.Any(x => x.AnyElevates == 1 || LegacySeverityRank.ForcesElevate(x.MaxSeverityRank)),
                Occurrences = g.Sum(x => x.Occurrences),
                EventTotal = g.Sum(x => x.EventTotal)
            })
            .GroupBy(item => item.Category)
            .Select(g =>
            {
                // 問題類型＝相異 (Source, EventId)；每個類型取跨主機跨日的最高嚴重度分桶
                var typeMaxRank = g
                    .GroupBy(x => (Source: x.SourceKey, x.EventId))
                    .Select(t => t.Max(x => x.MaxSeverityRank))
                    .ToList();
                return new CategoryAggregate
                {
                Category = g.Key,
                IssueTypeCount = typeMaxRank.Count,
                HighTypeCount = typeMaxRank.Count(r => r == (int)IssueSeverity.High),
                MediumTypeCount = typeMaxRank.Count(r => r == (int)IssueSeverity.Medium),
                LowTypeCount = typeMaxRank.Count(r => r == (int)IssueSeverity.Low),
                RiskItemCount = g.Count(),
                CumulativeCount = g.Sum(x => x.Occurrences),
                AffectedHosts = g.Select(x => x.SurvivingHostId).Distinct().Count(),
                TotalEvents = g.Sum(x => x.EventTotal),
                HighCount = g.Count(x => x.MaxSeverityRank == (int)IssueSeverity.High),
                MediumCount = g.Count(x => x.MaxSeverityRank == (int)IssueSeverity.Medium),
                LowCount = g.Count(x => x.MaxSeverityRank == (int)IssueSeverity.Low),
                ElevatesCount = g.Count(x => x.Elevates)
                };
            })
            .ToList();

        Log.Debug("[SQL] IssueAggregate.AggregateByCategory（{From:yyyy-MM-dd}~{To:yyyy-MM-dd}）→ {Count} 個類別、{Ms}ms",
            f, t, result.Count, sw.ElapsedMilliseconds);
        _performance?.Record("issues:AggregateByCategory", sw.ElapsedMilliseconds);

        return result;
    }

    /// <summary>
    /// 靜音排除的作用範圍：高／中／低風險主機數、關聯主機數、主機數來自 <c>lf_daily_records</c> 的日層級欄位，
    /// **不重算**；排除只作用在問題列相關的部分——類別／EventId／Source／嚴重度篩選的 exists 子查詢
    /// （<see cref="ApplyIssueExistsFilters"/>，靜音列撐不起「這天有符合的問題」）與風險類型清單（issuesQuery）。
    /// </summary>
    public List<DateRiskAggregate> AggregateByDate(
        IssueExclusion exclusion, DateTime from, DateTime to, IReadOnlyCollection<long>? hostIds,
        IReadOnlySet<string>? riskLevels = null, IReadOnlySet<IssueCategory>? categories = null,
        int? eventId = null, string? source = null, IssueSeverity? minSeverity = null,
        IReadOnlySet<IssueSeverity>? visibleSeverities = null)
    {
        if (hostIds != null && hostIds.Count == 0) return new List<DateRiskAggregate>();

        var sw = Stopwatch.StartNew();
        var f = from.Date;
        var t = to.Date;
        exclusion = exclusion.ForRange(f, t);
        var snapshot = AliasSnapshot();
        var aliasIndex = snapshot.Index;
        var visibleRanks = visibleSeverities == null ? null : LegacySeverityRank.ExpandVisibleRanks(visibleSeverities);
        var sourceKeyReady = _sourceKeyReady();

        using var ctx = _contextFactory();

        var recordsQuery = ctx.DailyRecords.AsNoTracking().Where(r => r.RecordDate >= f && r.RecordDate <= t);
        var issuesQuery = IssueExclusionSql.Apply(ctx.TopIssues.AsNoTracking(), exclusion, sourceKeyReady).Where(x => x.RecordDate >= f && x.RecordDate <= t);

        HashSet<long>? expanded = null;
        if (hostIds != null)
        {
            expanded = ExpandToAliasIds(aliasIndex, hostIds);
            recordsQuery = recordsQuery.Where(r => expanded.Contains(r.HostId));
            issuesQuery = issuesQuery.Where(x => expanded.Contains(x.HostId));
        }
        if (riskLevels != null) recordsQuery = recordsQuery.Where(r => riskLevels.Contains(r.RiskLevel));
        recordsQuery = ApplyIssueExistsFilters(ctx, exclusion, recordsQuery, categories, eventId, source, minSeverity, sourceKeyReady);

        // SiteHidden 模式：只影響風險類型 chips（issuesQuery），不動 recordsQuery——
        // 同 RecordRepository.ApplySeverityVisibility 只砍 TopIssues、不排除整筆紀錄／不動
        // RiskLevel 的既有原則，高/中/低風險日分桶因此不受這個設定影響
        if (visibleRanks != null) issuesQuery = issuesQuery.Where(x => visibleRanks.Contains(x.SeverityRank));

        // 範圍內沒有被合併的主機、而且同一識別同一天沒有兩列：每個主機日只有一列，
        // 「依（存活主機, 日期）去重取較高風險」不會改變任何結果，每日計數與風險類型清單直接在查詢端分組，
        // 讀回的列數是天數（與類別數），不隨主機數成長；否則走原本的路徑（要在記憶體把合併前後的識別併起來）
        if (NoMergedHostsInScope(snapshot, hostIds) && !HasDuplicateHostDay(recordsQuery))
        {
            // 風險類型清單的母體要跟著日風險篩選收斂：允許的紀錄＝已套用全部篩選的日紀錄（子查詢，不物化成集合）
            if (riskLevels != null)
            {
                var allowedRecordIds = recordsQuery.Select(r => r.RecordId);
                issuesQuery = issuesQuery.Where(x => allowedRecordIds.Contains(x.RecordId));
            }

            var dayCategories = CategoriesByDate(issuesQuery);
            var serverResult = BuildDayRiskCountsQuery(recordsQuery)
                .ToList()
                .OrderBy(x => x.Date)
                .Select(x => new DateRiskAggregate
                {
                    Date = x.Date,
                    HighRiskHosts = x.High,
                    MediumRiskHosts = x.Medium,
                    LowRiskHosts = x.Low,
                    CorrelationHosts = x.Correlation,
                    HostCount = x.Total,
                    Categories = dayCategories.TryGetValue(x.Date, out var serverCats) ? serverCats : Array.Empty<string>()
                })
                .ToList();

            Log.Debug("[SQL] IssueAggregate.AggregateByDate（{From:yyyy-MM-dd}~{To:yyyy-MM-dd}，查詢端）→ {Count} 天、{Ms}ms",
                f, t, serverResult.Count, sw.ElapsedMilliseconds);
            _performance?.Record("issues:AggregateByDate", sw.ElapsedMilliseconds);
            return serverResult;
        }

        // 輕量列（不含 ContentJson／Headline），量級＝期間天數 × 可見主機數，不是整份 blob
        var rows = recordsQuery
            .Select(r => new { r.RecordId, r.HostId, r.RecordDate, r.RiskLevel, r.HasCorrelation })
            .ToList()
            // host_id 解析成存活主機再依 (存活主機,日期) 去重——合併前後的兩個 id 若剛好
            // 同一天都有紀錄（理論上不會發生），較高風險等級的那筆勝出，不重複計數同一台主機
            .GroupBy(x => (SurvivingHostId: Surviving(aliasIndex, x.HostId), x.RecordDate))
            .Select(g => g.OrderByDescending(x => RiskLevels.Rank(x.RiskLevel)).First())
            .ToList();

        // 風險類型清單的母體要跟著日風險篩選收斂——篩「只看高」時，中/低風險日被砍掉的問題
        // 不該還出現在風險類型 chips 裡
        if (riskLevels != null)
        {
            var allowedRecordIds = rows.Select(x => x.RecordId).ToHashSet();
            issuesQuery = issuesQuery.Where(x => allowedRecordIds.Contains(x.RecordId));
        }

        var categoriesByDate = CategoriesByDate(issuesQuery);

        var result = rows
            .GroupBy(x => x.RecordDate)
            .Select(g => new DateRiskAggregate
            {
                Date = g.Key,
                HighRiskHosts = g.Count(x => x.RiskLevel == RiskLevels.High),
                MediumRiskHosts = g.Count(x => x.RiskLevel == RiskLevels.Medium),
                LowRiskHosts = g.Count(x => x.RiskLevel == RiskLevels.Low),
                CorrelationHosts = g.Count(x => x.HasCorrelation),
                HostCount = g.Count(),
                Categories = categoriesByDate.TryGetValue(g.Key, out var cats) ? cats : Array.Empty<string>()
            })
            .ToList();

        Log.Debug("[SQL] IssueAggregate.AggregateByDate（{From:yyyy-MM-dd}~{To:yyyy-MM-dd}）→ {Count} 天、{Ms}ms",
            f, t, result.Count, sw.ElapsedMilliseconds);
        _performance?.Record("issues:AggregateByDate", sw.ElapsedMilliseconds);

        return result;
    }

    /// <summary>沒有 AI 摘要的紀錄所需的問題子列（只取顯示名稱與排序用到的欄位）</summary>
    internal sealed record NoSummaryIssueRow(
        long RecordId, string LogName, string SourceName, int EventId, string EventKey,
        int SeverityRank, bool ElevatesDayRisk, int EventCount, string? KnownIssue, DateTime RecordDate);

    /// <summary>沒有 AI 摘要的紀錄（<paramref name="recordIds"/>）的問題子列：單一批次查詢（<c>WHERE record_id IN (…)</c>）</summary>
    internal static IQueryable<NoSummaryIssueRow> NoSummaryIssueRows(LfDbContext ctx, IReadOnlyCollection<long> recordIds) =>
        ctx.TopIssues.AsNoTracking()
            .Where(x => recordIds.Contains(x.RecordId))
            .Select(x => new NoSummaryIssueRow(x.RecordId, x.LogName, x.SourceName, x.EventId, x.EventKey,
                x.SeverityRank, x.ElevatesDayRisk, x.EventCount, x.KnownIssue, x.RecordDate));

    /// <summary>
    /// 沒有 AI 摘要的紀錄（<paramref name="recordIds"/>）→ 排標題用的問題素材；一次批次查詢。
    /// 全站隱藏的嚴重度不參與（<paramref name="visibleRanks"/>，null＝全部可見），與清單讀到的問題一致；
    /// 靜音的問題（<paramref name="exclusion"/>）視同已抑制。
    /// </summary>
    private static Dictionary<long, List<NoAiSummary.Candidate>> NoSummaryCandidates(
        LfDbContext ctx, IReadOnlyCollection<long> recordIds, IReadOnlyCollection<int>? visibleRanks, IssueExclusion exclusion)
    {
        if (recordIds.Count == 0) return new Dictionary<long, List<NoAiSummary.Candidate>>();
        return NoSummaryIssueRows(ctx, recordIds)
            .ToList()
            .Where(x => visibleRanks == null || visibleRanks.Contains(x.SeverityRank))
            .GroupBy(x => x.RecordId)
            .ToDictionary(
                g => g.Key,
                g => g.Select(x => new NoAiSummary.Candidate(
                    NoAiSummary.NameOf(x.LogName, x.SourceName, x.EventId, x.EventKey), LegacySeverityRank.Normalize(x.SeverityRank),
                    x.ElevatesDayRisk || LegacySeverityRank.ForcesElevate(x.SeverityRank), x.EventCount, x.KnownIssue,
                    Suppressed: exclusion.IsMuted(x.SourceName, x.EventId, x.RecordDate))).ToList());
    }

    /// <summary>
    /// 靜音排除的作用範圍同 <see cref="AggregateByDate"/>：風險日數、關聯日數、最新一天的風險等級與標題
    /// 來自 <c>lf_daily_records</c>，不重算；排除只作用在問題篩選的 exists 子查詢與類別清單。
    /// </summary>
    public List<HostRiskAggregate> AggregateByHost(
        IssueExclusion exclusion, DateTime from, DateTime to, IReadOnlyCollection<long>? hostIds,
        IReadOnlySet<string>? riskLevels = null, IReadOnlySet<IssueCategory>? categories = null,
        int? eventId = null, string? source = null, IssueSeverity? minSeverity = null,
        IReadOnlySet<IssueSeverity>? visibleSeverities = null)
    {
        if (hostIds != null && hostIds.Count == 0) return new List<HostRiskAggregate>();

        var sw = Stopwatch.StartNew();
        var f = from.Date;
        var t = to.Date;
        exclusion = exclusion.ForRange(f, t);
        var aliasIndex = AliasIndex();
        var visibleRanks = visibleSeverities == null ? null : LegacySeverityRank.ExpandVisibleRanks(visibleSeverities);
        var sourceKeyReady = _sourceKeyReady();

        using var ctx = _contextFactory();

        var recordsQuery = ctx.DailyRecords.AsNoTracking().Where(r => r.RecordDate >= f && r.RecordDate <= t);
        var issuesQuery = IssueExclusionSql.Apply(ctx.TopIssues.AsNoTracking(), exclusion, sourceKeyReady).Where(x => x.RecordDate >= f && x.RecordDate <= t);

        HashSet<long>? expanded = null;
        if (hostIds != null)
        {
            expanded = ExpandToAliasIds(aliasIndex, hostIds);
            recordsQuery = recordsQuery.Where(r => expanded.Contains(r.HostId));
            issuesQuery = issuesQuery.Where(x => expanded.Contains(x.HostId));
        }
        if (riskLevels != null) recordsQuery = recordsQuery.Where(r => riskLevels.Contains(r.RiskLevel));
        recordsQuery = ApplyIssueExistsFilters(ctx, exclusion, recordsQuery, categories, eventId, source, minSeverity, sourceKeyReady);
        if (visibleRanks != null) issuesQuery = issuesQuery.Where(x => visibleRanks.Contains(x.SeverityRank));

        // 1. 主聚合在 SQL 端：依 HostId 分組算天數與最新日期，拉回量受限於主機數而非紀錄數
        var hostRecordsAgg = recordsQuery
            .GroupBy(r => r.HostId)
            .Select(g => new
            {
                HostId = g.Key,
                HighRiskDays = g.Count(r => r.RiskLevel == RiskLevels.High),
                MediumRiskDays = g.Count(r => r.RiskLevel == RiskLevels.Medium),
                LowRiskDays = g.Count(r => r.RiskLevel == RiskLevels.Low),
                CorrelationDays = g.Count(r => r.HasCorrelation),
                MaxDate = g.Max(r => r.RecordDate)
            })
            .ToList();

        // 2. 每台主機最新一天的風險等級與標題：以相關子查詢取 MAX(RecordDate) 那列，同樣是主機數量級
        var latestRaw = recordsQuery
            .Where(r => r.RecordDate == recordsQuery.Where(x => x.HostId == r.HostId).Max(x => x.RecordDate))
            .Select(r => new { r.RecordId, r.HostId, r.RiskLevel, r.Headline, r.AiPending, r.AiDegradedAttempts, r.AiAnalyzed, r.DetailPruned,
                r.DataIncomplete, r.SecurityLogAvailable })
            .ToList()
            .GroupBy(r => r.HostId)
            .ToDictionary(g => g.Key, g => g.First());

        // 2b. 最新一天的存檔標題要換掉的（NoAiSummary.NeedsReplacement）：標題改為當日最重的問題。
        //     只對這幾列、以一次批次查詢取問題子列，量級＝主機數，不逐列查
        var noSummaryRecordIds = latestRaw.Values
            .Where(r => NoAiSummary.NeedsReplacement(r.Headline, r.RiskLevel))
            .Select(r => r.RecordId).Distinct().ToList();
        var noSummaryCandidates = NoSummaryCandidates(ctx, noSummaryRecordIds, visibleRanks, exclusion);

        // 3. 類別：問題子列 join 篩選後的紀錄，SQL 端依 (HostId, Category) 分組，拉回主機 × 類別列
        if (riskLevels != null)
        {
            var allowedRecordIds = recordsQuery.Select(x => x.RecordId);
            issuesQuery = issuesQuery.Where(x => allowedRecordIds.Contains(x.RecordId));
        }

        var categoriesRaw = issuesQuery
            .GroupBy(x => new { x.HostId, x.Category })
            .Select(g => new
            {
                g.Key.HostId,
                g.Key.Category,
                MaxSeverityRank = g.Max(x => x.SeverityRank),
                IssueCount = g.Count()
            })
            .ToList();

        var categoriesByHost = categoriesRaw
            .GroupBy(x => new { SurvivingHostId = Surviving(aliasIndex, x.HostId), x.Category })
            .Select(g => new
            {
                g.Key.SurvivingHostId,
                g.Key.Category,
                MaxSeverityRank = LegacySeverityRank.Normalize(g.Max(x => x.MaxSeverityRank)),
                IssueCount = g.Sum(x => x.IssueCount)
            })
            .GroupBy(x => x.SurvivingHostId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<string>)g
                    .OrderByDescending(x => x.MaxSeverityRank)
                    .ThenByDescending(x => x.IssueCount)
                    .Select(x => x.Category)
                    .ToList());

        // 4. 記憶體內折併別名（Surviving）：天數相加、Latest 取日期最大的別名、Categories 依既有排序去重
        var result = hostRecordsAgg
            .GroupBy(x => Surviving(aliasIndex, x.HostId))
            .Select(g =>
            {
                var newest = g.OrderByDescending(x => x.MaxDate).First();
                latestRaw.TryGetValue(newest.HostId, out var head);
                return new HostRiskAggregate
                {
                    HostId = g.Key,
                    HighRiskDays = g.Sum(x => x.HighRiskDays),
                    MediumRiskDays = g.Sum(x => x.MediumRiskDays),
                    LowRiskDays = g.Sum(x => x.LowRiskDays),
                    CorrelationDays = g.Sum(x => x.CorrelationDays),
                    Categories = categoriesByHost.TryGetValue(g.Key, out var cats) ? cats : Array.Empty<string>(),
                    LatestDate = newest.MaxDate,
                    LatestRiskLevel = head?.RiskLevel ?? string.Empty,
                    LatestHeadline = head == null ? string.Empty : NoAiSummary.ResolveHeadline(head.Headline,
                        noSummaryCandidates.GetValueOrDefault(head.RecordId) ?? new List<NoAiSummary.Candidate>(),
                        head.DataIncomplete || head.SecurityLogAvailable == false, head.RiskLevel),
                    LatestAiPending = head?.AiPending ?? false,
                    LatestAiDegradedAttempts = head?.AiDegradedAttempts ?? 0,
                    LatestAiState = head == null ? null : HostDayAiStatus.Of(head.RiskLevel, head.AiAnalyzed, head.AiPending,
                        head.DetailPruned, head.AiDegradedAttempts, head.Headline)
                };
            })
            .ToList();

        Log.Debug("[SQL] IssueAggregate.AggregateByHost（{From:yyyy-MM-dd}~{To:yyyy-MM-dd}）→ {Count} 台主機、{Ms}ms",
            f, t, result.Count, sw.ElapsedMilliseconds);
        _performance?.Record("issues:AggregateByHost", sw.ElapsedMilliseconds);

        return result;
    }

    /// <summary>
    /// Categories／EventId／Source 窄化紀錄——語意同 <see cref="RecordQueryFilter"/> 的同名欄位
    /// （紀錄中任一問題簽章符合即命中該紀錄），與 <c>EfAnalysisRecordStore.ApplyPushableFilters</c>
    /// 的 <c>ctx.TopIssues.Any(...)</c> exists 子查詢是同一個規則的另一份實作——
    /// 這裡查的是 <see cref="DailyRecordRow"/> 不是它，兩邊資料表不同無法直接共用同一個 LINQ 運算式，
    /// 但條件邏輯逐位相同。
    /// </summary>
    private static IQueryable<DailyRecordRow> ApplyIssueExistsFilters(
        LfDbContext ctx, IssueExclusion exclusion, IQueryable<DailyRecordRow> q,
        IReadOnlySet<IssueCategory>? categories, int? eventId, string? source, IssueSeverity? minSeverity,
        bool sourceKeyReady)
    {
        // exists 子查詢只看非靜音列：「這一天有沒有符合篩選的問題」不該被靜音問題撐起來
        var topIssues = IssueExclusionSql.Apply(ctx.TopIssues, exclusion, sourceKeyReady);
        if (categories is { Count: > 0 })
        {
            var names = categories.Select(c => c.ToString()).ToList();
            q = q.Where(r => topIssues.Any(t => t.RecordId == r.RecordId && names.Contains(t.Category)));
        }
        if (eventId.HasValue)
        {
            var id = eventId.Value;
            q = q.Where(r => topIssues.Any(t => t.RecordId == r.RecordId && t.EventId == id));
        }
        if (!string.IsNullOrWhiteSpace(source))
        {
            var src = source.ToUpperInvariant();
            q = sourceKeyReady
                ? q.Where(r => topIssues.Any(t => t.RecordId == r.RecordId && t.SourceKey == src))
                : q.Where(r => topIssues.Any(t => t.RecordId == r.RecordId && t.SourceName.ToUpper() == src));
        }
        if (minSeverity.HasValue)
        {
            var rank = (int)minSeverity.Value;
            q = q.Where(r => topIssues.Any(t => t.RecordId == r.RecordId && t.SeverityRank >= rank));
        }
        return q;
    }

    /// <summary>依日期分組的風險類型清單，依「最高嚴重度、問題數」排序
    /// （<see cref="CategoryAggregator"/> 同一套規則的 SQL 端等價物）。
    /// 在查詢端依（日期, 類別）分組取最高嚴重度與問題數，讀回的列數是（日期 × 類別數），不是問題列數；
    /// 最高嚴重度先取原始等級的最大值再正規化，與逐列正規化後取最大值相同（正規化對等級單調）。</summary>
    private static Dictionary<DateTime, IReadOnlyList<string>> CategoriesByDate(IQueryable<TopIssueRow> issuesQuery)
    {
        return BuildCategoryDayQuery(issuesQuery)
            .ToList()
            .Select(g => new
            {
                g.RecordDate,
                g.Category,
                MaxSeverityRank = LegacySeverityRank.Normalize(g.MaxRank),
                IssueCount = g.Count
            })
            .GroupBy(x => x.RecordDate)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<string>)g
                    .OrderByDescending(x => x.MaxSeverityRank)
                    .ThenByDescending(x => x.IssueCount)
                    .Select(x => x.Category)
                    .ToList());
    }

    internal sealed record CategoryDayRow(DateTime RecordDate, string Category, int MaxRank, int Count);

    /// <summary>（日期, 類別）分組：最高嚴重度原始等級與問題數（兩個 provider 都翻得出來的單層 GROUP BY）。</summary>
    internal static IQueryable<CategoryDayRow> BuildCategoryDayQuery(IQueryable<TopIssueRow> issuesQuery) =>
        issuesQuery
            .GroupBy(x => new { x.RecordDate, x.Category })
            .Select(g => new CategoryDayRow(g.Key.RecordDate, g.Key.Category, g.Max(x => x.SeverityRank), g.Count()));

    internal sealed record DayRiskCountRow(DateTime Date, int High, int Medium, int Low, int Correlation, int Total);

    /// <summary>每日各風險等級計數、關聯旗標與主機日數（查詢端 COUNT 加條件）。</summary>
    internal static IQueryable<DayRiskCountRow> BuildDayRiskCountsQuery(IQueryable<DailyRecordRow> recordsQuery) =>
        recordsQuery
            .GroupBy(r => r.RecordDate)
            .Select(g => new DayRiskCountRow(
                g.Key,
                g.Count(r => r.RiskLevel == RiskLevels.High),
                g.Count(r => r.RiskLevel == RiskLevels.Medium),
                g.Count(r => r.RiskLevel == RiskLevels.Low),
                g.Count(r => r.HasCorrelation),
                g.Count()));

    /// <summary>同一識別（host_id）同一天有沒有兩列以上——有的話「依（存活主機, 日期）去重」會改變計數，不能在查詢端分組。</summary>
    internal static bool HasDuplicateHostDay(IQueryable<DailyRecordRow> recordsQuery) =>
        recordsQuery.GroupBy(r => new { r.HostId, r.RecordDate }).Any(g => g.Count() > 1);

    /// <summary>風險日計數：高／中風險日數與資料涵蓋缺口日數（查詢端 COUNT 加條件）；沒有任何列時全為 0。</summary>
    internal sealed record RiskDayCounts(int High, int Medium, int CoverageGap);

    internal static RiskDayCounts CountRiskDays(IQueryable<DailyRecordRow> records)
    {
        var row = records
            .GroupBy(_ => 1)
            .Select(g => new RiskDayCounts(
                g.Count(r => r.RiskLevel == RiskLevels.High),
                g.Count(r => r.RiskLevel == RiskLevels.Medium),
                g.Count(r => r.DataIncomplete || r.SecurityLogAvailable == false)))
            .FirstOrDefault();
        return row ?? new RiskDayCounts(0, 0, 0);
    }

    /// <summary>wanted 集合的比對鍵：就緒時與存檔鍵同為「截 255 再大寫」，未就緒沿用 source_name 大寫。</summary>
    private static string WantedKey(string source, bool sourceKeyReady) =>
        sourceKeyReady ? WorkOrderIssueKey.SourceKeyOf(source) : source.ToUpperInvariant();

    private static string SourceKeyOf(string? sourceKey, string sourceName, bool sourceKeyReady) =>
        sourceKeyReady
            ? sourceKey ?? WorkOrderIssueKey.SourceKeyOf(sourceName)
            : sourceName.ToUpperInvariant();

    private static List<IssueAggregateGroup> GroupIssueAggregates(
        IQueryable<TopIssueRow> q, bool sourceKeyReady)
    {
        if (sourceKeyReady)
        {
            return q
                .GroupBy(x => new { SourceKey = x.SourceKey!, x.EventId })
                .Select(g => new IssueAggregateGroup(
                    g.Key.SourceKey,
                    g.Min(x => x.SourceName) ?? g.Key.SourceKey,
                    g.Key.EventId,
                    g.Min(x => x.Category),
                    g.Max(x => x.SeverityRank),
                    g.Max(x => x.ElevatesDayRisk ? 1 : 0),
                    g.Select(x => x.RecordDate).Distinct().Count(),
                    g.Min(x => x.RecordDate),
                    g.Max(x => x.RecordDate),
                    g.Sum(x => (long)x.EventCount),
                    g.Count()))
                .ToList();
        }

        return q
            .GroupBy(x => new { SourceKey = x.SourceName.ToUpper(), x.EventId })
            .Select(g => new IssueAggregateGroup(
                g.Key.SourceKey,
                g.Min(x => x.SourceName) ?? g.Key.SourceKey,
                g.Key.EventId,
                g.Min(x => x.Category),
                g.Max(x => x.SeverityRank),
                g.Max(x => x.ElevatesDayRisk ? 1 : 0),
                g.Select(x => x.RecordDate).Distinct().Count(),
                g.Min(x => x.RecordDate),
                g.Max(x => x.RecordDate),
                g.Sum(x => (long)x.EventCount),
                g.Count()))
            .ToList();
    }

    private static List<MutedIssueGroup> GroupMutedIssues(
        IQueryable<TopIssueRow> q, bool sourceKeyReady)
    {
        if (sourceKeyReady)
        {
            return q
                .GroupBy(x => new { SourceKey = x.SourceKey!, x.EventId })
                .Select(g => new MutedIssueGroup(
                    g.Key.SourceKey,
                    g.Min(x => x.SourceName) ?? g.Key.SourceKey,
                    g.Key.EventId,
                    g.Min(x => x.Category),
                    g.Max(x => x.SeverityRank)))
                .ToList();
        }

        return q
            .GroupBy(x => new { SourceKey = x.SourceName.ToUpper(), x.EventId })
            .Select(g => new MutedIssueGroup(
                g.Key.SourceKey,
                g.Min(x => x.SourceName) ?? g.Key.SourceKey,
                g.Key.EventId,
                g.Min(x => x.Category),
                g.Max(x => x.SeverityRank)))
            .ToList();
    }

    private static List<ActionableIssueGroup> GroupActionableOccurrences(
        IQueryable<TopIssueRow> q, bool sourceKeyReady)
    {
        if (sourceKeyReady)
        {
            return q
                .GroupBy(x => new { x.HostId, x.LogName, SourceKey = x.SourceKey!, x.EventId, x.EntryType, x.EventKey })
                .Select(g => new ActionableIssueGroup(
                    g.Key.HostId,
                    g.Key.LogName,
                    g.Key.SourceKey,
                    g.Min(x => x.SourceName) ?? g.Key.SourceKey,
                    g.Key.EventId,
                    g.Key.EntryType,
                    g.Key.EventKey,
                    g.Max(x => x.RecordDate),
                    g.Max(x => x.SeverityRank)))
                .ToList();
        }

        return q
            .GroupBy(x => new { x.HostId, x.LogName, x.SourceName, x.EventId, x.EntryType, x.EventKey })
            .Select(g => new ActionableIssueGroup(
                g.Key.HostId,
                g.Key.LogName,
                g.Key.SourceName.ToUpper(),
                g.Key.SourceName,
                g.Key.EventId,
                g.Key.EntryType,
                g.Key.EventKey,
                g.Max(x => x.RecordDate),
                g.Max(x => x.SeverityRank)))
            .ToList();
    }

    private static List<CategoryRiskItem> GroupCategoryRiskItems(
        IQueryable<TopIssueRow> q, bool sourceKeyReady)
    {
        if (sourceKeyReady)
        {
            return q
                .GroupBy(x => new { x.Category, x.HostId, SourceKey = x.SourceKey!, x.EventId })
                .Select(g => new CategoryRiskItem(
                    g.Key.Category,
                    g.Key.HostId,
                    g.Key.SourceKey,
                    g.Min(x => x.SourceName) ?? g.Key.SourceKey,
                    g.Key.EventId,
                    g.Max(x => x.SeverityRank),
                    g.Max(x => x.ElevatesDayRisk ? 1 : 0),
                    g.Count(),
                    g.Sum(x => (long)x.EventCount)))
                .ToList();
        }

        return q
            .GroupBy(x => new { x.Category, x.HostId, x.SourceName, x.EventId })
            .Select(g => new CategoryRiskItem(
                g.Key.Category,
                g.Key.HostId,
                g.Key.SourceName.ToUpper(),
                g.Key.SourceName,
                g.Key.EventId,
                g.Max(x => x.SeverityRank),
                g.Max(x => x.ElevatesDayRisk ? 1 : 0),
                g.Count(),
                g.Sum(x => (long)x.EventCount)))
            .ToList();
    }

    /// <summary>
    /// 日風險等級母體限縮的單一出口：問題只要出現在風險等級符合的主機日就算。
    /// 主查詢（<see cref="Aggregate"/>／<see cref="AggregateByCategory"/>／
    /// <see cref="LatestOccurrences"/>）與三個輔助查詢共用同一份定義，避免「主機數對不上筆數」。
    /// null＝不限制；**空集合＝零結果**（與 hostIds 同一套授權／可見性慣例，不是「不限制」）。
    /// </summary>
    internal static IQueryable<TopIssueRow> ApplyRiskLevels(
        LfDbContext ctx, IQueryable<TopIssueRow> q, DateTime from, DateTime to, IReadOnlySet<string>? riskLevels)
    {
        if (riskLevels == null) return q;
        if (riskLevels.Count == 0) return q.Where(_ => false);
        var allowedRecordIds = ctx.DailyRecords.AsNoTracking()
            .Where(r => r.RecordDate >= from && r.RecordDate <= to && riskLevels.Contains(r.RiskLevel))
            .Select(r => r.RecordId);
        return q.Where(x => allowedRecordIds.Contains(x.RecordId));
    }

    /// <summary>主機日數＝相異 (存活主機, record_date) 組合數（同一台主機多天各算一次）</summary>
    private Dictionary<(string, int), int> SurvivingHostDayCounts(
        LfDbContext ctx, IssueExclusion exclusion, DateTime from, DateTime to, IReadOnlyCollection<long>? expandedHostIds,
        HostAliasIndex aliasIndex, IReadOnlySet<int>? visibleRanks, IReadOnlySet<string>? riskLevels,
        (string SourceUpper, int EventId)? onlyIssue, bool sourceKeyReady) =>
        SurvivingHostStats(ctx, exclusion, from, to, expandedHostIds, aliasIndex, visibleRanks, riskLevels, onlyIssue, sourceKeyReady).HostDays;

    /// <summary>
    /// 存活主機數與主機日數一次取得。
    /// 存活主機數＝相異問題底下，host_id 解析成存活主機 id 後的去重數（合併前後的兩個 id 代表同一台實體機器，只能算一台）；
    /// 主機日數＝相異 (存活主機, record_date) 組合數。兩者都由同一批 (來源鍵, 來源名, 事件, 主機, 日期) 相異列算出——
    /// 後者涵蓋前者需要的欄位，所以只拉回一次。
    /// </summary>
    private (Dictionary<(string, int), int> HostCounts, Dictionary<(string, int), int> HostDays) SurvivingHostStats(
        LfDbContext ctx, IssueExclusion exclusion, DateTime from, DateTime to, IReadOnlyCollection<long>? expandedHostIds,
        HostAliasIndex aliasIndex, IReadOnlySet<int>? visibleRanks, IReadOnlySet<string>? riskLevels,
        (string SourceUpper, int EventId)? onlyIssue, bool sourceKeyReady)
    {
        var q = IssueExclusionSql.Apply(ctx.TopIssues.AsNoTracking(), exclusion, sourceKeyReady).Where(x => x.RecordDate >= from && x.RecordDate <= to);
        if (onlyIssue != null)
        {
            var (src, id) = onlyIssue.Value;
            q = sourceKeyReady
                ? q.Where(x => x.EventId == id && x.SourceKey == src)
                : q.Where(x => x.EventId == id && x.SourceName.ToUpper() == src);
        }
        q = ApplyRiskLevels(ctx, q, from, to, riskLevels);
        if (expandedHostIds != null) q = q.Where(x => expandedHostIds.Contains(x.HostId));
        if (visibleRanks != null) q = q.Where(x => visibleRanks.Contains(x.SeverityRank));

        var perIssue = q
            .Select(x => new { x.SourceKey, x.SourceName, x.EventId, x.HostId, x.RecordDate })
            .Distinct()
            .ToList()   // host_id → 存活 id 的解析非 SQL 可翻譯，先拉回輕量投影再算
            .GroupBy(x => (SourceUpper: SourceKeyOf(x.SourceKey, x.SourceName, sourceKeyReady), x.EventId))
            .ToList();

        var hostCounts = new Dictionary<(string, int), int>(perIssue.Count);
        var hostDays = new Dictionary<(string, int), int>(perIssue.Count);
        foreach (var g in perIssue)
        {
            var days = g.Select(x => (Host: Surviving(aliasIndex, x.HostId), x.RecordDate)).Distinct().ToList();
            hostDays[g.Key] = days.Count;
            hostCounts[g.Key] = days.Select(x => x.Host).Distinct().Count();
        }
        return (hostCounts, hostDays);
    }

    /// <summary>
    /// 每個簽章「最近一天」的類別。
    ///
    /// 類別是分析當下的快照，規則變更後歷史列不會回頭改；聚合時若取字典序最小值，
    /// 只要歷史上出現過一次「Other」，整組就永久顯示為其他（規則後來已能正確分類也一樣）。
    /// 取 record_date 最大那天的分類才反映現況。
    ///
    /// 查的是去重後的 (來源, EventId, 日期, 類別) 四元組，不是原始列——筆數是簽章數×天數等級，
    /// 遠小於逐主機日的列數，與其他三趟輕量查詢同一個作法。
    /// </summary>
    private Dictionary<(string, int), string> LatestCategories(
        LfDbContext ctx, IssueExclusion exclusion, DateTime from, DateTime to, IReadOnlyCollection<long>? hostIds,
        IReadOnlySet<int>? visibleRanks, IReadOnlySet<string>? riskLevels, bool sourceKeyReady)
    {
        var q = IssueExclusionSql.Apply(ctx.TopIssues.AsNoTracking(), exclusion, sourceKeyReady).Where(x => x.RecordDate >= from && x.RecordDate <= to);
        q = ApplyRiskLevels(ctx, q, from, to, riskLevels);
        if (hostIds != null)
        {
            var ids = hostIds.ToList();
            q = q.Where(x => ids.Contains(x.HostId));
        }
        if (visibleRanks != null) q = q.Where(x => visibleRanks.Contains(x.SeverityRank));

        return q
            .Select(x => new { x.SourceKey, x.SourceName, x.EventId, x.RecordDate, x.Category })
            .Distinct()
            .ToList()
            .GroupBy(x => (SourceUpper: SourceKeyOf(x.SourceKey, x.SourceName, sourceKeyReady), x.EventId))
            .ToDictionary(g => g.Key, g => PickLatestCategory(g.Select(x => (x.RecordDate, x.Category))));
    }

    /// <summary>
    /// 一個簽章的 (日期, 類別) 集合中取最近一天的類別（<see cref="LatestCategories"/> 與
    /// <see cref="CurrentlyMutedIssues"/> 共用同一個判準）。
    /// 同一天可能有多個類別（規則在當天中途被改）：字典序當決勝條件，只為了讓結果穩定，不是語意上的選擇。
    /// </summary>
    private static string PickLatestCategory(IEnumerable<(DateTime RecordDate, string Category)> rows) =>
        rows.OrderByDescending(x => x.RecordDate)
            .ThenBy(x => x.Category, StringComparer.Ordinal)
            .Select(x => x.Category)
            .FirstOrDefault() ?? string.Empty;

    /// <summary>
    /// 每個 (Source, EventId) 底下出現過的相異完整簽章。
    /// 這是 join 處理狀態的鍵（處理狀態以 <c>IssueSignatureKey</c> 為鍵，含 LogName、EntryType 與 EventKey），
    /// 沒有它就答不出「這個問題是不是已經有結論」——§10.6 的前提。
    /// </summary>
    private Dictionary<(string, int), IReadOnlyList<string>> DistinctSignatures(
        LfDbContext ctx, IssueExclusion exclusion, DateTime from, DateTime to, IReadOnlyCollection<long>? hostIds,
        IReadOnlySet<int>? visibleRanks, IReadOnlySet<string>? riskLevels, bool sourceKeyReady)
    {
        var q = IssueExclusionSql.Apply(ctx.TopIssues.AsNoTracking(), exclusion, sourceKeyReady).Where(x => x.RecordDate >= from && x.RecordDate <= to);
        q = ApplyRiskLevels(ctx, q, from, to, riskLevels);
        if (hostIds != null)
        {
            var ids = hostIds.ToList();
            q = q.Where(x => ids.Contains(x.HostId));
        }
        if (visibleRanks != null) q = q.Where(x => visibleRanks.Contains(x.SeverityRank));

        return q
            .Select(x => new { x.SourceKey, x.SourceName, x.EventId, x.LogName, x.EntryType, x.EventKey })
            .Distinct()
            .ToList()
            .GroupBy(x => (SourceUpper: SourceKeyOf(x.SourceKey, x.SourceName, sourceKeyReady), x.EventId))
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<string>)g
                    .Select(x => IssueKeyFor(x.LogName, x.SourceName, x.EventId, x.EntryType, x.EventKey))
                    .Distinct(StringComparer.Ordinal)
                    .ToList());
    }
}
