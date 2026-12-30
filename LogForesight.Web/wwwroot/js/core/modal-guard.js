/**
 * 彈窗關閉保護（docs/DESIGN-SYSTEM.md §6b），全站裝一次（core/layout.js）。
 *
 * 使用者在彈窗內輸入過，且這次關閉是使用者自己觸發（Esc、關閉類按鈕、點背景）時攔下，
 * 在同一個視窗最下方加一列，問要不要放棄。程式呼叫 hide()（例如儲存成功）不攔。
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
import { button, toast } from './ui.js';

/** 每個彈窗：field＝最後一次被使用者改過的欄位（有值就是「改過」）；dismissPrompt＝詢問顯示中的收合函式 */
const states = new WeakMap();

/** 每個彈窗：count 每開、每關各加一；sending＝送出中的那一次開啟的 count */
const openings = new WeakMap();

function openingOf(modal) {
    if (!openings.has(modal)) openings.set(modal, { count: 0, sending: null });
    return openings.get(modal);
}

/**
 * 送出前呼叫。回傳的函式回答「畫面上還是同一次開啟嗎」；回應回來（成功、失敗、斷線）後呼叫它的 done()。
 * done() 之前使用者關視窗不詢問（內容已經送出）。
 * 驗證、試算、載入這類沒有送出的動作傳 sending: false：只記住是哪一次開啟，同一個視窗另有儲存在途時也不影響它。
 */
export function holdOpening(modal, { sending = true } = {}) {
    const opening = openingOf(modal);
    const mine = opening.count;
    if (sending) opening.sending = mine;
    const same = () => opening.count === mine;
    same.done = () => { if (sending && opening.sending === mine) opening.sending = null; };
    return same;
}

/**
 * 送出失敗的通知唯一出口（api 呼叫要帶 silent）。還是同一次開啟照舊提示；否則寫出是哪一筆，而且不自己消失。
 * 沒有填表單的動作（form: false）沒有內容會遺失，一律寫出是哪個動作。
 */
export function reportSaveFailure(error, same, label, { form = true } = {}) {
    if (error?.name !== 'ApiError') return;
    const delay = same() ? undefined : 0;
    if (/[\w)]$/.test(label)) label += ' ';   // 名稱以英數字結尾時，和後面的中文隔開
    if (!form) toast(`${label}沒有成功：${error.message}`, 'danger', delay);
    else if (same()) toast(error.message, 'danger');
    else toast(`${label}沒有存成功：${error.message.replace(/。$/, '')}。剛才填的內容沒有保留，請重新開啟再改。`, 'danger', delay);
}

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

    listen('show.bs.modal', event => {
        openingOf(event.target).count++;
        clearModalGuard(event.target);
    });
    listen('hide.bs.modal', event => {
        const modal = event.target;
        const state = states.get(modal);
        const opening = openingOf(modal);
        if (!state?.field || opening.sending === opening.count || modal.dataset.lfGuard === 'off' || !closeEvent?.eventPhase) {
            opening.count++;
            return;
        }
        event.preventDefault();
        ask(modal, state);
    });
}

/** 在彈窗最下方加一列詢問要不要放棄，頁面自己的頁尾由樣式藏起來、不動它；已在詢問中只把焦點移回「繼續編輯」 */
function ask(modal, state) {
    if (state.dismissPrompt) {
        state.keepButton.focus();
        return;
    }

    const prompt = document.createElement('div');
    prompt.className = 'modal-footer lf-modal-guard';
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
        modal.classList.remove('lf-modal-asking');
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
    modal.classList.add('lf-modal-asking');
    modal.querySelector('.modal-content').appendChild(prompt);
    state.dismissPrompt = dismiss;
    state.keepButton = keep;
    keep.focus();
}
