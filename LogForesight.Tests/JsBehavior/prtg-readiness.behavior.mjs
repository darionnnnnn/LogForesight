/**
 * PRTG 讀取失敗的呈現：維護頁「啟用準備」與排程驗收（pages/prtg-admin.js）、主機詳情 PRTG 區塊（pages/host-detail.js）。
 * 讀取一律走 production 函式，失敗以模擬的 500 回應製造。由 PrtgAcceptanceBehaviorTests 逐案執行。
 */
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { installDom } from './mini-dom.mjs';

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const jsRoot = path.resolve(scriptDir, '..', '..', 'LogForesight.Web', 'wwwroot', 'js');
const read = file => fs.readFileSync(path.join(jsRoot, 'pages', file), 'utf8').replaceAll('\r\n', '\n').replace(/^\uFEFF/, '');
const load = file => import(pathToFileURL(path.join(jsRoot, 'core', file)).href);

const dom = installDom();
window.addEventListener ??= () => {};
const { button, renderError } = await load('ui.js');
const { statusNote, roleText } = await load('elements.js');
const { evaluateScheduledAcceptance } = await load('prtg-acceptance.js');

function extractFunction(source, name) {
    const match = new RegExp(`(async )?function ${name}\\(`).exec(source);
    assert(match, `找不到 production 函式：${name}`);
    let depth = 0;
    for (let i = source.indexOf(') {', match.index) + 2; i < source.length; i++) {
        if (source[i] === '{') depth++;
        else if (source[i] === '}' && --depth === 0) return source.slice(match.index, i + 1);
    }
    throw new Error(`production 函式未閉合：${name}`);
}

function extractConst(source, name) {
    const start = source.indexOf(`const ${name} = {`);
    assert(start >= 0, `找不到 production 常數：${name}`);
    return source.slice(start, source.indexOf('\n};', start) + 3);
}

const settle = async () => { for (let i = 0; i < 20; i++) await new Promise(resolve => setImmediate(resolve)); };
const serverError = () => Object.assign(new Error('伺服器錯誤'), { status: 500 });
const find = (node, predicate) => { const out = []; node.find(n => { if (predicate(n)) out.push(n); return false; }); return out; };
const retryButtons = node => find(node, n => n.tagName === 'BUTTON' && n.textContent === '重試');

const okHour = { targets: 10, databaseUsableValues: 10, successes: 4 };
const healthy = () => ({
    '/api/admin/settings': { prtgUrl: 'https://p', prtgCredentialState: 'ok', prtgEnabled: true },
    '/api/admin/settings/prtg-probe/status': { isRunning: false, completedAt: '2026-11-16T02:00:00', success: true },
    '/api/admin/settings/prtg-structure-sync/status': { isRunning: false, lastSuccess: true, lastCompletedAt: '2026-11-16T02:00:00' },
    '/api/rules/import-status': { hasUpdate: false },
    '/api/rules': [{ enabled: true, platform: 'prtg', prtgRuleCode: 'down' }],
    '/api/admin/schedule/status': { scheduleEnabled: true, isRunning: false, prtgLastScheduledDay: { date: '2026-11-15', outcome: 'success', findings: 0, attributedHosts: 0, runId: 1 } },
    '/api/admin/schedule/ai-status': { isRunning: false, pendingTotal: 0 },
    '/api/prtg-snapshot-diagnostics': { hours: [okHour] },
    '/api/admin/settings/prtg-scope-revision': 'r1',
    '/api/admin/settings/prtg-mirror': { snapshotAlert: 'none' },
    '/api/admin/settings/prtg-manual-map': [],
    '/api/admin/settings/prtg-ip-excludes': []
});

/** 啟用準備：responses 的值為 Error 就擲出；沒有列出的網址回正常資料 */
function readiness(overrides = {}) {
    const source = read('prtg-admin.js');
    const responses = { ...healthy(), ...overrides };
    const calls = [];
    const summary = dom.newElement('div');
    const steps = dom.newElement('ul');
    const acceptance = dom.newElement('div');
    const nodes = { 'prtg-setup-summary': summary, 'prtg-setup-steps': steps, 'prtg-acceptance': acceptance };
    for (const id of ['prtg-schedule-banner', 'prtg-rule-banner', 'prtg-structure-sync-status', 'prtg-structure-sync-progress', 'prtg-structure-sync-btn']) nodes[id] = dom.newElement('div');
    const doc = { getElementById: id => nodes[id] ?? null, createElement: tag => dom.newElement(tag), createTextNode: text => document.createTextNode(text) };
    const deps = {
        document: doc,
        api: {
            get: async url => {
                calls.push(url);
                const value = responses[url.split('?')[0]];
                assert(value !== undefined, `未預期的請求：${url}`);
                if (value instanceof Error) throw value;
                return value;
            }
        },
        appUrl: v => v,
        makeButton: button,
        statusNote,
        renderError,
        evaluateScheduledAcceptance,
        formatDateTime: v => String(v),
        formatNumber: v => String(v),
        elapsedSinceText: () => '',
        setSpinnerText: () => {},
        renderSpinner: () => {},
        pollWhile: () => ({ stop() {} }),
        guardLoad: async (_container, loader) => { try { await loader(); } catch { /* 錯誤呈現由 guardLoad 負責，這裡只看啟用準備 */ } },
        renderPrtgFields: () => {},
        renderSnapshotDiagnostics: () => {},
        PROGRESS_PHASE_LABEL: {},
        prtgHostMapSummary: () => '',
        renderManualMaps: () => {},
        renderIpExcludes: () => {},
        renderListError: () => {}
    };
    const names = ['renderAcceptance', 'refreshAcceptance', 'retryAcceptance', 'refreshAcceptanceAi', 'renderSetupSummary', 'loadSettings', 'loadPrtgSettings',
        'renderPrtgProbeStatus', 'refreshPrtgProbeStatus', 'renderStructureSyncStatus', 'refreshStructureSyncStatus', 'refreshPrtgRuleBanner',
        'refreshScheduleWarning', 'loadSnapshotDiagnostics', 'loadScopeSnapshot', 'renderScopeSnapshot'];
    const bodies = names.map(n => extractFunction(source, n)).join('\n');
    const page = new Function(...Object.keys(deps), `
        let historyRetentionDays = 0, structureSyncTimer = null, structureSyncRunning = false, prtgProbePollTimer = null, prtgEnabled = true;
        const refreshPrtgMirror = async () => renderScopeSnapshot(await loadScopeSnapshot());
        const renderPrtgMirror = data => { setupState.snapshotAlert = data.snapshotAlert ?? 'none'; renderSetupSummary(); };
        ${extractConst(source, 'setupState')}
        ${extractConst(source, 'ACCEPTANCE_STATE_TEXT')}
        ${bodies}
        return { setupState, renderSetupSummary, readAll: () => Promise.all([loadSettings(), refreshPrtgProbeStatus(), refreshStructureSyncStatus(),
            refreshPrtgRuleBanner(), refreshScheduleWarning(), refreshAcceptanceAi(), loadSnapshotDiagnostics(), refreshPrtgMirror()]) };`)(...Object.values(deps));
    const step = label => steps.children.find(li => li.textContent.includes(label));
    const stepText = label => step(label)?.textContent ?? '';
    return { page, responses, calls, summary, steps, acceptance, step, stepText };
}

/** 失敗的那一項寫「無法確認」附「重試」；修好後按重試真的重讀並更新 */
async function failsThenRetries(url, label) {
    const h = readiness({ [url]: serverError() });
    await h.page.readAll();
    assert.match(h.stepText(label), new RegExp(`^無法確認：${label}。`));
    assert.equal(retryButtons(h.step(label)).length, 1);
    assert.match(h.summary.textContent, /1 項無法確認/);
    assert.doesNotMatch(h.summary.textContent, /需確認/);
    assert.equal(h.acceptance.hidden, true);
    h.responses[url] = healthy()[url];
    const before = h.calls.filter(c => c === url).length;
    retryButtons(h.step(label))[0].click();
    await settle();
    assert.equal(h.calls.filter(c => c === url).length, before + 1, '重試要重讀那一項');
    assert.match(h.stepText(label), new RegExp(`^已確認：${label}。`));
}

const cases = {
    snapshotReadFailure: () => failsThenRetries('/api/admin/settings/prtg-mirror', '數值快照'),
    probeReadFailure: () => failsThenRetries('/api/admin/settings/prtg-probe/status', '上次環境探測'),
    syncReadFailure: () => failsThenRetries('/api/admin/settings/prtg-structure-sync/status', '上次結構與主機對應同步'),
    rulesReadFailure: () => failsThenRetries('/api/rules', 'PRTG 規則'),
    scheduleReadFailure: () => failsThenRetries('/api/admin/schedule/status', '每日排程'),

    async settingsReadFailure() {
        const h = readiness({ '/api/admin/settings': serverError() });
        await h.page.readAll();
        assert.match(h.summary.textContent, /無法確認已儲存設定/);
        assert.equal(retryButtons(h.summary).length, 1);
        h.responses['/api/admin/settings'] = healthy()['/api/admin/settings'];
        retryButtons(h.summary)[0].click();
        await settle();
        assert.match(h.stepText('PRTG 擷取'), /^已確認/);
    },

    async snapshotWhenPrtgDisabled() {
        const h = readiness({ '/api/admin/settings': { prtgUrl: 'https://p', prtgCredentialState: 'ok', prtgEnabled: false } });
        await h.page.readAll();
        assert.match(h.stepText('數值快照'), /^待確認：數值快照。先啟用 PRTG 擷取/);
    },

    async loadingIsNotPending() {
        const h = readiness();
        h.page.setupState.settings = healthy()['/api/admin/settings'];
        h.page.setupState.settingsLoading = false;
        h.page.renderSetupSummary();
        for (const label of ['上次環境探測', '上次結構與主機對應同步', 'PRTG 規則', '每日排程', '數值快照'])
            assert.match(h.stepText(label), new RegExp(`^讀取中：${label}。$`));
        assert.doesNotMatch(h.summary.textContent, /需確認|無法確認/);
        assert.match(h.summary.textContent, /讀取中/);
        assert.equal(h.acceptance.hidden, true);
    },

    async allConfirmed() {
        const h = readiness();
        await h.page.readAll();
        assert.equal(h.steps.children.length, 7);
        for (const item of h.steps.children) assert.match(item.textContent, /^已確認：/);
        assert.match(h.summary.textContent, /均已確認/);
        assert.equal(h.acceptance.hidden, false);
    },

    async acceptanceReadFailureHasRetry() {
        const urls = { ai: '/api/admin/schedule/ai-status', snapshot: '/api/prtg-snapshot-diagnostics' };
        for (const [key, url] of Object.entries(urls)) {
            const h = readiness({ [url]: serverError() });
            await h.page.readAll();
            const item = () => find(h.acceptance, n => n.tagName === 'LI' && n.dataset.acceptance === key)[0];
            assert.match(item().textContent, /^無法確認：/);
            assert.equal(retryButtons(item()).length, 1);
            h.responses[url] = healthy()[url];
            retryButtons(item())[0].click();
            await settle();
            assert.match(item().textContent, /^已確認：/);
        }
    },

    async probeThreeSentences() {
        const url = '/api/admin/settings/prtg-probe/status';
        const text = async response => {
            const h = readiness({ [url]: response });
            await h.page.readAll();
            return h.stepText('上次環境探測');
        };
        assert.match(await text({ isRunning: true, output: [] }), /^待確認：上次環境探測。探測中/);
        assert.match(await text(serverError()), /^無法確認：上次環境探測。狀態讀取失敗/);
        assert.match(await text({ isRunning: false, completedAt: null }), /^待確認：上次環境探測。站台啟動後尚未執行/);
    },

    async hostDetailReadFailure() {
        const source = read('host-detail.js');
        const container = dom.newElement('div');
        let response = serverError();
        let calls = 0;
        const deps = {
            document: { getElementById: () => container },
            api: { get: async () => { calls += 1; if (response instanceof Error) throw response; return response; } },
            hostId: 1, renderLoading: () => {}, renderError, statusNote, roleText, renderPrtgDevices: () => {}
        };
        const loadPrtgMapping = new Function(...Object.keys(deps), `${extractFunction(source, 'loadPrtgMapping')}\nreturn loadPrtgMapping;`)(...Object.values(deps));
        await loadPrtgMapping();
        assert.doesNotMatch(container.textContent, /目前沒有對應/);
        assert.match(container.textContent, /讀取失敗/);
        assert.equal(retryButtons(container).length, 1);
        response = { devices: [] };
        retryButtons(container)[0].click();
        await settle();
        assert.equal(calls, 2);
        assert.match(container.textContent, /目前沒有對應到 PRTG device/);
        assert.equal(retryButtons(container).length, 0);
    }
};

const name = process.argv[2];
if (!name) { console.log(Object.keys(cases).join('\n')); process.exit(0); }
assert(cases[name], `未知的案例：${name}`);
try { await cases[name](); console.log(`PASS ${name}`); }
catch (error) { console.error(`FAIL ${name}: ${error.stack || error.message}`); process.exitCode = 1; }
