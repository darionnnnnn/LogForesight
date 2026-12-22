/**
 * 使用者詳細頁（pages/user-detail.js）：被指派歷程的前端分頁，以及「以您的可見範圍」提醒只給看不到全部主機的檢視者。
 * 切出 production 函式原文執行，只替換 DOM 與共用元件邊界。
 * 由 UserDetailBehaviorTests 以 `node user-detail.behavior.mjs <案例名>` 逐案執行。
 */
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { installDom } from './mini-dom.mjs';

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const jsRoot = path.resolve(scriptDir, '..', '..', 'LogForesight.Web', 'wwwroot', 'js');
const dom = installDom();

const read = relative => fs.readFileSync(path.join(jsRoot, relative), 'utf8').replaceAll('\r\n', '\n');
const source = read('pages/user-detail.js');
const extract = (src, decl) => {
    const start = src.indexOf(decl);
    assert(start >= 0, `找不到 ${decl}`);
    const open = src.indexOf('{', src.indexOf(')', start));
    let depth = 0;
    for (let i = open; i < src.length; i++) {
        if (src[i] === '{') depth++;
        else if (src[i] === '}' && --depth === 0) return src.slice(start, i + 1);
    }
    throw new Error(`未閉合 ${decl}`);
};
const hasCapability = new Function(`${extract(read('core/api.js'), 'export function hasCapability').replace('export ', '')}\nreturn hasCapability;`)();

function load({ viewer = { capabilities: [] } } = {}) {
    const spy = { tables: [], pagers: [], cards: [], texts: [] };
    const stubs = {
        document: {
            getElementById: id => { if (!dom.byId.has(id)) dom.byId.set(id, dom.newElement('div')); return dom.byId.get(id); },
            createElement: tag => dom.newElement(tag)
        },
        currentUser: viewer,
        hasCapability,
        WORKLOAD_PAGE_SIZE: 20,
        casesPage: 1,
        daysPage: 1,
        renderTable: (_c, spec) => spy.tables.push(spec),
        renderPagination: (_c, spec) => spy.pagers.push(spec),
        kpiStrip: groups => { spy.cards = groups[0].cards; return dom.newElement('div'); },
        roleText: (_cls, text) => { spy.texts.push(text); return dom.newElement('span'); },
        statusNote: (_kind, text) => { spy.texts.push(text); return dom.newElement('div'); },
        sectionLabel: () => dom.newElement('div'),
        formatNumber: n => String(n)
    };
    const names = Object.keys(stubs);
    const body = [
        /const HISTORY_PAGE_SIZE = \d+;/.exec(source)?.[0] ?? '',
        extract(source, 'function viewerHasNoBusinessScope'),
        extract(source, 'function viewerSeesAllHosts'),
        extract(source, 'function renderKpi'),
        extract(source, 'function renderOpenWork'),
        extract(source, 'function renderAssignmentHistory'),
        'return { renderKpi, renderOpenWork, renderAssignmentHistory };'
    ].join('\n');
    return { ...new Function(...names, body)(...names.map(n => stubs[n])), spy };
}

const history = count => Array.from({ length: count }, (_, i) => ({ id: i + 1 }));
const detail = { visibleHostCount: 3, assignmentHistory: [] };
const workload = { openCaseCount: 1, overdueCount: 0, casesTotal: 0, daysTotal: 0, cases: [], days: [] };
const pageIds = spec => spec.rows.map(r => r.id);

const cases = {
    歷程0筆顯示空狀態且只有一頁() {
        const page = load();
        page.renderAssignmentHistory(history(0));
        assert.deepEqual(page.spy.tables.at(-1).rows, []);
        assert.ok(page.spy.tables.at(-1).empty);
        assert.equal(page.spy.pagers.at(-1).totalPages, 0);
    },
    歷程20筆一頁放完() {
        const page = load();
        page.renderAssignmentHistory(history(20));
        assert.equal(page.spy.tables.at(-1).rows.length, 20);
        assert.equal(page.spy.pagers.at(-1).totalPages, 1);
    },
    歷程21筆分兩頁_換頁看到第21筆() {
        const page = load();
        page.renderAssignmentHistory(history(21));
        assert.deepEqual(pageIds(page.spy.tables.at(-1)), history(20).map(h => h.id));
        assert.equal(page.spy.pagers.at(-1).totalPages, 2);
        page.spy.pagers.at(-1).onPage(2);
        assert.deepEqual(pageIds(page.spy.tables.at(-1)), [21]);
        assert.equal(page.spy.pagers.at(-1).page, 2);
    },
    看得到全部主機的檢視者不顯示可能不完整() {
        const page = load({ viewer: { capabilities: ['Maintain', 'ViewAll'] } });
        page.renderKpi(detail, workload);
        page.renderOpenWork(workload);
        assert.ok(page.spy.cards.every(c => !c.sub && !c.title), 'KPI 卡不帶提醒');
        assert.ok(!page.spy.texts.some(t => t.includes('可能不完整')), page.spy.texts.join('|'));
    },
    受限的檢視者仍看得到提醒() {
        // 只有維護權限、沒有全站檢視：進得了本頁，但工作負載仍以自己的可見範圍計算
        const page = load({ viewer: { capabilities: ['Maintain'] } });
        page.renderKpi(detail, workload);
        page.renderOpenWork(workload);
        assert.deepEqual(page.spy.cards.filter(c => c.sub?.includes('可能不完整')).map(c => c.label), ['處理中案件', '逾期']);
        assert.ok(page.spy.texts.some(t => t.includes('可能不完整')));
    }
};

const name = process.argv[2];
if (!name) {
    console.log(Object.keys(cases).join('\n'));
    process.exit(0);
}
assert(cases[name], `未知的案例：${name}`);
await cases[name]();
console.log(`PASS ${name}`);
