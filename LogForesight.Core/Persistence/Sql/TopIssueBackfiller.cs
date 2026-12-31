using System.Text.Json;
using LogForesight.Core.Models;
using Microsoft.EntityFrameworkCore;
using NLog;

namespace LogForesight.Core.Persistence.Sql;

/// <summary>
/// 把 <c>lf_top_issues</c> 的聚合維度回填到既有列（docs/archive/SCALE-ISSUE-FIRST-PLAN.md P4）。
///
/// **為什麼一定要回填而不是「舊資料就算了」**：問題聚合（主機數／期間跨度／出現密度／
/// 總次數）改由這張表 GROUP BY 直接回答之後，沒回填的舊列會讓數字**偏低但看起來正常**——
/// 這比報錯難查得多，也違反本專案「涵蓋範圍要誠實顯示」的原則。
///
/// **為什麼在背景跑**：這一步要逐筆解析 ContentJson（host_id 與 record_date 可以純 SQL join
/// 補，但 event_count／elevates_day_risk／log_name／entry_type 只存在於 JSON 裡）。
/// 掛在啟動路徑上，大 DB 會讓 Windows 服務啟動逾時（預設 30 秒，規劃 §8.2 E3）。
///
/// 進度以 <see cref="Progress"/> 對外，供 <c>/api/health/detail</c> 與畫面的「統計中」標示。
/// 冪等：以「record_date 還是 DateTime.MinValue」判定未回填，重跑只會處理剩下的。
/// </summary>
public sealed class TopIssueBackfiller
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    /// <summary>一批處理的父列數。太大則單筆交易過長、記憶體尖峰高；太小則往返次數多。</summary>
    private const int BatchSize = 500;

    private readonly Func<LfDbContext> _contextFactory;

    public TopIssueBackfiller(Func<LfDbContext> contextFactory)
    {
        _contextFactory = contextFactory;
    }

    public TopIssueBackfillProgress Progress { get; private set; } = new();

    /// <summary>來源鍵回填進度；只在全部完成後才能將查詢切到索引路徑。</summary>
    public TopIssueBackfillProgress SourceKeyProgress { get; private set; } = new();
    private int _issueSourceKeyReady;
    /// <summary>來源鍵與舊首見日鍵均已遷移，查詢才可切換到新索引路徑。</summary>
    public bool IssueSourceKeyReady => Volatile.Read(ref _issueSourceKeyReady) == 1;
    /// <summary>風險事件來源鍵回填進度；與 lf_top_issues 的進度及 readiness gate 分開。</summary>
    public TopIssueBackfillProgress RiskySourceKeyProgress { get; private set; } = new();
    public IReadOnlyList<SourceMergePreview> SourceMergePreview { get; private set; } = Array.Empty<SourceMergePreview>();

    /// <summary>還沒回填的問題列數（0＝已完成）</summary>
    public int CountPending()
    {
        using var ctx = _contextFactory();
        return ctx.TopIssues.Count(t => t.RecordDate == DateTime.MinValue);
    }

    /// <summary>
    /// 啟動快判（純讀）：沒有 NULL 來源鍵、舊首見日重鍵標記已成立、沒有未回填聚合欄時，
    /// 直接發布閘門 A，讓使用者不必等排隊中的完整回填。任一條件不成立則什麼都不改。
    /// 只管閘門 A；風險事件的閘門 B 只看自己的完成標記。
    /// </summary>
    public bool TryFastReady()
    {
        using (var ctx = _contextFactory())
        {
            if (ctx.TopIssues.Any(x => x.SourceKey == null)) return false;
            if (ctx.TopIssues.Any(x => x.RecordDate == DateTime.MinValue)) return false;
        }
        if (!SchemaUpgrader.HasBlobVersion(_contextFactory,
                SchemaUpgrader.IssueFirstSeenSourceKeyRekeyDoneBlobKey,
                SchemaUpgrader.IssueFirstSeenSourceKeyRekeyVersion)) return false;

        Progress = new TopIssueBackfillProgress { Completed = true };
        SourceKeyProgress = new TopIssueBackfillProgress { Completed = true };
        Volatile.Write(ref _issueSourceKeyReady, 1);
        return true;
    }

    /// <summary>啟動快判（純讀）：風險事件來源鍵的完成標記已成立就發布進度；沒有標記則什麼都不改。</summary>
    public bool TryRiskyFastReady()
    {
        if (!SchemaUpgrader.HasBlobVersion(_contextFactory,
                SchemaUpgrader.RiskySourceKeyDoneBlobKey, SchemaUpgrader.RiskySourceKeyDoneVersion)) return false;

        RiskySourceKeyProgress = new TopIssueBackfillProgress { Completed = true };
        return true;
    }

    /// <summary>
    /// 執行回填直到完成或被取消。**每批一個交易**——中途取消（站台關閉）時已完成的批次
    /// 不會回滾，下次啟動接著跑。
    /// </summary>
    public void Run(CancellationToken cancellationToken)
    {
        var pending = CountPending();
        if (pending == 0)
        {
            Progress = new TopIssueBackfillProgress { Completed = true };
            RunSourceKeys(cancellationToken);
            RekeyIssueFirstSeen(cancellationToken);
            return;
        }

        Log.Info("[SQL] lf_top_issues 聚合欄回填開始：待處理 {Pending} 列", pending);
        Progress = new TopIssueBackfillProgress { Total = pending };

        var done = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            var processed = RunBatch();
            if (processed == 0) break;

            done += processed;
            Progress = new TopIssueBackfillProgress { Total = pending, Done = Math.Min(done, pending) };
        }

        var remaining = CountPending();
        Progress = new TopIssueBackfillProgress { Total = pending, Done = pending - remaining, Completed = remaining == 0 };

        if (remaining == 0) Log.Info("[SQL] lf_top_issues 聚合欄回填完成：{Done} 列", done);
        else Log.Info("[SQL] lf_top_issues 聚合欄回填中止（站台關閉），剩餘 {Remaining} 列，下次啟動接續", remaining);
        if (!cancellationToken.IsCancellationRequested)
        {
            RunSourceKeys(cancellationToken);
            RekeyIssueFirstSeen(cancellationToken);
        }
    }

    /// <summary>
    /// 在問題來源鍵完成後，由共用背景回填服務呼叫，分批補齊 <c>lf_risky_events.source_key</c>。
    /// 進度獨立記錄，因為兩張表的既有列數與回填生命週期不同。
    /// </summary>
    public void RunRiskySourceKeys(EfRiskyEventStore riskyEvents, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(riskyEvents);

        // 完成標記存在就不碰 lf_risky_events（source_key 不是該表索引前導欄，查詢等於全表掃描）
        if (TryRiskyFastReady()) return;

        bool needsBackfill;
        using (var ctx = _contextFactory())
            needsBackfill = ctx.RiskyEvents.Any(x => x.SourceKey == null);
        if (cancellationToken.IsCancellationRequested) needsBackfill = false;

        while (needsBackfill && !cancellationToken.IsCancellationRequested)
        {
            int processed;
            try
            {
                processed = riskyEvents.BackfillSourceKeysBatch(BatchSize, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            if (processed == 0) break;
        }

        using var verify = _contextFactory();
        var remaining = verify.RiskyEvents.Count(x => x.SourceKey == null);
        var totalRows = verify.RiskyEvents.Count();
        RiskySourceKeyProgress = new TopIssueBackfillProgress
        {
            Total = totalRows,
            Done = totalRows - remaining,
            Completed = remaining == 0
        };
        if (remaining == 0)
            SchemaUpgrader.WriteBlobVersion(_contextFactory,
                SchemaUpgrader.RiskySourceKeyDoneBlobKey, SchemaUpgrader.RiskySourceKeyDoneVersion);
    }

    private void RunSourceKeys(CancellationToken cancellationToken)
    {
        using (var ctx = _contextFactory())
        {
            var pending = ctx.TopIssues.Count(x => x.SourceKey == null);
            SourceKeyProgress = new TopIssueBackfillProgress { Total = pending, Completed = pending == 0 };
            if (pending == 0) return;

            // 僅讀去重的名稱組；與實際回填使用相同正規化規則，避免 SQLite UPPER 的 Unicode 差異。
            // SQL Server 預設 CI collation 會在 DISTINCT 前吞掉僅大小寫不同的名稱。
            // 明確以 binary collation 去重，否則「合併預覽」恰好漏掉要預覽的組。
            var names = ctx.Database.IsSqlite()
                ? ctx.TopIssues.AsNoTracking().Select(x => new {
                    SourceName = EF.Functions.Collate(x.SourceName, "BINARY"), x.EventId }).Distinct().ToList()
                : ctx.TopIssues.AsNoTracking().Select(x => new {
                    SourceName = EF.Functions.Collate(x.SourceName, "Latin1_General_100_BIN2"), x.EventId }).Distinct().ToList();
            SourceMergePreview = names
                .GroupBy(x => (WorkOrderIssueKey.SourceKeyOf(x.SourceName), x.EventId))
                .Where(g => g.Select(x => x.SourceName).Distinct(StringComparer.Ordinal).Skip(1).Any())
                .Select(g => new SourceMergePreview(g.Key.Item1, g.Key.EventId,
                    g.Select(x => x.SourceName).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray()))
                .Take(50).ToArray();
        }

        var total = SourceKeyProgress.Total;
        var done = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            using var ctx = _contextFactory();
            var batch = ctx.TopIssues.Where(x => x.SourceKey == null)
                .OrderBy(x => x.IssueId).Take(BatchSize).ToList();
            if (batch.Count == 0) break;
            foreach (var row in batch) row.SourceKey = WorkOrderIssueKey.SourceKeyOf(row.SourceName);
            ctx.SaveChanges();
            done += batch.Count;
            SourceKeyProgress = new TopIssueBackfillProgress { Total = total, Done = Math.Min(done, total) };
        }
        using (var ctx = _contextFactory())
        {
            var remaining = ctx.TopIssues.Count(x => x.SourceKey == null);
            SourceKeyProgress = new TopIssueBackfillProgress {
                Total = total, Done = total - remaining, Completed = remaining == 0
            };
        }
    }

    private void RekeyIssueFirstSeen(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested || !SourceKeyProgress.Completed) return;
        SchemaUpgrader.RekeyIssueFirstSeenToSourceKeys(_contextFactory);
        Volatile.Write(ref _issueSourceKeyReady, 1);
    }

    /// <summary>回填一批；回傳本批處理的問題列數（0＝沒有待處理的了）</summary>
    private int RunBatch()
    {
        using var ctx = _contextFactory();

        // 以父列為單位取一批：同一筆紀錄的問題列一起補，才只解析一次 ContentJson
        var recordIds = ctx.TopIssues
            .Where(t => t.RecordDate == DateTime.MinValue)
            .Select(t => t.RecordId)
            .Distinct()
            .Take(BatchSize)
            .ToList();
        if (recordIds.Count == 0) return 0;

        var records = ctx.DailyRecords
            .Where(r => recordIds.Contains(r.RecordId))
            .Select(r => new { r.RecordId, r.HostId, r.RecordDate, r.ContentJson })
            .ToList()
            .ToDictionary(r => r.RecordId);

        var issueRows = ctx.TopIssues.Where(t => recordIds.Contains(t.RecordId)).ToList();

        foreach (var group in issueRows.GroupBy(t => t.RecordId))
        {
            if (!records.TryGetValue(group.Key, out var parent))
            {
                // 父列不存在（理論上 FK cascade 不會發生）：填上可辨識的日期避免這批永遠卡住
                foreach (var row in group) row.RecordDate = DateTime.MinValue.AddDays(1);
                continue;
            }

            // 逐筆比對 ContentJson 裡的問題，取回只存在於 JSON 的四個欄位
            var issues = ParseIssues(parent.ContentJson);
            foreach (var row in group)
            {
                row.HostId = parent.HostId;
                row.RecordDate = parent.RecordDate.Date;

                var match = issues.FirstOrDefault(i =>
                    string.Equals(i.Source, row.SourceName, StringComparison.OrdinalIgnoreCase) &&
                    i.EventId == row.EventId);
                if (match == null) continue;

                row.EventCount = match.Count;
                row.ElevatesDayRisk = match.ElevatesDayRisk;
                row.LogName = match.LogName;
                row.EntryType = (int)match.EntryType;
                // 回饋十九輪批次B：與其餘聚合維度同一批回填，不必另開一個回填流程
                row.KnownIssue = match.KnownIssue;
                row.EventKey = match.EventKey;
                var exactMatch = issues.Where(i => string.Equals(i.Source, row.SourceName, StringComparison.OrdinalIgnoreCase) &&
                    i.EventId == row.EventId && i.LogName == match.LogName && i.EntryType == match.EntryType &&
                    i.EventKey == match.EventKey).ToList();
                if (exactMatch.Count == 1)
                {
                    row.SourceObservationsJson = SourceEvidence.SerializeObservations(exactMatch[0].SourceObservations, out var serializationTruncated);
                    row.SourceObservationsTruncated = exactMatch[0].SourceObservationsTruncated || serializationTruncated;
                }
            }
        }

        ctx.SaveChanges();
        return issueRows.Count;
    }

    /// <summary>解析失敗時回空清單：這一列的聚合欄補不齊（次數為 0），但不該讓整個回填停擺</summary>
    private static List<LogIssueSignature> ParseIssues(string contentJson)
    {
        try
        {
            return JsonSerializer.Deserialize<DailyAnalysisRecord>(contentJson)?.TopIssues ?? new List<LogIssueSignature>();
        }
        catch (JsonException ex)
        {
            Log.Warn("[SQL] 回填時無法解析紀錄內容，該列的聚合欄維持預設值：{Msg}", ex.Message);
            return new List<LogIssueSignature>();
        }
    }
}

public sealed record SourceMergePreview(string SourceKey, int EventId, IReadOnlyList<string> Names);

/// <summary>回填進度（供 /api/health/detail 與畫面的「統計中」標示）</summary>
public sealed class TopIssueBackfillProgress
{
    public int Total { get; init; }
    public int Done { get; init; }
    public bool Completed { get; init; }

    /// <summary>未完成時聚合數字會偏低，畫面必須誠實標示</summary>
    public bool InProgress => !Completed && Total > 0;
}
