/**
 * 起訖日期檢查的行為測試：core/date-range.js 的判定與欄位錯誤，以及四個查詢頁在日期填反時不送查詢。
 * 由 DateRangeBehaviorTests 以 `node date-range.behavior.mjs <案例名>` 逐案執行。
 */
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { installDom } from './mini-dom.mjs';

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const jsRoot = path.join(scriptDir, '..', '..', 'LogForesight.Web', 'wwwroot', 'js');
const load = file => import(pathToFileURL(path.join(jsRoot, ...file.split('/'))).href);
const dom = installDom();
const { rangeProblem, showRangeProblem, RANGE_BLOCKED } = await load('core/date-range.js');
const { createSeqGuard } = await load('core/async-guards.js');

const REVERSED = '起日不可晚於迄日，請調整日期範圍';

function extractFunction(file, declaration) {
    const source = fs.readFileSync(path.join(jsRoot, 'pages', file), 'utf8').replaceAll('\r\n', '\n');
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

/** 掛在父層下的日期欄（欄位錯誤訊息插在欄位後面） */
function dateInput(value) {
    const wrap = dom.newElement('div');
    const input = dom.newElement('input');
    input.value = value;
    wrap.appendChild(input);
    return input;
}

const errorText = input => (input.classList.contains('is-invalid') ? input._lfErrorEl.textContent : null);

/** 任何元素 id 都回一個新的空元素；日期欄由案例指定 */
function fakeDocument(inputs) {
    const nodes = new Map(Object.entries(inputs));
    return {
        getElementById: id => {
            if (!nodes.has(id)) nodes.set(id, dom.newElement('div'));
            return nodes.get(id);
        }
    };
}

/** 以替身組出一個頁面函式；回傳送出的請求與空狀態 */
function buildPage(file, declarations, { inputs = {}, prelude = '', exportsExpr }) {
    const calls = { requests: [], empty: [] };
    const api = {
        get: async url => { calls.requests.push(url); return { items: [], total: 0 }; },
        post: async url => { calls.requests.push(url); return { nothingToDispatch: true }; }
    };
    const stubs = {
        api, createSeqGuard, showRangeProblem, RANGE_BLOCKED,
        renderEmpty: (_container, state) => calls.empty.push(state),
        renderLoading: () => { }, renderError: () => { }, renderHideGuide: () => { },
        renderPager: () => { }, render: () => { }, toast: () => { },
        document: fakeDocument(inputs)
    };
    const code = `${prelude}\n${declarations.map(d => extractFunction(file, d)).join('\n')}\nreturn ${exportsExpr};`;
    const page = new Function(...Object.keys(stubs), code)(...Object.values(stubs));
    return { page, calls };
}

/** 反向不送請求並說明；同一天、只填一邊照送 */
async function assertPageGuard(make) {
    for (const [from, to, blocked] of [
        ['2026-12-21', '2026-12-01', true],
        ['2026-12-01', '2026-12-01', false],
        ['2026-12-21', '', false],
        ['', '2026-12-01', false]
    ]) {
        const fromInput = dateInput(from);
        const toInput = dateInput(to);
        const { run, calls } = make(fromInput, toInput);
        await run();
        const label = `${from || '（空）'}～${to || '（空）'}`;
        assert.equal(calls.requests.length > 0, !blocked, `${label} 是否送出查詢`);
        assert.equal(errorText(toInput), blocked ? REVERSED : null, `${label} 的欄位錯誤`);
        assert.equal(calls.empty.includes(RANGE_BLOCKED), blocked, `${label} 清單區說明`);
    }
}

const cases = {
    async rangeProblemBoundaries() {
        assert.equal(rangeProblem('2026-12-02', '2026-12-01'), REVERSED);
        assert.equal(rangeProblem('2026-12-01', '2026-12-01'), null);
        assert.equal(rangeProblem('', '2026-12-01'), null);
        assert.equal(rangeProblem('2026-12-01', ''), null);
        assert.equal(rangeProblem('2020-01-01', '2026-12-01'), null, '沒給天數上限就不限長度');
        assert.equal(rangeProblem('2025-01-01', '2026-01-01', { maxDays: 366 }), null, '含首尾 366 天');
        assert.equal(rangeProblem('2025-01-01', '2026-01-02', { maxDays: 366 }), '查詢區間不可超過 366 天，請縮小範圍');
    },

    async fieldErrorAppearsAndClears() {
        const from = dateInput('2026-12-21');
        const to = dateInput('2026-12-01');
        assert.equal(showRangeProblem(from, to), REVERSED);
        assert.equal(errorText(to), REVERSED);
        assert.equal(to._parent.children.length, 2, '訊息寫在日期欄旁');
        to.value = '2026-12-31';
        assert.equal(showRangeProblem(from, to), null);
        assert.equal(errorText(to), null);
        assert.equal(to._parent.children.length, 1, '修正後訊息消失');
        // 還沒按查詢，只把日期改對：錯誤當下就收起；改了但仍是反的則留著
        to.value = '2026-12-01';
        showRangeProblem(from, to);
        to.value = '2026-12-10';
        to.dispatch('change');
        assert.equal(errorText(to), REVERSED, '仍是反的就留著');
        from.value = '2026-12-05';
        from.dispatch('change');
        assert.equal(errorText(to), null, '改對了不必等下一次查詢');
        assert.equal(from.listeners.change.length, 1, '同一組欄位只掛一次');
    },

    async recordsSearchBlocksReversedRange() {
        await assertPageGuard((from, to) => {
            const { page, calls } = buildPage('records.js', ['function clearResults(', 'async function search('], {
                inputs: { 'filter-from': from, 'filter-to': to, 'filter-host-search': dateInput('') },
                prelude: `
                    const clearFieldError = () => {};
                    let currentView = 'detail', currentPage = 1, lastResult = null, lastRiskLevels = [];
                    const listContainer = {};
                    const ENDPOINT = { detail: '/api/records' };
                    const history = { replaceState() {} };
                    const location = { pathname: '/records' };
                    const collectFilters = () => ({});
                    const buildQueryString = () => 'q=1';
                    const aiPage = null;
                    const renderActiveConditions = () => {};
                    const searchGuard = createSeqGuard();
                    let blockedQuery = null;
                    const aiSummaryGuard = createSeqGuard();`,
                exportsExpr: 'search'
            });
            return { run: page, calls };
        });
    },

    async auditSearchBlocksReversedRange() {
        await assertPageGuard((from, to) => {
            const actions = dom.newElement('select');
            actions.selectedOptions = [];
            const { page, calls } = buildPage('audit.js', ['async function search('], {
                inputs: { 'audit-from': from, 'audit-to': to, 'audit-actions': actions },
                prelude: `
                    let currentPage = 1, pageSize = 20, lastResult = null;
                    const sort = { dir: 'desc' };
                    const aiPage = null;
                    const searchGuard = createSeqGuard();
                    const history = { replaceState() {} };
                    const conditionParams = () => new URLSearchParams();
                    const renderDefaultRangeNotice = () => {};`,
                exportsExpr: 'search'
            });
            return { run: page, calls };
        });
    },

    async permissionLoadBlocksReversedRange() {
        await assertPageGuard((from, to) => {
            const { page, calls } = buildPage('permission-changes.js', ['async function load('], {
                inputs: { 'filter-from': from, 'filter-to': to },
                prelude: `
                    const fromInput = document.getElementById('filter-from');
                    const toInput = document.getElementById('filter-to');
                    let lastResult = null, currentPage = 1, pageSize = 20;
                    const loadGuard = createSeqGuard();
                    const selection = { renderBar() {} };
                    const selectedChanges = new Map();
                    const history = { replaceState() {} };
                    const clearSubnetError = () => {}, saveStoredFilters = () => {}, renderCategoryChips = () => {};
                    const buildQueryParams = () => 'q=1';`,
                exportsExpr: 'load'
            });
            return { run: page, calls };
        });
    },

    async workOrderGapsBlockReversedRange() {
        const prelude = `
            let gapsMeta = null, pendingGapLanding = null;
            const gapsGuard = createSeqGuard();
            const gapsFromInput = document.getElementById('wo-gaps-from');
            const gapsToInput = document.getElementById('wo-gaps-to');
            const gapsRangeFeedback = undefined;
            const gapsNoteEl = {}, gapsContainer = { replaceChildren() {}, appendChild() {} };
            const gapsAutoDispatchBtn = null;
            const loadedTabs = new Set();
            const gapSections = {};
            const SECTION_META = {};
            const currentUser = null, hasCapability = () => false, formatDate = v => v, formatNumber = v => v, consumeGapLanding = () => {};
            const withBusy = () => () => {};
            const fetchSectionPage = async name => { await api.get('/gaps/' + name); return {}; };
            const renderGapSectionRows = () => {};`;
        for (const declaration of ['async function loadGaps(', 'async function loadGapSectionRows(', 'async function runDispatch(']) {
            const reversed = [dateInput('2026-12-21'), dateInput('2026-12-01')];
            const same = [dateInput('2026-12-01'), dateInput('2026-12-01')];
            for (const [[from, to], blocked] of [[reversed, true], [same, false]]) {
                const name = /function (\w+)/.exec(declaration)[1];
                const { page, calls } = buildPage('work-orders.js', [declaration], {
                    inputs: { 'wo-gaps-from': from, 'wo-gaps-to': to },
                    prelude, exportsExpr: name
                });
                const state = { guard: createSeqGuard(), rowsHost: { isConnected: true, replaceChildren() {} }, name: 'notDispatched' };
                // 只看有沒有送出請求；送出後的重畫需要整頁 DOM，不在本案例範圍
                await page(name === 'loadGapSectionRows' ? state : null).catch(() => { });
                assert.equal(calls.requests.length > 0, !blocked, `${name} ${from.value}～${to.value} 是否送出請求`);
                assert.equal(errorText(to), blocked ? REVERSED : null, `${name} 欄位錯誤`);
            }
        }
    },

    async prtgEffectivenessUsesSharedCheck() {
        const check = new Function('rangeProblem', `${extractFunction('prtg-admin.js', 'function effectivenessRangeError(')}\nreturn effectivenessRangeError;`)(rangeProblem);
        assert.equal(check('', '2026-12-01'), '請選擇起始與結束日期。');
        assert.equal(check('2026-12-02', '2026-12-01'), REVERSED);
        assert.equal(check('2025-01-01', '2026-01-01'), null);
        assert.equal(check('2025-01-01', '2026-01-02'), '查詢區間不可超過 366 天，請縮小範圍');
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
