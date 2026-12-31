/**
 * 群組與授權（docs/WEB-SPEC.md §9.8）。
 * 授權矩陣是這頁的核心：一眼看穿「哪個部門看得到哪些主機」。
 */

import { api } from '../core/api.js';
import { renderTable, renderLoading, renderEmpty, renderError, toast, confirmAction, withBusy, bindTabs, checkboxList, button, guardLoad, renderPagination } from '../core/ui.js';
import { createSeqGuard } from '../core/async-guards.js';
import { clearModalGuard, holdOpening, reportSaveFailure } from '../core/modal-guard.js';
import { formatNumber, statusBadge } from '../core/format.js';
import { roleText, statusNote } from '../core/elements.js';
import { compareText } from '../core/collation.js';
import { reveal, swap } from '../core/motion.js';

const modal = new bootstrap.Modal(document.getElementById('group-modal'));
const form = document.getElementById('group-form');
const membersModal = new bootstrap.Modal(document.getElementById('members-modal'));

let userGroups = [];
let hostGroups = [];
let matrix = null;
let editing = null;         // { kind: 'user' | 'host', group }
let editingGrantedBefore = new Set();   // 開啟群組編輯彈窗時的授權集合；儲存時只送與它的差異
const accessSeqByRow = new Map();       // userGroupId → 請求序號守門：回應亂序時只套用該列最新一次請求的結果
const hostGroupsSeq = createSeqGuard(); // 重新取主機群組清單的序號守門
const matrixChecks = new Map();         // userGroupId → Map(hostGroupId → checkbox)，回應回來時整列重繪用
const ACCESS_TOAST_MERGE_MS = 1500;     // 連續勾選的成功提示合併成一則的時間窗
let pendingAccessNotes = [];            // { userGroupName, hostGroupName, granted }
let accessToastTimer = null;
const MEMBERS_PAGE_SIZE = 50;   // 成員清單與加入預覽的伺服器分頁筆數
let membersState = null;    // { groupId, groupName, mode, query, preview }
let currentMembers = { items: [], page: 1, pageSize: MEMBERS_PAGE_SIZE, total: 0 };   // 「目前成員」目前這一頁
let selectedCurrent = new Map();   // 目前成員勾選（hostId → otherGroupCount），跨頁保留
let selectedAdd = new Set();       // 加入預覽勾選（hostId），跨頁保留

// ── 分頁切換 ─────────────────────────────────────────────────────────────────

// 頁籤名稱各自唯一，網址 #user-groups／#host-groups／#access 直接開啟對應頁籤；成員對話框那組（members-tabs）不吃頁面 hash
bindTabs(document.getElementById('group-tabs'), { hash: true });

// ── 載入與渲染 ───────────────────────────────────────────────────────────────

/** 群組頁 load 會重畫的容器，三個頁籤各一個；初次載入、儲存後與刪除後重載都經 guardLoad，失敗時每個頁籤都要有說明與重試 */
function groupLoadContainers() {
    return ['user-group-list', 'host-group-list', 'access-matrix'].map(id => document.getElementById(id));
}

const createButtons = document.querySelectorAll('[data-new-user-group], [data-new-host-group]');

async function load() {
    groupLoadContainers().forEach(container => renderLoading(container, 3, { refresh: true }));

    [userGroups, hostGroups, matrix] = await Promise.all([
        api.get('/api/admin/groups'),
        api.get('/api/admin/host-groups'),
        api.get('/api/admin/access')
    ]);

    createButtons.forEach(b => { b.disabled = false; });
    renderUserGroups();
    renderHostGroups();
    renderMatrix();
}

/**
 * 使用者群組清單（docs/archive/FEEDBACK-10-PLAN.md §10）：分成「角色群組」與「部門群組」兩段。
 *
 * 這一頁最容易被誤讀的地方是「角色跟群組是不是重複了」。兩者管的是不同的事：
 *   - 角色群組（builtin admin/manager/dev）回答「能用哪些功能」——角色掛在群組上，
 *     一人多群組時能力取聯集（見 Core 的 UserRole 註解）
 *   - 部門群組（Role=User）回答「能看見哪些主機」——只有這種群組會進授權矩陣
 * 模型不動，只把這個區別在畫面上講出來（方案 A）。
 */
function renderUserGroups() {
    const container = document.getElementById('user-group-list');
    container.replaceChildren();

    const roleGroups = userGroups.filter(g => g.role !== 'User');
    const deptGroups = userGroups.filter(g => g.role === 'User');

    if (userGroups.length === 0) {
        renderEmpty(container, {
            title: '尚無使用者群組',
            hint: '系統內建的 admin / manager / dev 會在站台啟動時自動建立。'
        });
        return;
    }

    appendUserGroupSection(container, {
        title: '角色群組',
        hint: '決定成員能使用哪些功能。角色掛在群組上，一個人屬於多個群組時，能力取各群組的聯集。',
        groups: roleGroups,
        empty: '目前沒有角色群組（系統內建的 admin / manager / dev 會在啟動時建立）。'
    });

    appendUserGroupSection(container, {
        title: '部門群組',
        // 負責人是第二條授權路徑（體檢 M9）：不講的話，管理者依矩陣盤點「誰看得到哪些主機」
        // 會漏算負責人那一條，得到錯誤的結論
        hint: '決定成員能看見哪些主機——實際授權在「授權矩陣」頁籤勾選。不影響可使用的功能。'
            + '注意：主機的「負責人」不必進矩陣也看得到那台主機，並自動取得處理能力。',
        groups: deptGroups,
        empty: '目前沒有部門群組。建立後即可在「授權矩陣」指定它看得到哪些主機群組。'
    });
}

function appendUserGroupSection(container, { title, hint, groups, empty }) {
    const heading = document.createElement('div');
    heading.className = 'px-3 pt-3';

    const titleEl = document.createElement('div');
    titleEl.className = 'lf-text-title';
    titleEl.textContent = title;

    const hintEl = document.createElement('div');
    hintEl.className = 'lf-text-meta mb-2';
    hintEl.textContent = hint;

    heading.append(titleEl, hintEl);
    container.appendChild(heading);

    if (groups.length === 0) {
        const emptyEl = document.createElement('div');
        emptyEl.className = 'lf-text-meta px-3 pb-3';
        emptyEl.textContent = empty;
        container.appendChild(emptyEl);
        return;
    }

    // 角色群組、部門群組兩張表共用同一組欄寬（lf-table-aligned），欄位起點才對得齊；群組名稱是吸收欄
    const table = document.createElement('div');
    table.className = 'lf-table-aligned';
    renderTable(table, {
        columns: [
            { title: '群組名稱', render: g => roleText('lf-text-title', g.groupName) },
            { title: '角色', className: 'lf-col-w-md', render: g => roleBadge(g.role) },
            { title: '成員數', className: 'text-end lf-col-w-sm', render: g => String(g.memberCount) },
            { title: '派工池', className: 'text-center lf-col-w-sm', render: g => renderDispatchPoolToggle(g) },
            { title: '狀態', className: 'lf-col-w-sm', render: g => activeBadge(g.active) },
            { title: '', className: 'text-end lf-col-w-md', render: g => groupActions('user', g) }
        ],
        rows: groups,
        empty: { title: '尚無群組', hint: '可按「新增群組」建立。' }
    });
    container.appendChild(table);
}

function renderHostGroups() {
    renderTable(document.getElementById('host-group-list'), {
        columns: [
            { title: '群組名稱', render: g => hostGroupNameCell(g) },
            { title: '主機數', className: 'text-end', render: g => String(g.hostCount) },
            { title: '看得到的派工池群組', className: 'lf-col-nowrap', render: g => visiblePoolGroupsCell(g) },
            { title: '狀態', render: g => activeBadge(g.active) },
            { title: '', className: 'text-end', render: g => groupActions('host', g) }
        ],
        rows: hostGroups,
        empty: { title: '尚無主機群組', hint: '可於「NetIQ 維護 > 匯入」掃描匯入時建立，或按「新增群組」建立。' }
    });
}

/**
 * 「看得到的派工池群組」欄（第 81 輪批次 U，F17-3）：數量來自後端（visiblePoolGroups）。
 * 0＝沒有任何派工池群組看得到，群組內的主機不會被自動派工：標警示並附「去授權」（切到授權矩陣頁籤）。
 * null＝不適用（群組停用、沒有啟用主機，或派工池沒有可接單的成員），顯示「—」。
 */
function visiblePoolGroupsCell(group) {
    const count = group.visiblePoolGroups;
    if (count === null || count === undefined) {
        const none = roleText('lf-text-meta', '—');
        none.title = '群組停用、沒有啟用的主機，或派工池沒有可接單的成員，無從判定';
        return none;
    }
    if (count > 0) return document.createTextNode(`${count} 個`);
    const wrap = document.createElement('span');
    wrap.className = 'd-inline-flex align-items-center gap-2';
    const link = document.createElement('a');
    link.href = '#access';
    link.textContent = '去授權';
    wrap.append(statusBadge('0 個，不會被自動派工', 'warning'), link);
    return wrap;
}

/** 群組名稱是列的主體（純文字）；開成員視窗改由列尾的「成員」按鈕，兩千台規模下逐台編輯不現實 */
function hostGroupNameCell(group) {
    return roleText('lf-text-title', group.groupName);
}

/**
 * 授權矩陣：列＝使用者群組、欄＝主機群組。
 * 勾選即時送出——這種「一次改一格」的操作若還要按儲存，很容易改完忘了按。
 */
function renderMatrix() {
    const container = document.getElementById('access-matrix');

    // 沒有部門群組＝一般使用者無從取得任何主機的檢視權限：指路到建立部門群組，不只說「沒有」
    if (!userGroups.some(g => g.role === 'User')) {
        renderEmpty(container, {
            title: '還沒有部門群組',
            hint: '一般使用者要透過部門群組取得主機的檢視權限。'
        });
        const actionWrap = document.createElement('div');
        actionWrap.className = 'mt-3';
        actionWrap.appendChild(button('建立部門群組', { onClick: () => openModal('user', null) }));
        container.querySelector('.lf-empty').appendChild(actionWrap);
        return;
    }

    if (matrix.userGroups.length === 0 || matrix.hostGroups.length === 0) {
        renderEmpty(container, {
            title: '尚無可設定的授權',
            hint: '需要至少一個一般使用者群組與一個主機群組才能設定授權。'
        });
        return;
    }

    const wrap = document.createElement('div');

    // 矩陣不是授權的全貌（體檢 M9）：負責人路徑不經過這裡，只看矩陣會盤點錯
    const note = document.createElement('div');
    note.className = 'lf-text-meta px-3 pt-3 pb-2';
    note.textContent = '勾選＝該部門可看見該群組的主機。此矩陣不含「負責人」路徑——'
        + '主機一旦指定負責人，那個人不必在這裡被勾選也看得到該主機，並自動取得處理能力'
        + '（負責人於「主機」頁維護）。';
    wrap.appendChild(note);

    // 矩陣表頭的欄位數隨主機群組動態變動：欄位定義逐欄產生，排序／空狀態一律交給 renderTable
    matrixChecks.clear();
    const matrixColumns = [{
        title: '使用者群組 ＼ 主機群組',
        className: 'lf-matrix-sticky',
        render: row => {
            const name = document.createElement('span');
            name.className = 'lf-text-title';
            name.textContent = row.userGroupName;
            if (!row.active) {
                const hint = document.createElement('span');
                hint.className = 'lf-badge lf-badge--secondary ms-2';
                hint.textContent = '已停用';
                name.appendChild(hint);
            }
            return name;
        }
    }];
    for (const hostGroup of matrix.hostGroups) {
        const fullTitle = `${hostGroup.groupName}（${hostGroup.hostCount ?? 0} 台）`;
        matrixColumns.push({
            title: fullTitle,
            className: 'text-center',
            // 欄標題過長以省略號截斷，完整名稱與台數放 title
            renderHeader: () => {
                const label = document.createElement('span');
                label.className = 'lf-matrix-col-title';
                label.title = fullTitle;
                label.textContent = fullTitle;
                return label;
            },
            render: row => {
                const checkbox = document.createElement('input');
                checkbox.type = 'checkbox';
                checkbox.className = 'form-check-input';
                checkbox.checked = row.grantedHostGroupIds.includes(hostGroup.groupId);
                checkbox.setAttribute('aria-label', `${row.userGroupName} 可存取 ${hostGroup.groupName}`);
                checkbox.addEventListener('change', () => onToggleAccess(row, hostGroup, checkbox));
                if (!matrixChecks.has(row.userGroupId)) matrixChecks.set(row.userGroupId, new Map());
                matrixChecks.get(row.userGroupId).set(hostGroup.groupId, checkbox);
                return checkbox;
            }
        });
    }

    const tableHost = document.createElement('div');
    renderTable(tableHost, { columns: matrixColumns, rows: matrix.userGroups });
    wrap.appendChild(tableHost);
    container.replaceChildren(wrap);
}

/** 以伺服器回的完整清單重繪該列的勾選（別人剛做的變更也會跟著出現） */
function syncRowChecks(row) {
    const checks = matrixChecks.get(row.userGroupId);
    if (!checks) return;
    for (const [hostGroupId, box] of checks) box.checked = row.grantedHostGroupIds.includes(hostGroupId);
}

/** 每勾或取消一格只送那一格的增或減，由伺服器依當下狀態套用（不送整份清單，避免舊畫面互相覆蓋） */
async function onToggleAccess(row, hostGroup, checkbox) {
    const wantGrant = checkbox.checked;
    checkbox.disabled = true;
    // 同一列連點多格時回應可能亂序：每列各有序號，較舊的回應（成功或失敗）晚到都不得蓋掉較新的結果
    let guard = accessSeqByRow.get(row.userGroupId);
    if (!guard) {
        guard = createSeqGuard();
        accessSeqByRow.set(row.userGroupId, guard);
    }
    const seq = guard.next();
    try {
        const result = await api.put(`/api/admin/access/${row.userGroupId}`,
            wantGrant ? { grant: [hostGroup.groupId], revoke: [] } : { grant: [], revoke: [hostGroup.groupId] });
        // 舊回應仍是一次成功的變更（提示照出），只是不套用它那份已過時的清單
        if (guard.isCurrent(seq)) {
            row.grantedHostGroupIds = result.grantedHostGroupIds;
            syncRowChecks(row);
        }
        noteAccessChange(row.userGroupName, hostGroup.groupName, wantGrant);
        await refreshHostGroups();
    } catch {
        if (!guard.isCurrent(seq)) return;
        // 錯誤已由 api.js 顯示；畫面可能已與資料庫不符，重新載入整張矩陣
        await reloadMatrixAfterFailure();
    } finally {
        checkbox.disabled = false;
    }
}

/**
 * 授權或派工池變更後重新取主機群組清單並重畫表：「看得到的派工池群組」數字由後端依當下授權與派工池算出，
 * 前端不自己推算。失敗時保留原畫面（錯誤已由 api.js 顯示）；較舊的回應晚到不蓋掉較新的。
 */
async function refreshHostGroups() {
    const seq = hostGroupsSeq.next();
    try {
        const latest = await api.get('/api/admin/host-groups');
        if (!hostGroupsSeq.isCurrent(seq)) return;
        hostGroups = latest;
        renderHostGroups();
    } catch {
        // 數字暫時沒更新不影響授權本身；錯誤已由 api.js 顯示
    }
}

async function reloadMatrixAfterFailure() {
    try {
        matrix = await api.get('/api/admin/access');
        renderMatrix();
        toast('授權沒有儲存成功，已重新載入最新的授權矩陣。', 'warning', 5000);
    } catch {
        // 連重新載入都失敗：錯誤已由 api.js 顯示
    }
}

/** 連續勾選的成功提示合併成一則，內容寫出實際變更 */
function noteAccessChange(userGroupName, hostGroupName, granted) {
    pendingAccessNotes.push({ userGroupName, hostGroupName, granted });
    if (accessToastTimer) clearTimeout(accessToastTimer);
    accessToastTimer = setTimeout(flushAccessToast, ACCESS_TOAST_MERGE_MS);
}

function flushAccessToast() {
    accessToastTimer = null;
    const notes = pendingAccessNotes;
    pendingAccessNotes = [];
    if (notes.length === 0) return;

    const single = new Set(notes.map(n => n.userGroupName)).size === 1;
    const label = n => single ? n.hostGroupName : `${n.userGroupName}／${n.hostGroupName}`;
    const parts = [];
    const granted = notes.filter(n => n.granted).map(label);
    const revoked = notes.filter(n => !n.granted).map(label);
    if (granted.length > 0) parts.push(`已授權：${granted.join('、')}`);
    if (revoked.length > 0) parts.push(`已收回：${revoked.join('、')}`);
    toast(`${single ? `「${notes[0].userGroupName}」` : ''}${parts.join('；')}`, 'success', 2500);
}

// ── 群組編輯 ─────────────────────────────────────────────────────────────────

function groupActions(kind, group) {
    const wrap = document.createElement('div');
    wrap.className = 'd-flex gap-1 justify-content-end';

    // 主機群組：成員視窗（目前成員／加入成員）從列尾開，不再靠點群組名稱
    if (kind === 'host') wrap.appendChild(button('成員', { variant: 'outline-primary', opens: 'dialog', onClick: () => openMembersModal(group) }));
    wrap.appendChild(button('編輯', { variant: 'outline-primary', opens: 'dialog', onClick: () => openModal(kind, group) }));

    // 系統內建群組不顯示刪除鈕：整套授權建立在這些群組上，刪掉就沒有依據了
    if (!(kind === 'user' && group.builtin)) {
        wrap.appendChild(button('刪除', { variant: 'outline-danger', onClick: () => onDelete(kind, group) }));
    }

    return wrap;
}

function openModal(kind, group) {
    editing = { kind, group };
    document.getElementById('group-form-status').replaceChildren();

    document.getElementById('group-modal-title').textContent =
        group ? `編輯群組 ${group.groupName}` : (kind === 'user' ? '新增使用者群組' : '新增主機群組');
    document.getElementById('group-name').value = group?.groupName ?? '';
    document.getElementById('group-active').checked = group?.active ?? true;

    const roleField = document.getElementById('group-role-field');
    const roleSelect = document.getElementById('group-role');
    const roleHint = document.getElementById('group-role-hint');

    roleField.classList.toggle('d-none', kind !== 'user');

    const hostAccessField = document.getElementById('group-host-access-field');
    hostAccessField.classList.toggle('d-none', kind !== 'user');

    if (kind === 'user') {
        roleSelect.value = group?.role ?? 'User';
        // builtin 群組可以改名（配合公司慣例），但角色不可改
        roleSelect.disabled = !!group?.builtin;
        roleHint.textContent = group?.builtin
            ? '系統內建群組的角色不可變更，但可以改名或停用。'
            : '';

        const granted = new Set(
            group ? matrix.userGroups.find(r => r.userGroupId === group.groupId)?.grantedHostGroupIds ?? [] : []);
        editingGrantedBefore = new Set(granted);
        renderHostAccessChecks(granted);
        updateHostAccessVisibility();
    }

    document.getElementById('group-dispatch-pool').checked = true;
    syncDispatchPoolField(kind, group, roleSelect.value);

    modal.show();
}

/** 使用者群組編輯內嵌的主機群組勾選（僅 Role=User 用得到，寫入走既有 access API） */
function renderHostAccessChecks(grantedIds) {
    checkboxList(document.getElementById('group-host-access-checks'), hostGroups.map(g => ({
        id: g.groupId,
        label: g.groupName,
        checked: grantedIds.has(g.groupId)
    })), '尚無主機群組，請先於「主機群組」頁籤建立。');
}

/** 其他角色（Dev/Manager/Admin）本來就看得到全部主機，勾選對它們沒有意義，改顯示說明文字 */
function updateHostAccessVisibility() {
    const isUserRole = document.getElementById('group-role').value === 'User';
    reveal(document.getElementById('group-host-access-checks'), isUserRole);
    reveal(document.getElementById('group-host-access-viewall'), !isUserRole);
}

document.getElementById('group-role').addEventListener('change', event => {
    swap(document.getElementById('group-role-fields'), () => {
        updateHostAccessVisibility();
        syncDispatchPoolField(editing.kind, editing.group, event.target.value);
    });
});

/** 「加入派工池」只出現在新增處理人（User 角色）群組時；既有群組在清單的「派工池」欄切換 */
function syncDispatchPoolField(kind, group, role) {
    const visible = kind === 'user' && !group && role === 'User';
    reveal(document.getElementById('group-dispatch-pool-field'), visible);
}

function wantsDispatchPool() {
    return !document.getElementById('group-dispatch-pool-field').classList.contains('d-none')
        && document.getElementById('group-dispatch-pool').checked;
}

/** 群組存檔後寫派工池開關；失敗時群組保留，告訴使用者去哪裡補 */
async function joinDispatchPool(group, wanted = wantsDispatchPool()) {
    if (!wanted) return;
    try {
        await api.put(`/api/admin/groups/${group.groupId}/dispatch-pool`, { inPool: true }, { silent: true });
    } catch {
        toast(`群組「${group.groupName}」已儲存，但加入派工池失敗，請在清單的「派工池」欄勾選。`, 'warning', 8000);
    }
}

function selectedHostAccessIds() {
    return Array.from(document.querySelectorAll('#group-host-access-checks input:checked'))
        .map(input => Number(input.value));
}

form.addEventListener('submit', async event => {
    event.preventDefault();

    const name = document.getElementById('group-name').value.trim();
    const formStatus = document.getElementById('group-form-status');
    formStatus.replaceChildren();
    if (!name) {
        formStatus.appendChild(statusNote('warning', '請輸入群組名稱'));
        document.getElementById('group-name').focus();
        return;
    }

    const saveButton = document.getElementById('group-save');
    const groupModal = document.getElementById('group-modal');
    const restore = withBusy(saveButton, '儲存中', groupModal);
    const sameOpening = holdOpening(groupModal);
    // 表單與開啟時的授權一律在送出前取好：回應回來時畫面上可能已經是另一個群組
    const kind = editing.kind;
    const grantedBefore = editingGrantedBefore;
    const selected = new Set(selectedHostAccessIds());
    const joinPool = wantsDispatchPool();

    try {
        const payload = {
            groupId: editing.group?.groupId ?? 0,
            groupName: name,
            active: document.getElementById('group-active').checked
        };

        if (kind === 'user') {
            payload.role = document.getElementById('group-role').value;
            const saved = await api.post('/api/admin/groups', payload, { silent: true });
            await joinDispatchPool(saved, joinPool);

            // 兩段式：群組本身已存檔，主機可見範圍走既有 access API 另外送出。
            if (payload.role === 'User') {
                // 只送與開啟時的差異：沒有差異就不送，也不會蓋掉別人在這段時間做的授權變更
                const grant = [...selected].filter(id => !grantedBefore.has(id));
                const revoke = [...grantedBefore].filter(id => !selected.has(id));
                if (grant.length > 0 || revoke.length > 0) {
                    try {
                        await api.put(`/api/admin/access/${saved.groupId}`, { grant, revoke }, { silent: true });
                    } catch (error) {
                        toast(
                            `群組「${saved.groupName}」已儲存，但可檢視的主機群組沒有設定成功：${error.message}請至「授權矩陣」頁籤手動設定。`,
                            'warning', sameOpening() ? 8000 : 0);
                        if (sameOpening()) modal.hide();
                        await guardLoad(groupLoadContainers(), load);
                        return;
                    }
                }
            }
        } else {
            await api.post('/api/admin/host-groups', payload, { silent: true });
        }

        toast(`已儲存群組 ${name}`, 'success');
        if (sameOpening()) modal.hide();
        await guardLoad(groupLoadContainers(), load);
    } catch (error) {
        reportSaveFailure(error, sameOpening, name);
    } finally {
        sameOpening.done();
        restore();
    }
});

async function onDelete(kind, group) {
    const count = kind === 'user' ? group.memberCount : group.hostCount;
    const unit = kind === 'user' ? '位成員' : '台主機';

    const confirmed = await confirmAction({
        title: '刪除群組',
        message: count > 0
            ? `「${group.groupName}」目前有 ${count} ${unit}，必須先移出才能刪除。`
            : `將刪除群組「${group.groupName}」，以及所有以它為對象的授權設定。此操作無法復原。`,
        confirmText: '刪除'
    });
    if (!confirmed) return;

    try {
        const url = kind === 'user'
            ? `/api/admin/groups/${group.groupId}`
            : `/api/admin/host-groups/${group.groupId}`;
        await api.delete(url);
        toast(`已刪除群組「${group.groupName}」`, 'success');
        await guardLoad(groupLoadContainers(), load);
    } catch {
        // 錯誤已由 api.js 顯示（含「還有成員」這類業務錯誤）
    }
}

document.querySelector('[data-new-user-group]').addEventListener('click', () => openModal('user', null));
document.querySelector('[data-new-host-group]').addEventListener('click', () => openModal('host', null));

// ── 成員 modal：頁籤切換 ─────────────────────────────────────────────────────

const membersTabs = bindTabs(document.getElementById('members-tabs'), {
    onChange: name => {
        // 兩組頁尾按鈕跟頁籤同時換，不各自淡入
        document.getElementById('members-footer-current').classList.toggle('d-none', name !== 'current');
        document.getElementById('members-footer-add').classList.toggle('d-none', name !== 'add');
    }
});

function openMembersModal(group) {
    membersState = { groupId: group.groupId, groupName: group.groupName, mode: 'cidr', query: null, preview: null };
    selectedCurrent = new Map();
    selectedAdd = new Set();
    document.getElementById('members-group-name').textContent = group.groupName;

    // 每次開啟固定回到「目前成員」頁籤（面板與頁尾按鈕由 onChange 同步），並重置「加入成員」頁籤的殘留狀態
    membersTabs.show('current');

    membersInput.value = '';
    setMembersMode('cidr');
    document.getElementById('members-summary').textContent = '';
    document.getElementById('members-preview').replaceChildren();
    document.getElementById('members-pager').replaceChildren();
    reveal(document.getElementById('members-remove-field'), false);
    document.getElementById('members-remove-others').checked = false;
    // 上一個群組還在途的預覽作廢：不然它回來時會畫進這個群組的視窗
    previewSeq.next();
    updateMembersApplyState();

    // 目前成員區先清空：這個群組載入失敗時不得留著上一個群組的台數、分頁與可按的移出鈕
    document.getElementById('current-members-summary').textContent = '';
    document.getElementById('current-members-pager').replaceChildren();
    document.getElementById('current-members-remove').disabled = true;
    document.getElementById('current-members-warning').replaceChildren();

    loadCurrentMembers(group.groupId, 1);
    membersModal.show();
}

// ── 目前成員（伺服器分頁，頁內依 /24 分組，勾選跨頁保留） ─────────────────────

/** 目前成員與加入預覽各一個請求序號：連點換頁或換群組時，只畫最後一次的結果 */
const currentMembersSeq = createSeqGuard();
const previewSeq = createSeqGuard();

async function loadCurrentMembers(groupId, page = 1) {
    const container = document.getElementById('current-members-list');
    const seq = currentMembersSeq.next();
    renderLoading(container, 3);
    let result;
    try {
        result = await api.get(`/api/admin/host-groups/${groupId}/members?page=${page}&pageSize=${MEMBERS_PAGE_SIZE}`, { silent: true });
        // 移出後原頁可能已不存在：退回最後一頁
        if (result.items.length === 0 && result.total > 0 && page > 1) {
            const lastPage = Math.ceil(result.total / result.pageSize);
            result = await api.get(`/api/admin/host-groups/${groupId}/members?page=${lastPage}&pageSize=${MEMBERS_PAGE_SIZE}`, { silent: true });
        }
    } catch {
        if (currentMembersSeq.isCurrent(seq)) {
            renderError(container, { message: '載入目前成員失敗', onRetry: () => loadCurrentMembers(groupId, page) });
        }
        return;
    }
    if (!currentMembersSeq.isCurrent(seq)) return;
    currentMembers = result;
    renderCurrentMembers();
}

function renderCurrentMembers() {
    const container = document.getElementById('current-members-list');
    const items = currentMembers.items;

    renderPagination(document.getElementById('current-members-pager'), {
        page: currentMembers.page,
        totalPages: Math.ceil(currentMembers.total / currentMembers.pageSize),
        onPage: page => loadCurrentMembers(membersState.groupId, page)
    });

    if (items.length === 0) {
        renderEmpty(container, { title: '尚無成員', hint: '用「加入成員」頁籤依網段或關鍵字加入主機。' });
        updateCurrentMembersState();
        return;
    }

    const bySubnet = new Map();
    for (const member of items) {
        const cidr = slash24(member.ipAddress);
        if (!bySubnet.has(cidr)) bySubnet.set(cidr, []);
        bySubnet.get(cidr).push(member);
    }

    container.replaceChildren();
    for (const [cidr, members] of [...bySubnet.entries()].sort((a, b) => compareText(a[0], b[0]))) {
        const details = document.createElement('details');
        details.className = 'mb-2 border rounded';
        details.open = true;

        const summary = document.createElement('summary');
        summary.className = 'px-2 py-1 lf-text-meta lf-pointer';
        // 分頁時同一網段可能跨頁：數字只代表本頁，避免看成兩個網段各有幾台
        const onePage = currentMembers.total <= items.length;
        summary.textContent = `${cidr}（${onePage ? '' : '本頁 '}${formatNumber(members.length)} 台）`;
        details.appendChild(summary);

        const body = document.createElement('div');
        body.className = 'px-2 pb-2';
        for (const member of members) body.appendChild(currentMemberRow(member));
        details.appendChild(body);
        container.appendChild(details);
    }

    updateCurrentMembersState();
}

/** 沒有 IP 的主機（本機直讀）歸到「其他」，不強行湊 /24 */
function slash24(ip) {
    const parts = (ip ?? '').split('.');
    if (parts.length !== 4) return '其他（無 IP）';
    return `${parts[0]}.${parts[1]}.${parts[2]}.0/24`;
}

function currentMemberRow(member) {
    const row = document.createElement('div');
    row.className = 'd-flex align-items-center gap-2 py-1';

    const box = document.createElement('input');
    box.type = 'checkbox';
    box.className = 'form-check-input lf-current-member';
    box.dataset.hostId = String(member.hostId);
    box.setAttribute('aria-label', `選取 ${member.hostName}`);
    box.checked = selectedCurrent.has(member.hostId);
    box.addEventListener('change', () => {
        // 勾選存在記憶體：跨頁保留，連同 otherGroupCount（切頁後仍能算「將未分組」）
        if (box.checked) selectedCurrent.set(member.hostId, member.otherGroupCount);
        else selectedCurrent.delete(member.hostId);
        updateCurrentMembersState();
    });
    row.appendChild(box);

    const name = document.createElement('span');
    name.textContent = member.ipAddress ? `${member.hostName}　${member.ipAddress}` : member.hostName;
    row.appendChild(name);

    if (member.otherGroupCount === 0) {
        const badge = document.createElement('span');
        badge.className = 'lf-badge lf-badge--warning';
        badge.textContent = '移除後將未分組';
        row.appendChild(badge);
    }
    return row;
}

function updateCurrentMembersState() {
    document.getElementById('current-members-remove').disabled = selectedCurrent.size === 0;

    const selectedText = selectedCurrent.size > 0 ? `，已選 ${formatNumber(selectedCurrent.size)} 台` : '';
    document.getElementById('current-members-summary').textContent =
        `共 ${formatNumber(currentMembers.total)} 台${selectedText}`;

    const ungroupCount = [...selectedCurrent.values()].filter(count => count === 0).length;
    document.getElementById('current-members-warning').replaceChildren(
        ...(ungroupCount > 0 ? [statusNote('warning', `${formatNumber(ungroupCount)} 台將變未分組（一般使用者看不到，負責人除外）`)] : []));
}

document.getElementById('current-members-remove').addEventListener('click', async () => {
    const hostIds = [...selectedCurrent.keys()];
    if (hostIds.length === 0) return;

    const confirmed = await confirmAction({
        title: '移出主機群組成員',
        message: `將把 ${formatNumber(hostIds.length)} 台主機移出「${membersState.groupName}」，其餘主機群組不受影響。`,
        confirmText: '移出'
    });
    if (!confirmed) return;

    const button = document.getElementById('current-members-remove');
    const membersElement = document.getElementById('members-modal');
    const restore = withBusy(button, '移出中', membersElement);
    const sameOpening = holdOpening(membersElement);
    const { groupId, groupName } = membersState;
    try {
        await api.post(`/api/admin/host-groups/${groupId}/members/remove`, { hostIds }, { silent: true });
        toast(`已從「${groupName}」移出 ${formatNumber(hostIds.length)} 台主機`, 'success');
        if (sameOpening()) {
            selectedCurrent.clear();
            clearModalGuard(document.getElementById('members-modal'));   // 已存檔、視窗還開著：關閉時不再問要不要放棄
            await loadCurrentMembers(groupId, currentMembers.page);
        }
        await guardLoad(groupLoadContainers(), load);   // 群組清單的主機數要跟著更新
    } catch (error) {
        reportSaveFailure(error, sameOpening, `「${groupName}」移出成員`);
    } finally {
        sameOpening.done();
        restore();
    }
});

// ── 批次加入成員（網段／關鍵字，伺服器分頁預覽）─────────────────────────────

const membersInput = document.getElementById('members-input');

function setMembersMode(mode) {
    membersState.mode = mode;
    for (const btn of document.querySelectorAll('#members-mode [data-mode]')) {
        btn.classList.toggle('active', btn.dataset.mode === mode);
    }
    membersInput.placeholder = mode === 'cidr'
        ? '192.168.0.0/24、192.168.0.* 或單一 IP'
        : '主機名或 IP 關鍵字';
}

document.getElementById('members-mode').addEventListener('click', event => {
    const btn = event.target.closest('[data-mode]');
    if (btn) setMembersMode(btn.dataset.mode);
});

document.getElementById('members-search').addEventListener('click', searchMembers);
membersInput.addEventListener('keydown', event => {
    if (event.key === 'Enter') { event.preventDefault(); searchMembers(); }
});

async function searchMembers() {
    const value = membersInput.value.trim();
    if (!value) {
        document.getElementById('members-summary').replaceChildren(statusNote('warning', '請輸入網段或關鍵字'));
        return;
    }

    // 新條件＝新的預覽：勾選清空（舊條件的勾選不該帶進新結果）
    selectedAdd = new Set();
    membersState.query = membersState.mode === 'cidr' ? { pattern: value } : { query: value };
    // 條件已換、結果還沒回來：舊預覽的台數不得配新條件送出「全部加入」
    membersState.preview = null;
    updateMembersApplyState();
    await loadPreviewPage(1);
}

async function loadPreviewPage(page) {
    const seq = previewSeq.next();
    try {
        const preview = await api.post(
            `/api/admin/host-groups/${membersState.groupId}/members/preview`,
            { ...membersState.query, page, pageSize: MEMBERS_PAGE_SIZE });
        if (!previewSeq.isCurrent(seq)) return;
        membersState.preview = preview;
        renderMembersPreview(preview);
    } catch {
        if (!previewSeq.isCurrent(seq)) return;
        // 錯誤已由 api.js 顯示（含網段格式錯誤）；舊結果一併清掉，不留下看起來仍可勾選的表格
        membersState.preview = null;
        document.getElementById('members-preview').replaceChildren();
        document.getElementById('members-pager').replaceChildren();
        hideRemoveOthers();
        updateMembersApplyState();
    }
}

function renderMembersPreview(preview) {
    const summary = document.getElementById('members-summary');
    const removeField = document.getElementById('members-remove-field');
    const pager = document.getElementById('members-pager');

    if (preview.matchCount === 0) {
        summary.textContent = '沒有命中任何主機。請調整網段或關鍵字後重新查找；沒有命中就沒有可加入的主機。';
        document.getElementById('members-preview').replaceChildren();
        pager.replaceChildren();
        hideRemoveOthers();
        updateMembersApplyState();
        return;
    }

    // 勾選存在 selectedAdd：預設不勾，避免使用者以為已全選；換頁後回來仍保留
    renderTable(document.getElementById('members-preview'), {
        columns: [
            { title: '', className: 'text-center', render: c => memberCheckbox(c) },
            { title: '主機', truncate: true, render: c => c.hostName },
            { title: 'IP', render: c => c.ipAddress ?? '' },
            { title: '現有群組', render: c => currentGroupsCell(c) }
        ],
        rows: preview.candidates,
        empty: { title: '沒有符合條件的主機', hint: '請調整條件後重新預覽。' }
    });

    renderPagination(pager, {
        page: preview.page,
        totalPages: Math.ceil(preview.matchCount / preview.pageSize),
        onPage: next => loadPreviewPage(next)
    });

    if (preview.inOtherGroupsCount === 0) hideRemoveOthers();
    else reveal(removeField, true);
    updateMembersApplyState();
}

/** 沒有主機屬其他群組時收起「移出原群組」並取消勾選：看不到的勾選不得跟著送出 */
function hideRemoveOthers() {
    reveal(document.getElementById('members-remove-field'), false);
    document.getElementById('members-remove-others').checked = false;
}

function memberCheckbox(candidate) {
    const box = document.createElement('input');
    box.type = 'checkbox';
    box.className = 'form-check-input';
    box.dataset.hostId = String(candidate.hostId);
    box.setAttribute('aria-label', `選取 ${candidate.hostName}`);
    box.checked = !candidate.alreadyInTarget && selectedAdd.has(candidate.hostId);
    box.disabled = candidate.alreadyInTarget;
    box.title = candidate.alreadyInTarget ? '已在本群組' : '';
    box.addEventListener('change', () => {
        if (box.checked) selectedAdd.add(candidate.hostId);
        else selectedAdd.delete(candidate.hostId);
        updateMembersApplyState();
    });
    return box;
}

function currentGroupsCell(candidate) {
    const wrap = document.createElement('span');
    if (candidate.alreadyInTarget) {
        const badge = document.createElement('span');
        badge.className = 'lf-badge lf-badge--success';
        badge.textContent = '已在本群組';
        wrap.appendChild(badge);
        return wrap;
    }
    // 已屬其他群組顯性通知（主色徽章），使用者才知道這台已經歸別的群組管
    for (const name of candidate.currentGroups) {
        const badge = document.createElement('span');
        badge.className = 'lf-badge lf-badge--primary me-1';
        badge.textContent = name;
        wrap.appendChild(badge);
    }
    return wrap;
}

/** 「全部加入」實際會加的台數：命中數扣掉已在本群組的 */
function addableMatchCount() {
    const preview = membersState.preview;
    return preview ? Math.max(0, preview.matchCount - preview.alreadyInTargetCount) : 0;
}

function updateMembersApplyState() {
    const preview = membersState.preview;
    const applyBtn = document.getElementById('members-apply');
    const allBtn = document.getElementById('members-apply-all');
    const addable = addableMatchCount();

    applyBtn.textContent = `加入勾選的 ${formatNumber(selectedAdd.size)} 台`;
    applyBtn.disabled = selectedAdd.size === 0;
    allBtn.textContent = `全部加入符合條件的 ${formatNumber(addable)} 台`;
    allBtn.disabled = addable === 0;

    if (!preview || preview.matchCount === 0) return;
    document.getElementById('members-summary').textContent =
        `命中 ${formatNumber(preview.matchCount)} 台` +
        (preview.inOtherGroupsCount > 0 ? `，其中 ${formatNumber(preview.inOtherGroupsCount)} 台已屬其他群組` : '') +
        `；已勾選 ${formatNumber(selectedAdd.size)} 台`;
}

async function submitAddMembers(button, busyText, body, confirmMessage) {
    if (confirmMessage) {
        const confirmed = await confirmAction({
            title: '加入主機群組成員',
            message: confirmMessage,
            confirmText: '加入'
        });
        if (!confirmed) return;
    }

    const removeFromOthers = document.getElementById('members-remove-others').checked;
    const membersElement = document.getElementById('members-modal');
    const restore = withBusy(button, busyText, membersElement);
    const sameOpening = holdOpening(membersElement);
    const { groupId, groupName } = membersState;
    try {
        const result = await api.post(`/api/admin/host-groups/${groupId}/members`, { ...body, removeFromOthers }, { silent: true });
        const moved = result.movedFromOthersCount > 0 ? `；另有 ${formatNumber(result.movedFromOthersCount)} 台原已在本群組，已移出其他群組` : '';
        toast(`已將 ${formatNumber(result.addedCount)} 台主機加入「${groupName}」${moved}`, 'success');
        if (sameOpening()) membersModal.hide();
        await guardLoad(groupLoadContainers(), load);
    } catch (error) {
        reportSaveFailure(error, sameOpening, `「${groupName}」加入成員`);
    } finally {
        sameOpening.done();
        restore();
    }
}

document.getElementById('members-apply').addEventListener('click', () => {
    if (selectedAdd.size === 0) return;
    submitAddMembers(document.getElementById('members-apply'), '加入中', { hostIds: [...selectedAdd] });
});

document.getElementById('members-apply-all').addEventListener('click', () => {
    const addable = addableMatchCount();
    if (addable === 0) return;
    // 後端以同一條件重新比對：預覽後才新增的符合主機也會一併加入
    submitAddMembers(
        document.getElementById('members-apply-all'), '加入中',
        { allMatching: true, ...membersState.query },
        `將把符合條件、尚未在「${membersState.groupName}」的 ${formatNumber(addable)} 台主機全部加入（以送出當下的比對結果為準）。` +
        (document.getElementById('members-remove-others').checked
            ? '已勾選「移出原群組」：符合條件的主機（含原本就在本群組的）都會從其他群組移出。'
            : ''));
});

function roleBadge(role) {
    const variants = { Admin: 'danger', Manager: 'primary', Dev: 'info', User: 'secondary' };
    const span = document.createElement('span');
    span.className = `lf-badge lf-badge--${variants[role] ?? 'secondary'}`;
    span.textContent = role;
    return span;
}

function renderDispatchPoolToggle(group) {
    const wrap = document.createElement('div');
    wrap.className = 'form-check d-flex justify-content-center m-0';

    const input = document.createElement('input');
    input.type = 'checkbox';
    input.className = 'form-check-input';
    input.checked = !!group.dispatchPool;
    input.setAttribute('aria-label', `派工池：${group.groupName}`);

    if (group.builtin) {
        input.disabled = true;
        input.title = '系統內建群組不能設為派工池';
        wrap.title = '系統內建群組不能設為派工池';
    } else {
        input.addEventListener('change', async () => {
            const next = input.checked;
            input.disabled = true;
            try {
                await api.put(`/api/admin/groups/${group.groupId}/dispatch-pool`, { inPool: next }, { silent: true });
                group.dispatchPool = next;
                toast('已更新派工池設定');
                await refreshHostGroups();
            } catch (error) {
                input.checked = !next;
                toast(error.message, 'danger');
            } finally {
                input.disabled = false;
            }
        });
    }

    wrap.appendChild(input);
    return wrap;
}

function activeBadge(active) {
    const span = document.createElement('span');
    span.className = `lf-badge lf-badge--${active ? 'success' : 'secondary'}`;
    span.textContent = active ? '啟用' : '停用';
    return span;
}

guardLoad(groupLoadContainers(), load);
