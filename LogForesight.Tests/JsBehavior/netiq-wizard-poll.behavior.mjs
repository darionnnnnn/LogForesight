/**
 * netiq-import-wizard.js 輪詢掃描工作的容錯行為測試（第 59 輪 F5）。
 *
 * 抽出並執行 production 的 stopPolling、startPolling，只替換 api、toast、計時器與畫面邊界；
 * 由 NetiqWizardPollBehaviorTests 以 `node netiq-wizard-poll.behavior.mjs <案例名>` 逐案執行。
 */

import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { pollWhile } from '../../LogForesight.Web/wwwroot/js/core/async-guards.js';
import { installDom } from './mini-dom.mjs';
import { loadButton } from './load-elements.mjs';

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const wizardPath = path.join(scriptDir, '..', '..', 'LogForesight.Web', 'wwwroot', 'js', 'pages', 'netiq-import-wizard.js');
const source = fs.readFileSync(wizardPath, 'utf8').replaceAll('\r\n', '\n');

function extractFunction(declaration, text = source) {
    const start = text.indexOf(declaration);
    assert(start >= 0, `找不到 production 函式：${declaration}`);
    const open = text.indexOf('{', text.indexOf(')', start));
    let depth = 0;
    for (let i = open; i < text.length; i++) {
        if (text[i] === '{') depth++;
        else if (text[i] === '}' && --depth === 0) return text.slice(start, i + 1);
    }
    throw new Error(`production 函式未閉合：${declaration}`);
}


/** 第 81 輪 B6：掃描匯入下拉（refreshScanPicker／renderScanPicker／pickerHint）的篩選與無選項提示 */
function makePicker() {
    installDom();
    const picker = document.createElement('div');
    const Option = function (text, value) { const o = document.createElement('option'); o.textContent = text; o.value = value; return o; };
    const body = ['function refreshScanPicker(', 'function renderScanPicker(', 'function pickerHint('].map(d => extractFunction(d).replace(/^export /, '')).join('\n');
    const fns = new Function('document', 'Option', 'button', 'statusNote', 'openWizard',
        `let scanPicker = null; let discoverableSentinels = [];\n${body}\nreturn { setPicker: el => { scanPicker = el; }, refreshScanPicker };`)(
        document, Option, () => document.createElement('button'), () => document.createElement('div'), () => {});
    fns.setPicker(picker);
    const all = n => [n, ...n.children.flatMap(all)];
    return {
        refresh: list => fns.refreshScanPicker(list),
        options: () => all(picker).filter(n => n.tagName === 'OPTION' && n.parentNode?.id === 'scan-sentinel-select' || false),
        text: () => picker.textContent,
        picker, all
    };
}
/** 掃描中那一列與接著換上的主機清單：正式的函式與 withBusy，只換 api、狀態文字與清單下方的說明 */
function makeProgressRow(post) {
    const dom = installDom();
    const [modal, area] = ['netiq-wizard-modal', 'wizard-scan-result'].map(id => dom.byId.set(id, dom.newElement('div')).get(id));
    const ui = fs.readFileSync(path.join(path.dirname(wizardPath), '..', 'core', 'ui.js'), 'utf8').replaceAll('\r\n', '\n');
    const page = new Function('api', 'button', 'renderSpinner',
        `const wizardScan = { totalCount: 0, subnets: [] }, updateSubnetSelectionHint = () => {};
        ${extractFunction('export function withBusy(', ui).replace(/^export /, '')}
        ${extractFunction('function focusWizard')}
        ${extractFunction('function renderScanProgress')}
        ${extractFunction('function renderSubnetSelection')}
        return { renderScanProgress, renderSubnetSelection };`)({ post }, loadButton(dom), (container, text) => { container.textContent = text; });
    const show = page.renderScanProgress('job1');
    const row = area.children[0];
    return { modal, area, show, showHosts: page.renderSubnetSelection, row, status: row.children[0], cancel: row.children[1] };
}
const sentinel = (name, extra = {}) => ({ name, active: true, canDiscover: true, credentialState: 'ok', ...extra });

class FakeApiError extends Error {
    constructor(code, message, status) { super(message); this.code = code; this.status = status; }
}

/** responses：依序回應；Error 實例代表擲出，物件代表回傳的工作 */
function makeContext(responses) {
    const timers = [];
    const state = { toasts: [], hidden: 0, rows: 0, calls: 0, completed: 0 };
    const api = {
        get: async () => {
            const next = responses[Math.min(state.calls++, responses.length - 1)];
            if (next instanceof Error) throw next;
            return next;
        }
    };
    // 共用輪詢 pollWhile 以全域 setTimeout 排程：換成可控計時器，tick() 一次推進一輪
    globalThis.setTimeout = fn => { timers.push(fn); return fn; };
    globalThis.clearTimeout = fn => { const index = timers.indexOf(fn); if (index >= 0) timers.splice(index, 1); };
    const factory = new Function('api', 'toast', 'pollWhile', 'wizardModal', 'renderScanProgress',
        'onCompleted', `
        const document = { getElementById: () => ({}) };
        const holdOpening = () => Object.assign(() => true, { done() {} });
        let currentJobId = null;
        let pollHandle = null;
        let wizardScan = null, wizardServer = null;
        const wizardPrimaryButton = { disabled: true };
        const renderCoverageNote = () => onCompleted();
        const renderSubnetSelection = () => {};
        ${extractFunction('function stopPolling')}
        ${extractFunction('function startPolling')}
        return { startPolling, stopPolling, getJobId: () => currentJobId };
    `);
    const exported = factory(
        api,
        (message, kind) => state.toasts.push({ message, kind }),
        pollWhile,
        { hide: () => { state.hidden++; } },
        () => { state.rows++; return () => {}; },
        () => { state.completed++; });
    return { ...exported, state, timers, tick: async () => { const fn = timers.shift(); assert(fn, '沒有排定的下一次輪詢'); await fn(); } };
}

const running = { status: 'running', stage: '主掃描中', hostsFound: 1 };
const transient = () => new FakeApiError('server_error', '系統發生未預期的錯誤', 502);

const settle = () => new Promise(resolve => setImmediate(resolve));

const cases = {
    async 一次502後繼續輪詢() {
        const ctx = makeContext([transient(), running, { status: 'completed', result: { server: 'S' } }]);
        ctx.startPolling('job1');
        await ctx.tick();
        assert.equal(ctx.state.hidden, 0, '單次 502 不可關精靈');
        assert.equal(ctx.getJobId(), 'job1', '單次 502 不可丟掉 jobId');
        assert.equal(ctx.timers.length, 1, '失敗後必須排定下一次輪詢');
        await ctx.tick();
        await ctx.tick();
        assert.equal(ctx.state.completed, 1, '之後成功完成應走完成流程');
    },
    async 連續三次失敗才停止並提示() {
        const ctx = makeContext([transient()]);
        ctx.startPolling('job1');
        await ctx.tick();
        await ctx.tick();
        assert.equal(ctx.state.hidden, 0, '前兩次失敗不可關精靈');
        await ctx.tick();
        assert.equal(ctx.state.hidden, 1, '第三次連續失敗應關精靈');
        assert(ctx.state.toasts.some(t => t.message.includes('暫時無法取得掃描進度')), '應提示暫時無法取得掃描進度');
        assert.equal(ctx.timers.length, 0, '停止後不再排定輪詢');
    },
    async 成功一次歸零連續失敗計數() {
        const ctx = makeContext([transient(), transient(), running, transient(), transient(), running]);
        ctx.startPolling('job1');
        for (let i = 0; i < 6; i++) await ctx.tick();
        assert.equal(ctx.state.hidden, 0, '失敗不連續達三次，不可關精靈');
        assert.equal(ctx.getJobId(), 'job1');
        assert.equal(ctx.state.rows, 1, '掃描中那一列只畫一次，之後的輪詢只更新狀態文字');
    },
    // 每兩秒一次的狀態更新不換掉按鈕：換掉的話，鍵盤焦點掉到頁面上（按 Esc 沒有反應），「取消中…」也跟著不見
    async progressKeepsTheCancelButton() {
        const posts = [];
        const p = makeProgressRow(async url => { posts.push(url); });
        p.show('主掃描中', 0);
        p.cancel.focus();
        p.show('逐段掃描', 12);
        assert.equal(p.status.textContent, '逐段掃描（已發現 12 台）…');
        assert.equal(p.area.children[0].children[1], p.cancel, '更新進度不換按鈕');
        assert.equal(document.activeElement, p.cancel);
        p.cancel.click();
        await settle();
        assert.deepEqual(posts, ['/api/admin/netiq/scan/job1/cancel']);
        assert.equal(document.activeElement, p.modal, '停用的按鈕留不住焦點，先放在視窗');
        p.show('逐段掃描', 13);
        assert.equal(p.cancel.disabled, true, '已經要求取消，等結果時不能再按');
        assert.match(p.cancel.textContent, /取消中…/);
    },
    async failedCancelCanBePressedAgain() {
        const p = makeProgressRow(async () => { throw new Error('x'); });
        p.cancel.focus();
        p.cancel.click();
        await settle();
        assert.equal(p.cancel.disabled, false);
        assert.equal(p.cancel.textContent, '取消掃描');
        assert.equal(document.activeElement, p.cancel, '沒有取消成，焦點還給按鈕');
        p.showHosts();
        assert.equal(document.activeElement, p.modal, '掃描完成換成主機清單，焦點留在視窗');
    },
    // 一個正常加一個解不開：下拉只有正常那個
    undecryptableSentinelIsNotListed() {
        const p = makePicker();
        p.refresh([sentinel('good'), sentinel('broken', { credentialState: 'undecryptable' })]);
        const select = p.all(p.picker).find(n => n.id === 'scan-sentinel-select');
        assert(select, '應有下拉');
        assert.deepEqual(select.children.map(o => o.value), ['good']);
    },
    // 全部解不開：顯示「密碼無法解密」那句，沒有下拉
    allUndecryptableShowsDecryptHint() {
        const p = makePicker();
        p.refresh([sentinel('a', { credentialState: 'undecryptable' }), sentinel('b', { credentialState: 'undecryptable' })]);
        assert.equal(p.text(), '有 Sentinel 的密碼無法解密，請至「設定」分頁重新輸入密碼。');
        assert.equal(p.all(p.picker).some(n => n.id === 'scan-sentinel-select'), false);
    },
    // 全部是帳密未設定：沿用既有那句
    allNotConfiguredShowsExistingHint() {
        const p = makePicker();
        p.refresh([sentinel('a', { canDiscover: false, credentialState: 'missing' }), sentinel('b', { canDiscover: false, credentialState: 'missing' })]);
        assert.equal(p.text(), '目前沒有帳密齊備且啟用中的 Sentinel，請至「設定」分頁補上探索帳密。');
    },
    async 工作不存在或已逾期立即停止() {
        const gone = new FakeApiError('validation_failed', '掃描工作不存在或已逾期，請重新掃描。', 400);
        const ctx = makeContext([gone]);
        ctx.startPolling('job1');
        await ctx.tick();
        assert.equal(ctx.state.hidden, 1, '工作已逾期應立即關精靈');
        assert.equal(ctx.getJobId(), null, '工作已逾期應清掉 jobId');
        assert(ctx.state.toasts.some(t => t.message.includes('已逾期')), '應顯示後端訊息');
    }
};

const name = process.argv[2];
if (!name) {
    console.log(Object.keys(cases).join('\n'));
    process.exit(0);
}

try {
    await cases[name]();
    console.log(`PASS ${name}`);
} catch (error) {
    console.error(`FAIL ${name}: ${error.stack || error.message}`);
    process.exitCode = 1;
}
