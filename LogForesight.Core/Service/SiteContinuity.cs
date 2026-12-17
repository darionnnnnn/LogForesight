namespace LogForesight;

/// <summary>站台連續性紀錄的一筆事件：停機時段或執行環境變更。</summary>
public sealed class SiteContinuityEvent
{
    public const string KindDowntime = "downtime";
    public const string KindEnvironment = "environment";

    public string Kind { get; set; } = KindDowntime;

    /// <summary>停機：最後一次心跳；環境變更：與 <see cref="Through"/> 相同（變更被發現的時刻）。</summary>
    public DateTime From { get; set; }

    /// <summary>停機：恢復後第一次心跳；環境變更：變更被發現的時刻。</summary>
    public DateTime Through { get; set; }

    /// <summary>環境變更的說明（例如「時區 A → B」）；停機為 null。主機名稱來自作業系統，已截斷。</summary>
    public string? Detail { get; set; }
}

/// <summary>blob <c>site_continuity</c> 的內容：最後心跳與近 30 天的事件。</summary>
public sealed class SiteContinuityState
{
    public DateTime? LastHeartbeatAt { get; set; }
    public string? MachineName { get; set; }
    public string? TimeZoneId { get; set; }
    public List<SiteContinuityEvent> Events { get; set; } = new();
}

/// <summary>
/// 站台連續性的唯一判定（純函式，docs/WEB-SPEC.md 健康頁「站台連續性」）：每次寫心跳前比對上次心跳，
/// 間隔超過 <see cref="DowntimeThreshold"/> 記一筆停機（行程重啟與主機睡眠都由這一條涵蓋）；
/// 主機名稱或時區識別碼改變記一筆環境變更（比對識別碼而不是位移）。間隔以 UTC 計算，日光節約時間切換不誤判停機。
/// </summary>
public static class SiteContinuity
{
    public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan DowntimeThreshold = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);
    public const int MaxEvents = 200;

    /// <summary>近 24 小時停機合計達這個分鐘數列入健康整體狀態。</summary>
    public const int AlertMinutes = 30;
    public static readonly TimeSpan AlertWindow = TimeSpan.FromHours(24);

    internal const int MaxDetailLength = 200;

    /// <summary>
    /// 寫入一次心跳：就地更新 <paramref name="state"/>，回傳本次新增的事件（呼叫端據以寫警告）。
    /// 沒有上次心跳（第一次啟用）不記任何事件。時鐘倒退（now 早於上次心跳）不記停機。
    /// </summary>
    public static List<SiteContinuityEvent> Beat(SiteContinuityState state, DateTime now, string machineName, string timeZoneId)
    {
        var added = new List<SiteContinuityEvent>();
        if (state.LastHeartbeatAt is { } last)
        {
            var gap = Elapsed(last, now);
            var machineChanged = state.MachineName != null &&
                                 !string.Equals(state.MachineName, machineName, StringComparison.OrdinalIgnoreCase);
            // 換主機（資料庫搬到另一台）：兩台之間的空白是搬移空窗，不是這個站台停機——併進環境變更的說明，不記停機
            if (machineChanged)
                added.Add(Environment(now, $"主機名稱 {state.MachineName} → {machineName}" +
                                           (gap > DowntimeThreshold ? $"（前一台最後心跳 {last:yyyy-MM-dd HH:mm}）" : "")));
            else if (gap > DowntimeThreshold)
                added.Add(new SiteContinuityEvent { Kind = SiteContinuityEvent.KindDowntime, From = last, Through = now });
            if (state.TimeZoneId != null && !SameTimeZone(state.TimeZoneId, timeZoneId))
                added.Add(Environment(now, $"時區 {state.TimeZoneId} → {timeZoneId}"));
        }

        // 兩個行程重疊回收時各自寫心跳：只往前推，不讓較舊的那個把時間拉回去
        if (state.LastHeartbeatAt is not { } previous || Elapsed(previous, now) > TimeSpan.Zero) state.LastHeartbeatAt = now;
        state.MachineName = machineName;
        state.TimeZoneId = timeZoneId;
        state.Events.AddRange(added);
        Prune(state, now);
        return added;
    }

    /// <summary>丟掉超過 30 天的事件，再保留最新的 200 筆。</summary>
    public static void Prune(SiteContinuityState state, DateTime now)
    {
        state.Events.RemoveAll(e => e.Through < now - Retention);
        state.Events.Sort((a, b) => a.Through.CompareTo(b.Through));
        if (state.Events.Count > MaxEvents) state.Events.RemoveRange(0, state.Events.Count - MaxEvents);
    }

    /// <summary>停機時段與 [now - window, now] 重疊的分鐘數合計（無條件捨去）。</summary>
    public static int DowntimeMinutes(IEnumerable<SiteContinuityEvent> events, DateTime now, TimeSpan window)
    {
        var start = now - window;
        var total = TimeSpan.Zero;
        foreach (var e in events)
        {
            if (e.Kind != SiteContinuityEvent.KindDowntime) continue;
            var from = e.From > start ? e.From : start;
            var through = e.Through < now ? e.Through : now;
            if (through > from) total += Elapsed(from, through);
        }
        return (int)total.TotalMinutes;
    }

    /// <summary>健康整體狀態的原因文字：停了多久、PRTG 資料會自動補齊、非預期時檢查常駐設定。</summary>
    public static string AlertText(int minutes) =>
        $"站台近 24 小時停止執行合計 {minutes} 分鐘。停機期間的 PRTG 狀態與數值會在之後的取數自動補齊。" +
        "若不是預期的停機，請檢查 IIS 應用程式集區的常駐設定（啟動模式 AlwaysRunning、閒置逾時 0）與主機的睡眠設定。";

    /// <summary>同一個時區的 Windows 識別碼與 IANA 識別碼（Taipei Standard Time／Asia/Taipei）視為相同：資料庫在不同作業系統間搬移不誤報。</summary>
    internal static bool SameTimeZone(string a, string b) =>
        string.Equals(a, b, StringComparison.Ordinal) || string.Equals(ToIana(a), ToIana(b), StringComparison.Ordinal);

    private static string ToIana(string id) => TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana) ? iana : id;

    /// <summary>一筆事件的長度（分鐘，無條件捨去）；畫面、匯出與記錄檔共用。</summary>
    public static int Minutes(SiteContinuityEvent e) => (int)Elapsed(e.From, e.Through).TotalMinutes;

    /// <summary>兩個本機時刻的實際間隔：換成 UTC 再相減，日光節約時間的跳時與倒退不會被算成停機或吞掉停機。</summary>
    internal static TimeSpan Elapsed(DateTime from, DateTime through) => through.ToUniversalTime() - from.ToUniversalTime();

    private static SiteContinuityEvent Environment(DateTime now, string detail) => new()
    {
        Kind = SiteContinuityEvent.KindEnvironment, From = now, Through = now,
        Detail = TextTruncation.SafeCut(detail, MaxDetailLength)
    };
}
