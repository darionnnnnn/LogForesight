/**
 * 風險日詳情的處理面板（docs/WEB-SPEC.md §9.3；2026-07-27 批次套用改版）。
 *
 * 核心情境一：主機 A 的負責人是 OOO，但主管認為問題緊急、先交給 XXX 處理——
 * 此時**負責人不變**（唯讀顯示），變的是這個風險日的處理人（只有 admin 能改）。
 *
 * 核心情境二（本次改版）：使用者在左側問題列表勾選多個問題後，不再逐列跳出面板填寫，
 * 而是在這裡的「處理狀態」區塊填一次，套用到所有勾選的問題；沒有勾選任何問題時，
 * 這個區塊改回原本的日層級狀態編輯（相容既有行為，例如沒有具體問題可標的整天說明）。
 */

import { api } from '../core/api.js';
import { appUrl } from '../core/paths.js';
import { renderLoading, renderEmpty, renderChips, toast, withBusy, showDetailModal, button, helpIcon, searchableUserSelect, candidatesToUserOptions, confirmAction } from '../core/ui.js';
import { formatDateTime, formatUserName, dateAfterDays } from '../core/format.js';
import { attachNoteEditor } from '../core/note-editor.js';
import { statusMeta, statusesWhere, statusVariant, isNoFixClosure, ESCALATED_NOTE_HINT, NO_CONDITION_FIELDS_TEXT } from '../core/handling-statuses.js';
import { noFixConsequenceText } from './issue-status-reply.js';
import { statusNote } from '../core/elements.js';
import { setFieldError, clearFieldError } from '../core/field-errors.js';
import { closedOrderNotice, CLOSED_ORDER_NOTICE_DELAY } from '../core/closed-order-notice.js';
import { reveal } from '../core/motion.js';

/** 操作者顯示：帳號空＝系統動作（docs/archive/FEEDBACK-8-PLAN.md #6） */
function operatorLabel(actorDisplayName, actorAccount) {
    return actorAccount ? formatUserName(actorDisplayName, actorAccount) : '（系統）';
}

// 狀態直選（取代下拉）：日層級與問題層級批次套用共用同一組值域，名稱與顏色只在
// core/handling-statuses.js 定義。「觀察中」只在問題層級（批次模式）提供
// （docs/archive/FEEDBACK-8-PLAN.md #4）：日層級 HandlingStatuses 沒有這個值域，觀察的對象是
// 「這個問題」而不是「這一天」，硬加進日層級只會讓 Update API 回一個看不懂的驗證錯誤
// text＝完整名稱（title／aria-label／驗證訊息用），short＝chip 上顯示的短名稱
const toChip = s => ({ value: s.value, text: s.label, short: s.shortLabel ?? s.label });
const DAY_CHIPS = statusesWhere(s => s.value !== 'observing').map(toChip);
const BATCH_CHIPS = statusesWhere(() => true).map(toChip);
// 轉成共用 renderChips 的項目：chip 上顯示短標籤，title 與 aria-label 用完整名稱（短標籤單看會失去語意）
const toChipItem = chip => ({ value: chip.value, label: chip.short, title: chip.text, ariaLabel: chip.text });

/** 說明欄標籤與必填規則：由目錄衍生 */
function noteFieldOf(status) {
    const meta = statusMeta(status);
    return meta ? { label: meta.noteLabel, required: meta.noteRequired } : { label: '說明（選填）', required: false };
}

/** 目前面板的狀態：initHandlingPanel 之後才有值，refreshSelection 靠這份重繪 */
let state = null;

/**
 * @param {() => Set<string>} getSelection 目前勾選的問題鍵集合（record-detail 持有）
 * @param {(result?: {status: string, issueKeys: string[]}) => Promise} onBatchSaved 批次套用成功後回呼（重載頁面＋後續治本提議）
 * @param {{canMaintainRules?: boolean, dismissalReleases?: (keys: Set<string>) => boolean}} options 能力旗標：誤報時是否顯示規則維護提示；
 *        dismissalReleases＝勾選的問題「不再打擾」滿 30 天是否都會自動解除（由伺服器的布林決定）
 */
export async function initHandlingPanel(hostId, date, getSelection, onBatchSaved, options = {}) {
    const panel = document.getElementById('handling-panel');
    renderLoading(panel, 3);

    const handling = await api.get(`/api/records/${hostId}/${date}/handling`);

    // 指派下拉的人選**只在有 Assign 能力時**才載入：
    // 無條件呼叫人選端點會讓每個 user 每次開詳情頁都產生一筆
    // 403＋access_denied 稽核——「權限不足被拒」是稽核上最有價值的訊號，
    // 被正常瀏覽的噪音淹沒後，真正的權限試探就再也看不出來了。
    const users = handling.canAssign ? await loadAssignableUsers(hostId) : [];

    // 表單暫存只跟著同一個風險日：409 衝突重建、指派後重載都保留使用者剛填的內容；換主機或日期才清空
    const formDraft = state?.hostId === hostId && state?.date === date ? state.formDraft : null;
    state = { hostId, date, handling, users, getSelection, onBatchSaved, options, formDraft };
    render();
    const logCount = await loadLogs(hostId, date);
    // 通知頁面層組側軌摘要（處理狀態一行字、歷程筆數）：面板自行重載（日層級儲存、指派、409）也會走到這裡，
    // 所以不能只靠回傳值——內部重載的回傳值沒人接
    options.onRefreshed?.({ handling, logCount });
    return { handling, logCount };
}

/**
 * 勾選狀態改變時呼叫：只重繪「處理狀態」表單，不重新打 API（負責人／處理人／歷程不受影響）。
 * prunedCount：頁面因篩選變更而取消了幾個看不到的勾選；有值時表單上方說明一次，下一次勾選變動（不帶值）就清掉
 */
export function refreshSelection({ prunedCount = 0 } = {}) {
    if (!state) return;
    state.prunedNotice = prunedCount;
    render();
}

async function loadAssignableUsers(hostId) {
    try {
        // 日層級指派的人選：主機＝這個風險日的這一台；沒有單一問題脈絡，不帶 source／eventId
        const candidates = await api.post('/api/work-orders/candidates', { hostIds: [Number(hostId)] }, { silent: true });
        return candidatesToUserOptions(candidates);
    } catch {
        return [];
    }
}

/**
 * 由問題標記推導出的狀態文字（docs/archive/HISTORY.md #6）：與存的日層級快照
 * （handling.statusText）不同——後者指派後會卡在「處理中」不再更新，這裡才是
 * 「現在真正的狀態」，與清單頁看到的完全同源。derivedStatus 為 null（Update/Assign
 * 呼叫端未補算）時 fallback 用 statusText，不帶結案進度。
 */
/**
 * AI 整理的問題脈絡：只勾一個問題時帶它的名稱（取自左側問題列表那一列的標題），
 * 勾多個或沒勾時不帶名稱；本面板是單一主機的風險日，主機數固定 1
 */
function aiNoteContext(selection) {
    if (selection.size !== 1) return { hostCount: 1 };
    const [issueKey] = selection;
    const check = document.querySelector(`input[type="checkbox"][data-issue-key="${CSS.escape(issueKey)}"]`);
    const title = check && check.closest('tr') && check.closest('tr').querySelector('.lf-issue-cell__title');
    const issueLabel = title ? title.textContent.trim() : '';
    return issueLabel ? { issueLabel, hostCount: 1 } : { hostCount: 1 };
}

/** 面板內的一句提示（lf-hint 是全站既有的提示樣式） */
function hintText(text) {
    const el = document.createElement('div');
    el.className = 'lf-hint';
    el.textContent = text;
    return el;
}

export function derivedStatusLabel(handling) {
    const text = handling.derivedStatusText ?? handling.statusText;
    return handling.totalIssues > 0 ? `${text}（${handling.closedIssues}/${handling.totalIssues} 已結案）` : text;
}

/** 同上的短寫法（直式側軌用），寫法同問題查詢清單：「處理中 結案 5/11」，全部結案只寫狀態；完整寫法留給提示文字與展開後的卡片 */
export function derivedStatusShortLabel(handling) {
    const text = handling.derivedStatusText ?? handling.statusText;
    return handling.totalIssues > 0 && handling.closedIssues < handling.totalIssues
        ? `${text} 結案 ${handling.closedIssues}/${handling.totalIssues}` : text;
}

/**
 * 本日各問題的進行中案件依交辦單分組：每張單一筆（單號、處理人、涵蓋本日的問題數）。
 * 來源是詳情的問題列（案件處理人與所屬交辦單由伺服器填入）；沒有案件或舊案件未整併成單（沒有單號）的不列。
 * @param {Array<{caseHandlerName?: string|null, caseHandlerAccount?: string|null, workOrderId?: number|null}>} issues
 * @returns {Array<{workOrderId: number, handlerName: string, handlerAccount: string|null, issueCount: number}>} 依單號由小到大
 */
export function issueOrdersOf(issues) {
    const byOrder = new Map();
    for (const issue of issues ?? []) {
        if (!issue.workOrderId || !issue.caseHandlerName) continue;
        const found = byOrder.get(issue.workOrderId);
        if (found) found.issueCount += 1;
        else byOrder.set(issue.workOrderId, {
            workOrderId: issue.workOrderId, handlerName: issue.caseHandlerName, handlerAccount: issue.caseHandlerAccount ?? null, issueCount: 1
        });
    }
    return [...byOrder.values()].sort((a, b) => a.workOrderId - b.workOrderId);
}

/** 「處理人」列：列出本日相關的交辦單與各自的處理人（單號連到交辦單頁；能不能開由後端的逐單授權把關） */
function issueOrdersField(orders) {
    const wrap = document.createElement('div');
    wrap.className = 'lf-handling__row';

    const labelEl = document.createElement('div');
    labelEl.className = 'lf-handling__row-label lf-text-label';
    labelEl.textContent = '處理人';

    const valueEl = document.createElement('div');
    valueEl.className = 'lf-handling__row-value';
    for (const order of orders) {
        const line = document.createElement('div');
        const link = document.createElement('a');
        link.href = appUrl(`/work-orders/${order.workOrderId}`);
        link.textContent = `#${order.workOrderId}`;
        line.append(link, ' ', document.createTextNode(`${formatUserName(order.handlerName, order.handlerAccount)}（${order.issueCount} 個問題）`));
        valueEl.appendChild(line);
    }
    const hint = document.createElement('div');
    hint.className = 'form-text fw-normal';
    hint.textContent = '依問題交辦；各問題的處理人以交辦單為準';
    valueEl.appendChild(hint);
    wrap.append(labelEl, valueEl);
    return wrap;
}

/**
 * 人員區的「處理人」。日層級指派的行為不變（有 Assign 能力就是指派下拉，否則唯讀顯示）；
 * 本日有問題層級交辦時另列「處理人：各單與各自的處理人」，並且只有在沒有任何問題層級交辦、也沒有日層級處理人時才寫「未指派」。
 * @param {object} handling 處理狀態（handlerName／handlerAccount／canAssign）
 * @param {Array} orders issueOrdersOf 的結果
 * @param {(labelText: string) => HTMLElement} makeAssignField 建指派下拉列（有 Assign 能力時），參數是列標籤
 */
export function handlerRows(handling, orders, makeAssignField) {
    const rows = [];
    const hasOrders = orders.length > 0;
    if (hasOrders) rows.push(issueOrdersField(orders));

    if (handling.canAssign) {
        // 有問題層級交辦時，日層級下拉的標籤改成「日層級指派」，不與上面的「處理人」並列兩個同名欄
        rows.push(makeAssignField(hasOrders ? '日層級指派' : '處理人'));
    } else if (handling.handlerName) {
        rows.push(readonlyField(hasOrders ? '日層級指派' : '處理人', formatUserName(handling.handlerName, handling.handlerAccount), '僅系統管理員可指派或改派'));
    } else if (!hasOrders) {
        rows.push(readonlyField('處理人', '未指派', '僅系統管理員可指派或改派'));
    }
    return rows;
}

function render() {
    const panel = document.getElementById('handling-panel');
    const { handling, users, hostId, date, options } = state;
    panel.replaceChildren();
    panel.classList.add('lf-handling');   // 四區（狀態摘要／人員／表單／動作）的版面容器

    // 案件授與檢視（docs/archive/FEEDBACK-10-PLAN.md §7）：這個人被交辦的是「這台主機的某個問題」，
    // 不是這一天。日層級的一切（整天的推導狀態、主機負責人、處理人、日狀態表單）
    // 全部不顯示——那些是整天的結論，由有完整權限的人負責；他只保留「標記自己那些問題」
    // 的批次套用區（後端 DayHandlingCommandService 對日層級寫入另有一道拒絕）
    if (options?.caseGrantOnly) {
        const notice = document.createElement('div');
        notice.className = 'lf-hint lf-handling__section';
        notice.textContent = '您以交辦單處理人身分檢視：可標記指派給您的問題，這一天的整體處理狀態由主機的負責單位維護。';
        panel.appendChild(notice);

        // handlingForm 沒有勾選任何問題時會退回「編輯日層級狀態」，那條路對案件授與者
        // 是被後端拒絕的（見 DayHandlingCommandService.RequireNotCaseGrantOnly）——
        // 所以只在確實有勾選（批次套用模式）時才給表單，沒勾選時提示要先勾
        if (handling.canHandle) {
            panel.appendChild(state.getSelection().size > 0
                ? handlingForm()
                : hintText('請先勾選要標記的問題，再於此填寫處理狀態。'));
        }
        return;
    }

    // ── (1) 狀態摘要區 ──
    panel.appendChild(statusSummary(handling));

    // ── (2) 人員區 ──
    const people = document.createElement('div');
    people.className = 'lf-handling__section';

    // 負責人（唯讀）：主機的長期屬性，改派處理人不會動到它
    people.appendChild(readonlyField(
        '主機負責人',
        handling.ownerNames.length ? handling.ownerNames.join('、') : '未指定',
        '主機的長期屬性，於「主機」維護頁調整',
        true
    ));

    // 處理人：事件層級，只有 admin 能改；本日有問題層級的交辦單時改列各張單與各自的處理人（見 handlerRows）
    people.append(...handlerRows(handling, state.options?.getIssueOrders?.() ?? [], labelText => assignField(handling, users, hostId, date, labelText)));
    panel.appendChild(people);

    if (!handling.canHandle) {
        if (handling.note) {
            const noteSection = document.createElement('div');
            noteSection.className = 'lf-handling__section';
            noteSection.appendChild(readonlyField('處理說明', handling.note));
            panel.appendChild(noteSection);
        }
        return;
    }

    panel.appendChild(handlingForm());
}

/**
 * 狀態摘要區：一列放「目前狀態」值（逾期時加文字標示，不只靠顏色）與右側「最後更新」，
 * 下方一行常駐說明（目前狀態是推導值，與下方表單要儲存的日層級狀態是兩件事，看漏代價較高，維持常駐）。
 * 案件連動提示（docs/archive/FEEDBACK-4-PLAN.md §2）也放在這區：本日有幾個問題屬進行中案件，
 * 讓使用者知道為什麼那幾列的狀態會「自己動」。
 */
function statusSummary(handling) {
    const section = document.createElement('div');
    section.className = 'lf-handling__section lf-handling__summary';

    const row = document.createElement('div');
    row.className = 'lf-handling__summary-row';

    const current = document.createElement('div');
    current.className = 'lf-handling__current';
    const label = document.createElement('span');
    label.className = 'lf-text-label';
    label.textContent = '目前狀態';
    const value = document.createElement('strong');
    value.textContent = derivedStatusLabel(handling);
    current.append(label, value);
    if (handling.isOverdue) {
        const overdue = document.createElement('span');
        overdue.className = 'lf-text-alert';
        overdue.textContent = '・逾期';
        current.appendChild(overdue);
    }
    row.appendChild(current);

    if (handling.updatedAt) {
        const updated = document.createElement('span');
        updated.className = 'lf-text-meta lf-handling__updated';
        updated.textContent = `最後更新 ${formatDateTime(handling.updatedAt)}`;
        row.appendChild(updated);
    }
    section.appendChild(row);

    if (handling.canHandle) {
        const hint = document.createElement('div');
        hint.className = 'form-text';
        hint.textContent = '沒有勾選問題時，儲存會改整天的狀態';
        section.appendChild(hint);
    }

    if (handling.openCaseCount > 0) {
        const caseHint = document.createElement('div');
        caseHint.className = 'lf-hint mt-2';
        caseHint.textContent = `本日 ${handling.openCaseCount} 項問題屬進行中交辦單，狀態會跟著交辦單涵蓋的其他日子連動。`;
        section.appendChild(caseHint);
    }
    return section;
}

/**
 * 人員區的一列（標籤＋值）：容器夠寬時標籤在左，窄時自動換成標籤在上（純 CSS 換行，不量寬）。
 * hintAsIcon（docs/archive/FEEDBACK-5-PLAN.md §6）：預設 false 沿用常駐 form-text——
 * 只有「主機負責人」的說明屬純描述性質（看過一次就記得），改收進 icon；
 * 處理人唯讀原因填錯/看漏代價較高，維持常駐。
 */
function readonlyField(label, value, hint, hintAsIcon = false) {
    const wrap = document.createElement('div');
    wrap.className = 'lf-handling__row';

    const labelEl = document.createElement('div');
    labelEl.className = 'lf-handling__row-label lf-text-label';
    labelEl.textContent = label;
    if (hint && hintAsIcon) {
        labelEl.classList.add('d-inline-flex', 'align-items-center', 'gap-1');
        labelEl.appendChild(helpIcon(hint));
    }

    const valueEl = document.createElement('div');
    valueEl.className = 'lf-handling__row-value fw-semibold';
    valueEl.textContent = value;
    wrap.append(labelEl, valueEl);

    if (hint && !hintAsIcon) {
        const hintEl = document.createElement('div');
        hintEl.className = 'form-text fw-normal';
        hintEl.textContent = hint;
        valueEl.appendChild(hintEl);
    }

    return wrap;
}

function assignField(handling, users, hostId, date, labelText = '處理人') {
    // 有問題層級交辦時日層級下拉沒有選人也不能寫「未指派」（那是交辦單以外的另一件事）：選項改寫成「無日層級指派」
    const noneLabel = labelText === '處理人' ? '（未指派）' : '（無日層級指派）';
    const wrap = document.createElement('div');
    wrap.className = 'lf-handling__row';

    const label = document.createElement('label');
    label.className = 'lf-handling__row-label form-label lf-text-label mb-0';
    label.textContent = labelText;
    label.htmlFor = 'handler-select';

    // 可搜尋選單（§8）：文字框篩帳號/顯示名稱＋原生 select；負責人置頂並標「（負責人）」
    const { element: selectWrap, select } = searchableUserSelect(users, {
        selectedId: handling.handlerId,
        includeNone: true,
        noneLabel,
        pinnedNames: handling.ownerNames
    });
    select.id = 'handler-select';

    // 下拉只負責「選」，不送出（預覽→確認一次送出）：選到與目前不同的處理人才出現「指派」按鈕，
    // 避免一變更就寫入、建案、入列通知，之後有衝突才再問、取消又無法回滾
    const assignBtn = button('指派', { variant: 'primary', onClick: () => submitAssign(assignBtn) });
    assignBtn.classList.add('d-none');
    const currentId = handling.handlerId ?? null;
    select.addEventListener('change', () => {
        const picked = select.value ? Number(select.value) : null;
        assignBtn.classList.toggle('d-none', picked === currentId);
    });

    // 派工閘門略過的問題（已抑制／已知雜訊／靜音中／不再打擾）：各原因有數量才列出；
    // 預覽與寫入後的 toast 共用這一句，沒有略過則回傳 null
    const SKIP_REASON_LABELS = [
        ['suppressed', '已抑制'], ['noise', '已知雜訊'], ['muted', '靜音中'], ['dismissed', '不再打擾']
    ];
    function skippedNote(skippedByReason) {
        const map = skippedByReason ?? {};
        const total = SKIP_REASON_LABELS.reduce((sum, [key]) => sum + (map[key] ?? 0), 0);
        if (total <= 0) return null;
        const labels = SKIP_REASON_LABELS.filter(([key]) => (map[key] ?? 0) > 0).map(([, label]) => label);
        return `${total} 個問題因${labels.join('／')}而略過；如需指派請先解除`;
    }

    async function submitAssign(btn) {
        const handlerId = select.value ? Number(select.value) : null;
        const base = `/api/records/${hostId}/${date}/handling/assign`;
        const done = withBusy(btn, '處理中…');
        select.disabled = true;
        try {
            let reassign = false;
            if (handlerId === null) {
                // 取消指派：沿用確認後送出一次；講清楚會收回該日的日層級交辦單
                const confirmed = await confirmAction({
                    title: '取消指派',
                    message: '取消後會收回本日由日層級指派建立的交辦單：只有這台主機的單整張取消，' +
                        '包含其他主機的單則只把這台主機移出。要繼續嗎？',
                    confirmText: '取消指派'
                });
                if (!confirmed) return;
            } else {
                const preview = await api.post(`/api/records/${hostId}/${date}/handling/assign/preview`, { handlerId });
                const name = select.selectedOptions[0]?.textContent ?? '新的處理人';
                const lines = [`將為 ${preview.casesToCreate} 個問題建立交辦給 ${name}。`];
                if (preview.heldByOthers > 0) {
                    const holders = preview.heldByHandlerNames?.length ? `由 ${preview.heldByHandlerNames.join('、')} ` : '';
                    lines.push(`另有 ${preview.heldByOthers} 個問題已${holders}處理中，確認後會改派給 ${name}。`);
                }
                const previewSkipped = skippedNote(preview.skippedByReason);
                if (previewSkipped) lines.push(previewSkipped);
                if (preview.assigneeCannotSeeHost) lines.push('注意：對方看不到這台主機，只看得到被指派的問題。');
                if (preview.assigneeCannotHandle) lines.push('注意：對方目前的角色沒有處理能力，無法回覆處理狀態。');
                if (preview.handlerHasNoEmail) lines.push('注意：對方未設定 email，不會收到通知。');
                const confirmed = await confirmAction({
                    title: '確認指派',
                    message: lines.join('\n'),
                    confirmText: '指派',
                    confirmVariant: 'primary'
                });
                if (!confirmed) return;
                reassign = preview.heldByOthers > 0;
            }

            // 確認後只送出一次；有他人處理中的問題才帶 reassign（取消＝零寫入）
            const updated = await api.put(base, reassign ? { handlerId, reassign: true } : { handlerId });

            // 建案提示（docs/archive/FEEDBACK-4-PLAN.md §2/Q1/Q2）：指派會對本日未結案問題建立案件並
            // 回溯歷史；讓使用者知道發生了什麼
            const parts = [updated.handlerName ? `已指派給 ${formatUserName(updated.handlerName, updated.handlerAccount)}` : '已取消指派'];
            if (updated.casesCreated > 0) parts.push(`已為 ${updated.casesCreated} 個問題建立交辦`);
            if (updated.casesReassigned > 0) parts.push(`改派 ${updated.casesReassigned} 個他人處理中的問題`);
            if (updated.casesSkippedHandlerNames?.length) {
                parts.push(`${updated.casesSkippedHandlerNames.length} 個問題已由 ${updated.casesSkippedHandlerNames.join('、')} 的交辦涵蓋，未變更`);
            }
            const doneSkipped = skippedNote(updated.skippedByReason);
            if (doneSkipped) parts.push(doneSkipped);
            const noEmailNote = updated.handlerHasNoEmail ? '（處理人未設定 email，不會收到通知）' : '';
            toast(parts.join('；') + noEmailNote, 'success');

            // 被指派者沒有這台主機的檢視權（§7）：指派成立，但對方只看得到被交辦的問題——
            // 交辦的人現在就要知道，不要等對方回報「我點進去是空的」
            if (updated.assigneeHasNoHostAccess) {
                toast(`${formatUserName(updated.handlerName, updated.handlerAccount)} 沒有這台主機的檢視權限，` +
                    '只看得到被指派的問題。若需要完整權限，請至「群組與授權」調整。', 'warning', 10000);
            }

            // 被指派者沒有 Handle 能力（回饋十三輪，體檢 H1 殘餘）：指派成立，但對方按下
            // 「回覆處理狀態」會被後端擋下來——與上面的檢視權提示同一個道理，交辦的人要先知道
            if (updated.assigneeCannotHandle) {
                toast(`${formatUserName(updated.handlerName, updated.handlerAccount)} 目前的角色沒有處理能力，` +
                    '指派仍會成立，但對方無法回覆處理狀態。若需要處理能力，請至「使用者」調整角色。', 'warning', 10000);
            }

            await initHandlingPanel(hostId, date, state.getSelection, state.onBatchSaved, state.options);
        } catch (error) {
            // 樂觀鎖衝突（D3）：別人剛改過這一天。錯誤 toast（api.js）已講原因，
            // 這裡直接把最新狀態載回來——使用者要的是「看到最新」，不是自己按 F5
            if (error?.status === 409) {
                await initHandlingPanel(hostId, date, state.getSelection, state.onBatchSaved, state.options);
            }
        } finally {
            done();
            select.disabled = false;
        }
    }

    label.classList.add('d-inline-flex', 'align-items-center', 'gap-1');
    label.appendChild(helpIcon('可指派給負責人以外的人；主機負責人不會因此改變。'));

    const row = document.createElement('div');
    row.className = 'lf-handling__row-value d-flex align-items-start gap-2';
    selectWrap.classList.add('flex-grow-1');
    row.append(selectWrap, assignBtn);

    wrap.append(label, row);
    return wrap;
}

/**
 * 處理狀態表單：批次模式（有勾選問題）套用到問題層級，否則沿用日層級 fallback。
 * 兩種模式共用同一套狀態直選＋預計完成日＋說明欄，只有送出目標與預設值不同。
 */
function handlingForm() {
    const { handling, hostId, date, getSelection } = state;
    const selection = getSelection();
    const batchMode = selection.size > 0;
    const mode = batchMode ? 'batch' : 'day';
    // 使用者已經動過表單（勾選問題會整張重建）：以暫存為初值。暫存日層級、批次各一份（state.formDraft.day／.batch）——
    // 狀態、預計完成日、觀察天數、「清除雜訊記憶」只取自己模式那一份（日層級的預選帶進批次＝違反批次不預選；
    // 批次的結論帶回日層級＝把針對某個問題的結論寫成整天狀態；只存一份的話，在批次打個字就蓋掉日層級剛點的狀態）。
    // 說明文字是使用者打的字，跨模式保留：取最近寫入的那一份（lastMode），而且只在它不是預填值時才帶過去
    const drafts = state.formDraft;
    const sameModeDraft = drafts?.[mode] ?? null;
    const lastDraft = drafts ? drafts[drafts.lastMode] : null;
    const carriedNote = lastDraft && lastDraft !== sameModeDraft && lastDraft.noteDirty && lastDraft.note ? lastDraft.note : null;
    // 狀態只在使用者親自點過膠囊時才沿用：沒點過就每次依當下模式取初值，
    // 編輯器自動還原草稿觸發的 input 不會把推導出的預選凍結進暫存
    let statusTouched = !!sameModeDraft?.statusTouched;

    const form = document.createElement('form');
    form.className = 'lf-handling__section lf-handling__form';
    form.noValidate = true;   // 驗證只走下方手動一套（說明欄超過字數的 customValidity 不可觸發原生泡泡）

    // 因篩選變更而取消的勾選：說一次，免得使用者以為勾選無故消失
    if (state.prunedNotice > 0) {
        const pruned = hintText(`已取消 ${state.prunedNotice} 個不在目前清單的勾選。`);
        pruned.classList.add('mb-2');
        pruned.dataset.role = 'pruned-notice';
        form.appendChild(pruned);
    }

    // 從批次回到日層級、說明欄還留著剛才打的字：明講現在會套用到哪裡
    if (!batchMode && carriedNote !== null) {
        const target = hintText('目前沒有勾選問題，儲存會套用到這一天的整體狀態。');
        target.classList.add('mb-2');
        target.dataset.role = 'day-target-notice';
        form.appendChild(target);
    }

    // 批次提示留在表單區最上方
    if (batchMode) {
        const info = document.createElement('div');
        info.className = 'lf-hint mb-2';
        info.textContent = `已勾選 ${selection.size} 個問題，套用後會覆蓋這些問題目前的處理狀態。`;
        form.appendChild(info);
    }

    // chips 是一組按鈕不是單一控制項：用 role=group＋aria-labelledby 指到這個標題（不用沒有對象的 label）
    const statusLabel = document.createElement('div');
    statusLabel.className = 'form-label lf-text-label mb-1';
    statusLabel.id = 'handling-status-label';
    statusLabel.textContent = '處理狀態';
    form.appendChild(statusLabel);

    // 狀態直選（取代下拉）：批次模式不預選，逼使用者明確選一個；日層級模式預選推導出的
    // 目前狀態（#6）——不用存的日層級快照，避免使用者一進面板就看到跟「目前狀態」欄位對不上的預選
    // 觀察中只在批次模式提供，見 DAY_CHIPS／BATCH_CHIPS 的宣告理由
    const availableChips = batchMode ? BATCH_CHIPS : DAY_CHIPS;
    let selectedStatus = statusTouched && availableChips.some(chip => chip.value === sameModeDraft.status)
        ? sameModeDraft.status
        : (batchMode ? null : (handling.derivedStatus ?? handling.status));

    const chipGroup = document.createElement('div');
    chipGroup.className = 'lf-handling__chips mb-3';
    chipGroup.setAttribute('role', 'group');
    chipGroup.setAttribute('aria-labelledby', 'handling-status-label');
    form.appendChild(chipGroup);

    // 跟著狀態走的互斥欄位疊在同一格：換狀態時下面的說明欄與「儲存」不動
    const stack = document.createElement('div');
    stack.className = 'lf-stack mb-3';
    const stackEmpty = document.createElement('p');
    stackEmpty.className = 'lf-text-meta mb-0 d-none';
    stackEmpty.textContent = NO_CONDITION_FIELDS_TEXT;
    stack.appendChild(stackEmpty);
    form.appendChild(stack);

    // 預計完成日（只有「處理中」才顯示，§6）
    const dueWrap = document.createElement('div');
    stack.appendChild(dueWrap);

    const quickRow = document.createElement('div');
    quickRow.className = 'd-flex gap-2 mb-2';
    for (const days of [3, 7, 14]) {
        quickRow.appendChild(button(`${days} 日`, {
            onClick: () => {
                dueInput.value = dateAfterDays(days);   // 本地日期（S12），不用 toISOString 的 UTC 日期
                saveFormDraft();
            }
        }));
    }

    const dueInput = document.createElement('input');
    dueInput.type = 'date';
    dueInput.className = 'form-control form-control-sm';
    dueInput.id = 'due-date';
    dueInput.value = sameModeDraft ? sameModeDraft.dueDate : (batchMode ? '' : (handling.dueDate ?? ''));

    const dueLabel = document.createElement('label');
    dueLabel.className = 'form-label lf-text-label mb-1';
    dueLabel.htmlFor = 'due-date';
    dueLabel.textContent = '預計完成日';

    dueWrap.append(dueLabel, quickRow, dueInput);

    if (!batchMode && handling.isOverdue) {
        const overdue = document.createElement('div');
        overdue.className = 'form-text lf-text-alert';
        overdue.textContent = '⚠ 已逾期';
        dueWrap.appendChild(overdue);
    }

    // 觀察天數（只有「觀察中」才顯示，批次模式限定，docs/archive/FEEDBACK-8-PLAN.md #4）：輸入天數而非
    // 直接選日期——「觀察 N 天」是使用者的心智模型，換算成日期送給後端（沿用 DueDate 欄位）
    const observeWrap = document.createElement('div');
    observeWrap.className = 'd-none';
    const observeLabel = document.createElement('label');
    observeLabel.className = 'form-label lf-text-label mb-1';
    observeLabel.htmlFor = 'observe-days';
    observeLabel.textContent = '觀察天數';
    const observeInput = document.createElement('input');
    observeInput.type = 'number';
    observeInput.className = 'form-control form-control-sm';
    observeInput.id = 'observe-days';
    observeInput.min = '1';
    observeInput.max = '90';
    observeInput.value = sameModeDraft?.observeDays ?? '7';
    const observeHint = document.createElement('div');
    observeHint.className = 'form-text';
    observeHint.textContent = '觀察期間這個問題不再進入待辦，觀察到期後若仍在發生，會回到「處理中逾期」提醒。';
    observeWrap.append(observeLabel, observeInput, observeHint);
    stack.appendChild(observeWrap);

    function observeUntilDate() {
        // 刻意用 `Number(x) || 預設`：空欄位（Number('') 為 0）與 0 都不是合法觀察天數，一律沿用預設 7 天，
        // 不像必填欄位要擋下送出（空值＝沿用預設，與 core/number-field.js 的必填讀取是兩種語意）
        const days = Math.min(90, Math.max(1, Number(observeInput.value) || 7));
        return dateAfterDays(days);
    }

    /** 送出用的 dueDate：in_progress 用日期選擇器的值，observing 用天數換算的日期，其餘不存 */
    function resolveDueDate() {
        if (selectedStatus === 'in_progress') return dueInput.value || null;
        if (selectedStatus === 'observing') return observeUntilDate();
        return null;
    }

    // 調回未處理時，批次模式下可選是否一併清除已知雜訊記憶（同主機同簽章之後不再自動判讀成雜訊）
    const forgetNoiseWrap = document.createElement('div');
    forgetNoiseWrap.className = 'form-check';
    const forgetNoiseCheck = document.createElement('input');
    forgetNoiseCheck.type = 'checkbox';
    forgetNoiseCheck.className = 'form-check-input';
    forgetNoiseCheck.id = 'forget-noise';
    forgetNoiseCheck.checked = sameModeDraft?.forgetNoise ?? false;
    const forgetNoiseLabel = document.createElement('label');
    forgetNoiseLabel.className = 'form-check-label small';
    forgetNoiseLabel.htmlFor = 'forget-noise';
    forgetNoiseLabel.textContent = '同時清除已知雜訊記憶（若先前標記過，之後不再自動判讀）';
    forgetNoiseWrap.append(forgetNoiseCheck, forgetNoiseLabel);
    if (batchMode) stack.appendChild(forgetNoiseWrap);

    // 誤報且能維護規則時，提議調整規則（治本：規則本身可能過嚴）——
    // 沿用舊逐列面板的提示，批次模式下無法指向單一規則，改連到規則維護頁
    const ruleHint = document.createElement('div');
    ruleHint.className = 'lf-hint d-none';
    const ruleLink = document.createElement('a');
    ruleLink.href = appUrl('/admin/rules');
    ruleLink.target = '_blank';
    ruleLink.textContent = '如果規則常常誤判，可以到規則維護調整判定條件';
    ruleHint.appendChild(ruleLink);

    // 不處理類的後果（與處理人回覆表單同一句）：選到才顯示，免得人以為只是換個標籤
    const noFixNote = statusNote('warning', noFixConsequenceText({
        multiIssues: batchMode && selection.size > 1,
        releases: batchMode && state.options.dismissalReleases?.(selection) === true
    }));
    noFixNote.classList.add('mb-0', 'd-none');
    noFixNote.dataset.role = 'no-fix-note';
    // 誤報時後果與規則提示同時出現，兩者疊在一起是一格裡的一塊
    const closureNotes = document.createElement('div');
    closureNotes.append(noFixNote, ruleHint);
    stack.appendChild(closureNotes);

    // 說明：label 單獨一列（updateFieldsForStatus 會改它的文字，工具列不可放進 label 節點）
    const noteLabel = document.createElement('label');
    noteLabel.className = 'form-label lf-text-label mb-1';
    noteLabel.htmlFor = 'handling-note';
    form.appendChild(noteLabel);

    const noteInput = document.createElement('textarea');
    noteInput.className = 'form-control form-control-sm';
    noteInput.id = 'handling-note';
    noteInput.rows = 3;
    // 說明的初值：另一個模式剛打的字優先（跨模式保留）→ 自己模式的暫存 → 預填值。
    // 預填值（日層級是這一天已存的說明）不算使用者打的字：點個狀態就會進暫存，跟著帶進批次的話，
    // 整天的舊說明會被套用到勾選的問題上
    const defaultNote = batchMode ? '' : (handling.note ?? '');
    noteInput.value = carriedNote ?? (sameModeDraft ? sameModeDraft.note : defaultNote);
    noteInput.placeholder = '例如：已確認為每週維護重開機，屬正常現象';
    form.appendChild(noteInput);
    // 一直佔一行（只切看不看得到），換狀態時下面的「儲存」不上下跳
    const escalatedHint = document.createElement('div');
    escalatedHint.className = 'form-text invisible';
    escalatedHint.textContent = ESCALATED_NOTE_HINT;
    form.appendChild(escalatedHint);

    // 錯誤訊息交給編輯器放在尾區之後（[說明欄, 尾區, 錯誤訊息]，維持 .is-invalid ~ .invalid-feedback 的兄弟關係）
    const noteFeedback = document.createElement('div');
    noteFeedback.className = 'invalid-feedback';
    noteFeedback.setAttribute('role', 'alert');

    const noteEditor = attachNoteEditor(noteInput, {
        draftKey: `record:${hostId}:${date}`,
        ai: { context: () => aiNoteContext(getSelection()) },
        // 沿用上次的說明：只在恰好勾一個問題時有明確的問題簽章
        reuse: { issueKey: () => { const selection = getSelection(); return selection.size === 1 ? [...selection][0] : null; } },
        phrases: true,
        errorEl: noteFeedback
    });

    /** 使用者對表單的輸入存進模組層暫存：勾選問題會整張重建，重建時以此為初值 */
    function saveFormDraft() {
        state.formDraft = {
            ...state.formDraft,
            lastMode: mode,
            [mode]: {
                statusTouched,
                status: selectedStatus,
                note: noteInput.value,
                noteDirty: noteInput.value !== defaultNote,
                dueDate: dueInput.value,
                observeDays: observeInput.value,
                forgetNoise: forgetNoiseCheck.checked
            }
        };
    }

    function showNoteError(message) {
        setFieldError(noteInput, message, { feedback: noteFeedback });
        noteInput.focus();
    }

    form.addEventListener('input', () => {
        clearFieldError(noteInput);
        saveFormDraft();
    });
    form.addEventListener('change', saveFormDraft);

    /** 送出成功：表單暫存與本機草稿都作廢 */
    function clearSubmitted() {
        state.formDraft = null;
        noteEditor.clearDraft();
    }

    function updateFieldsForStatus() {
        reveal(dueWrap, selectedStatus === 'in_progress');
        reveal(observeWrap, selectedStatus === 'observing');
        reveal(forgetNoiseWrap, selectedStatus === 'open');
        reveal(ruleHint, selectedStatus === 'false_positive' && state.options.canMaintainRules);
        reveal(noFixNote, isNoFixClosure(selectedStatus));
        // 還沒選狀態時不寫字
        reveal(stackEmpty, !!selectedStatus && !['in_progress', 'observing'].includes(selectedStatus)
            && !(selectedStatus === 'open' && batchMode) && !isNoFixClosure(selectedStatus));

        const field = noteFieldOf(selectedStatus);
        noteLabel.textContent = field.label;
        escalatedHint.classList.toggle('invisible', selectedStatus !== 'escalated');
        clearFieldError(noteInput);
    }

    // 共用 renderChips（單選）：節點只建一次，點選只切換 .active 與 aria-pressed，鍵盤焦點不會掉
    renderChips(chipGroup, {
        items: availableChips.map(toChipItem),
        attr: 'status',
        activeValues: [selectedStatus],
        multi: false,
        onToggle: value => {
            selectedStatus = value;
            statusTouched = true;
            updateFieldsForStatus();
            saveFormDraft();
        }
    });
    updateFieldsForStatus();

    // ── (4) 動作區：只放主鈕 ──
    const actions = document.createElement('div');
    actions.className = 'lf-form-actions';
    const submit = button(batchMode ? `套用到 ${selection.size} 個問題` : '儲存', { variant: 'primary', type: 'submit', className: 'w-100' });
    actions.appendChild(submit);
    form.appendChild(actions);

    form.addEventListener('submit', async event => {
        event.preventDefault();

        if (!selectedStatus) {
            toast('請選擇處理狀態', 'warning');
            return;
        }
        const field = noteFieldOf(selectedStatus);
        if (field.required && !noteInput.value.trim()) {
            // 「不處理（評估後決定）」→「不處理」、「不處理原因（必填）」→「不處理原因」
            const statusText = availableChips.find(chip => chip.value === selectedStatus).text.replace(/（.*）$/, '');
            showNoteError(`標記為「${statusText}」時請填寫${field.label.replace(/（.*）$/, '')}`);
            return;
        }
        if (!noteInput.checkValidity()) {
            showNoteError(noteInput.validationMessage);   // 超過字數上限（attachNoteEditor 設的 customValidity）
            return;
        }

        const restore = withBusy(submit, batchMode ? '套用中' : '儲存中');
        try {
            if (batchMode) {
                const issueKeys = [...selection];
                const result = await api.put(`/api/records/${hostId}/${date}/handling/issues/batch`, {
                    issueKeys,
                    status: selectedStatus,
                    note: noteInput.value.trim() || null,
                    dueDate: resolveDueDate(),
                    forgetNoise: forgetNoiseCheck.checked
                });
                clearSubmitted();
                selection.clear();
                // 帶回套用後的日狀態（#6）：後端已算好 DayStatus/Total/Closed，直接顯示，
                // 不必等頁面重載才看到「這次套用完，這天現在算什麼狀態」
                const progress = result.totalIssues > 0 ? `（${result.closedIssues}/${result.totalIssues} 已結案）` : '';
                // 案件同步提示（docs/archive/FEEDBACK-4-PLAN.md §2）：這批問題中有屬進行中案件的，
                // 這次套用也會連動到案件涵蓋的其他日子
                const caseNote = result.caseSyncedDayCount > 0 ? `；已同步交辦涵蓋的 ${result.caseSyncedDayCount} 天` : '';
                const closedOrders = closedOrderNotice(result.closedWorkOrders);
                toast(`已套用處理狀態；本日狀態：${result.dayStatusText}${progress}${caseNote}${closedOrders.text}`, 'success',
                    closedOrders.text ? CLOSED_ORDER_NOTICE_DELAY : undefined, { link: closedOrders.link });
                // 把套用結果回報給頁面：已知雜訊等狀態的後續治本提議（建立抑制規則）由呼叫端接手
                await state.onBatchSaved?.({ status: selectedStatus, issueKeys });
            } else {
                await api.put(`/api/records/${hostId}/${date}/handling`, {
                    status: selectedStatus,
                    note: noteInput.value.trim() || null,
                    dueDate: resolveDueDate()
                });
                clearSubmitted();
                toast('已更新處理狀態', 'success');
                await initHandlingPanel(hostId, date, state.getSelection, state.onBatchSaved, state.options);
            }
        } catch (error) {
            restore();
            // 樂觀鎖衝突（D3）：與上方指派路徑同一個處置——載回最新狀態
            if (error?.status === 409) {
                await initHandlingPanel(hostId, date, state.getSelection, state.onBatchSaved, state.options);
            }
        }
    });

    return form;
}

const ISSUE_LOG_ACTIONS = new Set(['issue_status', 'issue_status_cleared']);

/**
 * 處理歷程 timeline：完整敘事（指派 → 查修中 → 換了硬碟 → 結案）。
 * 這正是快照與歷程分兩份儲存的目的——單一說明欄位會把前面的過程蓋掉。
 *
 * D4（docs/archive/HISTORY.md #6）改為問題層級逐筆記錄後，卡片內固定高度＋
 * 「放大檢視」modal（#13）：卡片內把同一次批次（同操作者＋同動作＋同時間戳，
 * 見 HandlingService.SetIssueStatusBatch 的 occurredAt）收合成一條摘要，
 * modal 內展開逐筆——資料本來就是逐筆的，只有呈現方式不同。
 */
async function loadLogs(hostId, date) {
    const container = document.getElementById('handling-log');
    const expandButton = document.getElementById('handling-log-expand');

    const logs = await api.get(`/api/records/${hostId}/${date}/handling/logs`);

    renderTimeline(container, logs, { expanded: false });

    if (expandButton) {
        expandButton.classList.toggle('d-none', logs.length === 0);
        expandButton.onclick = () => {
            const body = document.createElement('div');
            renderTimeline(body, logs, { expanded: true });
            showDetailModal({ title: '處理歷程（完整明細）', body, size: 'modal-lg' });
        };
    }
    return logs.length;
}

function renderTimeline(container, logs, { expanded }) {
    if (logs.length === 0) {
        renderEmpty(container, { title: '尚無處理紀錄', hint: '更新處理狀態後，這裡會留下完整的處理過程。' });
        return;
    }

    const list = document.createElement('div');
    for (const entry of groupLogs(logs)) {
        if (entry.kind === 'single') {
            list.appendChild(renderLogItem(entry.log));
        } else if (expanded) {
            for (const log of entry.logs) list.appendChild(renderLogItem(log));
        } else {
            list.appendChild(renderGroupSummary(entry));
        }
    }
    container.replaceChildren(list);
}

/**
 * 把連續的問題層級標記（同操作者＋同動作＋同時間戳）視覺分組——資料仍是逐筆的
 * （見 groupLogs 回傳結構），只在卡片內的收合呈現才把一批合成一條。單筆日層級操作
 * （指派/日層級狀態變更）維持個別顯示，不參與分組。
 */
function groupLogs(logs) {
    const entries = [];
    for (const log of logs) {
        const last = entries[entries.length - 1];
        const groupable = ISSUE_LOG_ACTIONS.has(log.action);

        if (groupable && last?.kind === 'group' &&
            last.action === log.action && last.actorAccount === log.actorAccount && last.createdAt === log.createdAt) {
            last.logs.push(log);
            continue;
        }

        entries.push(groupable
            ? {
                kind: 'group', action: log.action, actorAccount: log.actorAccount,
                actorDisplayName: log.actorDisplayName, createdAt: log.createdAt, logs: [log]
            }
            : { kind: 'single', log });
    }
    return entries;
}

function renderLogItem(log) {
    const item = document.createElement('div');
    item.className = 'border-start border-3 ps-3 pb-3 mb-1';

    const head = document.createElement('div');
    head.className = 'd-flex align-items-center gap-2 flex-wrap';

    const action = document.createElement('span');
    action.className = 'lf-text-title';
    action.textContent = log.actionText;
    head.appendChild(action);

    if (log.issueLabel) {
        const issue = document.createElement('span');
        issue.className = 'lf-text-meta';
        issue.textContent = `【${log.issueLabel}】`;
        head.appendChild(issue);
    }

    const status = document.createElement('span');
    status.className = `lf-badge lf-badge--${statusVariant(log.status)}`;
    status.textContent = log.statusText;
    head.appendChild(status);

    if (log.handlerName) {
        const handler = document.createElement('span');
        handler.className = 'lf-text-meta';
        handler.textContent = `處理人：${log.handlerName}`;
        head.appendChild(handler);
    }

    item.appendChild(head);

    if (log.note) {
        const note = document.createElement('div');
        note.className = 'small mt-1';
        note.textContent = log.note;
        item.appendChild(note);
    }

    const meta = document.createElement('div');
    meta.className = 'lf-text-meta mt-1';
    meta.textContent = `${formatDateTime(log.createdAt)}　操作者：${operatorLabel(log.actorDisplayName, log.actorAccount)}`;
    item.appendChild(meta);

    return item;
}

/** 卡片內的批次摘要列（收合狀態）：一次批次一行，逐筆明細留給「放大檢視」modal */
function renderGroupSummary(group) {
    const item = document.createElement('div');
    item.className = 'border-start border-3 ps-3 pb-3 mb-1';

    const head = document.createElement('div');
    head.className = 'd-flex align-items-center gap-2 flex-wrap';

    const verb = group.action === 'issue_status_cleared' ? '清除標記' : '標記';
    const action = document.createElement('span');
    action.className = 'lf-text-title';
    action.textContent = `${verb} ${group.logs.length} 個問題`;
    head.appendChild(action);

    if (group.action === 'issue_status') {
        const status = document.createElement('span');
        status.className = `lf-badge lf-badge--${statusVariant(group.logs[0].status)}`;
        status.textContent = group.logs[0].statusText;
        head.appendChild(status);
    }

    item.appendChild(head);

    const meta = document.createElement('div');
    meta.className = 'lf-text-meta mt-1';
    meta.textContent =
        `${formatDateTime(group.createdAt)}　操作者：${operatorLabel(group.actorDisplayName, group.actorAccount)}　點「放大檢視」看逐筆明細`;
    item.appendChild(meta);

    return item;
}
