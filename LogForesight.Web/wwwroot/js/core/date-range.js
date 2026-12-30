/**
 * 期間快捷（docs/WEB-SPEC.md §8.6-8）：問題查詢／報表／儀表板／權限異動檢核四頁共用。
 * （主機詳情／排程作業的天數鈕是趨勢圖視窗，不是查詢區間，不在這裡。）
 *
 * 期間終點一律錨在**昨天**（同 format.js 的 analysisAnchorLocal）而非今天：分析只產到昨天，
 * 錨在今天會讓區間的最後一天必然沒有資料。`data-range="1"` ＝「昨日」（起訖同一天）。
 *
 * 這裡是唯一一份計算：各頁原本各有一份逐行等價的複本，加一個選項要改多個地方。
 */
import { toLocalDateString } from './format.js';
import { setFieldError, clearFieldError } from './field-errors.js';

/**
 * 起訖日期檢查：只填一邊不檢查；起日晚於迄日一律擋。maxDays（含首尾）只有查詢區間有上限的地方傳入。
 * 沒問題回 null，有問題回要給使用者看的訊息；與後端同口徑。
 */
export function rangeProblem(from, to, { maxDays } = {}) {
    if (!from || !to) return null;
    if (from > to) return '起日不可晚於迄日，請調整日期範圍';
    const days = Math.round((new Date(to) - new Date(from)) / 86400000) + 1;
    return days > maxDays ? `查詢區間不可超過 ${maxDays} 天，請縮小範圍` : null;
}

/** 查詢頁的起訖欄位：問題寫在迄日欄旁（沒問題就清掉），回傳訊息或 null */
export function showRangeProblem(fromInput, toInput) {
    const problem = rangeProblem(fromInput.value, toInput.value);
    if (problem) {
        setFieldError(toInput, problem);
        // 日期改對了就收起，不必等下一次查詢：錯誤不該掛在已經正確的欄位上（每組欄位只掛一次）
        if (!toInput.lfRangeWatched) {
            toInput.lfRangeWatched = true;
            for (const input of [fromInput, toInput]) {
                input.addEventListener('change', () => {
                    if (!rangeProblem(fromInput.value, toInput.value)) clearFieldError(toInput);
                });
            }
        }
    } else {
        clearFieldError(toInput);
    }
    return problem;
}

/** 日期有誤而沒有送出查詢時，清單區顯示的說明（renderEmpty 的內容） */
export const RANGE_BLOCKED = { title: '日期範圍有誤', hint: '請修正起訖日期後再查詢。' };

/**
 * 由天數算出 { from, to } 兩個本地日期字串（yyyy-MM-dd）。
 * days=1 → from 與 to 同為昨天；days=7 → 昨天往前算七天（含昨天）。
 */
export function rangeFromDays(days) {
    const to = new Date();
    to.setDate(to.getDate() - 1);
    const from = new Date(to);
    from.setDate(from.getDate() - days + 1);
    return { from: toLocalDateString(from), to: toLocalDateString(to) };
}

/**
 * 綁定一組快捷鈕：每顆帶 `data-range="{天數}"`，按下時把 from/to 填進兩個日期欄位，
 * 把自己標成 active，再呼叫 onApply。
 *
 * fromInput／toInput 傳 null 時不填欄位（儀表板只用天數、沒有日期欄）。
 * markActive 只有儀表板傳 true：問題查詢與權限異動檢核刻意不標選中態——使用者點完快捷後可能手動微調日期，
 * 殘留的 active 會變成說謊。報表自己記著目前的快捷期間（手動改日期就清掉），用 setActiveChip 標示。
 */
export function bindRangeChips({ container = document, fromInput, toInput, onApply, markActive = false }) {
    const buttons = [...container.querySelectorAll('[data-range]')];

    for (const button of buttons) {
        button.addEventListener('click', () => {
            const days = Number(button.dataset.range);
            const { from, to } = rangeFromDays(days);

            if (fromInput) fromInput.value = from;
            if (toInput) toInput.value = to;
            if (markActive) setActiveChip(buttons, days);

            onApply?.({ days, from, to });
        });
    }

    return buttons;
}

/** 把天數相符的那顆標成 active（篩選記憶還原時用） */
export function setActiveChip(buttons, days) {
    for (const button of buttons) {
        button.classList.toggle('active', Number(button.dataset.range) === days);
    }
}
