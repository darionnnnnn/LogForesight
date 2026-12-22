/**
 * 交辦單頁的處理歷程（work-order-detail.js 的 renderTimeline：先列最近 10 筆）與觀察中成員的再發生文字（observedRecurText）。
 * 以 extractFunction 切出 production 函式本體，只替換外部相依。
 * 由 WorkOrderHistoryBehaviorTests 以 `node work-order-history.behavior.mjs <案例名>` 逐案執行。
 */
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { installDom } from './mini-dom.mjs';
import { loadElements } from './load-elements.mjs';

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const webRoot = path.resolve(scriptDir, '..', '..', 'LogForesight.Web', 'wwwroot');
const read = (...parts) => fs.readFileSync(path.join(webRoot, ...parts), 'utf8').replaceAll('\r\n', '\n').replace(/^\uFEFF/, '');
const source = read('js', 'pages', 'work-order-detail.js');

function extractFunction(declaration) {
    const start = source.indexOf(declaration);
    assert(start >= 0, `找不到 production 函式：${declaration}`);
    const open = source.indexOf('{', source.indexOf(')', start));
    let depth = 0;
    for (let i = open; i < source.length; i++) {
        if (source[i] === '{') depth++;
        else if (source[i] === '}' && --depth === 0) return source.slice(start, i + 1);
    }
    throw new Error(`production 函式未閉合：${declaration}`);
}

function renderHistory(count) {
    const dom = installDom();
    const { roleText } = loadElements(dom);
    const timelineContainer = document.createElement('div');
    const events = Array.from({ length: count }, (_, i) => ({
        createdAt: `2026-12-${String(i + 1).padStart(2, '0')}T08:00:00`, actorName: `人${i + 1}`, actionText: '回覆', memberDelta: 0
    }));
    const stubs = {
        document,
        timelineContainer,
        roleText,
        statusBadge: () => document.createElement('span'),
        formatDateTime: v => v,
        eventNoteText: v => v,
        renderEmpty: () => {},
        button: (label, { onClick } = {}) => {
            const b = document.createElement('button');
            b.textContent = label;
            b.addEventListener('click', onClick);
            return b;
        }
    };
    const names = Object.keys(stubs);
    const preview = /^const TIMELINE_PREVIEW = .*;$/m.exec(source)?.[0] ?? '';
    const render = new Function(...names, `${preview}\n${extractFunction('function renderTimeline(')}\nreturn renderTimeline;`)(...names.map(n => stubs[n]));
    render(events);
    const find = predicate => { const out = []; timelineContainer.find(n => { if (predicate(n)) out.push(n); return false; }); return out; };
    return {
        items: () => find(n => n.classList?.contains('list-group-item')),
        buttons: () => find(n => n.tagName?.toLowerCase() === 'button'),
        lists: () => find(n => n.classList?.contains('lf-history-list'))
    };
}

const observedRecurText = new Function(`${extractFunction('function observedRecurText(')}\nreturn observedRecurText;`)();

const cases = {
    noHistoryHasNoButton() {
        const view = renderHistory(0);
        assert.equal(view.items().length, 0);
        assert.equal(view.buttons().length, 0);
    },
    tenAreAllShown() {
        const view = renderHistory(10);
        assert.equal(view.items().filter(n => !n.hidden).length, 10);
        assert.equal(view.buttons().length, 0);
    },
    elevenShowsLatestTenThenAll() {
        const view = renderHistory(11);
        assert.equal(view.items().length, 11, '全部都在 DOM 裡（列印用）');
        const hidden = view.items().filter(n => n.hidden);
        assert.equal(hidden.length, 1);
        assert.ok(hidden[0].textContent.includes('2026-12-01'), '收起的是最舊那筆');
        const [more] = view.buttons();
        assert.equal(more.textContent, '顯示更早的 1 筆');
        more.click();
        assert.equal(view.items().filter(n => n.hidden).length, 0);
        assert.equal(view.buttons().length, 0);
    },
    // 列印時收起的筆數一律印出、按鈕不印；只在列印媒體生效，所以列印後自然還原
    printShowsEverythingOnlyInPrint() {
        const view = renderHistory(11);
        assert.equal(view.lists().length, 1);
        const css = read('css', 'components.css');
        const print = /@media print\s*\{\s*\.lf-kpi-grid > \[hidden\],[^{]*\.lf-history-list > \[hidden\]\s*\{\s*display:\s*block !important;/;
        assert.ok(print.test(css), '列印樣式要把收起的歷程印出');
    },
    recurTextsDiffer() {
        assert.equal(observedRecurText(null), '觀察期間沒有收到紀錄，無法判斷是否再發生');
        assert.equal(observedRecurText(undefined), '觀察期間沒有收到紀錄，無法判斷是否再發生');
        assert.equal(observedRecurText(0), '沒有再發生');
        assert.equal(observedRecurText(2), '觀察期間再發生 2 天');
    }
};

const name = process.argv[2];
if (!name) { Object.keys(cases).forEach(key => console.log(key)); process.exit(0); }
assert(cases[name], `未知的案例：${name}`);
await cases[name]();
console.log(`PASS ${name}`);
