/**
 * 交辦總覽「進行中」清單（work-orders.js 的 applyDefaultSort、renderActiveRows）：
 * 預設排序依狀態、併欄後的資訊仍看得到。以 extractFunction 切出 production 函式本體，只替換外部相依。
 * 由 WorkOrdersListBehaviorTests 以 `node work-orders-list.behavior.mjs <案例名>` 逐案執行。
 */
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { installDom } from './mini-dom.mjs';
import { loadElements } from './load-elements.mjs';

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const repoRoot = path.resolve(scriptDir, '..', '..');
const source = fs.readFileSync(path.join(repoRoot, 'LogForesight.Web', 'wwwroot', 'js', 'pages', 'work-orders.js'), 'utf8')
    .replaceAll('\r\n', '\n').replace(/^\uFEFF/, '');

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

// ── 預設排序 ────────────────────────────────────────────────────────────────

/** 「網址帶 sort」區塊＋預設排序函式，跑完後回傳可操作的下拉與函式 */
function sortEnv({ search = '', status = 'active' } = {}) {
    const statusSelect = { value: status };
    const sortSelect = {
        value: 'created_desc',
        options: ['created_desc', 'priority', 'dueSoon', 'severity'].map(value => ({ value }))
    };
    const start = source.indexOf('// 網址帶 sort');
    const end = source.indexOf('// 只帶 status');
    assert(start >= 0 && end > start, '找不到排序的網址參數區塊');
    const factory = new Function('activeSortSelect', 'activeStatusSelect', 'location', 'urlParamChoice',
        `${source.slice(start, end)}\nreturn { applyDefaultSort, chooseSort: () => { sortChosen = true; } };`);
    const urlParamChoice = (query, name, allowed) => {
        const value = new URLSearchParams(query).get(name);
        return allowed.includes(value) ? value : null;
    };
    return { ...factory(sortSelect, statusSelect, { search }, urlParamChoice), statusSelect, sortSelect };
}

// ── 清單欄位 ────────────────────────────────────────────────────────────────

function renderRows(row, { status = 'active' } = {}) {
    const dom = installDom();
    const { roleText } = loadElements(dom);
    let table = null;
    const statusBadge = (text, variant, opts = {}) => {
        const span = document.createElement('span');
        span.textContent = text;
        span.title = opts.title ?? '';
        return span;
    };
    const stubs = {
        document,
        roleText,
        statusBadge,
        activeStatusSelect: { value: status },
        activeListContainer: {},
        activePagerContainer: {},
        canAssign: false,
        selection: {},
        appUrl: p => p,
        renderIssueCell: label => { const d = document.createElement('div'); d.appendChild(document.createTextNode(label)); return d; },
        workOrderFlagBadges: () => null,
        workOrderSeverityCell: () => document.createElement('span'),
        hostCountText: () => '3 台',
        formatDate: v => `D:${v.slice(0, 10)}`,
        formatDateTime: v => `DT:${v}`,
        originBadge: () => document.createElement('span'),
        workOrderClosedReasonText: v => v ?? '',
        renderTable: (container, options) => { table = options; },
        renderPagination: () => {},
        guardLoad: () => {},
        loadActive: () => {},
        savePageSize: () => {}
    };
    const names = Object.keys(stubs);
    const body = `let lastActiveData = null; let activePage = 1;
${extractFunction('function continuationStoppedBadge(')}
${extractFunction('function exceptionalStateBadges(')}
${extractFunction('function renderActiveRows(')}
return renderActiveRows;`;
    new Function(...names, body)(...names.map(n => stubs[n]))({ items: [row], total: 1, page: 1, pageSize: 20 });
    const titles = table.columns.map(c => c.title);
    const cell = title => {
        const column = table.columns.find(c => c.title === title);
        assert.ok(column, `沒有欄位「${title}」`);
        const node = column.render(row);
        return typeof node === 'string' ? node : node.textContent;
    };
    const node = title => table.columns.find(c => c.title === title).render(row);
    return { titles, cell, node };
}

const baseRow = (o = {}) => ({
    workOrderId: 7, issueLabel: '磁碟錯誤', counts: {}, handlerName: '王小明', handlerActive: true,
    dueDate: '2026-12-25T00:00:00', createdAt: '2026-12-01T08:00:00', lastAppendedAt: null, unrepliedDays: null, ...o
});

const cases = {
    defaultSortFollowsStatus() {
        for (const status of ['active', 'escalated', 'overdue', 'unreplied']) {
            const env = sortEnv({ status });
            env.applyDefaultSort();
            assert.equal(env.sortSelect.value, 'priority', status);
        }
        for (const status of ['closed', 'all']) {
            const env = sortEnv({ status });
            env.sortSelect.value = 'priority';
            env.applyDefaultSort();
            assert.equal(env.sortSelect.value, 'created_desc', status);
        }
    },
    urlSortWins() {
        const env = sortEnv({ search: '?sort=dueSoon', status: 'active' });
        env.applyDefaultSort();
        assert.equal(env.sortSelect.value, 'dueSoon');
        env.statusSelect.value = 'closed';
        env.applyDefaultSort();
        assert.equal(env.sortSelect.value, 'dueSoon');
    },
    userChosenSortSurvivesStatusChange() {
        const env = sortEnv();
        env.applyDefaultSort();
        env.sortSelect.value = 'severity';
        env.chooseSort();
        for (const status of ['closed', 'all', 'overdue']) {
            env.statusSelect.value = status;
            env.applyDefaultSort();
            assert.equal(env.sortSelect.value, 'severity', status);
        }
    },
    // 排序下拉的 change 要先記下「使用者選過」，才輪到重查（重查時會套預設排序）
    sortChangeIsRememberedBeforeReload() {
        const remember = source.indexOf("activeSortSelect.addEventListener('change', () => { sortChosen = true; })");
        const reload = source.indexOf("activeSortSelect.addEventListener('change', onActiveFilterChange)");
        assert.ok(remember >= 0 && reload > remember);
        const load = extractFunction('async function loadActive(');
        assert.ok(load.indexOf('applyDefaultSort()') >= 0 && load.indexOf('applyDefaultSort()') < load.indexOf('activeSortSelect.value'));
    },
    // 篩「已結案」時沒有狀態欄：代為結案、取消這類原因要寫在問題格；處理人自己全部結案的不必寫
    closedFilterShowsUnusualReason() {
        const closed = reason => renderRows(baseRow({ closedAt: '2026-12-20T10:00:00', closedReason: reason }), { status: 'closed' }).cell('問題');
        assert.ok(closed('admin_closed').includes('admin_closed'));
        assert.ok(!closed('all_closed').includes('all_closed'));
    },
    mergedColumnsAreGone() {
        const { titles } = renderRows(baseRow());
        for (const gone of ['逾期', '未讀回覆', '來源', '建立', '最近新增', '狀態']) assert.ok(!titles.includes(gone), gone);
        assert.ok(renderRows(baseRow(), { status: 'all' }).titles.includes('狀態'), '篩選為全部時顯示狀態');
    },
    overdueShowsInDueDate() {
        assert.equal(renderRows(baseRow({ counts: { overdue: 2 } })).cell('期限'), 'D:2026-12-25逾期 2');
        assert.equal(renderRows(baseRow({ counts: { overdue: 0 } })).cell('期限'), 'D:2026-12-25');
        assert.equal(renderRows(baseRow({ dueDate: null, counts: { overdue: 1 } })).cell('期限'), '—逾期 1');
    },
    unreadReplyShowsInUnreplied() {
        assert.equal(renderRows(baseRow({ unreadReply: true })).cell('回覆'), '新回覆');
        assert.equal(renderRows(baseRow({ unrepliedDays: 3 })).cell('回覆'), '3 天未回');
        const replied = renderRows(baseRow({ lastReplyAt: '2026-12-28T16:40:00' }));
        assert.equal(replied.cell('回覆'), '12-28 回覆');
        assert.equal(replied.node('回覆').title, '最近一次回覆：2026-12-28');
        // 跨年一樣只寫月-日，完整日期在 title
        const lastYear = renderRows(baseRow({ lastReplyAt: '2025-11-03T08:00:00' }));
        assert.equal(lastYear.cell('回覆'), '11-03 回覆');
        assert.equal(lastYear.node('回覆').title, '最近一次回覆：2025-11-03');
        const closed = renderRows(baseRow({ closedAt: '2026-12-20T10:00:00' }), { status: 'closed' });
        assert.equal(closed.cell('回覆'), '—');
    },
    escalatedCountSaysStillEscalated() {
        const members = renderRows(baseRow({ counts: { escalated: 2 } })).cell('成員');
        assert.equal(members, '3 台上報中 2');
    },
    lastAppendedShowsInMembers() {
        const members = renderRows(baseRow({ counts: { open: 1 }, lastAppendedAt: '2026-12-20T09:30:00' })).cell('成員');
        assert.equal(members, '3 台未處理 1、最近新增 D:2026-12-20');
        assert.equal(renderRows(baseRow()).cell('成員'), '3 台');
    },
    // 狀態欄收起時，暫停／靜音恢復／續掛停止仍附在問題格；一般的進行中與已結案不附
    exceptionalStatesStayVisibleWithoutStatusColumn() {
        const row = baseRow({ paused: true, mutedUntil: '2026-12-30', continuationStopped: true, continuationStoppedLabel: '已停用' });
        const problem = renderRows(row).cell('問題');
        assert.ok(problem.includes('暫停（靜音至 2026-12-30）') && problem.includes('續掛已停止：已停用'), problem);
        assert.equal(renderRows(baseRow({ resumedFromMuteAt: '2026-12-10' })).cell('問題'), '磁碟錯誤2026-12-10 自靜音恢復');
        assert.equal(renderRows(baseRow()).cell('問題'), '磁碟錯誤');
        assert.equal(renderRows(baseRow({ closedAt: '2026-12-02' }), { status: 'closed' }).cell('問題'), '磁碟錯誤');
        const all = renderRows(row, { status: 'all' });
        assert.ok(!all.cell('問題').includes('暫停'), '全部篩選時狀態在狀態欄，不重複');
        assert.ok(all.cell('狀態').includes('暫停'));
        assert.equal(renderRows(baseRow(), { status: 'all' }).cell('狀態'), '進行中');
        assert.equal(renderRows(baseRow({ closedAt: '2026-12-02' }), { status: 'all' }).cell('狀態'), '已結案');
    }
};

const name = process.argv[2];
if (!name) { Object.keys(cases).forEach(key => console.log(key)); process.exit(0); }
assert(cases[name], `未知的案例：${name}`);
await cases[name]();
console.log(`PASS ${name}`);
