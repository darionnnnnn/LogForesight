/**
 * 使用者維護（docs/WEB-SPEC.md §9.8）。
 */

import { conflictNotice } from '../core/conflict-notice.js';
import { roleText, statusNote } from '../core/elements.js';
import { api, getCurrentUser, hasCapability } from '../core/api.js';
import {
    renderTable, renderLoading, guardLoad, toast, withBusy, renderChips, confirmAction, checkboxList, button,
    renderPagination, sortRows, loadPageSize, savePageSize
} from '../core/ui.js';
import { formatDateTime } from '../core/format.js';
import { appUrl } from '../core/paths.js';
import { askWorkOrderChoice } from './availability-choice.js';
import { createUserGroupSummary } from '../core/user-group-summary.js';
import { reveal, scrollToElement, swap } from '../core/motion.js';
import { clearModalGuard, holdOpening, reportSaveFailure } from '../core/modal-guard.js';

const listContainer = document.getElementById('user-list');
const searchInput = document.getElementById('user-search');
const modalElement = document.getElementById('user-modal');
const form = document.getElementById('user-form');
const modal = new bootstrap.Modal(modalElement);

let users = [];
let groups = [];
let editingUser = null;
let sort = { key: 'account', dir: 'asc' };   // 表頭點擊排序（取代原本的獨立排序下拉）
let page = 1;
let pageSize = loadPageSize('users');

// 新增筆數（docs/archive/HISTORY.md #7）：'single' | 'batch'，只在「新增使用者」時可切換，
// 編輯既有使用者一律走單筆（帳號本來就不可改，多筆模式沒有意義）
let createMode = 'single';

// 編輯視窗的群組即時摘要（F18-1）：能力、可見主機台數、是否在派工池；依目前勾選、尚未儲存的群組算
const groupSummary = createUserGroupSummary({
    host: document.getElementById('user-group-summary'),
    fetchPreview: ({ userId, groupIds, active }) => {
        const query = new URLSearchParams();
        if (userId) query.set('userId', String(userId));
        for (const id of groupIds) query.append('groupIds', String(id));
        query.set('active', String(active));
        return api.get(`/api/admin/users/group-preview?${query}`, { silent: true });
    }
});

function refreshGroupSummary() {
    groupSummary.refresh({
        userId: editingUser?.userId ?? null,
        groupIds: Array.from(document.querySelectorAll('#user-groups input:checked')).map(input => Number(input.value)),
        active: document.getElementById('user-active').checked
    });
}

// chip 篩選狀態（§5.1 D-2）：狀態/角色單選，群組多選
// 狀態預設 'active'（§4，回饋第十一輪）：日常維護看的是「現在還在職的人」，
// 停用帳號是歷史事實、只在查舊帳號時才需要——chip 仍可切「全部／停用」，不是藏起來
let statusFilter = 'active';
let roleFilter = '';
const groupFilter = new Set();

const newUserButton = document.getElementById('btn-new-user');

let loaded = false;   // 載入中或載入失敗：搜尋與篩選先不畫清單

async function load() {
    loaded = false;
    renderLoading(listContainer, 5, { refresh: true });   // 存檔後重載：清單留在原位，捲動位置與焦點不跑掉

    [users, groups] = await Promise.all([
        api.get('/api/admin/users'),
        api.get('/api/admin/groups')
    ]);

    loaded = true;
    newUserButton.disabled = false;
    setupToolbar();
    render();
}

/** 角色 chip 的選項來自現有群組的 role 去重——群組是實際存在的，不會出現選了也沒結果的角色 */
function setupToolbar() {
    renderChips(document.getElementById('user-status-chips'), {
        items: [{ value: '', label: '全部' }, { value: 'active', label: '啟用' }, { value: 'inactive', label: '停用' }],
        attr: 'status',
        activeValues: [statusFilter],
        multi: false,
        onToggle: value => { statusFilter = value; page = 1; render(); }
    });

    const roles = [...new Set(groups.map(g => g.role))];
    renderChips(document.getElementById('user-role-chips'), {
        items: [{ value: '', label: '全部' }, ...roles.map(r => ({ value: r, label: r }))],
        attr: 'role',
        activeValues: [roleFilter],
        multi: false,
        onToggle: value => { roleFilter = value; page = 1; render(); }
    });

    renderChips(document.getElementById('user-group-chips'), {
        items: groups.map(g => ({ value: String(g.groupId), label: g.groupName })),
        attr: 'group',
        activeValues: [...groupFilter],
        multi: true,
        onToggle: (value, active) => {
            if (active) groupFilter.add(value); else groupFilter.delete(value);
            page = 1;
            render();
        }
    });
}

const USER_COLUMNS = [
    { title: '帳號', sortKey: 'account', sortValue: u => u.account, render: u => roleText('lf-text-title text-nowrap', u.account) },
    { title: '顯示名稱', className: 'lf-minw-xs', sortKey: 'displayName', sortValue: u => u.displayName || u.account, render: u => roleText('lf-text-meta', u.displayName ?? '') },
    { title: 'Email', render: u => roleText('lf-text-meta', u.email ?? '') },
    { title: '群組', render: u => renderGroupBadges(u) },
    {
        title: '上次登入',
        className: 'text-nowrap',
        sortKey: 'lastLoginAt',
        // 從未登入排在最後（不是最前）：null 當成極早的時間，遞減排序時自然沉底
        sortValue: u => (u.lastLoginAt ? new Date(u.lastLoginAt).getTime() : 0),
        sortDefaultDir: 'desc',
        render: u => renderLastLogin(u.lastLoginAt)
    },
    {
        title: '接單',
        renderHeader: () => {
            const span = document.createElement('span');
            span.textContent = '接單';
            span.title = '暫停後，夜間自動派工不會再派新單給這個人；既有交辦單不受影響。';
            return span;
        },
        render: u => (showsDispatchPausedToggle(u) ? renderDispatchPausedToggle(u) : roleText('lf-text-meta', '—'))
    },
    { title: '狀態', sortKey: 'active', sortValue: u => u.active ? 1 : 0, render: u => renderActiveBadge(u.active) },
    { title: '', className: 'text-end', render: u => renderEditButton(u) }
];

function render() {
    if (!loaded) return;   // 留著載入中或「重試」，不能換成空的或存檔前的清單；載好時 load 會照目前的條件畫
    const keyword = searchInput.value.trim().toLowerCase();
    const groupRoleOf = new Map(groups.map(g => [g.groupId, g.role]));

    let rows = keyword
        ? users.filter(u =>
            u.account.toLowerCase().includes(keyword) ||
            (u.displayName ?? '').toLowerCase().includes(keyword))
        : users;

    if (statusFilter === 'active') rows = rows.filter(u => u.active);
    if (statusFilter === 'inactive') rows = rows.filter(u => !u.active);
    if (roleFilter) rows = rows.filter(u => u.groupIds.some(id => groupRoleOf.get(id) === roleFilter));
    if (groupFilter.size > 0) rows = rows.filter(u => u.groupIds.some(id => groupFilter.has(String(id))));

    rows = sortRows(rows, USER_COLUMNS, sort);
    document.getElementById('user-count').textContent = `共 ${rows.length} 位`;

    const totalPages = Math.max(1, Math.ceil(rows.length / pageSize));
    if (page > totalPages) page = totalPages;
    const pageRows = rows.slice((page - 1) * pageSize, page * pageSize);

    renderTable(listContainer, {
        columns: USER_COLUMNS,
        rows: pageRows,
        sort,
        // 點列 → 使用者詳細（§3）：可見主機、處理中／已處理項目、被指派歷程。
        // 「編輯」鈕在列內，renderTable 讓列內按鈕保有自己的行為，不會被整列連結攔截
        rowHref: u => `/admin/users/${u.userId}`,
        onSort: (key, dir) => {
            sort = { key, dir };
            page = 1;
            render();
        },
        empty: users.length === 0
            ? { title: '尚無使用者', hint: '按「新增使用者」建立（支援一次貼上多筆帳號）。' }
            : { title: '沒有符合搜尋條件的使用者', hint: '請調整關鍵字後再試。' }
    });

    renderPagination(document.getElementById('user-pager'), {
        page,
        totalPages: rows.length ? totalPages : 0,
        onPage: p => { page = p; render(); },
        pageSize,
        onPageSize: size => {
            pageSize = size;
            savePageSize('users', size);
            page = 1;
            render();
        }
    });
}

function renderGroupBadges(user) {
    const wrap = document.createElement('span');

    if (!user.groupNames || user.groupNames.length === 0) {
        const span = document.createElement('span');
        span.className = 'lf-text-meta';
        // **只陳述事實，不下權限結論**（體檢 H3）：回饋第十一輪 §2b 讓負責人成為
        // 群組之外的第二條授權路徑之後，「沒有群組」不再等於「沒有任何權限」——
        // 舊文案會讓管理者盤點時誤判「這個人沒權限，可以不用管」。
        span.textContent = '未指派群組';
        wrap.appendChild(span);
    } else {
        for (const name of user.groupNames) {
            const badge = document.createElement('span');
            badge.className = 'lf-badge lf-badge--light border me-1';
            badge.textContent = name;
            wrap.appendChild(badge);
        }
    }

    // 第二條授權路徑要在同一張表上看得見，否則兩條路徑只有一條被盤點得到
    if (user.ownedHostCount > 0) {
        const owner = document.createElement('span');
        owner.className = 'lf-badge lf-badge--info me-1';
        owner.textContent = `負責 ${user.ownedHostCount} 台`;
        owner.title = '身為主機負責人而取得的可見範圍與處理能力（不需要在授權矩陣勾選）';
        wrap.appendChild(owner);
    }

    return wrap;
}

/** 從未登入是需要被看見的狀態（帳號建了但人沒來過），不是普通空值 */
function renderLastLogin(lastLoginAt) {
    if (!lastLoginAt) {
        const span = document.createElement('span');
        span.className = 'lf-text-meta';
        span.textContent = '從未登入';
        return span;
    }
    return roleText('lf-text-data', formatDateTime(lastLoginAt));
}

/**
 * 停用帳號或暫停接單後，這個人名下還有進行中的交辦單（單不會自動轉走）：
 * 提示張數並連到已篩選的交辦總覽（該處理人、進行中），讓管理者改派或結案。0 張時不提示。
 */
async function notifyActiveWorkOrders(user, count, action) {
    const n = Number(count) || 0;
    if (n <= 0) return;
    const message = `${user.account} 名下還有 ${n} 張進行中的交辦單，${action}後這些單仍在此人名下`;
    // 交辦總覽只有具 Assign 或 ViewAll 的人進得去（例如救援帳號就沒有）：進不去就不附連結，改請人通知系統管理員
    let me = null;
    try {
        me = await getCurrentUser();
    } catch {
        // 取不到就當作沒有能力：寧可少一個連結，也不給進不去的連結
    }
    if (!hasCapability(me, 'Assign') && !hasCapability(me, 'ViewAll')) {
        toast(`${message}。請通知系統管理員改派或結案`, 'warning', 12000);
        return;
    }
    const params = new URLSearchParams({ handlerId: String(user.userId), status: 'active' });
    toast(message, 'warning', 12000, {
        link: { href: `${appUrl('/work-orders')}?${params}`, text: '到交辦總覽改派或結案' }
    });
}

/** 停用／暫停後要進交辦總覽批次改派的網址：該處理人、進行中，reassign=1 讓清單載入後先把他名下的單勾好 */
function reassignUrl(user) {
    const params = new URLSearchParams({ handlerId: String(user.userId), status: 'active', reassign: '1' });
    return `${appUrl('/work-orders')}?${params}`;
}

/**
 * 停用或暫停接單「之前」先看名下進行中的交辦單（L12）：有單就顯示張數與件數，讓管理者選
 * 「一併改派」或「先不處理」（仍可停用）；取消＝不做這次變更。
 * 回傳 'cancel'（不做）、'reassign'（做完後進批次改派）、'informed'（看過說明、先不處理）、
 * 'silent'（沒有單，或查不到摘要——例如沒有檢視交辦的能力：沿用儲存後的提示）。
 * 張數含暫停中的單；件數取處理人摘要的進行中件數（不含暫停單）。
 * stillOpen 回 false（查詢期間視窗已經關掉）就不再跳確認框，由呼叫端放棄這次變更。
 */
async function confirmBeforeAvailabilityChange(user, action, stillOpen = () => true) {
    let summary = null;
    try {
        summary = await api.get(`/api/handlers/${user.userId}/work-orders/summary`, { silent: true });
    } catch {
        return 'silent';
    }
    if (!stillOpen()) return 'cancel';
    const paused = Number(summary?.pausedWorkOrders) || 0;
    const orders = (Number(summary?.activeWorkOrders) || 0) + paused;
    if (orders <= 0) return 'silent';
    const members = Number(summary?.activeMembers) || 0;
    const pausedNote = paused > 0 ? `（其中 ${paused} 張靜音暫停，件數不含這些單）` : '';
    const choice = await askWorkOrderChoice({
        title: `${action}前先確認交辦單`,
        message: `${user.account} 名下還有 ${orders} 張進行中的交辦單、${members} 件${pausedNote}。\n` +
            `${action}後這些單仍在此人名下，不會自動轉走。\n` +
            '「一併改派」：儲存後直接進交辦總覽，改派給其他處理人。「先不處理」：照常' + action + '，之後再處理。'
    });
    if (choice === 'reassign') return 'reassign';
    return choice === 'skip' ? 'informed' : 'cancel';
}

/** 停用或暫停完成後的接續：一併改派＝進批次改派；看過說明就不再重複提示；沒看過才沿用原提示 */
function continueAfterAvailabilityChange(choice, user, count, action) {
    if (choice === 'reassign') {
        location.href = reassignUrl(user);
        return;
    }
    if (choice === 'informed') return;
    notifyActiveWorkOrders(user, count, action);
}

/**
 * 「暫停接單」只對夜間派工的候選人有意義：使用者屬於任一啟用中的派工池群組才顯示；
 * 其餘顯示「—」。已經暫停的人一律保留開關（不在池內也要能取消暫停，否則旗標會卡死）。
 */
function showsDispatchPausedToggle(user) {
    if (user.dispatchPaused) return true;
    const poolGroupIds = new Set(groups.filter(g => g.dispatchPool && g.active !== false).map(g => g.groupId));
    return (user.groupIds ?? []).some(id => poolGroupIds.has(id));
}

function renderDispatchPausedToggle(user) {
    const wrap = document.createElement('div');
    wrap.className = 'form-check m-0';
    wrap.title = '暫停後，夜間自動派工不會再派新單給這個人；既有交辦單不受影響。';

    const input = document.createElement('input');
    input.type = 'checkbox';
    input.className = 'form-check-input';
    input.id = `dispatch-paused-${user.userId}`;
    input.checked = !!user.dispatchPaused;
    input.title = '暫停後，夜間自動派工不會再派新單給這個人；既有交辦單不受影響。';

    const label = document.createElement('label');
    label.className = 'form-check-label text-nowrap';
    label.htmlFor = input.id;
    label.textContent = '暫停接單';

    input.addEventListener('change', async () => {
        const next = input.checked;
        input.disabled = true;
        const choice = next ? await confirmBeforeAvailabilityChange(user, '暫停接單') : 'silent';
        if (choice === 'cancel') {
            input.checked = !next;
            input.disabled = false;
            return;
        }
        try {
            const result = await api.put(`/api/admin/users/${user.userId}/dispatch-paused`, { paused: next }, { silent: true });
            user.dispatchPaused = next;
            toast('已更新暫停接單設定');
            if (next) continueAfterAvailabilityChange(choice, user, result?.activeWorkOrders, '暫停接單');
        } catch (error) {
            input.checked = !next;
            toast(error.message, 'danger');
        } finally {
            input.disabled = false;
        }
    });

    wrap.append(input, label);
    return wrap;
}

function renderActiveBadge(active) {
    const span = document.createElement('span');
    span.className = `lf-badge lf-badge--${active ? 'success' : 'secondary'}`;
    span.textContent = active ? '啟用' : '停用';
    return span;
}

function renderEditButton(user) {
    return button('編輯', { variant: 'outline-primary', onClick: () => openModal(user) });
}

/** 版本衝突（409）的常駐訊息：保留使用者剛填的內容，不自動覆蓋、不自動關視窗 */
const conflictBox = document.getElementById('user-conflict');

function clearConflict() {
    conflictBox.replaceChildren();
    conflictBox.classList.add('d-none');
}

function showConflict() {
    // 新增撞號：重新載入會關掉視窗、丟掉已填內容，只說明帳號已存在
    conflictBox.replaceChildren(...(editingUser
        ? conflictNotice(reloadAfterConflict)
        : [statusNote('warning', '已經有這個帳號；要修改請從清單按「編輯」。')]));
    conflictBox.classList.remove('d-none');
    scrollToElement(conflictBox, { block: 'center' });
}

/** 使用者按「重新載入」才換成伺服器的最新值（這時才會丟掉自己填的內容） */
async function reloadAfterConflict(event) {
    const pressed = event.currentTarget;
    const userId = editingUser?.userId;
    const restore = withBusy(pressed, '載入中', modalElement);   // 再按一次會多讀一份，晚到的那份蓋掉剛改的內容
    await guardLoad(listContainer, load);
    restore();
    // 沒讀到最新值：填的內容與這則提示都留著，可以再按一次。
    // 按鈕已經不在畫面上（視窗關掉或改開別筆）：不再打開視窗，也不蓋掉後來填的內容
    if (!loaded || !pressed.offsetParent) return;
    clearConflict();
    const fresh = users.find(u => u.userId === userId);
    if (!fresh) {
        modal.hide();
        return;
    }
    openModal(fresh);
    clearModalGuard(modalElement);   // 內容換成最新值：此刻沒有未儲存的輸入
    modalElement.focus({ preventScroll: true });   // 「重新載入」已收掉：焦點留在視窗裡，Esc 才有作用
}

function openModal(user) {
    editingUser = user;
    clearConflict();

    document.getElementById('user-modal-title').textContent = user ? `編輯 ${user.account}` : '新增使用者';
    document.getElementById('user-account').value = user?.account ?? '';
    document.getElementById('user-account').disabled = !!user;   // 帳號是自然鍵，建立後不可改
    document.getElementById('user-accounts-batch').value = '';
    document.getElementById('user-display-name').value = user?.displayName ?? '';
    document.getElementById('user-email').value = user?.email ?? '';
    document.getElementById('user-active').checked = user?.active ?? true;

    // 多筆模式只在「新增使用者」提供——編輯既有使用者的帳號本來就不可改，多筆沒有意義
    const modeToggle = document.getElementById('user-mode-toggle');
    modeToggle.classList.toggle('d-none', !!user);
    setCreateMode('single');

    renderGroupCheckboxes(user);
    refreshGroupSummary();
    modal.show();
}

/** 切換單筆／多筆：多筆模式隱藏顯示名稱與 Email——後端固定顯示名稱＝帳號、Email 留空 */
function setCreateMode(mode) {
    createMode = mode;

    for (const button of document.querySelectorAll('#user-mode-toggle button')) {
        button.classList.toggle('active', button.dataset.mode === mode);
    }

    const isBatch = mode === 'batch';
    swap(document.getElementById('user-mode-fields'), () => {
        reveal(document.getElementById('user-account-single-group'), !isBatch);
        reveal(document.getElementById('user-account-batch-group'), isBatch);
        reveal(document.getElementById('user-display-name-group'), !isBatch);
        reveal(document.getElementById('user-email-group'), !isBatch);
    });
}

for (const button of document.querySelectorAll('#user-mode-toggle button')) {
    button.addEventListener('click', () => setCreateMode(button.dataset.mode));
}

// 勾選或取消群組、切換啟用，摘要即時更新（事件委派：群組清單每次開窗都重畫）
document.getElementById('user-groups').addEventListener('change', refreshGroupSummary);
document.getElementById('user-active').addEventListener('change', refreshGroupSummary);

function renderGroupCheckboxes(user) {
    checkboxList(document.getElementById('user-groups'), groups.map(group => ({
        id: group.groupId,
        label: group.builtin
            ? `${group.groupName}（${group.role}．系統內建）`
            : `${group.groupName}（${group.role}）`,
        checked: user?.groupIds?.includes(group.groupId) ?? false
    })), '尚無群組，請先於「群組與授權」建立。');
}

/** 多筆模式的帳號解析：一行一個，也接受同一行用逗號分隔多個——與後端 NormalizeBatchAccounts 對齊的寬鬆解析 */
function parseBatchAccounts(text) {
    return text
        .split(/[\n,]/)
        .map(a => a.trim())
        .filter(a => a.length > 0);
}

form.addEventListener('submit', async event => {
    event.preventDefault();

    const selectedGroupIds = Array.from(document.querySelectorAll('#user-groups input:checked'))
        .map(input => Number(input.value));
    const active = document.getElementById('user-active').checked;
    const saveButton = document.getElementById('user-save');

    if (createMode === 'batch' && !editingUser) {
        await submitBatch(selectedGroupIds, active, saveButton);
        return;
    }

    const account = document.getElementById('user-account').value.trim();
    if (!account) {
        toast('請輸入帳號', 'warning');
        return;
    }

    // 要送出的內容在查詢之前取好：回應回來時畫面上可能已經是別人
    const before = editingUser;
    const displayName = document.getElementById('user-display-name').value.trim();
    const email = document.getElementById('user-email').value.trim() || null;
    const label = displayName || account;

    const restore = withBusy(saveButton, '儲存中', modalElement);
    // 查詢期間還沒送出：關閉照常詢問，關掉就不送
    const opened = holdOpening(modalElement, { sending: false });
    // 停用前先看名下進行中的交辦單（L12）：取消＝這次儲存不做
    const availabilityChoice = before?.active && !active
        ? await confirmBeforeAvailabilityChange(before, '停用', opened)
        : 'silent';
    if (availabilityChoice === 'cancel' || !opened()) {
        if (!opened()) toast(`沒有停用 ${label}：還沒送出，視窗就關掉了`, 'warning', 0);
        restore();
        return;
    }
    const sameOpening = holdOpening(modalElement);

    try {
        // 基本資料與群組同一個請求、同一個版本比對：任何一部分過期都整筆拒絕，不會出現「名稱存了、群組沒存」。
        // 新增沒有舊版本；silent：409 由下面的常駐訊息處理，不再另跳 toast
        const saved = await api.post('/api/admin/users', {
            account,
            displayName,
            email,
            active,
            groupIds: selectedGroupIds,
            version: before?.version ?? null,
            isNew: !before
        }, { silent: true });

        toast(`${before ? '已更新使用者' : '已新增使用者'} ${label}`, 'success');
        if (before?.active && !active) continueAfterAvailabilityChange(
            // 已經改開別的：不換頁（那邊可能正填到一半），改用提醒
            availabilityChoice === 'reassign' && !sameOpening() ? 'silent' : availabilityChoice,
            saved, saved.activeWorkOrders, '停用');
        if (sameOpening()) modal.hide();
        await guardLoad(listContainer, load);
    } catch (error) {
        if (error?.status === 409 && sameOpening()) showConflict();
        else reportSaveFailure(error, sameOpening, label);
    } finally {
        sameOpening.done();
        restore();
    }
});

/**
 * 多筆新增（docs/archive/HISTORY.md #7）：送出前先比對頁面已載入的使用者清單，
 * 發現已存在帳號時跳確認，讓使用者決定「只新增其餘」或「以這次勾選的群組覆蓋其權限」；按 Esc 或關掉視窗＝什麼都不做。
 * 前端這一步只是 UX 提示，後端仍以自己當下的查詢結果為準（避免兩人同時操作的競態）。
 */
async function submitBatch(groupIds, active, saveButton) {
    const accounts = parseBatchAccounts(document.getElementById('user-accounts-batch').value);
    if (accounts.length === 0) {
        toast('請輸入至少一個帳號', 'warning');
        return;
    }

    const existingAccounts = new Set(users.map(u => u.account.toLowerCase()));
    const conflicts = [...new Set(accounts.filter(a => existingAccounts.has(a.toLowerCase())))];

    let overwriteExisting = false;
    if (conflicts.length > 0) {
        overwriteExisting = await confirmAction({
            title: '部分帳號已存在',
            message: `以下帳號已存在：${conflicts.join('、')}。「覆蓋權限」會用這次勾選的群組取代這些帳號原有的群組；` +
                '「只新增其餘」則保留它們原樣，只新增尚未存在的帳號。',
            confirmText: '覆蓋權限',
            cancelText: '只新增其餘',
            confirmVariant: 'primary'
        });
        if (overwriteExisting === null) return;   // Esc 或右上角關閉：什麼都不做，視窗與輸入保留
    }

    const restore = withBusy(saveButton, '儲存中', modalElement);
    const sameOpening = holdOpening(modalElement);
    try {
        const result = await api.post('/api/admin/users/batch', {
            accounts,
            groupIds,
            active,
            overwriteExisting
        }, { silent: true });

        const parts = [`新增 ${result.created.length} 個帳號`];
        if (result.overwritten.length > 0) parts.push(`覆蓋 ${result.overwritten.length} 筆（${result.overwritten.join('、')}）`);
        if (result.skipped.length > 0) parts.push(`跳過 ${result.skipped.length} 筆（${result.skipped.join('、')}）`);
        if (result.invalidCount > 0) parts.push(`格式不合 ${result.invalidCount} 筆`);

        toast(parts.join('、'), 'success');
        if (sameOpening()) modal.hide();
        await guardLoad(listContainer, load);
    } catch (error) {
        reportSaveFailure(error, sameOpening, `${accounts.length} 個帳號`);
    } finally {
        sameOpening.done();
        restore();
    }
}

newUserButton.addEventListener('click', () => openModal(null));
searchInput.addEventListener('input', () => { page = 1; render(); });

guardLoad(listContainer, load);
