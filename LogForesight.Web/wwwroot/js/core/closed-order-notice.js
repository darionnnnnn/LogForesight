/**
 * 在風險日詳情改了某一天，但那一天屬於已結案的交辦單：說清楚只改了這一天、單仍是結案，並連到單。
 * 單筆與批次標記共用；哪些單要提示、能不能撤回都由後端決定（closedWorkOrders）。
 */

import { appUrl } from './paths.js';

/**
 * @param {Array<{workOrderId: number, workOrderClosed: boolean, closedStatusText: string, canUndo: boolean}>} [orders]
 * @returns {{text: string, link: Array<{href: string, text: string}>}} 接在成功訊息後的文字與連結；沒有要提示的單時為空
 */
export function closedOrderNotice(orders) {
    if (!orders?.length) return { text: '', link: [] };

    const ids = list => list.map(o => `#${o.workOrderId}`).join('、');
    const facts = orders
        .map(o => `交辦單 #${o.workOrderId} ${o.workOrderClosed ? '' : '上的這台主機'}仍為「${o.closedStatusText}」結案`)
        .join('、');
    const undoable = orders.filter(o => o.canUndo);
    const next = [
        undoable.length > 0 ? `可到交辦單 ${ids(undoable)} 撤回結案` : '',
        undoable.length < orders.length ? `${undoable.length > 0 ? '其餘' : ''}請管理員重新交辦` : ''
    ].filter(Boolean).join('，');

    return {
        text: `。只改了這一天；${facts}，不會有人繼續追。需要繼續處理，${next}。`,
        link: orders.map(o => ({ href: appUrl(`/work-orders/${o.workOrderId}`), text: `查看交辦單 #${o.workOrderId}` }))
    };
}

/** 帶提示時要讀的字比較多，停留久一點；沒有提示時用 toast 的預設時間 */
export const CLOSED_ORDER_NOTICE_DELAY = 12000;
