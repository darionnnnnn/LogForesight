using LogForesight.Core.Service;

namespace LogForesight.Web.Services;

/// <summary>會讓背景服務暫時不向 PRTG 發請求的維護作業種類。</summary>
public enum PrtgExclusionKind
{
    /// <summary>結構同步執行中。</summary>
    StructureSync,
    /// <summary>手動歷史回填執行中。</summary>
    Backfill,
    /// <summary>取數執行正在跑 PRTG 階段。</summary>
    FetchPrtgPhase,
    /// <summary>環境探測執行中。</summary>
    EnvironmentProbe
}

/// <summary>
/// 「現在能不能向 PRTG 發請求」的互斥判定（快照服務與數值缺口補抓服務共用；docs/FEEDBACK-82-PLAN.md 定案 B-6）。
/// 只回答「哪一種維護作業在跑」，暫停文字與狀態代碼由各服務依自己的語境對應。
/// 判定順序固定：結構同步、手動回填、取數的 PRTG 階段、環境探測。
/// </summary>
public sealed class PrtgRequestExclusion
{
    private readonly SchedulerRunState _scheduler;
    private readonly PrtgStructureSyncService _structureSync;
    private readonly PrtgBackfillService _backfill;
    private readonly PrtgProbeRunState _probe;

    public PrtgRequestExclusion(
        SchedulerRunState scheduler, PrtgStructureSyncService structureSync, PrtgBackfillService backfill, PrtgProbeRunState probe)
    {
        _scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler));
        _structureSync = structureSync ?? throw new ArgumentNullException(nameof(structureSync));
        _backfill = backfill ?? throw new ArgumentNullException(nameof(backfill));
        _probe = probe ?? throw new ArgumentNullException(nameof(probe));
    }

    /// <summary>取數執行目前是否正在跑 PRTG 階段。</summary>
    public bool IsFetchRunningPrtgPhase()
    {
        if (!_scheduler.IsRunning) return false;
        if (_scheduler.PrtgCompleted) return false;
        // 只看 PRTG 軌的 phase：ProgressPhase 是 NetIQ 軌的，永遠不會以 prtg- 開頭
        var prtgPhase = _scheduler.PrtgProgressPhase;
        return prtgPhase != null && prtgPhase.StartsWith("prtg-", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>環境探測是否執行中。</summary>
    public bool IsProbeRunning() => _probe.Snapshot().IsRunning;

    /// <summary>
    /// 目前擋住 PRTG 請求的第一個作業；沒有則回 null。
    /// <paramref name="includeProbe"/> 為 false 時不看環境探測（快照的暫停判定本來就不含它，探測另有自己的處理）。
    /// </summary>
    public PrtgExclusionKind? Current(bool includeProbe = true)
    {
        if (_structureSync.IsRunning) return PrtgExclusionKind.StructureSync;
        if (_backfill.GetStatus().IsRunning) return PrtgExclusionKind.Backfill;
        if (IsFetchRunningPrtgPhase()) return PrtgExclusionKind.FetchPrtgPhase;
        if (includeProbe && IsProbeRunning()) return PrtgExclusionKind.EnvironmentProbe;
        return null;
    }
}
