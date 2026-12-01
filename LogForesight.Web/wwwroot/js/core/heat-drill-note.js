/**
 * 報表「問題類型」熱度格下鑽到問題查詢時的單位說明（第 82 輪 C6）。
 *
 * 熱度格的單位是問題日（主機×問題×日）；問題查詢的明細清單一列是一個主機日。
 * 同一台主機同一天有多個同類問題時，清單筆數會比格子數字少，所以落地頁要明講。
 * 下鑽連結帶 `via=heat` 當辨識參數：只決定說明出不出現，不參與任何篩選。
 */

export const HEAT_DRILL_PARAM = 'via';
export const HEAT_DRILL_VALUE = 'heat';
export const HEAT_DRILL_NOTE = '清單一列是一個主機日。同一台主機同一天可能有多個同類問題，所以筆數可能比報表格子上的數字少。';

/** 查詢字串是否來自熱度格下鑽 */
export function isHeatDrill(search) {
    return new URLSearchParams(search ?? '').get(HEAT_DRILL_PARAM) === HEAT_DRILL_VALUE;
}

/**
 * 依查詢字串與目前視角顯示或隱藏落地頁說明：只有從熱度格下鑽來、而且在明細視角（一列＝主機日）時顯示。
 * 切到依問題／依主機／依日期視角時一列不是主機日，說明會變錯，所以隱藏；切回明細再顯示。說明不會自動消失。
 * `search` 要傳頁面載入時的查詢字串（首次查詢會改寫網址、拿掉辨識參數）。
 */
export function showHeatDrillNote(el, search, view = 'detail') {
    if (!el) return;
    const show = isHeatDrill(search) && view === 'detail';
    el.textContent = show ? HEAT_DRILL_NOTE : '';
    el.classList.toggle('d-none', !show);
}
