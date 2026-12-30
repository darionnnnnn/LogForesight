/**
 * 重查時留著舊內容、失敗時一起清（core/ui.js 的 renderLoading／guardLoad、pages/host-detail.js 連按天數）。
 * 由 RefreshLoadingBehaviorTests 逐案執行。
 */
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { installDom } from './mini-dom.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const jsRoot = path.resolve(here, '..', '..', 'LogForesight.Web', 'wwwroot', 'js');
const dom = installDom();
window.addEventListener ??= () => { };
const { renderLoading, guardLoad, renderEmpty } = await import(pathToFileURL(path.join(jsRoot, 'core', 'ui.js')).href);
const { createSeqGuard } = await import(pathToFileURL(path.join(jsRoot, 'core', 'async-guards.js')).href);
console.error = () => { };

const settle = () => new Promise(r => setImmediate(r));
const fail = async () => { throw new Error('x'); };
/** 掛在頁面上、畫著一份舊結果的清單 */
function list() {
    const box = dom.newElement('div');
    const old = dom.newElement('table');
    box.appendChild(old);
    dom.body.appendChild(box);
    document.activeElement = document.body;
    return { box, old };
}
const skeleton = box => box.querySelector('.lf-loading');
const released = box => !box.inert && box.getAttribute('aria-busy') === null && !box.classList.contains('lf-refreshing');

const cases = {
    async refreshKeepsOldContentAndBlocksIt() {
        const { box, old } = list();
        renderLoading(box, 3, { refresh: true });
        assert.equal(box.children[0], old, '重查要留著舊內容');
        assert.equal(box.inert, true);
        assert.equal(box.getAttribute('aria-busy'), 'true');
        assert(box.classList.contains('lf-refreshing'));
        renderLoading(box, 3, { refresh: true });   // 連按：仍是同一份舊內容
        assert.equal(box.children[0], old);
        renderEmpty(box, { title: '沒有符合條件的紀錄' });
        await settle();
        assert(released(box), '空狀態畫上去就要解除');
    },
    async withoutRefreshOldContentIsReplaced() {
        const { box, old } = list();
        renderLoading(box, 3);
        assert(skeleton(box), '沒指定重查（換主機、換人）要出骨架');
        assert(!box.children.includes(old));
        assert(!box.inert);
    },
    async firstLoadAndFailureShowSkeleton() {
        const box = dom.newElement('div');
        renderLoading(box, 2, { refresh: true });
        assert(skeleton(box), '第一次載入沒有舊內容可留');
        await guardLoad(box, fail);
        renderLoading(box, 2, { refresh: true });
        assert(skeleton(box), '失敗說明不是要留著的舊內容');
    },
    async busyRangeCanBeWiderThanContainer() {
        const view = dom.newElement('div'), kpi = dom.newElement('div');
        view.appendChild(kpi);
        kpi.appendChild(dom.newElement('div'));
        renderLoading(kpi, 4, { refresh: true, busy: view });
        assert.equal(view.inert, true);
        assert(!kpi.inert);
        kpi.replaceChildren(dom.newElement('div'));
        await settle();
        assert(released(view));
    },
    async lostFocusReturnsToList() {
        const { box } = list();
        renderLoading(box, 3, { refresh: true });
        box.replaceChildren(dom.newElement('table'));
        await settle();
        assert.equal(document.activeElement, box, '焦點掉到頁面最上層時要放回清單');
        assert.equal(box.tabIndex, -1);
    },
    async focusElsewhereIsNotStolen() {
        const { box } = list();
        const button = dom.newElement('button');
        dom.body.appendChild(button);
        renderLoading(box, 3, { refresh: true });
        button.focus();
        box.replaceChildren(dom.newElement('table'));
        await settle();
        assert.equal(document.activeElement, button);
    },
    async focusInClosingModalIsCheckedAfterItCloses() {
        const { box } = list();
        const modal = dom.newElement('div');
        modal.className = 'modal';
        const submit = dom.newElement('button');
        modal.appendChild(submit);
        dom.body.appendChild(modal);
        renderLoading(box, 3, { refresh: true });
        submit.focus();
        box.replaceChildren(dom.newElement('table'));
        await settle();
        assert.equal(document.activeElement, submit, '視窗還沒關完，先不動焦點');
        modal.style.display = 'none';
        document.activeElement = document.body;
        modal.dispatch('hidden.bs.modal');
        assert.equal(document.activeElement, box);
    },
    async staleFailureKeepsNewResult() {
        const box = dom.newElement('div'), count = dom.newElement('span');
        let reject;
        const first = guardLoad([box, count], () => new Promise((_, r) => { reject = r; }));
        await guardLoad([box, count], async () => { box.textContent = '新結果'; count.textContent = '共 3 筆'; });
        reject(new Error('x'));
        await first;
        assert.equal(box.textContent, '新結果');
        assert.equal(count.textContent, '共 3 筆', '過期的失敗不清筆數');
    },
    async latestFailureClearsCountAndPager() {
        const { box } = list();
        const count = dom.newElement('span'), pager = dom.newElement('nav');
        count.textContent = '共 9 筆';
        pager.appendChild(dom.newElement('ul'));
        renderLoading(box, 3, { refresh: true });
        await guardLoad([box, count, pager], fail);
        await settle();
        assert(box.textContent.includes('載入失敗'));
        assert.equal(box.find(n => n.tagName === 'TABLE'), null, '舊的清單不留');
        assert.equal(count.textContent, '');
        assert.equal(pager.children.length, 0);
        assert(released(box), '錯誤訊息畫上去就要解除');
        // 重試：清單出骨架，筆數與頁碼的位置不放
        box.find(n => n.tagName === 'BUTTON').click();
        assert(skeleton(box));
        assert.equal(count.children.length + pager.children.length, 0);
        await settle();
    },
    async rapidDayChangesDrawOnlyLatest() {
        const source = fs.readFileSync(path.join(jsRoot, 'pages', 'host-detail.js'), 'utf8').replaceAll('\r\n', '\n').replace(/^\uFEFF/, '');
        const from = source.indexOf('async function load()');
        const body = source.slice(from, source.indexOf('\n}\n', from) + 3);
        const pending = [], drawn = [];
        const load = new Function('document', 'loadSeq', 'renderLoading', 'api', 'getCurrentUser', 'hasCapability',
            'renderHeader', 'loadHostOrders', 'renderTimeline', 'renderIssues', 'renderCheckup', 'loadPrtgMapping',
            `const hostId = 1; let currentDays = 30, currentUser, canMaintainHost, localAnalysisEnabled;\n${body}\nreturn load;`)(
            { getElementById: () => dom.newElement('div') }, createSeqGuard(), () => { },
            { get: () => new Promise(resolve => pending.push(resolve)) }, async () => ({}), () => false,
            () => { }, () => { }, () => { }, detail => drawn.push(detail.days), () => { }, () => { });
        const first = load(), second = load();
        pending[1]({ days: 14 });
        await second;
        pending[0]({ days: 7 });
        await first;
        assert.deepEqual(drawn, [14], '較早按的那一次晚到，不可蓋掉新的');
    }
};

const name = process.argv[2];
if (!name) { console.log(Object.keys(cases).join('\n')); process.exit(0); }
await cases[name]();
console.log(`PASS ${name}`);
process.exit(0);
