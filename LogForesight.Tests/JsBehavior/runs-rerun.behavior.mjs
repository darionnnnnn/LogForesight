/**
 * 執行總表「補跑這些主機」（runs.js）：失敗或未執行的列按鈕只是把參數帶進既有的立即執行彈窗——
 * 模式（只補跑失敗或未執行）、資料日（換成回望天數）、主機（後端算好的名單）；預覽與確認流程不變。
 * 按鈕只給 Maintain（data-maintain-only）；沒有可補跑的主機不出現。
 */
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { installDom } from './mini-dom.mjs';
import { createSeqGuard } from '../../LogForesight.Web/wwwroot/js/core/async-guards.js';
import { loadButton, motion } from './load-elements.mjs';

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const repoRoot = path.resolve(scriptDir, '..', '..');
const src = fs.readFileSync(path.join(repoRoot, 'LogForesight.Web', 'wwwroot', 'js', 'pages', 'runs.js'), 'utf8').replaceAll('\r\n', '\n');
const extract = decl => {
    const start = src.indexOf(decl);
    assert(start >= 0, `找不到 production 函式：${decl}`);
    const open = src.indexOf('{', src.indexOf(')', start));
    let depth = 0;
    for (let i = open; i < src.length; i++) {
        if (src[i] === '{') depth++;
        else if (src[i] === '}' && --depth === 0) return src.slice(start, i + 1);
    }
    throw new Error(`未閉合 ${decl}`);
};
const SOURCES = ['function runNowCarryFor', 'function openRunNowForDay', 'function rerunCell'].map(extract).join('\n');

function env({ maintain = true } = {}) {
    const dom = installDom();
    const button = loadButton(dom);
    const els = new Map();
    const el = id => { if (!els.has(id)) els.set(id, Object.assign(dom.newElement('input'), { checked: false, value: '' })); return els.get(id); };
    const fakeDocument = { ...document, getElementById: id => el(id), createTextNode: t => document.createTextNode(t) };
    const calls = { preview: 0, modeUi: 0, status: 0, shown: 0, form: 0 };
    el('run-now-form').reset = () => { calls.form++; };
    const modal = { show: () => { calls.shown++; } };
    const state = { names: [] };
    const factory = new Function('document', 'button', 'updateRerunModeUI', 'updateRunNowPreview', 'refreshScheduleStatus', 'runNowModal', 'state', 'canMaintainSchedule', 'reveal',
        `let runNowHostNames = [];\n${SOURCES}\n` +
        `return { runNowCarryFor, openRunNowForDay, rerunCell, names: () => runNowHostNames };`);
    const api = factory(fakeDocument, button, () => { calls.modeUi++; }, () => { calls.preview++; }, () => { calls.status++; }, modal, state, maintain, motion.reveal);
    return { api, el, calls };
}

const summary = (over = {}) => ({
    date: '2026-11-20', canRerun: true, rerunHostCount: 3, rerunHostNames: ['A', 'B', 'C'], ...over
});

const cases = {
    carriesModeDateAndHosts() {
        const { api, el, calls } = env();
        api.openRunNowForDay(summary());
        assert.equal(el('run-now-rerun-mode').value, 'None', '模式＝只補跑失敗或未執行');
        // 資料日 11/20 距今天 11/25 為 5 天（回望天數涵蓋到那個資料日）
        const carry = api.runNowCarryFor(summary(), new Date(2026, 10, 25, 9, 30));
        assert.equal(carry.backfillDays, 5);
        assert.deepEqual(carry.hostNames, ['A', 'B', 'C']);
        assert.equal(el('run-now-scope-hosts').checked, true);
        assert.equal(el('run-now-scope-all').checked, false);
        assert.deepEqual(api.names(), ['A', 'B', 'C']);
        assert(el('run-now-scope-hosts-label').textContent.includes('3 台'));
        assert.equal(calls.shown, 1, '開既有的立即執行彈窗');
        assert.equal(calls.preview, 1, '預覽照常');
        assert(Number(el('run-now-backfill').value) >= 1);
    },
    yesterdayIsOneDayBack() {
        const { api } = env();
        assert.equal(api.runNowCarryFor(summary({ date: '2026-11-24' }), new Date(2026, 10, 25, 23, 59)).backfillDays, 1);
    },
    overCapListFallsBackToAllHosts() {
        // 名單超過上限時後端給空清單：改用全部主機（仍只補跑失敗或未執行、同一資料日）
        const { api, el } = env();
        api.openRunNowForDay(summary({ rerunHostNames: [], rerunHostCount: 350 }));
        assert.equal(el('run-now-scope-all').checked, true);
        assert.equal(el('run-now-scope-hosts').checked, false);
        assert.deepEqual(api.names(), []);
        assert.equal(el('run-now-rerun-mode').value, 'None');
    },
    buttonOnlyForMaintainAndOnlyWhenRerunnable() {
        const withMaintain = env({ maintain: true }).api.rerunCell(summary());
        assert(withMaintain.tagName === 'BUTTON');
        assert.equal(withMaintain.classList.contains('d-none'), false);
        assert('maintainOnly' in withMaintain.dataset, '以 data-maintain-only 標記');
        const noMaintain = env({ maintain: false }).api.rerunCell(summary());
        assert.equal(noMaintain.classList.contains('d-none'), true, '沒有 Maintain 時隱藏');
        const none = env().api.rerunCell(summary({ canRerun: false, rerunHostCount: 0 }));
        assert.notEqual(none.tagName, 'BUTTON', '沒有可補跑的主機不出現按鈕');
    }
};

/** 立即執行視窗：切出模式設定到送出監聽為止，換模式後送出一次 */
async function runNow(mode, sides = BOTH, { previewFails = false } = {}) {
    const dom = installDom();
    const e = { confirms: [], posts: [], sides };
    const nodes = new Map();
    const node = id => {
        if (!nodes.has(id)) nodes.set(id, Object.assign(dom.newElement(id === 'run-now-form' ? 'form' : 'div'), { value: '' }));
        return nodes.get(id);
    };
    e.scope = 'all';
    const fakeDocument = { ...document, getElementById: node, querySelector: () => ({ value: e.scope }), createTextNode: t => document.createTextNode(t) };
    node('run-now-rerun-mode').value = mode;
    node('run-now-submit').textContent = '開始執行';
    node('run-now-submit').className = 'btn btn-primary';
    const block = src.slice(src.indexOf('const RERUN_MODE_CONFIG'),
        src.indexOf('\n});', src.indexOf("getElementById('run-now-form').addEventListener('submit'")) + 4);
    const stubs = {
        document: fakeDocument, createSeqGuard, reveal: motion.reveal, toast: () => { }, withBusy: () => () => { },
        holdOpening: () => Object.assign(() => true, { done() { } }), reportSaveFailure: () => { }, runNowModal: { hide() { } },
        statusNote: (_type, lines) => Object.assign(dom.newElement('div'), { textContent: lines.join('\n') }),
        confirmAction: async options => { e.confirms.push(options); return true; },
        api: {
            get: async () => {
                if (e.nextGet) return e.nextGet();
                if (previewFails) throw new Error('預覽失敗');
                return { hostCount: 3, aiDisabled: false, rerunTo: '2026-12-28', ...e.sides };
            },
            post: async (url, body) => { e.posts.push({ url, body }); return { started: true, message: 'ok' }; }
        },
        refreshScheduleStatus: async () => { }, prtgModuleEnabled: false, prtgConnectionConfigured: false,
        prtgFetchStrategy: 'conservative', confirmRunWithPrtgValues: async () => ({ confirmed: true })
    };
    new Function(...Object.keys(stubs), `let runNowPreviewDebounce = null, runNowAiDisabled = null, runNowHostNames = [];\n` +
        block)(...Object.values(stubs));
    node('run-now-rerun-mode').dispatch('change');
    await settle();
    e.node = node;
    e.button = node('run-now-submit');
    e.warning = () => textOf(node('run-now-rerun-warning'));
    e.keeps = () => node('run-now-rerun-keeps').textContent;
    e.submit = async () => { await node('run-now-form').listeners.submit[0]({ preventDefault() { } }); await settle(); };
    return e;
}
const settle = async () => { for (let i = 0; i < 10; i++) await new Promise(r => setTimeout(r, 0)); };
const textOf = n => n._text || n.children.map(textOf).join('');
const BOTH = { rerunFrom: '2026-12-28', rerunDays: 1, localRerunFrom: '2026-12-15', localRerunDays: 14 };
const BOTH_LINES = /NetIQ 主機：12\/28（1 天）\n本機：12\/15～12\/28（14 天）/;

async function rerunMode(mode, confirms) {
    const e = await runNow(mode);
    assert.equal(e.button.textContent, '刪除並重新分析');
    assert(e.button.classList.contains('btn-danger') && !e.button.classList.contains('btn-primary'), '按鈕不是危險樣式');
    assert.match(e.warning(), BOTH_LINES, '警示沒有分兩行寫日期');
    await e.submit();
    assert.equal(e.confirms.length, confirms);
    if (confirms) assert.match(e.confirms[0].message, BOTH_LINES);
    assert.equal(e.posts.length, 1);
    return e;
}

Object.assign(cases, {
    async rerunUnhandledShowsDatesAndDanger() {
        const e = await rerunMode('Unhandled', 0);
        assert.match(e.keeps(), /只因靜音而顯示已處理的日子，仍會重算/);
    },
    async rerunUnhandledAndAssignedShowsDatesAndDanger() {
        const e = await rerunMode('UnhandledAndAssigned', 1);
        assert.match(e.keeps(), /只因靜音而顯示已處理的日子，仍會重算/);
    },
    async rerunAllShowsDatesAndDanger() {
        await rerunMode('All', 1);
    },
    async missingOnlyKeepsPlainButton() {
        const e = await runNow('None', {});
        assert.equal(e.button.textContent, '開始執行');
        assert(e.button.classList.contains('btn-primary') && !e.button.classList.contains('btn-danger'));
        await e.submit();
        assert.equal(e.confirms.length, 0);
        assert.equal(e.posts.length, 1);
    },
    async rerunOneSideWritesOneLine() {
        const e = await runNow('All', { rerunFrom: null, localRerunFrom: '2026-12-15', localRerunDays: 14 });
        assert.match(e.warning(), /本機：12\/15～12\/28（14 天）/);
        assert.doesNotMatch(e.warning(), /NetIQ 主機：/);
    },
    async lateOlderPreviewIsIgnored() {
        const e = await runNow('All');
        const pending = [];
        e.nextGet = () => new Promise(resolve => pending.push(resolve));
        e.node('run-now-rerun-mode').dispatch('change');
        e.node('run-now-rerun-mode').dispatch('change');
        pending[1]({ hostCount: 3, rerunTo: '2026-12-28', rerunFrom: '2026-12-22', rerunDays: 7 });
        await settle();
        pending[0]({ hostCount: 9, rerunTo: '2026-12-28', rerunFrom: '2026-12-01', rerunDays: 28 });
        await settle();
        assert.match(e.warning(), /12\/22～12\/28（7 天）/, '晚到的舊預覽蓋掉了日期');
        assert.match(e.node('run-now-preview').textContent, /3 台/);
    },
    async emptySegmentDropsPreviousDates() {
        const e = await runNow('All');
        assert.match(e.warning(), /本機：/);
        e.scope = 'segment';
        e.node('run-now-rerun-mode').dispatch('change');
        await settle();
        assert.doesNotMatch(e.warning(), /本機：|NetIQ 主機：/, '還沒輸入網段時留著上一個範圍的日期');
    },
    async rerunSubmitReadsDatesAgain() {
        const e = await runNow('All');
        e.sides = { rerunFrom: '2026-12-22', rerunDays: 7 };
        await e.submit();
        assert.match(e.confirms[0].message, /NetIQ 主機：12\/22～12\/28（7 天）/);
    },
    async rerunWithoutDatesDoesNotSend() {
        const e = await runNow('All', BOTH, { previewFails: true });
        await e.submit();
        assert.equal(e.confirms.length, 0);
        assert.equal(e.posts.length, 0);
    }
});

const name = process.argv[2];
if (!name) { console.log(Object.keys(cases).join('\n')); process.exit(0); }
assert(cases[name], `未知案例：${name}`);
await cases[name]();
console.log(`PASS ${name}`);
