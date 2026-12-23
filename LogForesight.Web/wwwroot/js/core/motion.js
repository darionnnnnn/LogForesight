/**
 * 全站動態的程式出口（docs/DESIGN-SYSTEM.md §4 動態）。
 *
 * 節奏與緩動只寫在 base.css 的 --lf-motion-*；這裡只負責「什麼時候動」：
 *   - scrollToElement／scrollToTop：捲到定點，減少動態時直接到位
 *   - reveal：使用者操作讓某一塊出現或消失
 *   - flash：指出剛才定位到、或剛被改動的那一塊
 */

const FLASH_CLASS = 'lf-focus-flash';
const FLASH_MS = 1500;

export function prefersReducedMotion() {
    try { return !!window.matchMedia?.('(prefers-reduced-motion: reduce)').matches; } catch { return false; }
}

const scrollBehavior = () => (prefersReducedMotion() ? 'auto' : 'smooth');

export function scrollToElement(target, { block = 'start' } = {}) {
    target?.scrollIntoView?.({ behavior: scrollBehavior(), block });
}

export function scrollToTop() {
    window.scrollTo({ top: 0, behavior: scrollBehavior() });
}

/**
 * 顯示或隱藏一塊內容並帶過渡。d-none 在呼叫當下就切換，讀狀態的程式與測試不必等動畫。
 * 使用者還沒操作過頁面時（進頁套用初始狀態）不加過渡，避免一載入就到處在動。
 */
export function reveal(target, show) {
    if (!target) return;
    if (globalThis.navigator?.userActivation?.hasBeenActive !== false) target.classList.add('lf-reveal');
    target.classList.toggle('d-none', !show);
}

export function flash(target) {
    if (!target) return;
    target.classList.add(FLASH_CLASS);
    setTimeout(() => target.classList.remove(FLASH_CLASS), FLASH_MS);
}
