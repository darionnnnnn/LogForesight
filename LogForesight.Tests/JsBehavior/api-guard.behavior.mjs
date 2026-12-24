/**
 * core/api.js 的 GET 逾時（B7 C1）與 core/ui.js guardLoad 失敗狀態重試鈕（B7 C2）的行為測試。
 *
 * 由 ApiTimeoutBehaviorTests 以 `node api-guard.behavior.mjs <案例名>` 逐案執行；
 * 成功時印出 `PASS <案例名>` 並以 0 結束，失敗時印出原因並以 1 結束。
 */

import fs from 'node:fs';
import { installDom } from './mini-dom.mjs';

const dom = installDom();
window.LF_BASE = '/lf';
// paths.js 在模組載入當下就讀 window.LF_BASE，替身必須先裝好才 import
const { api, ApiError, saveBlobAsFile, getCurrentUser } = await import('../../LogForesight.Web/wwwroot/js/core/api.js');
const ui = await import('../../LogForesight.Web/wwwroot/js/core/ui.js');

function assert(condition, message) {
    if (!condition) throw new Error(message);
}

/** 永不自行結束的假 fetch：只有被 AbortController 中止時才 reject */
function hangingFetch(record) {
    return (url, init) => new Promise((_resolve, reject) => {
        record.signal = init?.signal ?? null;
        init?.signal?.addEventListener('abort', () => {
            const error = new Error('The operation was aborted.');
            error.name = 'AbortError';
            reject(error);
        });
    });
}

/** delayMs 之後才成功回應的假 fetch */
function slowFetch(record, delayMs) {
    return (url, init) => new Promise((resolve, reject) => {
        record.signal = init?.signal ?? null;
        record.method = init?.method;
        init?.signal?.addEventListener('abort', () => {
            record.aborted = true;
            const error = new Error('The operation was aborted.');
            error.name = 'AbortError';
            reject(error);
        });
        setTimeout(() => resolve({
            ok: true,
            status: 200,
            json: async () => ({ success: true, data: { ok: 1 } })
        }), delayMs);
    });
}

/** 最小的 sessionStorage 替身（node 沒有；只實作 session-notice.js 用到的三個方法） */
function fakeSessionStorage() {
    const map = new Map();
    return { getItem: k => (map.has(k) ? map.get(k) : null), setItem: (k, v) => map.set(k, String(v)), removeItem: k => map.delete(k) };
}

/** 回傳信封的假回應 */
function envelope(status, body) {
    return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}
const failure = (status, message) => envelope(status, { success: false, error: { code: 'x', message } });
const tick = () => new Promise(resolve => setTimeout(resolve, 0));

/** 整頁容器＋兩張卡片；回傳頁面與卡片 */
function makePage() {
    const page = dom.newElement('div');
    const main = dom.newElement('div');
    const other = dom.newElement('div');
    other.textContent = '另一張卡片';
    page.append(main, other);
    dom.body.appendChild(page);
    return { page, main, other };
}

/** 畫面上看得到的文字（略過 d-none 子樹） */
function visibleText(node) {
    if (node.classList.contains('d-none')) return '';
    return node.children.length ? node.children.map(visibleText).join('') : node.textContent;
}
const hasRetry = node => node.find(n => n.tagName === 'BUTTON' && n.textContent.includes('重試')) !== null;

/** layout.js 的 init 與側欄失敗畫面，其餘啟動動作換替身 */
function makeLayoutInit(getUser) {
    const source = fs.readFileSync(new URL('../../LogForesight.Web/wwwroot/js/core/layout.js', import.meta.url), 'utf8').replaceAll('\r\n', '\n');
    const extract = declaration => {
        const start = source.indexOf(declaration);
        assert(start >= 0, `找不到 production 函式：${declaration}`);
        const open = source.indexOf('{', source.indexOf(')', start));
        let depth = 0;
        for (let i = open; i < source.length; i++) {
            if (source[i] === '{') depth++;
            else if (source[i] === '}' && --depth === 0) return source.slice(start, i + 1);
        }
        throw new Error(`production 函式未閉合：${declaration}`);
    };
    const nav = dom.newElement('nav');
    dom.byId.set('lf-nav', nav);
    const noop = () => { };
    const factory = new Function('document', 'button', 'getCurrentUser', 'renderNav', 'checkSetupReturnParam', 'renderCurrentUser',
        'initHostQuickSearch', 'bindLogout', 'initHelpPopovers', 'startRunActivityPolling', 'loadHealthBanner', 'loadSetupGuide', 'initAiAssistant',
        `${extract('async function init(')}\n${extract('function renderNavFailure(')}\nreturn init;`);
    const init = factory(document, ui.button, getUser, () => { const link = dom.newElement('a'); link.textContent = '總覽儀表板'; nav.appendChild(link); },
        noop, noop, noop, noop, noop, noop, noop, noop, noop);
    return { init, nav };
}

const cases = {
    async 同時取目前使用者只送一次() {
        let calls = 0;
        globalThis.fetch = async () => { calls++; await tick(); return envelope(200, { success: true, data: { userId: 7 } }); };
        const users = await Promise.all([getCurrentUser(), getCurrentUser(), getCurrentUser()]);
        assert(calls === 1, `應只送一次，實際 ${calls} 次`);
        assert(users.every(u => u.userId === 7), '三個呼叫端都拿到同一份');
        await getCurrentUser();
        assert(calls === 1, '成功後沿用快取');
    },
    async 取目前使用者失敗只提示一次且下次重送() {
        let calls = 0;
        globalThis.fetch = async () => { calls++; return calls === 1 ? failure(500, '暫時錯誤') : envelope(200, { success: true, data: { userId: 7 } }); };
        const results = await Promise.allSettled([getCurrentUser(), getCurrentUser(), getCurrentUser()]);
        assert(results.every(r => r.status === 'rejected'), '三個呼叫端都收到失敗');
        assert(calls === 1 && dom.toasts.length === 1, `一次請求、一則提示，實際 ${calls}／${dom.toasts.length}`);
        const user = await getCurrentUser();
        assert(calls === 2 && user.userId === 7, '失敗後再呼叫會重送');
    },
    async 側欄載入失敗顯示重試且重試後出現選單() {
        let attempts = 0;
        const { init, nav } = makeLayoutInit(async () => {
            if (++attempts === 1) throw new ApiError('server_error', '暫時錯誤', 500);
            return {};
        });
        await init();
        assert(nav.textContent.includes('選單載入失敗'), nav.textContent);
        nav.find(n => n.tagName === 'BUTTON' && n.textContent === '重試').click();
        await tick();
        assert(nav.textContent === '總覽儀表板', `重試成功後只剩選單：${nav.textContent}`);
    },
    async 側欄遇到401不顯示重試() {
        const { init, nav } = makeLayoutInit(async () => { throw new ApiError('auth_expired', '登入已逾期', 401); });
        await init();
        assert(nav.children.length === 0, '交給 api.js 導向登入頁');
    },
    async 載入失敗的說明指向重試() {
        const container = dom.newElement('div');
        await ui.guardLoad(container, async () => { throw new Error('boom'); });
        assert(container.textContent.includes('請按重試；持續失敗請聯絡系統管理員。'), container.textContent);
    },
    /** 同一頁的容器只有第一個畫說明；分在不同頁籤的各畫一塊，而且從哪一塊重試都是整批重載 */
    async 載入失敗時每個頁籤各有一塊說明() {
        const panel = name => { const el = dom.newElement('section'); el.setAttribute('data-panel', name); return el; };
        const [first, second] = [panel('a'), panel('b')];
        const [a1, a2, b1] = [1, 2, 3].map(() => dom.newElement('div'));
        first.append(a1, a2);
        second.append(b1);
        a2.append('舊內容');
        let calls = 0;
        await ui.guardLoad([a1, a2, b1], async () => {
            if (++calls === 1) throw new Error('boom');
            [a1, a2, b1].forEach(el => el.replaceChildren());
        });
        assert(a1.textContent.includes('載入失敗') && hasRetry(a1), `第一個頁籤：${a1.textContent}`);
        assert(a2.children.length === 0, `同一個頁籤不重複：${a2.textContent}`);
        assert(b1.textContent.includes('載入失敗') && hasRetry(b1), `另一個頁籤：${b1.textContent}`);
        b1.find(n => n.tagName === 'BUTTON' && n.textContent.includes('重試')).click();
        await tick();
        assert(calls === 2 && !hasRetry(a1) && !hasRetry(b1), `重試後整批重載：${calls}`);
    },
    async 整頁找不到資料只留一塊說明() {
        for (const [status, title] of [[404, '找不到資料'], [403, '無法檢視']]) {
            const { page, main, other } = makePage();
            globalThis.fetch = async () => failure(status, '伺服器的說明');
            const toastsBefore = dom.toasts.length;
            await ui.guardLoad(main, () => api.get('/api/x', { silent: true }), { page, backLink: { href: '/records', text: '返回問題查詢' } });
            const text = visibleText(page);
            assert(text.includes(title) && text.split('伺服器的說明').length === 2, `${status}：${text}`);
            assert(text.includes('返回問題查詢') && !text.includes('另一張卡片'), `${status}：${text}`);
            assert(!hasRetry(page), `${status} 不給重試`);
            assert(dom.toasts.length === toastsBefore, `${status} 不另跳提示`);
            // 之後才完成的請求寫回卡片或取消隱藏，畫面仍只有整頁說明
            other.textContent = '晚到的內容';
            other.classList.remove('d-none');
            assert(!visibleText(page).includes('晚到的內容'), `${status}：晚到的內容不得出現`);
        }
    },
    async 整頁容器遇到其他錯誤仍可重試且保留其他卡片() {
        const { page, main } = makePage();
        globalThis.fetch = async () => failure(500, '伺服器忙碌');
        await ui.guardLoad(main, () => api.get('/api/x', { silent: true }), { page });
        assert(hasRetry(main), '500 仍有重試');
        assert(visibleText(page).includes('另一張卡片'), '其他卡片保留');
        assert(dom.toasts.length === 1, `仍有一則提示，實際 ${dom.toasts.length}`);
    },

    async 登入逾期401把拒絕原因記下且登入頁只讀一次() {
        globalThis.sessionStorage = fakeSessionStorage();
        const { takeSessionNotice } = await import('../../LogForesight.Web/wwwroot/js/core/session-notice.js');
        globalThis.fetch = async () => new Response(JSON.stringify({ success: false, error: { code: 'auth_expired', message: '您已登出，請重新登入。' } }),
            { status: 401, headers: { 'Content-Type': 'application/json' } });
        let caught;
        try { await api.get('/api/anything', { silent: true }); } catch (error) { caught = error; }
        assert(caught?.code === 'auth_expired', '仍須丟出 auth_expired');
        assert(takeSessionNotice() === '您已登出，請重新登入。', '轉址前須記下後端的拒絕原因');
        assert(takeSessionNotice() === null, '讀後即刪，只顯示一次');
    },
    async 沒有sessionStorage時401仍正常轉址() {
        delete globalThis.sessionStorage;
        globalThis.fetch = async () => new Response(JSON.stringify({ success: false, error: { message: 'x' } }),
            { status: 401, headers: { 'Content-Type': 'application/json' } });
        let caught;
        try { await api.get('/api/anything', { silent: true }); } catch (error) { caught = error; }
        assert(caught?.code === 'auth_expired' && location.href.startsWith('/lf/login?returnUrl='), 'sessionStorage 不可用不得影響轉址');
    },
    async 背景輪詢帶背景標頭且一般請求不帶() {
        const seen = [];
        globalThis.fetch = async (url, init) => {
            seen.push(init.headers['X-Lf-Background'] ?? null);
            return new Response(JSON.stringify({ success: true, data: {} }), { status: 200, headers: { 'Content-Type': 'application/json' } });
        };
        await api.get('/api/run-activity', { silent: true, background: true });
        await api.get('/api/run-activity', { silent: true });
        assert(seen[0] === '1' && seen[1] === null, `背景請求帶標頭、一般請求不帶，實際 ${JSON.stringify(seen)}`);
    },
    async JSON下載已知超限不等待取消確認() {
        const body = new ReadableStream({ cancel() { return new Promise(() => {}); } });
        globalThis.fetch = async () => new Response(body,
            { headers: { 'Content-Type': 'application/json', 'Content-Length': '6' } });
        const caught = await Promise.race([
            api.downloadJson('/api/prtg/acceptance/export', { maxBytes: 5, timeoutMs: 20, silent: true }).catch(error => error),
            new Promise(resolve => setTimeout(() => resolve(null), 100))
        ]);
        assert(caught?.code === 'download_byte_cap', '已知超限必須立即拒絕，不能卡在取消確認');
    },
    async JSON下載非JSON不等待取消確認() {
        const body = new ReadableStream({ cancel() { return new Promise(() => {}); } });
        globalThis.fetch = async () => new Response(body, { headers: { 'Content-Type': 'text/html' } });
        const caught = await Promise.race([
            api.downloadJson('/api/prtg/acceptance/export', { timeoutMs: 20, silent: true }).catch(error => error),
            new Promise(resolve => setTimeout(() => resolve(null), 100))
        ]);
        assert(caught?.code === 'download_invalid_response', '非 JSON 必須立即拒絕，不能卡在取消確認');
    },
    async JSON下載ContentLength超限不讀取本文() {
        let canceled = false;
        const body = new ReadableStream({ cancel() { canceled = true; } });
        globalThis.fetch = async () => new Response(body, { headers: { 'Content-Type': 'application/json', 'Content-Length': '6' } });
        let caught;
        try { await api.downloadJson('/api/prtg/acceptance/export', { maxBytes: 5, silent: true }); } catch (error) { caught = error; }
        assert(caught?.code === 'download_byte_cap' && canceled, '已知超限應立即取消');
    },
    async JSON下載錯誤本文停滯仍有界逾時() {
        let canceled = false;
        globalThis.fetch = async () => new Response(new ReadableStream({ cancel() { canceled = true; } }),
            { status: 413, headers: { 'Content-Type': 'application/json' } });
        let caught;
        try { await api.downloadJson('/api/prtg/acceptance/export', { timeoutMs: 20, silent: true }); } catch (error) { caught = error; }
        assert(caught?.code === 'timeout' && canceled, '錯誤本文也須有界');
    },
    async JSON下載傳輸中斷不提供部分檔案() {
        let chunks = 0;
        globalThis.fetch = async () => new Response(new ReadableStream({
            pull(controller) { if (chunks++ === 0) controller.enqueue(new Uint8Array([123])); else controller.error(new Error('connection lost')); }
        }, { highWaterMark: 0 }), { headers: { 'Content-Type': 'application/json' } });
        let caught;
        try { await api.downloadJson('/api/prtg/acceptance/export', { silent: true }); } catch (error) { caught = error; }
        assert(caught?.code === 'download_failed' && caught.message.includes('未提供部分檔案'), '中斷需明確拒絕');
    },
    async JSON下載登入逾期保留子站導頁() {
        globalThis.fetch = async () => new Response('{}', { status: 401, headers: { 'Content-Type': 'application/json' } });
        let caught;
        try { await api.downloadJson('/api/prtg/acceptance/export', { silent: true }); } catch (error) { caught = error; }
        assert(caught?.code === 'auth_expired' && location.href.startsWith('/lf/login?returnUrl='), '401 須沿用子站登入流程');
    },
    async JSON下載保留原始內容與子站路徑() {
        let captured;
        const text = '{"FormatVersion":2,"ScopeComplete":false}';
        globalThis.fetch = async (url, init) => {
            captured = { url, init };
            return new Response(text, { headers: { 'Content-Type': 'application/json' } });
        };
        const blob = await api.downloadJson('/api/prtg/acceptance/export', { silent: true });
        assert(blob instanceof Blob && await blob.text() === text, '下載須保留原始 JSON，不能期待一般 data 信封');
        assert(captured.url === '/lf/api/prtg/acceptance/export', '路徑必須經既有 appUrl 保留子站前綴');
        assert(captured.init.credentials === 'same-origin' && captured.init.method === 'GET', '下載須使用同源認證與唯讀 GET');
    },
    async JSON下載413保留明確原因且不提供檔案() {
        globalThis.fetch = async () => new Response(JSON.stringify({ success: false,
            error: { code: 'export_output_byte_cap', message: '超過 64 MiB；未產生部分檔案。' } }),
            { status: 413, headers: { 'Content-Type': 'application/json' } });
        let caught;
        try { await api.downloadJson('/api/prtg/acceptance/export', { silent: true }); } catch (error) { caught = error; }
        assert(caught instanceof ApiError && caught.code === 'export_output_byte_cap' && caught.status === 413,
            '413 必須在目前頁面顯示後端原因，不能當成 JSON 檔下載');
        assert(caught.message.includes('未產生部分檔案'), '須保留可採取動作的原因');
    },
    async JSON下載超限取消串流且不提供部分檔案() {
        let canceled = false;
        let reads = 0;
        const body = new ReadableStream({
            pull(controller) { reads++; controller.enqueue(new Uint8Array(4)); },
            cancel() { canceled = true; }
        }, { highWaterMark: 0 });
        globalThis.fetch = async () => new Response(body, { headers: { 'Content-Type': 'application/json' } });
        let caught;
        try { await api.downloadJson('/api/prtg/acceptance/export', { maxBytes: 5, silent: true }); } catch (error) { caught = error; }
        assert(caught instanceof ApiError && caught.code === 'download_byte_cap', '本文超限須拒絕');
        assert(canceled && reads <= 3, '超限須停止讀取，不載入整份或交付部分檔案');
    },
    async JSON下載拒絕登入HTML() {
        globalThis.fetch = async () => new Response('<html>登入</html>', { headers: { 'Content-Type': 'text/html' } });
        let caught;
        try { await api.downloadJson('/api/prtg/acceptance/export', { silent: true }); } catch (error) { caught = error; }
        assert(caught instanceof ApiError && caught.code === 'download_invalid_response', '登入頁或非 JSON 不可保存為檔案');
        assert(caught.message.includes('JSON 檔案') && !caught.message.includes('證據檔'), '下載文案用「檔案」，不用「證據檔」');
    },
    async JSON下載502HTML顯示一般錯誤並帶狀態() {
        globalThis.fetch = async () => new Response('<html>Bad Gateway</html>',
            { status: 502, headers: { 'Content-Type': 'text/html' } });
        let caught;
        try { await api.downloadJson('/api/prtg/acceptance/export', { silent: true }); } catch (error) { caught = error; }
        assert(caught instanceof ApiError && caught.status === 502, '應帶 HTTP 狀態碼');
        assert(caught.message.includes('HTTP 502'), `訊息要帶 HTTP 狀態：${caught.message}`);
        assert(!caught.message.includes('登入狀態'), '伺服器錯誤不可誤導成登入狀態問題');
    },
    async saveBlobAsFile延後revoke物件網址() {
        const created = [];
        const revoked = [];
        const timers = [];
        const originalSetTimeout = globalThis.setTimeout;
        const originalCreate = URL.createObjectURL;
        const originalRevoke = URL.revokeObjectURL;
        const originalBody = document.body;
        const originalCreateElement = document.createElement;
        let clicked = 0;
        let removed = 0;
        URL.createObjectURL = () => { created.push('blob:x'); return 'blob:x'; };
        URL.revokeObjectURL = (u) => { revoked.push(u); };
        globalThis.setTimeout = (fn, ms) => { timers.push({ fn, ms }); return 0; };
        document.body = { appendChild() {}, removeChild() { removed++; } };
        document.createElement = () => ({ click() { clicked++; } });
        try {
            saveBlobAsFile(new Blob(['{}']), 'a.json');
            assert(clicked === 1 && removed === 1, '應觸發下載並同步移除連結元素');
            assert(revoked.length === 0, 'click 之後不得同步 revoke，瀏覽器可能尚未開始讀取');
            assert(timers.length === 1 && timers[0].ms >= 30000, `應延後至少 30 秒才 revoke：${JSON.stringify(timers.map(t => t.ms))}`);
            timers[0].fn();
            assert(revoked.length === 1 && revoked[0] === 'blob:x', '延遲到期後要 revoke 同一個網址');
        } finally {
            globalThis.setTimeout = originalSetTimeout;
            URL.createObjectURL = originalCreate;
            URL.revokeObjectURL = originalRevoke;
            document.body = originalBody;
            document.createElement = originalCreateElement;
        }
    },
    async JSON下載本文逾時會取消串流() {
        let canceled = false;
        const body = new ReadableStream({ cancel() { canceled = true; } });
        globalThis.fetch = async () => new Response(body, { headers: { 'Content-Type': 'application/json' } });
        let caught;
        try { await api.downloadJson('/api/prtg/acceptance/export', { timeoutMs: 20, silent: true }); } catch (error) { caught = error; }
        assert(caught instanceof ApiError && caught.code === 'timeout' && canceled, '收到標頭後本文停滯仍須有界中止');
    },
    async JSON下載本文主動取消保持AbortError() {
        let canceled = false;
        const body = new ReadableStream({ cancel() { canceled = true; } });
        globalThis.fetch = async () => new Response(body, { headers: { 'Content-Type': 'application/json' } });
        dom.toasts.length = 0;
        const controller = new AbortController();
        const query = api.downloadJson('/api/prtg/acceptance/export', { signal: controller.signal });
        setTimeout(() => controller.abort(), 10);
        let caught;
        try { await query; } catch (error) { caught = error; }
        assert(caught?.name === 'AbortError' && canceled && dom.toasts.length === 0, '主動取消不應改成網路失敗或發錯誤 toast');
    },
    async downloadOk() {
        globalThis.fetch = async () => new Response('{"a":1}', { headers: {
            'Content-Type': 'application/json',
            'Content-Disposition': 'attachment; filename="calibration-20261030.json"; filename*=UTF-8\'\'calibration-20261030.json'
        } });
        const result = await api.download('/api/admin/calibration/export', { silent: true });
        assert(result.blob instanceof Blob && await result.blob.text() === '{"a":1}', '須回傳完整 blob');
        assert(result.filename === 'calibration-20261030.json', '檔名須取自 Content-Disposition');
        globalThis.fetch = async () => new Response('{}', { headers: { 'Content-Type': 'application/json' } });
        const noName = await api.download('/api/x', { silent: true });
        assert(noName.filename === null, '沒有 Content-Disposition 時檔名為 null，由呼叫端給預設');
    },
    async downloadTimeout() {
        const body = new ReadableStream({ cancel() {} });
        globalThis.fetch = async () => new Response(body, { headers: { 'Content-Type': 'application/json' } });
        let caught;
        try { await api.download('/api/x', { timeoutMs: 20, silent: true }); } catch (error) { caught = error; }
        assert(caught instanceof ApiError && caught.code === 'timeout', '本文停滯須有界逾時並丟 ApiError');
        globalThis.fetch = hangingFetch({});
        caught = null;
        try { await api.download('/api/x', { timeoutMs: 20, silent: true }); } catch (error) { caught = error; }
        assert(caught instanceof ApiError && caught.code === 'timeout', '標頭未回也須逾時');
    },
    async download401() {
        globalThis.fetch = async () => new Response('{}', { status: 401, headers: { 'Content-Type': 'application/json' } });
        let caught;
        try { await api.download('/api/x', { silent: true }); } catch (error) { caught = error; }
        assert(caught?.code === 'auth_expired' && location.href.startsWith('/lf/login?returnUrl='), '401 須導向子站登入');
    },
    async downloadTooLarge() {
        let canceled = false;
        const body = new ReadableStream({
            pull(controller) { controller.enqueue(new Uint8Array(4)); },
            cancel() { canceled = true; }
        }, { highWaterMark: 0 });
        globalThis.fetch = async () => new Response(body, { headers: { 'Content-Type': 'application/json' } });
        let caught;
        try { await api.download('/api/x', { maxBytes: 5, silent: true }); } catch (error) { caught = error; }
        assert(caught instanceof ApiError && caught.code === 'download_byte_cap' && canceled, '超限須拒絕並停止讀取');
    },
    async 唯讀POST保留JSON與CSRF且逾時可辨識() {
        let captured;
        globalThis.fetch = (url, init) => {
            captured = { url, init };
            return hangingFetch({})(url, init);
        };
        let caught;
        try {
            await api.readOnlyPost('/api/prtg/monitoring/sensors', { hostIds: [1, 2] },
                { timeoutMs: 20, silent: true });
        } catch (error) { caught = error; }
        assert(captured.init.method === 'POST', '唯讀查詢仍須使用POST body');
        assert(captured.init.headers['X-Requested-By'] === 'LogForesight', '唯讀POST不可遺漏CSRF');
        assert(captured.init.headers['Content-Type'] === 'application/json', '需傳JSON');
        assert(JSON.parse(captured.init.body).hostIds.join(',') === '1,2', '選取範圍需完整保留');
        assert(caught instanceof ApiError && caught.code === 'timeout', '需明確回報查詢逾時');
    },
    async 唯讀POST取消保留AbortError且不發錯誤toast() {
        globalThis.fetch = hangingFetch({});
        dom.toasts.length = 0;
        const controller = new AbortController();
        const query = api.readOnlyPost('/api/prtg/monitoring/sensors', { hostIds: [1] },
            { signal: controller.signal, timeoutMs: 1000 });
        controller.abort();
        let caught;
        try { await query; } catch (error) { caught = error; }
        assert(caught?.name === 'AbortError', '範圍變更取消不可被改成網路失敗');
        assert(dom.toasts.length === 0, '主動取消不應發錯誤toast');
    },
    async 空白403回應仍分類為權限不足() {
        globalThis.fetch = async () => ({ ok: false, status: 403, json: async () => { throw new SyntaxError('empty'); } });
        let caught;
        try { await api.get('/api/restricted', { silent: true }); } catch (error) { caught = error; }
        assert(caught instanceof ApiError && caught.code === 'forbidden' && caught.status === 403, '空白 403 必須保留權限分類與 status');
        assert(caught.message.includes('權限') && !caught.message.includes('未預期'), '已知拒絕不得顯示成未預期系統錯誤');
    },
    async ['403保留後端明確拒絕原因']() {
        globalThis.fetch = async () => ({ ok: false, status: 403, json: async () => ({ success: false, error: { code: 'scope_denied', message: '此主機未授權。' } }) });
        let caught;
        try { await api.get('/api/restricted', { silent: true }); } catch (error) { caught = error; }
        assert(caught instanceof ApiError && caught.code === 'scope_denied' && caught.status === 403, '不得覆蓋後端拒絕分類');
        assert(caught.message === '此主機未授權。', '不得覆蓋後端明確原因');
    },
    /** GET 超過逾時 → 拋出可辨識為逾時的 ApiError（code = timeout） */
    async GET超過逾時拋出可辨識的逾時錯誤() {
        const record = {};
        globalThis.fetch = hangingFetch(record);

        let caught = null;
        try {
            await api.get('/api/slow', { timeoutMs: 30 });
        } catch (error) {
            caught = error;
        }

        assert(caught instanceof ApiError, `應拋出 ApiError，實際為 ${caught}`);
        assert(caught.code === 'timeout', `錯誤分類應為 timeout，實際為 ${caught.code}`);
        assert(caught.message.includes('逾時'), `訊息應講出逾時，實際為 ${caught.message}`);
        assert(record.signal !== null, 'GET 應帶 AbortSignal');
    },

    /** 反例：POST 超過同樣時間**不會**被中止，照常拿到結果 */
    async POST超過同樣時間不會被中止() {
        const record = {};
        globalThis.fetch = slowFetch(record, 120);

        const data = await api.post('/api/long-write', { a: 1 }, { timeoutMs: 30 });

        assert(record.method === 'POST', `方法應為 POST，實際為 ${record.method}`);
        assert(record.signal == null, 'POST 不得帶 AbortSignal（客戶端中止無法叫停伺服器端的寫入）');
        assert(record.aborted !== true, 'POST 不得被中止');
        assert(data?.ok === 1, `POST 應照常取得結果，實際為 ${JSON.stringify(data)}`);
    },

    /** 非 silent 時逾時發一次 toast */
    async 逾時在非silent時發一次toast() {
        globalThis.fetch = hangingFetch({});
        dom.toasts.length = 0;

        try { await api.get('/api/slow', { timeoutMs: 20 }); } catch { /* 預期會拋 */ }

        assert(dom.toasts.length === 1, `應發一次 toast，實際 ${dom.toasts.length} 次`);
    },

    /** silent 時逾時不發 toast */
    async 逾時在silent時不發toast() {
        globalThis.fetch = hangingFetch({});
        dom.toasts.length = 0;

        try { await api.get('/api/slow', { timeoutMs: 20, silent: true }); } catch { /* 預期會拋 */ }

        assert(dom.toasts.length === 0, `silent 不應發 toast，實際 ${dom.toasts.length} 次`);
    },

    /** C2：失敗狀態有重試鈕，按下會先回骨架再重跑同一段載入流程 */
    async 載入失敗顯示重試鈕且按下會重跑() {
        const container = dom.newElement('div');
        let calls = 0;
        let skeletonWhenRetried = false;

        const load = async () => {
            calls++;
            if (calls === 1) {
                const error = new ApiError('timeout', '查詢逾時，請縮小查詢範圍或稍後再試。', 0);
                throw error;
            }
            skeletonWhenRetried = container.querySelector('.lf-skeleton') !== null;
        };

        await ui.guardLoad(container, load);

        const retryBtn = container.find(n => n.tagName === 'BUTTON' && n.textContent.includes('重試'));
        assert(retryBtn !== null, '可重試的失敗狀態應有重試鈕');

        retryBtn.dispatch('click');
        await new Promise(resolve => setTimeout(resolve, 0));

        assert(calls === 2, `按下重試應重跑載入流程，實際呼叫 ${calls} 次`);
        assert(skeletonWhenRetried, '重試時應先回到骨架狀態再跑');
    },

    /** C2 反例：404 不顯示重試鈕（重試永遠不會成功） */
    async 找不到資料不顯示重試鈕() {
        const container = dom.newElement('div');

        await ui.guardLoad(container, async () => {
            throw new ApiError('not_found', '找不到這筆資料，可能已被刪除。', 404);
        });

        assert(container.textContent.includes('找不到資料'), '404 應顯示找不到資料的狀態');
        const retryBtn = container.find(n => n.tagName === 'BUTTON' && n.textContent.includes('重試'));
        assert(retryBtn === null, '404 分支不得顯示重試鈕');
    },

    /** 資料量超過上限（413）：重新整理不會好，常駐區塊顯示伺服器的白話說明；重試保留（資料或設定可能已調整） */
    async 資料量超限顯示伺服器說明() {
        const container = dom.newElement('div');
        const message = '校準判定沒有完成：資料量超過系統可安全處理的範圍。詳細原因已寫入記錄檔，請交給系統管理員查看。';

        await ui.guardLoad(container, async () => {
            throw new ApiError('capacity_exceeded', message, 413);
        });

        assert(container.textContent.includes(message), '413 應在區塊內顯示伺服器的說明');
        assert(!container.textContent.includes('請重新整理頁面'), '413 不得叫人重新整理頁面');
        const retryBtn = container.find(n => n.tagName === 'BUTTON' && n.textContent.includes('重試'));
        assert(retryBtn !== null, '413 仍保留重試鈕');
    },

    /** 413 沒有伺服器說明時退回固定說明，不顯示空白 */
    async 資料量超限沒有說明時用固定文字() {
        const container = dom.newElement('div');
        await ui.guardLoad(container, async () => {
            throw new ApiError('capacity_exceeded', '', 413);
        });
        assert(container.textContent.includes('資料量超過系統可處理的範圍'), container.textContent);
    }
};

const name = process.argv[2];
if (!name) {
    console.log(Object.keys(cases).join('\n'));
    process.exit(0);
}

const target = cases[name];
if (!target) {
    console.error(`找不到案例：${name}`);
    process.exit(1);
}

try {
    await target();
    console.log(`PASS ${name}`);
    process.exit(0);
} catch (error) {
    console.error(`FAIL ${name}: ${error.message}`);
    process.exit(1);
}
