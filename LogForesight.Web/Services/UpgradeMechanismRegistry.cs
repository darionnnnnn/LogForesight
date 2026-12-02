using LogForesight.Core.Persistence;
using LogForesight.Core.Persistence.Sql;
using LogForesight.Core.Service;

namespace LogForesight.Web.Services;

/// <summary>升級期機制完成狀態的四種固定字串（診斷匯出的 <c>upgradeMechanisms[].status</c>）</summary>
public static class UpgradeMechanismStatus
{
    /// <summary>完成依據成立</summary>
    public const string Completed = "completed";

    /// <summary>完成依據讀得到、但尚未成立</summary>
    public const string Pending = "pending";

    /// <summary>依據讀取擲例外、讀不到，或屬於重啟後尚未回報的行程內狀態；不能當成已完成</summary>
    public const string Undeterminable = "undeterminable";

    /// <summary>該機制每次啟動冪等執行、沒有完成旗標；依據值只給目前版本</summary>
    public const string NoFlag = "no-flag";
}

/// <summary>單一機制的讀取結果：狀態（四種固定字串）與簡短依據值（不得含主機名、帳號、IP）</summary>
public sealed record UpgradeMechanismReading(string Status, string Evidence);

/// <summary>登錄表的一列：機制名稱（固定英文識別字）與讀取完成依據的函式</summary>
public sealed record UpgradeMechanismEntry(string Name, Func<UpgradeMechanismReading> Read);

/// <summary>讀取後的一列（供診斷匯出）</summary>
public sealed record UpgradeMechanismRow(string Mechanism, string Status, string Evidence);

/// <summary>
/// 「機制名稱 → 讀取完成依據的函式」登錄表，對應 docs/BACKLOG.md「升級期一次性機制與退場條件」每一組機制一列。
/// 每個函式只呼叫既有的狀態讀取 API（狀態 blob、<c>CountPending()</c>、就緒旗標），不複製判定邏輯；
/// 退場一組機制時刪掉對應的一列。讀取擲例外一律回 <see cref="UpgradeMechanismStatus.Undeterminable"/>，
/// 例外訊息不進結果（診斷匯出會經結果掃描）。
/// </summary>
public sealed class UpgradeMechanismRegistry
{
    private readonly IReadOnlyList<UpgradeMechanismEntry> _entries;

    public UpgradeMechanismRegistry(IEnumerable<UpgradeMechanismEntry> entries)
    {
        _entries = entries.ToList();
    }

    /// <summary>登錄的機制數（退場一組就少一列）</summary>
    public int Count => _entries.Count;

    /// <summary>逐列讀取；單列失敗不影響其他列</summary>
    public IReadOnlyList<UpgradeMechanismRow> Read()
    {
        var rows = new List<UpgradeMechanismRow>(_entries.Count);
        foreach (var entry in _entries)
        {
            try
            {
                var r = entry.Read();
                rows.Add(new UpgradeMechanismRow(entry.Name, r.Status, r.Evidence));
            }
            catch (Exception ex)
            {
                // 只記例外型別名稱，不帶 Message（原文只進記錄檔）
                rows.Add(new UpgradeMechanismRow(entry.Name, UpgradeMechanismStatus.Undeterminable,
                    "read-failed:" + ex.GetType().Name));
            }
        }
        return rows;
    }

    /// <summary>站台實際使用的登錄表（BACKLOG 表的八組機制）。</summary>
    public static UpgradeMechanismRegistry ForSite(
        StorageBackend backend,
        TopIssueBackfiller topIssue,
        WorkOrderBackfiller workOrder,
        DailyRecordBackfiller dailyRecord,
        Func<IssueFirstSeenSeedProgress?> firstSeenSeed)
    {
        var entries = new List<UpgradeMechanismEntry>
        {
            new("HandlingBlobMigrator", () =>
            {
                var s = backend.HandlingMigrator.State;
                var parts = (s.IssueHandlingDone ? 1 : 0) + (s.IssueCasesDone ? 1 : 0) + (s.RecordHandlingDone ? 1 : 0);
                var done = s.State == HandlingMigrationState.Completed && s.AllDone;
                return Reading(done, $"HandlingMigrationState {parts}/3 done, state={s.State}");
            }),
            new("PermissionChangeMigrators", () =>
            {
                var migration = backend.PermissionChangeMigrator.State.State == PermissionChangeMigrationState.Completed;
                var reparse = backend.PermissionChangeReparser.IsCompleted;
                var cleanup = backend.PermissionLegacySummaryCleanupState.Get().Completed;
                var n = (migration ? 1 : 0) + (reparse ? 1 : 0) + (cleanup ? 1 : 0);
                return Reading(n == 3, $"migrator={migration}, reparser={reparse}, legacyCleanup={cleanup}");
            }),
            new("ReportFileMigrator", () =>
            {
                var state = backend.ReportFileMigrator.State.State;
                return Reading(state == ReportMigrationState.Completed, $"ReportMigrationState state={state}");
            }),
            new("TopIssueBackfiller", () =>
            {
                var issueReady = topIssue.IssueSourceKeyReady;
                var riskyFlag = SchemaUpgrader.HasBlobVersion(() => backend.CreateContext(),
                    SchemaUpgrader.RiskySourceKeyDoneBlobKey, SchemaUpgrader.RiskySourceKeyDoneVersion);
                return Reading(issueReady && riskyFlag, $"issueSourceKeyReady={issueReady}, riskySourceKeyFlag={riskyFlag}");
            }),
            new("IssueFirstSeenSeedHostedService", () =>
            {
                // 進度是行程內狀態：重啟後尚未回報（未開始／執行中）讀不到完成與否
                var p = firstSeenSeed();
                if (p == null) return new(UpgradeMechanismStatus.Undeterminable, "in-process state unavailable");
                return p.State switch
                {
                    IssueFirstSeenSeedStates.Completed or IssueFirstSeenSeedStates.Skipped =>
                        new(UpgradeMechanismStatus.Completed, $"seed state={p.State}"),
                    IssueFirstSeenSeedStates.Failed =>
                        new(UpgradeMechanismStatus.Pending, $"seed state={p.State}, failures={p.Failures}"),
                    _ => new(UpgradeMechanismStatus.Undeterminable, $"not reported since restart, state={p.State}")
                };
            }),
            new("WorkOrderBackfiller+DailyRecordBackfiller", () =>
            {
                var wo = workOrder.CountPending();
                var daily = dailyRecord.CountPending();
                return Reading(wo == 0 && daily == 0, $"WorkOrder CountPending={wo}, DailyRecord CountPending={daily}");
            }),
            new("PermissionChangeDedupeBackfiller", () =>
            {
                var flag = SchemaUpgrader.HasBlobVersion(() => backend.CreateContext(),
                    PermissionChangeDedupeBackfiller.DoneBlobKey, PermissionChangeDedupeBackfiller.DoneVersion);
                return Reading(flag, $"dedupeHashDoneFlag={flag}");
            }),
            new("IdempotentSchemaFixes", () =>
                // RemoveRetiredPrtgBlobs、SQL Server 自增欄位修正、rule_id 長度放寬：每次啟動冪等執行，沒有完成旗標
                new(UpgradeMechanismStatus.NoFlag, BuildVersion.Current.Label))
        };
        return new UpgradeMechanismRegistry(entries);
    }

    private static UpgradeMechanismReading Reading(bool done, string evidence) =>
        new(done ? UpgradeMechanismStatus.Completed : UpgradeMechanismStatus.Pending, evidence);
}
