/**
 * 第 81 輪批次 F（F-2）：交辦總覽待派頁的三段（可以派／派不出去／不會派）、「授權給…」、單題派工與整頁派工的預覽確認、
 * 靜音中頁籤改用輕量計數、不再自動派工清單預設收合（work-orders.js）。
 * 以 extract 切出 production 函式本體，只替換外部相依（API、確認框、共用元件）。
 * 由 WorkOrdersGapsBehaviorTests 以 `node work-orders-gaps.behavior.mjs <案例名>` 逐案執行。
 */
import assert from 'node:assert/strict';
import { installDom } from './mini-dom.mjs';
import { loadButton, loadElements, motionSource } from './load-elements.mjs';
import { read, extract, all } from './load-reply-modal.mjs';

const source = read('pages', 'work-orders.js');

/** 切出 `const NAME = {...};` 的整段（物件字面值） */
function extractConst(name) {
    const start = source.indexOf(`const ${name} = {`);
    assert(start >= 0, `找不到 production 常數：${name}`);
    let depth = 0;
    for (let i = source.indexOf('{', start); i < source.length; i++) {
        if (source[i] === '{') depth++;
        else if (source[i] === '}' && --depth === 0) return source.slice(start, i + 1) + ';';
    }
    throw new Error(`production 常數未閉合：${name}`);
}

const FUNCTIONS = [
    'function gapSectionText(', 'function renderUnassignableSummary(', 'function renderUnseenGroups(', 'function renderGrantControl(',
    'async function grantHostGroup(', 'function renderGapSectionBody(', 'function renderGapSectionRows(', 'function gapColumns(',
    'function excludedReasonsHelp(', 'function dispatchPreviewText(', 'function dispatchResultNote(', 'function reloadAfterDispatch(', 'async function runDispatch(',
    'async function loadDismissedCount(', 'function openDismissed(', 'function setupDismissedToggle(',
    'async function loadMutedCount(', 'function updateMutedTabTitle(', 'async function fetchMutedIssues(', 'function loadTab(',
    'function buildGapSection(', 'function gapLandingTarget(', 'function consumeGapLanding(', 'async function landOnGapSection(',
    'function requestGapLanding(', 'function initialGapLanding(', 'function handleReminderLinkClick(', 'function ensureGapSectionLoaded('
].map(d => extract(source, d)).join('\n')
    // 替身的 loadGaps 只記次數；要驗重查本身的案例用這一份真的
    + '\n' + extract(source, 'async function loadGaps(').replace('loadGaps(', 'reloadGaps(');
const CONSTS = ['SECTION_META', 'UNASSIGNABLE_HINTS', 'UNASSIGNABLE_HINTS_NO_MAINTAIN', 'UNASSIGNABLE_LABELS', 'EXCLUDED_LABELS', 'EXCLUDED_HINTS'].map(extractConst).join('\n');

const NAMES = [
    'document', 'Node', 'button', 'disclosure', 'roleText', 'linkButton', 'appUrl', 'formatNumber', 'renderTable', 'renderEmpty', 'renderPagination',
    'renderLoading', 'renderIssueCell', 'confirmAction', 'api', 'toast', 'withBusy', 'loadGaps', 'loadGapSectionRows', 'createSeqGuard', 'runDispatchStub',
    'guardLoad', 'loadActive', 'loadLoadBoard', 'loadMuted', 'gapsContainer', 'gapsFromInput', 'gapsToInput', 'gapsAutoDispatchBtn', 'dismissedCountEl',
    'dismissedBody', 'dismissedToggleSlot', 'dismissedCard', 'dismissedContainer', 'dismissedPagerContainer', 'loadDismissed', 'mutedTabItem',
    'activeListContainer', 'activePagerContainer', 'loadContainer', 'mutedContainer', 'loadedTabs', 'currentUserRef', 'hasCapability', 'formatDate',
    'urlParamChoice', 'headerWithHelp', 'windowRef', 'historyRef', 'tabsEl', 'tabsRef', 'locationRef', 'showRangeProblem',
    'gapsGuard', 'gapsNoteEl', 'RANGE_BLOCKED', 'fetchSectionPage', 'loadReminders'
];

function env({ confirm = true, preview = null, result = null, canAssign = true, reduceMotion = false, activeTab = 'gaps' } = {}) {
    const dom = installDom();
    const button = loadButton(dom);
    const { disclosure, roleText } = loadElements(dom);
    const el = tag => document.createElement(tag);
    const log = { confirms: [], posts: [], puts: [], gets: [], toasts: [], loads: 0, rowLoads: [], empties: [], tables: [], dispatches: [], guardLoads: [] };
    const linkButton = (text, href) => { const a = el('a'); a.href = href; a.textContent = text; return a; };
    const renderEmpty = (container, opts) => { log.empties.push(opts); const n = el('div'); n.textContent = opts.title; container.appendChild(n); };
    const renderTable = (container, { columns, rows }) => {
        const table = el('table');
        const trs = rows.map(row => {
            const tr = el('tr');
            for (const c of columns) { const td = el('td'); const out = c.render(row); td.appendChild(out instanceof Node ? out : document.createTextNode(String(out ?? ''))); tr.appendChild(td); }
            table.appendChild(tr);
            return tr;
        });
        container.appendChild(table);
        log.tables.push({ columns, rows, trs });
    };
    const api = {
        get: async url => { log.gets.push(url); return url.includes('/muted-count') ? { count: 3 } : url.includes('/dismissed/count') ? { issues: 2, hosts: 5 } : []; },
        put: async (url, body) => { log.puts.push({ url, body }); return {}; },
        post: async (url, body) => {
            log.posts.push({ url, body });
            return url.endsWith('/preview') ? preview : result;
        }
    };
    const inputs = { from: { value: '2026-11-18' }, to: { value: '2026-11-24' } };
    const gapsAutoDispatchBtn = el('button');
    const currentUser = { capabilities: canAssign ? ['Assign'] : [] };
    const dismissedCountEl = el('span');
    const dismissedBody = el('div');
    const dismissedToggleSlot = el('span');
    const dismissedCard = el('section');
    dismissedCard.scrollIntoView = () => { log.scrolled = true; };
    const mutedBtn = el('button'); mutedBtn.dataset = { tab: 'muted' };
    const mutedTabItem = { querySelector: () => mutedBtn };
    const loadedTabs = new Set();
    const guardLoad = async (container, fn) => { log.guardLoads.push(fn.name); return fn(); };
    const loadActive = async function loadActive() { };
    const loadLoadBoard = async function loadLoadBoard() { };
    const loadMuted = async function loadMuted() { };
    const loadDismissed = async function loadDismissed() { log.loads++; };
    const loadGaps = async () => { log.gapReloads = (log.gapReloads ?? 0) + 1; };
    const loadGapSectionRows = state => { log.rowLoads.push(state.name); };
    const createSeqGuard = () => { let n = 0; return { next: () => ++n, isCurrent: v => v === n }; };
    const hasCapability = (user, cap) => user.capabilities.includes(cap);
    const args = {
        headerWithHelp: (title, help) => { const s = el('span'); s.textContent = title; s.help = help; return s; },
        document, Node, button, disclosure, roleText, linkButton, appUrl: p => '/lf' + p, formatNumber: n => String(n), renderTable, renderEmpty,
        renderPagination: () => { }, renderLoading: () => { }, renderIssueCell: label => { const d = el('div'); d.textContent = label; return d; },
        confirmAction: async opts => { log.confirms.push(opts); return confirm; }, api, toast: (message, kind) => log.toasts.push({ message, kind }),
        withBusy: () => () => { }, loadGaps, loadGapSectionRows, createSeqGuard, runDispatchStub: null, guardLoad, loadActive, loadLoadBoard, loadMuted,
        gapsContainer: el('div'), gapsFromInput: inputs.from, gapsToInput: inputs.to, gapsAutoDispatchBtn, dismissedCountEl, dismissedBody, dismissedToggleSlot,
        dismissedCard, dismissedContainer: el('div'), dismissedPagerContainer: el('div'), loadDismissed, mutedTabItem, activeListContainer: el('div'), activePagerContainer: el('nav'),
        loadContainer: el('div'), mutedContainer: el('div'), loadedTabs, currentUserRef: currentUser, hasCapability, formatDate: v => String(v).slice(0, 10),
        urlParamChoice: (search, name, valid) => { const v = new URLSearchParams(search).get(name); return v && valid.includes(v) ? v : null; },
        windowRef: { matchMedia: () => ({ matches: reduceMotion }) },
        historyRef: { replaceState: (_s, _t, url) => { log.replaced = url; } },
        tabsEl: { querySelector: () => ({ dataset: { tab: activeTab } }) },
        tabsRef: { show: name => { log.shown = name; return true; } },
        showRangeProblem: () => null,
        gapsGuard: createSeqGuard(), gapsNoteEl: el('p'), RANGE_BLOCKED: { title: '期間不正確' }, fetchSectionPage: () => log.gapsResponse,
        loadReminders: async () => { log.reminderLoads = (log.reminderLoads ?? 0) + 1; },
        locationRef: { href: 'http://lf.local/lf/work-orders#gaps', pathname: '/lf/work-orders', search: '', hash: '#gaps' }
    };
    const factory = new Function(...NAMES, `
        const currentUser = currentUserRef;
        const window = windowRef;
        ${motionSource()}
        const history = historyRef;
        const tabs = tabsRef;
        const location = locationRef;
        let pendingGapLanding = null;
        let remindersReady = Promise.resolve();
        const gapSections = {};
        let gapsCanAssign = false;
        let gapsMeta = null;
        let dismissedOpen = false, dismissedLoaded = false, dismissedToggleBtn = null, dismissedPage = 1;
        const dispatchLog = [];
        const GAP_PAGE_SIZE = 50;
        ${CONSTS}
        ${FUNCTIONS.replace('async function runDispatch(', 'async function runDispatch(')}
        return {
            renderUnassignableSummary, renderUnseenGroups, renderGapSectionBody, gapColumns, dispatchPreviewText, dispatchResultNote, runDispatch,
            loadDismissedCount, setupDismissedToggle, openDismissed, loadMutedCount, fetchMutedIssues, loadTab, buildGapSection, grantHostGroup,
            setCanAssign: v => { gapsCanAssign = v; }, getDismissedOpen: () => dismissedOpen, getDismissedLoaded: () => dismissedLoaded,
            gapLandingTarget, consumeGapLanding, landOnGapSection, requestGapLanding, initialGapLanding, handleReminderLinkClick, reloadGaps,
            setPendingLanding: v => { pendingGapLanding = v; }, getPendingLanding: () => pendingGapLanding,
            setRemindersReady: p => { remindersReady = p; },
            sections: gapSections
        };`);
    const fns = factory(...NAMES.map(n => args[n]));
    fns.setCanAssign(canAssign);
    return { ...fns, args, log, inputs, loadedTabs };
}

const flat = node => all(node);
const text = node => node.textContent;
const buttonsOf = (node, label) => flat(node).filter(n => n.tagName === 'BUTTON' && (label === undefined || n.textContent === label));
const click = async node => Promise.all((node.listeners.click || []).map(h => h({ preventDefault() { }, stopPropagation() { } })));
const change = node => (node.listeners.change || []).forEach(h => h());

const gapsData = (extra = {}) => ({
    rows: [], total: 0, sectionTotal: 0, page: 1,
    dispatchable: { issues: 0, hosts: 0 }, unassignableSection: { issues: 0, hosts: 0 }, notDispatched: { issues: 0, hosts: 0 },
    unassignableReasons: [], unseenHostGroups: [], poolGroups: [], canGrantAccess: true, ...extra
});
const state = (name, body) => ({ name, body, page: 1, rowsHost: null, loaded: false, guard: { next: () => 1, isCurrent: () => true } });

/** 等微任務跑完（落點裡有 await） */
const flush = () => new Promise(resolve => setTimeout(resolve, 0));

/** 像 loadGaps 一樣建三段並掛到文件上；派不出去段依資料畫原因與「這些問題」 */
function mountSections(e, data) {
    const built = {};
    for (const name of ['dispatchable', 'unassignable', 'notDispatched']) {
        built[name] = e.buildGapSection(name, data);
        document.body.appendChild(built[name].section);
    }
    e.renderUnassignableSummary(built.unassignable.state, data);
    return built;
}

const NO_VIS = gapsData({
    unassignableReasons: [{ reason: 'no_visibility', issues: 3, hosts: 7 }, { reason: 'all_paused', issues: 1, hosts: 2 }],
    unseenHostGroups: [{ groupId: 5, groupName: '機房A', hosts: 4, issues: 3 }, { groupId: 6, groupName: '機房B', hosts: 3, issues: 2 }],
    poolGroups: [{ userGroupId: 11, groupName: '值班池' }, { userGroupId: 12, groupName: '備援池' }]
});

const cases = {
    // 「不會派的原因」欄名帶說明：對照表裡的每一種原因各一行
    excludedHelpListsEveryReason() {
        const e = env();
        const column = e.gapColumns('notDispatched')[1];
        const header = column.renderHeader();
        assert.ok(header.textContent.includes('不會派的原因'));
        const labels = new Function(`${extractConst('EXCLUDED_LABELS')}\nreturn [...new Set(Object.values(EXCLUDED_LABELS))];`)();
        const lines = header.help.split('\n');
        assert.equal(lines.length, labels.length);
        labels.forEach((label, i) => assert.ok(lines[i].startsWith(`${label}：`) && lines[i].length > label.length + 5, lines[i]));
    },
    // 派不出去：同一個原因只出現一次，下面只寫下一步
    unassignableReasonAppearsOnce() {
        for (const canGrantAccess of [true, false]) {
            const e = env();
            const body = document.createElement('div');
            e.renderUnassignableSummary(state('unassignable', body), gapsData({
                canGrantAccess,
                unassignableReasons: [{ reason: 'no_pool', issues: 1, hosts: 1 }, { reason: 'all_paused', issues: 1, hosts: 2 }, { reason: 'no_visibility', issues: 1, hosts: 1 }]
            }));
            for (const phrase of ['沒有派工池成員', '全部暫停接單', '派工池成員都看不到這些主機'])
                assert.equal(text(body).split(phrase).length - 1, 1, `${phrase}：${text(body)}`);
            assert.ok(text(body).includes('派工池成員全部暫停接單'), text(body));
            assert.ok(!text(body).includes('派工池裡沒有任何成員'), text(body));
        }
    },
    // A4：同一個無人授權的主機群組只在「派不出去」段出現一次（不隨問題重複），三個問題牽涉到它也一樣
    unseenGroupAppearsOnceInUnassignableSection() {
        const e = env();
        const body = document.createElement('div');
        e.renderUnassignableSummary(state('unassignable', body), NO_VIS);
        const rows = flat(body).filter(n => n.dataset?.hostGroupId === '5');
        assert.equal(rows.length, 1);
        assert.ok(text(rows[0]).includes('機房A') && text(rows[0]).includes('4 台') && text(rows[0]).includes('3 個問題'));
        // 每個原因一組說明：no_visibility 的說明只出現一次
        assert.equal(text(body).split('派工池成員都看不到這些主機').length - 1, 1);
        assert.equal(flat(body).filter(n => n.dataset?.hostGroupId).length, 2, '兩個群組各一列');
    },

    // F12-2：有 Maintain＝每個群組旁有「授權給…」選單（列出派工池群組）與停用中的「授權」鈕，選了才啟用
    grantControlListsPoolGroupsAndEnablesOnSelect() {
        const e = env();
        const body = document.createElement('div');
        e.renderUnassignableSummary(state('unassignable', body), NO_VIS);
        const row = flat(body).find(n => n.dataset?.hostGroupId === '5');
        const select = flat(row).find(n => n.tagName === 'SELECT');
        assert.ok(select, '有授權選單');
        assert.deepEqual(select.children.map(o => o.textContent), ['授權給…', '值班池', '備援池']);
        const grant = buttonsOf(row, '授權')[0];
        assert.equal(grant.disabled, true);
        select.value = '11';
        change(select);
        assert.equal(grant.disabled, false);
    },

    // F12-2：授權＝確認框寫出群組與台數 → PUT 授權 grant 該群組 → 整頁重算（該組消失、可派增加由重算決定）
    async grantConfirmsPutsAndReloadsGaps() {
        const e = env();
        const body = document.createElement('div');
        e.renderUnassignableSummary(state('unassignable', body), NO_VIS);
        const row = flat(body).find(n => n.dataset?.hostGroupId === '5');
        const select = flat(row).find(n => n.tagName === 'SELECT');
        select.value = '12'; change(select);
        await click(buttonsOf(row, '授權')[0]);
        assert.equal(e.log.confirms.length, 1);
        assert.ok(e.log.confirms[0].message.includes('機房A') && e.log.confirms[0].message.includes('備援池') && e.log.confirms[0].message.includes('4 台'));
        assert.equal(e.log.confirms[0].confirmVariant, 'primary');
        assert.deepEqual(e.log.puts, [{ url: '/api/admin/access/12', body: { grant: [5], revoke: [] } }]);
        assert.equal(e.log.gapReloads, 1, '授權後整頁重算');
        assert.equal(e.log.reminderLoads, 1, '上方提醒跟著更新');
        assert.equal(e.log.toasts[0].kind, 'success');
    },

    // F12-2：按「取消」不授權也不重算
    async grantCancelDoesNothing() {
        const e = env({ confirm: false });
        const body = document.createElement('div');
        e.renderUnassignableSummary(state('unassignable', body), NO_VIS);
        const row = flat(body).find(n => n.dataset?.hostGroupId === '6');
        const select = flat(row).find(n => n.tagName === 'SELECT');
        select.value = '11'; change(select);
        await click(buttonsOf(row, '授權')[0]);
        assert.equal(e.log.puts.length, 0);
        assert.equal(e.log.gapReloads ?? 0, 0);
    },

    // 沒有 Maintain＝沒有選單、授權鈕與連結（進不去群組與授權頁），改請洽系統管理員；兩版提示都不指到那一頁
    noMaintainShowsContactAdminWithoutLink() {
        const e = env();
        const body = document.createElement('div');
        e.renderUnassignableSummary(state('unassignable', body), { ...NO_VIS, canGrantAccess: false });
        const row = flat(body).find(n => n.dataset?.hostGroupId === '5');
        assert.equal(flat(row).filter(n => n.tagName === 'SELECT').length, 0);
        assert.equal(buttonsOf(row, '授權').length, 0);
        assert.equal(flat(body).filter(n => n.tagName === 'A').length, 0, '沒有 Maintain 不給連結');
        assert.ok(text(body).includes('請洽系統管理員'));
        assert.ok(!text(body).includes('群組與授權'));
        const withMaintain = document.createElement('div');
        e.renderUnassignableSummary(state('unassignable', withMaintain), { ...NO_VIS, unassignableReasons: [{ reason: 'no_pool', issues: 1, hosts: 1 }] });
        assert.ok(text(withMaintain).includes('群組與授權'), '有 Maintain 的 no_pool 提示維持指到群組與授權');
        const noPool = document.createElement('div');
        e.renderUnassignableSummary(state('unassignable', noPool), { ...NO_VIS, canGrantAccess: false, unassignableReasons: [{ reason: 'no_pool', issues: 1, hosts: 1 }] });
        assert.ok(text(noPool).includes('請洽系統管理員') && !text(noPool).includes('群組與授權'));
    },

    // 全部暫停接單：下一步依有沒有維護權限分兩種說法
    allPausedHintPointsToUsersPage() {
        for (const [canGrantAccess, expected] of [
            [true, '到「系統管理 > 使用者」，取消派工池成員的「暫停接單」。'],
            [false, '請洽系統管理員，到「使用者」頁取消派工池成員的「暫停接單」。']]) {
            const e = env();
            const body = document.createElement('div');
            e.renderUnassignableSummary(state('unassignable', body), gapsData({
                canGrantAccess, unassignableReasons: [{ reason: 'all_paused', issues: 1, hosts: 2 }]
            }));
            assert.ok(flat(body).some(n => n.textContent === expected), text(body));
        }
    },

    // F12-2 邊界：沒有任何派工池群組時，有 Maintain 也只給連結與說明
    noPoolGroupsShowsExplanationAndLink() {
        const e = env();
        const body = document.createElement('div');
        e.renderUnassignableSummary(state('unassignable', body), { ...NO_VIS, poolGroups: [] });
        const row = flat(body).find(n => n.dataset?.hostGroupId === '5');
        assert.equal(flat(row).filter(n => n.tagName === 'SELECT').length, 0);
        assert.ok(text(row).includes('沒有可授權的派工池群組'));
        assert.ok(flat(row).some(n => n.tagName === 'A' && n.href === '/lf/admin/groups'));
    },

    // A3：0 個可派時第一段顯示空狀態文字（有資料時不顯示）
    emptyDispatchableShowsEmptyText() {
        const e = env();
        const body = document.createElement('div');
        e.renderGapSectionBody(state('dispatchable', body), gapsData());
        assert.equal(e.log.empties.length, 1);
        assert.equal(e.log.empties[0].title, '目前沒有可以派的問題');
        assert.equal(e.log.tables.length, 0);
    },

    // A3 邊界：有可派問題＝表格列數等於問題數、不顯示空狀態
    nonEmptyDispatchableRendersTableWithoutEmptyText() {
        const e = env();
        const body = document.createElement('div');
        const rows = [
            { source: 'disk', eventId: 153, issueLabel: 'disk 153', suggested: [{ name: '王小明', hosts: 3, willCreate: true }] },
            { source: 'ntfs', eventId: 55, issueLabel: 'ntfs 55', suggested: [{ name: '李小華', hosts: 2, willCreate: false }] }
        ];
        e.renderGapSectionBody(state('dispatchable', body), gapsData({ rows, sectionTotal: 2, total: 2 }));
        assert.equal(e.log.empties.length, 0);
        assert.equal(e.log.tables[0].trs.length, 2);
        // 可派台數＝建議處理人台數加總（不是缺口台數）
        assert.equal(e.log.tables[0].trs[0].children[1].textContent, '3');
    },

    // A5：可派段每列有「派這個問題」（具 Assign）；按下帶該列的來源與事件編號進單題派工；沒有 Assign 時整欄不出現
    async perRowButtonOnlyWithAssign() {
        const withAssign = env();
        const cols = withAssign.gapColumns('dispatchable');
        assert.equal(cols.length, 4);
        const row = { source: 'disk', eventId: 153, issueLabel: 'disk 153', suggested: [] };
        const btn = cols[3].render(row);
        assert.equal(btn.textContent, '派這個問題');
        assert.ok(btn.className.includes('btn-outline-primary'));

        const noAssign = env({ canAssign: false });
        assert.equal(noAssign.gapColumns('dispatchable').length, 3);
        assert.equal(noAssign.gapColumns('unassignable').length, 2);
        assert.equal(noAssign.gapColumns('notDispatched').length, 2);
    },

    // F12-3：單題派工＝先預覽（帶來源與事件編號）→ 確認框列出「將建立／併入 N 張單、每人 M 台」→ 確認後同一個請求本體落盤
    async singleIssueDispatchPreviewsThenConfirmsThenPosts() {
        const preview = { createOrders: 2, mergeOrders: 1, hosts: 12, perHandler: [{ handlerId: 1, name: '王小明', hosts: 5 }, { handlerId: 2, name: '李小華', hosts: 7 }], unassigned: [], nothingToDispatch: false };
        const result = { createdOrders: 2, mergedOrders: 1, assignedMembers: 13, perHandler: preview.perHandler, failedGroups: [], nothingToDispatch: false };   // 同一台有兩顆感測器：成員比台數多
        const e = env({ preview, result });
        await e.runDispatch({ source: 'disk', eventId: 153, label: 'disk 153' });
        assert.deepEqual(e.log.posts.map(p => p.url), ['/api/work-orders/auto-dispatch/preview', '/api/work-orders/auto-dispatch']);
        const body = { from: '2026-11-18', to: '2026-11-24', source: 'disk', eventId: 153 };
        assert.deepEqual(e.log.posts[0].body, body);
        assert.deepEqual(e.log.posts[1].body, body, '預覽與落盤同一個請求本體');
        const message = e.log.confirms[0].message;
        assert.ok(message.includes('將建立 2 張單、併入 1 張單，共 12 台'), message);
        assert.ok(message.includes('王小明　5 台') && message.includes('李小華　7 台'), message);
        assert.ok(message.includes('disk 153'));
        assert.equal(e.log.confirms[0].confirmVariant, 'primary');
        assert.equal(e.log.toasts[0].message, '已建立 2 張、併入 1 張，共 12 台', '與確認框同一個數字與單位');
        assert.equal(e.log.gapReloads, 1);
        assert.equal(e.log.reminderLoads, 1, '上方提醒的「可派未派」跟著更新');
    },

    // 整頁立即派工：請求本體不帶問題；確認框同樣列摘要
    async wholePageDispatchOmitsIssueAndShowsSummary() {
        const preview = { createOrders: 5, mergeOrders: 0, hosts: 9, perHandler: [{ handlerId: 1, name: '王小明', hosts: 9 }], unassigned: [{ reason: 'no_visibility', hosts: 4 }], nothingToDispatch: false };
        const e = env({ preview, result: { createdOrders: 5, mergedOrders: 0, assignedMembers: 10, perHandler: preview.perHandler, failedGroups: [] } });
        await e.runDispatch(null);
        assert.deepEqual(e.log.posts[0].body, { from: '2026-11-18', to: '2026-11-24' });
        const message = e.log.confirms[0].message;
        assert.ok(message.includes('將建立 5 張單、併入 0 張單，共 9 件'));
        assert.ok(message.includes('另有派不出去的：派工池成員都看不到這些主機 4 件'), message);
        assert.equal(e.log.confirms[0].title, '立即派工');
        assert.equal(e.log.toasts[0].message, '已建立 5 張、併入 0 張，共 9 件');
    },

    // CU-6：預覽就沒有可派項目＝不開確認框、不落盤，直接提示訊息並重算
    async previewNothingToDispatchShowsMessageWithoutConfirm() {
        const preview = { createOrders: 0, mergeOrders: 0, hosts: 0, perHandler: [], unassigned: [], nothingToDispatch: true, message: '沒有需要派的項目（可能剛由其他人派出）' };
        const e = env({ preview });
        for (const tab of ['active', 'load', 'muted']) e.loadedTabs.add(tab);
        await e.runDispatch(null);
        assert.deepEqual([...e.loadedTabs], ['muted'], '進行中清單與負載看板下次切過去要重讀');
        assert.equal(e.log.confirms.length, 0);
        assert.deepEqual(e.log.posts.map(p => p.url), ['/api/work-orders/auto-dispatch/preview']);
        assert.deepEqual(e.log.toasts, [{ message: '沒有需要派的項目（可能剛由其他人派出）', kind: 'info' }]);
        assert.equal(e.log.gapReloads, 1);
        assert.equal(e.log.reminderLoads, 1, '別人剛派完：上方提醒跟著更新');
    },

    // CU-6：預覽有、落盤時被別人先派完＝結果零成員，訊息是同一句、不是「已建立 0 張」
    async resultNothingToDispatchShowsMessageNotZeroCounts() {
        const preview = { createOrders: 1, mergeOrders: 0, hosts: 3, perHandler: [{ handlerId: 1, name: '王小明', hosts: 3 }], unassigned: [], nothingToDispatch: false };
        const result = { createdOrders: 0, mergedOrders: 0, assignedMembers: 0, failedGroups: [], nothingToDispatch: true, message: '沒有需要派的項目（可能剛由其他人派出）' };
        const e = env({ preview, result });
        await e.runDispatch(null);
        assert.equal(e.log.toasts.length, 1);
        assert.equal(e.log.toasts[0].message, '沒有需要派的項目（可能剛由其他人派出）');
        assert.ok(!e.log.toasts[0].message.includes('已建立'));
        assert.equal(e.log.toasts[0].kind, 'info');
    },

    // 取消確認框：不落盤、不重算
    async cancelledConfirmDoesNotDispatch() {
        const preview = { createOrders: 1, mergeOrders: 0, hosts: 3, perHandler: [], unassigned: [], nothingToDispatch: false };
        const e = env({ preview, confirm: false });
        await e.runDispatch({ source: 'disk', eventId: 153, label: 'disk 153' });
        assert.deepEqual(e.log.posts.map(p => p.url), ['/api/work-orders/auto-dispatch/preview']);
        assert.equal(e.log.toasts.length, 0);
        assert.equal(e.log.gapReloads ?? 0, 0);
    },

    // 部分失敗：warning 並寫出失敗組數
    resultNoteReportsFailedGroups() {
        const e = env();
        const note = e.dispatchResultNote({ createdOrders: 1, mergedOrders: 0, assignedMembers: 5, perHandler: [{ hosts: 4 }], daySyncPendingCases: 2, failedGroups: [{}, {}], nothingToDispatch: false }, null);
        assert.equal(note.kind, 'warning');
        assert.equal(note.message, '已建立 1 張、併入 0 張，共 4 件，逐日同步在背景完成，2 組失敗');
    },

    // CU-9：頁籤數字只走輕量計數端點（不讀整份問題負責清單）
    async mutedCountUsesLightEndpointOnly() {
        const e = env();
        await e.loadMutedCount();
        assert.deepEqual(e.log.gets, ['/api/admin/issue-owners/muted-count']);
        assert.equal(e.args.mutedTabItem.querySelector().textContent, '靜音中（3）');
    },

    // CU-9：停在「進行中」頁籤（載入頁籤＝只載入進行中清單）時不送問題負責清單的請求；點到「靜音中」才載入
    async activeTabNeverRequestsIssueOwnerList() {
        const e = env();
        await e.loadTab('active');
        assert.deepEqual(e.log.guardLoads, ['loadActive']);
        assert.equal(e.log.gets.some(u => u === '/api/admin/issue-owners'), false);
        await e.loadTab('muted');
        assert.deepEqual(e.log.guardLoads, ['loadActive', 'loadMuted']);
    },

    // CU-9：init 本身不再呼叫整份清單（fetchMutedIssues 只由「靜音中」頁籤的載入使用）
    initDoesNotFetchMutedIssueList() {
        const init = extract(source, 'async function init(');
        assert.ok(!init.includes('fetchMutedIssues('), 'init 不得載入整份靜音清單');
        assert.ok(init.includes('loadMutedCount('), 'init 用輕量計數');
    },

    // CU-2（畫面）：不再自動派工預設收合、展開才載入，標頭只有輕量計數
    async dismissedIsCollapsedAndLoadsOnFirstExpand() {
        const e = env();
        e.setupDismissedToggle();
        const toggle = e.args.dismissedToggleSlot.children[0];
        assert.equal(toggle.getAttribute('aria-expanded'), 'false');
        assert.ok(e.args.dismissedBody.classList.contains('d-none'), '預設收合');
        await e.loadDismissedCount();
        assert.equal(e.args.dismissedCountEl.textContent, '共 2 個問題、5 台');
        assert.equal(e.log.loads, 0, '收合時不載入清單');
        await click(toggle);
        assert.equal(e.log.loads, 1, '展開才載入');
        assert.equal(e.getDismissedOpen(), true);
    },

    // 待派的「不再打擾」台數連結：展開清單並捲到該區
    openDismissedExpandsAndScrolls() {
        const e = env();
        e.setupDismissedToggle();
        const toggle = e.args.dismissedToggleSlot.children[0];
        toggle.click = () => (toggle.listeners.click || []).forEach(h => h({ stopPropagation() { } }));   // 替身沒有 click()
        e.openDismissed();
        assert.equal(e.getDismissedOpen(), true);
        assert.equal(e.log.scrolled, true);
    },

    // C-v3／C-v12：?section= 只認三個段名，其他值與沒帶一樣
    landingTargetOnlyAcceptsSectionNames() {
        const e = env();
        assert.equal(e.gapLandingTarget('?section=unassignable'), 'unassignable');
        assert.equal(e.gapLandingTarget('?section=dispatchable'), 'dispatchable');
        assert.equal(e.gapLandingTarget('?section=notDispatched'), 'notDispatched');
        assert.equal(e.gapLandingTarget('?section=gaps'), null);
        assert.equal(e.gapLandingTarget('?section='), null);
        assert.equal(e.gapLandingTarget(''), null);
    },

    // C-v1：落到派不出去——段展開、「這些問題」載入、捲到段標頭、焦點在段標題；做完清掉（只生效一次）
    async landingOnUnassignableExpandsLoadsScrollsAndFocuses() {
        const e = env();
        const built = mountSections(e, NO_VIS);
        e.setPendingLanding('unassignable');
        e.consumeGapLanding();
        await flush();
        const target = built.unassignable;
        assert.deepEqual(e.log.rowLoads, ['unassignable']);
        assert.equal(target.state.rowsToggle.getAttribute('aria-expanded'), 'true');
        assert.equal(target.section.scrolledWith.block, 'start');
        assert.equal(target.state.title.focused, true);
        assert.equal(target.state.title.getAttribute('tabindex'), '-1');
        assert.equal(e.getPendingLanding(), null);
        assert.equal(built.dispatchable.section.scrolledWith, undefined);
    },

    // C-v2：落到可以派——捲到可以派段，不載入派不出去的清單
    async landingOnDispatchableScrollsOnlyThere() {
        const e = env();
        const built = mountSections(e, NO_VIS);
        e.setPendingLanding('dispatchable');
        e.consumeGapLanding();
        await flush();
        assert.equal(built.dispatchable.section.scrolledWith.block, 'start');
        assert.deepEqual(e.log.rowLoads, []);
    },

    // 重查途中舊清單還在畫面上：這時點「看待派」要等新清單到了才落點，落在舊的上面，新清單一到就白做了
    async landingDuringReloadWaitsForNewList() {
        const e = env();
        document.body.appendChild(e.args.gapsContainer);
        e.log.gapsResponse = Promise.resolve(NO_VIS);
        await e.reloadGaps();
        const old = e.sections.unassignable;
        let respond;
        e.log.gapsResponse = new Promise(resolve => { respond = resolve; });
        const reloading = e.reloadGaps();
        e.requestGapLanding('unassignable', '/lf/work-orders?section=unassignable#gaps');
        await flush();
        assert.equal(old.section.scrolledWith, undefined, '不能落在即將被換掉的清單上');
        assert.equal(e.getPendingLanding(), 'unassignable');
        respond(NO_VIS);
        await reloading;
        await flush();
        const fresh = e.sections.unassignable;
        assert.notEqual(fresh, old);
        assert.equal(fresh.rowsToggle.getAttribute('aria-expanded'), 'true');
        assert.equal(fresh.section.scrolledWith.block, 'start');
        assert.equal(fresh.title.focused, true);
        assert.equal(e.getPendingLanding(), null);
    },

    // C-v3：沒有待處理的落點時什麼都不做
    async noLandingWithoutTarget() {
        const e = env();
        const built = mountSections(e, NO_VIS);
        e.consumeGapLanding();
        await flush();
        assert.equal(built.unassignable.section.scrolledWith, undefined);
        assert.deepEqual(e.log.rowLoads, []);
    },

    // C-v4：只生效一次——落點後使用者收合該段，再次重載（consume）不會被重新展開或捲動
    async landingHappensOnlyOnce() {
        const e = env();
        const built = mountSections(e, NO_VIS);
        e.setPendingLanding('unassignable');
        e.consumeGapLanding();
        await flush();
        built.unassignable.state.toggle.click();   // 使用者收合
        assert.equal(built.unassignable.state.open, false);
        delete built.unassignable.section.scrolledWith;
        e.consumeGapLanding();
        await flush();
        assert.equal(built.unassignable.state.open, false);
        assert.equal(built.unassignable.section.scrolledWith, undefined);
    },

    // C-2b：提醒區還沒載入完時先不捲，載入完才捲
    async landingWaitsForReminders() {
        const e = env();
        const built = mountSections(e, NO_VIS);
        let release;
        e.setRemindersReady(new Promise(resolve => { release = resolve; }));
        e.setPendingLanding('unassignable');
        e.consumeGapLanding();
        await flush();
        assert.equal(built.unassignable.section.scrolledWith, undefined, '提醒區未到前不得捲動');
        release();
        await flush();
        assert.equal(built.unassignable.section.scrolledWith.block, 'start');
    },

    // C-v14：減少動態效果時直接跳到定位，否則平滑捲動
    async reducedMotionJumpsInstead() {
        for (const [reduceMotion, behavior] of [[true, 'auto'], [false, 'smooth']]) {
            const e = env({ reduceMotion });
            const built = mountSections(e, NO_VIS);
            e.setPendingLanding('unassignable');
            e.consumeGapLanding();
            await flush();
            assert.equal(built.unassignable.section.scrolledWith.behavior, behavior);
        }
    },

    // C-v15：目標段為 0 時照樣捲過去、不送清單請求、段內是既有的「沒有…」；段沒建立（待派太多）時不擲例外
    async zeroTargetSectionScrollsWithoutRowRequest() {
        const e = env();
        const built = mountSections(e, gapsData());
        e.setPendingLanding('unassignable');
        e.consumeGapLanding();
        await flush();
        assert.deepEqual(e.log.rowLoads, []);
        assert.ok(text(built.unassignable.state.body).includes('沒有派不出去的問題。'));
        assert.equal(built.unassignable.section.scrolledWith.block, 'start');

        const none = env();
        none.setPendingLanding('unassignable');
        none.consumeGapLanding();   // 沒有任何段：不擲例外、落點留著等段建立
        await flush();
        assert.equal(none.getPendingLanding(), 'unassignable');
    },

    // 補充契約：已在待派頁籤時點提醒區連結——同步網址並立即落點；在別的頁籤——切到待派、落點留給載入接手
    async sameTabReminderClickLandsImmediately() {
        const e = env({ activeTab: 'gaps' });
        const built = mountSections(e, NO_VIS);
        e.requestGapLanding('unassignable', '/lf/work-orders?section=unassignable#gaps');
        await flush();
        assert.equal(e.log.replaced, '/lf/work-orders?section=unassignable#gaps');
        assert.equal(built.unassignable.section.scrolledWith.block, 'start');
        assert.equal(e.log.shown, undefined);

        const other = env({ activeTab: 'active' });
        other.requestGapLanding('unassignable', '/lf/work-orders?section=unassignable#gaps');
        assert.equal(other.log.shown, 'gaps');
        assert.equal(other.getPendingLanding(), 'unassignable');
    },

    // C-v9：沒有 Assign、沒有 Maintain 的檢視者——落點行為相同，段內文字照角色分流（請洽系統管理員、沒有授權選單）
    async landingIsSameForViewerWithoutCapabilities() {
        const e = env({ canAssign: false });
        const data = { ...NO_VIS, canGrantAccess: false };
        const built = mountSections(e, data);
        e.setPendingLanding('unassignable');
        e.consumeGapLanding();
        await flush();
        assert.deepEqual(e.log.rowLoads, ['unassignable']);
        assert.equal(built.unassignable.section.scrolledWith.block, 'start');
        assert.equal(built.unassignable.state.title.focused, true);
        assert.ok(text(built.unassignable.state.body).includes('請洽系統管理員'));
        assert.equal(flat(built.unassignable.state.body).filter(n => n.tagName === 'SELECT').length, 0);
    },

    // 自查補：進站落點只在頁面開在待派頁籤時生效（換到別頁籤再重新整理，網址仍留著 section）
    initialLandingOnlyOnGapsTab() {
        const e = env();
        assert.equal(e.initialGapLanding({ search: '?section=unassignable', hash: '#gaps' }), 'unassignable');
        assert.equal(e.initialGapLanding({ search: '?section=unassignable', hash: '#active' }), null);
        assert.equal(e.initialGapLanding({ search: '?section=unassignable', hash: '' }), null);
        assert.equal(e.initialGapLanding({ search: '?section=bogus', hash: '#gaps' }), null);
    },

    // 自查補：提醒區連結——一般點擊由頁面接手落點；Ctrl／⌘／Shift／Alt 或非主鍵是另開分頁，交給瀏覽器；不帶落點段的連結照常導覽
    async reminderClickRespectsNewTabModifiers() {
        const make = (href, extra = {}) => {
            const ev = { button: 0, ctrlKey: false, metaKey: false, shiftKey: false, altKey: false, defaultPrevented: false, ...extra,
                target: { closest: () => ({ href }) } };
            ev.preventDefault = () => { ev.defaultPrevented = true; };
            return ev;
        };
        for (const modifier of [{ ctrlKey: true }, { metaKey: true }, { shiftKey: true }, { altKey: true }, { button: 1 }]) {
            const e = env();
            const ev = make('http://lf.local/lf/work-orders?section=unassignable#gaps', modifier);
            e.handleReminderLinkClick(ev);
            assert.equal(ev.defaultPrevented, false, JSON.stringify(modifier));
            assert.equal(e.log.replaced, undefined);
        }
        const plain = env();
        const ev = make('http://lf.local/lf/work-orders?section=unassignable#gaps');
        plain.handleReminderLinkClick(ev);
        assert.equal(ev.defaultPrevented, true);
        assert.equal(plain.log.replaced, '/lf/work-orders?section=unassignable#gaps');

        const other = env();
        const ev2 = make('http://lf.local/lf/work-orders?status=escalated');
        other.handleReminderLinkClick(ev2);
        assert.equal(ev2.defaultPrevented, false);
        const ev3 = make('http://lf.local/lf/work-orders/17');
        other.handleReminderLinkClick(ev3);
        assert.equal(ev3.defaultPrevented, false);
    },

    // C-v5：可以派為 0、下方還有問題 → 一行說明（只提不為 0 的段），不畫大型空狀態；段仍展開
    emptyDispatchableWithOthersShowsOneLine() {
        const onlyUnassignable = env();
        const body = document.createElement('div');
        onlyUnassignable.renderGapSectionBody(state('dispatchable', body), gapsData({ unassignableSection: { issues: 10, hosts: 24 } }));
        assert.equal(onlyUnassignable.log.empties.length, 0);
        const line = flat(body).find(n => n.dataset && 'gapEmptyLine' in n.dataset);
        assert.equal(text(line), '期間內沒有可以派的問題；派不出去 10 個在下方。');

        const onlyNotDispatched = env();
        const body2 = document.createElement('div');
        onlyNotDispatched.renderGapSectionBody(state('dispatchable', body2), gapsData({ notDispatched: { issues: 18, hosts: 18 } }));
        assert.equal(onlyNotDispatched.log.empties.length, 0);
        assert.equal(text(flat(body2).find(n => n.dataset && 'gapEmptyLine' in n.dataset)), '期間內沒有可以派的問題；不會派 18 個在下方。');

        const both = env();
        const body3 = document.createElement('div');
        both.renderGapSectionBody(state('dispatchable', body3), gapsData({ unassignableSection: { issues: 10, hosts: 24 }, notDispatched: { issues: 18, hosts: 18 } }));
        assert.equal(text(flat(body3).find(n => n.dataset && 'gapEmptyLine' in n.dataset)), '期間內沒有可以派的問題；派不出去 10 個、不會派 18 個在下方。');
    },

    // C-v16：派工池沒有成員——有 Maintain 給「群組與授權」連結，沒有 Maintain 不給
    noPoolOffersGroupsLinkOnlyWithMaintain() {
        const data = gapsData({ unassignableReasons: [{ reason: 'no_pool', issues: 10, hosts: 24 }] });
        const e = env();
        const body = document.createElement('div');
        e.renderUnassignableSummary(state('unassignable', body), data);
        assert.ok(flat(body).some(n => n.tagName === 'A' && n.href === '/lf/admin/groups' && n.textContent === '到「群組與授權」設定'));

        const viewer = env();
        const body2 = document.createElement('div');
        viewer.renderUnassignableSummary(state('unassignable', body2), { ...data, canGrantAccess: false });
        assert.ok(!flat(body2).some(n => n.tagName === 'A'));
        assert.ok(text(body2).includes('請洽系統管理員'));
    },

    // 換頁或展開讀取失敗：清單要換成說明與「重試」，不能停在舊的一頁不能按，也不能讓較早的失敗蓋掉較新的結果
    async gapSectionFailureOffersRetry() {
        for (const name of ['reloadDispatchable', 'loadGapSectionRows']) {
            const gates = [], drawn = [], errors = [];
            const guard = (() => { let n = 0; return { next: () => ++n, isCurrent: v => v === n }; })();
            const run = new Function('showRangeProblem', 'gapsFromInput', 'gapsToInput', 'document', 'renderLoading', 'renderError', 'fetchSectionPage', 'renderGapSectionRows',
                `${extract(source, 'async function loadGapSectionRows(')}\n${extract(source, 'async function reloadDispatchable(')}\nreturn ${name};`)(
                () => false, {}, {}, null, () => { }, (host, options) => errors.push({ host, options }),
                () => new Promise((resolve, reject) => gates.push({ resolve, reject })), (_, data) => drawn.push(data));
            const target = { guard, name: 'dispatchable', rowsHost: { isConnected: true }, body: {} };

            const failed = run(target);
            gates[0].reject(new Error('x'));
            await failed;
            assert.equal(errors.length, 1, `${name} 失敗要有說明`);
            assert.equal(errors[0].host, target.rowsHost);
            const retried = errors[0].options.onRetry();
            gates[1].resolve({ page: 2 });
            await retried;
            assert.deepEqual(drawn, [{ page: 2 }], `${name} 按重試要重查`);

            const older = run(target), newer = run(target);
            gates[3].resolve({ page: 3 });
            await newer;
            gates[2].reject(new Error('x'));
            await older;
            assert.equal(errors.length, 1, `${name} 較早的失敗不能蓋掉較新的結果`);
        }
    },

    // 不會派段：預設收合；各段的標題列與統計文字
    sectionStatsText() {
        const e = env();
        const { section } = e.buildGapSection('notDispatched', gapsData({ notDispatched: { issues: 12, hosts: 329 } }));
        assert.ok(text(section).includes('不會派'));
        assert.ok(text(section).includes('12 個問題、329 件'));
        const body = flat(section).find(n => n.id === 'wo-gaps-section-notDispatched');
        assert.ok(body.classList.contains('d-none'), '不會派預設收合');
        const open = e.buildGapSection('dispatchable', gapsData({ dispatchable: { issues: 0, hosts: 0 } }));
        assert.ok(text(open.section).includes('0 個問題'));
        assert.ok(!flat(open.section).find(n => n.id === 'wo-gaps-section-dispatchable').classList.contains('d-none'), '可以派預設展開');
    }
};

const name = process.argv[2];
if (!name) {
    console.log(Object.keys(cases).join('\n'));
    process.exit(0);
}
assert(cases[name], `未知案例：${name}`);
await cases[name]();
console.log(`PASS ${name}`);
