/**
 * 風險日詳情（docs/WEB-SPEC.md §9.3）。
 *
 * 兩層呈現（DB-PLAN 定案）：
 *   - 結構化層：重點問題（含趨勢註記）、關聯訊號、深入分析、資料完整性申報
 *   - 全文層：報告 txt 原樣以等寬字型呈現
 */

import { api, getAiAvailable, getCurrentUser, hasCapability, getDisplaySettings, canViewHandlerPage } from '../core/api.js';
import { appUrl, recordsUrl, recordDetailUrl } from '../core/paths.js';
import { renderTable, renderLoading, renderEmpty, toast, icon, confirmAction, confirmActionWithReason, withBusy, showDetailModal, guardLoad, helpIcon, button, button as makeButton, linkButton, collapsibleText, toggleAllTableDetails } from '../core/ui.js';
import { categoryName, riskBadge, severityBadge, elevatesBadge, formatNumber, formatUserName, severityName, SEVERITY_ORDER, todayLocal, aiStateOf, aiDegradedBadge, severityCell, logSourceName, netiqAttemptStatusName } from '../core/format.js';
import { initHandlingPanel, refreshSelection, derivedStatusLabel, derivedStatusShortLabel, issueOrdersOf } from './handling-panel.js';
import { createSideRail } from '../core/side-rail.js';
import { registerAiPage } from '../core/ai-assistant.js';
import { issueFocus } from './issue-focus.js';
import { renderAiText, renderAiInline, aiPlainText } from '../core/markdown-lite.js';
import { metaLine, disclosure, statusNote } from '../core/elements.js';
import { reportCard } from '../core/report-view.js';
import { statusesWhere, statusVariant } from '../core/handling-statuses.js';
import { copyText } from '../core/clipboard.js';
import { scrollToElement, flash } from '../core/motion.js';
import { escapeSelectorValue } from '../core/selectors.js';
import { closedOrderNotice, CLOSED_ORDER_NOTICE_DELAY } from '../core/closed-order-notice.js';
import { submitSuppression, createSuppressionAsking, existingSuppressionText } from '../core/suppression-post.js';

const root = document.getElementById('record-detail');
const hostId = Number(root.dataset.hostId);
const date = root.dataset.date;

function initRecordSections() {
    // 類型分布留在右欄（側軌有按鈕），不搬
    const destinations = [
        ['report-cards', 'record-evidence-main'],
        ['alerts-card', 'record-evidence-side'],
        ['coverage-card', 'record-evidence-side']
    ];
    for (const [sourceId, destinationId] of destinations) {
        const source = document.getElementById(sourceId);
        const destination = document.getElementById(destinationId);
        if (source && destination) destination.appendChild(source);
    }

    const sections = ['record-evidence']
        .map(id => document.getElementById(id)).filter(Boolean);
    let printing = false;
    let priorOpen = [];
    for (const section of sections) {
        const key = `lf.recordDetail.section.${section.id}`;
        try { section.open = localStorage.getItem(key) === 'true'; } catch { /* 儲存空間不可用時維持預設收合 */ }
        section.addEventListener('toggle', () => {
            if (printing) return;
            try { localStorage.setItem(key, String(section.open)); } catch { /* 無法保存偏好不影響操作 */ }
        });
    }
    window.addEventListener('beforeprint', () => {
        printing = true;
        priorOpen = sections.map(section => section.open);
        sections.forEach(section => { section.open = true; });
    });
    window.addEventListener('afterprint', () => {
        sections.forEach((section, index) => { section.open = priorOpen[index]; });
        requestAnimationFrame(() => { printing = false; });
    });
}

initRecordSections();
// 頁面層級動作「下一筆未處理」放在頁首卡的標題列右側（renderHeader），不另佔一整列頁首。
// 先以 d-none 建立（保留原 id），待 load() 之後的 setupNextUnhandled() 取得下一筆再顯示；
// 每次 renderHeader 重繪都把同一個元素接回去，已取得的連結不會因重繪消失。
const nextUnhandledLink = linkButton('下一筆未處理 →', '', { variant: 'outline-secondary' });
nextUnhandledLink.classList.add('d-none', 'lf-no-print', 'ms-auto');
nextUnhandledLink.id = 'next-unhandled';

// 預設只顯示系統設定「未處理計算」勾選的層級——重點問題頁常被
// 未勾選層級的雜訊淹沒，真正要看的反而被推到下面（與清單頁預設排除低風險同一個取捨）。
// 只在頁面首次載入時初始化一次：批次套用觸發的重載（onBatchSaved → load()）不能
// 把使用者手動調整過的篩選狀態蓋回預設值。
let activeSeverities = null;
let currentDetail = null;
let currentDisplaySettings = null;

// 批次套用改版（2026-07-27）：勾選純粹代表「這列要包含在下一次批次套用」，
// 與這列目前的處理狀態脫鉤——狀態改在右側「處理狀態」區塊填一次套用給全部勾選的問題
// （見 handling-panel.js），不再逐列各自跳出面板。每次 load() 重新整理時清空。
const selectedIssueKeys = new Set();

// 使用者展開過的問題列（issueKey）：批次套用或改狀態後就地重繪，展開的列維持展開。
// 不清空——同一頁停留期間都有效，換頁自然重來
const expandedIssueKeys = new Set();

// 標「已知雜訊」時要不要提議建立抑制規則，取決於能否維護規則（Maintain）
let canMaintainRules = false;
// AI 判讀（W2）只在 AI 可用時提供
let aiAvailable = false;

/**
 * 顯示範圍（docs/archive/FEEDBACK-10-PLAN.md §8）。每個問題先歸入四個互斥的桶：
 *
 *   pending    未處理：沒有結案標記、也沒有人在處理
 *   mine       我處理中：進行中案件的處理人是我，或我把它標成處理中／觀察中
 *   others     他人處理中：進行中案件的處理人是別人
 *   done       已完成：結案四態＋「預設不處理」＋「已知雜訊（自動）」
 *
 * 三個選項是這四個桶的組合，字面與內容一致、計數＝切過去實際列出的列數：
 *   待處理              pending＋mine（不含他人處理中、不含已完成）
 *   全部（含已完成）     四個桶全列；未處理與處理中排在每個分節的最前面，已完成排在後面，不收合
 *   只看已完成          done
 * **預設不顯示他人處理中**（只有「全部」看得到）——同一個問題同時有兩個人在動，
 * 後標的會蓋掉先標的，那是這個功能要防的事（後端另有一道拒絕，見 IssueHandlingCommandService）。
 * 沒有「已處理／已有結論」收合區：收合區裡的列是選了範圍卻看不到的列，三個選項下都不留這種地方。
 */
const SCOPE_OPTIONS = [
    { value: 'pending', label: '待處理', buckets: ['pending', 'mine'] },
    { value: 'all', label: '全部（含已完成）', buckets: ['pending', 'mine', 'others', 'done'] },
    { value: 'done-only', label: '只看已完成', buckets: ['done'] }
];

let currentScope = 'pending';
let currentUserId = null;
let currentUser = null;

/** 結案類：由 core/handling-statuses.js 衍生（與後端 IssueHandlingStatuses.Closed 以測試對照） */
const CLOSED_STATUSES = new Set(statusesWhere(s => s.closed).map(s => s.value));

/** 單一問題屬於哪個桶（四桶互斥，判定順序即優先序：已完成 → 誰在處理 → 未處理） */
function issueBucket(issue) {
    if (CLOSED_STATUSES.has(issue.handlingStatus) || issue.isDefaultUnhandled || issue.isAutoNoise) return 'done';

    if (issue.caseHandlerId) {
        return issue.caseHandlerId === currentUserId ? 'mine' : 'others';
    }
    // escalated（回饋十八輪批次G）：上報中比照 in_progress——有人在管、還沒有結論
    if (issue.handlingStatus === 'in_progress' || issue.handlingStatus === 'observing' ||
        issue.handlingStatus === 'escalated') return 'mine';

    return 'pending';
}

/** 這個問題是不是「別人正在處理」——決定能不能被勾選／改狀態 */
function isHandledByOthers(issue) {
    return issueBucket(issue) === 'others';
}

function currentScopeOption() {
    return SCOPE_OPTIONS.find(o => o.value === currentScope) ?? SCOPE_OPTIONS[0];
}

/** 通過顯示範圍篩選（與嚴重度篩選是 AND 關係，兩者都在 visibleTopIssues 套用） */
function inCurrentScope(issue) {
    return currentScopeOption().buckets.includes(issueBucket(issue));
}

/** 詢問 AI 的「指定問題」只列目前篩選後看得到的問題 */
const aiFocus = issueFocus(() => visibleTopIssues());

async function load() {
    // 只有第一次載入顯示骨架列：批次套用後的重載若先換成骨架，頁面高度瞬間縮短、捲動位置跟著跳走
    if (!currentDetail) renderLoading(document.getElementById('detail-issues'), 5);
    selectedIssueKeys.clear();

    const [detail, user, aiReady, displaySettings] = await Promise.all([
        api.get(`/api/records/${hostId}/${date}`, { silent: true }),
        getCurrentUser(),
        getAiAvailable(),
        getDisplaySettings()
    ]);
    // SiteHidden 模式的過濾已由後端 RecordRepository 統一套用（docs/archive/HISTORY.md S1）：
    // detail.topIssues 拿到的就是可見子集，不需要（也不該）在前端再做一次特判過濾
    currentDetail = detail;
    currentDisplaySettings = displaySettings;
    canMaintainRules = hasCapability(user, 'Maintain');
    // 「這個案件是不是我的」要靠 userId 比對（§8）；ServerAdmin 沒有對應的 WebUser，
    // userId 為 0，比對永遠不成立——它本來就看不到業務資料，行為正確
    currentUserId = user.userId;
    currentUser = user;
    aiAvailable = aiReady;

    const allowed = allowedSeverities();
    if (activeSeverities === null) {
        const initial = detail.unhandledSeverities?.length ? detail.unhandledSeverities : ['Critical', 'High', 'Medium'];
        activeSeverities = new Set(initial.filter(s => allowed.has(s)));
    } else {
        for (const s of activeSeverities) {
            if (!allowed.has(s)) activeSeverities.delete(s);
        }
    }

    renderHeader(currentDetail);
    renderSeverityFilter(currentDetail);
    renderScopeFilter(currentDetail);
    renderIssues(currentDetail);
    renderAlerts(currentDetail);
    renderCategories(currentDetail);
    renderCoverage(currentDetail);
    // 當日沒有重點問題就沒有「問這頁」（與畫面上的篩選無關，否則篩選後重載會把問到一半的對話收走）；
    // 重載後再登記一次不影響已有的對話
    aiPage = registerAiPage({
        onCoverChange: refreshPickBar,
        getQuery: () => `hostId=${hostId}&date=${date}`,
        askPage: currentDetail.topIssues.length > 0,
        intro: '可以一次問好幾個問題，也可以寫出事件編號。',
        focus: aiFocus
    });

    // 側軌只建立一次：load() 因批次儲存重繪時不得重建、也不得重置展開狀態與手動選擇旗標
    if (!sideRail) {
        if (!currentDetail.caseGrantOnly) sideRail = setupSideRail();
        // 案件授與檢視沒有側軌：右欄直接展開，維持原本的堆疊內容
        else document.getElementById('record-layout')?.classList.add('lf-detail-layout--side-open');
    }
    // 類型分布的側軌摘要：每次載入都依當日類別數更新（重繪後類別數可能不同）
    sideRail?.setSummary('categories', `${currentDetail.categories.length} 類`);

    await initHandlingPanel(hostId, date, () => selectedIssueKeys, onBatchSaved, {
        canMaintainRules,
        // 本日有問題層級交辦時，處理人列改列各張單與各自的處理人（案件處理人與單號來自問題列）
        getIssueOrders: () => issueOrdersOf(currentDetail.topIssues),
        // 勾選的問題「不再打擾」滿 30 天都會自動解除（伺服器的 dismissalReleases）：處理面板的不處理類後果提示換句；前端不判斷嚴重度
        dismissalReleases: keys => keys.size > 0
            && [...keys].every(key => currentDetail.topIssues.find(i => i.issueKey === key)?.dismissalReleases === true),
        // 側軌摘要的唯一更新路徑：面板每次載完（含自行重載）都會回呼
        onRefreshed: updateSideRail,
        // §7：案件授與檢視時，處理面板收斂成「只標記自己被交辦的問題」
        caseGrantOnly: currentDetail.caseGrantOnly
    });

    await loadReports();

    setupNextUnhandled();
}

/** 側軌（第 66 輪 D2）：由 load() 建立一次；案件授與檢視不建立 */
let sideRail = null;
/** 處理面板的標題整個在畫面上嗎（IntersectionObserver 回報） */
let handlingHeadSeen = false;
let aiPage;

/** 勾選後面板標題不在畫面上、或被放大的詢問 AI 蓋住時，畫面底部出現「已勾選 N 個／去處理」；一欄與兩欄都一樣 */
function setupPickBar() {
    const panelCard = document.getElementById('handling-panel').closest('section');
    document.getElementById('record-pick-go').addEventListener('click', goToHandling);
    new IntersectionObserver(([entry]) => {
        handlingHeadSeen = entry.intersectionRatio >= 0.99;
        refreshPickBar();
    }, { threshold: [0, 0.99, 1] }).observe(panelCard.querySelector('.lf-card__header'));
    window.addEventListener('resize', refreshPickBar);
}

/** 「去處理」：底部那一列與勾選框旁的鍵盤入口共用 */
function goToHandling() {
    // 詢問 AI 就算是預設大小也蓋住狀態按鈕：收起來才選得到
    aiPage?.close();
    sideRail?.expand('handling', { focus: false, scroll: false });
    const panelCard = document.getElementById('handling-panel').closest('section');
    const title = panelCard.querySelector('.lf-card__title');
    title.setAttribute('tabindex', '-1');
    // 捲到面板頂端（不用 nearest：面板比畫面高又佔滿畫面時不會捲，標題留在畫面外）
    scrollToElement(panelCard);
    title.focus({ preventScroll: true });
}

/** IntersectionObserver 不知道有沒有東西蓋在上面，放大的詢問 AI 要另外比 */
function handlingHeadCovered() {
    const edge = aiPage?.coveredFrom() ?? null;
    if (edge === null) return false;
    const rect = document.getElementById('handling-panel').closest('section').querySelector('.lf-card__title').getBoundingClientRect();
    return (rect.left + rect.right) / 2 >= edge;
}

function refreshPickBar() {
    const count = selectedIssueKeys.size;
    const show = count > 0 && (!handlingHeadSeen || handlingHeadCovered());
    document.getElementById('record-pick-count').textContent = `已勾選 ${count} 個`;
    document.getElementById('record-pick-bar').classList.toggle('d-none', !show);
    document.documentElement.classList.toggle('lf-has-pick-bar', show);
}
// 進頁面時讀一次 hash：「去處理」連結帶 #handling，處理面板載入完成後展開一次、用完即清
let pendingHandlingHash = location.hash === '#handling';

function setupSideRail() {
    return createSideRail({
        layout: document.getElementById('record-layout'),
        side: document.getElementById('record-side'),
        items: [
            { key: 'handling', label: '處理狀態', target: document.getElementById('handling-panel').closest('section') },
            { key: 'log', label: '處理歷程', target: document.getElementById('handling-log-card') },
            { key: 'categories', label: '類型分布', target: document.getElementById('categories-card') }
        ]
    });
}

// 處理狀態按鈕的原摘要（不含勾選數）：完整寫法給提示文字、短寫法給按鈕；勾選數量變動時以它們為底重組
let railHandlingSummary = '';
let railHandlingShort = '';

/**
 * 側軌「處理狀態」摘要：直式按鈕只放得下約十個字，按鈕上只顯示一件事——有勾選時是「已勾選 N 個」
 * （右欄收合時勾選也有回饋），沒有勾選時是短狀態（逾期在最前面）；完整文字一律放提示文字
 */
function refreshRailSelectionSummary() {
    refreshPickBar();
    if (!sideRail) return;
    const count = selectedIssueKeys.size;
    const full = count > 0 ? `已勾選 ${count} 個・${railHandlingSummary}` : railHandlingSummary;
    sideRail.setSummary('handling', count > 0 ? `已勾選 ${count} 個` : railHandlingShort, full);
}

function updateSideRail(panelInfo) {
    if (sideRail && panelInfo) {
        const { handling, logCount } = panelInfo;
        // 逾期放最前面：側軌空間窄、摘要會被截斷，最該先看到的是逾期
        const overdue = handling.isOverdue ? '逾期・' : '';
        railHandlingSummary = overdue + derivedStatusLabel(handling);
        railHandlingShort = overdue + derivedStatusShortLabel(handling);
        refreshRailSelectionSummary();
        sideRail.setSummary('log', `${logCount ?? 0} 筆`);
    }

    // hash 的讀取與清除不看側軌在不在：案件授與檢視沒有側軌，#handling 一樣要清掉
    if (pendingHandlingHash) {
        pendingHandlingHash = false;
        // 放不下兩欄時右欄本來就展開，什麼都不做；只清 hash
        if (sideRail && sideRail.isRailMode()) {
            sideRail.expand('handling', { focus: false, scroll: true });
        }
        try { history.replaceState(null, '', location.pathname + location.search); } catch { /* 清不掉 hash 不影響使用 */ }
    }
}

/**
 * 勾選問題時右欄自動展開（使用者沒手動操作過側軌才做；勾選清空不自動收合）。
 * 展開後左欄變窄、問題列變高，剛勾的那列會被往下推出視窗——依 anchor（剛勾的勾選框）捲回原本的視窗位置。
 * 重排不是在 expand() 當下同步完成，而是分散在之後幾個畫面格（實測第二格才開始變、且不只變一次），
 * 所以接下來 RAIL_SETTLE_FRAMES 格每格都量一次差值補捲，直到版面穩定。
 */
function expandSideRailForSelection(anchor) {
    const RAIL_SETTLE_FRAMES = 20;
    const RAIL_SETTLE_LIMIT_MS = 600;
    if (sideRail && !sideRail.hasUserChoice() && !sideRail.isExpanded()) {
        const before = anchor?.getBoundingClientRect().top;
        sideRail.expand('handling', { focus: false, scroll: false });
        if (before === undefined) return;
        let frames = RAIL_SETTLE_FRAMES;
        const until = performance.now() + RAIL_SETTLE_LIMIT_MS;
        const settle = () => {
            const drift = anchor.getBoundingClientRect().top - before;
            if (drift !== 0) window.scrollBy({ top: drift, behavior: 'instant' });
            // 固定格數在高更新率的螢幕會早停：欄寬過程還沒完就繼續補，時間上限保底
            if (--frames > 0 || (sideRail.isMoving?.() && performance.now() < until)) requestAnimationFrame(settle);
        };
        requestAnimationFrame(settle);
    }
}

/** 查無紀錄或無權限時整頁只留一塊說明 */
function unavailablePage() {
    return { page: document.getElementById('record-detail'), backLink: { href: '/records', text: '返回問題查詢' } };
}

/** 載入整頁；失敗的提示與「查無／無權限」畫面都由 guardLoad 處理（明細請求是 silent） */
function loadPage() {
    return guardLoad(document.getElementById('detail-issues'), load, unavailablePage());
}

/** 批次套用成功後：重載頁面，已知雜訊另接治本提議（建立抑制規則） */
async function onBatchSaved(result) {
    await loadPage();
    focusHandledRow(result?.issueKeys);
    if (result?.status === 'known_noise') await offerBatchSuppression(result.issueKeys);
}


/** 套用後整頁重載，焦點回到剛才處理的那一列的勾選框；那一列不在了就放到問題清單 */
function focusHandledRow(issueKeys) {
    const list = document.getElementById('detail-issues');
    const keys = new Set(issueKeys ?? []);
    const check = [...list.querySelectorAll('input[type="checkbox"][data-issue-key]')]
        .find(c => keys.has(c.dataset.issueKey) && !c.disabled);
    if (check) {
        check.focus();
        return;
    }
    list.setAttribute('tabindex', '-1');
    list.focus();
}

/**
 * 「下一筆未處理」捷徑：處理完一天後不必手動返回清單再自己找下一筆。
 * 「下一筆是哪一筆」全由後端決定（/api/records/next-unhandled，沿用問題查詢的緊急程度排序
 * 與未結案的高＋中風險日條件）——前端拿到什麼就連到什麼，不再把整份清單拉回來自己找。
 * 沒有下一筆（全部處理完／已是最後一筆）時後端回 null，按鈕不顯示。
 *
 * 刻意在主要內容載入完成之後才發出、而且不被 await：這條捷徑走的是記錄查詢的慢路徑，
 * 串在主載入流程裡會讓整頁陪它一起等。取不到就不顯示捷徑，不打斷詳情頁。
 */
async function setupNextUnhandled() {
    const button = document.getElementById('next-unhandled');
    if (!button) return;

    let next;
    try {
        next = await api.get(
            `/api/records/next-unhandled?hostId=${encodeURIComponent(hostId)}&date=${encodeURIComponent(date)}`,
            { silent: true });
    } catch {
        return;   // 取不到就不顯示捷徑，不打斷詳情頁
    }

    if (!next) return;   // 這是最後一筆未處理

    button.href = appUrl(recordDetailUrl(next.hostId, next.date, { handle: true }));
    button.classList.remove('d-none');
}

/**
 * 標題列的 AI 狀態徽章（沒有要顯示的回 null）。狀態一律看欄位（aiStateOf），不比對標題文字：
 * 降級待補／已放棄 → 排隊或執行中「AI 分析中」 → 未分析「統計模式」。案件授與檢視不顯示 AI 狀態。
 */
function aiStatusBadge(detail) {
    if (detail.caseGrantOnly) return null;

    const degradedBadge = aiDegradedBadge(detail);
    if (degradedBadge) return degradedBadge;

    if (aiStateOf(detail) === 'pending') {
        // 統計段已寫入、AI 段還在排隊或執行中（docs/archive/FEEDBACK-12-PLAN.md §3.5）——
        // 中性色，不能顯示成跟「統計模式（AI 未分析）」一樣，那看起來像失敗
        const badge = document.createElement('span');
        badge.className = 'lf-badge lf-badge--info';
        badge.textContent = 'AI 分析中';
        badge.title = '統計結果已完成，AI 白話摘要正在背景處理，稍後重新整理即可看到';
        return badge;
    }
    if (!detail.aiAnalyzed) {
        const badge = document.createElement('span');
        badge.className = 'lf-badge lf-badge--secondary';
        badge.textContent = '統計模式（AI 未分析）';
        badge.title = '這天沒有呼叫 AI，規則與趨勢告警照常運作';
        return badge;
    }
    return null;
}

/**
 * 風險日詳情頁首的 AI 摘要（結論列、重點速報＋建議處置、狀況＋趨勢）；沒有任何文字時回 null。
 * 層級由版面表達：標題是唯一的大字，建議處置是唯一有底色的面（僅 AI 完成時），其餘只靠眉標與細線分區。
 * statusBadge 是 aiStatusBadge 的結果：有結論列時放進結論列（降級／放棄時不放「AI 摘要」徽章），
 * 沒有結論列就不收，由呼叫端留在第一行。從 renderHeader 抽出，行為測試可單獨執行。
 */
function aiSummaryBlock(detail, statusBadge = null) {
    // headline/brief/summary/trendAssessment/action 皆為 AI 產出（見 DailyAnalysisRecord）。
    // 刻意用 renderAiInline 而非區塊版：prompt 要求這幾欄是散文短句（一句話標題、白話說明），
    // 清單／表格不在預期輸出內；inline 附加而不清空。
    // aiAnalyzed 為 false 時這些欄位其實是統計模式的替代文字，不是 AI 產出：版面相同，
    // 但不放「AI 摘要」徽章、不顯示重點速報、建議處置不上底色。
    const aiOn = Boolean(detail.aiAnalyzed);
    const brief = aiOn ? detail.brief : '';
    if (!detail.headline && !brief && !detail.summary && !detail.trendAssessment && !detail.action) return null;

    const root = document.createElement('div');
    root.className = 'lf-briefing';

    // 結論列：標題＋「AI 摘要」徽章（或狀態徽章）；整個頁首只有這一個 AI 標記
    if (detail.headline || (aiOn && !statusBadge)) {
        const row = document.createElement('div');
        row.className = 'lf-briefing__conclusion';
        if (detail.headline) {
            const headline = document.createElement('div');
            headline.className = 'lf-briefing__headline';
            renderAiInline(headline, detail.headline);
            row.appendChild(headline);
        }
        if (aiOn && !statusBadge) {
            const badge = document.createElement('span');
            badge.className = 'lf-badge lf-badge--secondary';
            badge.textContent = 'AI 摘要';
            row.appendChild(badge);
        }
        if (statusBadge) row.appendChild(statusBadge);
        root.appendChild(row);
    }

    // 四段共用同一種眉標（lf-text-label、h3）：重點速報、建議處置、狀況、趨勢
    const section = (className, labelText, text) => {
        const item = document.createElement('section');
        item.className = className;
        const label = document.createElement('h3');
        label.className = 'lf-text-label lf-briefing__label';
        label.textContent = labelText;
        item.appendChild(label);
        const body = document.createElement('div');
        body.className = 'lf-briefing__text';
        renderAiInline(body, text);
        item.appendChild(body);
        return item;
    };

    // 重點速報＋建議處置：寬螢幕並排、窄螢幕直排；只有其中一個時佔滿
    const briefNode = brief ? briefBlock(brief) : null;
    const actionNode = detail.action
        ? section(aiOn ? 'lf-briefing__action lf-briefing__action--tinted' : 'lf-briefing__action', '建議處置', detail.action)
        : null;
    if (briefNode || actionNode) {
        const lead = document.createElement('div');
        lead.className = briefNode && actionNode ? 'lf-briefing__lead lf-briefing__lead--split' : 'lf-briefing__lead';
        if (briefNode) lead.appendChild(briefNode);
        if (actionNode) lead.appendChild(actionNode);
        root.appendChild(lead);
    }

    // 狀況＋趨勢：細線分隔、兩欄並排；缺的段不渲染，兩段都沒有時連細線與容器都不出現
    const detailItems = [['狀況', detail.summary], ['趨勢', detail.trendAssessment]].filter(([, text]) => text);
    if (detailItems.length > 0) {
        const grid = document.createElement('div');
        grid.className = 'lf-briefing__detail';
        for (const [label, text] of detailItems) grid.appendChild(section('lf-briefing__item', label, text));
        root.appendChild(grid);
    }
    return root;
}

/** 「重點速報」：可直接照念的 2～3 句，眉標列右側附一鍵複製（列印時不顯示按鈕） */
function briefBlock(text) {
    const wrap = document.createElement('section');
    wrap.className = 'lf-briefing__brief';
    const head = document.createElement('div');
    head.className = 'lf-briefing__brief-head';
    const label = document.createElement('h3');
    label.className = 'lf-text-label lf-briefing__label';
    label.textContent = '重點速報';
    head.appendChild(label);
    const copy = button('', { icon: 'copy', title: '複製重點速報' });
    copy.classList.add('lf-no-print');
    copy.setAttribute('aria-label', '複製重點速報');
    // 複製的是畫面上渲染後的文字（不帶 markdown 符號），所以段落要先建好、點擊時才讀 textContent
    const p = document.createElement('p');
    copy.addEventListener('click', async () => {
        const copied = await copyText(p.textContent);
        if (copied.ok) toast('已複製', 'success');
        else toast(`無法複製：${copied.reason}`, 'warning');
    });
    head.appendChild(copy);
    wrap.appendChild(head);
    p.className = 'lf-briefing__brief-text';
    renderAiInline(p, text);
    wrap.appendChild(p);
    return wrap;
}

/** 頁首次要資訊行的身分項目：系統類型；IP 只在與主機名不同時才放（NetIQ 主機的主機名就是 IP，不重複） */
function identityFacts(detail) {
    const os = detail.hostOs === 'linux' ? 'Linux' : 'Windows';
    const ip = detail.hostIpAddress && detail.hostIpAddress !== detail.hostName ? detail.hostIpAddress : null;
    return [os, ip];
}

/**
 * 頁首的來源句：取數成功或沒有取數紀錄時只寫來源，其他狀態一律寫出來；
 * 能不能再補 PRTG 資料是規則說明，放在旁邊的 ?。
 */
function sourceLine(detail) {
    let text;
    let rule;
    if (detail.logSource === 'Prtg') {
        text = '來源：PRTG（當日沒有日誌分析）';
        rule = '之後補到日誌分析會更新為同一筆紀錄，並保留這些 PRTG 問題。';
    } else {
        const status = detail.latestNetiqAttemptStatus;
        const attempt = status == null || status === 'success' ? '' : `（最近一次取數：${netiqAttemptStatusName(status)}）`;
        text = `來源：${logSourceName(detail.logSource)}${attempt}`;
        rule = detail.prtgSupplementEligible
            ? '可再補 PRTG 資料。'
            : '不能再補 PRTG 資料，原分析保留；請核對來源或補跑 NetIQ。';
    }
    const line = document.createElement('span');
    line.append(text, helpIcon(rule, '資料來源'));
    return line;
}

function renderHeader(detail) {
    const container = document.getElementById('detail-header');

    const card = document.createElement('div');
    card.className = 'lf-card';
    // 案件授與檢視不帶整日風險等級與事件數（只給被交辦的問題），這三項不顯示
    if (detail.riskLevel === '高') card.classList.add('lf-card--critical');
    else if (detail.riskLevel === '中') card.classList.add('lf-card--warning');

    const body = document.createElement('div');
    body.className = 'lf-card__body';

    // 案件授與檢視（docs/archive/FEEDBACK-10-PLAN.md §7）：這一頁被裁剪成只剩被交辦的問題，
    // 一定要講出來——否則使用者會以為這台主機這天真的只發生了這一件事
    if (detail.caseGrantOnly) {
        const notice = document.createElement('div');
        notice.className = 'alert alert-info py-2 px-3 mb-3';
        notice.textContent = '您以交辦單處理人的身分檢視這一頁：僅顯示指派給您的問題，' +
            '這台主機當日的其他問題、白話總覽與報告全文不在您的檢視範圍內。';
        body.appendChild(notice);
    }

    const top = document.createElement('div');
    top.className = 'lf-entity-head';

    const hostLink = document.createElement('a');
    hostLink.href = appUrl(`/hosts/${detail.hostId}`);
    hostLink.className = 'lf-entity-head__title lf-entity-head__title--context lf-entity-head__link';
    // NetIQ 主機以 IP 登錄，光看 hostName 認不出是哪台機器——有 Sentinel 回報的顯示名就一併帶出
    hostLink.textContent = detail.hostDisplayName ? `${detail.hostName}（${detail.hostDisplayName}）` : detail.hostName;

    const dateSpan = document.createElement('span');
    dateSpan.className = 'lf-text-meta lf-text-data';
    dateSpan.textContent = detail.date;

    // 判定依據：日風險等級與問題嚴重度是刻意分開的兩套層級，高風險日不保證看得到高嚴重度問題
    // （可能是 AI 判讀上調、關聯訊號、或問題被顯示設定隱藏）。高、中風險有依據就直接寫在下一行，
    // 其餘放進 ?；沒有依據時給通用說明。案件授與檢視看不到整日風險，依據也不顯示
    const basisShown = !detail.caseGrantOnly && !!detail.riskBasisText &&
        (detail.riskLevel === '高' || detail.riskLevel === '中');
    top.append(hostLink, dateSpan);
    if (!detail.caseGrantOnly) {
        top.appendChild(riskBadge(detail.riskLevel));
        if (!basisShown) {
            top.appendChild(helpIcon(detail.riskBasisText ??
                '日風險等級由規則命中／趨勢異常／關聯訊號／AI 判讀綜合判定，與單一問題嚴重度非同一套層級。', '判定依據'));
        }
    }

    // AI 狀態徽章：有結論列就放結論列（由 aiSummaryBlock 收下），沒有才留在第一行
    const aiBadge = aiStatusBadge(detail);
    const aiBlock = aiSummaryBlock(detail, aiBadge);
    if (aiBadge && !(aiBlock && aiBlock.querySelector('.lf-briefing__conclusion'))) top.appendChild(aiBadge);
    top.appendChild(nextUnhandledLink);

    body.appendChild(top);

    if (basisShown) {
        const basis = document.createElement('div');
        basis.className = 'lf-text-meta';
        basis.textContent = `判定依據：${detail.riskBasisText}`;
        body.appendChild(basis);
    }

    // 一行次要資訊：系統類型與 IP（docs/LINUX-RULES.md）、資料來源、三種事件數、主機角色
    // （取代原本分散在卡片底部的統計列與單獨的角色行）
    const stat = (label, value) => {
        const span = document.createElement('span');
        span.append(`${label} `);
        const strong = document.createElement('strong');
        strong.className = 'lf-text-data';
        strong.textContent = formatNumber(value);
        span.appendChild(strong);
        return span;
    };
    const facts = metaLine([
        ...identityFacts(detail),
        detail.logSource ? sourceLine(detail) : null,
        detail.caseGrantOnly ? null : stat('錯誤', detail.errorCount),
        detail.caseGrantOnly ? null : stat('警告', detail.warningCount),
        detail.caseGrantOnly ? null : stat('稽核事件', detail.auditEventCount),
        detail.hostRoleDesc ? `主機角色：${detail.hostRoleDesc}` : null
    ], { className: 'lf-entity-head__facts' });
    if (facts) body.appendChild(facts);
    if (detail.riskReview) {
        const review = document.createElement('div');
        review.className = 'alert alert-warning small';
        review.textContent = detail.riskReview.reason;
        body.appendChild(review);
        const history = document.createElement('details');
        const label = document.createElement('summary');
        label.textContent = `原始歷史判定（${detail.riskReview.originalRiskLevel}）；以下敘事已被修訂，不能作現行佐證`;
        history.appendChild(label);
        const oldText = document.createElement('p');
        oldText.className = 'lf-text-meta';
        oldText.textContent = [aiPlainText(detail.riskReview.originalHeadline), aiPlainText(detail.riskReview.originalSummary)].filter(Boolean).join('；');
        history.appendChild(oldText);
        body.appendChild(history);
    }

    if (aiBlock) body.appendChild(aiBlock);

    // docs/archive/HISTORY.md #11：SiteHidden 模式下部分問題被全站顯示設定隱藏時要明講，
    // 否則使用者會誤以為「風險等級判定的依據」就是眼前看到的這些問題
    if (detail.hiddenIssueCount > 0) {
        const hiddenNote = document.createElement('div');
        hiddenNote.className = 'lf-text-meta mt-2';
        hiddenNote.textContent =
            `另有 ${detail.hiddenIssueCount} 項問題已依全站顯示設定隱藏；風險等級以完整資料判定，不受此設定影響。`;
        body.appendChild(hiddenNote);
    }

    card.appendChild(body);
    container.replaceChildren(card);
}

/**
 * 表格欄位定義（docs/archive/HISTORY.md #7；docs/archive/FEEDBACK-3-PLAN.md #5 欄位合併；
 * docs/archive/FEEDBACK-4-PLAN.md §1 再改版：勾選併入「處理狀態」欄右上角）：
 * 原本「來源/Event」「次數」「嚴重度」「時段」「說明」五欄各自為政，keyDetails
 * （4703 這類事件動輒數百字的帳號/IP 彙總）把其餘欄壓成逐字直排。合併為單一
 * 「問題」欄（issueCell），趨勢與處理狀態維持獨立欄——使用者要看得到「這個問題
 * 正在惡化」與「誰在處理」，這兩者不適合塞進合併欄。
 * 勾選框是最左邊獨立的一欄：右側面板打開時表格變窄，靠右的勾選框會跟著左移，要勾第二個就按空了。
 * 沒有處理權限的人整欄不出現。sectionIssues 是這張表要渲染的那批問題（全選 checkbox 的作用範圍）。
 */
function issueColumns(sectionIssues) {
    // 同一張卡片內的各類別表共用欄寬（容器帶 lf-table-aligned）：「問題」是吸收欄，趨勢與處理狀態固定寬
    const statusColumn = {
        title: '處理狀態',
        className: 'lf-status-cell lf-col-w-md',
        render: i => statusCell(i)
    };
    const pickColumns = currentDetail.canHandle
        ? [{
            title: '選取', className: 'lf-pick-cell',
            renderHeader: () => selectAllCheckbox(sectionIssues),
            render: i => selectCheckbox(i, sectionIssues)
        }]
        : [];

    return [
        ...pickColumns,
        // 展開箭頭放在「問題」欄最前面（renderTable 的 caretColumn）
        { title: '問題', render: i => issueCell(i) },
        { title: '趨勢', className: 'lf-trend-cell lf-col-w-lg', render: i => trendCell(i.trendText) },
        statusColumn
    ];
}

/**
 * 「處理狀態」欄內容：statusControl 的狀態文字／快速動作，加上案件與單號。
 * 批次套用允許覆蓋任何問題的狀態（後端 SetIssueStatusBatch 不區分），
 * 前端沒理由把「預設不處理」「已知雜訊（自動）」擋在批次選取之外。
 */
function statusCell(issue) {
    const wrap = document.createElement('div');
    wrap.className = 'lf-status-cell__wrap';

    wrap.appendChild(statusControl(issue));
    // 案件徽章（docs/archive/FEEDBACK-10-PLAN.md §6）：「誰在處理」是處理狀態資訊，放這一欄
    // 才和狀態文字、預計完成日在一起——原本掛在「問題」欄，跟問題本身的識別資訊混雜
    if (issue.caseHandlerName) wrap.appendChild(caseBadge(issue));
    // 交辦單單號（回饋第 47 輪 D-2c）：案件掛在哪張單上是「誰在處理」的下一個問題，
    // 徽章旁附一個單號連結直接進交辦單詳情；沒有單（舊案件未整併）時整個不出現
    if (issue.workOrderId) wrap.appendChild(workOrderBadge(issue.workOrderId));
    // 先前處理過（docs/archive/FEEDBACK-5-PLAN.md §4）：canHandle 與否都顯示——唯讀角色
    // 同樣需要參考上次怎麼解的，不是只有能操作的人才看得到
    if (issue.hasPriorHandling) wrap.appendChild(priorHandlingTrigger(issue));

    return wrap;
}

/**
 * 「先前處理」按鈕（docs/archive/FEEDBACK-5-PLAN.md §4）：這個問題簽章之前結案過，
 * 點開 modal 看上次案件摘要＋逐日結案標記（只含結案類，處理中／未處理的歷史不列入）。
 */
function priorHandlingTrigger(issue) {
    const trigger = button('先前處理', { icon: 'journal-text', opens: 'dialog', title: '這個問題之前結案過，點開看上次怎麼處理的' });
    trigger.classList.add('lf-no-print', 'mt-1');

    trigger.addEventListener('click', async event => {
        event.stopPropagation();
        const restore = withBusy(trigger, '載入中');
        let history;
        try {
            history = await api.get(
                `/api/records/${hostId}/${date}/handling/issue-history?issueKey=${encodeURIComponent(issue.issueKey)}`);
        } catch {
            return;   // 錯誤已由 api.js 顯示
        } finally {
            restore();   // 先還原再開視窗：停用中的按鈕留不住焦點，視窗關閉後就回不來
        }
        showDetailModal({
            title: `先前處理（${issue.sourceEventLabel}）`,
            body: issueHistoryBody(history),
            size: 'modal-lg'
        });
    });

    return trigger;
}

/** modal 內容：已結案案件摘要（較接近「上次怎麼解的」）＋逐日結案標記，兩者可能重疊，分開呈現不強行去重 */
function issueHistoryBody(history) {
    const wrap = document.createElement('div');

    if (history.cases.length > 0) {
        const heading = document.createElement('h6');
        heading.textContent = '上次交辦';
        wrap.appendChild(heading);
        for (const c of history.cases) wrap.appendChild(issueHistoryCaseItem(c));
    }

    if (history.entries.length > 0) {
        const heading = document.createElement('h6');
        heading.className = history.cases.length > 0 ? 'mt-3' : '';
        heading.textContent = '逐日結案標記';
        wrap.appendChild(heading);
        for (const entry of history.entries) wrap.appendChild(issueHistoryEntryItem(entry));
    }

    if (history.cases.length === 0 && history.entries.length === 0) {
        renderEmpty(wrap, { title: '查無先前處理紀錄', hint: '此問題在此主機過去未曾有結案或處理歷程。' });
    }

    return wrap;
}

function issueHistoryCaseItem(c) {
    const item = document.createElement('div');
    item.className = 'border-start border-3 ps-3 pb-3 mb-1';

    const head = document.createElement('div');
    head.className = 'd-flex align-items-center gap-2 flex-wrap';

    const status = document.createElement('span');
    status.className = `lf-badge lf-badge--${statusVariant(c.status)}`;
    status.textContent = c.statusText;
    head.appendChild(status);

    const summary = document.createElement('span');
    summary.className = 'small';
    summary.textContent = c.handlerName
        ? `由 ${c.handlerName} 處理，${c.firstLinkedDate}～${c.lastLinkedDate}，${c.closedAt} 結案`
        : `${c.firstLinkedDate}～${c.lastLinkedDate}，${c.closedAt} 結案`;
    head.appendChild(summary);

    item.appendChild(head);

    if (c.note) {
        const note = document.createElement('div');
        note.className = 'lf-text-meta mt-1';
        note.textContent = c.note;
        item.appendChild(note);
    }

    return item;
}

function issueHistoryEntryItem(entry) {
    const item = document.createElement('div');
    item.className = 'border-start border-3 ps-3 pb-3 mb-1';

    const head = document.createElement('div');
    head.className = 'd-flex align-items-center gap-2 flex-wrap';

    const status = document.createElement('span');
    status.className = `lf-badge lf-badge--${statusVariant(entry.status)}`;
    status.textContent = entry.statusText;
    head.appendChild(status);

    const date = document.createElement('span');
    date.className = 'lf-text-meta';
    date.textContent = `${entry.date}　${formatUserName(entry.actorDisplayName, entry.actorAccount)}${entry.fromCase ? '（交辦逐日同步）' : ''}`;
    head.appendChild(date);

    item.appendChild(head);

    if (entry.note) {
        const note = document.createElement('div');
        note.className = 'lf-text-meta mt-1';
        note.textContent = entry.note;
        item.appendChild(note);
    }

    return item;
}

function selectCheckbox(issue, sectionIssues) {
    const check = document.createElement('input');
    check.type = 'checkbox';
    check.className = 'form-check-input lf-no-print';
    check.dataset.issueKey = issue.issueKey;
    check.checked = selectedIssueKeys.has(issue.issueKey);

    // 別人的案件正在處理的問題不給動（docs/archive/FEEDBACK-10-PLAN.md §8）：兩個人同時標同一個
    // 問題，後標的會蓋掉先標的。要換人處理走「指派」的改派流程，不從狀態標記側繞過去
    // （後端 IssueHandlingCommandService 另有一道拒絕，前端只是不讓人白按）
    if (isHandledByOthers(issue)) {
        check.disabled = true;

        // tooltip 必須掛在**非 disabled** 的外層（體檢 M4）：瀏覽器不對 disabled 元素派送
        // 滑鼠事件，title 寫在 checkbox 上永遠不會出現——使用者看到的就是一個勾不動、
        // 也沒有解釋的 checkbox。文案本身沒問題，問題只在掛載點。
        const reason = `此問題已在 ${formatUserName(issue.caseHandlerName, issue.caseHandlerAccount)} 的交辦單處理中，如需接手請由管理者改派`;
        const lock = document.createElement('span');
        lock.className = 'lf-no-print';
        lock.title = reason;
        // 螢幕閱讀器讀不到 title 以外的線索——disabled checkbox 只會被唸成「已停用」，
        // 不會說明為什麼
        lock.setAttribute('aria-label', reason);
        lock.appendChild(check);
        return lock;
    }

    // 名稱帶問題：上下排時右側沒有面板，報讀也不必每一列先聽完同一句說明
    check.title = `勾選 ${issue.sourceEventLabel}`;
    check.setAttribute('aria-label', check.title);

    check.addEventListener('click', event => event.stopPropagation());
    check.addEventListener('change', () => {
        if (check.checked) selectedIssueKeys.add(issue.issueKey);
        else selectedIssueKeys.delete(issue.issueKey);
        if (check.checked) expandSideRailForSelection(check);
        refreshRailSelectionSummary();
        refreshSelection();

        const headerCheck = check.closest('table')?.querySelector('thead input[type="checkbox"]');
        if (headerCheck) syncSelectAllCheckbox(headerCheck, sectionIssues);
    });

    // 底部那一列在 HTML 裡隔著整張表：鍵盤勾完按一次 Tab 就要到得了面板。樣式表只在這一列有勾選時才放進 Tab 順序
    const go = button('去處理', { variant: 'outline-primary', className: 'lf-pick-cell__go visually-hidden-focusable lf-no-print', onClick: goToHandling });
    go.setAttribute('aria-label', '去處理已勾選的問題');
    go.dataset.lfRowName = 'off';
    const cell = document.createDocumentFragment();
    cell.append(check, go);
    return cell;
}

/** 表頭全選 checkbox：勾/取消當前這張表（分節或收合區塊）目前顯示的列——批次套用的常見手勢 */
function selectAllCheckbox(sectionIssues) {
    const check = document.createElement('input');
    check.type = 'checkbox';
    check.className = 'form-check-input lf-no-print';
    check.title = '勾選／取消勾選這批問題';
    syncSelectAllCheckbox(check, sectionIssues);

    check.addEventListener('click', event => event.stopPropagation());
    check.addEventListener('change', () => {
        // 全選跳過他人案件處理中的問題（§8）——那些列的 checkbox 是 disabled，
        // 全選若把它們也加進來，送出時會被後端整批拒絕
        for (const issue of selectableIssues(sectionIssues)) {
            if (check.checked) selectedIssueKeys.add(issue.issueKey);
            else selectedIssueKeys.delete(issue.issueKey);
        }

        const table = check.closest('table');
        if (table) {
            for (const rowCheck of table.querySelectorAll('tbody input[type="checkbox"][data-issue-key]:not(:disabled)')) {
                rowCheck.checked = check.checked;
            }
        }
        refreshRailSelectionSummary();
        refreshSelection();
        if (check.checked) expandSideRailForSelection(check);
    });

    return check;
}

/** 可被批次套用的問題（§8）：他人案件處理中的排除在外 */
function selectableIssues(issues) {
    return issues.filter(i => !isHandledByOthers(i));
}

function syncSelectAllCheckbox(check, sectionIssues) {
    // 母體是「可勾選的列」而非整批（§8）：否則有他人案件的分節永遠停在 indeterminate，
    // 全選看起來像壞掉
    const selectable = selectableIssues(sectionIssues);
    const selectedCount = selectable.filter(i => selectedIssueKeys.has(i.issueKey)).length;
    check.disabled = selectable.length === 0;
    check.checked = selectedCount > 0 && selectedCount === selectable.length;
    check.indeterminate = selectedCount > 0 && selectedCount < selectable.length;
}

function severityNeutralBadge(text) {
    const span = document.createElement('span');
    span.className = 'lf-badge lf-badge--neutral';
    span.textContent = text;
    return span;
}

/**
 * 問題層級處理狀態顯示（方案 B，§5.1 D-1 #2/#3；#7 拆欄後這裡只管「處理狀態」欄，
 * 勾選移到獨立的「選取」欄，見 selectCheckbox）。四條路徑：
 *   1. 無 Handle 能力 → 唯讀徽章
 *   2. 未列入未處理計算的等級且從未標記過 → 「預設不處理」＋確認不處理／調回未處理
 *   3. 從未標記過但同主機同簽章有已知雜訊記憶 → 「已知雜訊（自動）」＋調回未處理
 *   4. 其餘（含明確 open 與已結案）→ 狀態文字＋預計完成日
 */
function statusControl(issue) {
    // 他人案件處理中：一律唯讀呈現（§8），不給「確認不處理」「調回未處理」這些動作按鈕——
    // 那會繞過批次套用直接改到別人正在處理的問題
    if (isHandledByOthers(issue)) {
        return severityNeutralBadge(issue.handlingStatusText || '處理中');
    }

    if (!currentDetail.canHandle) {
        if (issue.handlingStatus === 'open' || (!issue.handlingStatus && !issue.isDefaultUnhandled && !issue.isAutoNoise))
            return document.createTextNode('未處理');
        if (issue.isDefaultUnhandled) return defaultUnhandledBadge();
        if (issue.isAutoNoise) return severityNeutralBadge('已知雜訊（自動）');
        return severityNeutralBadge(issue.handlingStatusText);
    }

    if (issue.isDefaultUnhandled) return defaultUnhandledControl(issue);
    if (issue.isAutoNoise) return autoNoiseControl(issue);
    return statusLabel(issue);
}

function defaultUnhandledBadge() {
    const badge = severityNeutralBadge('預設不處理');
    badge.title = '依設定，這個嚴重度不列入未處理';
    return badge;
}

/** 低風險預設不處理（§5.1 D-1 #2）：推導不落盤，使用者可確認或調回未處理 */
function defaultUnhandledControl(issue) {
    const wrap = document.createElement('div');
    wrap.className = 'lf-issue-status__actions';

    wrap.appendChild(defaultUnhandledBadge());

    // 「不處理」一律要理由（與處理表單、交辦單回覆同一條必填規則），預設不處理的確認也不例外
    const confirmBtn = smallActionButton('確認不處理', async () => {
        const reason = await confirmActionWithReason({
            title: '確認不處理？',
            message: '這個問題會標為「不處理」，請留下理由供日後回頭確認判斷依據。',
            reasonLabel: '不處理的理由（必填）',
            confirmText: '確認不處理',
            confirmVariant: 'primary'
        });
        if (reason) await setIssueStatus(issue, 'wont_fix', wrap, { note: reason });
    });
    const reopenBtn = smallActionButton('調回未處理', () => setIssueStatus(issue, 'open', wrap, { forgetNoise: false }));
    wrap.append(confirmBtn, reopenBtn);
    return wrap;
}

/** 已知雜訊記憶自動判讀（§5.1 D-1 #3）：同主機同簽章之前標過已知雜訊，這次自動顯示 */
function autoNoiseControl(issue) {
    const wrap = document.createElement('div');
    wrap.className = 'lf-issue-status__actions';

    const badge = severityNeutralBadge('已知雜訊（自動）');
    badge.title = issue.noiseNote
        ? `依記憶自動判讀：${issue.noiseNote}`
        : '同主機同簽章先前標記過已知雜訊，本次自動套用同樣判讀';
    wrap.appendChild(badge);

    const reopenBtn = smallActionButton('調回未處理', async () => {
        // 兩個對話框各自誠實：第一個的「取消」是真的取消整個動作；第二個是獨立的是非題，
        // 兩顆鈕是「刪除記憶／不刪除記憶」，Esc 或右上角關閉（null）＝整個動作不做
        const proceed = await confirmAction({
            title: '調回未處理',
            message: `將「${issue.sourceEventLabel}」標為未處理。`,
            confirmText: '調回未處理',
            confirmVariant: 'primary'
        });
        if (!proceed) return;

        const forget = await confirmAction({
            title: '是否同時刪除已知雜訊記憶？',
            message: '刪除後，同主機同簽章之後不會再自動判讀成雜訊，需要重新標記；' +
                '不刪除的話，下次出現這個問題仍會自動判讀成已知雜訊。' +
                (issue.noiseNote ? `（記憶備註：${issue.noiseNote}）` : ''),
            confirmText: '刪除記憶',
            cancelText: '不刪除記憶',
            confirmVariant: 'danger'
        });
        if (forget === null) return;
        await setIssueStatus(issue, 'open', wrap, { forgetNoise: forget });
    });
    wrap.appendChild(reopenBtn);
    return wrap;
}

function smallActionButton(text, onClick) {
    return button(text, { onClick: event => { event.stopPropagation(); onClick(); } });
}

/**
 * 狀態文字＋預計完成日（#7 拆欄後取代原本的 checkboxControl）：勾選已移到獨立的
 * 「選取」欄（見 selectCheckbox），這裡純顯示——狀態改到右側「處理狀態」區塊填一次，
 * 套用到全部勾選的問題（見 handling-panel.js 的 refreshSelection/batch 提交）。
 */
function statusLabel(issue) {
    const wrap = document.createElement('div');
    wrap.className = 'lf-issue-status';

    const hasStatus = issue.handlingStatus && issue.handlingStatus !== 'open';

    const label = document.createElement('div');
    label.textContent = hasStatus ? issue.handlingStatusText : '未處理';
    wrap.appendChild(label);

    if (issue.handlingStatus === 'in_progress' && issue.dueDate) {
        // yyyy-MM-dd 字串比大小即日期先後（本地日期字串，見 handling-panel 快速鈕的組法）
        const isOverdue = issue.dueDate < todayLocal();

        const due = document.createElement('div');
        due.className = `lf-issue-status__due ${isOverdue ? 'lf-text-alert' : 'lf-text-meta'}`;
        due.textContent = `${isOverdue ? '逾期' : '預計'} ${issue.dueDate.slice(5)}`;
        wrap.appendChild(due);
    }

    // 觀察中／觀察到期（docs/archive/FEEDBACK-8-PLAN.md #4）：DueDate 在此狀態下代表「觀察至」，
    // 到期後問題仍在發生，比照逾期用紅字提醒（不是新告警機制，是既有逾期通道的延伸）
    if (issue.handlingStatus === 'observing' && issue.dueDate) {
        const isExpired = issue.dueDate < todayLocal();

        const observe = document.createElement('div');
        observe.className = `lf-issue-status__due ${isExpired ? 'lf-text-alert' : 'lf-text-meta'}`;
        if (isExpired) {
            observe.textContent = `觀察到期 ${issue.dueDate.slice(5)}，問題仍在發生`;
        } else {
            const remainingDays = Math.round((new Date(issue.dueDate) - new Date(todayLocal())) / 86400000);
            observe.textContent = `觀察至 ${issue.dueDate.slice(5)}（剩 ${remainingDays} 天）`;
        }
        wrap.appendChild(observe);
    }

    return wrap;
}

/**
 * 送出問題狀態變更。wrap 是目前顯示在表格「處理」欄的控制項節點——
 * 成功後重新取回這個問題目前的狀態（含後端算好的低風險預設／已知雜訊自動判讀旗標），
 * 就地替換 wrap，不整頁重載；也不能只拿 PUT 的回應自己猜這兩個旗標，
 * 那套推導邏輯只在後端算一次（單一事實來源），前端用哪個值必須問後端要。
 */
async function setIssueStatus(issue, status, wrap, extra = {}) {
    let result;
    try {
        result = await api.put(`/api/records/${hostId}/${date}/handling/issues`, {
            issueKey: issue.issueKey,
            status,
            note: extra.note ?? null,
            forgetNoise: !!extra.forgetNoise
        });
    } catch {
        return;   // api.js 已顯示錯誤訊息，不再重複 toast
    }

    try {
        const fresh = await api.get(`/api/records/${hostId}/${date}`, { silent: true });
        const updated = fresh.topIssues.find(i => i.issueKey === issue.issueKey);
        if (updated) Object.assign(issue, updated);
        if (extra.note !== undefined) issue._localNote = extra.note;

        wrap.replaceWith(statusControl(issue));
        renderProgress();
        renderSeverityFilter(currentDetail);
        renderScopeFilter(currentDetail);

        // 案件同步提示（docs/archive/FEEDBACK-4-PLAN.md §2）：這個問題有進行中案件時，這次標記
        // 也會連動到案件涵蓋的其他日子，提示使用者「不是只改了眼前這一列」
        const caseNote = result?.caseSyncedDayCount > 0 ? `（已同步交辦涵蓋的 ${result.caseSyncedDayCount} 天）` : '';
        const closedOrders = closedOrderNotice(result?.closedWorkOrders);
        toast((status ? `已標為「${issue.handlingStatusText || '未處理'}」` : '已清除處理標記') + caseNote + closedOrders.text, 'success',
            closedOrders.text ? CLOSED_ORDER_NOTICE_DELAY : undefined, { link: closedOrders.link });
    } catch {
        // 標記已成立，失敗的是 silent 的重新取回：api.js 沒出過訊息，這裡要自己講
        toast('已更新，但重新載入狀態失敗，請重新整理頁面', 'warning');
    }
}

/**
 * 批次標「已知雜訊」後的治本提議：勾選的問題中有命中規則的，提議把那些規則在本主機抑制；
 * 未命中規則的（Other 類）改提議簽章抑制（回饋十五輪 C-3，取代過去的靜默不提議——A1 指出
 * 的核心缺口是這類問題過去完全沒有抑制掛載點，現在補上了，批次提議也該跟著涵蓋）。
 */
async function offerBatchSuppression(issueKeys) {
    if (!canMaintainRules || !currentDetail) return;

    const keys = new Set(issueKeys);
    const flagged = currentDetail.topIssues.filter(i => keys.has(i.issueKey) && !i.suppressed);
    const ruleIds = [...new Set(flagged.filter(i => i.ruleId).map(i => i.ruleId))];
    const signatureIssues = flagged.filter(i => !i.ruleId);

    if (ruleIds.length === 0 && signatureIssues.length === 0) return;

    // 純 Other 類（無規則可抑制）：改提議簽章抑制，不再靜默不提議
    if (ruleIds.length === 0) {
        const ok = await confirmAction({
            title: '一併建立簽章抑制？',
            message: `已標為已知雜訊。這 ${signatureIssues.length} 個問題未命中任何規則，` +
                `要不要改用簽章抑制在本主機（${currentDetail.hostName}）關閉這些訊號的通知？` +
                '抑制後不再拉高風險、不再進報告（事件仍照常紀錄）。',
            confirmText: '建立抑制',
            confirmVariant: 'primary'
        });
        if (!ok) return;

        const { failed, existing } = await createSignatureSuppressions(signatureIssues);
        const created = signatureIssues.length - failed - existing.length;
        if (failed > 0) toast(`部分簽章抑制建立失敗（${failed}/${signatureIssues.length}），可到「規則維護」手動設定`, 'warning');
        else if (created > 0) toast(`已建立 ${created} 條簽章抑制`, 'success');
        toastUnchangedSuppressions(existing);
        return;
    }

    const message = signatureIssues.length > 0
        ? `已標為已知雜訊。要不要在本主機（${currentDetail.hostName}）抑制命中的 ${ruleIds.length} 條規則` +
          `（${ruleIds.join('、')}），並對另外 ${signatureIssues.length} 個未命中規則的問題建立簽章抑制？` +
          '抑制後這些訊號不再拉高風險、不再進報告（事件仍照常紀錄）。'
        : `已標為已知雜訊。要不要在本主機（${currentDetail.hostName}）抑制命中的 ${ruleIds.length} 條規則` +
          `（${ruleIds.join('、')}）？抑制後這些訊號不再拉高風險、不再進報告（事件仍照常紀錄）。`;

    const ok = await confirmAction({
        title: '一併建立抑制規則？',
        message,
        confirmText: '建立抑制',
        confirmVariant: 'primary'
    });
    if (!ok) return;

    let failed = 0;
    // 已經有抑制的不取代、不詢問：這裡固定建立沒有期限的，覆蓋就把有期限的變成永久
    const existing = [];
    for (const ruleId of ruleIds) {
        try {
            const blocked = await submitSuppression(`/api/rules/${encodeURIComponent(ruleId)}/suppressions`, {
                host: currentDetail.hostName,
                reason: '詳情頁批次標記已知雜訊',
                days: null
            });
            if (blocked !== null) existing.push({ label: ruleId, old: blocked.old });
        } catch {
            failed++;
        }
    }
    if (signatureIssues.length > 0) {
        const signatures = await createSignatureSuppressions(signatureIssues);
        failed += signatures.failed;
        existing.push(...signatures.existing);
    }

    const total = ruleIds.length + signatureIssues.length;
    const created = total - failed - existing.length;
    if (failed > 0) toast(`部分抑制設定建立失敗（${failed}/${total}），可到「規則維護」手動設定`, 'warning');
    else if (created > 0) toast(`已建立 ${created} 條抑制設定`, 'success');
    toastUnchangedSuppressions(existing);
}

/** 捷徑遇到已經有的抑制：逐筆說出原因與期限，沒有更動 */
function toastUnchangedSuppressions(existing) {
    for (const { label, old } of existing) toast(`${label}：${existingSuppressionText(old)}沒有更動。`, 'info');
}

/** 對未命中規則的問題建立簽章抑制：issue.issueKey 與後端 IssueSignatureKey.For 同一套算法，
 * 直接送出即可，不需要前端自己組鍵。回傳失敗筆數與已經有抑制的項目，供呼叫端彙整 toast。 */
async function createSignatureSuppressions(issues) {
    let failed = 0;
    const existing = [];
    for (const issue of issues) {
        try {
            const blocked = await submitSuppression('/api/suppressions', {
                targetType: 'Signature',
                signatureKey: issue.issueKey,
                targetLabel: issue.sourceEventLabel,
                platform: currentDetail.hostOs,
                host: currentDetail.hostName,
                reason: '詳情頁批次標記已知雜訊',
                days: null
            });
            if (blocked !== null) existing.push({ label: issue.sourceEventLabel, old: blocked.old });
        } catch {
            failed++;
        }
    }
    return { failed, existing };
}

/**
 * 未處理判定（含明確 open 或從沒標記過、且不是低風險預設不處理／已知雜訊自動判讀的問題）：
 * renderProgress 的三段計數器與 renderIssues 的排序共用同一份判斷（D2/D3），
 * 避免計數器說的「未處理」跟畫面上排在最前面的列對不起來。
 */
function isUnresolvedIssue(issue) {
    return issue.handlingStatus === 'open' ||
        (!issue.handlingStatus && !issue.isDefaultUnhandled && !issue.isAutoNoise);
}

function isInProgressIssue(issue) {
    // 觀察中一併算「還在進行」（docs/archive/FEEDBACK-10-PLAN.md §8 體檢）：它是非結案類，
    // 日層級推導本來就把它視同處理中（docs/archive/FEEDBACK-8-PLAN.md #4）。
    // 少了它，觀察中的問題在「全部」範圍會被排進已完成那一層——標籤與內容不符。
    // escalated（回饋十八輪批次G）同理：上報中＝有人在管、還沒有結論。
    return issue.handlingStatus === 'in_progress' || issue.handlingStatus === 'observing' ||
        issue.handlingStatus === 'escalated';
}

/**
 * 重點問題旁的計數器：「處理中／未處理」兩段，回答「還剩幾件要動手」。
 *   處理中＝見 isInProgressIssue
 *   未處理＝見 isUnresolvedIssue
 * 已結案幾項由右側面板寫（N/M 已結案），這裡不另算。不處理／誤報／已知雜訊／預設不處理是
 * 「已經有結論」，兩段都不計；靜音中的問題與面板同樣不計。任一段為 0 時省略。
 * 從 currentDetail.topIssues 現算，每次任何一項狀態變動後呼叫，不依賴後端往返。
 */
function renderProgress() {
    const el = document.getElementById('detail-progress');
    if (!el || !currentDetail) return;

    const issues = currentDetail.topIssues.filter(i => !i.isMuted);
    const inProgress = issues.filter(isInProgressIssue).length;
    const unhandled = issues.filter(isUnresolvedIssue).length;

    const parts = [];
    if (inProgress > 0) parts.push(`處理中 ${inProgress}`);
    if (unhandled > 0) parts.push(`未處理 ${unhandled}`);
    el.textContent = parts.join('／');
}

/** 下鑽帶入的類別（§8.4）：從儀表板分類卡或查詢頁篩著類別點進來時，網址會帶 categories */
function highlightedCategories() {
    const csv = new URLSearchParams(location.search).get('categories');
    return new Set(csv ? csv.split(',') : []);
}

/**
 * 目前篩選後仍可見的問題（docs/archive/HISTORY.md #4）：詢問 AI 下拉與嚴重度／顯示範圍
 * 切換時共用同一份判斷，避免多處篩選邏輯各自維護後兜不起來。
 * 嚴重度與顯示範圍（§8）是 AND 關係——兩個條件都通過才看得到。
 */
/** 「全部」範圍的排序層級：未處理 0、處理中 1、其餘（已有結論）2 */
function issueRank(issue) {
    return isUnresolvedIssue(issue) ? 0 : (isInProgressIssue(issue) ? 1 : 2);
}

/**
 * 管理者顯示設定允許的嚴重度（回饋二十輪 L）。與使用者自己的篩選（activeSeverities）
 * 是兩件事：被管理者隱藏的層級不該長出篩選鈕、也不該算進「另有 N 項未顯示」——
 * 那句提示講的是「你自己篩掉的」，管理者隱藏的部分由 hiddenIssueCount 那句負責交代。
 * 取不到設定時退回全部允許（getDisplaySettings 本身已對失敗降級）。
 */
function allowedSeverities() {
    return new Set(currentDisplaySettings?.visibleSeverities ?? SEVERITY_ORDER);
}

/**
 * 清單重繪的單一出口（嚴重度篩選、顯示範圍、重載都經 renderIssues）：取消不在目前可見清單內的勾選。
 * 送出對象必須等於畫面上看得到的對象——否則「套用到 3 個問題」會改到使用者已經篩掉、看不到的問題。
 * 有取消時同步側軌摘要並請面板說明一次；回傳取消的數量。
 */
function pruneHiddenSelection() {
    if (selectedIssueKeys.size === 0) return 0;
    const visible = new Set(visibleTopIssues().map(issue => issue.issueKey));
    let pruned = 0;
    for (const key of [...selectedIssueKeys]) {
        if (!visible.has(key)) {
            selectedIssueKeys.delete(key);
            pruned++;
        }
    }
    if (pruned > 0) {
        refreshRailSelectionSummary();
        refreshSelection({ prunedCount: pruned });
    }
    return pruned;
}

function visibleTopIssues() {
    const allowed = allowedSeverities();
    return currentDetail.topIssues.filter(i => allowed.has(i.severity) && activeSeverities.has(i.severity) && inCurrentScope(i));
}

/**
 * 計算符合條件的問題筆數（契約 §1、§2、§3 共用）。
 * @param {Array} issues 問題清單（通常為 detail.topIssues）
 * @param {object} opts
 *   severity: 指定單一嚴重度字串；若為 null 則取 activeSeverities
 *   scoped: 是否套用目前顯示範圍（inCurrentScope）
 */
function countIssues(issues, { severity = null, scoped = true, scopeValue = null } = {}) {
    const allowed = allowedSeverities();
    const buckets = scopeValue
        ? (SCOPE_OPTIONS.find(o => o.value === scopeValue) ?? SCOPE_OPTIONS[0]).buckets
        : null;
    return issues.filter(i => {
        if (!allowed.has(i.severity)) return false;
        if (severity !== null ? i.severity !== severity : !activeSeverities.has(i.severity)) return false;
        if (buckets) return buckets.includes(issueBucket(i));
        return !scoped || inCurrentScope(i);
    }).length;
}

/**
 * 找出「切過去真的看得到」的顯示範圍。預設不處理的低嚴重度問題落在 done 桶，
 * 「待處理」的桶不含 done——直接寫死切到 pending 會切了還是空的。
 * 回傳 null 代表沒有任何範圍看得到（不該出現捷徑按鈕）。
 */
function scopeThatReveals(issues) {
    return SCOPE_OPTIONS.find(o => o.value !== currentScope &&
        countIssues(issues, { scopeValue: o.value }) > 0) ?? null;
}

/**
 * 切換顯示範圍並連動重新渲染問題清單、嚴重度篩選鈕與顯示範圍下拉。
 */
function changeScope(newScope) {
    currentScope = newScope;
    renderIssues(currentDetail);
    renderSeverityFilter(currentDetail);
    renderScopeFilter(currentDetail);
}

/**
 * 顯示範圍下拉（docs/archive/FEEDBACK-10-PLAN.md §8）：選項附上該範圍實際會顯示的問題數，
 * 切之前就知道會多／少幾列。**狀態不持久化**——每次進頁回到「待處理」，
 * 與「已結案收合」同一個誠實預設的原則（上次的篩選不該悄悄決定這次看到什麼）。
 */
function renderScopeFilter(detail) {
    const select = document.getElementById('detail-scope');
    if (!select) return;

    // 只算嚴重度篩選後的問題：下拉顯示的數字要與切過去之後真正看得到的列數一致
    const allowed = allowedSeverities();
    const bySeverity = detail.topIssues.filter(i => allowed.has(i.severity) && activeSeverities.has(i.severity));
    const counts = { pending: 0, mine: 0, others: 0, done: 0 };
    for (const issue of bySeverity) counts[issueBucket(issue)]++;

    select.replaceChildren();
    for (const option of SCOPE_OPTIONS) {
        const count = option.buckets.reduce((sum, bucket) => sum + counts[bucket], 0);
        const el = document.createElement('option');
        el.value = option.value;
        el.textContent = `${option.label}（${count}）`;
        el.selected = option.value === currentScope;
        select.appendChild(el);
    }

    // 沒有任何他人處理中或已完成的問題時，「待處理」與「全部」看到的東西完全一樣——
    // 下拉仍保留（選項數固定比較好預期），但預設值不需要使用者操心
    select.onchange = () => changeScope(select.value);
}

/**
 * 嚴重度篩選鈕：點選即重繪（免按查詢，比照儀表板期間鈕）。
 * 用 btn-group + active 沿用既有視覺語言，不另造樣式。
 */
function renderSeverityFilter(detail) {
    const container = document.getElementById('detail-severity-filter');
    if (!container) return;

    // 只列出管理者顯示設定允許且當日實際存在的嚴重度，避免出現點了也沒東西的空鈕。
    // 某嚴重度在目前顯示範圍下筆數為 0，但在未套範圍時筆數大於 0 時，該按鈕仍要顯示（計數顯示 0）。
    // 完全不存在該嚴重度的問題時，維持現行行為（按鈕不出現）。
    const allowed = allowedSeverities();
    const present = SEVERITY_ORDER.filter(s => allowed.has(s) && detail.topIssues.some(i => i.severity === s));
    if (present.length <= 1) {
        container.replaceChildren();
        return;
    }

    container.replaceChildren();
    for (const severity of present) {
        const count = countIssues(detail.topIssues, { severity, scoped: true });
        const btn = button(`${severityName(severity)} ${count}`, { size: '' });
        btn.classList.toggle('active', activeSeverities.has(severity));
        btn.setAttribute('aria-pressed', String(activeSeverities.has(severity)));
        btn.addEventListener('click', () => {
            if (activeSeverities.has(severity)) activeSeverities.delete(severity);
            else activeSeverities.add(severity);
            btn.classList.toggle('active');
            btn.setAttribute('aria-pressed', String(activeSeverities.has(severity)));
            renderIssues(currentDetail);
            // 顯示範圍下拉的數量是「嚴重度篩選後」的數量（§8），改嚴重度就要重算，
            // 否則下拉會停在舊數字、與實際看到的列數對不起來
            renderScopeFilter(currentDetail);
                });
        container.appendChild(btn);
    }
}

/**
 * 處理人被帶到風險日詳情時，點出「這些問題其實是某張交辦單的一部分」——
 * 到我的交辦可以一次回覆同一張單的所有主機，不必逐日逐主機處理。
 * workOrderId 是該問題進行中案件所屬的交辦單（RecordDetailQueryService 以 openCase.WorkOrderId 填入）。
 */
function renderWorkOrderHint(detail, container) {
    const myIssues = detail.topIssues.filter(i => i.caseHandlerId === currentUserId && i.workOrderId != null);
    if (myIssues.length === 0) return;

    const orderIds = [...new Set(myIssues.map(i => i.workOrderId))];
    const shown = orderIds.slice(0, 3);
    let orderText = shown.map(id => `#${id}`).join('、');
    if (orderIds.length > 3) {
        orderText += ` 等 ${orderIds.length} 張`;
    }

    const hintEl = document.createElement('div');
    hintEl.className = 'lf-hint p-3 border-bottom';
    hintEl.appendChild(icon('info-circle'));

    const span = document.createElement('span');
    span.textContent = `這一天有 ${myIssues.length} 個問題屬於你的交辦單（${orderText}）——到「我的交辦」可以一次回覆同一張單的所有主機。`;

    const link = document.createElement('a');
    link.href = appUrl(`/handlers/${currentUserId}?order=${orderIds[0]}`);
    link.textContent = '前往我的交辦';
    link.className = 'ms-1';
    span.appendChild(link);

    hintEl.appendChild(span);
    container.appendChild(hintEl);
}

/**
 * 重點問題依類別分節，對齊報告 txt 的「■【類別】重點問題 N 項」——
 * 一天常同時有硬體＋資源＋服務的問題，合併成一張平面表會讓「這項屬於哪一類」
 * 從畫面上消失，儀表板分類卡下鑽進來就對不上自己點的類別。
 * 分節順序沿用 detail.categories（CategoryAggregator：最高嚴重度 → 問題數）。
 */
function renderIssues(detail) {
    const container = document.getElementById('detail-issues');
    pruneHiddenSelection();

    if (detail.topIssues.length === 0) {
        renderEmpty(container, {
            title: '當日沒有重點問題',
            hint: '沒有任何事件簽章達到列入重點的門檻。'
        });
        return;
    }

    const highlighted = highlightedCategories();
    container.replaceChildren();

    renderWorkOrderHint(detail, container);
    renderProgress();

    let shown = 0;
    let hidden = 0;
    const allowed = allowedSeverities();

    for (const category of detail.categories) {
        const all = detail.topIssues.filter(i => i.category === category.category);
        if (all.length === 0) continue;

        // 管理者顯示設定允許的問題（排除管理者設定隱藏的嚴重度，不計入使用者篩選造成的 hidden）
        const allowedIssues = all.filter(i => allowed.has(i.severity));

        // 嚴重度與顯示範圍兩道使用者篩選（§8）：兩者都要通過才顯示，被使用者篩掉的併入底部的
        // 「另有 N 項未顯示」提示——「沒看到」與「不存在」必須分得清楚
        const issues = allowedIssues.filter(i => activeSeverities.has(i.severity) && inCurrentScope(i));
        hidden += allowedIssues.length - issues.length;
        if (issues.length === 0) continue;
        shown += issues.length;

        const section = document.createElement('section');
        section.className = 'lf-issue-group';
        section.dataset.category = category.category;   // 類型分布頁內導航的落點
        if (highlighted.has(category.category)) section.classList.add('lf-issue-group--hit');

        const header = document.createElement('div');
        header.className = `lf-issue-group__header lf-issue-group__header--${category.maxSeverity.toLowerCase()} d-flex align-items-center flex-wrap gap-2`;

        const title = document.createElement('span');
        title.className = 'fw-semibold';
        title.textContent = `【${categoryName(category.category)}】重點問題 ${issues.length} 項`;
        header.append(title, severityBadge(category.maxSeverity));
        section.appendChild(header);

        // 三個顯示範圍都平鋪、不收合（H10）。「全部」時未處理→處理中排在最前面、已完成在後（穩定排序，
        // 同一層級維持原順序）；其餘範圍維持原順序。僅風險日詳情——問題查詢清單維持既有緊急程度排序不動。
        const rows = currentScope === 'all' ? issues.slice().sort((x, y) => issueRank(x) - issueRank(y)) : issues;

        const body = document.createElement('div');
        body.className = 'lf-table-aligned';
        // 規則命中問題掛「處置參考」可展開列，讓「這問題怎麼辦」與問題本身直接對齊
        renderTable(body, { columns: issueColumns(rows), rows, rowDetail: evidencePanel, rowKey: i => i.issueKey, expandedKeys: expandedIssueKeys, caretColumn: currentDetail.canHandle ? 1 : 0 });
        const expandAll = expandAllToggle(body);
        if (expandAll) header.appendChild(expandAll);
        section.appendChild(body);

        // 「其他」類別（未命中規則）沒有逐列處置參考，改在分節末尾附上 AI 深入分析——
        // 取代舊版獨立的深入分析卡，讓分析與所屬類別至少對齊在同一個區塊
        if (category.category === 'Other') {
            const analysis = otherAnalysis(detail);
            if (analysis) section.appendChild(analysis);
        }

        container.appendChild(section);
    }

    // 全被篩掉時給明確出口，不留白畫面讓人誤以為「這天沒問題」
    if (shown === 0) {
        const unscopedCount = countIssues(detail.topIssues, { scoped: false });
        const target = unscopedCount > 0 ? scopeThatReveals(detail.topIssues) : null;
        if (target) {
            renderEmpty(container, {
                title: `已隱藏全部 ${hidden} 項`,
                hint: `有 ${unscopedCount} 項符合目前嚴重度篩選的問題不在「${currentScopeOption().label}」這個顯示範圍內。`
            });
            const btn = button(`切換為「${target.label}」`, {
                size: 'sm',
                onClick: () => changeScope(target.value)
            });
            btn.classList.add('mt-3');
            container.querySelector('.lf-empty')?.appendChild(btn);
        } else if (hidden > 0) {
            renderEmpty(container, {
                title: `已隱藏全部 ${hidden} 項`,
                hint: '目前的嚴重度篩選或顯示範圍未包含任何一項，請調整上方的篩選條件。'
            });
        } else {
            renderEmpty(container, {
                title: '當日沒有符合顯示設定的重點問題',
                hint: '當日問題已依全站顯示設定隱藏。'
            });
        }
        return;
    }

    // 有被使用者篩掉的項數在底部提示，「沒看到」與「不存在」要分得清楚（README 的核心誠實原則）
    if (hidden > 0) {
        const note = document.createElement('div');
        note.className = 'lf-text-meta px-3 py-2 border-top';
        note.textContent = `另有 ${hidden} 項因嚴重度篩選或顯示範圍未顯示。`;
        container.appendChild(note);
    }

    // 下鑽進來時直接捲到命中的第一個類別分節
    scrollToElement(container.querySelector('.lf-issue-group--hit'));
}

/**
 * 分節標頭的「全部展開／全部收合」：一次看完整個分節的佐證（入侵判讀常要比對多個事件的帳號與明細）。
 * 沒有任何可展開列的分節不出現；列被個別展開或收合後，標籤跟著目前狀態更新。
 */
function expandAllToggle(container) {
    const rows = () => [...container.querySelectorAll('tbody tr.lf-row-expandable')];
    if (rows().length === 0) return null;

    const toggle = document.createElement('button');
    toggle.type = 'button';
    toggle.className = 'lf-disclosure lf-no-print lf-issue-group__expand-all';
    toggle.appendChild(icon('chevron-down', 'lf-disclosure__icon'));
    const label = document.createElement('span');
    toggle.appendChild(label);

    const sync = () => {
        const allOpen = rows().every(tr => tr.getAttribute('aria-expanded') === 'true');
        toggle.setAttribute('aria-expanded', String(allOpen));
        label.textContent = allOpen ? '全部收合' : '全部展開';
    };
    toggle.addEventListener('click', event => {
        event.stopPropagation();
        toggleAllTableDetails(container, toggle.getAttribute('aria-expanded') !== 'true');
        sync();
    });
    // 個別列展開／收合（點列或按 Enter）之後同步標籤；事件冒泡到容器時列的狀態已更新
    container.addEventListener('click', sync);
    container.addEventListener('keydown', sync);
    sync();
    return toggle;
}

/**
 * 「問題」欄的判斷層（docs/DESIGN-SYSTEM.md §8.5）：回答「要不要處理」。
 * 由上而下：嚴重度＋標題 → 白話說明 → 已知問題 → 一行次要資訊（次數、時段、記錄檔、相異訊息數）
 * → 狀態徽章 → 帳號／來源摘要 → 「原始訊息」。佐證（處置參考、登入失敗明細、數值趨勢、
 * 殘留憑證判定、來源觀測）放在列展開的 evidencePanel，內容一字不減、列印全顯示。
 */
function issueCell(issue) {
    const wrap = document.createElement('div');
    wrap.className = 'lf-issue-cell';

    const head = document.createElement('div');
    head.className = 'lf-issue-cell__head';
    head.appendChild(severityCell(issue.severity, issue.elevatesDayRisk));
    const title = document.createElement('span');
    title.className = 'lf-text-title lf-issue-cell__title';
    title.textContent = issue.sourceEventLabel;
    head.appendChild(title);
    wrap.appendChild(head);

    // 白話說明緊接標題：第一眼就看得到「這是什麼」，不必展開列；與 knownIssue 同文只留一個
    const explanation = (issue.guidance?.explanation || '').trim();
    if (explanation) {
        const explain = document.createElement('div');
        explain.className = 'lf-issue-cell__explain';
        explain.textContent = explanation;
        wrap.appendChild(collapsibleText(explain));
    }
    const knownIssue = (issue.knownIssue || '').trim();
    if (knownIssue && knownIssue !== explanation) {
        const text = document.createElement('div');
        text.className = 'lf-text-meta';
        text.textContent = issue.knownIssue;
        wrap.appendChild(collapsibleText(text));
    }

    // 時段是這一組事件在當日最早到最晚出現的時間（不是來源提供的時間）——直接寫出口徑，觸控裝置才看得到；來源實際時間在佐證的來源觀測區
    const period = document.createElement('span');
    period.className = 'text-nowrap';
    period.textContent = issue.firstSeen === issue.lastSeen
        ? `出現於 ${issue.firstSeen}`
        : `最早 ${issue.firstSeen}、最晚 ${issue.lastSeen}`;
    const meta = metaLine([
        `${formatNumber(issue.count)} 次`,
        period,
        issue.logName,
        issue.distinctMessageCount > 1 ? `${issue.distinctMessageCount} 種訊息` : null
    ]);
    if (meta) wrap.appendChild(meta);

    const badges = issueStateBadges(issue);
    if (badges) wrap.appendChild(badges);

    // Security 事件的帳號／IP 彙總是入侵判讀的依據，留在判斷層（不藏進展開列）；
    // 詳情已清除時明講，不讓空白被誤讀成「沒有帳號」
    if (currentDetail.detailPruned) {
        const prunedHint = document.createElement('div');
        prunedHint.className = 'lf-text-meta';
        prunedHint.textContent = '這一天的詳情已超過保留期並清除，統計、風險等級與問題清單仍然保留。';
        wrap.appendChild(prunedHint);
    } else {
        if (issue.keyDetails) wrap.appendChild(keyDetailsBlock(issue.keyDetails));
        if (issue.sampleMessages?.length) wrap.appendChild(sampleMessagesTrigger(issue));
    }

    return wrap;
}

/** 抑制沒有存原因，徽章提示與展開列都寫這一句 */
const SUPPRESSED_NOTE = '此規則已被本機抑制：只關掉通知與風險升級，事件仍照常紀錄';

/** 問題狀態徽章（已抑制、靜音、殘留憑證）；一個都沒有時回 null */
function issueStateBadges(issue) {
    const items = [];
    if (issue.suppressed) {
        const badge = document.createElement('span');
        badge.className = 'lf-badge lf-badge--secondary';
        badge.textContent = '已抑制';
        badge.title = SUPPRESSED_NOTE;
        items.push(badge);
    }
    // 靜音中的問題（docs/archive/FEEDBACK-47-PLAN.md 15.3 (3)）：只在「全部（含已完成）」範圍看得到，這是預期
    if (issue.isMuted && issue.muteTo) {
        const badge = document.createElement('span');
        badge.className = 'lf-badge lf-badge--secondary';
        badge.textContent = `靜音至 ${issue.muteTo}`;
        const tip = [];
        if (issue.muteReason) tip.push(`原因：${issue.muteReason}`);
        if (issue.mutedByAccount) tip.push(`設定者：${issue.mutedByAccount}`);
        if (tip.length > 0) badge.title = tip.join('｜');
        items.push(badge);
    }
    if (issue.residualCredentialBasis && !currentDetail.detailPruned) {
        const badge = document.createElement('span');
        badge.className = 'lf-badge lf-badge--secondary';
        badge.textContent = issue.residualCredentialRetry ? '疑似殘留憑證重試' : '可能由殘留憑證觸發';
        badge.title = '判定依據在展開列的「殘留憑證判定」';
        items.push(badge);
    }
    if (items.length === 0) return null;
    const row = document.createElement('div');
    row.className = 'lf-issue-cell__badges';
    row.append(...items);
    return row;
}

/**
 * 佐證層（列展開）：回答「憑什麼」。依序為處置參考／AI 判讀、登入失敗明細、數值趨勢、殘留憑證判定、來源觀測、抑制、靜音；
 * 一區都沒有時回 null，renderTable 就不替該列加展開列（不出現空面板）。
 * 詳情已清除的日子只剩處置參考、抑制與靜音（知識庫內容與設定，不屬於被清除的詳情）。
 */
function evidencePanel(issue) {
    const sections = [];
    const add = (label, content) => { if (content) sections.push([label, content]); };

    add(issue.guidance ? '處置參考' : 'AI 判讀', guidancePanel(issue));
    if (!currentDetail.detailPruned) {
        if (issue.loginFailureDetails?.length) add('登入失敗明細', loginFailureDetailsTable(issue));
        if (issue.prtgTrendEvidence) add('數值趨勢', prtgTrendEvidenceBlock(issue.prtgTrendEvidence));
        if (issue.residualCredentialBasis) add('殘留憑證判定', residualCredentialBlock(issue));
        add('來源觀測', sourceEvidenceBlock(issue));
        // 面板有其他佐證但沒有來源觀測：明講「沒保存」，讀的人才分得出「沒有」與「漏顯示」；
        // 只為這一句不另開面板（四區皆無的列維持不可展開）
        if (sections.length > 0 && !(issue.sourceObservations || []).length) {
            add('來源觀測', metaLine(['未儲存可核對的來源觀測', issue.sourceObservationsTruncated ? '清單已截斷' : null]));
        }
    }
    // 徽章的滑鼠提示在觸控與鍵盤上讀不到，原因在展開列也寫一次
    if (issue.suppressed) add('抑制', metaLine([SUPPRESSED_NOTE]));
    if (issue.isMuted && issue.muteTo) {
        add('靜音', metaLine([
            issue.muteReason ? `原因：${issue.muteReason}` : '沒有填寫原因',
            issue.mutedByAccount ? `設定者：${issue.mutedByAccount}` : null
        ]));
    }
    if (sections.length === 0) return null;

    const panel = document.createElement('div');
    panel.className = 'lf-evidence';
    for (const [label, content] of sections) {
        const section = document.createElement('section');
        section.className = 'lf-evidence__section';
        const heading = document.createElement('h3');
        heading.className = 'lf-text-label lf-evidence__label';
        heading.textContent = label;
        section.append(heading, content);
        panel.appendChild(section);
    }
    return panel;
}


/**
 * 來源觀測（佐證層）：有界清單，每筆的外部值一律當文字呈現、不做成連結。
 * 沒有任何觀測時回 null；面板有其他佐證時由 evidencePanel 補一句「未保存」。
 * 摘要用白話與當地時間說「有幾筆、什麼時候」（「3 筆事件：01:00、01:02、01:04」）；
 * 來源種類、範圍、主機、資源、UTC 時間與來源提供的編號這些原始欄位收進「技術細節」展開區，
 * 每筆只印有值的行（沒有值的不逐筆印「未知」，由摘要承擔）。本頁主機的內部鍵（host-id:N）顯示主機名稱，
 * 資源鍵與主機鍵相同時不重複；其他鍵原樣顯示，不猜別台主機的名稱（第 73 輪 E）。
 */
function sourceEvidenceBlock(issue) {
    const observations = (issue.sourceObservations || []).slice(0, 64);
    if (observations.length === 0) return null;

    const block = document.createElement('div');
    block.className = 'lf-source-obs';
    block.appendChild(metaLine(sourceEvidenceSummaryParts(observations, issue.sourceObservationsTruncated)));

    const sourceNames = {
        Prtg: 'PRTG', SentinelWindows: 'Sentinel Windows', SentinelLinux: 'Sentinel Linux',
        LocalClassicEventLog: '本機事件記錄', LocalEventRecord: '本機 Event Record'
    };
    const scopes = { Host: '主機', Volume: '磁碟區', Device: '裝置', Sensor: '感測器' };
    const ownHostKey = currentDetail?.hostId != null ? `host-id:${currentDetail.hostId}` : null;
    const hostLabel = key => (key && key === ownHostKey && currentDetail.hostName ? currentDetail.hostName : key || '未知');
    const list = document.createElement('ol');
    list.className = 'lf-source-obs__list';
    // 每筆的欄位名淡化、值用正文色（文字內容與順序不變，只分開包裝）；時間值是技術值
    const sourceLine = (fields, valueClass) => {
        const line = document.createElement('div');
        fields.forEach(([key, value], index) => {
            if (index > 0) line.appendChild(document.createTextNode('；'));
            const keyEl = document.createElement('span');
            keyEl.className = 'lf-source-obs__key';
            keyEl.textContent = `${key}：`;
            const valueEl = document.createElement('span');
            if (valueClass) valueEl.className = valueClass;
            valueEl.textContent = value;
            line.append(keyEl, valueEl);
        });
        return line;
    };
    for (const item of observations) {
        const row = document.createElement('li');
        const fields = [['來源', sourceNames[item.sourceKind] || '未知'], ['範圍', scopes[item.resourceScope] || '未知'], ['主機', hostLabel(item.exactHostKey)]];
        if ((item.exactResourceKey ?? null) !== (item.exactHostKey ?? null)) fields.push(['資源', item.exactResourceKey || '未知']);
        row.appendChild(sourceLine(fields));

        // 當地時間為主；原始 UTC 值留在技術細節對照
        if (item.eventTimeUtc) {
            row.appendChild(sourceLine([['時間', formatSourceLocal(item.eventTimeUtc)], ['UTC', formatSourceUtc(item.eventTimeUtc)]], 'lf-text-data'));
        } else if (item.windowStartUtc && item.windowEndUtc) {
            row.appendChild(sourceLine([['時段', `${formatSourceLocal(item.windowStartUtc)} 至 ${formatSourceLocal(item.windowEndUtc)}（不含迄點）`],
                ['UTC', `[${formatSourceUtc(item.windowStartUtc)}, ${formatSourceUtc(item.windowEndUtc)})`]], 'lf-text-data'));
        } else {
            row.appendChild(sourceLine([['時間／時段', '未知']]));
        }
        if (item.windowResolution) row.appendChild(sourceLine([['時間依據', item.windowResolution]]));
        if (item.nativeReference) row.appendChild(sourceLine([['來源事件編號', item.nativeReference]], 'lf-text-data'));
        list.appendChild(row);
    }
    block.append(disclosure('技術細節', list, { className: 'mt-1' }), list);
    return block;
}

/**
 * 來源觀測摘要（白話、當地時間）：事件幾筆在哪些時間、時間區間幾筆、沒有時間資訊幾筆。時間跨日時每個時間帶月-日。
 * 時間點最多列 8 個、區間最多 4 個，超過以「…」收尾（清單本身另有 64 筆上限）。
 */
function sourceEvidenceSummaryParts(observations, truncated) {
    const events = observations.filter(item => item.eventTimeUtc);
    const windows = observations.filter(item => !item.eventTimeUtc && item.windowStartUtc && item.windowEndUtc);
    const untimed = observations.length - events.length - windows.length;

    const parts = [];
    // 所有時間落在同一個當地日才省略日期；跨日時全部帶月-日，避免 23:50 與 00:10 看起來是同一天
    const stamps = [...events.map(item => item.eventTimeUtc), ...windows.flatMap(item => [item.windowStartUtc, item.windowEndUtc])];
    const days = new Set(stamps.map(value => localDayKey(value)));
    const showDate = days.size > 1;
    const clip = (items, max) => items.length > max ? `${items.slice(0, max).join('、')}…` : items.join('、');

    if (events.length > 0) {
        const times = events.map(item => item.eventTimeUtc).sort((a, b) => new Date(a) - new Date(b))
            .map(value => formatSourceClock(value, showDate));
        parts.push(`${events.length} 筆事件：${clip(times, 8)}`);
    }
    if (windows.length > 0) {
        const spans = windows.map(item => `${formatSourceClock(item.windowStartUtc, showDate)}–${formatSourceClock(item.windowEndUtc, showDate)}`);
        parts.push(`${windows.length} 筆時間區間：${clip(spans, 4)}`);
    }
    if (untimed > 0) parts.push(`${untimed} 筆沒有時間資訊`);
    if (truncated) parts.push('清單已截斷');
    return parts;
}

/** 當地日期鍵（跨日判斷用）；無法解析的值各自獨立，不與其他值併成同一天 */
function localDayKey(value) {
    const date = new Date(value);
    return Number.isNaN(date.getTime()) ? `?${value}` : `${date.getFullYear()}-${date.getMonth()}-${date.getDate()}`;
}

/** 當地時間的「HH:mm」（withDate 時前面加「MM-DD 」）；無法解析回「未知」 */
function formatSourceClock(value, withDate) {
    const date = new Date(value);
    if (Number.isNaN(date.getTime())) return '未知';
    const pad = n => String(n).padStart(2, '0');
    const clock = `${pad(date.getHours())}:${pad(date.getMinutes())}`;
    return withDate ? `${pad(date.getMonth() + 1)}-${pad(date.getDate())} ${clock}` : clock;
}

/** 當地時間的「YYYY-MM-DD HH:mm:ss」；無法解析回「未知」 */
function formatSourceLocal(value) {
    const date = new Date(value);
    if (Number.isNaN(date.getTime())) return '未知';
    const pad = n => String(n).padStart(2, '0');
    return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())} ${pad(date.getHours())}:${pad(date.getMinutes())}:${pad(date.getSeconds())}`;
}

function formatSourceUtc(value) {
    const date = new Date(value);
    return Number.isNaN(date.getTime()) ? '未知' : date.toISOString();
}

/** 殘留憑證判定依據（佐證層；徽章在判斷層 issueStateBadges） */
function residualCredentialBlock(issue) {
    const basis = document.createElement('div');
    basis.textContent = issue.residualCredentialBasis;
    return collapsibleText(basis);
}

/**
 * 登入失敗明細表（A6）：
 * 顯示帳號／來源／類型／原因／次數結構化明細，上限 10 列。
 */
function loginFailureDetailsTable(issue) {
    const details = issue.loginFailureDetails;
    const wrap = document.createElement('div');
    wrap.className = 'mt-1';

    const maxRows = 10;
    // 解析正常時不會觸發，是給歷史資料的護欄：帳號／來源／原因超過這個字數才收合
    const CELL_COLLAPSE_LIMIT = 80;
    const guardCell = el => ((el.textContent || '').length > CELL_COLLAPSE_LIMIT ? collapsibleText(el, { limit: CELL_COLLAPSE_LIMIT }) : el);
    const textSpan = text => {
        const span = document.createElement('span');
        span.textContent = text;
        return span;
    };
    renderTable(wrap, {
        columns: [
            {
                title: '帳號',
                render: d => {
                    const accountTd = document.createElement('span');
                    accountTd.appendChild(document.createTextNode(d.account ? d.account : '（不明）'));
                    if (d.isComputerAccount) {
                        const note = document.createElement('span');
                        note.className = 'lf-text-meta ms-1';
                        note.textContent = '（電腦帳號）';
                        accountTd.appendChild(note);
                    }
                    return guardCell(accountTd);
                }
            },
            { title: '來源', render: d => guardCell(textSpan(d.source ? d.source : '（不明）')) },
            { title: '類型', render: d => (d.logonTypeText ? d.logonTypeText : '—') },
            { title: '原因', render: d => guardCell(textSpan(d.reasonText ? d.reasonText : '（不明）')) },
            { title: '次數', className: 'text-end', render: d => formatNumber(d.count) }
        ],
        rows: details.slice(0, maxRows)
    });

    if (details.length > maxRows || issue.loginFailureDetailsTruncated) {
        const remaining = details.length - maxRows;
        const note = document.createElement('div');
        note.className = 'lf-text-meta mt-1';
        // 後端明細封頂 50 組——截斷時不能拿清單長度冒充全貌，改報總次數並言明已截斷
        note.textContent = issue.loginFailureDetailsTruncated
            ? `另有 ${remaining} 筆明細未顯示（實際共 ${issue.loginFailureTotalCount} 次登入失敗，明細僅保留前 ${details.length} 組）`
            : `另有 ${remaining} 筆明細未顯示`;
        wrap.appendChild(note);
    }

    return wrap;
}

/**
 * 案件徽章（docs/archive/FEEDBACK-4-PLAN.md §2；docs/archive/FEEDBACK-10-PLAN.md §6 改格式與位置）：
 * 這個問題目前有進行中案件，狀態會跨日連動——徽章解釋「為什麼這一列的狀態可能是別天標的、
 * 不是我剛動的」。案件狀態值只會是 open／in_progress／observing（後端只回傳進行中案件，
 * 結案類代表案件已結束、不會再出現在這裡），不需要六態全表。
 * 人名走全站統一的「顯示名稱(帳號)」（§6）——同名同姓在企業環境不罕見，只有顯示名稱認不出是誰。
 */
function caseBadge(issue) {
    const statusText = issue.caseStatus === 'open' ? '未處理'
        : issue.caseStatus === 'observing' ? '觀察中' : '處理中';
    const handlerText = formatUserName(issue.caseHandlerName, issue.caseHandlerAccount);
    // 有處理人 Id 時做成連結，點了直接看這個人的工作頁（docs/archive/FEEDBACK-4-PLAN.md §6）
    // 只有本人或具 Assign／ViewAll 才開得了處理人頁，其餘只輸出徽章文字
    const linkable = issue.caseHandlerId && canViewHandlerPage(currentUser, issue.caseHandlerId);
    const badge = document.createElement(linkable ? 'a' : 'span');
    // mt-1：徽章接在狀態文字／預計完成日之下，需要自己撐開行距
    badge.className = 'lf-badge lf-badge--primary lf-badge--wrap mt-1';
    if (linkable) {
        badge.href = appUrl(`/handlers/${issue.caseHandlerId}`);
        badge.addEventListener('click', event => event.stopPropagation());
    }
    badge.textContent = `${handlerText} ${statusText}`;
    badge.title = `交辦處理人：${handlerText}（自 ${issue.caseFirstLinkedDate} 起追蹤，跨日同步狀態）`;
    return badge;
}

/**
 * 交辦單單號徽章（回饋第 47 輪 D-2c）：點了進交辦單詳情。
 * stopPropagation 同案件徽章——問題列自己有展開／點擊行為，不能被連結一起觸發。
 */
function workOrderBadge(workOrderId) {
    const link = document.createElement('a');
    link.className = 'lf-badge lf-badge--secondary mt-1';
    link.href = appUrl(`/work-orders/${workOrderId}`);
    link.title = '檢視交辦單';
    link.textContent = `#${workOrderId}`;
    link.addEventListener('click', event => event.stopPropagation());
    return link;
}

/**
 * 帳號／來源 IP 摘要（判斷層）：後端組的字串形如「相關帳號(3個): a, b, c；來源IP(1個): 10.0.0.1」，
 * 以「；」切段、每段在第一個冒號分成標籤與值，各自一行（標籤用 lf-text-label、值用 lf-text-data）。
 * 切不出這個形狀（舊資料、格式改變）就整段原樣顯示——前端不判斷值的內容對不對，只負責不撐破版面。
 * 這是佐證資訊不是風險訊號，不上紅字（docs/DESIGN-SYSTEM.md §8.1）。超長的值交給共用收合，不截斷。
 */
function keyDetailsBlock(keyDetails) {
    const wrap = document.createElement('div');
    // lf-break-anywhere：值是外部資料、沒有長度保證（帳號清單、舊版整段訊息），一律可在任意位置折行。
    // 它同時讓值脫離「表格內 lf-text-data 不斷行」：格線欄 minmax(0, 1fr) 的最小寬度是 0，
    // 不斷行的長值會越過格子、蓋住趨勢與處理狀態欄（第 73 輪 D）
    wrap.className = 'lf-key-details lf-break-anywhere';

    const segments = keyDetails.split('；').map(s => s.trim()).filter(Boolean);
    const parsed = segments.map(segment => /^([^:：]{1,24})[:：]\s*([\s\S]+)$/.exec(segment));
    if (parsed.length === 0 || parsed.some(m => !m)) {
        const raw = document.createElement('div');
        raw.className = 'lf-text-data';
        raw.textContent = keyDetails;
        wrap.appendChild(collapsibleText(raw));
        return wrap;
    }

    for (const [, label, value] of parsed) {
        const row = document.createElement('div');
        row.className = 'lf-key-details__row';
        const labelEl = document.createElement('span');
        labelEl.className = 'lf-text-label';
        labelEl.textContent = label.trim();
        const valueEl = document.createElement('span');
        valueEl.className = 'lf-text-data';
        valueEl.textContent = value.trim();
        row.append(labelEl, collapsibleText(valueEl));
        wrap.appendChild(row);
    }
    return wrap;
}

/**
 * 原始訊息（docs/archive/HISTORY.md #14）：這個問題實際觸發的事件訊息樣本，點了開 modal，
 * 寬度不受定位限制，逐則訊息各自成段落。開視窗的動作用外框按鈕（§8.2），數量寫在標籤上。
 */
function sampleMessagesTrigger(issue) {
    const trigger = button(`原始訊息 ${issue.sampleMessages.length}`, {
        icon: 'file-earmark-text',
        opens: 'dialog',
        title: '這個問題實際觸發的事件訊息樣本，供比對確認',
        onClick: event => {
            event.stopPropagation();
            showDetailModal({
                title: `原始訊息（${issue.sourceEventLabel}，共 ${issue.sampleMessages.length} 則）`,
                body: sampleMessagesBody(issue.sampleMessages),
                size: 'modal-lg'
            });
        }
    });
    trigger.classList.add('lf-no-print', 'lf-issue-cell__action');
    return trigger;
}

/**
 * 趨勢欄：後端以換行串起「狀態詞＋數字」（首次出現／頻率上升／重複發生／頻率下降，接著前一日、歷史基準、近期出現天數）。
 * 狀態詞獨立一行、數字收成一行次要資訊；沒有狀態詞（舊紀錄只有數字）時整段都當數字。
 */
const TREND_WORDS = new Set(['首次出現', '頻率上升', '重複發生', '頻率下降']);
function trendCell(text) {
    const parts = (text || '').split('\n').map(s => s.trim()).filter(Boolean);
    if (parts.length === 0) return document.createTextNode('');
    const wrap = document.createElement('div');
    wrap.className = 'lf-trend';
    const numbers = TREND_WORDS.has(parts[0]) ? parts.slice(1) : parts;
    if (TREND_WORDS.has(parts[0])) {
        const word = document.createElement('div');
        word.className = `lf-trend__word${parts[0] === '頻率上升' || parts[0] === '首次出現' ? ' lf-trend__word--up' : ''}`;
        word.textContent = parts[0];
        wrap.appendChild(word);
    }
    const meta = metaLine(numbers);
    if (meta) wrap.appendChild(meta);
    return wrap;
}

function prtgTrendEvidenceBlock(evidence) {
    const dl = document.createElement('dl');
    dl.className = 'row small mb-2 mt-2';
    const slopeStr = evidence.slopePerDay != null
        ? `${evidence.slopePerDay >= 0 ? '+' : ''}${evidence.slopePerDay.toFixed(2)}${evidence.unit || ''}`
        : '—';
    const currentStr = evidence.currentValue != null
        ? `${evidence.currentValue.toFixed(1)}${evidence.unit || ''}`
        : '—';
    const targetStr = evidence.targetValue != null
        ? `${evidence.targetValue.toFixed(1)}${evidence.unit || ''}`
        : '—';

    const items = [
        ['規則', evidence.ruleCode],
        ['窗口起訖', `${evidence.windowStart} ～ ${evidence.windowEnd}`],
        ['有效日／窗口日', `${evidence.validDays}／${evidence.windowDays} 日`],
        ['目前值', currentStr],
        ['每日斜率', slopeStr],
        ['門檻', targetStr],
        ['預估到達日', evidence.projectedDate || '未預估'],
        ['來源 sensor objid', String(evidence.sensorObjid)]
    ];
    for (const [dtText, ddText] of items) {
        const dt = document.createElement('dt');
        dt.className = 'col-sm-3 text-muted';
        dt.textContent = dtText;
        const dd = document.createElement('dd');
        dd.className = 'col-sm-9 mb-1';
        dd.textContent = ddText;
        dl.append(dt, dd);
    }
    return dl;
}

/** 逐則訊息各自成段落（等寬字型、保留原始換行）；textContent 純文字組裝，訊息是攻擊者可控字串，不解析 HTML */
function sampleMessagesBody(messages) {
    const wrap = document.createElement('div');
    wrap.className = 'lf-sample-messages';

    for (const message of messages) {
        const block = document.createElement('pre');
        block.className = 'lf-sample-messages__item';
        block.textContent = message;
        wrap.appendChild(block);
    }

    return wrap;
}

/** 關聯模式的觸發條件說明（回饋十五輪 C-2），供 popover 用——與 Description 本身
 * （已經顯示在畫面上）不重複，這裡講的是「什麼組合會觸發這個模式」，供事後核對。 */
const CORRELATION_PATTERN_HINTS = {
    'intrusion-chain': '觸發條件：同日大量登入失敗，加上帳號建立／提權操作。',
    'brute-success': '觸發條件：同日大量登入失敗後，相同帳號或來源 IP 出現成功登入。',
    'persistence': '觸發條件：帳號異動或攻擊嘗試，加上新服務／排程任務同日出現。',
    'audit-tamper': '觸發條件：稽核記錄被清除或變更，且同日有其他安全事件。',
    'priv-implant': '觸發條件：權限／特權異動，加上新服務／排程任務同日出現。',
    'av-off-malware': '觸發條件：防毒防護被關閉，且同日出現惡意程式或攻擊訊號。',
    'malware-persistence': '觸發條件：偵測到惡意程式，加上新服務／排程任務同日出現。',
    'storage-chain': '觸發條件：兩種以上儲存層訊號（磁碟／NTFS／控制器）同日出現。',
    'storage-crash': '觸發條件：儲存層錯誤，加上非預期關機同日出現。',
    'hw-unstable': '觸發條件：WHEA 硬體錯誤，加上非預期重開同日出現。',
    'crash-service-fail': '觸發條件：應用程式崩潰，加上服務異常終止同日出現。',
    'crash-loop-resource': '觸發條件：服務高頻異常終止（≥100 次），加上系統資源耗盡同日出現。',
    'time-skew-auth': '觸發條件：時間同步失敗，加上登入失敗同日出現。',
    'xday-intrusion': '觸發條件：昨日大量登入失敗，今日出現帳號／權限／服務異動。',
    'xday-storage': '觸發條件：儲存層錯誤連續兩日出現。',
    'xday-av-off-malware': '觸發條件：昨日防護被關閉，今日偵測到惡意程式。',
    'xday-brute-rdp': '觸發條件：昨日大量登入失敗的來源 IP，今日以遠端桌面成功登入同一 IP。',
    'linux-ssh-brute-success': '觸發條件：同日大量 SSH 登入失敗後，相同帳號或來源 IP 出現成功登入。',
    'linux-ssh-brute-uncertain': '觸發條件：同日大量 SSH 登入失敗與成功登入同時存在，但部分事件無法解析帳號／IP。',
    'prtg-storage-corroborated': '觸發條件：事件日誌的磁碟 I/O 錯誤（磁碟／NTFS／控制器），加上 PRTG 硬體健康 sensor 同日 Warning 或 Down。',
    'prtg-capacity-corroborated': '觸發條件：事件日誌的磁碟空間即將不足（srv 2013），加上 PRTG 磁碟可用空間 sensor 同日 Warning。',
    'prtg-outage-corroborated': '觸發條件：事件日誌的非預期關機（Kernel-Power 41／EventLog 6008），加上 PRTG 連通性 sensor 同日 Down 或震盪。'
};

const TREND_BASIS_HINT = '「可靠歷史」＝排除資料不完整日與該頻道未讀取日的歷史。' +
    '簽章層基準＝該問題出現日的次數中位數；總量層（整體錯誤量／安全稽核事件量）基準＝非零日中位數。';

/**
 * 關聯訊號與趨勢告警：這是**程式確定性比對**的結果，不是 AI 猜測。
 * console 用紅色🔗區塊呈現，Web 沿用同一套視覺語言。
 *
 * 回饋十五輪 C-1／C-2／C-4：有結構化 Ref 資料時做頁內導航＋模式說明 popover＋抑制出口；
 * 舊紀錄（Refs 為空清單）降級回純文字條列，零破壞。
 */
function renderAlerts(detail) {
    const container = document.getElementById('detail-alerts');
    container.replaceChildren();

    if (detail.caseGrantOnly) {
        renderEmpty(container, {
            title: '不在交辦單檢視範圍',
            hint: '此頁僅顯示受交辦問題；整日關聯與趨勢訊號未提供。'
        });
        return;
    }

    const hasSuppressed = detail.suppressedTrendAlerts?.length > 0 || detail.suppressedCorrelationAlerts?.length > 0;
    if (detail.correlationAlerts.length === 0 && detail.trendAlerts.length === 0 && !hasSuppressed) {
        renderEmpty(container, { title: '無關聯或趨勢訊號', hint: '當日未偵測到跨事件關聯或異常趨勢告警。' });
        return;
    }

    if (detail.correlationAlerts.length > 0) {
        container.appendChild(renderCorrelationBox(detail));
    }
    if (detail.trendAlerts.length > 0) {
        container.appendChild(renderTrendBox(detail));
    }
    if (hasSuppressed) {
        container.appendChild(renderSuppressedAlertsBox(detail));
    }
}

function renderCorrelationBox(detail) {
    const box = document.createElement('div');
    box.className = 'alert alert-danger';

    const title = document.createElement('div');
    title.className = 'fw-semibold mb-2';
    title.textContent = '🔗 關聯訊號（程式確定性比對）';
    box.appendChild(title);

    const list = document.createElement('ul');
    list.className = 'mb-0 ps-3 small';
    const refs = detail.correlationAlertRefs ?? [];
    for (const alert of detail.correlationAlerts) {
        const ref = refs.find(r => r.text === alert);
        list.appendChild(ref ? correlationAlertItem(ref) : plainAlertItem(alert));
    }
    box.appendChild(list);
    return box;
}

function correlationAlertItem(ref) {
    const item = document.createElement('li');
    // lf-list-row：清單列內重複的動作（抑制鈕）維持無框，不套頁面層級按鈕的細環
    item.className = 'd-flex align-items-start justify-content-between gap-2 mb-1 lf-list-row';

    const text = document.createElement('span');
    text.className = 'lf-alert-item__text';
    text.textContent = ref.text;
    item.appendChild(text);

    const right = document.createElement('span');
    right.className = 'd-flex align-items-center gap-1 flex-shrink-0';
    const hint = CORRELATION_PATTERN_HINTS[ref.patternId];
    if (hint) right.appendChild(helpIcon(hint, '關聯模式說明'));
    if (canMaintainRules) {
        right.appendChild(button('', {
            variant: 'outline-danger', size: 'sm', icon: 'bell-slash', title: '抑制此關聯模式',
            onClick: () => suppressCorrelationPattern(ref)
        }));
    }
    item.appendChild(right);
    return item;
}

function renderTrendBox(detail) {
    const box = document.createElement('div');
    box.className = 'alert alert-warning mb-0';

    const title = document.createElement('div');
    title.className = 'fw-semibold mb-2 d-flex align-items-center gap-1';
    title.appendChild(document.createTextNode('頻率異常'));
    title.appendChild(helpIcon(TREND_BASIS_HINT, '基準怎麼算'));
    box.appendChild(title);

    const list = document.createElement('ul');
    list.className = 'mb-0 ps-3 small';
    const refs = detail.trendAlertRefs ?? [];
    for (const alert of detail.trendAlerts) {
        const ref = refs.find(r => r.text === alert);
        list.appendChild(ref ? trendAlertItem(ref) : plainAlertItem(alert));
    }
    box.appendChild(list);
    return box;
}

function trendAlertItem(ref) {
    const item = document.createElement('li');
    item.className = 'd-flex align-items-start justify-content-between gap-2 mb-1 lf-list-row';

    // 文字側必須能收縮（lf-alert-item__text）：flex 子項預設 min-width:auto，
    // 而這裡的內容是「Microsoft-Windows-Security-Auditing EventId 4719」這種不含空白的
    // 長 token，不加的話它拒絕收縮、把整列推出卡片（純中文的那幾行會自動斷行所以看不出來）
    if (ref.kind === 'signature' && ref.issueKey) {
        const link = document.createElement('button');
        link.type = 'button';
        link.className = 'lf-nav-item lf-alert-item__text';
        link.textContent = ref.text;
        link.addEventListener('click', () => scrollToIssue(ref.issueKey));
        item.appendChild(link);
    } else {
        const text = document.createElement('span');
        text.className = 'lf-alert-item__text';
        text.textContent = ref.text;
        item.appendChild(text);
    }

    if (canMaintainRules && ref.kind !== 'signature') {
        const volumeKind = ref.kind === 'volume-audit' ? 'audit' : 'error';
        const right = document.createElement('span');
        right.className = 'd-flex align-items-center gap-1 flex-shrink-0';
        right.appendChild(button('', {
            variant: 'outline-danger', size: 'sm', icon: 'bell-slash', title: '抑制此類告警（本主機）',
            onClick: () => suppressVolumeAlert(volumeKind)
        }));
        item.appendChild(right);
    }
    return item;
}

function plainAlertItem(text) {
    const item = document.createElement('li');
    item.textContent = text;
    return item;
}

/** 已抑制的告警（回饋十五輪 C-1）：抑制關的是「要不要吵」不是「要不要記」——收合呈現，
 * 讓看得仔細的人知道「暫時關掉的東西其實還在發生」，不是被無聲吃掉。 */
function renderSuppressedAlertsBox(detail) {
    const box = document.createElement('div');
    box.className = 'alert alert-secondary mb-0 mt-2';

    const count = (detail.suppressedTrendAlerts?.length ?? 0) + (detail.suppressedCorrelationAlerts?.length ?? 0);
    const list = document.createElement('ul');
    list.className = 'mb-0 mt-2 ps-3 small';
    for (const text of [...(detail.suppressedCorrelationAlerts ?? []), ...(detail.suppressedTrendAlerts ?? [])]) {
        list.appendChild(plainAlertItem(text));
    }
    const summary = disclosure(`已抑制的告警 ${count} 項`, list);
    const note = document.createElement('div');
    note.className = 'lf-text-meta';
    note.textContent = '通知已關閉，偵測與紀錄照常。';

    box.append(summary, note, list);
    return box;
}

/** 「類型分布」卡的頁內導航沿用（scrollToCategory）——趨勢告警的簽章鍵先反查所屬類別，
 * 再捲到那個分節；找不到代表被嚴重度篩選隱藏了，同一套提示訊息。 */
function scrollToIssue(issueKey) {
    const issue = currentDetail?.topIssues.find(i => i.issueKey === issueKey);
    if (!issue) {
        toast('這個問題目前被嚴重度篩選隱藏了，請在上方放寬篩選。', 'info');
        return;
    }
    scrollToCategory(issue.category);
}

async function suppressCorrelationPattern(ref) {
    // 強警告＋必填原因（回饋十五輪 C-4）：此模式命中即判高風險日，抑制是影響面最大的一種，
    // 誤用等於幫入侵/故障訊號噤聲——只在確認為已知誤報時使用。
    const reason = await confirmActionWithReason({
        title: '抑制此關聯模式？',
        message: `此模式命中即為高風險日。抑制後本主機（${currentDetail.hostName}）此模式將不再拉高風險、` +
            '不再通知——僅在確認為已知誤報（如既知的內部弱點掃描演練）時使用。',
        confirmText: '確定抑制',
        confirmVariant: 'danger'
    });
    if (!reason) return;

    try {
        const { outcome, existing } = await createSuppressionAsking('/api/suppressions', {
            targetType: 'Correlation',
            correlationPatternId: ref.patternId,
            targetLabel: ref.text,
            scope: 'Host',
            host: currentDetail.hostName,
            reason
        });
        if (outcome === 'aborted') return;
        if (outcome === 'kept') {
            toast(`沿用原本的抑制，沒有更動。${existing}`, 'info');
            return;
        }
        toast('已抑制此關聯模式', 'success');
        await loadPage();
    } catch (error) {
        toast(error.message, 'danger');
    }
}

async function suppressVolumeAlert(volumeKind) {
    const label = volumeKind === 'audit' ? '安全稽核事件量突增' : '整體錯誤量突增';
    const reason = await confirmActionWithReason({
        title: `抑制「${label}」？`,
        message: `抑制後本主機（${currentDetail.hostName}）此類告警將不再拉高風險、不再通知，事件仍照常紀錄。`,
        confirmText: '確定抑制',
        confirmVariant: 'danger'
    });
    if (!reason) return;

    try {
        const { outcome, existing } = await createSuppressionAsking('/api/suppressions', {
            targetType: 'Volume',
            volumeKind,
            targetLabel: label,
            scope: 'Host',
            host: currentDetail.hostName,
            reason
        });
        if (outcome === 'aborted') return;
        if (outcome === 'kept') {
            toast(`沿用原本的抑制，沒有更動。${existing}`, 'info');
            return;
        }
        toast(`已抑制${label}`, 'success');
        await loadPage();
    } catch (error) {
        toast(error.message, 'danger');
    }
}

/**
 * 類型分布＝本日問題的目錄，不是離開本頁的出口。
 * 點某一類 → 捲到並高亮該類別的問題分節（頁內導航），使用者留在原地看到細節；
 * 想看「其他日期同類問題」的跨日需求，收進每列尾端的次要小連結（帶全部風險層級，
 * 免得問題查詢的預設隱藏低風險把該類的低風險日藏掉）。
 */
function renderCategories(detail) {
    const container = document.getElementById('detail-categories');

    if (detail.categories.length === 0) {
        renderEmpty(container, { title: '無分類資料', hint: '當日未偵測到任何類別的問題事件。' });
        return;
    }

    const list = document.createElement('div');
    for (const category of detail.categories) {
        const row = document.createElement('div');
        row.className = 'd-flex justify-content-between align-items-center py-2 border-bottom';

        const nav = document.createElement('button');
        nav.type = 'button';
        nav.className = 'lf-nav-item flex-grow-1 d-flex justify-content-between align-items-center';
        nav.addEventListener('click', () => scrollToCategory(category.category));

        const name = document.createElement('span');
        name.textContent = categoryName(category.category);

        const right = document.createElement('span');
        right.className = 'd-flex align-items-center gap-2';
        right.append(severityBadge(category.maxSeverity));

        const count = document.createElement('span');
        count.className = 'lf-text-meta';
        count.textContent = `${category.issueCount} 項 / ${formatNumber(category.totalEvents)} 筆`;
        right.appendChild(count);

        nav.append(name, right);

        // 跨日：帶條件回問題查詢（§8.4），次要動作、圖示連結不搶主視線
        const cross = document.createElement('a');
        cross.className = 'lf-icon-link lf-no-print ms-2';
        cross.href = appUrl(recordsUrl({ categories: category.category, riskLevels: '高,中,低', from: detail.date, to: detail.date }));
        cross.title = '在問題查詢中看這一類（可跨日）';
        cross.appendChild(icon('search'));

        row.append(nav, cross);
        list.appendChild(row);
    }

    container.replaceChildren(list);
}

/**
 * 捲到指定類別的問題分節並短暫高亮。若該類別的分節目前被嚴重度篩選整個隱藏
 * （例如只有 Low 問題、而 Low 被關掉），提示使用者放寬篩選，而不是靜默沒反應。
 */
function scrollToCategory(category) {
    const section = document.querySelector(`.lf-issue-group[data-category="${escapeSelectorValue(category)}"]`);
    if (!section) {
        toast('這一類的問題目前被嚴重度篩選隱藏了，請在上方放寬篩選。', 'info');
        return;
    }

    scrollToElement(section);
    flash(section.querySelector('.lf-issue-group__header'));   // 整節的內框會被標題與表格的底色蓋住
}

/**
 * 資料涵蓋率申報。README 的核心誠實原則：
 * 「沒告警 ≠ 沒問題，是沒看」——這在 Web 上必須同樣顯眼。
 */
function renderCoverage(detail) {
    const container = document.getElementById('detail-coverage');
    container.replaceChildren();

    if (detail.caseGrantOnly) {
        renderEmpty(container, {
            title: '資料完整度不在交辦單檢視範圍',
            hint: '本頁不呈現整日檢查範圍；不能由此判斷資料完整、檢查已執行或沒有告警。'
        });
        return;
    }

    const hasGap = detail.dataIncomplete || detail.securityLogAvailable === false;

    if (!hasGap) {
        container.appendChild(statusNote('success', '本日資料完整，所有偵測項目皆已執行。'));
        return;
    }

    const box = document.createElement('div');
    box.className = 'alert alert-warning mb-0';

    const title = document.createElement('div');
    title.className = 'fw-semibold mb-2';
    title.textContent = '⚠ 本日部分偵測未執行';
    box.appendChild(title);

    const notes = [];
    if (detail.dataIncomplete) notes.push('Event Log 已被系統覆蓋，本日事件資料不完整。');
    if (detail.securityLogAvailable === false) notes.push('未能讀取 Security log（權限不足）。');

    for (const note of notes.concat(detail.uncoveredChecks)) {
        const p = document.createElement('div');
        p.className = 'small';
        p.textContent = `• ${note}`;
        box.appendChild(p);
    }

    const warning = document.createElement('div');
    warning.className = 'small fw-semibold mt-2';
    warning.textContent = '本日「沒有告警」不代表沒有問題，可能只是沒有檢查到。';
    box.appendChild(warning);

    container.appendChild(box);
}

/**
 * 問題列的處置參考面板（規則命中問題才有 guidance）。與 txt 報告「處置參考（知識庫）」
 * 同一份內容，掛在該問題列下方——不再讓使用者在獨立卡片與問題表之間玩多對多連連看。
 * 回傳 null 時 renderTable 不會替該列加展開列。
 */
function guidancePanel(issue) {
    const g = issue.guidance;
    // 未命中規則（無知識庫）但 AI 可用 → 提供「AI 判讀」（W2 主要服務「其他」類別）
    if (!g) return aiAvailable ? aiInterpretPanel(issue) : null;

    const wrap = document.createElement('div');
    wrap.className = 'lf-guidance';

    // 白話說明已顯示在問題標題下（issueCell），展開列不重複
    if (g.impact) {
        const label = document.createElement('div');
        label.className = 'lf-guidance__label';
        label.textContent = '影響';
        const text = document.createElement('div');
        text.textContent = g.impact;
        wrap.append(label, collapsibleText(text));
    }

    // 三層：區標題（evidencePanel 的眉標）→ 小標（正文色、粗體）→ 內文（一般字級）；處置步驟有先後，用編號清單
    appendList(wrap, '可能原因', g.likelyCauses, 'lf-guidance__label', { listClass: 'lf-guidance__list' });
    appendList(wrap, '處置步驟', g.nextSteps, 'lf-guidance__label', { listClass: 'lf-guidance__list', ordered: true });

    // 只剩白話說明（已在問題列顯示）時沒有可展開的內容：回 null 讓列不掛展開列
    return wrap.children.length > 0 ? wrap : null;
}

/**
 * 未命中規則問題的「AI 判讀」面板（W2）：一顆按鈕，點了才呼叫 AI（不自動呼叫，
 * 避免展開就打 AI）。AI 產出走 renderAiText 唯一渲染出口（S7）；失敗靜默提示。
 */
function aiInterpretPanel(issue) {
    const wrap = document.createElement('div');
    wrap.className = 'lf-guidance';

    const button = makeButton('產生判讀');
    button.setAttribute('aria-label', `產生判讀：${issue.sourceEventLabel}`);

    const output = document.createElement('div');
    output.className = 'small mt-2';

    button.addEventListener('click', async event => {
        event.stopPropagation();
        const restore = withBusy(button, '判讀中');
        try {
            const params = new URLSearchParams({ hostId: String(hostId), date, issueKey: issue.issueKey });
            const result = await api.get(`/api/ai/interpret-issue?${params.toString()}`, { silent: true });
            if (!result || !result.text) {
                output.textContent = 'AI 目前無法判讀這個問題。';
                output.classList.add('text-muted');
            } else {
                renderAiText(output, result.text, { badge: 'AI 判讀', badgeClassName: 'lf-badge lf-badge--secondary me-2' });
                // 內容寫好才判斷要不要收合；collapsibleText 會把 output 搬進包裝元素，所以把包裝接回 wrap
                const block = collapsibleText(output);
                if (block !== output) wrap.appendChild(block);
                // 只有真的拿到判讀結果才鎖：逾時或回空時鎖死，使用者只能重整整頁才能再試一次
                button.disabled = true;
            }
        } catch (err) {
            output.textContent = err?.status === 429 ? err.message : 'AI 目前無法判讀這個問題。';
            output.classList.add('text-muted');
        } finally {
            restore();
        }
    });

    wrap.append(button, output);
    return wrap;
}

/**
 * 「其他」類別（未命中規則）的 AI 深入分析。過去獨立成一張卡，與重點問題表多對多對不起來；
 * 現在渲染在【其他】分節末尾，至少與所屬類別對齊在同一區塊。規則命中的類別不走這裡——
 * 它們的處置參考已逐列掛在問題下（同一份知識庫來源，避免重複呈現）。
 */
function otherAnalysis(detail) {
    const dive = detail.deepDives.find(d => d.category === 'Other');
    if (!dive || dive.findings.length === 0) return null;

    const box = document.createElement('div');
    box.className = 'lf-issue-group__ai px-3 py-3 border-top';

    const heading = document.createElement('div');
    heading.className = 'small fw-semibold text-muted mb-2';
    heading.textContent = 'AI 深入分析（規則未涵蓋的問題）';
    box.appendChild(heading);

    for (const finding of dive.findings) {
        const item = document.createElement('div');
        item.className = 'border-start ps-3 mb-3';

        const problem = document.createElement('div');
        problem.className = 'fw-semibold';
        renderAiInline(problem, finding.problem);
        item.appendChild(problem);

        if (finding.impact) {
            const impact = document.createElement('div');
            impact.className = 'lf-text-meta mb-1';
            impact.appendChild(document.createTextNode('影響：'));
            renderAiInline(impact, finding.impact);
            item.appendChild(impact);
        }

        appendList(item, '可能原因', finding.likelyCauses);
        appendList(item, '處置步驟', finding.nextSteps);

        box.appendChild(collapsibleText(item));
    }

    return box;
}

function appendList(parent, label, items, labelClass = 'small fw-semibold mt-1', { listClass = 'small mb-1 ps-3', ordered = false } = {}) {
    if (!items || items.length === 0) return;

    const title = document.createElement('div');
    title.className = labelClass;
    title.textContent = label;
    parent.appendChild(title);

    const list = document.createElement(ordered ? 'ol' : 'ul');
    list.className = listClass;
    for (const item of items) {
        const li = document.createElement('li');
        renderAiInline(li, item);
        list.appendChild(li);
    }
    parent.appendChild(list);
}

/**
 * 報告全文（風險／體檢）。兩者共用 core/report-view.js 的同一個卡片元件——
 * 版面、鍵盤開合與複製/下載/列印行為完全一致。
 *
 * 預設收合（§5.1 D-1 #1）：一天的報告全文很長，多數時候只需要看結構化的重點問題，
 * 全文留給少數需要逐字核對的場合。每次進頁面都收合，不記展開狀態。
 */
const riskReportCard = reportCard();
const checkupReportCard = reportCard();
const reportCards = document.getElementById('report-cards');
const riskReportPendingNotice = document.createElement('p');
riskReportPendingNotice.className = 'lf-text-meta mb-0';
riskReportPendingNotice.hidden = true;
reportCards.before(riskReportPendingNotice);
reportCards.append(riskReportCard.el, checkupReportCard.el);

async function loadReports() {
    riskReportPendingNotice.hidden = currentDetail.riskReportPending !== true;
    riskReportPendingNotice.textContent = currentDetail.hasReport
        ? '風險報告待補，背景自動重試；舊報告仍保留。'
        : '風險報告待補，背景自動重試；目前沒有已儲存的報告。';
    // 兩份報告各自可有可無，分開請求；任一份查無或失敗（已過保留期、暫時錯誤）都只讓該份顯示為空，
    // 不得拖垮整個 load（否則 setupNextUnhandled 也不會跑）
    const [risk, checkup] = await Promise.all([
        currentDetail.hasReport
            ? api.get(`/api/records/${hostId}/${date}/report`).catch(() => null)
            : Promise.resolve(null),
        currentDetail.weeklyCheckup?.hasReport
            ? api.get(`/api/records/${hostId}/${date}/report?kind=weekly_checkup`).catch(() => null)
            : Promise.resolve(null)
    ]);

    riskReportCard.setReport(risk);
    checkupReportCard.setReport(checkup);
}

setupPickBar();
loadPage();
