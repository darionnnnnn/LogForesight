/**
 * 權限異動檢核（permission-changes.js）：無法解析的列可就地展開原始事件摘要，可解析的列沒有展開鈕；
 * 單筆確認送出後，確認鈕要能用在下一筆。
 * 切出要驗的函式、注入替身執行；原文一律 textContent（不解析成 HTML）。
 */
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { installDom } from './mini-dom.mjs';
import { loadButton, loadElements } from './load-elements.mjs';

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const repoRoot = path.resolve(scriptDir, '..', '..');
const read = (...file) => fs.readFileSync(path.join(repoRoot, 'LogForesight.Web', 'wwwroot', 'js', ...file), 'utf8').replaceAll('\r\n', '\n');
const page = read('pages', 'permission-changes.js');
const extract = (decl, src = page) => {
    const start = src.indexOf(decl);
    assert(start >= 0, `找不到 production 函式：${decl}`);
    const open = src.indexOf('{', src.indexOf(')', start));
    let depth = 0;
    for (let i = open; i < src.length; i++) {
        if (src[i] === '{') depth++;
        else if (src[i] === '}' && --depth === 0) return src.slice(start, i + 1);
    }
    throw new Error(`未閉合 ${decl}`);
};
const SOURCES = [extract('function summaryCell'), extract('function rawEventText')].join('\n');

function summary(row) {
    const dom = installDom();
    const button = loadButton(dom);
    const { disclosure } = loadElements(dom);
    const factory = new Function('document', 'button', 'disclosure', `${SOURCES}\nreturn summaryCell;`);
    return factory(document, button, disclosure)(row);
}
const toggleOf = cell => cell.find?.(n => n.tagName === 'BUTTON') ?? null;
const rawBoxOf = cell => cell.find?.(n => n.classList?.contains('lf-pre-wrap')) ?? null;

/** 單筆確認的視窗：openConfirm、送出處理與 withBusy 都是正式版，替身只有視窗、API 與重新載入 */
function confirmDialog(reload = async () => { }) {
    const dom = installDom();
    const nodes = new Map();
    const get = id => {
        if (!nodes.has(id)) nodes.set(id, Object.assign(dom.newElement(id === 'confirm-submit' ? 'button' : 'div'), { value: '' }));
        return nodes.get(id);
    };
    const document = { getElementById: get, createElement: tag => dom.newElement(tag), body: dom.body };
    const sent = [];
    const submitHandler = /^confirmForm\.addEventListener\('submit',[\s\S]*?\n\}\);/m.exec(page)[0];
    const withBusy = new Function('document', `${extract('function withBusy(', read('core', 'ui.js'))}\nreturn withBusy;`)(document);
    const openConfirm = new Function('document', 'withBusy', 'confirmForm', 'api', 'modal', 'toast', 'reload', 'selectedChanges', `
        let pendingConfirm = null;
        const holdOpening = () => Object.assign(() => true, { done() {} }), reportSaveFailure = () => {};
        ${extract('function openConfirm(')}
        ${submitHandler}
        return openConfirm;`)(document, withBusy, get('confirm-form'), { put: async url => { sent.push(url); } },
        { show() { }, hide() { } }, () => { }, reload, new Map());
    return { openConfirm, sent, button: get('confirm-submit'), submit: () => get('confirm-form').listeners.submit[0]({ preventDefault() { } }) };
}

const cases = {
    async confirmWorksAgainForNextRow() {
        const { openConfirm, submit, button, sent } = confirmDialog();
        for (const changeId of [1, 2]) {
            openConfirm({ changeId, hostName: 'A' }, 'authorized');
            assert(!button.disabled, `第 ${changeId} 筆的確認鈕要按得下去`);
            assert.equal(button.textContent, '確認為授權操作');
            await submit();
        }
        assert.deepEqual(sent, ['/api/permission-changes/1/confirm', '/api/permission-changes/2/confirm']);
    },
    // 成功後視窗還在淡出，連按兩下的第二下不能再送一次
    async confirmSentOnceWhenPressedTwice() {
        const { openConfirm, submit, sent } = confirmDialog();
        openConfirm({ changeId: 1, hostName: 'A' }, 'authorized');
        await submit();
        await submit();
        assert.deepEqual(sent, ['/api/permission-changes/1/confirm']);
    },
    // 上一筆的清單還在重載就開下一筆：按鈕文字不能被換回上一筆的
    async confirmButtonKeepsNextRowsText() {
        let loaded;
        const { openConfirm, submit, button } = confirmDialog(() => new Promise(resolve => { loaded = resolve; }));
        openConfirm({ changeId: 1, hostName: 'A' }, 'authorized');
        const sending = submit();
        await new Promise(resolve => setTimeout(resolve, 0));
        openConfirm({ changeId: 2, hostName: 'B' }, 'suspicious');
        loaded();
        await sending;
        assert.equal(button.textContent, '標記為可疑');
        assert(!button.disabled);
    },
    unparsedRowHasToggleThatShowsRawText() {
        const cell = summary({ isUnparsed: true, summaryText: '偵測到權限異動，但無法解析細節。', rawText: 'Security-Auditing 4670 :: <b>x</b>' });
        const toggle = toggleOf(cell);
        assert(toggle, '無法解析的列要有展開鈕');
        assert.equal(toggle.textContent, '原文');
        assert.equal(toggle.getAttribute('aria-expanded'), 'false');
        const box = rawBoxOf(cell);
        assert(box.classList.contains('d-none'), '預設收合');
        assert.equal(box.textContent, 'Security-Auditing 4670 :: <b>x</b>', '原文照實顯示（textContent，不解析 HTML）');
        toggle.click();
        assert(!box.classList.contains('d-none'));
        assert.equal(toggle.getAttribute('aria-expanded'), 'true');
        assert.equal(toggle.textContent, '原文', '開合看箭頭與 aria-expanded，名稱不變');
        assert.equal(toggle.dataset.rawToggle, 'true');
        assert(!box.classList.contains('lf-disclosure-target'), '沒打開的原文列印時不印');
        toggle.click();
        assert(box.classList.contains('d-none'));
        assert.equal(toggle.getAttribute('aria-expanded'), 'false');
    },
    unparsedRowFallsBackToAlertTextThenNote() {
        const a = summary({ isUnparsed: true, summaryText: 's', rawText: null, alertText: '舊資料的截斷文字' });
        assert.equal(rawBoxOf(a).textContent, '舊資料的截斷文字');
        const b = summary({ isUnparsed: true, summaryText: 's', rawText: '  ', alertText: '' });
        assert.equal(rawBoxOf(b).textContent, '（沒有可顯示的原始事件內容）');
    },
    parsedRowHasNoToggle() {
        const cell = summary({ isUnparsed: false, summaryText: '某人將某人加入群組', rawText: 'raw' });
        assert.equal(toggleOf(cell), null, '可解析的列沒有展開鈕');
        assert.equal(rawBoxOf(cell), null);
    }
};

const name = process.argv[2];
if (!name) { console.log(Object.keys(cases).join('\n')); process.exit(0); }
assert(cases[name], `未知案例：${name}`);
await cases[name]();
console.log(`PASS ${name}`);
