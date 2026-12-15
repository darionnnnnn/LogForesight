using System.Diagnostics;
using LogForesight.Core;
using LogForesight.Core.Persistence;
using NLog;

namespace LogForesight.Web.Services;

/// <summary>
/// 站台心跳（docs/WEB-SPEC.md 健康頁「站台連續性」）：每 <see cref="SiteContinuity.HeartbeatInterval"/> 寫一次，
/// 啟動時與正常關機時各寫一次。停機與環境變更的判定在 <see cref="SiteContinuity.Beat"/>，這裡只負責呼叫與記錄。
/// 寫入失敗只記錄檔，服務繼續下一輪。時間一律取自注入的時鐘。
/// </summary>
public sealed class SiteContinuityHostedService : BackgroundService
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    private readonly SiteContinuityStore _store;
    private readonly TimeProvider _clock;
    private readonly DateTime _processStartedAt;
    private readonly Func<string> _machineName;
    private readonly Func<string> _timeZoneId;

    public SiteContinuityHostedService(StorageBackend backend, TimeProvider clock)
        : this(new SiteContinuityStore(backend.Blob(SiteContinuityStore.BlobKey)), clock,
            Process.GetCurrentProcess().StartTime, () => Environment.MachineName, () => TimeZoneInfo.Local.Id) { }

    internal SiteContinuityHostedService(SiteContinuityStore store, TimeProvider clock, DateTime processStartedAt,
        Func<string> machineName, Func<string> timeZoneId)
    {
        _store = store;
        _clock = clock;
        _processStartedAt = processStartedAt;
        _machineName = machineName;
        _timeZoneId = timeZoneId;
    }

    /// <summary>寫一次心跳；例外只記錄，不往外拋。</summary>
    internal void Beat()
    {
        try
        {
            foreach (var e in _store.Beat(_clock.LocalNow(), _processStartedAt, _machineName(), _timeZoneId()))
            {
                if (e.Kind == SiteContinuityEvent.KindDowntime)
                    Log.Warn($"站台停止執行 {(int)(e.Through - e.From).TotalMinutes} 分鐘（{e.From:yyyy-MM-dd HH:mm} 至 {e.Through:yyyy-MM-dd HH:mm}）");
                else
                    Log.Warn($"站台執行環境變更：{e.Detail}");
            }
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "站台心跳寫入失敗，下一輪再寫");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            Beat();
            try { await Task.Delay(SiteContinuity.HeartbeatInterval, _clock, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        Beat();   // 正常關機也寫一次：下次啟動算出的停機才是實際停了多久
    }
}
