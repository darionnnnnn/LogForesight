/**
 * 重查時留著舊內容、失敗時一起清（core/ui.js 的 renderLoading／guardLoad、pages/host-detail.js 連按天數）。
 * 由 RefreshLoadingBehaviorTests 逐案執行。
 */
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { installDom } from './mini-dom.mjs';
import { loadPage, fire } from './load-page.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const jsRoot = path.resolve(here, '..', '..', 'LogForesight.Web', 'wwwroot', 'js');
let dom = installDom();
window.addEventListener ??= () => { };
const { renderLoading, guardLoad, renderEmpty, renderError, isRefreshing, createPageSelection } = await import(pathToFileURL(path.join(jsRoot, 'core', 'ui.js')).href);
const { createSeqGuard } = await import(pathToFileURL(path.join(jsRoot, 'core', 'async-guards.js')).href);
console.error = () => { };

const settle = () => new Promise(r => setImmediate(r));
const fail = async () => { throw new Error('x'); };
/** 掛在頁面上、畫著一份舊結果的清單 */
function list() {
    const box = dom.newElement('div');
    const old = dom.newElement('table');
    box.appendChild(old);
    dom.body.appendChild(box);
    document.activeElement = document.body;
    return { box, old };
}
const skeleton = box => box.querySelector('.lf-loading');
const later = () => new Promise(r => setTimeout(r, 0));
const deferred = () => {
    let resolve, reject;
    const promise = new Promise((a, b) => { resolve = a; reject = b; });
    return { promise, resolve, reject };
};
/** 切出頁面模組的一個頂層函式 */
function cut(page, declaration) {
    const source = fs.readFileSync(path.join(jsRoot, 'pages', page), 'utf8').replaceAll('\r\n', '\n').replace(/^\uFEFF/, '');
    const from = source.indexOf(declaration);
    assert(from >= 0, `找不到 production 函式：${declaration}`);
    return source.slice(from, source.indexOf('\n}\n', from) + 3);
}
/** 整頁模組案例：載入流程用 production 版本。loadPage 會換一份全域 DOM，之後新增的節點跟著它 */
const shared = () => ({ renderLoading, guardLoad, renderEmpty, isRefreshing });
/** 頁面以 event.currentTarget 取按鈕（替身的 click() 不帶） */
const press = (env, id) => env.el(id).listeners.click.forEach(h => h({ currentTarget: env.el(id) }));
/** 稽核頁整頁：多選清單的 selectedOptions 替身不會自己算 */
function auditPage(get) {
    globalThis.history = { replaceState() { } };
    const searchableUserSelect = () => ({ element: document.createElement('div'), select: document.createElement('select') });
    const env = loadPage('audit.js', { stubs: { ...shared(), searchableUserSelect, toLocalDateString: () => '' }, get });
    env.el('audit-actions').selectedOptions = [];
    env.queries = () => env.gets.filter(url => url.startsWith('/api/audit?')).length;
    return env;
}
const assertFailed = box => {
    assert(box.textContent.includes('載入失敗'), '要畫出失敗說明');
    assert(!box.inert, '清單不可停在不能按');
};

function hostsPage({ items = [], saved = [] } = {}) {
    let gate = null, listGate = null, failing = false, optionsFailing = false, table;
    const env = loadPage('hosts.js', {
        stubs: { ...shared(), createPageSelection, renderTable: (container, drawn) => { table = drawn; container.replaceChildren(document.createElement('table')); },
            badge: text => { const el = document.createElement('span'); el.textContent = text; return el; } },
        get: async url => {
            if (url === '/api/admin/host-groups') {
                await gate?.promise;
                if (optionsFailing) throw new Error('x');
                return [];
            }
            if (url === '/api/admin/users') return [{ userId: 2, account: 'bob', displayName: 'Bob', active: true }];
            if (url === '/api/admin/netiq/overview') return { sentinelNames: [], ipConflicts: [], pendingAssignmentCount: 0, ipConflictCount: 0, ungroupedCount: 0 };
            if (url.startsWith('/api/admin/hosts/ids?')) return { hostIds: [1, 2], total: 2, ownerUserIds: {} };
            await listGate?.promise;
            if (failing) throw new Error('x');
            return { items, total: items.length, page: 1, pageSize: 25 };
        },
        send: (_method, _url, body) => ({ updatedCount: body.hostIds.length, skipped: [], hosts: saved })
    });
    env.ready = settle().then(settle);
    env.holdOptions = () => { gate = deferred(); };
    env.releaseOptions = () => gate.resolve();
    env.failList = () => { failing = true; };
    env.failOptions = () => { optionsFailing = true; };
    env.holdList = () => { listGate = deferred(); };
    env.releaseList = () => listGate.resolve();
    env.rowChecked = () => table.columns[0].render(table.rows[0]).checked;
    env.cell = title => table.columns.find(c => c.title === title).render(table.rows[0]);
    return env;
}

/** 我的交辦的首次載入（load＋清單查詢），期間插入一次換篩選的查詢 */
function handlerLoad(summary, pending) {
    const ordersEl = dom.newElement('div'), pagerEl = dom.newElement('nav'), kpiEl = dom.newElement('div');
    const source = ['async function load(', 'async function loadOrdersGuarded(', 'async function loadOrders(']
        .map(d => cut('handler-detail.js', d)).join('\n');
    const api = { get: url => url.endsWith('/summary') ? summary.promise : new Promise((resolve, reject) => pending.push({ resolve, reject })) };
    const page = new Function('api', 'guardLoad', 'renderLoading', 'ordersGuard', 'kpiEl', 'ordersEl', 'ordersPagerEl', `
        const userId = 1, location = { search: '' };
        let currentUser = { userId: 1 }, isSelf, canReply, summary, listNotice = true, advancedAllowed, advancedPending;
        const hasCapability = () => true, canViewHandlerPage = () => true, getCurrentUser = async () => currentUser;
        const renderHeader = () => {}, renderKpi = () => {}, renderOrders = () => {}, ordersUrl = () => '/orders';
        ${source}
        return { load, loadOrders };`)(api, guardLoad, renderLoading, createSeqGuard(), kpiEl, ordersEl, pagerEl);
    const loadOrdersPage = async () => {
        const first = guardLoad([kpiEl, ordersEl, pagerEl], page.load);
        guardLoad([ordersEl, pagerEl], page.loadOrders);   // 摘要還沒回來時換篩選
        await first;
    };
    return { loadOrdersPage, ordersEl, kpiEl };
}

function hostDetailLoad({ canMaintain = false, options = [] } = {}) {
    const pending = [], drawn = [];
    const next = list => () => { const d = deferred(); list.push(d); return d.promise; };
    const detail = next(pending), option = next(options);
    const load = new Function('document', 'loadSeq', 'renderLoading', 'api', 'getCurrentUser', 'hasCapability',
        'renderHeader', 'loadHostOrders', 'renderTimeline', 'renderIssues', 'renderCheckup', 'loadPrtgMapping',
        `const hostId = 1; let currentDays = 30, currentUser, canMaintainHost, localAnalysisEnabled;\n${cut('host-detail.js', 'async function load()')}\nreturn load;`)(
        { getElementById: () => dom.newElement('div') }, createSeqGuard(), () => { },
        { get: url => url.includes('schedule') ? option() : detail() }, async () => ({}), () => canMaintain,
        () => { }, () => { }, () => { }, d => drawn.push(d.days), () => { }, () => { });
    return { load, pending, drawn };
}

const released = box => !box.inert && box.getAttribute('aria-busy') === null && !box.classList.contains('lf-refreshing');

const oneHost = { hostId: 1, hostName: '甲', active: true, groupIds: [1], groupNames: ['甲群組'], ownerNames: [], ownerUserIds: [] };

const cases = {
    async refreshKeepsOldContentAndBlocksIt() {
        const { box, old } = list();
        renderLoading(box, 3, { refresh: true });
        assert.equal(box.children[0], old, '重查要留著舊內容');
        assert.equal(box.inert, true);
        assert.equal(box.getAttribute('aria-busy'), 'true');
        assert(box.classList.contains('lf-refreshing'));
        renderLoading(box, 3, { refresh: true });   // 連按：仍是同一份舊內容
        assert.equal(box.children[0], old);
        renderEmpty(box, { title: '沒有符合條件的紀錄' });
        await settle();
        assert(released(box), '空狀態畫上去就要解除');
    },
    async withoutRefreshOldContentIsReplaced() {
        const { box, old } = list();
        renderLoading(box, 3);
        assert(skeleton(box), '沒指定重查（換主機、換人）要出骨架');
        assert(!box.children.includes(old));
        assert(!box.inert);
    },
    async firstLoadAndFailureShowSkeleton() {
        const box = dom.newElement('div');
        renderLoading(box, 2, { refresh: true });
        assert(skeleton(box), '第一次載入沒有舊內容可留');
        await guardLoad(box, fail);
        renderLoading(box, 2, { refresh: true });
        assert(skeleton(box), '失敗說明不是要留著的舊內容');
    },
    async busyRangeCanBeWiderThanContainer() {
        const view = dom.newElement('div'), kpi = dom.newElement('div');
        view.appendChild(kpi);
        kpi.appendChild(dom.newElement('div'));
        renderLoading(kpi, 4, { refresh: true, busy: view });
        assert.equal(view.inert, true);
        assert(!kpi.inert);
        kpi.replaceChildren(dom.newElement('div'));
        await settle();
        assert(released(view));
    },
    async lostFocusReturnsToList() {
        const { box } = list();
        renderLoading(box, 3, { refresh: true });
        box.replaceChildren(dom.newElement('table'));
        await settle();
        assert.equal(document.activeElement, box, '焦點掉到頁面最上層時要放回清單');
        assert.equal(box.tabIndex, -1);
    },
    async focusElsewhereIsNotStolen() {
        const { box } = list();
        const button = dom.newElement('button');
        dom.body.appendChild(button);
        renderLoading(box, 3, { refresh: true });
        button.focus();
        box.replaceChildren(dom.newElement('table'));
        await settle();
        assert.equal(document.activeElement, button);
    },
    async focusInClosingModalIsCheckedAfterItCloses() {
        const { box } = list();
        const modal = dom.newElement('div');
        modal.className = 'modal';
        const submit = dom.newElement('button');
        modal.appendChild(submit);
        dom.body.appendChild(modal);
        renderLoading(box, 3, { refresh: true });
        submit.focus();
        box.replaceChildren(dom.newElement('table'));
        await settle();
        assert.equal(document.activeElement, submit, '視窗還沒關完，先不動焦點');
        modal.style.display = 'none';
        document.activeElement = document.body;
        modal.dispatch('hidden.bs.modal');
        await later();
        assert.equal(document.activeElement, box);
    },
    async staleFailureKeepsNewResult() {
        const box = dom.newElement('div'), count = dom.newElement('span');
        let reject;
        const first = guardLoad([box, count], () => new Promise((_, r) => { reject = r; }));
        await guardLoad([box, count], async () => { box.textContent = '新結果'; count.textContent = '共 3 筆'; });
        reject(new Error('x'));
        await first;
        assert.equal(box.textContent, '新結果');
        assert.equal(count.textContent, '共 3 筆', '過期的失敗不清筆數');
    },
    async latestFailureClearsCountAndPager() {
        const { box } = list();
        const count = dom.newElement('span'), pager = dom.newElement('nav');
        count.textContent = '共 9 筆';
        pager.appendChild(dom.newElement('ul'));
        renderLoading(box, 3, { refresh: true });
        await guardLoad([box, count, pager], fail);
        await settle();
        assert(box.textContent.includes('載入失敗'));
        assert.equal(box.find(n => n.tagName === 'TABLE'), null, '舊的清單不留');
        assert.equal(count.textContent, '');
        assert.equal(pager.children.length, 0);
        assert(released(box), '錯誤訊息畫上去就要解除');
        // 重試：清單出骨架，筆數與頁碼的位置不放
        box.find(n => n.tagName === 'BUTTON').click();
        assert(skeleton(box));
        assert.equal(count.children.length + pager.children.length, 0);
        await settle();
    },
    async failedRetryLeavesNotesWithoutSkeleton() {
        const { box } = list();
        const note = dom.newElement('div');
        note.dataset.clearOnly = '';
        await guardLoad([box, note], fail);
        box.find(n => n.tagName === 'BUTTON').click();
        assert(skeleton(box));
        assert.equal(note.children.length, 0, '清單外的說明不放骨架');
        await settle();
    },
    async openerKeepsFocusAfterModalCloses() {
        const { box } = list();
        const modal = dom.newElement('div'), submit = dom.newElement('button'), opener = dom.newElement('button');
        modal.className = 'modal';
        modal.appendChild(submit);
        dom.body.append(modal, opener);
        renderLoading(box, 3, { refresh: true });
        submit.focus();
        box.replaceChildren(dom.newElement('table'));
        await settle();
        modal.style.display = 'none';
        document.activeElement = document.body;
        // 順序同瀏覽器：視窗上的監聽先跑，掛在 document 的歸還焦點後跑
        modal.dispatch('hidden.bs.modal');
        // 同 layout.js：焦點掉了才還給開啟者
        if (document.activeElement === document.body) opener.focus();
        await later();
        assert.equal(document.activeElement, opener, '開啟者還在就不搶焦點');
    },
    // 主機維護：存檔後的完整重載還在等選項，使用者換了篩選；之後才送出的查詢失敗時要看得到
    async hostsSaveReloadQueryFailureShows() {
        const env = hostsPage();
        await env.ready;
        env.holdOptions();
        const saving = fire(env.el('batch-tier-form'), 'submit');
        await settle();
        env.el('sentinel-filter').dispatch('change');
        await settle();
        env.failList();
        env.releaseOptions();
        await saving;
        await settle();
        assertFailed(env.el('host-list'));
    },
    async hostsSelectionStillWorksAfterFailedQuery() {
        const env = hostsPage();
        await env.ready;
        env.failList();
        env.el('sentinel-filter').dispatch('change');
        await settle();
        assertFailed(env.el('host-list'));
        env.el('host-selection-bar').classList.add('d-none');
        press(env, 'btn-select-all-matching');
        await settle();
        assert(!env.el('host-selection-bar').classList.contains('d-none'), '全選後選取列要出現');
        const toasts = env.toasts.length;
        document.querySelector = () => ({ value: 'add' });
        env.click('btn-batch-owners');
        env.checkboxes('batch-owners-checks')[0].checked = true;
        await fire(env.el('batch-owners-form'), 'submit');
        await settle();
        assert(env.hidden.includes('batch-owners-modal'), '存成功要關窗');
        assert.deepEqual(env.toasts.slice(toasts).map(t => t.message), ['已更新 2 台主機的負責人']);
    },
    // 批次端點回的主機列沒有「未回報」與 PRTG 提示（只有清單查詢才算）：就地換列時要留住
    async hostsBatchOwnersKeepsSilentMark() {
        const host = { hostId: 1, hostName: '甲', active: true, groupIds: [1], groupNames: ['甲群組'], ownerNames: [], ownerUserIds: [], isSilent: true, prtgHint: 'down', prtgHintStale: true };
        const env = hostsPage({ items: [host], saved: [{ ...host, ownerNames: ['Bob'], ownerUserIds: [2], isSilent: false, prtgHint: null, prtgHintStale: false }] });
        await env.ready;
        assert(env.cell('最近回報').classList.contains('lf-text-alert'), '前置：未回報要標紅');
        press(env, 'btn-select-all-matching');
        await settle();
        document.querySelector = () => ({ value: 'add' });
        env.click('btn-batch-owners');
        env.checkboxes('batch-owners-checks')[0].checked = true;
        await fire(env.el('batch-owners-form'), 'submit');
        await settle();
        assert.equal(env.cell('負責人').textContent, 'Bob');
        assert(env.cell('最近回報').classList.contains('lf-text-alert'), '指派負責人不會讓主機變成有回報');
        assert(env.cell('主機').textContent.includes('PRTG'), `PRTG 提示要留著：${env.cell('主機').textContent}`);
        assert(env.cell('主機').textContent.includes('（資料較舊）'), `資料較舊的標記要留著：${env.cell('主機').textContent}`);
    },
    // 全選選到別頁時手上只有編號：名單不得寫成「#2 未分組」，只報台數；三個批次視窗同一套
    async hostsBatchListCountsOtherPages() {
        const items = [{ hostId: 1, hostName: '甲', active: true, groupIds: [1], groupNames: ['甲群組'], ownerNames: ['Bob'], ownerUserIds: [2] }];
        const env = hostsPage({ items });
        await env.ready;
        press(env, 'btn-select-all-matching');
        await settle();
        document.querySelector = () => ({ value: 'add' });
        for (const [kind, info] of [['groups', '甲群組'], ['tier', '一般'], ['owners', 'Bob']]) {
            env.click(`btn-batch-${kind}`);
            const text = env.el(`batch-${kind}-hosts`).textContent;
            assert.equal(env.el(`batch-${kind}-hosts-label`).textContent, '已勾選主機（2 台）');
            assert(text.includes('甲') && text.includes(info), `${kind}：看得到的主機要列出現況：${text}`);
            assert(text.startsWith('其中 1 台沒有逐台列出'), `${kind}：只有編號的只報台數，寫在最上面：${text}`);
            assert(!text.includes('#2'), `${kind}：不得拿編號當主機名：${text}`);
        }
        // 翻到那一台所在的頁：手上已經有完整資料，就要列出來
        items.splice(0, 1, { hostId: 2, hostName: '乙', active: true, groupIds: [], groupNames: [], ownerNames: [], ownerUserIds: [] });
        env.el('sentinel-filter').dispatch('change');
        await settle();
        env.click('btn-batch-groups');
        const text = env.el('batch-groups-hosts').textContent;
        assert(text.includes('甲') && text.includes('乙'), `翻過的頁都要列出：${text}`);
        assert(!text.includes('沒有逐台列出'), text);
    },
    async permissionSelectAllWorksAfterFailedQuery() {
        let failing = false;
        const env = loadPage('permission-changes.js', {
            stubs: { ...shared(), createPageSelection },
            get: async url => {
                if (url.startsWith('/api/permission-changes/ids?')) return { changeIds: [1, 2], total: 2 };
                if (url.startsWith('/api/permission-changes?')) {
                    if (failing) throw new Error('x');
                    return { items: [], total: 0, page: 1, pageSize: 25 };
                }
                return [];
            }
        });
        await settle();
        failing = true;
        env.click('btn-reset-filters');
        await settle();
        assertFailed(env.el('perm-list'));
        env.el('perm-selection-bar').classList.add('d-none');
        press(env, 'btn-select-all-matching');
        await settle();
        assert(!env.el('perm-selection-bar').classList.contains('d-none'), '全選後選取列要出現');
    },
    // 稽核：動作選項還在載入時按「套用」，之後送出的查詢失敗時要看得到
    async auditInitQueryFailureShows() {
        const gate = deferred();
        let failing = false;
        const env = auditPage(async url => {
            if (url === '/api/audit/actions') { await gate.promise; return {}; }
            if (url.startsWith('/api/audit?') && failing) throw new Error('x');
            return { items: [], total: 0 };
        });
        await settle();
        fire(env.el('audit-filter'), 'submit');
        await settle();
        failing = true;
        gate.resolve();
        await settle();
        assert.equal(env.queries(), 2);
        assertFailed(env.el('audit-list'));
    },
    async auditFailureHidesDefaultRangeNotice() {
        let failing = false;
        const env = auditPage(async url => {
            if (!url.startsWith('/api/audit?')) return {};
            if (failing) throw new Error('x');
            return { items: [], total: 0, defaultRangeApplied: true };
        });
        const notice = env.el('audit-default-range');
        await settle();
        assert.equal(notice.hidden, false);
        failing = true;
        fire(env.el('audit-filter'), 'submit');
        await settle();
        assert.equal(env.queries(), 2);
        assert.equal(notice.hidden, true, '查詢失敗後「未指定起日」要收掉');
    },
    // 我的交辦：摘要還在載入時換了篩選，之後送出的清單查詢失敗時要畫在清單上
    async handlerFirstLoadQueryFailureShowsOnList() {
        const summary = deferred();
        const pending = [];
        const { loadOrdersPage, ordersEl, kpiEl } = handlerLoad(summary, pending);
        const loading = loadOrdersPage();
        await settle();
        pending.splice(0).forEach(p => p.reject(new Error('x')));
        summary.resolve({});
        await settle();
        pending.splice(0).forEach(p => p.reject(new Error('x')));
        await loading;
        assertFailed(ordersEl);
        assert(!kpiEl.textContent.includes('載入失敗'));
    },
    async reportsFailureKeepsOtherViewPeriod() {
        for (const [view, expected] of [['effectiveness', '近 7 天'], ['overview', '']]) {
            const nodes = new Map();
            const byId = id => {
                if (!nodes.has(id)) { const n = dom.newElement('span'); n.textContent = '近 7 天'; nodes.set(id, n); }
                return nodes.get(id);
            };
            const run = new Function('loadReport', 'document', 'currentView',
                `let currentData = {}, aiPage;\n${cut('reports.js', 'async function loadReportOrClear(')}\nreturn loadReportOrClear;`)(
                fail, { getElementById: byId }, view);
            await assert.rejects(run());
            assert.equal(byId('report-period-title').textContent, expected, view);
            assert.equal(byId('wall-period-meta').textContent, expected, view);
        }
    },
    async issueOwnerMuteReloadFailureShows() {
        let failing = false, apply;
        const env = loadPage('issue-owners.js', {
            stubs: { ...shared(), openIssueMuteModal: options => { apply = options.onApplied; } },
            get: async url => {
                if (failing) throw new Error('x');
                return url === '/api/admin/issue-owners' ? [{ sourceName: 'Disk', eventId: 7, displayLabel: 'Disk 7', ownerUserIds: [], ownerNames: [], muteHistory: [] }] : [];
            }
        });
        await settle();
        const mute = env.el('issue-owner-list').find(n => n.tagName === 'BUTTON' && n.textContent.includes('靜音'));
        mute.click();
        failing = true;
        await apply();
        await settle();
        assertFailed(env.el('issue-owner-list'));
    },
    async rapidDayChangesDrawOnlyLatest() {
        const { load, pending, drawn } = hostDetailLoad();
        const first = load(), second = load();
        pending[1].resolve({ days: 14 });
        await second;
        pending[0].resolve({ days: 7 });
        await first;
        assert.deepEqual(drawn, [14], '較早按的那一次晚到，不可蓋掉新的');
    },
    async localHostSlowOptionsDoNotOverwrite() {
        const options = [];
        const { load, pending, drawn } = hostDetailLoad({ canMaintain: true, options });
        const first = load();
        pending[0].resolve({ days: 7, source: 'local' });
        await settle();
        const second = load();
        pending[1].resolve({ days: 14, source: 'local' });
        await settle();
        options[1].resolve({});
        await second;
        options[0].resolve({});
        await first;
        assert.deepEqual(drawn, [14]);
    },
    async staleHostDetailFailureIsSwallowed() {
        const { load, pending } = hostDetailLoad();
        const first = load(), second = load();
        pending[1].resolve({ days: 14 });
        await second;
        pending[0].reject(new Error('x'));
        await first;   // 外擲的話，首次載入的 guardLoad 會把 PRTG 對應換成「載入失敗」
    }
};

// 重查途中的全選、批次套用只更新選取：清單仍是舊的、仍不能按；新結果到了照新的畫
Object.assign(cases, {
    async hostsSelectAllDuringRefreshKeepsList() {
        const env = hostsPage({ items: [oneHost] });
        await env.ready;
        const box = env.el('host-list'), old = box.firstElementChild;
        env.holdList();
        env.el('sentinel-filter').dispatch('change');
        await settle();
        press(env, 'btn-select-all-matching');
        await settle();
        assert.equal(box.firstElementChild, old, '重查途中不重畫清單');
        assert.equal(box.inert, true, '新結果還沒到，清單仍不能按');
        assert.equal(env.el('host-selection-count').textContent, '已選 2 台');
        env.releaseList();
        await settle();
        assert.notEqual(box.firstElementChild, old);
        assert(released(box));
        assert.equal(env.rowChecked(), true, '選取的列要打勾');
    },
    async hostsBatchOwnersDuringRefreshKeepsList() {
        const env = hostsPage({ items: [oneHost], saved: [oneHost] });
        await env.ready;
        press(env, 'btn-select-all-matching');
        await settle();
        document.querySelector = () => ({ value: 'add' });
        env.click('btn-batch-owners');
        env.checkboxes('batch-owners-checks')[0].checked = true;
        const box = env.el('host-list'), old = box.firstElementChild;
        env.holdList();
        env.el('sentinel-filter').dispatch('change');
        await settle();
        await fire(env.el('batch-owners-form'), 'submit');
        await settle();
        assert.equal(box.firstElementChild, old);
        assert.equal(box.inert, true);
        env.releaseList();
        await settle();
        assert(released(box));
    },
    async hostsOptionsFailureDropsOldResult() {
        const env = hostsPage({ items: [oneHost], saved: [oneHost] });
        await env.ready;
        env.failOptions();
        await fire(env.el('batch-tier-form'), 'submit');   // 存檔後整個重載
        await settle();
        assertFailed(env.el('host-list'));
        press(env, 'btn-select-all-matching');
        await settle();
        assertFailed(env.el('host-list'));
    },
    async permissionSelectAllDuringRefreshKeepsList() {
        let gate = null, table;
        globalThis.history = { replaceState() { } };
        const env = loadPage('permission-changes.js', {
            stubs: { ...shared(), createPageSelection,
                renderTable: (container, drawn) => { table = drawn; container.replaceChildren(document.createElement('table')); } },
            get: async url => {
                if (url.startsWith('/api/permission-changes/ids?')) return { changeIds: [1, 2], total: 2 };
                if (url.startsWith('/api/permission-changes?')) {
                    await gate?.promise;
                    return { items: [{ changeId: 1, status: 'pending' }], total: 1, page: 1, pageSize: 25 };
                }
                return [];
            }
        });
        await settle();
        const box = env.el('perm-list'), old = box.firstElementChild;
        gate = deferred();
        env.click('btn-reset-filters');
        await settle();
        press(env, 'btn-select-all-matching');
        await settle();
        assert.equal(box.firstElementChild, old);
        assert.equal(box.inert, true);
        assert.equal(env.el('perm-selection-count').textContent, '已選 2 筆');
        gate.resolve();
        await settle();
        assert(released(box));
        const column = table.columns.find(c => c.className === 'lf-checkbox-cell');
        assert.equal(column.render(table.rows[0]).checked, true);
    },
    // 報表：重查途中進出大螢幕、視窗縮放的重畫不可把上一期的數字畫回去解除停用
    async reportsRedrawDuringRefreshKeepsList() {
        const view = dom.newElement('div'), kpi = dom.newElement('div'), old = dom.newElement('div');
        view.appendChild(kpi);
        kpi.appendChild(old);
        const renderAll = new Function('isRefreshing', 'document', 'wall', 'renderToolbarSummary', 'renderKpi', 'renderCharts',
            `let chartAnimate;\n${cut('reports.js', 'function renderAll(')}\nreturn renderAll;`)(
            isRefreshing, { getElementById: () => view }, { isActive: () => false }, () => { },
            () => kpi.replaceChildren(dom.newElement('div')), () => { });
        renderLoading(kpi, 4, { refresh: true, busy: view });
        renderAll();
        await settle();
        assert.equal(kpi.firstElementChild, old);
        assert.equal(view.inert, true);
        // 查詢回來的那一次（loaded）照畫：內容換掉、停用解除
        const loaded = new Function('isRefreshing', 'document', 'wall', 'renderToolbarSummary', 'renderKpi', 'renderCharts',
            'views', 'currentView',
            `let chartAnimate;\n${cut('reports.js', 'function renderAll(')}\nreturn renderAll;`)(
            isRefreshing, { getElementById: () => view }, { isActive: () => false, dataLoaded() { } }, () => { },
            () => kpi.replaceChildren(dom.newElement('div')), () => { }, { overview: {} }, 'category');
        loaded(true);
        await settle();
        assert.notEqual(kpi.firstElementChild, old);
        assert.equal(view.inert, false);
    },
    async reportsFailureBlocksAskUntilLoaded() {
        let asked = null, refreshed = 0;
        const page = new Function('loadReport', 'document', 'registerAiPage', `
            let currentData = null, currentView = 'overview', currentScope = 'all', aiPage;
            const views = { effectiveness: { failed: false } };
            const appliedRange = '2026-01-01|2026-01-07', appliedView = { compare: 'previous' };
            ${cut('reports.js', 'async function loadReportOrClear(')}
            ${cut('reports.js', 'function syncAiPage(')}
            ${cut('reports.js', 'function askBlocked(')}
            return { syncAiPage, loadReportOrClear, succeed: () => { currentData = {}; }, view: v => { currentView = v; } };`)(
            fail, { getElementById: () => dom.newElement('div') },
            options => { asked = options; return { refresh: () => { refreshed++; } }; });
        page.succeed();
        page.syncAiPage();
        assert.equal(asked.getBlocked(), null);
        await assert.rejects(page.loadReportOrClear());
        assert.equal(refreshed, 1, '失敗時要讓面板重看能不能問');
        assert.match(asked.getBlocked().message, /載入成功後/);
        page.view('effectiveness');   // 其他視角看自己的狀態，不受總覽失敗影響
        assert.equal(asked.getBlocked(), null);
        page.view('overview');
        page.succeed();
        assert.equal(asked.getBlocked(), null);
    },
    async dashboardFailureBlocksAskUntilLoaded() {
        let failing = false, asked = null, refreshed = 0, revealCleared = 0;
        const deps = {
            api: { get: async url => { if (failing && url.includes('/summary')) throw new Error('x'); return { days: 7 }; } },
            getCurrentUser: async () => ({}), getDisplaySettings: async () => ({}),
            document: { getElementById: () => dom.newElement('div') }, loadGuard: createSeqGuard(), renderLoading: () => { },
            mountReveal: () => { revealCleared++; }, loadAiFocus: () => { },
            registerAiPage: options => { asked = options; return { refresh: () => { refreshed++; } }; }
        };
        const renders = ['renderServerAdminGuide', 'renderAdminTodo', 'renderBanner', 'renderKpi', 'renderCategories',
            'renderTopIssues', 'renderHosts', 'renderGroupRisk'];
        const load = new Function(...Object.keys(deps), ...renders,
            `let currentDays = 7, aiPage, loadFailed = false;\n${cut('dashboard.js', 'async function load()')}\nreturn load;`)(
            ...Object.values(deps), ...renders.map(() => () => { }));
        await load();
        assert.equal(asked.getBlocked(), null);
        assert.equal(revealCleared, 0, '重查中不收風險類型的揭露鈕：收掉標題列會變矮');
        failing = true;
        await assert.rejects(load());
        assert.equal(revealCleared, 1, '失敗時才收');
        assert.equal(refreshed, 1);
        assert.match(asked.getBlocked().message, /載入成功後/);
        failing = false;
        await load();
        assert.equal(asked.getBlocked(), null);
    },
    // 首次載入：焦點本來不在容器裡，換上骨架不能把它搶走
    async firstLoadDoesNotStealFocus() {
        const { box } = list();
        const elsewhere = dom.newElement('input');
        dom.body.appendChild(elsewhere);
        elsewhere.focus();
        renderLoading(box, 3);
        await settle();
        assert.equal(document.activeElement, elsewhere);
    },
    // 鍵盤按「重試」：按鈕被骨架換掉，焦點要留在清單上，不掉到頁面最上層
    async retryFromKeyboardKeepsFocusOnList() {
        for (const fill of [
            box => guardLoad(box, fail),
            box => renderError(box, { onRetry: () => renderLoading(box, 3, { refresh: true }) })
        ]) {
            const { box } = list();
            await fill(box);
            const retry = box.find(n => n.tagName === 'BUTTON');
            retry.focus();
            retry.click();
            assert.equal(document.activeElement, box);
            await settle();
            box.replaceChildren(dom.newElement('table'));
            await settle();
            assert.equal(document.activeElement, box);
        }
    }
});

const name = process.argv[2];
if (!name) { console.log(Object.keys(cases).join('\n')); process.exit(0); }
await cases[name]();
console.log(`PASS ${name}`);
process.exit(0);
