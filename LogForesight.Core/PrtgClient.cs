using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using LogForesight.Core.Models;
using LogForesight.Core.Service;
using NLog;

namespace LogForesight.Core;

/// <summary>Raised when a caller's authorization or source fence changes while waiting for request admission.</summary>
public sealed class PrtgPreSendFenceException(string reason) : Exception(reason)
{
    public string Reason { get; } = reason;
}

/// <summary>
/// <see cref="PrtgClientException"/> 的失敗類型。呼叫端要判斷「重試有沒有意義」只能讀它與
/// <see cref="PrtgClientException.StatusCode"/>，不得比對訊息字串（訊息會隨在地化與措辭改動）。
/// </summary>
public enum PrtgFailureKind
{
    /// <summary>未分類（設定錯誤、回應格式不符、超過大小上限等）；重試不會改變結果。</summary>
    Other = 0,

    /// <summary>HTTP 請求逾時（HttpClient 逾時或讀取回應時逾時）。</summary>
    Timeout,

    /// <summary>連線層失敗（連不上、連線被重設、讀取中斷）。</summary>
    Transport,

    /// <summary>伺服器回了非成功的 HTTP 狀態碼，碼在 <see cref="PrtgClientException.StatusCode"/>。</summary>
    HttpStatus,

    /// <summary>憑證本身不被接受（登入失敗、passhash 取得失敗，或同一個 client 已黏住的憑證失敗）。</summary>
    Credential,

    /// <summary>
    /// HTTP 200 但內容是 PRTG 的空白「OK」頁（<c>&lt;B class="no-content"&gt;OK&lt;/B&gt;</c>）：PRTG 在伺服器端放棄處理
    /// （忙碌、處理逾時、核心服務異常）時這樣回，昨天同一查詢可以成功；不是認證錯誤（那會是 401 或登入頁），值得等一下再試。
    /// </summary>
    EmptyPage
}

/// <summary>
/// PRTG 連線／存取例外。訊息保證不含敏感的 token、密碼或 passhash 資訊，可直接顯示給操作者或寫入 log。
/// </summary>
public class PrtgClientException : Exception
{
    public PrtgClientException(string message, Exception? inner = null,
        PrtgFailureKind kind = PrtgFailureKind.Other, int? statusCode = null, TimeSpan? retryAfter = null) : base(message, inner)
    {
        Kind = kind;
        StatusCode = statusCode;
        RetryAfter = retryAfter;
    }

    /// <summary>失敗類型；未分類為 <see cref="PrtgFailureKind.Other"/>。</summary>
    public PrtgFailureKind Kind { get; }

    /// <summary>HTTP 狀態碼（只有伺服器真的回了狀態碼的失敗才有值）。</summary>
    public int? StatusCode { get; }

    /// <summary>
    /// 伺服器以 <c>Retry-After</c> 標頭要求的等待時間（秒數或日期格式皆已換算成從現在起的長度）；
    /// 沒有標頭、無法解析或已經過期（零或負值）時為 null。呼叫端不自己解析標頭字串。
    /// </summary>
    public TimeSpan? RetryAfter { get; }

    /// <summary>
    /// 逾時發生在「建立連線」階段（TCP 連線與 TLS 交握在連線逾時內沒有完成），請求還沒送到 PRTG。
    /// 只在 <see cref="Kind"/> 為 <see cref="PrtgFailureKind.Timeout"/> 時可能為 true；<see cref="Kind"/> 不因此改變，
    /// 既有以 <see cref="Kind"/> 判斷重試的呼叫端（分頁查詢）行為不變。
    /// </summary>
    public bool IsConnectPhase { get; init; }
}

/// <summary>Transport metadata is retained separately from the sensor's measurement clock.</summary>
public sealed record PrtgSourceResponse(string Content, DateTimeOffset? HttpDateUtc, DateTimeOffset ReceivedAtUtc,
    TimeSpan? TransportElapsed = null, TimeSpan? BudgetWait = null);

/// <summary>
/// PRTG 監控系統 HTTP 存取客戶端（PRTG 第 1 輪批次B、第 2 輪批次A）。
/// 負責與 PRTG API 進行 HTTP 通訊，自動在 Query String 附加 API Token 或帳號與 passhash。
/// 不抽介面、不加重試、不加節流、不加分頁（等待重試在 <c>PrtgTablePager</c>，依 <see cref="PrtgClientException.Kind"/> 判斷）。
/// </summary>
public sealed class PrtgClient : IDisposable
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    private readonly string _baseUrl;
    private readonly bool _usesUsernameAuth;
    private readonly bool _needsPasshashExchange;
    private readonly string _token;
    private readonly string _username;
    private readonly string _password;
    private readonly HttpClient _http;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _passhashLock = new(1, 1);
    private string? _cachedPasshash;
    private string? _credentialFailure;
    private bool _disposed;

    /// <summary>作業開始前設定；HTTP 發送前及回應後的安全取消點（含認證交換）。</summary>
    public Action? OperationCheckpoint { private get; set; }

    private void Checkpoint(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        OperationCheckpoint?.Invoke();
        ct.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// 單一回應的緩衝上限：256 MB。回應會整包讀成字串，沒有上限時一次過大的取數範圍會把站台記憶體吃光；
    /// 超過就擲 <see cref="PrtgClientException"/> 要使用者縮小範圍。
    /// </summary>
    internal const long MaxResponseBytes = 256L * 1024 * 1024;

    internal TimeSpan Timeout => _http.Timeout;
    internal HttpMessageHandler Handler { get; }
    public PrtgRequestBudget? Budget { get; }
    /// <summary>Workload lane used when acquiring the shared in-flight slot.</summary>
    public PrtgRequestPurpose RequestPurpose { get; set; } = PrtgRequestPurpose.General;
    /// <summary>Optional diagnostic hook invoked when a shared-budgeted Table request is admitted to transport.</summary>
    public Action? TableRequestSent { get; set; }
    /// <summary>Table quota/permit/lane waiting only; excludes authentication exchange, HTTP and response reads.</summary>
    public Action<TimeSpan>? TableBudgetAdmissionWaitObserved { get; set; }

    public PrtgClient(
        string baseUrl,
        string tokenOrEmpty,
        int timeoutSeconds,
        bool ignoreSslErrors,
        HttpMessageHandler? handler,
        string authMode,
        string usernameOrEmpty,
        string passwordOrEmpty,
        string passhashOrEmpty,
        PrtgRequestBudget? budget = null,
        TimeProvider? timeProvider = null,
        string? trustedCertificateSha256 = null)
    {
        Budget = budget ?? PrtgRequestBudget.Shared;
        _timeProvider = timeProvider ?? TimeProvider.System;
        if (string.IsNullOrWhiteSpace(baseUrl))
            throw new PrtgClientException("PRTG 未設定連線位址。");

        if (!Uri.TryCreate(baseUrl.TrimEnd('/'), UriKind.Absolute, out var parsed) ||
            (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps) ||
            string.IsNullOrEmpty(parsed.Host))
        {
            throw new PrtgClientException(
                $"PRTG 的連線位址格式不正確：「{UrlSecrets.MaskAddressInput(baseUrl)}」。" +
                "請填寫完整網址，含 https:// 或 http://（例如 https://prtg.corp.local）。");
        }

        _usesUsernameAuth = string.Equals(authMode, PrtgAuthModes.Password, StringComparison.Ordinal) ||
                            string.Equals(authMode, PrtgAuthModes.Passhash, StringComparison.Ordinal);
        _needsPasshashExchange = string.Equals(authMode, PrtgAuthModes.Password, StringComparison.Ordinal);

        if (_usesUsernameAuth && string.IsNullOrWhiteSpace(usernameOrEmpty))
        {
            throw new PrtgClientException("PRTG 帳號不可為空。");
        }

        if (string.Equals(authMode, PrtgAuthModes.Passhash, StringComparison.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(passhashOrEmpty))
            {
                throw new PrtgClientException("PRTG passhash 不可為空。");
            }
            _cachedPasshash = passhashOrEmpty.Trim();
        }

        _baseUrl = baseUrl.TrimEnd('/');
        _token = tokenOrEmpty ?? string.Empty;
        _username = usernameOrEmpty ?? string.Empty;
        _password = passwordOrEmpty ?? string.Empty;

        var ownsHandler = handler == null;
        if (!ServerCertificateTrust.TryNormalize(trustedCertificateSha256, out _))
            throw new PrtgClientException("PRTG 信任的憑證指紋格式不正確，應為 64 個十六進位字元的 SHA-256。");
        // 注入的 handler（測試）不經憑證判定；自建時一律掛上，探測才拿得到伺服器出示的指紋
        _certificateTrust = handler == null ? new ServerCertificateTrust(trustedCertificateSha256, ignoreSslErrors) : null;
        var actualHandler = handler ?? OutboundHttp.CreateHandler(TimeSpan.FromMinutes(5), _certificateTrust);
        Handler = actualHandler;

        _http = new HttpClient(actualHandler, disposeHandler: ownsHandler)
        {
            Timeout = TimeSpan.FromSeconds(Math.Max(timeoutSeconds, 1)),
            MaxResponseContentBufferSize = MaxResponseBytes
        };

        // PRTG 的認證放在查詢字串裡，走 http:// 等於每個請求都以明文送出 token／帳密
        if (UsesPlainHttpWithCredentials(parsed, _token, _usesUsernameAuth))
        {
            Log.Warn("[PRTG] 連線位址是 http://，認證資訊會以明文傳送；正式環境請改用 https://");
        }

        if (ownsHandler && ignoreSslErrors && _certificateTrust!.PinnedSha256 is null)
        {
            Log.Info("[PRTG] PrtgIgnoreSslErrors 已啟用，本連線不驗證 PRTG 憑證（自簽憑證環境的逃生門，正式環境建議改安裝 CA 憑證）");
        }
    }

    internal static bool UsesPlainHttpWithCredentials(Uri baseUri, string token, bool usesUsernameAuth) =>
        baseUri.Scheme == Uri.UriSchemeHttp && (usesUsernameAuth || !string.IsNullOrWhiteSpace(token));

    private readonly ServerCertificateTrust? _certificateTrust;

    /// <summary>最近一次連線時 PRTG 出示的憑證指紋（SHA-256；http 連線或還沒連過為 null）</summary>
    public string? PresentedCertificateSha256 => _certificateTrust?.LastPresentedSha256;

    /// <summary>最近一次連線憑證被拒的原因（本系統的中文說明，可直接顯示）；沒有被拒為 null</summary>
    public string? CertificateRejection => _certificateTrust?.LastRejection;

    /// <summary>
    /// 測試 PRTG 連線：呼叫 sensors 端點取得最少資料以驗證連線位址與認證資訊有效性。
    /// 判定成功條件：HTTP 狀態成功、回應不以 &lt; 開頭（非 HTML 登入頁）、能解析為 JSON 物件。
    /// 成功回傳耗時，失敗擲 <see cref="PrtgClientException"/>。
    /// </summary>
    public async Task<TimeSpan> TestConnectionAsync(CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        // HTML 頁（空白頁、登入頁）由 GetJsonAsync 統一判定並擲例外，這裡拿到的一定是 JSON 文字
        var json = await GetJsonAsync("/api/table.json?content=sensors&columns=objid&count=1", ct);

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new PrtgClientException("PRTG 回傳內容非預期的 JSON 物件格式。");
            }
        }
        catch (JsonException ex)
        {
            throw new PrtgClientException("PRTG 回傳內容非合法的 JSON 格式。", ex);
        }

        sw.Stop();
        return sw.Elapsed;
    }

    /// <summary>
    /// 帳密模式下確保已取得 passhash（同實例只換取一次）。
    /// token 模式不會被呼叫到，若被呼叫直接回傳空字串。
    /// passhash 模式在建構期已預填快取，直接回傳快取值。
    /// </summary>
    private async Task<string> EnsurePasshashAsync(CancellationToken ct)
    {
        if (!_usesUsernameAuth) return string.Empty;

        if (_cachedPasshash != null) return _cachedPasshash;

        // passhash 模式絕不呼叫 getpasshash.htm，走到這裡代表快取沒被正確預填，是程式錯誤而不是使用者輸入問題
        if (!_needsPasshashExchange)
        {
            throw new PrtgClientException("passhash 模式絕不呼叫 getpasshash.htm，走到這裡代表快取未被正確預填。");
        }

        // 憑證錯誤要黏住：每個 sensor 的數值擷取各自呼叫一次 GetJsonAsync，密碼打錯時
        // 若讓每次都重打 getpasshash，三千個 sensor 就是三千次登入失敗——足以觸發
        // PRTG 端的帳號鎖定。傳輸類失敗（連不上、逾時）不黏，那種重試是有意義的。
        if (_credentialFailure != null) throw new PrtgClientException(_credentialFailure, kind: PrtgFailureKind.Credential);

        // 併發保護：FetchValuesAsync 會併發呼叫 GetJsonAsync，
        // 用 SemaphoreSlim(1,1) 確保多個併發請求同時到達時只向 PRTG 請求一次 passhash
        await _passhashLock.WaitAsync(ct);
        try
        {
            if (_cachedPasshash != null) return _cachedPasshash;
            if (_credentialFailure != null) throw new PrtgClientException(_credentialFailure, kind: PrtgFailureKind.Credential);

            // 這是唯一會帶 password 的請求
            var query = $"username={Uri.EscapeDataString(_username)}&password={Uri.EscapeDataString(_password)}";
            var uri = new Uri($"{_baseUrl}/api/getpasshash.htm?{query}", UriKind.Absolute);

            Checkpoint(ct);
            using var lease = Budget == null ? null
                : await Budget.AcquireAsync(PrtgEndpointCategory.Other, ct, RequestPurpose);

            HttpResponseMessage resp;
            Stopwatch? passhashTimer = null;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                Checkpoint(ct);
                if (lease != null) await lease.MarkRequestSentAsync(ct);
                passhashTimer = Stopwatch.StartNew();
                resp = await _http.SendAsync(request, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (HttpRequestException ex) when (IsOverCapacity(ex))
            {
                throw OversizeException(ex);
            }
            catch (Exception ex)
            {
                var sanitized = StripSecrets(ex.Message);
                // 帶上 InnerException：呼叫端要分辨「逾時」與「連不上」只能靠原始例外型別，
                // 訊息字串是在地化的，比對它遲早會錯。
                throw TransportFailure("連線 PRTG 伺服器失敗", sanitized, ex,
                    IsConnectPhaseTimeout(ex, deadlineFired: false, passhashTimer?.Elapsed));
            }

            using (resp)
            {
                Checkpoint(ct);
                if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    throw FailCredentials(PrtgFailureText.ForCredential(true), (int)resp.StatusCode);
                }

                if (!resp.IsSuccessStatusCode)
                {
                    throw new PrtgClientException($"PRTG 伺服器回應錯誤：HTTP {(int)resp.StatusCode}",
                        kind: PrtgFailureKind.HttpStatus, statusCode: (int)resp.StatusCode);
                }

                string text;
                try
                {
                    text = await resp.Content.ReadAsStringAsync(ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (HttpRequestException ex) when (IsOverCapacity(ex))
                {
                    throw OversizeException(ex);
                }
                catch (Exception ex)
                {
                    var sanitized = StripSecrets(ex.Message);
                    throw TransportFailure("讀取 PRTG passhash 回應失敗", sanitized, ex);
                }

                var trimmed = text.Trim();

                // 空白 OK 頁是 PRTG 放棄處理，不黏住：黏住會讓這個 client 之後都不再送請求，還把人引去改本來對的密碼
                if (IsEmptyOkPage(trimmed)) throw EmptyPageException();

                if (trimmed.StartsWith('<'))
                {
                    // 帳密錯時 PRTG 回登入頁，但反向代理維護頁／WAF 阻擋頁同樣是 200+HTML——
                    // 訊息不能一口咬定帳密錯，否則使用者會去改本來對的密碼（真的因此打錯反而觸發鎖定）
                    throw FailCredentials("PRTG 回傳登入頁或 HTML 內容，請確認帳號密碼與連線位址。");
                }

                if (string.IsNullOrWhiteSpace(trimmed))
                {
                    throw FailCredentials("PRTG 未回傳有效的 passhash。");
                }

                _cachedPasshash = trimmed;
                return _cachedPasshash;
            }
        }
        finally
        {
            _passhashLock.Release();
        }
    }

    /// <summary>
    /// 回應超過 <see cref="MaxResponseBytes"/>（<c>MaxResponseContentBufferSize</c>）時 HttpClient 擲的例外。
    /// 以框架提供的錯誤分類判斷：超量回 <see cref="HttpRequestError.ConfigurationLimitExceeded"/>，
    /// 連線被拒是 <see cref="HttpRequestError.ConnectionError"/>、逾時是 TaskCanceledException，都不會落進這裡。
    /// 不比對訊息字串：訊息本地化或框架改版不會讓判定靜默失效。
    /// </summary>
    internal static bool IsOverCapacity(HttpRequestException ex) => HttpResponseLimit.IsExceeded(ex);

    /// <summary>
    /// 讀 <c>Retry-After</c>：秒數格式直接取，日期格式用 <see cref="_timeProvider"/> 換算成從現在起的長度。
    /// 解析交給 <see cref="HttpResponseMessage.Headers"/>，零或負值（已過期的日期）當作沒有。
    /// </summary>
    private TimeSpan? ReadRetryAfter(HttpResponseMessage resp)
    {
        var header = resp.Headers.RetryAfter;
        if (header == null) return null;
        var span = header.Delta ?? (header.Date is { } date ? date - _timeProvider.GetUtcNow() : (TimeSpan?)null);
        return span is { } s && s > TimeSpan.Zero ? s : null;
    }

    private static PrtgClientException EmptyPageException() => new(
        PrtgFailureText.ServerGaveUp, kind: PrtgFailureKind.EmptyPage);

    /// <summary>傳輸層失敗：依種類（逾時／連不上）給中文說明，底層英文原文（已遮蔽憑證）附在後面。</summary>
    private PrtgClientException TransportFailure(string stage, string sanitizedOriginal, Exception ex, bool connectPhase = false)
    {
        // 憑證被拒：原文只會說 SSL 連線失敗，指明是指紋不符或憑證不被信任；重試不會改變結果
        if (ex is HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } &&
            _certificateTrust?.LastRejection is { } rejection)
            return new PrtgClientException($"{stage}：{rejection}", ex, PrtgFailureKind.Other);
        var kind = ClassifyTransportFailure(ex);
        connectPhase &= kind == PrtgFailureKind.Timeout;
        return new PrtgClientException(
            $"{stage}：{PrtgFailureText.WithOriginal(PrtgFailureText.ForTransport(kind, connectPhase), sanitizedOriginal)}", ex, kind)
        {
            IsConnectPhase = connectPhase
        };
    }

    /// <summary>
    /// 逾時是不是發生在建立連線階段。只看型別與時間，不比對訊息字串：
    /// 只有真實連線池（<see cref="SocketsHttpHandler"/>）會有連線逾時；取消類例外、本 client 的請求期限沒到，
    /// 再由經過時間判斷它比較接近哪一個逾時（<see cref="ElapsedIndicatesConnectPhase"/>）。
    /// </summary>
    private bool IsConnectPhaseTimeout(Exception ex, bool deadlineFired, TimeSpan? elapsed)
    {
        if (ex is not OperationCanceledException || deadlineFired || elapsed is not { } spent) return false;
        return Handler is SocketsHttpHandler sockets && ElapsedIndicatesConnectPhase(sockets.ConnectTimeout, _http.Timeout, spent);
    }

    /// <summary>
    /// 經過時間落在連線逾時與請求逾時的中點之前，才算建立連線逾時。
    /// 不以「短於請求逾時」為界：計時器依系統時鐘刻度（Windows 約 15 毫秒）觸發，請求逾時實際可能比設定值早幾毫秒到，
    /// 貼著請求逾時的那一側要算成等候回應逾時，否則呼叫端會對已送到 PRTG 的查詢重試。
    /// 不設「至少等於連線逾時」的下限：連線池讓請求與連線嘗試脫鉤，並行請求可能收到別的請求先開始的連線嘗試的失敗，
    /// 自己的經過時間會短於連線逾時。請求逾時不大於連線逾時時兩者分不開，一律當成等候回應逾時（呼叫端不會因此重試）。
    /// </summary>
    internal static bool ElapsedIndicatesConnectPhase(TimeSpan connectTimeout, TimeSpan requestTimeout, TimeSpan spent)
    {
        if (connectTimeout == System.Threading.Timeout.InfiniteTimeSpan || requestTimeout <= connectTimeout) return false;
        return spent < connectTimeout + (requestTimeout - connectTimeout) / 2;
    }

    /// <summary>讀 400 等錯誤回應的本文（最多 64 KB、讀不到回空字串；不吞呼叫端取消）。</summary>
    private static async Task<string> ReadErrorBodyAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        try
        {
            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            var buffer = new byte[64 * 1024];
            var total = 0;
            int read;
            while (total < buffer.Length && (read = await stream.ReadAsync(buffer.AsMemory(total), ct)) > 0) total += read;
            return System.Text.Encoding.UTF8.GetString(buffer, 0, total);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>PRTG 的空白「OK」頁：73 bytes、<c>class="no-content"</c>、內文只有 OK。登入頁與其他 HTML 不算。</summary>
    internal static bool IsEmptyOkPage(string trimmedBody) =>
        trimmedBody.StartsWith('<') &&
        trimmedBody.Contains("class=\"no-content\"", StringComparison.OrdinalIgnoreCase) &&
        Regex.IsMatch(trimmedBody, @">\s*OK\s*</B>", RegexOptions.IgnoreCase);

    private static PrtgClientException OversizeException(HttpRequestException ex) =>
        new("PRTG 回應超過 256 MB 上限，請縮小取數範圍或降低單次筆數", ex);

    /// <summary>
    /// 記下憑證層級的失敗並回傳要擲出的例外——同一個 client 實例之後不再送出任何需要認證的請求
    /// （換 passhash 與資料請求都算）。只用於「憑證本身不被接受」這類重試也不會成功的失敗；
    /// 傳輸類失敗與 403 不記，那些重試有意義或屬於單一物件的權限問題。
    /// </summary>
    private PrtgClientException FailCredentials(string message, int? statusCode = null)
    {
        _credentialFailure = message;
        return new PrtgClientException(message, kind: PrtgFailureKind.Credential, statusCode: statusCode);
    }

    /// <summary>
    /// 傳輸層例外的類型：逾時（HttpClient 逾時是 TaskCanceledException，呼叫端取消已在上游以 ct 判斷排除）為
    /// <see cref="PrtgFailureKind.Timeout"/>，其餘（連不上、連線中斷）為 <see cref="PrtgFailureKind.Transport"/>。
    /// 只看例外型別，不比對訊息字串。
    /// </summary>
    private static PrtgFailureKind ClassifyTransportFailure(Exception ex) =>
        ex is OperationCanceledException or TimeoutException ? PrtgFailureKind.Timeout : PrtgFailureKind.Transport;

    /// <summary>
    /// 呼叫 PRTG API GET 端點並取得原始 JSON 字串。
    /// </summary>
    public async Task<string> GetJsonAsync(string relativePathAndQuery, CancellationToken ct = default)
        => (await GetResponseCoreAsync(relativePathAndQuery, null, true, ct)).Content;

    public async Task<string> GetBoundedJsonAsync(string relativePathAndQuery, int maximumResponseBytes,
        CancellationToken ct = default, Action? onRequestSent = null, Action<TimeSpan>? onResponseRead = null,
        Action? beforeRequestSent = null)
    {
        if (maximumResponseBytes is < 1 or > 2 * 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(maximumResponseBytes));
        return (await GetResponseCoreAsync(relativePathAndQuery, maximumResponseBytes, true, ct, onRequestSent, onResponseRead,
            beforeRequestSent)).Content;
    }

    public Task<PrtgSourceResponse> GetBoundedJsonResponseAsync(string relativePathAndQuery, int maximumResponseBytes,
        CancellationToken ct = default) => GetBoundedResponseAsync(relativePathAndQuery, maximumResponseBytes, true, ct);

    /// <summary>Authenticated, budgeted, capped XML transport. The caller must parse XML with DTDs disabled.</summary>
    public Task<PrtgSourceResponse> GetBoundedXmlAsync(string relativePathAndQuery, int maximumResponseBytes,
        CancellationToken ct = default) => GetBoundedResponseAsync(relativePathAndQuery, maximumResponseBytes, false, ct);

    private Task<PrtgSourceResponse> GetBoundedResponseAsync(string path, int maximumResponseBytes, bool expectJson, CancellationToken ct)
    {
        if (maximumResponseBytes is < 1 or > 2 * 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(maximumResponseBytes));
        return GetResponseCoreAsync(path, maximumResponseBytes, expectJson, ct);
    }

    private async Task<PrtgSourceResponse> GetResponseCoreAsync(string relativePathAndQuery, int? maximumResponseBytes,
        bool expectJson, CancellationToken ct, Action? onRequestSent = null, Action<TimeSpan>? onResponseRead = null,
        Action? beforeRequestSent = null)
    {
        Checkpoint(ct);
        // 帳號類認證（password／passhash）的憑證失敗要黏住：每個 sensor 的數值擷取各自
        // 呼叫一次這個方法，帳號或 passhash 不對時不擋的話就是「sensor 數 × 認證失敗」，
        // 足以觸發 PRTG 端的帳號鎖定。token 模式不黏——token 失效不會鎖任何帳號。
        if (_usesUsernameAuth && _credentialFailure != null)
        {
            throw new PrtgClientException(_credentialFailure, kind: PrtgFailureKind.Credential);
        }

        var passhash = await EnsurePasshashAsync(ct);
        var uri = BuildUri(relativePathAndQuery, passhash);
        var category = PrtgRequestBudget.Classify(relativePathAndQuery);

        Checkpoint(ct);
        var admissionTimer = Stopwatch.StartNew();
        using var lease = Budget == null ? null : await Budget.AcquireAsync(category, ct, RequestPurpose);
        admissionTimer?.Stop();
        var quotaWait = admissionTimer?.Elapsed ?? TimeSpan.Zero;
        var totalBudgetWait = quotaWait;
        // Create the linked token now, but do not start its HTTP timer until rate/quota admission finishes.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var requestToken = ct;
        Stopwatch? transportTimer = null;

        HttpResponseMessage resp;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            Checkpoint(ct);
            // Purpose-lane pacing is admission delay, like shared quota and permit waits.
            admissionTimer?.Restart();
            // Revalidate after every asynchronous lease wait, immediately before send accounting.
            if (lease != null) await lease.MarkRequestSentAsync(ct, beforeRequestSent);
            else beforeRequestSent?.Invoke();
            if (admissionTimer is not null)
            {
                admissionTimer.Stop();
                totalBudgetWait = quotaWait + admissionTimer.Elapsed;
                if (category == PrtgEndpointCategory.Table)
                    TableBudgetAdmissionWaitObserved?.Invoke(totalBudgetWait);
            }
            transportTimer = Stopwatch.StartNew();
            // Start the HTTP timeout only after every admission delay, immediately before send.
            deadline.CancelAfter(_http.Timeout);
            requestToken = deadline.Token;
            if (category == PrtgEndpointCategory.Table)
            {
                TableRequestSent?.Invoke();
                onRequestSent?.Invoke();
            }
            resp = await _http.SendAsync(request, maximumResponseBytes.HasValue
                ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, requestToken);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (PrtgPreSendFenceException)
        {
            throw;
        }
        catch (HttpRequestException ex) when (IsOverCapacity(ex))
        {
            throw OversizeException(ex);
        }
        catch (Exception ex)
        {
            var sanitized = StripSecrets(ex.Message);
            // 帶上 InnerException：呼叫端要分辨「逾時」與「連不上」只能靠原始例外型別，
            // 訊息字串是在地化的，比對它遲早會錯。
            throw TransportFailure("連線 PRTG 伺服器失敗", sanitized, ex,
                IsConnectPhaseTimeout(ex, deadline.IsCancellationRequested, transportTimer?.Elapsed));
        }

        using (resp)
        {
            Checkpoint(ct);
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                var message = PrtgFailureText.ForCredential(_usesUsernameAuth);

                // 只有 401 才黏：它代表「這組憑證不被接受」，重試不會成功且會累加帳號鎖定計數。
                // 403 不黏——那可能是單一物件的授權不足（其他 sensor 仍讀得到），
                // 黏住會讓一個沒權限的 sensor 拖垮整趟擷取。
                if (_usesUsernameAuth && resp.StatusCode == HttpStatusCode.Unauthorized)
                {
                    throw FailCredentials(message, (int)resp.StatusCode);
                }

                throw new PrtgClientException(message, kind: PrtgFailureKind.HttpStatus, statusCode: (int)resp.StatusCode);
            }

            if (!resp.IsSuccessStatusCode)
            {
                // 400 時 PRTG 會在本文（XML 的 <error> 或 HTML）說明哪裡不對，帶出來才知道怎麼改
                var detail = resp.StatusCode == HttpStatusCode.BadRequest
                    ? StripSecrets(PrtgFailureText.ExtractServerError(await ReadErrorBodyAsync(resp, ct)))
                    : null;
                throw new PrtgClientException(PrtgFailureText.ForHttpStatus((int)resp.StatusCode, detail),
                    kind: PrtgFailureKind.HttpStatus, statusCode: (int)resp.StatusCode, retryAfter: ReadRetryAfter(resp));
            }

            string text;
            try
            {
                if (maximumResponseBytes is { } limit)
                {
                    if (resp.Content.Headers.ContentLength > limit) throw new PrtgClientException("PRTG 探測回應超過有界讀取上限。");
                    await using var stream = await resp.Content.ReadAsStreamAsync(requestToken);
                    using var buffer = new MemoryStream();
                    var chunk = new byte[Math.Min(4096, limit + 1)];
                    int count;
                    while ((count = await stream.ReadAsync(chunk, requestToken)) > 0)
                    {
                        Checkpoint(requestToken);
                        if (buffer.Length + count > limit) throw new PrtgClientException("PRTG 探測回應超過有界讀取上限。");
                        buffer.Write(chunk, 0, count);
                    }
                    text = new System.Text.UTF8Encoding(false, true).GetString(buffer.ToArray());
                }
                else text = await resp.Content.ReadAsStringAsync(requestToken);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (HttpRequestException ex) when (IsOverCapacity(ex))
            {
                throw OversizeException(ex);
            }
            catch (Exception ex)
            {
                var sanitized = StripSecrets(ex.Message);
                throw TransportFailure("讀取 PRTG 回應內容失敗", sanitized, ex);
            }

            var trimmed = text.Trim();
            if (expectJson && IsEmptyOkPage(trimmed)) throw EmptyPageException();

            if (expectJson && trimmed.StartsWith('<'))
            {
                // 不夾帶回應原文：登入頁可能含主機名、使用者名稱等資訊，訊息會進探測輸出與記錄
                throw new PrtgClientException(
                    "PRTG 回傳 HTML 而非 JSON，回應不是預期格式（登入頁代表連線位址或認證資訊有誤；空白頁多半是伺服器端處理逾時或負載過高）。");
            }

            transportTimer?.Stop();
            if (transportTimer is { } completedTransport) onResponseRead?.Invoke(completedTransport.Elapsed);
            return new(text, resp.Headers.Date?.ToUniversalTime(), _timeProvider.GetUtcNow(),
                transportTimer?.Elapsed, totalBudgetWait);
        }
    }

    private Uri BuildUri(string relativePathAndQuery, string? passhash = null)
    {
        var path = relativePathAndQuery.TrimStart('/');
        var separator = path.Contains('?') ? '&' : '?';
        string authQuery;
        if (_usesUsernameAuth)
        {
            authQuery = $"username={Uri.EscapeDataString(_username)}&passhash={Uri.EscapeDataString(passhash ?? string.Empty)}";
        }
        else
        {
            authQuery = $"apitoken={Uri.EscapeDataString(_token)}";
        }
        var url = $"{_baseUrl}/{path}{separator}{authQuery}";
        return new Uri(url, UriKind.Absolute);
    }

    /// <summary>
    /// 把 token、password、passhash 從對外訊息中遮蔽。原文與 URL 編碼後的形式都要遮——底層例外訊息帶的是請求 URL，
    /// 參數在那裡是編碼過的，只比對原文會讓含特殊字元的憑證原樣外流。
    /// </summary>
    private string StripSecrets(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;

        text = MaskSecret(text, _token);
        text = MaskSecret(text, _password);
        text = MaskSecret(text, _cachedPasshash);
        return text;
    }

    private static string MaskSecret(string text, string? secret)
    {
        if (string.IsNullOrEmpty(secret) || string.IsNullOrEmpty(text)) return text;

        var result = text.Replace(secret, "***");
        var escaped = Uri.EscapeDataString(secret);
        if (!string.Equals(escaped, secret, StringComparison.Ordinal))
        {
            result = result.Replace(escaped, "***");
        }
        return result;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _passhashLock.Dispose();
        _http.Dispose();
    }
}
