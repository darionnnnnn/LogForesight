using System.Reflection;
using System.Text;
using LogForesight.Core;
using LogForesight.Core.Models;
using LogForesight.Core.Persistence;
using LogForesight.Core.Service;
using LogForesight.Web.Models.Dto;

namespace LogForesight.Web.Services;

/// <summary>單次 PRTG probe 的快照，供狀態 API 一次性讀出</summary>
public record PrtgProbeSnapshot(
    bool IsRunning, DateTime? StartedAt, DateTime? CompletedAt,
    bool? Success, string? LatestMessage, IReadOnlyList<string> Output,
    bool Cancelled = false);

/// <summary>
/// PRTG probe 的行程內單例執行狀態＋併發 1 的 gate。
/// </summary>
public class PrtgProbeRunState
{
    /// <summary>輸出保留的開頭行數；超過後只留最新 <see cref="OutputTailCapacity"/> 行並標出略過數（比照執行紀錄的頭 1500／尾 500）。</summary>
    internal const int OutputHeadLimit = 1500;
    internal const int OutputTailCapacity = 500;

    private readonly object _lock = new();
    // 回填、結構同步的逐裝置輸出隨範圍成長，3000 台時可達數十萬行；這是 singleton 且每次輪詢都複製整份，必須有界
    private readonly List<string> _output = new();
    private readonly Queue<string> _outputTail = new();
    private int _outputSkipped;

    private bool _isRunning;
    private DateTime? _startedAt;
    private DateTime? _completedAt;
    private bool? _success;
    private string? _latestMessage;

    private CancellationTokenSource? _cts;
    private bool _cancelled;

    /// <summary>最近一趟是否被使用者停止（新一趟開始時歸零）。</summary>
    public bool Cancelled
    {
        get { lock (_lock) return _cancelled; }
    }

    /// <summary>
    /// 搶執行權並建立本趟的取消來源。已在執行中回 false。
    /// </summary>
    public bool TryBeginRun(out CancellationToken token)
    {
        lock (_lock)
        {
            if (!TryBegin())
            {
                token = default;
                return false;
            }
            _cts = new CancellationTokenSource();
            _cancelled = false;
            token = _cts.Token;
            return true;
        }
    }

    /// <summary>要求停止進行中的探測；沒有執行中時回 false。</summary>
    public bool TryCancel()
    {
        lock (_lock)
        {
            if (_cts == null || !_isRunning) return false;
            _cts.Cancel();
            return true;
        }
    }

    /// <summary>結束本趟：記住是否被停止、釋放並清空取消來源，再結束執行狀態。</summary>
    public void FinishRun(bool success, bool cancelled)
    {
        lock (_lock)
        {
            _cancelled = cancelled;
            _cts?.Dispose();
            _cts = null;
        }
        EndRun(success);
    }

    public bool TryBegin()
    {
        lock (_lock)
        {
            if (_isRunning) return false;
            _isRunning = true;
            _startedAt = DateTime.Now;
            _completedAt = null;
            _success = null;
            _latestMessage = null;
            _output.Clear();
            _outputTail.Clear();
            _outputSkipped = 0;
            return true;
        }
    }

    public void AppendLine(string message)
    {
        lock (_lock)
        {
            if (!_isRunning) return;
            if (_output.Count < OutputHeadLimit) _output.Add(message);
            else
            {
                _outputTail.Enqueue(message);
                if (_outputTail.Count > OutputTailCapacity)
                {
                    _outputTail.Dequeue();
                    _outputSkipped++;
                }
            }
            if (!string.IsNullOrWhiteSpace(message)) _latestMessage = message;
        }
    }

    public void EndRun(bool success)
    {
        lock (_lock)
        {
            _isRunning = false;
            _success = success;
            _completedAt = DateTime.Now;
        }
    }

    public PrtgProbeSnapshot Snapshot()
    {
        lock (_lock)
        {
            return new PrtgProbeSnapshot(
                _isRunning, _startedAt, _completedAt, _success,
                _latestMessage, OutputLines(), _cancelled);
        }
    }

    /// <summary>開頭＋（有略過時）一行略過說明＋最新的尾段；呼叫端須持鎖。</summary>
    private List<string> OutputLines()
    {
        var lines = new List<string>(_output.Count + _outputTail.Count + 1);
        lines.AddRange(_output);
        if (_outputSkipped > 0) lines.Add($"……中間略過 {_outputSkipped:N0} 行，只保留開頭 {OutputHeadLimit:N0} 行與最新 {OutputTailCapacity:N0} 行……");
        lines.AddRange(_outputTail);
        return lines;
    }
}

/// <summary>
/// 極薄的 IRunConsole adapter：將探測輸出逐行收集至 <see cref="PrtgProbeRunState"/>。
/// </summary>
public class PrtgProbeConsole : IRunConsole
{
    private readonly PrtgProbeRunState _state;

    public PrtgProbeConsole(PrtgProbeRunState state) => _state = state;

    public void WriteLine(string message = "") => _state.AppendLine(message);
}

/// <summary>
/// PRTG 環境探測服務：Singleton，背景執行 PRTG 探測任務並維護狀態。
/// </summary>
public class PrtgProbeService
{
    private static readonly NLog.Logger Log = NLog.LogManager.GetCurrentClassLogger();

    private readonly ISystemSettingsStore _settings;
    private readonly PrtgProbeRunState _state;
    // 必要相依，不設預設值：探測與回填會打同一台 PRTG，這道互斥是保護。
    // 做成可選參數的話，哪天有人漏注入，保護會靜默消失而不是編譯失敗。
    private readonly PrtgBackfillRunState _backfillState;
    private readonly SchedulerRunState _schedulerState;
    private readonly PrtgStructureSyncRunState _structureState;
    // 站台對照要對照的三個本機事實來源：鏡像、主機清單、Sentinel 清單。
    // 同樣不設預設值——漏注入的話這一段會靜默消失，而不是編譯失敗。
    private readonly StorageBackend _backend;
    private readonly IHostStore _hosts;
    private readonly ISentinelStore _sentinels;
    internal Func<SystemSettings, PrtgClient>? ClientFactoryForTesting { get; set; }
    internal TimeSpan EnvironmentProbeOverallTimeoutForTesting { get; set; } = PrtgProbeRunner.OverallTimeout;

    public PrtgProbeService(ISystemSettingsStore settings, PrtgProbeRunState state, PrtgBackfillRunState backfillState,
        StorageBackend backend, IHostStore hosts, ISentinelStore sentinels,
        SchedulerRunState schedulerState, PrtgStructureSyncRunState structureState)
    {
        _settings = settings;
        _state = state;
        _backfillState = backfillState;
        _schedulerState = schedulerState;
        _structureState = structureState;
        _backend = backend;
        _hosts = hosts;
        _sentinels = sentinels;
    }

    public PrtgProbeStatusDto GetStatus()
    {
        var s = _state.Snapshot();
        return new PrtgProbeStatusDto
        {
            IsRunning = s.IsRunning,
            StartedAt = s.StartedAt,
            CompletedAt = s.CompletedAt,
            Success = s.Success,
            LatestMessage = s.LatestMessage,
            Output = s.Output,
            Cancelled = s.Cancelled
        };
    }

    public bool TryCancel() => _state.TryCancel();

    public bool TryStartDataFlow(out string? error, out bool isConflict) =>
        TryStartCore(dataFlow: true, out error, out isConflict);

    /// <param name="error">拒絕原因；成功時為 null。</param>
    /// <param name="isConflict">true＝被互斥擋下（回填執行中／探測已在執行中），呼叫端該回 409；
    /// false＝設定不齊，該回 400。與回填、結構同步的 TryStart 同一套。</param>
    public bool TryStart(out string? error, out bool isConflict)
        => TryStartCore(dataFlow: false, out error, out isConflict);

    private bool TryStartCore(bool dataFlow, out string? error, out bool isConflict)
    {
        error = null;
        isConflict = false;
        var s = _settings.Get();

        if (string.IsNullOrWhiteSpace(s.PrtgUrl))
        {
            error = "尚未設定 PRTG 連線位址，無法執行探測。";
            return false;
        }

        if (PrtgClientFactory.CredentialProblem(s) is { } credentialProblem)
        {
            error = $"{credentialProblem}，無法執行探測。";
            return false;
        }

        if (_backfillState.Snapshot().IsRunning)
        {
            error = "回填執行中，請稍後再試。";
            isConflict = true;
            return false;
        }

        if (dataFlow && (_schedulerState.IsRunning || _structureState.Snapshot().IsRunning))
        {
            error = _schedulerState.IsRunning
                ? "取數排程正在執行，請完成後再驗證小範圍資料流。"
                : "結構同步正在執行，請完成後再驗證小範圍資料流。";
            isConflict = true;
            return false;
        }

        if (!_state.TryBeginRun(out var ct))
        {
            error = "探測已在執行中。";
            isConflict = true;
            return false;
        }

        var console = new PrtgProbeConsole(_state);
        console.WriteLine($"探測模式：{(dataFlow ? "小範圍資料流" : "完整環境探測")}");
        console.WriteLine($"開始時間：{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
        var buildVersion = typeof(PrtgProbeService).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(PrtgProbeService).Assembly.GetName().Version?.ToString()
            ?? "unknown";
        console.WriteLine($"程式版本：{buildVersion}");
        if (s.Revision == "legacy") console.WriteLine("設定修訂 legacy：既有設定可能仍有效，但缺少可追溯修訂；請由管理者檢視並明確儲存，不自動改設定。");
        console.WriteLine($"設定版本：{s.Revision}；PRTG 啟用：{(s.PrtgEnabled ? "是" : "否")}；取數策略：{s.PrtgFetchStrategy}");
        console.WriteLine("輸出可能含主機名稱、IP 或 PRTG 訊息；分享前請先檢視並遮蔽。");
        console.WriteLine();
        PrtgClient? client = null;
        try
        {
            client = ClientFactoryForTesting is { } factory ? factory(s) :
                dataFlow ? PrtgClientFactory.Create(s) : PrtgClientFactory.CreateForEnvironmentProbe(s);
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "初始化 PRTG 連線失敗");
            _state.AppendLine($"初始化 PRTG 連線失敗：{PrtgFailureText.ForInit(ex)}");
            _state.FinishRun(false, false);
            error = $"初始化 PRTG 連線失敗：{PrtgFailureText.ForInit(ex)}";
            return false;
        }

        _ = Task.Run(async () =>
        {
            using var overallDeadline = dataFlow ? null : CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (overallDeadline != null)
                overallDeadline.CancelAfter(EnvironmentProbeOverallTimeoutForTesting);
            var scopeReader = new PrtgScopeRevisionReader(_backend, _hosts);
            var success = false;
            var cancelled = false;
            PrtgOperationScope? operation = null;
            var runToken = overallDeadline?.Token ?? ct;
            try
            {
                // 建構移入 try：擲例外時 finally 仍會 FinishRun，不會讓探測永遠停在執行中。
                operation = new PrtgOperationScope(s, _settings.Get, overallDeadline?.Token ?? ct,
                    dataFlow ? scopeReader.ReadRawSemantic : scopeReader.Read,
                    dataFlow ? "資料流探測" : "環境探測", requireEnabled: false);
                client.OperationCheckpoint = operation.Checkpoint;
                runToken = operation.Token;
                using (client)
                {
                    operation.Checkpoint();
                    if (dataFlow)
                    {
                        success = await PrtgProbeDataFlowRunner.RunAsync(client, _backend, _hosts, s, console, runToken);
                    }
                    else
                    {
                        success = await PrtgProbeRunner.RunCoreAsync(client, console, s.PrtgSensorTypeWhitelist ?? new List<string>(), runToken);
                    }

                    // 站台對照只在探測本身成功後才做（連線都不通時對照不出東西），
                    // 而且不影響 success：它是附加資訊，不是探測的成敗條件。
                    if (success && !dataFlow)
                    {
                        try
                        {
                            await PrtgProbeSiteCheck.RunAsync(client, console, _backend.PrtgStore(), _hosts, s, _sentinels.GetAll(),
                                new PrtgLiveGuardSource(client, runToken, console), runToken);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            Log.Warn(ex, "站台對照發生未預期錯誤");
                            console.WriteLine("站台對照發生未預期錯誤；詳細原因見記錄檔。");
                        }
                    }
                    // Some best-effort sub-stages can catch ordinary exceptions. Recheck the
                    // operation token before marking the whole environment probe complete.
                    operation.Checkpoint();
                    operation.CompletedStage("探測與站台對照已返回");
                }
            }
            catch (OperationCanceledException) when (runToken.IsCancellationRequested)
            {
                success = false;
                console.WriteLine();
                if (overallDeadline?.IsCancellationRequested == true && !ct.IsCancellationRequested && operation?.SettingsChanged != true)
                {
                    // A probe deadline is a failed run, not a user cancellation.
                    console.WriteLine($"環境探測超過整輪時間上限（{EnvironmentProbeOverallTimeoutForTesting.TotalSeconds:0.#} 秒），已停止後續請求。");
                }
                else
                {
                    cancelled = true;
                    console.WriteLine(operation?.SettingsChanged == true ? "設定或範圍變更，探測已停止。" : "探測已由使用者停止。");
                }
            }
            catch (Exception ex)
            {
                Log.Warn(ex, "探測過程發生未預期錯誤");
                console.WriteLine("探測過程發生未預期錯誤；詳細原因見記錄檔。");
                success = false;
            }
            finally
            {
                if (operation == null) client.Dispose();
                operation?.Dispose();
                _state.FinishRun(success, cancelled);
            }
        });

        return true;
    }
}
