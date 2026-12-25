using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Runtime.Versioning;
using LogForesight.Core.Models;
using NLog;

namespace LogForesight.Core.Service;

// EventLogEntryData 已移至 LogForesight.Core 的 Models/EventLogEntryData.cs（Analysis 層依賴它）。

/// <summary>單一來源（System/Application/Security）單次掃描的結果，含資料完整性中繼資料</summary>
public class EventLogScanResult
{
    public List<EventLogEntryData> Entries { get; init; } = new();

    /// <summary>
    /// false = 該來源保留的歷史不足以涵蓋整個請求區間（較舊的事件已被系統覆蓋）。
    /// 回補多天時若某天落在「未涵蓋」的範圍內，該日的統計會偏低甚至掛零——這不是真的沒事件，
    /// 是資料不完整，不該被當成正常的一天納入趨勢基準計算。
    /// </summary>
    public bool Complete { get; init; } = true;

    /// <summary>讀取失敗（如執行站台的帳號不在「Event Log Readers」群組、存取被拒）時 true，Entries 為空清單。偵測盲區。</summary>
    public bool ReadFailed { get; init; }

    /// <summary>
    /// 本平台不支援讀取 Windows Event Log（非 Windows）時 true；此時 <see cref="ReadFailed"/> 亦為 true、Entries 為空。
    /// 與一般讀取失敗分開：這是平台限制，不是權限或故障，呼叫端據此只輸出一行說明、不計警告。
    /// </summary>
    public bool PlatformUnsupported { get; init; }

    /// <summary>
    /// 頻道在本機不存在（未安裝對應角色，如無 Defender 或未啟用 RDP）時 true。
    /// 與 <see cref="ReadFailed"/> 刻意分開：不存在屬預期、該偵測不適用，不算故障、不觸發 DataIncomplete。
    /// </summary>
    public bool ChannelMissing { get; init; }

    /// <summary>該來源目前實際保留、可回溯到的最早事件時間；無法判斷（讀取失敗或空日誌）時為 null</summary>
    public DateTime? EarliestAvailable { get; init; }
}

/// <summary>多來源平行掃描的彙總結果，保留每個來源各自的完整性中繼資料供回補流程判斷 DataIncomplete</summary>
public class MultiSourceScanResult
{
    public List<EventLogEntryData> Entries { get; init; } = new();
    public Dictionary<string, EventLogScanResult> BySource { get; init; } = new();

    /// <summary>任一來源因平台不支援（非 Windows）而未讀取。</summary>
    public bool PlatformUnsupported => BySource.Values.Any(r => r.PlatformUnsupported);

    /// <summary>Security 來源本次是否可讀（null = 未包含在本次掃描的來源清單中）</summary>
    public bool? SecurityAvailable => BySource.TryGetValue("Security", out var r) ? !r.ReadFailed : null;

    /// <summary>本次成功讀取的頻道名稱（既非讀取失敗、也非頻道不存在）。</summary>
    public List<string> ChannelsRead =>
        BySource.Where(kv => !kv.Value.ReadFailed && !kv.Value.ChannelMissing).Select(kv => kv.Key).ToList();

    /// <summary>本次存取被拒的頻道（存在但權限不足）——偵測盲區。</summary>
    public List<string> ChannelsDenied =>
        BySource.Where(kv => kv.Value.ReadFailed).Select(kv => kv.Key).ToList();

    /// <summary>本次在主機上不存在的頻道（未安裝對應角色）——該偵測不適用。</summary>
    public List<string> ChannelsMissing =>
        BySource.Where(kv => kv.Value.ChannelMissing).Select(kv => kv.Key).ToList();

    /// <summary>
    /// 判斷指定日期是否落在任一來源「歷史不足以涵蓋」的範圍內——用於標記 DailyAnalysisRecord.DataIncomplete，
    /// 避免趨勢基準把資料不完整的一天當成正常的一天計入平均。
    /// </summary>
    public bool IsDateIncomplete(DateTime date)
    {
        foreach (var result in BySource.Values)
        {
            if (!result.Complete && result.EarliestAvailable != null && date.Date <= result.EarliestAvailable.Value.Date)
            {
                return true;
            }
        }
        return false;
    }
}

public class EventLogService
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    /// <summary>
    /// 讀取記錄檔失敗的警告範本（NLog 範本，保留 {LogName} 佔位）。權限被拒（Security 記錄檔常見）時直接告訴管理者處理方式。
    /// </summary>
    internal static string ReadFailureTemplate(Exception ex) =>
        ex is System.Security.SecurityException or UnauthorizedAccessException
            ? "讀取 {LogName} 記錄檔被拒：執行站台的帳號需加入本機「Event Log Readers」群組，加入後重新啟動站台服務（IIS 為應用程式集區）"
            : "讀取 {LogName} Event Log 失敗";

    /// <summary>非 Windows 平台讀取 Event Log 時回報的固定原因字串。</summary>
    public const string UnsupportedPlatformReason = "此平台不支援 Windows Event Log 讀取";

    private readonly Func<bool> _isWindows;

    /// <param name="isWindows">平台判定；預設 <see cref="OperatingSystem.IsWindows"/>，可注入以便在 Windows 上測非 Windows 分支。</param>
    public EventLogService(Func<bool>? isWindows = null)
    {
        _isWindows = isWindows ?? OperatingSystem.IsWindows;
    }

    /// <summary>預設分析的日誌來源。Security 需要執行站台的帳號在「Event Log Readers」群組，讀不到時會略過並提示</summary>
    public static readonly string[] DefaultLogNames = { "System", "Application", "Security" };

    /// <summary>
    /// 先用 classic <see cref="EventLog"/> API 讀取的傳統日誌。
    /// System／Application 必須維持 classic：<c>Source</c> 是註冊的短來源名（如 "DCOM"、"Wlclntfy"），而
    /// <see cref="EventRecord.ProviderName"/> 是完整 manifest 名（"Microsoft-Windows-DistributedCOM"），
    /// 改用 EventLogReader 會讓聚合鍵 (LogName, Source, EventId, EntryType) 全面漂移、舊歷史趨勢比對斷裂。
    /// Security 的來源名稱、編號與類型在兩套 API 相同，先用 classic 只因為取訊息快得多；
    /// 被登錄權限擋下時改用 EventLogReader（見 <see cref="ShouldRetryWithReader"/>）。
    /// 新式 Operational 頻道（Defender/RDP）classic API 讀不到，只能用 EventLogReader。
    /// </summary>
    private static readonly HashSet<string> ClassicApiLogs =
        new(StringComparer.OrdinalIgnoreCase) { "System", "Application", "Security" };

    /// <summary>
    /// Security 以傳統 API 讀取被登錄權限擋下時，改用 <see cref="EventLogReader"/> 再讀一次。傳統 API 開檔前要讀
    /// HKLM\SYSTEM\CurrentControlSet\Services\EventLog\Security，那個機碼預設只有系統管理員讀得到；
    /// EventLogReader 只看頻道權限，「Event Log Readers」群組就夠。Security 的來源名稱、編號與類型在兩套 API 相同，
    /// 識別鍵不會漂移；System／Application 不同，所以只限 Security。
    /// </summary>
    internal static bool ShouldRetryWithReader(string logName, Exception ex) =>
        ex is System.Security.SecurityException && logName.Equals(ChannelCatalog.SecurityChannel, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 與 <see cref="GetEventLogsRange"/> 相同的掃描邏輯，額外回傳資料完整性中繼資料
    /// （是否涵蓋完整區間、目前實際可回溯到的最早事件時間）。
    ///
    /// 依頻道分流讀取 API（見 <see cref="ClassicApiLogs"/> 的說明）：傳統三個日誌走 classic
    /// <see cref="EventLog"/>（維持既有識別鍵、不斷舊歷史趨勢），Defender/RDP 等 Operational 頻道
    /// 走 <see cref="EventLogReader"/>（classic API 讀不到的新式頻道）；Security 被登錄權限擋下時也改走它。
    /// </summary>
    /// <param name="keep">可選的事件過濾：通過 <see cref="ShouldInclude"/> 的事件建成物件後再問一次，
    /// 回 false 的不進結果清單（暫時物件立即可回收）。供只需要一小部分事件的補掃避免整天事件常駐記憶體；
    /// null＝全留，其餘行為（不完整判定、頻道狀態）不變。</param>
    /// <param name="ct">取消權杖：進入時與逐筆迴圈檢查，取消時擲 <see cref="OperationCanceledException"/>
    /// （不當成讀取失敗吞掉，也不回「讀取失敗」的假結果）。</param>
    public EventLogScanResult ScanRange(DateTime startDate, DateTime endDateExclusive, string logName,
        int[]? securityExtraEventIds = null, Func<EventLogEntryData, bool>? keep = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        // 注入的委派分析器看不懂，故同時以 OperatingSystem.IsWindows() 讓 CA1416 通過。
        if (!_isWindows() || !OperatingSystem.IsWindows())
        {
            // 不寫 Warn：平台限制不是故障，不該計入本趟警告數；由呼叫端整趟只輸出一行說明。
            return new EventLogScanResult { Entries = new(), Complete = false, ReadFailed = true, PlatformUnsupported = true };
        }

        return ScanRangeWindows(startDate, endDateExclusive, logName, securityExtraEventIds, keep, ct);
    }

    [SupportedOSPlatform("windows")]
    private EventLogScanResult ScanRangeWindows(DateTime startDate, DateTime endDateExclusive, string logName,
        int[]? securityExtraEventIds, Func<EventLogEntryData, bool>? keep, CancellationToken ct)
        => ClassicApiLogs.Contains(logName)
            ? ScanRangeClassic(startDate, endDateExclusive, logName, securityExtraEventIds, keep, ct)
            : ScanRangeModern(startDate, endDateExclusive, logName, securityExtraEventIds, keep, ct);

    /// <summary>
    /// 新式 Operational 頻道（Defender/RDP）的 EventLogReader 掃描，以及 Security 被登錄權限擋下時的備援。
    /// <c>Source</c> 用 <see cref="EventRecord.ProviderName"/>（完整 manifest 名）：新式頻道沒有遷移前的歷史，
    /// Security 的來源名稱兩套 API 相同，都不影響舊資料。
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal EventLogScanResult ScanRangeModern(DateTime startDate, DateTime endDateExclusive, string logName,
        int[]? securityExtraEventIds = null, Func<EventLogEntryData, bool>? keep = null, CancellationToken ct = default)
    {
        var logs = new List<EventLogEntryData>();
        var policy = ChannelCatalog.Resolve(logName);
        // Security 及其他稽核型頻道以 Keywords 判斷成功/失敗稽核（見 EventRecordMapper）。
        bool isAuditChannel = policy.Kind == ChannelInclusionKind.SecurityAudit;

        try
        {
            Log.Debug("開始掃描 {LogName}（EventLogReader）：{Start:yyyy-MM-dd} ~ {End:yyyy-MM-dd}", logName, startDate, endDateExclusive);

            // 時鐘被回撥（時間同步、手動調整）時事件可能輕微亂序，多掃 1 小時緩衝才停，避免漏抓。
            var scanFloor = startDate.AddHours(-1);

            // XPath 伺服器端時間過濾（SystemTime 為 UTC）——只取回區間內的事件，不必載入整個日誌。
            // 保留 scanFloor 緩衝於查詢範圍，再於客戶端以本地時間做精確過濾（與 classic 的判斷語意一致）。
            // 格式用 "o"（round-trip）：文化不變，不像自訂格式字串的 ':'/'-' 會被替換成當前文化的分隔符號。
            string xpath = "*[System[TimeCreated[@SystemTime>='" +
                           $"{scanFloor.ToUniversalTime():o}' and @SystemTime<'" +
                           $"{endDateExclusive.ToUniversalTime():o}']]]";
            var query = new EventLogQuery(logName, PathType.LogName, xpath) { ReverseDirection = true };

            using (var reader = new EventLogReader(query))
            {
                for (EventRecord? record = reader.ReadEvent(); record != null; record = reader.ReadEvent())
                {
                    ct.ThrowIfCancellationRequested();
                    using (record)
                    {
                        if (record.TimeCreated is not { } time || time < startDate || time >= endDateExclusive)
                        {
                            continue;
                        }

                        var entryType = EventRecordMapper.MapEntryType(record.Level, record.Keywords, isAuditChannel);
                        if (!ShouldInclude(policy, entryType, record.ProviderName ?? string.Empty, record.Id, securityExtraEventIds))
                        {
                            continue;
                        }

                        var mapped = EventRecordMapper.Map(record, logName, isAuditChannel);
                        if (mapped != null && (keep == null || keep(mapped)))
                        {
                            logs.Add(mapped);
                        }
                    }
                }
            }

            // 該來源目前實際保留、可回溯到的最早事件時間。若它仍晚於 scanFloor，代表保留的歷史
            // 不足以涵蓋整個請求區間——不是「這段期間真的沒事件」，是「較舊的事件已被系統覆蓋掉了」。
            // （classic 版用「倒序掃到 index 0 仍未低於 scanFloor」判斷，等價於 earliest > scanFloor。）
            DateTime? earliestAvailable = ReadEarliestTime(logName);
            bool complete = !(earliestAvailable != null && earliestAvailable > scanFloor);
            if (!complete)
            {
                Log.Warn("{LogName} 保留歷史不足，最早可回溯到 {Earliest:yyyy-MM-dd HH:mm}，請求區間起點為 {Start:yyyy-MM-dd}",
                    logName, earliestAvailable, startDate);
            }

            // 只記筆數，不記事件內容——完整訊息本來就會存進歷史/報告，這裡的 log 只是流程追蹤
            Log.Info("{LogName} 掃描完成：{Count} 筆事件{Filtered}（{Start:yyyy-MM-dd}~{End:yyyy-MM-dd}），Complete={Complete}",
                logName, logs.Count, keep == null ? "" : "（已依條件過濾）", startDate, endDateExclusive, complete);

            return new EventLogScanResult { Entries = logs, Complete = complete, EarliestAvailable = earliestAvailable };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 使用者取消不是讀取故障：往上傳，由呼叫端標為已停止
            throw;
        }
        catch (EventLogNotFoundException ex)
        {
            // 頻道在本機不存在（未安裝 Defender、未啟用 RDP 角色等）——屬預期，不是故障、不觸發 DataIncomplete。
            // 只記 Log（不印 console），由呼叫端彙總印出「頻道不存在」清單，避免平行掃描時多行交錯。
            Log.Info(ex, "{LogName} 頻道不存在（主機未安裝對應角色）", logName);
            return new EventLogScanResult { Entries = logs, Complete = true, ChannelMissing = true };
        }
        catch (Exception ex)
        {
            // 其他例外（含權限不足 UnauthorizedAccessException）：存在但讀不到，屬偵測盲區。
            Log.Warn(ex, ReadFailureTemplate(ex), logName);
            return new EventLogScanResult { Entries = logs, Complete = false, ReadFailed = true };
        }
    }

    /// <summary>
    /// 取該日誌目前實際保留、可回溯到的最早事件時間（正向讀第一筆即最舊一筆，惰性讀取只讀一筆）。
    /// 空日誌回傳 null。
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static DateTime? ReadEarliestTime(string logName)
    {
        var query = new EventLogQuery(logName, PathType.LogName) { ReverseDirection = false };
        using var reader = new EventLogReader(query);
        using EventRecord? first = reader.ReadEvent();
        return first?.TimeCreated;
    }

    /// <summary>
    /// 傳統三個日誌（System/Application/Security）的 classic <see cref="EventLog"/> 掃描——
    /// 與遷移前完全相同，維持既有識別鍵（尤其 <c>Source</c> 為註冊短來源名），不斷舊 history.txt 趨勢。
    /// 見 <see cref="ClassicApiLogs"/> 的說明。
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal EventLogScanResult ScanRangeClassic(DateTime startDate, DateTime endDateExclusive, string logName,
        int[]? securityExtraEventIds = null, Func<EventLogEntryData, bool>? keep = null, CancellationToken ct = default)
    {
        var logs = new List<EventLogEntryData>();
        var policy = ChannelCatalog.Resolve(logName);

        try
        {
            Log.Debug("開始掃描 {LogName}（classic EventLog）：{Start:yyyy-MM-dd} ~ {End:yyyy-MM-dd}", logName, startDate, endDateExclusive);
            using var eventLog = new EventLog(logName);

            // Entries 大致依時間排序（index 0 = 最舊、Count-1 = 最新），倒序遍歷、早於區間起點即停止，
            // 避免掃整個日誌。時鐘被回撥時事件可能輕微亂序，多掃 1 小時緩衝才停，避免漏抓
            var scanFloor = startDate.AddHours(-1);
            int totalEntries = eventLog.Entries.Count;
            int i = totalEntries - 1;

            for (; i >= 0; i--)
            {
                ct.ThrowIfCancellationRequested();
                var entry = eventLog.Entries[i];

                if (entry.TimeGenerated < scanFloor)
                {
                    break;
                }

                if (entry.TimeGenerated < startDate || entry.TimeGenerated >= endDateExclusive)
                {
                    continue;
                }

                int eventId = (int)(entry.InstanceId & 0xFFFF);
                var entryType = EventRecordMapper.FromClassic(entry.EntryType);

                if (!ShouldInclude(policy, entryType, entry.Source ?? string.Empty, eventId, securityExtraEventIds))
                {
                    continue;
                }

                var built = new EventLogEntryData
                {
                    TimeGenerated = entry.TimeGenerated,
                    EntryType = entryType,
                    LogName = logName,
                    Source = entry.Source,
                    Message = entry.Message,
                    InstanceId = entry.InstanceId,
                    EventId = eventId,
                    SourceEvidence = new SourceEvidence
                    {
                        SourceKind = SourceEvidenceKind.LocalClassicEventLog,
                        ResourceScope = SourceResourceScope.Host,
                        ExactResourceKey = $"host:{Environment.MachineName.ToUpperInvariant()}",
                        ExactHostKey = $"host:{Environment.MachineName.ToUpperInvariant()}",
                        EventTimeUtc = new DateTimeOffset(DateTime.SpecifyKind(entry.TimeGenerated, DateTimeKind.Local).ToUniversalTime()),
                        SourceReference = $"classic-eventlog:{Environment.MachineName}:{logName}:{entry.Index}",
                        SourceReferenceQuality = SourceReferenceQuality.ExactNative,
                        ProjectionFingerprint = SourceEvidence.Fingerprint(Environment.MachineName, logName,
                            entry.Index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            entry.TimeGenerated.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                            entry.Source, entry.Message)
                    }
                };
                if (keep == null || keep(built))
                {
                    logs.Add(built);
                }
            }

            bool complete = true;
            DateTime? earliestAvailable = totalEntries > 0 ? eventLog.Entries[0].TimeGenerated : null;
            if (i < 0 && totalEntries > 0 && earliestAvailable > scanFloor)
            {
                complete = false;
                Log.Warn("{LogName} 保留歷史不足，最早可回溯到 {Earliest:yyyy-MM-dd HH:mm}，請求區間起點為 {Start:yyyy-MM-dd}",
                    logName, earliestAvailable, startDate);
            }

            Log.Info("{LogName} 掃描完成：{Count} 筆事件{Filtered}（{Start:yyyy-MM-dd}~{End:yyyy-MM-dd}），Complete={Complete}",
                logName, logs.Count, keep == null ? "" : "（已依條件過濾）", startDate, endDateExclusive, complete);

            return new EventLogScanResult { Entries = logs, Complete = complete, EarliestAvailable = earliestAvailable };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 使用者取消不是讀取故障：往上傳，由呼叫端標為已停止
            throw;
        }
        catch (Exception ex) when (ShouldRetryWithReader(logName, ex))
        {
            Log.Info("{LogName} 以傳統 API 讀取被拒，改用 EventLogReader 讀取", logName);
            return ScanRangeModern(startDate, endDateExclusive, logName, securityExtraEventIds, keep, ct);
        }
        catch (Exception ex)
        {
            Log.Warn(ex, ReadFailureTemplate(ex), logName);
            return new EventLogScanResult { Entries = logs, Complete = false, ReadFailed = true };
        }
    }

    /// <summary>
    /// 與 <see cref="GetEventLogsRangeFromAllAsync"/> 相同的平行掃描，額外回傳每個來源的完整性中繼資料，
    /// 供回補流程判斷哪些日期的統計不完整（DataIncomplete）、Security 是否可讀（SecurityLogAvailable）。
    /// </summary>
    public async Task<MultiSourceScanResult> ScanRangeFromAllAsync(
        DateTime startDate, DateTime endDateExclusive, string[]? logNames = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var names = logNames ?? DefaultLogNames;
        var tasks = names.Select(name => Task.Run(() => (name, result: ScanRange(startDate, endDateExclusive, name, ct: ct)), ct));
        var results = await Task.WhenAll(tasks);

        return new MultiSourceScanResult
        {
            Entries = results.SelectMany(r => r.result.Entries).OrderBy(l => l.TimeGenerated).ToList(),
            BySource = results.ToDictionary(r => r.name, r => r.result)
        };
    }

    /// <summary>
    /// 本機回補的預設掃描區塊天數。回補區間可長達 InitialHistoryDays（120 天），
    /// 一次全載會讓一台吵雜主機的事件塞爆記憶體；切塊掃描讓同時間只有一塊的事件在記憶體裡。
    /// <para>取捨：classic <see cref="EventLog"/> 是由新到舊倒序遍歷、早於區間起點才停，
    /// 所以掃較舊的區塊時要先跳過所有較新的項目——區塊切得越細，重複遍歷的次數越多
    /// （只讀時間戳、不物化訊息，但仍有成本）。14 天是「記憶體上界」與「遍歷次數」的折衷：
    /// 120 天首跑分 9 塊，峰值降到約整段的十四分之一。</para>
    /// </summary>
    public const int DefaultScanChunkDays = 14;

    /// <summary>
    /// 將指定日期區間 [startDate, endDateExclusive) 依區塊天數切分成連續區塊清單，由舊到新排序。
    /// 最後一個區塊長度可不足 chunkSizeDays 天。若區間無效（startDate >= endDateExclusive）則回傳空清單。
    /// </summary>
    public static List<(DateTime Start, DateTime EndExclusive)> SplitDateRange(
        DateTime startDate, DateTime endDateExclusive, int chunkSizeDays = DefaultScanChunkDays)
    {
        if (chunkSizeDays <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(chunkSizeDays), "區塊天數必須大於 0。");
        }

        var chunks = new List<(DateTime Start, DateTime EndExclusive)>();
        var current = startDate;

        while (current < endDateExclusive)
        {
            var next = current.AddDays(chunkSizeDays);
            if (next > endDateExclusive)
            {
                next = endDateExclusive;
            }

            chunks.Add((current, next));
            current = next;
        }

        return chunks;
    }

    internal static bool ShouldInclude(ChannelPolicy policy, LogEntryType type, string source, int eventId, int[]? securityExtraEventIds)
    {
        // Critical 等級事件 EntryType 為 0（LogEntryType 列舉沒有 Critical 值，見 EventRecordMapper），
        // 這類事件最嚴重，所有頻道一律收，絕不能被過濾掉
        if (type is LogEntryType.Error or LogEntryType.Warning || (int)type == 0)
        {
            return true;
        }

        // 明列清單（提供者＋事件編號）：資訊等級也收，清單外的資訊等級事件不受影響
        if (policy.IsInformationalAllowed(source, eventId))
        {
            return true;
        }

        switch (policy.Kind)
        {
            case ChannelInclusionKind.SecurityAudit:
                if (type == LogEntryType.FailureAudit)
                {
                    return true;
                }
                if (type == LogEntryType.SuccessAudit)
                {
                    return KnownIssueCatalog.SecurityAuditWatchlist.Contains(eventId)
                           || (securityExtraEventIds != null && securityExtraEventIds.Contains(eventId));
                }
                return false;

            case ChannelInclusionKind.OperationalWatchlist:
                // Defender/RDP 的關鍵訊號多是 Information 等級（防護關閉、RDP 登入），靠 watchlist 精挑，
                // 避免把整個頻道的正常運作紀錄都吸進來（securityExtraEventIds 保留給條件式撈取的擴充路徑）。
                return KnownIssueCatalog.IsWatched(policy.ProviderProbe, eventId)
                       || (securityExtraEventIds != null && securityExtraEventIds.Contains(eventId));

            default: // ErrorWarningOnly：Information 一律不收（System/Application 既有行為）
                return false;
        }
    }
}
