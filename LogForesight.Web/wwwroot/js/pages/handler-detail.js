/**
 * 處理人員工作頁 `/handlers/{userId}`：處理人的工作單位是**交辦單**（一張單＝一個問題 ×
 * 一批主機），主區塊只有交辦單清單，列上就能「回覆」；「依主機」與「被指派的風險日」
 * 收進下方進階檢視，第一次展開才載入（workload API 只在那時呼叫）。
 *
 * 授權：本人，或具 Assign／ViewAll 者可查看；資料以**檢視者**的可見範圍過濾（後端 WorkOrderQueryService／
 * HandlingService.GetHandlerWorkload），與全站查詢頁同一套模型，不新增能力。
 * 回覆與改期限只有「該單處理人本人且具 Handle」能做（後端 403 把關），前端據此顯示或隱藏——
 * 見 canReply，回覆按鈕、勾選框與期限連結都吃這個旗標。
 *
 * 回覆後就地更新（DESIGN-SYSTEM §6b）：只重打摘要與目前這一頁（refreshAfterReply），
 * 保留勾選、展開與捲動位置；勾選跨頁累積，改變篩選條件才清除。
 */

import { api, getCurrentUser, hasCapability, canViewHandlerPage } from '../core/api.js';
import { appUrl, recordDetailUrl, recordsUrl, urlParamChoice } from '../core/paths.js';
import { safeStorage } from '../core/storage.js';
import { scrollToElement } from '../core/motion.js';
import {
    renderLoading,
    renderTable,
    renderEmpty,
    renderPagination,
    guardLoad,
    renderPageHeader,
    loadPageSize,
    savePageSize,
    toast,
    button,
    linkButton,
    createPageSelection
} from '../core/ui.js';
import { metaLine, roleText, disclosure } from '../core/elements.js';
import { formatDate, formatDateTime, formatNumber, formatUserName, riskBadge, statusBadge, toLocalDateString, statusText, dueCell, ORIGIN_LABELS, hostCountText, scopeCountText, severityName, workOrderSeverityCell, workOrderFlagBadges } from '../core/format.js';
import { openWorkOrderReplyModal, toastReplyResult, toastReplyManyResult, workOrdersDraftKey, describeReplyRejection, orderMembersUrl, remainingActiveScope, replyScope, distinctHosts, caseIdsDraftKey } from './issue-status-reply.js';
import { createListUpdateNotice } from '../core/list-update-notice.js';
import { statusBadgeMeta, replyableCount, MAX_DUE_DATE_DAYS } from '../core/handling-statuses.js';
import { createSeqGuard, exclusive } from '../core/async-guards.js';

const root = document.getElementById('handler-detail');
const userId = Number(root.dataset.userId);

const kpiEl = document.getElementById('handler-kpi');
const caliberEl = document.getElementById('handler-caliber-note');
const casesEl = document.getElementById('handler-cases');
const daysEl = document.getElementById('handler-days');
const ordersEl = document.getElementById('handler-wo-list');
const ordersPagerEl = document.getElementById('handler-wo-pager');
const ordersNoteEl = document.getElementById('handler-wo-note');
const statusSelect = document.getElementById('handler-wo-status');
const sortSelect = document.getElementById('handler-wo-sort');
const pausedCheckbox = document.getElementById('handler-wo-paused');
const replyOrdersBtn = document.getElementById('handler-wo-reply');
const selectedCountEl = document.getElementById('handler-wo-selected');
const hostSearchInput = document.getElementById('handler-host-search');
const advancedEl = document.getElementById('handler-advanced');
const advancedBodyEl = document.getElementById('handler-advanced-body');
const flagBannerEl = document.getElementById('handler-wo-flag');

const ADVANCED_OPEN_KEY = 'lf-handler-advanced-open';

// 剛回覆而結案的列先淡化多久再重繪（讓人看得到「這張結案了」，不是突然消失）
const DONE_ROW_DELAY_MS = 1200;

/**
 * 網址 ?status= 指定的清單狀態（通知信、提醒連結帶進來）：值要是狀態下拉有的選項才採用；
 * 沒帶或不認得回 null，沿用頁面預設（待我處理）與使用者已選的值——網址優先於預設，不覆蓋使用者的選擇。
 */
function urlOrderStatus(search, validValues) {
    const value = new URLSearchParams(search).get('status');
    return value && validValues.includes(value) ? value : null;
}

/**
 * 標記篩選（摘要信連結 `?flag=returned`、「今天需要你處理」各標籤與存量行的「復發」）：值與後端 `flag` 參數一致，
 * 橫幅文字也只在這一張表。未知的值不出橫幅，但仍原樣送給後端，驗證錯誤照後端訊息顯示。
 */
const ORDER_FLAGS = {
    returned: '被退回的單',
    newToday: '今天新增的單',
    recurrence: '復發的單',
    observationExpired: '觀察到期的單',
    dueSoon: '3 天內到期的單'
};

/** 網址 ?flag=：有值就回原字串（含未知值），沒帶回 null */
function urlOrderFlag(search) {
    return new URLSearchParams(search).get('flag') || null;
}

const MEMBER_STATUS_OPTIONS = [
    { value: 'active', label: '進行中' },
    { value: 'escalated', label: '上報中' },
    { value: 'overdue', label: '逾期' },
    { value: 'closed', label: '已結案' },
    { value: 'all', label: '全部' }
];

const MEMBER_PAGE_SIZE = 50;

let includeResolvedDays = false;
let advancedHostName = '';          // 進階檢視的主機名搜尋（完全相符）；空字串＝不篩選
let casesPage = 1;                // 進階檢視兩張表各自的伺服器分頁頁碼，互不影響
let daysPage = 1;
let currentUser = null;
let isSelf = false;                // 檢視自己的頁
let canReply = false;              // 本人檢視自己的頁且具 Handle
let summary = null;                // work-orders/summary
let activeFlag = urlOrderFlag(location.search);   // 標記篩選（網址帶入或點「今天需要你處理」的標籤）
let orderPage = 1;
let orderTotalPages = 1;
let currentRows = [];              // 目前這一頁的單（清單排序），「下一張」依此找
const selectedOrderIds = new Set();
const orderRowsById = new Map();   // 目前這一頁的單
const selectedOrderMeta = new Map(); // 勾選中的單在勾選當下的問題名稱與復發台數（換頁後仍拿得到）
const handledOrderIds = new Set(); // 這次在頁上回覆過的單：「下一張」跳過
let lastRefresh = Promise.resolve();
let advancedLoaded = false;
let advancedAllowed = false;       // 確認有權檢視這個人的頁之後才開放進階檢視（workload 對無權者 403）
let advancedPending = false;       // 權限確認前進階檢視就被展開：確認後補載入
let listNotice = null;             // 「清單有更新」提示（本人且可回覆才建立）

async function load() {
    renderLoading(kpiEl, 1);
    renderLoading(ordersEl, 5);

    const user = currentUser ?? await getCurrentUser();
    currentUser = user;
    isSelf = user?.userId === userId;
    canReply = isSelf && hasCapability(user, 'Handle');
    // 頁面標題（自己的頁「我的交辦」、看別人的頁「處理人員工作頁」）由伺服器端 PagesController 決定，這裡不改

    // 自己的頁、卻沒有處理能力（Manager、Dev 等）：說明原因，不要讓人以為是「沒有被指派的工作」
    if (isSelf && !hasCapability(user, 'Handle')) {
        kpiEl.replaceChildren();
        advancedEl.classList.add('d-none');
        renderNoHandleCapability(ordersEl);
        return;
    }

    // 只有 Handle 的人看別人的處理人頁，後端 API 會 403；先擋下來給說明，不讓頁面停在載入中
    if (!canViewHandlerPage(user, userId)) {
        // 空狀態只畫一次（放在主區塊）；KPI 區清空、進階檢視整塊隱藏，避免對別人呼叫 workload
        kpiEl.replaceChildren();
        advancedEl.classList.add('d-none');
        renderSelfOnly(ordersEl, user);
        return;
    }

    advancedAllowed = true;
    // 側欄徽章的輪詢發現我的進行中台數或單數與載入時不同，就在頁面頂端提示重新載入（不另開輪詢）
    if (canReply && !listNotice) {
        listNotice = createListUpdateNotice({ anchor: kpiEl, onReload: () => { lastRefresh = scheduleRefresh(null, false); } });
    }
    if (advancedPending) {
        advancedPending = false;
        guardLoad([casesEl, daysEl], loadAdvanced);
    }

    summary = await api.get(`/api/handlers/${userId}/work-orders/summary`);
    renderHeader(summary);
    renderKpi(summary);

    if (!await loadOrdersGuarded()) return;

    const orderParam = new URLSearchParams(location.search).get('order');
    const targetOrderId = orderParam ? parseInt(orderParam, 10) : null;
    if (targetOrderId && !isNaN(targetOrderId)) {
        await locateOrder(targetOrderId);
    }
}

/** 自己的角色沒有處理能力：交辦單只會派給有處理能力的人，這頁因此不會有內容 */
function renderNoHandleCapability(container) {
    hideListControls();
    renderEmpty(container, {
        title: '你的角色沒有處理能力',
        hint: '交辦單只會派給有處理能力的人，所以這裡不會有內容。需要處理交辦時，請管理者調整你的群組角色。',
        icon: 'slash-circle'
    });
}

/** 沒有清單可看時，篩選列與數字口徑說明也沒有作用，一起收起來 */
function hideListControls() {
    for (const id of ['handler-wo-filters', 'handler-caliber-note']) document.getElementById(id)?.classList.add('d-none');
}

/** 無權檢視他人處理人頁：說明原因並帶回自己的交辦 */
function renderSelfOnly(container, user) {
    hideListControls();
    renderEmpty(container, {
        title: '只能檢視自己的交辦',
        hint: '其他處理人的交辦單只有管理者看得到。',
        icon: 'slash-circle'
    });
    if (user?.userId) {
        const link = linkButton('前往我的交辦', appUrl('/handlers/' + user.userId), { variant: 'outline-secondary' });
        link.classList.add('mt-2');
        container.firstElementChild.appendChild(link);
    }
}

/**
 * 網址 ?order= 定位：通知信、風險日詳情的提示都帶著單號進來。
 * 本頁有就捲過去、標亮、展開成員；沒有就先確認這張單仍是我的進行中單，再改看「全部」重找。
 */
async function locateOrder(targetOrderId) {
    if (highlightOrderRow(targetOrderId)) {
        clearOrderParam();
        return;
    }

    let detail = null;
    try {
        detail = await api.get(`/api/work-orders/${targetOrderId}`, { silent: true });
    } catch {
        // 不存在或無權檢視：視同不在清單中
    }
    if (detail && detail.viewerCanReply) {
        statusSelect.value = 'all';
        orderPage = 1;
        if (!await loadOrdersGuarded()) return;
        if (!highlightOrderRow(targetOrderId)) {
            location.href = appUrl(`/work-orders/${targetOrderId}`);
            return;
        }
    } else {
        toast(`交辦單 #${targetOrderId} 已不在你的清單中`, 'info');
    }
    clearOrderParam();
}

/** 列在本頁：捲到、標亮、展開成員面板；不在本頁回 false */
function highlightOrderRow(workOrderId) {
    const tr = orderRowEl(workOrderId);
    if (!tr) return false;
    scrollToElement(tr, { block: 'center' });
    tr.classList.add('lf-row--highlight');
    expandOrderRow(workOrderId);
    return true;
}

function clearOrderParam() {
    const url = new URL(location.href);
    if (url.searchParams.has('order')) {
        url.searchParams.delete('order');
        history.replaceState(null, '', url.pathname + url.search + url.hash);
    }
}

function renderHeader(data) {
    // 頁首（renderPageHeader）：處理人名稱為主體；停用帳號的後果說明併入副標
    const name = document.createElement('strong');
    const displayName = formatUserName(data.displayName, data.account);
    name.textContent = data.active ? displayName : `${displayName}（已停用）`;
    const subtitle = data.active ? [name] : [name, ' 此帳號已停用；交辦紀錄是歷史事實，不因停用消失。'];
    // 暫停接單：本人與管理者都要看得到，否則處理人不知道自己為什麼沒有新的自動派工
    if (data.handlerPaused === true) {
        subtitle.push(' ', statusBadge('目前暫停接單', 'warning', { title: '目前暫停接單：不會收到新的自動派工；既有交辦單不受影響。' }), ' 不會收到新的自動派工。');
    }
    renderPageHeader(document.getElementById('page-header'), { subtitle });
}

/** 頂端一句：今天要處理幾件、其中幾件逾期（件數與側欄徽章相同）。欄位缺漏（舊回應）一律當 0 */
function todoSentence(data) {
    const line = document.createElement('p');
    line.className = 'lf-text-title mb-0';
    const overdue = data.overdueMembers ?? 0;
    const head = document.createElement('span');
    head.textContent = `今天要處理 ${formatNumber(data.todoCases ?? 0)} 件，其中`;
    // 逾期是風險狀態：有逾期用警示文字
    line.append(head, roleText(overdue > 0 ? 'lf-text-alert' : '', `逾期 ${formatNumber(overdue)} 件`));
    return line;
}

/** 套用標記篩選的連結：href 讓中鍵／新分頁可用（頁面載入時由 urlOrderFlag 接手），一般點擊就地套用 */
function flagLink(flag, className) {
    const link = document.createElement('a');
    link.className = className;
    link.href = appUrl(`/handlers/${userId}?status=active&flag=${flag}`);
    link.title = `只看${ORDER_FLAGS[flag]}`;
    link.addEventListener('click', event => {
        if (event.button > 0 || event.ctrlKey || event.metaKey || event.shiftKey) return;
        event.preventDefault();
        // 狀態改為進行中：數字以進行中成員計，不能再被「待我處理」篩掉一部分
        applyFlag(flag, { status: 'active' });
    });
    return link;
}

/** 「今天需要你處理」的項目：只列大於 0 的（復發放在存量行） */
function todayTags(data) {
    return [
        { flag: 'newToday', label: '今天新增', value: data.newTodayCases },
        { flag: 'returned', label: '被退回', value: data.returnedMembers },
        { flag: 'observationExpired', label: '觀察到期', value: data.observationExpiredCases },
        { flag: 'dueSoon', label: '3 天內到期', value: data.dueSoonMembers }
    ].filter(tag => (tag.value ?? 0) > 0);
}

/** 一行可點的標籤；沒有任何項目時回 null */
function todayLine(data) {
    const tags = todayTags(data);
    if (tags.length === 0) return null;
    const line = document.createElement('div');
    line.className = 'd-flex flex-wrap align-items-center gap-2 mt-2';
    line.appendChild(roleText('lf-text-label', '今天需要你處理'));
    for (const tag of tags) {
        const chip = flagLink(tag.flag, 'lf-chip lf-touch-36');
        const count = document.createElement('span');
        count.className = 'lf-chip__count';
        count.textContent = formatNumber(tag.value);
        chip.append(roleText('', tag.label), count);
        line.appendChild(chip);
    }
    return line;
}

/** 存量一行小字：進行中單、觀察期內、上報中、復發（大於 0 可點）、未回覆 */
function stockLine(data) {
    let recurrence = `復發 ${formatNumber(data.recurrenceCases ?? 0)} 件`;
    if ((data.recurrenceCases ?? 0) > 0) {
        const link = flagLink('recurrence', '');
        link.textContent = recurrence;
        recurrence = link;
    }
    return metaLine([
        `進行中單 ${formatNumber(data.activeWorkOrders ?? 0)} 張`,
        `觀察期內 ${formatNumber(data.observingCases ?? 0)} 件`,
        `上報中 ${formatNumber(data.escalatedCases ?? 0)} 件`,
        recurrence,
        `未回覆 ${formatNumber(data.unrepliedWorkOrders ?? 0)} 張`
    ], { className: 'mt-2' });
}

function renderKpi(data) {
    // 自己的頁沒有任何進行中的單：數字全是 0、口徑說明也沒有對象，不畫，讓清單區的說明排在最前面
    const nothingAssigned = isSelf && !(data.activeWorkOrders > 0);
    caliberEl.classList.toggle('d-none', nothingAssigned);
    kpiEl.replaceChildren(...(nothingAssigned ? [] : [todoSentence(data), todayLine(data), stockLine(data)].filter(Boolean)));
}

/** 標記橫幅文字：已知值回「只看：…」，未知或沒有回 null */
function flagBannerText(flag) {
    return ORDER_FLAGS[flag] ? `只看：${ORDER_FLAGS[flag]}` : null;
}

/** 清單上方的標記橫幅：有已知標記時顯示並附清除鈕；其餘隱藏 */
function renderFlagBanner() {
    flagBannerEl.replaceChildren();
    const text = activeFlag ? flagBannerText(activeFlag) : null;
    flagBannerEl.classList.toggle('d-none', !text);
    if (!text) return;
    const row = document.createElement('div');
    row.className = 'd-flex flex-wrap align-items-center gap-2';
    row.append(
        roleText('lf-text-label', text),
        button('清除', { title: '清除「只看」條件，回到完整清單', onClick: () => applyFlag(null) })
    );
    flagBannerEl.appendChild(row);
}

/** 網址同步標記：有就寫入 flag、沒有就移除；網址本來帶 status 的跟著下拉更新（其餘參數保留），不新增瀏覽紀錄 */
function syncFlagUrl() {
    const params = new URLSearchParams(location.search);
    if (activeFlag) params.set('flag', activeFlag);
    else params.delete('flag');
    if (params.has('status')) params.set('status', statusSelect.value);
    const query = params.toString();
    history.replaceState(null, '', `${location.pathname}${query ? `?${query}` : ''}`);
}

/** 套用或清除標記篩選（status 有給就一併切換下拉）：同步網址與橫幅，回第一頁重載 */
function applyFlag(flag, { status = null } = {}) {
    activeFlag = flag || null;
    if (status) statusSelect.value = status;
    syncFlagUrl();
    renderFlagBanner();
    onOrderFilterChange();
}

// ── 交辦單清單 ─────────────────────────────────────────────────────────────

/** 交辦單清單的請求序號（同 work-orders.js）：慢回來的舊請求不可蓋掉新篩選的結果 */
const ordersGuard = createSeqGuard();
/** 空狀態補查的請求序號：重畫、換頁後，過期的回應不得寫回畫面 */
const emptyHintGuard = createSeqGuard();
/** 使用者改篩選或換頁時遞增：進行中的「下一張」搜尋就此作廢，不開舊條件下的單 */
const nextOrderGuard = createSeqGuard();

function ordersUrl() {
    const pageSize = loadPageSize('handler-work-orders');
    const params = new URLSearchParams({
        status: statusSelect.value,
        sort: sortSelect.value,
        page: String(orderPage),
        pageSize: String(pageSize)
    });
    // 未勾選時不帶 paused：處理人視角的預設本來就是排除暫停單（後端決定）
    if (pausedCheckbox.checked) params.set('paused', 'only');
    if (activeFlag) params.set('flag', activeFlag);
    return `/api/handlers/${userId}/work-orders?${params}`;
}

/**
 * 清單自己記一次 guardLoad：在別的載入流程後段查清單時，使用者可能已換過篩選，「最新一次」以查詢送出的先後為準。
 * 回傳是否載完（失敗已畫在清單上）。
 */
async function loadOrdersGuarded() {
    let loaded = false;
    await guardLoad([ordersEl, ordersPagerEl], async () => { await loadOrders(); loaded = true; });
    return loaded;
}

async function loadOrders() {
    const seq = ordersGuard.next();
    renderLoading(ordersEl, 5, { refresh: true });

    const data = await api.get(ordersUrl());
    if (!ordersGuard.isCurrent(seq)) return;
    renderOrders(data);
    listNotice?.rebase();   // 清單剛重新取過，提示作廢（下一次徽章事件才是新基準）
}

/**
 * 回覆成功後的就地更新：只重打摘要與目前這一頁，不呼叫 workload、不顯示骨架列（舊清單留著、等待中不能按）；
 * 重繪後恢復勾選（扣掉已結案的單）、先前展開的列與視窗捲動位置。
 * 進階檢視若已展開順便重載；收合中則標記過期，下次展開才重載。
 */
async function refreshAfterReply({ keepExpandedId = null } = {}) {
    const expanded = expandedOrderIds();
    if (keepExpandedId != null) expanded.add(keepExpandedId);

    const seq = ordersGuard.next();
    renderLoading(ordersEl, 5, { refresh: true });
    let [summaryData, data] = await Promise.all([
        api.get(`/api/handlers/${userId}/work-orders/summary`),
        api.get(ordersUrl())
    ]);
    if (!ordersGuard.isCurrent(seq)) return;
    // 目前這一頁因結案而清空、但前面還有單：退回第一頁重取，否則會顯示「沒有進行中的交辦單」且不畫分頁
    if ((data.items || []).length === 0 && orderPage > 1) {
        orderPage = 1;
        data = await api.get(ordersUrl());
        if (!ordersGuard.isCurrent(seq)) return;
    }

    // 重畫前一刻才記：等回應的期間使用者自己捲動了，不能再拉回去
    const scrollY = window.scrollY;
    summary = summaryData;
    renderKpi(summaryData);
    // 展開列的成員清單重畫後要再查一次：查回來之前先撐住原本的高度，剛回覆的那一列才不會移位
    const heights = new Map([...expanded].map(id => [id, orderRowEl(id)?.nextElementSibling?.querySelector('.handler-wo-member-panel')?.offsetHeight]));
    for (const row of data.items || []) {
        if (row.closedAt) unselectOrder(row.workOrderId);   // 結案處理：已結案的單不能再回覆
    }
    renderOrders(data);
    listNotice?.rebase();
    for (const id of expanded) {
        const panel = expandOrderRow(id);
        if (!panel || !heights.get(id)) continue;
        panel.style.setProperty('--lf-held-height', `${heights.get(id)}px`);
    }
    // 全站的捲動是平滑的：不指定瞬間，會看到頁面從別處滑回來
    window.scrollTo({ top: scrollY, behavior: 'instant' });

    if (advancedLoaded) {
        if (isAdvancedOpen()) guardLoad([casesEl, daysEl], loadAdvanced);
        else advancedLoaded = false;
    }
}

/** 回覆成功後排程就地更新；單因此結案且目前看的是「進行中」時，先淡化該列再重繪（不阻塞） */
function scheduleRefresh(workOrderId, closed, keepExpandedId = null) {
    const refresh = () => guardLoad([ordersEl, ordersPagerEl], () => refreshAfterReply({ keepExpandedId }));
    if (!(closed && (statusSelect.value === 'active' || statusSelect.value === 'todo'))) return refresh();

    const tr = orderRowEl(workOrderId);
    if (tr) tr.classList.add('lf-row--done');
    return new Promise(resolve => {
        setTimeout(() => resolve(refresh()), DONE_ROW_DELAY_MS);
    });
}

/**
 * 成員清單讀不到時放掉撐住的高度（撐著只會在錯誤說明下面留一大片空白）。
 * 上面的展開區一起變短，畫面上第一張單的那一列要留在原位。
 */
function releaseHeldHeight(box) {
    const inView = [...ordersEl.querySelectorAll('tr.lf-row-expandable')]
        .find(tr => { const { top } = tr.getBoundingClientRect(); return top >= 0 && top < window.innerHeight; });
    const top = inView?.getBoundingClientRect().top;
    box.style.removeProperty('--lf-held-height');
    if (inView) window.scrollBy({ top: inView.getBoundingClientRect().top - top, behavior: 'instant' });
}

/** 列的 tr：單號連結帶 data-wo-id */
function orderRowEl(workOrderId) {
    const anchor = ordersEl.querySelector(`a[data-wo-id="${workOrderId}"]`);
    return anchor ? anchor.closest('tr') : null;
}

function expandedOrderIds() {
    const ids = new Set();
    for (const anchor of ordersEl.querySelectorAll('a[data-wo-id]')) {
        if (anchor.closest('tr').getAttribute('aria-expanded') === 'true') ids.add(Number(anchor.dataset.woId));
    }
    return ids;
}

/** 展開某列的成員面板（回覆後的就地更新用它恢復使用者先前展開的列） */
function expandOrderRow(workOrderId) {
    const tr = orderRowEl(workOrderId);
    if (!tr) return null;
    if (tr.getAttribute('aria-expanded') !== 'true') tr._lfSetExpanded(true, { instant: true });
    return tr.nextElementSibling.querySelector('.handler-wo-member-panel');
}

function selectOrder(row) {
    selectedOrderIds.add(row.workOrderId);
    selectedOrderMeta.set(row.workOrderId, { issueLabel: row.issueLabel, recurrence: row.recurrenceHosts ?? 0, dismissalReleases: !!row.dismissalReleases });
}

function unselectOrder(id) {
    selectedOrderIds.delete(id);
    selectedOrderMeta.delete(id);
}

/** 勾選中的單的問題名稱與復發台數：本頁的用最新列，不在本頁的用勾選當下記的那份 */
function selectedInfo(id) {
    const row = orderRowsById.get(id);
    return row ? { issueLabel: row.issueLabel, recurrence: row.recurrenceHosts ?? 0, dismissalReleases: !!row.dismissalReleases } : selectedOrderMeta.get(id);
}

function renderOrders(data) {
    emptyHintGuard.next();   // 新的一頁畫出來：前一次空狀態補查的回應作廢
    const rows = data.items || [];
    currentRows = rows;
    orderTotalPages = Math.max(1, Math.ceil(data.total / data.pageSize));
    orderRowsById.clear();
    for (const row of rows) orderRowsById.set(row.workOrderId, row);
    // 勾選跨頁保留：不在本頁的勾選不刪（按鈕旁另外交代「含其他頁 M 張」）
    // 可勾選的列（未結案）：全選與全選框的勾選狀態都只看這些
    const selectable = rows.filter(r => !r.closedAt);

    const columns = [];

    if (canReply) {
        columns.push({
            title: '',
            className: 'text-center text-nowrap',
            renderHeader: () => {
                const chk = document.createElement('input');
                chk.type = 'checkbox';
                chk.className = 'form-check-input';
                chk.title = '全選本頁交辦單';
                chk.setAttribute('aria-label', '全選本頁交辦單');
                chk.checked = selectable.length > 0 && selectable.every(r => selectedOrderIds.has(r.workOrderId));
                chk.disabled = selectable.length === 0;
                chk.addEventListener('change', () => {
                    for (const r of selectable) {
                        if (chk.checked) selectOrder(r);
                        else unselectOrder(r.workOrderId);
                    }
                    for (const rc of ordersEl.querySelectorAll('.handler-wo-select:not(:disabled)')) {
                        rc.checked = chk.checked;
                    }
                    updateReplyOrdersBtn();
                });
                return chk;
            },
            render: row => {
                const chk = document.createElement('input');
                chk.type = 'checkbox';
                chk.className = 'form-check-input handler-wo-select';
                chk.setAttribute('aria-label', `選取單號 ${row.workOrderId}`);
                chk.checked = selectedOrderIds.has(row.workOrderId);
                chk.addEventListener('click', event => event.stopPropagation());
                if (row.closedAt) {
                    chk.disabled = true;
                    chk.title = '已結案的交辦單無法回覆';
                    return chk;
                }
                chk.addEventListener('change', () => {
                    if (chk.checked) selectOrder(row);
                    else unselectOrder(row.workOrderId);
                    const selectAll = ordersEl.querySelector('thead input[type="checkbox"]');
                    if (selectAll) {
                        selectAll.checked = selectable.length > 0 && selectable.every(r => selectedOrderIds.has(r.workOrderId));
                    }
                    updateReplyOrdersBtn();
                });
                return chk;
            }
        });
    }

    columns.push(
        {
            title: '單號',
            // 不能回覆時首欄是這一欄，展開箭頭在這裡，窄螢幕也要留著
            className: canReply ? 'text-nowrap d-none d-sm-table-cell' : 'text-nowrap',
            render: row => workOrderLink(row)
        },
        {
            title: '問題',
            render: row => orderIssueCell(row)
        },
        {
            title: '嚴重度',
            className: 'text-nowrap d-none d-sm-table-cell',
            render: row => workOrderSeverityCell(row)
        },
        {
            title: '主機',
            className: 'd-none d-sm-table-cell',
            render: row => orderHostsCell(row, statusSelect.value)
        },
        {
            title: '逾期',
            className: 'text-end text-nowrap d-none d-sm-table-cell',
            render: row => {
                const overdue = row.counts?.overdue ?? 0;
                // 逾期是風險狀態：有逾期用警示文字，沒有就是一般的 0
                return roleText(overdue > 0 ? 'lf-text-alert' : 'lf-text-data', String(overdue));
            }
        },
        {
            title: '未回覆',
            className: 'text-end text-nowrap d-none d-sm-table-cell',
            render: row => roleText('lf-text-data', row.unrepliedDays == null ? '—' : `${row.unrepliedDays} 天`)
        },
        {
            title: '期限',
            className: 'text-nowrap d-none d-sm-table-cell lf-col-due',
            render: row => dueDateCell(row)
        }
    );

    if (canReply) {
        columns.push({
            title: '',
            className: 'text-end',
            render: row => {
                if (row.closedAt) return '';
                // 處理人會在機房用手機回覆：觸控區至少 36px 高（DESIGN-SYSTEM §6b）
                const btn = button('回覆', { variant: 'outline-primary', className: 'lf-touch-36', onClick: exclusive(() => replyOrder(row, null)) });
                btn.classList.add('text-nowrap');
                return btn;
            }
        });
    }

    if (rows.length === 0) {
        renderOrdersEmpty();
    } else {
        renderTable(ordersEl, {
            columns,
            rows,
            stickyLastColumn: true,   // 375px 寬時「回覆」動作欄固定在右緣，不被橫向捲動藏起來
            // 成員清單要另打一支 API，用 lazy 的 onRowExpand（首次展開才取），不是 rowDetail
            onRowExpand: (row, cell) => buildMemberPanel(row, cell)
        });
    }

    renderPagination(ordersPagerEl, {
        page: data.page,
        totalPages: Math.ceil(data.total / data.pageSize),
        pageSize: data.pageSize,
        onPage: newPage => {
            nextOrderGuard.next();
            orderPage = newPage;
            guardLoad([ordersEl, ordersPagerEl], loadOrders);
        },
        onPageSize: newSize => {
            nextOrderGuard.next();
            savePageSize('handler-work-orders', newSize);
            orderPage = 1;
            guardLoad([ordersEl, ordersPagerEl], loadOrders);
        }
    });

    renderPausedNote();
    updateReplyOrdersBtn();
}

/**
 * 空狀態分流：本人頁看「進行中」而且一張都沒有時，要分得出「沒被授權任何主機」與「真的沒工作」；
 * 其他篩選（含只看暫停）沿用一般文字。
 */
function renderOrdersEmpty() {
    const viewingActive = statusSelect.value === 'active' || statusSelect.value === 'todo';
    if (!(isSelf && viewingActive && !pausedCheckbox.checked)) {
        renderEmpty(ordersEl, { title: '目前沒有符合條件的交辦單', hint: '請調整狀態篩選或取消勾選「只看靜音暫停的單」。' });
        return;
    }
    // 預設的「待我處理」是空的、但還有觀察期內或上報中的單：說明它們在哪，不要讓人以為沒有工作
    const waiting = (summary.observingCases ?? 0) + (summary.escalatedCases ?? 0);
    if (statusSelect.value === 'todo' && waiting > 0) {
        renderEmpty(ordersEl, {
            title: '目前沒有待我處理的交辦單',
            hint: `觀察期內 ${summary.observingCases ?? 0} 件、上報中 ${summary.escalatedCases ?? 0} 件；把狀態篩選改為「進行中」可以看到它們。`
        });
        return;
    }
    if (summary.visibleHostCount === 0) {
        renderEmpty(ordersEl, { title: '尚未被授權任何主機', hint: '請聯絡系統管理員為你設定主機群組授權。' });
        return;
    }
    renderNoAssignment('目前沒有進行中的交辦單；可前往總覽儀表板查看最新狀況。');
    showVisibleIssuesInEmpty(emptyHintGuard.next());
}

/** 沒有被指派的工作：說明加「前往總覽儀表板」連結 */
function renderNoAssignment(text) {
    renderEmpty(ordersEl, { title: '目前沒有被指派的工作', hint: text });
    const link = document.createElement('a');
    link.href = appUrl('/');
    link.textContent = '前往總覽儀表板';
    const actionEl = document.createElement('div');
    actionEl.className = 'mt-2';
    actionEl.appendChild(link);
    ordersEl.firstElementChild.appendChild(actionEl);
}

/**
 * 空狀態第三分支補充：沒有交辦單，但可見範圍內仍有未處理問題時，改寫成「你可以看到的主機目前有 N 個未處理問題（影響 M 台）」
 * 並附主要按鈕「查看未處理問題」；N 為 0 或取不到時各自明講（取不到不能讓人以為沒有問題）。數字取儀表板摘要的 issueTodo（同一口徑，不另寫查詢），期間用儀表板的設定。
 */
async function showVisibleIssuesInEmpty(seq) {
    let data;
    try {
        const days = Number(safeStorage.get('lf.dashboard.days')) || 7;
        data = await api.get(`/api/dashboard/summary?days=${days}`, { silent: true });
    } catch {
        if (emptyHintGuard.isCurrent(seq)) renderNoAssignment('暫時取不到未處理問題的數量；可前往總覽儀表板查看。');
        return;
    }
    if (!emptyHintGuard.isCurrent(seq)) return;
    const open = data?.issueTodo?.openIssueCount ?? 0;
    if (open <= 0) {
        renderNoAssignment('你可以看到的主機目前沒有未處理問題。');
        return;
    }

    const hosts = data.issueTodo.affectedHostCount ?? 0;
    renderEmpty(ordersEl, {
        title: `你可以看到的主機目前有 ${formatNumber(open)} 個未處理問題（影響 ${formatNumber(hosts)} 台）`,
        hint: '目前沒有指派給你的交辦單；可到問題查詢看看有哪些問題。'
    });
    // 三級嚴重度全帶、期間同儀表板：與儀表板「未處理問題」卡落在同一份清單
    const href = appUrl(recordsUrl({ view: 'issue', statuses: 'open', riskLevels: '高,中,低', from: data.from, to: data.to }));
    const link = linkButton('查看未處理問題', href, { variant: 'primary' });
    link.classList.add('lf-touch-36');
    const actionEl = document.createElement('div');
    actionEl.className = 'mt-2';
    actionEl.appendChild(link);
    ordersEl.firstElementChild.appendChild(actionEl);
}

function renderPausedNote() {
    // 勾「只看靜音暫停的單」時表格列的就是那些單，再寫「另有 N 張」會自相矛盾
    const paused = pausedCheckbox.checked ? 0 : (summary?.pausedWorkOrders ?? 0);
    ordersNoteEl.textContent = paused > 0 ? `另有 ${paused} 張暫停（問題靜音中，到期自動恢復）` : '';
    ordersNoteEl.classList.toggle('d-none', paused === 0);
}

function updateReplyOrdersBtn() {
    replyOrdersBtn.classList.toggle('d-none', !canReply);
    replyOrdersBtn.disabled = selectedOrderIds.size === 0;

    const total = selectedOrderIds.size;
    const offPage = [...selectedOrderIds].filter(id => !orderRowsById.has(id)).length;
    selectedCountEl.textContent = offPage > 0 ? `已選 ${total} 張（含其他頁 ${offPage} 張）` : `已選 ${total} 張`;
    selectedCountEl.classList.toggle('d-none', !canReply || total === 0);
}

replyOrdersBtn.addEventListener('click', exclusive(async () => {
    if (selectedOrderIds.size === 0) return;

    let workOrderIds = [...selectedOrderIds];
    const infos = workOrderIds.map(selectedInfo).filter(Boolean);
    // 同一台主機出現在多張單只算一台，各單自己的台數加不出來
    let scope;
    try {
        scope = await replyScope(workOrderIds);
    } catch {
        lastRefresh = scheduleRefresh(null, false);   // api.js 已出過錯誤 toast；勾到已改派或結案的單時，清單要跟上現況
        return;
    }
    const { hosts, cases } = scope;
    // 選取的單都是同一個問題才帶問題名稱，不同問題混在一起時只帶主機數
    const labels = new Set(infos.map(info => info.issueLabel));
    const [onlyLabel] = labels;
    const aiContext = labels.size === 1 && onlyLabel ? { issueLabel: onlyLabel, hostCount: hosts } : { hostCount: hosts };

    openWorkOrderReplyModal({
        multiTarget: workOrderIds.length > 1 || hosts > 1,
        recurrence: { hosts: infos.reduce((sum, info) => sum + (info.recurrence ?? 0), 0), unit: infos.length > 1 ? 'orders' : undefined },
        dismissalReleases: infos.length > 0 && infos.every(info => info.dismissalReleases),
        title: '回覆選取的交辦單',
        targetText: `${workOrderIds.length} 張單共 ${scopeCountText(hosts, cases)}`,
        draftKey: workOrdersDraftKey(workOrderIds),
        aiContext,
        cases,
        submit: async payload => {
            const result = await api.post('/api/work-orders/reply-many', { workOrderIds, ...payload }, { silent: true });
            toastReplyManyResult(result, payload);
            // 回覆成功的單已處理完：取消勾選並記為處理過（「下一張」跳過）
            for (const id of result.succeeded || []) {
                unselectOrder(id);
                handledOrderIds.add(id);
            }
            // 部分失敗：只留失敗與未處理的單；彈窗保持開著（說明不必重打），再按送出就只送剩下的單。
            // 擲出例外讓彈窗不關閉、不清草稿（issue-status-reply 的 submit 失敗路徑只還原按鈕）；清單在背景就地更新
            if (result.failedWorkOrderId != null) {
                workOrderIds = [result.failedWorkOrderId, ...(result.notProcessed || [])];
                lastRefresh = scheduleRefresh(null, false);
                // 對象變少了：送出鈕與對象說明要跟著改。剩下的單可能已改派，算不出台數就只寫張數
                const rest = await replyScope(workOrderIds, [], { silent: true }).catch(() => null);
                throw Object.assign(new Error('partial'), {
                    remainingText: rest ? `${workOrderIds.length} 張單共 ${scopeCountText(rest.hosts, rest.cases)}` : `${workOrderIds.length} 張單`
                });
            }
        },
        onRejected: error => rejectedReply(error, null),
        onApplied: () => {
            lastRefresh = scheduleRefresh(null, false);
        }
    });
}));

// ── 列上的「回覆」與下一張 ─────────────────────────────────────────────────

/**
 * 回覆被拒（單已結案、成員已非進行中、單已改派）：重新載入摘要與清單（草稿與訊息由彈窗保留），
 * 單張單被拒為 403 時回傳含新處理人的說明（讀單取名）；reply-many 涵蓋多張單，不指名（workOrderId 傳 null）。
 */
function rejectedReply(error, workOrderId) {
    lastRefresh = scheduleRefresh(null, false);
    return workOrderId == null ? undefined : describeReplyRejection(error, workOrderId);
}

/**
 * 列上的「回覆」：一律開回覆彈窗。只剩一台進行中（含停用主機上的進行中——成員清單與回覆端點都涵蓋它，
 * 不能只看 counts.active）→ 對象是那一台；多台 → 對象預設「全部進行中主機」，送出時 caseIds 為空
 * （端點語意：空＝全部進行中），要只回覆部分主機走展開列的勾選。0 台不開彈窗。
 * carry＝由「送出並回覆下一張」帶過來的上一張內容（沿用結論、可帶入說明）。
 */
async function replyOrder(row, carry) {
    const count = replyableCount(row.counts);
    if (count === 0) {
        toast('這張單已沒有進行中的主機', 'info');
        return;
    }
    if (count === 1) {
        const params = new URLSearchParams({ status: 'active', page: '1', pageSize: '1' });
        let member;
        try {
            const data = await api.get(`/api/work-orders/${row.workOrderId}/members?${params}`);
            [member] = data.items || [];
        } catch {
            return;   // api.js 已出過錯誤 toast
        }
        if (!member) {
            toast('這張單已沒有進行中的主機', 'info');
            return;
        }
        openSingleReply(row, member, carry);
        return;
    }
    openWholeOrderReply(row, count, carry);
}

/** 部分回覆結案後續問「其餘」用：取剩餘台數與件數、以 caseIds 為空送出（onClosed＝這次寫入使整張單結案） */
function replyFollowUp(workOrderId, onClosed) {
    return {
        remaining: () => remainingActiveScope(workOrderId),
        restScope: excludeCaseIds => replyScope([workOrderId], excludeCaseIds, { silent: true }),
        // context.batch＝同表單的兩次送出，成功訊息由彈窗合併成一則
        submitRest: async (payload, context) => {
            const result = await api.post(`/api/work-orders/${workOrderId}/reply`, { caseIds: [], ...payload }, { silent: true });
            if (!context?.batch) toastReplyResult(result, payload);
            if (result.workOrderClosed) onClosed();
            return result;
        }
    };
}

/** 整張單回覆：對象＝全部進行中主機，caseIds 為空由伺服器取全部進行中 */
function openWholeOrderReply(row, count, carry) {
    let closedNow = false;
    openWorkOrderReplyModal({
        multiTarget: true,
        recurrence: { hosts: row.recurrenceHosts ?? 0 },
        dismissalReleases: !!row.dismissalReleases,
        title: `回覆交辦單 #${row.workOrderId}`,
        targetText: `全部進行中主機（${scopeCountText(row.replyableHosts, count)}）`,
        draftKey: `order:${row.workOrderId}:all`,
        aiContext: { issueLabel: row.issueLabel, hostCount: row.replyableHosts },
        cases: count,
        initialStatus: carry ? carry.status : undefined,
        previousNote: carry ? carry.note : null,
        // 彈窗內可切換成「只回覆部分主機」；部分回覆結案後單若還有進行中主機，續問「其餘 N 台」
        picker: { load: ({ page, pageSize, hostNames }) => api.get(orderMembersUrl(row.workOrderId, { status: 'active', page, pageSize, hostNames }), { silent: true }) },
        followUp: replyFollowUp(row.workOrderId, () => { closedNow = true; }),
        submit: async (payload, picked, context) => {
            const result = await api.post(`/api/work-orders/${row.workOrderId}/reply`, { caseIds: picked ?? [], ...payload }, { silent: true });
            if (!context?.batch) toastReplyResult(result, payload);
            closedNow = result.workOrderClosed;
            return result;
        },
        onRejected: error => rejectedReply(error, row.workOrderId),
        onApplied: info => {
            // 部分主機結案後直接接下一張、這張單還有進行中主機：不標成已處理，「下一張」之後仍能回到它
            if (!(info?.restRemaining > 0)) handledOrderIds.add(row.workOrderId);
            lastRefresh = scheduleRefresh(row.workOrderId, closedNow);
        },
        onNext: payload => openNextOrder(row.workOrderId, payload)
    });
}

function openSingleReply(row, member, carry) {
    let closedNow = false;
    openWorkOrderReplyModal({
        recurrence: { hosts: member.isRecurrence ? 1 : 0 },
        dismissalReleases: !!row.dismissalReleases,
        title: `回覆交辦單 #${row.workOrderId}`,
        targetText: `主機 ${member.hostName}${member.hostDisabled ? '（主機已停用）' : ''}`,
        draftKey: `order:${row.workOrderId}:cases:${member.caseId}`,
        aiContext: { issueLabel: row.issueLabel, hostCount: 1 },
        cases: 1,
        reuseIssueKey: member.issueKey || null,
        initialStatus: carry ? carry.status : undefined,
        previousNote: carry ? carry.note : null,
        submit: async payload => {
            const result = await api.post(`/api/work-orders/${row.workOrderId}/reply`, { caseIds: [member.caseId], ...payload }, { silent: true });
            toastReplyResult(result, payload);
            closedNow = result.workOrderClosed;
        },
        onRejected: error => rejectedReply(error, row.workOrderId),
        onApplied: () => {
            handledOrderIds.add(row.workOrderId);
            lastRefresh = scheduleRefresh(row.workOrderId, closedNow);
        },
        onNext: payload => openNextOrder(row.workOrderId, payload)
    });
}

/** 可當「下一張」的單：進行中、這次沒回覆過、沒被勾選（勾選的要走批次） */
function isNextCandidate(row, fromId) {
    return row.workOrderId !== fromId && !row.closedAt
        && !handledOrderIds.has(row.workOrderId) && !selectedOrderIds.has(row.workOrderId);
}

/**
 * 下一張依序找：本頁後面 → 就地更新後補進本頁的 → 後面各頁 → 第 1 頁起到原本那頁（每頁最多讀一次）。
 * 都沒有候選時，還有勾選的單就指向批次回覆，否則告知處理完。
 */
async function openNextOrder(fromId, carry) {
    const turn = nextOrderGuard.next();
    const index = currentRows.findIndex(r => r.workOrderId === fromId);
    const seen = new Set(currentRows.map(r => r.workOrderId));
    const next = currentRows.slice(index + 1).find(r => isNextCandidate(r, fromId));
    if (next) {
        replyOrder(next, carry);
        return;
    }

    await lastRefresh;
    if (!nextOrderGuard.isCurrent(turn)) return;
    const joined = currentRows.find(r => !seen.has(r.workOrderId) && isNextCandidate(r, fromId));
    if (joined) {
        replyOrder(joined, carry);
        return;
    }

    const startPage = orderPage;
    const pages = [];
    for (let page = startPage + 1; page <= orderTotalPages; page++) pages.push(page);
    for (let page = 1; page <= startPage; page++) pages.push(page);
    for (const page of pages) {
        if (page !== orderPage) {
            orderPage = page;
            if (!await loadOrdersGuarded() || !nextOrderGuard.isCurrent(turn)) return;
        }
        const found = currentRows.find(r => isNextCandidate(r, fromId));
        if (found) {
            replyOrder(found, carry);
            return;
        }
    }
    const checked = [...selectedOrderIds].filter(id => id !== fromId && !handledOrderIds.has(id)).length;
    toast(checked > 0 ? `其餘 ${checked} 張已勾選，請用批次回覆` : '清單中的交辦單都已處理完', 'info');
}

// ── 期限就地修改 ───────────────────────────────────────────────────────────

/** 期限欄：本人且未結案時可點（無期限顯示「設定期限」），點了就地換成日期欄＋儲存／取消 */
/** 窄螢幕摘要行的期限：可編輯時沿用 dueDateCell（含設定／修改鈕），唯讀且沒有期限時不顯示 */
function narrowDueDate(row) {
    const editable = canReply && !row.closedAt;
    if (!editable && !row.dueDate) return null;
    const wrap = document.createElement('span');
    wrap.className = 'd-inline-flex align-items-center gap-1';
    if (row.dueDate) {
        const label = document.createElement('span');
        label.className = 'text-nowrap';
        label.textContent = '期限';
        wrap.append(label);
    }
    wrap.append(dueDateCell(row));
    return wrap;
}

// 同一張單在畫面上有兩個期限顯示（寬螢幕的期限欄、窄螢幕的摘要行）；一邊存檔後另一邊也要換成新值
const dueDateViews = new WeakMap();   // row → 該列每個實例的重繪函式

function dueDateCell(row) {
    const wrap = document.createElement('div');
    wrap.className = 'd-flex flex-wrap align-items-center gap-1';

    const showValue = () => {
        const text = row.dueDate ? formatDate(row.dueDate) : '—';
        if (!canReply || row.closedAt) {
            wrap.replaceChildren(roleText('lf-text-data', text));
            return;
        }
        // 沒有期限：整顆鈕就是「設定期限」；有期限：日期旁一顆鉛筆鈕進編輯
        const edit = row.dueDate
            ? button('', { icon: 'pencil', title: '修改這張單的期限', onClick: showEditor })
            : button('設定期限', { title: '修改這張單的期限', onClick: showEditor });
        edit.classList.add('text-nowrap');
        wrap.replaceChildren(...(row.dueDate ? [roleText('lf-text-data', text), edit] : [edit]));
    };

    const showEditor = () => {
        const today = new Date();
        const max = new Date();
        max.setDate(max.getDate() + MAX_DUE_DATE_DAYS);

        const input = document.createElement('input');
        input.type = 'date';
        input.className = 'form-control form-control-sm w-auto';
        input.min = toLocalDateString(today);
        input.max = toLocalDateString(max);
        input.value = row.dueDate ? String(row.dueDate).slice(0, 10) : '';
        input.setAttribute('aria-label', '期限');

        const save = button('儲存', { variant: 'outline-primary' });
        const cancel = button('取消', { onClick: showValue });

        save.addEventListener('click', async () => {
            save.disabled = true;
            try {
                const result = await api.put(`/api/work-orders/${row.workOrderId}/due-date`, { dueDate: input.value || null });
                row.dueDate = result.dueDate;
                toast('已更新期限', 'success');
                dueDateViews.get(row).forEach(refresh => refresh());
            } catch {
                save.disabled = false;   // api.js 已出過錯誤 toast；留在編輯狀態讓人改
            }
        });

        wrap.replaceChildren(input, save, cancel);
        input.focus();
    };

    if (!dueDateViews.has(row)) dueDateViews.set(row, []);
    dueDateViews.get(row).push(showValue);
    showValue();
    return wrap;
}

/**
 * 展開列：該單的成員（主機）清單，可勾選後只回覆選取的幾台。
 * 勾選狀態是這一次展開的區域狀態——就地更新重繪列時自然歸零。
 */
function buildMemberPanel(row, cell) {
    const box = document.createElement('div');
    box.className = 'py-2 handler-wo-member-panel';
    box.tabIndex = -1;

    // 佐證層：這張單的來源與最近新增時間（判斷「要不要處理」用不到，放展開列）
    const facts = metaLine([
        `來源：${ORIGIN_LABELS[row.origin] || row.origin || '未知'}`,
        row.lastAppendedAt ? `最近新增：${formatDateTime(row.lastAppendedAt)}` : null
    ], { className: 'mb-2' });

    const bar = document.createElement('div');
    bar.className = 'd-flex flex-wrap align-items-center gap-2 mb-2';

    const statusLabel = document.createElement('label');
    statusLabel.className = 'lf-text-label text-nowrap';
    statusLabel.textContent = '狀態';
    const memberStatus = document.createElement('select');
    memberStatus.className = 'form-select form-select-sm w-auto';
    for (const option of MEMBER_STATUS_OPTIONS) {
        const el = document.createElement('option');
        el.value = option.value;
        el.textContent = option.label;
        memberStatus.appendChild(el);
    }
    statusLabel.htmlFor = `handler-wo-member-status-${row.workOrderId}`;
    memberStatus.id = statusLabel.htmlFor;
    bar.append(statusLabel, memberStatus);

    const searchLabel = document.createElement('label');
    searchLabel.className = 'lf-text-label text-nowrap';
    searchLabel.textContent = '主機名';
    searchLabel.htmlFor = `handler-wo-member-search-${row.workOrderId}`;
    const searchInput = document.createElement('input');
    searchInput.type = 'search';
    searchInput.id = searchLabel.htmlFor;
    searchInput.className = 'form-control form-control-sm w-auto';
    searchInput.placeholder = '輸入完整主機名後按 Enter';
    searchInput.autocomplete = 'off';
    const selectedCountEl = document.createElement('span');
    selectedCountEl.id = `handler-wo-member-selected-${row.workOrderId}`;
    selectedCountEl.className = 'lf-text-meta text-nowrap d-none';
    bar.append(searchLabel, searchInput, selectedCountEl);

    const replyHostsBtn = button('回覆選取的主機', { opens: 'dialog' });
    replyHostsBtn.classList.add('ms-auto');
    replyHostsBtn.disabled = true;
    if (!canReply) replyHostsBtn.classList.add('d-none');
    bar.appendChild(replyHostsBtn);

    const tableBox = document.createElement('div');
    const pagerBox = document.createElement('nav');
    pagerBox.className = 'mt-2';
    const noteEl = document.createElement('div');
    noteEl.className = 'lf-text-meta mt-2 d-none';

    if (facts) box.appendChild(facts);
    box.append(bar, tableBox, pagerBox, noteEl);
    cell.replaceChildren(box);

    let memberPage = 1;
    let memberHostName = '';
    let currentItems = [];
    let lastData = null;
    // 勾選的主機（caseId → 成員列）：共用元件，換頁、搜尋都保留，改狀態篩選才清除；
    // 成員列帶問題簽章（全部相同時回覆彈窗才能「沿用此問題上次的說明」）
    const selection = createPageSelection({
        keyOf: item => item.caseId,
        isSelectable: item => !item.closedAt,
        getPageItems: () => currentItems,
        labels: { row: '選取這台主機', all: '全選本頁主機' },
        bar: { barId: selectedCountEl.id, countId: selectedCountEl.id, unit: '件' },
        onSelectAll: () => { if (lastData) renderMembers(lastData); },
        onChange: () => updateReplyHostsBtn()
    });
    const selectedCases = selection.selected;

    const updateReplyHostsBtn = () => {
        replyHostsBtn.disabled = selectedCases.size === 0;
    };

    const memberSeq = createSeqGuard();   // 連續換狀態時，較早的回應晚到不能蓋掉較新的清單

    async function loadMembers() {
        const seq = memberSeq.next();
        renderLoading(tableBox, 3, { refresh: true });
        let data;
        try {
            data = await api.get(orderMembersUrl(row.workOrderId, {
                status: memberStatus.value, page: memberPage, pageSize: MEMBER_PAGE_SIZE,
                hostNames: memberHostName ? [memberHostName] : null
            }));
        } catch (error) {
            if (memberSeq.isCurrent(seq)) setTimeout(() => releaseHeldHeight(box));   // 等錯誤說明畫上去再放，高度才不會先塌一次
            throw error;
        }
        if (memberSeq.isCurrent(seq)) renderMembers(data);
    }

    function renderMembers(data) {
        lastData = data;
        const items = data.items || [];
        currentItems = items;
        box.style.removeProperty('--lf-held-height');   // 就地重畫時撐住的高度：清單到了就不需要

        noteEl.textContent = data.hiddenMemberCount > 0
            ? `另有 ${data.hiddenMemberCount} 件因主機不在您的檢視範圍，未列出`
            : '';
        noteEl.classList.toggle('d-none', !(data.hiddenMemberCount > 0));

        const columns = [];
        if (canReply) {
            columns.push({
                title: '',
                className: 'text-center text-nowrap',
                renderHeader: () => {
                    const chk = selection.selectAllHeaderCheckbox();
                    chk.disabled = items.filter(i => !i.closedAt).length === 0;
                    return chk;
                },
                render: item => {
                    const cell = selection.rowCheckboxCell(item);
                    if (cell.classList) cell.classList.add('handler-wo-member-select');
                    return cell;
                }
            });
        }

        columns.push(
            {
                title: '主機',
                truncate: true,
                render: item => {
                    let name;
                    if (!item.hostId) {
                        name = roleText('lf-text-title', item.hostName || '');
                    } else {
                        name = document.createElement('a');
                        name.href = appUrl('/hosts/' + item.hostId);
                        name.className = 'lf-text-title';
                        name.textContent = item.hostName || '';
                    }
                    // 停用主機上的進行中成員也可回覆，但不計入台數：標出來（寫法同交辦單詳情的成員表，結案成員不標）
                    if (!item.hostDisabled || item.closedAt) return name;
                    const wrap = document.createElement('div');
                    wrap.className = 'd-flex align-items-center gap-1 flex-wrap';
                    wrap.append(name, statusBadge('主機已停用', 'neutral', { title: '這台主機已停用，不計入處理人的件數；重新啟用後恢復計入。' }));
                    return wrap;
                }
            },
            {
                title: '狀態',
                className: 'text-nowrap',
                render: item => {
                    const meta = statusBadgeMeta(item.status) || { label: item.status || '未知', variant: 'neutral' };
                    return statusBadge(meta.label, meta.variant);
                }
            },
            {
                title: '期限',
                className: 'text-nowrap',
                render: item => {
                    const wrap = document.createElement('div');
                    wrap.className = 'd-flex align-items-center gap-1 text-nowrap';
                    wrap.appendChild(roleText('lf-text-data', item.dueDate ? formatDate(item.dueDate) : '—'));
                    if (item.overdue) wrap.appendChild(roleText('lf-text-alert', '逾期'));
                    return wrap;
                }
            },
            {
                title: '期間',
                className: 'text-nowrap',
                render: item => roleText('lf-text-meta', `${formatDate(item.firstLinkedDate)} ~ ${formatDate(item.lastLinkedDate)}`)
            }
        );

        renderTable(tableBox, {
            columns,
            rows: items,
            empty: { title: '沒有符合條件的主機', hint: '請切換上方的處理狀態篩選條件。' }
        });

        renderPagination(pagerBox, {
            page: data.page,
            totalPages: Math.ceil(data.total / data.pageSize),
            onPage: newPage => {
                memberPage = newPage;
                guardLoad(tableBox, loadMembers);
            }
        });

        updateReplyHostsBtn();
    }

    memberStatus.addEventListener('change', () => {
        memberPage = 1;
        selection.clear();   // 勾選是對「這個狀態篩選下的清單」做的
        guardLoad(tableBox, loadMembers);
    });
    searchInput.addEventListener('change', () => {
        memberHostName = searchInput.value.trim();
        memberPage = 1;
        guardLoad(tableBox, loadMembers);
    });

    replyHostsBtn.addEventListener('click', () => {
        if (selectedCases.size === 0) return;
        const caseIds = [...selectedCases.keys()];
        const issueKeys = new Set([...selectedCases.values()].map(item => item.issueKey));
        // 整張單的進行中對象（已結案的成員不在可回覆的對象裡）與這次勾選的
        const inOrder = { hosts: row.replyableHosts, cases: replyableCount(row.counts) };
        const picked = { hosts: distinctHosts([...selectedCases.values()]), cases: caseIds.length };
        let closedNow = false;

        openWorkOrderReplyModal({
            title: `回覆交辦單 #${row.workOrderId}`,
            recurrence: { hosts: distinctHosts([...selectedCases.values()].filter(item => item?.isRecurrence)) },
            dismissalReleases: !!row.dismissalReleases,
            multiTarget: picked.hosts > 1,
            targetText: `本單進行中 ${scopeCountText(inOrder.hosts, inOrder.cases)}中的 ${scopeCountText(picked.hosts, picked.cases)}`,
            draftKey: caseIdsDraftKey(row.workOrderId, caseIds),
            aiContext: { issueLabel: row.issueLabel, hostCount: picked.hosts },
            cases: picked.cases,
            // 勾選的主機都是同一個問題簽章才能沿用上次的說明
            reuseIssueKey: issueKeys.size === 1 ? [...issueKeys][0] : null,
            partialTarget: true,
            followUp: replyFollowUp(row.workOrderId, () => { closedNow = true; }),
            submit: async payload => {
                const result = await api.post(`/api/work-orders/${row.workOrderId}/reply`, { caseIds, ...payload }, { silent: true });
                toastReplyResult(result, payload);
                closedNow = result.workOrderClosed;
                return result;
            },
            onRejected: error => rejectedReply(error, row.workOrderId),
            onApplied: () => {
                handledOrderIds.add(row.workOrderId);
                lastRefresh = scheduleRefresh(row.workOrderId, closedNow, row.workOrderId);
            }
        });
    });

    return guardLoad(tableBox, loadMembers);
}

// ── 進階檢視：依主機、被指派的風險日（第一次展開才載入）──────────────────

/** 進階檢視每頁筆數（沿用後端預設 20）。兩表共用一支 workload 請求、各自帶頁碼，換頁只重畫被換的那張 */
const WORKLOAD_PAGE_SIZE = 20;

/** 表格下方的分頁列容器，第一次用到才建立（不動 cshtml） */
function pagerFor(box) {
    if (!box._pager) {
        box._pager = document.createElement('nav');
        box._pager.className = 'mt-2';
        box.after(box._pager);
    }
    return box._pager;
}

/** part：'cases'／'days' 只重畫該表；省略則兩張都畫（首次展開、切換已結案、就地刷新） */
/** 案件與風險日各一個請求序號：同一張表連點換頁時只畫最後一次；換其中一張不作廢另一張的請求 */
const workloadSeq = { cases: createSeqGuard(), days: createSeqGuard() };

async function loadAdvanced(part) {
    advancedLoaded = true;
    const casesSeq = part !== 'days' ? workloadSeq.cases.next() : 0;
    const daysSeq = part !== 'cases' ? workloadSeq.days.next() : 0;
    if (casesSeq) renderLoading(casesEl, 3, { refresh: true });
    if (daysSeq) renderLoading(daysEl, 3, { refresh: true });
    const query = `includeResolvedDays=${includeResolvedDays}&casesPage=${casesPage}&daysPage=${daysPage}&pageSize=${WORKLOAD_PAGE_SIZE}`;
    const hostFilter = advancedHostName ? `&hostName=${encodeURIComponent(advancedHostName)}` : '';
    const stillWanted = () => (casesSeq > 0 && workloadSeq.cases.isCurrent(casesSeq)) || (daysSeq > 0 && workloadSeq.days.isCurrent(daysSeq));
    let workload;
    try {
        workload = await api.get(`/api/handlers/${userId}/workload?${query}${hostFilter}`);
    } catch (error) {
        // 過期請求的失敗不處理：往上丟會讓 guardLoad 把較新請求已畫好的表換成「載入失敗」
        if (!stillWanted()) return;
        throw error;
    }
    const doCases = casesSeq > 0 && workloadSeq.cases.isCurrent(casesSeq);
    const doDays = daysSeq > 0 && workloadSeq.days.isCurrent(daysSeq);
    if (!doCases && !doDays) return;

    // 資料變少後頁碼可能超出範圍（例如最後一頁的案件剛結案）：退到最後一頁重取一次
    const casesLast = Math.max(1, Math.ceil(workload.casesTotal / WORKLOAD_PAGE_SIZE));
    const daysLast = Math.max(1, Math.ceil(workload.daysTotal / WORKLOAD_PAGE_SIZE));
    if ((doCases && casesPage > casesLast) || (doDays && daysPage > daysLast)) {
        casesPage = Math.min(casesPage, casesLast);
        daysPage = Math.min(daysPage, daysLast);
        return loadAdvanced(part);
    }

    if (doCases) {
        renderCases(workload.cases);
        renderPagination(pagerFor(casesEl), {
            page: casesPage,
            totalPages: Math.ceil(workload.casesTotal / WORKLOAD_PAGE_SIZE),
            onPage: next => { casesPage = next; guardLoad(casesEl, () => loadAdvanced('cases')); }
        });
    }
    if (doDays) {
        renderDays(workload.days);
        renderPagination(pagerFor(daysEl), {
            page: daysPage,
            totalPages: Math.ceil(workload.daysTotal / WORKLOAD_PAGE_SIZE),
            onPage: next => { daysPage = next; guardLoad(daysEl, () => loadAdvanced('days')); }
        });
    }
}

function renderCases(cases) {
    renderTable(casesEl, {
        columns: [
            { title: '主機', truncate: true, render: c => hostLink(c) },
            { title: '問題', truncate: true, render: c => c.issueLabel },
            { title: '狀態', render: c => statusText(c) },
            { title: '涵蓋範圍', render: c => roleText('lf-text-meta', `${c.firstLinkedDate} ~ ${c.lastLinkedDate}`) },
            { title: '預計完成', className: 'text-nowrap', render: c => dueCell(c) }
        ],
        rows: cases,
        // 點列 → 最近掛接日的風險日詳情（該頁有完整處理動線，帶 handle 直接展開處理狀態）；主機名稱另有連結可到主機頁
        rowHref: c => recordDetailUrl(c.hostId, c.lastLinkedDate, { handle: true }),
        empty: { title: '目前沒有進行中的交辦', hint: '被指派問題並建立交辦後，會顯示在這裡。' }
    });
}

function renderDays(days) {
    renderTable(daysEl, {
        columns: [
            { title: '日期', render: d => roleText('lf-text-data', d.date) },
            { title: '主機', truncate: true, render: d => hostLink(d) },
            { title: '風險', render: d => riskBadge(d.riskLevel) },
            { title: '狀態', render: d => statusText(d) },
            { title: '預計完成', className: 'text-nowrap', render: d => dueCell(d) }
        ],
        rows: days,
        rowHref: d => recordDetailUrl(d.hostId, d.date, { handle: true }),
        empty: {
            title: includeResolvedDays ? '沒有被指派的風險日' : '目前沒有未結案的風險日',
            hint: includeResolvedDays ? '目前無任何指派至此處理人的風險日紀錄。' : '勾選上方「顯示近 30 天已結案」檢視回顧紀錄。'
        }
    });
}

/** 「#單號」連到交辦單詳情；寬螢幕的單號欄與窄螢幕的摘要行共用 */
function workOrderLink(row) {
    const a = document.createElement('a');
    a.href = appUrl('/work-orders/' + row.workOrderId);
    a.textContent = '#' + row.workOrderId;
    a.className = 'lf-text-data';
    a.dataset.woId = String(row.workOrderId);
    a.addEventListener('click', event => event.stopPropagation());
    return a;
}

function hostLink(item) {
    const link = document.createElement('a');
    link.href = appUrl(`/hosts/${item.hostId}`);
    link.className = 'lf-text-title';
    link.textContent = item.hostName;
    link.addEventListener('click', event => event.stopPropagation());
    return link;
}

/** 清單列「主機」欄的主行文字：「待我處理」篩選以待處理主機數為主，其餘是共用的台數口徑（hostCountText） */
function orderHostsHeadline(row, status) {
    return status === 'todo' ? `待我處理 ${row.todoHosts ?? 0} 台` : hostCountText(row);
}

/**
 * 清單列「主機」欄：主行是台數口徑；復發的主機數（recurrenceHosts > 0 才出現）標「復發 N」；
 * 其下是各狀態的件數分項。「待我處理」篩選時，主行改待處理主機數，完整的台數口徑移到分項行。
 */
function orderHostsCell(row, status) {
    const wrap = document.createElement('div');
    const counts = row.counts || {};
    const main = document.createElement('div');
    main.className = 'text-nowrap';
    main.append(orderHostsHeadline(row, status));
    if (row.recurrenceHosts > 0) {
        main.append(' ', statusBadge(`復發 ${row.recurrenceHosts}`, 'warning', { title: `${row.recurrenceHosts} 台是結案後又再發生的問題` }));
    }
    wrap.appendChild(main);

    const parts = [];
    if (status === 'todo') parts.push(hostCountText(row));
    if (counts.inProgress > 0) parts.push(`處理中 ${counts.inProgress}`);
    if (counts.observing > 0) parts.push(`觀察 ${counts.observing}`);
    if (counts.open > 0) parts.push(`未處理 ${counts.open}`);
    if (counts.escalated > 0) parts.push(`上報中 ${counts.escalated}`);
    if (counts.daySyncPending > 0) parts.push(`逐日同步中 ${counts.daySyncPending}`);

    if (parts.length > 0) {
        const sub = roleText('lf-text-meta', parts.join('、'));
        sub.classList.add('d-block');
        wrap.appendChild(sub);
    }
    return wrap;
}

/**
 * 「問題」欄：標題為主體，白話說明收成次要文字。
 * 窄螢幕（< 576px）隱藏嚴重度／主機／逾期／未回覆／期限五欄（可以回覆時首欄是勾選框，單號欄也隱藏），
 * 把判斷「要不要處理」的數字收成這欄底下的一行，
 * 讓手機上「看單 → 回覆」不必橫捲；寬螢幕這一行不顯示（d-sm-none），欄位照常各自一欄。
 * 被隱藏的欄裡有操作的（單號連結、設定／修改期限）在這一行保留同一個操作，不能只剩文字。
 */
function orderIssueCell(row) {
    const wrap = document.createElement('div');
    wrap.appendChild(roleText('lf-text-title', row.issueLabel || ''));
    if (row.plainExplanation) {
        const sub = roleText('lf-text-meta', row.plainExplanation);
        sub.classList.add('d-block');
        wrap.appendChild(sub);
    }
    // 標記（新／退回／觀察到期）放在問題格：窄螢幕隱藏欄時仍看得到；復發標記在主機欄與窄版摘要行
    const flags = workOrderFlagBadges(row);
    if (flags) wrap.appendChild(flags);
    const counts = row.counts || {};
    const overdue = counts.overdue ?? 0;
    const narrow = metaLine([
        canReply ? workOrderLink(row) : null,
        row.severity ? `嚴重度 ${severityName(row.severity)}${row.critical ? '（重大）' : ''}` : null,
        orderHostsHeadline(row, statusSelect.value),
        row.recurrenceHosts > 0 ? `復發 ${row.recurrenceHosts}` : null,
        overdue > 0 ? roleText('lf-text-alert', `逾期 ${overdue}`) : null,
        row.unrepliedDays != null ? `未回覆 ${row.unrepliedDays} 天` : null,
        narrowDueDate(row)
    ], { className: 'd-sm-none mt-1' });
    if (narrow) wrap.appendChild(narrow);
    return wrap;
}

// ── 事件綁定與初始化 ───────────────────────────────────────────────────────

/** 篩選、排序、只看暫停變更：回第一頁並清除全部勾選（勾選是對「這個條件下的清單」做的） */
const onOrderFilterChange = () => {
    nextOrderGuard.next();
    orderPage = 1;
    const hadSelection = selectedOrderIds.size > 0;
    selectedOrderIds.clear();
    selectedOrderMeta.clear();
    if (hadSelection) toast('篩選條件已變更，已清除勾選', 'info');
    guardLoad([ordersEl, ordersPagerEl], loadOrders);
};
statusSelect.addEventListener('change', onOrderFilterChange);
sortSelect.addEventListener('change', onOrderFilterChange);
pausedCheckbox.addEventListener('change', onOrderFilterChange);

hostSearchInput.addEventListener('change', () => {
    advancedHostName = hostSearchInput.value.trim();
    casesPage = 1;
    daysPage = 1;
    guardLoad([casesEl, daysEl], loadAdvanced);
});

document.getElementById('toggle-resolved-days').addEventListener('change', event => {
    includeResolvedDays = event.target.checked;
    casesPage = 1;
    daysPage = 1;
    guardLoad([casesEl, daysEl], loadAdvanced);
});

function isAdvancedOpen() {
    return !advancedBodyEl.classList.contains('d-none');
}

function onAdvancedToggle(open) {
    // 本機儲存區不可用（隱私模式等）時 safeStorage 靜默略過：不記住展開狀態，不影響功能
    safeStorage.set(ADVANCED_OPEN_KEY, open ? '1' : '0');
    if (!open || advancedLoaded) return;
    // 權限尚未確認（load 還在跑）就先記著，確認有權後由 load 補載入；無權者永遠不會呼叫 workload
    if (!advancedAllowed) {
        advancedPending = true;
        return;
    }
    guardLoad([casesEl, daysEl], loadAdvanced);
}

// 進階檢視的揭露鈕；讀不到記住的狀態（儲存區不可用）就維持預設收合
const advancedOpenAtStart = safeStorage.get(ADVANCED_OPEN_KEY) === '1';
document.getElementById('handler-advanced-toggle').appendChild(
    disclosure('進階檢視：依主機、被指派的風險日', advancedBodyEl, { expanded: advancedOpenAtStart, onToggle: onAdvancedToggle }));
if (advancedOpenAtStart) onAdvancedToggle(true);

const sortFromUrl = urlParamChoice(location.search, 'sort', Array.from(sortSelect.options).map(option => option.value));
if (sortFromUrl) sortSelect.value = sortFromUrl;
renderFlagBanner();
const statusFromUrl = urlOrderStatus(location.search, Array.from(statusSelect.options).map(option => option.value));
if (statusFromUrl) statusSelect.value = statusFromUrl;
guardLoad([kpiEl, ordersEl, ordersPagerEl], load);
