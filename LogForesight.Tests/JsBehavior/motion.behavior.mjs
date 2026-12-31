/** 全站動態的程式出口（core/motion.js）：以真正的模組執行，不切函式。 */
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { installDom } from './mini-dom.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const jsRoot = path.join(here, '..', '..', 'LogForesight.Web', 'wwwroot', 'js');
const load = () => import(pathToFileURL(path.join(jsRoot, 'core', 'motion.js')).href);
const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));

/** 從頁面模組切出一個函式（含註解以外的完整本體） */
function cut(file, declaration) {
    const source = fs.readFileSync(path.join(jsRoot, ...file), 'utf8').replaceAll('\r\n', '\n');
    const start = source.indexOf(declaration);
    assert(start >= 0, `找不到 production 函式：${declaration}`);
    let depth = 0;
    for (let i = source.indexOf('{', source.indexOf(')', start)); i < source.length; i++) {
        if (source[i] === '{') depth++;
        else if (source[i] === '}' && --depth === 0) return source.slice(start, i + 1).replace(/^export /, '');
    }
    throw new Error(`未閉合 ${declaration}`);
}

/** 正式版的 renderTable 與全部展開，配上一列內容 0.2 秒後才到的資料 */
async function slowTable() {
    setup();
    const { reveal } = await load();
    act();
    const { renderTable, toggleAllTableDetails } = new Function('reveal', 'renderEmpty', 'icon', 'nameRowControls', 'bindScrollAffordance', 'makeRowActivatable',
        `${cut(['core', 'ui.js'], 'export function renderTable(')}\n${cut(['core', 'ui.js'], 'export function toggleAllTableDetails(')}\nreturn { renderTable, toggleAllTableDetails };`)(
        reveal, () => { }, () => document.createElement('svg'), () => { }, () => { }, (tr, activate) => tr.addEventListener('click', activate));
    const container = document.createElement('div');
    const draw = (options = {}) => {
        renderTable(container, { columns: [{ title: 'a', key: 'a' }], rows: [{ a: 1 }], onRowExpand: () => sleep(200), ...options });
        const tr = container.find(n => n.classList.contains('lf-row-expandable'));
        return { tr, detail: tr.nextElementSibling };
    };
    return { container, draw, toggleAllTableDetails };
}

/** 一塊收合中的區塊，高度由案例指定 */
function folded() {
    const { el } = setup();
    el.className = 'd-none';
    let height = 40;
    Object.defineProperty(el, 'offsetHeight', { get: () => height });
    el.getBoundingClientRect = () => ({ top: 0, height });
    globalThis.innerHeight = 900;
    globalThis.ResizeObserver = class { constructor(f) { this.f = f; } observe() { this.f(); } disconnect() { } };
    return { el, grow: to => { height = to; } };
}

const listeners = {};
/** 使用者在這一頁按了一下：瀏覽器帶過來的 userActivation 不算 */
const act = () => listeners.pointerdown?.();

function setup({ reduce = false } = {}) {
    const dom = installDom();
    const scrolled = [];
    globalThis.addEventListener = (type, listener) => { listeners[type] = listener; };
    globalThis.window = { matchMedia: query => ({ matches: reduce && query.includes('reduce') }), scrollTo: options => scrolled.push(options) };
    Object.defineProperty(globalThis, 'navigator', { configurable: true, value: { userActivation: { hasBeenActive: true } } });
    const el = dom.newElement('div');
    Object.defineProperty(el, 'parentElement', { configurable: true, value: { checkVisibility: () => true } });
    return { el, scrolled };
}

const tick = () => new Promise(resolve => setImmediate(resolve));

/** 一個外框裡兩組互換的欄位；外框高度依目前看得到哪一組而定 */
async function swapBox(options) {
    const { el: box } = setup(options);
    const { reveal, swap } = await load();
    globalThis.innerHeight = 900;
    const first = document.createElement('div'), second = document.createElement('div');
    second.className = 'd-none';
    box.append(first, second);
    box.checkVisibility = () => true;
    // 高度過程還掛著時，量到的是畫面上走到一半的高度
    box.getBoundingClientRect = () => ({ top: 0, height: box.classList.contains('lf-resize') ? 200 : second.classList.contains('d-none') ? 100 : 300 });
    const show = which => swap(box, () => { reveal(first, which === first); reveal(second, which === second); });
    const height = () => [box.style.getPropertyValue('--lf-resize-from'), box.style.getPropertyValue('--lf-resize-to')];
    return { box, first, second, show, height, swap, reveal };
}

const cases = {
    async scrollFollowsMotionPreference() {
        const { scrollToElement, scrollToTop } = await load();
        for (const [reduce, behavior] of [[false, 'smooth'], [true, 'auto']]) {
            const { el, scrolled } = setup({ reduce });
            scrollToElement(el, { block: 'center' });
            assert.deepEqual(el.scrolledWith, { behavior, block: 'center' });
            scrollToTop();
            assert.deepEqual(scrolled, [{ top: 0, behavior }]);
        }
        scrollToElement(null);   // 找不到目標時安靜略過
    },

    async scrollWaitsForUnfoldingTarget() {
        const { el } = setup();
        const { scrollToElement } = await load();
        let finish;
        // 骨架的循環動畫永遠不會結束，不能等它
        el.getAnimations = () => [{ transitionProperty: 'height', finished: new Promise(done => { finish = done; }) }, { animationName: 'lf-skeleton-shimmer', finished: new Promise(() => { }) }];
        scrollToElement(el);
        await tick();
        assert.equal(el.scrolledWith, undefined, '展開途中先不捲');
        finish();
        await tick();
        assert.deepEqual(el.scrolledWith, { behavior: 'smooth', block: 'start' });
    },

    async revealSwitchesImmediately() {
        const { el } = setup();
        const { reveal } = await load();
        act();
        reveal(el, false);
        assert.equal(el.classList.contains('d-none'), true);
        assert.equal(el.classList.contains('lf-reveal'), true);
        reveal(el, true);
        assert.equal(el.classList.contains('d-none'), false);
        reveal(null, true);
    },

    async revealHasNoTransitionBeforeUserActs() {
        const { el } = setup();
        const { reveal } = await load();
        reveal(el, false);
        assert.equal(el.classList.contains('lf-reveal'), false, '從別頁點連結進來，還沒操作過這一頁');
        assert.equal(el.classList.contains('d-none'), true);
        act();
        reveal(el, true);
        assert.equal(el.classList.contains('lf-reveal'), true);
    },

    async revealSkipsWhenNothingChangesOrContainerHidden() {
        const { el } = setup();
        const { reveal } = await load();
        act();
        reveal(el, true);
        assert.equal(el.classList.contains('lf-reveal'), false, '狀態沒變就不掛過渡');
        // 開視窗前先擺好欄位：容器還沒顯示，直接到位
        Object.defineProperty(el, 'parentElement', { configurable: true, value: { checkVisibility: () => false } });
        reveal(el, false);
        assert.equal(el.classList.contains('d-none'), true);
        assert.equal(el.classList.contains('lf-reveal'), false);
        // 組視窗內容時元素還沒掛上去：過渡不會發生，掛了類別就會留到視窗打開才演
        const { el: detached } = setup();
        Object.defineProperty(detached, 'parentElement', { configurable: true, value: null });
        reveal(detached, false);
        assert.equal(detached.classList.contains('lf-reveal'), false);
    },

    async revealClassLeavesAfterTransition() {
        const { el } = setup();
        const { reveal } = await load();
        act();
        const runs = [];
        el.getAnimations = () => [{ transitionProperty: 'height', finished: new Promise((done, cancel) => runs.push({ done, cancel })) }];
        reveal(el, false);
        reveal(el, true);
        runs[0].cancel();   // 中途反向：前一次被取消，但這一次還在跑
        await tick();
        assert.equal(el.classList.contains('lf-reveal'), true, '只認最近一次');
        runs[1].cancel();   // 視窗在途中關掉也算結束，下次打開不會再演一次
        await tick();
        assert.equal(el.classList.contains('lf-reveal'), false);
    },

    // 表格列連按三次、前兩次的過程被取代：箭頭、aria-expanded、列的狀態類別與實際展開要一致，過程用的類別不能殘留
    async tripleClickLeavesNoStaleClass() {
        const { draw } = await slowTable();
        const { tr, detail } = draw({ onRowExpand: undefined, rowDetail: () => document.createElement('div') });
        const runs = [];
        detail.getAnimations = () => [{ transitionProperty: 'height', finished: new Promise(done => runs.push(done)) }];
        for (let i = 0; i < 3; i++) {
            tr.click();
            const open = i % 2 === 0;
            assert.equal(tr.getAttribute('aria-expanded'), String(open));
            assert.equal(tr.classList.contains('lf-row-open'), open, '箭頭的方向由這個類別決定，收合時要拿掉');
            assert.equal(detail.classList.contains('d-none'), !open);
        }
        assert.equal(runs.length, 3, '三次都走過程');
        runs.forEach(done => done());
        await tick();
        assert.equal(tr.getAttribute('aria-expanded'), 'true');
        assert.equal(tr.classList.contains('lf-row-open'), true, '箭頭的方向由這個類別決定');
        assert.equal(tr.find(n => n.classList.contains('lf-row-caret')) !== null, true);
        assert.equal(detail.className, 'lf-row-detail');
    },

    // 第一次查失敗、收起再打開：重查由 onRowToggle 發出，一樣等內容到了才展開
    async reopenAfterFailureWaitsForRetry() {
        const { draw } = await slowTable();
        let attempts = 0, inFlight = null, loaded = false;
        const load = () => inFlight ??= sleep(++attempts === 1 ? 20 : 120)
            .then(() => { loaded = attempts > 1; })
            .finally(() => { inFlight = null; });
        const { tr, detail } = draw({ onRowExpand: () => load(), onRowToggle: (_row, open) => open && !loaded ? load() : null });
        tr.click();
        await sleep(60);
        tr.click();
        tr.click();
        assert.equal(attempts, 2);
        assert.equal(tr.getAttribute('aria-expanded'), 'true');
        assert.equal(detail.classList.contains('d-none'), true, '重查還沒回來');
        await sleep(160);
        assert.equal(detail.classList.contains('d-none'), false);
    },

    // 換一組欄位：兩組一次到位、不各自收放，新出現的淡入，只有外框的高度有過程
    async swapRevealsAtOnce() {
        const { box, first, second, show, height } = await swapBox();
        act();
        show(second);
        assert.equal(first.className, 'd-none', '舊的直接收掉，沒有過程');
        assert.equal(second.classList.contains('d-none'), false);
        assert.equal(second.classList.contains('lf-reveal'), false, '新的一次到位');
        assert.equal(second.classList.contains('lf-enter'), true, '新的淡入');
        assert.equal(box.classList.contains('lf-resize'), true);
        assert.deepEqual(height(), ['100px', '300px']);
    },

    async swapHasNoTransitionWithReducedMotion() {
        const { box, first, second, show } = await swapBox({ reduce: true });
        act();
        show(second);
        assert.equal(first.className, 'd-none');
        assert.equal(second.className, '', '不淡入、不掛過渡');
        assert.equal(box.classList.contains('lf-resize'), false);
    },

    // 進頁套用現值、開視窗前先擺好欄位：直接到位
    async swapSkipsBeforeUserActsOrWhileHidden() {
        const { box, first, second, show } = await swapBox();
        show(second);
        assert.equal(first.className, 'd-none');
        assert.equal(second.className, '', '使用者還沒操作過');
        assert.equal(box.classList.contains('lf-resize'), false);
        act();
        box.checkVisibility = () => false;
        show(first);
        assert.equal(first.className, '', '外框沒顯示');
        assert.equal(second.className, 'd-none');
        assert.equal(box.classList.contains('lf-resize'), false);
    },

    // 常駐說明收起時字要留著：先清掉的話沒有東西可以收，下面會直接跳上來
    async hintKeepsTextWhileHiding() {
        const { el } = folded();
        const { setHint } = await load();
        setHint(el, '要先填位址');
        assert.equal(el.textContent, '要先填位址');
        assert.equal(el.classList.contains('d-none'), false);
        setHint(el, '');
        assert.equal(el.textContent, '要先填位址', '收起中字還在');
        assert.equal(el.classList.contains('d-none'), true);
    },

    // 連續切換：最後一次說了算；上一段高度過程晚到的 cancel 不得拿掉新的那一段
    async swapRepeatedlyKeepsLastState() {
        const { box, first, second, show, height, swap, reveal } = await swapBox();
        act();
        show(second);
        show(first);
        assert.deepEqual(height(), ['200px', '100px'], '從畫面上走到一半的高度接著走到新內容的高度');
        show(second);
        assert.equal(first.classList.contains('d-none'), true);
        assert.equal(second.classList.contains('d-none'), false);
        box.getAnimations = () => [{ animationName: 'lf-resize', playState: 'running' }];
        box.onanimationcancel({ target: box });
        assert.equal(box.classList.contains('lf-resize'), true);
        box.getAnimations = () => [];
        box.onanimationend({ target: box });
        assert.equal(box.classList.contains('lf-resize'), false);
        // 包在另一次 swap 裡：併進外層，只做一段高度過程
        swap(box, () => { show(first); assert.equal(box.classList.contains('lf-resize'), false, '裡層不自己做過程'); });
        assert.equal(box.classList.contains('lf-resize'), true);
        // swap 結束後的 reveal 照常有過程
        reveal(first, false);
        assert.equal(first.classList.contains('lf-reveal'), true);
    },

    // 規則視窗換監看條件：三組門檻欄位與預覽、旁邊的門檻值一次換完
    async prtgRuleConditionSwapsAtOnce() {
        const { el: box } = setup();
        const { reveal, swap } = await load();
        act();
        globalThis.innerHeight = 900;
        const nodes = {};
        for (const id of ['rule-prtg-sensor-category', 'rule-prtg-code', 'rule-prtg-disk-trend-fields', 'rule-prtg-value-trend-fields',
            'rule-prtg-trend-preview-container', 'rule-match-prtg-threshold', 'rule-disk-preview-description', 'rule-prtg-vtrend-target-unit']) {
            const node = nodes[id] = document.createElement('div');
            if (id.endsWith('-fields') || id.endsWith('-container')) node.className = 'd-none';
            Object.defineProperty(node, 'parentElement', { configurable: true, value: { checkVisibility: () => true } });
        }
        nodes['rule-prtg-condition-box'] = box;
        box.checkVisibility = () => true;
        // 磁碟趨勢的門檻欄位比較高：換之前量的要是舊內容、換之後量的要是新內容
        box.getBoundingClientRect = () => ({ top: 0, height: nodes['rule-prtg-trend-preview-container'].classList.contains('d-none') ? 0
            : nodes['rule-prtg-disk-trend-fields'].classList.contains('d-none') ? 400 : 422 });
        const apply = new Function('document', 'reveal', 'swap',
            `${cut(['pages', 'rules.js'], 'function isTrendRuleCode(')}\n${cut(['pages', 'rules.js'], 'function applyPrtgSensorCategoryLock(')}\nreturn applyPrtgSensorCategoryLock;`)(
            { getElementById: id => nodes[id] ?? null }, reveal, swap);
        nodes['rule-prtg-code'].value = 'disk_free_trend';
        apply();
        for (const [id, hidden] of [['rule-prtg-disk-trend-fields', false], ['rule-prtg-value-trend-fields', true],
            ['rule-prtg-trend-preview-container', false], ['rule-match-prtg-threshold', true]]) {
            assert.equal(nodes[id].classList.contains('d-none'), hidden, id);
            assert.equal(nodes[id].classList.contains('lf-reveal'), false, `${id} 不各自收放`);
        }
        assert.equal(box.classList.contains('lf-resize'), true, '只有外框做高度過程');
        assert.equal(box.style.getPropertyValue('--lf-resize-to'), '422px', '終點是換完的內容');
        assert.equal(nodes['rule-disk-preview-description'].textContent, '', '預覽說明由 view 決定，不在這裡改寫');
        nodes['rule-prtg-code'].value = 'memory_used_trend';
        apply();
        assert.deepEqual([box.style.getPropertyValue('--lf-resize-from'), box.style.getPropertyValue('--lf-resize-to')], ['422px', '400px'], '起點是舊內容的高度');
    },

    // 表格列沒有負責高度的那一層（不是 renderTable 建的）也要能展開
    async rowWithoutFoldStillOpens() {
        setup();
        const { reveal } = await load();
        act();
        const row = document.createElement('tr');
        document.createElement('tbody').appendChild(row);
        row.className = 'd-none';
        reveal(row, true);
        await tick();
        assert.equal(row.className, '');
    },

    // 內容遠高於畫面：過程只做到看得到的高度，做完拿掉上限換成完整高度
    async tallContentIsCappedOnlyDuringTransition() {
        const { el } = setup();
        const { reveal } = await load();
        act();
        globalThis.innerHeight = 900;
        el.scrollHeight = 2000;
        el.getBoundingClientRect = () => ({ top: 200 });
        const runs = [];
        el.getAnimations = () => [{ transitionProperty: 'height', finished: new Promise(done => runs.push(done)) }];
        for (const show of [false, true]) {
            reveal(el, show);
            assert.equal(el.classList.contains('lf-reveal--capped'), true, show ? '展開' : '收合');
            assert.equal(el.style.getPropertyValue('--lf-reveal-cap'), '780px');
            assert.equal(el.classList.contains('d-none'), !show, '狀態當下就切換');
            assert.equal(el.classList.contains('lf-reveal-hold'), false, '暫停過渡只在縮到上限的那一下');
            runs.at(-1)();
            await tick();
            assert.equal(el.classList.contains('lf-reveal--capped'), false);
        }
    },

    // 內容很快就到：等到了才展開，只長高一次
    async fastContentGrowsOnce() {
        const { el, grow } = folded();
        const { reveal } = await load();
        act();
        reveal(el, true, { ready: sleep(100).then(() => grow(300)) });
        assert.equal(el.classList.contains('d-none'), true, '內容還沒到先不展開');
        await sleep(160);
        assert.equal(el.classList.contains('d-none'), false);
        await sleep(200);
        assert.equal(el.classList.contains('lf-resize'), false, '不可再長高第二次');
    },

    // 內容超過 0.3 秒：先展開載入中的樣子，到了再平順長高
    async slowContentShowsLoadingThenGrows() {
        const { el, grow } = folded();
        const { reveal } = await load();
        act();
        reveal(el, true, { ready: sleep(600).then(() => grow(300)) });
        await sleep(380);
        assert.equal(el.classList.contains('d-none'), false, '超過 0.3 秒要先展開載入中的樣子');
        await sleep(320);
        assert.equal(el.classList.contains('lf-resize'), true);
        assert.equal(el.style.getPropertyValue('--lf-resize-from'), '40px');
        assert.equal(el.style.getPropertyValue('--lf-resize-to'), '300px');
    },

    // 等內容時反悔：內容到了也不展開
    async pressAgainWhileWaitingCancels() {
        const { el } = folded();
        const { reveal } = await load();
        act();
        reveal(el, true, { ready: sleep(100) });
        reveal(el, false);
        await sleep(400);
        assert.equal(el.classList.contains('d-none'), true);
    },

    // 全部展開一次到位，不等內容
    async expandAllOpensImmediately() {
        const { container, draw, toggleAllTableDetails } = await slowTable();
        const { tr, detail } = draw();
        container.querySelectorAll = () => [tr];
        toggleAllTableDetails(container, true);
        assert.equal(detail.classList.contains('d-none'), false);
        assert.equal(detail.classList.contains('lf-reveal'), false);
    },

    // ?order= 定位：列立刻是打開的，接著捲過去才停得準
    async orderLinkOpensImmediately() {
        const { draw } = await slowTable();
        const { tr, detail } = draw();
        const expandOrderRow = new Function('orderRowEl', `${cut(['pages', 'handler-detail.js'], 'function expandOrderRow(')}\nreturn expandOrderRow;`)(() => tr);
        detail.querySelector = () => null;
        expandOrderRow(1);
        assert.equal(tr.getAttribute('aria-expanded'), 'true');
        assert.equal(detail.classList.contains('d-none'), false);
    },

    // 回覆後就地重畫：先前展開的列在新表格上立刻打開，捲動位置才回得去
    async redrawAfterReplyOpensImmediately() {
        const { draw } = await slowTable();
        let current = draw();
        const expandOrderRow = new Function('orderRowEl', `${cut(['pages', 'handler-detail.js'], 'function expandOrderRow(')}\nreturn expandOrderRow;`)(() => current.tr);
        current.tr.click();
        assert.equal(current.detail.classList.contains('d-none'), true, '使用者點的那一次要等內容');
        current = draw();
        current.detail.querySelector = () => null;
        expandOrderRow(1);
        assert.equal(current.detail.classList.contains('d-none'), false);
    },

    // 帶鍵的表格重畫：記住的列直接是打開的，不重演展開，也不當成使用者這一次的操作
    async redrawKeepsRememberedRowsOpen() {
        const { draw } = await slowTable();
        const toggled = [];
        const { tr, detail } = draw({ rowKey: row => row.a, expandedKeys: new Set([1]), onRowToggle: (_row, open) => toggled.push(open) });
        assert.equal(tr.getAttribute('aria-expanded'), 'true');
        assert.equal(detail.classList.contains('d-none'), false);
        assert.equal(detail.classList.contains('lf-reveal'), false);
        assert.deepEqual(toggled, []);
    },

    async enterPlaysOnce() {
        const { fadeIn } = await load();
        const { el } = setup();
        fadeIn(el);
        assert.equal(el.classList.contains('lf-enter'), true);
        el.onanimationend({ target: {}, animationName: 'lf-fade-in' });
        assert.equal(el.classList.contains('lf-enter'), true, '骨架自己的淡入不算');
        el.onanimationend({ target: el, animationName: 'lf-fade-in' });
        assert.equal(el.classList.contains('lf-enter'), false);
        fadeIn(null);
    },

    async watchChangesFlashesOnlyChangedFields() {
        const { watchChanges } = await load();
        const field = (controls, marks = []) => {
            const { el } = setup();
            el.querySelectorAll = selector => (selector.startsWith('input') ? controls : marks);
            return el;
        };
        const date = { value: '2026-12-01' };
        const box = { type: 'checkbox', value: 'on', checked: false };
        const several = { value: 'a', selectedOptions: [{ value: 'a' }] };
        const chips = [{ textContent: '高' }];
        const fields = [field([date]), field([box]), field([several]), field([], chips), field([{ value: 'disk' }])];
        const real = globalThis.setTimeout;
        globalThis.setTimeout = () => 0;
        const flashed = () => fields.map(f => f.classList.contains('lf-focus-flash'));
        try {
            const flashChanges = watchChanges(fields);
            flashChanges();
            assert.deepEqual(flashed(), [false, false, false, false, false], '沒變就不閃');
            date.value = '2026-12-14';
            box.checked = true;
            several.selectedOptions.push({ value: 'b' });   // 複選的 value 只有第一個
            chips.push({ textContent: '中' });
            flashChanges();
            assert.deepEqual(flashed(), [true, true, true, true, false]);
        } finally { globalThis.setTimeout = real; }
    },

    async flashRemovesItself() {
        const { flash } = await load();
        const { el } = setup();
        const real = globalThis.setTimeout;
        let later = null;
        globalThis.setTimeout = (fn, ms) => { later = { fn, ms }; };
        try { flash(el); } finally { globalThis.setTimeout = real; }
        assert.equal(el.classList.contains('lf-focus-flash'), true);
        assert.equal(later.ms, 1500);
        later.fn();
        assert.equal(el.classList.contains('lf-focus-flash'), false);
    }
};

const name = process.argv[2];
if (!name) { Object.keys(cases).forEach(key => console.log(key)); process.exit(0); }
if (!cases[name]) { console.error(`未知案例 ${name}`); process.exit(2); }
await cases[name]();
console.log(`PASS ${name}`);
