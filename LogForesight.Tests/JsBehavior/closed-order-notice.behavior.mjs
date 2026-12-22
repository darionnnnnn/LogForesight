/**
 * 改到已結案交辦單的某一天時的提示（core/closed-order-notice.js 與風險日詳情單筆標記）行為測試，
 * 由 ClosedOrderNoticeBehaviorTests 逐案執行。
 */
import assert from 'node:assert/strict';
import { read, extract } from './load-reply-modal.mjs';

const closedOrderNotice = new Function('appUrl', `${extract(read('core', 'closed-order-notice.js'), 'export function closedOrderNotice(')}\nreturn closedOrderNotice;`)(p => `/app${p}`);
const order = extra => ({ workOrderId: 7, workOrderClosed: true, closedStatusText: '誤報', canUndo: true, ...extra });

const cases = {
    sameDayTellsToUndoOnTheOrder() {
        const { text, link } = closedOrderNotice([order()]);
        assert.equal(text, '。只改了這一天；交辦單 #7 仍為「誤報」結案，不會有人繼續追。需要繼續處理，可到交辦單 #7 撤回結案。');
        assert.deepEqual(link, [{ href: '/app/work-orders/7', text: '查看交辦單 #7' }]);
    },

    pastDayTellsToAskAdmin() {
        const { text, link } = closedOrderNotice([order({ canUndo: false })]);
        assert.equal(text, '。只改了這一天；交辦單 #7 仍為「誤報」結案，不會有人繼續追。需要繼續處理，請管理員重新交辦。');
        assert.equal(link.length, 1);
    },

    unrelatedSaysNothing() {
        for (const orders of [undefined, null, []]) assert.deepEqual(closedOrderNotice(orders), { text: '', link: [] });
    },

    multipleOrdersAndPartiallyClosedOrder() {
        const { text, link } = closedOrderNotice([order(), order({ workOrderId: 9, workOrderClosed: false, closedStatusText: '已處理', canUndo: false })]);
        assert.ok(text.includes('交辦單 #7 仍為「誤報」結案、交辦單 #9 上的這台主機仍為「已處理」結案'));
        assert.ok(text.endsWith('可到交辦單 #7 撤回結案，其餘請管理員重新交辦。'));
        assert.equal(link.length, 2);
    },

    async singleMarkToastCarriesNoticeAndLink() {
        const toasts = [];
        const result = { closedWorkOrders: [order()] };
        const issue = { issueKey: 'k', handlingStatusText: '處理中' };
        const noop = () => {};
        const setIssueStatus = new Function('api', 'toast', 'closedOrderNotice', 'CLOSED_ORDER_NOTICE_DELAY', 'hostId', 'date', 'currentDetail',
            'statusControl', 'renderProgress', 'renderSeverityFilter', 'renderScopeFilter',
            `${extract(read('pages', 'record-detail.js'), 'async function setIssueStatus(')}\nreturn setIssueStatus;`)(
            { put: async () => result, get: async () => ({ topIssues: [] }) }, (...args) => toasts.push(args), closedOrderNotice, 12000,
            1, '2026-11-19', {}, noop, noop, noop, noop);
        await setIssueStatus(issue, 'in_progress', { replaceWith: noop });
        assert.ok(toasts[0][0].startsWith('已標為「處理中」。只改了這一天；'));
        assert.deepEqual(toasts[0].slice(1), ['success', 12000, { link: [{ href: '/app/work-orders/7', text: '查看交辦單 #7' }] }]);

        result.closedWorkOrders = [];
        await setIssueStatus(issue, 'in_progress', { replaceWith: noop });
        assert.deepEqual(toasts[1], ['已標為「處理中」', 'success', undefined, { link: [] }]);
    },

    batchMarkToastCarriesNoticeAndLink() {
        const source = read('pages', 'handling-panel.js');
        assert.match(source, /const closedOrders = closedOrderNotice\(result\.closedWorkOrders\);\s+toast\(`[^`]*\$\{closedOrders\.text\}`, 'success',\s+closedOrders\.text \? CLOSED_ORDER_NOTICE_DELAY : undefined, \{ link: closedOrders\.link \}\);/);
    }
};

const name = process.argv[2];
if (!name) {
    console.log(Object.keys(cases).join('\n'));
    process.exit(0);
}
assert(cases[name], `未知的案例：${name}`);
try {
    await cases[name]();
    console.log(`PASS ${name}`);
} catch (error) {
    console.error(`FAIL ${name}: ${error.stack || error.message}`);
    process.exitCode = 1;
}
