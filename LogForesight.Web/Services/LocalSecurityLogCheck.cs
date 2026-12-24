using LogForesight.Core.Models;
using LogForesight.Core.Persistence;
using LogForesight.Core.Service;

namespace LogForesight.Web.Services;

/// <summary>站台主機在一段資料日內的 Security 記錄檔讀取狀況。</summary>
public sealed record SiteSecurityLogState(long HostId, IReadOnlySet<DateTime> UnreadableDates, DateTime? LatestRecordDate)
{
    public static readonly SiteSecurityLogState None = new(0, new HashSet<DateTime>(), null);

    public bool IsUnreadable(long hostId, DateTime date) => hostId == HostId && UnreadableDates.Contains(date.Date);

    /// <summary>最近一個有本機紀錄的資料日讀不到時回傳該日，否則 null。</summary>
    internal DateTime? LatestUnreadableDate =>
        LatestRecordDate is { } latest && UnreadableDates.Contains(latest) ? latest : null;
}

/// <summary>
/// 「站台主機讀不到 Security 記錄檔」的唯一判定，健康頁與執行總表共用；依據是既有分析紀錄的
/// <see cref="DailyAnalysisRecord.SecurityLogAvailable"/>。只在 Windows 成立：其他平台本來就沒有 Event Log，不是讀取失敗。
/// </summary>
public sealed class LocalSecurityLogCheck
{
    /// <summary>健康頁找「最近一個本機資料日」的回看天數</summary>
    internal const int LookbackDays = 30;

    private readonly IHostStore _hosts;
    private readonly IAnalysisRecordQuery _records;
    private readonly ScheduleOptionsStore _schedule;
    private readonly Func<string> _machineName;
    private readonly Func<bool> _isWindows;

    public LocalSecurityLogCheck(IHostStore hosts, IAnalysisRecordQuery records, ScheduleOptionsStore schedule,
        Func<string>? machineName = null, Func<bool>? isWindows = null)
    {
        _hosts = hosts;
        _records = records;
        _schedule = schedule;
        _machineName = machineName ?? (() => Environment.MachineName);
        _isWindows = isWindows ?? OperatingSystem.IsWindows;
    }

    /// <summary>
    /// 健康頁：最近一個本機資料日讀不到時回那一天。本機分析已關閉或站台主機已停用時回 null——管理員已經決定不分析這台。
    /// </summary>
    public DateTime? LatestUnreadable(DateTime today)
    {
        if (!_schedule.Get().LocalAnalysisEnabled || LocalHostPolicy.IsDisabled(_hosts.GetAll(), _machineName())) return null;
        return Read(today.AddDays(-LookbackDays), today).LatestUnreadableDate;
    }

    /// <summary>執行總表：這段資料日裡哪幾天讀不到。只看當天的紀錄，歷史列不隨現在的設定改變。</summary>
    public SiteSecurityLogState Read(DateTime from, DateTime to)
    {
        if (!_isWindows()) return SiteSecurityLogState.None;
        var name = _machineName();
        var host = _hosts.GetAll().FirstOrDefault(h => string.Equals(h.HostName, name, StringComparison.OrdinalIgnoreCase));
        if (host == null) return SiteSecurityLogState.None;

        // 只看本機直讀的紀錄：NetIQ 與只有 PRTG finding 的主機日沒有「本機讀不讀得到」可言
        var records = _records.QueryDayStatusLightweight(new RecordQueryFilter
            {
                From = from, To = to,
                Hosts = new List<HostKey> { new() { HostId = host.HostId, HostName = host.HostName } }
            })
            .Where(r => r.LogSource is AnalysisLogSource.Local or AnalysisLogSource.Unknown && r.SecurityLogAvailable.HasValue)
            .ToList();
        if (records.Count == 0) return SiteSecurityLogState.None;

        return new SiteSecurityLogState(host.HostId,
            records.Where(r => r.SecurityLogAvailable == false).Select(r => r.Date.Date).ToHashSet(),
            records.Max(r => r.Date.Date));
    }
}
