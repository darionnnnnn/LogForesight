/**
 * 把整支頁面模組（pages/*.js）載進 mini-dom 執行：拿掉 import／export，匯入的名稱全部由呼叫端注入。
 * 按鈕、勾選清單、guardLoad、withBusy、狀態提示、序號守門用 production 版本；
 * 其餘（API、表格、分頁籤…）是替身。getElementById 對沒見過的 id 補一個空節點。
 */
import assert from 'node:assert/strict';
import { installDom } from './mini-dom.mjs';
import { loadElements, loadButton, motion } from './load-elements.mjs';
import { read, extract, all, fire } from './load-reply-modal.mjs';

export { all, fire };
export const settle = async () => { for (let i = 0; i < 5; i++) await new Promise(r => setImmediate(r)); };
export const textOf = n => all(n).map(x => x._text).filter(Boolean).join('');

const IMPORT = /^import\s*\{([^}]*)\}\s*from\s*'[^']+';$/gm;

/**
 * @param {string} file pages/ 底下的檔名
 * @param {object} options
 * @param {(url: string) => any} options.get api.get 替身（可回 Promise 或丟例外）
 * @param {(method: string, url: string, body: any) => any} [options.send] post／put／delete 替身
 * @param {object} [options.stubs] 覆蓋或補充匯入名稱的替身
 * @param {string[]} [options.disabled] View 裡一開始就帶 disabled 的按鈕 id
 */
export function loadPage(file, { get, send = () => ({}), stubs = {}, disabled = [] }) {
    const dom = installDom();
    const env = { gets: [], sends: [], toasts: [], shown: [], hidden: [], cleared: 0, rows: [] };
    const registry = new Map();

    const originalCreate = document.createElement;
    const prepare = el => {
        el.value = el.value ?? '';
        el.disabled = false;
        el.checked = false;
        el.getBoundingClientRect = () => ({ width: 0 });
        Object.defineProperty(el, 'options', { get: () => el.children });
        el.remove = index => {
            if (typeof index === 'number') el.children.splice(index, 1);
            else if (el._parent) el._parent.children = el._parent.children.filter(c => c !== el);
        };
        return el;
    };
    document.createElement = tag => prepare(originalCreate(tag));
    const element = id => {
        if (!registry.has(id)) {
            const el = document.createElement('div');
            el.id = id;
            dom.body.appendChild(el);   // 真的頁面裡每個元素都有父節點，頁面會用 before() 插兄弟節點
            registry.set(id, el);
        }
        return registry.get(id);
    };
    const groupButtons = { '[data-new-user-group]': element('new-user-group'), '[data-new-host-group]': element('new-host-group') };
    for (const id of disabled) element(id).disabled = true;
    document.getElementById = element;
    document.querySelector = selector => groupButtons[selector] ?? null;
    document.querySelectorAll = selector => {
        const checked = /^#([\w-]+) input:checked$/.exec(selector);
        if (checked) return all(element(checked[1])).filter(n => n.tagName === 'INPUT' && n.checked);
        return selector.split(',').map(s => groupButtons[s.trim()]).filter(Boolean);
    };

    const { statusNote, roleText } = loadElements(dom);
    const button = loadButton(dom);
    const ui = read('core', 'ui.js');
    const format = read('core', 'format.js');
    const fn = (source, declaration, deps = {}) =>
        new Function(...Object.keys(deps), `${extract(source, declaration)}\nreturn ${declaration.match(/function (\w+)/)[1]};`)(...Object.values(deps));

    const toast = (message, type) => env.toasts.push({ message, type });
    const renderEmpty = (container, { title, hint }) => {
        const box = document.createElement('div');
        box.textContent = `${title}${hint ?? ''}`;
        container.replaceChildren(box);
        return box;
    };
    const renderLoading = () => { };
    const guardLoad = new Function('renderEmpty', 'renderLoading', 'button', 'toast', 'document', 'console',
        `${extract(ui, 'export async function guardLoad')}\n${extract(ui, 'function retryNode')}\nreturn guardLoad;`)(
        renderEmpty, renderLoading, button, toast, document, { error: () => { } });
    const request = method => async (url, body) => {
        env.sends.push({ method, url, body });
        return send(method, url, body);
    };

    // production 的 holdOpening／reportSaveFailure：替身 Modal 的開關發事件給它
    const listeners = {};
    const guardSource = read('core', 'modal-guard.js').replace(/^import .*;$/gm, '').replace(/^export /gm, '');
    const guard = new Function('button', 'toast', `${guardSource}\nreturn { installModalGuard, holdOpening, reportSaveFailure };`)(button, toast);
    guard.installModalGuard({ addEventListener: (type, fn) => (listeners[type] ||= []).push(fn) });
    const fireModal = (type, target) => (listeners[type] ?? []).forEach(fn => fn({ type, target, preventDefault() { } }));

    const fieldErrors = read('core', 'field-errors.js').replace(/^import .*;$/gm, '').replace(/^export /gm, '');
    const { setFieldError, clearFieldError } = new Function('document', `${fieldErrors}\nreturn { setFieldError, clearFieldError };`)(document);

    const defaults = {
        setFieldError, clearFieldError,
        holdOpening: guard.holdOpening, reportSaveFailure: guard.reportSaveFailure,
        api: {
            get: async url => { env.gets.push(url); return get(url); },
            post: request('post'), put: request('put'), delete: request('delete')
        },
        getCurrentUser: async () => ({ userId: 1, capabilities: [] }),
        hasCapability: () => false,
        statusNote, roleText, button, guardLoad, toast, renderEmpty, renderLoading,
        conflictNotice: fn(read('core', 'conflict-notice.js'), 'export function conflictNotice', { statusNote, button, document }),
        checkboxList: fn(ui, 'export function checkboxList', { document }),
        withBusy: fn(ui, 'export function withBusy', { document }),
        formatUserName: fn(format, 'export function formatUserName'),
        formatDateTime: value => String(value),
        createSeqGuard: fn(read('core', 'async-guards.js'), 'export function createSeqGuard'),
        reveal: motion.reveal, swap: motion.swap,
        appUrl: path => path,
        compareText: (a, b) => String(a).localeCompare(String(b)),
        clearModalGuard: () => { env.cleared++; },
        renderTable: (container, table) => {
            env.rows.push(table);
            container.replaceChildren(...table.rows.map(row => {
                const line = document.createElement('div');
                for (const column of table.columns) {
                    const content = column.render(row);
                    if (content && typeof content === 'object') line.appendChild(content);
                }
                return line;
            }));
        },
        renderPageHeader: (_container, { actions = [] }) => { for (const action of actions) registry.set(action.id, action); },
        loadPageSize: () => 25,
        sortRows: rows => rows,
        collapsibleText: node => node,
        createPageSelection: () => ({
            selected: new Map(), renderBar: () => { },
            selectAllHeaderCheckbox: () => document.createElement('input'), rowCheckboxCell: () => document.createElement('input')
        }),
        createUserGroupSummary: () => ({ refresh: () => { } }),
        ...stubs
    };

    let source = read('pages', file);
    // `a as b`：以 a 找替身，在頁面裡叫 b
    const imported = [...source.matchAll(IMPORT)].flatMap(m => m[1].split(',').map(x => x.trim()).filter(Boolean))
        .map(x => x.split(/\s+as\s+/));
    source = source.replace(IMPORT, '').replace(/^export /gm, '');
    assert(!/^import\b/m.test(source), `${file} 還有沒處理到的 import`);
    const values = imported.map(([name]) => (name in defaults ? defaults[name] : () => { }));

    class Modal {
        constructor(el) { this.el = el; }
        show() { env.shown.push(this.el.id); fireModal('show.bs.modal', this.el); }
        hide() { env.hidden.push(this.el.id); fireModal('hide.bs.modal', this.el); }
    }
    const names = imported.map(([name, alias = name]) => alias);
    new Function(...names, 'document', 'window', 'location', 'bootstrap', source)(
        ...values, document, { addEventListener() { } }, { search: '', hash: '', pathname: '/', href: '' }, { Modal, Collapse: Modal });

    env.el = element;
    env.click = id => { element(id).click(); };
    env.checkboxes = id => all(element(id)).filter(n => n.tagName === 'INPUT' && n.type === 'checkbox');
    env.labels = id => all(element(id)).filter(n => n.tagName === 'LABEL').map(n => n.textContent);
    env.buttonIn = (id, text) => all(element(id)).find(n => n.tagName === 'BUTTON' && textOf(n) === text);
    return env;
}
