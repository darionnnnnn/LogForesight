/**
 * production 的 core/modal-guard.js 接上可觀察的視窗事件：給「動態視窗送出中關掉」的案例用。
 * escape(element)＝使用者在改過欄位的視窗按 Esc；回傳有沒有被攔下來詢問（沒攔＝視窗已關）。
 */
import { read } from './load-reply-modal.mjs';

export function sendingGuard(toast) {
    const source = read('core', 'modal-guard.js').replace(/^import .*;$/gm, '').replace(/^export /gm, '');
    const guard = new Function('button', 'toast', `${source}\nreturn { installModalGuard, holdOpening, reportSaveFailure };`)(
        () => null, toast);
    const listeners = {};
    guard.installModalGuard({ addEventListener: (type, fn) => (listeners[type] ||= []).push(fn) });
    const fire = event => (listeners[event.type] ?? []).forEach(fn => fn(event));
    return {
        holdOpening: guard.holdOpening,
        reportSaveFailure: guard.reportSaveFailure,
        escape: element => escapeAfterEdit(fire, element)
    };
}

/** 改過欄位之後按 Esc：回傳有沒有被攔下來詢問。element 要有 dataset（modal-guard 會讀） */
export function escapeAfterEdit(fire, element) {
    const field = { type: 'text', closest: selector => (selector === '.modal' ? element : null) };
    fire({ type: 'input', target: field });
    const press = { type: 'keydown', key: 'Escape', eventPhase: 2, target: field };
    fire(press);
    let asked = false;
    try {
        fire({ type: 'hide.bs.modal', target: element, preventDefault: () => { asked = true; } });
    } catch {
        // 詢問列要真的 DOM 才畫得出來；這裡只需要知道有沒有攔
    }
    press.eventPhase = 0;   // 按鍵派發完了：之後的程式關閉不算使用者關的
    return asked;
}

export const apiError = (message, status = 500) => Object.assign(new Error(message), { name: 'ApiError', status });
