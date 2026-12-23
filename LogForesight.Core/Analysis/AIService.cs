using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using NLog;
using Polly;
using Polly.Retry;

using LogForesight.Core.Configuration;
using LogForesight.Core.Models;
using System.Net.Http.Headers;

namespace LogForesight.Core.Analysis;

/// <summary>AI 呼叫的結構化結果：錯誤與正常內容分離，呼叫端不需靠字串前綴判斷失敗</summary>
public class AiResponse
{
    public bool Success { get; init; }
    public string Content { get; init; } = string.Empty;
    public string? Error { get; init; }

    // 以下為診斷用的呼叫資訊（第 63 輪 F-1）：只新增資料、不影響成敗判定與內容；
    // 伺服器沒有回對應欄位、或這次根本沒走到 HTTP 回應（傳輸層失敗）時為 null。

    /// <summary>送出的使用者 prompt 字元數（重試時含附加的修正說明）</summary>
    public int? PromptChars { get; init; }

    /// <summary>送出的 system prompt 字元數；沒有 system prompt 為 0</summary>
    public int? SystemPromptChars { get; init; }

    /// <summary>
    /// 回覆字元數：成功時是清洗後 <see cref="Content"/> 的長度；空回覆失敗時是伺服器原始回覆的長度
    /// （清洗後才變空的情況會大於 0）。
    /// </summary>
    public int? ResponseChars { get; init; }

    /// <summary>伺服器回報的 prompt token 數（usage.prompt_tokens）；省略 usage 的伺服器為 null</summary>
    public int? PromptTokens { get; init; }

    /// <summary>伺服器回報的 completion token 數（usage.completion_tokens）</summary>
    public int? CompletionTokens { get; init; }

    /// <summary>伺服器回報的 choices[0].finish_reason（stop／length…）；沒有欄位為 null</summary>
    public string? FinishReason { get; init; }

    /// <summary>回覆碰到 max_tokens 上限、內容不完整（各相容伺服器都以 finish_reason＝length 回報）</summary>
    public bool Truncated => string.Equals(FinishReason, "length", StringComparison.OrdinalIgnoreCase);

    // 以下為「清洗前」的證據（第 63-2 輪 B-a-1）：<see cref="Content"/> 是清洗（去 channel 標記、簡轉繁）後的結果，
    // 清洗把思考文字與標記整段剝掉，失敗時就看不到模型實際吐了什麼；這裡留下原文的長度與頭尾。

    /// <summary>清洗前 choices[0].message.content 的字元數；伺服器沒有 content 為 null</summary>
    public int? RawChars { get; init; }

    /// <summary>清洗前原文的開頭（最多 <see cref="AiJsonDiagnostics.HeadChars"/> 字，已把孤立代理字元換成 U+FFFD）</summary>
    public string? RawHead { get; init; }

    /// <summary>清洗前原文的結尾（總長不超過開頭＋結尾上限時為 null，因為開頭已含全文）</summary>
    public string? RawTail { get; init; }

    /// <summary>
    /// 伺服器另外放的思考文字字元數（<c>reasoning_content</c> 或 <c>reasoning</c> 欄位）；只記長度、不留內容。
    /// 伺服器沒有這類欄位為 null。
    /// </summary>
    public int? ReasoningChars { get; init; }
}

/// <summary>ChatJsonAsync 的結果：JSON 解析並通過內容檢查才算成功，含實際嘗試次數供除錯</summary>
public class AiJsonResult<T> where T : class
{
    public bool Success { get; init; }
    public T? Value { get; init; }
    public string RawContent { get; init; } = string.Empty;
    public string? Error { get; init; }
    public int Attempts { get; init; }
}

/// <summary>
/// AI 呼叫的抽象介面（docs/archive/FEEDBACK-12-PLAN.md §3.8-1）：抽出來是為了讓 NetIQ pipeline 的
/// producer/consumer 拆分（§3）能在測試裡注入假 AI（可控延遲/失敗），不必真的打網路。
/// <see cref="AIService"/> 是唯一實作；簽章原封不動照搬既有 <c>ChatAsync</c>／<c>ChatJsonAsync</c>，
/// 只新增 <c>ct</c>——執行取消（§3.6）需要能中斷排隊中／進行中的 AI 呼叫，過去完全沒有取消路徑，
/// 最壞情況要等到 600 秒逾時 ×重試全部跑完才會停下來。
/// </summary>
public interface IAiService
{
    Task<AiResponse> ChatAsync(string prompt, string? systemPrompt = null, bool jsonMode = false,
        string? model = null, double temperature = 0.2, int? maxTokens = null, string label = "chat",
        CancellationToken ct = default);

    Task<AiJsonResult<T>> ChatJsonAsync<T>(string prompt, string? systemPrompt = null,
        Func<T, bool>? validate = null, string? model = null, double temperature = 0.2, int? maxTokens = null,
        string label = "chat-json", CancellationToken ct = default) where T : class;
}

public class AIService : IAiService, IDisposable
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    /// <summary>
    /// 「單次嘗試」層級警告專用的 logger 名稱（第 70 輪 C-2）：第 n 次嘗試失敗、之後重試成功是正常的重試機制在運作，
    /// 不該讓整趟變成「有警告」。**不含句點**，NLog 完整名稱與執行紀錄的短名稱一致；
    /// 由 <see cref="LogForesight.Core.Service.BatchRunRecorder.IsWarnCountExemptLogger"/> 免計，仍照常寫入執行紀錄。
    /// 「最終失敗」的警告維持用 <see cref="Log"/>，照計。
    /// </summary>
    public const string AttemptLoggerName = "AIServiceAttempt";

    private static readonly Logger AttemptLog = LogManager.GetLogger(AttemptLoggerName);

    private readonly HttpClient _httpClient;
    private readonly string _provider;
    private readonly string _requestUrl;
    private readonly string _defaultModel;
    private readonly int _maxTokens;
    private readonly int _jsonRetryCount;
    private readonly double? _frequencyPenalty;
    private readonly double? _presencePenalty;
    private readonly JsonObject? _extraRequestFields;
    private readonly ResiliencePipeline _retryPipeline;
    private readonly IPromptDumper _dumper;

    /// <summary>診斷用的模型名稱：Azure 沒有 model 欄位，記部署名稱</summary>
    private readonly string _azureDeployment;

    /// <summary>token 用量計量（回饋二十七輪作業 B）；null＝不統計（批次以外的臨時實例、測試）</summary>
    private readonly IAiUsageMeter? _usageMeter;

    /// <summary>
    /// 請求佇列：同一時間只發出一個 request 給 AI API，其餘呼叫依序排隊。
    /// 本機 llama.cpp 同時處理多個請求會互搶 GPU 資源導致全部變慢甚至逾時，序列化最穩定。
    /// 對話車道例外：兩個人同時問就同時送，上限等於閘道給的名額，實例佇列不另外把它壓成一次一個。
    /// </summary>
    private readonly SemaphoreSlim _requestQueue;
    private int _disposed;

    /// <summary>全站 AI 閘道（跨實例的互動優先與併發上限）與本實例走的車道。</summary>
    private readonly IAiRequestGate _gate;
    private readonly AiLane _lane;

    /// <summary>強制格式啟用狀態的跨呼叫記憶（取自閘道，建構時取一次；見 <see cref="AiGrammarMemory"/>）</summary>
    private readonly AiGrammarMemory _grammarMemory;

    /// <summary>整包讀取的回應上限；超過時回失敗結果並說明，不重試（<see cref="HttpResponseLimit"/>）</summary>
    internal const long DefaultMaxResponseBytes = 16L * 1024 * 1024;
    private readonly long _maxResponseBytes;

    public AIService(AiSettings settings, IAiRequestGate gate, IPromptDumper? dumper = null,
        IAiUsageMeter? usageMeter = null, AiLane lane = AiLane.Background)
        : this(settings, CreateDefaultHandler(), gate, dumper, usageMeter, lane)
    {
    }

    internal AIService(AiSettings settings, HttpMessageHandler handler, IAiRequestGate gate,
        IPromptDumper? dumper = null, IAiUsageMeter? usageMeter = null, AiLane lane = AiLane.Background,
        long maxResponseBytes = DefaultMaxResponseBytes)
    {
        _maxResponseBytes = maxResponseBytes;
        _dumper = dumper ?? new NullPromptDumper();
        _usageMeter = usageMeter;
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
        _grammarMemory = _gate.GrammarMemory;
        _lane = lane;
        var concurrency = lane == AiLane.Conversation ? AiRequestGate.InteractiveLimit : 1;
        _requestQueue = new SemaphoreSlim(concurrency, concurrency);
        _httpClient = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(settings.TimeoutSeconds),
            // AI 回應是幾 KB 到數百 KB 的 JSON：設上限，異常回應（代理錯誤頁、失控的串流）不能一次吃掉站台記憶體
            MaxResponseContentBufferSize = maxResponseBytes,
            // 固定用 HTTP/1.1，不讓 .NET 嘗試 HTTP/2 協商——llama.cpp server 本身只說 HTTP/1.1，
            // 但長時間生成（本模型單次常見 60~80 秒）中途，某些反向代理/負載平衡器對 HTTP/2
            // 雙向串流處理不完整時容易在回應途中被切斷（症狀："The response ended
            // prematurely."），固定版本可避免這類協商造成的中途斷線
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact
        };

        _provider = AiProviders.Normalize(settings.Provider);
        _azureDeployment = settings.AzureDeployment?.Trim() ?? "";
        _defaultModel = string.IsNullOrWhiteSpace(settings.Model) ? AiProviders.DefaultModel(_provider) : settings.Model.Trim();

        var (endpointUrl, applyAuth) = ResolveEndpointAndAuth(settings);
        _requestUrl = endpointUrl;
        applyAuth(_httpClient.DefaultRequestHeaders);

        _maxTokens = settings.MaxTokens;
        _jsonRetryCount = settings.JsonRetryCount;
        _frequencyPenalty = settings.FrequencyPenalty;
        _presencePenalty = settings.PresencePenalty;

        // 額外請求欄位原封不動合併進送給 llama.cpp 的 JSON（例如限制模型「思考」長度的參數）。
        // 這類參數的實際欄位名稱因模型/伺服器版本而異（沒有統一標準，跟 max_tokens 不同），
        // 用原始 JSON 透傳而不是寫死成強型別欄位，設定檔可直接調整不需要改程式碼再重新編譯
        if (settings.ExtraRequestFields is { Count: > 0 })
        {
            _extraRequestFields = new JsonObject();
            foreach (var (key, value) in settings.ExtraRequestFields)
            {
                // 防禦組態綁定層留下的空值：ASP.NET Core 的 IConfiguration binder 綁不出
                // JsonElement（沒有可寫屬性、無 TypeConverter），綁到這個型別的欄位時只能
                // 產生 default(JsonElement)（ValueKind=Undefined）。對它呼叫 GetRawText()
                // 會丟 InvalidOperationException，略過即可——正常來源（JsonSerializer 反
                // 序列化）不會產生 Undefined。
                if (value.ValueKind == JsonValueKind.Undefined)
                {
                    Log.Warn("[AI] ExtraRequestFields 欄位 {Key} 是空值（組態綁定層產生，可能是 " +
                        "ConfigurationBinder 綁不動 JsonElement），已略過。", key);
                    continue;
                }
                _extraRequestFields[key] = JsonNode.Parse(value.GetRawText());
            }
        }

        // Polly 重試：連線失敗、HTTP 錯誤、空回應皆重試（HttpClient 逾時除外，見下），間隔指數遞增（10s → 20s → 40s）。
        // 涵蓋模型剛重啟、瞬間過載等暫時性失敗；重試全部耗盡才回報失敗，由呼叫端降級處理。
        var retryPipelineBuilder = new ResiliencePipelineBuilder();
        // Polly 的重試策略要求至少一次重試；直接設定為 0 時，只執行一次 HTTP 呼叫。
        // 空 pipeline 保留 ChatAsync 原有的取消及例外處理；負數仍由 Polly 驗證拒絕。
        if (settings.RetryCount != 0)
        {
            Func<RetryPredicateArguments<object>, ValueTask<bool>> transientFailure = new PredicateBuilder()
                // 只重試會好的：連線層失敗（沒有狀態碼）、伺服器錯誤、逾時與限流。
                // 400（prompt 超過 context）、401／403（金鑰錯）、404（端點錯）重試幾次結果都一樣，只是白等退避時間
                .Handle<HttpRequestException>(ex => IsTransientHttpFailure(ex))
                // HttpClient.Timeout 逾時丟的 TaskCanceledException 其 InnerException 是
                // TimeoutException——這種不重試：地端模型逾時多半是「這個 prompt 就是跑不完」，
                // 重試只是再等一次同樣長的時間（最壞＝逾時×(重試次數+1)＋退避）。
                .Handle<TaskCanceledException>(ex => ex.InnerException is not TimeoutException)
                .Handle<EmptyAiResponseException>()
                .Handle<AiEnvelopeParseException>();
            retryPipelineBuilder.AddRetry(new RetryStrategyOptions
            {
                MaxRetryAttempts = settings.RetryCount,
                Delay = TimeSpan.FromSeconds(settings.RetryDelaySeconds),
                BackoffType = DelayBackoffType.Exponential,
                // 多個背景分片同時失敗時錯開重試時間，不在同一刻一起打回去
                UseJitter = true,
                // 呼叫端取消（外部 ct 已取消）不是失敗：不重試、不記「第 N 次重試」，取消原樣穿透。
                // Polly 收到取消時仍會先問 ShouldHandle、再呼叫 OnRetry，所以要在這裡排除，不能只靠它不重送。
                // 只排除取消例外本身：取消的同時收到的若是別種失敗（HTTP 500、空回應），照舊交給重試——
                // Polly 在退避等待時以取消離開；原樣放出去會落到降級失敗路徑，被寫成 AI 失敗而不是留待補跑
                ShouldHandle = args => args.Outcome.Exception is OperationCanceledException && args.Context.CancellationToken.IsCancellationRequested
                    ? ValueTask.FromResult(false)
                    : transientFailure(args),
                OnRetry = args =>
                {
                    AttemptLog.Warn(args.Outcome.Exception, "AI 網路層呼叫失敗，第 {Attempt}/{Total} 次重試", args.AttemptNumber + 1, settings.RetryCount);
                    return default;
                }
            });
        }
        _retryPipeline = retryPipelineBuilder.Build();
    }

    /// <summary>值得重試的 HTTP 失敗：沒有狀態碼（連線層）、5xx、408、429</summary>
    internal static bool IsTransientHttpFailure(HttpRequestException ex) =>
        ex.HttpRequestError != HttpRequestError.SecureConnectionError && !HttpResponseLimit.IsExceeded(ex) && ex.StatusCode switch
    {
        null => true,
        System.Net.HttpStatusCode.RequestTimeout or System.Net.HttpStatusCode.TooManyRequests => true,
        var code => (int)code >= 500
    };

    /// <summary>
    /// 完全停用連線池（PooledConnectionLifetime=0 依官方文件即為「歸還後立即失效」）。
    /// 從實際 log 的時間戳確認："response ended prematurely" 幾乎都發生在前一次呼叫剛
    /// 結束後幾十毫秒內，不是生成到一半斷線——這是「連線池裡的連線其實已被對方關閉，
    /// 用戶端還不知道就拿去重用」的典型特徵，跟 HTTP/2 協商無關（先前以為是協商問題，
    /// 加了固定 HTTP/1.1 版本也沒解決，故排除該假設）。
    /// 每次呼叫都間隔數秒到數十秒、單次又動輒數十秒，重用連線省下的 TCP/握手成本
    /// 相對生成時間微乎其微，直接停用連線池換取穩定性划算。**不要改回預設的連線池。**
    /// </summary>
    private static HttpMessageHandler CreateDefaultHandler() => OutboundHttp.CreateHandler(TimeSpan.Zero);

    /// <param name="jsonMode">true 時透過 response_format=json_object 讓 llama.cpp 以 grammar 強制輸出合法 JSON</param>
    /// <param name="maxTokens">覆寫預設的 token 上限；null 則用設定檔的 Ai.MaxTokens。
    /// 短小的終端 JSON（如每日總覽）該用較小的上限——模型一旦退化重複輸出，
    /// 上限越大只是讓失敗的嘗試跑越久才觸頂，不會讓成功率變高；篇幅本來就較長的深入分析
    /// 才需要調大</param>
    public async Task<AiResponse> ChatAsync(string prompt, string? systemPrompt = null, bool jsonMode = false,
        string? model = null, double temperature = 0.2, int? maxTokens = null, string label = "chat",
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var messages = new List<OpenAIMessage>();
        if (!string.IsNullOrEmpty(systemPrompt))
        {
            messages.Add(new OpenAIMessage { Role = "system", Content = systemPrompt });
        }
        messages.Add(new OpenAIMessage { Role = "user", Content = prompt });

        var effectiveMaxTokens = maxTokens ?? _maxTokens;

        // context 預算的共用防線：所有 AI 呼叫都經過這裡，是唯一同時知道 prompt 與輸出上限的咽喉點。
        // 小模型（實測 context 20480）爆 context 時 server 端行為不可靠（可能靜默截頭、可能報錯），
        // 這裡先保守估算並在超標時記 WARN——各呼叫類型本身已有結構性上限或字元硬上限做實際截斷，
        // 這道防線負責在那些截斷失效時把問題顯性化，而不是等 server 端悄悄吞掉一段輸入。
        if (effectiveMaxTokens > 0 &&
            PromptBudget.ExceedsBudget(prompt + (systemPrompt ?? ""), effectiveMaxTokens, out var estimatedPromptTokens))
        {
            Log.Warn("[{Label}] prompt 估計 {PromptTokens} tokens + maxTokens {MaxTokens} 可能超出可用預算 {Usable}",
                label, estimatedPromptTokens, effectiveMaxTokens, PromptBudget.UsableTokens);
        }

        var isAzure = _provider == AiProviders.AzureOpenAi;
        var effectiveModel = isAzure ? null : (!string.IsNullOrWhiteSpace(model) ? model : _defaultModel);

        var requestBody = new OpenAIRequest
                          {
                              Model = effectiveModel,
                              Temperature = temperature,
                              Messages = messages,
                              ResponseFormat = jsonMode ? new OpenAIResponseFormat() : null,
                              MaxTokens = effectiveMaxTokens > 0 ? effectiveMaxTokens : null,
                              FrequencyPenalty = _frequencyPenalty,
                              PresencePenalty = _presencePenalty
                          };

        // 把設定檔裡的額外欄位（如思考長度上限）合併進標準欄位之外送出
        JsonNode requestNode = JsonSerializer.SerializeToNode(requestBody)!;
        if (_extraRequestFields != null)
        {
            foreach (var (key, value) in _extraRequestFields)
            {
                if (!jsonMode && AiJsonDiagnostics.StructuredOutputKeys.Contains(key))
                {
                    Log.Info("本次不使用結構化輸出，略過額外欄位 {Key}", key);
                    continue;
                }
                requestNode[key] = value?.DeepClone();
            }
        }

        // 只記長度不記內容：prompt 本身可能有數 KB，完整寫進 log 會讓檔案隨呼叫次數暴增
        Log.Debug("Chat 請求：jsonMode={JsonMode}, promptChars={PromptChars}, systemPromptChars={SystemPromptChars}",
            jsonMode, prompt.Length, systemPrompt?.Length ?? 0);

        // 互動與對話車道（畫面上有人在等）連本實例的佇列都不無限等：排隊逾上限照一般失敗降級（體檢輪）。
        // 閘道在佇列之後取，上限只套在閘道上等於沒限——第二個問題會在佇列裡等到前一個答完。
        // 冷卻中（AI 剛網路層失敗）：互動入口連佇列都不排，直接回「暫時無法連線」，不讓每個人各等一次逾時
        var userWaiting = _lane != AiLane.Background;
        if (userWaiting && _gate.InteractiveCoolingDown)
            return CooldownResponse(prompt, systemPrompt);
        var maxWait = _lane switch
        {
            AiLane.Interactive => _gate.InteractiveMaxWait,
            AiLane.Conversation => _gate.ConversationMaxWait,
            _ => Timeout.InfiniteTimeSpan
        };
        if (!await _requestQueue.WaitAsync(maxWait, ct))
        {
            Log.Warn("Chat 互動請求在實例佇列排隊超過 {Seconds} 秒，放棄", maxWait.TotalSeconds);
            return new AiResponse { Success = false, Error = AiRequestGate.InteractiveTimeoutMessage(maxWait) };
        }
        var sw = Stopwatch.StartNew();
        // 最近一次 HTTP 回應的診斷資訊（Polly 重試時以最後一次為準）；只讀取、不影響任何判斷
        ChatCallInfo? lastCallInfo = null;
        try
        {
            // 排隊期間別人的請求失敗而開了冷卻：排在後面的人不必再各送一次（第一個失敗後其餘走冷卻）
            if (userWaiting && _gate.InteractiveCoolingDown)
                return CooldownResponse(prompt, systemPrompt);
            // 全站閘道在本實例佇列之後取：排在自己佇列裡的呼叫不佔全站許可。
            // 互動與對話車道排不到會擲 TimeoutException，由下方 catch 照一般失敗降級。
            using var lease = await _gate.EnterAsync(_lane, ct);
            var content = await _retryPipeline.ExecuteAsync(async attemptCt =>
            {
                var response = await _httpClient.PostAsJsonAsync(_requestUrl, requestNode, attemptCt);
                response.EnsureSuccessStatusCode();

                // 先讀成字串再自己解析，而不是直接 ReadFromJsonAsync：中間的 proxy/gateway
                // 偶爾會用 HTTP 200 回傳非 JSON 的純文字/HTML 錯誤頁（例如逾時橫幅），
                // 這樣才能在解析失敗時把實際內容記下來，而不是只有一句無從查起的例外訊息
                var rawBody = await response.Content.ReadAsStringAsync(attemptCt);
                OpenAIResponse? result;
                try
                {
                    result = JsonSerializer.Deserialize<OpenAIResponse>(rawBody);
                }
                catch (JsonException ex)
                {
                    var preview = PreviewForLog(rawBody);
                    Log.Warn(ex, "AI 回應信封不是合法 JSON，HTTP 狀態碼={StatusCode}，預覽：{Preview}",
                        (int)response.StatusCode, preview);
                    // 包裝成同一種例外類型丟出去，讓 Polly 依 ShouldHandle 判斷是否重試，
                    // 且不掩蓋原始例外（透過 InnerException 保留完整堆疊供除錯）
                    throw new AiEnvelopeParseException(ex);
                }

                // 計量點在這裡而不是回傳前：這次 HTTP 已經完成、token 已經消耗掉了，
                // 後面因空回應／清洗後為空而重試的那些嘗試同樣要算進去，否則帳目會少計。
                RecordUsage(result?.Usage);

                var choice = result?.Choices.FirstOrDefault();
                var text = choice?.Message.Content;
                var (rawHead, rawTail) = text == null
                    ? (null, null)
                    : AiJsonDiagnostics.SplitHeadTail(AiJson.ReplaceLoneSurrogates(text));
                lastCallInfo = new ChatCallInfo(
                    text?.Length ?? 0, result?.Usage?.PromptTokens, result?.Usage?.CompletionTokens,
                    choice?.FinishReason, text?.Length, rawHead, rawTail, choice?.Message.ReasoningChars);

                // 空回應視為失敗觸發重試，不讓「無內容」流進分析結果
                if (string.IsNullOrWhiteSpace(text))
                {
                    throw new EmptyAiResponseException();
                }

                // 清洗 channel 分段標記＋簡轉繁（docs/archive/FEEDBACK-3-PLAN.md #7）：整段皆思考、
                // final 段被 max_tokens 截斷等情況清洗後會變空，一併視為空回應觸發重試，
                // 不把半截思考當成回覆流進分析結果
                var sanitized = AiOutputSanitizer.Sanitize(text);
                if (sanitized == null)
                {
                    throw new EmptyAiResponseException();
                }

                return sanitized;
            }, ct);

            _gate.ReportSuccess();
            Log.Info("Chat 完成：耗時={ElapsedMs}ms, 回應長度={ResponseChars} 字元", sw.ElapsedMilliseconds, content.Length);
            _dumper.Dump(label, systemPrompt ?? "", prompt, content);
            return new AiResponse
            {
                Success = true, Content = content,
                PromptChars = prompt.Length, SystemPromptChars = systemPrompt?.Length ?? 0,
                ResponseChars = content.Length,
                PromptTokens = lastCallInfo?.PromptTokens, CompletionTokens = lastCallInfo?.CompletionTokens,
                FinishReason = lastCallInfo?.FinishReason,
                RawChars = lastCallInfo?.RawChars, RawHead = lastCallInfo?.RawHead, RawTail = lastCallInfo?.RawTail,
                ReasoningChars = lastCallInfo?.ReasoningChars
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 執行取消（docs/archive/FEEDBACK-12-PLAN.md §3.6）：不能被吞成「AI 呼叫失敗」的降級結果——
            // 呼叫端（NetIQ pipeline 的 AI 消費者）要能分辨「AI 真的失敗」與「run 被取消」，
            // 後者不寫入失敗結果，讓該筆工作項維持 AiPending 由下次執行補跑。
            // Polly v8 對 ExecuteAsync 傳入的 ct 本身觸發的取消一律不重試、直接往外拋，
            // 不受 ShouldHandle 內含 TaskCanceledException 影響。
            //
            // 篩選條件 ct.IsCancellationRequested 是關鍵：HttpClient.Timeout 逾時也會拋
            // TaskCanceledException（同樣是 OperationCanceledException 的子類別），但那個
            // token 是 HttpClient 內部自己的、與我們傳入的 ct 無關——那種情況要落到下面的
            // catch (Exception) 走既有的降級失敗路徑（AiResponse.Success=false），
            // 不能被誤判成使用者取消而整個拋出去（實測抓到這個回歸：兩者都是
            // OperationCanceledException，只看例外型別分不出來）。
            throw;
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "Chat 最終失敗（重試已耗盡）：耗時={ElapsedMs}ms", sw.ElapsedMilliseconds);
            if (IsNetworkFailure(ex)) _gate.ReportNetworkFailure(_lane);
            // 只有空回覆失敗是「伺服器有回、內容空」，才有回應資訊可帶；連線、HTTP、逾時沒有
            var emptyInfo = ex is EmptyAiResponseException ? lastCallInfo : null;
            return new AiResponse
            {
                Success = false,
                Error = HttpResponseLimit.IsExceeded(ex)
                    ? $"AI 回應超過 {HttpResponseLimit.MegabytesText(_maxResponseBytes)} 上限，已放棄（重試不會改變結果）。"
                    : ex.Message,
                PromptChars = prompt.Length, SystemPromptChars = systemPrompt?.Length ?? 0,
                ResponseChars = emptyInfo?.ResponseChars,
                PromptTokens = emptyInfo?.PromptTokens, CompletionTokens = emptyInfo?.CompletionTokens,
                FinishReason = emptyInfo?.FinishReason,
                RawChars = emptyInfo?.RawChars, RawHead = emptyInfo?.RawHead, RawTail = emptyInfo?.RawTail,
                ReasoningChars = emptyInfo?.ReasoningChars
            };
        }
        finally
        {
            _requestQueue.Release();
        }
    }

    /// <summary>冷卻期間互動入口的回應：不送請求，失敗訊息固定（呼叫端照一般 AI 失敗降級）。</summary>
    private static AiResponse CooldownResponse(string prompt, string? systemPrompt) => new()
    {
        Success = false,
        Error = AiRequestGate.CooldownMessage,
        PromptChars = prompt.Length, SystemPromptChars = systemPrompt?.Length ?? 0
    };

    /// <summary>
    /// 這個例外算不算「AI 網路層失敗」（會開啟互動車道冷卻）：連線層失敗與 5xx／408／429（<see cref="IsTransientHttpFailure"/>），
    /// 以及 HttpClient 逾時（<see cref="TaskCanceledException"/>／<see cref="OperationCanceledException"/>）。
    /// <b>使用者取消不算</b>：呼叫端要先排除「OCE 且自己的 ct 已取消」（<see cref="ChatAsync"/> 在更前面的 catch 已處理）。
    /// 排隊逾時（<see cref="TimeoutException"/>）、空回應、信封解析失敗、400／401／404 都不算——那些不是「連不上」。
    /// </summary>
    internal static bool IsNetworkFailure(Exception ex) => ex switch
    {
        HttpRequestException http => IsTransientHttpFailure(http),
        OperationCanceledException => true,   // 走到這裡的 OCE 一定不是呼叫端取消（見上），即 HttpClient 逾時
        _ => false
    };

    /// <summary>記下這次呼叫的 token 用量；統計失敗不得影響 AI 呼叫本身。</summary>
    private void RecordUsage(OpenAIUsage? usage)
    {
        if (_usageMeter == null) return;

        try
        {
            _usageMeter.Record(
                usage?.PromptTokens ?? 0, usage?.CompletionTokens ?? 0, usage?.TotalTokens ?? 0,
                hasUsage: usage != null);
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "AI token 用量記錄失敗（不影響分析結果）");
        }
    }

    /// <summary>
    /// 呼叫 AI 並要求回覆符合 JSON 契約，格式或內容檢查未通過時重新請求（最多 JsonRetryCount 次）。
    /// response_format=json_object 只保證輸出是「合法 JSON」，不保證是我們要的物件形狀
    /// （例如模型可能回傳陣列 [ {...}, {...} ] 或內容欄位塞入異常冗長的重複文字，兩者都語法合法但不符期望），
    /// 所以語法解析之外還需要 validate 檢查內容是否合理。地端模型呼叫不用省，失敗就重問。
    /// </summary>
    /// <param name="validate">額外的內容合理性檢查（如必填欄位非空、長度未超出正常摘要範圍），null 則只要求解析成功</param>
    /// <param name="maxTokens">覆寫預設的 token 上限，見 <see cref="ChatAsync"/> 的說明</param>
    public async Task<AiJsonResult<T>> ChatJsonAsync<T>(string prompt, string? systemPrompt = null,
        Func<T, bool>? validate = null, string? model = null, double temperature = 0.2, int? maxTokens = null,
        string label = "chat-json", CancellationToken ct = default) where T : class
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        string rawContent = string.Empty;
        string? lastError = null;
        int totalAttempts = _jsonRetryCount + 1;
        // 診斷（第 63 輪 F-2）：每次「內容層失敗」的嘗試各記一筆，最終失敗時寫成一行；
        // 只累積資料，不參與下面任何成敗與重試判斷
        var attemptDiagnostics = new List<AiJsonAttemptDiagnostics>();
        // 上一次內容層失敗的類別（第 63-2 輪 B-a-2）：決定下一次要不要關掉文法（response_format），
        // 也決定重試提示的尾句——兩者共用同一個判定（見 RetryWithoutGrammar），不各寫一份
        string? lastCategory = null;
        // 第一次嘗試要不要帶強制格式由跨呼叫記憶決定（第 70 輪 C-1）：同一端點＋模型＋型別連續撞到空回覆後，
        // 直接不帶，省掉每次呼叫各自重撞一次的那趟請求；從未觀察到空回覆時恆為帶，請求與記憶出現前完全相同
        var grammarKey = AiGrammarMemory.BuildKey(_requestUrl, EffectiveModelName(model), typeof(T).Name);
        var grammarSkippedByMemory = !_grammarMemory.UseGrammarFirst(grammarKey);
        // 文法一旦因 empty／no_json 關掉就不再打開：之後就算內容檢查沒過，回到文法只會再被擋成 []，浪費最後一次機會
        var withoutGrammar = grammarSkippedByMemory;
        // 記憶讓第一次嘗試不帶文法時，提示尾端附一句「可以先思考、最後只輸出 JSON」（沒有「修正上述問題」，因為還沒失敗過）
        var firstPrompt = grammarSkippedByMemory ? $"{prompt}\n\n{FirstAttemptClosingWithoutGrammar}" : prompt;

        for (int attempt = 1; attempt <= totalAttempts; attempt++)
        {
            withoutGrammar = withoutGrammar || (attempt > 1 && RetryWithoutGrammar(lastCategory));
            var currentPrompt = attempt == 1 || string.IsNullOrWhiteSpace(lastError)
                ? firstPrompt
                : BuildRetryPrompt(prompt, lastError, rawContent, withoutGrammar);

            var response = await ChatAsync(currentPrompt, systemPrompt, jsonMode: !withoutGrammar, model: model, temperature: temperature, maxTokens: maxTokens,
                label: totalAttempts > 1 ? $"{label}-a{attempt}" : label, ct: ct);

            if (!response.Success)
            {
                // 傳輸層失敗（連線、HTTP 錯誤、逾時）：沒有回覆可供修正，重問只會把同一段等待再放大一次，
                // 立即回傳失敗。JSON 重試只針對「有回應但內容不合格」（D4 契約 4）。
                AttemptLog.Warn("ChatJsonAsync 傳輸層失敗（第 {Attempt}/{Total} 次），不進 JSON 重試：{Error}",
                    attempt, totalAttempts, response.Error);
                // 空回覆屬內容層失敗、已由 Polly 層重試過：同樣不進 JSON 重試，但錯誤訊息沿用契約失敗的組法（附「（空回覆）」）
                var isEmptyResponse = response.Error == EmptyAiResponseException.DefaultMessage;
                var transportError = isEmptyResponse
                    ? $"{JsonContractError}：{FormatErrorResponseSnippet(rawContent)}"
                    : response.Error;
                if (isEmptyResponse)
                {
                    var emptyAttempt = AiJsonDiagnostics.BuildAttempt<T>(attempt, response, string.Empty, null);
                    if (emptyAttempt != null) attemptDiagnostics.Add(emptyAttempt);
                    // 空字串的空回覆也是「模型被文法擋成最短輸出」的徵兆：第一次嘗試就回報記憶（這條路徑整次呼叫直接失敗，沒有關掉文法再試的機會）
                    if (attempt == 1) _grammarMemory.ReportFirstAttempt(grammarKey, !grammarSkippedByMemory, FirstAttemptOutcome.Empty);
                }
                // 純傳輸層失敗（先前也沒有任何內容層失敗）不寫；先前有內容層失敗的，那些證據照寫
                WriteDiagnostics<T>(label, model, maxTokens, attempt, attemptDiagnostics,
                    isEmptyResponse ? AiJsonDiagnostics.EndedEmpty : AiJsonDiagnostics.EndedTransport, grammarSkippedByMemory);
                // 傳輸失敗時 RawContent 刻意留空：前一次嘗試的不合格回覆不是這次的結果，帶著它會讓呼叫端走「原文保留」降級、
                // 把傳輸失敗的主機日標成 AI 已完成而不再補跑；完全失敗才會維持待補。
                // 空回覆不同：服務有回應，是模型給不出內容（例如關掉文法後思考吃光 token）。前面已有不合格回覆時要帶著它走降級，
                // 否則次數永遠不增加、放棄上限失效，排程每一輪都重打 AI
                return new AiJsonResult<T> { Success = false, RawContent = isEmptyResponse ? rawContent : string.Empty, Error = transportError, Attempts = attempt };
            }
            else
            {
                rawContent = response.Content;
                // 空形狀（[]、{}、只有括號與換行）在解析之前就判定：文法允許陣列開頭時，被擋下思考的模型
                // 最短的合法輸出就是 []；{} 則會被當成「全空欄位」的物件解析成功，要靠 validate 才擋得住。
                // 判定放在這裡（內容層）而不是 ChatAsync 的 Polly 層——後者會立即回傳，第二次嘗試就打不到了
                var emptyShape = AiJsonDiagnostics.DetectEmptyShape(response.Content);
                AiJsonParseOutcome<T>? parseOutcome = emptyShape == null ? AiJson.TryParseDetailed(response.Content, validate) : null;
                var parsed = parseOutcome?.Value;

                var valid = parsed != null && (validate == null || validate(parsed));
                if (valid)
                {
                    // 記憶只看第一次嘗試：後續嘗試帶不帶文法是失敗類別決定的，不是記憶
                    if (attempt == 1)
                        _grammarMemory.ReportFirstAttempt(grammarKey, !grammarSkippedByMemory, FirstAttemptOutcome.Success);
                    if (attempt > 1)
                    {
                        Log.Info("ChatJsonAsync 於第 {Attempt}/{Total} 次嘗試成功，型別={Type}", attempt, totalAttempts, typeof(T).Name);
                    }
                    // 途中有內容層失敗但最終成功：照寫診斷（第一次就成功時 attemptDiagnostics 為空，不寫）
                    WriteDiagnostics<T>(label, model, maxTokens, attempt, attemptDiagnostics, AiJsonDiagnostics.EndedRecovered, grammarSkippedByMemory);
                    return new AiJsonResult<T> { Success = true, Value = parsed, RawContent = rawContent, Attempts = attempt };
                }

                if (parsed == null)
                {
                    lastError = JsonContractError;
                    // 印出回覆預覽方便診斷（截斷、前言文字、格式跑掉等），不然完全是黑盒子；
                    // 只取頭尾各一截、控制在數百字元內，不是把整段回覆存進去
                    var preview = PreviewForLog(response.Content);
                    AttemptLog.Warn(JsonParseFailedTemplate,
                        attempt, totalAttempts, typeof(T).Name, response.Content.Length, preview);
                }
                else
                {
                    lastError = "AI 回覆內容未通過檢查（可能為異常重複文字或欄位不合理）";
                    // JSON 語法沒問題、是內容合理性沒過關：記錄解析出的物件本身（本來就是我們定義的
                    // 小結構，不是原始長文字），才看得出究竟是哪個欄位不合理
                    AttemptLog.Warn(JsonValidationFailedTemplate,
                        attempt, totalAttempts, typeof(T).Name, SafeSerialize(parsed));
                }

                lastCategory = AiJsonDiagnostics.Classify(response.Content, response.FinishReason, parsed != null,
                    parseOutcome?.LastSyntaxValidException != null);
                if (attempt == 1)
                {
                    _grammarMemory.ReportFirstAttempt(grammarKey, !grammarSkippedByMemory,
                        RetryWithoutGrammar(lastCategory) ? FirstAttemptOutcome.Empty : FirstAttemptOutcome.OtherFailure);
                }
                var failedAttempt = AiJsonDiagnostics.BuildAttempt<T>(attempt, response, response.Content, parseOutcome);
                if (failedAttempt != null) attemptDiagnostics.Add(failedAttempt);
            }

        }

        string? finalError = lastError;
        if (lastError == JsonContractError || lastError == EmptyAiResponseException.DefaultMessage)
        {
            finalError = $"{JsonContractError}：{FormatErrorResponseSnippet(rawContent)}";
        }

        // Warn 不是 Error（第 63-2 輪 B-a-4）：這裡是「模型回的格式不對」，呼叫端會降級保留原文、主機日照樣完成；
        // 「AI 服務不通」（傳輸層失敗、主分析完全失敗）才是 Error，由呼叫端另記
        Log.Warn("ChatJsonAsync 最終失敗（{Total} 次嘗試皆未通過），型別={Type}，原因：{Error}",
            totalAttempts, typeof(T).Name, finalError);
        WriteDiagnostics<T>(label, model, maxTokens, totalAttempts, attemptDiagnostics, AiJsonDiagnostics.EndedExhausted, grammarSkippedByMemory);
        return new AiJsonResult<T> { Success = false, RawContent = rawContent, Error = finalError, Attempts = totalAttempts };
    }

    /// <summary>寫 AI JSON 失敗診斷（見 <see cref="AiJsonDiagnostics"/>）；模型與 max_tokens 取實際生效值。</summary>
    private void WriteDiagnostics<T>(string label, string? model, int? maxTokens, int attemptsMade,
        IReadOnlyList<AiJsonAttemptDiagnostics> attempts, string endedBy, bool grammarSkippedByMemory) where T : class
    {
        if (attempts.Count == 0) return;
        AiJsonDiagnostics.Write(label, typeof(T).Name, EffectiveModelName(model), maxTokens ?? _maxTokens, attemptsMade, endedBy, attempts,
            grammarSkippedByMemory ? true : null);
    }

    /// <summary>診斷與記憶鍵用的模型名稱：Azure 沒有 model 欄位，記部署名稱</summary>
    private string EffectiveModelName(string? model) =>
        _provider == AiProviders.AzureOpenAi
            ? _azureDeployment
            : (!string.IsNullOrWhiteSpace(model) ? model! : _defaultModel);

    /// <summary>
    /// JSON 契約不符的錯誤訊息。收斂成常數：產生處、判定處與最終訊息組裝處各有一份字面值時，
    /// 改文案會讓「要不要附上回覆片段」的判定靜默失效（訊息照樣顯示，片段卻消失）。
    /// </summary>
    internal const string JsonContractError = "AI 回覆不是合法 JSON 或格式不符契約";

    // 逐次嘗試的兩個 Warn 範本。診斷匯出的「歷次失敗統計」從已寫入執行紀錄的訊息比對字首與型別標記，
    // 所以字首、型別標記、回覆片段標記都抽成常數，產生處與匯出共用，不各寫一份字面值
    // （改文案時兩邊同步；比對不到只會讓統計變 0，不影響任何判定）。
    internal const string JsonParseFailedPrefix = "JSON 解析失敗（第 ";
    internal const string JsonValidationFailedPrefix = "JSON 內容檢查未通過（第 ";
    internal const string JsonFailureTypeMarker = "，型別=";
    internal const string JsonParseFailedPreviewMarker = "預覽：";
    internal const string JsonValidationParsedMarker = "解析結果：";

    private const string JsonParseFailedTemplate =
        JsonParseFailedPrefix + "{Attempt}/{Total} 次）" + JsonFailureTypeMarker + "{Type}，回覆長度={ResponseChars}，"
        + JsonParseFailedPreviewMarker + "{Preview}";

    private const string JsonValidationFailedTemplate =
        JsonValidationFailedPrefix + "{Attempt}/{Total} 次）" + JsonFailureTypeMarker + "{Type}，"
        + JsonValidationParsedMarker + "{Parsed}";

    /// <summary>
    /// AI 契約失敗時附加於錯誤訊息的回覆片段長度上限（300 字元）。
    /// 理由：錯誤訊息會寫入 lf_batch_run_logs 與 batch_runs 的摘要，
    /// 必須能單行顯示並控制日誌資料庫空間，不能無上限傾印整段 AI 原始輸出。
    /// </summary>
    public const int MaxErrorResponseSnippetLength = 300;

    internal static string FormatErrorResponseSnippet(string? rawContent)
    {
        if (string.IsNullOrWhiteSpace(rawContent))
        {
            return "（空回覆）";
        }

        var folded = System.Text.RegularExpressions.Regex.Replace(rawContent, @"\s+", " ").Trim();
        if (folded.Length == 0)
        {
            return "（空回覆）";
        }

        if (folded.Length > MaxErrorResponseSnippetLength)
        {
            return folded[..MaxErrorResponseSnippetLength] + "…";
        }

        return folded;
    }

    /// <summary>
    /// ChatJsonAsync 重試時將上次失敗原因與回覆片段附加在使用者 prompt 尾端，要求模型修正。
    /// </summary>
    private static string BuildRetryPrompt(string originalPrompt, string lastError, string? rawContent, bool withoutGrammar)
    {
        var preview = string.IsNullOrWhiteSpace(rawContent) ? "（無回覆內容）" : PreviewForLog(rawContent);
        var closing = withoutGrammar ? RetryClosingWithoutGrammar : RetryClosingWithGrammar;
        return $"{originalPrompt}\n\n【前次嘗試失敗，請修正後重新回答】\n失敗原因：{lastError}\n前次回覆片段：{preview}\n{closing}";
    }

    /// <summary>重試提示的尾句：這次請求仍帶文法（response_format），模型只能直接輸出 JSON</summary>
    internal const string RetryClosingWithGrammar = "請修正上述問題，並嚴格依要求輸出合法的 JSON。";

    /// <summary>
    /// 第一次嘗試就不帶文法（跨呼叫記憶判定）的提示尾句：與 <see cref="RetryClosingWithoutGrammar"/> 同意思，
    /// 但還沒有失敗過，所以不含「修正上述問題」。
    /// </summary>
    internal const string FirstAttemptClosingWithoutGrammar =
        "你可以先簡短思考，但最後必須只輸出一個 JSON 物件（以 { 開頭、以 } 結尾），不要輸出空陣列或空物件。";

    /// <summary>重試提示的尾句：這次請求不帶文法，模型可以先思考，但最後只能輸出一個 JSON 物件</summary>
    internal const string RetryClosingWithoutGrammar =
        "請修正上述問題。你可以先簡短思考，但最後必須只輸出一個 JSON 物件（以 { 開頭、以 } 結尾），不要輸出空陣列或空物件。";

    /// <summary>
    /// 上一次失敗的類別是否該讓下一次關掉文法。只有「模型什麼都沒說」（empty，含 []、{}）與「完全沒有 JSON」（no_json）
    /// ——這兩種是文法把模型的思考擋成最短合法輸出的典型徵兆；內容檢查沒過（validation）、截斷、型別不符、
    /// 其他解析失敗都是模型有寫出東西，維持文法才能保證語法合法。
    /// </summary>
    internal static bool RetryWithoutGrammar(string? lastCategory) =>
        lastCategory is AiJsonDiagnostics.CategoryEmpty or AiJsonDiagnostics.CategoryNoJson;

    /// <summary>把解析出的（已是我們自訂的小型結構化物件，不是原始長文字）結果序列化成一行方便寫入 log，
    /// 並保守截斷長度以防單一欄位異常冗長時仍把 log 撐大</summary>
    private static string SafeSerialize<T>(T value)
    {
        try
        {
            var json = JsonSerializer.Serialize(value);
            return json.Length > 500 ? json[..500] + "...(截斷)" : json;
        }
        catch
        {
            return "(無法序列化)";
        }
    }

    /// <summary>把回覆頭尾各取一截、攤平成單行，方便印在 console 診斷格式問題而不洗版</summary>
    private static string PreviewForLog(string content, int headLength = 120, int tailLength = 60)
    {
        var flat = string.Join(' ', content.Split('\r', '\n').Where(s => s.Length > 0));
        if (flat.Length <= headLength + tailLength)
        {
            return flat;
        }
        return $"{flat[..headLength]} …(共 {content.Length} 字元)… {flat[^tailLength..]}";
    }

    /// <summary>
    /// 依據 <see cref="AiSettings"/> 解析請求端點 URL 與對應的驗證標頭設定（五十輪批次 F-1b）。
    /// AIService 與 AI 探活服務共用此邏輯，確保兩者端點與認證組裝一致。
    /// </summary>
    public static (string RequestUrl, Action<HttpRequestHeaders> ApplyAuth) ResolveEndpointAndAuth(AiSettings settings)
    {
        var provider = AiProviders.Normalize(settings.Provider);
        if (provider == AiProviders.AzureOpenAi)
        {
            var baseUrl = (settings.BaseUrl ?? "").TrimEnd('/');
            var deployment = settings.AzureDeployment?.Trim() ?? "";
            var apiVersion = string.IsNullOrWhiteSpace(settings.AzureApiVersion) ? AiProviders.DefaultAzureApiVersion : settings.AzureApiVersion.Trim();
            var url = $"{baseUrl}/openai/deployments/{deployment}/chat/completions?api-version={apiVersion}";
            Action<HttpRequestHeaders> applyAuth = headers =>
            {
                if (!string.IsNullOrWhiteSpace(settings.ApiKey))
                {
                    headers.TryAddWithoutValidation("api-key", settings.ApiKey);
                }
            };
            return (url, applyAuth);
        }
        else if (provider == AiProviders.OpenAi)
        {
            var baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? "https://api.openai.com" : settings.BaseUrl.TrimEnd('/');
            var url = BuildOpenAiCompatibleChatUrl(baseUrl);
            Action<HttpRequestHeaders> applyAuth = headers =>
            {
                if (!string.IsNullOrWhiteSpace(settings.ApiKey))
                {
                    headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
                }
            };
            return (url, applyAuth);
        }
        else
        {
            var baseUrl = (settings.BaseUrl ?? "").TrimEnd('/');
            var url = BuildOpenAiCompatibleChatUrl(baseUrl);
            Action<HttpRequestHeaders> applyAuth = headers =>
            {
                if (!string.IsNullOrWhiteSpace(settings.ApiKey))
                {
                    headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
                }
            };
            return (url, applyAuth);
        }
    }

    private static string BuildOpenAiCompatibleChatUrl(string baseUrl)
    {
        var trimmed = baseUrl.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var baseUri))
        {
            // BaseUrl may be an origin, a reverse-proxy prefix, or already include the
            // OpenAI-compatible /v1 segment. Append to the URI path so any legitimate
            // proxy query remains a query (and is never mistaken for part of the path).
            var path = baseUri.AbsolutePath.TrimEnd('/');
            var route = path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
                ? "chat/completions"
                : "v1/chat/completions";
            var builder = new UriBuilder(baseUri)
            {
                Path = $"{path}/{route}"
            };
            return builder.Uri.ToString();
        }

        // Retain the existing deferred-invalid-URL behavior for incomplete legacy settings;
        // configured absolute HTTP(S) URLs take the URI-safe path above.
        return $"{trimmed.TrimEnd('/')}/v1/chat/completions";
    }

    /// <summary>
    /// 自 DB <see cref="SystemSettings"/> 建立對應的 <see cref="AiSettings"/>（五十輪批次 F-1b）。
    /// </summary>
    public static AiSettings BuildSettingsFromDb(SystemSettings db)
    {
        var provider = AiProviders.Normalize(db.AiProvider);
        var model = string.IsNullOrWhiteSpace(db.AiModel) ? AiProviders.DefaultModel(provider) : db.AiModel.Trim();
        var azureDeployment = db.AiAzureDeployment?.Trim() ?? "";
        var azureApiVersion = string.IsNullOrWhiteSpace(db.AiAzureApiVersion) ? AiProviders.DefaultAzureApiVersion : db.AiAzureApiVersion.Trim();
        var apiKey = CryptoHelper.IsEncrypted(db.AiApiKeyEnc) && CryptoHelper.TryDecrypt(db.AiApiKeyEnc, out var key) ? key : "";

        return new AiSettings
        {
            Provider = provider,
            BaseUrl = (db.AiBaseUrl ?? "").Trim(),
            ApiKey = apiKey,
            Model = model,
            AzureDeployment = azureDeployment,
            AzureApiVersion = azureApiVersion
        };
    }

    private class EmptyAiResponseException : Exception
    {
        /// <summary>預設訊息：<see cref="AIService.ChatJsonAsync"/> 以此判定是否附上回覆片段，因此收斂成常數。</summary>
        public const string DefaultMessage = "模型回傳空內容";

        public EmptyAiResponseException() : base(DefaultMessage) { }
    }

    /// <summary>HTTP 狀態碼是成功，但回應本體不是合法 JSON（常見於中間 proxy/gateway 用 200
    /// 回傳純文字/HTML 錯誤頁）。視為暫時性失敗交給 Polly 重試，而不是直接判定整次呼叫失敗。</summary>
    private class AiEnvelopeParseException : Exception
    {
        public AiEnvelopeParseException(JsonException inner) : base("AI 回應信封不是合法 JSON", inner) { }
    }

    private class OpenAIRequest
    {
        [JsonPropertyName("model")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Model { get; set; }

        [JsonPropertyName("messages")]
        public List<OpenAIMessage> Messages { get; set; } = new();

        [JsonPropertyName("temperature")]
        public double Temperature { get; set; } = 0.2;

        [JsonPropertyName("response_format")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public OpenAIResponseFormat? ResponseFormat { get; set; }

        [JsonPropertyName("max_tokens")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? MaxTokens { get; set; }

        [JsonPropertyName("frequency_penalty")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public double? FrequencyPenalty { get; set; }

        [JsonPropertyName("presence_penalty")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public double? PresencePenalty { get; set; }
    }

    private class OpenAIResponseFormat
    {
        [JsonPropertyName("type")]
        public string Type { get; set; } = "json_object";
    }

    private class OpenAIMessage
    {
        [JsonPropertyName("role")]
        public string Role { get; set; } = string.Empty;

        [JsonPropertyName("content")]
        public string Content { get; set; } = string.Empty;
    }

    /// <summary>
    /// 回應裡的 message（只讀，不會被序列化進請求）。<c>content</c> 以外的思考欄位只為診斷而讀：
    /// llama.cpp 等伺服器會把模型的思考放在 <c>reasoning_content</c>（部分實作叫 <c>reasoning</c>），
    /// 用 JsonElement 接，伺服器給了意料之外的型別也不能讓信封解析失敗而改變呼叫行為。
    /// </summary>
    private class OpenAIResponseMessage
    {
        [JsonPropertyName("content")]
        public string? Content { get; set; }

        [JsonPropertyName("reasoning_content")]
        public JsonElement? ReasoningContentRaw { get; set; }

        [JsonPropertyName("reasoning")]
        public JsonElement? ReasoningRaw { get; set; }

        /// <summary>思考文字的字元數（兩個欄位擇一，先看 reasoning_content）；兩者都沒有字串為 null</summary>
        [JsonIgnore]
        public int? ReasoningChars =>
            ReasoningContentRaw is { ValueKind: JsonValueKind.String } a ? a.GetString()!.Length
            : ReasoningRaw is { ValueKind: JsonValueKind.String } b ? b.GetString()!.Length
            : null;
    }

    private class OpenAIResponse
    {
        [JsonPropertyName("choices")]
        public List<OpenAIChoice> Choices { get; set; } = new();

        /// <summary>OpenAI／Azure／llama.cpp 都會回；部分地端模型省略，故可為 null</summary>
        [JsonPropertyName("usage")]
        public OpenAIUsage? Usage { get; set; }
    }

    private class OpenAIUsage
    {
        [JsonPropertyName("prompt_tokens")]
        public int PromptTokens { get; set; }

        [JsonPropertyName("completion_tokens")]
        public int CompletionTokens { get; set; }

        [JsonPropertyName("total_tokens")]
        public int TotalTokens { get; set; }
    }

    private class OpenAIChoice
    {
        // 回應用獨立的只讀型別：OpenAIMessage 同時用於請求序列化，不能讓請求多出 reasoning_content
        [JsonPropertyName("message")]
        public OpenAIResponseMessage Message { get; set; } = new();

        /// <summary>
        /// stop／length／content_filter…；部分伺服器省略。用 JsonElement 接而不是 string：
        /// 這個欄位只為診斷而讀，伺服器給了意料之外的型別也不能讓信封解析失敗而改變呼叫行為。
        /// </summary>
        [JsonPropertyName("finish_reason")]
        public JsonElement? FinishReasonRaw { get; set; }

        [JsonIgnore]
        public string? FinishReason =>
            FinishReasonRaw is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
    }

    /// <summary>單次 HTTP 回應的診斷資訊（原始回覆長度、token 用量、結束原因、清洗前原文頭尾、思考欄位長度）</summary>
    private sealed record ChatCallInfo(int ResponseChars, int? PromptTokens, int? CompletionTokens, string? FinishReason,
        int? RawChars, string? RawHead, string? RawTail, int? ReasoningChars);

    /// <summary>
    /// 釋放 HttpClient 與請求佇列；可重複呼叫。Dispose 後再呼叫 ChatAsync／ChatJsonAsync 擲 <see cref="ObjectDisposedException"/>。
    /// 呼叫端必須在該實例的所有呼叫結束後才釋放（背景排程每個主機分片一個實例，分片結束即釋放）。
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _httpClient.Dispose();
        _requestQueue.Dispose();
    }
}
