namespace LogForesight.Core.Service;

/// <summary>
/// 執行前提／環境設定不符（例如資料庫目錄建不起來、沒有寫入權限）：訊息是程式自寫的中文處理說明，
/// 可以原樣顯示在排程狀態卡（<see cref="RunFailureReasons.Describe"/> 只對這類專屬型別保留訊息）。
///
/// 繼承 <see cref="InvalidOperationException"/> 是刻意的：既有 <c>catch (InvalidOperationException)</c> 的呼叫端行為不變。
/// 只在啟動／建立儲存後端這類「由管理者修正設定」的路徑使用；程式錯誤與框架例外維持原型別。
/// 這個型別只會從執行與啟動路徑擲出，不經 Web API 請求處理；萬一流到 API，未登錄於
/// <c>UserFacingMessage</c> 的型別一律由 <c>ApiExceptionFilter</c> 回 500 與固定說明，不會外洩訊息。
/// </summary>
public sealed class RunConfigurationException : InvalidOperationException
{
    public RunConfigurationException(string message) : base(message)
    {
    }

    public RunConfigurationException(string message, Exception? inner) : base(message, inner)
    {
    }
}
