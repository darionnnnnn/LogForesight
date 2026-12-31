/**
 * 第 81 輪批次 M：使用者視窗一次送出、規則與使用者視窗收到 409 時保留輸入並常駐提示（users.js、rules.js）。
 *
 * 做法同 groups-members.behavior.mjs：整支頁面模組讀入、去掉 import（含多行）後以替身參數執行，
 * document 換成「依 id 自動建立元素」的版本；匯入的名稱除特別指定的替身外一律給空函式，
 * 頁面新增匯入時不必回頭補這裡。提交處理常式從元素的 listeners 取出直接呼叫（可 await）。
 */
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { installDom } from './mini-dom.mjs';
import { loadButton, loadElements } from './load-elements.mjs';
import { escapeAfterEdit } from './sending-guard.mjs';

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const jsRoot = path.resolve(scriptDir, '..', '..', 'LogForesight.Web', 'wwwroot', 'js');
const dom = installDom();
const { statusNote } = loadElements(dom);
const realButton = loadButton(dom);
const uiSource = fs.readFileSync(path.join(jsRoot, 'core', 'ui.js'), 'utf8').replaceAll('\r\n', '\n');
const withBusy = new Function(`${/^export (function withBusy\([\s\S]*?^\})/m.exec(uiSource)[1]}\nreturn withBusy;`)();

const tick = () => new Promise(resolve => setImmediate(resolve));
const settle = async () => { for (let i = 0; i < 10; i++) await tick(); };

const IMPORT_RE = /^import\s[\s\S]*?\sfrom\s+'[^']+';$/gm;

function importedNames(src) {
    const names = [];
    for (const match of src.matchAll(IMPORT_RE)) {
        const clause = match[0].replace(/^import\s+/, '').replace(/\s+from\s+'[^']+';$/, '');
        for (const part of clause.replace(/[{}]/g, '').split(',')) {
            const name = part.trim().split(/\s+as\s+/).pop();
            if (name) names.push(name);
        }
    }
    return names;
}

class ApiErrorStub extends Error {
    constructor(status, message) { super(message); this.name = 'ApiError'; this.status = status; this.code = status === 409 ? 'conflict' : 'validation_failed'; }
}

/** production 的 modal-guard：替身 Modal 的 show／hide 發 show.bs.modal／hide.bs.modal 給它 */
function loadGuard(toastStub) {
    const source = fs.readFileSync(path.join(jsRoot, 'core', 'modal-guard.js'), 'utf8').replaceAll('\r\n', '\n')
        .replace(IMPORT_RE, '').replace(/^export /gm, '');
    const exported = [...source.matchAll(/^function (\w+)|^async function (\w+)/gm)].map(m => m[1] ?? m[2]);
    const api = new Function('button', 'toast', 'document', 'bootstrap', `${source}\nreturn { ${exported.join(', ')} };`)(
        () => dom.newElement('button'), toastStub, document, { Modal: { getInstance: () => ({ hide() { } }) } });
    const listeners = {};
    api.installModalGuard({ addEventListener: (type, fn) => (listeners[type] ||= []).push(fn) });
    const fire = (type, target) => (listeners[type] ?? []).forEach(fn => fn({ type, target, preventDefault() { }, defaultPrevented: false }));
    const escape = target => escapeAfterEdit(
        event => (listeners[event.type] ?? []).forEach(fn => fn(event)), target);
    return { api, fire, escape };
}

function loadSuppressionPost(api, confirmAction) {
    const source = fs.readFileSync(path.join(jsRoot, 'core', 'suppression-post.js'), 'utf8').replaceAll('\r\n', '\n')
        .replace(IMPORT_RE, '').replace(/^export /gm, '');
    return new Function('api', 'confirmAction',
        `${source}\nreturn { findActive, submitSuppression, existingSuppressionText, createSuppressionAsking };`)(api, confirmAction);
}

/** 載入頁面模組；apiHandlers 以 `METHOD url` 為鍵（可為函式）；tail 是附加在模組尾端、回傳測試要用的內部函式 */
function loadPage(file, tail, { apiHandlers = {}, checked = [], queries = {}, overrides = {} } = {}) {
    const src = fs.readFileSync(path.join(jsRoot, 'pages', file), 'utf8').replaceAll('\r\n', '\n');
    const names = [...new Set(importedNames(src))];
    const body = src.replace(IMPORT_RE, '').replace(/^export /gm, '');   // hosts.js 有匯出函式

    const els = new Map();
    const el = selector => {
        // 同一顆按鈕的兩種找法（View 裡是同一個元素）
        const key = selector === '#suppress-form button[type="submit"]' ? '#suppress-submit' : selector;
        if (!els.has(key)) {
            const node = dom.newElement('div');
            node.value = '';
            node.checked = false;
            node.disabled = false;
            if (key === '#handling-panel') node.closest = () => dom.newElement('section');
            if (key === '#netiq-advanced') dom.newElement('div').appendChild(node);   // 頁面要在它前面插入開關
            els.set(key, node);
        }
        return els.get(key);
    };
    const fakeDocument = {
        ...document,
        getElementById: id => el(`#${id}`),
        querySelector: sel => el(sel),
        querySelectorAll: sel => (queries[sel] ? queries[sel]() : sel === '#user-groups input:checked' ? checked : []),
        createElement: tag => document.createElement(tag)
    };
    const spy = { calls: [], toasts: [], hides: 0, shows: 0, confirms: 0, guardCleared: [], scrolledTo: [] };
    const respond = async (method, url, bodyArg, options) => {
        spy.calls.push({ method, url, body: bodyArg, options });
        const handler = apiHandlers[`${method} ${url}`];
        if (handler !== undefined) return typeof handler === 'function' ? handler(bodyArg) : handler;
        if (method === 'GET') return [];
        return {};
    };
    const stubs = Object.fromEntries(names.map(n => [n, () => ({})]));
    const noticeSource = fs.readFileSync(path.join(jsRoot, 'core', 'conflict-notice.js'), 'utf8').replaceAll('\r\n', '\n')
        .replace(IMPORT_RE, '').replace('export ', '');
    stubs.conflictNotice = new Function('statusNote', 'button', 'document', `${noticeSource}\nreturn conflictNotice;`)(
        statusNote, realButton, fakeDocument);
    Object.assign(stubs, {
        attachRuleDraft: () => ({ open() { }, close() { } }),
        clearModalGuard: modal => spy.guardCleared.push(modal),
        scrollToElement: target => spy.scrolledTo.push(target),
        api: {
            get: (url) => respond('GET', url),
            post: (url, bodyArg, options) => respond('POST', url, bodyArg, options),
            put: (url, bodyArg, options) => respond('PUT', url, bodyArg, options)
        },
        toast: (message, type, delay) => spy.toasts.push({ message, type, delay }),
        withBusy,
        guardLoad: async (_container, fn) => { try { return await fn(); } catch { return undefined; } },   // 同正式版：失敗寫在清單上，不往外丟
        confirmAction: async () => { spy.confirms++; return true; },
        statusNote,
        button: (text, opts = {}) => realButton(text, opts),
        loadPageSize: () => 20,
        sortRows: rows => rows,
        createSeqGuard: () => { let n = 0; return { next: () => ++n, isCurrent: v => v === n }; },
        SEVERITY_ORDER: [],
        CATEGORY_NAMES: {},
        checkboxList: () => { },
        formatDateTime: v => String(v),
        appUrl: p => p,
        roleText: () => dom.newElement('span'),
        // 群組即時摘要（批次 U）：與本檔的儲存／衝突行為無關，換成不發請求的替身
        createUserGroupSummary: () => ({ refresh() { }, clear() { } })
    });
    const guard = loadGuard(stubs.toast);
    for (const name of Object.keys(guard.api)) {
        if (name in stubs && name !== 'clearModalGuard') stubs[name] = guard.api[name];
    }
    spy.hiddenIds = [];
    const modalClass = class {
        constructor(target) { this.target = target; }
        show() { spy.shows++; if (this.target) guard.fire('show.bs.modal', this.target); }
        hide() { spy.hides++; spy.hiddenIds.push(this.target?.id); if (this.target) guard.fire('hide.bs.modal', this.target); }
    };
    spy.closeByUser = id => guard.fire('hide.bs.modal', el(`#${id}`));
    spy.escapeAsks = id => guard.escape(el(`#${id}`));
    Object.assign(stubs, overrides);
    // 建立抑制的送出與比對用 production 版本，接到同一份 api／確認框替身
    const suppression = loadSuppressionPost(stubs.api, stubs.confirmAction);
    for (const name of Object.keys(suppression)) if (name in stubs && !(name in overrides)) stubs[name] = suppression[name];
    const all = [...Object.keys(stubs), 'document', 'bootstrap'];
    const module = new Function(...all, `${body}\n${tail}`)(
        ...Object.keys(stubs).map(n => stubs[n]), fakeDocument,
        { Modal: modalClass, Collapse: modalClass, Popover: modalClass, Tooltip: modalClass, Tab: modalClass });
    return { ...module, el, spy };
}

const SAVED_URL = '/api/admin/users';
const user = { userId: 5, account: 'DOMAIN\\u1', displayName: '原名', email: 'a@x.com', active: true, groupIds: [1], version: 'v-user-1' };

function loadUsers(extra = {}) {
    return loadPage('users.js', 'return { openModal, reloadAfterConflict };', {
        apiHandlers: { 'GET /api/admin/users': [user], ...extra.apiHandlers },
        checked: extra.checked ?? []
    });
}

const submit = page => page.el('#user-form').listeners.submit[0]({ preventDefault() { } });
const isHidden = node => node.classList.contains('d-none');
/** 按衝突提示裡的「重新載入」。同瀏覽器：停用的按鈕按不動；按鈕收掉了、或視窗關掉（page.closed）時 offsetParent 是 null */
const pressReload = (page, notice) => {
    const box = page.el(notice);
    const btn = box.find(n => n.tagName === 'BUTTON');
    Object.defineProperty(btn, 'offsetParent', { configurable: true, get: () => (!page.closed && box.find(n => n === btn) ? box : null) });
    if (btn.disabled) return undefined;
    btn.focus();   // 同瀏覽器：按下去的按鈕取得焦點
    return btn.listeners.click[0]({ currentTarget: btn });
};
/** 兩個有衝突提示的編輯視窗：怎麼載入、清單端點、清單那一列、開視窗（不給就是新增）、送出、一個欄位與它的伺服器值、提示的容器、視窗 */
const conflictPages = () => [
    { load: apiHandlers => loadUsers({ apiHandlers }), list: 'GET /api/admin/users', save: 'POST /api/admin/users', row: user, open: (p, row) => p.openModal(row),
        send: submit, field: '#user-display-name', value: user.displayName, notice: '#user-conflict', modal: '#user-modal' },
    { load: loadRules, list: 'GET /api/rules', save: 'POST /api/rules', row: ruleFixture(), open: (p, row) => p.openRuleModal(row),
        send: submit2, field: '#rule-description', value: ruleFixture().description, notice: '#rule-conflict', modal: '#rule-modal' }
];
const refuse = () => { throw new ApiErrorStub(409, '衝突'); };
/** 走到「衝突提示出現、按了重新載入、還在讀」；release() 之後伺服器才回 */
const reloadPending = async ({ load, list, save, row, open, send, field, notice }) => {
    let gate = null, release;
    const page = load({ [list]: async () => { await gate; return [row]; }, [save]: refuse });
    await settle();
    open(page, row);
    page.el(field).value = '我剛填的';
    await send(page);
    await settle();
    gate = new Promise(resolve => { release = resolve; });
    const readsBefore = page.spy.calls.length;
    const pending = pressReload(page, notice);
    await settle();
    return { page, release, pending, reads: () => page.spy.calls.slice(readsBefore).filter(c => `GET ${c.url}` === list).length };
};

const siteSuppression = (reason, createdAt) => ({
    targetType: 'Rule', ruleId: 'custom-a', scope: 'Host', host: 'SRV01', isExpired: false, createdAt,
    summary: `${reason}，有效到 2027-03-28（boss 建立）`
});

/** 開規則頁的建立抑制視窗（主機範圍、SRV01）；list()＝伺服器目前的抑制清單 */
async function openSiteSuppression(list, onPost) {
    const url = '/api/rules/custom-a/suppressions';
    const page = loadPage('rules.js', 'return { openSuppressModal };', {
        apiHandlers: { 'GET /api/rules/suppressions': () => list(), [`POST ${url}`]: onPost, 'GET /api/admin/host-groups': [] },
        overrides: { searchableHostSelect: () => ({ element: document.createElement('div'), getValue: () => 'SRV01', reset() { } }) }
    });
    await settle();
    page.el('#suppress-scope').value = 'Host';
    await page.openSuppressModal(ruleFixture());
    page.el('#suppress-reason').value = '維護中';
    return {
        page,
        posts: () => page.spy.calls.filter(c => c.method === 'POST' && c.url === url),
        press: async () => { await page.el('#suppress-form').listeners.submit[0]({ preventDefault() { } }); await settle(); },
        notice: () => { const read = n => (n.textContent || '') + n.children.map(read).join(''); return read(page.el('#suppress-existing')); }
    };
}

const correlationRef = { patternId: 'p1', text: '關聯甲' };
const detailOld = target => ({
    ...target, scope: 'Host', host: 'srv-a', isExpired: false, createdAt: '2026-04-01T08:00:00+08:00',
    summary: '廠商確認，有效到 2027-03-28（王小明 建立）'
});

/** 整支風險日詳情頁；沒帶對建立時間的建立請求一律回 409 */
async function detailPage(old, answer) {
    const asked = [];
    const post = body => {
        if (body.replacesCreatedAt !== old.createdAt) throw new ApiErrorStub(409, '衝突');
        return {};
    };
    window.addEventListener ??= () => { };
    globalThis.IntersectionObserver ??= class { observe() { } };
    const page = loadPage('record-detail.js',
        'return { offerBatchSuppression, suppressCorrelationPattern, suppressVolumeAlert, use: d => { currentDetail = d; canMaintainRules = true; } };', {
            apiHandlers: {
                'GET /api/rules/suppressions': [old],
                'POST /api/suppressions': post,
                'POST /api/rules/r1/suppressions': post
            },
            overrides: {
                // 模組載入當下就會用到的元素工廠
                linkButton: () => dom.newElement('a'),
                reportCard: () => ({ el: dom.newElement('div') }),
                statusesWhere: () => [],
                confirmAction: async options => { asked.push(options); return answer; },
                confirmActionWithReason: async () => '誤報'
            }
        });
    await settle();
    const posts = () => page.spy.calls.filter(c => c.method === 'POST' && c.url.endsWith('/suppressions'));
    return { page, asked, posts, toasts: () => page.spy.toasts.map(t => t.message).join('\n') };
}

async function detailAsk(call, arg, answer) {
    const old = detailOld(call === 'suppressVolumeAlert'
        ? { targetType: 'Volume', volumeKind: 'audit' } : { targetType: 'Correlation', correlationPatternId: 'p1' });
    const { page, asked, posts, toasts } = await detailPage(old, answer);
    page.use({ hostName: 'SRV-A', hostOs: 'Windows', topIssues: [] });
    await page[call](arg);
    await settle();
    assert.equal(asked.length, 1, '沒有用確認框寫出舊筆');
    assert.ok(asked[0].message.includes(old.summary), asked[0].message);
    assert.equal(asked[0].confirmText, '取代');
    assert.equal(asked[0].cancelText, '保留原本的');
    assert.deepEqual(posts().map(c => c.body.replacesCreatedAt), answer === true ? [undefined, old.createdAt] : [undefined]);
    if (answer === true) assert.match(toasts(), /已抑制/);
    else if (answer === false) assert.ok(toasts().includes('沿用原本的抑制') && toasts().includes(old.summary), toasts());
    else assert.equal(toasts(), '', 'Esc 是整個不做');
}

async function detailShortcut(issue, target, label) {
    const old = detailOld(target);
    const { page, asked, posts, toasts } = await detailPage(old, true);
    page.use({ hostName: 'SRV-A', hostOs: 'Windows', topIssues: [{ suppressed: false, ...issue }] });
    await page.offerBatchSuppression([issue.issueKey]);
    await settle();
    assert.equal(asked.length, 1, '只問「要不要一併建立抑制」那一次，不問要不要取代');
    assert.deepEqual(posts().map(c => c.body.replacesCreatedAt), [undefined], '不得取代（會把有期限的變成永久）');
    assert.ok(toasts().includes(`${label}：`) && toasts().includes(old.summary) && toasts().includes('沒有更動'), toasts());
    assert.doesNotMatch(toasts(), /失敗|已建立/);
}

const cases = {
    // 新增撞到別人剛建立的帳號：重新載入會關掉視窗、丟掉已填內容，所以只說明帳號已存在
    async duplicateNewUserKeepsInputWithoutReload() {
        const page = loadUsers({ apiHandlers: { 'POST /api/admin/users': refuse } });
        await settle();
        page.openModal(null);
        page.el('#user-account').value = 'DOMAIN\\u1';
        page.el('#user-display-name').value = '我剛填的';
        await submit(page);
        await settle();
        const box = page.el('#user-conflict');
        assert.ok(box.textContent.includes('已經有這個帳號'), box.textContent);
        assert.ok(!box.find(n => n.tagName === 'BUTTON'), '新增模式不給重新載入');
        assert.equal(page.el('#user-display-name').value, '我剛填的');
        assert.equal(page.spy.hides, 0);
    },

    // 編輯視窗一次送出：只有一個寫入請求，帶版本與所選群組；不再另打 /groups 端點
    async userSaveIsOneRequestWithVersionAndGroups() {
        const page = loadUsers({ checked: [{ value: '2' }, { value: '3' }] });
        await settle();
        page.openModal(user);
        page.el('#user-display-name').value = '新名稱';
        page.el('#user-account').value = 'DOMAIN\\u1';
        await submit(page);
        await settle();

        const writes = page.spy.calls.filter(c => c.method !== 'GET');
        assert.equal(writes.length, 1, `寫入請求數：${JSON.stringify(writes)}`);
        assert.equal(writes[0].url, SAVED_URL);
        assert.equal(writes[0].body.version, 'v-user-1');
        assert.deepEqual(writes[0].body.groupIds, [2, 3]);
        assert.equal(writes[0].body.displayName, '新名稱');
        assert.ok(!page.spy.calls.some(c => c.method !== 'GET' && c.url.endsWith('/groups')), '不得再呼叫群組端點');
        assert.equal(page.spy.hides, 1, '成功要關視窗');
    },

    // 新增使用者沒有舊版本
    async userCreateSendsNullVersion() {
        const page = loadUsers({ checked: [] });
        await settle();
        page.openModal(null);
        page.el('#user-account').value = 'DOMAIN\\new';
        await submit(page);
        await settle();

        const write = page.spy.calls.find(c => c.method === 'POST');
        assert.equal(write.body.version, null);
        assert.deepEqual(write.body.groupIds, []);
    },

    // 409：視窗不關、輸入保留、常駐訊息與重新載入鈕；不跳「已更新」、不重載清單
    async userConflictKeepsInputAndShowsPersistentNotice() {
        const page = loadUsers({
            apiHandlers: { 'POST /api/admin/users': () => { throw new ApiErrorStub(409, '這筆資料剛被其他人修改，請重新載入後再改。'); } }
        });
        await settle();
        page.openModal(user);
        page.el('#user-display-name').value = '我剛填的名稱';
        page.el('#user-account').value = 'DOMAIN\\u1';
        const getsBefore = page.spy.calls.filter(c => c.method === 'GET').length;
        await submit(page);
        await settle();

        const notice = page.el('#user-conflict');
        assert.ok(!isHidden(notice), '要顯示常駐訊息');
        assert.ok(notice.textContent.includes('這筆資料剛被其他人修改，請重新載入後再改'), notice.textContent);
        assert.ok(notice.textContent.includes('重新載入會換成最新內容，剛才填的不會保留。'), notice.textContent);
        assert.ok(notice.find(n => n.tagName === 'BUTTON' && n.textContent.includes('重新載入')), '要有重新載入鈕');
        assert.equal(page.el('#user-display-name').value, '我剛填的名稱', '輸入要保留');
        assert.equal(page.spy.hides, 0, '不得自動關視窗');
        assert.ok(!page.spy.toasts.some(t => t.message.includes('已更新')), '不得顯示成功');
        assert.equal(page.spy.calls.filter(c => c.method === 'GET').length, getsBefore, '不得自動重載');
    },

    // 非 409 的錯誤：照舊 toast，不出現衝突訊息
    async userOtherErrorToastsWithoutConflictNotice() {
        const page = loadUsers({
            apiHandlers: { 'POST /api/admin/users': () => { throw new ApiErrorStub(400, 'Email 不合格'); } }
        });
        await settle();
        page.openModal(user);
        page.el('#user-account').value = 'DOMAIN\\u1';
        await submit(page);
        await settle();

        assert.ok(isHidden(page.el('#user-conflict')));
        assert.ok(page.spy.toasts.some(t => t.message === 'Email 不合格' && t.type === 'danger'));
    },

    // 按「重新載入」才換成伺服器最新值：重打清單、以新版本重開視窗、衝突訊息收起
    async userReloadButtonRefreshesVersionAndClearsNotice() {
        let version = 'v-user-1';
        const page = loadUsers({
            apiHandlers: {
                'GET /api/admin/users': () => [{ ...user, version, displayName: version === 'v-user-1' ? '原名' : '別人改的名稱' }],
                'POST /api/admin/users': () => { throw new ApiErrorStub(409, '衝突'); }
            }
        });
        await settle();
        page.openModal(user);
        page.el('#user-account').value = 'DOMAIN\\u1';
        await submit(page);
        await settle();

        version = 'v-user-2';
        await pressReload(page, '#user-conflict');
        await settle();

        assert.ok(isHidden(page.el('#user-conflict')), '重新載入後收起訊息');
        assert.equal(page.el('#user-display-name').value, '別人改的名稱');
    },

    // 提示都在視窗內文最上方，按的時候多半已經往下捲：不捲過去，按了像是沒有反應
    async resultNoticeIsScrolledIntoView() {
        for (const { load, list, save, row, open, send, notice } of conflictPages()) {
            const page = load({ [list]: [row], [save]: refuse });
            await settle();
            open(page, row);
            await send(page);
            await settle();
            assert.deepEqual(page.spy.scrolledTo, [page.el(notice)], notice);
        }
        const trial = { supported: false, unsupportedReason: '這條規則無法試算。' };
        for (const [press, box] of [['#rule-validate', '#rule-validation'], ['#rule-trial-run', '#rule-trial']]) {
            const page = loadRules({ 'POST /api/rules/trial': trial });
            await settle();
            page.openRuleModal(ruleFixture());
            await page.el(press).listeners.click[0]();
            assert.deepEqual(page.spy.scrolledTo, [page.el(box)], box);
        }
    },

    // 按「重新載入」卻讀不到：不能拿舊資料蓋掉剛填的內容，提示留著才能再按一次
    async failedReloadKeepsInputAndNotice() {
        for (const { load, list, save, row, open, send, field, value, notice } of conflictPages()) {
            let down = false;
            const page = load({ [list]: () => { if (down) throw new ApiErrorStub(500, '讀不到'); return [row]; }, [save]: refuse });
            await settle();
            open(page, row);
            page.el(field).value = '我剛填的';
            await send(page);
            await settle();

            down = true;
            await pressReload(page, notice);
            await settle();
            assert.equal(page.el(field).value, '我剛填的', `${notice} 填的內容要保留`);
            assert.ok(!isHidden(page.el(notice)), `${notice} 提示要留著`);
            assert.equal(page.spy.hides, 0, `${notice} 視窗不關`);
            assert.equal(document.activeElement.textContent, '重新載入', `${notice} 焦點還給按鈕，可以再按一次`);

            down = false;
            await pressReload(page, notice);
            await settle();
            assert.equal(page.el(field).value, value, `${notice} 再按一次讀到了就換成最新值`);
        }
    },

    // 讀得慢時畫面沒有變化，使用者會再按一次：只能讀一次，晚到的第二份會蓋掉剛改的內容
    async reloadReadsOnceWhilePending() {
        for (const p of conflictPages()) {
            const { page, release, pending, reads } = await reloadPending(p);
            assert.equal(document.activeElement, page.el(p.modal), `${p.notice} 讀取途中焦點在視窗，按 Esc 才有反應`);
            const again = pressReload(page, p.notice);
            await settle();
            assert.equal(reads(), 1, `${p.notice} 讀取途中再按不重讀`);
            release();
            await Promise.all([pending, again]);
            assert.equal(page.el(p.field).value, p.value, `${p.notice} 換成最新值`);
            assert.ok(isHidden(page.el(p.notice)), `${p.notice} 提示收起`);
            assert.deepEqual(page.spy.guardCleared, [page.el(p.modal)], `${p.notice} 已經沒有未儲存的輸入，關閉時不再問`);
            assert.equal(document.activeElement, page.el(p.modal), `${p.notice} 按鈕收掉了，焦點留在視窗裡`);
        }
    },

    // 讀取途中關掉視窗、或改開別筆：晚到的結果不再打開視窗，也不蓋掉後來填的內容
    async reloadAnswerIsDroppedOnceNoticeIsGone() {
        for (const p of conflictPages()) {
            const closed = await reloadPending(p);
            const shows = closed.page.spy.shows;
            closed.page.closed = true;
            closed.release();
            await closed.pending;
            assert.equal(closed.page.spy.shows, shows, `${p.notice} 關掉的視窗不再打開`);

            const other = await reloadPending(p);
            p.open(other.page, null);
            other.page.el(p.field).value = '新增的內容';
            other.release();
            await other.pending;
            assert.equal(other.page.el(p.field).value, '新增的內容', `${p.notice} 後來填的內容不被蓋掉`);
        }
    },

    // 規則視窗：編輯既有規則送出時帶版本；新增沒有
    async ruleSaveSendsVersionForEditAndNullForCreate() {
        const rule = ruleFixture();
        const page = loadRules();
        await settle();
        page.openRuleModal(rule);
        await submit2(page);
        await settle();
        assert.equal(page.spy.calls.find(c => c.method === 'POST' && c.url === '/api/rules').body.version, 'v-rule-1');

        const created = loadRules();
        await settle();
        created.openRuleModal(null);
        await submit2(created);
        await settle();
        assert.equal(created.spy.calls.find(c => c.method === 'POST' && c.url === '/api/rules').body.version, null);
    },

    // 規則 409：同使用者視窗的行為（保留輸入、常駐訊息、不關視窗、不顯示成功）
    async ruleConflictKeepsInputAndShowsPersistentNotice() {
        const page = loadRules({ 'POST /api/rules': () => { throw new ApiErrorStub(409, '衝突'); } });
        await settle();
        page.openRuleModal(ruleFixture());
        page.el('#rule-description').value = '我剛改的說明';
        await submit2(page);
        await settle();

        const notice = page.el('#rule-conflict');
        assert.ok(!isHidden(notice), '要顯示常駐訊息');
        assert.ok(notice.textContent.includes('這筆資料剛被其他人修改，請重新載入後再改'), notice.textContent);
        assert.ok(notice.textContent.includes('重新載入會換成最新內容，剛才填的不會保留。'), notice.textContent);
        assert.ok(notice.find(n => n.tagName === 'BUTTON' && n.textContent.includes('重新載入')));
        assert.equal(page.el('#rule-description').value, '我剛改的說明', '輸入要保留');
        assert.equal(page.spy.hides, 0, '不得自動關視窗');
        assert.ok(!page.spy.toasts.some(t => t.message.includes('已更新')), '不得顯示成功');
    },

    // 規則 409 後重新載入找不到該規則（已被刪除）：提示一句再關視窗
    async ruleReloadWhenRuleDeletedToastsAndCloses() {
        let deleted = false;
        const page = loadRules({
            'GET /api/rules': () => (deleted ? [] : [ruleFixture()]),
            'POST /api/rules': () => { throw new ApiErrorStub(409, '衝突'); }
        });
        await settle();
        page.openRuleModal(ruleFixture());
        await submit2(page);
        await settle();

        deleted = true;
        await pressReload(page, '#rule-conflict');
        await settle();

        assert.ok(page.spy.toasts.some(t => t.message === '這條規則已被刪除'), JSON.stringify(page.spy.toasts));
        assert.equal(page.spy.hides, 1, '要關視窗');
        assert.ok(isHidden(page.el('#rule-conflict')));
    },

    // 規則的重新載入鈕：重打清單並以最新版本重開視窗
    async ruleReloadButtonRefreshesAndClearsNotice() {
        let description = '原說明';
        let version = 'v-rule-1';
        const page = loadRules({
            'GET /api/rules': () => [{ ...ruleFixture(), description, version }],
            'POST /api/rules': () => { throw new ApiErrorStub(409, '衝突'); }
        });
        await settle();
        page.openRuleModal(ruleFixture());
        await submit2(page);
        await settle();

        description = '別人改的說明'; version = 'v-rule-2';
        await pressReload(page, '#rule-conflict');
        await settle();

        assert.ok(isHidden(page.el('#rule-conflict')));
        assert.equal(page.el('#rule-description').value, '別人改的說明');
    },

    // ── 存檔途中改開別的視窗 ─────────────────────────────────────
    async permissionConfirmSwitchedLeavesLaterWindowAlone() {
        const gate = deferred();
        const checked = new Map([[1, {}], [2, {}]]);
        const page = loadPage('permission-changes.js', 'return { openConfirm };', {
            apiHandlers: { 'PUT /api/permission-changes/1/confirm': () => gate.promise },
            overrides: { ...PERMISSION_OVERRIDES(), createPageSelection: () => ({ selected: checked, renderBar() { }, clear() { } }) }
        });
        await settle();
        const a = { changeId: 1, hostName: '甲主機', changeType: '新增', target: 'u1' };
        const b = { changeId: 2, hostName: '乙主機', changeType: '移除', target: 'u2' };
        page.openConfirm(a, 'authorized');
        const sending = page.el('#confirm-form').listeners.submit[0]({ preventDefault() { } });
        await settle();
        page.spy.closeByUser('confirm-modal');
        page.openConfirm(b, 'suspicious');
        const hides = page.spy.hides;
        gate.resolve({});
        await sending;
        await settle();

        assert.equal(page.spy.hides, hides, '不得關掉後開的視窗');
        assert.deepEqual([...checked.keys()], [2], '只取消甲的勾選');
        assert.ok(page.spy.toasts.some(t => t.message.includes('甲主機') && t.message.includes('授權')), JSON.stringify(page.spy.toasts));
        assert.equal(page.el('#confirm-submit').textContent, '標記為可疑', '後開視窗的按鈕文字不能被蓋掉');
        // 後開的那一筆還能送出
        page.el('#confirm-note').value = '可疑';
        const later = page.el('#confirm-form').listeners.submit[0]({ preventDefault() { } });
        await later;
        assert.ok(page.spy.calls.some(c => c.url === '/api/permission-changes/2/confirm'), '乙沒有被當成已送出');
    },

    async permissionBatchReopenedKeepsItsOwnSelection() {
        const gate = deferred();
        const checked = new Map([[1, { changeId: 1, hostName: '甲主機' }], [2, { changeId: 2, hostName: '乙主機' }]]);
        let first = true;
        const page = loadPage('permission-changes.js', 'return { openBatchConfirmModal };', {
            apiHandlers: {
                'POST /api/permission-changes/confirm/batch': () => {
                    if (!first) return { updatedCount: 2 };
                    first = false;
                    return gate.promise;
                }
            },
            overrides: { ...PERMISSION_OVERRIDES(), createPageSelection: () => ({ selected: checked, renderBar() { }, sync() { }, clear() { checked.clear(); } }) }
        });
        await settle();
        const submit = () => page.el('#batch-confirm-form').listeners.submit[0]({ preventDefault() { } });
        page.openBatchConfirmModal('authorized');
        const sending = submit();
        await settle();
        page.spy.closeByUser('batch-confirm-modal');
        page.openBatchConfirmModal('authorized');
        gate.resolve({ updatedCount: 2 });
        await sending;
        await settle();
        await submit();

        const sent = page.spy.calls.filter(c => c.url === '/api/permission-changes/confirm/batch').map(c => c.body.changeIds);
        assert.deepEqual(sent, [[1, 2], [1, 2]], '後開的視窗要送出它開啟當下勾選的那幾筆，不是空清單');
    },

    // ── 忙碌按鈕的還原 ───────────────────────────────────────────
    async withBusyRestoresUntouchedContent() {
        const btn = dom.newElement('button');
        btn.replaceChildren('儲存');
        const restore = withBusy(btn, '儲存中');
        assert.equal(btn.textContent, '儲存中');
        restore();
        assert.equal(btn.textContent, '儲存');
        assert.equal(btn.disabled, false);
    },
    async withBusyKeepsContentChangedWhileBusy() {
        const btn = dom.newElement('button');
        btn.replaceChildren('授權');
        const restore = withBusy(btn, '處理中');
        btn.textContent = '標記為可疑';
        restore();
        assert.equal(btn.textContent, '標記為可疑');
        assert.equal(btn.disabled, false);
        assert.equal(btn.dataset.lfBusy, undefined);
    },

    // 送出途中改開另一種批次動作：按鈕上寫的要是按下去會做的事
    async permissionBatchReopenedWithOtherActionKeepsButtonText() {
        const { page, sending, release } = await permissionBatchPending();
        page.spy.closeByUser('batch-confirm-modal');
        page.openBatchConfirmModal('suspicious');
        release({ updatedCount: 2 });
        await sending;
        await settle();
        assert.equal(page.el('#batch-confirm-submit').textContent, '標記為可疑');
    },

    async permissionBatchSkippedAfterCloseIsToastNotModal() {
        const { page, sending, release } = await permissionBatchPending();
        page.spy.closeByUser('batch-confirm-modal');
        const shows = page.spy.shows;
        release({ updatedCount: 1, skipped: [{ hostName: '乙主機', reason: '已由他人確認' }] });
        await sending;
        await settle();
        assert.equal(page.spy.shows, shows, '不得在使用者已經離開後再開略過清單');
        const toast = page.spy.toasts.find(t => t.message.includes('乙主機'));
        assert.ok(toast && toast.message.includes('已由他人確認'), JSON.stringify(page.spy.toasts));
        assert.equal(toast.delay, 0);
    },

    async runNowReopenedWithOtherModeKeepsButtonText() {
        for (const [first, then, expected] of [['None', 'All', '刪除並重新分析'], ['None', 'Unhandled', '刪除並重新分析'], ['Unhandled', 'None', '開始執行']]) {
            const gate = deferred();
            const { page, submit, mode } = await runNowPage({ 'POST /api/admin/schedule/run': () => gate.promise });
            const button = page.el('#run-now-submit');
            mode(first);
            const sending = submit();
            await settle();
            page.spy.closeByUser('run-now-modal');
            mode(then);
            gate.resolve({ started: true, message: 'ok' });
            await sending;
            await settle();
            assert.equal(button.textContent, expected, `${first} → ${then}`);
        }
    },

    async runNowClosedWhileReadingRangeSendsNothing() {
        const gate = deferred();
        const { page, submit, mode } = await runNowPage({ 'GET /api/admin/schedule/run-preview?scope=all': () => gate.promise });
        mode('All');
        const sending = submit();
        await settle();
        assert.equal(page.spy.escapeAsks('run-now-modal'), true, '還沒送出：關閉要照常詢問');
        page.spy.closeByUser('run-now-modal');
        gate.resolve({});
        await sending;
        await settle();
        assert.deepEqual(page.spy.calls.filter(c => c.method === 'POST'), []);
        assert.equal(page.spy.confirms, 0, '不能跳出「確認重新分析」');
        const toast = page.spy.toasts.find(t => t.message.includes('沒有立即執行'));
        assert.ok(toast, JSON.stringify(page.spy.toasts));
        assert.equal(toast.delay, 0);
        assert.equal(page.el('#run-now-submit').disabled, false);
    },

    async userDisableClosedWhileCheckingOrdersSendsNothing() {
        const gate = deferred();
        let asked = 0;
        const page = loadPage('users.js', 'return { openModal };', {
            apiHandlers: { 'GET /api/admin/users': [user], 'GET /api/handlers/5/work-orders/summary': () => gate.promise },
            overrides: { askWorkOrderChoice: async () => { asked++; return 'skip'; } }
        });
        await settle();
        page.openModal(user);
        page.el('#user-account').value = user.account;
        page.el('#user-display-name').value = '原名';
        page.el('#user-active').checked = false;
        const sending = submit(page);
        await settle();
        assert.equal(page.el('#user-save').disabled, true, '查詢期間不能再按一次');
        assert.equal(page.spy.escapeAsks('user-modal'), true, '還沒送出：關閉要照常詢問');
        page.spy.closeByUser('user-modal');
        gate.resolve({ activeWorkOrders: 2, activeMembers: 3 });
        await sending;
        await settle();
        assert.deepEqual(page.spy.calls.filter(c => c.method === 'POST'), []);
        assert.equal(asked, 0, '視窗已經關掉，不再問怎麼處理交辦單');
        const toast = page.spy.toasts.find(t => t.message.includes('沒有停用 原名'));
        assert.ok(toast, JSON.stringify(page.spy.toasts));
        assert.equal(toast.delay, 0);
        assert.equal(page.el('#user-save').disabled, false);
    },

    async userDisableCancelledRestoresButton() {
        const page = loadPage('users.js', 'return { openModal };', {
            apiHandlers: { 'GET /api/admin/users': [user], 'GET /api/handlers/5/work-orders/summary': { activeWorkOrders: 1, activeMembers: 1 } },
            overrides: { askWorkOrderChoice: async () => 'cancel' }
        });
        await settle();
        page.openModal(user);
        page.el('#user-account').value = user.account;
        page.el('#user-active').checked = false;
        await submit(page);
        await settle();
        assert.deepEqual(page.spy.calls.filter(c => c.method === 'POST'), []);
        assert.equal(page.el('#user-save').disabled, false);
        assert.equal(page.spy.escapeAsks('user-modal'), true, '沒有送出：關閉仍要詢問');
    },

    async groupAccessFailureIsOneToastWithReason() {
        const page = loadPage('groups.js', 'return { openModal, matrix: m => { matrix = m; } };', {
            apiHandlers: {
                'POST /api/admin/groups': { groupId: 1, groupName: '甲群組' },
                'PUT /api/admin/access/1': () => { throw new ApiErrorStub(400, '主機群組已刪除。'); }
            },
            queries: { '#group-host-access-checks input:checked': () => [{ value: '10' }] },
            overrides: GROUP_OVERRIDES()
        });
        await settle();
        page.matrix({ userGroups: [], hostGroups: [] });
        page.openModal('user', { groupId: 1, groupName: '甲群組', active: true, role: 'User' });
        await page.el('#group-form').listeners.submit[0]({ preventDefault() { } });
        await settle();
        assert.equal(page.spy.calls.find(c => c.url === '/api/admin/access/1').options?.silent, true, '否則 api.js 會再跳一則');
        assert.equal(page.spy.toasts.length, 1, JSON.stringify(page.spy.toasts));
        assert.ok(page.spy.toasts[0].message.includes('主機群組已刪除'), page.spy.toasts[0].message);
    },

    async groupAccessFailureAfterCloseStays() {
        const gate = deferred();
        const page = loadPage('groups.js', 'return { openModal, matrix: m => { matrix = m; } };', {
            apiHandlers: {
                'POST /api/admin/groups': () => gate.promise,
                'PUT /api/admin/access/1': () => { throw new ApiErrorStub(400, '主機群組已刪除。'); }
            },
            queries: { '#group-host-access-checks input:checked': () => [{ value: '10' }] },
            overrides: GROUP_OVERRIDES()
        });
        await settle();
        page.matrix({ userGroups: [], hostGroups: [] });
        page.openModal('user', { groupId: 1, groupName: '甲群組', active: true, role: 'User' });
        const sending = page.el('#group-form').listeners.submit[0]({ preventDefault() { } });
        await settle();
        page.spy.closeByUser('group-modal');
        gate.resolve({ groupId: 1, groupName: '甲群組' });
        await sending;
        assert.equal(page.spy.toasts.at(-1).delay, 0, JSON.stringify(page.spy.toasts));
    },

    async userConflictAfterCloseShowsPersistentNamedToast() {
        await staleConflict(userCase(), 'close');
    },
    async userConflictAfterSwitchDoesNotDrawOnLaterWindow() {
        await staleConflict(userCase(), 'switch');
    },
    async ruleConflictAfterCloseShowsPersistentNamedToast() {
        await staleConflict(ruleCase(), 'close');
    },
    async ruleConflictAfterSwitchDoesNotDrawOnLaterWindow() {
        await staleConflict(ruleCase(), 'switch');
    },

    // 沒有改開別的視窗：存完照常關閉
    async saveWithoutSwitchStillCloses() {
        for (const c of [userCase(), ruleCase()]) {
            const page = c.load({ [c.save]: {} });
            await settle();
            c.open(page, c.row);
            await c.send(page);
            await settle();
            assert.equal(page.spy.hides, 1, c.save);
        }
    },

    async restoreDefaultDoublePressSendsOnceAndShowsFailure() {
        const gate = deferred();
        const page = loadRules({
            'GET /api/rules/custom-a/restore-preview': { differences: [] },
            'POST /api/rules/custom-a/restore': () => gate.promise
        }, 'return { openRestoreModal };');
        await settle();
        await page.openRestoreModal(ruleFixture());
        const press = () => page.el('#restore-confirm').disabled ? undefined : page.el('#restore-confirm').listeners.click[0]();
        const first = Promise.resolve(press()).catch(() => { });
        const second = Promise.resolve(press()).catch(() => { });
        await settle();
        assert.equal(page.spy.calls.filter(c => c.url.endsWith('/restore')).length, 1, '只送一次');
        gate.reject(new ApiErrorStub(500, '回復失敗'));
        await Promise.all([first, second]);
        await settle();
        assert.ok(page.spy.toasts.some(t => t.message.includes('回復失敗')), JSON.stringify(page.spy.toasts));
        assert.equal(page.spy.hides, 0);
    },

    async suppressDoublePressSendsOnceAndShowsFailure() {
        const gate = deferred();
        const url = 'POST /api/rules/custom-a/suppressions';
        const page = loadRules({ [url]: () => gate.promise, 'GET /api/admin/host-groups': [] }, 'return { openSuppressModal };',
            { searchableHostSelect: () => ({ element: document.createElement('div'), getValue: () => 'SRV01', reset() { } }) });
        await settle();
        await page.openSuppressModal(ruleFixture());
        page.el('#suppress-reason').value = '維護中';
        const save = page.el('#suppress-form button[type="submit"]');
        const press = () => save.disabled ? undefined : page.el('#suppress-form').listeners.submit[0]({ preventDefault() { }, submitter: save });
        const first = Promise.resolve(press()).catch(() => { });
        const second = Promise.resolve(press()).catch(() => { });
        await settle();
        assert.equal(page.spy.calls.filter(c => c.method === 'POST' && c.url.endsWith('/suppressions')).length, 1, '只送一次');
        gate.reject(new ApiErrorStub(500, '抑制失敗'));
        await Promise.all([first, second]);
        await settle();
        assert.ok(page.spy.toasts.some(t => t.message.includes('抑制失敗')), JSON.stringify(page.spy.toasts));
    },

    // ── 同一個範圍已經有抑制：視窗寫出舊筆、按「取代」才取代 ────────────────
    async suppressAddedByAnotherIsShownAndReplacedOnSecondPress() {
        const theirs = siteSuppression('別人剛建的', '2026-05-01T10:00:00.1234567+08:00');
        let list = [];
        const { page, posts, press, notice } = await openSiteSuppression(() => list, body => {
            if (body.replacesCreatedAt !== theirs.createdAt) { list = [theirs]; throw new ApiErrorStub(409, '衝突'); }
            return {};
        });
        assert.equal(page.el('#suppress-submit').textContent, '建立抑制');
        await press();
        assert.equal(posts().length, 1);
        assert.equal(posts()[0].body.replacesCreatedAt, undefined);
        assert.ok(notice().includes(theirs.summary), notice());
        assert.equal(page.el('#suppress-submit').textContent, '取代');
        assert.deepEqual(page.spy.toasts, [], '視窗已經寫出舊筆，不另外跳通知');
        assert.equal(page.spy.hides, 0);
        await press();
        assert.equal(posts().at(-1).body.replacesCreatedAt, theirs.createdAt);
        assert.equal(page.spy.hides, 1);
    },

    async suppressReplacedByAnotherIsShownAgainBeforeReplacing() {
        const seen = siteSuppression('原本看到的', '2026-04-01T08:00:00+08:00');
        const newer = siteSuppression('別人換上的', '2026-05-01T10:00:00+08:00');
        let list = [seen];
        const { page, posts, press, notice } = await openSiteSuppression(() => list, body => {
            if (body.replacesCreatedAt !== newer.createdAt) { list = [newer]; throw new ApiErrorStub(409, '衝突'); }
            return {};
        });
        assert.ok(notice().includes(seen.summary), notice());
        assert.equal(page.el('#suppress-submit').textContent, '取代');
        await press();
        assert.equal(posts()[0].body.replacesCreatedAt, seen.createdAt);
        assert.ok(notice().includes(newer.summary), notice());
        assert.equal(page.el('#suppress-submit').textContent, '取代');
        assert.equal(page.spy.hides, 0);
        await press();
        assert.equal(posts().at(-1).body.replacesCreatedAt, newer.createdAt);
        assert.equal(page.spy.hides, 1);
    },

    async suppressConflictOldGoneIsSentAgainAsNew() {
        const seen = siteSuppression('原本看到的', '2026-04-01T08:00:00+08:00');
        let list = [seen];
        const { page, posts, press } = await openSiteSuppression(() => list, body => {
            if (body.replacesCreatedAt) { list = []; throw new ApiErrorStub(409, '衝突'); }
            return {};
        });
        await press();
        assert.equal(posts().length, 2, '找不到舊筆代表它剛被解除，要當新增再送');
        assert.equal(posts()[1].body.replacesCreatedAt, undefined);
        assert.equal(page.spy.hides, 1);
        assert.ok(page.spy.toasts.some(t => t.type === 'success'), JSON.stringify(page.spy.toasts));
    },

    async suppressConflictWithUnreadableListShowsConflict() {
        let fail = false;
        const { page, posts, press } = await openSiteSuppression(
            () => { if (fail) throw new ApiErrorStub(500, '讀取失敗'); return []; },
            () => { fail = true; throw new ApiErrorStub(409, '這個範圍已經有一筆抑制'); });
        await press();
        assert.equal(posts().length, 1);
        assert.deepEqual(page.spy.toasts.map(t => [t.message, t.type]), [['這個範圍已經有一筆抑制', 'danger']]);
        assert.equal(page.spy.hides, 0);
    },

    async suppressSecondConflictWithoutOldShowsConflict() {
        const { page, posts, press } = await openSiteSuppression(() => [],
            () => { throw new ApiErrorStub(409, '這個範圍已經有一筆抑制'); });
        await press();
        assert.equal(posts().length, 2);
        assert.deepEqual(page.spy.toasts.map(t => [t.message, t.type]), [['這個範圍已經有一筆抑制', 'danger']]);
        assert.equal(page.spy.hides, 0);
    },

    async suppressSwitchedRuleWhileSendingKeepsButtonMatchingWindow() {
        const gate = deferred();
        const theirs = { ...siteSuppression('乙的舊筆', '2026-05-01T10:00:00+08:00'), ruleId: 'custom-b' };
        const { page, notice } = await openSiteSuppression(() => [theirs], () => gate.promise);
        const sending = page.el('#suppress-form').listeners.submit[0]({ preventDefault() { } });
        await settle();
        page.spy.closeByUser('suppress-modal');
        await page.openSuppressModal({ ...ruleFixture(), id: 'custom-b' });
        assert.equal(page.el('#suppress-submit').textContent, '取代');
        gate.reject(new ApiErrorStub(500, '抑制失敗'));
        await sending;
        await settle();
        assert.ok(notice().includes(theirs.summary), notice());
        assert.equal(page.el('#suppress-submit').textContent, '取代', '按鈕要和視窗寫的舊筆對得上');
    },

    // 主機清單比抑制清單晚到時，上一次選的主機不能拿來比對
    async suppressReopenBeforeHostListArrivesForgetsLastHost() {
        const source = /^export (function searchableHostSelect\([\s\S]*?^\})/m.exec(uiSource)[1];
        const arrivals = [];
        const createHostSearcher = ({ onResult }) => ({ run: () => arrivals.push(onResult), search() { }, setPlatform() { } });
        const real = new Function('createHostSearcher', `${source}\nreturn searchableHostSelect;`)(createHostSearcher);
        let widget = null;
        const old = siteSuppression('舊的', '2026-04-01T08:00:00+08:00');
        const page = loadRules({ 'GET /api/rules/suppressions': [old], 'GET /api/admin/host-groups': [] },
            'return { openSuppressModal };', { searchableHostSelect: options => (widget = real(options)) });
        await settle();
        await page.openSuppressModal(ruleFixture());
        arrivals.shift()({ items: [{ hostName: 'SRV01' }], total: 1 });
        widget.select.value = 'SRV01';
        widget.select.listeners.change[0]();
        assert.equal(page.el('#suppress-submit').textContent, '取代');
        page.spy.closeByUser('suppress-modal');
        await page.openSuppressModal(ruleFixture());
        assert.equal(widget.getValue(), '');
        assert.equal(page.el('#suppress-submit').textContent, '建立抑制');
    },

    // ── 詳情頁：關聯模式與總量抑制先問、「已知雜訊」捷徑不取代 ──────────────
    async detailCorrelationReplaceResendsWithCreatedAt() {
        await detailAsk('suppressCorrelationPattern', correlationRef, true);
    },
    async detailCorrelationKeepLeavesOldOne() {
        await detailAsk('suppressCorrelationPattern', correlationRef, false);
    },
    async detailCorrelationEscDoesNothing() {
        await detailAsk('suppressCorrelationPattern', correlationRef, null);
    },
    async detailVolumeReplaceResendsWithCreatedAt() {
        await detailAsk('suppressVolumeAlert', 'audit', true);
    },
    async detailVolumeKeepLeavesOldOne() {
        await detailAsk('suppressVolumeAlert', 'audit', false);
    },
    async detailVolumeEscDoesNothing() {
        await detailAsk('suppressVolumeAlert', 'audit', null);
    },

    async detailKnownNoiseRuleShortcutKeepsDatedSuppression() {
        await detailShortcut({ issueKey: 'k1', ruleId: 'r1', sourceEventLabel: 'disk 7' },
            { targetType: 'Rule', ruleId: 'r1' }, 'r1');
    },
    async detailKnownNoiseSignatureShortcutKeepsDatedSuppression() {
        await detailShortcut({ issueKey: 'k2', sourceEventLabel: 'app 9' },
            { targetType: 'Signature', signatureKey: 'k2' }, 'app 9');
    },

    // 群組存檔途中改開另一個群組：授權差異不能拿後開視窗的勾選去算
    async groupSaveAfterSwitchDoesNotWriteLaterGroupsAccess() {
        const gate = deferred();
        let boxes = [{ value: '10' }];
        const page = loadPage('groups.js', 'return { openModal, matrix: m => { matrix = m; } };', {
            apiHandlers: { 'POST /api/admin/groups': () => gate.promise },
            queries: { '#group-host-access-checks input:checked': () => boxes },
            overrides: GROUP_OVERRIDES()
        });
        await settle();
        page.matrix({ userGroups: [{ userGroupId: 1, grantedHostGroupIds: [10] }, { userGroupId: 2, grantedHostGroupIds: [20] }], hostGroups: [] });
        page.openModal('user', { groupId: 1, groupName: '甲群組', active: true, role: 'User' });
        const sending = page.el('#group-form').listeners.submit[0]({ preventDefault() { } });
        await settle();
        page.spy.closeByUser('group-modal');
        page.openModal('user', { groupId: 2, groupName: '乙群組', active: true, role: 'User' });
        boxes = [{ value: '20' }, { value: '30' }];   // 使用者在乙多勾了一個
        gate.resolve({ groupId: 1, groupName: '甲群組' });
        await sending;
        await settle();
        const access = page.spy.calls.filter(c => c.url.startsWith('/api/admin/access/'));
        assert.deepEqual(access.map(c => c.body), [], '甲沒改授權就不該送；送出的內容：' + JSON.stringify(access));
    },

    // 規則儲存前先鎖鈕再跳確認：取消後焦點回到「儲存」
    async ruleTrendConfirmCancelReturnsFocusToSave() {
        let asked = 0;
        const page = loadRules({ 'POST /api/rules/disk-trend-preview': {} },
            'diskTrendThresholdError = () => null; valueTrendThresholdError = () => null; return { openRuleModal };', {
                readNumberField: () => 10,
                dateText: () => 'd',
                formatDateTime: () => 't',
                confirmAction: async () => { asked++; document.body.focus(); return false; }
            });
        await settle();
        const save = page.el('#rule-save');
        const focus = save.focus.bind(save);
        save.focus = () => { if (!save.disabled) focus(); };   // 停用的按鈕不能取得焦點
        page.openRuleModal({ ...ruleFixture(), platform: 'prtg', prtgRuleCode: 'disk_free_trend' });
        page.el('#rule-prtg-code').value = 'disk_free_trend';
        page.el('#rule-enabled').checked = true;
        await page.el('#rule-disk-preview-run').listeners.click[0]();
        save.focus();
        await submit2(page);
        await settle();
        assert.deepEqual(page.spy.toasts, [], '要走到確認框，不是被前置檢查擋掉');
        assert.equal(page.spy.confirms + asked, 1, '要跳過確認框');
        assert.equal(page.spy.calls.filter(c => c.url === '/api/rules' && c.method === 'POST').length, 0, '取消就不送');
        assert.equal(document.activeElement, save, '焦點要回到「儲存」');
    },
    // ── A1-9：回應之後（或確認之後）才用到的東西，認的是原本那一次開啟 ──────────
    async userDisableThenSwitchRemindsAboutFirstUser() {
        const gate = deferred();
        const later = { ...user, userId: 6, account: 'DOMAIN\\u2', displayName: '乙', active: false };
        const location = { href: '' };
        const page = loadPage('users.js', 'return { openModal };', {
            apiHandlers: {
                'GET /api/admin/users': [user, later],
                'GET /api/handlers/5/work-orders/summary': { activeWorkOrders: 2, activeMembers: 3 },
                'POST /api/admin/users': () => gate.promise
            },
            overrides: { askWorkOrderChoice: async () => 'reassign', location }
        });
        await settle();
        page.openModal(user);
        page.el('#user-account').value = user.account;
        page.el('#user-active').checked = false;
        const sending = submit(page);
        await settle();
        assert.ok(page.spy.calls.some(c => c.method === 'POST'), '甲要已經送出');
        page.spy.closeByUser('user-modal');
        page.openModal(later);
        gate.resolve({ ...user, active: false, activeWorkOrders: 2 });
        await sending;
        await settle();
        assert.equal(location.href, '', '後開的視窗還在填，不能換頁');
        assert.ok(page.spy.toasts.some(x => JSON.stringify(x).includes('張進行中')), '要提醒甲名下還有進行中的單：' + JSON.stringify(page.spy.toasts));
    },

    async suppressSwitchedDuringScopePreviewSendsNothing() {
        const gate = deferred();
        const page = loadRules({
            'GET /api/admin/host-groups': [{ groupId: 3, groupName: 'G', active: true }],
            'GET /api/rules/custom-a/suppression-preview?scope=Group&hostGroupId=3': () => gate.promise
        }, 'return { openSuppressModal };',
        { searchableHostSelect: () => ({ element: document.createElement('div'), getValue: () => '', reset() { } }) });
        await settle();
        const fill = (reason, days) => {
            page.el('#suppress-scope').value = 'Group';
            page.el('#suppress-group').value = '3';
            page.el('#suppress-reason').value = reason;
            page.el('#suppress-days').value = days;
        };
        await page.openSuppressModal(ruleFixture());
        fill('甲的原因', '7');
        const sending = page.el('#suppress-form').listeners.submit[0]({ preventDefault() { } });
        await settle();
        page.spy.closeByUser('suppress-modal');
        await page.openSuppressModal({ ...ruleFixture(), id: 'custom-b' });
        fill('乙的原因', '90');
        gate.resolve({ affectedHostCount: 2, windowDays: 30, recentHitCount: 1 });
        await sending;
        await settle();
        const posts = page.spy.calls.filter(c => c.method === 'POST' && c.url.endsWith('/suppressions'));
        assert.deepEqual(posts.map(c => c.url), [], '視窗已經換成別條規則，什麼都不該送出');
        assert.equal(page.spy.confirms, 0, '不能在後開的視窗上跳出前一條的確認框');
        assert.ok(page.spy.toasts.some(x => JSON.stringify(x).includes('custom-a')), '要說出哪一條沒有建立：' + JSON.stringify(page.spy.toasts));
    },

    async restorePreviewLateDoesNotDrawOnLaterWindow() {
        const gate = deferred();
        const diff = text => ({ differences: [{ field: '說明', current: text, seed: text }] });
        const page = loadRules({
            'GET /api/rules/custom-a/restore-preview': () => gate.promise,
            'GET /api/rules/custom-b/restore-preview': diff('乙的差異')
        }, 'return { openRestoreModal };', {
            renderTable: (container, { rows }) => {
                const row = document.createElement('div');
                row.textContent = rows.map(r => r.current).join();
                container.replaceChildren(row);
            }
        });
        await settle();
        const first = page.openRestoreModal(ruleFixture());
        await settle();
        page.spy.closeByUser('restore-modal');
        await page.openRestoreModal({ ...ruleFixture(), id: 'custom-b' });
        assert.ok(page.el('#restore-body').textContent.includes('乙的差異'), '乙的差異要先畫出來');
        gate.resolve(diff('甲的差異'));
        await first;
        await settle();
        const shown = page.el('#restore-body').textContent;
        assert.ok(!shown.includes('甲的差異') && shown.includes('乙的差異'), `乙的視窗被畫成：「${shown}」`);
    },

    async batchOwnersToastNamesWhatWasSaved() {
        const page = loadPage('hosts.js', 'lastResult = { total: 0 };', { apiHandlers: { 'PUT /api/admin/hosts/owners/batch': { updatedCount: 12, hosts: [] } },
            queries: { '#batch-owners-checks input:checked': () => [{ value: '2' }], 'input[name="batch-owners-mode"]:checked': () => [] },
            overrides: { createPageSelection: () => ({ selected: new Map(), clear() { }, sync() { }, renderBar() { } }) } });
        page.el('input[name="batch-owners-mode"]:checked').value = 'add';
        await settle();
        await page.el('#batch-owners-form').listeners.submit[0]({ preventDefault() { } });
        await settle();
        assert.deepEqual(page.spy.toasts.map(t => t.message), ['已更新 12 台主機的負責人']);
    },

    async runNowFailureNamesTheAction() {
        const page = loadPage('runs.js', '', { apiHandlers: { 'POST /api/admin/schedule/run': () => { throw new ApiErrorStub(409, '已有執行進行中。'); } } });
        await settle();
        page.spy.toasts.length = 0;
        await page.el('#run-now-form').listeners.submit[0]({ preventDefault() { } });
        await settle();
        assert.deepEqual(page.spy.toasts.map(t => t.message), ['立即執行沒有成功：已有執行進行中。']);
    },

    // 先驗證、試算影響、測試連線：不等結果就改開另一筆，前一筆的結果不能寫進去
    async lateCheckResultsLeaveReopenedWindowAlone() {
        const checks = [
            ['rules.js', 'POST /api/rules/validate', '#rule-validate', '#rule-validation', { isValid: false, errors: ['甲的錯誤'], warnings: [] }],
            ['rules.js', 'POST /api/rules/trial', '#rule-trial-run', '#rule-trial', { supported: false, unsupportedReason: '甲的結果' }],
            ['netiq.js', 'POST /api/admin/sentinels/test-connection', '#sentinel-test-connection', '#sentinel-test-result', { success: false, message: '甲的結果' }]
        ];
        globalThis.location = { ...globalThis.location, hash: '', search: '' };
        window.addEventListener ??= () => { };
        for (const [file, url, press, box, result] of checks) {
            for (const switched of [true, false]) {
                const gate = deferred();
                const page = file === 'rules.js'
                    ? loadRules({ [url]: () => gate.promise })
                    : loadPage(file, '', { apiHandlers: { [url]: () => gate.promise } });
                await settle();
                if (file === 'rules.js') page.openRuleModal(ruleFixture());
                else for (const id of ['base-url', 'username', 'password']) page.el(`#sentinel-${id}`).value = 'x';
                const pressed = page.el(press).listeners.click[0]();
                await settle();
                const modal = file === 'rules.js' ? 'rule-modal' : 'sentinel-modal';
                assert.equal(page.spy.escapeAsks(modal), true, `${press} 還沒送出：關閉要照常詢問`);
                if (switched) page.spy.closeByUser(modal);
                page.spy.toasts.length = 0;
                gate.resolve(result);
                await pressed;
                assert.equal(page.el(box).textContent.includes('甲的'), !switched, `${press} ${switched ? '寫進後開的視窗' : '沒有寫出結果'}`);
                assert.deepEqual(page.spy.toasts, []);
            }
        }
    },

    async runNowSegmentMissingStopsBeforeConfirm() {
        for (const mode of ['None', 'All']) {
            const run = await runNowPage({});
            run.mode(mode);
            run.page.el('input[name="run-now-scope"]:checked').value = 'segment';
            run.page.el('#run-now-segment').value = ' ';
            await run.submit();
            assert.equal(run.page.spy.confirms, 0, '沒填網段不該先問要不要刪除');
            assert.ok(!run.page.spy.calls.some(c => c.method === 'POST'));
            assert.equal(run.page.el('#run-now-segment').focused, true);
            assert.ok(run.page.el('#run-now-preview').textContent.includes('請輸入要執行的網段'));
        }
    },

    async bulkHostsLateResultLeavesReopenedWindowAlone() {
        const gate = deferred();
        const page = loadPage('hosts.js', '', { apiHandlers: { 'POST /api/admin/netiq/hosts/bulk': () => gate.promise } });
        await settle();
        const reopen = () => page.el('#btn-bulk-hosts').listeners.click[0]();
        reopen();
        page.el('#bulk-lines').value = '10.0.0.1 甲';
        const sending = page.el('#bulk-form').listeners.submit[0]({ preventDefault() { } });
        await settle();
        page.spy.closeByUser('bulk-modal');
        reopen();
        page.el('#bulk-lines').value = '10.0.0.2 乙';
        gate.resolve({ addedCount: 1, updatedCount: 0, skipped: [], reactivated: [] });
        await sending;
        await settle();
        assert.ok(page.spy.toasts.some(t => t.message.includes('已新增 1 台')), JSON.stringify(page.spy.toasts));
        assert.equal(page.el('#bulk-result').textContent, '', '前一次的結果不能寫進後開的視窗');
        assert.ok(!page.spy.guardCleared.includes(page.el('#bulk-modal')), '不能清掉後開視窗「改過沒存」的記錄');
    },

    async membersRemoveLateLeavesLaterGroupAlone() {
        const gate = deferred();
        const members = (hostId, hostName) => ({ items: [{ hostId, hostName, ipAddress: null, otherGroupCount: 1 }], page: 1, pageSize: 50, total: 1 });
        const lists = { 1: members(11, 'HOST-A'), 2: members(22, 'HOST-B') };
        const gets = [];
        const page = loadPage('groups.js', 'return { openMembersModal };', {
            overrides: {
                ...GROUP_OVERRIDES(),
                bindTabs: () => ({ show() { } }),
                api: {
                    get: async url => {
                        const id = /host-groups\/(\d+)\/members\?/.exec(url)?.[1];
                        if (!id) return [];
                        gets.push(id);
                        return lists[id];
                    },
                    post: () => gate.promise
                }
            }
        });
        await settle();
        const tickFirst = () => {
            const box = page.el('#current-members-list').find(n => n.tagName === 'INPUT');
            box.checked = true;
            box.listeners.change[0]();
        };
        page.openMembersModal({ groupId: 1, groupName: '甲群組' });
        await settle();
        tickFirst();
        const sending = page.el('#current-members-remove').listeners.click[0]();
        await settle();
        page.spy.closeByUser('members-modal');
        page.openMembersModal({ groupId: 2, groupName: '乙群組' });
        await settle();
        tickFirst();
        const readsBefore = gets.length;
        gate.resolve({});
        await sending;
        await settle();
        assert.ok(page.spy.toasts.some(t => t.message.includes('移出 1 台')), JSON.stringify(page.spy.toasts));
        assert.ok(!gets.slice(readsBefore).includes('1'), '不能重載成前一個群組的成員');
        assert.ok(page.el('#current-members-list').textContent.includes('HOST-B'), '清單要還是乙的');
        assert.ok(!page.spy.guardCleared.includes(page.el('#members-modal')), '不能清掉後開視窗「改過沒存」的記錄');
        // 勾選存在頁面記憶體，畫面上看不出來：再按一次「移出」，有跳確認框才代表乙的勾選還在
        page.el('#current-members-remove').disabled = false;
        const before = page.spy.confirms;
        page.el('#current-members-remove').listeners.click[0]();
        await settle();
        assert.equal(page.spy.confirms, before + 1, '乙的勾選被清掉了（再按「移出」沒有任何反應）');
    }
};


function deferred() {
    let resolve, reject;
    const promise = new Promise((a, b) => { resolve = a; reject = b; });
    return { promise, resolve, reject };
}
async function permissionBatchPending() {
    const gate = deferred();
    const checked = new Map([[1, { changeId: 1, hostName: '甲主機' }], [2, { changeId: 2, hostName: '乙主機' }]]);
    const page = loadPage('permission-changes.js', 'return { openBatchConfirmModal };', {
        apiHandlers: { 'POST /api/permission-changes/confirm/batch': () => gate.promise },
        overrides: { ...PERMISSION_OVERRIDES(), createPageSelection: () => ({ selected: checked, renderBar() { }, sync() { }, clear() { checked.clear(); } }) }
    });
    await settle();
    page.openBatchConfirmModal('authorized');
    const sending = page.el('#batch-confirm-form').listeners.submit[0]({ preventDefault() { } });
    await settle();
    return { page, sending, release: gate.resolve };
}

/** 整支排程頁的立即執行視窗；mode() 切「重新分析」模式（送出鈕的字跟著換） */
async function runNowPage(apiHandlers) {
    const page = loadPage('runs.js', 'return { updateRerunModeUI };', { apiHandlers });
    await settle();
    page.el('input[name="run-now-scope"]:checked').value = 'all';
    page.spy.toasts.length = 0;
    return {
        page,
        submit: () => page.el('#run-now-form').listeners.submit[0]({ preventDefault() { } }),
        mode: value => { page.el('#run-now-rerun-mode').value = value; page.updateRerunModeUI(); }
    };
}

const PERMISSION_OVERRIDES = () => ({
    createPageSelection: () => ({ selected: new Map(), renderBar() { }, clear() { } }),
    createSeqGuard: () => ({ next: () => 1, isCurrent: () => true }),
    loadPageSize: () => 20
});
const GROUP_OVERRIDES = () => ({ formatNumber: String, reveal() { } });
const userCase = () => ({ load: h => loadUsers({ apiHandlers: h }), save: 'POST /api/admin/users', row: user,
    other: { ...user, userId: 6, account: 'DOMAIN\\u2' }, name: '原名', notice: '#user-conflict', modal: 'user-modal',
    open: (p, r) => p.openModal(r), send: p => submit(p) });
const ruleCase = () => ({ load: h => loadRules(h), save: 'POST /api/rules', row: ruleFixture(),
    other: { ...ruleFixture(), id: 'custom-b' }, name: 'custom-a', notice: '#rule-conflict', modal: 'rule-modal',
    open: (p, r) => p.openRuleModal(r), send: p => submit2(p) });

async function staleConflict(c, how) {
    const gate = deferred();
    const page = c.load({ [c.save]: () => gate.promise });
    await settle();
    c.open(page, c.row);
    const sending = c.send(page);
    await settle();
    page.spy.closeByUser(c.modal);
    if (how === 'switch') c.open(page, c.other);
    gate.reject(new ApiErrorStub(409, '這筆資料剛被其他人修改。'));
    await sending;
    await settle();
    const toast = page.spy.toasts.find(t => t.message.includes(c.name) && t.message.includes('沒有存成功'));
    assert.ok(toast, '要有寫出是哪一筆的通知：' + JSON.stringify(page.spy.toasts));
    assert.equal(toast.delay, 0, '通知不能自己消失');
    assert.ok(!page.el(c.notice).textContent.includes('重新載入'), '衝突訊息不能畫到視窗裡：' + page.el(c.notice).textContent);
}

function ruleFixture() {
    return {
        id: 'custom-a', version: 'v-rule-1', origin: 'custom', enabled: true, platform: 'windows',
        sourcePattern: 'MyApp', eventIds: [9001], matchAllEventIds: false, programPattern: '', eventNamePattern: '',
        messagePatterns: [], category: 'Service', severity: 'Medium', elevatesDayRisk: false, description: '原說明',
        countThreshold: 3, plainExplanation: '白話', impact: '影響', likelyCauses: [], nextSteps: []
    };
}

function loadRules(apiHandlers = {}, tail = 'return { openRuleModal };', overrides = {}) {
    return loadPage('rules.js', tail, {
        overrides,
        apiHandlers: { 'GET /api/rules': [ruleFixture()], 'POST /api/rules/validate': { isValid: true, errors: [], warnings: [] }, ...apiHandlers }
    });
}

const submit2 = page => page.el('#rule-form').listeners.submit[0]({ preventDefault() { } });

const name = process.argv[2];
if (!name) {
    Object.keys(cases).forEach(key => console.log(key));
    process.exit(0);
}
if (!cases[name]) { console.error(`未知案例：${name}`); process.exit(2); }
await cases[name]();
console.log(`PASS ${name}`);
