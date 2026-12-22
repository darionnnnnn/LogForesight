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

const cases = {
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
