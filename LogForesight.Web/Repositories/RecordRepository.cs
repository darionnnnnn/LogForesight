using LogForesight.Core.Models;
using LogForesight.Web.Services;

namespace LogForesight.Web.Repositories;

/// <summary>
/// 分析紀錄的查詢組合（docs/WEB-SPEC.md §4.2 Repository 層）。
///
/// 這一層存在的核心理由：**一台主機可能有多個識別**——本身，加上所有已併入它的
/// 墓碑列（人工綁定新舊主機的結果）。查詢時必須把它們一起展開，否則合併之前的歷史
/// 會從畫面上消失。這個展開如果散落在各個 Service，遲早有人忘了做。
/// 集中在這裡，並且**強制**每次查詢都套用可見範圍——呼叫端拿不到「不過濾」的入口。
///
/// 同一個理由延伸到問題嚴重度可見性（docs/archive/HISTORY.md S1）：
/// SiteHidden 模式下 TopIssues 的過濾也在這裡強制套用，所有呼叫端拿到的都是
/// 已過濾的結果，不必也不該各自重覆判斷。
///
/// 第二個全站咽喉是日風險等級顯示（docs/archive/FEEDBACK-3-PLAN.md #8）：與問題嚴重度可見性
/// 是不同的兩套層級，套用點集中在 <see cref="Query"/>／<see cref="QueryPage"/>——
/// 未勾選等級的風險日整筆從結果消失。兩個顯式豁免：<see cref="GetOne"/>（風險日詳情直連，
/// 不走 filter 路徑，本來就不受影響）與主機詳情頁時間軸（<c>applyDayRiskVisibility=false</c>——
/// 被藏的日子顯示成「無分析紀錄」灰格會說謊，時間軸必須看得到完整證據）。
/// </summary>
public interface IRecordRepository
{
    /// <summary>
    /// 依條件查詢（已套用目前登入者的可見範圍＋日風險等級顯示設定）。
    /// <paramref name="applyDayRiskVisibility"/>＝false 時略過日風險等級顯示過濾——
    /// 僅供主機詳情頁時間軸使用（見類別註解的豁免說明），其餘呼叫端一律用預設值。
    /// </summary>
    List<DailyAnalysisRecord> Query(RecordQueryFilter filter, bool applyDayRiskVisibility = true);

    /// <summary>
    /// 依條件查詢的輕量版（回饋十九輪批次E3）：語意與可見範圍套用點與 <see cref="Query"/> 完全相同
    /// （同一個單一咽喉），差別只在回傳的 <see cref="DailyAnalysisRecord"/> 不含整份 ContentJson
    /// 反序列化出的內容（見 <see cref="IAnalysisRecordQuery.QueryLightweight"/>）——供只需要
    /// 處理狀態判定/分類/風險等級這幾個欄位的呼叫端使用（明細清單頁的 Statuses/Overdue/Unassigned
    /// 篩選路徑），不是「不過濾」的入口。
    /// </summary>
    List<DailyAnalysisRecord> QueryLightweight(RecordQueryFilter filter);

    /// <summary>
    /// <see cref="QueryLightweight"/> 以相同篩選（同一套可見範圍與日風險等級顯示設定）會回傳的筆數下界；
    /// 只做一次計數、不載入紀錄內容，供候選上限檢查在整批載入前先擋下。
    /// 保證 <c>下界 ≤ QueryLightweight(filter).Count</c>；null＝無法預先判斷（呼叫端退回載入後再檢查）。
    /// 不修改傳入的 <paramref name="filter"/>。預設實作回傳 null。
    /// </summary>
    int? CountLightweightAtLeast(RecordQueryFilter filter) => null;

    /// <summary>
    /// 分頁查詢（已套用目前登入者的可見範圍）——docs/archive/HISTORY.md P1-2。
    /// 可下推的條件盡量在 SQL 端完成排序與分頁，見 <see cref="IAnalysisRecordQuery.QueryPage"/>。
    /// </summary>
    PagedResult<DailyAnalysisRecord> QueryPage(RecordQueryFilter filter, int page, int pageSize, string? sortKey = null, bool ascending = false);

    /// <summary>單筆紀錄；不在可見範圍內回 null（不區分「不存在」與「沒權限」）</summary>
    DailyAnalysisRecord? GetOne(long hostId, DateTime date);

    /// <summary>
    /// 主機 ID → 該主機的全部識別（本身＋已併入它的墓碑列，本身排在最前）。
    /// 查無主機時回空清單——空集合在查詢語意上就是「查不到任何資料」，是安全的失敗方向。
    /// </summary>
    List<HostKey> ResolveHostKeys(long hostId);

    /// <summary>主機名稱 → 主機（查無回 null）</summary>
    WebHost? ResolveHost(string hostName);
}

public class RecordRepository : IRecordRepository
{
    private readonly IAnalysisRecordQuery _records;
    private readonly IHostStore _hosts;
    private readonly IVisibilityService _visibility;
    private readonly ISystemSettingsService _settings;

    public RecordRepository(
        IAnalysisRecordQuery records, IHostStore hosts, IVisibilityService visibility, ISystemSettingsService settings)
    {
        _records = records;
        _hosts = hosts;
        _visibility = visibility;
        _settings = settings;
    }

    public List<DailyAnalysisRecord> Query(RecordQueryFilter filter, bool applyDayRiskVisibility = true)
    {
        ApplyVisibility(filter);
        if (applyDayRiskVisibility && !TryApplyDayRiskVisibility(filter)) return new List<DailyAnalysisRecord>();
        return ApplySeverityVisibility(_records.Query(filter));
    }

    public List<DailyAnalysisRecord> QueryLightweight(RecordQueryFilter filter)
    {
        ApplyVisibility(filter);
        if (!TryApplyDayRiskVisibility(filter)) return new List<DailyAnalysisRecord>();
        return ApplySeverityVisibility(_records.QueryLightweight(filter));
    }

    public int? CountLightweightAtLeast(RecordQueryFilter filter)
    {
        // 與 QueryLightweight 同一個咽喉（可見範圍＋日風險等級顯示設定），作用在副本上，不動呼叫端的 filter
        var probe = new RecordQueryFilter
        {
            Hosts = filter.Hosts, From = filter.From, To = filter.To, RiskLevels = filter.RiskLevels,
            Categories = filter.Categories, MinSeverity = filter.MinSeverity, EventId = filter.EventId, Source = filter.Source
        };
        ApplyVisibility(probe);
        if (!TryApplyDayRiskVisibility(probe)) return 0;
        return _records.CountLightweightAtLeast(probe);
    }

    public PagedResult<DailyAnalysisRecord> QueryPage(RecordQueryFilter filter, int page, int pageSize, string? sortKey = null, bool ascending = false)
    {
        ApplyVisibility(filter);
        if (!TryApplyDayRiskVisibility(filter))
        {
            return new PagedResult<DailyAnalysisRecord> { Page = page, PageSize = pageSize, Total = 0, Items = new List<DailyAnalysisRecord>() };
        }

        var paged = _records.QueryPage(filter, page, pageSize, sortKey, ascending);
        paged.Items = ApplySeverityVisibility(paged.Items);
        return paged;
    }

    /// <summary>
    /// 日風險等級顯示範圍與呼叫端要求的交集。回傳 null＝不限制（顯示範圍未設定或全勾）；
    /// **空集合＝零結果，呼叫端必須短路，不可下推**——底層對空集合的語意是「不限制」，
    /// 直接傳下去會從零筆變成全部。這是授權規則的唯一定義處，其他 Service 不得自行複製。
    /// </summary>
    public static IReadOnlySet<string>? ResolveDayRiskLevels(
        IReadOnlySet<string>? visibleDayRiskLevels, IReadOnlyCollection<string>? requested)
    {
        if (visibleDayRiskLevels == null)
            return requested == null ? null : new HashSet<string>(requested);

        return requested == null
            ? new HashSet<string>(visibleDayRiskLevels)
            : new HashSet<string>(requested.Where(visibleDayRiskLevels.Contains));
    }

    /// <summary>
    /// 可見嚴重度（SiteHidden 模式）自設定字串轉成 SQL 聚合要的列舉集合。null＝DefaultHidden 模式，
    /// 不限制。繞過 <see cref="IRecordRepository"/> 咽喉直接下聚合的 Service 都要傳這個進去，
    /// 否則 SiteHidden 模式下應該被隱藏的問題會在依問題／依主機／依日期視角重新冒出來——
    /// 這裡是唯一的轉換處，不要在各 Service 各自複製一份。
    /// </summary>
    public static IReadOnlySet<IssueSeverity>? ParseVisibleSeverities(IReadOnlySet<string>? visible)
    {
        if (visible == null) return null;
        return visible
            .Select(s => InputParsing.TryParseDefinedEnum<IssueSeverity>(s, out var severity) ? severity : (IssueSeverity?)null)
            .Where(s => s.HasValue)
            .Select(s => s!.Value)
            .ToHashSet();
    }

    /// <summary>
    /// 繞過 <see cref="IRecordRepository"/> 的呼叫端一次取得兩份可見範圍：日風險等級（母體）與可見嚴重度。
    /// 輸入是設定層的字串集合（null＝不限制）；純函式，不讀設定。
    /// <c>NothingVisible</c>＝日風險等級顯示範圍為空集合，**不走 aggregate 介面的路徑
    /// （<c>db.DailyRecords</c> 直查、<c>IRecordRepository.Query</c>）必須短路**，
    /// 不可把空集合下推（底層 RiskLevels 的空集合語意是「不限制」）；aggregate 介面對空集合
    /// 的語意是「零結果」，可不短路。
    /// </summary>
    public static (IReadOnlySet<string>? RiskLevels, IReadOnlySet<IssueSeverity>? Severities, bool NothingVisible)
        ResolveVisibility(IReadOnlySet<string>? visibleDayRiskLevels, IReadOnlySet<string>? visibleSeverities)
    {
        var riskLevels = ResolveDayRiskLevels(visibleDayRiskLevels, null);
        var severities = ParseVisibleSeverities(visibleSeverities);
        return (riskLevels, severities, riskLevels is { Count: 0 });
    }

    /// <summary>
    /// 日風險等級顯示過濾（docs/archive/FEEDBACK-3-PLAN.md #8）：與可見範圍同樣的「只能縮小不能放大」
    /// 語意——filter.RiskLevels 若已被呼叫端（或使用者篩選）設限，取交集；未設限則直接套用
    /// 顯示範圍。回傳 false 時代表交集為空，呼叫端應直接回傳空結果。
    ///
    /// **不能把空交集原樣寫回 filter.RiskLevels 交給底層處理**：EfAnalysisRecordStore／
    /// RecordFilterMatcher 對 RiskLevels 的語意是「非空集合才套用 WHERE 子句」，空集合等同
    ///「不限制」——這與 Hosts 欄位「空集合＝零結果」的慣例恰好相反，直接沿用會讓交集為空時
    /// 錯誤地回傳全部風險等級而不是零筆，因此空交集必須在這裡明確短路，不下推給底層判斷。
    /// </summary>
    private bool TryApplyDayRiskVisibility(RecordQueryFilter filter)
    {
        var visible = _settings.GetVisibleDayRiskLevels();
        if (visible == null) return true;   // 全顯示（未設定或全勾），不過濾

        var effective = ResolveDayRiskLevels(visible, filter.RiskLevels);
        if (effective != null && effective.Count == 0) return false;

        filter.RiskLevels = effective?.ToList();
        return true;
    }

    /// <summary>
    /// 問題嚴重度可見性（docs/archive/HISTORY.md S1）：SiteHidden 模式下，未勾選層級的
    /// 問題從 TopIssues 整批排除——這是全站唯一的過濾點。Dashboard／Report／RecordListQueryService／
    /// RecordDetailQueryService 的統計、下鑽、AI context（經 GetDetail／ClusterSignatures）全部繼承同一份結果，
    /// 不必（也不該）各自重覆判斷 SeverityDisplayMode——散落判斷正是先前查詢頁分組視圖／
    /// 簽章查詢漏掉這道過濾的原因。DefaultHidden 模式回 null，此處不過濾，交由前端顯示層決定。
    /// 同一個咽喉點也是舊資料嚴重度正規化的落點（見 NormalizeLegacySeverity）——正規化必須
    /// 先做，過濾條件（GetVisibleSeverities）比對的才是正規化後的層級名稱。
    /// </summary>
    private List<DailyAnalysisRecord> ApplySeverityVisibility(List<DailyAnalysisRecord> records) =>
        ApplySeverityVisibility(records, _settings.GetVisibleSeverities());

    /// <summary>
    /// 清單結果的嚴重度處理（舊資料 Critical 當 High，再拿掉全站隱藏的嚴重度）。不依賴登入者：
    /// 直接讀 <see cref="IAnalysisRecordQuery"/> 的呼叫端（<see cref="Services.DayTodoCalculator"/>）套同一份。
    /// <paramref name="visible"/> 為 null＝不隱藏任何嚴重度。
    /// </summary>
    public static List<DailyAnalysisRecord> ApplySeverityVisibility(
        List<DailyAnalysisRecord> records, IReadOnlySet<string>? visible)
    {
        foreach (var record in records) NormalizeLegacySeverity(record);

        if (visible == null) return records;

        foreach (var record in records)
        {
            record.TopIssues = record.TopIssues.Where(i => visible.Contains(i.Severity.ToString())).ToList();
        }

        return records;
    }

    private DailyAnalysisRecord ApplySeverityVisibility(DailyAnalysisRecord record)
    {
        NormalizeLegacySeverity(record);

        var visible = _settings.GetVisibleSeverities();
        if (visible != null)
        {
            var before = record.TopIssues.Count;
            record.TopIssues = record.TopIssues.Where(i => visible.Contains(i.Severity.ToString())).ToList();
            // 只有單筆讀取路徑（GetOne，即風險日詳情頁）需要這個數字——docs/archive/HISTORY.md #11
            record.HiddenIssueCount = before - record.TopIssues.Count;
        }

        return record;
    }

    /// <summary>
    /// 舊資料相容（docs/archive/HISTORY.md #1，B1 三級化）：三級化之前寫入的歷史紀錄
    /// 若還是 Severity=Critical，讀取時一律正規化為 High＋ElevatesDayRisk=true——Critical
    /// 原本唯一的實際作用就是「命中即列為高風險日」，正規化後可解釋性不變（「重大」標註沿用）。
    /// 只在讀取時於記憶體正規化，不回寫資料庫——證據層是事後不可改寫的批次判定結果。
    /// 這裡是全站唯一的正規化點，下游 CategoryAggregator／RecordQueryService／ReportService／
    /// RecordStatsBuilder 全部只消費已經過 IRecordRepository 的紀錄，因此自動繼承正規化結果。
    /// </summary>
    private static void NormalizeLegacySeverity(DailyAnalysisRecord record)
    {
        foreach (var issue in record.TopIssues)
        {
            if (issue.Severity == IssueSeverity.Critical)
            {
                issue.Severity = IssueSeverity.High;
                issue.ElevatesDayRisk = true;
            }
        }
    }

    /// <summary>
    /// 呼叫端可以再縮小範圍（例如只看某幾台），但**不可能擴大**——交集永遠不超出可見範圍。
    /// 這是第 3 層防線實際生效的地方，Query 與 QueryPage 共用同一份邏輯。
    /// </summary>
    private void ApplyVisibility(RecordQueryFilter filter)
    {
        var visible = VisibleHostKeys();
        var visibleIds = visible.Select(k => k.HostId).ToHashSet();

        filter.Hosts = filter.Hosts == null
            ? visible
            : filter.Hosts.Where(k => visibleIds.Contains(k.HostId)).ToList();

        // **刻意不做「可見範圍涵蓋全部主機時就不下推」的最佳化**
        // （docs/archive/SCALE-ISSUE-FIRST-PLAN.md 根因 A，實作時試過並撤回）：
        // 「可見主機涵蓋主機清單裡的每一台」不等於「不限制」——分析紀錄裡可能存在
        // **主機清單中已不存在**的 host_id（主機列被刪除），以及 host_id=0 的舊列
        // （那些靠 filter.Hosts 觸發記憶體端的 HostMatcher 名稱比對才篩得掉）。
        // 把條件整個拿掉會讓這兩類紀錄繞過可見範圍出現在畫面上，是授權缺口而不只是效能取捨。
        // 既有測試（Search_無篩選條件_授權範圍以外的主機不出現／GetSummary_問題排行只含可見主機）
        // 當場抓到這件事，保留這段註解免得下一輪又有人「順手最佳化」一次。
        //
        // 真正的成本在別名展開與整份 blob 讀取，那兩項已由 HostAliasIndex 與每請求快取解決；
        // IN 清單本身在 EF 8 是單一 JSON 參數（OPENJSON／json_each），不是瓶頸也不會撞參數上限。
    }

    /// <summary>
    /// 主機別名索引的**每請求**快取（根因 A／N1）。
    ///
    /// 為什麼快取在這一層而不是 store：<c>HostStore.GetAll()</c> 回傳的是可變的實體，
    /// 而全站有多處會「取出 → 改屬性 → Upsert」（SentinelAdminService／NetiqImportApplier…）。
    /// 在 store 快取實體會讓那些尚未存檔的修改被其他讀取者看到，是正確性風險。
    /// 這裡快取的是 <see cref="HostAliasIndex"/>——它只持有 <see cref="HostKey"/> 值複本，
    /// 不共用可變實體，因此沒有這個問題。
    ///
    /// <see cref="RecordRepository"/> 是 Scoped，快取生命週期＝一次請求，
    /// 與 <c>VisibilityService</c> 的每請求快取同一個理由與同一個範圍。
    /// </summary>
    private HostAliasIndex? _aliasIndex;

    private HostAliasIndex AliasIndex() => _aliasIndex ??= new HostAliasIndex(_hosts.GetAll());

    public DailyAnalysisRecord? GetOne(long hostId, DateTime date)
    {
        // 案件授與（docs/archive/FEEDBACK-10-PLAN.md §7）：被交辦問題所在的主機也要讀得到這一天，
        // 否則處理人連自己被指派的問題都打不開（EnsureVisible 放行了，資料卻查不出來）。
        // **放行的只是「讀得到這筆紀錄」**——能碰哪些問題由 GetIssueKeyRestriction 收斂，
        // 呼叫端（RecordDetailQueryService 等）負責裁剪，不在這裡做。
        if (!_visibility.GetVisibleHostIds().Contains(hostId) && !_visibility.IsCaseGrantOnly(hostId))
            return null;

        var record = _records.GetOne(ResolveHostKeys(hostId), date);
        return record == null ? null : ApplySeverityVisibility(record);
    }

    /// <summary>
    /// 走每請求索引（根因 A／N1）：舊寫法是 <c>Expand(_hosts.GetAll(), hostId)</c>，
    /// 而 <c>RecordListQueryService.BuildFilter</c> 在**迴圈裡**逐台呼叫它——
    /// 用主機群組篩 500 台就是 500 次「整份 hosts blob 讀取＋反序列化」。
    /// </summary>
    public List<HostKey> ResolveHostKeys(long hostId) => AliasIndex().Aliases(hostId);

    public WebHost? ResolveHost(string hostName) => _hosts.FindByName(hostName);

    /// <summary>
    /// 可見範圍的全部識別：可見主機本身，加上已併入它們的墓碑列。
    ///
    /// **墓碑列因此隨目標主機一起可見**，即使墓碑自己不在任何授權群組裡——這是刻意的：
    /// 併入代表管理員已確認「這兩列是同一台實體機器」，看得到這台機器的人就該看得到
    /// 它改名/重建之前的完整歷史，否則合併等於把歷史藏起來。
    /// </summary>
    private List<HostKey> VisibleHostKeys()
    {
        if (_visibleHostKeys != null) return _visibleHostKeys;

        var visibleIds = _visibility.GetVisibleHostIds();
        var index = AliasIndex();

        // 走索引展開（根因 A／N1）：舊寫法對**每一台**可見主機呼叫一次 Expand，
        // 而 Expand 內部又掃一次全部主機——6000 台＝3600 萬次比對，每次查詢重算一遍。
        // 建索引是 O(N)，展開是 O(可見主機數)。
        _visibleHostKeys = visibleIds
            .SelectMany(index.Aliases)
            .DistinctBy(k => k.HostId)
            .ToList();

        return _visibleHostKeys;
    }

    /// <summary>可見鍵集合的每請求快取——同一次請求內可能被查詢＋計數＋明細各呼叫一次</summary>
    private List<HostKey>? _visibleHostKeys;
}
