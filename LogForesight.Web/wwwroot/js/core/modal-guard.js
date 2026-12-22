/**
 * 彈窗關閉保護（docs/DESIGN-SYSTEM.md §6b），全站裝一次（core/layout.js）。
 *
 * 使用者在彈窗內輸入過，且這次關閉是使用者自己觸發（Esc、關閉類按鈕、點背景）時攔下，
 * 在同一個視窗的頁尾問要不要放棄。程式呼叫 hide()（例如儲存成功）不攔。
 * 不算輸入：搜尋欄（type=search）、標了 `data-lf-view` 的檢視用控制項（篩選、試算條件；標在欄位或外層）、
 * 程式派發的 input／change（isTrusted 為 false）。
 * 按鈕式的選擇也算輸入：切換鈕（帶 aria-pressed 的 chip 與分段控制），以及標了 `data-lf-edits` 的快捷鈕
 * （標在按鈕或外層；按一下就改掉欄位內容，例如帶入上一張的說明、觀察 7 日）。
 *
 * modal 元素上的屬性：`data-lf-guard="off"` 不保護（守門測試逐一列出理由）；
 * `data-lf-guard-note` 詢問下方的補充說明。
 *
 * 監聽一律掛 window 的捕獲階段：Bootstrap 的關閉鈕處理掛在 document 的捕獲階段，掛在 document 會比它晚。
 */
import { button } from './ui.js';

/** 每個彈窗：field＝最後一次被使用者改過的欄位（有值就是「改過」）；dismissPrompt＝詢問顯示中的收合函式 */
const states = new WeakMap();

const EDIT_BUTTONS = '[aria-pressed], button[data-lf-edits], [data-lf-edits] button';

function stateOf(modal) {
    if (!states.has(modal)) states.set(modal, { field: null, dismissPrompt: null });
    return states.get(modal);
}

/** 收起詢問並重新起算（下一次輸入前關閉不再詢問）。彈窗不關、內容換成下一步時由頁面呼叫。 */
export function clearModalGuard(modal) {
    states.get(modal)?.dismissPrompt?.();
    states.delete(modal);
}

/** 程式代替使用者改了內容（例如貼上清單後自動勾選）時由頁面呼叫：之後關閉會先問，「繼續編輯」回到 field */
export function markModalEdited(field) {
    const modal = field?.closest?.('.modal');
    if (modal) stateOf(modal).field = field;
}

export function installModalGuard(target = window) {
    // 使用者最近一次「要關閉」的事件。hide.bs.modal 在它的派發過程中同步發出，
    // 以 eventPhase 判斷還在派發中：沒有導致關閉的舊事件（phase 0）不會讓之後的程式關閉被攔。
    let closeEvent = null;

    const listen = (type, handler) => target.addEventListener(type, handler, true);

    const markEdited = event => {
        remember(event.target, event);
    };
    const remember = (field, event) => {
        const modal = field?.closest?.('.modal');
        if (!modal || event.isTrusted === false || field.type === 'search' || field.closest('[data-lf-view]')) return;
        stateOf(modal).field = field;
    };
    listen('input', markEdited);
    listen('change', markEdited);

    listen('keydown', event => {
        if (event.key === 'Escape') closeEvent = event;
    });
    listen('click', event => {
        // 點背景時事件目標是 .modal 本身
        const el = event.target;
        remember(el?.closest?.(EDIT_BUTTONS), event);
        if (el?.closest?.('[data-bs-dismiss="modal"]') || el?.classList?.contains('modal')) closeEvent = event;
    });

    listen('show.bs.modal', event => clearModalGuard(event.target));
    listen('hide.bs.modal', event => {
        const modal = event.target;
        const state = states.get(modal);
        if (!state?.field || modal.dataset.lfGuard === 'off' || !closeEvent?.eventPhase) return;
        event.preventDefault();
        ask(modal, state);
    });
}

/** 在彈窗頁尾詢問要不要放棄（沒有頁尾就補一個）；已在詢問中只把焦點移回「繼續編輯」 */
function ask(modal, state) {
    if (state.dismissPrompt) {
        state.keepButton.focus();
        return;
    }

    let footer = modal.querySelector('.modal-footer');
    const ownFooter = !footer;
    if (ownFooter) {
        footer = document.createElement('div');
        footer.className = 'modal-footer';
        modal.querySelector('.modal-content').appendChild(footer);
    }
    // 原本的頁尾按鈕先藏起來，詢問期間只有兩個選擇
    const covered = Array.from(footer.children).filter(node => !node.classList.contains('d-none'));
    for (const node of covered) node.classList.add('d-none');

    const prompt = document.createElement('div');
    prompt.className = 'd-flex flex-wrap align-items-center justify-content-end gap-2 w-100';
    const message = document.createElement('div');
    message.className = 'me-auto';
    message.setAttribute('role', 'alert');
    const question = document.createElement('div');
    question.textContent = '尚未儲存，要放棄嗎？';
    message.appendChild(question);
    if (modal.dataset.lfGuardNote) {
        const note = document.createElement('div');
        note.className = 'lf-text-meta';
        note.textContent = modal.dataset.lfGuardNote;
        message.appendChild(note);
    }

    const dismiss = () => {
        prompt.remove();
        for (const node of covered) node.classList.remove('d-none');
        if (ownFooter) footer.remove();
        state.dismissPrompt = null;
    };
    const keep = button('繼續編輯', {
        size: null,
        onClick: () => {
            dismiss();
            const field = state.field;
            // 欄位已移除或被藏起來（例如切回整單後的勾選框）就退到彈窗本身，Esc 才有作用
            (field.isConnected && field.offsetParent !== null ? field : modal).focus();
        }
    });
    const discard = button('放棄', {
        variant: 'outline-danger',
        size: null,
        onClick: () => {
            clearModalGuard(modal);
            bootstrap.Modal.getInstance(modal).hide();
        }
    });
    prompt.append(message, keep, discard);
    footer.appendChild(prompt);
    state.dismissPrompt = dismiss;
    state.keepButton = keep;
    keep.focus();
}
