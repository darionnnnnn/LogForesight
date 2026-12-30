/**
 * 彈窗共用殼（core/ui.js 的 showDetailModal）：頁尾按鈕順序。實際執行 production 函式，只替換 DOM 與 Bootstrap。
 */
import assert from 'node:assert/strict';
import { installDom } from './mini-dom.mjs';
import { read, extract } from './load-reply-modal.mjs';

function open(options) {
    const dom = installDom();
    const make = tag => dom.newElement(tag);
    const close = make('button');
    close.textContent = '關閉';
    const footer = make('div');
    footer.appendChild(close);
    const parts = { '.modal-dialog': make('div'), '.modal-title': make('h5'), '.modal-body': make('div'), '.modal-footer': footer };
    const el = make('div');
    el.querySelector = selector => parts[selector] ?? null;
    const fakeDocument = { createElement: () => el, body: make('body'), activeElement: null, contains: () => false };
    class FakeModal { show() { } hide() { } }
    const showDetailModal = new Function('document', 'bootstrap', 'HTMLElement',
        `${extract(read('core', 'ui.js'), 'export function showDetailModal(')}\nreturn showDetailModal;`)(
        fakeDocument, { Modal: FakeModal }, class { });
    showDetailModal({ title: 't', ...options(make) });
    return footer.children.map(node => node.textContent);
}

const named = (make, text) => { const b = make('button'); b.textContent = text; return b; };

/** 執行 layout.js 的全站視窗焦點處理，回傳發送事件的函式 */
function focusHandling() {
    const dom = installDom();
    const listeners = {};
    const fakeDocument = { body: dom.newElement('body'), activeElement: null, addEventListener: (type, fn) => { listeners[type] = fn; }, querySelectorAll: () => [] };
    new Function('document', `${extract(read('core', 'layout.js'), 'function initModalFocusReturn(')}\ninitModalFocusReturn();`)(fakeDocument);
    const node = (...inside) => {
        const n = { isConnected: true, focusCount: 0, contains: x => x === n || inside.includes(x), blur() { fakeDocument.activeElement = fakeDocument.body; } };
        n.focus = () => { n.focusCount += 1; fakeDocument.activeElement = n; };
        return n;
    };
    return { fakeDocument, node, fire: (type, target) => listeners[type]({ target }) };
}

const cases = {
    // 第 90 輪 A2-2：上層關閉後，下面還開著的最上層視窗重新掛上焦點鎖，焦點回到開啟上層的按鈕
    stackedCloseRearmsLowerFocusTrap() {
        const dom = installDom();
        const listeners = {};
        const log = [];
        const lower = { contains: x => x === lower || x === opener, focus: () => log.push('lower.focus'), isConnected: true };
        const opener = { isConnected: true, contains: () => false, blur() { fakeDocument.activeElement = fakeDocument.body; }, focus() { log.push('opener.focus'); fakeDocument.activeElement = opener; } };
        const upper = { contains: () => false, focus() { } };
        const fakeDocument = {
            body: dom.newElement('body'), activeElement: null,
            addEventListener: (type, fn) => { listeners[type] = fn; },
            querySelectorAll: selector => (selector === '.modal.show' ? [lower] : [])
        };
        const bootstrap = { Modal: { getInstance: el => (el === lower ? { _focustrap: { activate: () => { log.push('activate'); fakeDocument.activeElement = lower; /* 同 Bootstrap：焦點放到下層視窗 */ }, deactivate: () => log.push('deactivate') } } : null) } };
        new Function('document', 'bootstrap', `${extract(read('core', 'layout.js'), 'function initModalFocusReturn(')}\ninitModalFocusReturn();`)(fakeDocument, bootstrap);
        fakeDocument.activeElement = opener;
        listeners['show.bs.modal']({ target: upper });
        listeners['hidden.bs.modal']({ target: upper });
        assert.ok(log.includes('activate'), '下層要重新掛焦點鎖：' + log);
        assert.equal(fakeDocument.activeElement, opener, '焦點回到開啟上層的按鈕：' + log);
    },
    // 下層的焦點鎖在上層開啟的瞬間把焦點拉回下層的 X：上層開好後要拿回來，否則 Esc 與 Enter 打到下層
    stackedDialogTakesFocusOnceShown() {
        const { fakeDocument, node, fire } = focusHandling();
        const closeOfForm = node();
        const dialog = node();
        fakeDocument.activeElement = closeOfForm;
        fire('shown.bs.modal', dialog);
        assert.equal(fakeDocument.activeElement, dialog);
    },
    focusAlreadyInsideIsLeftAlone() {
        const { fakeDocument, node, fire } = focusHandling();
        const field = node();
        const dialog = node(field);
        fakeDocument.activeElement = field;
        fire('shown.bs.modal', dialog);
        assert.equal(fakeDocument.activeElement, field);
        assert.equal(dialog.focusCount, 0);
    },
    // 詢問關掉後焦點回到開啟它的按鈕（還在下層表單裡），Esc 才會接著作用在表單上
    focusReturnsToTheFormAfterTheDialogCloses() {
        const { fakeDocument, node, fire } = focusHandling();
        const save = node();
        const dialog = node();
        fakeDocument.activeElement = save;
        fire('show.bs.modal', dialog);
        fire('shown.bs.modal', dialog);
        fire('hidden.bs.modal', dialog);
        assert.equal(fakeDocument.activeElement, save);
    },
    actionsFollowCloseInGivenOrder() {
        assert.deepEqual(open(make => ({ actions: [named(make, '次要'), named(make, '主要')] })), ['關閉', '次要', '主要']);
    },
    withoutActionsOnlyClose() {
        assert.deepEqual(open(() => ({})), ['關閉']);
    },
    // 沒有次要動作時呼叫端傳 null
    missingActionIsSkipped() {
        assert.deepEqual(open(make => ({ actions: [null, named(make, '主要')] })), ['關閉', '主要']);
    }
};

const name = process.argv[2];
if (!name) {
    console.log(Object.keys(cases).join('\n'));
    process.exit(0);
}
await cases[name]();
console.log(`PASS ${name}`);
