/**
 * 撤回結案（work-order-detail.js）行為測試：切出 production 的 undoCloseButton 與 renderActions 執行，
 * 只替換 API、確認框與重載邊界；由 WorkOrderUndoCloseBehaviorTests 逐案執行。
 */
import assert from 'node:assert/strict';
import { installDom } from './mini-dom.mjs';
import { loadElements, loadButton } from './load-elements.mjs';
import { read, extract, all, textOf } from './load-reply-modal.mjs';

const detailSource = read('pages', 'work-order-detail.js');
const UNDO = { canUndo: true, cases: 5, statusText: '誤報', closedAt: '2026-11-20T10:00:00.1234567', newDueDate: '2026-11-23T00:00:00' };

function detailEnv() {
    const dom = installDom();
    loadElements(dom);
    const button = loadButton(dom);
    const withBusy = new Function(`${extract(read('core', 'ui.js'), 'export function withBusy(')}\nreturn withBusy;`)();
    const state = { confirm: true, postError: null, pending: 0 };
    const posts = []; const confirms = []; const toasts = []; const reloads = [];
    const actionsContainer = dom.newElement('div');
    const api = { post: async (url, body) => { posts.push({ url, body }); if (state.postError) throw state.postError; return { cases: 5, daySyncPendingCases: state.pending }; } };
    const { undoCloseButton, renderActions } = new Function(
        'button', 'withBusy', 'api', 'workOrderId', 'confirmAction', 'toast', 'reloadAll', 'formatDate', 'actionsContainer', 'exclusive',
        `${extract(detailSource, 'function undoCloseButton(')}\n${extract(detailSource, 'function renderActions(')}\nreturn { undoCloseButton, renderActions };`)(
        button, withBusy, api, 7, async o => { confirms.push(o); return state.confirm; },
        (message, type) => toasts.push({ message, type }), async () => { reloads.push(1); }, d => String(d).slice(0, 10), actionsContainer, f => f);
    const labels = () => all(actionsContainer).filter(n => n.tagName === 'BUTTON').map(textOf);
    return { undoCloseButton, renderActions, state, posts, confirms, toasts, reloads, labels };
}

const cases = {
    undoButtonOnlyWhenServerAllows() {
        const env = detailEnv();
        assert.equal(env.undoCloseButton({}), null);
        assert.equal(env.undoCloseButton({ undoClose: null }), null);
        assert.equal(env.undoCloseButton({ undoClose: { canUndo: false, blockedReason: '由管理員代為結案' } }), null);
        assert.ok(env.undoCloseButton({ undoClose: UNDO }));
    },

    undoButtonShownOnClosedAndPartiallyClosedOrders() {
        const env = detailEnv();
        env.renderActions({ closedAt: UNDO.closedAt, viewerIsHandler: true, undoClose: UNDO });
        assert.deepEqual(env.labels(), ['撤回結案'], '結案的單頁只剩這一顆');
        env.renderActions({ closedAt: UNDO.closedAt, viewerIsHandler: true, undoClose: null });
        assert.deepEqual(env.labels(), []);
        env.renderActions({ closedAt: null, viewerCanReply: true, viewerIsHandler: true, undoClose: UNDO });
        assert.deepEqual(env.labels(), ['回覆這張單', '撤回結案'], '部分成員結案、單還在進行中也能撤回');
    },

    async undoConfirmsWithImpactThenPostsToken() {
        const env = detailEnv();
        await env.undoCloseButton({ undoClose: UNDO }).listeners.click[0]();
        const { message, confirmText } = env.confirms[0];
        for (const part of ['5 件', '「誤報」', '「處理中」', '2026-11-23', '依嚴重度從今天重新起算']) assert.ok(message.includes(part), part);
        assert.equal(confirmText, '撤回 5 件');
        assert.deepEqual(env.posts, [{ url: '/api/work-orders/7/undo-close', body: { closedAt: UNDO.closedAt } }], '結案時間原樣送回，不經 Date 轉換');
        assert.deepEqual(env.toasts, [{ message: '已撤回結案，5 件改回處理中', type: 'success' }]);
        assert.equal(env.reloads.length, 1);
    },

    async undoCancelledSendsNothing() {
        const env = detailEnv();
        env.state.confirm = false;
        await env.undoCloseButton({ undoClose: { ...UNDO, newDueDate: null } }).listeners.click[0]();
        assert.ok(env.confirms[0].message.includes('不設期限'));
        assert.equal(env.posts.length, 0);
        assert.equal(env.reloads.length, 0);
    },

    async undoRejectedShowsReasonAndReloads() {
        const env = detailEnv();
        env.state.postError = Object.assign(new Error('只有結案當天可以撤回'), { status: 400 });
        await env.undoCloseButton({ undoClose: UNDO }).listeners.click[0]();
        assert.deepEqual(env.toasts, [{ message: '只有結案當天可以撤回', type: 'danger' }]);
        assert.equal(env.reloads.length, 1);
    },

    blockedReasonIsRenderedInHeader() {
        assert.match(extract(detailSource, 'function renderHeader('), /if \(detail\.undoClose\?\.blockedReason\) nodes\.push\(statusNote\('info', detail\.undoClose\.blockedReason\)\)/);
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
