/**
 * 收合區與延後載入的分頁：NetIQ 節流參數的「進階」（pages/netiq.js）自動展開、
 * 問題負責與靜音頁的「不顯示設定」分頁（pages/issue-owners.js）打開時才載入。
 * 由 CollapsedSectionsBehaviorTests 以 `node collapsed-sections.behavior.mjs <案例名>` 逐案執行。
 */
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { installDom } from './mini-dom.mjs';
import { loadElements } from './load-elements.mjs';

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const pagesRoot = path.join(scriptDir, '..', '..', 'LogForesight.Web', 'wwwroot', 'js', 'pages');
const read = file => fs.readFileSync(path.join(pagesRoot, file), 'utf8').replaceAll('\r\n', '\n');

/** 取出 production 原始碼中 [from, to) 的一段 */
function slice(source, from, to) {
    const start = source.indexOf(from);
    const end = source.indexOf(to, start);
    assert(start >= 0 && end > start, `找不到 production 段落：${from}`);
    return source.slice(start, end);
}

/** NetIQ 設定表單：進階區內一個欄位、區外一個欄位，跑 production 的揭露與送出段落 */
function netiqPage({ hash = '', numbersOk = true } = {}) {
    const dom = installDom();
    const { disclosure } = loadElements(dom);
    const form = dom.newElement('form');
    const advanced = dom.newElement('div');
    const inside = dom.newElement('input');
    inside.id = 'opt-page-size';
    const outside = dom.newElement('textarea');
    outside.id = 'opt-trusted-cert';
    advanced.appendChild(inside);
    advanced.contains = node => !!advanced.find(n => n === node);
    form.append(advanced, outside);
    dom.body.appendChild(form);
    const nodes = { 'netiq-advanced': advanced, 'netiq-options-form': form, 'opt-page-size': inside, 'opt-trusted-cert': outside };
    document.getElementById = id => nodes[id] ?? null;
    const location = { hash };
    const window = { listeners: {}, addEventListener(type, handler) { this.listeners[type] = handler; } };

    const source = read('netiq.js');
    const code = slice(source, "const advanced = document.getElementById('netiq-advanced');", '\nasync function loadOptions(')
        + slice(source, "document.getElementById('netiq-options-form').addEventListener('submit'", '    const saveButton')
        + '});';
    new Function('document', 'window', 'location', 'disclosure', 'readNumberFields', code)(
        document, window, location, disclosure, () => {
            if (!numbersOk) inside.classList.add('is-invalid');
            return { ok: numbersOk, values: {} };
        });

    const toggle = form.children[0];
    assert.equal(toggle.textContent, '進階', '揭露按鈕放在進階區之前');
    return {
        form, advanced, inside, outside, location, window,
        open: () => toggle.getAttribute('aria-expanded') === 'true' && !advanced.classList.contains('d-none')
    };
}

const submit = async page => {
    for (const handler of page.form.listeners.submit) await handler({ preventDefault() { } });
};

/** 問題負責與靜音頁：跑 production 的分頁綁定與總覽載入段落 */
function issueOwnersPage() {
    const source = read('issue-owners.js');
    const loads = [];
    const tabs = [];
    const code = slice(source, 'function showHideSummary()', '\n/** 問題顯示標籤')
        + slice(source, "bindTabs(document.getElementById('issue-owner-tabs')", 'guardLoad(listContainer, load);');
    new Function('bindTabs', 'document', 'guardHideSummary', 'hideSummaryContainer', 'listContainer', 'guardLoad', 'load', code)(
        (_el, options) => tabs.push(options), { getElementById: () => ({}) },
        (_container, onChanged) => loads.push(onChanged), {}, {}, () => loads.push('list'), () => { });
    return { loads, options: tabs[0] };
}

const cases = {
    netiqStartsCollapsed() {
        const page = netiqPage();
        assert.equal(page.open(), false);
    },
    netiqHashToAdvancedFieldExpands() {
        const page = netiqPage({ hash: '#opt-page-size' });
        assert.equal(page.open(), true);
        assert.equal(page.inside.focused, true);
    },
    netiqHashChangeExpandsOnlyForAdvancedField() {
        const page = netiqPage();
        page.location.hash = '#opt-trusted-cert';
        page.window.listeners.hashchange();
        assert.equal(page.open(), false, '區外欄位不必展開');
        page.location.hash = '#opt-page-size';
        page.window.listeners.hashchange();
        assert.equal(page.open(), true);
    },
    netiqNativeInvalidExpands() {
        const page = netiqPage();
        page.advanced.listeners.invalid.forEach(h => h({ target: page.inside }));
        assert.equal(page.open(), true);
    },
    async netiqSubmitValidationExpands() {
        const ok = netiqPage();
        await submit(ok);
        assert.equal(ok.open(), false, '驗證通過不動收合狀態');
        const bad = netiqPage({ numbersOk: false });
        await submit(bad);
        assert.equal(bad.open(), true);
        assert.equal(bad.inside.focused, true);
    },
    issueOwnersSummaryLoadsOnlyWhenTabShown() {
        const { loads, options } = issueOwnersPage();
        assert.equal(options.hash, true, '連到 #hidden 要落在不顯示設定分頁');
        assert.equal(loads.length, 0);
        options.onChange('owners');
        assert.equal(loads.length, 0);
        options.onChange('hidden');
        assert.equal(loads.length, 1);
        // 在總覽裡解除：總覽與清單都重載
        loads[0]();
        assert.equal(loads.length, 3);
        assert.equal(loads[2], 'list');
    }
};

const name = process.argv[2];
if (!name) {
    console.log(Object.keys(cases).join('\n'));
} else {
    assert(cases[name], `沒有這個案例：${name}`);
    await cases[name]();
    console.log(`PASS ${name}`);
}
