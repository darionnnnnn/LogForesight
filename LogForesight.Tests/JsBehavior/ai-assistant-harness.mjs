/**
 * 詢問 AI 行為測試的共用環境：載入 production 模組原檔，只替換瀏覽器邊界（DOM、fetch、計時器、儲存區）。
 *
 * openPage() 等於載入一個頁面；再呼叫一次就是換頁——模組狀態重新開始，儲存區留著。
 * 計時器是假的：advance(毫秒) 才會走，所以「30 秒內沒有請求」不必真的等 30 秒。
 */
import assert from 'node:assert/strict';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { installDom } from './mini-dom.mjs';

const jsRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..', 'LogForesight.Web', 'wwwroot', 'js');
export const load = (file, suffix = '') => import(pathToFileURL(path.join(jsRoot, file)).href + suffix);

// ── 計時器 ──────────────────────────────────────────────────────────────────
const realImmediate = globalThis.setImmediate;
let now = new Date('2026-12-23T10:00:00').getTime();
let timers = [];
let timerId = 0;
Date.now = () => now;
globalThis.setTimeout = (fn, ms = 0) => { timers.push({ id: ++timerId, at: now + ms, fn }); return timerId; };
globalThis.clearTimeout = id => { timers = timers.filter(t => t.id !== id); };
export const pendingTimers = () => timers.length;

/** 讓已經能跑的非同步工作跑完 */
export async function tick() {
    for (let i = 0; i < 5; i++) await new Promise(resolve => realImmediate(resolve));
}

export async function advance(ms) {
    const end = now + ms;
    for (;;) {
        const next = timers.filter(t => t.at <= end).sort((a, b) => a.at - b.at)[0];
        if (!next) break;
        timers = timers.filter(t => t !== next);
        now = next.at;
        next.fn();
        await tick();
    }
    now = end;
    await tick();
}

// ── 儲存區 ──────────────────────────────────────────────────────────────────
export function memoryStorage() {
    const map = new Map();
    return {
        map,
        get length() { return map.size; },
        key: index => [...map.keys()][index] ?? null,
        getItem: key => map.get(key) ?? null,
        setItem: (key, value) => { map.set(key, String(value)); },
        removeItem: key => { map.delete(key); }
    };
}
globalThis.sessionStorage = memoryStorage();
globalThis.localStorage = memoryStorage();

// ── 伺服器 ──────────────────────────────────────────────────────────────────
/** 每次請求都記在 requests；送出一題的回應由案例決定何時、回什麼 */
export const server = { requests: [], questions: [], progress: {}, available: true, running: false };

const reply = (status, data, error) => ({
    ok: status < 400, status, headers: { get: () => null },
    json: async () => (error ? { success: false, error } : { success: true, data }),
    clone() { return this; }
});

// 題號是前端亂數產生的；案例裡依送出順序稱作 q1、q2…
const aliasOf = id => `q${server.questions.findIndex(q => q.body.id === id) + 1}`;

globalThis.fetch = (url, init) => {
    const path = url.replace(globalThis.window.LF_BASE, '').replace(/[0-9a-f]{32}$/, aliasOf);
    const request = { url: path, method: init.method, headers: init.headers, body: init.body ? JSON.parse(init.body) : null, fullUrl: url };
    server.requests.push(request);
    if (request.url === '/api/ai/status') return Promise.resolve(reply(200, { available: server.available }));
    if (request.url === '/api/run-activity') return Promise.resolve(reply(200, { isRunning: server.running }));
    if (request.url === '/api/ai/questions' && request.method === 'POST') {
        return new Promise((resolve, drop) => {
            assert.match(request.body.id, /^[0-9a-f]{32}$/);
            const id = `q${server.questions.length + 1}`;
            // arrive：伺服器收到了，但回應還沒回到瀏覽器
            const arrive = (state = 'running', position = 0) => { server.progress[id] = { id: request.body.id, state, position }; };
            server.questions.push({
                id, body: request.body, arrive,
                accept: (state, position) => { arrive(state, position); resolve(reply(200, server.progress[id])); },
                resolve: answer => resolve(reply(200, { id, state: 'done', position: 0, answer })),
                /** 連線中斷，瀏覽器沒有拿到答覆 */
                lose: () => drop(new TypeError('fetch failed')),
                reject: (message, status = 503) => resolve(reply(status, null, { code: 'x', message }))
            });
        });
    }
    const id = /^\/api\/ai\/questions\/(.+)$/.exec(request.url)?.[1];
    if (id && request.method === 'DELETE') return Promise.resolve(reply(200, null));
    if (id) {
        const progress = server.progress[id];
        if (progress === 'offline') return Promise.reject(new TypeError('fetch failed'));
        return Promise.resolve(progress ? reply(200, progress) : reply(404, null, { code: 'not_found', message: '找不到這一題' }));
    }
    throw new Error(`沒有替身的請求：${request.method} ${request.url}`);
};

export const requestsTo = (pattern, method = 'GET') => server.requests.filter(r => r.method === method && pattern.test(r.url));

// ── 頁面 ────────────────────────────────────────────────────────────────────
let pageCount = 0;

export function textOf(node) {
    return node?.textContent ?? '';
}

/**
 * 載入一頁並裝好對話。script：頁面模組檔名，沒有就是找不到頁面那類；register：頁面登記的內容。
 */
export async function openPage({ script = 'records', capabilities = [], title = '問題查詢', userId = 7, isServerAdmin = false, narrow = false, base = '', version = 'v1.0.0.0', register, beforeInit } = {}) {
    timers = [];   // 換頁後前一頁的計時器不會再跑
    const documentListeners = {};
    const windowListeners = {};
    const openModals = { count: 0 };
    const media = {};
    globalThis.window = {
        addEventListener: (type, handler) => { (windowListeners[type] ??= []).push(handler); },
        dispatchEvent: event => { for (const h of windowListeners[event.type] ?? []) h(event); },
        LF_BASE: base,
        LF_LABELS: { categories: {}, severities: Object.fromEntries([0, 1, 2, 3, 4].map(n => [n, `嚴重度${n}`])) },
        // 同一個查詢回同一個物件：案例改 matches 就等於視窗跨過斷點
        matchMedia: query => media[query] ??= { matches: query.includes('767.98') ? narrow : query.includes('min-width: 992') && !narrow, addEventListener() { } }
    };
    globalThis.location = { pathname: `/${script}`, search: '', href: '', hash: '' };
    const dom = installDom();
    const layout = dom.newElement('div');
    dom.byId.set('lf-main-content', Object.assign(dom.newElement('main'), { closest: () => layout }));
    Object.assign(Node.prototype, {
        disabled: false,
        value: '',
        focus() { this.focused = true; document.activeElement = this; },
        contains(node) { for (let n = node; n; n = n._parent) if (n === this) return true; return false; },
        requestSubmit() { this.fire('submit'); },
        fire(type, event = {}) {
            const full = { type, target: this, defaultPrevented: false, preventDefault() { this.defaultPrevented = true; }, stopPropagation() { this.stopped = true; }, ...event };
            for (let n = this; n && !full.stopped; n = n._parent) for (const handler of n.listeners[type] ?? []) handler(full);
            return full;
        }
    });
    // 替身沒有版面：每個節點當成 100 高，看得出捲動停在哪一則
    Object.defineProperties(Node.prototype, {
        offsetTop: { configurable: true, get() { return this._parent.children.indexOf(this) * 100; } },
        scrollHeight: { configurable: true, get() { return this.children.length * 100; } }
    });
    const heading = dom.newElement('h1');
    heading.textContent = title;
    Object.assign(document, {
        activeElement: dom.body,
        addEventListener: (type, handler) => { (documentListeners[type] ??= []).push(handler); },
        querySelector: selector => {
            if (selector.startsWith('script')) return script ? { getAttribute: () => `${base}/js/pages/${script}.js?v=abc` } : null;
            if (selector === '.lf-topbar__title') return heading;
            if (selector === '.lf-sidebar__version') return { textContent: version };
            if (selector === '.modal.show') return openModals.count > 0 ? {} : null;
            throw new Error(`沒有替身的選擇器：${selector}`);
        }
    });

    const module = await load('core/ai-assistant.js', `?page=${++pageCount}`);
    const handle = register ? module.registerAiPage(register) : null;
    await beforeInit?.(module);
    await module.initAiAssistant({ userId, capabilities, isServerAdmin });
    await tick();

    const { window, document: ownDocument, location } = globalThis;
    const find = predicate => dom.body.find(predicate);
    const byClass = name => find(n => n.classList?.contains(name));
    const all = name => dom.body.querySelectorAll(`.${name}`);
    const inClass = (name, predicate) => byClass(name)?.find(predicate);
    const buttonIn = (name, text) => inClass(name, n => n.tagName === 'BUTTON' && textOf(n).trim() === text);
    return {
        module, handle, dom, layout, all, byClass,
        get root() { return byClass('lf-ai'); },
        get toggle() { return byClass('lf-ai__toggle'); },
        get panel() { return byClass('lf-ai__panel'); },
        get input() { return inClass('lf-ai__form', n => n.tagName === 'TEXTAREA'); },
        get send() { return buttonIn('lf-ai__form', '送出'); },
        get clear() { return buttonIn('lf-ai__header', '清除重來'); },
        get cancel() { return buttonIn('lf-ai__status', '取消'); },
        get turns() { return textOf(byClass('lf-ai__turns')); },
        get status() { return byClass('lf-ai__status'); },
        get messages() { return byClass('lf-ai__messages'); },
        /** 報讀軟體唸出的那一句 */
        get live() { return textOf(byClass('lf-ai').children.find(n => n.getAttribute('role') === 'status')); },
        /** 使用者與 AI 的訊息列（不含分隔說明、預設提問與等待中的三點） */
        get bubbles() { return all('lf-ai__message').filter(m => !m.querySelector('.lf-typing')); },
        get isOpen() { return this.root.classList.contains('is-open'); },
        tabs() { return all('btn').filter(b => b.getAttribute('aria-pressed') !== null && !b.classList.contains('d-none')).map(textOf); },
        activeTab() { return textOf(all('btn').find(b => b.getAttribute('aria-pressed') === 'true')); },
        tab(name) { all('btn').find(b => b.getAttribute('aria-pressed') !== null && textOf(b) === name).click(); },
        links() { const found = []; const walk = n => { if (n.tagName === 'A') found.push(n); n.children.forEach(walk); }; walk(this.panel); return found; },
        messageButton(text) { return buttonIn('lf-ai__messages', text); },
        button(text) { return find(n => n.tagName === 'BUTTON' && textOf(n).trim() === text); },
        open() { if (!this.isOpen) this.toggle.click(); },
        resizeWindow() { for (const h of windowListeners.resize ?? []) h(); },
        /** 按「上一頁」回到這一頁：瀏覽器原樣放回，記憶體裡還是離開當時的狀態 */
        async back() {
            timers = [];
            Object.assign(globalThis, { window, document: ownDocument, location });
            for (const h of windowListeners.pageshow) h({ persisted: true });
            await tick();
        },
        async ask(text) {
            this.input.value = text;
            this.input.fire('keydown', { key: 'Enter' });
            await tick();
            return server.questions.at(-1);
        },
        showModal(event = {}) { if (!event.defaultPrevented) openModals.count++; for (const h of documentListeners['show.bs.modal']) h(event); },
        /** 文件層級的事件（焦點、滑鼠、鍵盤），target 由案例給 */
        fireDocument(type, target) { for (const h of documentListeners[type] ?? []) h({ type, target }); },
        hideModal() { openModals.count--; for (const h of documentListeners['hidden.bs.modal']) h({}); }
    };
}

/** 逐案執行：不帶參數列出案例名，成功印 PASS */
export async function run(cases) {
    const name = process.argv[2];
    if (!name) {
        console.log(Object.keys(cases).join('\n'));
        process.exit(0);
    }
    assert(cases[name], `找不到案例：${name}`);
    try {
        await cases[name]();
        console.log(`PASS ${name}`);
        process.exit(0);
    } catch (error) {
        console.error(`FAIL ${name}: ${error.stack}`);
        process.exit(1);
    }
}
