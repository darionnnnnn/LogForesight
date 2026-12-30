/**
 * 稽核紀錄（docs/WEB-SPEC.md §9.11）。
 *
 * summary 由後端在寫入當下組成人話，這裡直接顯示——
 * 前端不從 detailJson 反推敘述（那份規則只該存在一處）。
 */

import { api } from '../core/api.js';
import { renderTable, renderLoading, renderEmpty, renderPager, loadPageSize, guardLoad, searchableUserSelect } from '../core/ui.js';
import { formatDateTime, formatUserName, toLocalDateString } from '../core/format.js';
import { createSeqGuard } from '../core/async-guards.js';
import { showRangeProblem, RANGE_BLOCKED } from '../core/date-range.js';
import { disclosure, roleText } from '../core/elements.js';
import { compareText } from '../core/collation.js';
import { watchChanges } from '../core/motion.js';
import { registerAiPage } from '../core/ai-assistant.js';

const RESULT_META = {
    ok: { text: '成功', variant: 'light' },
    denied: { text: '被拒', variant: 'danger' },
    failed: { text: '失敗', variant: 'warning' }
};

let currentPage = 1;
let pageSize = loadPageSize('audit');
let sort = { key: 'occurredAt', dir: 'desc' };   // 稽核頁原本恆為新到舊，維持同一預設
let lastResult = null;
let accounts = [];         // 帳號條件的選項；讀不到時為空，網址帶入的帳號仍以編號顯示
const searchGuard = createSeqGuard();   // 連點篩選／換頁時，慢的舊回應不得蓋掉新結果
let aiPage;

async function init() {
    await Promise.all([loadActionOptions(), loadAccounts()]);
    applyUrlToForm();
    // 條件的選項到齊才開放由對話帶入
    aiPage = registerAiPage({ getQuery: () => location.search, applyQuery });
    // 清單查詢另記一次 guardLoad：選項載入中使用者已按過「套用」時，「最新一次」以查詢送出的先後為準
    await reload();
}

/** 「隱藏登入成功與登出」送出的排除動作；同時指定了動作時，後端以指定的動作為準 */
const HIDDEN_LOGIN_ACTIONS = 'login,logout';

/** 會影響查詢結果的網址參數；只有一個都沒帶時才套用預設檢視 */
const CONDITION_PARAMS = ['from', 'to', 'userId', 'actions', 'result', 'excludeActions'];

/**
 * 網址 → 表單，整組取代（§8.4 下鑽、重新整理、整組套用都走這裡）。
 * 預設檢視（近 7 天、隱藏登入成功與登出）只在沒帶條件進來時套用：帶條件的連結要照連結指定的範圍顯示。
 * 「不限日期」以空的 from／to 寫在網址上，與沒帶條件分得開。
 */
function applyUrlToForm() {
    const params = new URLSearchParams(location.search);
    const useDefaults = !CONDITION_PARAMS.some(key => params.has(key));

    const weekAgo = new Date();
    weekAgo.setDate(weekAgo.getDate() - 6);
    // 本地日期（S12）：toISOString() 取的是 UTC 日期，台灣（UTC+8）凌晨 0~8 點呼叫會少算一天
    document.getElementById('audit-from').value = useDefaults ? toLocalDateString(weekAgo) : params.get('from') ?? '';
    document.getElementById('audit-to').value = useDefaults ? toLocalDateString(new Date()) : params.get('to') ?? '';
    document.getElementById('audit-hide-logins').checked = useDefaults || params.get('excludeActions') === HIDDEN_LOGIN_ACTIONS;
    document.getElementById('audit-result').value = params.get('result') ?? '';
    renderAccountFilter(params.get('userId') ?? '');

    const wanted = (params.get('actions') ?? '').split(',');
    for (const option of document.getElementById('audit-actions').options) option.selected = wanted.includes(option.value);

    currentPage = Number(params.get('page')) || 1;
    sort = { key: 'occurredAt', dir: params.get('dir') === 'asc' ? 'asc' : 'desc' };
    updateDeniedButtonState();
}

/** 目前表單的條件，參數名與 API 相同；日期一律寫入，空字串代表使用者選了不限 */
function conditionParams() {
    const params = new URLSearchParams();
    params.set('from', document.getElementById('audit-from').value);
    params.set('to', document.getElementById('audit-to').value);

    const userId = accountValue();
    if (userId) params.set('userId', userId);

    const actions = Array.from(document.getElementById('audit-actions').selectedOptions).map(o => o.value);
    if (actions.length) params.set('actions', actions.join(','));
    if (document.getElementById('audit-hide-logins').checked) params.set('excludeActions', HIDDEN_LOGIN_ACTIONS);

    const result = document.getElementById('audit-result').value;
    if (result) params.set('result', result);
    return params;
}

/**
 * 以查詢字串（不含問號，參數名與本頁網址相同）整組取代目前的條件並重新查詢；空字串＝回到預設檢視。
 */
function applyQuery(query) {
    const flashChanges = watchChanges(document.querySelectorAll('#audit-filter > div'));
    history.replaceState(null, '', query ? `?${query}` : location.pathname);
    applyUrlToForm();
    // 之前搜尋動作時藏起來的選項要放回來，才看得到這次選了哪些
    document.getElementById('audit-actions-search').value = '';
    applyAuditActionSearch(document.getElementById('audit-actions'), '');
    flashChanges();
    return reload();
}

/** 帳號條件的選項：停用的帳號也列出，離職的人做過什麼正是稽核要查的 */
async function loadAccounts() {
    try {
        const users = await api.get('/api/admin/users', { silent: true });
        accounts = users
            .map(u => ({ userId: u.userId, account: u.account, displayName: u.displayName, active: true, badges: u.active ? [] : ['已停用'] }))
            .sort((a, b) => compareText(a.displayName, b.displayName));
    } catch {
        accounts = [];   // 其他條件照常可用；帳號欄只剩「全部」
    }
}

/** 重畫帳號欄並選好指定的帳號。清單裡沒有的編號也保留成一個選項，條件不會被悄悄丟掉 */
function renderAccountFilter(selectedId) {
    const known = !selectedId || accounts.some(u => String(u.userId) === selectedId);
    const options = known ? accounts : [...accounts, { userId: selectedId, displayName: `帳號 #${selectedId}`, account: '', active: true, badges: [] }];
    const { element, select } = searchableUserSelect(options, { selectedId: selectedId || null, includeNone: true, noneLabel: '全部' });
    select.id = 'audit-account';
    select.setAttribute('aria-label', '帳號');
    document.getElementById('audit-account-field').replaceChildren(element);
}

function accountValue() {
    return document.getElementById('audit-account')?.value ?? '';
}

/**
 * 動作分組（純前端，依代碼前綴；前一組先比對）：沒命中任何前綴的新動作歸「其他」，不會因為對照表沒更新而消失。
 * 分組只影響下拉的呈現，動作代碼與名稱仍由後端對照表提供。
 */
const ACTION_GROUPS = [
    ['身分與存取', /^(login|logout|session_|access_|perm_)/],
    ['處理與交辦', /^(handling_|issue_bulk_close|work_order_|escalation_)/],
    ['問題、規則與靜音', /^(rule_|suppress_|issue_)/],
    ['使用者、主機與群組', /^(user_|host_|group_)/],
    ['匯入與資料來源', /^(import_|netiq_|sentinel_)/],
    ['PRTG', /^(prtg_|calibration_)/],
    ['排程與系統', /^(schedule_|settings_|health_|run_|ai_)/]
];
const OTHER_GROUP = '其他';

/** 把 { 代碼: 名稱 } 分成 [{ label, entries: [[代碼, 名稱]] }]；組內依名稱排序、沒有項目的組不出現，「其他」固定在最後 */
export function groupAuditActions(actions) {
    const buckets = new Map([...ACTION_GROUPS.map(([label]) => label), OTHER_GROUP].map(label => [label, []]));
    for (const [code, name] of Object.entries(actions || {})) {
        const group = ACTION_GROUPS.find(([, pattern]) => pattern.test(code));
        buckets.get(group ? group[0] : OTHER_GROUP).push([code, name]);
    }
    return [...buckets]
        .filter(([, entries]) => entries.length > 0)
        .map(([label, entries]) => ({ label, entries: entries.sort((a, b) => a[1].localeCompare(b[1], 'zh-Hant')) }));
}

/** 搜尋比對：名稱或代碼包含關鍵字（不分大小寫）；沒輸入關鍵字全部符合 */
export function auditActionMatches(code, name, query) {
    const q = String(query || '').trim().toLowerCase();
    return q === '' || String(name).toLowerCase().includes(q) || String(code).toLowerCase().includes(q);
}

/**
 * 依關鍵字顯示／隱藏下拉的選項與分組標題：已勾選的選項一律保留（搜尋時不能讓人看不到自己選了什麼），
 * 整組都隱藏時連分組標題一起隱藏。
 */
export function applyAuditActionSearch(select, query) {
    for (const group of Array.from(select.querySelectorAll('optgroup'))) {
        let anyShown = false;
        for (const option of Array.from(group.querySelectorAll('option'))) {
            const show = option.selected || auditActionMatches(option.value, option.textContent, query);
            option.hidden = !show;
            if (show) anyShown = true;
        }
        group.hidden = !anyShown;
    }
}

/** 動作對照表由後端提供：動作代碼由後端定義，對照表跟著定義走才不會漏 */
async function loadActionOptions() {
    const actions = await api.get('/api/audit/actions');
    const select = document.getElementById('audit-actions');

    for (const { label, entries } of groupAuditActions(actions)) {
        const group = document.createElement('optgroup');
        group.label = label;
        for (const [code, name] of entries) {
            const option = document.createElement('option');
            option.value = code;
            option.textContent = name;
            group.appendChild(option);
        }
        select.appendChild(group);
    }

    document.getElementById('audit-actions-search')?.addEventListener('input', event => {
        applyAuditActionSearch(select, event.target.value);
    });
}

async function search() {
    const container = document.getElementById('audit-list');
    if (showRangeProblem(document.getElementById('audit-from'), document.getElementById('audit-to'))) {
        searchGuard.next();
        lastResult = null;
        for (const id of ['audit-count', 'audit-pager']) document.getElementById(id).replaceChildren();
        renderDefaultRangeNotice(false);
        renderEmpty(container, RANGE_BLOCKED);
        return;
    }
    renderLoading(container, 8, { refresh: true });

    const params = conditionParams();
    // 條件寫回網址：重新整理、複製網址都回到同一份結果
    const urlParams = new URLSearchParams(params);
    if (sort.dir === 'asc') urlParams.set('dir', 'asc');
    if (currentPage > 1) urlParams.set('page', String(currentPage));
    history.replaceState(null, '', `?${urlParams}`);
    aiPage?.refresh();

    params.set('dir', sort.dir);
    params.set('page', String(currentPage));
    params.set('pageSize', String(pageSize));

    const seq = searchGuard.next();
    let result;
    try {
        result = await api.get(`/api/audit?${params}`);
    } catch (err) {
        // 過期請求的失敗不處理：使用者此刻在等的是新請求
        if (!searchGuard.isCurrent(seq)) return;
        lastResult = null;
        renderDefaultRangeNotice(false);
        throw err;
    }
    if (!searchGuard.isCurrent(seq)) return;
    lastResult = result;
    render();
}

/** 清單與它外面的筆數、頁碼：失敗時一起清 */
function loadContainers() {
    return ['audit-list', 'audit-count', 'audit-pager'].map(id => document.getElementById(id));
}

/** 篩選、換頁、排序後的重載：失敗時換成可重試的失敗態，不留永遠轉圈的骨架 */
function reload() {
    return guardLoad(loadContainers(), search);
}

function render() {
    document.getElementById('audit-count').textContent =
        lastResult.total > 0 ? `共 ${lastResult.total} 筆` : '';

    renderDefaultRangeNotice(lastResult.defaultRangeApplied === true);

    renderTable(document.getElementById('audit-list'), {
        columns: [
            { title: '時間', sortKey: 'occurredAt', sortDefaultDir: 'desc', render: e => roleText('lf-text-data', formatDateTime(e.occurredAt)) },
            { title: '帳號', render: e => roleText('lf-text-meta', formatUserName(e.accountDisplayName, e.account)) },
            { title: '動作', className: 'text-nowrap', render: e => e.actionText },
            { title: '結果', render: e => resultBadge(e.result) },
            { title: '內容', className: 'lf-minw-md', render: e => summaryCell(e) },
            { title: '來源 IP', render: e => roleText('lf-text-data', e.ipAddress ?? '') }
        ],
        rows: lastResult.items,
        sort,
        onSort: (key, dir) => {
            sort = { key, dir };
            currentPage = 1;
            reload();
        },
        empty: { title: '沒有符合條件的稽核紀錄', hint: '請調整日期區間或動作條件。' }
    });

    renderPager('audit-pager', lastResult, {
        pageSizeKey: 'audit',
        onPage: (page, size) => { currentPage = page; pageSize = size; reload(); }
    });
}

function resultBadge(result) {
    const meta = RESULT_META[result] ?? { text: result, variant: 'secondary' };
    const span = document.createElement('span');
    span.className = `lf-badge lf-badge--${meta.variant}`;
    span.textContent = meta.text;
    return span;
}

function summaryCell(entry) {
    const wrap = document.createElement('div');

    const summary = document.createElement('div');
    summary.className = 'lf-text-title';
    summary.textContent = entry.summary;
    wrap.appendChild(summary);

    // 欄位級前後對照放在展開處：清單保持可掃視，需要細節時才點開
    if (entry.detailJson) {
        const box = document.createElement('pre');
        box.className = 'report-text lf-text-data mt-1 d-none';
        try {
            box.textContent = JSON.stringify(JSON.parse(entry.detailJson), null, 2);
        } catch {
            box.textContent = entry.detailJson;
        }

        wrap.append(disclosure('詳細', box), box);
    }

    return wrap;
}

/**
 * 有篩選條件卻沒指定起日時，後端只查近 90 天——在清單上方說明，免得使用者以為更舊的紀錄不存在。
 * 提示列放在清單容器之外（renderTable 會整個重畫清單容器），只建一次、之後切換顯示。
 */
function renderDefaultRangeNotice(applied) {
    let notice = document.getElementById('audit-default-range');
    if (!notice) {
        notice = document.createElement('div');
        notice.id = 'audit-default-range';
        notice.className = 'lf-text-meta px-3 pt-2';
        notice.textContent = '未指定起日，僅顯示近 90 天的紀錄。';
        const list = document.getElementById('audit-list');
        list.parentNode.insertBefore(notice, list);
    }
    notice.hidden = !applied;
}

document.getElementById('audit-filter').addEventListener('submit', event => {
    event.preventDefault();
    currentPage = 1;
    updateDeniedButtonState();
    reload();
});

document.getElementById('audit-hide-logins').addEventListener('change', () => {
    currentPage = 1;
    reload();
});

document.getElementById('btn-audit-all-dates').addEventListener('click', () => {
    document.getElementById('audit-from').value = '';
    document.getElementById('audit-to').value = '';
    currentPage = 1;
    reload();
});

/** 被拒的存取是稽核上最有價值的一類——給它一個一鍵入口。再按一次可以取消篩選
 * （回饋十六輪批次E-1：原本只能設定、無法從按鈕取消，只能改用下拉選單清回「全部」）。 */
document.getElementById('btn-denied').addEventListener('click', () => {
    const select = document.getElementById('audit-result');
    select.value = select.value === 'Denied' ? '' : 'Denied';
    updateDeniedButtonState();
    currentPage = 1;
    reload();
});

/** 手動改下拉選單、URL 下鑽（result=Denied）與按鈕點擊三個途徑最終都收斂到同一個
 * select 值，按鈕的啟用外觀（Bootstrap active class）跟著同步，不會出現「篩選其實是被拒、
 * 但按鈕看起來沒按下」的不一致。 */
document.getElementById('audit-result').addEventListener('change', updateDeniedButtonState);

function updateDeniedButtonState() {
    document.getElementById('btn-denied').classList.toggle('active', document.getElementById('audit-result').value === 'Denied');
}

// 失敗收斂（docs/archive/FEEDBACK-10-PLAN.md §4）：載入中途出錯時把骨架列換成失敗狀態，不留無限載入
guardLoad(loadContainers(), init);
