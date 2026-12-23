/**
 * 全站動態的程式出口（docs/DESIGN-SYSTEM.md §4 動態）。
 *
 * 節奏與緩動只寫在 base.css 的 --lf-motion-*；這裡只負責「什麼時候動」：
 *   - scrollToElement／scrollToTop：捲到定點，減少動態時直接到位
 *   - reveal：使用者操作讓某一塊出現或消失；transitionsDone：等它的過程跑完
 *   - fadeIn：剛換上的內容淡入
 *   - flash：指出剛才定位到、或剛被改動的那一塊
 */

const REVEAL_CLASS = 'lf-reveal';
const ENTER_CLASS = 'lf-enter';
const ENTER_ANIMATION = 'lf-fade-in';
const FLASH_CLASS = 'lf-focus-flash';
const FLASH_MS = 1500;

function prefersReducedMotion() {
    try { return !!window.matchMedia?.('(prefers-reduced-motion: reduce)').matches; } catch { return false; }
}

const scrollBehavior = () => (prefersReducedMotion() ? 'auto' : 'smooth');

/** 目標剛展開時等它長到定位再捲：展開途中高度還沒到，捲過去只會停在半路 */
export function scrollToElement(target, { block = 'start' } = {}) {
    const go = () => target?.scrollIntoView?.({ behavior: scrollBehavior(), block });
    if (transitionsIn(target).length > 0) transitionsDone(target).then(go);
    else go();
}

export function scrollToTop() {
    window.scrollTo({ top: 0, behavior: scrollBehavior() });
}

/** 進行中的過渡；骨架、轉圈這類循環動畫不會結束，不算 */
const transitionsIn = target => (target?.getAnimations?.({ subtree: true }) ?? []).filter(animation => 'transitionProperty' in animation);

/** 等一塊內容的展開或收合跑完；沒有過程就立即完成 */
export const transitionsDone = target => Promise.allSettled(transitionsIn(target).map(animation => animation.finished));

let acted = false;
for (const type of ['pointerdown', 'keydown'])
    globalThis.addEventListener?.(type, () => { acted = true; }, { once: true, capture: true });

/**
 * 使用者操作過這一頁了嗎：進頁套用初始狀態時不加過渡。
 * 不用 navigator.userActivation：點站內連結換頁時，瀏覽器會把「操作過」帶到下一頁。
 */
export const userHasActed = () => acted;

/** 每塊內容最近一次的出現或收起：中途反向時，前一次的收尾不得拿掉類別 */
const turns = new WeakMap();

/**
 * 顯示或隱藏一塊內容並帶過渡。d-none 在呼叫當下就切換，讀狀態的程式與測試不必等動畫。
 * 不加過渡的情況：使用者還沒操作過頁面（進頁套用初始狀態）、還沒掛上頁面或所在的容器
 * 本身還沒顯示（開視窗前先擺好欄位）。過渡結束就拿掉類別，否則容器下次顯示時會再演一次。
 */
export function reveal(target, show) {
    if (!target || target.classList.contains('d-none') === !show) return;
    const container = target.parentElement;
    const moves = userHasActed() && container && container.checkVisibility?.() !== false;
    if (moves) target.classList.add(REVEAL_CLASS);
    target.classList.toggle('d-none', !show);
    if (!moves) return;
    const turn = {};
    turns.set(target, turn);
    transitionsDone(target).then(() => { if (turns.get(target) === turn) target.classList.remove(REVEAL_CLASS); });
}

/** 讓剛換上的內容淡入一次；動畫結束就拿掉類別，之後的輪詢重畫不會再動 */
export function fadeIn(target) {
    if (!target) return;
    target.classList.add(ENTER_CLASS);
    target.onanimationend = event => {
        if (event.target !== target || event.animationName !== ENTER_ANIMATION) return;
        target.classList.remove(ENTER_CLASS);
        target.onanimationend = null;
    };
}

/** 欄位目前的內容：輸入值、勾選、選取的選項、點亮的標籤 */
function contentOf(field) {
    const values = [...field.querySelectorAll('input, select')].map(control =>
        (control.type === 'checkbox' ? control.checked : [...(control.selectedOptions ?? [control])].map(o => o.value)));
    const marks = [...field.querySelectorAll('.active, .lf-badge')].map(mark => mark.textContent.trim());
    return JSON.stringify([values, marks]);
}

/** 先記下各欄位的內容；之後呼叫回傳的函式，內容變了的欄位各閃一下。整組改條件時用，讓人看得出改了哪幾個 */
export function watchChanges(fields) {
    const before = [...fields].map(field => [field, contentOf(field)]);
    return () => before.filter(([field, content]) => contentOf(field) !== content).forEach(([field]) => flash(field));
}

const flashing = new WeakMap();

/** 閃一下指出位置；還在閃又指到同一塊時從頭再閃，不會被前一次的計時提早熄掉 */
export function flash(target) {
    if (!target) return;
    clearTimeout(flashing.get(target));
    target.classList.remove(FLASH_CLASS);
    void target.offsetWidth;   // 先讓瀏覽器算過一次沒有類別的樣子，動畫才會重播
    target.classList.add(FLASH_CLASS);
    flashing.set(target, setTimeout(() => target.classList.remove(FLASH_CLASS), FLASH_MS));
}
