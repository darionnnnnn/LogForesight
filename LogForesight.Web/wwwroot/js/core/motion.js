/**
 * 全站動態的程式出口（docs/DESIGN-SYSTEM.md §4 動態）。
 *
 * 節奏與緩動只寫在 base.css 的 --lf-motion-*；這裡只負責「什麼時候動」：
 *   - scrollToElement／scrollToTop：捲到定點，減少動態時直接到位
 *   - reveal：使用者操作讓某一塊出現或消失；transitionsDone：等它的過程跑完
 *   - swap：同一個位置換一組內容，一次換完、只有外框的高度有過程
 *   - fadeIn：剛換上的內容淡入
 *   - flash：指出剛才定位到、或剛被改動的那一塊
 */

const REVEAL_CLASS = 'lf-reveal';
const CAPPED_CLASS = 'lf-reveal--capped';
const HOLD_CLASS = 'lf-reveal-hold';
const RESIZE_CLASS = 'lf-resize';
/** 展開前最多等內容多久：超過就先展開載入中的樣子 */
const CONTENT_WAIT_MS = 300;
const ENTER_CLASS = 'lf-enter';
const ENTER_ANIMATION = 'lf-fade-in';
const FLASH_CLASS = 'lf-focus-flash';
const FLASH_MS = 1500;

export function prefersReducedMotion() {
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
 * ready：內容要另外查時傳入查詢的 Promise，內容到了才展開（最多等 CONTENT_WAIT_MS），只長高一次。
 * instant：程式自己打開的（重畫後恢復、網址定位、全部展開）不等也不過渡，接著捲動才停得準。
 */
export function reveal(target, show, { ready = null, instant = false } = {}) {
    if (!target) return;
    if (swapping && show && target.classList.contains('d-none')) swapping.push(target);
    if (instant || swapping) {
        waiting.delete(target);
        turns.set(target, {});
        target.classList.remove(REVEAL_CLASS, CAPPED_CLASS);
        foldOf(target).classList.remove(RESIZE_CLASS);
        target.classList.toggle('d-none', !show);
        return;
    }
    if (waiting.has(target)) {
        // 還藏著＝內容還沒到：再按一次就是反悔。已經被別處直接打開的話照一般流程走
        if (target.classList.contains('d-none')) {
            if (!show) { waiting.delete(target); turns.set(target, {}); }
            return;
        }
        waiting.delete(target);
    }
    if (target.classList.contains('d-none') === !show) return;
    const container = target.parentElement;
    // 疊在同一格的幾塊（.lf-stack）高度由最高的那一塊決定，換哪一塊外框都不變：只淡入，不做高度過程
    if (container?.classList?.contains('lf-stack')) {
        target.classList.toggle('d-none', !show);
        if (show && userHasActed()) fadeIn(target);
        return;
    }
    const moves = userHasActed() && container && container.checkVisibility?.() !== false;
    if (!moves) target.classList.toggle('d-none', !show);
    else if (show && ready) animateWhenReady(target, ready);
    else animate(target, show);
}

/** 換常駐說明的文字，沒有內容就收起。收起時留著字：先清掉的話沒有東西可以收，下面會直接跳上來 */
export function setHint(el, text) {
    if (!el) return;
    if (text) el.textContent = text;
    reveal(el, Boolean(text));
}

/** 進行中的 swap 裡新出現的區塊；不在 swap 裡是 null */
let swapping = null;

/**
 * 同一處換一組內容（切模式、切頁籤、換步驟）：change 裡的 reveal 一次到位，新出現的淡入，
 * 外框的高度從原本的平順變到新的。舊的慢慢收、新的慢慢長會讓兩組同時出現在畫面上，下面的欄位先撐開再彈回。
 * container 是只包住會換的內容的一般區塊（class="lf-swap"）：過程要改它的高度，拿 flex、grid、.row 來當欄位會散開。
 * 巢狀呼叫併進外層那一次——裡層自己做過程的話，外層量到的是還沒長完的高度。
 */
export function swap(container, change) {
    if (swapping) return change();
    const moves = userHasActed() && !prefersReducedMotion() && !!container && container.checkVisibility?.() !== false;
    // 上一次的過程還沒跑完就又換：從畫面上現在的高度接著走；量完拿掉類別，change 之後量到的才是新內容的高度
    const before = moves ? container.getBoundingClientRect().height : 0;
    if (moves) container.classList.remove(RESIZE_CLASS);
    const shown = swapping = [];
    try {
        return change();
    } finally {
        swapping = null;
        if (moves) {
            grow(container, before);
            shown.forEach(fadeIn);
        }
    }
}

/** 內容還在路上的區塊：畫面上還藏著，開合狀態以呼叫端的 aria-expanded 為準 */
const waiting = new WeakSet();

function animateWhenReady(target, ready) {
    const fold = foldOf(target);
    let turn = {}, timedOut = false, shownHeight = 0, watch = null;
    turns.set(target, turn);
    waiting.add(target);
    const open = () => {
        waiting.delete(target);
        if (target.classList.contains('d-none')) turn = animate(target, true);
    };
    const timer = setTimeout(() => {
        if (turns.get(target) !== turn) return;
        timedOut = true;
        open();
        // 記住內容換上之前畫面上的高度，換上時從這個高度長上去
        watch = new ResizeObserver(() => { shownHeight = fold.offsetHeight; });
        watch.observe(fold);
    }, CONTENT_WAIT_MS);
    const arrive = () => {
        clearTimeout(timer);
        watch?.disconnect();
        if (turns.get(target) !== turn) return;   // 已經反悔、收起或重新開過
        if (!timedOut) open();
        else if (shownHeight && !target.classList.contains('d-none')) {
            target.classList.remove(REVEAL_CLASS, CAPPED_CLASS);
            grow(fold, shownHeight);
        }
    };
    ready.then(arrive, arrive);
}

/** 內容換上後高度自己變了：從 from 平順長到現在的高度 */
function grow(box, from) {
    const room = visibleRoom(box);
    const start = Math.min(from, room), end = Math.min(box.getBoundingClientRect().height, room);
    if (Math.abs(end - start) < 2) return;
    box.style.setProperty('--lf-resize-from', `${start}px`);
    box.style.setProperty('--lf-resize-to', `${end}px`);
    box.classList.add(RESIZE_CLASS);
    box.onanimationend = box.onanimationcancel = event => {
        // 上一段被取代時的 cancel 事件晚一格才到：新的一段還在跑就不能把類別拿掉
        if (event.target !== box || box.getAnimations?.().some(a => a.animationName === 'lf-resize' && a.playState !== 'finished')) return;
        box.classList.remove(RESIZE_CLASS);
    };
}

/** 實際做過程的那一塊：表格列本身不能過渡高度，展開列動的是儲存格裡負責高度的那一層 */
const foldOf = target => (target.tagName === 'TR' && target.querySelector('.lf-row-detail__fold')) || target;

/** 看得到的高度之外多留的部分，免得過程剛好切在畫面下緣；畫面下方所剩不多時至少動這麼高 */
const CAP_MARGIN = 80;
const CAP_MIN = 160;

const visibleRoom = box => Math.max(CAP_MIN, innerHeight - box.getBoundingClientRect().top) + CAP_MARGIN;

/**
 * 內容比看得到的範圍高很多時，只對看得到的高度做過程：整段高度一起動，單格移動太遠，看起來是一下子冒出來。
 * 回傳是否設了上限。
 */
function capHeight(target, fold) {
    if (!(fold.scrollHeight > CAP_MIN + CAP_MARGIN)) return false;
    const room = visibleRoom(fold);
    if (fold.scrollHeight <= room) return false;
    target.style.setProperty('--lf-reveal-cap', `${Math.round(room)}px`);
    target.classList.add(CAPPED_CLASS);
    return true;
}

function animate(target, show) {
    const turn = {};
    // 前一次還沒跑完就反向：沿用它的高度上限。重量一次要先切換顯示，會把過程打回端點
    const reversing = target.classList.contains(REVEAL_CLASS);
    turns.set(target, turn);
    foldOf(target).classList.remove(RESIZE_CLASS);   // 動畫的高度蓋過過渡，留著就收不起來
    let snap = false;
    if (!reversing) {
        if (show) target.classList.remove('d-none');   // 要顯示著才量得到高度
        const capped = capHeight(target, foldOf(target));
        if (show) {
            target.classList.add('d-none');
            void target.offsetWidth;
        } else snap = capped;
    }
    if (snap) {
        // 收合前先瞬間縮到看得到的高度，過程才不會從完整高度起跑
        target.classList.add(HOLD_CLASS, REVEAL_CLASS);
        void target.offsetWidth;
        target.classList.remove(HOLD_CLASS);
    } else target.classList.add(REVEAL_CLASS);
    target.classList.toggle('d-none', !show);
    transitionsDone(target).then(() => { if (turns.get(target) === turn) target.classList.remove(REVEAL_CLASS, CAPPED_CLASS); });
    return turn;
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
