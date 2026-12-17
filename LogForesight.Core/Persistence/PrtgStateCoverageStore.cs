using LogForesight.Core.Persistence.Sql;

namespace LogForesight.Core.Persistence;

/// <summary>
/// 每台裝置的狀態變更涵蓋區間（blob key <see cref="BlobKey"/>，docs/PRTG-SPEC.md §3）。
/// 只由 <c>PrtgFetchService.FetchStateChangesRangeAsync</c> 寫入（一次取數一讀一寫）；
/// 讀改寫走 blob 的交易，夜間取數與快照的近期狀態佇列同時寫不同裝置也不會互相覆蓋。
/// 筆數上限：寫回時丟掉超過 <see cref="PrtgStateCoverage.MaxCatchUpDays"/> 天沒更新的紀錄，
/// 因此不超過近 30 天取過數的裝置數。
/// </summary>
public class PrtgStateCoverageStore : JsonBlobSingleton<Dictionary<long, PrtgCoverageSpan>>
{
    public const string BlobKey = "prtg_state_coverage";

    public PrtgStateCoverageStore(EfJsonBlobStore blob) : base(blob) { }

    public Dictionary<long, PrtgCoverageSpan> GetAll() => Get();

    /// <summary>
    /// 把本次成功取得的區間逐台合併寫回，並丟掉過期紀錄。回傳本次被中斷重設的裝置數
    /// （既有紀錄存在、本次較晚且不相接）。
    /// </summary>
    public int Apply(IReadOnlyDictionary<long, PrtgCoverageSpan> fetched, DateTime now, bool reachesToday = true)
    {
        var resets = 0;
        Update(all =>
        {
            resets = 0;
            foreach (var (device, span) in fetched)
            {
                all.TryGetValue(device, out var existing);
                all[device] = PrtgStateCoverage.Merge(existing, span, out var reset, reachesToday);
                if (reset) resets++;
            }
            foreach (var key in all.Where(kv => PrtgStateCoverage.IsStale(kv.Value, now)).Select(kv => kv.Key).ToList())
            {
                all.Remove(key);
            }
        });
        return resets;
    }
}
