/**
 * 問題負責與靜音維護（回饋十八輪批次F 建立「問題負責人」、回饋十九輪批次F 擴充機房結論）。
 *
 * 以 (Source, EventId) 為鍵指派跨主機負責人——與主機負責人（hosts.js 的 #host-owners）
 * 是相同概念、相同管理模式，唯一差別是鍵從「主機」換成「問題」。優先於主機負責人：
 * 自動帶入處理人、郵件通知路由都會先看這裡的規則。
 *
 * 機房結論（§2 決策一）與負責人是兩支獨立的 API（PUT .../conclusion、DELETE .../conclusion），
 * 不合併進負責人的 Upsert——後端 IssueOwnerAdminService.SetConclusion 有自己的驗證規則
 * （結案四態、原因必填），混進同一次送出會讓「只改負責人」的常見情境也要通過結論驗證。
 */

import { api } from '../core/api.js';
import { renderTable, renderEmpty, renderLoading, toast, withBusy, confirmAction, checkboxList, button, guardLoad, renderPageHeader, confirmAndClearMute, bindTabs } from '../core/ui.js';
import { roleText, statusNote } from '../core/elements.js';
import { clearModalGuard, holdOpening, reportSaveFailure } from '../core/modal-guard.js';
import { formatDateTime, formatUserName } from '../core/format.js';
import { openIssueMuteModal } from './issue-mute-modal.js';
import { guardHideSummary } from './issue-hide-summary.js';
import { reveal, swap } from '../core/motion.js';

const listContainer = document.getElementById('issue-owner-list');
const hideSummaryContainer = document.getElementById('issue-hide-summary');
const form = document.getElementById('issue-owner-form');
const modal = new bootstrap.Modal(document.getElementById('issue-owner-modal'));
const picker = document.getElementById('issue-owner-picker');
const manualToggle = document.getElementById('issue-owner-manual-toggle');
const manualField = document.getElementById('issue-owner-manual-field');
const pickerField = document.getElementById('issue-owner-picker-field');
const selectedSummary = document.getElementById('issue-owner-selected-summary');
const existingNotice = document.getElementById('issue-owner-existing');
const noteInput = document.getElementById('issue-owner-note');
const conclusionStatus = document.getElementById('issue-owner-conclusion-status');
const conclusionFields = document.getElementById('issue-owner-conclusion-fields');
const conclusionNote = document.getElementById('issue-owner-conclusion-note');
const conclusionAutoApply = document.getElementById('issue-owner-conclusion-auto-apply');
const conclusionCurrent = document.getElementById('issue-owner-conclusion-current');
const conclusionClearButton = document.getElementById('issue-owner-conclusion-clear');

let rules = [];
let recentIssues = [];
let users = [];
let editingRule = null;   // null＝新增；否則正在編輯的既有規則（鍵不可改，只能改負責人／備註）

// 頁首：用途副標＋說明＋頁面主要動作「新增規則」。必須排在檔案下方 getElementById('issue-owner-new')
// 綁定之前（模組由上而下執行），否則按鈕還不存在、綁定會失效。
const newRuleButton = button('新增規則', { variant: 'primary', icon: 'plus-lg' });
newRuleButton.id = 'issue-owner-new';
newRuleButton.disabled = true;   // 問題與負責人的選項載好才能開表單
renderPageHeader(document.getElementById('page-header'), {
    subtitle: '以問題為單位，跨主機生效。',
    help: {
        content: '以「問題（來源＋Event ID）」為單位記錄負責人與機房結論，跨主機生效。負責人是長期負責人：該問題之後每天出現時會自動建立交辦並指派給第一位負責人（進「我的交辦」）；郵件通知路由也優先問題負責人，並自動取得曾出現其負責問題之主機的檢視權。機房結論勾選「自動套用」後，之後新出現的主機日會沿用同一個結論，不必每次重新標記。'
    },
    actions: [newRuleButton]
});

async function load() {
    renderLoading(listContainer, 4, { refresh: true });

    const [ruleList, recent, userList] = await Promise.all([
        api.get('/api/admin/issue-owners'),
        api.get('/api/admin/issue-owners/recent-issues'),
        api.get('/api/admin/users')
    ]);
    rules = ruleList;
    recentIssues = recent;
    users = userList;

    newRuleButton.disabled = false;
    renderList();
}

/** 不顯示設定總覽：打開它的分頁時才載入（每次打開都重抓，反映另一分頁的變更）；失敗只影響總覽 */
function showHideSummary() {
    guardHideSummary(hideSummaryContainer, () => {
        // 在總覽裡解除：總覽與另一分頁的清單都要更新
        showHideSummary();
        guardLoad(listContainer, load);
    });
}

/** 問題顯示標籤的單一出口：後端已算好 displayLabel，前端不自行組名稱 */
function issueLabel(item) {
    return item?.displayLabel ?? '';
}

function renderList() {
    renderTable(listContainer, {
        columns: [
            {
                title: '問題',
                className: 'lf-minw-lg',
                render: r => {
                    const main = document.createElement('div');
                    // lf-break-anywhere：來源名可能是整串無空白字元，否則最小內容寬度把「問題」欄撐到上千 px、其餘欄被擠成窄條
                    main.className = 'lf-text-title lf-break-anywhere';
                    main.textContent = issueLabel(r);
                    return main;
                }
            },
            {
                title: '負責人',
                className: 'lf-minw-sm',
                render: r => r.ownerNames.length > 0 ? r.ownerNames.join('、') : '（無）'
            },
            {
                title: '近期出現（30 天）',
                className: 'text-end lf-minw-sm',
                render: r => r.recentHostCount == null
                    ? renderMuted('尚未出現')
                    : roleText('lf-text-data', `${r.recentHostCount} 台主機，最近 ${formatDateTime(r.recentLastSeen).slice(0, 10)}`)
            },
            { title: '備註', className: 'lf-minw-lg', render: r => clippedText(r.note) },
            {
                title: '機房結論',
                className: 'lf-minw-md',
                render: r => {
                    if (!r.conclusionStatus) return renderMuted('（無）');
                    const wrap = document.createElement('div');
                    const status = document.createElement('div');
                    status.textContent = r.conclusionStatusText + (r.autoApply ? '（自動套用中）' : '');
                    wrap.append(status, clippedText(r.conclusionNote));
                    // 代全體下結論的留痕（批次I 體檢補上，與「更新」欄同一慣例）：
                    // 這個結論會自動套用到未來的主機日，之後有人問「這是誰決定的」要答得出來
                    if (r.concludedAt) {
                        const by = document.createElement('div');
                        by.className = 'lf-text-meta';
                        by.textContent = `由 ${formatUserName(r.concludedByDisplayName, r.concludedByAccount)} 於 ${formatDateTime(r.concludedAt)} 設定`;
                        wrap.appendChild(by);
                    }
                    return wrap;
                }
            },
            {
                title: '靜音',
                className: 'text-nowrap',
                render: r => muteCell(r)
            },
            {
                title: '更新',
                className: 'text-nowrap',
                render: r => r.updatedAt
                    ? renderMuted(`${formatDateTime(r.updatedAt)}${r.updatedByAccount ? `（${formatUserName(r.updatedByDisplayName, r.updatedByAccount)}）` : ''}`)
                    : ''
            },
            {
                title: '',
                className: 'text-end',
                render: r => {
                    const wrap = document.createElement('div');
                    wrap.className = 'd-flex gap-1 justify-content-end';
                    wrap.append(
                        button('編輯', { icon: 'pencil', opens: 'dialog', onClick: () => openModal(r) }),
                        button('刪除', { icon: 'trash', variant: 'outline-danger', opens: 'dialog', onClick: () => removeRule(r) })
                    );
                    return wrap;
                }
            }
        ],
        rows: rules,
        empty: {
            title: '尚未指派任何問題負責人',
            hint: '按「新增規則」開始指派——問題負責人是長期負責人，該問題之後每天出現時會自動建案指派給他，郵件通知也優先看這裡。'
        },
        stickyLastColumn: true,
        onRowExpand: (rule, cell) => {
            const actions = document.createElement('div');
            // 清單裡只放開頭的備註與結論原因，全文在這裡寬寬地顯示
            for (const [label, value] of [['備註', rule.note], ['結論原因', rule.conclusionNote]]) {
                if (!isClipped(value)) continue;
                // 展開列內容的限寬要作用在區塊元素上，行內元素會一路排出可視範圍
                const full = document.createElement('div');
                full.className = 'lf-text-meta mb-2 lf-break-anywhere';
                full.textContent = `${label}：${value}`;
                cell.appendChild(full);
            }
            cell.appendChild(actions);
            cell.appendChild(renderMuteHistoryDetail(rule));
            return loadMuteActions(rule, actions);
        }
    });
}

const CLIP_LENGTH = 60;
const isClipped = value => [...(value || '')].length > CLIP_LENGTH;

/** 窄欄只放開頭，「全文」打開那一列的展開列；紙上沒有按鈕可按，列印時這一格直接印全文 */
function clippedText(value) {
    const box = document.createElement('div');
    if (!isClipped(value)) {
        box.appendChild(roleText('lf-text-meta', value || ''));
        return box;
    }
    const open = button('全文', {
        onClick: () => {
            const row = box.closest('tr');
            if (row.getAttribute('aria-expanded') !== 'true') row.click();
        }
    });
    open.classList.add('lf-no-print');
    box.append(
        roleText('lf-text-meta d-print-none', `${[...value].slice(0, CLIP_LENGTH).join('')}…`),
        roleText('lf-text-meta d-none d-print-block', value),
        open);
    return box;
}

async function loadMuteActions(rule, container) {
    renderLoading(container);
    try {
        const rows = await api.get(`/api/admin/issue-owners/${encodeURIComponent(rule.sourceName)}/${rule.eventId}/mute-history`, { silent: true });
        const heading = document.createElement('p');
        heading.className = 'lf-text-label mb-2';
        heading.textContent = '最近 10 筆靜音操作（保留期間內）';
        const table = document.createElement('div');
        container.replaceChildren(heading, table);
        renderTable(table, {
            rows,
            columns: [
                { title: '時間', render: row => roleText('lf-text-data', formatDateTime(row.at)) },
                { title: '操作者', render: row => row.byAccount || '—' },
                { title: '動作', render: row => row.action },
                { title: '說明', render: row => row.summary }
            ],
            empty: { title: '沒有靜音稽核紀錄', hint: '下方仍可查看留存的靜音區間。' }
        });
    } catch {
        const message = document.createElement('span');
        message.textContent = '載入靜音操作失敗。';
        const retry = button('重試', { onClick: () => loadMuteActions(rule, container) });
        container.replaceChildren(message, retry);
    }
}

function renderMuteHistoryDetail(rule) {
    const wrap = document.createElement('div');
    wrap.className = 'mt-3';

    const header = document.createElement('div');
    header.className = 'lf-text-label mb-2';
    header.textContent = '留存的靜音區間';
    wrap.appendChild(header);

    const tableContainer = document.createElement('div');
    wrap.appendChild(tableContainer);

    const history = rule.muteHistory ?? [];
    if (history.length === 0) {
        renderEmpty(tableContainer, { title: '沒有靜音紀錄', hint: '此問題過去未曾設定過靜音區間。', icon: 'bell-slash' });
        return wrap;
    }

    renderTable(tableContainer, {
        columns: [
            {
                title: '時間',
                className: 'text-nowrap',
                render: m => roleText('lf-text-data', m.at ? formatDateTime(m.at) : (m.from ? formatDateTime(m.from).slice(0, 10) : '—'))
            },
            {
                title: '操作者',
                className: 'text-nowrap',
                render: m => m.byAccount || '—'
            },
            {
                title: '開始日',
                className: 'text-nowrap',
                render: m => roleText('lf-text-data', m.from ? formatDateTime(m.from).slice(0, 10) : '—')
            },
            {
                title: '到期日',
                className: 'text-nowrap',
                render: m => roleText('lf-text-data', m.to ? formatDateTime(m.to).slice(0, 10) : '—')
            },
            {
                title: '理由',
                render: m => m.reason || '—'
            }
        ],
        rows: history,
        empty: { title: '沒有靜音紀錄', hint: '此問題過去未曾設定過靜音區間。' }
    });

    return wrap;
}

function renderMuted(text) {
    const span = document.createElement('span');
    span.className = 'lf-text-meta';
    span.textContent = text;
    return span;
}

/**
 * 靜音欄：沒有進行中的靜音就只有一顆「靜音」，靜音中則顯示迄日徽章與「延長」「解除」。
 * modal 是共用元件（問題查詢的依問題視角走同一顆），這裡把 currentMute 照實傳進去，
 * 讓它切成「延長」的版面並顯示目前區間。這一頁本來就要 Maintain 才進得來，不再判斷能力。
 */
function muteCell(rule) {
    const wrap = document.createElement('div');
    wrap.className = 'd-flex align-items-center gap-1';

    const mute = rule.currentMute;
    if (!mute) {
        wrap.append(renderMuted('—'), button('靜音', { icon: 'bell-slash', opens: 'dialog', onClick: () => openMute(rule) }));
        return wrap;
    }

    const badge = document.createElement('span');
    badge.className = 'lf-badge lf-badge--secondary';
    badge.textContent = `靜音至 ${formatDateTime(mute.to).slice(0, 10)}`;
    badge.title = `原因：${mute.reason ?? ''}｜設定者：${mute.byAccount ?? ''}`;
    wrap.append(
        badge,
        button('延長', { opens: 'dialog', onClick: () => openMute(rule) }),
        button('解除', { variant: 'outline-danger', opens: 'dialog', onClick: () => removeMute(rule) })
    );
    return wrap;
}

function openMute(rule) {
    openIssueMuteModal({
        source: rule.sourceName,
        eventId: rule.eventId,
        issueLabel: issueLabel(rule),
        currentMute: rule.currentMute ?? null,
        onApplied: () => guardLoad(listContainer, load)
    });
}

async function removeMute(rule) {
    if (!await confirmAndClearMute(rule)) return;
    await guardLoad(listContainer, load);
}

// ── 新增／編輯 modal ─────────────────────────────────────────────────────

document.getElementById('issue-owner-new').addEventListener('click', () => openModal(null));

// 每次換內容都是新的物件：儲存中關掉、改開別的時，前一次存完不能去動後來的視窗（兩次都是「新增」時 editingRule 分不出來）
let opened = {};

function openModal(rule) {
    fillForm(rule);
    modal.show();
}

/** 把視窗內容換成「新增」（rule 為 null）或某一筆的編輯內容；不開關視窗 */
function fillForm(rule) {
    opened = {};
    editingRule = rule;
    document.getElementById('issue-owner-modal-title').textContent = rule ? '編輯問題設定' : '新增問題設定';

    renderPicker(rule);
    setManualMode(!!rule && !recentIssues.some(o => matchesIssue(o, rule)));
    if (rule) {
        document.getElementById('issue-owner-source').value = rule.sourceName;
        document.getElementById('issue-owner-event-id').value = String(rule.eventId);
        document.getElementById('issue-owner-source').disabled = true;
        document.getElementById('issue-owner-event-id').disabled = true;
        picker.disabled = true;
    } else {
        document.getElementById('issue-owner-source').value = '';
        document.getElementById('issue-owner-event-id').value = '';
        document.getElementById('issue-owner-source').disabled = false;
        document.getElementById('issue-owner-event-id').disabled = false;
        picker.disabled = false;
    }
    // 編輯時鍵（Source/EventId）不可改——要換問題請刪除後重新指派，避免「編輯」跟「搬移規則」混淆
    manualToggle.classList.toggle('d-none', !!rule);

    noteInput.value = rule?.note ?? '';

    // 已停用的人只在「這一筆原本就掛著他」時列出：不列出來，儲存時就等於替使用者拿掉
    const owned = new Set(rule?.ownerUserIds ?? []);
    checkboxList(document.getElementById('issue-owner-users'), users.filter(u => u.active || owned.has(u.userId)).map(u => ({
        id: u.userId,
        label: formatUserName(u.displayName, u.account) + (u.active ? '' : '（已停用）'),
        checked: owned.has(u.userId)
    })), '尚無使用者，請先於「使用者」頁建立。', { filterable: true });

    renderSelectedSummary();
    renderConclusionSection(rule);
}

/**
 * 機房結論區塊（回饋十九輪批次F）：新增規則時還沒有問題設定可填入結論——負責人跟結論
 * 是兩支獨立 API，沒存過負責人就沒有 (Source,EventId) 這個鍵讓結論掛上去，所以新增模式下
 * 整段隱藏，存好負責人、重新打開編輯才看得到。下拉維持空白＝這次儲存不動結論欄
 * （既有結論原封不動），選了狀態才會在送出時另外呼叫 SetConclusion。
 */
function renderConclusionSection(rule) {
    document.getElementById('issue-owner-conclusion-section').classList.toggle('d-none', !rule);

    conclusionStatus.value = '';
    conclusionNote.value = '';
    conclusionAutoApply.checked = false;
    syncConclusionFieldsVisibility();

    if (rule?.conclusionStatus) {
        conclusionCurrent.textContent = `目前結論：${rule.conclusionStatusText}${rule.autoApply ? '（自動套用中）' : ''} — ${rule.conclusionNote ?? ''}`;
        conclusionClearButton.classList.remove('d-none');
    } else {
        conclusionCurrent.textContent = rule ? '目前沒有機房結論。' : '';
        conclusionClearButton.classList.add('d-none');
    }
}

function syncConclusionFieldsVisibility() {
    swap(document.getElementById('issue-owner-conclusion-box'), () => reveal(conclusionFields, conclusionStatus.value));
}

conclusionStatus.addEventListener('change', syncConclusionFieldsVisibility);

conclusionClearButton.addEventListener('click', async () => {
    if (!editingRule) return;
    const targetLabel = issueLabel(editingRule);
    const confirmed = await confirmAction({
        title: '解除機房結論',
        message: `確定要解除「${targetLabel}」的機房結論嗎？已經套用到既有主機日的結果不會回滾。`,
        confirmText: '解除',
        confirmVariant: 'danger'
    });
    if (!confirmed) return;

    const sameOpening = holdOpening(document.getElementById('issue-owner-modal'));
    try {
        await api.delete(`/api/admin/issue-owners/${encodeURIComponent(editingRule.sourceName)}/${editingRule.eventId}/conclusion`, { silent: true });
        toast(`已解除機房結論 ${targetLabel}`, 'success');
        await guardLoad(listContainer, load);
        if (sameOpening()) modal.hide();
    } catch (error) {
        reportSaveFailure(error, sameOpening, `解除「${targetLabel}」的機房結論`, { form: false });
    } finally {
        sameOpening.done();
    }
});

/** 表單目前指的是哪個問題：編輯時鍵已鎖定，新增時 picker／手動輸入互斥；還沒選好時 valid 為 false */
function selectedIssue() {
    let sourceName, eventId;
    if (editingRule) {
        sourceName = editingRule.sourceName;
        eventId = editingRule.eventId;
    } else if (!manualField.classList.contains('d-none')) {
        sourceName = document.getElementById('issue-owner-source').value.trim();
        const raw = document.getElementById('issue-owner-event-id').value.trim();
        eventId = raw === '' ? NaN : Number(raw);
    } else {
        const [source, id] = (picker.value || '').split('|');
        sourceName = source;
        eventId = id !== undefined && id !== '' ? Number(id) : NaN;
    }
    return { sourceName, eventId, valid: !!sourceName && Number.isInteger(eventId) && eventId >= 0 };
}

/** 使用者存檔前應該看得到「我現在到底要指派哪個問題」；手動輸入了系統沒看過的問題時，兩個欄位就在上方，不再覆述 */
function renderSelectedSummary() {
    const { sourceName, eventId, valid } = selectedIssue();
    const known = valid
        ? editingRule ?? [...rules, ...recentIssues].find(o => matchesIssue(o, { sourceName, eventId }))
        : null;
    selectedSummary.textContent = known ? `已選擇：${issueLabel(known)}` : '';
    renderExistingNotice();
}

const checkedOwnerIds = () =>
    Array.from(document.querySelectorAll('#issue-owner-users input:checked')).map(i => Number(i.value));

/**
 * 新增時指到已經有設定的問題：不給儲存（會蓋掉原本的內容），改請使用者開啟那一筆。
 * 重畫會換掉按鈕：焦點原本在這一列時要接到新的按鈕，掉到頁面上 Esc 就沒有反應
 */
function renderExistingNotice() {
    const focused = existingNotice.contains(document.activeElement);
    const { sourceName, eventId, valid } = selectedIssue();
    const rule = !editingRule && valid ? rules.find(r => matchesIssue({ sourceName, eventId }, r)) : undefined;
    const saveButton = document.getElementById('issue-owner-save');
    saveButton.disabled = !!rule || saveButton.dataset.lfBusy === '1';   // 儲存中改欄位，不能把送出中的按鈕放開
    existingNotice.classList.toggle('d-none', !rule);
    if (!rule) {
        existingNotice.replaceChildren();
        return;
    }

    const open = () => {
        fillForm(rule);
        clearModalGuard(document.getElementById('issue-owner-modal'));   // 內容換成既有設定：此刻沒有未儲存的輸入
        noteInput.focus();
    };
    const openButton = button('開啟現有設定', {
        onClick: () => {
            if (!noteInput.value.trim() && checkedOwnerIds().length === 0) {
                open();
                return;
            }
            // 就地確認，不在視窗上再疊一個視窗
            const cancel = button('取消', { className: 'ms-2', onClick: renderExistingNotice });
            existingNotice.replaceChildren(
                statusNote('warning', '剛輸入的內容不會保留。'),
                button('仍要開啟', { onClick: open }),
                cancel);
            cancel.focus();
        }
    });
    existingNotice.replaceChildren(statusNote('info', '這個問題已有設定。'), openButton);
    if (focused) openButton.focus();
}

picker.addEventListener('change', renderSelectedSummary);
document.getElementById('issue-owner-source').addEventListener('input', renderSelectedSummary);
document.getElementById('issue-owner-event-id').addEventListener('input', renderSelectedSummary);

function matchesIssue(option, rule) {
    return option.eventId === rule.eventId && option.sourceName.toUpperCase() === rule.sourceName.toUpperCase();
}

function renderPicker(rule) {
    picker.replaceChildren();
    const placeholder = document.createElement('option');
    placeholder.value = '';
    placeholder.textContent = recentIssues.length > 0 ? '請選擇問題…' : '近 30 天沒有可選的問題，請改為手動輸入';
    picker.appendChild(placeholder);

    for (const option of recentIssues) {
        const el = document.createElement('option');
        el.value = `${option.sourceName}|${option.eventId}`;
        const label = issueLabel(option);
        el.textContent = `${label} — ${option.hostCount} 台主機` +
            (option.hasOwner && !(rule && matchesIssue(option, rule)) ? '（已有設定）' : '');
        if (rule && matchesIssue(option, rule)) el.selected = true;
        picker.appendChild(el);
    }
}

manualToggle.addEventListener('click', () => setManualMode(true));

function setManualMode(manual) {
    swap(document.getElementById('issue-owner-issue-fields'), () => {
        reveal(pickerField, !manual);
        reveal(manualField, manual);
    });
    if (manual) {
        document.getElementById('issue-owner-source').focus();
    }
    renderSelectedSummary();
}

form.addEventListener('submit', async event => {
    event.preventDefault();

    const { sourceName, eventId, valid } = selectedIssue();
    if (!valid) {
        toast('請選擇或輸入要指派的問題', 'warning');
        return;
    }

    // 機房結論下拉留白＝這次儲存不動結論欄（既有結論原封不動）；選了狀態才驗證原因必填
    // ——只有編輯模式看得到這個區塊（新增規則時還沒有鍵可以掛結論，見 renderConclusionSection）。
    // 送出前就取好：第一支存完時，視窗可能已經關掉、改開別的問題
    const conclusion = editingRule && conclusionStatus.value
        ? { status: conclusionStatus.value, note: conclusionNote.value.trim(), autoApply: conclusionAutoApply.checked }
        : null;
    if (conclusion && !conclusion.note) {
        toast('請填寫機房結論的原因', 'warning');
        return;
    }

    const ownerUserIds = checkedOwnerIds();

    const saveButton = document.getElementById('issue-owner-save');
    const ownerModal = document.getElementById('issue-owner-modal');
    const restore = withBusy(saveButton, '儲存中', ownerModal);
    const sameOpening = holdOpening(ownerModal);
    // 通知用後端給的 displayLabel；手動輸入、還沒出現過的問題才沒有
    const label = issueLabel(editingRule ?? [...rules, ...recentIssues].find(o => matchesIssue(o, { sourceName, eventId }))) || '這個問題';
    const isNew = !editingRule;
    let saved = false;
    try {
        const stored = await api.put('/api/admin/issue-owners', {
            sourceName,
            eventId,
            ownerUserIds,
            note: noteInput.value.trim() || null,
            isNew
        }, { silent: true });
        if (conclusion) await api.put(`/api/admin/issue-owners/${encodeURIComponent(sourceName)}/${eventId}/conclusion`, conclusion, { silent: true });
        saved = true;
        toast(`已儲存問題設定 ${issueLabel(stored) || label}`, 'success');
        if (sameOpening()) modal.hide();
        await guardLoad(listContainer, load);
    } catch (error) {
        reportSaveFailure(error, sameOpening, label);
        // 多半是別人剛建立了這一筆：清單要有它，表單才給得出「開啟現有設定」
        if (isNew && error?.status === 400) await guardLoad(listContainer, load);
    } finally {
        sameOpening.done();
        restore();
    }
    // restore 會把儲存鈕重新啟用：視窗還留著（沒存成功，或已改開別的）時，要重新判斷目前選的問題能不能存
    if (!saved || !sameOpening()) renderExistingNotice();
});

async function removeRule(rule) {
    const targetLabel = issueLabel(rule);
    const confirmed = await confirmAction({
        title: '刪除問題設定',
        message: `確定要刪除「${targetLabel}」的問題設定嗎？刪除後這個問題會落回主機負責人（若有設定）` +
            (rule.conclusionStatus ? '，機房結論也會一併移除。' : '。'),
        confirmText: '刪除',
        confirmVariant: 'danger'
    });
    if (!confirmed) return;

    try {
        await api.delete(`/api/admin/issue-owners/${encodeURIComponent(rule.sourceName)}/${rule.eventId}`);
        toast('已刪除', 'success');
        await guardLoad(listContainer, load);
    } catch {
        // 錯誤已由 api.js 顯示
    }
}

bindTabs(document.getElementById('issue-owner-tabs'), {
    hash: true,
    onChange: name => { if (name === 'hidden') showHideSummary(); }
});
guardLoad(listContainer, load);
