using LogForesight.Core.Persistence.Sql;

namespace LogForesight.Core.Persistence;

/// <summary>
/// 站台連續性紀錄（blob key <see cref="BlobKey"/>）。只由 Web 的心跳服務寫入（每 5 分鐘一次，讀改寫在 blob 交易內，
/// 兩個行程重疊回收時同時寫也不互相覆蓋）；健康頁、診斷匯出與校準匯出唯讀。
/// 事件筆數上限 <see cref="SiteContinuity.MaxEvents"/>、保留 <see cref="SiteContinuity.Retention"/>。
/// </summary>
public class SiteContinuityStore : JsonBlobSingleton<SiteContinuityState>
{
    public const string BlobKey = "site_continuity";

    public SiteContinuityStore(EfJsonBlobStore blob) : base(blob) { }

    public SiteContinuityState GetState() => Get();

    /// <summary>事件清單在 JSON 裡是 null 時補成空清單：心跳與健康頁都直接列舉它。</summary>
    protected override void OnDeserialized(SiteContinuityState value) => value.Events ??= new();

    /// <summary>寫入一次心跳，回傳本次新增的事件。</summary>
    public List<SiteContinuityEvent> Beat(DateTime now, string machineName, string timeZoneId)
    {
        var added = new List<SiteContinuityEvent>();
        Update(state =>
        {
            added = SiteContinuity.Beat(state, now, machineName, timeZoneId);
        });
        return added;
    }
}
