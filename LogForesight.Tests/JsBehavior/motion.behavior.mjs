/** 全站動態的程式出口（core/motion.js）：以真正的模組執行，不切函式。 */
import assert from 'node:assert/strict';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { installDom } from './mini-dom.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const load = () => import(pathToFileURL(path.join(here, '..', '..', 'LogForesight.Web', 'wwwroot', 'js', 'core', 'motion.js')).href);

function setup({ reduce = false, active } = {}) {
    const dom = installDom();
    const scrolled = [];
    globalThis.window = { matchMedia: query => ({ matches: reduce && query.includes('reduce') }), scrollTo: options => scrolled.push(options) };
    Object.defineProperty(globalThis, 'navigator', { configurable: true, value: active === undefined ? {} : { userActivation: { hasBeenActive: active } } });
    const el = dom.newElement('div');
    Object.defineProperty(el, 'parentElement', { configurable: true, value: { checkVisibility: () => true } });
    return { el, scrolled };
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

    async revealSwitchesImmediately() {
        const { reveal } = await load();
        const { el } = setup({ active: true });
        reveal(el, false);
        assert.equal(el.classList.contains('d-none'), true);
        assert.equal(el.classList.contains('lf-reveal'), true);
        reveal(el, true);
        assert.equal(el.classList.contains('d-none'), false);
        reveal(null, true);
    },

    async revealHasNoTransitionBeforeUserActs() {
        const { reveal } = await load();
        const { el } = setup({ active: false });
        reveal(el, false);
        assert.equal(el.classList.contains('lf-reveal'), false);
        assert.equal(el.classList.contains('d-none'), true);
        // 瀏覽器沒有這個資訊時照常加過渡
        const unknown = setup().el;
        reveal(unknown, false);
        assert.equal(unknown.classList.contains('lf-reveal'), true);
    },

    async revealSkipsWhenNothingChangesOrContainerHidden() {
        const { reveal } = await load();
        const { el } = setup({ active: true });
        reveal(el, true);
        assert.equal(el.classList.contains('lf-reveal'), false, '狀態沒變就不掛過渡');
        // 開視窗前先擺好欄位：容器還沒顯示，直接到位
        Object.defineProperty(el, 'parentElement', { configurable: true, value: { checkVisibility: () => false } });
        reveal(el, false);
        assert.equal(el.classList.contains('d-none'), true);
        assert.equal(el.classList.contains('lf-reveal'), false);
        // 組視窗內容時元素還沒掛上去：過渡不會發生，掛了類別就會留到視窗打開才演
        const { el: detached } = setup({ active: true });
        Object.defineProperty(detached, 'parentElement', { configurable: true, value: null });
        reveal(detached, false);
        assert.equal(detached.classList.contains('lf-reveal'), false);
    },

    async revealClassLeavesAfterTransition() {
        const { reveal } = await load();
        const { el } = setup({ active: true });
        reveal(el, false);
        el.ontransitionend({ target: {}, propertyName: 'opacity' });
        el.ontransitionend({ target: el, propertyName: 'height' });
        assert.equal(el.classList.contains('lf-reveal'), true, '子元素或其他屬性結束不算');
        el.ontransitionend({ target: el, propertyName: 'opacity' });
        assert.equal(el.classList.contains('lf-reveal'), false);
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
