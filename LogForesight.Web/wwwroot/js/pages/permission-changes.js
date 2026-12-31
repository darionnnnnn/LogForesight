/**
 * 權限異動檢核（docs/WEB-SPEC.md §9.5）。
 *
 * 每一筆逐項顯示「時間／主機 (IP)／帳號／類別／異動說明／狀態」，
 * 支援伺服器端排序、分頁與展開檢視完整異動明細。
 * 支援關鍵字、網段、類別（多選）、來源、時間範圍篩選，
 * 篩選條件記憶於 localStorage 並同步至網址 query string。
 */

import { holdOpening, reportSaveFailure } from '../core/modal-guard.js';
import { api } from '../core/api.js';
import {
    renderTable, buildKeyValueTable, renderLoading, renderEmpty, renderPager, loadPageSize,
    guardLoad, toast, withBusy, headerWithHelp, toggleAllTableDetails, renderChips, renderPageHeader, createPageSelection, button, isRefreshing
} from '../core/ui.js';
import { formatDateTime, formatUserName } from '../core/format.js';
import { openReportModal } from '../core/report-view.js';
import { bindRangeChips, showRangeProblem, RANGE_BLOCKED } from '../core/date-range.js';
import { createSeqGuard } from '../core/async-guards.js';
import { setFieldError, clearFieldError } from '../core/field-errors.js';
import { roleText, disclosure } from '../core/elements.js';

const STORAGE_KEY = 'lf.permissionChanges.filters';

const modal = new bootstrap.Modal(document.getElementById('confirm-modal'));
const confirmForm = document.getElementById('confirm-form');
const batchConfirmModal = new bootstrap.Modal(document.getElementById('batch-confirm-modal'));
const batchSkippedModal = new bootstrap.Modal(document.getElementById('batch-skipped-modal'));
const batchConfirmForm = document.getElementById('batch-confirm-form');

const filterForm = document.getElementById('filter-form');
const keywordInput = document.getElementById('filter-keyword');
const subnetInput = document.getElementById('filter-subnet');
const subnetFeedback = document.getElementById('filter-subnet-feedback');
const sourceSelect = document.getElementById('filter-source');
const fromInput = document.getElementById('filter-from');
const toInput = document.getElementById('filter-to');
const categoryRow = document.getElementById('filter-category-row');
const categoryChips = document.getElementById('filter-category-chips');
const resetBtn = document.getElementById('btn-reset-filters');

let currentStatus = 'pending';
let currentPage = 1;
/**
 * 每頁筆數上限，與後端 Paging.Normalize 的預設上限同值（回饋第 45 輪 B7）。
 * 網址參數的 pageSize 過去只檢查「大於 0」，`?pageSize=100000` 就會要求後端一次吐回
 * 全部資料；後端會夾到上限，前端不夾就變成畫面顯示的筆數與實際拿到的對不上。
 */
const MAX_PAGE_SIZE = 200;

let pageSize = loadPageSize('permissionChanges');
let sort = { key: 'detectedAt', dir: 'desc' };
let lastResult = null;
let isAllExpanded = false;
let pendingConfirm = null;   // { change, targetStatus }
let searchDebounce = null;

const selectedCategories = new Set();
const knownCategories = new Map(); // categoryKey -> categoryLabel

const selection = createPageSelection({
    keyOf: change => change.changeId,
    // 勾選框只出現在 status 為 pending 的列（已確認的不能改回）
    isSelectable: change => change.status === 'pending',
    getPageItems: () => lastResult?.items || [],
    labels: { row: '選取此項目', all: '全選本頁待確認項目' },
    bar: { barId: 'perm-selection-bar', countId: 'perm-selection-count', unit: '筆', idleId: 'perm-selection-idle' },
    onSelectAll: () => redraw()
});
const selectedChanges = selection.selected; // changeId -> change object
let batchTargetStatus = 'authorized';
/** 批次視窗開啟當下勾選的列：送出以它為準，途中前一次送出回來清掉勾選也不影響 */
let batchChanges = [];

/**
 * 載入可用的類別清單。刻意向後端要，而不是從當頁資料收集——
 * 只從當頁收集的話，沒出現在當頁的類別就不會出現在篩選裡，等於篩不到那一類。
 */
async function loadCategories() {
    try {
        const options = await api.get('/api/permission-changes/categories', { silent: true });
        if (Array.isArray(options)) {
            for (const opt of options) {
                if (opt.key) knownCategories.set(opt.key, opt.label || opt.key);
            }
        }
    } catch {
        // 類別清單載入失敗不影響其他篩選，維持空清單即可
    }
}

document.getElementById('perm-tabs').addEventListener('click', event => {
    const button = event.target.closest('[data-status]');
    if (!button) return;

    currentStatus = button.dataset.status;
    for (const tab of document.querySelectorAll('#perm-tabs .nav-link')) {
        tab.classList.toggle('active', tab === button);
    }
    // 切換頁籤要清空選取：勾選框只在「待確認」的列出現，切走之後那些選取項目
    // 使用者已經看不見，送出時後端會以「已被其他使用者處理過」回絕，
    // 那個理由與實情不符，會把排查帶往錯誤方向。
    selection.clear();
    currentPage = 1;
    reload();
});

/** 讀取 localStorage 篩選偏好 */
function loadStoredFilters() {
    try {
        const raw = localStorage.getItem(STORAGE_KEY);
        return raw ? JSON.parse(raw) : null;
    } catch {
        return null;
    }
}

/** 儲存篩選偏好至 localStorage */
function saveStoredFilters() {
    const filters = {
        q: keywordInput ? keywordInput.value.trim() : '',
        subnet: subnetInput ? subnetInput.value.trim() : '',
        category: [...selectedCategories].join(','),
        source: sourceSelect ? sourceSelect.value : '',
        from: fromInput ? fromInput.value : '',
        to: toInput ? toInput.value : ''
    };
    try {
        localStorage.setItem(STORAGE_KEY, JSON.stringify(filters));
    } catch {
        // 略過 localStorage 寫入錯誤
    }
}

/** 初始化篩選條件（優先讀取 URL query string，次之讀取 localStorage） */
function initFiltersFromUrlOrStorage() {
    const params = new URLSearchParams(location.search);
    const hasUrlParams = params.has('q') || params.has('subnet') || params.has('category') ||
        params.has('source') || params.has('from') || params.has('to') ||
        params.has('status') || params.has('sort') || params.has('dir') ||
        params.has('page') || params.has('pageSize');

    if (hasUrlParams) {
        if (params.has('q') && keywordInput) keywordInput.value = params.get('q');
        if (params.has('subnet') && subnetInput) subnetInput.value = params.get('subnet');
        if (params.has('source') && sourceSelect) sourceSelect.value = params.get('source');
        if (params.has('from') && fromInput) fromInput.value = params.get('from');
        if (params.has('to') && toInput) toInput.value = params.get('to');
        if (params.has('category')) {
            for (const cat of params.get('category').split(',').filter(Boolean)) {
                selectedCategories.add(cat);
                if (!knownCategories.has(cat)) {
                    knownCategories.set(cat, cat);
                }
            }
        }
        if (params.has('status')) {
            currentStatus = params.get('status');
            for (const tab of document.querySelectorAll('#perm-tabs .nav-link')) {
                tab.classList.toggle('active', tab.dataset.status === currentStatus);
            }
        }
        if (params.has('sort')) {
            sort.key = params.get('sort');
            sort.dir = params.get('dir') === 'asc' ? 'asc' : 'desc';
        }
        if (params.has('page')) {
            currentPage = Math.max(1, parseInt(params.get('page'), 10) || 1);
        }
        if (params.has('pageSize')) {
            const ps = parseInt(params.get('pageSize'), 10);
            if (ps > 0) pageSize = Math.min(ps, MAX_PAGE_SIZE);
        }
    } else {
        const stored = loadStoredFilters();
        if (stored) {
            if (stored.q && keywordInput) keywordInput.value = stored.q;
            if (stored.subnet && subnetInput) subnetInput.value = stored.subnet;
            if (stored.source && sourceSelect) sourceSelect.value = stored.source;
            if (stored.from && fromInput) fromInput.value = stored.from;
            if (stored.to && toInput) toInput.value = stored.to;
            if (stored.category) {
                for (const cat of stored.category.split(',').filter(Boolean)) {
                    selectedCategories.add(cat);
                    if (!knownCategories.has(cat)) {
                        knownCategories.set(cat, cat);
                    }
                }
            }
        }
    }
}

/** 渲染類別多選 chip（標籤與 key 完全來自後端 DTO） */
function renderCategoryChips() {
    if (!categoryChips) return;
    if (knownCategories.size === 0 && selectedCategories.size === 0) {
        if (categoryRow) categoryRow.classList.add('d-none');
        return;
    }
    if (categoryRow) categoryRow.classList.remove('d-none');

    const items = Array.from(knownCategories.entries()).map(([value, label]) => ({
        value,
        label
    }));

    renderChips(categoryChips, {
        items,
        attr: 'category',
        activeValues: [...selectedCategories],
        multi: true,
        onToggle: (value, active) => {
            if (active) selectedCategories.add(value);
            else selectedCategories.delete(value);
            currentPage = 1;
            reload();
        }
    });
}

function clearSubnetError() {
    if (subnetInput) clearFieldError(subnetInput);
    if (subnetFeedback) subnetFeedback.textContent = '';
}

function showSubnetError(message) {
    if (subnetInput) setFieldError(subnetInput, message || '網段格式錯誤', { feedback: subnetFeedback ?? undefined });
}

/**
 * 目前的篩選條件（供清單查詢與「全選符合條件」共用同一份組裝）。
 * 兩邊共用同一份組裝，避免清單與全選條件不一致。
 */
function buildQueryParams(includePaging = true) {
    const params = new URLSearchParams();

    const q = keywordInput ? keywordInput.value.trim() : '';
    if (q) params.set('q', q);

    const subnet = subnetInput ? subnetInput.value.trim() : '';
    if (subnet) params.set('subnet', subnet);

    if (selectedCategories.size > 0) {
        params.set('category', [...selectedCategories].join(','));
    }

    if (currentStatus) {
        params.set('status', currentStatus);
    }

    const source = sourceSelect ? sourceSelect.value : '';
    if (source) params.set('source', source);

    const from = fromInput ? fromInput.value : '';
    if (from) params.set('from', from);

    const to = toInput ? toInput.value : '';
    if (to) params.set('to', to);

    params.set('sort', sort.key || 'detectedAt');
    params.set('dir', sort.dir || 'desc');
    if (includePaging) {
        params.set('page', String(currentPage));
        params.set('pageSize', String(pageSize));
    }
    return params;
}

const loadGuard = createSeqGuard();

async function load() {
    clearSubnetError();
    const container = document.getElementById('perm-list');
    if (showRangeProblem(fromInput, toInput)) {
        loadGuard.next();
        lastResult = null;
        for (const id of ['perm-count', 'perm-pager']) document.getElementById(id).replaceChildren();
        selection.renderBar();
        renderEmpty(container, RANGE_BLOCKED);
        return;
    }
    saveStoredFilters();

    renderLoading(container, 5, { refresh: true });

    const params = buildQueryParams(true);
    history.replaceState(null, '', `?${params.toString()}`);

    const seq = loadGuard.next();
    let result;
    try {
        result = await api.get(`/api/permission-changes?${params.toString()}`, { silent: true });
    } catch (err) {
        // 過期請求的失敗不處理：使用者此刻在等的是新請求
        if (!loadGuard.isCurrent(seq)) return;
        const isSubnetErr = subnetInput?.value.trim() && (err.code === 'validation_failed' || (err.message && err.message.includes('網段')));
        if (isSubnetErr) {
            showSubnetError(err.message);
            lastResult = { items: [], total: 0, page: currentPage, pageSize };
            render();
            return;
        }
        // 一般失敗不可回填空清單：安全檢核頁把「查詢失敗」畫成「沒有待確認的權限異動」會靜默吞資料。
        // 交給外層 guardLoad 顯示可重試的失敗態。
        lastResult = null;
        throw err;
    }
    // 回應回來時已有更新的查詢就整份丟掉，不得寫入頁面狀態
    if (!loadGuard.isCurrent(seq)) return;
    lastResult = result;

    if (lastResult && Array.isArray(lastResult.items)) {
        for (const item of lastResult.items) {
            if (selectedChanges.has(item.changeId)) {
                selectedChanges.set(item.changeId, item);
            }
        }
    }

    renderCategoryChips();
    render();
}

/** 清單與它外面的筆數、頁碼：失敗時一起清 */
function loadContainers() {
    return ['perm-list', 'perm-count', 'perm-pager'].map(id => document.getElementById(id));
}

/** 篩選、換頁、排序、儲存後的重載：失敗時換成可重試的失敗態，不留永遠轉圈的骨架 */
function reload() {
    return guardLoad(loadContainers(), load);
}

/**
 * 全選符合目前篩選的待確認權限異動。
 * 伺服器端以同一組篩選條件解析出 changeIds 清單，跨頁選取不需使用者逐頁翻過去。
 */
async function selectAllMatching(button) {
    if (showRangeProblem(fromInput, toInput)) return;
    const restore = withBusy(button, '選取中');
    try {
        const params = buildQueryParams(false);
        const result = await api.get(`/api/permission-changes/ids?${params.toString()}`);

        for (const changeId of result.changeIds) {
            if (selectedChanges.has(changeId)) continue;
            const known = (lastResult?.items || []).find(c => c.changeId === changeId);
            selectedChanges.set(changeId, known ?? {
                changeId,
                hostName: '（其他）',
                categoryLabel: '其他',
                target: ''
            });
        }

        if (result.truncated) {
            toast(`符合 ${result.total} 筆，本次只能選取 ${result.changeIds.length} 筆，請分批處理。`, 'warning', 8000);
        } else {
            toast(`已選取符合目前篩選的 ${result.changeIds.length} 筆權限異動。`, 'success');
        }
        redraw();
    } catch {
        // 錯誤已由 api.js 顯示
    } finally {
        restore();
    }
}

/** 頁面自己發起的重畫（全選）：清單重查中只更新選取列，新結果到了自然照選取集合畫 */
function redraw() {
    if (isRefreshing(document.getElementById('perm-list'))) selection.renderBar();
    else render();
}

function render() {
    // 查詢失敗後清單上是失敗說明，但選取列的動作仍會呼叫這裡：只更新選取列
    if (!lastResult) {
        selection.renderBar();
        return;
    }

    const total = lastResult.total;
    const countEl = document.getElementById('perm-count');
    if (countEl) {
        countEl.textContent = total > 0 ? `共 ${total} 筆` : '';
    }

    isAllExpanded = false;
    updateExpandButtonState();

    renderTable(document.getElementById('perm-list'), {
        columns: [
            {
                key: 'detectedAt',
                title: '時間',
                className: 'text-nowrap',
                sortKey: 'detectedAt',
                sortDefaultDir: 'desc',
                renderHeader: () => headerWithHelp('時間', '本機監控來源的時間語意為系統偵測比對時間，非事件實際發生時間。', '時間說明'),
                render: row => timeCell(row.detectedAt)
            },
            // 選取欄刻意不排第一欄（WEB-SPEC §8.6 第 6 條）：renderTable 的展開箭頭
            // 固定插在第一欄，排第一欄會與 checkbox 擠在同一格
            {
                title: '',
                className: 'lf-checkbox-cell',
                renderHeader: selection.selectAllHeaderCheckbox,
                render: selection.rowCheckboxCell
            },
            {
                key: 'hostName',
                title: '主機 (IP)',
                sortKey: 'hostName',
                sortDefaultDir: 'asc',
                render: row => hostCell(row)
            },
            {
                title: '帳號',
                render: row => accountCell(row)
            },
            {
                key: 'category',
                title: '類別',
                sortKey: 'category',
                sortDefaultDir: 'asc',
                render: row => categoryCell(row)
            },
            {
                title: '異動說明',
                className: 'lf-perm-summary-col',
                render: row => summaryCell(row)
            },
            {
                key: 'status',
                title: '狀態',
                sortKey: 'status',
                sortDefaultDir: 'asc',
                render: row => permStatusBadge(row.status)
            }
        ],
        rows: lastResult.items,
        rowDetail: row => detailView(row),
        sort,
        onSort: (key, dir) => {
            sort = { key, dir };
            currentPage = 1;
            reload();
        },
        empty: {
            title: currentStatus === 'pending' ? '沒有待確認的權限異動' : '沒有符合條件的紀錄',
            hint: currentStatus === 'pending'
                ? '批次執行時若偵測到 ACL 或群組成員異動，會出現在這裡等待逐筆確認。'
                : '請切換狀態頁籤以檢視其他紀錄。'
        }
    });

    renderPager('perm-pager', lastResult, {
        pageSizeKey: 'permissionChanges',
        onPage: (page, size) => { currentPage = page; pageSize = size; reload(); }
    });
    selection.renderBar();
}

/** 時間欄兩行：日期在上、時分在下，欄寬只要一個日期的寬度（單行 16 字元的等寬字會把表格撐出視窗） */
function timeCell(value) {
    const text = formatDateTime(value);
    const wrap = document.createElement('div');
    wrap.className = 'text-nowrap';
    const date = roleText('lf-text-data', text.slice(0, 10));
    const time = roleText('lf-text-data', text.slice(11));
    time.classList.add('d-block');
    wrap.append(date, time);
    return wrap;
}

function hostCell(row) {
    const wrap = document.createElement('div');
    const hostName = document.createElement('div');
    hostName.className = 'lf-text-title text-nowrap';
    hostName.textContent = row.hostName;
    wrap.appendChild(hostName);

    if (row.hostIp) {
        const ip = document.createElement('div');
        ip.className = 'lf-text-data';
        ip.textContent = row.hostIp;
        wrap.appendChild(ip);
    }

    return wrap;
}

function accountCell(row) {
    const wrap = document.createElement('div');

    // 顯示短名（完整 DN 留在 title 與展開明細）：AD 的帳號值動輒是
    // CN=…,OU=…,DC=… 整串，直接印會把這一欄撐開、也蓋不住重點
    const line = (labelText, display, full) => {
        const rowEl = document.createElement('div');
        rowEl.className = 'text-truncate lf-perm-account-line';
        const label = document.createElement('span');
        label.className = 'lf-text-label me-1';
        label.textContent = labelText;
        const val = document.createElement('span');
        val.className = 'lf-text-meta';
        val.textContent = display || full || '—';
        if (full) rowEl.title = full;
        rowEl.append(label, val);
        return rowEl;
    };

    wrap.append(
        line('操作者：', row.initiatorAccountDisplay, row.initiatorAccount),
        line('目標：', row.targetAccountDisplay, row.targetAccount));
    return wrap;
}

function categoryCell(row) {
    const wrap = document.createElement('div');
    wrap.className = 'd-flex align-items-center gap-1 flex-wrap';

    const catBadge = document.createElement('span');
    catBadge.className = 'lf-badge lf-badge--secondary';
    catBadge.textContent = row.categoryLabel || row.category || '其他';
    wrap.appendChild(catBadge);

    if (row.isPrivilegedTarget) {
        const privBadge = document.createElement('span');
        privBadge.className = 'lf-badge lf-badge--danger';
        privBadge.textContent = '加入特權群組';
        wrap.appendChild(privBadge);
    }

    return wrap;
}

function summaryCell(row) {
    // 沿用問題查詢頁的白話說明範式（.lf-issue-explanation）：同一套寬度與省略號規則，
    // tabIndex 讓鍵盤使用者也叫得出完整句子的 tooltip
    const div = document.createElement('div');
    div.className = 'lf-issue-explanation lf-issue-explanation--primary';
    div.textContent = row.summaryText || '—';
    if (row.summaryText) {
        div.title = row.summaryText;
        div.tabIndex = 0;
    }
    if (!row.isUnparsed) return div;

    // 無法解析的列：說明欄只有「無法解析細節」，使用者無從判斷，就地展開原始事件摘要，不必離開清單。
    // 可解析的列沒有這個按鈕（改看列展開明細）。原文是外部事件字串，一律 textContent。
    const wrap = document.createElement('div');
    const raw = document.createElement('div');
    raw.className = 'lf-text-data border rounded bg-white p-2 mt-1 lf-scroll-xl lf-pre-wrap lf-break-word';
    raw.textContent = rawEventText(row);
    const toggle = disclosure('原文', raw, { className: 'mt-1' });
    raw.classList.remove('lf-disclosure-target');   // 沒打開的原文列印時不印
    toggle.dataset.rawToggle = 'true';
    wrap.append(div, toggle, raw);
    return wrap;
}

/** 無法解析列要顯示的原文：未截斷的 rawText 優先，舊資料退回 alertText，都沒有時明說沒有 */
function rawEventText(row) {
    const raw = String(row.rawText ?? '').trim();
    if (raw !== '') return raw;
    const alert = String(row.alertText ?? '').trim();
    return alert !== '' ? alert : '（沒有可顯示的原始事件內容）';
}

function permStatusBadge(status) {
    const meta = {
        pending: { text: '待確認', variant: 'warning' },
        authorized: { text: '已確認授權', variant: 'success' },
        suspicious: { text: '可疑', variant: 'danger' }
    }[status] ?? { text: status || '—', variant: 'secondary' };

    const span = document.createElement('span');
    span.className = `lf-badge lf-badge--${meta.variant}`;
    span.textContent = meta.text;
    return span;
}

/**
 * 解析單行文字為結構化項目（區段標題、key/value 對、或原樣單欄）。
 * key 判定規則：出現在行首或空白之後、長度 2～20 字元、至少包含一個字母或中日韓文字、不含冒號與換行、緊接半形或全形冒號。
 * 冒號後內容為空（緊接下一個 key 或行尾）者視為區段標題。
 *
 * @param {string} line
 * @returns {Array<{type: 'section'|'kv'|'asis', title?: string, key?: string, value?: string, text?: string, colonChar?: string}>}
 */
function parseStructuredLine(line) {
    if (!line) {
        return [{ type: 'asis', text: '' }];
    }

    // 尋找行內所有的冒號位置（半形 : 或全形 ：）
    const colonIndices = [];
    for (let i = 0; i < line.length; i++) {
        if (line[i] === ':' || line[i] === '：') {
            colonIndices.push(i);
        }
    }

    if (colonIndices.length === 0) {
        return [{ type: 'asis', text: line }];
    }

    const matches = [];
    let lastMatchEnd = 0;

    for (let i = 0; i < colonIndices.length; i++) {
        const colonIdx = colonIndices[i];
        if (colonIdx < lastMatchEnd) continue;

        // key 契約：長度 2～20 字元、不含冒號、且必須至少包含一個字母（A-Z／a-z）或中日韓文字
        const isValidKey = (key) =>
            key.length >= 2 && key.length <= 20 &&
            /[\p{L}]/u.test(key) &&
            !key.includes(':') && !key.includes('：');

        // 多字 key（Security ID／Object Name）只在「該行第一個配對」時嘗試整段當候選：
        // Windows 多行原文的 key 都在行首（縮排後），整段除了 key 沒有別的；行內後續配對
        // 的冒號前必然帶著上一對的值（…識別碼: S-1-5-21-1 帳戶名稱:…），整段當 key 會把
        // 值吞進 key 裡，只能取「最後一個空白之後」的單詞。
        let candidateStart = -1;
        const segment = line.slice(lastMatchEnd, colonIdx);
        const firstNonSpace = segment.search(/\S/);
        if (lastMatchEnd === 0 && firstNonSpace !== -1 && isValidKey(segment.slice(firstNonSpace).trimEnd())) {
            candidateStart = firstNonSpace;
        } else {
            for (let k = colonIdx - 1; k >= lastMatchEnd; k--) {
                if (/\s/.test(line[k])) {
                    candidateStart = k + 1;
                    break;
                }
            }
            // 回掃不到空白時只有行首算數：否則像 AAA:BBB:CCC 這種值本身含冒號的字串，
            // BBB 會被當成 key（它既不在行首也不在空白之後），把 AAA 的值整個吃掉
            if (candidateStart === -1) {
                if (lastMatchEnd !== 0) continue;
                candidateStart = 0;
            }
        }

        const candidateKey = line.slice(candidateStart, colonIdx).trimEnd();
        if (isValidKey(candidateKey)) {
            matches.push({
                keyStart: candidateStart,
                colonIdx: colonIdx,
                key: candidateKey,
                colonChar: line[colonIdx]
            });
            lastMatchEnd = colonIdx + 1;
        }
    }

    if (matches.length === 0) {
        return [{ type: 'asis', text: line }];
    }

    const items = [];
    const leadingText = line.slice(0, matches[0].keyStart).trim();
    if (leadingText) {
        items.push({ type: 'asis', text: leadingText });
    }

    for (let i = 0; i < matches.length; i++) {
        const m = matches[i];
        const nextStart = (i + 1 < matches.length) ? matches[i + 1].keyStart : line.length;
        const valRaw = line.slice(m.colonIdx + 1, nextStart);
        const valTrimmed = valRaw.trim();

        if (valTrimmed === '') {
            items.push({
                type: 'section',
                title: m.key,
                colonChar: m.colonChar
            });
        } else {
            items.push({
                type: 'kv',
                key: m.key,
                value: valTrimmed
            });
        }
    }

    return items;
}

/**
 * 通用權限異動明細文字渲染函式（行為說明／異動前／異動後共用）。
 * 具備保留換行、通用 key/value 拆解、區段標題與少於 2 對時退回純文字機制。
 *
 * @param {string|null|undefined} rawText
 * @param {string} emptyFallback 空值時的預設文字（例如「—」或「（無）」）
 * @param {boolean} monoPlain 退回純文字時是否用等寬字（異動前／異動後的單串值需要）
 * @returns {HTMLElement}
 */
function renderStructuredDetail(rawText, emptyFallback = '—', monoPlain = false) {
    const text = (rawText != null) ? String(rawText).trim() : '';
    if (!text) {
        const emptyEl = document.createElement('span');
        emptyEl.className = 'lf-text-meta';
        emptyEl.textContent = emptyFallback;
        return emptyEl;
    }

    const lines = String(rawText).split(/\r\n|\r|\n/);
    const parsedLines = lines.map(parseStructuredLine);

    // 只數 key/value 對：區段標題不算，否則整段只有「主體:」這種標題時
    // 會渲染出一張沒有任何欄位的空表格
    let totalKvCount = 0;
    for (const lineItems of parsedLines) {
        for (const item of lineItems) {
            if (item.type === 'kv') {
                totalKvCount++;
            }
        }
    }

    // 少於 2 對時，整段退回純文字（僅套用保留換行與自動折行）
    if (totalKvCount < 2) {
        const plainWrap = document.createElement('div');
        plainWrap.className = monoPlain ? 'lf-detail-plain lf-text-data' : 'lf-detail-plain';
        plainWrap.textContent = String(rawText);
        return plainWrap;
    }

    // 解析成功：以共用鍵值表逐列呈現（區段標題、原文列、成對欄位三種列）
    const kvRows = [];
    for (const lineItems of parsedLines) {
        for (const item of lineItems) {
            // 原文區段之間的空行不渲染：每列有底線，空列會變成一條條無內容的分隔線
            if (item.type === 'asis' && !(item.text || '').trim()) continue;
            if (item.type === 'section') {
                kvRows.push({ section: item.title ? `${item.title}${item.colonChar || '：'}` : '' });
            } else if (item.type === 'asis') {
                kvRows.push({ text: item.text || '' });
            } else if (item.type === 'kv') {
                kvRows.push({ label: item.key, value: item.value });
            }
        }
    }

    return buildKeyValueTable(kvRows, { mono: true });
}

function detailView(change) {
    const wrap = document.createElement('div');
    // lf-break-anywhere：對象、處理程序、原文常是無空白長字串，overflow-wrap 會繼承到整個明細，
    // 否則最小內容寬度把整張表格撐出卡片
    wrap.className = 'lf-break-anywhere';

    const metaGrid = document.createElement('div');
    metaGrid.className = 'row g-2 mb-3';

    const colAlert = document.createElement('div');
    colAlert.className = 'col-12';
    const alertLabel = document.createElement('div');
    alertLabel.className = 'lf-text-label mb-1';
    alertLabel.textContent = '行為說明：';
    const alertVal = document.createElement('div');
    alertVal.appendChild(renderStructuredDetail(change.alertText, '—'));
    colAlert.append(alertLabel, alertVal);

    const colTarget = document.createElement('div');
    colTarget.className = 'col-md-6';
    const targetLabel = document.createElement('span');
    targetLabel.className = 'lf-text-label me-2';
    targetLabel.textContent = '對象：';
    const targetVal = document.createElement('span');
    targetVal.className = 'lf-text-data';
    targetVal.textContent = change.target || '—';
    colTarget.append(targetLabel, targetVal);

    const colSource = document.createElement('div');
    colSource.className = 'col-md-3';
    const sourceLabel = document.createElement('span');
    sourceLabel.className = 'lf-text-label me-2';
    sourceLabel.textContent = '來源：';
    const sourceVal = document.createElement('span');
    sourceVal.textContent = change.source || '本機監控';
    colSource.append(sourceLabel, sourceVal);

    const colEventId = document.createElement('div');
    colEventId.className = 'col-md-3';
    const eventIdLabel = document.createElement('span');
    eventIdLabel.className = 'lf-text-label me-2';
    eventIdLabel.textContent = 'EventId：';
    const eventIdVal = document.createElement('span');
    eventIdVal.className = 'lf-text-data';
    eventIdVal.textContent = change.eventId != null ? String(change.eventId) : '—';
    colEventId.append(eventIdLabel, eventIdVal);

    metaGrid.append(colAlert, colTarget, colSource, colEventId);

    // 4670 的物件類型與處理程序：說明句只留處理程序的檔名，完整路徑放這裡
    // （「哪支程式改的權限」是排查這類事件的第一個問題）
    if (change.objectType || change.processName) {
        const colObject = document.createElement('div');
        colObject.className = 'col-md-4';
        const objectLabel = document.createElement('span');
        objectLabel.className = 'lf-text-label me-2';
        objectLabel.textContent = '物件類型：';
        const objectVal = document.createElement('span');
        objectVal.textContent = change.objectType || '—';
        colObject.append(objectLabel, objectVal);

        const colProcess = document.createElement('div');
        colProcess.className = 'col-md-8';
        const processLabel = document.createElement('span');
        processLabel.className = 'lf-text-label me-2';
        processLabel.textContent = '處理程序：';
        const processVal = document.createElement('span');
        processVal.className = 'lf-text-data';
        processVal.textContent = change.processName || '—';
        colProcess.append(processLabel, processVal);

        metaGrid.append(colObject, colProcess);
    }

    // 彙總列的涵蓋時間區間與對數：彙總列的時間欄只有日期（時間恆為 00:00），
    // 沒有這一段看不出這批異動是集中在某個時段還是散落整天
    if (change.coveredFrom && change.coveredTo) {
        const colCovered = document.createElement('div');
        colCovered.className = 'col-12';
        const coveredLabel = document.createElement('span');
        coveredLabel.className = 'lf-text-label me-2';
        coveredLabel.textContent = '涵蓋時間：';
        const coveredVal = document.createElement('span');
        // 彙總列以主機日為單位，起訖必在同一天：日期已在時間欄，這裡只印時分
        const hhmm = v => formatDateTime(v).slice(-5);
        const span = `${hhmm(change.coveredFrom)} ～ ${hhmm(change.coveredTo)}`;
        coveredVal.textContent = change.pairCount != null ? `${span}（${change.pairCount} 對）` : span;
        colCovered.append(coveredLabel, coveredVal);
        metaGrid.appendChild(colCovered);
    }

    wrap.appendChild(metaGrid);

    // 異動前／後兩者皆空時整塊不渲染：兩格都印「（無）」等於用兩列告訴使用者「沒有內容」，
    // 彙總列與存取狀態類的異動本來就沒有前後值可比
    const hasDiff = String(change.before ?? '').trim() !== '' || String(change.after ?? '').trim() !== '';
    if (hasDiff) {
        // 異動前／後：共用鍵值表，內容欄放結構化明細節點（DOM 建立，不拼 HTML 字串）
        const diffWrap = buildKeyValueTable([
            { label: '異動前', value: renderStructuredDetail(change.before, '（無）', true) },
            { label: '異動後', value: renderStructuredDetail(change.after, '（無）', true) }
        ]);
        diffWrap.classList.add('mb-3');
        wrap.appendChild(diffWrap);
    }

    // 原始訊息（回饋二十八輪 P9）：rawText 是未截斷的事件原文，只有升級後寫入的資料才有。
    // 舊資料退而顯示 500 字截斷版的 alertText 並標註；彙總列本來就沒有單一原文。
    // 內容是來自事件日誌的外部輸入，一律走 textContent；也不送進 markdown-lite（那是 AI 產出用的，
    // 這裡要的是一字不改照實顯示）
    const rawText = String(change.rawText ?? '').trim();
    const fallbackText = rawText === '' ? String(change.alertText ?? '').trim() : '';
    if (rawText !== '' || fallbackText !== '') {
        const rawWrap = document.createElement('div');
        rawWrap.className = 'mb-3';

        const rawLabel = document.createElement('div');
        rawLabel.className = 'lf-text-label mb-1';
        const isSummaryRow = change.coveredFrom != null && change.coveredTo != null;
        // 本機監控的異動由快照比對產生，本來就沒有事件原文可存——
        // 不能把「無 rawText」一律歸因於升級前寫入，那個標註對本機來源會說謊
        const isLocalSource = change.source === '本機監控';
        rawLabel.textContent = rawText !== ''
            ? '原始訊息'
            : isSummaryRow
                ? '原始訊息（彙總列由多則異動合併，沒有單一原文，以下為合併說明）'
                : isLocalSource
                    ? '原始訊息（本機監控由快照比對產生，沒有事件原文，以下為告警文字）'
                    : '原始訊息（僅存前 500 字，此為本次升級前寫入的資料）';
        rawWrap.appendChild(rawLabel);

        const rawBody = document.createElement('div');
        rawBody.className = 'lf-text-data border rounded bg-white p-2 lf-scroll-xl lf-pre-wrap lf-break-word';
        rawBody.textContent = rawText !== '' ? rawText : fallbackText;
        rawWrap.appendChild(rawBody);

        wrap.appendChild(rawWrap);
    }
    if (change.status === 'pending') {
        const actionArea = document.createElement('div');
        actionArea.className = 'd-flex align-items-center justify-content-between flex-wrap gap-2 pt-2 border-top';

        const prompt = document.createElement('div');
        prompt.className = 'lf-text-meta';
        prompt.textContent = '此異動是否為您或授權人員的操作？若否，可能為入侵或誤設定，建議立即調查。';

        const actions = document.createElement('div');
        actions.className = 'd-flex gap-2';

        const authorized = button('確認為授權操作', { variant: 'outline-primary', opens: 'dialog', onClick: () => openConfirm(change, 'authorized') });
        const suspicious = button('標記為可疑', { variant: 'outline-danger', opens: 'dialog', onClick: () => openConfirm(change, 'suspicious') });

        nameForChange(authorized, change);
        nameForChange(suspicious, change);
        actions.append(authorized, suspicious);
        actionArea.append(prompt, actions);
        wrap.appendChild(actionArea);
    } else {
        const confirmedArea = document.createElement('div');
        confirmedArea.className = 'pt-2 border-top row g-2';

        const resultCol = document.createElement('div');
        resultCol.className = 'col-md-3';
        const resLabel = document.createElement('span');
        resLabel.className = 'lf-text-label me-1';
        resLabel.textContent = '確認結果：';
        const resVal = document.createElement('span');
        resVal.className = 'lf-text-title';
        resVal.textContent = change.status === 'authorized' ? '已確認授權' : '標記為可疑';
        resultCol.append(resLabel, resVal);

        const userCol = document.createElement('div');
        userCol.className = 'col-md-3';
        const uLabel = document.createElement('span');
        uLabel.className = 'lf-text-label me-1';
        uLabel.textContent = '確認人：';
        const uVal = document.createElement('span');
        uVal.textContent = formatUserName(change.confirmedByDisplayName, change.confirmedByAccount) || '—';
        userCol.append(uLabel, uVal);

        const timeCol = document.createElement('div');
        timeCol.className = 'col-md-3';
        const tLabel = document.createElement('span');
        tLabel.className = 'lf-text-label me-1';
        tLabel.textContent = '確認時間：';
        const tVal = document.createElement('span');
        tVal.textContent = change.confirmedAt ? formatDateTime(change.confirmedAt) : '—';
        timeCol.append(tLabel, tVal);

        const noteCol = document.createElement('div');
        noteCol.className = 'col-md-3';
        const nLabel = document.createElement('span');
        nLabel.className = 'lf-text-label me-1';
        nLabel.textContent = '確認說明：';
        const nVal = document.createElement('span');
        nVal.textContent = change.confirmNote || '—';
        noteCol.append(nLabel, nVal);

        confirmedArea.append(resultCol, userCol, timeCol, noteCol);
        wrap.appendChild(confirmedArea);
    }

    // 報告只由本機監控的權限檢查產生：NetIQ 來源的異動沒有對應的報告全文，
    // 給了入口只會讓人點到「已不存在」。主機名稱為空代表這列超出可見範圍（後端已遮蔽）
    if (change.source === '本機監控' && change.hostName) {
        wrap.appendChild(dayReportLink(change));
    }

    return wrap;
}

/** 全部展開時每一筆都有同名按鈕：可及名稱補上是哪一筆，螢幕閱讀器才分得出來 */
function nameForChange(btn, change) {
    btn.setAttribute('aria-label', `${btn.textContent}：${[change.hostName, change.target, formatDateTime(change.detectedAt)].filter(Boolean).join('、')}`);
}

/**
 * 當日權限異動報告全文的入口。
 *
 * 逐筆結構化紀錄（這張清單）與報告全文是同一件事的兩層：清單負責篩選、排序與逐筆確認，
 * 全文保留當初產生時「逐項請確認」的完整敘事與措辭，是拿去存查或轉寄的那一份。
 *
 * 放在列的展開內容裡而不是頁面上另闢版位：報告的範圍是「這一列的主機 × 這一天」，
 * 頁面層級沒有那個脈絡，另立版位就得再擺一組主機與日期選單。
 *
 * 內容以對話框呈現（不像分析紀錄詳情那樣就地展開）：清單頁一次可能展開很多列，
 * 就地展開會把整份長文塞進列間，讓清單本身變得無法瀏覽。
 */
function dayReportLink(change) {
    const area = document.createElement('div');
    area.className = 'pt-2 mt-2 border-top lf-no-print';

    const btn = button('查看當日權限異動報告全文', { opens: 'dialog' });
    nameForChange(btn, change);
    btn.addEventListener('click', async () => {
        // 日期取異動的偵測日：報告是以主機日為單位產生的
        const day = String(change.detectedAt ?? '').slice(0, 10);
        if (day.length !== 10) {
            toast('這筆異動沒有可對應的日期，無法取得報告。', 'warning');
            return;
        }

        const params = new URLSearchParams({ host: change.hostName, date: day });
        const report = await api.get(`/api/permission-changes/report?${params.toString()}`);
        if (!report) {
            // 報告有自己的保留期，可能比異動紀錄先被清掉——那不是錯誤
            toast('這一天的報告全文已不存在（可能已超過報告保留天數）。', 'info');
            return;
        }
        openReportModal(report);
    });

    area.appendChild(btn);
    return area;
}

function updateExpandButtonState() {
    const btn = document.getElementById('btn-toggle-expand');
    if (!btn) return;
    const hasRows = lastResult && lastResult.items && lastResult.items.length > 0;
    btn.disabled = !hasRows;
    btn.textContent = isAllExpanded ? '全部收合' : '全部展開';
}

document.getElementById('btn-toggle-expand')?.addEventListener('click', () => {
    const container = document.getElementById('perm-list');
    const rows = container.querySelectorAll('tbody tr.lf-row-expandable');
    if (rows.length === 0) return;
    const hasCollapsed = Array.from(rows).some(r => r.getAttribute('aria-expanded') !== 'true');
    isAllExpanded = toggleAllTableDetails(container, hasCollapsed);
    updateExpandButtonState();
});

document.getElementById('perm-list')?.addEventListener('click', e => {
    if (e.target.closest('tr.lf-row-expandable')) {
        setTimeout(() => {
            const rows = document.querySelectorAll('#perm-list tbody tr.lf-row-expandable');
            if (rows.length > 0) {
                isAllExpanded = Array.from(rows).every(r => r.getAttribute('aria-expanded') === 'true');
                updateExpandButtonState();
            }
        }, 0);
    }
});

function openConfirm(change, targetStatus) {
    pendingConfirm = { change, targetStatus };

    document.getElementById('confirm-modal-title').textContent =
        targetStatus === 'authorized' ? '確認為授權操作' : '標記為可疑';

    const detail = document.getElementById('confirm-detail');
    detail.replaceChildren();
    const summary = document.createElement('div');
    summary.className = 'alert alert-light border mb-0';
    // 對象剖不出時是空字串，濾掉才不會留一個沒有下文的分隔線
    summary.textContent = [change.hostName, change.changeType, change.target]
        .filter(Boolean).join('｜');
    detail.appendChild(summary);

    const note = document.getElementById('confirm-note');
    note.value = '';
    note.required = targetStatus === 'suspicious';

    // 標記可疑必須說明——那是要交給別人接手調查的訊號
    document.getElementById('confirm-note-hint').textContent = targetStatus === 'suspicious'
        ? '必填：請說明可疑之處，供後續調查參考。'
        : '選填：可記錄這是誰在什麼情況下做的變更。';

    const submit = document.getElementById('confirm-submit');
    submit.classList.toggle('btn-danger', targetStatus !== 'authorized');
    submit.classList.toggle('btn-primary', targetStatus === 'authorized');
    submit.textContent = targetStatus === 'authorized' ? '確認為授權操作' : '標記為可疑';

    modal.show();
}

confirmForm.addEventListener('submit', async event => {
    event.preventDefault();
    if (!pendingConfirm) return;   // 這一筆已經送出，視窗正在關

    const note = document.getElementById('confirm-note').value.trim();
    if (pendingConfirm.targetStatus === 'suspicious' && !note) {
        toast('標記為可疑時請填寫說明', 'warning');
        return;
    }

    const submit = document.getElementById('confirm-submit');
    const confirmModal = document.getElementById('confirm-modal');
    const restore = withBusy(submit, '處理中', confirmModal);
    const sameOpening = holdOpening(confirmModal);
    const { change, targetStatus } = pendingConfirm;   // 回應回來時可能已經換成別筆
    const label = [change.hostName, change.target].filter(Boolean).join(' ');

    try {
        await api.put(`/api/permission-changes/${change.changeId}/confirm`, {
            status: targetStatus,
            note: note || null
        }, { silent: true });
    } catch (error) {
        reportSaveFailure(error, sameOpening, label);
        return;
    } finally {
        sameOpening.done();
        restore();
    }

    selectedChanges.delete(change.changeId);
    toast(`${targetStatus === 'authorized' ? '已確認為授權操作' : '已標記為可疑'} ${label}`, 'success');
    if (sameOpening()) pendingConfirm = null;
    if (sameOpening()) modal.hide();
    await reload();
});

/**
 * 批次確認 modal 預覽：依類別與主機分組摘要，資料來自 selectedChanges 勾選當下已有的列物件，不重打 API。
 */
function openBatchConfirmModal(targetStatus) {
    if (selectedChanges.size === 0) {
        toast('請先勾選要處理的權限異動', 'warning');
        return;
    }

    batchTargetStatus = targetStatus;
    batchChanges = [...selectedChanges.values()];
    const isSuspicious = targetStatus === 'suspicious';
    const actionText = isSuspicious ? '標記為可疑' : '標記為授權操作';
    const statusText = isSuspicious ? '可疑' : '授權操作';

    document.getElementById('batch-confirm-modal-title').textContent = `批次${actionText}`;
    document.getElementById('batch-confirm-summary-text').textContent =
        `將把 ${batchChanges.length} 筆標記為${statusText}`;

    // 依類別與主機分組摘要
    const categoryCounts = new Map();
    const hostCounts = new Map();
    for (const change of batchChanges) {
        const cat = change.categoryLabel || change.category || '其他';
        categoryCounts.set(cat, (categoryCounts.get(cat) || 0) + 1);

        const host = change.hostName || '（未指定主機）';
        hostCounts.set(host, (hostCounts.get(host) || 0) + 1);
    }

    const catContainer = document.getElementById('batch-confirm-categories');
    catContainer.replaceChildren();
    for (const [cat, count] of categoryCounts.entries()) {
        const item = document.createElement('div');
        item.className = 'd-flex justify-content-between align-items-center py-1 border-bottom';
        const name = document.createElement('span');
        name.textContent = cat;
        const badge = document.createElement('span');
        badge.className = 'lf-badge lf-badge--secondary';
        badge.textContent = `${count} 筆`;
        item.append(name, badge);
        catContainer.appendChild(item);
    }

    const hostContainer = document.getElementById('batch-confirm-hosts');
    hostContainer.replaceChildren();
    for (const [host, count] of hostCounts.entries()) {
        const item = document.createElement('div');
        item.className = 'd-flex justify-content-between align-items-center py-1 border-bottom';
        const name = document.createElement('span');
        name.className = 'lf-text-data';
        name.textContent = host;
        const badge = document.createElement('span');
        badge.className = 'lf-badge lf-badge--secondary';
        badge.textContent = `${count} 筆`;
        item.append(name, badge);
        hostContainer.appendChild(item);
    }

    const noteEl = document.getElementById('batch-confirm-note');
    noteEl.value = '';
    noteEl.required = isSuspicious;

    const reqMark = document.getElementById('batch-confirm-note-required');
    if (reqMark) {
        reqMark.classList.toggle('d-none', !isSuspicious);
    }

    const hintEl = document.getElementById('batch-confirm-note-hint');
    hintEl.textContent = isSuspicious
        ? '必填：請說明可疑之處，供後續調查參考。'
        : '選填：可記錄這是誰在什麼情況下做的變更。';

    const submitBtn = document.getElementById('batch-confirm-submit');
    submitBtn.classList.toggle('btn-danger', isSuspicious);
    submitBtn.classList.toggle('btn-primary', !isSuspicious);
    submitBtn.textContent = isSuspicious ? '標記為可疑' : '確認為授權操作';

    batchConfirmModal.show();
}

/** 通知裡的略過明細：最多列 10 筆，其餘只寫筆數 */
function skippedText(skipped) {
    const shown = skipped.slice(0, 10).map(item => `${item.hostName || '（未指定主機）'}（${item.reason}）`);
    const rest = skipped.length - shown.length;
    return shown.join('、') + (rest > 0 ? `，另有 ${rest} 筆` : '');
}

/**
 * 顯示批次處理中被略過的項目與原因。
 */
function showSkippedModal(result) {
    const summary = document.getElementById('batch-skipped-summary');
    summary.textContent = `已處理 ${result.updatedCount} 筆，略過 ${result.skipped.length} 筆。略過明細如下：`;

    const list = document.getElementById('batch-skipped-list');
    list.replaceChildren();

    for (const item of result.skipped) {
        const row = document.createElement('div');
        row.className = 'd-flex align-items-center justify-content-between py-1 border-bottom';

        const host = document.createElement('span');
        host.className = 'lf-text-title text-truncate me-2';
        host.textContent = item.hostName || '（未指定主機）';

        const reason = document.createElement('span');
        reason.className = 'lf-text-meta';
        reason.textContent = item.reason;

        row.append(host, reason);
        list.appendChild(row);
    }

    batchSkippedModal.show();
}

if (batchConfirmForm) {
    batchConfirmForm.addEventListener('submit', async event => {
        event.preventDefault();

        const note = document.getElementById('batch-confirm-note').value.trim();
        if (batchTargetStatus === 'suspicious' && !note) {
            toast('標記為可疑時請填寫說明', 'warning');
            return;
        }

        const submitBtn = document.getElementById('batch-confirm-submit');
        const batchElement = document.getElementById('batch-confirm-modal');
        const restore = withBusy(submitBtn, '處理中', batchElement);
        const sameOpening = holdOpening(batchElement);
        const ids = batchChanges.map(change => change.changeId);
        const label = `${ids.length} 筆權限異動`;

        try {
            const result = await api.post('/api/permission-changes/confirm/batch', {
                changeIds: ids,
                status: batchTargetStatus,
                note: note || null
            }, { silent: true });

            if (result.skipped && result.skipped.length > 0) {
                const summary = `已處理 ${result.updatedCount} 筆權限異動，略過 ${result.skipped.length} 筆`;
                if (sameOpening()) {
                    toast(summary, 'warning');
                    showSkippedModal(result);
                } else {
                    // 使用者已經離開：不疊開清單視窗，略過哪些寫在通知裡
                    toast(`${summary}：${skippedText(result.skipped)}`, 'warning', 0);
                }
            } else {
                toast(`已處理 ${result.updatedCount} 筆權限異動`, 'success');
            }

            // 只取消送出的那幾筆：途中另外勾的要留著
            for (const id of ids) selectedChanges.delete(id);
            if (sameOpening()) batchConfirmModal.hide();
            await reload();
        } catch (error) {
            reportSaveFailure(error, sameOpening, label);
        } finally {
            sameOpening.done();
            restore();
        }
    });
}

function resetFilters() {
    if (keywordInput) keywordInput.value = '';
    if (subnetInput) subnetInput.value = '';
    if (sourceSelect) sourceSelect.value = '';
    if (fromInput) fromInput.value = '';
    if (toInput) toInput.value = '';
    selectedCategories.clear();
    selection.clear();   // 篩選換了，先前選取的項目多半已不在結果內
    clearSubnetError();
    renderCategoryChips();
    try {
        localStorage.removeItem(STORAGE_KEY);
    } catch {}
    currentPage = 1;
    reload();
}

function onSearchInput() {
    clearSubnetError();
    clearTimeout(searchDebounce);
    searchDebounce = setTimeout(() => {
        currentPage = 1;
        reload();
    }, 300);
}

if (filterForm) {
    filterForm.addEventListener('submit', event => {
        event.preventDefault();
        clearTimeout(searchDebounce);
        currentPage = 1;
        reload();
    });
}

if (keywordInput) {
    keywordInput.addEventListener('input', onSearchInput);
}

if (subnetInput) {
    subnetInput.addEventListener('input', onSearchInput);
}

if (sourceSelect) {
    sourceSelect.addEventListener('change', () => {
        currentPage = 1;
        reload();
    });
}

if (fromInput) {
    fromInput.addEventListener('change', () => {
        currentPage = 1;
        reload();
    });
}

if (toInput) {
    toInput.addEventListener('change', () => {
        currentPage = 1;
        reload();
    });
}

bindRangeChips({
    fromInput,
    toInput,
    onApply: () => {
        currentPage = 1;
        reload();
    }
});

if (resetBtn) {
    resetBtn.addEventListener('click', resetFilters);
}

document.getElementById('btn-select-all-matching')
    ?.addEventListener('click', event => selectAllMatching(event.currentTarget));
document.getElementById('btn-batch-authorize')
    ?.addEventListener('click', () => openBatchConfirmModal('authorized'));
document.getElementById('btn-batch-suspicious')
    ?.addEventListener('click', () => openBatchConfirmModal('suspicious'));
document.getElementById('btn-clear-selection')
    ?.addEventListener('click', () => selection.clear());

// 頁首：一句用途副標＋「為什麼要逐筆確認」說明（原 .lf-hint）
renderPageHeader(document.getElementById('page-header'), {
    subtitle: '請逐筆確認是否為授權操作。',
    help: {
        title: '為什麼要逐筆確認',
        content: '自動檢查負責發現有異動，逐筆確認讓了解環境的人判斷這筆是否正常——同一筆 ACL 新增，管理員自己設定的就是正常維運，非預期出現的就是入侵訊號。'
    }
});

initFiltersFromUrlOrStorage();
// 先取類別清單再渲染篩選晶片，避免第一次畫面上的類別篩選是空的
loadCategories().then(renderCategoryChips);
guardLoad(loadContainers(), load);
