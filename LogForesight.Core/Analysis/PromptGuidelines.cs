using LogForesight.Core.Models;

namespace LogForesight.Core.Analysis;

/// <summary>
/// AI 判讀敘述的共用規範：語言，加上判讀用詞。對事件或資料做判讀的提示一律引用 <see cref="Narrative"/>，避免各寫一份逐漸漂移；
/// 規則草稿、處理說明草稿、問操作不做判讀，不套用。
/// 語言規範把台灣資訊業慣用詞與 Windows／NetIQ 官方詞彙講明：只寫「全程使用繁體中文」，模型仍會漏出簡體字與中國大陸用語
/// （内存/硬盘/网络/默认…）。
/// </summary>
public static class PromptGuidelines
{
    /// <summary>語言與用詞規範；只經 <see cref="Narrative"/> 使用。</summary>
    private const string Language =
        "全程使用台灣繁體中文，採用台灣資訊業界慣用術語（記憶體、硬碟、網路、檔案、伺服器、" +
        "預設、設定、登入、資料、程式、服務、佇列、快取、磁碟、封包、連線），" +
        "絕不使用簡體字或中國大陸用語（例如：内存/硬盘/网络/文件/默认/登录/数据/程序/队列/缓存/磁盘/该/导致/系统 等）；" +
        "Windows 與 NetIQ 的專有名詞沿用官方繁體譯名或保留英文原文" +
        "（如：事件檢視器、事件識別碼、應用程式、系統記錄檔、安全性記錄檔、工作排程器、Sentinel、Agent、Collector）。";

    /// <summary>判讀用詞：只管怎麼說，不改任何欄位與字數要求。</summary>
    private const string Judgement =
        "用詞平實，不用比喻，不誇大也不淡化。資料沒有寫明已成功、已入侵或已失效時，不得說成已經發生；" +
        "資料裡已有系統判定（關聯訊號、重大標記）時，照原來的強度轉述。";

    /// <summary>敘述規範（語言＋判讀用詞），接在各 system prompt 的內容要求之後、輸出格式要求之前。</summary>
    public const string Narrative = Language + Judgement;

    /// <summary>
    /// 語言規範的尾端強化版（docs/archive/HISTORY.md S7）：接在 user prompt 最後一句之後，
    /// 不是 system prompt。小模型對長 context／多輪攤平後的 prompt，對 system prompt 尾端規範的
    /// 遵循度會下降，仍可能漏出簡體字；模型對 prompt **最尾端**的指令遵循度最高，
    /// 所以在 user prompt 末尾重申一次，作為 <see cref="Language"/> 的第二道防線，不是取代它。
    /// 等級用字也放在這裡而不是 <see cref="Judgement"/>：只管互動入口，夜間主分析與體檢的系統提示詞不跟著變。
    /// </summary>
    public const string LanguageReminder =
        "（請全程以台灣繁體中文與台灣資訊業界慣用術語回答，不要使用簡體字或中國大陸用語。嚴重度與風險等級一律寫高、中、低。）";

    /// <summary>
    /// 主機種類的稱呼，給 prompt 句首（「以下是 X 在 … 的事件日誌摘要」）與系統提示角色用。
    /// Linux 主機的資料是 syslog，叫成 Windows Server 會讓模型用錯平台脈絡解讀；
    /// <paramref name="hostOs"/> 為 linux（不分大小寫）回「Linux 主機」，其餘（windows、null）維持「Windows Server」，與舊行為一致。
    /// </summary>
    public static string HostKindText(string? hostOs) =>
        string.Equals(hostOs, WebHost.OsLinux, StringComparison.OrdinalIgnoreCase) ? "Linux 主機" : "Windows Server";
}
