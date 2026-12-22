/**
 * 使用者詳細（docs/archive/FEEDBACK-11-PLAN.md §3）：管理視角的單一使用者全貌。
 *
 * 兩支 API 各司其職，不重複第二套投影：
 * - `api/admin/users/{id}/detail`：基本資料／群組／能力／**此人**的可見主機／被指派歷程
 * - `api/handlers/{id}/workload`：進行中案件與被指派風險日（與工作頁同一份推導規則）
 *
 * 可見主機以**被查看者**為準，與 handler-detail.js（以檢視者可見範圍過濾）刻意不同。
 */

import { api, getCurrentUser, hasCapability } from '../core/api.js';
import { appUrl, recordDetailUrl } from '../core/paths.js';
import { renderTable, renderLoading, renderError, renderPagination, kpiStrip, guardLoad, linkButton } from '../core/ui.js';
import { metaLine, roleText, statusNote, fact } from '../core/elements.js';
import { formatNumber, formatUserName, formatDateTime, riskBadge, statusText, dueCell } from '../core/format.js';
import { createSeqGuard } from '../core/async-guards.js';

const root = document.getElementById('user-detail');
const userId = Number(root.dataset.userId);

/**
 * 目前登入者。**必須在 load() 裡先取好再渲染**——`getCurrentUser()` 是 async，
 * 在同步的渲染函式裡直接呼叫會拿到 Promise（`promise.isServerAdmin` 是 undefined，
 * 任何比較都恆為 false，而且不會報錯）。本頁曾因此讓整個 §H4 的修復完全沒有生效。
 * 它有快取，放進既有的 Promise.all 是零額外成本。
 */
let currentUser = null;

/** 進行中案件／未結案風險日每頁筆數（沿用後端預設 20）；兩表各自帶自己的頁碼 */
const WORKLOAD_PAGE_SIZE = 20;

/** 未結案的判定在後端（unresolvedOnly，沿用 DTO 的 IsUnresolved 來源），前端不再自行過濾 */
function workloadUrl(casesPage, daysPage) {
    return `/api/handlers/${userId}/workload?unresolvedOnly=true&casesPage=${casesPage}&daysPage=${daysPage}&pageSize=${WORKLOAD_PAGE_SIZE}`;
}

async function load() {
    renderLoading(document.getElementById('user-visible-hosts'), 3);
    renderLoading(document.getElementById('user-open-work'), 3);
    renderLoading(document.getElementById('user-closed-work'), 2);
    renderLoading(document.getElementById('user-assignment-history'), 3);

    // 兩支端點平行取：detail 查無此人會 404，workload 也會，訊息由 guardLoad 呈現一次
    const [detail, workload, me] = await Promise.all([
        api.get(`/api/admin/users/${userId}/detail`, { silent: true }),
        api.get(workloadUrl(1, 1), { silent: true }),
        getCurrentUser()
    ]);
    currentUser = me;

    renderHeader(detail);
    renderKpi(detail, workload);
    loadVisibleHosts(1);
    renderOpenWork(workload);
    renderClosedWork(detail.assignmentHistory);
    renderAssignmentHistory(detail.assignmentHistory);
}

/**
 * 頁首卡（DESIGN-SYSTEM §8.5）：使用者名稱為主標，啟用狀態與所屬群組同一列，
 * 頁面層級動作「開啟工作頁」放在頁首卡右側；Email、上次登入、能力收成一行 metaLine。
 */
function renderHeader(detail) {
    const user = detail.user;

    const card = document.createElement('div');
    card.className = 'lf-card';

    const body = document.createElement('div');
    body.className = 'lf-card__body';

    const head = document.createElement('div');
    head.className = 'lf-entity-head';

    const title = document.createElement('h2');
    title.className = 'lf-entity-head__title';
    title.textContent = formatUserName(user.displayName, user.account);
    head.appendChild(title);

    head.appendChild(badge(user.active ? '啟用' : '停用', user.active ? 'success' : 'secondary'));

    for (const group of detail.groups) {
        const text = group.active ? `${group.groupName}（${group.role}）` : `${group.groupName}（${group.role}．已停用）`;
        head.appendChild(badge(text, group.active ? 'light' : 'secondary', !group.active));
    }
    if (detail.groups.length === 0) {
        head.appendChild(badge('未指派群組', 'warning'));
    }

    const actions = document.createElement('div');
    actions.className = 'lf-entity-head__actions lf-no-print';
    actions.appendChild(linkButton('開啟工作頁', appUrl(`/handlers/${user.userId}`), { variant: 'outline-secondary', size: null }));
    head.appendChild(actions);
    body.appendChild(head);

    const facts = metaLine([
        fact('Email', user.email || '未填'),
        fact('上次登入', user.lastLoginAt ? formatDateTime(user.lastLoginAt) : '從未登入'),
        fact('能力', detail.capabilities.length > 0 ? detail.capabilities.join('、') : '無（未指派群組且非任何主機的負責人）')
    ]);
    if (facts) body.appendChild(facts);

    if (!user.active) {
        const note = roleText('lf-text-meta', '此帳號已停用：無法登入，且不具任何可見範圍；交辦紀錄是歷史事實，仍保留於下方。');
        note.classList.add('d-block', 'mt-1');
        body.appendChild(note);
    }

    card.appendChild(body);
    document.getElementById('user-detail-header').replaceChildren(card);
}

function badge(text, variant, muted = false) {
    const span = document.createElement('span');
    span.className = `lf-badge lf-badge--${variant}${variant === 'light' ? ' border' : ''}`;
    if (muted) span.classList.add('text-decoration-line-through');
    span.textContent = text;
    return span;
}

/**
 * 這一頁同時呈現兩種可見範圍規則的資料（體檢 H4）：
 *   - `detail`（可見主機／被指派歷程）以**被查看者**為準
 *   - `workload`（處理中案件／逾期）以**檢視者**為準（§9.4a 既有規則）
 *
 * ViewAll 帳號下兩者結果相同，矛盾看不出來；但 serverAdmin 依 §6.2 沒有任何業務資料範圍，
 * 於是上方 KPI 顯示「處理中案件 0」、下方歷程卻列出 2 筆處理中——畫面在說謊。
 * serverAdmin 正好是正式部署第一天唯一能登入的帳號，也是 AD 停擺時的救援入口。
 *
 * 採體檢建議的第 2 案：**維持兩支 API 各司其職，但畫面要誠實**——標示工作負載是以
 * 檢視者範圍呈現；檢視者完全沒有業務範圍時直接換成說明卡，不顯示會被誤讀的「0」。
 */
function viewerHasNoBusinessScope() {
    return currentUser?.isServerAdmin === true;
}

/** 工作負載以檢視者的可見範圍計算；只有看不到全部主機的人，數字才可能少於此人實際的工作 */
function viewerSeesAllHosts() {
    return hasCapability(currentUser, 'ViewAll');
}

function renderKpi(detail, workload) {
    const container = document.getElementById('user-detail-kpi');
    container.replaceChildren();

    const scopeNote = viewerSeesAllHosts() ? undefined : '以您的可見範圍計算，可能不完整';
    const noScope = viewerHasNoBusinessScope();

    const cards = [
        { value: detail.visibleHostCount, label: '可見主機' },
        // 這兩張來自 workload（檢視者範圍），與左右兩張的母體不同，必須講出來
        { value: workload.openCaseCount, label: '處理中案件', hint: scopeNote, viewerScoped: true },
        { value: detail.assignmentHistory.filter(h => h.closed && h.status !== 'reassigned').length, label: '已結案案件' },
        {
            value: workload.overdueCount,
            label: '逾期',
            variant: workload.overdueCount > 0 ? 'danger' : 'secondary',
            hint: scopeNote,
            viewerScoped: true
        }
    ];

    const col = document.createElement('div');
    col.className = 'col-12';
    col.appendChild(kpiStrip([{
        cards: cards.map(c => {
            // 檢視者沒有任何業務範圍時，「0」是規則的產物而不是事實——顯示「—」並說明
            const noValue = c.viewerScoped && noScope;
            const note = noValue ? '您的帳號沒有業務資料範圍，無法計算' : c.hint;
            return {
                value: noValue ? '—' : formatNumber(c.value),
                label: c.label,
                variant: noValue ? undefined : c.variant,
                sub: note,
                title: note
            };
        })
    }]));
    container.appendChild(col);
}

/** 可見主機每頁台數 */
const VISIBLE_HOSTS_PAGE_SIZE = 20;

/** 可見主機與進行中項目各一個請求序號：連點換頁時只畫最後一次的結果 */
const visibleHostsSeq = createSeqGuard();
const workloadSeq = createSeqGuard();

/** 可見主機清單：伺服器端分頁（授權到大群組的人可見數千台） */
async function loadVisibleHosts(page) {
    const seq = visibleHostsSeq.next();
    const container = document.getElementById('user-visible-hosts');
    let pager = document.getElementById('user-visible-hosts-pager');
    if (!pager) {
        pager = document.createElement('nav');
        pager.id = 'user-visible-hosts-pager';
        pager.className = 'mt-2';
        container.after(pager);
    }
    renderLoading(container, 3);
    let result;
    try {
        result = await api.get(`/api/admin/users/${userId}/visible-hosts?page=${page}&pageSize=${VISIBLE_HOSTS_PAGE_SIZE}`);
    } catch {
        if (visibleHostsSeq.isCurrent(seq)) renderError(container, { message: '載入可見主機失敗', onRetry: () => loadVisibleHosts(page) });
        return;
    }
    if (!visibleHostsSeq.isCurrent(seq)) return;
    // 資料變少後頁碼可能超出範圍：退到最後一頁重取一次
    const lastPage = Math.ceil(result.total / result.pageSize);
    if (!result.items.length && lastPage >= 1 && page > lastPage) {
        await loadVisibleHosts(lastPage);
        return;
    }
    renderVisibleHosts(result.items, result.total);
    renderPagination(pager, {
        page: result.page,
        totalPages: Math.ceil(result.total / result.pageSize),
        onPage: next => loadVisibleHosts(next)
    });
}

function renderVisibleHosts(hosts, total) {
    document.getElementById('visible-host-count').textContent = `共 ${formatNumber(total)} 台`;

    renderTable(document.getElementById('user-visible-hosts'), {
        columns: [
            // 短值欄依內容收緊靠左；群組（可能是多個群組的長字串）放最後當吸收欄、可換行，
            // 寬螢幕多出的寬度留在列尾，不會把「可見來源」推到最右邊、中間空一大段
            { title: '主機', className: 'lf-col-nowrap', truncate: true, render: h => roleText('lf-text-title', h.hostName) },
            { title: 'IP', className: 'lf-col-nowrap', render: h => roleText('lf-text-data', h.ipAddress ?? '') },
            { title: '作業系統', className: 'lf-col-nowrap', render: h => roleText('lf-text-meta', h.os === 'linux' ? 'Linux' : 'Windows') },
            { title: '可見來源', className: 'lf-col-nowrap', render: h => visibilitySourceCell(h) },
            { title: '群組', render: h => roleText('lf-text-meta', h.groupNames.join('、')) }
        ],
        rows: hosts,
        rowHref: h => `/hosts/${h.hostId}`,
        empty: {
            title: '這位使用者看不到任何主機',
            hint: '請於「群組與授權」頁把他所屬的部門群組授權到主機群組，或在主機頁把他設為負責人。'
        }
    });
}

/** 兩條路徑可同時成立，所以是兩顆徽章而不是一個值 */
function visibilitySourceCell(host) {
    const wrap = document.createElement('span');
    wrap.className = 'd-flex gap-1 flex-wrap';
    if (host.viaGroup) wrap.appendChild(badge('群組授權', 'light'));
    if (host.viaOwner) wrap.appendChild(badge('負責人', 'primary'));
    return wrap;
}

/** 兩表各自的頁碼；換其中一張的頁只改該頁碼，另一張維持原頁（共用一次請求、兩個頁碼都帶） */
let casesPage = 1;
let daysPage = 1;

/** 換頁後重打 workload 並只重畫進行中區塊（KPI 以全部項目計，不受分頁影響，不重畫） */
async function reloadWorkload({ casesPage: nextCases = casesPage, daysPage: nextDays = daysPage }) {
    const container = document.getElementById('user-open-work');
    const seq = workloadSeq.next();
    // 頁碼在送出前就記下：兩張表連續換頁時，後一次請求要帶著前一次剛換的頁碼（否則前一次被序號作廢後頁碼就丟了）
    casesPage = nextCases;
    daysPage = nextDays;
    try {
        const workload = await api.get(workloadUrl(nextCases, nextDays));
        if (!workloadSeq.isCurrent(seq)) return;
        // 資料變少後頁碼可能超出範圍：退到最後一頁重取一次（退到的頁必小於原頁碼）
        const casesLast = Math.max(1, Math.ceil(workload.casesTotal / WORKLOAD_PAGE_SIZE));
        const daysLast = Math.max(1, Math.ceil(workload.daysTotal / WORKLOAD_PAGE_SIZE));
        if (nextCases > casesLast || nextDays > daysLast) {
            await reloadWorkload({ casesPage: Math.min(nextCases, casesLast), daysPage: Math.min(nextDays, daysLast) });
            return;
        }
        renderOpenWork(workload);
    } catch {
        if (workloadSeq.isCurrent(seq)) {
            renderError(container, { message: '載入進行中項目失敗', onRetry: () => reloadWorkload({ casesPage: nextCases, daysPage: nextDays }) });
        }
    }
}

function renderOpenWork(workload) {
    const container = document.getElementById('user-open-work');
    container.replaceChildren();

    // 檢視者沒有業務範圍時，這一區塊必然是空的——顯示空表格會被讀成「這個人沒有工作」，
    // 而下方「被指派歷程」（以被查看者為準）同時列著處理中的案件，畫面自相矛盾（體檢 H4）
    if (viewerHasNoBusinessScope()) {
        const card = statusNote('info', '「處理中項目」以您的可見範圍計算，而您的帳號沒有業務資料範圍，'
            + '因此這裡不顯示任何項目。此人實際的交辦狀況請看下方「被指派歷程」，'
            + '或改用具備資料範圍的管理者帳號檢視。');
        card.classList.add('m-3');
        container.appendChild(card);
        return;
    }

    if (!viewerSeesAllHosts()) {
        const scopeNote = roleText('lf-text-meta', '以下項目以您的可見範圍顯示，可能不完整（下方「被指派歷程」以此人為準）。');
        scopeNote.classList.add('d-block', 'px-3', 'pt-3');
        container.appendChild(scopeNote);
    }

    const casesTitle = sectionLabel(`進行中案件（${formatNumber(workload.casesTotal)}）`);
    container.appendChild(casesTitle);

    const casesBox = document.createElement('div');
    container.appendChild(casesBox);
    const casesPager = document.createElement('nav');
    casesPager.className = 'mt-2';
    container.appendChild(casesPager);
    renderTable(casesBox, {
        columns: [
            { title: '主機', truncate: true, render: c => roleText('lf-text-title', c.hostName) },
            { title: '問題', truncate: true, render: c => c.issueLabel },
            { title: '狀態', render: c => statusText(c) },
            { title: '涵蓋範圍', render: c => roleText('lf-text-meta', `${c.firstLinkedDate} ~ ${c.lastLinkedDate}`) },
            { title: '預計完成', className: 'text-nowrap', render: c => dueCell(c) }
        ],
        rows: workload.cases,
        rowHref: c => `/records/${c.hostId}/${c.lastLinkedDate}`,
        empty: { title: '目前沒有進行中案件', hint: '被指派問題並建立案件後，會顯示在這裡。' }
    });
    renderPagination(casesPager, {
        page: casesPage,
        totalPages: Math.ceil(workload.casesTotal / WORKLOAD_PAGE_SIZE),
        onPage: next => reloadWorkload({ casesPage: next })
    });

    // 未結案風險日：後端以 unresolvedOnly 篩好並分頁，daysTotal 為篩選後、分頁前的筆數
    container.appendChild(sectionLabel(`未結案風險日（${formatNumber(workload.daysTotal)}）`));

    const daysBox = document.createElement('div');
    container.appendChild(daysBox);
    const daysPager = document.createElement('nav');
    daysPager.className = 'mt-2';
    container.appendChild(daysPager);
    renderTable(daysBox, {
        columns: [
            { title: '日期', render: d => roleText('lf-text-data', d.date) },
            { title: '主機', truncate: true, render: d => roleText('lf-text-title', d.hostName) },
            { title: '風險', render: d => riskBadge(d.riskLevel) },
            { title: '狀態', render: d => statusText(d) },
            { title: '預計完成', className: 'text-nowrap', render: d => dueCell(d) }
        ],
        rows: workload.days,
        rowHref: d => recordDetailUrl(d.hostId, d.date, { handle: true }),
        empty: { title: '目前沒有未結案的風險日', hint: '所有指派的風險日皆已結案，或尚未被指派任何風險日。' }
    });
    renderPagination(daysPager, {
        page: daysPage,
        totalPages: Math.ceil(workload.daysTotal / WORKLOAD_PAGE_SIZE),
        onPage: next => reloadWorkload({ daysPage: next })
    });
}

function renderClosedWork(history) {
    const closed = history.filter(h => h.closed && h.status !== 'reassigned');

    renderTable(document.getElementById('user-closed-work'), {
        columns: [
            { title: '主機', truncate: true, render: h => roleText('lf-text-title', h.hostName) },
            { title: '問題', truncate: true, render: h => h.issueLabel },
            { title: '結論', render: h => h.statusText },
            { title: '涵蓋範圍', render: h => roleText('lf-text-meta', `${h.firstLinkedDate} ~ ${h.lastLinkedDate}`) },
            { title: '結案時間', className: 'text-nowrap', render: h => roleText('lf-text-data', h.closedAt ? formatDateTime(h.closedAt) : '') }
        ],
        rows: closed,
        rowHref: h => (h.hostId ? `/records/${h.hostId}/${h.lastLinkedDate}` : null),
        empty: { title: '尚無已結案的案件', hint: '結案後的案件會保留在這裡，查得到「上次怎麼解的」。' }
    });
}

/**
 * 所屬交辦單（回饋第 47 輪 D-2c）：有單就給單號連結，沒有（舊案件未整併）顯示破折號。
 * 整列本身是連到風險日詳情的連結，故單號連結要擋掉冒泡，不然點單號會跑去風險日。
 */
function workOrderCell(workOrderId) {
    if (!workOrderId) return '—';

    const link = document.createElement('a');
    link.href = appUrl(`/work-orders/${workOrderId}`);
    link.className = 'lf-text-data';
    link.title = '檢視交辦單';
    link.textContent = `#${workOrderId}`;
    link.addEventListener('click', event => event.stopPropagation());
    return link;
}

/** 被指派歷程每頁筆數；整份歷程已隨 detail 取回，分頁在前端做 */
const HISTORY_PAGE_SIZE = 20;

function renderAssignmentHistory(history, page = 1) {
    renderTable(document.getElementById('user-assignment-history'), {
        columns: [
            { title: '交辦時間', className: 'text-nowrap', render: h => roleText('lf-text-data', formatDateTime(h.createdAt)) },
            { title: '交辦者', render: h => roleText('lf-text-meta', h.createdByAccount || '（系統）') },
            { title: '主機', truncate: true, render: h => roleText('lf-text-title', h.hostName) },
            { title: '問題', truncate: true, render: h => h.issueLabel },
            { title: '目前狀態', render: h => historyStatusCell(h) },
            { title: '所屬交辦單', className: 'text-nowrap', render: h => workOrderCell(h.workOrderId) },
            { title: '涵蓋範圍', render: h => roleText('lf-text-meta', `${h.firstLinkedDate} ~ ${h.lastLinkedDate}`) }
        ],
        rows: history.slice((page - 1) * HISTORY_PAGE_SIZE, page * HISTORY_PAGE_SIZE),
        rowHref: h => (h.hostId ? `/records/${h.hostId}/${h.lastLinkedDate}` : null),
        empty: { title: '尚未被指派過任何問題案件', hint: '於問題查詢「依問題」視角或風險日詳情指派後，這裡會留下紀錄。' }
    });
    renderPagination(document.getElementById('user-assignment-history-pager'), {
        page,
        totalPages: Math.ceil(history.length / HISTORY_PAGE_SIZE),
        onPage: next => renderAssignmentHistory(history, next)
    });
}

function historyStatusCell(item) {
    const wrap = document.createElement('span');
    wrap.className = 'd-flex gap-1 align-items-center flex-wrap';
    const isReassigned = item.status === 'reassigned';
    wrap.appendChild(badge(item.statusText, item.closed ? 'secondary' : 'primary'));
    if (isReassigned && item.closedAt) {
        wrap.appendChild(roleText('lf-text-meta', `改派於 ${formatDateTime(item.closedAt)}`));
    } else if (item.closed && item.closedAt) {
        wrap.appendChild(roleText('lf-text-meta', `結案於 ${formatDateTime(item.closedAt)}`));
    }
    return wrap;
}

function sectionLabel(text) {
    const div = document.createElement('div');
    div.className = 'px-3 pt-3 pb-1 lf-text-label';
    div.textContent = text;
    return div;
}

// 使用者打錯 id 或該帳號已被刪除時，重試永遠不會成功：整頁只留說明與回得去的出口
guardLoad([
    document.getElementById('user-visible-hosts'),
    document.getElementById('user-open-work'),
    document.getElementById('user-assignment-history')
], load, { page: document.getElementById('user-detail'), backLink: { href: '/admin/users', text: '返回使用者清單' } });
