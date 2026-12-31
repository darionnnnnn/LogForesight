/**
 * 問題查詢（docs/WEB-SPEC.md §9.2）。
 *
 * 篩選條件與 URL 查詢字串同步（§8.6-2）——查詢結果可以複製網址給同事，
 * 所有下鑽（§8.4）只需要「組出網址再導頁」，明細頁不必為下鑽寫額外程式碼。
 *
 * 三個檢視角度共用同一條篩選列與同一組 URL 參數（view=detail|host|date）：
 *   - 明細：一列一筆風險日（主機×日期）
 *   - 依主機：日期合併，一列一台主機
 *   - 依日期：主機合併，一列一天
 * 風險層級與風險類型是即點即篩的 chip；主機／日期／Event ID 走表單套用。
 */

import { api, getAiAvailable, getDisplaySettings, getCurrentUser, hasCapability, canViewHandlerPage } from '../core/api.js';
import { appUrl, recordDetailUrl, ruleEditUrl } from '../core/paths.js';
import { showHeatDrillNote } from '../core/heat-drill-note.js';
import {
    renderTable, renderLoading, renderSpinner, renderEmpty, renderError, toast, renderPagination, renderPager, withBusy, renderChips,
    loadPageSize, PAGE_SIZE_OPTIONS, showDetailModal, button, searchableUserSelect, candidatesToUserOptions, guardLoad,
    headerWithHelp, icon, bindPastDateCheck, linkButton
} from '../core/ui.js';
import { holdOpening, reportSaveFailure } from '../core/modal-guard.js';
import { statusNote, roleText, filterDisclosure, disclosure, metaLine, fact } from '../core/elements.js';
import { moreMenu } from '../core/row-menu.js';
import { HIDE_GUIDE_COLUMNS, HIDE_GUIDE_ROWS, HIDE_GUIDE_LEAD } from '../core/hide-guide.js';
import { statusesWhere, statusMeta } from '../core/handling-statuses.js';
import {
    riskBadge, handlingBadge, statusBadge, severityBadge, CATEGORY_ORDER, categoryName, severityName, formatNumber,
    formatUserName, toLocalDateString, analysisAnchorLocal, aiStateOf, aiStateBadge, hasNoAiSummary, latestStatusCell, issueBaselineBadge, issueBaselineText, severityCell, issueDensityCell
} from '../core/format.js';
import { renderAiText, aiPlainText } from '../core/markdown-lite.js';
import { openIssueStatusReplyModal } from './issue-status-reply.js';
import { openIssueMuteModal } from './issue-mute-modal.js';
import { openHideTriage, HIDE_TRIAGE_ACTION } from './hide-triage-panel.js';
import { bindRangeChips, showRangeProblem, RANGE_BLOCKED } from '../core/date-range.js';
import { setFieldError, clearFieldError } from '../core/field-errors.js';
import { hostLabel } from '../core/host-quick-search.js';
import { createSeqGuard } from '../core/async-guards.js';
import { fadeIn, reveal, watchChanges, swap } from '../core/motion.js';
import { registerAiPage } from '../core/ai-assistant.js';
import { copyText } from '../core/clipboard.js';
import { compareText } from '../core/collation.js';

// 預設不顯示低風險：清單常被低風險的雜訊淹沒，真正要處理的高／中反而被推到後面
const DEFAULT_RISKS = ['高', '中'];

const form = document.getElementById('filter-form');
const listContainer = document.getElementById('record-list');

let currentView = 'detail';
/** 頁面載入（或整組套用條件）時的查詢字串：熱度格下鑽提醒要看它（首次查詢會改寫網址、拿掉辨識參數） */
let arrivalSearch = location.search;
let currentPage = 1;
let pageSize = loadPageSize('records');
// 表頭排序：key 隨視角而異（明細 date/host/risk；依主機 host/highRisk/...；依日期 date/hostCount/...），
// 因此視角切換時重設（見 view-toggle 事件），不像篩選條件那樣沿用
let sort = { key: '', dir: 'desc' };
let lastResult = null;
/** 產生 lastResult 那次查詢的風險層級篩選（畫面上的 chip 之後可能又改過，彙總欄位要對照查詢當下的條件） */
let lastRiskLevels = [];
// 全站「日風險等級顯示」設定允許的等級（見 syncRiskChipSemantics）
let dayRiskVisible = new Set(['高', '中', '低']);

let aiAvailable = false;

// 依問題視角批次指派（docs/archive/FEEDBACK-4-PLAN.md §4）：只有 Assign 能力才顯示「指派」鈕
let currentUser = null;

// 主機篩選（§5.4 D-4）：兩千台規模下不能把全部主機灌進一個 <select>，
// 改成搜尋式 autocomplete＋已選主機顯示為可移除 chip。key 用字串，與 URL/DOM dataset 一致
const selectedHosts = new Map();   // hostId(string) → 條件標籤文字（hostLabel，與建議清單同一個寫法）
let hostGroups = [];
const activeGroupIds = new Set();  // groupId(string)
let refreshMoreFilters;
let aiPage;

async function init() {
    // 從報表熱度格下鑽來的才顯示單位說明；要在首次 search() 改寫網址前讀
    showHeatDrillNote(document.getElementById('heat-drill-note'), arrivalSearch, currentView);
    applyUrlToForm();
    refreshMoreFilters = setupMoreFilters();
    currentUser = await getCurrentUser();
    await Promise.all([resolveSelectedHostsFromUrl(), loadGroupOptions(), applyDayRiskVisibility()]);
    // 條件的選項到齊才開放由對話帶入
    aiPage = registerAiPage({ getQuery: () => location.search, applyQuery, askPage: true, experimental: true, getBlocked: askBlocked });
    // 先掛主機欄：首次查詢要等回應，這段期間打的字也要有清單與清錯誤
    setupHostAutocomplete();
    await search();
    initAiSummary();
}

/** 只有「依問題」有全部結果的總數；其他檢視只交得出目前這一頁，AI 會把「這頁沒有」說成「沒有」 */
function askBlocked() {
    if (currentView !== 'issue') {
        return {
            message: '這個檢視只看得到目前這一頁的資料。切到「依問題」，AI 才有全部結果的統計可以回答。',
            actionText: '切到「依問題」',
            onAction: () => document.querySelector('#view-toggle [data-view="issue"]').click()
        };
    }
    if (!blockedQuery) return null;
    const onHost = blockedQuery === HOST_BLOCKED;
    return {
        message: `${blockedQuery.title}。${blockedQuery.hint}`,
        actionText: onHost ? '到主機欄' : '到日期欄',
        // 先收起面板：窄螢幕才看得到欄位，焦點也不會被面板拿回去
        onAction: () => {
            aiPage.close();
            const field = document.getElementById(onHost ? 'filter-host-search' : 'filter-to');
            // 這次 click 接著會冒泡到 document 把主機清單收起：聚焦延到下一個工作，清單才開得起來
            setTimeout(() => field.focus());
        }
    };
}

/**
 * 日風險等級顯示（docs/archive/FEEDBACK-3-PLAN.md #8）：隱藏被全站「日風險等級顯示」設定藏起來的
 * 篩選 chip——留著會讓使用者點選一個「選了也查不到東西」的條件（後端已在 RecordRepository
 * 過濾掉該等級，勾選它只會得到空結果，卻看不出是「真的沒有」還是「被藏起來」）。
 *
 * 隱藏的同時**取消 active**：applyUrlToForm 可能已依 URL／預設值把被藏等級點亮
 * （例如下鑽連結帶 riskLevels=中），只藏不取消會留下一個看不見卻仍生效的篩選——
 * 使用者面對空清單、又沒有任何可點的東西能解除它，正是隱藏 chip 想避免的死路。
 * 在 init 的首次 search() 之前執行，取消後的條件才是實際送出的查詢。
 */
async function applyDayRiskVisibility() {
    dayRiskVisible = new Set((await getDisplaySettings())?.visibleDayRiskLevels ?? ['高', '中', '低']);
    syncRiskChipSemantics();
}

/**
 * 這排 chip 在不同視角是**不同層級**：依問題視角（問題主視角）篩的是「問題嚴重度」，
 * 其餘視角篩的是「日風險等級」。因此：
 *   - 標籤文字隨視角改，使用者看得出自己在篩什麼；
 *   - 全站「日風險等級顯示」設定只能藏／取消日層級的 chip，**不能**動到依問題視角的嚴重度
 *     篩選（拿日層級的可見性去取消嚴重度條件，會讓低嚴重度問題整批消失、與儀表板風險類型卡
 *     的數字對不上，正是這個設定想避免的那種「看不見卻仍生效」）。
 */
function syncRiskChipSemantics() {
    const isIssueView = currentView === 'issue';
    const label = document.getElementById('filter-risk-label');
    if (label) label.textContent = isIssueView ? '問題嚴重度' : '風險層級';

    for (const btn of document.querySelectorAll('#filter-risk-chips [data-risk]')) {
        const hidden = !isIssueView && !dayRiskVisible.has(btn.dataset.risk);
        btn.classList.toggle('d-none', hidden);
        if (hidden) btn.classList.remove('active');
        btn.title = isIssueView ? '問題自身的嚴重度（與該問題出現在哪種風險日無關）' : '';
    }
}

/**
 * AI 歸納（docs/archive/HISTORY.md §6 W1-2）：使用者主動點才呼叫（查詢頁高頻，
 * 自動呼叫會塞爆 AI 佇列）。只在明細視角、且 AI 可用時顯示按鈕。
 */
async function initAiSummary() {
    aiAvailable = await getAiAvailable();
    updateAiSummaryButton();

    document.getElementById('btn-ai-summary').addEventListener('click', runAiSummary);
}

// 歸納的序號：清單重查、清空或離開明細後，晚到的歸納作廢
const aiSummaryGuard = createSeqGuard();

// 失敗提示放在摘要區內最後一列；下一次成功或篩選變更（search() 清空摘要區）時一併清掉
function showAiSummaryNotice(area, text) {
    area.querySelector?.('[data-role="ai-summary-notice"]')?.remove();
    const note = document.createElement('div');
    note.className = 'lf-text-meta';
    note.setAttribute('data-role', 'ai-summary-notice');
    note.textContent = text;
    area.appendChild(note);
}

async function runAiSummary() {
    if (showRangeProblem(document.getElementById('filter-from'), document.getElementById('filter-to'))) return;
    // 歸納用的是網址上的條件；主機欄還有沒選定的字時，網址不含它
    const hostInput = document.getElementById('filter-host-search');
    if (hostInput.value.trim()) {
        if (hostInput.getAttribute('aria-invalid') !== 'true') setFieldError(hostInput, HOST_UNSELECTED_MESSAGE);
        return;
    }
    const area = document.getElementById('ai-summary');
    if (blockedQuery) {
        showAiSummaryNotice(area, `${blockedQuery.title}。${blockedQuery.hint}`);
        return;
    }
    const button = document.getElementById('btn-ai-summary');
    const restore = withBusy(button, '歸納中');
    // 等回應期間條件變了（含被擋下而網址沒變），這份歸納就是別組條件的，回來時直接丟棄
    const queryAtClick = location.search;
    const seq = aiSummaryGuard.next();
    const isStale = () => !aiSummaryGuard.isCurrent(seq) || location.search !== queryAtClick;
    try {
        const params = new URLSearchParams(queryAtClick);
        // 先彙總整批結果再等 AI，可能超過一般查詢的逾時
        const result = await api.get(`/api/ai/query-summary?${params.toString()}`, { silent: true, timeoutMs: 120000 });
        if (isStale()) return;
        area.replaceChildren();
        if (!result || !result.text) {
            toast('目前沒有跨主機的共通訊號可歸納', 'info');
            return;
        }
        const box = document.createElement('div');
        box.className = 'alert alert-light border mb-0';
        // AI 產出走 markdown-lite 唯一渲染出口（S7）：DOM 組裝、不解析 HTML
        renderAiText(box, result.text, { badge: 'AI 歸納', badgeClassName: 'lf-badge lf-badge--secondary me-2' });
        area.appendChild(box);
        fadeIn(box);
    } catch (err) {
        if (isStale()) return;
        // 失敗一律不清空既有摘要，只在最後一列補一行中性提示（同一列覆寫，不疊兩行）
        if (err?.status === 429) {
            showAiSummaryNotice(area, err.retryAfterSeconds
                ? `AI 暫時休息，約 ${err.retryAfterSeconds} 秒後再試。`
                : 'AI 暫時休息，請稍後再試。');
        } else {
            showAiSummaryNotice(area, '這次歸納沒有成功，請稍後再試。');
        }
    } finally {
        restore();
    }
}

function updateAiSummaryButton() {
    // 只有明細視角支援歸納（彙總視角沒有逐筆問題可聚類）
    document.getElementById('btn-ai-summary').classList.toggle('d-none', !aiAvailable || currentView !== 'detail');
    if (currentView !== 'detail') {
        aiSummaryGuard.next();
        document.getElementById('ai-summary').replaceChildren();
    }
}

/**
 * 網址帶的 hostIds 只有數字，畫面上的 chip 需要顯示名稱——用 ids= 參數精確取回
 * （不受 query= 搜尋的 20 筆上限），下鑽連結（例如報表的主機排行）才能正確還原成 chip。
 * 條件當場就換好，不等名稱：等的期間按查詢或改其他條件，用的也是網址上的主機。
 */
async function resolveSelectedHostsFromUrl() {
    const ids = splitCsv(new URLSearchParams(location.search).get('hostIds'));
    selectedHosts.clear();
    // 查不到名稱的以編號顯示：丟掉的話，這次查詢會悄悄變成全部主機
    for (const id of ids) selectedHosts.set(id, `主機 #${id}`);
    if (ids.length > 0) {
        try {
            const { items } = await api.get(`/api/hosts?ids=${encodeURIComponent(ids.join(','))}`, { silent: true });
            for (const host of items) {
                const id = String(host.hostId);
                if (selectedHosts.has(id)) selectedHosts.set(id, hostLabel(host));   // 等的期間可能已換成別的主機
            }
        } catch { /* 留著編號 */ }
    }
    renderHostChips();
}

function renderHostChips() {
    const container = document.getElementById('filter-host-chips');
    container.replaceChildren();

    for (const [id, name] of selectedHosts) {
        const chip = document.createElement('span');
        // 名稱加顯示名稱長度不定，窄螢幕要能換行
        chip.className = 'lf-badge lf-badge--wrap lf-badge--primary d-inline-flex align-items-center gap-1';

        const text = document.createElement('span');
        text.textContent = name;
        chip.appendChild(text);

        const remove = document.createElement('button');
        remove.type = 'button';
        remove.className = 'btn-close btn-close-sm lf-close-xs';
        remove.setAttribute('aria-label', `移除主機：${name}`);
        remove.addEventListener('click', () => {
            selectedHosts.delete(id);
            renderHostChips();
            currentPage = 1;
            search();
        });
        chip.appendChild(remove);

        container.appendChild(chip);
    }
}

let hostSuggestTimer = null;
const hostSuggestGuard = createSeqGuard();

/** 搜尋式主機 autocomplete：欄位有 2 字元以上時查伺服器（打字、點欄位或焦點回到欄位；防抖 250ms），點建議項加入 chip */
function setupHostAutocomplete() {
    const input = document.getElementById('filter-host-search');

    // 打字、聚焦、點擊共用同一個防抖計時器：一次點擊同時觸發 focus 與 click，只送一個請求
    const scheduleSuggestions = () => {
        clearTimeout(hostSuggestTimer);
        const value = input.value.trim();
        if (value.length < 2) return false;
        hostSuggestTimer = setTimeout(() => loadHostSuggestions(value), 250);
        return true;
    };

    input.addEventListener('input', () => {
        clearFieldError(input);
        if (!scheduleSuggestions()) hideHostSuggestions();
    });
    // 回到欄位時清單要在（紅字叫人從清單選）；紅字不清掉
    input.addEventListener('focus', scheduleSuggestions);
    input.addEventListener('click', scheduleSuggestions);
    // 人已經離開就不再打開清單（會蓋住後面的欄位）；已打開的留著，按清單項目時焦點會先離開主機欄
    input.addEventListener('blur', cancelHostSuggestions);

    document.addEventListener('click', event => {
        if (!event.target.closest('#filter-host-search, #filter-host-suggestions')) hideHostSuggestions();
    });
}

/** 全文查不到而文字含「（」時，再用「（」之前的字查一次：站台顯示的「名稱（顯示名稱）」整串不是任何一個欄位 */
async function fetchHosts(query) {
    const get = text => api.get(`/api/hosts?query=${encodeURIComponent(text)}`, { silent: true });
    const result = await get(query);
    const head = query.split('（')[0].trim();
    // head 是空字串時不查：伺服器會回全部主機
    if (result.items.length > 0 || head === '' || head === query) return result;
    return get(head);
}

async function loadHostSuggestions(query) {
    const seq = hostSuggestGuard.next();
    let result;
    try {
        result = await fetchHosts(query);
    } catch {
        return;
    }
    // 清單已收起（選了主機、點到別處）：晚到的回應不再打開它
    if (hostSuggestGuard.isCurrent(seq)) showHostSuggestions(result);
}

function showHostSuggestions(result) {
    const suggestions = document.getElementById('filter-host-suggestions');
    const candidates = result.items.filter(h => !selectedHosts.has(String(h.hostId)));
    suggestions.replaceChildren();

    if (candidates.length === 0) {
        suggestions.classList.remove('show');
        return;
    }

    for (const host of candidates) {
        const item = document.createElement('button');
        item.type = 'button';
        item.className = 'dropdown-item small';
        item.textContent = hostLabel(host);
        item.addEventListener('click', () => {
            selectHost(host);
            currentPage = 1;
            search();
        });
        suggestions.appendChild(item);
    }

    // 截斷要說出來（體檢 X4）：2000 台環境輸入常見前綴可能有數百台符合，
    // 只出現 20 筆而不說明，使用者會合理地認為「就只有這 20 台」
    if (result.truncated) {
        const note = document.createElement('div');
        note.className = 'dropdown-item-text lf-text-meta border-top';
        note.textContent = `顯示前 ${result.items.length} 筆，共 ${result.total} 筆符合，請再輸入以縮小範圍`;
        suggestions.appendChild(note);
    }

    suggestions.classList.add('show');
}

/** 取消還沒顯示的建議清單：等待中的查詢不送，已送出的回應丟掉 */
function cancelHostSuggestions() {
    clearTimeout(hostSuggestTimer);
    hostSuggestGuard.next();
}

function hideHostSuggestions() {
    cancelHostSuggestions();
    const suggestions = document.getElementById('filter-host-suggestions');
    suggestions.replaceChildren();
    suggestions.classList.remove('show');
}

/** 把主機加進條件，主機欄清空 */
function selectHost(host) {
    selectedHosts.set(String(host.hostId), hostLabel(host));
    renderHostChips();
    hideHostSuggestions();
    const input = document.getElementById('filter-host-search');
    input.value = '';
    clearFieldError(input);
}

const HOST_UNSELECTED_MESSAGE = '主機還沒選定，請從清單選，或清空主機欄';
const HOST_NO_SUCH_IP_MESSAGE = '沒有這個 IP 的主機，請從清單選，或清空主機欄';
const HOST_NO_EXACT_MESSAGE = '沒有完全相符的主機，請從清單選，或清空主機欄';

/** 主機欄的字沒有選定而沒有送出查詢時，清單區顯示的說明 */
const HOST_BLOCKED = { title: '主機還沒選定', hint: '請從清單選主機，或清空主機欄後再查詢。' };

/** 完整的 IP：四段十進位，或含冒號而整串是合法的 IPv6 */
function isFullIp(text) {
    if (/^\d{1,3}(\.\d{1,3}){3}$/.test(text)) return true;
    if (!text.includes(':')) return false;
    try {
        new URL(`http://[${text}]`);
        return true;
    } catch {
        return false;
    }
}

/**
 * 主機欄有字、但沒有從清單選：查詢之前先查出是哪一台。
 * 名稱、顯示名稱、IP 或站台顯示的寫法完全相同的那一台；沒有完全相同時，唯一符合的那一台（完整的 IP 除外）。
 * 已選的主機不算台數。
 * @returns 'ready' 照常查詢；'superseded' 較新的查詢接手，停下；'blocked' 不能查詢
 */
async function resolveTypedHost(seq) {
    const input = document.getElementById('filter-host-search');
    const text = input.value.trim();
    let result = null;
    try {
        result = await fetchHosts(text);
    } catch { /* result 留 null */ }
    if (!searchGuard.isCurrent(seq)) return 'superseded';
    const current = input.value.trim();
    // 等的期間清空了欄位：就是不限主機，這次查詢照常進行
    if (current === '') return 'ready';
    // 改成別的字：這次的查詢結果不再代表欄位內容，不加條件也不顯示錯誤
    if (current !== text) return 'blocked';

    if (!result) {
        setFieldError(input, '主機清單讀取失敗，請再試一次');
        return 'blocked';
    }
    if (result.items.length === 0) {
        setFieldError(input, '找不到這台主機。已停用或你沒有權限的主機不會列出');
        return 'blocked';
    }

    const needle = text.toLowerCase();
    const fields = host => [host.hostName, host.displayName, host.ipAddress];
    // 清單的寫法是 hostLabel，報表的寫法是「顯示名稱（名稱）」
    const isExact = host => [...fields(host), hostLabel(host), host.displayName && `${host.displayName}（${host.hostName}）`]
        .some(value => value?.toLowerCase() === needle);
    // 打的字真的在那台的欄位裡；用「（」前段退回查到的不算
    const contains = host => fields(host).some(value => value?.toLowerCase().includes(needle));

    const unselected = result.items.filter(host => !selectedHosts.has(String(host.hostId)));
    const exact = unselected.filter(isExact);
    const fullIp = isFullIp(text);
    let match = exact.length === 1 ? exact[0] : null;
    if (exact.length === 0) {
        // 打的就是已選的那台，或符合的全都已經是條件：沒有東西要加，清空欄位照常查詢
        if (result.items.some(isExact)
            || (!fullIp && !result.truncated && unselected.length === 0 && result.items.every(contains))) {
            hideHostSuggestions();
            input.value = '';
            clearFieldError(input);
            return 'ready';
        }
        // 完整的 IP 只認完全相同：10.1.1.1 不能自動換成 10.1.1.10
        if (!fullIp && !result.truncated && unselected.length === 1 && contains(unselected[0])) match = unselected[0];
    }
    if (match) {
        selectHost(match);
        currentPage = 1;
        return 'ready';
    }

    let message = '符合的主機不只一台，請從清單選';
    if (exact.length === 0 && fullIp) message = HOST_NO_SUCH_IP_MESSAGE;
    else if (exact.length === 0 && !result.items.some(contains)) message = HOST_NO_EXACT_MESSAGE;
    setFieldError(input, message);
    hideHostSuggestions();
    showHostSuggestions(result);
    return 'blocked';
}

/** 主機群組 chip（§5.4 D-4）：只列出目前使用者看得到主機所屬的群組，選了不限的角色不會看到空群組 */
async function loadGroupOptions() {
    try {
        hostGroups = await api.get('/api/hosts/groups', { silent: true });
    } catch {
        hostGroups = [];
    }

    const row = document.getElementById('filter-group-row');
    row.classList.toggle('d-none', hostGroups.length === 0);
    if (hostGroups.length === 0) return;

    renderChips(document.getElementById('filter-group-chips'), {
        items: hostGroups.map(g => ({ value: String(g.groupId), label: g.groupName })),
        attr: 'group',
        activeValues: [...activeGroupIds],
        multi: true,
        onToggle: (value, active) => {
            if (active) activeGroupIds.add(value); else activeGroupIds.delete(value);
            refreshMoreFilters();
            currentPage = 1;
            search();
        }
    });
}

/** Event ID、來源與主機群組是次要條件：收進「更多條件」，標籤帶已套用的條件數（URL 帶進來時預設展開） */
function setupMoreFilters() {
    const more = document.getElementById('filter-more');
    const inputs = [document.getElementById('filter-event-id'), document.getElementById('filter-source')];
    const { button, refresh } = filterDisclosure(more,
        () => inputs.filter(input => input.value.trim() !== '').length + (activeGroupIds.size > 0 ? 1 : 0));
    document.getElementById('filter-actions').append(button);
    inputs.forEach(input => input.addEventListener('input', refresh));
    return refresh;
}

const applyGuard = createSeqGuard();

/**
 * 以查詢字串（不含問號，參數名與本頁網址相同）整組取代目前的條件並重新查詢；沒帶到的條件回到本頁預設。
 * 條件的還原只有「網址 → 表單」這一份，與重新整理、開啟連結走同一條路，三者的結果才會一致。
 */
async function applyQuery(query) {
    const seq = applyGuard.next();
    const flashChanges = watchChanges(document.querySelectorAll('.lf-toolbar__field, .lf-toolbar__group'));
    history.replaceState(null, '', query ? `?${query}` : location.pathname);
    arrivalSearch = location.search;
    const hostInput = document.getElementById('filter-host-search');
    hostInput.value = '';
    clearFieldError(hostInput);   // 程式改值不會觸發輸入事件
    hideHostSuggestions();
    applyUrlToForm();
    setChips('filter-group-chips', 'group', [...activeGroupIds]);
    refreshMoreFilters({ expand: true });
    updateAiSummaryButton();
    await resolveSelectedHostsFromUrl();
    // 連續套用時只由最後一次查詢：前一次的主機名稱晚到，不能用它的時機把還沒填好的條件送出去
    if (!applyGuard.isCurrent(seq)) return;
    flashChanges();
    await search();
}

/** URL → 表單／chip。下鑽進來的連結帶著條件，畫面必須反映它們 */
function applyUrlToForm() {
    const params = new URLSearchParams(location.search);

    // riskLevels 參數不存在＝首次進頁，套預設高＋中；存在（含空字串）＝尊重使用者的選擇
    setChips('filter-risk-chips', 'risk',
        params.has('riskLevels') ? splitCsv(params.get('riskLevels')) : DEFAULT_RISKS);
    setChips('filter-category-chips', 'category', splitCsv(params.get('categories')));
    setChips('filter-status-chips', 'status', splitCsv(params.get('statuses')));
    document.getElementById('filter-unassigned-chip').classList.toggle('active', params.get('unassigned') === 'true');
    document.getElementById('filter-from').value = params.get('from') ?? defaultFrom();
    document.getElementById('filter-to').value = params.get('to') ?? today();
    document.getElementById('filter-event-id').value = params.get('eventId') ?? '';
    document.getElementById('filter-source').value = params.get('source') ?? '';
    activeGroupIds.clear();
    for (const id of splitCsv(params.get('groupIds'))) activeGroupIds.add(id);

    // 預設視角（§10）：URL 完全沒有查詢參數（從側欄直接進頁）→ 依問題；帶任何參數（下鑽連結
    // 帶 statuses/severity 等明細專屬條件）→ 維持明細，下鑽連結零改動、數字對得上
    const viewParam = params.get('view');
    const hasAnyParam = [...params.keys()].length > 0;
    currentView = ['detail', 'host', 'date', 'issue'].includes(viewParam)
        ? viewParam
        : (hasAnyParam ? 'detail' : 'issue');
    setActiveView(currentView);
    currentPage = Number(params.get('page')) || 1;
    sort = { key: params.get('sort') ?? '', dir: params.get('dir') === 'asc' ? 'asc' : 'desc' };
    const urlPageSize = Number(params.get('pageSize'));
    pageSize = PAGE_SIZE_OPTIONS.includes(urlPageSize) ? urlPageSize : loadPageSize('records');
}

function splitCsv(csv) {
    return csv ? csv.split(',').filter(Boolean) : [];
}

function setChips(containerId, attr, values) {
    const wanted = new Set(values);
    for (const btn of document.querySelectorAll(`#${containerId} [data-${attr}]`)) {
        const active = wanted.has(btn.dataset[attr]);
        btn.classList.toggle('active', active);
        if (btn.getAttribute('aria-pressed') !== null) btn.setAttribute('aria-pressed', String(active));
    }
}

function activeChips(containerId, attr) {
    return Array.from(document.querySelectorAll(`#${containerId} [data-${attr}].active`))
        .map(btn => btn.dataset[attr]);
}

/**
 * 各視角支援哪些處理狀態類篩選條件。對應後端 `RecordQuerySupport`（Models/Dto/RecordQuery.cs）的支援矩陣，
 * 兩邊一起改：不支援的條件後端會直接忽略，前端不送也不顯示標籤，免得畫面宣稱篩選生效卻沒作用。
 */
const VIEW_FILTER_SUPPORT = {
    detail: ['statuses', 'overdue', 'unassigned'],
    issue: ['statuses', 'unassigned'],
    host: [],
    date: []
};

function viewSupports(view, filterKey) {
    return (VIEW_FILTER_SUPPORT[view] ?? []).includes(filterKey);
}

function setActiveView(view) {
    for (const btn of document.querySelectorAll('#view-toggle [data-view]')) {
        btn.classList.toggle('active', btn.dataset.view === view);
    }
    showHeatDrillNote(document.getElementById('heat-drill-note'), arrivalSearch, view);

    // 明細與依問題視角支援處理狀態篩選（§10：依問題篩的是「處理概況」三態）；依主機／依日期不支援
    const supportsStatus = viewSupports(view, 'statuses');
    for (const btn of document.querySelectorAll('#filter-status-chips button')) {
        btn.disabled = !supportsStatus;
        btn.title = supportsStatus
            ? (view === 'issue' ? '依問題視角篩的是各問題的處理概況（未處理／處理中／已處理）' : '')
            : '依主機／依日期視角不支援處理狀態篩選';
    }

    syncRiskChipSemantics();

    // 排序選單僅「依問題」視角顯示：總次數沒有自己的欄，其餘排序也能從表頭點
    document.getElementById('issue-sort').classList.toggle('d-none', view !== 'issue');

    // 未指派 chip 僅「依問題」視角顯示（§10）：問題角度的分派入口
    document.getElementById('filter-unassigned-group').classList.toggle('d-none', view !== 'issue');
    const unassignedChip = document.getElementById('filter-unassigned-chip');
    if (view !== 'issue') unassignedChip.classList.remove('active');
    // 切回支援的視角時依 URL 恢復（篩選值保留在 URL，不因經過不支援的視角而清掉）
    else if (new URLSearchParams(location.search).get('unassigned') === 'true') unassignedChip.classList.add('active');
}

function collectFilters() {
    return {
        hostIds: [...selectedHosts.keys()],
        groupIds: [...activeGroupIds],
        riskLevels: activeChips('filter-risk-chips', 'risk'),
        categories: activeChips('filter-category-chips', 'category'),
        from: document.getElementById('filter-from').value,
        to: document.getElementById('filter-to').value,
        eventId: document.getElementById('filter-event-id').value,
        // 處理狀態現在是可見的 chip（不再只由下鑽網址帶入）
        statuses: activeChips('filter-status-chips', 'status').join(','),
        // 來源現在是可見的表單欄位（§4：跨主機同簽章查詢併入問題查詢），與 eventId 同款；
        // severity/overdue 仍只由下鑽帶入，畫面以可移除的條件標籤顯示（見 renderActiveConditions）
        source: document.getElementById('filter-source').value.trim(),
        // 未指派（§10）：依問題視角看 chip；其餘視角只由 URL 帶入（§5 報表未指派下鑽）——
        // chip 在非 issue 視角隱藏，若仍讀 chip 之外又讀 URL，會變成看不見卻仍生效的篩選，
        // 因此非 issue 視角一律以 URL 為準，並由 renderActiveConditions 顯性化成可移除標籤
        unassigned: currentView === 'issue'
            ? document.getElementById('filter-unassigned-chip').classList.contains('active')
            : new URLSearchParams(location.search).get('unassigned') === 'true',
        severity: new URLSearchParams(location.search).get('severity') ?? '',
        overdue: new URLSearchParams(location.search).get('overdue') ?? ''
    };
}

/**
 * @param keepUnsupported true＝連目前視角不支援的條件也寫入（同步網址用，讓切回支援的視角時能恢復）；
 *   預設 false＝只含 API 會處理的條件（送出查詢用）
 */
function buildQueryString(filters, page, { keepUnsupported = false } = {}) {
    const sends = key => keepUnsupported || viewSupports(currentView, key);
    const params = new URLSearchParams();
    if (filters.hostIds.length) params.set('hostIds', filters.hostIds.join(','));
    if (filters.groupIds.length) params.set('groupIds', filters.groupIds.join(','));
    // riskLevels 一律寫入（即使為空）——空字串代表「使用者選了不限」，與「首次進頁」要分得出來
    params.set('riskLevels', filters.riskLevels.join(','));
    if (filters.categories.length) params.set('categories', filters.categories.join(','));
    if (filters.from) params.set('from', filters.from);
    if (filters.to) params.set('to', filters.to);
    if (filters.eventId) params.set('eventId', filters.eventId);
    if (filters.severity) params.set('severity', filters.severity);
    if (filters.statuses && sends('statuses')) params.set('statuses', filters.statuses);
    if (filters.overdue && sends('overdue')) params.set('overdue', filters.overdue);
    if (filters.unassigned && sends('unassigned')) params.set('unassigned', 'true');
    if (filters.source) params.set('source', filters.source);
    if (currentView !== 'detail') params.set('view', currentView);
    if (sort.key) {
        params.set('sort', sort.key);
        params.set('dir', sort.dir);
    }
    // 一律明傳：後端 pageSize 預設 50，與這裡的預設 20（PAGE_SIZE_OPTIONS）不同，
    // 省略此參數會讓 API 實際回 50 筆卻誤以為是 20
    params.set('pageSize', String(pageSize));
    if (page > 1) params.set('page', String(page));
    return params.toString();
}

const ENDPOINT = {
    detail: '/api/records', host: '/api/records/by-host', date: '/api/records/by-date',
    issue: '/api/records/by-issue'
};

// 查詢序號守門：視角切換、連續篩選都會重發查詢，舊回應晚到不得蓋掉新結果
const searchGuard = createSeqGuard();

/** 最近一次查詢被擋下的原因；查詢送出後才清掉。這段期間網址還是更早的條件，拿它問 AI 會答成另一組 */
let blockedQuery = null;

/** 條件有問題、不送查詢時：清掉上一次的結果、筆數、分頁與 AI 歸納，清單位置說明原因 */
function clearResults(reason) {
    blockedQuery = reason;
    lastResult = null;
    for (const id of ['ai-summary', 'result-count', 'pager']) document.getElementById(id).replaceChildren();
    renderHideGuide(false);
    renderEmpty(listContainer, reason);
    aiPage?.refresh();
}

async function search() {
    const seq = searchGuard.next();
    const view = currentView;
    aiSummaryGuard.next();
    const hostInput = document.getElementById('filter-host-search');
    if (hostInput.value.trim()) {
        renderLoading(listContainer, 6, { refresh: true });
        const outcome = await resolveTypedHost(seq);
        if (outcome === 'superseded') return;
        if (outcome === 'blocked') {
            clearResults(HOST_BLOCKED);
            return;
        }
    } else {
        clearFieldError(hostInput);
    }
    if (showRangeProblem(document.getElementById('filter-from'), document.getElementById('filter-to'))) {
        clearResults(RANGE_BLOCKED);
        return;
    }
    const filters = collectFilters();
    const query = buildQueryString(filters, currentPage);

    // 同步網址：可直接複製分享，重新整理回到同一個結果與同一個視角；
    // 目前視角不支援的條件仍保留在網址（只是不送給 API），切回支援的視角時自動恢復
    const urlQuery = buildQueryString(filters, currentPage, { keepUnsupported: true });
    history.replaceState(null, '', urlQuery ? `?${urlQuery}` : location.pathname);
    blockedQuery = null;
    aiPage?.refresh();

    renderActiveConditions(filters);
    document.getElementById('ai-summary').replaceChildren();   // 篩選變了，舊的 AI 歸納作廢
    renderLoading(listContainer, 6, { refresh: true });
    // 帶處理狀態篩選時是整個保留期的記憶體推導，大站台會超過預設 60 秒
    let result;
    try {
        result = await api.get(`${ENDPOINT[view]}?${query}`, { timeoutMs: 120000 });
    } catch {
        // 過期請求的失敗不用理；目前這一次失敗才顯示失敗態（骨架列不可永留）
        if (searchGuard.isCurrent(seq) && view === currentView) {
            // 清單外的筆數、頁碼與「複製為 CSV」用的結果一起清掉，不留上一次的
            lastResult = null;
            for (const id of ['result-count', 'pager']) document.getElementById(id).replaceChildren();
            renderHideGuide(false);
            renderError(listContainer, { onRetry: search });
        }
        return;
    }
    // 視角已切換或已有更新的查詢：舊回應的資料形狀可能與目前視角不符，直接丟棄
    if (!searchGuard.isCurrent(seq) || view !== currentView) return;
    lastResult = result;
    lastRiskLevels = filters.riskLevels ?? [];
    render();
}

/**
 * 下鑽帶入的隱藏條件（severity/overdue/source）顯性化為可移除標籤——否則使用者只看到
 * 「為什麼只有這幾筆」卻在篩選列找不到原因。點 ✕ 移除該條件並重查。
 */
function renderActiveConditions(filters) {
    const container = document.getElementById('active-conditions');
    if (!container) return;
    container.replaceChildren();

    const tags = [];
    if (filters.severity) tags.push({ label: `嚴重度：${severityName(filters.severity)}`, param: 'severity' });
    // 目前視角不支援的條件不顯示標籤（後端會忽略），改在列尾一句話說明被略過了什麼
    const skipped = [];
    if (filters.overdue === 'true') {
        if (viewSupports(currentView, 'overdue')) tags.push({ label: '只看逾期', param: 'overdue' });
        else skipped.push('只看逾期');
    }
    if (filters.unassigned) {
        // 未指派在非 issue 視角沒有 chip 可解除（§5 報表下鑽帶入）——顯性化成可移除標籤
        if (!viewSupports(currentView, 'unassigned')) skipped.push('僅未指派');
        else if (currentView !== 'issue') tags.push({ label: '僅未指派', param: 'unassigned' });
    }
    if (filters.statuses && !viewSupports(currentView, 'statuses')) skipped.push('處理狀態');
    // 來源（§4 起）已是可見表單欄位，不再作為可移除條件標籤——清空欄位即可

    // 空白時整列連同上邊界一起隱藏，不留一條沒東西的空行
    container.classList.toggle('d-none', tags.length === 0 && skipped.length === 0);

    for (const tag of tags) {
        const chip = document.createElement('span');
        chip.className = 'lf-badge lf-badge--primary d-inline-flex align-items-center gap-1';

        const text = document.createElement('span');
        text.textContent = tag.label;
        chip.appendChild(text);

        const remove = document.createElement('button');
        remove.type = 'button';
        remove.className = 'btn-close btn-close-sm lf-close-xs';
        remove.setAttribute('aria-label', `移除條件：${tag.label}`);
        remove.addEventListener('click', () => {
            // severity/overdue 只存在 URL，移除＝從 URL 拿掉再重查
            const params = new URLSearchParams(location.search);
            params.delete(tag.param);
            history.replaceState(null, '', `?${params.toString()}`);
            currentPage = 1;
            search();
        });
        chip.appendChild(remove);
        container.appendChild(chip);
    }

    if (skipped.length) {
        const hint = document.createElement('span');
        hint.className = 'lf-text-meta';
        hint.setAttribute('data-role', 'unsupported-filters-hint');
        hint.textContent = `目前的檢視不支援：${skipped.join('、')}（切回明細可套用）`;
        container.appendChild(hint);
    }
}

const VIEW_UNIT = { detail: '筆', host: '台主機', date: '天', issue: '個問題' };

function render() {
    // 依問題視角多帶「共 N 台主機（去重）」（回饋二十輪 B2／終檢補接）：列表各列的主機數
    // 是各問題自己的台數、加總會大於儀表板風險類型卡的去重數，這個才是與卡片同一口徑的數字
    let countText = lastResult.total > 0 ? `共 ${lastResult.total} ${VIEW_UNIT[currentView] ?? '筆'}` : '';
    if (currentView === 'issue' && lastResult.total > 0 && Number.isInteger(lastResult.distinctHostCount)) {
        countText += `，共 ${lastResult.distinctHostCount} 台主機（去重）`;
    }
    const countNodes = [document.createTextNode(countText)];
    // 靜音中的問題不列在依問題視角（docs/archive/FEEDBACK-47-PLAN.md 15.3 (2)）：計數列尾端誠實說出少了幾個。
    // 查出零筆時更要說——期間內的問題若全被靜音，畫面只剩空清單，看起來像「沒有問題」
    const mutedIssueCount = lastResult.mutedIssueCount;
    if (currentView === 'issue' && Number.isInteger(mutedIssueCount) && mutedIssueCount > 0) {
        const lead = countText ? '；另有 ' : '另有 ';
        if (hasCapability(currentUser, 'Maintain')) {
            const link = document.createElement('a');
            link.href = appUrl('/work-orders') + '#muted';
            link.textContent = `${mutedIssueCount} 個問題靜音中`;
            countNodes.push(document.createTextNode(lead), link, document.createTextNode('（未列出）'));
        } else {
            countNodes.push(document.createTextNode(`${lead}${mutedIssueCount} 個問題靜音中（未列出）`));
        }
    }
    document.getElementById('result-count').replaceChildren(...countNodes);

    renderHideGuide(currentView === 'issue' && lastResult.items.length > 0);
    if (currentView === 'host') renderHostView();
    else if (currentView === 'date') renderDateView();
    else if (currentView === 'issue') renderIssueView();
    else renderDetailView();

    renderPager('pager', lastResult, {
        pageSizeKey: 'records',
        onPage: (page, size) => { currentPage = page; pageSize = size; search(); }
    });
}

// ── 明細視角 ─────────────────────────────────────────────────────────────────

function renderDetailView() {
    renderTable(listContainer, {
        columns: [
            { title: '日期', sortKey: 'date', sortDefaultDir: 'desc', render: r => roleText('lf-text-data text-nowrap', r.date) },
            { title: '主機', sortKey: 'host', truncate: true, render: r => roleText('lf-text-title', r.hostName) },
            { title: '風險', sortKey: 'risk', render: r => riskBadge(r.riskLevel) },
            { title: '狀況', render: r => headlineCell(r) },
            { title: '類型', render: r => categoryBadges(r.categories) },
            { title: '處理狀態', render: r => handlingCell(r) },
            { title: '處理人', render: r => handlerCell(r) }
        ],
        rows: lastResult.items,
        sort,
        onSort: applySort,
        rowHref: r => `/records/${r.hostId}/${r.date}${detailQuery()}`,
        empty: {
            title: '沒有符合條件的資料',
            hint: '請調整篩選條件或日期區間；若剛部署，請先確認批次分析已執行過。'
        }
    });
}

/** 表頭排序共用（三個視角的 sortKey 命名空間各自獨立，見 sort 變數註解） */
function applySort(key, dir) {
    sort = { key, dir };
    currentPage = 1;
    search();
}

/** 排序選單的值是「欄位:方向」，空字串＝預設排序 */
function applyIssueSort(value) {
    const [key, dir = 'desc'] = value.split(':');
    applySort(key, dir);
}

/** 類別條件跟著連結進明細（§8.4 下鑽上下文不中斷）：明細頁會高亮並捲到對應的問題分節 */
function detailQuery() {
    const categories = activeChips('filter-category-chips', 'category');
    return categories.length ? `?categories=${encodeURIComponent(categories.join(','))}` : '';
}

function headlineCell(record) {
    const wrap = document.createElement('span');

    const aiBadge = aiStateBadge(record, 'list', 'me-1');
    if (aiBadge) wrap.appendChild(aiBadge);

    if (record.prtgOnly) {
        const badge = document.createElement('span');
        badge.className = 'lf-badge lf-badge--info me-1';
        badge.textContent = 'PRTG';
        badge.title = '當日沒有日誌分析，只有 PRTG 訊號';
        wrap.appendChild(badge);
    }

    const text = document.createElement('span');
    // 沒有 AI 摘要時標題由伺服器補成當日最重的問題（NoAiSummary 唯一出口），前端不再自備佔位字
    text.textContent = aiPlainText(record.headline);
    if (hasNoAiSummary(record.aiState)) text.className = 'lf-text-meta';
    wrap.appendChild(text);

    if (record.hasCorrelation) {
        const badge = statusBadge('關聯訊號', 'danger', {
            icon: 'link-45deg',
            title: '程式確定性比對出的攻擊鏈／故障鏈組合'
        });
        badge.classList.add('ms-2');
        wrap.appendChild(badge);
    }

    // 涵蓋率缺口要顯眼：「沒告警」可能是「沒看」而不是「沒問題」
    if (record.hasCoverageGap) {
        const badge = statusBadge('資料不完整', 'warning', {
            icon: 'exclamation-triangle',
            title: '資料不完整或 Security log 未讀取——沒告警不等於沒問題'
        });
        badge.classList.add('ms-2');
        wrap.appendChild(badge);
    }

    return wrap;
}

function handlingCell(record) {
    const wrap = document.createElement('span');
    wrap.appendChild(handlingBadge(record.handlingStatus));

    if (record.isOverdue) {
        const overdue = document.createElement('span');
        overdue.className = 'lf-badge lf-badge--danger ms-1';
        overdue.textContent = '逾期';
        wrap.appendChild(overdue);
    }

    // 問題結案進度（方案 B）：未全部結案時顯示 N/M，讓「處理中」看得出還剩幾項
    if (record.totalIssues > 0 && record.closedIssues < record.totalIssues) {
        const progress = document.createElement('span');
        progress.className = 'lf-text-meta ms-2';
        progress.textContent = `結案 ${record.closedIssues}/${record.totalIssues}`;
        progress.title = '已結案問題數 / 當日問題總數';
        wrap.appendChild(progress);
    }

    return wrap;
}

/** 處理人姓名連到其工作頁（docs/archive/FEEDBACK-4-PLAN.md §6）；無 HandlerId（從未指派）時純文字。
 *  §9：顯示「顯示名稱(帳號)」；來自案件 fallback 時後綴「（案件）」（原後端組字，改由前端組） */
function handlerCell(record) {
    if (!record.handlerId || !record.handlerName) return record.handlerName ?? '';

    const suffix = record.handlerFromCase ? '（交辦）' : '';
    // 只有本人或具 Assign／ViewAll 才開得了處理人頁，其餘只輸出姓名文字
    const linkable = canViewHandlerPage(currentUser, record.handlerId);
    const link = document.createElement(linkable ? 'a' : 'span');
    if (linkable) link.href = appUrl(`/handlers/${record.handlerId}`);
    link.textContent = formatUserName(record.handlerName, record.handlerAccount) + suffix;
    link.addEventListener('click', event => event.stopPropagation());
    return link;
}

// ── 依主機視角（日期合併）────────────────────────────────────────────────────

/**
 * 風險層級欄位的數字：查詢只篩一個風險層級時，其他兩個層級的資料已被篩掉，
 * 顯示 0 會被讀成「這台沒有那一級的風險」——改顯示「—」。篩兩個以上或不限時，三欄都是實際計數。
 */
function riskCountCell(count, level) {
    const only = lastRiskLevels.length === 1 ? lastRiskLevels[0] : null;
    return roleText('lf-text-data', only !== null && only !== level ? '—' : String(count));
}

function renderHostView() {
    renderTable(listContainer, {
        columns: [
            { title: '主機', sortKey: 'host', truncate: true, render: h => roleText('lf-text-title', h.hostName) },
            { title: '高風險', className: 'text-end', sortKey: 'highRisk', sortDefaultDir: 'desc', render: h => riskCountCell(h.highRiskDays, '高') },
            { title: '中風險', className: 'text-end', sortKey: 'mediumRisk', sortDefaultDir: 'desc', render: h => riskCountCell(h.mediumRiskDays, '中') },
            { title: '低風險', className: 'text-end', sortKey: 'lowRisk', sortDefaultDir: 'desc', render: h => riskCountCell(h.lowRiskDays, '低') },
            { title: '關聯訊號', className: 'text-end', sortKey: 'correlation', sortDefaultDir: 'desc', render: h => correlationCell(h.correlationDays) },
            { title: '類型', render: h => categoryBadges(h.categories) },
            { title: '最新狀況', render: h => latestStatusCell(h, [h.latestDate, aiPlainText(h.latestHeadline)].filter(Boolean).join('　')) }
        ],
        rows: lastResult.items,
        sort,
        onSort: applySort,
        rowHref: h => h.hostId > 0 ? `/hosts/${h.hostId}` : null,
        empty: { title: '沒有符合條件的主機', hint: '請調整篩選條件或日期區間。' }
    });
}

// ── 依日期視角（主機合併）────────────────────────────────────────────────────

function renderDateView() {
    renderTable(listContainer, {
        columns: [
            { title: '日期', sortKey: 'date', sortDefaultDir: 'desc', render: d => roleText('lf-text-title text-nowrap', d.date) },
            { title: '主機數', className: 'text-end', sortKey: 'hostCount', sortDefaultDir: 'desc', render: d => roleText('lf-text-data', String(d.hostCount)) },
            { title: '高風險', className: 'text-end', sortKey: 'highRisk', sortDefaultDir: 'desc', render: d => riskCountCell(d.highRiskHosts, '高') },
            { title: '中風險', className: 'text-end', sortKey: 'mediumRisk', sortDefaultDir: 'desc', render: d => riskCountCell(d.mediumRiskHosts, '中') },
            { title: '低風險', className: 'text-end', sortKey: 'lowRisk', sortDefaultDir: 'desc', render: d => riskCountCell(d.lowRiskHosts, '低') },
            { title: '關聯訊號', className: 'text-end', sortKey: 'correlation', sortDefaultDir: 'desc', render: d => correlationCell(d.correlationHosts) },
            { title: '類型', render: d => categoryBadges(d.categories) }
        ],
        rows: lastResult.items,
        sort,
        onSort: applySort,
        // 點某天 → 切到明細視角並鎖定這天（單日區間）
        rowHref: d => detailForDate(d.date),
        empty: { title: '沒有符合條件的日期', hint: '請調整篩選條件或日期區間。' }
    });
}

/** 依日期視角下鑽到明細：沿用目前篩選，換成明細視角並鎖定單日區間 */
function detailForDate(date) {
    const params = new URLSearchParams(buildQueryString(collectFilters(), 1));
    params.delete('view');   // 明細是預設視角，不需要參數
    params.delete('page');
    // 依日期視角的排序欄位（如 hostCount）在明細視角不存在，不該帶過去
    params.delete('sort');
    params.delete('dir');
    params.set('from', date);
    params.set('to', date);
    return `?${params.toString()}`;
}

// ── 依問題視角（主機與日期都合併，docs/archive/FEEDBACK-4-PLAN.md §4）──────────────────

function renderIssueView() {
    // 欄位只留判斷「要不要處理」需要的；首見、出現密度、總次數與基準說明在展開列首行（issueEvidenceLine）。
    // 「問題」是唯一的吸收欄，其餘短值欄依內容收緊（DESIGN-SYSTEM §8.4a）。
    const columns = [
        { title: '問題', className: 'lf-issue-col', render: i => issueGroupCell(i) },
        { title: '嚴重度', className: 'lf-col-nowrap', sortKey: 'severity', render: i => severityCell(i.maxSeverity, i.elevatesDayRisk) },
        {
            title: '主機數',
            className: 'text-end lf-col-nowrap',
            sortKey: 'hostCount', sortDefaultDir: 'desc',
            renderHeader: () => headerWithHelp('主機數', '台：本次查詢日期區間內出現過此問題的相異主機數。主機日：累計出現的「主機×天」（即展開明細的總筆數）。徽章：最近一次影響台數 ÷ 過去 30 天每日中位數，2 倍以上（紅色）為異常擴散，小於 1 倍（綠色）為收斂。', '主機數'),
            render: i => issueHostCountCell(i)
        },
        { title: '最近出現', className: 'lf-col-nowrap', sortKey: 'lastSeen', sortDefaultDir: 'desc', render: i => issueLastSeenCell(i) },
        {
            title: '處理概況',
            className: 'lf-col-nowrap',
            renderHeader: () => headerWithHelp('處理概況', '受此問題影響的主機目前處理狀態分佈。分為未指派或待確認的「未處理」、已有交辦或跟進中的「處理中」，以及已結案或確認為雜訊/誤報的「已處理」台數。沒有任何標記、只因嚴重度不在需處理名單而視為已處理的，另列「預設不處理」，不與已處理合計。', '處理概況'),
            render: i => issueHandlingSummaryCell(i)
        },
        { title: '處理人', render: i => issueOwnershipCell(i) }
    ];

    // 動作欄：admin 的「指派」與處理人自己的「回覆處理狀態」（§11）共用同一欄——
    // 兩者都是「對這個問題做點什麼」，分兩欄會讓表格在沒有權限的角色眼中出現空欄
    columns.push({
        title: '',
        className: 'text-end lf-no-print',
        render: i => issueActionsCell(i)
    });

    document.getElementById('issue-sort').value = sort.key ? `${sort.key}:${sort.dir}` : '';

    renderTable(listContainer, {
        columns,
        rows: lastResult.items,
        sort,
        onSort: applySort,
        // 動作欄固定在列末（體檢 W1）：1024px 下這一欄整段在畫面外，
        // 而它正是 admin 在這個視角要用的東西（指派／統一標記／回覆狀態）
        stickyLastColumn: true,
        // §10：點列就地展開該問題的受影響主機×日期，每列直連風險日詳情去處理——
        // 把「看到問題→去處理」從「下鑽明細→點日期→找問題」縮短（取代原本整列導向明細視角）
        onRowExpand: (group, cell) => renderIssueOccurrences(cell, group),
        empty: { title: '沒有符合條件的問題', hint: '請調整篩選條件或日期區間。' }
    });
}

/** 展開列每頁幾台主機 */
const ISSUE_HOSTS_PAGE_SIZE = 20;

/**
 * 依問題視角的列展開（§10）：這個問題的受影響主機，一台一列——看得出哪台已經連續多天。
 * 母體與該列相同（後端 issue-hosts 沿用依問題視角的篩選與可見範圍），各列天數加總＝該列主機日數。
 * 日期標籤各連到該主機該日的風險日詳情並展開處理狀態；伺服器端分頁。
 * 篩選條件在展開當下讀一次（filterQuery），換頁與重試沿用——表單之後被改但沒送出時，同一列的各頁仍是同一組條件。
 */
async function renderIssueOccurrences(cell, group, page = 1, filterQuery = buildQueryString(collectFilters(), 1)) {
    // 換頁時沿用同一個容器：清單留在原位等新的一頁，展開區不會先縮再撐開
    let wrap = cell.lastElementChild;
    if (!wrap?.matches('[data-issue-hosts]')) {
        wrap = document.createElement('div');
        wrap.className = 'py-2';
        wrap.dataset.issueHosts = '';
        cell.replaceChildren(issueEvidenceLine(group), wrap);
    }
    renderLoading(wrap, 3, { refresh: true });

    const params = new URLSearchParams(filterQuery);
    ['view', 'sort', 'dir', 'page'].forEach(key => params.delete(key));
    params.set('source', group.source);
    params.set('eventId', String(group.eventId));
    params.set('pageSize', String(ISSUE_HOSTS_PAGE_SIZE));
    if (page > 1) params.set('page', String(page));

    let result;
    try {
        result = await api.get(`/api/records/issue-hosts?${params}`, { silent: true });
    } catch {
        renderError(wrap, { message: '載入受影響主機失敗', onRetry: () => renderIssueOccurrences(cell, group, page, filterQuery) });
        return;
    }

    // 換頁期間資料變少、原頁已不存在：退回最後一頁
    // 只在要求的頁碼真的超過最後一頁時退一次（退到的那頁必小於原頁碼，不會反覆重打）
    const lastPage = Math.ceil(result.total / result.pageSize);
    if (!result.items.length && lastPage >= 1 && page > lastPage) {
        renderIssueOccurrences(cell, group, lastPage, filterQuery);
        return;
    }

    if (!result.items.length) {
        renderEmpty(wrap, { title: '此範圍內沒有可展開的主機日', hint: '可能因目前的篩選條件或權限限制未包含此問題的主機日，可調整篩選或切換至明細視角。' });
        return;
    }

    const inner = document.createElement('div');
    renderTable(inner, {
        columns: [
            { title: '主機', truncate: true, render: r => roleText('lf-text-title', r.hostName) },
            { title: '天數', className: 'text-end lf-col-nowrap', render: r => issueHostDaysCell(r) },
            { title: '出現日', render: r => issueHostDateTags(r, group) },
            { title: '最高嚴重度', className: 'lf-col-nowrap', render: r => severityBadge(r.maxSeverity) },
            { title: '處理概況', className: 'lf-col-nowrap', render: r => handlingBadge(r.status) },
            { title: '處理人', render: r => r.handlerName ? roleText('lf-text-meta', r.handlerName) : '' },
            { title: '', className: 'text-end', render: r => linkButton('去處理', appUrl(recordDetailUrl(r.hostId, r.lastSeen, { handle: true }))) }
        ],
        rows: result.items,
        // 整列點擊與列尾「去處理」同一個意圖：到最近出現那一天並展開處理狀態；日期標籤是各自的連結
        rowHref: r => recordDetailUrl(r.hostId, r.lastSeen, { handle: true }),
        empty: { title: '沒有符合條件的主機', hint: '請調整篩選條件或日期區間。' }
    });

    const pager = document.createElement('div');
    renderPagination(pager, {
        page: result.page,
        totalPages: Math.ceil(result.total / result.pageSize),
        onPage: next => renderIssueOccurrences(cell, group, next, filterQuery)
    });

    // 保留「切到明細視角看全部」的出口
    // 一段文字裡的行內連結（不用 flex：flex 子項不算行內，點擊區要另滿 24px）
    const foot = document.createElement('p');
    foot.className = 'lf-text-meta mt-2 mb-0';
    const allLink = document.createElement('a');
    allLink.href = detailForIssue(group);
    allLink.textContent = '在明細視角檢視這個問題的全部風險日 →';
    foot.append(`共 ${formatNumber(result.total)} 台主機。`, allLink);

    wrap.replaceChildren(inner, pager, foot);
}

/** 展開列首行：表上沒有欄位的時間與數量資訊 */
function issueEvidenceLine(group) {
    const fleetFirst = group.fleetFirstSeen || group.firstSeen;
    const first = fact('首見', fleetFirst);
    first.title = '此問題在全機房歷史記錄中首次出現的日期';
    const periodFirst = group.firstSeen !== fleetFirst ? fact('本期首見', group.firstSeen) : null;
    if (periodFirst) periodFirst.title = '此問題在本次查詢區間內首次出現的日期';
    const density = fact('出現密度', issueDensityCell(group));
    density.title = '查詢期間內出現天數 ÷ 期間天數';
    const baseline = roleText('lf-text-meta', issueBaselineText(group));
    baseline.title = '最近一次影響台數與過去 30 天每日影響台數中位數的比較';
    return metaLine([first, periodFirst, density, fact('總次數', formatNumber(group.totalCount)), baseline], { className: 'pt-2' });
}

/** 「天數」格：天數；最近出現日是期間最後一天時接「仍在發生」 */
function issueHostDaysCell(row) {
    const box = document.createElement('div');
    box.className = 'd-flex flex-column align-items-end';
    box.appendChild(roleText('lf-text-data', formatNumber(row.dayCount)));
    if (row.ongoingAtPeriodEnd) box.appendChild(roleText('lf-text-meta text-nowrap', '仍在發生'));
    return box;
}

/** 出現日標籤（新到舊）：各連到該日詳情並展開處理狀態；超過上限的以「另有 N 天」連到明細視角（鎖定這台主機） */
function issueHostDateTags(row, group) {
    const box = document.createElement('div');
    box.className = 'd-flex flex-wrap gap-1';
    for (const date of row.dates) {
        const tag = document.createElement('a');
        tag.className = 'lf-chip lf-mono';
        tag.href = appUrl(recordDetailUrl(row.hostId, date, { handle: true }));
        tag.textContent = date;
        box.appendChild(tag);
    }
    if (row.moreDays > 0) {
        const params = new URLSearchParams(detailForIssue(group).slice(1));
        params.set('hostIds', String(row.hostId));
        const more = document.createElement('a');
        more.className = 'lf-chip';
        more.href = `?${params}`;
        more.textContent = `另有 ${formatNumber(row.moreDays)} 天`;
        box.appendChild(more);
    }
    return box;
}

/**
 * 依問題視角「處理人」欄：每個名字連到「這個問題、這個人」的交辦單（回饋第 47 輪定案 49）。
 * 超過 3 人時收斂成「第一人 等 N 人」——第一個名字仍是連結，收斂在前端做
 * 就是為了這個（伺服器端收斂成純文字，連結就斷了）。
 */
function issueHandlersCell(group) {
    const handlers = group.handlers ?? [];
    if (handlers.length === 0) return '';

    const wrap = document.createElement('span');
    const shown = handlers.length > 3 ? handlers.slice(0, 1) : handlers;
    shown.forEach((h, index) => {
        if (index > 0) wrap.appendChild(document.createTextNode('、'));
        const link = document.createElement('a');
        const name = formatUserName(h.displayName, h.account);
        link.href = appUrl('/work-orders') + '?' + new URLSearchParams({
            source: group.source, eventId: String(group.eventId), handlerId: String(h.handlerId)
        });
        link.textContent = name;
        link.title = `檢視 ${name} 在這個問題的交辦單`;
        link.addEventListener('click', event => event.stopPropagation());
        wrap.appendChild(link);
    });
    if (handlers.length > 3) {
        wrap.appendChild(document.createTextNode(` 等 ${handlers.length} 人`));
    }
    return wrap;
}

/**
 * 已交辦欄：顯示該問題已在進行中交辦單內的主機數與總主機數。
 * 零台時整格顯示灰字「未交辦」；有交辦時為連往總覽頁該問題篩選的連結。
 */
function issueAssignedCell(group) {
    const assigned = group.assignedHostCount || 0;
    const total = group.hostCount || 0;

    if (assigned === 0) {
        const span = document.createElement('span');
        span.className = 'lf-text-meta';
        span.textContent = '未交辦';
        return span;
    }

    const wrap = document.createElement('div');
    const line1 = document.createElement('div');
    line1.className = 'text-nowrap';

    const params = new URLSearchParams({
        source: group.source,
        eventId: String(group.eventId)
    });
    const link = document.createElement('a');
    link.href = `${appUrl('/work-orders')}?${params.toString()}`;
    link.title = '檢視這個問題的交辦單';
    link.textContent = `${assigned}／${total} 台`;
    link.addEventListener('click', event => event.stopPropagation());
    line1.appendChild(link);
    wrap.appendChild(line1);

    if (assigned < total) {
        const line2 = document.createElement('div');
        line2.className = 'lf-text-meta text-nowrap';
        line2.textContent = `還有 ${total - assigned} 台未交辦`;
        wrap.appendChild(line2);
    }

    return wrap;
}

/**
 * 處理概況：未處理／處理中／已處理／預設不處理，只列有數量的狀態。
 * 預設不處理（沒有任何標記、嚴重度不在需處理名單）不與已處理合計。
 */
function issueHandlingSummaryCell(group) {
    const wrap = document.createElement('div');
    const lines = [
        [group.unhandledCount, '未處理'],
        [group.inProgressCount, '處理中'],
        [group.resolvedCount, '已處理'],
        [group.defaultIgnoredCount, '預設不處理']
    ].filter(([count]) => count > 0);
    for (const [count, text] of lines.length > 0 ? lines : [[0, '未處理']]) {
        const line = document.createElement('div');
        line.className = 'lf-text-data';
        line.textContent = `${formatNumber(count)} 台${text}`;
        wrap.append(line);
    }
    return wrap;
}

/** 主機數格：台數、主機日，以及與基準比較的徽章（擴散警訊在表上就看得到） */
function issueHostCountCell(group) {
    const wrap = document.createElement('div');
    wrap.append(
        roleText('lf-text-data d-block', `${formatNumber(group.hostCount)} 台`),
        roleText('lf-text-meta d-block', `${formatNumber(group.dayCount)} 主機日`));
    const badge = issueBaselineBadge(group);
    if (badge) wrap.appendChild(badge);
    return wrap;
}

/** 處理人格：誰在處理，以及已交辦幾台 */
function issueOwnershipCell(group) {
    const wrap = document.createElement('div');
    const handlers = issueHandlersCell(group);
    if (handlers) {
        const line = document.createElement('div');
        line.appendChild(handlers);
        wrap.appendChild(line);
    }
    wrap.appendChild(issueAssignedCell(group));
    return wrap;
}

/**
 * 最近出現：日期＋「還在不在發生」（§10.3）。
 * 目前的排行把「90 天前爆發過、之後再也沒出現」與「今天正在發生」視為同等——
 * 前者其實該自動退場，而使用者只看日期得自己心算。
 */
function issueLastSeenCell(group) {
    const wrap = document.createElement('div');

    const date = document.createElement('div');
    date.className = 'lf-text-data';
    date.textContent = group.lastSeen;
    wrap.appendChild(date);

    // 還在發生與三天內是一般文字（持續中是事實陳述，不是逾期、失敗這類風險狀態）；久未出現退為次要資訊
    const hint = document.createElement('div');
    if (group.daysSinceLastSeen === 0) {
        hint.textContent = '昨日仍在發生';
    } else if (group.daysSinceLastSeen <= 3) {
        hint.textContent = `${group.daysSinceLastSeen} 天前`;
    } else {
        hint.className = 'lf-text-meta';
        hint.textContent = `已 ${group.daysSinceLastSeen} 天未再出現`;
    }
    wrap.appendChild(hint);

    return wrap;
}

function issueGroupCell(group) {
    const wrap = document.createElement('div');
    const head = document.createElement('div');
    head.className = 'd-flex flex-wrap align-items-baseline gap-2';
    head.append(roleText('lf-text-title lf-break-anywhere', group.issueLabel), roleText('lf-text-meta', categoryName(group.category)));
    wrap.appendChild(head);

    // 白話說明：在來源(EventId)之下多一行；單行截斷、設最大寬度、hover/focus 可看完整內容。
    // 沒有說明時寫「無說明」、原因放提示：整欄留白會讓人以為是資料漏了；分類「其他」在定義上就是
    // 沒命中任何規則。knownIssue（規則描述快照）本身就是說明，有它就不補
    const explanationText = group.plainExplanation || (group.knownIssue ? null : '無說明');
    if (explanationText) {
        const explanation = document.createElement('div');
        explanation.className = 'lf-issue-explanation';
        explanation.textContent = explanationText;
        explanation.title = group.plainExplanation || (group.category === 'Other'
            ? '未命中任何規則的事件，分類為其他'
            : '這個問題的規則沒有填寫白話說明');
        explanation.tabIndex = 0;
        wrap.appendChild(explanation);
    }

    // 問題負責人 badge（回饋十八輪批次F）：「這個問題歸誰」在主視角一眼可見——
    // 與下方 issueHandlersCell（現在誰在處理）是不同概念，見後端 IssueGroupDto.IssueOwnerNames 註解。
    if (group.issueOwnerNames?.length > 0) {
        const owner = document.createElement('div');
        owner.className = 'mt-1';
        const badge = document.createElement('span');
        badge.className = 'lf-badge lf-badge--info';
        badge.textContent = `負責人：${group.issueOwnerNames.join('、')}`;
        owner.appendChild(badge);
        wrap.appendChild(owner);
    }

    if (group.knownIssue) {
        const known = document.createElement('div');
        known.className = 'lf-text-meta';
        known.textContent = group.knownIssue;
        wrap.appendChild(known);
    }
    return wrap;
}

/** 依問題視角下鑽到明細：沿用目前篩選，鎖定這個問題（source+eventId），排序欄位不帶過去 */
function detailForIssue(group) {
    const params = new URLSearchParams(buildQueryString(collectFilters(), 1));
    params.delete('view');
    params.delete('page');
    params.delete('sort');
    params.delete('dir');
    params.set('eventId', String(group.eventId));
    params.set('source', group.source);
    return `?${params.toString()}`;
}

/**
 * 「不再顯示這個問題：選哪一種」比較表（N1）：緊接在依問題視角的表格上方，與列上「更多」選單裡的靜音、統一標記同一組選擇。
 * 預設收合；只有能做其中任何一種的人（指派、維護或處理能力）才看得到。內容與操作說明書共用 core/hide-guide.js。
 */
function renderHideGuide(visible) {
    const container = document.getElementById('issue-hide-guide');
    if (!container) return;
    container.replaceChildren();
    const canAny = ['Assign', 'Maintain', 'Handle'].some(cap => hasCapability(currentUser, cap));
    container.classList.toggle('d-none', !(visible && canAny));
    if (!visible || !canAny) return;

    const body = document.createElement('div');
    body.className = 'mt-2';
    const lead = document.createElement('p');
    lead.className = 'lf-text-meta mb-2';
    lead.textContent = HIDE_GUIDE_LEAD;
    // 連到分流入口（批次 N）：比較表是「選哪一種」的說明，真的要套用走每一列「更多」裡的「不再顯示這個問題…」
    const entryHint = document.createElement('p');
    entryHint.className = 'lf-text-meta mb-2';
    entryHint.textContent = hasCapability(currentUser, 'Maintain')
        ? '不想自己選？從下方每個問題的「更多」選「不再顯示這個問題…」，回答三個問題就會套用對應的做法。'
        : '要套用這些做法，請洽具維護權限的管理者，他可以從每個問題的「更多」選「不再顯示這個問題…」。';
    const tableHost = document.createElement('div');
    // 這裡只有一張表：不用 lf-table-aligned（同卡多表才需要的固定版面，會讓不換行的名稱欄在 1% 寬度下溢出），維持自動版面
    body.append(lead, entryHint, tableHost);
    const lines = texts => {
        const wrap = document.createElement('div');
        for (const text of texts) {
            const line = document.createElement('div');
            line.textContent = text;
            wrap.appendChild(line);
        }
        return wrap;
    };
    renderTable(tableHost, {
        columns: [
            { title: HIDE_GUIDE_COLUMNS[0], className: 'lf-col-nowrap', render: r => roleText('lf-text-label', r.name) },
            { title: HIDE_GUIDE_COLUMNS[1], render: r => lines(r.scope) },
            { title: HIDE_GUIDE_COLUMNS[2], render: r => lines(r.orders) },
            { title: HIDE_GUIDE_COLUMNS[3], render: r => lines(r.dispatch) }
        ],
        rows: HIDE_GUIDE_ROWS,
        caption: '不再顯示這個問題：六種做法的比較'
    });
    container.append(disclosure('不再顯示這個問題：選哪一種', body, { expanded: false }), body);
}

/**
 * 依問題視角的動作欄：依能力組出可用的動作，依固定優先序排——回覆處理狀態（§11）→ 交辦（§4）→
 * 統一標記（§6）→ 靜音。兩個以內全部橫排在列上；三個以上第一個留在列上、其餘收進「更多」選單，
 * 動作欄窄到不再蓋住其他欄（原本直排三、四顆，列高約 135px、FHD 下仍蓋住「處理」欄）。
 * 都沒有時回空字串——不留一顆按不下去的按鈕。
 */
function issueActionsCell(group) {
    const actions = issueActions(group);
    if (actions.length === 0) return '';
    const wrap = document.createElement('div');
    wrap.className = 'lf-row-actions';
    const inline = actions.length <= 2 ? actions : actions.slice(0, 1);
    for (const action of inline) wrap.appendChild(issueActionButton(action));
    if (actions.length > 2) wrap.appendChild(moreMenu(actions.slice(1)));
    return wrap;
}

/** 這一列可用的動作（依優先序）；每個動作是 { text, title, run } */
function issueActions(group) {
    const list = [];
    // 「是我的案件」還不夠，還要「動得了」（體檢 H2）：被指派但沒有 Handle 能力的人
    // （manager／dev／未分群組且非負責人）過去看得到這顆按鈕，按下去必定 403。
    // 後端才是真正的防線，但前端不該擺一顆一定失敗的按鈕。
    const isMyIssue = (group.handlers ?? []).some(h => h.handlerId === currentUser?.userId);
    if (isMyIssue && hasCapability(currentUser, 'Handle')) {
        list.push({
            text: '回覆處理狀態',
            title: '一次回覆這個問題在所有指派給您的主機上的處理狀態',
            run: () => openIssueStatusReplyModal(group, search)
        });
    }
    if (hasCapability(currentUser, 'Assign')) {
        list.push({ text: '交辦', title: '把這個問題交辦給處理人（建立交辦單）', run: () => openWorkOrderModal(group) });
    }
    // 統一標記具 Handle 即可（後端 O1 規則）：Assign＋Handle（管理者）不限主機，只具 Handle（主機負責人）只標到自己負責的主機
    // 只具 Handle 又不是任何主機的負責人時，可標的主機是空的：不擺一顆必定沒有對象的按鈕
    // 具 Assign（不限主機）＋Handle，或具 Handle 且至少負責一台主機（只標自己負責的）；範圍限制的防線在後端
    if (hasCapability(currentUser, 'Handle') && (hasCapability(currentUser, 'Assign') || currentUser?.ownsAnyHost === true)) {
        list.push({
            text: '統一標記',
            title: hasCapability(currentUser, 'Assign')
                ? '把這個問題在尚未有人接手的主機上一次標成結論'
                : '把這個問題在你負責、且尚未有人接手的主機上一次標成結論',
            run: () => openBulkCloseModal(group)
        });
    }
    // 靜音（B-3）：把這個問題在一段期間內完全噤聲，到期自動恢復。modal 是共用元件（問題負責與靜音頁的
    // 「靜音／延長」走同一顆）。依問題視角的列不含靜音區間，不傳 currentMute，由視窗自己查是否已在靜音中。
    if (hasCapability(currentUser, 'Maintain')) {
        list.push({
            text: '靜音',
            title: '暫時不看這個問題（到期自動恢復）',
            run: () => openIssueMuteModal({
                source: group.source,
                eventId: group.eventId,
                issueLabel: group.issueLabel,
                onApplied: search
            })
        });
    }
    // 不再顯示這個問題…（批次 N）：三個問句選對應的做法（靜音、機房結論、規則抑制），先說後果再套用；原有各入口保留
    if (hasCapability(currentUser, 'Maintain')) {
        list.push({
            text: HIDE_TRIAGE_ACTION.text,
            title: HIDE_TRIAGE_ACTION.title,
            run: () => openHideTriage({
                source: group.source,
                eventId: group.eventId,
                issueLabel: group.issueLabel,
                ruleId: group.ruleId ?? null,
                onApplied: search
            })
        });
    }
    // 調整這條規則：到規則維護直接開那條規則的編輯（連結，不是對話框）；只有命中規則、且具 Maintain 的人才有
    if (hasCapability(currentUser, 'Maintain') && group.ruleId) {
        list.push({
            text: '調整這條規則',
            title: '到規則維護開啟這條規則的編輯',
            href: appUrl(ruleEditUrl(group.ruleId)),
            run: () => { location.href = appUrl(ruleEditUrl(group.ruleId)); }
        });
    }
    return list;
}

/** 列上的動作按鈕：列內重複動作用無框品牌色文字（DESIGN-SYSTEM §6b）；不觸發整列展開 */
function issueActionButton(action) {
    // 換頁的動作是連結（中鍵、新分頁可用），點擊不觸發整列展開
    if (action.href) {
        const link = linkButton(action.text, action.href, { variant: 'outline-primary', title: action.title });
        link.addEventListener('click', event => event.stopPropagation());
        return link;
    }
    return button(action.text, {
        variant: 'outline-primary',
        opens: 'dialog',
        title: action.title,
        onClick: event => {
            event.preventDefault();
            event.stopPropagation();
            action.run();
        }
    });
}

/**
 * 統一標記 modal（docs/archive/FEEDBACK-11-PLAN.md §6）：admin 把這個問題在**尚未有人接手**的主機上
 * 一次標成結論（結案四態），原因必填。
 *
 * 三件事一定要在按下去之前看得到（定案 6-2／6-3）：套用的**期間**、哪些主機會被**略過**
 * 及原因、哪些天的「處理中／觀察中」標記會被**覆蓋**。預覽端點與落盤走同一份計畫規則。
 */
function openBulkCloseModal(group) {
    const body = document.createElement('div');
    const loadingWrap = document.createElement('div');
    loadingWrap.className = 'd-flex justify-content-center py-3';
    body.appendChild(loadingWrap);
    renderSpinner(loadingWrap, '載入受影響主機…');

    const submit = button('套用', { variant: 'primary', size: null, type: 'submit', disabled: true });
    submit.setAttribute('form', 'bulk-close-form');
    const modal = showDetailModal({ title: `統一標記：${group.issueLabel}`, body, size: 'modal-lg', actions: [submit] });
    loadBulkCloseForm(group, body, modal, submit);
}

async function loadBulkCloseForm(group, body, modal, submit) {
    const filters = collectFilters();
    const params = new URLSearchParams({ source: group.source, eventId: String(group.eventId) });
    if (filters.from) params.set('from', filters.from);
    if (filters.to) params.set('to', filters.to);

    let preview;
    try {
        preview = await api.get(`/api/handling/issue-cases/close-preview?${params.toString()}`, { silent: true });
    } catch (error) {
        body.replaceChildren();
        body.appendChild(statusNote('error', error?.message || '載入受影響主機失敗'));
        submit.remove();
        return;
    }

    renderBulkCloseForm(body, group, preview, modal, submit);
}

function renderBulkCloseForm(body, group, preview, modal, submit) {
    body.replaceChildren();

    const targets = preview.hosts.filter(h => !h.skipReason && h.dayCount > 0);
    const skipped = preview.hosts.filter(h => h.skipReason);
    const form = document.createElement('form');
    form.id = 'bulk-close-form';

    // 期間：定案 6-2 要求「正在處理的使用者」看得到本次的邊界，不能只寫在說明裡
    const rangeNote = document.createElement('div');
    rangeNote.className = 'alert alert-warning py-2 mb-3';
    rangeNote.textContent = preview.from || preview.to
        ? `本次僅處理 ${preview.from ?? '（不限）'} ～ ${preview.to ?? '（不限）'} 期間內的紀錄。`
        : '本次處理目前查詢範圍內的全部紀錄。';
    form.appendChild(rangeNote);

    const scopeNote = document.createElement('div');
    scopeNote.className = 'lf-hint mb-3';
    const canAutoApply = hasCapability(currentUser, 'Assign');
    scopeNote.textContent = (canAutoApply ? '' : '只會標到你負責的主機，其他主機會列為略過（不是你負責的主機）。') +
        '只套用到「尚未有人接手」的主機——已建立交辦的主機一律略過（要換結論請由處理人回覆或先改派）。' +
        '本操作只對上列期間內的既有紀錄下結論；規則未調整前，之後的新日子仍會產生同類問題' +
        '（標「已知雜訊」除外——會為這些主機寫入雜訊記憶，之後同問題自動標示）。';
    form.appendChild(scopeNote);

    // 摘要一律用**總數**而不是本頁列出的筆數（體檢 M10）：逐台清單有 200 筆上限，
    // 拿截斷後的長度當摘要會讓「我到底影響了多少」少報，而那正是這個操作最需要準確的數字
    const summary = document.createElement('div');
    summary.className = 'mb-3 lf-text-title';
    const overwriteDays = targets.reduce((sum, h) => sum + h.overwriteDayCount, 0);
    const affectedHosts = preview.totalHostCount - preview.skippedHostCount;
    summary.textContent = `將標記 ${formatNumber(affectedHosts)} 台主機、共 ${formatNumber(preview.totalDayCount)} 天` +
        (overwriteDays > 0 ? `（列出的主機中有 ${overwriteDays} 天原本標著處理中／觀察中，會被覆蓋）` : '') +
        (preview.skippedHostCount > 0 ? `；${formatNumber(preview.skippedHostCount)} 台略過` : '');
    form.appendChild(summary);

    if (preview.truncated) {
        const truncNote = document.createElement('div');
        truncNote.className = 'lf-hint mb-3';
        truncNote.textContent = `下方只列出前 ${preview.hosts.length} 台（共 ${formatNumber(preview.totalHostCount)} 台）——`
            + '清單僅供抽查，實際套用範圍以上方數字為準。';
        form.appendChild(truncNote);
    }

    // 逐主機明細：略過的也列出來，「沒被處理到」與「不存在」要分得清楚
    const table = document.createElement('div');
    table.className = 'mb-3';
    renderTable(table, {
        columns: [
            { title: '主機', truncate: true, render: h => h.hostName },
            { title: '將標記天數', className: 'text-end', render: h => (h.skipReason ? '—' : String(h.dayCount)) },
            { title: '覆蓋處理中', className: 'text-end', render: h => (h.overwriteDayCount > 0 ? `${h.overwriteDayCount} 天` : '') },
            { title: '已有結論', className: 'text-end', render: h => (h.alreadyClosedDayCount > 0 ? `${h.alreadyClosedDayCount} 天` : '') },
            { title: '狀態', render: h => bulkCloseStatusCell(h) }
        ],
        rows: preview.hosts,
        empty: { title: '目前查詢範圍內沒有受影響的主機', hint: '所選問題在目前查詢範圍內沒有可批次套用結論的主機，請調整查詢條件後再試。' }
    });
    form.appendChild(table);

    const statusLabel = document.createElement('label');
    statusLabel.className = 'form-label lf-text-label';
    statusLabel.textContent = '結論';
    const statusSelect = document.createElement('select');
    statusSelect.className = 'form-select form-select-sm mb-3';
    statusSelect.id = 'bulk-close-status';
    statusLabel.htmlFor = statusSelect.id;
    // 不預選結論（與回覆彈窗同一原則）：有預設值時填了原因就能直接套用成「已處理」，一次寫進很多台又沒有復原
    const placeholder = document.createElement('option');
    placeholder.value = '';
    placeholder.textContent = '請選擇結論…';
    statusSelect.appendChild(placeholder);
    for (const option of statusesWhere(s => s.closed).map(s => ({ value: s.value, label: s.shortLabel }))) {
        const el = document.createElement('option');
        el.value = option.value;
        el.textContent = option.label;
        statusSelect.appendChild(el);
    }
    form.append(statusLabel, statusSelect);

    const noteLabel = document.createElement('label');
    noteLabel.className = 'form-label lf-text-label';
    noteLabel.textContent = '原因（必填）';
    const noteInput = document.createElement('textarea');
    noteInput.setAttribute('aria-label', '原因');
    noteInput.className = 'form-control form-control-sm mb-3';
    noteInput.rows = 3;
    noteInput.placeholder = '例：確認為週期性維護作業產生，非異常。';
    form.append(noteLabel, noteInput);

    // 機房結論自動套用（回饋十九輪批次F，§2 決策一）：這次操作只處理上方列出的既有日子，
    // 勾選後才會另外把這個問題設成機房結論，讓之後新出現的主機日也自動套用同一個結論
    // 機房結論是全站的決定，只有具 Assign 的管理者能用（後端同一條規則）；只具 Handle 的主機負責人看不到這個勾選框
    let autoApplyInput = { checked: false };
    if (canAutoApply) {
        const autoApplyWrap = document.createElement('div');
        autoApplyWrap.className = 'form-check mb-3';
        autoApplyInput = document.createElement('input');
        autoApplyInput.type = 'checkbox';
        autoApplyInput.className = 'form-check-input';
        autoApplyInput.id = 'bulk-close-auto-apply';
        const autoApplyLabel = document.createElement('label');
        autoApplyLabel.className = 'form-check-label';
        autoApplyLabel.htmlFor = 'bulk-close-auto-apply';
        autoApplyLabel.textContent = '之後新出現的主機日也自動套用這個結論（設為機房結論）';
        autoApplyWrap.append(autoApplyInput, autoApplyLabel);
        form.appendChild(autoApplyWrap);
    }

    // 上限用總數判斷，不是本頁列出的筆數——列表被截斷不代表可以送出更多
    const overLimit = preview.totalDayCount > BULK_CLOSE_DAY_LIMIT;
    // 還沒選結論時不能套用；選了才啟用（對象為 0 或超過上限時一律停用）
    // 送出中改選結論不能放開按鈕；回應回來後由送出端重跑一次
    const syncSubmit = () => { submit.disabled = targets.length === 0 || overLimit || !statusSelect.value || submit.dataset.lfBusy === '1'; };
    statusSelect.addEventListener('change', syncSubmit);
    syncSubmit();

    if (overLimit) {
        const limitNote = document.createElement('div');
        limitNote.className = 'alert alert-danger py-2 mt-3 mb-0';
        limitNote.textContent = `本次將寫入 ${formatNumber(preview.totalDayCount)} 筆，超過單次上限 `
            + `${formatNumber(BULK_CLOSE_DAY_LIMIT)} 筆。請縮小日期區間或改用更精確的問題條件，分次執行。`;
        form.appendChild(limitNote);
    }

    form.addEventListener('submit', async event => {
        event.preventDefault();

        if (!statusSelect.value) {
            toast('請選擇結論', 'warning');
            return;
        }
        if (!noteInput.value.trim()) {
            toast('請填寫原因', 'warning');
            return;
        }

        const filters = collectFilters();
        const restore = withBusy(submit, '套用中', modal.element);
        const sameOpening = holdOpening(modal.element);
        try {
            const result = await api.post('/api/handling/issue-cases/bulk-close', {
                source: group.source,
                eventId: group.eventId,
                from: filters.from || null,
                to: filters.to || null,
                status: statusSelect.value,
                note: noteInput.value.trim(),
                autoApply: autoApplyInput.checked
            }, { silent: true });

            toast(`已標記 ${formatNumber(result.updatedHostCount)} 台主機、共 ${formatNumber(result.updatedDayCount)} 天` +
                  (result.skippedHostCount > 0 ? `；${formatNumber(result.skippedHostCount)} 台略過` : '') +
                  (autoApplyInput.checked ? '；已設為機房結論，之後新出現的主機日將自動套用' : ''), 'success', 6000);

            if (statusSelect.value === 'false_positive') {
                toast('若要根治誤報，請至「規則維護」調整對應規則的門檻或條件。', 'info', 8000);
            }

            if (sameOpening()) modal.close();
            // 影響範圍的追溯出口（體檢 X6）：批次寫入沒有復原機制，至少要查得到影響了哪些。
            // 導向依問題視角並鎖定同一個問題與期間，剛寫入的結論就在那裡逐台可查
            showBulkCloseTraceLink(result);
            search();
        } catch (error) {
            reportSaveFailure(error, sameOpening, `『${group.issueLabel}』的統一標記`);
        } finally {
            sameOpening.done();
            restore();
            syncSubmit();
        }
    });

    body.appendChild(form);
}

/**
 * 統一標記單次可寫入的主機日上限——與後端 IssueHandlingCommandService.MaxBulkCloseDayWrites
 * 同一個數字。**前端擋是為了在按下去之前就講清楚**（後端仍會擋，那是防繞過的實際防線）：
 * 讓使用者填完原因、按下套用之後才收到「超過上限」，等於白填一次。
 */
const BULK_CLOSE_DAY_LIMIT = 5000;

/**
 * 影響範圍的追溯連結（體檢 X6）：批次寫入沒有「上一步／復原」，成本高不做；
 * 但「影響了哪些」必須查得回去。這裡給一個帶問題與期間的依問題視角連結，
 * 點進去展開就是剛才被寫入的那些主機日。
 */
function showBulkCloseTraceLink(result) {
    const params = new URLSearchParams({ view: 'issue', source: result.source, eventId: String(result.eventId) });
    if (result.from) params.set('from', result.from);
    if (result.to) params.set('to', result.to);

    const link = document.createElement('a');
    link.href = appUrl(`/records?${params.toString()}`);
    link.textContent = '檢視這次影響的清單';
    toast(link, 'info', 10000);
}

function bulkCloseStatusCell(host) {
    const span = document.createElement('span');
    if (host.skipReason) {
        span.className = 'lf-text-meta';
        span.textContent = `略過：${host.skipReason}`;
    } else {
        span.textContent = '將標記';
    }
    return span;
}

/**
 * 交辦 modal（依問題視角建立交辦單）。
 */
function openWorkOrderModal(group) {
    const body = document.createElement('div');
    body.className = 'lf-wo-body';
    const loadingWrap = document.createElement('div');
    loadingWrap.className = 'd-flex justify-content-center py-3';
    body.appendChild(loadingWrap);
    renderSpinner(loadingWrap);

    const submitBtn = button('建立交辦單', { variant: 'primary', size: null, type: 'submit', disabled: true });
    submitBtn.setAttribute('form', 'wo-assign-form');
    const modal = showDetailModal({ title: `交辦：${group.issueLabel}`, body, size: 'modal-lg', actions: [submitBtn] });
    loadWorkOrderForm(group, body, modal, submitBtn);
}

async function loadWorkOrderForm(group, body, modal, submitBtn) {
    let users, groups;
    try {
        // 人選走派工人選端點（啟用且具 Handle，附看得到幾台／暫停／最近處理過）；
        // 主機取自篩選列選的主機，未選主機（群組或全站）時傳空集合，不標「看不到」
        const filters = collectFilters();
        const [candidates, loadedGroups] = await Promise.all([
            api.post('/api/work-orders/candidates', {
                hostIds: filters.hostIds.map(Number),
                source: group.source,
                eventId: group.eventId != null ? Number(group.eventId) : null
            }, { silent: true }),
            api.get('/api/admin/groups', { silent: true })
        ]);
        users = candidatesToUserOptions(candidates);
        groups = loadedGroups;
    } catch (error) {
        body.replaceChildren();
        body.appendChild(statusNote('error', error?.message || '載入資料失敗'));
        submitBtn.remove();
        return;
    }

    renderWorkOrderForm(body, group, users, groups, modal, submitBtn);
}

/** 交辦範圍由頁面篩選推導：有選主機→Hosts；否則有選主機群組→Groups；都沒有→All（payload 與畫面共用） */
function workOrderScopeKind(filters) {
    if (filters.hostIds.length > 0) return 'Hosts';
    if (filters.groupIds.length > 0) return 'Groups';
    return 'All';
}

function workOrderScopeText(scopeKind, filters) {
    if (scopeKind === 'Hosts') return `指定主機（篩選列選的 ${formatNumber(filters.hostIds.length)} 台）`;
    if (scopeKind === 'Groups') {
        const names = filters.groupIds.map(id => {
            const found = hostGroups.find(g => String(g.groupId) === String(id));
            return found ? found.groupName : `群組 #${id}`;
        });
        return `主機群組：${names.join('、')}`;
    }
    return '全站（依目前篩選的期間）';
}

/** 預覽清單「狀態」欄文字：一般／處理中／已結案／先前判定不處理（帳號或日期缺就省略該段） */
export function workOrderHostStatusText(host) {
    const MD = /^\d{4}-(\d{2})-(\d{2})/.exec(String(host.closedAt ?? ''));
    const tail = [host.closedByAccount || null, MD ? `${MD[1]}-${MD[2]}` : null].filter(Boolean).join('，');
    const paren = tail ? `（${tail}）` : '';
    if (host.closedReason === 'closed') {
        const status = statusMeta(host.closedStatus)?.shortLabel ?? host.closedStatus ?? '';
        return `已結案${status ? '：' + status : ''}${paren}`;
    }
    if (host.closedReason === 'dismissed') return `先前判定不處理${paren}`;
    if (host.existingHandlerName) return `處理中（目前：${host.existingHandlerName}）`;
    return '未處理';
}

/**
 * 交辦預覽的主機表格（勾選、主機、狀態）。一般主機勾選＝不在 excludedHostIds；
 * 已結案／不再打擾的主機預設不勾，勾了才進 reopenHostIds。表頭全選只作用在本頁的一般主機。
 * state 的兩個 Set 跨頁保存；任何勾選變動後呼叫 onChange（重新預覽）。
 */
export function renderWorkOrderHostTable(container, hosts, { excludedHostIds, reopenHostIds }, onChange) {
    if (hosts.length === 0) {
        const empty = document.createElement('div');
        empty.className = 'lf-text-meta py-2';
        empty.textContent = '沒有受影響的主機';
        container.replaceChildren(empty);
        return;
    }
    const isClosedRow = host => Boolean(host.closedReason);
    const ordinary = hosts.filter(h => !isClosedRow(h));
    const selectedCount = ordinary.filter(h => !excludedHostIds.has(h.hostId)).length;

    const columns = [
        {
            key: 'select', title: '選取', className: 'lf-col-nowrap',
            renderHeader: () => {
                const all = document.createElement('input');
                all.type = 'checkbox';
                all.className = 'form-check-input mt-0';
                all.id = 'wo-hosts-all';
                all.setAttribute('aria-label', '全選或全不選本頁的一般主機');
                all.disabled = ordinary.length === 0;
                all.checked = ordinary.length > 0 && selectedCount === ordinary.length;
                all.indeterminate = selectedCount > 0 && selectedCount < ordinary.length;
                all.addEventListener('change', () => {
                    for (const h of ordinary) {
                        if (all.checked) excludedHostIds.delete(h.hostId);
                        else excludedHostIds.add(h.hostId);
                    }
                    onChange();
                });
                return all;
            },
            render: host => {
                const closed = isClosedRow(host);
                const check = document.createElement('input');
                check.type = 'checkbox';
                check.className = 'form-check-input mt-0';
                check.id = `wo-host-${host.hostId}`;
                check.setAttribute('aria-label', `選取 ${host.hostName}`);
                check.checked = closed ? reopenHostIds.has(host.hostId) : !excludedHostIds.has(host.hostId);
                check.addEventListener('change', () => {
                    if (closed) {
                        if (check.checked) reopenHostIds.add(host.hostId); else reopenHostIds.delete(host.hostId);
                    } else if (check.checked) {
                        excludedHostIds.delete(host.hostId);
                    } else {
                        excludedHostIds.add(host.hostId);
                    }
                    onChange();
                });
                return check;
            }
        },
        {
            key: 'hostName', title: '主機',
            render: host => {
                const label = document.createElement('label');
                label.setAttribute('for', `wo-host-${host.hostId}`);
                label.textContent = host.hostName;
                return label;
            }
        },
        {
            key: 'status', title: '狀態',
            render: host => {
                const notes = [workOrderHostStatusText(host)];
                if (host.noiseExcluded) notes.push('已知雜訊');
                if (host.manuallyExcluded) notes.push('已排除');
                const span = document.createElement('span');
                span.className = 'lf-text-meta';
                span.textContent = notes.join('・');
                return span;
            }
        }
    ];
    // 勾選後重新預覽會重畫整張表：焦點原本在表裡的勾選框上，畫完放回同一顆
    const focusedId = container.contains(document.activeElement) ? document.activeElement.id : '';
    renderTable(container, { columns, rows: hosts, caption: '受影響主機' });
    // 說明放在表格上方而不是狀態欄標頭：窄螢幕下欄標頭寬度只剩一兩個字，說明會被截斷看不到
    const hint = document.createElement('div');
    hint.className = 'lf-text-meta mb-1';
    hint.textContent = '已處理的主機要逐台勾選才會重新交辦';
    container.prepend(hint);
    if (focusedId) [...container.querySelectorAll('input')].find(input => input.id === focusedId)?.focus({ preventScroll: true });
}

/** 交辦預覽摘要（台數、排除說明、可見範圍提示、分配）；寫進 summaryWrap，供行為測試單獨載入 */
/**
 * 交辦彈窗的期限預填：預覽回來的 suggestedDueDate（依嚴重度，可清除）填進預計完成日。
 * 使用者動過期限欄（改日期或清掉，input／change 事件）之後記下「已編輯」，之後的預覽不再覆蓋；
 * 沒動過就跟著最新的建議走（建議消失時一併清掉預填，並藏起說明）。程式設值不會觸發事件，不會誤記為使用者編輯。
 */
function createSuggestedDuePrefill(dueInput, hintEl) {
    let userEdited = false;
    const markEdited = () => { userEdited = true; };
    dueInput.addEventListener('input', markEdited);
    dueInput.addEventListener('change', markEdited);
    return {
        apply(preview) {
            const suggested = preview?.suggestedDueDate ? String(preview.suggestedDueDate).slice(0, 10) : '';
            hintEl.classList.toggle('d-none', !suggested);
            if (userEdited) return;
            dueInput.value = suggested;
        }
    };
}

function renderWorkOrderPreviewSummary(summaryWrap, preview) {
    summaryWrap.replaceChildren();

    const primaryLine = document.createElement('div');
    primaryLine.className = 'lf-text-title mb-1';
    primaryLine.textContent = `將交辦 ${formatNumber(preview.affectedHosts ?? 0)} 台（${formatNumber(preview.affectedMembers ?? 0)} 個問題成員）`;
    summaryWrap.appendChild(primaryLine);

    const secondaryLine = document.createElement('div');
    secondaryLine.className = 'lf-text-meta mb-1';
    const daysLabel = preview.estimatedHostDaysLabel || '期間內';
    secondaryLine.textContent = `${daysLabel} 預估 ${formatNumber(preview.estimatedHostDays ?? 0)} 主機日`;
    summaryWrap.appendChild(secondaryLine);

    const exclusions = [];
    if (preview.noiseExcludedHosts > 0) {
        exclusions.push(`已知雜訊排除 ${formatNumber(preview.noiseExcludedHosts)} 台`);
    }
    if (preview.manuallyExcludedHosts > 0) {
        exclusions.push(`手動排除 ${formatNumber(preview.manuallyExcludedHosts)} 台`);
    }
    if (preview.closedSkippedHosts > 0) {
        exclusions.push(`已結案略過 ${formatNumber(preview.closedSkippedHosts)} 台`);
    }
    if (preview.dismissedSkippedHosts > 0) {
        exclusions.push(`先前判定不處理略過 ${formatNumber(preview.dismissedSkippedHosts)} 台`);
    }
    if (preview.pausedMembersExcluded > 0) {
        exclusions.push(`暫停接單略過 ${formatNumber(preview.pausedMembersExcluded)} 位成員`);
    }
    for (const ex of exclusions) {
        const exDiv = document.createElement('div');
        exDiv.className = 'lf-text-meta mb-1';
        exDiv.textContent = ex;
        summaryWrap.appendChild(exDiv);
    }

    if (preview.assigneeNoAccessTotal > 0) {
        const names = (preview.assigneeNoAccess || []).slice(0, 5).map(a => a.hostName).filter(Boolean);
        const note = statusNote('warning', `${formatNumber(preview.assigneeNoAccessTotal)} 台不在對方的檢視範圍（對方仍可經由交辦看到被交辦的問題）`);
        if (names.length > 0) note.title = `例如：${names.join('、')}`;
        summaryWrap.appendChild(note);
    }

    if (preview.allocation && preview.allocation.length > 0) {
        const allocWrap = document.createElement('div');
        allocWrap.className = 'mt-2 pt-2 border-top';
        for (const a of preview.allocation) {
            const row = document.createElement('div');
            const mergeNote = a.mergeIntoWorkOrderId != null
                ? `併入單號 #${a.mergeIntoWorkOrderId}`
                : '新建單';
            row.textContent = `${a.handlerName} ${formatNumber(a.hostCount)} 台（${mergeNote}）`;
            allocWrap.appendChild(row);
        }
        summaryWrap.appendChild(allocWrap);
    }
}

function renderWorkOrderForm(body, group, users, groups, modal, submitBtn) {
    body.replaceChildren();

    const filters = collectFilters();
    let assignMode = 'single';
    const excludedHostIds = new Set();
    const reopenHostIds = new Set();   // 已結案／不再打擾的主機，逐台勾了才重新交辦
    let currentPage = 1;
    const previewGuard = createSeqGuard();
    let isFetchingPreview = false;
    let pendingFetch = null;

    const form = document.createElement('form');
    form.id = 'wo-assign-form';

    // 1. 常駐說明（lf-hint）
    const hint = document.createElement('div');
    hint.className = 'lf-hint mb-3';
    hint.textContent = '交辦會建立交辦單：這個問題在選取主機上的交辦都掛在同一張單，處理人回覆一次就套用到整張單。之後同一問題的新風險日會自動掛進單裡，直到結案。';
    form.appendChild(hint);

    // 2. 交辦給：單一使用者／使用者群組（平均分攤）
    const modeWrap = document.createElement('div');
    modeWrap.className = 'mb-3';
    const modeLabel = document.createElement('div');
    modeLabel.className = 'form-label lf-text-label';
    modeLabel.textContent = '交辦給';
    const modeGroup = document.createElement('div');
    modeGroup.className = 'btn-group btn-group-sm mb-2';
    const modeUserBtn = button('單一使用者', { variant: 'outline-secondary', onClick: () => setMode('single') });
    const modeGroupBtn = button('使用者群組（平均分攤）', { variant: 'outline-secondary', onClick: () => setMode('group') });
    modeUserBtn.classList.add('active');
    modeUserBtn.setAttribute('aria-pressed', 'true');
    modeGroupBtn.setAttribute('aria-pressed', 'false');
    modeGroup.append(modeUserBtn, modeGroupBtn);
    modeWrap.append(modeLabel, modeGroup);
    form.appendChild(modeWrap);

    // 單一使用者：searchableUserSelect
    const defaultUser = users.find(u => u.active);
    // 停用帳號後端一定拒絕，不擺必定失敗的選項
    const { element: handlerSelectWrap, select: handlerSelect } = searchableUserSelect(users.filter(u => u.active), {
        selectedId: defaultUser ? defaultUser.userId : null,
        onChange: () => {
            currentPage = 1;
            requestPreview(1);
        }
    });
    handlerSelectWrap.classList.add('mb-3');
    // 兩種對象的欄位換在同一格
    const targetWrap = document.createElement('div');
    targetWrap.className = 'lf-swap';
    targetWrap.appendChild(handlerSelectWrap);
    form.appendChild(targetWrap);

    // 使用者群組：群組下拉＋分攤方式
    const groupWrap = document.createElement('div');
    groupWrap.className = 'mb-3 d-none';

    const groupSelect = document.createElement('select');
    groupSelect.setAttribute('aria-label', '使用者群組');
    groupSelect.className = 'form-select form-select-sm mb-2';
    for (const g of groups.filter(x => x.active)) {
        const option = document.createElement('option');
        option.value = String(g.groupId);
        option.textContent = `${g.groupName}（${g.role}）`;
        groupSelect.appendChild(option);
    }
    groupSelect.addEventListener('change', () => {
        currentPage = 1;
        requestPreview(1);
    });

    const splitWrap = document.createElement('div');
    splitWrap.className = 'd-flex align-items-center gap-2 flex-wrap';
    const splitLabel = document.createElement('span');
    splitLabel.className = 'lf-text-label';
    splitLabel.textContent = '分攤方式';
    const splitSelect = document.createElement('select');
    splitSelect.setAttribute('aria-label', '分攤方式');
    splitSelect.className = 'form-select form-select-sm w-auto';
    for (const option of [
        { value: 'byLoad', label: '依現有負載（手上交辦少的人多分）' },
        { value: 'roundRobin', label: '平均輪流（每人台數盡量相同）' }
    ]) {
        const el = document.createElement('option');
        el.value = option.value;
        el.textContent = option.label;
        splitSelect.appendChild(el);
    }
    splitSelect.addEventListener('change', () => {
        currentPage = 1;
        requestPreview(1);
    });
    splitWrap.append(splitLabel, splitSelect);
    groupWrap.append(groupSelect, splitWrap);
    targetWrap.appendChild(groupWrap);

    function setMode(next) {
        if (assignMode === next) return;
        assignMode = next;
        modeUserBtn.classList.toggle('active', assignMode === 'single');
        modeGroupBtn.classList.toggle('active', assignMode === 'group');
        modeUserBtn.setAttribute('aria-pressed', String(assignMode === 'single'));
        modeGroupBtn.setAttribute('aria-pressed', String(assignMode === 'group'));
        swap(targetWrap, () => {
            reveal(handlerSelectWrap, assignMode === 'single');
            reveal(groupWrap, assignMode === 'group');
        });
        currentPage = 1;
        requestPreview(1);
    }

    // 範圍：由頁面篩選推導（有選主機→Hosts；否則有選主機群組→Groups；都沒有→All），不另設選單
    const scopeKind = workOrderScopeKind(filters);
    const scopeWrap = document.createElement('div');
    scopeWrap.className = 'mb-3';
    const scopeLine = document.createElement('div');
    scopeLine.className = 'lf-text-meta mb-1';
    scopeLine.textContent = `範圍：${workOrderScopeText(scopeKind, filters)}`;
    scopeWrap.appendChild(scopeLine);

    const autoAttachLabel = document.createElement('label');
    autoAttachLabel.className = 'form-check-label d-flex align-items-center gap-1';
    const autoAttachCheck = document.createElement('input');
    autoAttachCheck.type = 'checkbox';
    autoAttachCheck.className = 'form-check-input mt-0';
    autoAttachCheck.checked = true;
    autoAttachLabel.append(autoAttachCheck, document.createTextNode('續掛新主機'));
    const autoAttachHelp = document.createElement('div');
    autoAttachHelp.className = 'form-text';
    if (scopeKind !== 'Hosts') {
        scopeWrap.append(autoAttachLabel, autoAttachHelp);
    }
    form.appendChild(scopeWrap);

    // 手動排除任一台主機時停用續掛並取消勾選；排除全部取消後恢復可用並回到預設勾選
    let autoAttachWanted = true;   // 使用者自己的選擇（預設勾）；因排除而停用期間不改它
    autoAttachCheck.addEventListener('change', () => { autoAttachWanted = autoAttachCheck.checked; });

    function updateAutoAttachState() {
        const hasExcluded = excludedHostIds.size > 0 || reopenHostIds.size > 0;
        if (hasExcluded) {
            autoAttachCheck.checked = false;
            autoAttachHelp.textContent = '已手動排除主機時不提供續掛（被排除的主機之後再出現會被自動加回）。';
        } else {
            autoAttachCheck.checked = autoAttachWanted;
            autoAttachHelp.textContent = '之後這個範圍內新出現此問題、還沒有人處理的主機，夜間自動加入這張單。';
        }
        autoAttachCheck.disabled = hasExcluded;
    }
    updateAutoAttachState();

    // 3. 說明（note，選填，textarea）與期限（dueDate，選填，input type="date"）
    const noteLabel = document.createElement('label');
    noteLabel.className = 'form-label lf-text-label';
    noteLabel.textContent = '說明（選填）';
    const noteInput = document.createElement('textarea');
    noteInput.setAttribute('aria-label', '說明');
    noteInput.className = 'form-control form-control-sm mb-3';
    noteInput.rows = 2;
    form.append(noteLabel, noteInput);

    const dueLabel = document.createElement('label');
    dueLabel.className = 'form-label lf-text-label';
    dueLabel.textContent = '預計完成日（選填）';
    const dueInput = document.createElement('input');
    dueInput.type = 'date';
    dueInput.setAttribute('aria-label', '預計完成日');
    dueInput.className = 'form-control form-control-sm';
    // 預計完成日不可早於今天：change／blur 即時檢查，送出前再檢查一次（後端另有同一條防線）
    const dueError = document.createElement('div');
    dueError.className = 'invalid-feedback d-block mb-3';
    dueError.setAttribute('aria-live', 'polite');
    const dueCheck = bindPastDateCheck(dueInput, dueError, { message: '預計完成日不可早於今天' });
    const dueHint = document.createElement('div');
    dueHint.className = 'lf-text-meta mt-1 d-none';
    dueHint.textContent = '依嚴重度預設，可清除';
    const duePrefill = createSuggestedDuePrefill(dueInput, dueHint);
    form.append(dueLabel, dueInput, dueHint, dueError);

    // 4. 衝突處理
    const conflictWrap = document.createElement('div');
    conflictWrap.className = 'mb-3';

    const conflictList = document.createElement('div');
    conflictList.className = 'lf-text-meta mb-1 d-none';

    const reassignCheckLabel = document.createElement('label');
    reassignCheckLabel.className = 'form-check-label d-flex align-items-center gap-1';
    const reassignCheck = document.createElement('input');
    reassignCheck.type = 'checkbox';
    reassignCheck.className = 'form-check-input mt-0';
    reassignCheck.addEventListener('change', () => {
        currentPage = 1;
        requestPreview(1);
    });
    reassignCheckLabel.append(reassignCheck, document.createTextNode('把已由他人處理中的主機一併改派給新處理人'));
    conflictWrap.append(conflictList, reassignCheckLabel);
    form.appendChild(conflictWrap);

    // 5. 預覽摘要（每次預覽回來就重畫）
    const summaryWrap = document.createElement('div');
    summaryWrap.className = 'mb-3 lf-wo-summary';
    form.appendChild(summaryWrap);

    // 6. 主機清單（可展開／收合，預設收合，標題「檢視受影響主機（{totalHosts} 台）」）
    const hostDetails = document.createElement('details');
    hostDetails.className = 'mb-3';
    const hostSummary = document.createElement('summary');
    hostSummary.className = 'form-label lf-text-label lf-pointer';
    hostSummary.textContent = '檢視受影響主機（0 台）';
    hostDetails.appendChild(hostSummary);

    const hostDetailsBody = document.createElement('div');
    hostDetailsBody.className = 'mt-2';

    const hostList = document.createElement('div');
    hostList.className = 'lf-bulk-assign-hosts mb-2';

    const hostPager = document.createElement('div');
    hostDetailsBody.append(hostList, hostPager);
    hostDetails.appendChild(hostDetailsBody);
    form.appendChild(hostDetails);

    // 7. 立即通知（預設不勾：通知照交辦摘要時刻寄出）
    const notifyNowLabel = document.createElement('label');
    notifyNowLabel.className = 'form-check-label d-flex align-items-center gap-1 mb-3';
    const notifyNowCheck = document.createElement('input');
    notifyNowCheck.type = 'checkbox';
    notifyNowCheck.className = 'form-check-input mt-0';
    notifyNowLabel.append(notifyNowCheck, document.createTextNode('立即通知處理人（不等摘要時刻）'));
    form.appendChild(notifyNowLabel);

    body.appendChild(form);
    submitBtn.disabled = false;

    // ── 預覽與送出共用的組請求函式 ───────────────────────────────────────
    function buildWorkOrderPayload(page = 1) {
        return {
            source: group.source,
            eventId: group.eventId != null ? Number(group.eventId) : null,
            from: filters.from || null,
            to: filters.to || null,
            hostIds: filters.hostIds.length > 0 ? filters.hostIds.map(Number) : null,
            groupIds: filters.groupIds.length > 0 ? filters.groupIds.map(Number) : null,
            excludeHostIds: [...excludedHostIds],
            reopenHostIds: [...reopenHostIds],
            assignMode,
            handlerId: assignMode === 'single' ? (Number(handlerSelect.value) || null) : null,
            groupId: assignMode === 'group' ? (Number(groupSelect.value) || null) : null,
            splitMode: assignMode === 'group' ? splitSelect.value : null,
            reassignConflicts: Boolean(reassignCheck.checked),
            scopeKind,
            autoAttach: scopeKind !== 'Hosts' && autoAttachCheck.checked && excludedHostIds.size === 0 && reopenHostIds.size === 0,
            note: noteInput.value.trim() || null,
            dueDate: dueInput.value || null,
            notifyNow: Boolean(notifyNowCheck.checked),
            page
        };
    }

    // ── 預覽時機與排程 ───────────────────────────────────────────────────
    async function requestPreview(page = currentPage) {
        if (isFetchingPreview) {
            pendingFetch = page;
            return;
        }
        isFetchingPreview = true;
        try {
            do {
                const fetchPage = pendingFetch !== null ? pendingFetch : page;
                pendingFetch = null;
                const currentRequestId = previewGuard.next();
                const payload = buildWorkOrderPayload(fetchPage);
                if (payload.assignMode === 'single' && !payload.handlerId) break;
                if (payload.assignMode === 'group' && !payload.groupId) break;

                try {
                    const preview = await api.post('/api/work-orders/preview', payload, { silent: true });
                    if (previewGuard.isCurrent(currentRequestId)) {
                        duePrefill.apply(preview);
                        renderPreview(preview);
                    }
                } catch (error) {
                    if (previewGuard.isCurrent(currentRequestId)) {
                        summaryWrap.replaceChildren();
                        summaryWrap.appendChild(statusNote('error', error?.message || '預覽失敗'));
                    }
                }
            } while (pendingFetch !== null);
        } finally {
            isFetchingPreview = false;
        }
    }

    function renderPreview(preview) {
        // 衝突處理清單
        conflictList.replaceChildren();
        if (preview.conflicts && preview.conflicts.length > 0) {
            for (const c of preview.conflicts) {
                const item = document.createElement('div');
                item.textContent = `${c.handlerName}：${formatNumber(c.hostCount)} 台`;
                conflictList.appendChild(item);
            }
            conflictList.classList.remove('d-none');
        } else {
            conflictList.classList.add('d-none');
        }

        // 預覽摘要
        renderWorkOrderPreviewSummary(summaryWrap, preview);

        // 主機清單
        hostSummary.textContent = `檢視受影響主機（${formatNumber(preview.totalHosts ?? 0)} 台）`;
        renderWorkOrderHostTable(hostList, preview.hosts ?? [], { excludedHostIds, reopenHostIds }, () => {
            updateAutoAttachState();
            requestPreview(currentPage);
        });

        const pageSize = preview.pageSize || 100;
        const totalPages = Math.ceil((preview.totalHosts || 0) / pageSize);
        renderPagination(hostPager, {
            page: preview.page || currentPage,
            totalPages,
            onPage: page => {
                currentPage = page;
                requestPreview(page);
            }
        });
    }

    // ── 送出建立交辦單 ───────────────────────────────────────────────────
    form.addEventListener('submit', async event => {
        event.preventDefault();

        if (assignMode === 'single' && !handlerSelect.value) {
            toast('請選擇處理人', 'warning');
            return;
        }
        if (assignMode === 'group' && !groupSelect.value) {
            toast('請選擇使用者群組', 'warning');
            return;
        }

        if (!dueCheck.validate()) {
            dueInput.focus();
            return;
        }

        const payload = buildWorkOrderPayload(1);
        const restore = withBusy(submitBtn, '建立中', modal.element);
        const sameOpening = holdOpening(modal.element);

        try {
            const result = await api.post('/api/work-orders', payload, { silent: true });

            const orders = result.orders || [];
            const createdCount = orders.filter(o => o.createdOrder).length;
            const mergedCount = orders.filter(o => !o.createdOrder).length;
            const totalCases = orders.reduce((sum, o) => sum + (o.newCases || 0) + (o.linkedExisting || 0) + (o.reassigned || 0), 0);

            const noEmailNote = result.handlerHasNoEmail ? '（處理人未設定 email，不會收到通知）' : '';
            // 單號連結：1 張直接「查看單號 #N」；多張列前 3 張，其餘以「等 N 張」連到第一張
            const orderIds = [...new Set(orders.map(o => o.workOrderId))];
            const orderHref = id => appUrl('/work-orders/' + id);
            let orderLinks = [];
            if (orderIds.length === 1) {
                orderLinks = [{ href: orderHref(orderIds[0]), text: `查看單號 #${orderIds[0]}` }];
            } else if (orderIds.length > 1) {
                orderLinks = orderIds.slice(0, 3).map(id => ({ href: orderHref(id), text: `#${id}` }));
                if (orderIds.length > 3) orderLinks.push({ href: orderHref(orderIds[0]), text: `等 ${orderIds.length} 張` });
            }
            // 全部成員都因問題簽章過長被略過、沒有任何單成立時，只顯示下面的警告（不先報「已建立 0 張」的成功）
            const nothingCreated = orders.length === 0 && (result.overlongSkipped?.length ?? 0) > 0;
            if (!nothingCreated) {
                toast(`已建立 ${createdCount} 張、併入 ${mergedCount} 張，共 ${totalCases} 件${noEmailNote}`, 'success', 8000, { link: orderLinks });
            }

            if (result.daySyncPendingCases > 0) {
                toast('逐日同步在背景進行，儀表板數字會在數分鐘內更新', 'info');
            }

            if (result.skipped && result.skipped.length > 0) {
                toast(`${result.skipped.length} 台略過（已由他人處理中）`, 'warning');
            }

            if (result.overlongSkipped && result.overlongSkipped.length > 0) {
                // 訊息由後端組好（主機、長度、上限）；最多列 3 筆，其餘以件數帶過
                const shown = result.overlongSkipped.slice(0, 3).map(o => o.message);
                const rest = result.overlongSkipped.length - shown.length;
                toast(shown.join('') + (rest > 0 ? `另有 ${rest} 件同樣未建立。` : ''), 'warning');
            }

            if (result.assigneeCannotHandle && result.assigneeCannotHandle.length > 0) {
                for (const a of result.assigneeCannotHandle) {
                    toast(`${a.handlerName} 沒有處理權限（${a.hostCount} 台）`, 'warning');
                }
            }

            const closedSkipped = (result.closedSkippedHosts ?? 0) + (result.dismissedSkippedHosts ?? 0);
            if (closedSkipped > 0) {
                const parts = [];
                if (result.closedSkippedHosts > 0) parts.push(`已結案 ${formatNumber(result.closedSkippedHosts)} 台`);
                if (result.dismissedSkippedHosts > 0) parts.push(`先前判定不處理 ${formatNumber(result.dismissedSkippedHosts)} 台`);
                toast(`${parts.join('、')}未重新交辦（需要時請在預覽清單逐台勾選）`, 'info');
            }

            if (result.assigneeNoAccessTotal > 0) {
                toast(`${result.assigneeNoAccessTotal} 台不在對方的檢視範圍（對方仍可經由交辦看到被交辦的問題）`, 'warning');
            }

            if (sameOpening()) modal.close();
            search();
        } catch (error) {
            reportSaveFailure(error, sameOpening, `『${group.issueLabel}』的交辦單`);
        } finally {
            sameOpening.done();
            restore();
        }
    });

    // 初次載入預覽
    requestPreview(1);
}

// ── 共用元件 ─────────────────────────────────────────────────────────────────

function correlationCell(count) {
    if (!count) return '';
    const span = document.createElement('span');
    span.className = 'lf-text-alert';
    span.textContent = String(count);
    span.title = '有攻擊鏈／故障鏈的關聯訊號';
    return span;
}

const categoryOrderMap = new Map(CATEGORY_ORDER.map((c, i) => [c, i]));

function categoryBadges(categories) {
    // 依 CATEGORY_ORDER 的固定順序呈現，使各列類別順序一致；命中篩選者仍用主色
    const active = new Set(activeChips('filter-category-chips', 'category'));
    const wrap = document.createElement('span');
    const sorted = [...(categories ?? [])].sort((a, b) =>
        (categoryOrderMap.get(a) ?? 999) - (categoryOrderMap.get(b) ?? 999) || compareText(a, b)
    );
    for (const category of sorted) {
        const badge = document.createElement('span');
        badge.className = active.has(category)
            ? 'lf-badge lf-badge--primary me-1'
            : 'lf-badge lf-badge--light border me-1';
        badge.textContent = categoryName(category);
        wrap.appendChild(badge);
    }
    return wrap;
}

// ── 事件 ─────────────────────────────────────────────────────────────────────

form.addEventListener('submit', event => {
    event.preventDefault();
    currentPage = 1;
    search();
});

document.getElementById('btn-reset').addEventListener('click', () => {
    location.href = location.pathname;
});

// chip：即點即篩（免按套用）
for (const container of ['filter-risk-chips', 'filter-category-chips', 'filter-status-chips']) {
    document.getElementById(container).addEventListener('click', event => {
        const btn = event.target.closest('button[data-risk], button[data-category], button[data-status]');
        if (!btn || btn.disabled) return;
        btn.classList.toggle('active');
        currentPage = 1;
        search();
    });
}

// 未指派 chip（§10，僅依問題視角）：即點即篩
document.getElementById('filter-unassigned-chip').addEventListener('click', event => {
    event.currentTarget.classList.toggle('active');
    currentPage = 1;
    search();
});

// 視角切換：換 endpoint 重查，篩選條件不變
document.getElementById('view-toggle').addEventListener('click', event => {
    const btn = event.target.closest('[data-view]');
    if (!btn || btn.dataset.view === currentView) return;
    currentView = btn.dataset.view;
    lastResult = null;   // 舊視角的列不能用新視角的欄名複製
    setActiveView(currentView);
    updateAiSummaryButton();
    currentPage = 1;
    sort = { key: '', dir: 'desc' };   // 排序欄位命名空間隨視角而異，換視角不沿用
    search();
});

document.getElementById('issue-sort').addEventListener('change', event => applyIssueSort(event.target.value));

bindRangeChips({
    fromInput: document.getElementById('filter-from'),
    toInput: document.getElementById('filter-to'),
    onApply: () => { currentPage = 1; search(); }
});

/** 複製為 CSV：前端序列化當前頁，零後端成本（§8.6-7）。欄位隨視角而異 */
document.getElementById('btn-copy-csv').addEventListener('click', async () => {
    if (!lastResult || lastResult.items.length === 0) {
        toast('目前沒有可複製的資料', 'warning');
        return;
    }

    const lines = [csvHeader().join(',')];
    for (const item of lastResult.items) lines.push(csvRow(item).join(','));

    const copied = await copyText(lines.join('\r\n'));
    if (copied.ok) toast(`已複製 ${lastResult.items.length} 筆資料`, 'success');
    else toast(`複製失敗：${copied.reason}`, 'danger');
});

function csvHeader() {
    if (currentView === 'host') return ['主機', '高風險', '中風險', '低風險', '關聯訊號', '類型', '最新日期', '最新狀況', '最新 AI 狀態'];
    if (currentView === 'date') return ['日期', '主機數', '高風險', '中風險', '低風險', '關聯訊號', '類型'];
    // 依問題視角（§10.3）：「涵蓋範圍」與「出現密度」在畫面上是合併字串（好讀），
    // 匯出時**拆成獨立欄位**——CSV 是給人貼進試算表再排序／樞紐的，
    // `2026-05-06 ~ 2026-07-28` 與 `3/98` 這種合併字串在 Excel 裡是死的。
    // 「風險日數」（回饋十三輪 A5）已移除：畫面欄位（renderIssueView）本來就沒有這一欄，
    // CSV 與畫面欄位不一致會讓人以為匯出漏東西——出現天數／期間天數已能回答同樣的問題。
    if (currentView === 'issue') {
        return ['來源', 'Event ID', '分類', '嚴重度', '重大', '主機數',
            '本期首見', '最近出現', '距今天數', '出現天數', '期間天數',
            '首見（機房）', '基準台數／日', '偏離倍數',
            '總次數', '處理概況', '處理人'];
    }
    return ['日期', '主機', '風險', '狀況', '類型', '處理狀態', '處理人', 'AI 狀態'];
}

function csvRow(item) {
    const cats = c => quote((c ?? []).map(x => categoryName(x)).join(';'));
    if (currentView === 'host') {
        return [quote(item.hostName), item.highRiskDays, item.mediumRiskDays, item.lowRiskDays,
            item.correlationDays, cats(item.categories), item.latestDate, quote(aiPlainText(item.latestHeadline)),
            // 前面幾欄是整段期間的合計，這一欄只講最新那一天
            quote(aiStateOf({ aiState: item.aiState, aiDegradedAttempts: item.latestAiDegradedAttempts })?.short ?? '未知')];
    }
    if (currentView === 'date') {
        return [item.date, item.hostCount, item.highRiskHosts, item.mediumRiskHosts, item.lowRiskHosts,
            item.correlationHosts, cats(item.categories)];
    }
    if (currentView === 'issue') {
        return [quote(item.source), item.eventId, categoryName(item.category),
            severityName(item.maxSeverity), item.elevatesDayRisk ? '是' : '',
            item.hostCount,
            item.firstSeen, item.lastSeen, item.daysSinceLastSeen,
            item.activeDays, item.periodDays,
            item.fleetFirstSeen || item.firstSeen,
            item.baselineMedianHostCount ?? '', item.baselineDeviationMultiplier ?? '',
            item.totalCount,
            quote(item.handlingSummary), quote((item.handlers ?? []).map(h => h.displayName).join('、'))];
    }
    const handler = item.handlerName
        ? formatUserName(item.handlerName, item.handlerAccount) + (item.handlerFromCase ? '（交辦）' : '')
        : '';
    return [item.date, quote(item.hostName), item.riskLevel, quote(aiPlainText(item.headline)),
        cats(item.categories), quote(item.handlingStatusText), quote(handler), quote(aiStateOf(item)?.short ?? '未知')];
}

function quote(value) {
    const text = String(value ?? '');
    return /[",\r\n]/.test(text) ? `"${text.replace(/"/g, '""')}"` : text;
}

// 期間篩選的預設終點錨在昨天（回饋十九輪批次C），不是真實今天——見 analysisAnchorLocal 的說明
function today() {
    return analysisAnchorLocal();
}

function defaultFrom() {
    const date = new Date();
    date.setDate(date.getDate() - 7);   // 錨點已右移一天，往前 7 天湊回原本 7 天的預設窗
    return toLocalDateString(date);
}

guardLoad(listContainer, init);
