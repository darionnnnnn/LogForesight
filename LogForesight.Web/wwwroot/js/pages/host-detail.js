/**
 * 主機詳情／風險時間軸（docs/WEB-SPEC.md §9.4）。
 *
 * 時間軸的每一格都可點擊進入該日詳情——這是 §8.4 下鑽規則的另一個入口。
 * 沒有紀錄的日子刻意用不同顏色：「這天沒分析」與「這天沒風險」是完全不同的意思。
 */

import { holdOpening, reportSaveFailure } from '../core/modal-guard.js';
import { api, getCurrentUser, hasCapability, canViewHandlerPage } from '../core/api.js';
import { appUrl } from '../core/paths.js';
import { createSeqGuard } from '../core/async-guards.js';
import { renderError, renderLoading, renderSpinner, renderTable, button, toast, withBusy, guardLoad, sortRows, applyBackfillDaysLimit, headerWithHelp } from '../core/ui.js';
import { metaLine, roleText, statusNote, fact } from '../core/elements.js';
import { categoryName, formatDateTime, formatNumber, severityBadge, riskBadge, statusBadge, SEVERITY_ORDER } from '../core/format.js';
import { renderAiInline, aiPlainText } from '../core/markdown-lite.js';
import { createHostOrders } from './host-orders.js';
import { prtgCategoryShort } from '../core/prtg-sensor-categories.js';

const root = document.getElementById('host-detail');
const hostId = Number(root.dataset.hostId);
let currentDays = 30;
let canMaintainHost = false;
let currentUser = null;
/** 「這台的交辦」：與風險時間軸的天數無關，只建一次（切換天數重載不重建、不重打） */
let hostOrders = null;
const hostUpdateModal = new bootstrap.Modal(document.getElementById('host-update-modal'));

const LEGEND = [
    { key: 'high', label: '高風險', color: 'var(--lf-risk-high)' },
    { key: 'mid', label: '中風險', color: 'var(--lf-timeline-mid)' },
    { key: 'low', label: '低風險', color: 'var(--lf-timeline-low)' },
    { key: 'gap', label: '資料不完整', color: 'var(--lf-timeline-gap)' },
    { key: 'none', label: '無分析紀錄', color: 'var(--lf-timeline-none)' }
];

// 分析本機主機開關（回饋十八輪批次D）：本機主機（Source==='local'）在停用時，「指定主機更新」
// 按鈕點下去只會打到後端的 400（ScheduleController 的 host 分支已擋），不如直接不顯示。
let localAnalysisEnabled = true;

// 取數排程執行中就不能再觸發這台主機的更新（後端會擋）。狀態來自 layout.js 的全站告示輪詢，
// 這裡只訂閱、不自己打 /api/run-activity（事件名與 core/layout.js 的 RUN_ACTIVITY_EVENT 相同）。
//
// **只看取數、不看聯集**：告示的 isRunning 是「取數或 AI 任一在跑」，但後端只在取數執行中
// 擋主機更新，AI 單獨在跑時這個動作是允許的——用聯集會在 AI 分析期間停用按鈕並說
// 「排程執行中」，兩件事都不成立。
const RUN_ACTIVITY_EVENT = 'lf:run-activity';

/** 初值取 layout.js 保存的最後狀態（本模組與 layout 同為 deferred module，正常載入時這裡還是 undefined、
 *  狀態靠下方的事件監聽補上；只有本模組比第一次輪詢回應更晚才載入時，這個初值才派得上用場） */
let schedulerRunning = window.lfRunActivity?.isFetchRun === true;

/** 連按天數時只畫最後一次按的那一份 */
const loadSeq = createSeqGuard();

async function load() {
    const seq = loadSeq.next();
    renderLoading(document.getElementById('host-timeline'), 2, { refresh: true });
    renderLoading(document.getElementById('host-issues'), 3, { refresh: true });

    let detail, user;
    try {
        [detail, user] = await Promise.all([
            api.get(`/api/host-detail/${hostId}?days=${currentDays}`, { silent: true }),
            getCurrentUser()
        ]);
    } catch (err) {
        // 過期請求的失敗不處理：首次載入交出的容器比換天數多，晚到的失敗會把已載好的 PRTG 對應換掉
        if (!loadSeq.isCurrent(seq)) return;
        throw err;
    }
    if (!loadSeq.isCurrent(seq)) return;
    currentUser = user;
    canMaintainHost = hasCapability(user, 'Maintain');

    if (canMaintainHost && detail.source === 'local') {
        const options = await api.get('/api/admin/schedule/options', { silent: true }).catch(() => null);
        if (!loadSeq.isCurrent(seq)) return;
        localAnalysisEnabled = options?.localAnalysisEnabled ?? true;
    }

    renderHeader(detail);
    loadHostOrders(detail);
    renderTimeline(detail);
    renderIssues(detail);
    renderCheckup(detail);
    if (detail.caseGrantOnly === true) {
        renderCaseGrantScopeNotice(document.getElementById('host-prtg'),
            '交辦授與只包含被交辦的問題；不顯示主機整體的 PRTG 對應資訊。');
    } else {
        loadPrtgMapping();
    }
}

/** 「這台的交辦」區塊：自己載入、自己處理失敗（guardLoad 顯示錯誤與重試），不拖慢也不擋住下方的時間軸與問題表 */
function loadHostOrders(detail) {
    if (hostOrders) return;
    hostOrders = createHostOrders({
        hostId,
        hostName: detail.hostName,
        container: document.getElementById('host-orders'),
        currentUser,
        can: hasCapability,
        replyButtonHost: document.getElementById('host-orders-actions'),
        selectedCountEl: document.getElementById('host-orders-selected')
    });
    renderLoading(document.getElementById('host-orders'), 2);
    guardLoad(document.getElementById('host-orders'), () => hostOrders.load());
}

function renderCaseGrantScopeNotice(container, message) {
    if (!container) return;
    container.replaceChildren(statusNote('info', message));
}

/**
 * 頁首卡（DESIGN-SYSTEM §8.5）：主機名稱為主標，作業系統、IP、分級同一列，
 * 其餘次要資訊（Sentinel、群組、負責人、最近回報、角色說明）收成一行 metaLine；
 * 頁面層級動作「指定主機更新」放在頁首卡右側。
 */
function renderHeader(detail) {
    const card = document.createElement('div');
    card.className = 'lf-card';

    const body = document.createElement('div');
    body.className = 'lf-card__body';

    const head = document.createElement('div');
    head.className = 'lf-entity-head';

    const title = document.createElement('h2');
    title.className = 'lf-entity-head__title';
    // NetIQ 主機以 IP 登錄，光看 hostName 認不出是哪台機器——有 Sentinel 回報的顯示名就一併帶出
    title.textContent = detail.displayName ? `${detail.hostName}（${detail.displayName}）` : detail.hostName;
    head.appendChild(title);

    const osBadge = statusBadge(detail.os === 'linux' ? 'Linux' : 'Windows', 'light');
    osBadge.classList.add('border');
    head.appendChild(osBadge);
    if (detail.ipAddress) head.appendChild(roleText('lf-text-meta lf-text-data', detail.ipAddress));
    head.appendChild(statusBadge(detail.tierText ?? '一般', 'neutral'));

    // 指定主機更新（docs/archive/WEB-SCHEDULER-PLAN.md §1.4.5）：就近原則，看著這台主機覺得資料舊了當場按，
    // 只有 Maintain 能觸發（與排程作業頁的立即執行同一組能力）。本機主機在「分析本機主機」
    // 停用時不顯示這顆按鈕：按下去只會打到後端 400，不如不顯示。
    let hasUpdateButton = false;
    if (canMaintainHost && (detail.source !== 'local' || localAnalysisEnabled)) {
        const actions = document.createElement('div');
        actions.className = 'lf-entity-head__actions lf-no-print';
        const updateButton = button('指定主機更新', {
            size: null, opens: 'dialog',
            onClick: () => openHostUpdateModal(detail)
        });
        updateButton.id = 'host-update-open';
        actions.appendChild(updateButton);
        head.appendChild(actions);
        hasUpdateButton = true;
    }
    body.appendChild(head);

    const facts = metaLine([
        fact('所屬 Sentinel', detail.netiqServer || '本機直讀'),
        fact('主機群組', detail.groupNames.length ? detail.groupNames.join('、') : '未分群'),
        fact('負責人', detail.ownerNames.length ? detail.ownerNames.join('、') : '未指定'),
        fact('最近回報', detail.lastReportAt ? formatDateTime(detail.lastReportAt) : '尚未回報'),
        detail.roleDesc ? fact('角色', detail.roleDesc) : null
    ]);
    if (facts) body.appendChild(facts);

    card.appendChild(body);
    document.getElementById('host-header').replaceChildren(card);
    // 按鈕是每次 load() 重建的，須在進 DOM 之後補上目前的停用狀態與說明
    if (hasUpdateButton) applyRunActivityState();
}

const WEEKDAYS = ['一', '二', '三', '四', '五', '六', '日'];

function renderTimeline(detail) {
    const container = document.getElementById('host-timeline');
    if (detail.caseGrantOnly === true) {
        renderCaseGrantScopeNotice(container,
            '交辦授與只包含被交辦的問題；此頁不顯示整台主機的時間軸。');
        return;
    }

    // 依月份（yyyy-MM）分組
    const monthsMap = new Map();
    for (const day of detail.timeline) {
        const monthKey = day.date.substring(0, 7);
        if (!monthsMap.has(monthKey)) {
            monthsMap.set(monthKey, []);
        }
        monthsMap.get(monthKey).push(day);
    }

    const calendarWrap = document.createElement('div');
    calendarWrap.className = 'lf-calendar';

    for (const [monthKey, days] of monthsMap) {
        const monthCard = document.createElement('div');
        monthCard.className = 'lf-calendar__month';

        const [yStr, mStr] = monthKey.split('-');
        const year = parseInt(yStr, 10);
        const month = parseInt(mStr, 10);

        const title = document.createElement('div');
        title.className = 'lf-calendar__title';
        title.textContent = `${year} 年 ${month} 月`;
        monthCard.appendChild(title);

        const weekdaysHeader = document.createElement('div');
        weekdaysHeader.className = 'lf-calendar__weekdays';
        for (const wd of WEEKDAYS) {
            const wdCol = document.createElement('div');
            wdCol.className = 'lf-calendar__weekday';
            wdCol.textContent = wd;
            weekdaysHeader.appendChild(wdCol);
        }
        monthCard.appendChild(weekdaysHeader);

        const grid = document.createElement('div');
        grid.className = 'lf-calendar__grid';

        // 月初以空白補齊對齊星期（一～日：週一為 0，週日為 6）。
        // 前提：detail.timeline 是後端產生的**連續每日**陣列（缺分析的日子也會以 hasRecord=false 佔位），
        // 所以只補月首、之後逐格順排就對得上星期。若日後改成稀疏陣列，這裡要改成依日數字算 grid 位置
        const firstDay = days[0];
        const [firstY, firstM, firstD] = firstDay.date.split('-').map(Number);
        const firstDate = new Date(firstY, firstM - 1, firstD);
        const startWeekday = (firstDate.getDay() + 6) % 7;

        for (let i = 0; i < startWeekday; i++) {
            const emptyCell = document.createElement('span');
            emptyCell.className = 'lf-calendar__cell lf-calendar__cell--empty';
            emptyCell.setAttribute('aria-hidden', 'true');
            grid.appendChild(emptyCell);
        }

        for (const day of days) {
            const cell = document.createElement(day.hasRecord ? 'a' : 'span');
            cell.className = 'lf-calendar__cell lf-timeline-cell';
            cell.dataset.date = day.date;   // 問題發生明細展開時的高亮連動用（docs/archive/FEEDBACK-4-PLAN.md §3）
            cell.style.setProperty('--lf-swatch', cellColor(day));

            const dayNum = parseInt(day.date.split('-')[2], 10);
            cell.textContent = String(dayNum);

            if (day.riskReportPending === true) {
                const marker = document.createElement('span');
                marker.className = 'position-absolute top-0 end-0 lf-text-label';
                marker.textContent = '!';
                marker.setAttribute('aria-hidden', 'true');
                cell.appendChild(marker);
                cell.setAttribute('aria-label', `${day.date}｜${day.riskLevel || '風險'}｜風險報告待補，背景自動重試`);
            }

            if (day.riskLevel) {
                cell.dataset.risk = day.riskLevel;
            }

            if (day.hasRecord) {
                cell.href = appUrl(`/records/${hostId}/${day.date}`);
                cell.title = `${day.date}｜${day.riskLevel}風險${day.headline ? '｜' + aiPlainText(day.headline) : ''}${day.riskReportPending === true ? '｜風險報告待補，背景自動重試' : ''}`;
            } else {
                // 這天沒有分析紀錄——可能是排程沒跑、機器關機，不是「沒問題」
                cell.title = `${day.date}｜無分析紀錄`;
            }

            grid.appendChild(cell);
        }

        monthCard.appendChild(grid);
        calendarWrap.appendChild(monthCard);
    }

    container.replaceChildren(calendarWrap);
    renderLegend();
}

function cellColor(day) {
    if (!day.hasRecord) return 'var(--lf-timeline-none)';
    if (day.riskLevel === '高') return 'var(--lf-risk-high)';
    if (day.riskLevel === '中') return 'var(--lf-timeline-mid)';
    if (day.hasCoverageGap) return 'var(--lf-timeline-gap)';
    return 'var(--lf-timeline-low)';
}

function renderLegend() {
    const legend = document.getElementById('timeline-legend');
    legend.replaceChildren();

    for (const item of LEGEND) {
        const wrap = document.createElement('span');
        wrap.className = 'd-flex align-items-center gap-1';

        const swatch = document.createElement('span');
        swatch.className = 'rounded d-inline-block lf-swatch lf-swatch--md';
        swatch.style.setProperty('--lf-swatch', item.color);
        swatch.dataset.legend = item.key;   // 圖例與格子共用不靠顏色的線索（中風險底線、無紀錄空框）

        wrap.append(swatch, roleText('lf-text-meta', item.label));
        legend.appendChild(wrap);
    }
}

const ISSUE_COLUMNS = [
    {
        // 來源名可能是不含空白的長字串（同說明欄），任意斷行才不會把整張表撐出畫面
        title: '來源 / Event',
        className: 'lf-col-share lf-break-anywhere',
        sortKey: 'source',
        sortValue: s => s.issueLabel,
        render: s => roleText('lf-text-title', s.issueLabel)
    },
    {
        title: '分類',
        className: 'lf-col-nowrap',
        sortKey: 'category',
        sortValue: s => categoryName(s.category),
        render: s => roleText('lf-text-meta', categoryName(s.category))
    },
    {
        title: '嚴重度',
        className: 'lf-col-nowrap',
        sortKey: 'severity',
        sortDefaultDir: 'asc',
        sortValue: s => SEVERITY_ORDER.indexOf(s.maxSeverity),
        render: s => severityBadge(s.maxSeverity)
    },
    {
        title: '總次數',
        className: 'text-end lf-col-nowrap',
        sortKey: 'totalCount',
        sortDefaultDir: 'desc',
        sortValue: s => s.totalCount,
        render: s => roleText('lf-text-data', formatNumber(s.totalCount))
    },
    {
        title: '出現天數',
        className: 'text-end lf-col-nowrap',
        sortKey: 'daysSeen',
        sortDefaultDir: 'desc',
        sortValue: s => s.daysSeen,
        render: s => roleText('lf-text-data', formatNumber(s.daysSeen))
    },
    {
        title: '最近出現',
        className: 'lf-col-nowrap',
        sortKey: 'lastSeenDate',
        sortDefaultDir: 'desc',
        sortValue: s => s.lastSeenDate,
        render: s => lastSeenLink(s)
    },
    {
        // 說明是規則描述，可能是不含空白的長字串：任意斷行，否則這一欄會撐到上萬 px、把其他欄推出畫面
        title: '說明',
        className: 'lf-col-share lf-break-anywhere',
        sortKey: 'knownIssue',
        sortValue: s => s.knownIssue || '',
        render: s => roleText('lf-text-meta', s.knownIssue || '')
    }
];

/** 重點問題進頁只列前幾個，其餘按「顯示全部」才列出；按過之後排序與切換天數都維持 */
const ISSUES_PREVIEW_COUNT = 10;
let issuesShowAll = false;
let issuesSort = null;
let currentDetail = null;

/**
 * 重點問題（期間彙總，docs/archive/FEEDBACK-3-PLAN.md #4；docs/archive/FEEDBACK-4-PLAN.md §3 再改版）：
 * 問題查詢「依主機」下鑽進來原本只看得到時間軸色格，逐格點日期才看得到問題——這裡直接
 * 列出期間內出現過的問題。點列展開發生明細（rowDetail，不離頁）：頻率統計／案件資訊／
 * 逐日狀態，並把時間軸上這個問題出現過的日子高亮連動。「最近出現」欄的日期連結
 * 取代原本的整列連結（rowHref 與 rowDetail 互斥），跨日需求改走這個連結。
 */
function renderIssues(detail) {
    currentDetail = detail;
    // 重建表格（首次載入、排序）時所有列都回到收合：面板的展開旗標與時間軸高亮一起歸零，
    // 否則排序前展開那列晚到的回應仍會替已收合的列上色
    for (const panel of openPanels) panel.reset();
    openPanels.clear();
    releaseHighlight(highlightOwner);
    if (detail.caseGrantOnly === true) {
        renderCaseGrantScopeNotice(document.getElementById('host-issues'),
            '交辦授與只包含被交辦的問題；此頁不顯示整台主機的問題摘要。');
        return;
    }
    const rows = sortRows(detail.topSignatures, ISSUE_COLUMNS, issuesSort);
    renderTable(document.getElementById('host-issues'), {
        columns: ISSUE_COLUMNS,
        rows,
        sort: issuesSort,
        onSort: (key, dir) => {
            issuesSort = { key, dir };
            renderIssues(currentDetail);
        },
        onRowExpand: (s, cell) => {
            const panel = occurrenceDetailPanels.get(s) || occurrenceDetailPanel(s);
            occurrenceDetailPanels.set(s, panel);
            cell.appendChild(panel.element);
            return panel.setOpen(true);
        },
        onRowToggle: (s, expanded) => occurrenceDetailPanels.get(s)?.setOpen(expanded),
        // 時間軸的灰格＝「這天沒分析」，不是「沒問題」；空狀態的 hint 呼應同一個原則，
        // 避免使用者把「期間內沒有重點問題」誤讀成「這台主機根本沒被監控」
        empty: { title: '期間內未偵測到問題', hint: '時間軸灰格代表該日無分析紀錄，與「這天沒風險」是不同的意思。' }
    });
    if (!issuesShowAll) previewIssueRows(document.getElementById('host-issues'), rows.length);
}

/** 超過預覽筆數的列只在畫面上藏起（d-print-table-row：列印仍全部印出） */
function previewIssueRows(container, total) {
    if (total <= ISSUES_PREVIEW_COUNT) return;
    const extra = [...container.querySelector('tbody').children]
        .filter(row => !row.classList.contains('lf-row-detail'))
        .slice(ISSUES_PREVIEW_COUNT);
    for (const row of extra) row.classList.add('d-none', 'd-print-table-row');

    const bar = document.createElement('div');
    bar.className = 'p-2 text-center lf-no-print';
    bar.appendChild(button(`顯示全部 ${formatNumber(total)} 個問題`, {
        onClick: () => {
            issuesShowAll = true;
            for (const row of extra) row.classList.remove('d-none', 'd-print-table-row');
            bar.remove();
            extra[0].focus();
        }
    }));
    container.appendChild(bar);
}

// 每個問題簽章一份面板狀態：排序重建表格時沿用，已取得的明細不必重打 API
const occurrenceDetailPanels = new WeakMap();
// 目前展開中的面板（重建表格時要一起收合）、時間軸高亮的持有者與最後展開的面板：
// 高亮只有一份，由最後展開的列持有——兩列都展開時先點的那列晚到的回應不得蓋掉後點的列，
// 收合別列也不得清掉它的高亮
const openPanels = new Set();
let highlightOwner = null;
let lastOpenedPanel = null;

function claimHighlight(panel, dates) {
    if (lastOpenedPanel !== panel) return;
    highlightOwner = panel;
    highlightTimeline(dates);
}

function releaseHighlight(panel) {
    if (!panel) return;
    if (lastOpenedPanel === panel) lastOpenedPanel = null;
    if (highlightOwner !== panel) return;
    highlightOwner = null;
    clearTimelineHighlight();
}

function lastSeenLink(signature) {
    const link = document.createElement('a');
    link.href = appUrl(`/records/${hostId}/${signature.lastSeenDate}`);
    link.textContent = signature.lastSeenDate;
    link.className = 'lf-text-data';
    link.title = '前往這天的風險日詳情';
    link.addEventListener('click', event => event.stopPropagation());
    return link;
}

/**
 * 問題發生明細展開列（docs/archive/FEEDBACK-4-PLAN.md §3）：lazy fetch——renderTable 以 onRowExpand
 * 在首次展開才建面板、onRowToggle 通知之後每次展開／收合，不必再等節點插入 DOM 後手掛 click 監聽。
 * 回傳 { element, setOpen }：setOpen(true) 展開並（必要時）取資料後高亮時間軸；setOpen(false)
 * 收合並清掉高亮。回應抵達時若該列已收合就只渲染內容、不高亮（否則收合列會替時間軸上色）。
 * cachedDates 只抓一次，收合再展開不重打 API、也不必重新渲染內容。
 */
function occurrenceDetailPanel(signature) {
    const container = document.createElement('div');

    container.appendChild(roleText('lf-text-meta', '展開檢視發生明細…'));

    let cachedDates = null;
    let expanded = false;
    let inFlight = null;
    const panel = { element: container, setOpen, reset };

    function load() {
        if (cachedDates) {
            claimHighlight(panel, cachedDates);
            return inFlight;
        }
        // 回應未到前收合再展開：沿用進行中的請求，不重打也不重畫兩次
        if (inFlight) return inFlight;
        inFlight = fetchAndRender().finally(() => { inFlight = null; });
        return inFlight;
    }

    async function fetchAndRender() {
        renderSpinner(container);

        try {
            const params = new URLSearchParams({ source: signature.source, eventId: String(signature.eventId), days: String(currentDays) });
            const data = await api.get(`/api/host-detail/${hostId}/issues?${params.toString()}`, { silent: true });
            cachedDates = data.occurrences.map(o => o.date);
            renderOccurrencePanel(container, data);
            if (expanded) claimHighlight(panel, cachedDates);
        } catch {
            container.replaceChildren(statusNote('error', '載入發生明細失敗，請重新整理頁面後再試。'));
            cachedDates = null;   // 失敗不快取，下次展開可以重試
        }
    }

    function setOpen(open) {
        expanded = open;
        if (open) {
            openPanels.add(panel);
            lastOpenedPanel = panel;
            return load();
        } else {
            openPanels.delete(panel);
            releaseHighlight(panel);
        }
        return null;
    }

    /** 表格重建、列已收合但沒有經過 onRowToggle：只收旗標，高亮由呼叫端統一清 */
    function reset() {
        expanded = false;
    }

    return panel;
}

function renderOccurrencePanel(container, data) {
    container.replaceChildren();

    const statParts = [
        `出現 ${data.stats.daysSeen} 天`,
        `總次數 ${formatNumber(data.stats.totalCount)}`,
        data.stats.avgGapDays != null ? `平均間隔 ${data.stats.avgGapDays.toFixed(1)} 天` : null,
        `最長連續 ${data.stats.longestStreak} 天`,
        `首見 ${data.stats.firstSeen}～最近 ${data.stats.lastSeen}`
    ].filter(Boolean);
    const stats = metaLine(statParts, { className: 'mb-3' });
    if (stats) container.appendChild(stats);

    if (data.case) {
        const caseRow = document.createElement('div');
        caseRow.className = 'lf-hint mb-3';
        const closedNote = data.case.closedAt ? '（已結案）' : '（進行中）';
        if (data.case.handlerId) {
            // 只有本人或具 Assign／ViewAll 才開得了處理人頁，其餘只輸出姓名文字
            const linkable = canViewHandlerPage(currentUser, data.case.handlerId);
            const link = document.createElement(linkable ? 'a' : 'span');
            if (linkable) link.href = appUrl(`/handlers/${data.case.handlerId}`);
            link.textContent = data.case.handlerName;
            link.addEventListener('click', event => event.stopPropagation());
            caseRow.append(`交辦處理人：`, link, ` ｜ 狀態：${data.case.statusText}${closedNote} ｜ 涵蓋自 ${data.case.firstLinkedDate} 起`);
        } else {
            caseRow.textContent = `交辦狀態：${data.case.statusText}${closedNote} ｜ 涵蓋自 ${data.case.firstLinkedDate} 起`;
        }
        container.appendChild(caseRow);
    }

    if (data.occurrences.length === 0) {
        container.appendChild(roleText('lf-text-meta', '目前篩選期間內沒有發生紀錄。'));
        return;
    }

    const tableHost = document.createElement('div');
    renderTable(tableHost, {
        columns: [
            {
                title: '日期',
                render: occurrence => {
                    const link = document.createElement('a');
                    link.href = appUrl(`/records/${hostId}/${occurrence.date}`);
                    link.className = 'lf-text-data';
                    link.textContent = occurrence.date;
                    return link;
                }
            },
            { title: '當日次數', className: 'text-end', render: occurrence => roleText('lf-text-data', formatNumber(occurrence.count)) },
            { title: '日風險', render: occurrence => riskBadge(occurrence.riskLevel) },
            {
                title: '處理狀態',
                render: occurrence => {
                    const statusCell = document.createElement('span');
                    statusCell.append(document.createTextNode(occurrence.statusText ?? ''));
                    if (occurrence.fromCase) {
                        const note = roleText('lf-text-meta', '（交辦逐日同步）');
                        note.classList.add('ms-1');
                        statusCell.appendChild(note);
                    }
                    return statusCell;
                }
            }
        ],
        rows: [...data.occurrences].reverse()   // 最近的排最上面
    });
    container.appendChild(tableHost);
}

/** 時間軸連動高亮：這個問題出現過的日子加外框，其餘日子淡化（docs/archive/FEEDBACK-4-PLAN.md §3） */
function highlightTimeline(dates) {
    const set = new Set(dates);
    for (const cell of document.querySelectorAll('#host-timeline [data-date]')) {
        const match = set.has(cell.dataset.date);
        cell.classList.toggle('lf-timeline-cell--highlight', match);
        cell.classList.toggle('lf-timeline-cell--dim', !match);
    }
}

function clearTimelineHighlight() {
    for (const cell of document.querySelectorAll('#host-timeline [data-date]')) {
        cell.classList.remove('lf-timeline-cell--highlight', 'lf-timeline-cell--dim');
    }
}

function renderCheckup(detail) {
    if (!detail.latestCheckup) return;

    document.getElementById('checkup-card').classList.remove('d-none');
    const container = document.getElementById('host-checkup');

    const date = metaLine([`${detail.latestCheckup.checkupDate}` +
        (detail.latestCheckup.hasFindings ? '' : '（本期無累積性異常）')], { className: 'mb-2' });

    const conclusion = document.createElement('div');
    renderAiInline(conclusion, detail.latestCheckup.conclusion);

    container.replaceChildren(date, conclusion);
}

function openHostUpdateModal(detail) {
    document.getElementById('host-update-message').textContent =
        `重新分析「${detail.hostName}」的缺漏日；已分析過的日子會略過，不會重複產生紀錄。`;
    const backfillInput = document.getElementById('host-update-backfill');
    if (backfillInput) {
        backfillInput.value = '';
    }
    applyBackfillDaysLimit(
        'host-update-backfill',
        'host-update-backfill-help',
        detail.maxBackfillDays,
        `往回檢查幾天內有沒有缺漏或需要補跑的日子（上限 ${detail.maxBackfillDays} 天），已完成的日子不會重跑。只影響這次執行，不會改到設定值；留空則沿用 NetIQ 維護頁設定的回望天數（本機主機不受此影響）。`
    );
    hostUpdateModal.show();
}

/** 取數執行中的說明文字（兩處共用同一句） */
const RUN_BUSY_NOTE_TEXT = '取數執行中，結束後可用。';

/**
 * 排程執行中時停用「指定主機更新」，並在**按鈕旁**與**表單內**各說明一次原因。
 *
 * 用 disabled 加說明而不是隱藏按鈕：按鈕消失會讓使用者以為自己的權限被拿掉了，
 * 「暫時不能按」與「你不能按」是兩件事，畫面上必須分得出來。
 *
 * **兩處都要有**：頁面上那顆按鈕被停用後 modal 就打不開了，說明只放在 modal 裡等於看不到，
 * 使用者面對的仍是一顆沒有理由的灰按鈕；而 modal 已經開著時排程才開始的話，
 * 灰掉的是 modal 內的送出鈕，那時要解釋的是它。
 */
function applyRunActivityState() {
    for (const id of ['host-update-open', 'host-update-submit']) {
        const button = document.getElementById(id);
        if (button) button.disabled = schedulerRunning;
    }

    for (const note of ensureRunActivityNotes()) {
        note.classList.toggle('d-none', !schedulerRunning);
    }
}

/** 說明文字元素（HostDetail.cshtml 沒有這兩行，第一次需要時就地補上） */
function ensureRunActivityNotes() {
    const notes = [];

    // 按鈕旁：解釋頁面上那顆「指定主機更新」為什麼是灰的。按鈕每次 load() 重建，
    // 說明也跟著掛回同一個容器，所以這裡以按鈕的父容器為準而不是快取節點。
    const openButton = document.getElementById('host-update-open');
    if (openButton?.parentElement) {
        let inlineNote = document.getElementById('host-update-busy-note-inline');
        if (!inlineNote || inlineNote.parentElement !== openButton.parentElement) {
            inlineNote?.remove();
            inlineNote = document.createElement('span');
            inlineNote.id = 'host-update-busy-note-inline';
            inlineNote.className = 'lf-text-meta d-none';
            inlineNote.textContent = RUN_BUSY_NOTE_TEXT;
            openButton.parentElement.appendChild(inlineNote);
        }
        notes.push(inlineNote);
    }

    // 表單內：解釋 modal 開著時送出鈕為什麼是灰的
    const form = document.getElementById('host-update-form');
    const modalBody = form?.querySelector('.modal-body');
    if (modalBody) {
        let note = document.getElementById('host-update-busy-note');
        if (!note) {
            note = document.createElement('div');
            note.id = 'host-update-busy-note';
            note.className = 'lf-text-meta mt-2 d-none';
            note.textContent = RUN_BUSY_NOTE_TEXT;
            modalBody.appendChild(note);
        }
        notes.push(note);
    }

    return notes;
}

window.addEventListener(RUN_ACTIVITY_EVENT, event => {
    schedulerRunning = event.detail?.isFetchRun === true;
    applyRunActivityState();
});

document.getElementById('host-update-form').addEventListener('submit', async event => {
    event.preventDefault();

    const backfillDays = document.getElementById('host-update-backfill').value;
    const submitButton = document.getElementById('host-update-submit');
    const updateElement = document.getElementById('host-update-modal');
    const restore = withBusy(submitButton, '送出中', updateElement);
    const sameOpening = holdOpening(updateElement);
    try {
        const result = await api.post('/api/admin/schedule/run', {
            scope: 'host',
            hostId,
            backfillDays: backfillDays ? Number(backfillDays) : null
        }, { silent: true });
        toast(result.message, result.started ? 'success' : 'warning');
        if (result.started) {
            if (sameOpening()) hostUpdateModal.hide();
        }
    } catch (error) {
        reportSaveFailure(error, sameOpening, '主機更新', { form: false });
    } finally {
        sameOpening.done();
        restore();
    }
});

// ── PRTG 監控對應 ─────────────────────────────────────────────────────────

async function loadPrtgMapping() {
    const container = document.getElementById('host-prtg');
    if (!container) return;
    renderLoading(container, 2, { refresh: true });

    try {
        const data = await api.get(`/api/host-detail/${hostId}/prtg`, { silent: true });
        if (!data || !data.devices || data.devices.length === 0) {
            container.replaceChildren(data?.ipExcluded
                ? statusNote('info', `此主機 IP（${data.excludedIp || ''}）已排除 PRTG 對應，因此不會建立 device 對應，也不會取數。`)
                : roleText('lf-text-meta', '這台主機目前沒有對應到 PRTG device'));
            return;
        }

        renderPrtgDevices(container, data);
    } catch {
        // 讀不到不等於沒有對應
        renderError(container, { message: 'PRTG 對應讀取失敗。', onRetry: loadPrtgMapping });
    }
}

// 「數值資料」欄各原因的意思（原因名稱與後端 PrtgValueReasonText 一致）
const PRTG_VALUE_REASON_HELP = '就緒：有效日已達規則要求的天數（預設 28 天），可以判斷趨勢。'
    + '有效日不足：有效日還沒達到規則要求的天數，欄內寫「資料累積中」。'
    + '品質不足：有些小時取樣太少不採用，有效日湊不滿。'
    + '值不合理：有超出合理範圍的數值不採用，有效日湊不滿。'
    + '固定值：最近 7 個有效日每小時的值完全相同。'
    + '單位未知：系統不知道這種 sensor 的數值代表什麼，例如百分比是已用還是可用。'
    + '對應無效：這顆 sensor 的裝置沒有對應到這台主機。';

// PRTG sensor 狀態徽章：暫停優先；其餘依狀態字串前綴（不分大小寫）判定色系，
// 文字顯示原字串（保留「Down (Acknowledged)」這類括號變體），空值顯示「未知」。
function prtgSensorStatusBadge(sensor) {
    if (sensor.paused) return { text: '已暫停', variant: 'secondary' };
    const raw = (sensor.status ?? '').trim();
    if (!raw) return { text: '未知', variant: 'secondary' };
    const lower = raw.toLowerCase();
    if (lower.startsWith('down')) return { text: raw, variant: 'danger' };
    if (lower.startsWith('warning')) return { text: raw, variant: 'warning' };
    if (lower.startsWith('up')) return { text: raw, variant: 'success' };
    return { text: raw, variant: 'secondary' };
}

function badge(text, variant) {
    const el = document.createElement('span');
    el.className = `lf-badge lf-badge--${variant}`;
    el.textContent = text;
    return el;
}

function renderPrtgDevices(container, data) {
    container.replaceChildren();

    if (data.ipExcluded) {
        const warn = statusNote('info', '此主機 IP 在排除清單中，以下對應來自人工指定。');
        warn.classList.add('mb-3');
        container.appendChild(warn);
    }

    for (const device of data.devices) {
        const devCard = document.createElement('div');
        devCard.className = 'mb-3 pb-3 border-bottom';

        const devHeader = document.createElement('div');
        devHeader.className = 'd-flex justify-content-between align-items-center mb-2 flex-wrap gap-2';

        const devTitle = roleText('lf-text-title', device.name
            ? `${device.name}（objid ${device.deviceObjid}${device.ip ? `，${device.ip}` : ''}）`
            : `PRTG Device: ${device.deviceObjid}${device.ip ? ` (${device.ip})` : ''}`);

        const devMeta = metaLine([
            // 正常對應不必說；衝突＝同一個 IP 對到多台主機
            device.mapStatus === 'conflict' ? 'IP 共用' : null,
            data.mapDate ? `基準日：${data.mapDate.split('T')[0]}` : null,
            device.note ? `備註：${device.note}` : null
        ]);

        devHeader.append(devTitle);
        if (devMeta) devHeader.append(devMeta);
        devCard.appendChild(devHeader);

        if (!device.sensors || device.sensors.length === 0 || device.sensorCount === 0) {
            devCard.appendChild(roleText('lf-text-meta', 'PRTG 資料準備中：新對應的裝置正在補抓感測器，通常幾分鐘內完成。'));
        } else {
            const sensorHost = document.createElement('div');
            renderTable(sensorHost, {
                columns: [
                    { title: 'Sensor ID', render: s => roleText('lf-text-data', String(s.objid)) },
                    { title: '名稱', truncate: true, render: s => s.name ?? '' },
                    { title: '類型', render: s => s.sensorType || '-' },
                    { title: '類別', render: s => prtgCategoryShort(s.category) || '—' },
                    {
                        title: '狀態',
                        render: s => {
                            const status = prtgSensorStatusBadge(s);
                            return badge(status.text, status.variant);
                        }
                    },
                    {
                        title: '數值資料',
                        renderHeader: () => headerWithHelp('數值資料', PRTG_VALUE_REASON_HELP, '數值資料'),
                        render: s => {
                            const valueTd = document.createElement('span');
                            if (!s.valueReasonCode) {
                                valueTd.textContent = '—';
                            } else if (s.valueReasonCode === 'Ready') {
                                valueTd.appendChild(badge('就緒', 'success'));
                            } else if (s.valueReasonCode === 'InsufficientDays') {
                                valueTd.appendChild(badge(`資料累積中 ${s.validDays ?? 0}／${s.requiredDays ?? 0} 日`, 'secondary'));
                            } else {
                                valueTd.appendChild(badge(s.valueReason || s.valueReasonCode, 'warning'));
                            }
                            return valueTd;
                        }
                    }
                ],
                rows: device.sensors
            });
            devCard.appendChild(sensorHost);
        }

        container.appendChild(devCard);
    }

    if (canMaintainHost) {
        const linkRow = document.createElement('div');
        linkRow.className = 'mt-2';
        const link = document.createElement('a');
        link.href = appUrl('/admin/prtg#probe');
        link.textContent = '查看數值資料就緒度';
        linkRow.appendChild(link);
        container.appendChild(linkRow);
    }
}

/** 查無主機或無權限時整頁只留一塊說明 */
const unavailablePage = { page: document.getElementById('host-detail'), backLink: { href: '/records', text: '返回問題查詢' } };

// 切換時間軸天數：期間變了，時間軸與重點問題都要重取
for (const dayButton of document.querySelectorAll('[data-days]')) {
    dayButton.addEventListener('click', () => {
        const days = Number(dayButton.dataset.days);
        if (days === currentDays) return;
        currentDays = days;
        for (const other of document.querySelectorAll('[data-days]')) {
            const active = other === dayButton;
            other.classList.toggle('active', active);
            other.setAttribute('aria-pressed', String(active));
        }
        guardLoad([document.getElementById('host-timeline'), document.getElementById('host-issues')], load, unavailablePage);
    });
}

guardLoad([
    document.getElementById('host-timeline'),
    document.getElementById('host-issues'),
    document.getElementById('host-prtg')
], load, unavailablePage);
