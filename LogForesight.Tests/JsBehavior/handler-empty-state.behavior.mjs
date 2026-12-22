/**
 * 我的交辦空狀態（handler-detail.js renderOrdersEmpty）三分支：沒授權主機／可見範圍有未處理問題／真的沒事，
 * 另守：只在本人頁＋進行中＋沒勾暫停才補查、過期回應不寫回、取不到或 0 個時維持原文。
 * 切出函式本體、注入替身執行。
 */
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { installDom } from './mini-dom.mjs';
import { loadButton, loadElements } from './load-elements.mjs';

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const jsRoot = path.resolve(scriptDir, '..', '..', 'LogForesight.Web', 'wwwroot', 'js');
const dom = installDom();

const src = fs.readFileSync(path.join(jsRoot, 'pages', 'handler-detail.js'), 'utf8').replaceAll('\r\n', '\n').replace(/^﻿+/, '');
const extract = decl => {
    const start = src.indexOf(decl);
    assert(start >= 0, `找不到 ${decl}`);
    const open = src.indexOf('{', src.indexOf(')', start));
    let depth = 0;
    for (let i = open; i < src.length; i++) {
        if (src[i] === '{') depth++;
        else if (src[i] === '}' && --depth === 0) return src.slice(start, i + 1);
    }
    throw new Error(`未閉合 ${decl}`);
};

const tick = () => new Promise(resolve => setImmediate(resolve));
const settle = async () => { for (let i = 0; i < 5; i++) await tick(); };

function load({ isSelf = true, status = 'active', paused = false, visibleHostCount = 5, summary = null, failSummary = false, stored = null }) {
    const spy = { gets: [], empties: [] };
    const ordersEl = { firstElementChild: null };
    const stubs = {
        document,
        ordersEl,
        statusSelect: { value: status },
        pausedCheckbox: { checked: paused },
        renderEmpty: (container, { title, hint }) => {
            const el = dom.newElement('div');
            el.titleText = title; el.hintText = hint;
            container.firstElementChild = el;
            spy.empties.push({ title, hint });
        },
        appUrl: p => `/lf${p}`,
        recordsUrl: filters => `/records?${new URLSearchParams(filters)}`,
        linkButton: (text, href, { variant }) => {
            const a = dom.newElement('a');
            a.textContent = text; a.href = href; a.variant = variant;
            return a;
        },
        formatNumber: n => String(n),
        safeStorage: { get: () => stored },
        api: {
            get: async (url, opts) => {
                spy.gets.push({ url, opts });
                if (failSummary) throw new Error('boom');
                return typeof summary === 'function' ? summary() : summary;
            }
        }
    };
    const names = Object.keys(stubs);
    const body = `
        let isSelf = ${isSelf};
        let summary = { visibleHostCount: ${visibleHostCount} };
        ${extract('function renderOrdersEmpty')}
        ${extract('function renderNoAssignment')}
        ${extract('async function showVisibleIssuesInEmpty')}
        const bump = () => { emptyHintGuard.next(); };
        return { renderOrdersEmpty, bump };`;
    // emptyHintGuard 是模組層 const：與 production 同一份宣告（createSeqGuard 換成替身）
    const decl = src.match(/^const emptyHintGuard = createSeqGuard\(\);.*$/m);
    assert(decl, '找不到 const emptyHintGuard 宣告');
    const fns = new Function(...names, 'createSeqGuard', decl[0] + '\n' + body)(...names.map(n => stubs[n]),
        () => { let latest = 0; return { next: () => ++latest, isCurrent: seq => seq === latest }; });
    return { ...fns, spy, ordersEl };
}

const todo = (open, hosts) => ({ from: '2026-11-18', to: '2026-11-24', issueTodo: { openIssueCount: open, affectedHostCount: hosts } });
const linkOf = ordersEl => ordersEl.firstElementChild.children.at(-1).children[0];

const cases = {
    // 分支一：沒授權任何主機——不補查
    async noAuthorizedHostsDoesNotFetch() {
        const { renderOrdersEmpty, spy } = load({ visibleHostCount: 0, summary: todo(9, 3) });
        renderOrdersEmpty();
        await settle();
        assert.equal(spy.empties.at(-1).title, '尚未被授權任何主機');
        assert.equal(spy.gets.length, 0);
    },

    // 分支二：可見範圍有未處理問題——改寫成 N 個、影響 M 台，連到問題查詢（同儀表板口徑的篩選）
    async openIssuesRewriteTitleAndLink() {
        const { renderOrdersEmpty, spy, ordersEl } = load({ summary: todo(12, 4) });
        renderOrdersEmpty();
        assert.equal(spy.empties.at(-1).title, '目前沒有被指派的工作', '先畫原文，補查回來再改寫');
        await settle();

        assert.equal(spy.empties.at(-1).title, '你可以看到的主機目前有 12 個未處理問題（影響 4 台）');
        const href = linkOf(ordersEl).href;
        assert.ok(href.startsWith('/lf/records?'), href);
        const q = new URLSearchParams(href.split('?')[1]);
        assert.equal(q.get('view'), 'issue');
        assert.equal(q.get('statuses'), 'open');
        assert.equal(linkOf(ordersEl).textContent, '查看未處理問題');
        assert.equal(linkOf(ordersEl).variant, 'primary', '這是這一頁的主要按鈕');
        assert.equal(spy.gets[0].url, '/api/dashboard/summary?days=7');
        assert.equal(spy.gets[0].opts.silent, true, '補充資訊失敗不跳錯誤');
    },

    // 分支三：真的沒事（0 個未處理問題）——明講沒有未處理問題，保留「前往總覽儀表板」
    async zeroOpenIssuesSaysSo() {
        const { renderOrdersEmpty, spy, ordersEl } = load({ summary: todo(0, 0) });
        renderOrdersEmpty();
        await settle();
        assert.equal(spy.empties.at(-1).title, '目前沒有被指派的工作');
        assert.equal(spy.empties.at(-1).hint, '你可以看到的主機目前沒有未處理問題。');
        assert.equal(linkOf(ordersEl).textContent, '前往總覽儀表板');
    },

    // 邊界：剛好 1 個也要改寫（0 與 1 兩側）
    async exactlyOneOpenIssueRewrites() {
        const { renderOrdersEmpty, spy } = load({ summary: todo(1, 1) });
        renderOrdersEmpty();
        await settle();
        assert.equal(spy.empties.at(-1).title, '你可以看到的主機目前有 1 個未處理問題（影響 1 台）');
    },

    // 取不到摘要：說明取不到（不能當成沒有問題）、不擲例外
    async fetchFailureSaysSo() {
        const { renderOrdersEmpty, spy, ordersEl } = load({ failSummary: true });
        renderOrdersEmpty();
        await settle();
        assert.equal(spy.empties.at(-1).title, '目前沒有被指派的工作');
        assert.equal(spy.empties.at(-1).hint, '暫時取不到未處理問題的數量；可前往總覽儀表板查看。');
        assert.equal(linkOf(ordersEl).textContent, '前往總覽儀表板');
    },

    // 補查回來前又畫了新的一頁：過期回應不得寫回
    async staleResponseIsDropped() {
        const { renderOrdersEmpty, bump, spy } = load({ summary: todo(7, 2) });
        renderOrdersEmpty();
        bump();   // renderOrders 重畫（seq 前進）
        await settle();
        assert.equal(spy.empties.length, 1, '過期回應不改寫');
    },

    // 非本人頁／非進行中／勾只看暫停：沿用一般文字、不補查
    async otherFiltersUseGenericTextAndDoNotFetch() {
        for (const opts of [{ isSelf: false }, { status: 'closed' }, { paused: true }]) {
            const { renderOrdersEmpty, spy } = load({ ...opts, summary: todo(9, 3) });
            renderOrdersEmpty();
            await settle();
            assert.equal(spy.empties[0].title, '目前沒有符合條件的交辦單');
            assert.equal(spy.gets.length, 0);
        }
    },

    // 第 81 輪 B4：兩個空狀態（沒有處理能力、只能看自己）的圖示是 icons.svg 有的 slash-circle，不是不存在的 lock
    emptyStatesUseSlashCircleIcon() {
        const icons = [];
        const renderEmpty = (container, opts) => icons.push(opts.icon);
        const nodes = new Map(['handler-wo-filters', 'handler-caliber-note'].map(id => [id, dom.newElement('div')]));
        const doc = { getElementById: id => nodes.get(id) ?? null };
        const body = `${extract('function hideListControls')}\n${extract('function renderNoHandleCapability')}\n${extract('function renderSelfOnly')}\nreturn { renderNoHandleCapability, renderSelfOnly };`;
        const fns = new Function('renderEmpty', 'linkButton', 'appUrl', 'document', body)(renderEmpty, () => dom.newElement('a'), p => p, doc);
        const hidden = () => [...nodes.values()].map(n => n.classList.contains('d-none'));
        for (const show of [() => fns.renderNoHandleCapability({}), () => fns.renderSelfOnly({}, null)]) {
            nodes.forEach(n => n.classList.remove('d-none'));
            show();
            assert.deepEqual(hidden(), [true, true], '沒有清單可看時，篩選列與口徑說明一起收起');
        }
        assert.deepEqual(icons, ['slash-circle', 'slash-circle']);
    },

    // 第 81 輪 B4：「只看」橫幅的「清除」鈕沒有圖示（x-lg 不存在於 icons.svg），文字與提示不變
    clearFlagButtonHasNoIcon() {
        const { roleText } = loadElements(dom);
        const button = loadButton(dom);
        const flagBannerEl = dom.newElement('div');
        const body = `${extract('function flagBannerText')}\n${extract('function renderFlagBanner')}\nreturn renderFlagBanner;`;
        const render = new Function('flagBannerEl', 'activeFlag', 'ORDER_FLAGS', 'roleText', 'button', 'applyFlag', body)(
            flagBannerEl, 'overdue', { overdue: '已逾期' }, roleText, button, () => {});
        render();
        const all = n => [n, ...n.children.flatMap(all)];
        const clear = all(flagBannerEl).find(n => n.tagName === 'BUTTON');
        assert(clear, '找不到清除鈕');
        assert.equal(clear.textContent, '清除');
        assert.equal(clear.title, '清除「只看」條件，回到完整清單');
        assert.equal(all(clear).filter(n => n.tagName === 'SVG' || n.getAttribute?.('data-icon')).length, 0, '清除鈕不該有圖示子元素');
    },

    // 期間沿用儀表板的設定（safeStorage lf.dashboard.days）
    async usesDashboardDaysSetting() {
        const { renderOrdersEmpty, spy } = load({ summary: todo(1, 1), stored: '30' });
        renderOrdersEmpty();
        await settle();
        assert.equal(spy.gets[0].url, '/api/dashboard/summary?days=30');
    }
};

const name = process.argv[2];
if (!name) { Object.keys(cases).forEach(key => console.log(key)); process.exit(0); }
if (!cases[name]) { console.error(`未知案例：${name}`); process.exit(2); }
await cases[name]();
console.log(`PASS ${name}`);
