namespace LogForesight.Core.Models;

/// <summary>
/// Web AI 加值輸出的快取項（blob key=ai_cache）。鍵＝功能＋日期＋輸入雜湊＋系統提示雜湊，
/// 值＝AI 產出。同一份輸入不重算（同日多人瀏覽只有第一人觸發 AI 呼叫），
/// 寫入時清掉 7 天前的舊項，並以 <c>AiCacheStore.MaxEntries</c> 為上限（docs/archive/HISTORY.md §6.1）。
/// </summary>
public class AiCacheEntry
{
    public string Key { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
}
