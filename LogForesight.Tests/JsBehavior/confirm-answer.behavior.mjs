/**
 * confirmAction 的三種結果（確定／取消鈕／直接關掉），與兩處「取消」本身也會做事的呼叫端：
 * 多筆新增使用者、調回未處理的第二問。另含靜音視窗自己查目前是否已在靜音中。
 */
import assert from 'node:assert/strict';
import { installDom } from './mini-dom.mjs';
import { loadElements, loadButton, motion } from './load-elements.mjs';
import { read, extract, all, textOf } from './load-reply-modal.mjs';

const settle = async () => { for (let i = 0; i < 5; i++) await new Promise(r => setImmediate(r)); };

/** 執行 production 的 confirmAction；回傳結果與使用者可做的三種動作 */
function openConfirm(options = {}) {
    const dom = installDom();
    const nodes = {
        '[data-lf-confirm]': dom.newElement('button'), '[data-lf-cancel]': dom.newElement('button'),
        '.modal-title': dom.newElement('h5'), '.modal-body p': dom.newElement('p')
    };
    const root = dom.newElement('div');
    root.querySelector = selector => nodes[selector];
    document.createElement = () => root;
    let modal;
    const bootstrap = {
        Modal: class {
            constructor() { modal = this; }
            show() { }
            // 與瀏覽器相同：hidden 在過渡結束後才發出，晚於同一次點擊的其他監聽
            hide() { setImmediate(() => root.dispatch('hidden.bs.modal')); }
        }
    };
    const confirmAction = new Function('document', 'bootstrap',
        `${extract(read('core', 'ui.js'), 'export function confirmAction(')}\nreturn confirmAction;`)(document, bootstrap);
    const result = confirmAction({ message: 'm', ...options });
    return {
        result, nodes,
        ok: () => nodes['[data-lf-confirm]'].click(),
        // Bootstrap 的 data-bs-dismiss 掛在 document 捕獲階段，比按鈕自己的監聽早
        cancel: () => { modal.hide(); nodes['[data-lf-cancel]'].click(); },
        dismiss: () => modal.hide()   // Esc、右上角 X、點背景
    };
}

async function batch(answer) {
    const env = { posts: [], hidden: 0, options: null };
    const stubs = {
        parseBatchAccounts: () => ['amy', 'new1'],
        document: { getElementById: () => ({ value: '' }) },
        users: [{ account: 'Amy' }],
        toast: () => { },
        confirmAction: async options => { env.options = options; return answer; },
        withBusy: () => () => { },
        modalElement: {}, holdOpening: () => Object.assign(() => true, { done() { } }), reportSaveFailure: () => { },
        api: { post: async (url, body) => { env.posts.push(body); return { created: ['new1'], overwritten: [], skipped: [], invalidCount: 0 }; } },
        modal: { hide: () => env.hidden++ },
        guardLoad: async () => { }, listContainer: {}, load: () => { }
    };
    const submit = new Function(...Object.keys(stubs), `${extract(read('pages', 'users.js'), 'async function submitBatch(')}\nreturn submitBatch;`)(...Object.values(stubs));
    await submit([1], true, {});
    return env;
}

async function reopenNoise(second) {
    const dom = installDom();
    const button = loadButton(dom);
    const env = { asked: [], saved: [] };
    const answers = [true, second];
    const source = read('pages', 'record-detail.js');
    const stubs = {
        document,
        severityNeutralBadge: () => dom.newElement('span'),
        confirmAction: async options => { env.asked.push(options); return answers.shift(); },
        setIssueStatus: async (issue, status, wrap, extra) => env.saved.push({ status, ...extra }),
        button
    };
    const control = new Function(...Object.keys(stubs),
        `${extract(source, 'function autoNoiseControl(')}\n${extract(source, 'function smallActionButton(')}\nreturn autoNoiseControl;`)(...Object.values(stubs));
    const wrap = control({ sourceEventLabel: 'x' });
    all(wrap).find(n => n.tagName === 'BUTTON').click();
    await settle();
    return env;
}

const RULES = [{ sourceName: 'Disk', eventId: 7, currentMute: { to: '2026-02-01T00:00:00', reason: '汰換中', byAccount: 'amy' } }];

async function muteModal(args, { rules = () => RULES } = {}) {
    const dom = installDom();
    const { statusNote } = loadElements(dom);
    const env = { gets: [], shown: [] };
    const source = read('pages', 'issue-mute-modal.js');
    const code = ['function muteEndDate(', 'function muteRangeText(', 'function dateOnly(', 'async function loadActiveOrders(', 'async function loadCurrentMute(', 'async function buildIssueMuteModal(']
        .map(d => extract(source, d)).join('\n');
    const stubs = {
        document,
        api: { get: async url => { env.gets.push(url); if (url === '/api/admin/issue-owners') return rules(); return { total: 0, items: [] }; } },
        getCurrentUser: async () => ({}), hasCapability: () => true, getDisplaySettings: async () => ({}),
        button: loadButton(dom), statusNote, showDetailModal: modal => env.shown.push(modal), toast: () => { }, withBusy: () => () => { },
        formatDateTime: v => String(v), toLocalDateString: () => '2026-01-01', mailNotifyText: () => '', reveal: motion.reveal,
        DURATION_OPTIONS: [{ label: '1 天', days: 1 }, { label: '1 週', days: 7 }], MIN_DAYS: 1, MAX_DAYS: 365, DEFAULT_CUSTOM_DAYS: 30,
        MUTE_UNKNOWN_TEXT: UNKNOWN
    };
    const build = new Function(...Object.keys(stubs), `${code}\nreturn buildIssueMuteModal;`)(...Object.values(stubs));
    await build({ source: 'disk', eventId: 7, issueLabel: 'L', ...args });
    const modal = env.shown[0];
    env.title = modal.title;
    env.text = all(modal.body).map(n => n._text).filter(Boolean).join('\n');
    env.lookups = env.gets.filter(u => u === '/api/admin/issue-owners').length;
    return env;
}

const UNKNOWN = '無法確認目前是否已靜音；若已靜音，送出後會以這次的期間取代。';

const cases = {
    async confirmActionReportsThreeAnswers() {
        for (const [how, want] of [['ok', true], ['cancel', false], ['dismiss', null]]) {
            const dialog = openConfirm();
            dialog[how]();
            assert.equal(await dialog.result, want, how);
        }
    },
    async batchUsersHonoursThreeAnswers() {
        const overwrite = await batch(true);
        assert.equal(overwrite.posts[0].overwriteExisting, true);
        const others = await batch(false);
        assert.equal(others.posts[0].overwriteExisting, false);
        assert.equal(others.options.cancelText, '只新增其餘');
        assert.ok(!others.options.message.includes('點「取消」'), others.options.message);
        const closed = await batch(null);
        assert.equal(closed.posts.length, 0, '直接關掉什麼都不送');
        assert.equal(closed.hidden, 0, '視窗與輸入保留');
    },
    async reopenNoiseHonoursThreeAnswers() {
        assert.deepEqual((await reopenNoise(true)).saved, [{ status: 'open', forgetNoise: true }]);
        const keep = await reopenNoise(false);
        assert.deepEqual(keep.saved, [{ status: 'open', forgetNoise: false }]);
        assert.equal(keep.asked[1].cancelText, '不刪除記憶');
        assert.deepEqual((await reopenNoise(null)).saved, [], '直接關掉＝整個動作不做');
    },
    async muteModalLooksUpCurrentMuteWhenNotTold() {
        const env = await muteModal({});
        assert.equal(env.lookups, 1);
        assert.equal(env.title, '延長靜音：L');
        assert.ok(env.text.includes('目前靜音至 2026-02-01｜原因：汰換中｜設定者：amy'), env.text);
        const other = await muteModal({ eventId: 8 });
        assert.equal(other.title, '靜音問題：L');
    },
    async muteModalTrustsCallerWhenTold() {
        const none = await muteModal({ currentMute: null });
        assert.equal(none.lookups, 0);
        assert.equal(none.title, '靜音問題：L');
        const given = await muteModal({ currentMute: RULES[0].currentMute });
        assert.equal(given.lookups, 0);
        assert.equal(given.title, '延長靜音：L');
    },
    async muteModalSaysWhenLookupFails() {
        const env = await muteModal({}, { rules: () => { throw new Error('x'); } });
        assert.equal(env.title, '靜音問題：L', '照常開');
        assert.ok(env.text.includes(UNKNOWN), env.text);
        assert.ok(!(await muteModal({})).text.includes(UNKNOWN));
    },
    async muteModalSaysWhenNewPeriodEndsEarlier() {
        const SHORTER = '比目前的靜音短';
        // 替身的迄日固定是 2026-01-01
        assert.ok((await muteModal({})).text.includes(SHORTER), '目前靜音到 2026-02-01');
        const same = await muteModal({ currentMute: { ...RULES[0].currentMute, to: '2026-01-01T00:00:00' } });
        assert.ok(!same.text.includes(SHORTER), '同一天結束不算短');
        assert.ok(!(await muteModal({ currentMute: null })).text.includes(SHORTER), '沒有靜音就沒有可比的');
    },
    async callersDoNotClaimThereIsNoMute() {
        for (const page of ['records.js', 'work-order-detail.js']) {
            assert.ok(!read('pages', page).includes('currentMute: null'), page);
        }
    }
};

const name = process.argv[2];
if (!name) { console.log(Object.keys(cases).join('\n')); process.exit(0); }
if (!cases[name]) { console.error(`未知案例：${name}`); process.exit(2); }
await cases[name]();
console.log(`PASS ${name}`);
