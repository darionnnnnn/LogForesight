/** 全站動態的程式出口（core/motion.js）：以真正的模組執行，不切函式。 */
import assert from 'node:assert/strict';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { installDom } from './mini-dom.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const load = () => import(pathToFileURL(path.join(here, '..', '..', 'LogForesight.Web', 'wwwroot', 'js', 'core', 'motion.js')).href);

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

    // 連按三次、前兩次的過程被取代：最後的狀態與類別要一致，過程用的類別不能殘留
    async tripleClickLeavesNoStaleClass() {
        const { el } = setup();
        const { reveal } = await load();
        act();
        const runs = [];
        el.getAnimations = () => [{ transitionProperty: 'height', finished: new Promise(done => runs.push(done)) }];
        reveal(el, false);
        reveal(el, true);
        reveal(el, false);
        runs.forEach(done => done());
        await tick();
        assert.equal(el.className, 'd-none');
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
