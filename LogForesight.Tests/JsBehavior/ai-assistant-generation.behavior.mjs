/**
 * 詢問 AI 等待回覆時的行為：鎖定控制項、取消並清除重來後舊的回覆與失敗一律丟棄。
 * 由 AiAssistantGenerationBehaviorTests 逐案執行。
 */
import assert from 'node:assert/strict';
import { load, openPage, run, server, tick } from './ai-assistant-harness.mjs';

let page;

async function setup() {
    page = await openPage({
        script: 'record-detail',
        beforeInit: async module => {
            const { issueFocus } = await load('pages/issue-focus.js');
            module.registerAiPage({
                getQuery: () => 'hostId=1&date=2026-10-30', askPage: true,
                focus: issueFocus(() => [
                    { issueKey: 'A', sourceEventLabel: '問題甲', severity: 3 },
                    { issueKey: 'B', sourceEventLabel: '問題乙', severity: 2 }
                ])
            });
        }
    });
    page.open();
    return { calls: server.questions };
}

/** 送出一則訊息，回覆懸置中 */
const send = (text = '請說明') => page.ask(text);
const bubbles = () => page.bubbles;
/** 等待中不想等了：先取消才能清除（等待中清除鈕是停用的） */
function startOver() {
    page.cancel.click();
    assert.equal(page.clear.disabled, false, '取消後清除鈕才可用');
    page.clear.click();
}
const focusChips = () => page.all('lf-focus-chip');

const cases = {
    async pendingLocksControls() {
        const ctx = await setup();
        await send();
        assert.equal(ctx.calls.length, 1, '應已送出一次請求');
        assert.equal(page.clear.disabled, true, '等待回覆期間清除鈕須停用');
        ctx.calls[0].resolve({ text: '回覆內容', focus: [{ issueKey: 'A', label: '問題甲' }], focusSource: 'manual' });
        await tick();
        assert.equal(page.clear.disabled, false, '回覆後清除鈕須恢復');
    },

    async sameConversationReplyKept() {
        const ctx = await setup();
        await send();
        ctx.calls[0].resolve({ text: '回覆內容' });
        await tick();
        assert.equal(bubbles().length, 2, '同一對話的回覆應顯示（使用者＋AI 兩則）');
        assert.equal(page.input.disabled, false, '回覆後輸入框應可用');
    },

    async staleReplyDropped() {
        const ctx = await setup();
        await send();
        startOver();
        ctx.calls[0].resolve({ text: '舊問題的回覆' });
        await tick();
        assert.equal(bubbles().length, 0, '舊對話的回覆不得出現在新對話裡');
        assert.equal(page.turns, '已問 0／10 題', '新對話的回合數不得被舊回覆改動');
        assert.equal(page.input.disabled, false, '輸入框應可用');
        // 新對話接著送出時，帶給後端的歷史只能有新對話自己的訊息（舊回覆不得混進 messages）
        await send('新問題');
        assert.equal(ctx.calls[1].body.messages.length, 1, '舊回覆不得被推進新對話的歷史');
    },

    async staleFailureDropped() {
        const ctx = await setup();
        await send();
        startOver();
        ctx.calls[0].reject('boom');
        await tick();
        assert.equal(bubbles().length, 0, '舊對話的失敗訊息也不得出現在新對話裡');
        await send('新問題');
        assert.equal(ctx.calls[1].body.messages.length, 1, '舊失敗訊息不得被推進新對話的歷史');
    },

    async staleReplyDoesNotChangeFocus() {
        const ctx = await setup();
        await send();
        startOver();
        ctx.calls[0].resolve({ text: '舊回覆', focus: [{ issueKey: 'A', label: '問題甲' }], focusSource: 'keyword' });
        await tick();
        assert.equal(focusChips().length, 0, '舊回覆的焦點不得套用到清除後的對話');
    },

    async 舊請求收尾不得重新開啟新請求等待中的控制項() {
        const ctx = await setup();
        await send();
        // 等待舊回覆期間清除重來，並在新對話送出新請求、等待回覆
        startOver();
        await send('新問題');
        assert.equal(ctx.calls.length, 2, '新對話應已送出自己的請求');
        assert.equal(page.send.disabled, true, '前提：新請求等待中送出鈕停用');
        assert.equal(page.input.disabled, true, '前提：新請求等待中輸入框停用');

        ctx.calls[0].resolve({ text: '舊回覆' });
        await tick();
        assert.equal(page.send.disabled, true, '舊請求收尾不得重新開啟送出鈕');
        assert.equal(page.input.disabled, true, '舊請求收尾不得重新開啟輸入框');

        ctx.calls[1].resolve({ text: '新回覆' });
        await tick();
        assert.equal(page.input.disabled, false, '新請求自己收尾後輸入框才恢復');
        page.input.value = '下一題';
        page.input.fire('input');
        assert.equal(page.send.disabled, false, '新請求自己收尾後送出鈕才恢復');
    }
};

await run(cases);
