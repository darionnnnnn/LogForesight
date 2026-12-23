/**
 * 資料匯入（docs/WEB-SPEC.md §9.9）：上傳 → 預覽 → 套用，＋歷次匯入紀錄。
 *
 * §2a（回饋第十一輪）起本頁只剩「負責人」一種 CSV——使用者／主機／群組授權三種已退役，
 * NetIQ 掃描匯入搬到「NetIQ 維護 > 匯入」分頁（§1）。匯入紀錄仍留在本頁且含全部來源
 * （含已退役類型的歷史紀錄）：匯入紀錄是稽核性質的歷史事實，不隨功能退役消失。
 */

import { api } from '../core/api.js';
import { renderTable, renderLoading, confirmAction, withBusy, guardLoad, renderPageHeader } from '../core/ui.js';
import { statusNote } from '../core/elements.js';
import { appUrl } from '../core/paths.js';
import { scrollToElement } from '../core/motion.js';
import { formatDateTime, formatUserName } from '../core/format.js';

const previewCard = document.getElementById('preview-card');
const previewFile = document.getElementById('preview-file');
const previewSummary = document.getElementById('preview-summary');
const previewWarnings = document.getElementById('preview-warnings');
const previewRows = document.getElementById('preview-rows');
const applyButton = document.getElementById('preview-apply');
const importStatus = document.getElementById('import-status');

/** 上傳與套用的結果訊息（statusNote；失敗帶 role=alert）；傳 null 清除 */
function showStatus(type, text) {
    if (!importStatus) return;
    importStatus.replaceChildren(...(text ? [statusNote(type, text)] : []));
}

// 已退役類型（Users／Hosts／GroupAccess）保留顯示名稱：歷次匯入紀錄裡還有它們的資料列
const KIND_NAMES = { Users: '使用者', Hosts: '主機', GroupAccess: '群組授權', Owners: '負責人', Netiq: 'NetIQ 掃描匯入' };
const ACTION_META = {
    Add: { text: '新增', variant: 'success' },
    Update: { text: '更新', variant: 'primary' },
    Unchanged: { text: '不變', variant: 'light' },
    Error: { text: '錯誤', variant: 'danger' }
};

let currentPlan = null;
let currentKind = null;

// 頁首：說明其他資料的建立入口（含三個站內連結，連結走 appUrl 以相容子 Application 掛載）
function pageLink(path, text) {
    const a = document.createElement('a');
    a.href = appUrl(path);
    a.textContent = text;
    return a;
}
renderPageHeader(document.getElementById('page-header'), {
    subtitle: [
        '主機的建立來源是「', pageLink('/admin/netiq', 'NetIQ 維護 > 匯入'),
        '」掃描匯入與批次自動登錄；使用者請於「', pageLink('/admin/users', '使用者'),
        '」頁新增（支援一次多筆），群組授權請於「', pageLink('/admin/groups', '群組與授權'),
        '」頁的授權矩陣設定。'
    ]
});

for (const input of document.querySelectorAll('[data-upload]')) {
    input.addEventListener('change', async () => {
        const file = input.files?.[0];
        if (!file) return;

        showStatus(null);
        const kind = input.dataset.upload;
        const formData = new FormData();
        formData.append('file', file);

        renderLoading(previewRows, 4);
        previewCard.classList.remove('d-none');
        scrollToElement(previewCard);

        try {
            // 檔案上傳同樣走 api.js（它認得 FormData，會讓瀏覽器自己帶 multipart boundary）：
            // CSRF 標頭、信封解析、401 導頁、掛載前綴都在那裡一次處理好
            // silent：下面的 catch 自己在上傳欄位下方顯示 statusNote，不加會再跳一次 toast
            currentPlan = await api.post(`/api/imports/${kind}/preview`, formData, { silent: true });
            currentKind = kind;
            renderPreview();
        } catch (error) {
            previewCard.classList.add('d-none');
            showStatus('error', error.message);
        } finally {
            input.value = '';   // 清空以便重新選同一個檔案
        }
    });
}

function renderPreview() {
    previewFile.textContent = `${KIND_NAMES[currentKind] ?? currentKind}／${currentPlan.fileName}`;

    renderSummary();
    renderWarnings();
    renderRows();

    applyButton.disabled = !currentPlan.canApply;
    applyButton.textContent = currentPlan.canApply ? '套用' : '有錯誤，無法套用';
}

function renderSummary() {
    const items = [
        { label: '新增', value: currentPlan.addCount, variant: 'success' },
        { label: '更新', value: currentPlan.updateCount, variant: 'primary' },
        { label: '不變', value: currentPlan.unchangedCount, variant: 'secondary' },
        { label: '錯誤', value: currentPlan.errorCount, variant: 'danger' }
    ];

    const wrap = document.createElement('div');
    wrap.className = 'd-flex flex-wrap gap-3';

    for (const item of items) {
        if (item.value === 0 && item.label === '錯誤') continue;

        const box = document.createElement('div');
        box.className = 'text-center px-3';

        const value = document.createElement('div');
        // 只有錯誤筆數是需要注意的結果（lf-text-alert）；新增／更新／不變是一般數字，不上色
        value.className = item.label === '錯誤' ? 'lf-stat__value lf-text-alert' : 'lf-stat__value';
        value.textContent = String(item.value);

        const label = document.createElement('div');
        label.className = 'lf-stat__label';
        label.textContent = item.label;

        box.append(value, label);
        wrap.appendChild(box);
    }

    previewSummary.replaceChildren(wrap);

    const newUsersNoteEl = newUsersNote(currentPlan.newUsers);
    if (newUsersNoteEl) previewSummary.appendChild(newUsersNoteEl);
}

/**
 * 將自動建立的帳號：用警告色醒目標示（不是一般資訊）——帳號拼錯時套用後會多出一個沒人用的帳號，
 * 要在套用前看到。沒有要建立的帳號回 null，預覽不多任何東西。
 */
function newUsersNote(newUsers) {
    if (!newUsers || newUsers.length === 0) return null;
    const note = statusNote('warning',
        `套用時將自動建立 ${newUsers.length} 個使用者帳號：${newUsers.join('、')}。` +
        '這些帳號目前不存在，建立後為啟用狀態、不屬於任何群組；請確認帳號沒有拼錯。');
    note.classList.add('mt-3');
    return note;
}

function renderWarnings() {
    previewWarnings.replaceChildren();
    if (!currentPlan.warnings || currentPlan.warnings.length === 0) return;

    const box = document.createElement('div');
    box.appendChild(statusNote('warning', '請確認以下事項'));

    const list = document.createElement('ul');
    list.className = 'mb-0 mt-2 ps-3';
    for (const warning of currentPlan.warnings) {
        const item = document.createElement('li');
        item.textContent = warning;
        list.appendChild(item);
    }
    box.appendChild(list);

    previewWarnings.appendChild(box);
}

function renderRows() {
    renderTable(previewRows, {
        columns: [
            { title: '行號', render: r => (r.lineNumber > 0 ? String(r.lineNumber) : '—') },
            { title: '動作', render: r => actionBadge(r.action) },
            { title: '對象', render: r => r.key },
            { title: '說明', render: r => r.error ?? r.description }
        ],
        rows: currentPlan.rows,
        empty: { title: '檔案中沒有資料列', hint: '請確認檔案是否只有標題列。' }
    });
}

function actionBadge(action) {
    const meta = ACTION_META[action] ?? { text: action, variant: 'secondary' };
    const span = document.createElement('span');
    span.className = `lf-badge lf-badge--${meta.variant}`;
    span.textContent = meta.text;
    return span;
}

// ── 套用 ──────────────────────────────────────────────────────────────────────

applyButton.addEventListener('click', async () => {
    const confirmed = await confirmAction({
        title: `套用${KIND_NAMES[currentKind] ?? currentKind}匯入`,
        message: `將新增 ${currentPlan.addCount} 筆、更新 ${currentPlan.updateCount} 筆資料。` +
            (currentKind === 'Owners' ? '檔案中出現的主機，既有負責人會被整組取代。' : ''),
        confirmText: '套用',
        confirmVariant: 'primary'
    });
    if (!confirmed) return;

    const restore = withBusy(applyButton, '套用中');
    try {
        const result = await api.post(`/api/imports/${currentKind}/apply`, { token: currentPlan.token });

        showStatus('success', `匯入完成：新增 ${result.added}、更新 ${result.updated}`);

        previewCard.classList.add('d-none');
        currentPlan = null;
        await guardLoad(document.getElementById('import-logs'), loadLogs);
    } catch {
        // 錯誤已由 api.js 顯示
    } finally {
        restore();
    }
});

document.getElementById('preview-cancel').addEventListener('click', () => {
    previewCard.classList.add('d-none');
    currentPlan = null;
});

// ── 匯入紀錄（含 CSV 與 NetIQ 掃描匯入的全部歷史） ────────────────────────────

async function loadLogs() {
    const container = document.getElementById('import-logs');
    renderLoading(container, 3);

    const logs = await api.get('/api/imports/logs');

    renderTable(container, {
        columns: [
            { title: '時間', render: l => formatDateTime(l.createdAt) },
            { title: '類型', render: l => KIND_NAMES[l.kind] ?? l.kind },
            { title: '檔案／來源', render: l => l.fileName },
            { title: '操作者', render: l => formatUserName(l.displayName, l.account) },
            {
                title: '結果',
                render: l => `新增 ${l.addedCount}、更新 ${l.updatedCount}` +
                             (l.removedCount > 0 ? `、移除 ${l.removedCount}` : '') +
                             (l.revivedCount > 0 ? `、復活 ${l.revivedCount}` : '') +
                             (l.createdGroups?.length ? `（新建群組：${l.createdGroups.join('、')}）` : '')
            }
        ],
        rows: logs,
        empty: { title: '尚無匯入紀錄', hint: '上傳並套用負責人 CSV，或於「NetIQ 維護 > 匯入」掃描匯入後，這裡會留下每次匯入的結果。' }
    });
}

guardLoad(document.getElementById('import-logs'), loadLogs);
