using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LogForesight.Core.Analysis;
using LogForesight.Core.Models;
using LogForesight.Core.Persistence;
using LogForesight.Core.Persistence.Sql;
using Microsoft.EntityFrameworkCore;
using NLog;

namespace LogForesight.Core.Service;

public enum WorkflowLegState { Waiting, Running, Succeeded, Failed, Disabled, Degraded, Deferred, Overdue }

/// <summary>Durable workflow summary for one host and analysis date. Payload is deliberately metadata only.</summary>
public sealed class HostDayWorkflowState
{
    public long HostId { get; set; }
    public string HostName { get; set; } = "";
    public DateTime Date { get; set; }
    public string? ParentRunId { get; set; }
    public long? ParentRecordId { get; set; }
    public WorkflowLegState Parent { get; set; } = WorkflowLegState.Waiting;
    public DateTime? ParentCompletedAt { get; set; }
    public int? ParentEventCount { get; set; }
    public long DecisionVersion { get; set; }
    public string? DecisionFingerprint { get; set; }
    public string? PrtgFingerprint { get; set; }
    public WorkflowLegState Prtg { get; set; } = WorkflowLegState.Waiting;
    public string? PrtgFailure { get; set; }
    public DateTime? PrtgAttemptAtUtc { get; set; }
    public long PrtgEvidenceVersion { get; set; }
    public DateTime? PrtgEvidenceReadyAt { get; set; }
    public DateTime? SupplementDueAt { get; set; }
    /// <summary>Scope of a whole Daily-qualified evidence pass, persisted before formal manifest attachment.</summary>
    public long? RecoveryWaitingRecordId { get; set; }
    public long? RecoveryWaitingWriteRevision { get; set; }
    public string? RecoveryWaitingReason { get; set; }
    public int? RecoveryWaitingReportedCharacters { get; set; }
    public DateTime? RecoveryWaitingCapturedAtUtc { get; set; }
    /// <summary>標記恢復等待前的 PRTG 腿；解除等待時還原這個狀態（PRTG 腿的結果來自每日評估與復原的補回，等待標記不改變它）。</summary>
    public WorkflowLegState? PrtgBeforeRecoveryWaiting { get; set; }
    public WorkflowLegState Ai { get; set; } = WorkflowLegState.Waiting;
    public long? AiInputVersion { get; set; }
    public long? AiResultVersion { get; set; }
    public string? AiFailure { get; set; }
    public string[] CaseIntents { get; set; } = [];
    public string[] CaseDeliveredIntents { get; set; } = [];
    public string[] CaseFailedIntents { get; set; } = [];
    public string[] CaseSkippedIntents { get; set; } = [];
    /// <summary>Bounded, durable linearization claims for automatic formal CPU/memory case starts.</summary>
    public Dictionary<string, string> CaseDispositionReasons { get; set; } = new(StringComparer.Ordinal);
    public bool CaseTrackingIncomplete { get; set; }
    public bool CasePlanClosed { get; set; }
    public WorkflowLegState CaseState { get; set; } = WorkflowLegState.Waiting;
    public string[] MailIntents { get; set; } = [];
    public string[] MailRequiredLanes { get; set; } = [];
    public Dictionary<string, string[]> MailExpectedPartsByIntent { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string[]> MailDeliveredPartsByIntent { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string[]> MailFailedPartsByIntent { get; set; } = new(StringComparer.Ordinal);
    public string[] MailDeliveredParts { get; set; } = [];
    public string[] MailFailedParts { get; set; } = [];
    public bool MailTrackingIncomplete { get; set; }
    public bool MailPlanClosed { get; set; }
    public string? MailPlanReason { get; set; }
    public DateTime UpdatedAt { get; set; }

    public bool IsComplete => Parent == WorkflowLegState.Succeeded &&
        Prtg is WorkflowLegState.Succeeded or WorkflowLegState.Disabled or WorkflowLegState.Degraded &&
        Ai is WorkflowLegState.Succeeded or WorkflowLegState.Disabled or WorkflowLegState.Failed &&
        CaseIsComplete &&
        MailIsComplete && !IsRecoveryWaiting;

    public bool IsRecoveryWaiting => RecoveryWaitingRecordId.HasValue &&
        RecoveryWaitingWriteRevision.HasValue && !string.IsNullOrWhiteSpace(RecoveryWaitingReason);

    /// <summary>PRTG 腿不適用（本機來源、來源不明、詳情已清除）的原因代碼：腿記為停用並帶這個原因，執行總表顯示「不適用」。</summary>
    public const string PrtgNotApplicableReason = "prtg-not-applicable";

    /// <summary>NetIQ 部分取得或失敗、等重查的原因代碼：腿維持待補。</summary>
    public const string PrtgAwaitingParentReason = "parent-not-eligible-for-prtg";

    /// <summary>PRTG 腿由父紀錄的適用性決定（不適用或等重查），不由該日 PRTG 評估結果決定。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool PrtgDecidedByParent => PrtgFailure is PrtgNotApplicableReason or PrtgAwaitingParentReason;

    /// <summary>PRTG 腿的就緒狀態：該主機日的 PRTG 評估完成即就緒（資料不足的 sensor 原因另見數值就緒度，不阻擋主機日）。</summary>
    public string PrtgReadinessState => IsRecoveryWaiting ? "recovery-waiting" : Prtg == WorkflowLegState.Disabled ? "not-required" :
        Prtg is WorkflowLegState.Succeeded or WorkflowLegState.Degraded ? "ready" : "waiting";

    public bool CaseIsComplete => CasePlanClosed && !CaseTrackingIncomplete && CaseState != WorkflowLegState.Failed &&
        (CaseIntents.Length == 0 || CaseIntents.All(intent =>
            (CaseDeliveredIntents.Contains(intent, StringComparer.Ordinal) || CaseSkippedIntents.Contains(intent, StringComparer.Ordinal)) &&
            !CaseFailedIntents.Contains(intent, StringComparer.Ordinal)));

    public string WorkflowOutcome => Parent == WorkflowLegState.Failed ? "failed" : IsRecoveryWaiting ? "pending" :
        (Prtg is WorkflowLegState.Degraded or WorkflowLegState.Failed || Ai == WorkflowLegState.Failed ||
            CaseState is WorkflowLegState.Failed or WorkflowLegState.Degraded || CaseTrackingIncomplete || MailTrackingIncomplete)
            ? "partial" : IsComplete ? "complete" : "pending";

    public bool MailIsComplete => MailPlanClosed && (MailRequiredLanes.Length == 0 || !MailTrackingIncomplete &&
        MailRequiredLanes.All(lane =>
            MailIntents.Where(intent => intent.StartsWith(lane + ":", StringComparison.Ordinal)).Any() &&
            MailIntents.Where(intent => intent.StartsWith(lane + ":", StringComparison.Ordinal)).All(intent =>
                MailExpectedPartsByIntent.TryGetValue(intent, out var expected) && expected.Length > 0 &&
                MailDeliveredPartsByIntent.TryGetValue(intent, out var delivered) &&
                expected.All(value => delivered.Contains(value, StringComparer.Ordinal)) &&
                (!MailFailedPartsByIntent.TryGetValue(intent, out var failed) || failed.Length == 0))));
}

public sealed record HostDayWorkflowVersion(long ParentRecordId, long DecisionVersion);

public sealed record HostDayWorkflowKeyPage(IReadOnlyList<HostDayWorkflowKey> Items, string? NextCursor, int RawCount);

/// <summary>
/// Per-host-day durable workflow ledger. Each row is one bounded JSON blob, so writes for unrelated days
/// never rewrite a growing global collection. All state changes use an atomic blob mutation.
/// </summary>
public sealed class HostDayWorkflowStore(StorageBackend backend)
{
    public const string RecoveryCheckpointBlobKey = "workflow_recovery_cursor";
    private const int MaxMetadataChars = 64 * 1024;

    public HostDayWorkflowState? Get(long hostId, DateTime date)
    {
        var (raw, _, length) = Blob(hostId, date).ReadBoundedWithVersion(MaxMetadataChars);
        if (length > MaxMetadataChars || raw != null && Encoding.UTF8.GetByteCount(raw) > MaxMetadataChars)
            throw new InvalidDataException("Host-day workflow metadata exceeded its size limit.");
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return JsonSerializer.Deserialize<HostDayWorkflowState>(raw, LfJsonOptions.Pretty);
    }

    /// <summary>批次讀取每段的鍵數上限：一段一次查詢，3000 台約 6 次往返，而不是 3000 次。</summary>
    internal const int GetManyChunkSize = 500;

    /// <summary>
    /// 一次讀多個主機日的工作流（分段，每段至多 <see cref="GetManyChunkSize"/> 個鍵）；沒有紀錄（或內容為空白）的鍵不在結果裡，
    /// 與 <see cref="Get"/> 回 null 相同。反序列化與單筆 <see cref="Get"/> 一致；超過 <see cref="MaxMetadataChars"/>、
    /// 含 NUL 或其他單筆讀取會特別處理的列，改走單筆 <see cref="Get"/>——大小檢查與擲出的例外因此與單筆讀取完全相同。
    /// 批次查詢本身失敗（型別不符等非預期的儲存形狀）時，該段逐筆退回單筆讀取，不改變結果，只是慢。
    /// </summary>
    public Dictionary<(long HostId, DateTime Date), HostDayWorkflowState> GetMany(
        IEnumerable<(long HostId, DateTime Date)> keys)
    {
        var result = new Dictionary<(long HostId, DateTime Date), HostDayWorkflowState>();
        var distinct = keys.Select(k => (k.HostId, Date: k.Date.Date)).Distinct().ToList();
        foreach (var chunk in distinct.Chunk(GetManyChunkSize))
        {
            var byBlobKey = chunk.ToDictionary(k => "workflow_" + Key(k.HostId, k.Date));
            var wanted = byBlobKey.Keys.ToList();
            List<(string BlobKey, string? Text)> rows;
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                using var ctx = backend.CreateContext();
                // 超過上限的內容在資料庫端就以 NULL 取代，不把大型內容傳回來
                rows = ctx.Blobs.AsNoTracking()
                    .Where(row => wanted.Contains(row.BlobKey))
                    .Select(row => new { row.BlobKey, Text = row.Content.Length <= MaxMetadataChars ? row.Content : null })
                    .AsEnumerable()
                    .Select(row => (row.BlobKey, row.Text))
                    .ToList();
                backend.Performance.Record("blob:workflow_*:GetMany", sw.ElapsedMilliseconds);
            }
            catch (Exception ex) when (ex is InvalidCastException or System.Data.Common.DbException or InvalidOperationException)
            {
                // 退回逐筆讀取不改變結果，但整段變成每個主機日一次往返——要留下紀錄，否則只會看到畫面變慢
                LogManager.GetCurrentClassLogger().Warn(ex, "工作流批次讀取失敗，這一段 {Count} 個主機日退回逐筆讀取", chunk.Length);
                foreach (var key in chunk)
                    if (Get(key.HostId, key.Date) is { } state) result[key] = state;
                continue;
            }

            foreach (var (blobKey, text) in rows)
            {
                var key = byBlobKey[blobKey];
                // 超限、含 NUL（SQLite 的 length 會在 NUL 截斷）、UTF-8 位元組數超限：交給單筆讀取，行為與例外都相同
                if (text == null || text.Length > MaxMetadataChars || text.Contains('\0') ||
                    Encoding.UTF8.GetByteCount(text) > MaxMetadataChars)
                {
                    if (Get(key.HostId, key.Date) is { } single) result[key] = single;
                    continue;
                }
                if (string.IsNullOrWhiteSpace(text)) continue;
                var state = JsonSerializer.Deserialize<HostDayWorkflowState>(text, LfJsonOptions.Pretty);
                if (state != null) result[key] = state;
            }
        }
        return result;
    }

    public HostDayWorkflowKeyPage GetExistingHostDaysPage(string? afterKey, int limit)
    {
        if (limit is < 1 or > 500) throw new ArgumentOutOfRangeException(nameof(limit));
        using var ctx = backend.CreateContext();
        var keys = ctx.Blobs.AsNoTracking().Where(row => row.BlobKey.StartsWith("workflow_") &&
                row.BlobKey != RecoveryCheckpointBlobKey &&
                (afterKey == null || string.Compare(row.BlobKey, afterKey) > 0))
            .OrderBy(row => row.BlobKey).Select(row => row.BlobKey).Take(limit).ToList();
        var result = new List<HostDayWorkflowKey>(keys.Count);
        foreach (var key in keys)
        {
            var parts = key.AsSpan("workflow_".Length).ToString().Split('_');
            if (parts.Length != 2 || !long.TryParse(parts[0], out var hostId) ||
                !DateTime.TryParseExact(parts[1], "yyyyMMdd", null, System.Globalization.DateTimeStyles.None, out var date))
            {
                LogManager.GetCurrentClassLogger().Warn("Skipping malformed workflow blob key {BlobKey} while advancing recovery cursor", key);
                continue;
            }
            result.Add(new HostDayWorkflowKey(key, hostId, date.Date));
        }
        return new HostDayWorkflowKeyPage(result, keys.LastOrDefault(), keys.Count);
    }

    /// <summary>以 (hostId, date) 組出的精確 blob key 刪除該主機日的工作流狀態；不做前綴刪除，因此不會碰到復原游標。</summary>
    public bool Delete(long hostId, DateTime date)
    {
        var key = "workflow_" + Key(hostId, date);
        var deleted = false;
        var acquired = WorkflowMutex(hostId, date).RunExclusive(() =>
        {
            using var ctx = backend.CreateContext();
            var row = ctx.Blobs.SingleOrDefault(value => value.BlobKey == key);
            if (row == null) return;
            ctx.Blobs.Remove(row);
            ctx.SaveChanges();
            deleted = true;
        }, TimeSpan.FromSeconds(30), runActionWhenNotAcquired: false);
        if (!acquired) throw new TimeoutException("Could not acquire the host-day workflow write lock.");
        return deleted;
    }

    public HostDayWorkflowState Update(long hostId, DateTime date, Action<HostDayWorkflowState> change)
    {
        var blob = Blob(hostId, date);
        var mutex = WorkflowMutex(hostId, date);
        HostDayWorkflowState? updated = null;
        var acquired = mutex.RunExclusive(() =>
        {
            updated = blob.MutateWithContext((_, raw) =>
            {
                if (raw != null && (raw.Length > MaxMetadataChars || Encoding.UTF8.GetByteCount(raw) > MaxMetadataChars))
                    throw new InvalidDataException("Host-day workflow metadata exceeded its size limit.");
                var state = string.IsNullOrWhiteSpace(raw)
                    ? new HostDayWorkflowState { HostId = hostId, Date = date.Date }
                    : JsonSerializer.Deserialize<HostDayWorkflowState>(raw, LfJsonOptions.Pretty) ?? throw new InvalidDataException("Host-day workflow metadata is invalid.");
                change(state);
                state.UpdatedAt = DateTime.Now;
                var json = JsonSerializer.Serialize(state, LfJsonOptions.Pretty);
                if (json.Length > MaxMetadataChars || Encoding.UTF8.GetByteCount(json) > MaxMetadataChars)
                    throw new InvalidDataException("Host-day workflow metadata exceeded its size limit.");
                return (json, state);
            }, maxCurrentCharacters: MaxMetadataChars);
        }, TimeSpan.FromSeconds(30), runActionWhenNotAcquired: false);
        if (!acquired || updated is null) throw new TimeoutException("Could not acquire the host-day workflow write lock.");
        return updated;
    }

    /// <summary>
    /// 與 <see cref="Update"/> 相同的鎖、交易與大小檢查，但套用 <paramref name="change"/> 後序列化內容與原內容相同就不寫入
    /// （比較發生在 <c>UpdatedAt</c> 改動之前）。列不存在時仍會建立。
    /// </summary>
    public HostDayWorkflowState UpdateIfChanged(long hostId, DateTime date, Action<HostDayWorkflowState> change)
    {
        var blob = Blob(hostId, date);
        var mutex = WorkflowMutex(hostId, date);
        HostDayWorkflowState? updated = null;
        var acquired = mutex.RunExclusive(() =>
        {
            updated = blob.MutateWithContext((_, raw) =>
            {
                if (raw != null && (raw.Length > MaxMetadataChars || Encoding.UTF8.GetByteCount(raw) > MaxMetadataChars))
                    throw new InvalidDataException("Host-day workflow metadata exceeded its size limit.");
                var state = string.IsNullOrWhiteSpace(raw)
                    ? new HostDayWorkflowState { HostId = hostId, Date = date.Date }
                    : JsonSerializer.Deserialize<HostDayWorkflowState>(raw, LfJsonOptions.Pretty) ?? throw new InvalidDataException("Host-day workflow metadata is invalid.");
                change(state);
                var unchanged = JsonSerializer.Serialize(state, LfJsonOptions.Pretty);
                if (raw != null && StringComparer.Ordinal.Equals(raw, unchanged))
                    return (raw, state);
                state.UpdatedAt = DateTime.Now;
                var json = JsonSerializer.Serialize(state, LfJsonOptions.Pretty);
                if (json.Length > MaxMetadataChars || Encoding.UTF8.GetByteCount(json) > MaxMetadataChars)
                    throw new InvalidDataException("Host-day workflow metadata exceeded its size limit.");
                return (json, state);
            }, maxCurrentCharacters: MaxMetadataChars, skipUnchangedContent: true);
        }, TimeSpan.FromSeconds(30), runActionWhenNotAcquired: false);
        if (!acquired || updated is null) throw new TimeoutException("Could not acquire the host-day workflow write lock.");
        return updated;
    }

    /// <summary>Atomically applies recovery only while the authoritative SQL parent still has the captured revision.</summary>
    internal bool TryUpdateForRecovery(long hostId, DateTime date, long recordId, long capturedWriteRevision,
        Action<HostDayWorkflowState> change)
    {
        if (hostId <= 0 || recordId <= 0 || capturedWriteRevision < 0) return false;
        var blob = Blob(hostId, date);
        var mutex = WorkflowMutex(hostId, date);
        var applied = false;
        try
        {
            var acquired = mutex.RunExclusive(() =>
            {
                blob.MutateWithContext((ctx, raw) =>
                {
                    var stillCurrent = ctx.DailyRecords.AsNoTracking().Any(row => row.RecordId == recordId &&
                        row.HostId == hostId && row.RecordDate == date.Date && row.WriteRevision == capturedWriteRevision);
                    if (!stillCurrent) throw new AuthorityChangedException();
                    if (raw != null && (raw.Length > MaxMetadataChars || Encoding.UTF8.GetByteCount(raw) > MaxMetadataChars))
                        throw new InvalidDataException("Host-day workflow metadata exceeded its size limit.");
                    var state = string.IsNullOrWhiteSpace(raw)
                        ? new HostDayWorkflowState { HostId = hostId, Date = date.Date }
                        : JsonSerializer.Deserialize<HostDayWorkflowState>(raw, LfJsonOptions.Pretty) ?? throw new InvalidDataException("Host-day workflow metadata is invalid.");
                    change(state);
                    var unchanged = JsonSerializer.Serialize(state, LfJsonOptions.Pretty);
                    if (raw != null && StringComparer.Ordinal.Equals(raw, unchanged))
                    {
                        applied = true;
                        return (raw, true);
                    }
                    state.UpdatedAt = DateTime.Now;
                    var json = JsonSerializer.Serialize(state, LfJsonOptions.Pretty);
                    if (json.Length > MaxMetadataChars || Encoding.UTF8.GetByteCount(json) > MaxMetadataChars)
                        throw new InvalidDataException("Host-day workflow metadata exceeded its size limit.");
                    applied = true;
                    return (json, true);
                }, maxCurrentCharacters: MaxMetadataChars, isolationLevel: IsolationLevel.Serializable,
                    skipUnchangedContent: true);
            }, TimeSpan.FromSeconds(30), runActionWhenNotAcquired: false);
            if (!acquired) throw new TimeoutException("Could not acquire the host-day workflow write lock.");
        }
        catch (AuthorityChangedException) { return false; }
        return applied;
    }

    /// <summary>
    /// Clears a recovery orphan only when the parent is still absent inside retention. The parent
    /// absence predicate and blob mutation share a serializable transaction, fenced by the same
    /// per-host-day mutex used by all workflow writers.
    /// </summary>
    internal bool TryUpdateForOrphanRecovery(long hostId, DateTime date, DateTime retentionFrom,
        DateTime retentionTo, Action<HostDayWorkflowState> change)
    {
        if (hostId <= 0) return false;
        var blob = Blob(hostId, date);
        var mutex = WorkflowMutex(hostId, date);
        var applied = false;
        try
        {
            var acquired = mutex.RunExclusive(() =>
            {
                blob.MutateWithContext((ctx, raw) =>
                {
                    if (date.Date >= retentionFrom.Date && date.Date <= retentionTo.Date &&
                        ctx.DailyRecords.AsNoTracking().Any(row => row.HostId == hostId && row.RecordDate == date.Date))
                        throw new CurrentParentExistsException();
                    if (string.IsNullOrWhiteSpace(raw)) throw new MissingWorkflowException();
                    if (raw.Length > MaxMetadataChars || Encoding.UTF8.GetByteCount(raw) > MaxMetadataChars)
                        throw new InvalidDataException("Host-day workflow metadata exceeded its size limit.");
                    var state = JsonSerializer.Deserialize<HostDayWorkflowState>(raw, LfJsonOptions.Pretty)
                        ?? throw new InvalidDataException("Host-day workflow metadata is invalid.");
                    change(state);
                    var unchanged = JsonSerializer.Serialize(state, LfJsonOptions.Pretty);
                    if (StringComparer.Ordinal.Equals(raw, unchanged))
                    {
                        applied = true;
                        return (raw, true);
                    }
                    state.UpdatedAt = DateTime.Now;
                    var json = JsonSerializer.Serialize(state, LfJsonOptions.Pretty);
                    if (json.Length > MaxMetadataChars || Encoding.UTF8.GetByteCount(json) > MaxMetadataChars)
                        throw new InvalidDataException("Host-day workflow metadata exceeded its size limit.");
                    applied = true;
                    return (json, true);
                }, maxCurrentCharacters: MaxMetadataChars, isolationLevel: IsolationLevel.Serializable,
                    skipUnchangedContent: true);
            }, TimeSpan.FromSeconds(30), runActionWhenNotAcquired: false);
            if (!acquired) throw new TimeoutException("Could not acquire the host-day workflow write lock.");
        }
        catch (CurrentParentExistsException) { return false; }
        catch (MissingWorkflowException) { return true; }
        return applied;
    }

    /// <summary>Publishes a visible waiting marker only while the exact bounded SQL row is current.</summary>
    internal bool TryMarkRecoveryWaiting(long hostId, DateTime date, long recordId, long capturedWriteRevision,
        DateTime capturedAtUtc, string reasonCode, int reportedCharacters)
    {
        if (hostId <= 0 || recordId <= 0 || capturedWriteRevision < 0 ||
            capturedAtUtc.Kind != DateTimeKind.Utc || capturedAtUtc == default ||
            reportedCharacters < 0 || reasonCode is not ("recovery-host-id-invalid" or
                "recovery-payload-over-limit" or "recovery-payload-invalid")) return false;
        var blob = Blob(hostId, date);
        var mutex = WorkflowMutex(hostId, date);
        var applied = false;
        try
        {
            var acquired = mutex.RunExclusive(() =>
            {
                blob.MutateWithContext((ctx, raw) =>
                {
                    var stillCurrent = ctx.DailyRecords.AsNoTracking().Any(row => row.RecordId == recordId &&
                        row.HostId == hostId && row.RecordDate == date.Date && row.WriteRevision == capturedWriteRevision);
                    if (!stillCurrent) throw new AuthorityChangedException();
                    if (raw != null && (raw.Length > MaxMetadataChars || Encoding.UTF8.GetByteCount(raw) > MaxMetadataChars))
                        throw new InvalidDataException("Host-day workflow metadata exceeded its size limit.");
                    var state = string.IsNullOrWhiteSpace(raw)
                        ? new HostDayWorkflowState { HostId = hostId, Date = date.Date }
                        : JsonSerializer.Deserialize<HostDayWorkflowState>(raw, LfJsonOptions.Pretty)
                            ?? throw new InvalidDataException("Host-day workflow metadata is invalid.");
                    if (state.HostId != 0 && state.HostId != hostId ||
                        state.Date != default && state.Date.Date != date.Date ||
                        state.ParentRecordId is { } knownParent && knownParent != recordId)
                        throw new AuthorityChangedException();
                    if (IsAfter(state.PrtgAttemptAtUtc, capturedAtUtc) || IsAfter(state.ParentCompletedAt, capturedAtUtc))
                        throw new AuthorityChangedException();
                    if (state.RecoveryWaitingRecordId == recordId &&
                        state.RecoveryWaitingWriteRevision == capturedWriteRevision &&
                        state.RecoveryWaitingReason == reasonCode && state.Prtg == WorkflowLegState.Waiting)
                    {
                        applied = true;
                        return (raw ?? JsonSerializer.Serialize(state, LfJsonOptions.Pretty), true);
                    }
                    if (!state.IsRecoveryWaiting) state.PrtgBeforeRecoveryWaiting = state.Prtg;
                    state.RecoveryWaitingRecordId = recordId;
                    state.RecoveryWaitingWriteRevision = capturedWriteRevision;
                    state.RecoveryWaitingReason = reasonCode;
                    state.RecoveryWaitingReportedCharacters = reportedCharacters;
                    state.RecoveryWaitingCapturedAtUtc = capturedAtUtc;
                    state.Prtg = WorkflowLegState.Waiting;
                    state.PrtgFailure = reasonCode;
                    state.PrtgAttemptAtUtc = DateTime.UtcNow;
                    state.UpdatedAt = DateTime.Now;
                    var json = JsonSerializer.Serialize(state, LfJsonOptions.Pretty);
                    if (json.Length > MaxMetadataChars || Encoding.UTF8.GetByteCount(json) > MaxMetadataChars)
                        throw new InvalidDataException("Host-day workflow metadata exceeded its size limit.");
                    applied = true;
                    return (json, true);
                }, maxCurrentCharacters: MaxMetadataChars, isolationLevel: IsolationLevel.Serializable,
                    skipUnchangedContent: true);
            }, TimeSpan.FromSeconds(30), runActionWhenNotAcquired: false);
            if (!acquired) throw new TimeoutException("Could not acquire the host-day workflow write lock.");
        }
        catch (AuthorityChangedException) { return false; }
        return applied;
    }

    private static bool IsAfter(DateTime? value, DateTime capturedAtUtc) =>
        value is { } instant && instant.ToUniversalTime() > capturedAtUtc;

    private EfJsonBlobStore Blob(long hostId, DateTime date)
    {
        return backend.Blob("workflow_" + Key(hostId, date));
    }

    private static NamedMutexGate WorkflowMutex(long hostId, DateTime date) =>
        new("Global\\LogForesight.Workflow." + Key(hostId, date));

    private static string Key(long hostId, DateTime date) => $"{hostId}_{date:yyyyMMdd}";

    private sealed class AuthorityChangedException : Exception { }
    private sealed class CurrentParentExistsException : Exception { }
    private sealed class MissingWorkflowException : Exception { }
}

public sealed record HostDayWorkflowKey(string BlobKey, long HostId, DateTime Date);

/// <summary>Transition API used by source, AI and delivery consumers.</summary>
/// <summary>
/// 復原服務一輪的補回情境：資料日的 PRTG 評估是否已持久化為完成（逐日統計，延遲載入）、當下時間，以及補回筆數。
/// </summary>
public sealed class PrtgTrackingBackfill(Func<DateTime, bool> dayEvaluated, DateTime nowLocal)
{
    /// <summary>帳本這段時間內更新過的不補（暫定）：取數趟內登記父紀錄到記 PRTG 腿之間是同一種狀態組合。</summary>
    public static readonly TimeSpan QuietPeriod = TimeSpan.FromMinutes(30);

    public DateTime NowLocal { get; } = nowLocal;
    public int Backfilled { get; internal set; }
    internal bool DayEvaluated(DateTime day) => dayEvaluated(day);

    /// <summary>
    /// 該資料日最新一筆逐日統計（排除 AI 工作）為評估完成：結果為成功、部分或無輸出，且不需重新評估。
    /// 查不到（超過執行紀錄保留期）視為未完成。
    /// </summary>
    public static bool IsDayEvaluated(IEnumerable<BatchRun> runs, DateTime day) =>
        BatchRunQueries.LatestPrtgDayStat(runs, day) is { } latest && !latest.Stat.NeedsReevaluation &&
        latest.Stat.Outcome is BatchRun.PrtgOutcomeSuccess or BatchRun.PrtgOutcomePartial or BatchRun.PrtgOutcomeNoOutput;
}

public sealed class HostDayWorkflowService(HostDayWorkflowStore store)
{
    private static readonly TimeSpan SupplementGrace = TimeSpan.FromMinutes(15);
    private readonly Dictionary<DateTime, HashSet<long>> _touched = new();
    private readonly object _touchedGate = new();

    public HostDayWorkflowState ParentSucceeded(long hostId, string hostName, DateTime date, string? runId,
        int eventCount, string decisionFingerprint, bool prtgEnabled, bool aiEnabled, DateTime? now = null,
        bool trackTouched = true, bool preserveMissingCompletionTime = false, long? parentRecordId = null,
        IReadOnlyList<string>? equivalentFingerprints = null)
    {
        if (trackTouched)
        {
            lock (_touchedGate)
            {
                if (!_touched.TryGetValue(date.Date, out var hosts)) _touched[date.Date] = hosts = new HashSet<long>();
                hosts.Add(hostId);
            }
        }
        return store.Update(hostId, date, state =>
        {
            state.HostName = hostName;
            state.ParentRunId = runId;
            var parentIdentityChanged = parentRecordId.HasValue && state.ParentRecordId != parentRecordId;
            if (parentRecordId.HasValue) state.ParentRecordId = parentRecordId;
            state.Parent = WorkflowLegState.Succeeded;
            state.ParentEventCount = Math.Max(0, eventCount);
            // equivalentFingerprints：同一份內容以舊算法算出的指紋（升級前存下的列）；認得它就不算父紀錄改變，下面照樣換成新指紋
            var sameDecision = string.Equals(state.DecisionFingerprint, decisionFingerprint, StringComparison.Ordinal)
                || (equivalentFingerprints != null && state.DecisionFingerprint != null &&
                    equivalentFingerprints.Contains(state.DecisionFingerprint, StringComparer.Ordinal));
            var changed = parentIdentityChanged || !sameDecision;
            if (changed)
                state.ParentCompletedAt = now ?? (preserveMissingCompletionTime ? null : DateTime.Now);
            else if (state.ParentCompletedAt == null && now.HasValue)
                state.ParentCompletedAt = now;
            else if (state.ParentCompletedAt == null && !preserveMissingCompletionTime)
                state.ParentCompletedAt = DateTime.Now;
            state.DecisionFingerprint = decisionFingerprint;
            if (changed)
            {
                state.DecisionVersion = Math.Max(1, state.DecisionVersion + 1);
                ResetDelivery(state);
                state.PrtgFailure = null;
                state.PrtgAttemptAtUtc = null;
                ClearPrtgEvidenceDeadline(state);
                state.Prtg = !prtgEnabled ? WorkflowLegState.Disabled
                    : state.PrtgFingerprint is null ? WorkflowLegState.Waiting : state.Prtg;
                if (!prtgEnabled) state.PrtgEvidenceReadyAt = state.ParentCompletedAt;
                state.SupplementDueAt = null;
                if (prtgEnabled && state.PrtgEvidenceReadyAt is { } evidenceAt)
                    state.SupplementDueAt = (state.ParentCompletedAt > evidenceAt ? state.ParentCompletedAt : evidenceAt) + SupplementGrace;
                state.Ai = aiEnabled ? WorkflowLegState.Waiting : WorkflowLegState.Disabled;
                state.AiInputVersion = null;
                state.AiResultVersion = null;
                state.AiFailure = null;
            }
        });
    }

    public IReadOnlyCollection<long> ParentHostIdsForDay(DateTime date)
    {
        lock (_touchedGate) return _touched.TryGetValue(date.Date, out var hosts) ? hosts.ToArray() : Array.Empty<long>();
    }

    public void ReleaseTouchedDays(IEnumerable<DateTime> dates)
    {
        lock (_touchedGate)
            foreach (var date in dates) _touched.Remove(date.Date);
    }

    public HostDayWorkflowState ParentFailed(long hostId, string hostName, DateTime date, string? runId, string? fingerprint = null) =>
        store.Update(hostId, date, state =>
        {
            state.HostName = hostName;
            state.ParentRunId = runId;
            state.Parent = WorkflowLegState.Failed;
            state.ParentCompletedAt = DateTime.Now;
            state.DecisionFingerprint = fingerprint;
            state.DecisionVersion++;
            ResetDelivery(state);
            state.Prtg = WorkflowLegState.Waiting;
            state.PrtgFailure = null;
            state.PrtgAttemptAtUtc = null;
            state.Ai = WorkflowLegState.Waiting;
            state.AiInputVersion = null;
            state.AiResultVersion = null;
            state.PrtgFingerprint = null;
            state.PrtgEvidenceReadyAt = null;
            state.SupplementDueAt = null;
            ClearPrtgEvidenceDeadline(state);
        });

    public HostDayWorkflowState ParentDeleted(long hostId, DateTime date) =>
        store.Update(hostId, date, state =>
        {
            ApplyParentDeleted(state);
        });

    /// <summary>Recovery orphan deletion guarded by an authoritative in-transaction parent check.</summary>
    public bool ParentDeletedIfMissingOrOutsideRetention(long hostId, DateTime date,
        DateTime retentionFrom, DateTime retentionTo) =>
        store.TryUpdateForOrphanRecovery(hostId, date, retentionFrom, retentionTo, ApplyParentDeleted);

    private static void ApplyParentDeleted(HostDayWorkflowState state)
    {
        ClearRecoveryWaiting(state);
        if (state.Parent == WorkflowLegState.Waiting && state.ParentCompletedAt == null &&
            state.DecisionFingerprint == null && state.PrtgFingerprint == null &&
            state.Prtg == WorkflowLegState.Waiting && state.Ai == WorkflowLegState.Waiting) return;
        state.Parent = WorkflowLegState.Waiting;
        state.ParentRecordId = null;
        state.ParentCompletedAt = null;
        state.Prtg = WorkflowLegState.Waiting;
        state.PrtgFailure = null;
        state.PrtgAttemptAtUtc = null;
        state.Ai = WorkflowLegState.Waiting;
        state.DecisionVersion++;
        ResetDelivery(state);
        state.DecisionFingerprint = null;
        state.PrtgFingerprint = null;
        state.PrtgEvidenceVersion = 0;
        state.PrtgEvidenceReadyAt = null;
        state.SupplementDueAt = null;
        ClearPrtgEvidenceDeadline(state);
    }

    /// <summary>
    /// 依父紀錄的 PRTG 適用性寫 PRTG 腿（分析後處理在登記父紀錄後呼叫；全站 PRTG 啟用時才呼叫）。
    /// 回傳 true＝腿由父紀錄決定（不適用或等重查），呼叫端不再以該日評估結果覆寫；
    /// 適用時清掉先前「等重查」留下的原因，讓腿回到由評估結果決定。
    /// </summary>
    public bool RecordParentDecidedPrtg(LogForesight.Core.Models.DailyAnalysisRecord record)
    {
        var decided = false;
        store.Update(record.HostId, record.Date, state =>
        {
            if (ExpectedParentDecidedPrtg(state, record) is not { } expected)
            {
                if (state.PrtgDecidedByParent) ReleaseParentDecidedPrtg(state);
                return;
            }
            decided = true;
            if (state.Prtg != expected.Leg || state.PrtgFailure != expected.Reason)
                ApplyRecoveredPrtg(state, expected.Leg, false, null, null, expected.Reason);
        });
        return decided;
    }

    public HostDayWorkflowState SetPrtg(long hostId, DateTime date, WorkflowLegState result,
        bool evidenceReady, string? evidenceFingerprint = null, DateTime? now = null, string? failure = null) =>
        store.Update(hostId, date, state =>
        {
            var instant = now ?? DateTime.Now;
            state.PrtgAttemptAtUtc = DateTime.UtcNow;
            state.PrtgFailure = PrtgFailureFor(result, failure);
            if (result == WorkflowLegState.Waiting && !evidenceReady)
            {
                if (state.PrtgFingerprint != null || state.PrtgEvidenceReadyAt != null || state.Prtg is WorkflowLegState.Succeeded or WorkflowLegState.Degraded)
                {
                    state.DecisionVersion++;
                    ResetDelivery(state);
                    if (state.Ai != WorkflowLegState.Disabled) state.Ai = WorkflowLegState.Waiting;
                    state.AiInputVersion = null;
                    state.AiResultVersion = null;
                    state.AiFailure = null;
                }
                state.PrtgFingerprint = null;
                ClearPrtgEvidenceDeadline(state);
            }
            if (evidenceFingerprint != null && !string.Equals(state.PrtgFingerprint, evidenceFingerprint, StringComparison.Ordinal))
            {
                state.PrtgFingerprint = evidenceFingerprint;
                state.PrtgEvidenceVersion++;
                state.DecisionVersion++;
                ResetDelivery(state);
                if (state.Ai != WorkflowLegState.Disabled) state.Ai = WorkflowLegState.Waiting;
                state.AiInputVersion = null;
                state.AiResultVersion = null;
                state.AiFailure = null;
            }
            state.Prtg = result;
            if (evidenceReady)
            {
                state.PrtgEvidenceReadyAt ??= instant;
                if (state.ParentCompletedAt is { } parentAt)
                    state.SupplementDueAt ??= (parentAt > state.PrtgEvidenceReadyAt.Value ? parentAt : state.PrtgEvidenceReadyAt.Value) + SupplementGrace;
                if (result is WorkflowLegState.Waiting or WorkflowLegState.Deferred)
                    state.Prtg = state.Parent == WorkflowLegState.Succeeded && state.SupplementDueAt is { } due
                        ? instant >= due ? WorkflowLegState.Overdue : WorkflowLegState.Deferred
                        : WorkflowLegState.Waiting;
            }
        });

    public long BeginAi(long hostId, DateTime date) => store.Update(hostId, date, state =>
    {
        if (state.Parent != WorkflowLegState.Succeeded) return;
        state.Ai = WorkflowLegState.Running;
        state.AiInputVersion = state.DecisionVersion;
    }).AiInputVersion ?? 0;

    public HostDayWorkflowState RestoreFromRecord(LogForesight.Core.Models.DailyAnalysisRecord record,
        bool aiEnabled, bool prtgEnabled = true) =>
        ParentSucceeded(record.HostId, record.Host, record.Date, record.LatestNetiqAttemptAtUtc?.ToString("O"),
            record.AuditEventCount, HostDayWorkflowFingerprint.ForParentRecord(record), prtgEnabled, aiEnabled,
            now: record.LatestNetiqAttemptAtUtc is { } parentAt
                ? parentAt.Kind == DateTimeKind.Utc ? parentAt.ToLocalTime() : parentAt
                : null,
            trackTouched: false, preserveMissingCompletionTime: true,
            parentRecordId: record.RecordId > 0 ? record.RecordId : null,
            equivalentFingerprints: HostDayWorkflowFingerprint.LegacyParentFingerprints(record));

    public bool IsCurrentAiVersion(long hostId, DateTime date, long inputVersion)
    {
        var current = store.Get(hostId, date);
        return current is { Parent: WorkflowLegState.Succeeded } && current.DecisionVersion == inputVersion &&
            current.AiInputVersion == inputVersion;
    }

    public bool CompleteAi(long hostId, DateTime date, long inputVersion, bool success, string? failure = null) =>
        store.Update(hostId, date, state =>
        {
            if (state.Parent != WorkflowLegState.Succeeded || inputVersion != state.DecisionVersion ||
                inputVersion != state.AiInputVersion) return;
            state.Ai = success ? WorkflowLegState.Succeeded : WorkflowLegState.Failed;
            state.AiResultVersion = success ? inputVersion : null;
            state.AiFailure = success ? null : failure;
        }).AiResultVersion == inputVersion && success;

    public HostDayWorkflowState RecordCaseIntents(long hostId, DateTime date, IEnumerable<string> intents, HostDayWorkflowVersion? expectedVersion = null) =>
        store.Update(hostId, date, state => ApplyCaseIntents(state, intents, expectedVersion));

    private static void ApplyCaseIntents(HostDayWorkflowState state, IEnumerable<string> intents, HostDayWorkflowVersion? expectedVersion)
    {
        if (expectedVersion != null && !MatchesVersion(state, expectedVersion)) return;
        state.CasePlanClosed = true;
        var hashed = intents.Where(value => !string.IsNullOrWhiteSpace(value)).Select(CaseIntentId);
        var combined = state.CaseIntents.Concat(hashed).Distinct(StringComparer.Ordinal).ToArray();
        if (combined.Length > 64) state.CaseTrackingIncomplete = true;
        state.CaseIntents = combined.Take(64).ToArray();
        state.CaseState = state.CaseTrackingIncomplete ? WorkflowLegState.Degraded :
            state.CaseIntents.Length == 0 ? WorkflowLegState.Succeeded : WorkflowLegState.Deferred;
    }

    /// <summary>
    /// 一次更新內依序套用 <see cref="RecordCaseIntents"/> 與 <see cref="RecordCaseResults"/> 的同一段邏輯
    /// （沒有任何案件的主機日：兩次的輸入都是空集合，合成一次讀改寫）。
    /// </summary>
    public HostDayWorkflowState RecordCaseIntentsAndResults(long hostId, DateTime date, IEnumerable<string> intents,
        IEnumerable<string> expectedIntents, IEnumerable<string> deliveredIntents, IEnumerable<string> failedIntents,
        HostDayWorkflowVersion? expectedVersion = null) =>
        store.Update(hostId, date, state =>
        {
            ApplyCaseIntents(state, intents, expectedVersion);
            ApplyCaseResults(state, expectedIntents, deliveredIntents, failedIntents, expectedVersion);
        });

    public HostDayWorkflowState RecordCaseDelivery(long hostId, DateTime date, bool delivered) =>
        store.Update(hostId, date, state =>
        {
            if (delivered)
            {
                state.CaseDeliveredIntents = Merge(state.CaseDeliveredIntents, state.CaseIntents, 64);
                state.CaseFailedIntents = [];
                state.CaseState = state.CaseTrackingIncomplete ? WorkflowLegState.Degraded : WorkflowLegState.Succeeded;
            }
            else
            {
                if (state.CaseIntents.Length == 0)
                {
                    state.CaseTrackingIncomplete = true;
                    state.CaseState = WorkflowLegState.Degraded;
                    return;
                }
                state.CaseFailedIntents = Merge(state.CaseFailedIntents,
                    state.CaseIntents.Except(state.CaseDeliveredIntents, StringComparer.Ordinal), 64);
                state.CaseState = state.CaseFailedIntents.Length > 0 ? WorkflowLegState.Failed :
                    state.CaseIsComplete ? WorkflowLegState.Succeeded : WorkflowLegState.Deferred;
            }
        });

    public HostDayWorkflowState RecordCaseResults(long hostId, DateTime date,
        IEnumerable<string> expectedIntents, IEnumerable<string> deliveredIntents, IEnumerable<string> failedIntents, HostDayWorkflowVersion? expectedVersion = null) =>
        store.Update(hostId, date, state => ApplyCaseResults(state, expectedIntents, deliveredIntents, failedIntents, expectedVersion));

    private static void ApplyCaseResults(HostDayWorkflowState state,
        IEnumerable<string> expectedIntents, IEnumerable<string> deliveredIntents, IEnumerable<string> failedIntents, HostDayWorkflowVersion? expectedVersion)
    {
        if (expectedVersion != null && !MatchesVersion(state, expectedVersion)) return;
        state.CasePlanClosed = true;
        var expected = expectedIntents.Where(value => !string.IsNullOrWhiteSpace(value)).Select(CaseIntentId).ToArray();
        var delivered = deliveredIntents.Where(value => !string.IsNullOrWhiteSpace(value)).Select(CaseIntentId).ToHashSet(StringComparer.Ordinal);
        var failed = failedIntents.Where(value => !string.IsNullOrWhiteSpace(value)).Select(CaseIntentId).ToHashSet(StringComparer.Ordinal);
        var combined = state.CaseIntents.Concat(expected).Distinct(StringComparer.Ordinal).ToArray();
        if (combined.Length > 64 || delivered.Count > 64 || failed.Count > 64) state.CaseTrackingIncomplete = true;
        state.CaseIntents = combined.Take(64).ToArray();
        var expectedSet = state.CaseIntents.ToHashSet(StringComparer.Ordinal);
        var deliveredNow = delivered.Where(expectedSet.Contains).Except(failed, StringComparer.Ordinal).ToArray();
        state.CaseDeliveredIntents = Merge(state.CaseDeliveredIntents, deliveredNow, 64);
        state.CaseFailedIntents = Merge(state.CaseFailedIntents.Except(deliveredNow, StringComparer.Ordinal),
            failed.Where(expectedSet.Contains).Except(state.CaseDeliveredIntents, StringComparer.Ordinal), 64);
        state.CaseState = state.CaseTrackingIncomplete ? WorkflowLegState.Degraded : state.CaseFailedIntents.Length > 0 ? WorkflowLegState.Failed :
            state.CaseIsComplete ? WorkflowLegState.Succeeded : WorkflowLegState.Deferred;
    }

    public HostDayWorkflowState RecordDispatchOutcome(long hostId, DateTime date, NightlyDispatchItemOutcome outcome, HostDayWorkflowVersion? expectedVersion = null)
    {
        if (outcome.Outcome == "delivered")
            return RecordCaseResults(hostId, date, [outcome.SignatureKey], [outcome.SignatureKey], [], expectedVersion);
        if (outcome.Outcome == "failed")
            return RecordCaseResults(hostId, date, [outcome.SignatureKey], [], [outcome.SignatureKey], expectedVersion);
        return store.Update(hostId, date, state =>
        {
            if (expectedVersion != null && !MatchesVersion(state, expectedVersion)) return;
            var intent = CaseIntentId(outcome.SignatureKey);
            if (!state.CaseIntents.Contains(intent, StringComparer.Ordinal))
            {
                if (state.CaseIntents.Length >= 64) { state.CaseTrackingIncomplete = true; return; }
                state.CaseIntents = state.CaseIntents.Append(intent).ToArray();
            }
            if (outcome.Outcome == "skipped")
            {
                state.CaseSkippedIntents = Merge(state.CaseSkippedIntents, [intent], 64);
                state.CaseFailedIntents = state.CaseFailedIntents.Where(value => value != intent).ToArray();
            }
            var reason = outcome.Reason ?? "unknown-disposition";
            state.CaseDispositionReasons[intent] = reason.Length <= 128 ? reason : reason[..128];
            state.CaseState = state.CaseTrackingIncomplete ? WorkflowLegState.Degraded :
                state.CaseFailedIntents.Length > 0 ? WorkflowLegState.Failed :
                state.CaseIsComplete ? WorkflowLegState.Succeeded : WorkflowLegState.Deferred;
        });
    }

    public HostDayWorkflowState RecordCases(long hostId, DateTime date, IEnumerable<string> intents, bool delivered)
    {
        RecordCaseIntents(hostId, date, intents);
        return RecordCaseDelivery(hostId, date, delivered);
    }

    public HostDayWorkflowState RecordMail(long hostId, DateTime date, IEnumerable<string> intents,
        IReadOnlyDictionary<string, IReadOnlyCollection<string>> expectedParts,
        IEnumerable<string> deliveredParts, IEnumerable<string> failedParts, HostDayWorkflowVersion? expectedVersion = null) =>
        // 內容沒變就不寫（工作流的 UpdatedAt 沒有讀取端）：郵件收尾每趟對已接受的收據重投影，多數時候是同一份內容
        store.UpdateIfChanged(hostId, date, state =>
        {
            if (expectedVersion != null && !MatchesVersion(state, expectedVersion)) return;
            var incomingIntents = intents.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal).ToArray();
            // A host/day has one current content intent per lane. When a new intent arrives,
            // discard the prior intent for that lane before recording its expected parts. A
            // retry with the same intent keeps accepted receipts; a changed intent cannot
            // inherit receipts or failures from obsolete content.
            foreach (var intent in incomingIntents)
            {
                var separator = intent.IndexOf(':');
                if (separator <= 0 || intent[..separator] is not ("summary" or "urgent")) continue;
                var lanePrefix = intent[..(separator + 1)];
                foreach (var stale in state.MailIntents.Where(value => value.StartsWith(lanePrefix, StringComparison.Ordinal) && value != intent).ToArray())
                {
                    state.MailIntents = state.MailIntents.Where(value => value != stale).ToArray();
                    state.MailExpectedPartsByIntent.Remove(stale);
                    state.MailDeliveredPartsByIntent.Remove(stale);
                    state.MailFailedPartsByIntent.Remove(stale);
                }
            }
            var allIntents = state.MailIntents.Concat(incomingIntents).Distinct(StringComparer.Ordinal).ToArray();
            if (allIntents.Length > 4) state.MailTrackingIncomplete = true;
            state.MailIntents = allIntents.Take(4).ToArray();
            foreach (var (intent, expectedValues) in expectedParts.Where(pair => state.MailIntents.Contains(pair.Key, StringComparer.Ordinal)).Take(4))
            {
            var expected = expectedValues.Where(value => !string.IsNullOrWhiteSpace(value))
                    .Distinct(StringComparer.Ordinal).ToArray();
                if (expected.Length > 32)
                {
                    state.MailTrackingIncomplete = true;
                    expected = expected.Take(31).Append(intent + ":untracked-recipient-overflow").ToArray();
                }
                state.MailExpectedPartsByIntent[intent] = expected;
            }
            var activeIntents = state.MailIntents.ToHashSet(StringComparer.Ordinal);
            foreach (var key in state.MailExpectedPartsByIntent.Keys.Where(key => !activeIntents.Contains(key)).ToArray())
                state.MailExpectedPartsByIntent.Remove(key);
            foreach (var key in state.MailDeliveredPartsByIntent.Keys.Where(key => !activeIntents.Contains(key)).ToArray())
                state.MailDeliveredPartsByIntent.Remove(key);
            foreach (var key in state.MailFailedPartsByIntent.Keys.Where(key => !activeIntents.Contains(key)).ToArray())
                state.MailFailedPartsByIntent.Remove(key);
            var delivered = deliveredParts.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal).ToArray();
            var failed = failedParts.Where(value => !string.IsNullOrWhiteSpace(value) && !delivered.Contains(value, StringComparer.Ordinal))
                .Distinct(StringComparer.Ordinal).ToArray();
            foreach (var intent in state.MailIntents)
            {
                var expected = state.MailExpectedPartsByIntent.GetValueOrDefault(intent) ?? [];
            state.MailDeliveredPartsByIntent[intent] = Merge(
                    (state.MailDeliveredPartsByIntent.GetValueOrDefault(intent) ?? [])
                        .Where(part => expected.Contains(part, StringComparer.Ordinal)),
                        delivered.Where(part => expected.Contains(part, StringComparer.Ordinal)), 32);
                state.MailFailedPartsByIntent[intent] = Merge(
                    (state.MailFailedPartsByIntent.GetValueOrDefault(intent) ?? [])
                        .Where(part => expected.Contains(part, StringComparer.Ordinal)).Except(delivered, StringComparer.Ordinal),
                    failed.Where(part => expected.Contains(part, StringComparer.Ordinal)), 32);
            }
            state.MailDeliveredParts = state.MailIntents
                .SelectMany(intent => state.MailDeliveredPartsByIntent.GetValueOrDefault(intent) ?? [])
                .Distinct(StringComparer.Ordinal).Take(1).ToArray();
            state.MailFailedParts = state.MailIntents
                .SelectMany(intent => state.MailFailedPartsByIntent.GetValueOrDefault(intent) ?? [])
                .Distinct(StringComparer.Ordinal).Take(1).ToArray();
        });

    /// <summary>Replace the evaluated recipient/content parts for one mail lane. SMTP receipts for identical
    /// parts survive retries; removed recipients or changed content no longer count toward this version.</summary>
    public HostDayWorkflowState ReplaceMailPlan(long hostId, DateTime date, string lane,
        IReadOnlyDictionary<string, IReadOnlyCollection<string>> expectedParts, HostDayWorkflowVersion version) =>
        store.Update(hostId, date, state => ApplyReplaceMailPlan(state, lane, expectedParts, version));

    /// <summary>
    /// 郵件收尾專用的 <see cref="ReplaceMailPlan"/>：計畫內容（意圖、預期部分、已送與失敗部分、追蹤不完整旗標）沒有改變時，
    /// 保留原本的結案旗標與原因而不寫入。只供緊接著會呼叫 <see cref="CloseMailPlanIfChanged"/> 的收尾流程使用——
    /// 結案會依計畫內容重新算出結案旗標與原因，與先設成未結案再結案的最終狀態相同。
    /// 例外路徑的差異：兩步之間若擲例外而沒走到結案，逐步呼叫會留下「未結案」，這裡保留原本的結案狀態
    /// （下一趟收尾會照常重算）。
    /// </summary>
    /// <param name="legacyPartMap">
    /// 升級相容（郵件內容指紋改用 <see cref="HostDayWorkflowFingerprint.ForMailContent"/>）：帳本裡這個通道只有別的意圖、
    /// 沒有本次的意圖時才呼叫，傳入那個舊意圖；呼叫端判定它是同一份信件內容的舊算法意圖就回傳「舊部分 → 新部分」對照，
    /// 舊意圖的已收與失敗部分接到新意圖上（否則只用信箱收信的已寄主機日會從完成退回未完成）；不是就回 null。
    /// 升級滿 14 天郵件回望期後可移除（同 <c>LegacyKeySent</c>）。
    /// </param>
    public HostDayWorkflowState ReplaceMailPlanIfChanged(long hostId, DateTime date, string lane,
        IReadOnlyDictionary<string, IReadOnlyCollection<string>> expectedParts, HostDayWorkflowVersion version,
        Func<string, IReadOnlyDictionary<string, string>?>? legacyPartMap = null) =>
        store.UpdateIfChanged(hostId, date, state =>
        {
            var closed = state.MailPlanClosed;
            var reason = state.MailPlanReason;
            var before = JsonSerializer.Serialize(state, LfJsonOptions.Pretty);
            CarryOverLegacyMailIntent(state, lane, expectedParts, version, legacyPartMap);
            ApplyReplaceMailPlan(state, lane, expectedParts, version);
            var replaced = (state.MailPlanClosed, state.MailPlanReason);
            state.MailPlanClosed = closed;
            state.MailPlanReason = reason;
            if (StringComparer.Ordinal.Equals(before, JsonSerializer.Serialize(state, LfJsonOptions.Pretty))) return;
            (state.MailPlanClosed, state.MailPlanReason) = replaced;
        });

    /// <summary>把同一份信件內容的舊算法意圖改名成本次意圖，已收與失敗部分依對照換成新部分（見 <see cref="ReplaceMailPlanIfChanged"/>）。</summary>
    private static void CarryOverLegacyMailIntent(HostDayWorkflowState state, string lane,
        IReadOnlyDictionary<string, IReadOnlyCollection<string>> expectedParts, HostDayWorkflowVersion version,
        Func<string, IReadOnlyDictionary<string, string>?>? legacyPartMap)
    {
        if (legacyPartMap == null || !MatchesVersion(state, version)) return;
        var prefix = lane + ":";
        var current = expectedParts.Keys.FirstOrDefault(key => key.StartsWith(prefix, StringComparison.Ordinal));
        if (current == null || state.MailIntents.Contains(current, StringComparer.Ordinal)) return;
        foreach (var legacy in state.MailIntents.Where(intent => intent.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
        {
            var map = legacyPartMap(legacy);
            if (map == null) continue;
            string[] Remap(string[]? parts) => (parts ?? []).Where(map.ContainsKey).Select(part => map[part])
                .Distinct(StringComparer.Ordinal).ToArray();
            state.MailIntents = state.MailIntents.Select(intent => intent == legacy ? current : intent).ToArray();
            state.MailDeliveredPartsByIntent[current] = Remap(state.MailDeliveredPartsByIntent.GetValueOrDefault(legacy));
            state.MailFailedPartsByIntent[current] = Remap(state.MailFailedPartsByIntent.GetValueOrDefault(legacy));
            state.MailExpectedPartsByIntent.Remove(legacy);
            state.MailDeliveredPartsByIntent.Remove(legacy);
            state.MailFailedPartsByIntent.Remove(legacy);
            return;
        }
    }

    private static void ApplyReplaceMailPlan(HostDayWorkflowState state, string lane,
        IReadOnlyDictionary<string, IReadOnlyCollection<string>> expectedParts, HostDayWorkflowVersion version)
    {
        if (!MatchesVersion(state, version)) return;
        var prefix = lane + ":";
        var previous = state.MailIntents.Where(intent => intent.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
        var replacements = expectedParts.Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal))
            .Take(4).ToDictionary(pair => pair.Key, pair => pair.Value
                .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal).Take(32).ToArray(), StringComparer.Ordinal);
        if (expectedParts.Count > 4 || expectedParts.Any(pair => pair.Value.Count > 32)) state.MailTrackingIncomplete = true;
        foreach (var intent in previous.Except(replacements.Keys, StringComparer.Ordinal))
        {
            state.MailIntents = state.MailIntents.Where(value => value != intent).ToArray();
            state.MailExpectedPartsByIntent.Remove(intent);
            state.MailDeliveredPartsByIntent.Remove(intent);
            state.MailFailedPartsByIntent.Remove(intent);
        }
        foreach (var (intent, expected) in replacements)
        {
            if (!state.MailIntents.Contains(intent, StringComparer.Ordinal))
            {
                if (state.MailIntents.Length >= 4) { state.MailTrackingIncomplete = true; continue; }
                state.MailIntents = state.MailIntents.Append(intent).ToArray();
            }
            state.MailExpectedPartsByIntent[intent] = expected;
            state.MailDeliveredPartsByIntent[intent] = (state.MailDeliveredPartsByIntent.GetValueOrDefault(intent) ?? [])
                .Where(expected.Contains).Distinct(StringComparer.Ordinal).Take(32).ToArray();
            state.MailFailedPartsByIntent[intent] = (state.MailFailedPartsByIntent.GetValueOrDefault(intent) ?? [])
                .Where(expected.Contains).Except(state.MailDeliveredPartsByIntent[intent], StringComparer.Ordinal)
                .Distinct(StringComparer.Ordinal).Take(32).ToArray();
        }
        state.MailPlanClosed = false;
        state.MailPlanReason = null;
    }

    public bool HasAcceptedMailPart(long hostId, DateTime date, HostDayWorkflowVersion version,
        string intent, string part)
    {
        var state = store.Get(hostId, date);
        return state != null && MatchesVersion(state, version) &&
            state.MailExpectedPartsByIntent.TryGetValue(intent, out var expected) && expected.Contains(part, StringComparer.Ordinal) &&
            state.MailDeliveredPartsByIntent.TryGetValue(intent, out var delivered) && delivered.Contains(part, StringComparer.Ordinal);
    }

    public HostDayWorkflowVersion? CaptureDeliveryVersion(long hostId, DateTime date, long parentRecordId)
        => CaptureDeliveryVersion(hostId, date, parentRecordId, out _);

    public HostDayWorkflowVersion? CaptureDeliveryVersion(long hostId, DateTime date, long parentRecordId,
        out bool recoveryWaiting)
    {
        var state = store.Get(hostId, date);
        recoveryWaiting = state is { IsRecoveryWaiting: true } && state.RecoveryWaitingRecordId == parentRecordId;
        return state is { Parent: WorkflowLegState.Succeeded, IsRecoveryWaiting: false } &&
            parentRecordId > 0 && state.ParentRecordId == parentRecordId
            ? new HostDayWorkflowVersion(parentRecordId, state.DecisionVersion) : null;
    }

    public HostDayWorkflowState CloseMailPlan(long hostId, DateTime date, HostDayWorkflowVersion version,
        IReadOnlyCollection<string> requiredLanes, string reason) =>
        store.Update(hostId, date, state => ApplyCloseMailPlan(state, version, requiredLanes, reason));

    private static void ApplyCloseMailPlan(HostDayWorkflowState state, HostDayWorkflowVersion version,
        IReadOnlyCollection<string> requiredLanes, string reason)
    {
        if (!MatchesVersion(state, version)) return;
        state.MailRequiredLanes = requiredLanes.Distinct(StringComparer.Ordinal).ToArray();
        var hasQualifiedParts = state.MailRequiredLanes.All(lane =>
            state.MailIntents.Where(intent => intent.StartsWith(lane + ":", StringComparison.Ordinal)).Any() &&
            state.MailIntents.Where(intent => intent.StartsWith(lane + ":", StringComparison.Ordinal)).All(intent =>
                state.MailExpectedPartsByIntent.TryGetValue(intent, out var expected) && expected.Length > 0));
        state.MailPlanClosed = state.MailRequiredLanes.Length == 0 || hasQualifiedParts;
        state.MailPlanReason = state.MailPlanClosed ? reason : "no-qualified-recipient-or-current-receipt";
    }

    /// <summary>
    /// 郵件收尾：一次更新內依序把「不需要的通道」換成空計畫、再結案（與 <see cref="ReplaceMailPlan"/>、
    /// <see cref="CloseMailPlan"/> 逐步呼叫同一段邏輯）。版本不符時不改任何東西；套用後內容與原本相同就不寫入。
    /// </summary>
    public HostDayWorkflowState CloseMailPlanIfChanged(long hostId, DateTime date, HostDayWorkflowVersion version,
        IReadOnlyCollection<string> requiredLanes, string reason) =>
        store.UpdateIfChanged(hostId, date, state =>
        {
            if (!MatchesVersion(state, version)) return;
            var empty = new Dictionary<string, IReadOnlyCollection<string>>();
            if (!requiredLanes.Contains("summary")) ApplyReplaceMailPlan(state, "summary", empty, version);
            if (!requiredLanes.Contains("urgent")) ApplyReplaceMailPlan(state, "urgent", empty, version);
            ApplyCloseMailPlan(state, version, requiredLanes, reason);
        });

    private static bool MatchesVersion(HostDayWorkflowState state, HostDayWorkflowVersion version) =>
        state.Parent == WorkflowLegState.Succeeded && !state.IsRecoveryWaiting &&
        state.ParentRecordId == version.ParentRecordId &&
        state.DecisionVersion == version.DecisionVersion;

    private static void ClearRecoveryWaiting(HostDayWorkflowState state)
    {
        // 等待期間沒有別的路徑改寫 PRTG 腿時，還原標記前的狀態（PRTG 腿由每日評估寫入；等待標記不改變它）。
        if (state.Prtg == WorkflowLegState.Waiting && state.PrtgFailure == state.RecoveryWaitingReason &&
            state.PrtgBeforeRecoveryWaiting is { } prior)
            state.Prtg = prior;
        state.PrtgBeforeRecoveryWaiting = null;
        state.RecoveryWaitingRecordId = null;
        state.RecoveryWaitingWriteRevision = null;
        state.RecoveryWaitingReason = null;
        state.RecoveryWaitingReportedCharacters = null;
        state.RecoveryWaitingCapturedAtUtc = null;
        state.PrtgFailure = null;
    }

    private static void ResetDelivery(HostDayWorkflowState state)
    {
        state.CaseIntents = []; state.CaseDeliveredIntents = []; state.CaseFailedIntents = []; state.CaseSkippedIntents = [];
        state.CaseDispositionReasons.Clear(); state.CasePlanClosed = false; state.CaseTrackingIncomplete = false; state.CaseState = WorkflowLegState.Waiting;
        state.MailIntents = []; state.MailRequiredLanes = []; state.MailExpectedPartsByIntent.Clear(); state.MailDeliveredPartsByIntent.Clear();
        state.MailFailedPartsByIntent.Clear(); state.MailDeliveredParts = []; state.MailFailedParts = [];
        state.MailTrackingIncomplete = false; state.MailPlanClosed = false; state.MailPlanReason = null;
    }

    public HostDayWorkflowState? Get(long hostId, DateTime date) => store.Get(hostId, date);

    /// <summary>一次讀多個主機日的工作流（見 <see cref="HostDayWorkflowStore.GetMany"/>）。</summary>
    public Dictionary<(long HostId, DateTime Date), HostDayWorkflowState> GetMany(IEnumerable<(long HostId, DateTime Date)> keys) =>
        store.GetMany(keys);

    public bool IsRecoveryWaiting(long hostId, DateTime date, long recordId)
    {
        var state = store.Get(hostId, date);
        return state is { IsRecoveryWaiting: true } && state.RecoveryWaitingRecordId == recordId;
    }

    public bool MarkRecoveryWaiting(WorkflowRecoveryWaitingHostDay waiting) =>
        waiting.HostId > 0 && store.TryMarkRecoveryWaiting(waiting.HostId, waiting.Date, waiting.RecordId,
            waiting.CapturedWriteRevision, waiting.CapturedAtUtc, waiting.ReasonCode,
            waiting.ReportedPayloadCharacters);

    /// <summary>
    /// Recovery variant: one host-day mutation fenced by the exact SQL parent revision.
    /// 帶 <paramref name="backfill"/> 時，父紀錄沒變、但追蹤狀態被重設成待補的主機日依已持久化的逐日評估結果補回
    /// （<see cref="TryBackfillTracking"/>）；補回筆數累計在 <paramref name="backfill"/>。
    /// </summary>
    internal bool ReconcileAuthorityRecord(LogForesight.Core.Models.DailyAnalysisRecord record,
        long capturedWriteRevision, bool prtgEnabled, bool aiEnabled, PrtgTrackingBackfill? backfill = null)
    {
        if (record.HostId <= 0 || record.RecordId <= 0) return false;
        var backfilled = false;
        var applied = store.TryUpdateForRecovery(record.HostId, record.Date, record.RecordId, capturedWriteRevision, state =>
        {
            if (state.RecoveryWaitingRecordId == record.RecordId &&
                state.RecoveryWaitingWriteRevision is { } waitingRevision && waitingRevision <= capturedWriteRevision)
                ClearRecoveryWaiting(state);
            if (IsRecoveryStateCurrent(state, record, prtgEnabled, aiEnabled))
            {
                // 只在父紀錄這一輪沒被改動時補回：剛被判定為已變更的主機日要等真正的取數趟重做
                if (backfill != null && prtgEnabled) backfilled = TryBackfillTracking(state, record, backfill);
                return;
            }
            if (record.LatestNetiqAttemptStatus == NetiqAttemptStatus.Failed)
                ApplyRecoveredParentFailure(state, record);
            else
                ApplyRecoveredParentSuccess(state, record, prtgEnabled, aiEnabled);

            // PRTG 腿由每日評估直接寫入（PrtgDailyPipeline）；恢復校正停用與由父紀錄決定的腿，
            // 並在狀態已是現況時依已持久化的逐日評估結果補回被重設的腿（TryBackfillTracking）。
            if (record.LatestNetiqAttemptStatus != NetiqAttemptStatus.Failed)
            {
                if (!prtgEnabled)
                {
                    // 全站停用一律是不帶原因的停用：啟用期間留下的「不適用」原因不得殘留
                    if (state.Prtg != WorkflowLegState.Disabled || state.PrtgFailure != null)
                        ApplyRecoveredPrtg(state, WorkflowLegState.Disabled, false, null, null, null);
                }
                else if (ExpectedParentDecidedPrtg(state, record) is { } decided)
                    ApplyRecoveredPrtg(state, decided.Leg, false, null, null, decided.Reason);
                else if (state.PrtgDecidedByParent)
                    ReleaseParentDecidedPrtg(state);
            }

            ApplyRecoveredAi(state, record, aiEnabled);
        });
        if (applied && backfilled) backfill!.Backfilled++;
        return applied;
    }

    /// <summary>補回的案件意圖處置原因：追蹤紀錄不是分析當下留下的（案件掛接與派工當時已做過）。</summary>
    public const string TrackingResetReason = "tracking_reset";

    /// <summary>
    /// 父紀錄沒變、追蹤狀態卻被重設的主機日（工作流在取數趟之外看到父紀錄「變了」而重設 PRTG 腿與案件腿）：
    /// 該資料日的 PRTG 評估已持久化為完成時，把 PRTG 腿補成成功；案件腿以目前紀錄的問題鍵記為略過
    /// （原因 <see cref="TrackingResetReason"/>）——案件掛接與派工在分析當下已同步做完，這裡不建案、不派工。
    /// 不推進 <c>DecisionVersion</c>，不動 AI 腿與郵件腿。
    /// <c>DecisionVersion</c> 為 1 且案件計畫未結的待補是分析當下沒跑完（案件可能沒掛接），不補；案件計畫已結的照補
    /// （例：等父紀錄後由帳本就地回寫 NetIQ 嘗試狀態而被放開的腿，版本仍是 1）；30 分鐘內更新過的避開正在執行的取數趟。
    /// </summary>
    private static bool TryBackfillTracking(HostDayWorkflowState state,
        LogForesight.Core.Models.DailyAnalysisRecord record, PrtgTrackingBackfill backfill)
    {
        if (record.PrtgApplicability() != LogForesight.Core.Models.PrtgApplicability.Applicable ||
            state.Parent != WorkflowLegState.Succeeded || state.Prtg != WorkflowLegState.Waiting ||
            state.PrtgFailure != null || state.PrtgAttemptAtUtc != null || (state.DecisionVersion <= 1 && !state.CasePlanClosed) ||
            backfill.NowLocal - state.UpdatedAt <= PrtgTrackingBackfill.QuietPeriod ||
            !backfill.DayEvaluated(record.Date.Date)) return false;

        ApplyRecoveredPrtg(state, WorkflowLegState.Succeeded, evidenceReady: true, null, backfill.NowLocal, null);
        if (!state.CasePlanClosed)
        {
            var keys = (record.TopIssues ?? []).Select(IssueSignatureKey.For).Distinct(StringComparer.Ordinal).ToArray();
            ApplyCaseIntents(state, keys, null);
            foreach (var intent in keys.Select(CaseIntentId).Where(state.CaseIntents.Contains))
            {
                state.CaseSkippedIntents = Merge(state.CaseSkippedIntents, [intent], 64);
                state.CaseDispositionReasons[intent] = TrackingResetReason;
            }
            state.CaseState = state.CaseTrackingIncomplete ? WorkflowLegState.Degraded :
                state.CaseIsComplete ? WorkflowLegState.Succeeded : WorkflowLegState.Deferred;
        }
        return true;
    }

    private static void ApplyRecoveredParentFailure(HostDayWorkflowState state,
        LogForesight.Core.Models.DailyAnalysisRecord record)
    {
        state.HostName = record.Host;
        state.ParentRunId = null;
        state.Parent = WorkflowLegState.Failed;
        state.ParentRecordId = record.RecordId;
        state.ParentCompletedAt = DateTime.Now;
        state.DecisionFingerprint = HostDayWorkflowFingerprint.ForRecord(record);
        state.ParentEventCount = Math.Max(0, record.AuditEventCount);
        state.DecisionVersion++;
        ResetDelivery(state);
        state.Prtg = WorkflowLegState.Waiting;
        state.PrtgFailure = null;
        state.PrtgAttemptAtUtc = null;
        state.Ai = WorkflowLegState.Waiting;
        state.AiInputVersion = null;
        state.AiResultVersion = null;
        state.AiFailure = null;
        state.PrtgFingerprint = null;
        ClearPrtgEvidenceDeadline(state);
        state.PrtgEvidenceVersion = 0;
    }

    private static void ApplyRecoveredParentSuccess(HostDayWorkflowState state,
        LogForesight.Core.Models.DailyAnalysisRecord record, bool prtgEnabled, bool aiEnabled)
    {
        var fingerprint = HostDayWorkflowFingerprint.ForParentRecord(record);
        var parentAt = record.LatestNetiqAttemptAtUtc is { } instant
            ? instant.Kind == DateTimeKind.Utc ? instant.ToLocalTime() : instant : (DateTime?)null;
        state.HostName = record.Host;
        state.ParentRunId = record.LatestNetiqAttemptAtUtc?.ToString("O");
        var identityChanged = state.ParentRecordId != record.RecordId;
        state.ParentRecordId = record.RecordId;
        state.Parent = WorkflowLegState.Succeeded;
        state.ParentEventCount = Math.Max(0, record.AuditEventCount);
        var changed = identityChanged || !(StringComparer.Ordinal.Equals(state.DecisionFingerprint, fingerprint)
            || HostDayWorkflowFingerprint.LegacyParentFingerprints(record).Contains(state.DecisionFingerprint, StringComparer.Ordinal));
        if (changed) state.ParentCompletedAt = parentAt;
        else if (state.ParentCompletedAt == null && parentAt.HasValue) state.ParentCompletedAt = parentAt;
        state.DecisionFingerprint = fingerprint;
        if (!changed) return;
        state.DecisionVersion = Math.Max(1, state.DecisionVersion + 1);
        ResetDelivery(state);
        state.PrtgFailure = null;
        state.PrtgAttemptAtUtc = null;
        ClearPrtgEvidenceDeadline(state);
        state.Prtg = !prtgEnabled ? WorkflowLegState.Disabled : state.PrtgFingerprint is null ? WorkflowLegState.Waiting : state.Prtg;
        if (!prtgEnabled) state.PrtgEvidenceReadyAt = state.ParentCompletedAt;
        state.SupplementDueAt = null;
        if (prtgEnabled && state.PrtgEvidenceReadyAt is { } evidenceAt)
            state.SupplementDueAt = (state.ParentCompletedAt > evidenceAt ? state.ParentCompletedAt : evidenceAt) + SupplementGrace;
        state.Ai = aiEnabled ? WorkflowLegState.Waiting : WorkflowLegState.Disabled;
        state.AiInputVersion = null;
        state.AiResultVersion = null;
        state.AiFailure = null;
    }

    /// <summary>腿的原因代碼：失敗、降級、待補帶原因；停用只帶「不適用」（全站未啟用的停用沒有原因）。</summary>
    private static string? PrtgFailureFor(WorkflowLegState result, string? failure) =>
        result is WorkflowLegState.Failed or WorkflowLegState.Degraded or WorkflowLegState.Waiting ? failure
        : result == WorkflowLegState.Disabled && failure == HostDayWorkflowState.PrtgNotApplicableReason ? failure : null;

    private static void ApplyRecoveredPrtg(HostDayWorkflowState state, WorkflowLegState result, bool evidenceReady,
        string? evidenceFingerprint, DateTime? now, string? failure)
    {
        var instant = now ?? DateTime.Now;
        state.PrtgAttemptAtUtc = DateTime.UtcNow;
        state.PrtgFailure = PrtgFailureFor(result, failure);
        if (result == WorkflowLegState.Waiting && !evidenceReady)
        {
            if (state.PrtgFingerprint != null || state.PrtgEvidenceReadyAt != null || state.Prtg is WorkflowLegState.Succeeded or WorkflowLegState.Degraded)
            {
                state.DecisionVersion++;
                ResetDelivery(state);
                if (state.Ai != WorkflowLegState.Disabled) state.Ai = WorkflowLegState.Waiting;
                state.AiInputVersion = null;
                state.AiResultVersion = null;
                state.AiFailure = null;
            }
            state.PrtgFingerprint = null;
            ClearPrtgEvidenceDeadline(state);
        }
        if (evidenceFingerprint != null && !StringComparer.Ordinal.Equals(state.PrtgFingerprint, evidenceFingerprint))
        {
            state.PrtgFingerprint = evidenceFingerprint;
            state.PrtgEvidenceVersion++;
            state.DecisionVersion++;
            ResetDelivery(state);
            if (state.Ai != WorkflowLegState.Disabled) state.Ai = WorkflowLegState.Waiting;
            state.AiInputVersion = null;
            state.AiResultVersion = null;
            state.AiFailure = null;
        }
        state.Prtg = result;
        if (evidenceReady)
        {
            state.PrtgEvidenceReadyAt ??= instant;
            if (state.ParentCompletedAt is { } parentAt)
                state.SupplementDueAt ??= (parentAt > state.PrtgEvidenceReadyAt.Value ? parentAt : state.PrtgEvidenceReadyAt.Value) + SupplementGrace;
        }
    }

    private static void ApplyRecoveredAi(HostDayWorkflowState state,
        LogForesight.Core.Models.DailyAnalysisRecord record, bool aiEnabled)
    {
        if (record.AiAnalyzed)
        {
            state.Ai = WorkflowLegState.Succeeded;
            state.AiInputVersion = state.DecisionVersion;
            state.AiResultVersion = state.DecisionVersion;
            state.AiFailure = null;
            return;
        }
        var candidate = aiEnabled && !record.DetailPruned && record.RiskLevel != RiskLevels.Low;
        if (candidate)
        {
            var running = state.Ai == WorkflowLegState.Running && state.AiInputVersion == state.DecisionVersion;
            if (!running) state.Ai = WorkflowLegState.Waiting;
            state.AiInputVersion = state.DecisionVersion;
            state.AiResultVersion = null;
            if (!running) state.AiFailure = null;
            return;
        }
        state.Ai = WorkflowLegState.Disabled;
        state.AiInputVersion = null;
        state.AiResultVersion = null;
        state.AiFailure = null;
    }

    /// <summary>
    /// 父紀錄的適用性決定 PRTG 腿時，腿應該是什麼（<see cref="LogForesight.Core.Models.DailyAnalysisRecord.PrtgApplicability"/>）；
    /// null＝適用，腿由該日 PRTG 評估結果決定（每日評估寫入，或復原依持久化的逐日評估補回）。詳情已清除且腿已有結果（成功、停用）的維持原狀。
    /// </summary>
    internal static (WorkflowLegState Leg, string Reason)? ExpectedParentDecidedPrtg(HostDayWorkflowState state,
        LogForesight.Core.Models.DailyAnalysisRecord record) => record.PrtgApplicability() switch
    {
        LogForesight.Core.Models.PrtgApplicability.AwaitingParent =>
            (WorkflowLegState.Waiting, HostDayWorkflowState.PrtgAwaitingParentReason),
        LogForesight.Core.Models.PrtgApplicability.NotApplicable when record.DetailPruned &&
            state.Prtg is WorkflowLegState.Succeeded or WorkflowLegState.Disabled &&
            state.PrtgFailure != HostDayWorkflowState.PrtgNotApplicableReason => null,
        LogForesight.Core.Models.PrtgApplicability.NotApplicable =>
            (WorkflowLegState.Disabled, HostDayWorkflowState.PrtgNotApplicableReason),
        _ => null
    };

    /// <summary>
    /// 父紀錄已變成適用（例：NetIQ 重查成功）而腿還留著由父紀錄決定的狀態：放回不帶原因、沒有嘗試時間的等待，交給該日 PRTG 評估
    /// （每日管線，或復原依持久化的逐日評估補回——補回要求沒有嘗試時間）。腿原本是等待或停用、沒有評估指紋，不推進版本。
    /// </summary>
    private static void ReleaseParentDecidedPrtg(HostDayWorkflowState state)
    {
        state.Prtg = WorkflowLegState.Waiting;
        state.PrtgFailure = null;
        state.PrtgAttemptAtUtc = null;
    }

    private static bool IsRecoveryStateCurrent(HostDayWorkflowState state,
        LogForesight.Core.Models.DailyAnalysisRecord record, bool prtgEnabled, bool aiEnabled)
    {
        var failed = record.LatestNetiqAttemptStatus == NetiqAttemptStatus.Failed;
        var fingerprint = failed ? HostDayWorkflowFingerprint.ForRecord(record) : HostDayWorkflowFingerprint.ForParentRecord(record);
        if (state.Parent != (failed ? WorkflowLegState.Failed : WorkflowLegState.Succeeded) ||
            state.ParentRecordId != record.RecordId ||
            (!failed && state.ParentRunId != record.LatestNetiqAttemptAtUtc?.ToString("O")) ||
            state.ParentEventCount != Math.Max(0, record.AuditEventCount) ||
            state.HostName != record.Host || !StringComparer.Ordinal.Equals(state.DecisionFingerprint, fingerprint)) return false;
        if (failed) return state.Prtg == WorkflowLegState.Waiting && state.Ai == WorkflowLegState.Waiting &&
            state.PrtgFingerprint == null && state.PrtgEvidenceReadyAt == null &&
            state.MailIntents.Length == 0 && state.CaseIntents.Length == 0;
        if (!prtgEnabled)
        {
            if (state.Prtg != WorkflowLegState.Disabled || state.PrtgFailure != null) return false;
        }
        else if (ExpectedParentDecidedPrtg(state, record) is { } decided)
        {
            if (state.Prtg != decided.Leg || state.PrtgFailure != decided.Reason) return false;
        }
        else if (state.PrtgDecidedByParent) return false;
        var candidate = aiEnabled && !record.DetailPruned && record.RiskLevel != RiskLevels.Low;
        if (record.AiAnalyzed) return state.Ai == WorkflowLegState.Succeeded && state.AiInputVersion == state.DecisionVersion && state.AiResultVersion == state.DecisionVersion;
        if (candidate) return state.Ai is (WorkflowLegState.Waiting or WorkflowLegState.Running) &&
            state.AiInputVersion == state.DecisionVersion && state.AiResultVersion == null;
        return state.Ai == WorkflowLegState.Disabled && state.AiInputVersion == null && state.AiResultVersion == null;
    }

    private static void ClearPrtgEvidenceDeadline(HostDayWorkflowState state)
    {
        state.PrtgEvidenceReadyAt = null;
        state.SupplementDueAt = null;
        if (state.Prtg == WorkflowLegState.Overdue) state.Prtg = WorkflowLegState.Waiting;
    }

    private static string[] Merge(IEnumerable<string> existing, IEnumerable<string> added, int limit = 256)
    {
        var values = existing.Concat(added).Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.Ordinal).Take(limit + 1).ToArray();
        if (values.Length > limit)
            throw new ArgumentOutOfRangeException(nameof(added), "A host-day workflow identity set exceeded its bounded size.");
        return values;
    }

    private static string[] MergeLatest(IEnumerable<string> existing, IEnumerable<string> added, int limit) => Merge(existing, added, limit);

    private static bool IsSha256(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);

    internal static string CaseIntentId(string value) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}

public static class HostDayWorkflowFingerprint
{
    /// <summary>
    /// 父紀錄指紋。分析當下拿記憶體裡的完整紀錄算一次，AI 排程與工作流復原拿資料庫讀回的紀錄再算一次，兩次必須相同——
    /// 否則已完成的 PRTG 腿會被當成「父紀錄變了」重設回等待、整體停在「PRTG 待補」。
    /// 所以一律以精簡投影（<see cref="LogForesight.Core.Persistence.RecordStorageShaper.Compact"/>）計算、與風險等級無關：
    /// 低風險日寫入時會精簡，而同一筆的風險等級會在寫入後跨界，內容形狀因此不能進指紋。
    /// NetIQ 嘗試狀態與時間也不進指紋：批次結束時帳本會對非成功的主機日回寫這兩欄（時間與分析當下不同），
    /// 放進來就是內容沒變也被當成父紀錄改變。嘗試失敗由 <c>LatestNetiqAttemptStatus == "failed"</c> 另走失敗路徑，不靠指紋。
    /// </summary>
    public static string ForParentRecord(LogForesight.Core.Models.DailyAnalysisRecord record) =>
        ParentFingerprint(LogForesight.Core.Persistence.RecordStorageShaper.Compact(record), record.RecordId, includeAttempt: false);

    /// <summary>
    /// 舊算法的指紋，只供還原路徑辨認升級前存下的列，不得用來寫入新列。依新到舊：
    /// [0] 精簡投影＋嘗試欄位；[1] 直接以傳入內容計算＋嘗試欄位（中風險以上的列資料庫內容是完整的）。
    /// 對得上任一個就不算父紀錄改變，並順手換成 <see cref="ForParentRecord"/> 的值。
    /// 涵蓋 1.0.76.2 以前與 1.0.77.3 以後的算法；1.0.77.0～77.2 的精簡投影不含已抑制告警，未列入——
    /// 從這三個版本直接升級的站台，帶已抑制告警的中風險以上主機日會被當成父紀錄改變，PRTG 腿重設一次後自行補回。
    /// </summary>
    public static IReadOnlyList<string> LegacyParentFingerprints(LogForesight.Core.Models.DailyAnalysisRecord record) =>
    [
        ParentFingerprint(LogForesight.Core.Persistence.RecordStorageShaper.Compact(record), record.RecordId, includeAttempt: true),
        ParentFingerprint(record, record.RecordId, includeAttempt: true)
    ];

    /// <summary>精簡投影不帶 RecordId（由資料列決定），身分由呼叫端從原物件取</summary>
    private static string ParentFingerprint(LogForesight.Core.Models.DailyAnalysisRecord record, long recordId, bool includeAttempt)
    {
        var input = JsonSerializer.Serialize(new
        {
            RecordId = recordId,
            record.HostId,
            record.Host,
            Date = record.Date.Date,
            record.LogSource,
            LatestNetiqAttemptStatus = includeAttempt ? record.LatestNetiqAttemptStatus : null,
            LatestNetiqAttemptAtUtc = includeAttempt ? record.LatestNetiqAttemptAtUtc : null,
            record.AuditEventCount,
            record.ErrorCount,
            record.WarningCount,
            record.DataIncomplete,
            record.SecurityLogAvailable,
            record.ChannelsRead,
            record.TrendAlerts,
            CorrelationAlerts = record.CorrelationAlerts.Where(text => !LogForesight.Core.Analysis.PrtgCorroboration.OwnsCorrelation(record, text)).ToArray(),
            record.SuppressedTrendAlerts,
            SuppressedCorrelationAlerts = record.SuppressedCorrelationAlerts.Where(text => !LogForesight.Core.Analysis.PrtgCorroboration.OwnsCorrelation(record, text)).ToArray(),
            record.UncoveredChecks,
            Issues = record.TopIssues.Where(issue => !PrtgFindingMapper.IsPrtg(issue)).ToArray()
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
    }

    public static string HashParts(IEnumerable<string?> parts) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", parts.Select(value => value ?? string.Empty)))));

    public static string PrtgInputFingerprint(LogForesight.Core.Models.DailyAnalysisRecord record) => HashParts([
        // 原為已移除的 PRTG manifest 指紋；保留空位讓既有紀錄的指紋值不變。
        (string?)null,
        PrtgFindingMapper.Fingerprint(record.TopIssues)
    ]);

    private static bool HasSha256(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    public static string ForRecord(LogForesight.Core.Models.DailyAnalysisRecord record) =>
        ForRecordWithIdentity(record, record.RecordId);

    /// <summary>
    /// 郵件去重用的內容指紋：與 <see cref="ForRecord"/> 同一份欄位，但排除與信件內容無關的狀態——
    /// AI 已分析、AI 待補、詳情已清除三個旗標固定為 false（AI 寫回只翻轉這些旗標），
    /// NetIQ 嘗試狀態與時間不納入（帳本在續跑每批開始與結束時就地回寫這兩欄，同 <see cref="ForParentRecord"/>）。
    /// 風險等級、問題清單、告警等仍納入。
    /// </summary>
    public static string ForMailContent(LogForesight.Core.Models.DailyAnalysisRecord record) =>
        ForRecordWithIdentity(record, record.RecordId, aiAnalyzed: false, aiPending: false, detailPruned: false,
            includeAttempt: false);

    /// <summary>
    /// 舊算法的郵件內容指紋（三個旗標用指定值、含 NetIQ 嘗試欄位），只供升級辨認舊鍵。
    /// 旗標全為 false 的那一組即上一版的 <see cref="ForMailContent"/>。升級滿 14 天回望期後可移除。
    /// </summary>
    public static string ForRecordWithFlags(LogForesight.Core.Models.DailyAnalysisRecord record,
        bool aiAnalyzed, bool aiPending, bool detailPruned) =>
        ForRecordWithIdentity(record, record.RecordId, aiAnalyzed, aiPending, detailPruned);

    /// <summary>
    /// 報告產生器的完整輸入：紀錄內容（SQL 身分歸零，供落庫前的草稿比對）、照原樣輸出的敘述欄位，以及報告說明（<see cref="LogForesight.Core.Models.DailyAnalysisRecord.ReportNotes"/>）。
    /// 報告說明只在有值時納入，沒有說明的紀錄指紋值與說明欄位出現前相同。
    /// </summary>
    public static string ForReportInput(LogForesight.Core.Models.DailyAnalysisRecord record) =>
        HashParts(record.ReportNotes is { Count: > 0 } notes
            ? [ForRecordWithIdentity(record, 0), JsonSerializer.Serialize(new[]
                {
                    record.Headline, record.Summary, record.TrendAssessment, record.Action, record.Brief
                }), JsonSerializer.Serialize(notes)]
            : [ForRecordWithIdentity(record, 0), JsonSerializer.Serialize(new[]
                {
                    record.Headline, record.Summary, record.TrendAssessment, record.Action, record.Brief
                })]);

    private static string ForRecordWithIdentity(LogForesight.Core.Models.DailyAnalysisRecord record, long recordId,
        bool? aiAnalyzed = null, bool? aiPending = null, bool? detailPruned = null, bool includeAttempt = true)
    {
        var input = JsonSerializer.Serialize(new
        {
            RecordId = recordId,
            record.HostId,
            record.Host,
            Date = record.Date.Date,
            record.LogSource,
            LatestNetiqAttemptStatus = includeAttempt ? record.LatestNetiqAttemptStatus : null,
            LatestNetiqAttemptAtUtc = includeAttempt ? record.LatestNetiqAttemptAtUtc : null,
            record.AuditEventCount,
            record.ErrorCount,
            record.WarningCount,
            record.TopIssues,
            record.TrendAlerts,
            record.CorrelationAlerts,
            record.SuppressedTrendAlerts,
            record.SuppressedCorrelationAlerts,
            record.RiskLevel,
            record.RiskBasis,
            record.RiskReview,
            // 原為已移除的 PRTG manifest 指紋；保留同名空欄讓既有紀錄的指紋值不變。
            PrtgEvidenceFingerprint = (string?)null,
            record.DataIncomplete,
            record.SecurityLogAvailable,
            record.ChannelsRead,
            record.UncoveredChecks,
            record.ScreenedTailCount,
            record.ScreeningNotes,
            AiAnalyzed = aiAnalyzed ?? record.AiAnalyzed,
            AiPending = aiPending ?? record.AiPending,
            DetailPruned = detailPruned ?? record.DetailPruned
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
    }
}
