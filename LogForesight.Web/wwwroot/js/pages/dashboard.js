/**
 * 總覽儀表板（docs/WEB-SPEC.md §9.1）。
 *
 * 排版遵循 §8.2 視覺層級：有「重大」問題時該類別卡加紅邊；
 * 全數無風險時首屏顯示大字「已分析資料未顯示風險訊號」——沒事也要一眼確認是真的沒事。
 * 所有數字皆可下鑽（§8.4）。
 */

import { api, getAiAvailable, getCurrentUser, getDisplaySettings, hasCapability } from '../core/api.js';
import { appUrl, recordsUrl } from '../core/paths.js';
import { renderTable, renderLoading, renderEmpty, icon, kpiStrip, guardLoad, helpIcon, headerWithHelp } from '../core/ui.js';
import { roleText } from '../core/elements.js';
import { revealFirstRow } from '../core/reveal.js';
import { categoryName, formatNumber, toLocalDateString, formatDateTime, latestStatusCell, SEVERITY_ORDER, severityCountBadge, severityBadge, issueBaselineBadge, issueBaselineText, severityCell, issueDensityCell } from '../core/format.js';
import { categoryColors } from '../core/charts.js';
import { renderAiInline, aiPlainText } from '../core/markdown-lite.js';
import { bindRangeChips, setActiveChip } from '../core/date-range.js';
import { createSeqGuard } from '../core/async-guards.js';
import { safeStorage } from '../core/storage.js';
import { registerAiPage } from '../core/ai-assistant.js';

let currentDays = Number(safeStorage.get('lf.dashboard.days')) || 7;
const loadGuard = createSeqGuard();      // 連點期間切換時，慢的舊回應不得蓋掉新結果
const aiFocusGuard = createSeqGuard();
let aiPage;
// 最新一次載入失敗：畫面上沒有這段期間的資料，詢問 AI 不能拿上一次成功的期間去回答
let loadFailed = false;

// 兩個區域各一顆揭露鈕；重新渲染前要釋放舊格線上的 observer
const reveals = {};

function mountReveal(name, options) {
    reveals[name]?.dispose();
    reveals[name] = options ? revealFirstRow({ key: `dashboard-${name}`, ...options }) : null;
}

// 清單受檢視權、期間與顯示設定限制：空清單一律同一句，不各寫一種說法
const EMPTY_SCOPE_HINT = '僅代表目前可見的分析結果；未回報、未分析或隱藏的項目不代表沒有問題。';

const DAY_RISK_HELP = '日風險等級由批次分析（規則／趨勢／關聯訊號）算定，不受「層級與顯示」設定影響；顯示範圍受「日風險等級顯示」設定影響。';

async function load() {
    // serverAdmin 沒有業務資料檢視能力（§6.2 最小授權），儀表板會是一片空白——
    // 改顯示引導卡說明用途，而不是讓人以為壞掉（§1）
    const currentUser = await getCurrentUser();
    if (currentUser.isServerAdmin) {
        renderServerAdminGuide();
        return;
    }

    const seq = loadGuard.next();
    renderLoading(document.getElementById('dashboard-kpi'), 2, { refresh: true });
    renderLoading(document.getElementById('dashboard-categories'), 3, { refresh: true });
    renderLoading(document.getElementById('dashboard-issues'), 3, { refresh: true });
    renderLoading(document.getElementById('dashboard-hosts'), 4, { refresh: true });
    renderLoading(document.getElementById('dashboard-group-risk'), 3, { refresh: true });

    let data, user, displaySettings, myBadge;
    try {
        [data, user, displaySettings, myBadge] = await Promise.all([
            api.get(`/api/dashboard/summary?days=${currentDays}`),
            getCurrentUser(),
            getDisplaySettings(),
            // 我的交辦單數字走既有聚合端點，不動儀表板後端 DTO；失敗就不顯示那張卡（靜默）
            api.get('/api/handlers/me/badge', { silent: true }).catch(() => null)
        ]);
    } catch (err) {
        // 過期請求的失敗不處理：失敗態只該屬於最新一次載入，否則會把新結果換成「載入失敗」
        if (!loadGuard.isCurrent(seq)) return;
        // 風險類型的揭露鈕在卡片標頭、不在清單容器裡：失敗時自己收掉，才不會留著一顆沒有對象的按鈕。
        // 載入中不收：標題列會先變矮、下面的內容跟著上移
        mountReveal('categories', null);
        loadFailed = true;
        aiPage?.refresh();
        throw err;
    }

    // 回應回來時已有更新的載入（又切了期間）就整份丟掉，不得寫入任何頁面狀態
    if (!loadGuard.isCurrent(seq)) return;

    document.getElementById('dashboard-range').textContent = `${data.from} ～ ${data.to}`;

    renderAdminTodo(data);
    renderBanner(data, user);
    renderKpi(data, user, displaySettings, myBadge);
    renderCategories(data);
    renderTopIssues(data);
    renderHosts(data);
    renderGroupRisk(data, user);

    // 條件取自畫面上這份資料；換期間重新載入後再登記一次
    loadFailed = false;
    aiPage = registerAiPage({
        getQuery: () => `days=${data.days}`, askPage: true, experimental: true,
        getBlocked: () => (loadFailed ? { message: '這段期間的資料載入成功後，才能問這一頁。' } : null)
    });
    loadAiFocus();   // AI 今日焦點：非同步、失敗靜默，不擋主畫面
}

/**
 * AI 今日焦點（docs/archive/HISTORY.md §6 W1-1）：純加值。
 * AI 不可用或回空時整卡不顯示——不留「載入失敗」的殘影。
 */
function renderAiFocusResting(container, err) {
    const seconds = err.retryAfterSeconds;
    const card = document.createElement('div');
    card.className = 'lf-card mb-3';
    const body = document.createElement('div');
    body.className = 'lf-card__body lf-text-meta';
    body.textContent = seconds
        ? `AI 暫時休息，約 ${seconds} 秒後再試。`
        : 'AI 暫時休息，請稍後再試。';
    card.appendChild(body);
    container.replaceChildren(card);
}

async function loadAiFocus() {
    const container = document.getElementById('dashboard-ai-focus');
    container.replaceChildren();
    const seq = aiFocusGuard.next();

    // AI 未設定時直接不打 today-focus（避免每次進儀表板都白發一次請求，docs/archive/FEEDBACK-7-PLAN.md）
    if (!await getAiAvailable()) return;
    if (!aiFocusGuard.isCurrent(seq)) return;

    let focus;
    try {
        focus = await api.get(`/api/ai/today-focus?days=${currentDays}`, { silent: true });
    } catch (err) {
        // 被每人節流擋下不是「AI 不可用」：卡片留著並說明稍後會好，不要讓它無聲消失
        if (aiFocusGuard.isCurrent(seq) && err?.status === 429) renderAiFocusResting(container, err);
        return;
    }
    if (!aiFocusGuard.isCurrent(seq)) return;
    if (!focus || !focus.items || focus.items.length === 0) return;

    const card = document.createElement('div');
    card.className = 'lf-card mb-3';
    const body = document.createElement('div');
    body.className = 'lf-card__body';

    const title = document.createElement('div');
    title.className = 'fw-semibold mb-2 d-flex align-items-center gap-2';
    const titleText = document.createElement('span');
    titleText.textContent = 'AI 今日焦點';
    title.appendChild(titleText);
    const hint = document.createElement('span');
    hint.className = 'lf-badge lf-badge--secondary';
    hint.textContent = 'AI 輔助，僅供排序參考';
    title.appendChild(hint);
    body.appendChild(title);

    const list = document.createElement('ol');
    list.className = 'mb-0 ps-3';
    for (const item of focus.items) {
        const li = document.createElement('li');
        li.className = 'mb-1';
        // AI 文字走 markdown-lite 行內渲染（S7 唯一出口）：DOM 組裝、不解析 HTML，
        // 「AI 產出不可信任為 HTML」的防線不變，只是 **粗體** 這類語法不再原樣顯示星號
        renderAiInline(li, item.text);
        if (item.link) {
            const link = document.createElement('a');
            link.href = appUrl(item.link);   // 後端已過白名單驗證（回傳的是 app 內路徑）
            link.className = 'ms-2 small';
            link.textContent = '檢視 →';
            li.appendChild(link);
        }
        list.appendChild(li);
    }
    body.appendChild(list);
    card.appendChild(body);
    container.appendChild(card);
}

/**
 * serverAdmin 引導卡（§1）：這個帳號是本地救援/引導帳號，依 §6.2 刻意只有維護與稽核能力、
 * 不看業務資料。說明用途、如何測全站（測試模式下用 demo-admin 免密碼登入）、正式環境建帳號步驟。
 */
function renderServerAdminGuide() {
    // 隱藏其他區塊（連同靜態卡片標題），只留引導卡——否則會殘留「風險類型」等空標頭
    for (const id of ['dashboard-kpi', 'dashboard-ai-focus']) {
        document.getElementById(id)?.replaceChildren();
    }
    for (const id of ['dashboard-categories', 'dashboard-issues', 'dashboard-hosts']) {
        document.getElementById(id)?.closest('.row')?.classList.add('d-none');
    }
    for (const el of document.querySelectorAll('[data-range]')) el.closest('.btn-group')?.classList.add('d-none');

    const container = document.getElementById('dashboard-banner');
    const card = document.createElement('div');
    card.className = 'lf-card';
    const body = document.createElement('div');
    body.className = 'lf-card__body';

    const title = document.createElement('div');
    title.className = 'fs-5 fw-semibold mb-2';
    title.textContent = '您以本機救援帳號（serverAdmin）登入';
    body.appendChild(title);

    const intro = document.createElement('p');
    intro.className = 'lf-text-meta mb-3';
    intro.textContent = '此帳號的用途是「指派 admin 成員」與「AD／資料庫停擺時的救援入口」，'
        + '依最小授權原則刻意只有維護與稽核能力，不檢視業務資料——所以儀表板、問題查詢、報表對它是空白，這是正常的。';
    body.appendChild(intro);

    const list = document.createElement('ul');
    list.className = 'mb-0';
    for (const [strongText, rest] of [
        ['要檢視業務資料（儀表板／問題查詢／報表）：', '請以具 admin 權限的帳號登入。測試模式下可用帳號 demo-admin（顯示名稱「測試管理員」）直接登入，免密碼。'],
        ['要指派正式管理者：', '到左側「系統管理 › 使用者」新增或編輯帳號，將對象加入 admin 群組後，即可用該帳號登入操作全站。'],
        ['正式環境：', '請把設定檔 appsettings.json 的 Auth:Provider 設為 Ad，再到左側「系統管理 › 設定」的「AD 驗證」頁籤填入 AD 連線資料；本測試管理員不會在正式模式下建立。']
    ]) {
        const li = document.createElement('li');
        li.className = 'mb-2';
        const strong = document.createElement('strong');
        strong.textContent = strongText;
        li.append(strong, document.createTextNode(rest));
        list.appendChild(li);
    }
    body.appendChild(list);

    card.appendChild(body);
    container.replaceChildren(card);
}

/**
 * 「需要你處理」的項目（只列數字不是 0 的類別），順序：昨晚取數結果、今天新上報、上報逾期、可派未派、派不出去、
 * 沒有收件人、處理人已停用或暫停、反覆復發、未分組主機。資料與交辦總覽提醒區同一個彙整（AdminReminderDto）。
 * 每項帶連到處理點的路徑（href 由呼叫端以 appUrl 組）。
 */
function adminTodoItems(todo, pendingDispatch) {
    const items = [];
    const n = value => value ?? 0;
    const add = (count, text, href) => { if (count > 0) items.push({ text, href }); };
    add(n(todo.fetchFailedCount), '最近一趟取數失敗', '/runs');
    add(n(todo.newEscalatedCount), `今天新上報 ${formatNumber(n(todo.newEscalatedCount))} 筆`, '/work-orders?status=escalated');
    add(n(todo.escalatedCount), `上報逾期 ${formatNumber(n(todo.escalatedCount))} 筆`, '/work-orders?status=escalated');
    add(n(todo.dispatchableCount), `可派未派 ${formatNumber(n(todo.dispatchableCount))} 個問題`, '/work-orders?section=dispatchable#gaps');
    // 待派問題太多、算不出可派數字時，仍要讓管理員知道去縮小期間
    if (pendingDispatch?.tooLarge) items.push({ text: '待派問題太多，請縮小期間', href: '/work-orders#gaps' });
    add(n(todo.unassignableCount), `派不出去 ${formatNumber(n(todo.unassignableCount))} 個問題`, '/work-orders?section=unassignable#gaps');
    add(n(todo.noRecipientCount), `上報沒有收件人 ${formatNumber(n(todo.noRecipientCount))} 筆`, '/work-orders?status=escalated');
    add(n(todo.inactiveHandlerCount), `處理人已停用或暫停、仍有單 ${formatNumber(n(todo.inactiveHandlerCount))} 人`, '/work-orders?status=active&handlerInactive=1');
    add(n(todo.recurrenceCount), `反覆復發 ${formatNumber(n(todo.recurrenceCount))} 筆`, '/work-orders?status=active');
    add(n(todo.ungroupedHostCount), `未分組主機 ${formatNumber(n(todo.ungroupedHostCount))} 台`, '/admin/hosts?status=ungrouped');
    return items;
}

/** 儀表板頂端「需要你處理」一列：具 Assign 才有（後端對 Manager、Dev 不回 adminTodo）；全部為 0 收成一行文字 */
function renderAdminTodo(data) {
    const container = document.getElementById('dashboard-todo');
    if (!container) return;
    container.replaceChildren();
    const todo = data.adminTodo;
    if (!todo || !todo.todoIncluded) return;

    const items = adminTodoItems(todo, data.pendingDispatch);
    const row = document.createElement('div');
    row.className = 'lf-hint mb-3 d-flex flex-wrap align-items-center gap-3';
    row.setAttribute('role', 'status');
    if (items.length === 0) {
        row.appendChild(roleText('lf-text-meta', '目前沒有需要你處理的項目'));
        container.appendChild(row);
        return;
    }
    row.appendChild(roleText('lf-text-label', '需要你處理'));
    const list = document.createElement('ul');
    list.className = 'list-unstyled d-flex flex-wrap align-items-center gap-3 mb-0';
    for (const item of items) {
        const li = document.createElement('li');
        li.className = 'lf-list-row';
        const link = document.createElement('a');
        link.href = appUrl(item.href);
        link.textContent = item.text;
        li.appendChild(link);
        list.appendChild(li);
    }
    row.appendChild(list);
    container.appendChild(row);
}

/** 說明可見資料與分析範圍，避免把空資料當成健康結論。 */
function renderBanner(data, user) {
    const container = document.getElementById('dashboard-banner');

    // 可見主機為 0 的一般使用者：不是「沒事」而是「沒有權限」，說清楚原因與找誰
    // （具 Maintain 者自己就能設定授權，不需要這句）
    if (data.totalHosts === 0 && !hasCapability(user, 'Maintain')) {
        const hint = document.createElement('div');
        hint.className = 'lf-hint mb-3';
        hint.setAttribute('role', 'status');
        hint.append(icon('info-circle'), document.createTextNode(
            '你目前沒有任何主機的檢視權限，所以這裡沒有資料。請聯絡系統管理員為你設定部門群組授權。'));
        container.replaceChildren(hint);
        return;
    }

    // 只有 PRTG 訊號的主機日（當日沒有日誌分析）不算分析主機日，但有風險時仍要往下顯示
    if (data.totalHosts === 0 || (data.analyzedHostDays === 0 && !(data.prtgOnlyHostDays > 0))) {
        const hint = document.createElement('div');
        hint.className = 'lf-hint mb-3'; hint.setAttribute('role', 'status');
        hint.textContent = data.totalHosts === 0 ? '尚無可見主機，請先設定 NetIQ 主機與授權。'
            : '本期沒有可顯示的分析紀錄；尚無法判斷風險，請檢查取數與顯示範圍。';
        container.replaceChildren(hint); return;
    }
    if (data.pendingRiskReviewDays > 0) {
        const hint = document.createElement('div'); hint.className = 'lf-hint mb-3'; hint.setAttribute('role', 'status');
        hint.textContent = `本期 ${data.pendingRiskReviewDays} 個主機日的風險待重評；保留原等級以免遺漏，不能視為已確認故障或正常。請由維護人員查閱 PRTG 歷史風險重評清單。`;
        container.replaceChildren(hint); return;
    }
    if (data.highRiskDays > 0 || data.mediumRiskDays > 0) {
        container.replaceChildren();
        return;
    }

    const banner = document.createElement('div');
    banner.className = 'lf-card lf-card--ok mb-3';
    banner.innerHTML = `
        <div class="lf-card__body text-center py-4">
            <div class="fs-4 fw-semibold mb-1">已分析資料未顯示風險訊號</div>
            <div class="lf-text-meta">僅代表目前可見的分析結果；未回報、資料不完整與隱藏項目仍須檢查。</div>
        </div>`;
    container.replaceChildren(banner);
}

function renderKpi(data, user, displaySettings, myBadge) {
    // docs/archive/FEEDBACK-3-PLAN.md #8：日風險等級顯示設定。後端已在 RecordRepository 這一咽喉
    // 過濾掉被隱藏等級的紀錄，data.mediumRiskDays 本來就會是 0——但「0」與「被藏起來」是
    // 兩件事，這裡整卡不顯示，不讓「0」被誤讀成「這期間真的沒有中風險日」
    const visibleDayRisk = new Set(displaySettings?.visibleDayRiskLevels ?? ['高', '中', '低']);

    const cards = [
        {
            group: 'risk',
            label: '高風險日',
            value: data.highRiskDays,
            variant: data.highRiskDays > 0 ? 'danger' : 'secondary',
            // 日風險等級由批次分析算定，不受「設定 > 層級與顯示」的問題嚴重度設定影響（docs/archive/HISTORY.md #5）；
            // 顯示範圍另受「日風險等級顯示」設定影響（docs/archive/FEEDBACK-3-PLAN.md #8）
            title: DAY_RISK_HELP,
            url: recordsUrl({ riskLevels: '高', from: data.from, to: data.to })
        }
    ];

    if (visibleDayRisk.has('中')) {
        cards.push({
            group: 'risk',
            label: '中風險日',
            value: data.mediumRiskDays,
            variant: data.mediumRiskDays > 0 ? 'warning' : 'secondary',
            title: DAY_RISK_HELP,
            url: recordsUrl({ riskLevels: '中', from: data.from, to: data.to })
        });
    }

    cards.push(
        {
            group: 'risk',
            label: '監控主機數',
            value: data.totalHosts,
            variant: 'secondary',
            url: null
        },
        {
            group: 'risk',
            label: '收到但不完整（主機日）',
            value: data.coverageGapDays,
            variant: data.coverageGapDays > 0 ? 'warning' : 'secondary',
            title: '資料不完整或 Security log 未讀取的日子；整天沒收到的不算在內',
            url: null
        }
    );

    // 待辦：主管看到「有哪些風險」後的下一個問題是「有人在處理嗎」。
    // 大數字改問題口徑（回饋十九輪批次D2，外部審查§一-2）：「未處理 1,340」（風險日數）
    // 在兩千台環境對使用者等於沒有資訊，改成「未處理問題 X 個」——有幾個不同的問題要處理，
    // 副標才是影響台數與風險日數（data.todo 的既有日數，退居輔助角色）
    const todoSub = todoCardSub(data.issueTodo, data.todo);
    cards.push({
        group: 'todo',
        label: data.issueTodo.overdueIssueCount > 0 ? `未處理問題（逾期 ${data.issueTodo.overdueIssueCount}）` : '未處理問題',
        value: data.issueTodo.openIssueCount,
        variant: data.issueTodo.overdueIssueCount > 0 ? 'danger' : (data.issueTodo.openIssueCount > 0 ? 'warning' : 'secondary'),
        // 三級全帶＝不按問題嚴重度篩：這張卡數的是「未處理問題」不分嚴重度，
        // 依問題視角的 chip 是嚴重度語意，只帶高中會把低嚴重度的未處理問題濾掉
        url: recordsUrl({ view: 'issue', statuses: 'open', riskLevels: '高,中,低', from: data.from, to: data.to }),
        sub: todoSub
    });

    // 待派工問題（具 Assign 者，後端才填 pendingDispatch）：管理者早上要知道「有多少問題沒人接」。
    // 資料同交辦總覽待派頁籤的試跑（近 7 天）；點卡直接進該頁籤（#gaps）。null 時不建卡。
    if (data.pendingDispatch) {
        const pd = data.pendingDispatch;
        cards.push({
            group: 'todo',
            label: '待派工問題',
            value: pd.tooLarge ? '超過上限' : (pd.issueCount ?? 0),   // 字串值不可進 formatNumber（渲染處只格式化數值）
            variant: pd.tooLarge || (pd.issueCount ?? 0) > 0 ? 'warning' : 'secondary',
            hint: pendingDispatchHint(pd),
            // kpiStrip 內才套 appUrl（只加站台前綴、保留 hash）；work-orders 的頁籤列以 hash 選頁籤
            url: '/work-orders#gaps'
        });
    }

    // 我的交辦單：排在待派工之後。管理者同時有兩張卡時第一排先看「有多少問題沒人接」；
    // 處理人沒有待派工卡，這張自然緊接「未處理問題」。
    // 沒有 Handle 能力的角色動不了手，這張卡對他們只是噪音，不顯示。
    if (myBadge && hasCapability(user, 'Handle')) {
        cards.push({
            group: 'todo',
            label: '我的交辦單',
            value: myBadge.activeWorkOrders ?? 0,
            // 0 張時仍顯示（處理人看到「0 張」是有意義的），只是不用強調色
            variant: (myBadge.overdueMembers ?? 0) > 0 ? 'danger'
                : ((myBadge.activeWorkOrders ?? 0) > 0 ? 'primary' : 'secondary'),
            hint: `今天要處理 ${formatNumber(myBadge.todoCases ?? 0)} 件，`
                + `其中逾期 ${formatNumber(myBadge.overdueMembers ?? 0)} 件；`
                + `未回覆 ${formatNumber(myBadge.unrepliedWorkOrders ?? 0)} 張`,
            url: `/handlers/${user.userId}`
        });
    }

    // 未回報主機計數卡（§5.4 D-4）：兩千台規模下逐台列出可能是數百筆，
    // 改成計數卡＋下鑽到主機頁的「未回報」篩選（該頁有分頁與搜尋）。
    // 0 台時照常顯示，不換成空狀態插圖（KPI 卡列慣例）。
    cards.push(silentHostsCard(data, user));

    if (data.pendingPermissionChanges > 0 && hasCapability(user, 'ConfirmPermission')) {
        cards.push({
            group: 'security',
            label: '權限異動待確認',
            value: data.pendingPermissionChanges,
            variant: 'warning',
            url: '/permission-changes'
        });
    }

    if (data.recentLoginFailures !== null && data.recentLoginFailures !== undefined) {
        cards.push({
            group: 'security',
            label: '24 小時登入失敗',
            value: data.recentLoginFailures,
            variant: data.recentLoginFailures > 0 ? 'warning' : 'secondary',
            hint: '明細含昨天全日',
            url: loginFailuresUrl()
        });
    }

    // 三組：風險概況／待處理／權限與安全。副標只放含資料或口徑的句子，說明文字原則見 WEB-SPEC §8.6a
    const groups = [
        { key: 'risk', title: '風險概況', help: helpIcon(DAY_RISK_HELP) },
        { key: 'todo', title: '待處理' },
        { key: 'security', title: '權限與安全' }
    ].map(g => ({
        title: g.title,
        help: g.help,
        cards: cards.filter(card => card.group === g.key).map(card => ({
            value: typeof card.value === 'string' ? card.value : formatNumber(card.value),
            label: card.label,
            variant: card.variant,
            url: card.url,
            sub: card.sub ?? card.hint,
            title: card.title ?? card.hint,
            detail: card.detail
        }))
    }));

    const container = document.getElementById('dashboard-kpi');
    const strip = kpiStrip(groups, { singleRow: true });
    container.replaceChildren(strip);
    mountKpiReveal(strip, container, new Set(cards.filter(c => c.variant === 'danger').map(c => c.label)));
}

/**
 * 24 小時登入失敗卡的下鑽網址：稽核頁只能依日期篩選，所以帶「昨天～今天」（本地日期）涵蓋卡片的 24 小時窗。
 * 登入失敗的結果有 Failed（密碼錯、AD 失敗、查無帳號）與 Denied（帳號停用）兩種，因此只指定動作、不帶結果。
 * now 預設為現在，測試傳入固定時鐘。
 */
function loginFailuresUrl(now = new Date()) {
    const yesterday = new Date(now);
    yesterday.setDate(yesterday.getDate() - 1);
    return `/audit?actions=login_failed&from=${toLocalDateString(yesterday)}&to=${toLocalDateString(now)}`;
}

/**
 * 未回報主機卡。目的地（主機頁的「未回報」篩選）需要 Maintain：有 Maintain 才是連結；
 * 其他角色不可點，改在卡片內可見地列出可見範圍內未回報的主機名（API 最多帶 5 台，超過寫「等 N 台」），提示文字（title）保留同一份。
 */
function silentHostsCard(data, user) {
    const card = {
        group: 'todo',
        label: '未回報主機',
        value: data.silentHostsCount,
        variant: data.silentHostsCount > 0 ? 'danger' : 'secondary',
        hint: data.silentHostsPrtgDownCount > 0
            ? `其中 ${formatNumber(data.silentHostsPrtgDownCount)} 台有 PRTG 監測項目異常`
            : undefined,
        title: '沒回報 ≠ 沒問題'
    };

    if (hasCapability(user, 'Maintain')) {
        card.url = '/admin/hosts?status=silent';
        return card;
    }

    const names = data.silentHostNames ?? [];
    if (data.silentHostsCount > 0 && names.length > 0) {
        const more = data.silentHostsCount > names.length ? ` 等 ${formatNumber(data.silentHostsCount)} 台` : '';
        card.detail = `未回報：${names.join('、')}${more}`;
        card.title = `${card.title}\n${card.detail}`;
    }
    return card;
}

/**
 * 待派工問題卡的副標：卡片的數字＝「可以派」＋「派不出去」兩段相加；「不會派」（嚴重度未達、不再打擾）不計。
 * 兩段分開寫出來，管理員一眼分得出「按立即派工會派出去幾個」與「卡在授權或派工池的幾個」。
 */
function pendingDispatchHint(pd) {
    if (pd.tooLarge) return '超過上限，請到待派頁縮小期間';
    const dispatchable = pd.dispatchableIssueCount ?? 0;
    const unassignable = pd.unassignableIssueCount ?? 0;
    if (dispatchable === 0 && unassignable === 0) return '近 7 天沒人接的問題';
    return `可以派 ${formatNumber(dispatchable)} 個、派不出去 ${formatNumber(unassignable)} 個`;
}

/**
 * 「未處理問題」卡副標：影響台數與下鑽（問題查詢 distinctHostCount）同口徑——
 * 這些未處理問題所影響的全部主機（含其中已有人處理的）；風險日拆成「未處理 N、處理中 M」兩個數字，
 * 不再相加成一個看不出差別的總數。
 */
function todoCardSub(issueTodo, todo) {
    return `影響 ${formatNumber(issueTodo.affectedHostCount)} 台．風險日未處理 ${formatNumber(todo.openCount)}、處理中 ${formatNumber(todo.inProgressCount)}`;
}

/** 告警卡＝建卡時 variant 為 danger 的卡（以標籤對應，不看樣式類別，換角色類別不會讓「藏起來的告警數」靜默變 0） */
function mountKpiReveal(strip, container, alertLabels) {
    mountReveal('kpi', {
        grids: [...strip.querySelectorAll('.lf-kpi-grid')],
        host: container,
        frame: strip,
        noun: '項指標',
        isAlert: card => alertLabels.has(card.querySelector('.lf-stat__label')?.textContent)
    });
}

function renderCategories(data) {
    const container = document.getElementById('dashboard-categories');

    if (data.categories.length === 0) {
        mountReveal('categories', null);
        renderEmpty(container, {
            title: '本期可見資料未列出問題訊號',
            hint: EMPTY_SCOPE_HINT
        });
        return;
    }

    const colors = categoryColors();
    const grid = document.createElement('div');
    grid.className = 'lf-category-grid';

    for (const category of data.categories) {
        const link = document.createElement('a');
        link.className = 'lf-stat';
        // 下鑽顯式帶三個等級＝不按問題嚴重度篩（依問題視角的 chip 是嚴重度語意）；
        // 母體兩邊都由全站「日風險等級顯示」設定決定，卡片數字與點進去的筆數才對得上。
        // view=issue（回饋十四輪 UI-2）：這張卡片本身就是「依風險類型看問題」的入口，理應直接
        // 落在依問題視角——與 renderTopIssues 的下鑽連結（見下方，同一個 view=issue 慣例）
        // 保持一致，否則帶著 categories 參數進頁會被 §10 的「帶參數預設回明細」規則接住，
        // 使用者點一個問題類別的卡片，看到的卻是逐筆明細而非依問題分組。
        link.href = appUrl(recordsUrl({ view: 'issue', categories: category.category, riskLevels: '高,中,低', from: data.from, to: data.to }));

        // 嚴重度驅動顯著性：命中「重大」旗標加紅邊、High 加黃邊（§8.2 原則 1；
        // docs/archive/HISTORY.md #1 B1 三級化後 criticalCount 恆為 0，改看 elevatesCount）
        const severityClass = category.elevatesCount > 0 ? ' lf-card--critical'
            : category.highCount > 0 ? ' lf-card--warning' : '';

        const card = document.createElement('div');
        card.className = `lf-card lf-card--clickable h-100${severityClass}`;
        card.innerHTML = `
            <div class="lf-card__body">
                <div class="d-flex align-items-center gap-2 mb-2">
                    <span class="d-inline-block rounded-circle lf-swatch lf-swatch--sm"></span>
                    <span class="fw-semibold"></span>
                </div>
                <div class="d-flex align-items-baseline gap-1 mb-1">
                    <span class="lf-stat__value"></span>
                    <span class="lf-stat__label">個問題</span>
                </div>
                <div class="lf-stat__label mb-1 category-hosts"></div>
                <div class="lf-text-meta mb-2 category-cumulative"></div>
                <div class="small category-severity"></div>
            </div>`;

        card.querySelector('span.rounded-circle').style.setProperty('--lf-swatch', colors[category.category] ?? 'var(--lf-cat-other)');
        card.querySelector('span.fw-semibold').textContent = categoryName(category.category);
        // 大數字＝去重問題類型數（同一個問題不論出現在幾台主機、幾天，都只算一項）；
        // 第二行＝相異存活主機數；
        // 第三行＝期間累計出現次數（主機×日）
        const statValue = card.querySelector('.lf-stat__value');
        statValue.textContent = formatNumber(category.issueTypeCount);
        statValue.title = '去重問題類型數：同一個問題不論出現在幾台主機、幾天，都只算一項';
        card.querySelector('.category-hosts').textContent = `${formatNumber(category.affectedHosts)} 台主機`;
        const cumulative = card.querySelector('.category-cumulative');
        cumulative.textContent = `期間累計 ${formatNumber(category.cumulativeCount)} 筆（主機×日）`;
        cumulative.title = '主機×日的原始出現次數加總——數字大不代表問題多，只代表拖得久';
        card.querySelector('.category-severity').replaceChildren(severityBreakdown(category));

        link.appendChild(card);
        grid.appendChild(link);
    }

    container.replaceChildren(grid);
    // 揭露鈕放在「風險類型」卡片標頭右側：放在格線下方時它會獨自占一列、孤立在右下角
    mountReveal('categories', {
        grids: [grid],
        host: container.closest('.lf-card').querySelector(':scope > .lf-card__header'),
        frame: container,
        noun: '類',
        isAlert: link => link.querySelector('.lf-card--critical') !== null
    });
}

/**
 * 嚴重度分解：顏色＋文字，不做只靠顏色區分的 UI。
 * 徽章顏色改走 format.js 的 severityCountBadge（單一標準）——這裡原本自己拼一份，
 * 把 Low 的底色寫成 secondary，與其餘頁面（format.js 的 SEVERITY_VARIANT＝neutral）不同色，
 * 是 docs/archive/HISTORY.md S11 記錄的實際分歧案例。
 */
function severityBreakdown(category) {
    // gap（非 me-1 margin）：卡片變窄需要換行時，gap 在換行處也維持間距，
    // margin 只顧橫向會在行尾留下不對稱空隙（docs/archive/FEEDBACK-3-PLAN.md #3）
    const wrap = document.createElement('span');
    wrap.className = 'd-flex flex-wrap gap-1';
    // 與大數字同量綱：依問題類型分桶（同一問題不論幾台主機、幾天只算一項）
    const counts = {
        High: category.highTypeCount,
        Medium: category.mediumTypeCount,
        Low: category.lowTypeCount
    };

    for (const severity of SEVERITY_ORDER) {
        if (counts[severity] === 0) continue;
        const badge = severityCountBadge(severity, counts[severity]);
        wrap.appendChild(badge);
    }
    return wrap;
}

/**
 * 重點問題 Top 5（docs/archive/FEEDBACK-11-PLAN.md §8-1）：儀表板原本只有「類別」與「主機」兩個維度，
 * 看不出「現在最該處理哪幾個問題」。點列下鑽問題查詢的**依問題**視角（帶 source＋eventId），
 * 那裡有處理概況、指派與統一標記——這張卡只負責把注意力導過去。
 */
function renderTopIssues(data) {
    // 背景整理中的提示放在**表格容器之外**——renderTable 會 replaceChildren，
    // 塞在同一個容器裡會被下一次渲染吃掉
    renderStatsPendingNote('dashboard-issues-pending', data);
    renderConcludedNote('dashboard-issues-concluded', data.concludedTopIssueCount, data.mutedIssueCount);

    renderTable(document.getElementById('dashboard-issues'), {
        // 欄寬規則（DESIGN-SYSTEM §8.4a）：「問題」是吸收欄，其餘短值欄依內容收緊——
        // 均攤時 2K 下欄與欄之間空 150～250px
        columns: [
            { title: '問題', className: 'lf-minw-lg', render: i => issueNameCell(i) },
            {
                title: '分數', className: 'text-end lf-col-nowrap', render: i => issuePriorityScoreCell(i),
                renderHeader: () => headerWithHelp('分數', '嚴重度、影響率、異常擴散、新穎度、未處理比例、主機分級六項相乘，越高越優先。滑鼠移到分數上看各項加權。', '分數')
            },
            { title: '嚴重度', className: 'lf-col-nowrap', render: i => severityCell(i.maxSeverity, i.elevatesDayRisk) },
            { title: '主機數', className: 'text-end lf-col-nowrap', render: i => issueHostCell(i) },
            { title: '未處理台數', className: 'text-end lf-col-nowrap', render: i => issueOpenCell(i) },
            { title: '首見', className: 'lf-col-nowrap', render: i => issueFirstSeenCell(i) },
            { title: '出現密度', className: 'text-end lf-col-nowrap', render: i => issueDensityCell(i, { layout: 'row' }) },
            { title: '變化', className: 'text-end lf-col-nowrap', render: i => issueChangeCell(i) },
            { title: '總次數', className: 'text-end lf-col-nowrap', render: i => formatNumber(i.totalCount) }
        ],
        rows: data.topIssues,
        // 帶 view=issue 明確指定視角（帶參數時預設會回到明細視角），期間沿用本頁的區間
        rowHref: i => recordsUrl({ view: 'issue', source: i.source, eventId: i.eventId,
                                  riskLevels: '高,中,低', from: data.from, to: data.to }),
        empty: { title: '本期可見資料未列出重點問題', hint: EMPTY_SCOPE_HINT }
    });
}

/**
 * 已有結論的問題被排除提示（§10.6）：全部主機都已有結論的問題不佔用重點清單版面，
 * 但悄悄少幾筆會讓人以為問題變少了——卡底把數字誠實說出來。
 * 同 renderStatsPendingNote，容器在表格外，不會被 renderTable 的 replaceChildren 清掉。
 */
function renderConcludedNote(containerId, concludedCount, mutedCount) {
    const el = document.getElementById(containerId);
    if (!el) return;

    const c = concludedCount > 0 ? concludedCount : 0;
    const m = mutedCount > 0 ? mutedCount : 0;
    if (!c && !m) {
        el.classList.add('d-none');
        el.textContent = '';
        return;
    }

    // 用 classList 增減而不是整個蓋掉 className——容器在 cshtml 帶著 px-3 pb-2 的排版 class，
    // 蓋掉會讓這行文字貼齊卡片左緣（批次I 體檢修正）
    el.classList.remove('d-none');
    el.classList.add('lf-text-meta');
    // 靜音中的問題同樣不列入（docs/archive/FEEDBACK-47-PLAN.md 15.3 (2)）；儀表板給所有角色看，不加連結
    if (c && m) el.textContent = `另有 ${c} 個問題已有結論、${m} 個靜音中（未列入）`;
    else if (c) el.textContent = `另有 ${c} 個問題已有結論（未列入）`;
    else el.textContent = `另有 ${m} 個問題靜音中（未列入）`;
}

/**
 * 「統計中」提示（docs/archive/SCALE-FIX-PLAN-2026-08-06.md G2）。
 *
 * 遷移或回填未完成時，問題排行的數字**偏低但看起來完全正常**——那是本專案最忌諱的
 * 「靜默給錯數字」。旗標與說明由後端合成（使用者不必分辨是哪一種背景工作），
 * 這裡只負責顯示；沒有 pending 時不留任何殘留節點。
 */
function renderStatsPendingNote(containerId, data) {
    const el = document.getElementById(containerId);
    if (!el) return;

    el.replaceChildren();
    if (!data.issueStatsPending) {
        el.classList.add('d-none');
        return;
    }

    el.className = 'alert alert-warning py-2 mb-2 small';
    el.textContent = data.issueStatsPendingHint ?? '問題統計整理中，數字可能不完整。';
}

/** 問題名稱＋「新」徽章：本期新出現是「今天有什麼不一樣」最直接的訊號（§10.3） */
function issueNameCell(issue) {
    const wrap = document.createElement('div');

    const title = document.createElement('div');
    title.className = 'lf-text-title d-flex align-items-center gap-1';
    const name = document.createElement('span');
    name.textContent = issue.issueLabel;
    title.appendChild(name);

    if (issue.isNew) {
        const badge = document.createElement('span');
        badge.className = 'lf-badge lf-badge--warning';
        badge.textContent = '新';
        badge.title = '前一個等長期間完全沒有出現過';
        title.appendChild(badge);
    }
    wrap.appendChild(title);

    const category = document.createElement('div');
    category.className = 'lf-text-meta';
    category.textContent = categoryName(issue.category);
    wrap.appendChild(category);

    return wrap;
}

/**
 * 主機數＋影響率（§10.2 維度 2）。
 * 「600 台」在 2000 台環境是 30%、在 50 台環境是全滅——**絕對值無法跨環境解讀**，
 * 也無法在同一張榜上比較不同規模的部門。
 */
function issueHostCell(issue) {
    const wrap = document.createElement('div');

    const count = document.createElement('div');
    count.textContent = formatNumber(issue.hostCount);
    wrap.appendChild(count);

    if (issue.hostRatio > 0) {
        const ratio = document.createElement('div');
        ratio.className = 'lf-text-meta';
        ratio.textContent = `${Math.round(issue.hostRatio * 100)}%`;
        ratio.title = '影響率＝主機數 ÷ 可見主機總數';
        wrap.appendChild(ratio);
    }
    // 與平時相比有沒有擴散：和問題查詢「依問題」同一顆徽章；沒有基準可比時不顯示
    const badge = issueBaselineBadge(issue);
    if (badge) {
        badge.title = `${issueBaselineText(issue)}\n${badge.title}`;
        wrap.appendChild(badge);
    }
    return wrap;
}

/**
 * 未處理主機數（§10.6）：主機數答的是「影響多大」，這一欄答「現在還有幾台真的要處理」——
 * 兩者常常不一樣（很多台早就有結論，只是還沒退出這張榜的排序）。0 台時淡化顯示，
 * 不用紅字製造「這裡也要處理」的錯誤急迫感。
 */
function issueOpenCell(issue) {
    const wrap = document.createElement('div');
    const count = document.createElement('div');
    count.textContent = formatNumber(issue.openHostCount);
    // 未處理台數是一般資訊，不上紅色（紅色只給逾期、失敗這類風險狀態，DESIGN-SYSTEM §8.1）；0 台退為次要文字
    count.className = issue.openHostCount > 0 ? '' : 'lf-text-meta';
    wrap.appendChild(count);
    return wrap;
}

/**
 * 優先度分數（回饋十九輪批次G3）：重點問題卡改依這個分數排序，取代單純的「嚴重度→主機數→
 * 總次數」——那套排序看不出「這個問題今天特別該優先處理」。**列展開與 rowHref（點列下鑽問題
 * 查詢）互斥**（見 renderTable 文件），這裡改用 title 提示顯示成分明細，不犧牲既有的點列下鑽。
 */
function issuePriorityScoreCell(issue) {
    const span = document.createElement('span');
    span.className = 'lf-text-data';
    span.textContent = issue.priorityScore.toFixed(0);
    span.title = '為什麼是這個分數：' +
        `嚴重度×${issue.priorityScoreSeverityWeight.toFixed(2)}　` +
        `影響率×${issue.priorityScoreHostRatioFactor.toFixed(2)}　` +
        `異常擴散×${issue.priorityScoreSpreadWeight.toFixed(2)}　` +
        `新穎度×${issue.priorityScoreNoveltyWeight.toFixed(2)}　` +
        `未處理×${issue.priorityScoreOpenWeight.toFixed(2)}　` +
        `主機分級×${issue.priorityScoreTierWeight.toFixed(2)}`;
    return span;
}

/**
 * 首見：機房第一次出現的日期（不受查詢期間截斷）；本期第一次出現的日子不同時放在提示。
 * 第二行回答「還在不在發生」。
 */
function issueFirstSeenCell(issue) {
    const wrap = document.createElement('div');

    const first = issue.fleetFirstSeen || issue.firstSeen;
    const date = document.createElement('div');
    date.className = 'lf-text-data';
    date.textContent = first;
    if (issue.firstSeen !== first) date.title = `本期首見 ${issue.firstSeen}`;
    wrap.appendChild(date);

    const hint = document.createElement('div');
    if (issue.daysSinceLastSeen === 0) {
        // 持續中是事實陳述，不是風險狀態：一般文字色（每列都紅就分不出輕重）
        hint.textContent = '昨日仍在發生';
    } else {
        hint.className = 'lf-text-meta';
        hint.textContent = `最近 ${issue.daysSinceLastSeen} 天前`;
    }
    wrap.appendChild(hint);

    return wrap;
}

/**
 * 變化幅度（§10.3）：與前一個等長期間相比的主機數增減。
 * 這一欄是把「哪些問題最普遍」變成「哪些問題正在惡化」的關鍵——
 * DCOM 這種每天都一樣的雜訊在這裡會顯示「—」，而真正在擴散的問題會跳出來。
 */
function issueChangeCell(issue) {
    const span = document.createElement('span');
    span.className = 'small';

    // 變化（本期新增、上升）不上紅色：靠文字與箭頭辨識，紅色留給逾期、失敗
    if (issue.isNew) {
        span.textContent = '本期新增';
        return span;
    }

    if (issue.previousHostCount === 0) {
        span.className += ' lf-text-meta';
        span.textContent = '—';
        return span;
    }

    const delta = (issue.hostCount - issue.previousHostCount) / issue.previousHostCount;
    const percent = Math.round(delta * 100);
    if (percent === 0) {
        span.className += ' lf-text-meta';
        span.textContent = '持平';
    } else if (percent > 0) {
        span.textContent = `↑${percent}%`;
        span.title = `前期 ${issue.previousHostCount} 台 → 本期 ${issue.hostCount} 台`;
    } else {
        span.className += ' lf-text-meta';
        span.textContent = `↓${Math.abs(percent)}%`;
        span.title = `前期 ${issue.previousHostCount} 台 → 本期 ${issue.hostCount} 台`;
    }
    return span;
}

function renderHosts(data) {
    renderTable(document.getElementById('dashboard-hosts'), {
        columns: [
            { title: '主機', truncate: true, render: h => hostLink(h) },
            { title: '高風險', className: 'text-end', render: h => String(h.highRiskDays) },
            { title: '中風險', className: 'text-end', render: h => String(h.mediumRiskDays) },
            { title: '關聯訊號', className: 'text-end', render: h => correlationCell(h) },
            // 單行省略、完整文字在 title：並排的半寬面板裡不必左右捲動（DESIGN-SYSTEM §8.4）
            { title: '最新狀況', truncate: true, render: h => latestStatusCell(h, aiPlainText(h.latestHeadline)) }
        ],
        rows: data.hostRanking,
        empty: { title: '本期沒有風險主機', hint: EMPTY_SCOPE_HINT }
    });
}

function correlationCell(host) {
    if (host.correlationDays === 0) return '';

    // 關聯訊號＝程式確定性比對出的攻擊鏈/故障鏈，比單一事件更值得警戒，用紅色鏈結圖示延續 console 的視覺語言
    const span = document.createElement('span');
    span.className = 'lf-text-alert d-inline-flex align-items-center gap-1 justify-content-end';
    span.appendChild(icon('link-45deg'));
    const count = document.createElement('span');
    count.textContent = String(host.correlationDays);
    span.appendChild(count);
    span.title = '有攻擊鏈／故障鏈的關聯訊號';
    return span;
}

function hostLink(host) {
    const link = document.createElement('a');
    link.href = host.hostId > 0 ? appUrl(`/hosts/${host.hostId}`) : '#';
    link.textContent = host.hostName;
    return link;
}

/** 依群組風險概況（§5.4 D-4）：點列導向問題查詢並帶群組篩選，兩千台規模的主要動線是「先群組後下鑽」 */
function renderGroupRisk(data, user) {
    const canMaintain = hasCapability(user, 'Maintain');
    renderTable(document.getElementById('dashboard-group-risk'), {
        columns: [
            // 群組是吸收欄，數字欄依內容收緊（DESIGN-SYSTEM §8.4a）
            { title: '群組', className: 'lf-minw-sm', render: g => roleText('lf-text-title', g.groupName) },
            { title: '主機數', className: 'text-end lf-col-nowrap', render: g => formatNumber(g.hostCount) },
            { title: '高風險日', className: 'text-end lf-col-nowrap', render: g => formatNumber(g.highRiskDays) },
            { title: '中風險日', className: 'text-end lf-col-nowrap', render: g => formatNumber(g.mediumRiskDays) },
            { title: '未處理問題', className: 'text-end lf-col-nowrap', render: g => formatNumber(g.unhandledCount) }
        ],
        rows: data.groupRisk,
        rowHref: g => recordsUrl({ groupIds: g.groupId, riskLevels: '高,中', from: data.from, to: data.to }),
        empty: canMaintain
            ? { title: '目前沒有可見的主機群組', hint: '可於「群組與授權」頁檢查群組、主機指派與檢視權。' }
            : { title: '目前沒有可見的主機群組', hint: '請聯絡系統管理員確認群組與檢視權；這不代表全站沒有主機群組。' }
    });
}

/**
 * 資料時間：進頁查一次 /api/health/freshness（不隨期間切換重打），失敗靜默留空。
 * 過期且未確認時改警示色，並附上可聯絡的系統管理員（後端只在檢視者不能自己處理時才給名單）。
 */
async function loadFreshness() {
    const el = document.getElementById('dashboard-freshness');
    if (!el) return;
    let f;
    try {
        f = await api.get('/api/health/freshness', { silent: true });
    } catch {
        return;
    }
    if (!f.scheduleEnabled && !f.lastSuccessAt) {
        el.textContent = '';
        return;
    }

    const warn = !!f.stale && !f.acked;
    const contacts = f.adminContacts ?? [];
    let text = `資料最近更新：${f.lastSuccessAt ? formatDateTime(f.lastSuccessAt) : '近 14 天無紀錄'}`;
    if (warn && contacts.length > 0) text += `，請聯絡系統管理員：${contacts.join('、')}`;
    el.textContent = text;
    el.classList.toggle('lf-text-meta', !warn);
    el.classList.toggle('lf-text-alert', warn);
}

loadFreshness();

/** 載入失敗時要換成失敗態的容器；第一個顯示訊息，其餘清空 */
function dashboardLoadContainers() {
    return [
        document.getElementById('dashboard-categories'),
        document.getElementById('dashboard-issues'),
        document.getElementById('dashboard-hosts'),
        document.getElementById('dashboard-group-risk'),
        document.getElementById('dashboard-kpi'),
        // 清單以外、跟著期間變的說明：失敗時一起清掉
        document.getElementById('dashboard-range'),
        document.getElementById('dashboard-issues-concluded')
    ];
}

const rangeChips = bindRangeChips({
    markActive: true,
    onApply: ({ days }) => {
        currentDays = days;
        safeStorage.set('lf.dashboard.days', String(currentDays));
        guardLoad(dashboardLoadContainers(), load);
    }
});

// 還原上次選的期間（§8.6-1 篩選記憶）
setActiveChip(rangeChips, currentDays);

guardLoad(dashboardLoadContainers(), load);
