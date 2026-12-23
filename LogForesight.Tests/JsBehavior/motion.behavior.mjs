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
    return { el: dom.newElement('div'), scrolled };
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
        reveal(el, true);
        assert.equal(el.classList.contains('lf-reveal'), false);
        assert.equal(el.classList.contains('d-none'), false);
        // 瀏覽器沒有這個資訊時照常加過渡
        const unknown = setup().el;
        reveal(unknown, true);
        assert.equal(unknown.classList.contains('lf-reveal'), true);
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
