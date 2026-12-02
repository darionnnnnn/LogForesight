using LogForesight.Core.Persistence;

namespace LogForesight.Core.Service;

/// <summary>
/// 執行失敗原因的顯示規則（排程狀態卡、執行紀錄的 Fatal 行）：全站只有這一處判定。
/// 程式自擲、訊息是自寫中文的專屬例外保留原訊息；其餘（框架、HttpClient、EF、IO……）只給固定說明與型別名，
/// 原文（可能含路徑、位址、英文內部細節）只進執行紀錄輸出的例外文字與記錄檔。
/// </summary>
public static class RunFailureReasons
{
    /// <summary>擲出 <see cref="OutOfMemoryException"/> 時寫進失敗原因的固定句</summary>
    public const string MemoryLimit = "記憶體上限：.NET 記憶體不足（多半是 .NET 堆已達硬上限 System.GC.HeapHardLimitPercent），本趟中止";

    /// <summary>逾時（HttpClient 逾時屬 OCE 但 ct 未取消）的固定說明；不帶例外原文</summary>
    public const string ExternalTimeout = "呼叫外部服務逾時，詳細內容見執行紀錄輸出。";

    /// <summary>例外本身或其內層（含 <see cref="AggregateException"/> 的任一內層）是否為記憶體不足</summary>
    public static bool IsOutOfMemory(Exception? ex)
    {
        for (var depth = 0; ex != null && depth < 16; depth++, ex = ex.InnerException)
        {
            if (ex is OutOfMemoryException) return true;
            if (ex is AggregateException agg && agg.InnerExceptions.Any(IsOutOfMemory)) return true;
        }
        return false;
    }

    /// <summary>
    /// 此例外的訊息是否為程式自寫、可原樣顯示的中文（專屬例外型別，不靠 InvalidOperationException 這類共用型別判定）。
    /// <see cref="SentinelClientException"/> 不在內：它的訊息會嵌入內層 HttpClient 例外的英文原文，也有英文訊息。
    /// <see cref="PrtgClientException"/> 的訊息可留，與 <see cref="LogForesight.PrtgFailureText.ForStatus"/> 同一個判斷。
    /// </summary>
    public static bool HasAuthoredMessage(Exception ex)
        => ex is RunConfigurationException or PrtgClientException
            or WorkOrderRuleException or CryptoKeyUnavailableException
            && !string.IsNullOrWhiteSpace(ex.Message);

    /// <summary>固定說明加例外型別名，並指出原文去處</summary>
    public static string Generic(Exception ex)
        => $"執行發生非預期的錯誤（{ex.GetType().Name}），詳細內容見執行紀錄輸出。";

    /// <summary>
    /// 失敗原因：記憶體不足回 <see cref="MemoryLimit"/>，自寫中文訊息的專屬型別回原訊息，
    /// <see cref="OperationCanceledException"/> 回逾時說明（使用者停止由各呼叫端先行處理，走到這裡的是 HttpClient 逾時），其餘回固定說明
    /// </summary>
    public static string Describe(Exception ex)
        => IsOutOfMemory(ex) ? MemoryLimit
            : HasAuthoredMessage(ex) ? ex.Message
            : ex is OperationCanceledException ? ExternalTimeout
            : Generic(ex);

    /// <summary>逾時的失敗原因：固定說明，不帶例外原文</summary>
    public static string DescribeTimeout() => ExternalTimeout;

    /// <summary>NetIQ 分析失敗的原因：保留「NetIQ 分析失敗」語意，後面接 <see cref="Describe"/></summary>
    public static string DescribeNetiq(Exception ex) => $"NetIQ 分析失敗：{Describe(ex)}";
}
