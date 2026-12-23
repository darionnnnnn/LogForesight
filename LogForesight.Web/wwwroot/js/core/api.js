/**
 * API 呼叫的唯一出口（docs/WEB-SPEC.md §8.1）。
 *
 * 頁面模組**不得直接呼叫 fetch**——信封解析、錯誤提示、401 導頁、CSRF 標頭
 * 這四件事只要有一處漏掉就是一個 bug，集中在這裡就只需要寫對一次。
 */

import { toast } from './ui.js';
import { appUrl, appPath } from './paths.js';
import { rememberSessionNotice } from './session-notice.js';

const CSRF_HEADER = 'X-Requested-By';
const CSRF_VALUE = 'LogForesight';

/**
 * GET 的預設逾時（毫秒）。慢端點沒有逾時時，骨架列會無限停在畫面上，
 * 使用者分不出「還在算」與「已經壞了」——逾時是為了讓等待有盡頭。
 * 呼叫端可用 `{ timeoutMs: 120000 }` 覆寫（例如已知很慢的匯總查詢）。
 */
const GET_TIMEOUT_MS = 60000;


/** API 回傳的業務錯誤。message 是後端組好的中文，可直接顯示 */
export class ApiError extends Error {
    constructor(code, message, status, retryAfterSeconds = null) {
        super(message);
        this.name = 'ApiError';
        this.code = code;
        this.status = status;
        /** 429 時伺服器的 Retry-After（秒）；沒有或不是正整數為 null */
        this.retryAfterSeconds = retryAfterSeconds;
    }
}

/** 讀 Retry-After 標頭（秒）；缺少或不是正整數回 null */
function readRetryAfter(response) {
    const value = Number.parseInt(response.headers?.get?.('Retry-After') ?? '', 10);
    return Number.isFinite(value) && value > 0 ? value : null;
}

// 證據檔保留原始 JSON；讀取有界且完成後才交付 Blob，避免錯誤／部分內容被當成檔案。
async function readJsonDownload(response, options) {
    const limit = options.maxBytes ?? 64 * 1024 * 1024;
    if (!Number.isSafeInteger(limit) || limit < 1 || limit > 64 * 1024 * 1024) {
        throw new RangeError('JSON 下載上限必須介於 1 byte 與 64 MiB。');
    }
    const reject = (code, message) => new ApiError(code, message, response.status);
    if (!/^application\/json(?:\s*;|$)/i.test(response.headers.get('Content-Type') || '') || !response.body) {
        response.body?.cancel().catch(() => {});
        // 非 2xx 且不是 JSON（例如反向代理的 502 HTML）是一般伺服器錯誤，不是「登入狀態有問題」
        if (!response.ok) {
            throw reject('download_http_error', `伺服器暫時無法完成下載（HTTP ${response.status}），請稍後再試。`);
        }
        throw reject('download_invalid_response', '伺服器未提供 JSON 檔案，請確認登入狀態後重試。');
    }
    if (Number(response.headers.get('Content-Length')) > limit) {
        response.body.cancel().catch(() => {});
        throw reject('download_byte_cap', '檔案超過下載上限，請縮小日期範圍；未提供部分檔案。');
    }
    const reader = response.body.getReader();
    let interruption = null;
    const interrupt = error => {
        if (interruption) return;
        interruption = error;
        // cancel 會解除停滯的 read；不等待網路端的取消確認。
        reader.cancel().catch(() => {});
    };
    const abort = () => interrupt(new DOMException('作業已取消。', 'AbortError'));
    const timeoutMs = typeof options.timeoutMs === 'number' && options.timeoutMs > 0
        ? options.timeoutMs : GET_TIMEOUT_MS;
    const timer = setTimeout(() => interrupt(reject('timeout',
        '檔案下載逾時，請縮小日期範圍或稍後重試；未提供部分檔案。')), timeoutMs);
    if (options.signal?.aborted) abort();
    else options.signal?.addEventListener('abort', abort, { once: true });
    try {
        const parts = [];
        let size = 0;
        while (true) {
            if (interruption) throw interruption;
            const { value, done } = await reader.read();
            if (interruption) throw interruption;
            if (done) return new Blob(parts, { type: 'application/json' });
            size += value.byteLength;
            if (size > limit) {
                interrupt(reject('download_byte_cap',
                    '檔案超過下載上限，請縮小日期範圍；未提供部分檔案。'));
                throw interruption;
            }
            parts.push(value);
        }
    } catch (error) {
        reader.cancel().catch(() => {});
        if (error instanceof ApiError || error.name === 'AbortError') throw error;
        throw reject('download_failed', '檔案傳輸中斷，請稍後重試；未提供部分檔案。');
    } finally {
        clearTimeout(timer);
        options.signal?.removeEventListener('abort', abort);
        reader.releaseLock();
    }
}

/** 從 Content-Disposition 取檔名（支援 filename*=UTF-8'' 與一般 filename=）；取不到回傳 null，由呼叫端給預設 */
function filenameFromDisposition(response) {
    const disposition = response.headers?.get?.('Content-Disposition') || '';
    const star = disposition.match(/filename\*\s*=\s*(?:UTF-8|utf-8)''([^;\n]+)/);
    if (star) {
        try { return decodeURIComponent(star[1].trim().replace(/^"|"$/g, '')); } catch { /* 退回一般 filename */ }
    }
    const plain = disposition.match(/filename\s*=\s*("([^"]*)"|[^;\n]*)/);
    const name = plain ? (plain[2] ?? plain[1]).trim().replace(/^"|"$/g, '') : '';
    return name || null;
}

async function request(method, url, body, options = {}) {
    const init = {
        method,
        headers: { 'Accept': 'application/json' },
        // Cookie 是 HttpOnly，JS 讀不到 token，但同源請求會自動帶上
        credentials: 'same-origin'
    };

    if (method !== 'GET') {
        init.headers[CSRF_HEADER] = CSRF_VALUE;
    }
    // 背景輪詢（非使用者操作）：伺服器不滑動延長閒置時限，前景分頁開著也會閒置登出
    if (options.background === true) init.headers['X-Lf-Background'] = '1';

    if (body !== undefined && body !== null) {
        if (options.rawBytes === true) {
            const size = body instanceof Blob ? body.size : body?.byteLength;
            if (!(body instanceof Blob || body instanceof ArrayBuffer || ArrayBuffer.isView(body)) ||
                !Number.isSafeInteger(size) || size < 1 || size > 4 * 1024 * 1024) {
                throw new RangeError('診斷傳輸每片必須為 1 byte 至 4 MiB 的原始位元組。');
            }
            init.headers['Content-Type'] = 'application/octet-stream';
            init.body = body;
        } else if (body instanceof FormData) {
            // 檔案上傳：Content-Type 必須讓瀏覽器自己帶（它要在裡面附 multipart boundary），
            // 手動指定會讓後端解不出欄位
            init.body = body;
        } else {
            init.headers['Content-Type'] = 'application/json';
            init.body = JSON.stringify(body);
        }
    }

    // GET 與明確標示為唯讀的 POST 查詢加逾時；一般 POST／PUT／DELETE 不加：
    // 測試連線、套用匯入這類
    // 長時間寫入操作若在客戶端中止，伺服器仍會繼續做完——使用者看到失敗後再按一次，
    // 就是重複執行（重複匯入、重複套用）。讀取沒有這個副作用，中止是安全的。
    let timedOut = false;
    let timeoutTimer = null;
    let signalRelay = null;
    if (options.signal) init.signal = options.signal;
    if (method === 'GET' || (method === 'POST' && options.readOnly === true)) {
        const timeoutMs = typeof options.timeoutMs === 'number' && options.timeoutMs > 0
            ? options.timeoutMs
            : GET_TIMEOUT_MS;
        const controller = new AbortController();
        init.signal = controller.signal;
        if (options.signal) {
            signalRelay = () => controller.abort(options.signal.reason);
            if (options.signal.aborted) signalRelay();
            else options.signal.addEventListener('abort', signalRelay, { once: true });
        }
        timeoutTimer = setTimeout(() => { timedOut = true; controller.abort(); }, timeoutMs);
    }

    let response;
    try {
        response = await fetch(appUrl(url), init);
    } catch (networkError) {
        if (options.signal?.aborted) throw new DOMException('作業已取消。', 'AbortError');
        // 逾時與網路層失敗要分得開：前者該縮小查詢範圍，後者該看網路或站台是否還活著
        if (timedOut) {
            const message = '查詢逾時，請縮小查詢範圍（例如時間區間）或稍後再試。';
            if (options.silent !== true) toast(message, 'danger');
            throw new ApiError('timeout', message, 0);
        }
        // 網路層失敗（站台重啟、連線中斷）與業務錯誤是不同的情況，訊息要說得出差別，
        // 否則使用者只會看到「失敗」而不知道該重試還是該找人
        const message = '無法連線到伺服器，請確認網路狀態後重試。';
        if (options.silent !== true) toast(message, 'danger');
        throw new ApiError('network_error', message, 0);
    } finally {
        // 收到回應就停錶：計時器若在讀 body 的期間觸發，會把已經在傳的回應串流中止掉
        if (timeoutTimer !== null) clearTimeout(timeoutTimer);
        if (signalRelay !== null) options.signal.removeEventListener('abort', signalRelay);
    }

    // 401：登入逾期或帳號已停用 → 導回登入頁，並記住原本要去的位置
    // 例外：登入頁本身送出的登入請求 401 是「帳號或密碼錯誤」，不是「登入逾期」——
    // 整頁轉址會讓 login.js 的錯誤訊息顯示與輸入內容保留全部失效（訊息閃一下就被
    // 蓋成「登入已逾期」）。此時放行到下面的一般錯誤處理，讓後端訊息正常顯示。
    const isLoginAttempt = appPath() === '/login' || url === '/api/auth/login';
    if (response.status === 401 && !isLoginAttempt) {
        // 後端 401 信封的拒絕原因（已登出、帳號已停用、登入已逾期）：轉址會丟掉訊息，先記下給登入頁顯示一次
        try { rememberSessionNotice((await response.clone().json())?.error?.message); } catch { /* 沒有可讀的信封就不記 */ }
        // returnUrl 記的是 app 內路徑（不含掛載前綴），登入後由 login.js 用 appUrl 還原
        const returnUrl = encodeURIComponent(appPath() + location.search);
        location.href = appUrl(`/login?returnUrl=${returnUrl}`);
        throw new ApiError('auth_expired', '登入已逾期', 401);
    }

    let payload = null;
    if (options.downloadJson === true) {
        try {
            const blob = await readJsonDownload(response, options);
            if (response.ok) {
                return options.downloadMeta === true
                    ? { blob, filename: filenameFromDisposition(response) }
                    : blob;
            }
            try { payload = JSON.parse(await blob.text()); } catch { payload = null; }
        }
        catch (error) {
            if (error.name !== 'AbortError' && options.silent !== true) toast(error.message, 'danger');
            throw error;
        }
    } else {
        try { payload = await response.json(); } catch { payload = null; }
    }

    if (!response.ok || !payload || payload.success !== true) {
        const code = payload?.error?.code ?? (response.status === 403 ? 'forbidden' : 'server_error');
        const message = payload?.error?.message ?? (response.status === 403
            ? '目前沒有權限操作此範圍，請核對所選項目及可見權限。'
            : '系統發生未預期的錯誤，請稍後再試。');
        if (options.silent !== true) toast(message, 'danger');
        throw new ApiError(code, message, response.status, readRetryAfter(response));
    }

    return payload.data;
}

/** 物件網址保留時間：給瀏覽器足夠時間開始讀取下載內容 */
const OBJECT_URL_REVOKE_DELAY_MS = 40_000;

/**
 * 把 blob 以暫時 <a download> 觸發瀏覽器儲存，移除元素後延遲才 revoke 物件網址
 * （部分瀏覽器在 click() 同步回傳後才開始讀取，立刻 revoke 會讓下載失敗）。
 * 搭配 api.download 使用：錯誤已在取檔階段丟出，不會走到這裡把整頁換成錯誤內容。
 */
export function saveBlobAsFile(blob, filename) {
    const objectUrl = URL.createObjectURL(blob);
    const link = document.createElement('a');
    link.href = objectUrl;
    link.download = filename;
    document.body.appendChild(link);
    try {
        link.click();
    } finally {
        document.body.removeChild(link);
        setTimeout(() => URL.revokeObjectURL(objectUrl), OBJECT_URL_REVOKE_DELAY_MS);
    }
}

export const api = {
    get: (url, options) => request('GET', url, null, options),
    downloadJson: (url, options) => request('GET', url, null, { ...options, downloadJson: true }),
    /**
     * 下載 JSON 檔：沿用有界讀取、逾時與 401 導登入，回傳 { blob, filename }（filename 取自
     * Content-Disposition，沒有則為 null，由呼叫端給預設）。失敗一律丟 ApiError，不整頁跳轉。
     */
    download: (url, options) => request('GET', url, null, { ...options, downloadJson: true, downloadMeta: true }),
    post: (url, body, options) => request('POST', url, body, options),
    // 大範圍查詢使用 POST body，仍經相同 CSRF／登入／信封與取消處理。
    readOnlyPost: (url, body, options) => request('POST', url, body, { ...options, readOnly: true }),
    put: (url, body, options) => request('PUT', url, body, options),
    putBytes: (url, body, options) => request('PUT', url, body, { ...options, rawBytes: true }),
    delete: (url, options) => request('DELETE', url, null, options)
};

/**
 * 目前登入者。多個頁面模組都需要（側欄、功能鈕顯示），快取避免每頁重複請求。
 *
 * **這是 async，呼叫端一定要 await。** 忘了 await 不會報錯——拿到的是 Promise，
 * 而 `promise.isServerAdmin`／`promise.capabilities` 都是 `undefined`，
 * 任何比較都恆為 false，判斷因此**靜默失效**（user-detail.js 曾因此讓整個
 * serverAdmin 的可見範圍修正完全沒有生效）。
 *
 * 頁面模組的既有慣例是把它放進 `load()` 的 `Promise.all` 一起取、存成模組變數，
 * 同步的渲染函式再讀那個變數——它有快取，這樣做是零額外成本。
 */
let currentUserRequest = null;

/** 快取的是請求本身：同時呼叫的人共用同一支（失敗也只提示一次）；失敗後清掉，下次重送 */
export function getCurrentUser() {
    if (currentUserRequest === null) {
        const request = api.get('/api/auth/me').catch(error => {
            if (currentUserRequest === request) currentUserRequest = null;
            throw error;
        });
        currentUserRequest = request;
    }
    return currentUserRequest;
}

export function hasCapability(user, capability) {
    return Array.isArray(user?.capabilities) && user.capabilities.includes(capability);
}

/** 能不能開某位處理人的工作頁：本人，或具 Assign／ViewAll（後端對其他人照樣 403，這裡只決定要不要做成連結） */
export function canViewHandlerPage(user, handlerId) {
    return (user?.userId != null && user.userId === handlerId)
        || hasCapability(user, 'Assign') || hasCapability(user, 'ViewAll');
}

/**
 * 顯示層設定的公開子集（docs/archive/FEEDBACK-3-PLAN.md #8）：目前哪些日風險等級顯示中。
 * 與 getCurrentUser 同樣的快取理由——多個頁面模組（儀表板、報表、問題查詢）都需要，
 * 避免每頁重複請求；此設定在單次頁面瀏覽期間不會變（管理者另開分頁改設定不影響本頁）。
 *
 * 失敗降級為「全顯示」而不是拋出：呼叫端都把它放進頁面初始化的 Promise.all，這是
 * 純加值資訊，不能讓它的一次網路失敗拖垮整頁載入。失敗不寫入快取——下一頁還有機會取到。
 */
let displaySettingsCache = null;

/** 讓下一次 getDisplaySettings 重新向伺服器取（長時間不重新整理的頁面用，例如報表大螢幕） */
export function clearDisplaySettingsCache() {
    displaySettingsCache = null;
}

export async function getDisplaySettings() {
    if (displaySettingsCache === null) {
        try {
            displaySettingsCache = await api.get('/api/settings/display', { silent: true });
        } catch {
            return { visibleDayRiskLevels: ['高', '中', '低'] };
        }
    }
    return displaySettingsCache;
}

/**
 * AI 是否可用（回饋第 45 輪 A4）：原本 runs／records／record-detail／dashboard／netiq 五個
 * 頁面各自打一次 /api/ai/status、各存一份旗標，同一次頁面載入重複請求且錯誤處理各寫各的。
 * 收斂到這裡，比照 getCurrentUser／getDisplaySettings 的模組快取模式。
 *
 * 回傳三態：true／false 是後端明確回答；**null＝還沒問到或這次沒問到**（失敗不寫入快取，
 * 同一頁之後還有機會取到）。只做真值判斷的呼叫端把 null 當不可用——AI 是加值功能，寧可少顯示
 * 一顆按鈕，也不要讓使用者按下去才發現後端根本沒設定；排程頁比對明確的 false，網路偶發失敗
 * 才不會被畫成「AI 服務未設定」還附上設定頁連結。
 */
let aiAvailableCache = null;
let aiAvailableRequest = null;   // 進行中的那一次：版型與頁面模組同時問時共用，每頁只送一次

export async function getAiAvailable() {
    if (aiAvailableCache === null) {
        try {
            aiAvailableRequest ??= api.get('/api/ai/status', { silent: true });
            const status = await aiAvailableRequest;
            aiAvailableCache = !!status?.available;
        } catch {
            // null＝還不知道：暫時性失敗不等於「未設定」。只做真值判斷的呼叫端把 null 當不可用
            // （與過去行為相同）；排程頁比對的是明確的 false，網路偶發失敗才不會被畫成
            // 「AI 服務未設定」還附上設定頁連結。失敗不快取，下一次呼叫會再問一次。
            return null;
        } finally {
            aiAvailableRequest = null;
        }
    }
    return aiAvailableCache;
}
