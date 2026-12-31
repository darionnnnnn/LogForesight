/**
 * records.js search() 的競態與失敗態行為測試（第 59 輪 G2）。
 *
 * 抽出並執行 production 的 search，搭配 production 的 createSeqGuard，只替換 api、畫面邊界；
 * 由 RecordsSearchBehaviorTests 以 `node records-search.behavior.mjs <案例名>` 逐案執行。
 */

import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { installDom } from './mini-dom.mjs';

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const jsRoot = path.join(scriptDir, '..', '..', 'LogForesight.Web', 'wwwroot', 'js');
const source = fs.readFileSync(path.join(jsRoot, 'pages', 'records.js'), 'utf8').replaceAll('\r\n', '\n');
const { createSeqGuard } = await import(pathToFileURL(path.join(jsRoot, 'core', 'async-guards.js')).href);

function extractFunction(declaration) {
    const start = source.indexOf(declaration);
    assert(start >= 0, `找不到 production 函式：${declaration}`);
    const open = source.indexOf('{', source.indexOf(')', start));
    let depth = 0;
    for (let i = open; i < source.length; i++) {
        if (source[i] === '{') depth++;
        else if (source[i] === '}' && --depth === 0) return source.slice(start, i + 1);
    }
    throw new Error(`production 函式未閉合：${declaration}`);
}

function makeContext() {
    const pending = [];
    const state = { rendered: [], errors: [], loading: 0, hideGuide: [] };
    const api = {
        get: (url) => new Promise((resolve, reject) => pending.push({ url, resolve, reject }))
    };
    const factory = new Function('api', 'createSeqGuard', 'renderError', 'renderLoading', 'onRender', 'renderHideGuide', `
        let currentView = 'detail';
        let currentPage = 1;
        let lastResult = null;
        let lastRiskLevels = [];
        const listContainer = { id: 'list' };
        const ENDPOINT = { detail: '/api/records', issue: '/api/records/by-issue' };
        const history = { replaceState() {} };
        const location = { pathname: '/records' };
        const document = { getElementById: () => ({ value: '', replaceChildren() {} }) };
        const showRangeProblem = () => null;
        const clearFieldError = () => {};
        const collectFilters = () => ({});
        const buildQueryString = () => 'q=1';
        const renderActiveConditions = () => {};
        const render = () => onRender(currentView, lastResult);
        const searchGuard = createSeqGuard();
        let blockedQuery = null;
        const aiSummaryGuard = createSeqGuard();
        const aiPage = null;
        const resolveTypedHost = () => { throw new Error('主機欄空白時不得查主機'); };
        ${extractFunction('function clearResults')}
        ${extractFunction('async function search')}
        return { search, setView: v => { currentView = v; }, getResult: () => lastResult };
    `);
    const exported = factory(api, createSeqGuard,
        (container, opts) => state.errors.push(opts),
        () => { state.loading++; },
        (view, result) => state.rendered.push({ view, result }),
        visible => state.hideGuide.push(visible));
    return { ...exported, state, pending };
}

function extractConst(declaration) {
    const start = source.indexOf(declaration);
    assert(start >= 0, `找不到 production 常數：${declaration}`);
    const end = source.indexOf('\n};', start);
    assert(end >= 0, `production 常數未閉合：${declaration}`);
    return source.slice(start, end + 3);
}

/** 條件列／查詢字串：執行 production 的 viewSupports、buildQueryString、renderActiveConditions */
function makeFilterContext() {
    const dom = installDom();
    const children = [];
    const classes = new Set(['d-none']);
    const container = {
        children,
        classList: { toggle: (name, force) => { if (force) classes.add(name); else classes.delete(name); } },
        replaceChildren() { children.length = 0; },
        appendChild(node) { children.push(node); }
    };
    dom.byId.set('active-conditions', container);
    const factory = new Function('document', 'severityName', 'search', 'history', 'location', `
        let currentView = 'detail';
        let currentPage = 1;
        const sort = { key: '', dir: 'desc' };
        const pageSize = 20;
        ${extractConst('const VIEW_FILTER_SUPPORT')}
        ${extractFunction('function viewSupports')}
        ${extractFunction('function buildQueryString')}
        ${extractFunction('function renderActiveConditions')}
        return {
            setView: v => { currentView = v; },
            viewSupports, buildQueryString, renderActiveConditions
        };
    `);
    const api = factory(globalThis.document, v => v, () => {}, { replaceState() {} }, { search: '' });
    const hint = () => children.find(c => c.getAttribute?.('data-role') === 'unsupported-filters-hint') ?? null;
    const tagLabels = () => children.filter(c => c !== hint()).map(c => c.textContent);
    return { ...api, hint, tagLabels, isHidden: () => classes.has('d-none') };
}

/** AI 歸納：執行 production 的 runAiSummary／showAiSummaryNotice，api 由測試控制回應時序 */
function makeAiContext() {
    const dom = installDom();
    const area = dom.newElement('div');
    const button = dom.newElement('button');
    dom.byId.set('ai-summary', area);
    dom.byId.set('btn-ai-summary', button);
    const hostInput = dom.newElement('input');
    hostInput.value = '';
    dom.byId.set('filter-host-search', hostInput);
    const pending = [];
    const state = { restored: 0, toasts: [] };
    const api = { get: (url, options) => new Promise((resolve, reject) => pending.push({ url, options, resolve, reject })) };
    const loc = { search: '?q=1' };
    const factory = new Function('api', 'document', 'location', 'withBusy', 'toast', 'renderAiText', 'fadeIn', 'createSeqGuard', `
        let blockedQuery = null;
        const aiSummaryGuard = createSeqGuard();
        const showRangeProblem = () => null;
        ${extractFunction('function showAiSummaryNotice')}
        ${extractFunction('async function runAiSummary')}
        return { runAiSummary };
    `);
    const { runAiSummary } = factory(api, globalThis.document, loc,
        () => () => { state.restored++; },
        (message) => state.toasts.push(message),
        (box, text) => { box.textContent = text; },
        () => {},
        createSeqGuard);
    const boxes = () => area.children.filter(c => c.className.includes('alert'));
    const notices = () => area.children.filter(c => c.getAttribute('data-role') === 'ai-summary-notice');
    return { runAiSummary, area, pending, state, loc, boxes, notices };
}

const baseFilters = () => ({
    hostIds: [], groupIds: [], riskLevels: ['高'], categories: [], from: '', to: '', eventId: '',
    severity: '', statuses: 'open', overdue: 'true', unassigned: true, source: ''
});

const tick = () => new Promise(r => setTimeout(r, 0));

const cases = {
    async 舊回應晚到不渲染() {
        const ctx = makeContext();
        const first = ctx.search();
        const second = ctx.search();
        ctx.pending[1].resolve({ tag: 'new' });
        await second;
        ctx.pending[0].resolve({ tag: 'old' });
        await first;
        assert.equal(ctx.state.rendered.length, 1, '舊回應不得再渲染');
        assert.equal(ctx.state.rendered[0].result.tag, 'new');
        assert.equal(ctx.getResult().tag, 'new', '舊回應不得蓋掉新結果');
    },
    async 視角切換後舊回應不進render() {
        const ctx = makeContext();
        const issueSearch = ctx.search();   // 依問題視角（慢）
        // 視角切換：先改 currentView 再 search
        ctx.setView('detail');
        const detailSearch = ctx.search();
        ctx.pending[1].resolve({ tag: 'detail-shape' });
        await detailSearch;
        ctx.pending[0].resolve({ tag: 'issue-shape' });
        await issueSearch;
        assert.deepEqual(ctx.state.rendered.map(r => r.result.tag), ['detail-shape']);
    },
    async 同序號但視角已變也丟棄() {
        const ctx = makeContext();
        const run = ctx.search();
        ctx.setView('issue');   // 沒有重新 search 就換了視角
        ctx.pending[0].resolve({ tag: 'detail-shape' });
        await run;
        assert.equal(ctx.state.rendered.length, 0, '視角已變的回應不得渲染');
    },
    async api擲錯呼叫renderError() {
        const ctx = makeContext();
        const run = ctx.search();
        ctx.pending[0].reject(new Error('boom'));
        await run;
        await tick();
        assert.equal(ctx.state.errors.length, 1, '失敗必須顯示失敗態');
        assert.equal(typeof ctx.state.errors[0].onRetry, 'function', '失敗態必須提供重試');
        assert.equal(ctx.state.hideGuide.at(-1), false, '「不再顯示這個問題」的說明要收起來');
        assert.equal(ctx.state.rendered.length, 0);
    },
    async 舊請求失敗不蓋掉新結果() {
        const ctx = makeContext();
        const first = ctx.search();
        const second = ctx.search();
        ctx.pending[1].resolve({ tag: 'new' });
        await second;
        ctx.pending[0].reject(new Error('late boom'));
        await first;
        assert.equal(ctx.state.errors.length, 0, '過期請求的失敗不得蓋掉新結果');
    },
    async 依主機視角不送逾期不顯示標籤且提示被略過() {
        const ctx = makeFilterContext();
        const filters = baseFilters();
        ctx.setView('host');

        const query = new URLSearchParams(ctx.buildQueryString(filters, 1));
        ctx.renderActiveConditions(filters);

        assert.equal(query.has('overdue'), false, '依主機視角不得送出 overdue');
        assert.equal(query.has('unassigned'), false);
        assert.equal(query.has('statuses'), false);
        assert.deepEqual(ctx.tagLabels(), [], '不支援的條件不得顯示可移除標籤');
        assert(ctx.hint(), '要有提示元素');
        assert(ctx.hint().textContent.includes('只看逾期'), ctx.hint().textContent);
        assert.equal(ctx.isHidden(), false);

        // 網址同步保留全部條件，切回支援的視角時才能恢復
        const kept = new URLSearchParams(ctx.buildQueryString(filters, 1, { keepUnsupported: true }));
        assert.equal(kept.get('overdue'), 'true');
        assert.equal(kept.get('unassigned'), 'true');
        assert.equal(kept.get('statuses'), 'open');
    },
    async 切回明細恢復逾期與標籤且提示消失() {
        const ctx = makeFilterContext();
        const filters = baseFilters();
        ctx.setView('host');
        ctx.renderActiveConditions(filters);
        assert(ctx.hint());

        ctx.setView('detail');
        const query = new URLSearchParams(ctx.buildQueryString(filters, 1));
        ctx.renderActiveConditions(filters);

        assert.equal(query.get('overdue'), 'true');
        assert.equal(query.get('statuses'), 'open');
        assert.equal(query.get('unassigned'), 'true');
        assert.deepEqual(ctx.tagLabels(), ['只看逾期', '僅未指派']);
        assert.equal(ctx.hint(), null, '全部支援時不得留著提示');
    },
    async 依問題視角只略過逾期() {
        const ctx = makeFilterContext();
        const filters = baseFilters();
        ctx.setView('issue');

        const query = new URLSearchParams(ctx.buildQueryString(filters, 1));
        ctx.renderActiveConditions(filters);

        assert.equal(query.has('overdue'), false);
        assert.equal(query.get('statuses'), 'open');
        assert.equal(query.get('unassigned'), 'true');
        assert.deepEqual(ctx.tagLabels(), [], '依問題視角的未指派由 chip 呈現，不另出標籤');
        const text = ctx.hint().textContent;
        assert(text.includes('只看逾期'));
        assert(!text.includes('僅未指派'), '只列實際被略過的條件');
    },
    async aiSummaryStaleResponseIsDropped() {
        const ctx = makeAiContext();
        const run = ctx.runAiSummary();
        ctx.loc.search = '?q=2';   // 等回應期間改了篩選
        ctx.pending[0].resolve({ text: '別組條件的歸納' });
        await run;
        assert.equal(ctx.pending.length, 1, '必須真的送出請求');
        assert(ctx.pending[0].options.timeoutMs >= 120000, '先做一次同清單的彙總再等 AI，逾時不能比清單短');
        assert.equal(ctx.area.children.length, 0, '過期的歸納不得寫進摘要區');
        assert.equal(ctx.state.toasts.length, 0);
        assert.equal(ctx.state.restored, 1, '按鈕仍要還原');
    },
    async aiSummaryFailureShowsNoticeAndKeepsPrevious() {
        const ctx = makeAiContext();
        const first = ctx.runAiSummary();
        ctx.pending[0].resolve({ text: '第一次的歸納' });
        await first;
        assert.equal(ctx.boxes().length, 1, '先決條件：第一次成功要有內容');
        const second = ctx.runAiSummary();
        ctx.pending[1].reject(Object.assign(new Error('boom'), { status: 500 }));
        await second;
        assert.equal(ctx.boxes().length, 1, '舊內容必須保留');
        assert.equal(ctx.boxes()[0].textContent, '第一次的歸納');
        assert.equal(ctx.notices().length, 1);
        assert.equal(ctx.notices()[0].textContent, '這次歸納沒有成功，請稍後再試。');
        assert.equal(ctx.notices()[0].className, 'lf-text-meta');
        assert.equal(ctx.area.children[ctx.area.children.length - 1], ctx.notices()[0], '提示固定在最後一列');
        assert.equal(ctx.state.restored, 2);
        // 下一次成功就清掉提示
        const third = ctx.runAiSummary();
        ctx.pending[2].resolve({ text: '第三次' });
        await third;
        assert.equal(ctx.notices().length, 0);
        assert.equal(ctx.boxes()[0].textContent, '第三次');
    },
    async aiSummaryFailureAfterFilterChangeIsSilent() {
        const ctx = makeAiContext();
        const run = ctx.runAiSummary();
        ctx.loc.search = '?q=2';
        ctx.pending[0].reject(Object.assign(new Error('boom'), { status: 500 }));
        await run;
        assert.equal(ctx.pending.length, 1);
        assert.equal(ctx.area.children.length, 0, '篩選已變的失敗不得顯示提示');
        assert.equal(ctx.state.restored, 1);
    },
    async aiSummary429KeepsRestMessage() {
        const ctx = makeAiContext();
        const run = ctx.runAiSummary();
        ctx.pending[0].reject(Object.assign(new Error('rate'), { status: 429, retryAfterSeconds: 7 }));
        await run;
        assert.equal(ctx.area.children.length, 1);
        assert.equal(ctx.area.children[0].textContent, 'AI 暫時休息，約 7 秒後再試。');
    },
    async aiSummary429ThenFailureShowsSingleNoticeAndKeepsPrevious() {
        const ctx = makeAiContext();
        const first = ctx.runAiSummary();
        ctx.pending[0].resolve({ text: '第一次的歸納' });
        await first;
        const second = ctx.runAiSummary();
        ctx.pending[1].reject(Object.assign(new Error('rate'), { status: 429, retryAfterSeconds: 5 }));
        await second;
        assert.equal(ctx.boxes().length, 1, '節流也要保留舊內容');
        assert.deepEqual(ctx.notices().map(n => n.textContent), ['AI 暫時休息，約 5 秒後再試。']);
        const third = ctx.runAiSummary();
        ctx.pending[2].reject(Object.assign(new Error('boom'), { status: 500 }));
        await third;
        assert.equal(ctx.boxes().length, 1);
        assert.deepEqual(ctx.notices().map(n => n.textContent), ['這次歸納沒有成功，請稍後再試。'], '提示同一列覆寫，不疊兩行');
        assert.equal(ctx.area.children.length, 2);
    },
    async 支援矩陣與後端一致() {
        const ctx = makeFilterContext();
        const expected = {
            detail: { statuses: true, overdue: true, unassigned: true },
            issue: { statuses: true, overdue: false, unassigned: true },
            host: { statuses: false, overdue: false, unassigned: false },
            date: { statuses: false, overdue: false, unassigned: false }
        };
        for (const [view, keys] of Object.entries(expected)) {
            for (const [key, want] of Object.entries(keys)) {
                assert.equal(ctx.viewSupports(view, key), want, `${view}/${key}`);
            }
        }
    },
    // X2：只篩一個風險層級時，其他層級欄位顯示「—」而不是 0
    風險層級欄位只篩一級時其他欄顯示破折號() {
        const make = levels => new Function('roleText', `let lastRiskLevels = ${JSON.stringify(levels)};\n${extractFunction('function riskCountCell(')}\nreturn riskCountCell;`)(
            (cls, text) => ({ cls, text }));
        const only = make(['中']);
        assert.equal(only(0, '高').text, '—', '只篩中：高顯示破折號');
        assert.equal(only(0, '低').text, '—', '只篩中：低顯示破折號');
        assert.equal(only(0, '中').text, '0', '被篩的那一級仍顯示實際計數，包含 0');
        assert.equal(only(7, '中').text, '7');
        const two = make(['高', '中']);
        assert.equal(two(0, '低').text, '0', '篩兩級時三欄都是實際計數');
        const none = make([]);
        assert.equal(none(0, '高').text, '0', '不限風險層級時是實際計數');
        assert(/riskCountCell\(h\.highRiskDays, '高'\)/.test(source) && /riskCountCell\(d\.lowRiskHosts, '低'\)/.test(source), '主機與日期視角都要走這個函式');
    },
};

// ── 主機欄打了字沒有選：執行整份頁面模組，按鈕與事件走真正掛上的監聽器 ──────────────

const load = (...parts) => import(pathToFileURL(path.join(jsRoot, ...parts)).href);

const NOT_SELECTED = '主機還沒選定';
const HOST_UNSELECTED = '主機還沒選定，請從清單選，或清空主機欄';
const AMBIGUOUS = '符合的主機不只一台，請從清單選';
const NOT_FOUND = '找不到這台主機。已停用或你沒有權限的主機不會列出';
const LOAD_FAILED = '主機清單讀取失敗，請再試一次';
const NO_SUCH_IP = '沒有這個 IP 的主機，請從清單選，或清空主機欄';
const NO_EXACT = '沒有完全相符的主機，請從清單選，或清空主機欄';
/** 等主機清單的防抖（250ms）過去 */
const debounce = () => new Promise(r => setTimeout(r, 300));

const host = (hostId, hostName, displayName = null, ipAddress = null) => ({ hostId, hostName, displayName, ipAddress });
const found = (...items) => ({ items, total: items.length, truncated: false });
const settle = () => new Promise(r => setTimeout(r, 0));

async function openPage(search = '?view=detail', { hostsById = [] } = {}) {
    const dom = installDom();
    const documentClicks = [];
    const nodes = new Map();
    const get = id => {
        if (!nodes.has(id)) {
            const node = dom.newElement('div');
            node.id = id;
            node.value = '';
            dom.newElement('div').appendChild(node);
            nodes.set(id, node);
        }
        return nodes.get(id);
    };
    const button = (containerId, attr, value) => {
        const btn = dom.newElement('button');
        btn.dataset[attr] = value;
        get(containerId).appendChild(btn);
        return btn;
    };
    for (const value of ['高', '中', '低']) button('filter-risk-chips', 'risk', value);
    const views = Object.fromEntries(['issue', 'detail', 'host', 'date'].map(v => [v, button('view-toggle', 'view', v)]));
    const week = dom.newElement('button');
    week.dataset.range = '7';

    const document = {
        createElement: tag => dom.newElement(tag),
        createTextNode: globalThis.document.createTextNode,
        addEventListener(type, handler) { if (type === 'click') documentClicks.push(handler); },
        getElementById: get,
        querySelectorAll(selector) {
            if (selector === '[data-range]') return [week];
            const m = /^#([\w-]+) (?:\[data-([\w-]+)\](\.active)?|button)$/.exec(selector);
            if (!m) return [];
            return get(m[1]).children.filter(b => (!m[2] || m[2] in b.dataset) && (!m[3] || b.classList.contains('active')));
        }
    };
    globalThis.document = document;

    const location = { pathname: '/records', search };
    const history = { replaceState(_s, _t, url) { location.search = url.startsWith('?') ? url : ''; } };

    const hostRequests = [];   // 主機清單的查詢：由案例決定何時回應
    const queries = [];        // 紀錄查詢的網址
    const summaries = [];      // AI 歸納的網址
    const control = { holdRecords: false, held: [], holdAi: false, heldAi: [] };
    const ai = { options: null, refreshed: [], closed: 0 };   // 詢問 AI 面板：登記的內容、每次更新時看到的擋下說明
    const api = {
        get(url) {
            if (url === '/api/hosts/groups') return Promise.resolve([]);
            if (url.startsWith('/api/hosts?query=')) {
                return new Promise((resolve, reject) => hostRequests.push({ url, resolve, reject }));
            }
            if (url.startsWith('/api/hosts?ids=')) return Promise.resolve(found(...hostsById));
            if (url.startsWith('/api/ai/')) {
                summaries.push(url);
                if (!control.holdAi) return Promise.resolve(null);
                return new Promise(resolve => control.heldAi.push(resolve));
            }
            queries.push(url);
            const result = { items: [{ hostId: 1, date: '2026-12-01', hostName: 'OLD' }], total: 1 };
            if (!control.holdRecords) return Promise.resolve(result);
            return new Promise(resolve => control.held.push(() => resolve(result)));
        }
    };

    const list = { kind: null, title: null };
    const toasts = [];
    const pager = {};
    const source2 = fs.readFileSync(path.join(jsRoot, 'core', 'host-quick-search.js'), 'utf8').replaceAll('\r\n', '\n');
    const labelStart = source2.indexOf('export function hostLabel(');
    const hostLabel = labelStart < 0 ? undefined
        : new Function(`${source2.slice(labelStart, source2.indexOf('\n}', labelStart) + 2).replace('export ', '')}\nreturn hostLabel;`)();

    const inert = () => ({ classList: { add() { } }, append() { }, refresh() { } });
    const provided = {
        ...await load('core', 'format.js'),
        ...await load('core', 'field-errors.js'),
        ...await load('core', 'date-range.js'),
        createSeqGuard, api, hostLabel,
        filterDisclosure: () => ({ button: dom.newElement('button'), refresh() { } }),
        loadPageSize: () => 20, PAGE_SIZE_OPTIONS: [20, 50, 100],
        getAiAvailable: async () => true, getCurrentUser: async () => ({ capabilities: [] }),
        getDisplaySettings: async () => ({ visibleDayRiskLevels: ['高', '中', '低'] }),
        guardLoad: (_c, fn) => fn(), showHeatDrillNote() { }, hasCapability: () => false,
        renderLoading: (_c, _rows, options) => { list.kind = 'loading'; list.title = null; list.refresh = options?.refresh === true; },
        registerAiPage: options => {
            ai.options = options;
            return { refresh: () => ai.refreshed.push(options.getBlocked()?.message ?? null), close: () => { ai.closed++; } };
        },
        renderTable: () => { list.kind = 'table'; list.title = null; },
        renderEmpty: (_c, state) => { list.kind = 'empty'; list.title = state.title; },
        renderPager: (_id, _result, options) => { pager.onPage = options.onPage; },
        withBusy: () => () => { }, toast: message => toasts.push(message), copyText: async () => ({ ok: true }),
        watchChanges: () => () => { }
    };
    const imports = [...source.matchAll(/^import \{([\s\S]*?)\} from .*;$/gm)]
        .flatMap(m => m[1].split(',').map(n => n.trim()).filter(Boolean));
    const body = source.replace(/^import [\s\S]*?;$/gm, '').replace(/^export /gm, '');
    const names = ['document', 'location', 'history', ...imports];
    const values = [document, location, history, ...imports.map(n => provided[n] ?? inert)];
    const page = new Function(...names, `${body}\nreturn { applyQuery, search };`)(...values);
    for (let i = 0; i < 5; i++) await settle();

    const input = get('filter-host-search');
    // 真瀏覽器聚焦會派發 focus 事件；替身要補上，「焦點回到主機欄就打開清單」才走得到
    input.focus = () => { document.activeElement = input; input.dispatch('focus'); };
    /** 一次 click 冒泡到 document：insideHost 代表點的是主機欄或它的清單 */
    const bubble = insideHost => {
        for (const handler of documentClicks) handler({ target: { closest: () => (insideHost ? input : null) } });
    };
    const click = id => Promise.all((get(id).listeners.click ?? []).map(h => h({})));
    queries.length = 0;
    return {
        page, input, hostRequests, queries, summaries, list, toasts, pager, control, ai,
        summaryArea: () => get('ai-summary'),
        type(text) { input.value = text; input.dispatch('input'); },
        get: id => get(id),
        activeElement: () => document.activeElement,
        /** 使用者點主機欄：原本沒有焦點時先派發 focus，再派發 click */
        tapHostField() {
            if (document.activeElement !== input) input.focus();
            input.dispatch('click');
            bubble(true);
        },
        clickOutside() { document.activeElement = null; bubble(false); },
        /** 用鍵盤離開主機欄：只有 blur，沒有 click */
        leaveHostField() { document.activeElement = null; input.dispatch('blur'); },
        bubbleOutside() { bubble(false); },
        range(from, to) { get('filter-from').value = from; get('filter-to').value = to; },
        submit() { get('filter-form').listeners.submit[0]({ preventDefault() { } }); },
        week() { week.click(); },
        view(name) { get('view-toggle').listeners.click[0]({ target: { closest: () => views[name] } }); },
        summarize() { return click('btn-ai-summary'); },
        copyCsv() { return click('btn-copy-csv'); },
        error: () => (input.getAttribute('aria-invalid') === 'true' ? input._lfErrorEl.textContent : null),
        suggestions: () => get('filter-host-suggestions'),
        suggested: () => get('filter-host-suggestions').children.filter(c => c.tagName === 'BUTTON').map(c => c.textContent),
        chips: () => get('filter-host-chips').children.map(chip => chip.children[0].textContent),
        hostIds: () => new URL(queries.at(-1), 'http://x').searchParams.get('hostIds'),
        async answer(result) {
            assert(hostRequests.length > 0, '沒有查主機就送出查詢了');
            hostRequests.at(-1).resolve(result);
            await settle();
        }
    };
}

/** 打字後按套用，主機清單回 result */
async function submitTyped(text, result, search) {
    const p = await openPage(search);
    p.type(text);
    p.submit();
    await p.answer(result);
    return p;
}

function assertAdded(p, hostId, name) {
    assert.equal(p.queries.length, 1, '要照常查詢');
    assert.equal(p.hostIds(), hostId);
    assert.deepEqual(p.chips(), [name]);
    assert.equal(p.input.value, '', '欄位要清空');
    assert.equal(p.error(), null);
}

/** 畫面上本來有上一次結果時的擋下：查詢次數不增加 */
function assertBlockedAfterResult(p, message) {
    assert.equal(p.queries.length, 1, '只有前一次的查詢');
    assert.equal(p.error(), message);
    assert.equal(p.list.title, NOT_SELECTED);
}

function assertBlocked(p, message) {
    assert.equal(p.queries.length, 0, '不得送出查詢');
    assert.equal(p.error(), message);
    assert.equal(p.list.kind, 'empty');
    assert.equal(p.list.title, NOT_SELECTED);
}

const hostCases = {
    async 主機欄_完全相同的一台自動加入() {
        for (const text of ['web01', '訂單主機', '10.1.1.1']) {
            const p = await submitTyped(text, found(
                host(7, 'WEB01', '訂單主機', '10.1.1.1'), host(8, 'WEB010', '訂單主機備援', '10.1.1.10')));
            assertAdded(p, '7', 'WEB01（訂單主機）');
        }
    },
    async 主機欄_只有一台符合自動加入() {
        assertAdded(await submitTyped('eb0', found(host(7, 'WEB01'))), '7', 'WEB01');
    },
    async 主機欄_兩台以上不查詢並打開清單() {
        const p = await submitTyped('web', found(host(7, 'WEB01', '訂單'), host(8, 'WEB02')));
        assertBlocked(p, AMBIGUOUS);
        assert(p.suggestions().classList.contains('show'), '清單要打開');
        assert.deepEqual(p.suggested(), ['WEB01（訂單）', 'WEB02'], '清單每項含顯示名稱');
        assert.equal(p.input.value, 'web', '打的字要留著');
    },
    async 主機欄_符合的主機都已選過時照常查詢() {
        const p = await submitTyped('WEB01', found(host(7, 'WEB01')));
        p.type('WEB02');
        p.submit();
        await p.answer(found(host(8, 'WEB02')));
        p.type('web');
        p.submit();
        await p.answer(found(host(7, 'WEB01'), host(8, 'WEB02')));
        assert.equal(p.queries.length, 3, '沒有東西可以再選，要照常查詢');
        assert.equal(p.input.value, '');
        assert.equal(p.error(), null);
    },
    async 主機欄_兩台顯示名稱相同時不自動加入() {
        const p = await submitTyped('web', found(host(7, '10.1.1.1', 'WEB'), host(8, '10.1.1.2', 'WEB')));
        assertBlocked(p, AMBIGUOUS);
        assert.deepEqual(p.chips(), []);
        assert.deepEqual(p.suggested(), ['10.1.1.1（WEB）', '10.1.1.2（WEB）']);
    },
    async 主機欄_一台都沒有() {
        assertBlocked(await submitTyped('nobody', found()), NOT_FOUND);
    },
    async 主機欄_主機清單讀取失敗() {
        const p = await openPage();
        p.type('web');
        p.submit();
        assert.equal(p.hostRequests.length, 1, '要先查主機');
        p.hostRequests[0].reject(new Error('boom'));
        await settle();
        assertBlocked(p, LOAD_FAILED);
    },
    async 主機欄_直接點近7天也先查主機() {
        const p = await openPage();
        p.type('WEB01');
        p.week();
        if (p.hostRequests.length) await p.answer(found(host(7, 'WEB01')));
        assert.equal(p.queries.length, 1);
        assert.equal(p.hostIds(), '7', '送出的查詢要帶主機編號');
    },
    async 主機欄_改字後錯誤消失() {
        const p = await submitTyped('nobody', found());
        assert.equal(p.error(), NOT_FOUND);
        p.type('nobod');
        assert.equal(p.error(), null);
        assert.equal(p.input.classList.contains('is-invalid'), false);
    },
    async 主機欄_從清單選了之後錯誤消失() {
        const p = await submitTyped('web', found(host(7, 'WEB01'), host(8, 'WEB02')));
        p.suggestions().children[0].click();
        await settle();
        assertAdded(p, '7', 'WEB01');
    },
    async 主機欄_清空欄位後套用錯誤消失() {
        const p = await submitTyped('nobody', found());
        p.input.value = '';
        p.submit();
        await settle();
        assert.equal(p.error(), null);
        assert.equal(p.queries.length, 1);
    },
    async 主機欄_套用條件清空欄位時清掉錯誤() {
        const p = await submitTyped('nobody', found());
        await p.page.applyQuery('riskLevels=高&from=2026-12-01&to=2026-12-07');
        assert.equal(p.input.value, '');
        assert.equal(p.error(), null);
    },
    async 主機欄_查詢中改字不加條件不顯示錯誤() {
        const p = await openPage();
        p.type('web01');
        p.submit();
        assert.equal(p.hostRequests.length, 1, '要先查主機');
        p.type('web0');
        await p.answer(found(host(7, 'WEB01')));
        assert.equal(p.queries.length, 0, '不得送出查詢');
        assert.deepEqual(p.chips(), []);
        assert.equal(p.error(), null);
        assert.equal(p.input.value, 'web0');
        assert.equal(p.list.title, NOT_SELECTED);
    },
    async 主機欄_前一次查詢未回時改字清單不停在重查狀態() {
        const p = await openPage();
        p.control.holdRecords = true;
        p.submit();                       // 欄位空白的查詢，還沒回來
        assert.equal(p.list.kind, 'loading');
        p.type('web01');
        p.submit();
        assert.equal(p.hostRequests.length, 1, '要先查主機');
        p.type('web0');
        p.control.held[0]();              // 前一次的結果回來：序號過期，丟掉
        await settle();
        await p.answer(found(host(7, 'WEB01')));
        assert.equal(p.queries.length, 1, '只有前一次那個查詢');
        assert.equal(p.error(), null);
        assert.equal(p.list.kind, 'empty', '清單不得停在重查狀態');
        assert.equal(p.list.title, NOT_SELECTED);
    },
    async 主機欄_較新的查詢接手時舊的主機回應不動畫面() {
        const p = await openPage();
        p.type('web');
        p.submit();
        assert.equal(p.hostRequests.length, 1, '要先查主機');
        p.input.value = '';
        p.submit();
        await settle();
        await p.answer(found());
        assert.equal(p.queries.length, 1);
        assert.equal(p.list.kind, 'table');
        assert.equal(p.error(), null);
    },
    async 主機欄_擋下後AI歸納不送請求() {
        const p = await submitTyped('nobody', found());
        await p.summarize();
        assert.deepEqual(p.summaries, []);
        assert.equal(p.error(), NOT_FOUND, '原本的原因留著');
    },
    async 主機欄_打了字沒查詢就按AI歸納不送請求() {
        const p = await openPage();
        p.type('web');
        await p.summarize();
        assert.deepEqual(p.summaries, []);
        assert(p.error(), '要說明為什麼沒有歸納');
    },
    async 主機欄_在第3頁自動加入時送出第1頁() {
        const p = await openPage();
        p.submit();
        await settle();
        p.pager.onPage(3, 20);
        await settle();
        assert.equal(new URL(p.queries.at(-1), 'http://x').searchParams.get('page'), '3', '先決條件');
        p.type('web01');
        p.pager.onPage(3, 20);
        await p.answer(found(host(7, 'WEB01')));
        assert.equal(p.hostIds(), '7');
        assert.equal(new URL(p.queries.at(-1), 'http://x').searchParams.get('page'), null);
    },
    async 主機欄_擋下後換視角沒有舊的列() {
        const p = await openPage();
        p.submit();
        await settle();
        assert.equal(p.list.kind, 'table', '先決條件：畫面上有列');
        p.queries.length = 0;
        p.type('nobody');
        p.view('host');
        await p.answer(found());
        assertBlocked(p, NOT_FOUND);
        await p.copyCsv();
        assert.deepEqual(p.toasts, ['目前沒有可複製的資料']);
    },
    async 主機欄_擋下後才回來的AI歸納丟掉() {
        const p = await openPage();
        p.control.holdAi = true;
        const run = p.summarize();
        assert.equal(p.control.heldAi.length, 1, '先決條件：歸納已送出');
        p.type('nobody');
        p.submit();
        await p.answer(found());
        assertBlocked(p, NOT_FOUND);
        p.control.heldAi[0]({ text: '舊條件的歸納' });
        await run;
        assert.equal(p.summaryArea().children.length, 0, '舊條件的歸納不得寫進摘要區');
    },
    async 主機欄_查主機期間離開明細後AI歸納丟掉() {
        const p = await openPage();
        p.control.holdAi = true;
        const run = p.summarize();
        p.type('nobody');
        p.view('issue');
        p.control.heldAi[0]({ text: '舊條件的歸納' });   // 主機清單還沒回來
        await run;
        assert.equal(p.summaryArea().children.length, 0);
    },
    async 主機欄_先讀取失敗再成功且全部已選時清掉錯誤() {
        const p = await submitTyped('WEB01', found(host(7, 'WEB01')));
        p.type('WEB02');
        p.submit();
        await p.answer(found(host(8, 'WEB02')));
        p.type('web');
        p.submit();
        p.hostRequests.at(-1).reject(new Error('boom'));
        await settle();
        assert.equal(p.error(), LOAD_FAILED, '先決條件');
        p.submit();
        await p.answer(found(host(7, 'WEB01'), host(8, 'WEB02')));
        assert.equal(p.input.value, '');
        assert.equal(p.error(), null);
        assert.equal(p.input.classList.contains('is-invalid'), false);
    },
    async 主機欄_換視角查主機期間顯示重查中且不能複製舊列() {
        const p = await openPage();
        p.submit();
        await settle();
        assert.equal(p.list.kind, 'table', '先決條件：畫面上有列');
        p.type('web01');
        p.view('host');
        assert.equal(p.list.kind, 'loading', '查主機之前就要顯示重查中');
        assert.equal(p.list.refresh, true, '清單已有內容時用重查樣式');
        await p.copyCsv();
        assert.deepEqual(p.toasts, ['目前沒有可複製的資料']);
        await p.answer(found(host(7, 'WEB01')));
        assert.equal(p.list.kind, 'table');
    },
    async 主機欄_只打字還沒查詢時照常能問AI() {
        const p = await openPage();
        p.view('issue');
        await settle();
        p.type('nobody');
        assert.equal(p.ai.options.getBlocked(), null, '畫面還是上一次的結果，問的就是它');
    },
    async 主機欄_查詢擋下後不能問AI_到下一次查詢為止() {
        const p = await openPage();
        p.view('issue');
        await settle();
        p.type('nobody');
        p.submit();
        await p.answer(found());
        assert(p.ai.refreshed.at(-1).startsWith(NOT_SELECTED), '擋下時更新面板');
        const block = p.ai.options.getBlocked();
        assert.equal(block.actionText, '到主機欄');
        let closedAtFocus = null;
        p.input.focus = () => { closedAtFocus = p.ai.closed; };
        block.onAction();
        await settle();
        assert.equal(closedAtFocus, 1, '先收起面板再把焦點移到主機欄');
        p.type('');
        assert.notEqual(p.ai.options.getBlocked(), null, '清空了但還沒查詢，網址仍是上一次的條件');
        p.submit();
        await settle();
        assert.equal(p.ai.options.getBlocked(), null);
        assert.equal(p.ai.refreshed.at(-1), null, '解除時更新面板');
    },
    async 主機欄_擋下後清空還沒查詢不能歸納() {
        const p = await openPage();
        p.type('nobody');
        p.submit();
        await p.answer(found());
        p.type('');
        await p.summarize();
        assert.equal(p.summaries.length, 0, '不得用上一次的條件歸納');
        assert(p.summaryArea().children.length > 0, '要說明原因');
        p.submit();
        await settle();
        await p.summarize();
        assert.equal(p.summaries.length, 1);
    },
    async 日期有誤被擋下時不能問AI() {
        const p = await openPage();
        p.view('issue');
        await settle();
        p.range('2026-12-20', '2026-12-10');
        p.submit();
        await settle();
        const block = p.ai.options.getBlocked();
        assert.equal(block?.actionText, '到日期欄');
        assert(block.message.startsWith('日期範圍有誤'));
        block.onAction();
        await settle();
        assert.equal(p.ai.closed, 1, '要先收起面板');
        assert.equal(p.activeElement(), p.get('filter-to'), '焦點要在迄日欄');
    },
    async 主機欄_點欄位或焦點回來時以現值重開清單() {
        const p = await submitTyped('web', found(host(7, 'WEB01'), host(8, 'WEB02')));
        await debounce();   // 打字排的查詢在送出時已收掉，這裡不得再多一個
        for (const reopen of [() => p.tapHostField(), () => p.input.focus(), () => p.tapHostField()]) {
            p.clickOutside();
            assert.deepEqual(p.suggested(), [], '先決條件：清單已收起');
            const sent = p.hostRequests.length;
            reopen();
            await debounce();
            assert.equal(p.hostRequests.length, sent + 1, '一次點擊只送一個請求');
            await p.answer(found(host(7, 'WEB01'), host(8, 'WEB02')));
            assert.deepEqual(p.suggested(), ['WEB01', 'WEB02']);
            assert(p.suggestions().classList.contains('show'));
            assert.equal(p.error(), AMBIGUOUS, '紅字不清掉');
        }
        // 焦點一直在欄位上（按 Esc 之類沒有移走焦點），再點一次也要打開
        p.clickOutside();
        p.input.focus();
        await debounce();
        await p.answer(found(host(7, 'WEB01'), host(8, 'WEB02')));
        p.bubbleOutside();
        const sent = p.hostRequests.length;
        p.tapHostField();
        await debounce();
        assert.equal(p.hostRequests.length, sent + 1, '已有焦點時點一下也要重開');
    },
    async 主機欄_離開欄位後才到的清單不打開() {
        const p = await submitTyped('web', found(host(7, 'WEB01'), host(8, 'WEB02')));
        p.clickOutside();
        const sent = p.hostRequests.length;
        p.input.focus();
        p.leaveHostField();            // 防抖還沒到期就用 Tab 離開
        await debounce();
        assert.equal(p.hostRequests.length, sent, '人已經離開，不必再查');
        p.input.focus();
        await debounce();
        assert.equal(p.hostRequests.length, sent + 1, '先決條件：查詢已送出');
        p.leaveHostField();            // 查詢途中離開
        await p.answer(found(host(7, 'WEB01'), host(8, 'WEB02')));
        assert.deepEqual(p.suggested(), [], '清單會蓋住焦點所在的欄位');
        assert.equal(p.suggestions().classList.contains('show'), false);
        // 清單開著時按下清單項目，焦點會先離開主機欄：清單要留著才點得到
        p.input.focus();
        await debounce();
        await p.answer(found(host(7, 'WEB01'), host(8, 'WEB02')));
        p.leaveHostField();
        assert.deepEqual(p.suggested(), ['WEB01', 'WEB02']);
    },
    async 主機欄_不到兩個字時點它不查() {
        const p = await openPage();
        p.input.value = ' w ';
        p.tapHostField();
        await debounce();
        assert.equal(p.hostRequests.length, 0);
    },
    async 主機欄_按到主機欄後焦點在主機欄且清單打開() {
        const p = await openPage();
        p.view('issue');
        await settle();
        p.type('web');
        p.submit();
        await p.answer(found(host(7, 'WEB01'), host(8, 'WEB02')));
        p.clickOutside();
        const sent = p.hostRequests.length;
        p.ai.options.getBlocked().onAction();
        p.bubbleOutside();   // 面板按鈕的同一次 click 接著冒泡到 document
        await debounce();
        assert.equal(p.activeElement(), p.input, '焦點要在主機欄');
        assert.equal(p.hostRequests.length, sent + 1, '清單的查詢不得被同一次 click 收掉');
        await p.answer(found(host(7, 'WEB01'), host(8, 'WEB02')));
        assert.deepEqual(p.suggested(), ['WEB01', 'WEB02']);
        assert(p.suggestions().classList.contains('show'));
    },
    async 主機欄_完整IP只有相近的主機時不自動換台() {
        for (const [text, near] of [['10.216.8.7', '10.216.8.77'], ['10.10.1.1', '10.10.1.10'], ['fe80::1', 'fe80::1a']]) {
            const p = await submitTyped(text, found(host(5, 'UI-WIN-NORMAL', null, near)));
            assertBlocked(p, NO_SUCH_IP);
            assert.deepEqual(p.chips(), []);
            assert.deepEqual(p.suggested(), ['UI-WIN-NORMAL'], '要打開清單讓人自己選');
            assert.equal(p.input.value, text);
        }
    },
    async 主機欄_完整IP相近的都已選過時也不照常查詢() {
        const near = host(5, 'UI-WIN-NORMAL', null, '10.216.8.77');
        const p = await submitTyped('ui-win', found(near));
        p.type('10.216.8.7');
        p.submit();
        await p.answer(found(near));
        assert.equal(p.queries.length, 1, '只有前一次的查詢');
        assert.equal(p.error(), NO_SUCH_IP);
    },
    async 主機欄_完整IP完全相同自動加入() {
        for (const [text, other] of [['10.216.8.7', '10.216.8.77'], ['fe80::1', 'fe80::1a']]) {
            assertAdded(await submitTyped(text, found(host(7, 'WEB01', null, text), host(8, 'WEB02', null, other))), '7', 'WEB01');
        }
        // 名稱本身就是 IP 的主機（NetIQ）
        assertAdded(await submitTyped('10.216.8.7', found(host(7, '10.216.8.7'), host(8, '10.216.8.77'))), '7', '10.216.8.7');
    },
    async 主機欄_半截IP只有一台符合自動加入() {
        for (const [text, ip] of [['10.216.8.', '10.216.8.77'], ['10.216.8', '10.216.8.77'], ['fe80::1a:', 'fe80::1a:2'], ['2001:db8', '2001:db8::5']]) {
            assertAdded(await submitTyped(text, found(host(7, 'WEB01', null, ip))), '7', 'WEB01');
        }
    },
    async 主機欄_站台顯示的寫法貼回來認得() {
        const target = host(5, 'UI-WIN-NORMAL', '標準 Windows 主機', '10.216.8.77');
        const other = host(6, 'UI-WIN-NORMAL2', '標準 Windows 主機備援');
        const label = 'UI-WIN-NORMAL（標準 Windows 主機）';
        for (const [text, prefix] of [[label, 'UI-WIN-NORMAL'], ['標準 Windows 主機（UI-WIN-NORMAL）', '標準 Windows 主機']]) {
            const p = await submitTyped(text, found());
            assert.equal(p.hostRequests.length, 2, '全文查不到要再查一次');
            assert.equal(p.hostRequests[0].url, `/api/hosts?query=${encodeURIComponent(text)}`);
            assert.equal(p.hostRequests[1].url, `/api/hosts?query=${encodeURIComponent(prefix)}`);
            await p.answer(found(target, other));
            assertAdded(p, '5', label);
        }
        // 顯示名稱自己就含「（」
        const nested = host(9, '10.1.1.1', '訂單（北）');
        const p = await submitTyped('訂單（北）（10.1.1.1）', found());
        assert.equal(p.hostRequests[1].url, `/api/hosts?query=${encodeURIComponent('訂單')}`);
        await p.answer(found(nested));
        assertAdded(p, '9', '10.1.1.1（訂單（北））');
    },
    async 主機欄_全文查得到時不再查第二次() {
        const p = await submitTyped('訂單（北）', found(host(9, '10.1.1.1', '訂單（北）')));
        assert.equal(p.hostRequests.length, 1);
        assertAdded(p, '9', '10.1.1.1（訂單（北））');
    },
    async 主機欄_只靠前段查到的不自動採用() {
        const p = await submitTyped('UI-WIN-NORMAL（別台主機）', found());
        assert.equal(p.hostRequests.length, 2);
        await p.answer(found(host(5, 'UI-WIN-NORMAL', '標準 Windows 主機')));
        assertBlocked(p, NO_EXACT);
        assert.deepEqual(p.chips(), []);
        assert.deepEqual(p.suggested(), ['UI-WIN-NORMAL（標準 Windows 主機）']);

        // 「（」前面沒有字：不得拿空字串查（伺服器會回全部主機）
        const q = await submitTyped('（UI-WIN-NORMAL）', found());
        assert.equal(q.hostRequests.length, 1);
        assertBlocked(q, NOT_FOUND);
    },
    async 主機欄_建議清單貼全名也查得到() {
        const p = await openPage();
        p.type('UI-WIN-NORMAL（標準 Windows 主機）');
        await debounce();
        await p.answer(found());
        await p.answer(found(host(5, 'UI-WIN-NORMAL', '標準 Windows 主機')));
        assert.deepEqual(p.suggested(), ['UI-WIN-NORMAL（標準 Windows 主機）']);
    },
    async 主機欄_條件標籤與清單同寫法() {
        const target = host(5, '10.216.8.77', 'VM-SPRINGBOARD7', '10.216.8.77');
        const p = await submitTyped('VM-SPRINGBOARD7', found(target));
        assertAdded(p, '5', '10.216.8.77（VM-SPRINGBOARD7）');
        assert(p.get('filter-host-chips').children[0].classList.contains('lf-badge--wrap'), '標籤變長了，窄螢幕要能換行');

        const reloaded = await openPage('?view=detail&hostIds=5', { hostsById: [target] });
        assert.deepEqual(reloaded.chips(), ['10.216.8.77（VM-SPRINGBOARD7）']);
    },
    async 主機欄_查詢中清空欄位照常查詢() {
        const p = await openPage();
        p.type('web01');
        p.submit();
        p.type('');
        await p.answer(found(host(7, 'WEB01')));
        assert.equal(p.queries.length, 1, '欄位已清空就是不限主機');
        assert.equal(p.hostIds(), null);
        assert.deepEqual(p.chips(), []);
        assert.equal(p.error(), null);
        assert.equal(p.list.kind, 'table');
    },
    async 主機欄_已選的不算不只一台() {
        const p = await submitTyped('WEB01', found(host(7, 'WEB01')));
        p.type('web');
        p.submit();
        await p.answer(found(host(7, 'WEB01'), host(8, 'WEB02')));
        assert.equal(p.queries.length, 2);
        assert.equal(p.hostIds(), '7,8');
        assert.deepEqual(p.chips(), ['WEB01', 'WEB02']);
        assert.equal(p.input.value, '');
        assert.equal(p.error(), null);
    },
    async 主機欄_打的字等於已選的那台時不改加別台() {
        const p = await submitTyped('WEB01', found(host(7, 'WEB01')));
        p.type('WEB01');
        p.submit();
        await p.answer(found(host(7, 'WEB01'), host(8, 'WEB010')));
        assert.equal(p.queries.length, 2);
        assert.equal(p.hostIds(), '7');
        assert.equal(p.input.value, '');
        assert.equal(p.error(), null);
    },
    async 主機欄_結果被截斷時扣掉已選剩一台也不自動加入() {
        const p = await submitTyped('WEB01', found(host(7, 'WEB01')));
        p.type('web');
        p.submit();
        await p.answer({ items: [host(7, 'WEB01'), host(8, 'WEB02')], total: 30, truncated: true });
        assertBlockedAfterResult(p, AMBIGUOUS);
        assert.deepEqual(p.suggested(), ['WEB02']);
    },
    async 主機欄_結果被截斷而列出的全都已選時不照常查詢() {
        const p = await submitTyped('WEB01', found(host(7, 'WEB01')));
        p.type('web');
        p.submit();
        await p.answer({ items: [host(7, 'WEB01')], total: 30, truncated: true });
        assertBlockedAfterResult(p, AMBIGUOUS);
        assert.equal(p.input.value, 'web', '沒列出的主機還沒選到，打的字不能清掉');
    },
    async 找資料帶入條件時收起主機建議清單() {
        const p = await submitTyped('web', found(host(7, 'WEB01'), host(8, 'WEB02')), '?view=detail');
        assert.deepEqual(p.suggested(), ['WEB01', 'WEB02'], '先決條件：清單開著');
        await p.page.applyQuery('riskLevels=高&from=2026-12-01&to=2026-12-07');
        assert.equal(p.input.value, '');
        assert.deepEqual(p.suggested(), [], '舊字的清單會把主機加進剛帶入的條件');
        p.type('web');                 // 等回覆時打字，防抖還沒到期就帶入
        const sent = p.hostRequests.length;
        await p.page.applyQuery('riskLevels=中&from=2026-12-01&to=2026-12-07');
        await debounce();
        assert.equal(p.hostRequests.length, sent);
    },
    async 主機欄_空白時不多送請求() {
        const p = await openPage();
        p.input.value = '   ';
        p.submit();
        p.week();
        p.view('host');
        await settle();
        assert.equal(p.hostRequests.length, 0);
        assert.equal(p.queries.length, 3);
    },
};

const name = process.argv[2];
Object.assign(cases, hostCases);
if (!name) {
    console.log(Object.keys(cases).join('\n'));
    process.exit(0);
}
const fn = cases[name];
assert(fn, `未知案例：${name}`);
await fn();
console.log(`PASS ${name}`);
process.exit(0);
