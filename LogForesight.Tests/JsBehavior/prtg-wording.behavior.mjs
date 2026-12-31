/**
 * PRTG 維護頁與主機詳情的畫面用字：使用效果、快照狀態、通知處理狀態、監看範圍、PRTG 監控對應。
 * 一律執行 production 的渲染函式。由 PrtgWordingTests 逐案執行。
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
globalThis.bootstrap = { Popover: class { static getInstance() { return null; } dispose() {} } };
const { button, renderTable, headerWithHelp } = await load('ui.js');
const { statusNote, roleText, metaLine } = await load('elements.js');
const categories = await load('prtg-sensor-categories.js');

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
    const start = source.indexOf(`const ${name} = `);
    assert(start >= 0, `找不到 production 常數：${name}`);
    const end = source.indexOf(source[source.indexOf('=', start) + 2] === '{' ? '\n};' : ';\n', start);
    return source.slice(start, end + (source[end] === '\n' ? 3 : 1));
}

const settle = async () => { for (let i = 0; i < 20; i++) await new Promise(resolve => setImmediate(resolve)); };
const find = (node, predicate) => { const out = []; node.find(n => { if (predicate(n)) out.push(n); return false; }); return out; };
const count = (text, part) => text.split(part).length - 1;
const doc = nodes => ({ getElementById: id => nodes[id] ?? null, createElement: tag => dom.newElement(tag), createTextNode: text => document.createTextNode(text) });
const build = (deps, body, result) => new Function(...Object.keys(deps), `${body}\nreturn ${result};`)(...Object.values(deps));

function effectiveness(overrides) {
    const source = read('prtg-admin.js');
    const nodes = {};
    for (const id of ['prtg-effectiveness-metrics', 'prtg-effectiveness-status', 'prtg-effectiveness-limitations', 'prtg-effectiveness-rule-marks'])
        nodes[id] = dom.newElement('div');
    const render = build({ document: doc(nodes), headerWithHelp, formatNumber: v => String(v), renderTable },
        extractFunction(source, 'renderEffectiveness'), 'renderEffectiveness');
    render({
        from: '2026-11-01', through: '2026-11-30', windowDays: 30, lowCoverageSampledHours: 1, prtgFindings: 2, prtgOnlyHostDays: 3, casesCreated: 4,
        workOrdersCreated: 5, workOrdersReplied: 6, suppressedFindings: 7, mutedPrtgProfiles: 8, corroboratedHostDays: 9, ruleMarks: [], limitations: null,
        ...overrides
    });
    const all = Object.values(nodes).map(n => n.textContent).join('\n');
    return { nodes, all };
}

const LIMITATION = '部分分析內容缺漏或超過上限，抑制與佐證未計';

function deviceTable(device, data = {}) {
    const source = read('host-detail.js');
    const container = dom.newElement('div');
    const deps = {
        document: doc({}), statusNote, roleText, metaLine, renderTable, headerWithHelp,
        prtgCategoryShort: categories.prtgCategoryShort, canMaintainHost: false, appUrl: v => v
    };
    const reasons = source.includes('const PRTG_VALUE_REASON_HELP') ? extractConst(source, 'PRTG_VALUE_REASON_HELP') : '';
    const render = build(deps, [reasons, ...['prtgSensorStatusBadge', 'badge', 'renderPrtgDevices'].map(n => extractFunction(source, n))].join('\n'), 'renderPrtgDevices');
    render(container, { mapDate: '2026-11-16T00:00:00', ...data, devices: [{ deviceObjid: 1, name: 'dev', sensorCount: 1, sensors: [{ objid: 2, name: 's' }], ...device }] });
    return container;
}

const cases = {
    effectivenessPartialContent() {
        const { nodes, all } = effectiveness({ suppressedFindings: null, prtgOnlyHostDays: null, corroboratedHostDays: null, limitations: LIMITATION });
        assert.equal(count(all, LIMITATION), 1, all);
        assert.equal(nodes['prtg-effectiveness-limitations'].classList.contains('d-none'), false);
        assert.doesNotMatch(all, /目前無法計算|coverage sampled/);
        assert.match(all, /取樣不完整的小時/);
        assert.equal(count(nodes['prtg-effectiveness-metrics'].textContent, '—'), 3);
    },
    effectivenessCompleteHidesLimitation() {
        const { nodes } = effectiveness({});
        assert.equal(nodes['prtg-effectiveness-metrics'].classList.contains('d-none'), false);
        assert.equal(nodes['prtg-effectiveness-limitations'].classList.contains('d-none'), true);
    },
    effectivenessNoData() {
        const empty = Object.fromEntries(['lowCoverageSampledHours', 'prtgFindings', 'prtgOnlyHostDays', 'casesCreated', 'workOrdersCreated',
            'workOrdersReplied', 'suppressedFindings', 'mutedPrtgProfiles', 'corroboratedHostDays'].map(k => [k, null]));
        const { nodes, all } = effectiveness({ ...empty, limitations: LIMITATION });
        assert.equal(count(nodes['prtg-effectiveness-metrics'].textContent, '—'), 9);
        assert.equal(count(all, LIMITATION), 1);
        assert.doesNotMatch(all, /目前沒有可計數|目前無法計算/);
    },
    snapshotStateWords() {
        const source = read('prtg-admin.js');
        const host = dom.newElement('div');
        const render = build({ document: doc({ 'prtg-snapshot-diagnostics': host }), renderTable, formatNumber: v => String(v), formatDateTime: v => String(v) },
            ['snapshotStateLabels', 'snapshotNextSteps'].map(n => extractConst(source, n)).join('\n') + '\n' + extractFunction(source, 'renderSnapshotDiagnostics'),
            'renderSnapshotDiagnostics');
        const words = { healthy: '正常', 'ok-covered': '歷史值補足', insufficient: '未達標', unknown: '資料未知' };
        for (const [state, word] of Object.entries(words)) {
            render([{ hour: 'h', state, targets: 1, databaseUsableValues: 1, availableValues: 1, successes: 1, attempts: 1, skips: 0, writeFailures: 0 }]);
            const cells = find(host, n => n.tagName === 'TD');
            assert.equal(cells[1].textContent, word, state);
        }
    },
    async operationsMainRowAndDetails() {
        const source = read('prtg-admin.js');
        const status = dom.newElement('div');
        const refresh = dom.newElement('button');
        const data = {
            operationVersions: [{ kind: '快照', operationId: 'abc123guid', state: '執行中', startedAtUtc: '2026-11-16T02:00:00', adoptedSettingsRevision: 'set-a', expectedSettingsRevision: 'set-b', adoptedScopeRevision: 'scope-a', expectedScopeRevision: 'scope-b', lastCompletedStage: '尚未完成階段' }],
            notifications: [{ hostId: 77, hostName: 'SRV-A', recordDate: '2026-11-15T00:00:00', status: 'smtp-accepted', adoptedSettingsRevision: 'mail-a', expectedSettingsRevision: 'mail-b', recipients: [{ status: 'smtp-accepted', count: 2 }] }]
        };
        const block = source.slice(source.indexOf("const operationsStatus = document.getElementById('prtg-operations-status');"));
        build({ document: doc({ 'prtg-operations-status': status, 'prtg-operations-refresh': refresh }), api: { get: async () => data }, formatDateTime: v => String(v) },
            block, 'undefined');
        await settle();
        const rows = find(status, n => n.tagName === 'LI');
        assert.equal(rows.length, 2);
        const main = row => row.children.filter(c => c.tagName !== 'DETAILS').map(c => c.textContent).join('');
        const details = row => row.children.filter(c => c.tagName === 'DETAILS').map(c => c.textContent).join('');
        assert.equal(main(rows[1]), 'SRV-A｜2026-11-15｜已寄出');
        for (const part of ['abc123guid', 'set-a', 'set-b', 'scope-a', 'scope-b']) {
            assert.ok(!main(rows[0]).includes(part), `主列不該有 ${part}`);
            assert.ok(details(rows[0]).includes(part), `診斷明細缺 ${part}`);
        }
        for (const part of ['77', 'mail-a', 'mail-b']) {
            assert.ok(!main(rows[1]).includes(part), `主列不該有 ${part}`);
            assert.ok(details(rows[1]).includes(part), `診斷明細缺 ${part}`);
        }
        assert.match(details(rows[1]), /診斷明細.*已寄出 2 位/s);
    },
    hostDetailMapStatus() {
        const ok = deviceTable({ mapStatus: 'ok', note: '備註字' }).textContent;
        assert.doesNotMatch(ok, /對應狀態|IP 共用/);
        assert.match(ok, /基準日：2026-11-16/);
        assert.match(ok, /備註：備註字/);
        const conflict = deviceTable({ mapStatus: 'conflict' }).textContent;
        assert.match(conflict, /IP 共用/);
        assert.doesNotMatch(conflict, /conflict/);
    },
    hostDetailCategory() {
        const table = deviceTable({ sensors: [{ objid: 2, name: 'a', category: 'memory' }, { objid: 3, name: 'b', category: null }] });
        const headers = find(table, n => n.tagName === 'TH').map(n => n.textContent);
        const index = headers.indexOf('類別');
        assert.ok(index >= 0, headers.join());
        const values = find(table, n => n.tagName === 'TR' && n.children[0]?.tagName === 'TD').map(r => r.children[index].textContent);
        assert.deepEqual(values, ['記憶體', '—']);
    },
    hostDetailValueHelp() {
        const table = deviceTable({});
        const header = find(table, n => n.tagName === 'TH' && n.textContent.includes('數值資料'))[0];
        const help = find(header, n => n.attributes?.['data-bs-content']);
        assert.equal(help.length, 1, '欄名要有 ?');
        for (const word of ['就緒', '有效日不足', '品質不足', '值不合理', '固定值', '單位未知', '對應無效'])
            assert.ok(help[0].attributes['data-bs-content'].includes(word), word);
        assert.ok(help[0].attributes['data-bs-content'].includes('單位未知：系統不知道這種 sensor 的數值代表什麼，例如百分比是已用還是可用。'), '單位未知的意思');
    },
    async monitoringLoadFailureKeepsReason() {
        const source = read('prtg-admin.js');
        const status = dom.newElement('div');
        const guard = { next: () => 1, isCurrent: () => true };
        const deps = {
            activeSelectionBatch: null, cancelSelectionBatch: () => {}, cancelMonitoringPageRequest: () => {},
            monitoringLoadGuard: guard, hostPageGuard: guard, sensorPageGuard: guard, previewGuard: guard, draftVersion: 0,
            api: { get: async () => { throw Object.assign(new Error('X。'), { status: 500 }); } },
            monitoringForm: dom.newElement('form'), status
        };
        deps.monitoringForm.querySelectorAll = () => [];
        const loadMonitoring = build(deps, extractFunction(source, 'loadMonitoring'), 'loadMonitoring');
        await loadMonitoring();
        assert.equal(status.textContent, '監看範圍載入失敗：X。若是權限不足，請由能檢視範圍內全部主機的管理者處理。');
    }
};

const name = process.argv[2];
if (!name) { console.log(Object.keys(cases).join('\n')); process.exit(0); }
assert(cases[name], `未知的案例：${name}`);
try { await cases[name](); console.log(`PASS ${name}`); }
catch (error) { console.error(`FAIL ${name}: ${error.stack || error.message}`); process.exitCode = 1; }
