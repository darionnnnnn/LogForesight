/**
 * 主機詳情的重點問題：先列前 10 個、按鈕顯示全部（pages/host-detail.js 的 renderIssues／previewIssueRows）。
 * 表格走 production 的 renderTable 與 sortRows，明細面板與時間軸換替身。由 FocusFirstBehaviorTests 逐案執行。
 */
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { installDom } from './mini-dom.mjs';

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const jsRoot = path.resolve(scriptDir, '..', '..', 'LogForesight.Web', 'wwwroot', 'js');

const dom = installDom();
window.addEventListener ??= () => {};
const { renderTable, sortRows, button } = await import(pathToFileURL(path.join(jsRoot, 'core', 'ui.js')).href);

const source = fs.readFileSync(path.join(jsRoot, 'pages', 'host-detail.js'), 'utf8').replaceAll('\r\n', '\n').replace(/^﻿/, '');
const from = source.indexOf('const ISSUES_PREVIEW_COUNT');
const to = source.indexOf('// 每個問題簽章一份面板狀態');
assert(from >= 0 && to > from, '找不到重點問題區段');

const COLUMNS = [{ title: '問題', key: 'name', sortKey: 'name', sortValue: s => s.name }];

function env(count) {
    const host = dom.newElement('div');
    // mini-dom 的 querySelector 不支援標籤選擇器
    host.querySelector = () => host.find(n => n.tagName === 'TBODY');
    const doc = { getElementById: () => host, createElement: tag => dom.newElement(tag) };
    const factory = new Function('document', 'ISSUE_COLUMNS', 'sortRows', 'renderTable', 'button', 'formatNumber',
        'openPanels', 'releaseHighlight', 'highlightOwner', 'renderCaseGrantScopeNotice', 'occurrenceDetailPanels', 'occurrenceDetailPanel',
        `let currentDetail = null;\n${source.slice(from, to).replace('let currentDetail = null;', '')}\n` +
        'return { renderIssues, sort: (key, dir) => { issuesSort = { key, dir }; renderIssues(currentDetail); } };');
    const page = factory(doc, COLUMNS, sortRows, renderTable, button, n => String(n),
        new Set(), () => {}, null, () => {}, new WeakMap(), () => ({ element: dom.newElement('div'), setOpen() {}, reset() {} }));
    const detail = { topSignatures: Array.from({ length: count }, (_, i) => ({ name: `p${String(i).padStart(2, '0')}` })) };
    page.renderIssues(detail);
    const rows = () => {
        const out = [];
        host.find(n => { if (n.tagName === 'TR' && !n.classList.contains('lf-row-detail') && n.children[0]?.tagName === 'TD') out.push(n); return false; });
        return out;
    };
    const visible = () => rows().filter(r => !r.classList.contains('d-none')).map(r => r.textContent);
    const showAll = () => host.find(n => n.tagName === 'BUTTON' && n.textContent.startsWith('顯示全部'));
    return { page, detail, rows, visible, showAll };
}

const cases = {
    nineShowsAll() {
        const { visible, showAll } = env(9);
        assert.equal(visible().length, 9);
        assert.ok(!showAll());
    },
    tenShowsAll() {
        const { visible, showAll } = env(10);
        assert.equal(visible().length, 10);
        assert.ok(!showAll());
    },
    elevenShowsTenAndButton() {
        const { visible, rows, showAll } = env(11);
        assert.equal(visible().length, 10);
        assert.equal(showAll().textContent, '顯示全部 11 個問題');
        // 列印不缺內容：藏起的列仍在表格裡，並帶列印時顯示的類別
        assert.equal(rows().length, 11);
        assert.ok(rows()[10].classList.contains('d-print-table-row'));
    },
    sortTakesNewFirstTen() {
        const { page, visible } = env(12);
        page.sort('name', 'desc');
        assert.deepEqual(visible(), ['p11', 'p10', 'p09', 'p08', 'p07', 'p06', 'p05', 'p04', 'p03', 'p02']);
    },
    showAllStaysAfterSort() {
        const { page, visible, showAll } = env(12);
        showAll().click();
        assert.equal(visible().length, 12);
        assert.ok(!showAll());
        page.sort('name', 'desc');
        assert.equal(visible().length, 12);
        assert.ok(!showAll());
    }
};

const name = process.argv[2];
if (cases[name]) {
    cases[name]();
    console.log(`PASS ${name}`);
} else {
    console.log(Object.keys(cases).join('\n'));
}
