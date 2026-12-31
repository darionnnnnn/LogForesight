/**
 * 詢問 AI 浮動對話（core/ai-assistant.js 與它的分工模組）：開合、分頁、送出、等待、對話保留、
 * 依據與參考章節、找資料的帶入與還原。由 AiAssistantBehaviorTests 逐案執行。
 */
import assert from 'node:assert/strict';
import { advance, load, memoryStorage, openPage, pendingTimers, requestsTo, run, server, textOf, tick } from './ai-assistant-harness.mjs';

const QUESTION = /^\/api\/ai\/questions\//;
const recordsPage = (query = { value: 'view=issues' }, extra = {}) => ({ getQuery: () => query.value, askPage: true, ...extra });
const stored = () => [...sessionStorage.map.entries()].filter(([key]) => key.startsWith('lf.ai.chat.'));
const threads = () => JSON.parse(stored()[0][1]).threads;
const buttonsOf = node => { const found = []; const walk = n => { if (n.tagName === 'BUTTON') found.push(n); n.children.forEach(walk); }; walk(node); return found; };

/** 找資料的回答，補齊後端 AiFindDto 的欄位 */
const found = find => ({ text: '', find: { page: 'records', query: null, applied: [], notes: [], choiceLabel: null, choiceNote: null, choices: [], ...find } });

/** 使用者打字 */
const type = (page, value) => { page.input.value = value; page.input.fire('input'); };
/** 替身沒有版面：有內容量到 90、空的量到 30 */
const fakeHeight = page => Object.defineProperty(page.input, 'scrollHeight', { configurable: true, get() { return this.value ? 90 : 30; } });

/** 問一題並立刻得到回答 */
async function askAndAnswer(page, text, answer = { text: `回答：${text}` }) {
    const question = await page.ask(text);
    question.resolve(answer);
    await tick();
    return question;
}

const cases = {
    // ── 外殼 ─────────────────────────────────────────────────────────────

    async aiUnavailableHasNoIcon() {
        server.available = false;
        const page = await openPage({ register: recordsPage() });
        assert.equal(page.root, null);
    },

    async pageWithoutModuleHasNoIcon() {
        const page = await openPage({ script: null });
        assert.equal(page.root, null, '找不到頁面、沒有權限不顯示');
        assert.equal(server.requests.length, 0, '也不必問 AI 狀態');
    },

    async idleSendsNothingButStatus() {
        const page = await openPage({ register: recordsPage(), beforeInit: async () => { (await load('core/api.js')).getAiAvailable(); } });
        await advance(30000);
        assert.deepEqual(server.requests.map(r => r.url), ['/api/ai/status'], '頁面模組同時也在問時仍只有一次');
        page.open();
        await advance(30000);
        assert.equal(requestsTo(QUESTION).length, 0, '開著但沒有題目時不查進度');
        assert.equal(pendingTimers(), 0, '沒有任何計時器在等');
    },

    async keyboardOpensAndEscReturnsToIcon() {
        const page = await openPage();
        assert.equal(page.toggle.tagName, 'BUTTON');
        assert.equal(page.toggle.getAttribute('aria-expanded'), 'false');
        assert.equal(page.panel.inert, true, '收著時 Tab 不會走進面板');
        page.toggle.click();
        assert.equal(page.isOpen, true);
        assert.equal(page.toggle.getAttribute('aria-expanded'), 'true');
        assert.equal(page.panel.inert, false);
        assert.equal(document.activeElement, page.input);
        page.input.fire('keydown', { key: 'Escape' });
        assert.equal(page.isOpen, false);
        assert.equal(document.activeElement, page.toggle, '焦點回到圖示');
    },

    async enterSendsExceptWhileComposing() {
        const page = await openPage();
        page.open();
        page.input.value = '怎麼轉派';
        assert.equal(page.input.fire('keydown', { key: 'Enter', isComposing: true }).defaultPrevented, false);
        page.input.fire('keydown', { key: 'Enter', keyCode: 229 });
        await tick();
        assert.equal(server.questions.length, 0, '選字中的 Enter 不送出');
        assert.equal(page.input.fire('keydown', { key: 'Enter', shiftKey: true }).defaultPrevented, false, 'Shift+Enter 換行');
        await tick();
        assert.equal(server.questions.length, 0);
        page.input.fire('keydown', { key: 'Enter' });
        await tick();
        assert.equal(server.questions.length, 1);
        assert.equal(server.questions[0].body.messages.at(-1).content, '怎麼轉派');
        assert.equal(page.input.value, '');
    },

    async tabsFollowRegistration() {
        const page = await openPage({ script: 'hosts' });
        assert.deepEqual(page.tabs(), ['問操作', '找資料'], '沒登記的頁面沒有「問這頁」');
        page.module.registerAiPage(recordsPage());
        assert.deepEqual(page.tabs(), ['問這頁', '問操作', '找資料']);
        assert.equal(page.activeTab(), '問這頁', '有「問這頁」就預設在這裡');
    },

    async lateRegistrationKeepsTypingTab() {
        const page = await openPage();
        page.open();
        page.input.value = '怎麼';
        page.input.fire('input');
        page.module.registerAiPage(recordsPage());
        assert.equal(page.activeTab(), '問操作', '已經開始打字就不換分頁');
    },

    async promptsSendDirectly() {
        const page = await openPage({ register: recordsPage() });
        page.open();
        page.messageButton('影響最多主機的是哪一個？').click();
        await tick();
        const { body } = server.questions[0];
        assert.deepEqual([body.mode, body.page, body.query], ['page', 'records', 'view=issues']);
        assert.equal(body.messages[0].content, '影響最多主機的是哪一個？');
    },

    async promptsFollowCapabilities() {
        const shown = async capabilities => {
            const page = await openPage({ script: 'work-order-detail', capabilities });
            page.open();
            return buttonsOf(page.byClass('lf-ai__prompts')).map(textOf);
        };
        assert((await shown(['Handle'])).includes('修好了，處理結果要怎麼更新？'));
        const viewer = await shown(['ViewAll']);
        assert(!viewer.includes('修好了，處理結果要怎麼更新？'), '只能檢視的人不引導他去回報');
        assert(viewer.length >= 2);

        const dispatcherOnly = '沒人接的問題要怎麼派出去？';
        const orders = async capabilities => {
            const page = await openPage({ script: 'work-orders', capabilities });
            page.open();
            return buttonsOf(page.byClass('lf-ai__prompts')).map(textOf);
        };
        assert((await orders(['Assign'])).includes(dispatcherOnly));
        assert(!(await orders(['Handle'])).includes(dispatcherOnly), '處理人不能派工，不引導他去問');
    },

    async rescueAccountFindsOnlyOnAudit() {
        const page = await openPage({ script: 'health', isServerAdmin: true });
        page.open();
        assert.deepEqual(page.tabs(), ['問操作'], '救援帳號沒有業務資料，不給送出後必被拒絕的分頁');
        const audit = await openPage({ script: 'audit', isServerAdmin: true });
        audit.open();
        assert(audit.tabs().includes('找資料'), '稽核紀錄它看得到');
    },

    async everyTabHasPromptsByDefault() {
        const page = await openPage();
        page.open();
        for (const tab of page.tabs()) {
            page.tab(tab);
            assert(buttonsOf(page.byClass('lf-ai__prompts')).length >= 2, `${tab} 至少兩顆預設提問`);
        }
    },

    async askManualAgainKeepsQuestion() {
        const page = await openPage({ register: recordsPage() });
        page.open();
        await askAndAnswer(page, '怎麼匯出');
        page.messageButton('改用問操作再問一次').click();
        await tick();
        assert.equal(page.activeTab(), '問操作');
        const { body } = server.questions[1];
        assert.equal(body.mode, 'manual');
        assert.deepEqual(body.messages, [{ role: 'user', content: '怎麼匯出' }]);
        server.questions[1].resolve({ text: '按匯出' });
        await tick();
        assert.equal(page.messageButton('改用問操作再問一次'), undefined ?? null, '問操作自己的回答不需要這顆');
    },

    async modalHidesAndRestores() {
        const page = await openPage();
        page.open();
        page.showModal();
        assert.equal(page.isOpen, false, '視窗開著時面板收起');
        assert.equal(page.panel.inert, true);
        assert(page.root.classList.contains('is-suspended'), '圖示也隱藏');
        page.showModal();
        page.hideModal();
        assert.equal(page.isOpen, false, '還有一層視窗開著');
        document.body.focus();
        page.hideModal();
        assert.equal(page.isOpen, true, '全部關掉後還原');
        assert(!page.root.classList.contains('is-suspended'));
        assert.equal(document.activeElement, document.body, '還原時不搶焦點');
    },

    async cancelledModalDoesNotHide() {
        const page = await openPage();
        page.open();
        page.showModal({ defaultPrevented: true });
        assert.equal(page.isOpen, true, '沒真的開起來的視窗不影響');
    },

    async phoneCoversPage() {
        const page = await openPage({ narrow: true });
        page.open();
        assert.equal(page.layout.inert, true, '手機全螢幕時背景不可操作');
        assert.equal(page.panel.getAttribute('aria-modal'), 'true');
        assert.notEqual(document.activeElement, page.input, '不自動跳出鍵盤');
        assert(page.panel.contains(document.activeElement));
        page.button('').click();
        assert.equal(page.isOpen, false);
        assert.equal(page.layout.inert, false);
        assert.equal(page.toggle.inert, false);

        const desktop = await openPage();
        desktop.open();
        assert.equal(desktop.layout.inert, false, '桌機開著仍可操作頁面');
        assert.equal(desktop.panel.getAttribute('aria-modal'), 'false');
    },

    async answerLinksItsChapters() {
        const page = await openPage();
        page.open();
        await askAndAnswer(page, '怎麼轉派', { text: '這樣做', chapters: [{ id: '05-handling', title: '處理與交辦' }] });
        assert.deepEqual(page.links().map(a => [textOf(a).trim(), a.href]), [['處理與交辦', '/help/manual#05-handling']]);
        const before = server.requests.length;
        const next = await openPage({ script: 'hosts' });
        assert.equal(next.links().length, 1, '換頁後還看得到');
        assert(!server.requests.slice(before).some(r => r.url.includes('help')), '名稱跟著回答來，不必每頁再下載說明書');
    },

    async subPathPrefixesRequestsAndLinks() {
        const page = await openPage({ base: '/LogForesight' });
        page.open();
        await askAndAnswer(page, '怎麼轉派', { text: '這樣做', chapters: [{ id: '05-handling', title: '處理與交辦' }] });
        assert.equal(server.questions[0].body.page, 'records', '有前綴時仍認得頁面');
        assert(server.requests.every(r => r.fullUrl.startsWith('/LogForesight/api/')));
        assert.equal(page.links()[0].href, '/LogForesight/help/manual#05-handling');
    },

    async experimentalOnlyWhenRegistered() {
        const page = await openPage({ register: recordsPage(undefined, { experimental: true }) });
        page.open();
        const marks = () => [page.dom.body.find(n => n.className?.includes?.('lf-badge--warning')), page.panel.find(n => n.textContent === 'AI 可能答錯，數字請以畫面為準。')]
            .map(n => !n.classList.contains('d-none'));
        assert.deepEqual(marks(), [true, true]);
        page.tab('問操作');
        assert.deepEqual(marks(), [false, false], '問操作不標');
        page.tab('問這頁');
        page.module.registerAiPage(recordsPage());
        assert.deepEqual(marks(), [false, false], '沒登記實驗性的頁面不標');
    },

    async blockedPageExplainsAndSwitches() {
        let blocked = true;
        const page = await openPage({
            register: recordsPage(undefined, {
                getBlocked: () => (blocked ? { message: '只有「依問題」可以問。', actionText: '切到依問題', onAction: () => { blocked = false; } } : null)
            })
        });
        page.open();
        assert.equal(page.activeTab(), '問操作', '不能問的分頁不當預設');
        page.tab('問這頁');
        assert(textOf(page.messages).includes('只有「依問題」可以問。'));
        assert(page.byClass('lf-ai__form').classList.contains('d-none'), '不能問時沒有輸入框');
        page.messageButton('切到依問題').click();
        assert(!page.byClass('lf-ai__form').classList.contains('d-none'));
        assert(!textOf(page.messages).includes('只有「依問題」'));
        assert.equal(document.activeElement, page.input, '按鈕不見了，焦點還在面板內，Esc 收得起來');
        await askAndAnswer(page, '有幾筆');
        blocked = true;
        page.handle.refresh();
        page.messages.scrollTop = 0;   // 說明很短，瀏覽器會停在頂端
        blocked = false;
        page.handle.refresh();
        assert.equal(page.messages.scrollTop, page.bubbles.at(-1).offsetTop, '又能問了，從最新一則看起');
    },

    async blockedPageKeepsConversation() {
        let blocked = false;
        const page = await openPage({
            register: recordsPage(undefined, {
                getBlocked: () => (blocked ? { message: '條件還沒查詢。', actionText: '到主機欄', onAction: () => { } } : null)
            })
        });
        page.open();
        page.tab('問這頁');
        await askAndAnswer(page, '有幾筆');
        (await page.ask('哪一台最多')).reject('壞了');
        await tick();
        const before = page.bubbles.length;
        assert(before >= 3, '先決條件：一問一答加一題失敗');
        const sent = server.questions.length;
        const resend = () => page.messageButton('重送');
        assert.equal(resend().disabled, false, '先決條件：能問時可以重送');
        blocked = true;
        // 畫面還沒重畫就按下：不送出，並換成擋下說明
        resend().click();
        await tick();
        assert.equal(server.questions.length, sent, '不能問時按「重送」不送出');
        page.handle.refresh();
        assert.equal(page.bubbles.length, before, '問過的留在畫面上');
        assert(textOf(page.messages).endsWith('條件還沒查詢。到主機欄'), '說明接在後面');
        assert(page.byClass('lf-ai__form').classList.contains('d-none'), '不能問時沒有輸入框');
        assert.equal(resend().disabled, true, '不能問時「重送」停用');
        assert.equal(page.messageButton('改用問操作再問一次').disabled, false, '問操作不受這頁的條件限制');
        resend().click();
        await tick();
        assert.equal(server.questions.length, sent);
        blocked = false;
        page.handle.refresh();
        assert.equal(resend().disabled, false, '恢復可問後可以重送');
        resend().click();
        await tick();
        assert.equal(server.questions.length, sent + 1);
    },

    // 重送帶的是當初那一頁、那組條件：擋下說明講的是目前條件，管不到它們
    async blockedPageStillResendsEarlierQuestions() {
        const first = await openPage({ script: 'dashboard', register: recordsPage({ value: 'days=7' }) });
        first.open();
        await first.ask('哪一台最嚴重');   // 還沒送到伺服器就下鑽到問題查詢
        const query = { value: 'view=issue' };
        let blocked = false;
        const page = await openPage({
            register: recordsPage(query, { getBlocked: () => (blocked ? { message: '明細不能問。' } : null) })
        });
        await advance(1500);
        page.tab('問這頁');
        (await page.ask('有幾筆')).reject('壞了');
        await tick();
        query.value = 'view=detail';
        blocked = true;
        page.handle.refresh();
        assert(textOf(page.messages).includes('明細不能問。'), '先決條件：目前條件被擋下');
        const resends = () => buttonsOf(page.messages).filter(b => textOf(b) === '重送');
        assert.equal(resends().length, 2, '先決條件：先前兩題都看得到');
        assert.deepEqual(resends().map(b => b.disabled), [false, false]);
        for (const expected of [['dashboard', 'days=7'], ['records', 'view=issue']]) {
            const sent = server.questions.length;
            resends()[expected[0] === 'dashboard' ? 0 : 1].click();
            await tick();
            assert.equal(server.questions.length, sent + 1);
            const { body } = server.questions.at(-1);
            assert.deepEqual([body.page, body.query], expected);
            server.questions.at(-1).reject('壞了');
            await tick();
        }
    },

    async closingKeepsChosenTab() {
        const page = await openPage({ register: recordsPage() });
        page.open();
        page.tab('找資料');
        page.toggle.click();
        page.open();
        assert.equal(page.activeTab(), '找資料', '收起來看一眼清單，再打開還在原來的分頁');
        page.toggle.click();
        const next = await openPage({ register: recordsPage() });
        next.open();
        assert.equal(next.activeTab(), '問這頁', '收著換頁，從那一頁的預設開始');
    },

    async redrawKeepsReadingPlace() {
        const page = await openPage({ register: recordsPage() });
        page.open();
        await askAndAnswer(page, '有幾筆');
        page.messages.scrollTop = 40;
        page.module.registerAiPage(recordsPage());
        assert.equal(page.messages.scrollTop, 40, '頁面重載資料時不跳走');
        page.showModal();
        page.hideModal();
        assert.equal(page.messages.scrollTop, 40, '開關視窗也不跳走');
        page.toggle.click();
        page.open();
        assert.equal(page.messages.scrollTop, 40, '收起來看一眼清單，再打開還在讀到的地方');
        page.tab('找資料');
        page.tab('問這頁');
        assert.equal(page.messages.scrollTop, 40, '切到別的分頁看一眼再回來也一樣');
        page.showModal();
        const question = await page.ask('還有呢');
        question.resolve({ text: '沒有了' });
        await tick();
        assert.equal(threads()[0].unread, true, '前提：視窗開著時看不到');
        page.hideModal();
        assert.equal(threads()[0].unread, false, '看到了就記下來，換頁後不再當成新的');
    },

    // 照著回答的步驟一項項點篩選：正在讀的還在畫面上，就不能跳走
    async changingConditionsKeepsReadingPlace() {
        const query = { value: 'view=issue' };
        const page = await openPage({ register: recordsPage(query) });
        page.open();
        page.tab('問操作');
        await askAndAnswer(page, '怎麼篩選');
        page.messages.scrollTop = 40;
        query.value = 'view=issue&risks=Low';
        page.handle.refresh();
        assert.equal(page.messages.scrollTop, 40);
        page.tab('問這頁');
        await askAndAnswer(page, '低風險的有幾筆');
        page.messages.scrollTop = 40;
        query.value = 'view=issue&risks=High';
        page.handle.refresh();
        assert(textOf(page.messages).includes('依先前的條件'));
        assert.equal(page.messages.scrollTop, 40, '「問這頁」也一樣');
        await askAndAnswer(page, '高風險的有幾筆');
        page.messages.scrollTop = 40;
        query.value = 'view=issue&risks=Low';
        page.handle.refresh();
        assert.equal(page.messages.scrollTop, page.bubbles.at(-1).offsetTop, '換回問過的條件，從那一串的最後一則看起');
    },

    // 等待中收起去做別的事是主要用法：回覆比面板長時停在最底，就得自己往上捲才讀得到開頭
    async replyArrivingOutOfSightReadsFromItsStart() {
        const page = await openPage({ register: recordsPage() });
        page.open();
        await askAndAnswer(page, '有幾筆');
        const startsAtLastReply = (p, why) => assert.equal(p.messages.scrollTop, p.bubbles.at(-1).offsetTop, why);
        startsAtLastReply(page, '看著等到的');
        const second = await page.ask('還有呢');
        page.toggle.click();
        second.resolve({ text: '第二題的回答' });
        await tick();
        page.open();
        startsAtLastReply(page, '收起時到的');
        const third = await page.ask('再來呢');
        page.tab('問操作');
        third.resolve({ text: '第三題的回答' });
        await tick();
        page.tab('問這頁');
        startsAtLastReply(page, '看別的分頁時到的');
        startsAtLastReply(await openPage({ register: recordsPage() }), '換頁後接著看');
        const fourth = await page.ask('最後一題');
        page.toggle.click();
        fourth.resolve({ text: '第四題的回答' });
        await tick();
        const next = await openPage({ script: 'reports', register: recordsPage({ value: 'days=7' }) });
        next.open();
        assert(textOf(next.messages).includes('以下依目前的條件'), '前提：回答後面還有這一頁的預設提問');
        startsAtLastReply(next, '還沒看就換頁');
    },

    async replyForAnotherTabKeepsReadingPlace() {
        const page = await openPage({ register: recordsPage() });
        page.open();
        page.tab('問操作');
        await askAndAnswer(page, '怎麼篩選');
        page.tab('問這頁');
        const question = await page.ask('哪一個最嚴重');
        page.tab('問操作');
        page.messages.scrollTop = 40;
        question.resolve({ text: '主機甲' });
        await tick();
        assert.equal(page.messages.scrollTop, 40);
        page.tab('問這頁');
        const failing = await page.ask('還有呢');
        page.tab('問操作');
        page.messages.scrollTop = 40;
        failing.reject('現在問的人比較多，請稍後再試');
        await tick();
        assert.equal(page.messages.scrollTop, 40, '沒有回覆也一樣');
    },

    // ── 對話保留 ─────────────────────────────────────────────────────────

    async pagingKeepsConversation() {
        const query = { value: 'view=issue&pageSize=20' };
        const page = await openPage({ register: recordsPage(query) });
        page.open();
        await askAndAnswer(page, '哪一個最嚴重');
        query.value = 'view=issue&pageSize=50&page=3';
        page.handle.refresh();
        assert.equal(page.bubbles.length, 2, '翻頁還是同一串');
        assert(!textOf(page.messages).includes('依先前的條件'));
    },

    async conversationSurvivesNavigation() {
        const first = await openPage();
        first.open();
        await askAndAnswer(first, '怎麼轉派');
        const second = await openPage({ script: 'hosts' });
        assert.equal(second.isOpen, true, '原本開著就直接開著');
        assert.equal(document.activeElement, document.body, '不搶焦點');
        assert.equal(second.all('is-fresh').length, 0, '不重播進場動畫');
        assert.equal(second.bubbles.length, 2);
        assert(textOf(second.messages).includes('回答：怎麼轉派'));
        assert(second.bubbles.every(b => textOf(b).includes('10:00')), '每則標時間');
        const question = await second.ask('那第二步呢');
        assert.deepEqual(question.body.messages.map(m => m.role), ['user', 'assistant', 'user'], '接著問會帶前一輪');
    },

    async pendingContinuesOnNextPage() {
        const first = await openPage({ register: recordsPage() });
        first.open();
        (await first.ask('哪一個最嚴重')).accept();
        await tick();
        const second = await openPage({ script: 'hosts', title: '主機' });
        assert.deepEqual(second.tabs(), ['前一頁', '問操作', '找資料'], '上一頁問的還看得到');
        assert(second.byClass('lf-ai__form').classList.contains('d-none'), '這一頁不能接著問上一頁的資料');
        server.progress.q1 = { id: 'q1', state: 'done', answer: { text: '主機甲最嚴重' } };
        await advance(1500);
        assert(textOf(second.messages).includes('主機甲最嚴重'));
        assert(textOf(second.messages).includes('在「問題查詢」問的'));
        await advance(30000);
        assert.equal(requestsTo(QUESTION).length, 1, '拿到回答後不再查');
    },

    async leavingBeforeResponseStillGetsAnswer() {
        const first = await openPage({ register: recordsPage() });
        first.open();
        (await first.ask('哪一個最嚴重')).arrive();   // 伺服器收到了，回應還沒回來就換頁
        const second = await openPage({ script: 'hosts' });
        await advance(1500);
        assert(!second.messageButton('重送'));
        server.progress.q1 = { id: 'q1', state: 'done', answer: { text: '主機甲最嚴重' } };
        await advance(1500);
        assert(textOf(second.messages).includes('主機甲最嚴重'));
    },

    async undeliveredQuestionCanBeResent() {
        const first = await openPage({ register: recordsPage() });
        first.open();
        await first.ask('哪一個最嚴重');   // 還沒送到伺服器就換頁
        const second = await openPage({ script: 'hosts' });
        await advance(1500);
        assert(textOf(second.messages).includes('請重送'));
        second.messageButton('重送').click();
        await tick();
        const { body } = server.questions[1];
        assert.deepEqual([body.mode, body.page, body.query], ['page', 'records', 'view=issues'], '重送的是原本那一頁、那組條件');
    },

    async sixthThreadDropsOldest() {
        const query = { value: 'n=0' };
        const page = await openPage({ register: recordsPage(query) });
        page.open();
        page.tab('問操作');
        await askAndAnswer(page, '怎麼轉派');
        page.tab('問這頁');
        for (let n = 1; n <= 4; n++) {
            query.value = `n=${n}`;
            await askAndAnswer(page, `第 ${n} 組`);
        }
        assert.equal(threads().length, 5);
        query.value = 'n=5';
        await askAndAnswer(page, '第 5 組');
        assert.deepEqual(threads().map(t => t.query && t.mode === 'page' ? t.query : t.key), ['manual', 'n=2', 'n=3', 'n=4', 'n=5'], '最舊的一串消失，問操作還在');
    },

    async changedConditionsMarkOldThread() {
        const query = { value: 'risk=high' };
        const page = await openPage({ register: recordsPage(query) });
        page.open();
        await askAndAnswer(page, '有幾筆');
        assert(!textOf(page.messages).includes('依先前的條件'));
        query.value = 'risk=low';
        page.handle.refresh();
        assert(textOf(page.messages).includes('依先前的條件'));
        assert(textOf(page.messages).includes('回答：有幾筆'), '舊對話還看得到');
        const question = await page.ask('現在呢');
        assert.equal(question.body.query, 'risk=low');
        assert.equal(question.body.messages.length, 1, '不同條件的數字不接在同一串');
        question.resolve({ text: '零筆' });
        await tick();
        query.value = 'risk=high';
        page.handle.refresh();
        assert.equal((await page.ask('再問')).body.messages.length, 3, '換回原條件接著原本那串');
    },

    async anotherUserSeesNothing() {
        const first = await openPage({ userId: 7 });
        first.open();
        await askAndAnswer(first, '只有我知道');
        const second = await openPage({ userId: 8 });
        second.open();
        assert.equal(second.bubbles.length, 0);
        assert(!textOf(second.messages).includes('只有我知道'));
        assert(![...sessionStorage.map.values()].some(v => v.includes('只有我知道')), '在別的分頁換人登入，這個分頁也不留前一人的');
    },

    async backButtonShowsLatestConversation() {
        const first = await openPage();
        first.open();
        await askAndAnswer(first, '第一頁問的');
        first.messages.scrollTop = 40;
        await first.back();
        assert.equal(first.messages.scrollTop, 40, '沒有新的就還在讀到的地方');
        const second = await openPage({ script: 'hosts' });
        await askAndAnswer(second, '第二頁問的');
        await first.back();
        assert(textOf(first.messages).includes('回答：第二頁問的'), '後一頁問的還在');
        assert.equal(first.messages.scrollTop, first.bubbles.at(-1).offsetTop, '從後一頁那則回答的開頭讀');
        (await first.ask('再問')).accept();
        await tick();
        assert.equal(threads()[0].messages.length, 5, '存回去時沒有蓋掉後一頁的');

        const third = await openPage({ script: 'hosts' });
        third.cancel.click();
        await first.back();
        assert.equal(first.input.disabled, false, '在等的那一題已在別頁取消，不再鎖住');
        await advance(30000);
        assert.equal(requestsTo(QUESTION).length, 0, '也不再查它的進度');
    },

    // 送出中就換頁再按「上一頁」：接著等的是同一題，送出的結果晚到不能把它取消
    async backWhileSendingKeepsWaiting() {
        for (const late of ['accept', 'lose']) {
            const first = await openPage();
            first.open();
            const question = await first.ask(`晚到的是 ${late}`);
            question.arrive();
            await openPage({ script: 'hosts' });
            await first.back();
            question[late]();
            await tick();
            assert.deepEqual(requestsTo(QUESTION, 'DELETE'), [], `${late}：沒有人取消`);
            server.progress[question.id] = { id: question.id, state: 'done', answer: { text: `${late} 等到了` } };
            await advance(1500);
            assert(textOf(first.messages).includes(`${late} 等到了`));
        }
    },

    async loginPageClearsConversations() {
        const page = await openPage();
        page.open();
        await askAndAnswer(page, '怎麼轉派');
        assert.equal(stored().length, 1, '前提：有存下來');
        sessionStorage.setItem('lf.other', '別的功能');
        const byId = new Map();
        const parent = page.dom.newElement('div');
        document.getElementById = id => {
            if (!byId.has(id)) byId.set(id, parent.appendChild(page.dom.newElement('div')));
            return byId.get(id);
        };
        document.querySelector = () => null;
        await load('pages/login.js').catch(() => { /* 登入頁其他部分用不到的瀏覽器功能不在替身內 */ });
        assert.equal(stored().length, 0, '進登入頁後對話已清空');
        assert.equal(sessionStorage.getItem('lf.other'), '別的功能', '只清自己的');
    },

    async blockedStorageStillChats() {
        Object.defineProperty(globalThis, 'sessionStorage', { configurable: true, get() { throw new Error('SecurityError'); } });
        const page = await openPage();
        page.open();
        await askAndAnswer(page, '怎麼轉派');
        assert(textOf(page.messages).includes('回答：怎麼轉派'));
        assert.equal((await page.ask('然後呢')).body.messages.length, 3, '同一頁內仍接得下去');
    },

    async brokenStorageStartsEmpty() {
        await openPage();
        assert.equal(stored().length, 1, '前提：換頁會讀這一份');
        sessionStorage.setItem(stored()[0][0], '{壞掉');
        const page = await openPage();
        page.open();
        assert.equal(page.bubbles.length, 0);
    },

    // 分頁可以開著跨過站台升級：訊息的欄位改過時，照舊讀會畫不出來，連圖示都不會出現
    async upgradedSiteStartsEmpty() {
        const before = await openPage({ version: 'v1.0.88.2' });
        before.open();
        await askAndAnswer(before, '升級前問的');
        const after = await openPage({ version: 'v1.0.88.3' });
        assert(after.toggle, '圖示照常出現');
        after.open();
        assert.equal(after.bubbles.length, 0);
        assert(!stored().some(([, value]) => value.includes('升級前問的')), '上一版的內容也不留著');
    },

    // ── 等待 ─────────────────────────────────────────────────────────────

    async waitingShowsPlaceAndSeconds() {
        const page = await openPage();
        assert(page.status.classList.contains('d-none'));
        page.open();
        (await page.ask('怎麼轉派')).accept('queued', 2);
        await tick();
        assert(!page.status.classList.contains('d-none'));
        assert(textOf(page.status).includes('排在第 2 位'));
        const seconds = [];
        for (let i = 0; i < 3; i++) {
            seconds.push(/已等 (\d+) 秒/.exec(textOf(page.status))[1]);
            await advance(1000);
        }
        assert.deepEqual(seconds, ['0', '1', '2'], '每秒更新');
        server.progress.q1 = { id: 'q1', state: 'running', position: 0 };
        await advance(1500);
        assert(textOf(page.status).includes('AI 回答中'));
        server.progress.q1 = { id: 'q1', state: 'done', answer: { text: '這樣做' } };
        await advance(1500);
        assert(page.status.classList.contains('d-none'));
        const checks = requestsTo(QUESTION);
        assert(checks.length > 0 && checks.every(r => r.headers['X-Lf-Background'] === '1'), '查進度不延長閒置登出');
        const before = server.requests.length;
        await advance(30000);
        assert.equal(server.requests.length, before, '結束後不再查');
        assert.equal(pendingTimers(), 0);
    },

    async replyWhileClosedShowsDot() {
        const page = await openPage();
        page.open();
        const question = await page.ask('怎麼轉派');
        page.toggle.click();
        assert.equal(page.isOpen, false, '等待中可以收起');
        question.resolve({ text: '這樣做' });
        await tick();
        assert(page.toggle.classList.contains('has-unread'));
        assert(page.toggle.classList.contains('is-nudged'), '輕彈一次');
        assert(page.toggle.getAttribute('aria-label').includes('有新的回覆'));
        assert.equal(page.live, 'AI 已回覆', '報讀軟體聽得到');
        page.toggle.fire('animationend');
        assert(!page.toggle.classList.contains('is-nudged'));
        const next = await openPage({ script: 'hosts' });
        assert(next.toggle.classList.contains('has-unread'), '換頁後提示還在');
        next.open();
        assert(!next.toggle.classList.contains('has-unread'), '打開就消失');
        assert(textOf(next.messages).includes('這樣做'));
    },

    async replyWhileOpenHasNoDot() {
        const page = await openPage();
        page.open();
        await askAndAnswer(page, '怎麼轉派');
        assert(!page.toggle.classList.contains('has-unread'));
        assert(!page.toggle.classList.contains('is-nudged'));
    },

    async replyOnAnotherTabMarksThatTab() {
        const page = await openPage({ register: recordsPage() });
        page.open();
        const question = await page.ask('哪一個最嚴重');
        page.tab('問操作');
        assert.equal(page.input.disabled, true, '同時只有一題');
        question.resolve({ text: '主機甲' });
        await tick();
        const tab = page.all('btn').find(b => textOf(b) === '問這頁');
        assert(tab.classList.contains('has-unread'));
        page.tab('問這頁');
        assert(!tab.classList.contains('has-unread'));
        assert(textOf(page.messages).includes('主機甲'));
    },

    async failureKeepsQuestion() {
        const page = await openPage();
        page.open();
        const question = await page.ask('怎麼轉派');
        assert.equal(page.messages.scrollTop, page.messages.scrollHeight, '看得到等待中的三點');
        question.reject('現在問的人比較多，請稍後再試');
        await tick();
        assert(textOf(page.messages).includes('現在問的人比較多，請稍後再試'), '伺服器的說明原樣顯示');
        assert.equal(page.messages.scrollTop, page.messages.scrollHeight, '說明在那則問題的最下面');
        assert.equal(page.input.value, '怎麼轉派', '輸入框還有原問題');
        assert.equal(page.live, 'AI 沒有回覆，可以重送', '報讀軟體聽得到');
        assert.equal(page.input.disabled, false);
        assert.equal(document.activeElement, page.input);
        page.messageButton('重送').click();
        await tick();
        assert.equal(page.input.value, '');
        assert.deepEqual(server.questions[1].body.messages, [{ role: 'user', content: '怎麼轉派' }]);
        server.questions[1].resolve({ text: '這樣做' });
        await tick();
        assert.equal(page.bubbles.length, 2, '重送不留下兩則一樣的問題');
        assert.equal(page.messageButton('重送'), null);
    },

    async failedStateUsesServerReason() {
        const page = await openPage();
        page.open();
        (await page.ask('怎麼轉派')).accept();
        await tick();
        server.progress.q1 = { id: 'q1', state: 'failed', message: 'AI 暫時無法連線' };
        await advance(1500);
        assert(textOf(page.messages).includes('AI 暫時無法連線'));
    },

    async missingQuestionOffersResend() {
        const page = await openPage();
        page.open();
        (await page.ask('怎麼轉派')).accept();
        await tick();
        delete server.progress.q1;   // 站台重新啟動
        await advance(1500);
        assert(textOf(page.messages).includes('這題沒有等到回覆'));
        assert(textOf(page.messages).includes('怎麼轉派'));
        assert(page.messageButton('重送'));
        assert.equal(pendingTimers(), 0);
    },

    async offlineRetriesThenGivesUp() {
        const page = await openPage();
        page.open();
        (await page.ask('怎麼轉派')).accept();
        await tick();
        server.progress.q1 = 'offline';
        await advance(1500);
        assert(!page.messageButton('重送'), '斷線一下還會再試');
        await advance(120000);
        assert.equal(requestsTo(QUESTION).length, 8, '有次數上限');
        assert(page.messageButton('重送'));
        assert.equal(pendingTimers(), 0);
    },

    async cancelFreesTheQuestion() {
        const page = await openPage();
        page.open();
        (await page.ask('怎麼轉派')).accept();
        await tick();
        page.cancel.click();
        await tick();
        assert.deepEqual(requestsTo(QUESTION, 'DELETE').map(r => r.url), ['/api/ai/questions/q1']);
        assert(textOf(page.messages).includes('已取消'));
        assert.equal(page.input.value, '怎麼轉派');
        await advance(30000);
        assert.equal(requestsTo(QUESTION).length, 0, '取消後不再查進度');
    },

    async cancelOnNextPageKeepsFocusInside() {
        const first = await openPage({ register: recordsPage() });
        first.open();
        (await first.ask('哪一個最嚴重')).accept();
        await tick();
        const second = await openPage({ script: 'hosts' });
        second.cancel.click();
        assert(second.byClass('lf-ai__form').classList.contains('d-none'), '前提：這個分頁沒有輸入框');
        assert(second.panel.contains(document.activeElement) && document.activeElement !== second.input, '焦點在看得到的地方，Esc 收得起來');
    },

    async lostResponseDoesNotBlockResend() {
        const page = await openPage();
        page.open();
        const question = await page.ask('怎麼轉派');
        question.arrive();   // 伺服器收下了，答覆在路上斷線
        question.lose();
        await tick();
        assert(page.messageButton('重送'));
        assert.deepEqual(requestsTo(QUESTION, 'DELETE').map(r => r.url), ['/api/ai/questions/q1'], '取消那一題，重送才不會被擋');
        page.messageButton('重送').click();
        await tick();
        server.questions[1].reject('你還有一題在處理中', 429);
        await tick();
        assert.equal(requestsTo(QUESTION, 'DELETE').length, 1, '伺服器有答覆的失敗不必取消');
    },

    async cancelBeforeAcceptedStillFrees() {
        const page = await openPage();
        page.open();
        const question = await page.ask('怎麼轉派');
        page.cancel.click();
        question.accept();
        await tick();
        assert.deepEqual(requestsTo(QUESTION, 'DELETE').map(r => r.url), ['/api/ai/questions/q1', '/api/ai/questions/q1'], '立刻取消；取消先到伺服器時，回應回來再取消一次，不佔名額');
        await advance(30000);
        assert.equal(requestsTo(QUESTION).length, 0);
    },

    async replyDoesNotStealFocusFromPage() {
        const page = await openPage();
        page.open();
        const question = await page.ask('怎麼轉派');
        assert(page.panel.contains(document.activeElement), '等待中焦點仍在面板內，Esc 有作用');
        document.body.focus();
        question.resolve({ text: '這樣做' });
        await tick();
        assert.equal(document.activeElement, document.body, '使用者已經回頁面做事');
    },

    // ── 動態 ─────────────────────────────────────────────────────────────

    async entranceAnimationPlaysOnce() {
        const page = await openPage();
        page.open();
        assert(page.byClass('lf-ai__prompts').classList.contains('is-fresh'), '第一次打開，預設提問依序出現');
        page.toggle.click();
        page.open();
        assert(!page.byClass('lf-ai__prompts').classList.contains('is-fresh'), '之後不再重播');
        await askAndAnswer(page, '怎麼轉派');
        const fresh = () => page.bubbles.map(b => b.classList.contains('is-fresh'));
        assert.deepEqual(fresh(), [false, true], '只有剛到的回答帶進場動畫');
        page.tab('找資料');
        page.tab('問操作');
        assert.deepEqual(fresh(), [false, false], '重畫舊訊息不重播');
    },

    // ── 回答內容 ─────────────────────────────────────────────────────────

    async answerListsBasisAndTruncation() {
        const page = await openPage({ register: recordsPage() });
        page.open();
        await askAndAnswer(page, '有幾筆', { text: '共 12 筆', truncated: true, basis: [{ label: '高風險日', value: '12' }, { label: '問題', value: '前 20 筆／共 34 筆' }] });
        const items = page.byClass('lf-ai__basis').children.map(textOf);
        assert.deepEqual(items, ['高風險日 12', '問題 前 20 筆／共 34 筆']);
        assert(textOf(page.messages).includes('依據的資料（2 項）'));
        assert(textOf(page.messages).includes('被切斷'));
        await askAndAnswer(page, '還有呢', { text: '沒有了', truncated: false, basis: [] });
        assert.equal(page.all('lf-ai__basis').length, 1, '沒有依據就不列');
    },

    // 「這頁沒有這項資料」時去哪裡看：連結由伺服器列出，帶站台前綴
    async answerLinksToOtherPages() {
        const page = await openPage({ script: 'dashboard', base: '/lf', register: recordsPage() });
        page.open();
        await askAndAnswer(page, 'DC01 怎麼了', { text: '這頁沒有這項資料，可以到問題查詢看。', basis: [], elsewhere: [{ name: '問題查詢', path: '/records' }, { name: '報表', path: '/reports' }] });
        assert(textOf(page.messages).includes('這頁沒有的資料可以到'));
        assert.deepEqual(page.links().map(a => [textOf(a).trim(), a.href]), [['問題查詢', '/lf/records'], ['報表', '/lf/reports']]);
        await askAndAnswer(page, '怎麼匯出', { text: '按匯出。', basis: [], elsewhere: [] });
        assert.equal(page.links().length, 2, '沒有列就不顯示');
    },

    async fetchedLogCountIsShown() {
        const page = await openPage({ register: recordsPage() });
        page.open();
        await askAndAnswer(page, '為什麼', { text: '因為', fetchedLogCount: 5 });
        assert(textOf(page.messages).includes('已取回現場事件 5 則納入分析'));
        await askAndAnswer(page, '還有呢', { text: '沒有', fetchedLogCount: null });
        assert(!textOf(page.bubbles.at(-1)).includes('現場事件'));
    },

    async aiTextIsNeverParsedAsHtml() {
        const page = await openPage();
        page.open();
        await askAndAnswer(page, '<b>問</b>', { text: '**重點**<img src=x onerror=alert(1)>' });
        assert.equal(page.panel.find(n => n.tagName === 'IMG'), null);
        assert.equal(textOf(page.panel.find(n => n.tagName === 'STRONG')), '重點');
        assert.equal(page.panel.find(n => n.innerHTML), null, '整個面板沒有用到 innerHTML');
        assert(textOf(page.messages).includes('<b>問</b>'));
    },

    async historyStaysAlternatingAndBounded() {
        const page = await openPage();
        page.open();
        await askAndAnswer(page, '一', { text: `${'長'.repeat(1499)}😀尾巴` });
        (await page.ask('二')).reject('忙碌');
        await tick();
        const { messages } = (await page.ask('三')).body;
        assert.deepEqual(messages.map(m => m.role), ['user', 'assistant', 'user'], '失敗的那則不進歷史');
        assert.equal(messages[1].content, '長'.repeat(1499), '不留半個表情符號');
    },

    async tenTurnsThenAsksToClear() {
        const page = await openPage();
        page.open();
        for (let n = 1; n <= 10; n++) await askAndAnswer(page, `第 ${n} 題`);
        assert.equal(page.turns, '已問 10／10 題');
        await page.ask('第 11 題');
        assert.equal(server.questions.length, 10, '不送出');
        assert.equal(page.input.value, '第 11 題', '打好的字還在');
        assert(page.dom.toasts.some(t => textOf(t).includes('10 輪上限')));
        page.clear.click();
        assert.equal(page.turns, '已問 0／10 題');
        await page.ask('重新開始');
        assert.equal(server.questions.length, 11);
    },

    async fullConversationIsShownBeforeClearing() {
        const page = await openPage({ register: recordsPage() });
        page.open();
        page.tab('問操作');
        for (let n = 1; n <= 10; n++) await askAndAnswer(page, `第 ${n} 題`);
        page.tab('問這頁');
        await askAndAnswer(page, '怎麼匯出');
        page.messageButton('改用問操作再問一次').click();
        await tick();
        assert.equal(server.questions.length, 11, '不送出');
        assert.equal(page.activeTab(), '問操作', '停在滿了的那一串，照提示清除才不會清錯');
    },

    async openPanelTellsAnalysisIsRunning() {
        server.running = true;
        const first = await openPage();
        first.open();
        await tick();
        const second = await openPage({ script: 'hosts' });
        assert.equal(requestsTo(/run-activity/).length, 2, '開著換頁也要說');
        assert(!second.panel.find(n => n.textContent === '分析執行中，AI 回應可能較慢。').classList.contains('d-none'));
        second.toggle.click();
        await openPage();
        assert.equal(requestsTo(/run-activity/).length, 2, '收著就不問');
    },

    // ── 找資料 ───────────────────────────────────────────────────────────

    async findAppliesOnThisPageAndRestores() {
        const query = { value: 'risk=low' };
        const applied = [];
        const page = await openPage({ register: recordsPage(query, { applyQuery: q => { applied.push(q); query.value = q; } }) });
        page.open();
        page.tab('找資料');
        const question = await askAndAnswer(page, '上週高風險', found({
            query: 'riskLevels=高&from=2026-12-14', notes: ['今天的資料要等夜間分析後才看得到'],
            applied: [{ label: '風險', value: '高', isDefault: false }, { label: '狀態', value: '待處理', isDefault: true }]
        }));
        assert.equal(question.body.mode, 'find');
        assert.deepEqual(applied, ['riskLevels=高&from=2026-12-14'], '直接套用整組條件');
        const text = textOf(page.messages);
        assert(text.includes('已帶入：') && text.includes('風險 高') && text.includes('狀態 待處理（預設）') && text.includes('夜間分析'));
        await advance(500);
        page.messageButton('還原').click();
        assert.equal(applied.at(-1), 'risk=low', '還原成帶入前的查詢字串');
        assert(textOf(page.messages).includes('已還原'));
        assert.equal(page.messageButton('還原'), null);
        assert.equal((await page.ask('昨天的')).body.messages.length, 1, '一句話就是完整條件，不帶前一句');
    },

    // 放大的面板蓋住右側：條件帶進這一頁後縮回預設大小，結果才看得到
    async findAppliedHereShrinksWidePanel() {
        const query = { value: 'view=issues' };
        const page = await openPage({ register: recordsPage(query, { applyQuery: q => { query.value = q; } }) });
        page.open();
        page.button('放大').click();
        page.tab('找資料');
        await askAndAnswer(page, '找磁碟問題', found({ query: 'view=issues&keyword=disk' }));
        assert.equal(page.root.classList.contains('is-wide'), false, '帶入後要縮回');

        page.button('放大').click();
        await advance(500);   // 剛出現的「還原」不接連點的第二下
        page.messageButton('還原').click();
        assert.equal(page.root.classList.contains('is-wide'), false, '還原也是換掉這一頁的結果');
    },

    async narrowWindowApplyKeepsWidePreference() {
        const query = { value: 'view=issues' };
        const page = await openPage({ register: recordsPage(query, { applyQuery: q => { query.value = q; } }) });
        page.open();
        page.button('放大').click();
        page.tab('找資料');
        // 視窗縮到 992px 以下：看起來本來就是一般大小，記住的選擇不清掉
        window.matchMedia('(min-width: 992px)').matches = false;
        await askAndAnswer(page, '找磁碟問題', found({ query: 'view=issues&keyword=disk' }));
        assert.equal(page.root.classList.contains('is-wide'), true);
    },

    async fontScaleChangeResizesInput() {
        const page = await openPage({ register: recordsPage() });
        page.open();
        fakeHeight(page);
        type(page, '很長的一句話');
        const height = () => page.input.style['--lf-ai-input-height'];
        assert.equal(height(), '90px');
        Object.defineProperty(page.input, 'scrollHeight', { configurable: true, get: () => 140 });
        window.dispatchEvent({ type: 'lf:font-scale' });
        assert.equal(height(), '140px');
    },

    async findOptionsAskFirst() {
        const query = { value: 'risk=low' };
        const applied = [];
        const page = await openPage({ register: recordsPage(query, { applyQuery: q => { applied.push(q); query.value = q; } }) });
        page.open();
        page.tab('找資料');
        await askAndAnswer(page, 'WEB 的問題', found({
            choiceLabel: '主機', choiceNote: '「WEB」有 2 台，請選一個：', applied: [{ label: '時間', value: '上週', isDefault: false }],
            choices: [{ label: 'WEB01', query: 'hostIds=1' }, { label: '全部', query: 'hostIds=1,2' }]
        }));
        assert.deepEqual(applied, [], '要先選，不直接套用');
        assert(textOf(page.messages).includes('「WEB」有 2 台，請選一個：'));
        assert(textOf(page.messages).includes('其他條件：時間 上週'));
        page.messageButton('WEB01').click();
        assert.deepEqual(applied, ['hostIds=1']);
        assert(textOf(page.messages).includes('已帶入：主機 WEB01'), '說得出選的是哪個條件');
        assert.equal(page.messageButton('全部'), null, '選了就換掉選項，不會連點到另一個');
        page.messageButton('還原').click();
        assert.equal(applied.length, 1, '「還原」出現在剛按的位置，連點兩下的第二下不算');
        await advance(500);
        page.messageButton('還原').click();
        assert.equal(applied.at(-1), 'risk=low');
    },

    async findRestoreSurvivesNextFailure() {
        const query = { value: 'risk=low' };
        const page = await openPage({ register: recordsPage(query, { applyQuery: q => { query.value = q; } }) });
        page.open();
        page.tab('找資料');
        await askAndAnswer(page, '上週高風險', found({ query: 'risk=high' }));
        const second = await page.ask('怪怪的');
        page.cancel.click();
        second.resolve(found({ query: 'risk=none' }));
        await tick();
        assert.equal(query.value, 'risk=high', '取消的那一句不帶入');
        await askAndAnswer(page, '天氣如何', found({ notes: ['看不出要找什麼'] }));
        await advance(500);
        page.messageButton('還原').click();
        assert.equal(query.value, 'risk=low', '畫面上還是第一句的條件，仍可還原');
        assert.equal(page.messageButton('還原'), null);
    },

    async findRestoreSurvivesReload() {
        const query = { value: 'risk=low' };
        const options = { register: recordsPage(query, { applyQuery: q => { query.value = q; } }) };
        const page = await openPage(options);
        page.open();
        page.tab('找資料');
        await askAndAnswer(page, '上週高風險', found({ query: 'risk=high', applied: [{ label: '風險', value: '高', isDefault: false }] }));
        const reloaded = await openPage(options);
        assert.equal(server.questions.length, 1);
        await advance(500);
        reloaded.messageButton('還原').click();
        assert.equal(query.value, 'risk=low', '重新整理後還原得回帶入前的條件');
        assert(textOf(reloaded.messages).includes('已還原'));
        query.value = 'risk=default';   // 離開再回來，條件回到這頁的預設
        const back = await openPage(options);
        assert(textOf(back.messages).includes('會帶入：風險 高'), '條件已經不在畫面上，讓人再帶入一次');
        assert.equal(back.messageButton('還原'), null);
        back.messageButton('帶入條件').click();
        await advance(500);
        back.messageButton('還原').click();
        assert.equal(query.value, 'risk=default', '還原的是這次帶入前的條件');
    },

    // 頁面會把多選的值改成畫面上的順序、加上排序與筆數再寫回網址：條件沒變，仍要還原得回去
    async findStaysAppliedWhenOnlySortedOrReordered() {
        const query = { value: 'from=&to=' };
        const options = { register: recordsPage(query, { applyQuery: q => { query.value = q; } }) };
        const page = await openPage(options);
        page.open();
        page.tab('找資料');
        await askAndAnswer(page, '改過哪些規則', found({ query: 'from=2026-12-14&actions=rule_create,rule_update', applied: [{ label: '動作', value: '新增規則、修改規則', isDefault: false }] }));
        query.value = '?from=2026-12-14&actions=rule_update%2Crule_create&sort=hostCount&dir=asc&page=2&pageSize=50';
        const reloaded = await openPage(options);
        assert(textOf(reloaded.messages).includes('已帶入：動作 新增規則、修改規則'));
        await advance(500);
        reloaded.messageButton('還原').click();
        assert.equal(query.value, 'from=&to=');

        query.value = 'from=2026-12-14&actions=rule_create';
        assert(textOf((await openPage(options)).messages).includes('會帶入'), '少了一個就是另一組條件');
    },

    // 稽核頁沒有「問這頁」，自己改了條件之後一樣要看得出面板上那一組已經不在畫面上
    async findNoticesConditionsChangedByHand() {
        const query = { value: 'from=2026-12-17' };
        const options = { script: 'audit', register: { getQuery: () => query.value, applyQuery: q => { query.value = q; } } };
        const page = await openPage(options);
        page.open();
        page.tab('找資料');
        await askAndAnswer(page, '昨天的登入失敗', found({ page: 'audit', query: 'actions=login_failed', applied: [{ label: '動作', value: '登入失敗', isDefault: false }] }));
        const reloaded = await openPage(options);
        assert(reloaded.messageButton('還原'), '前提：重新整理後條件還在畫面上');
        query.value = 'actions=login_failed&userId=7';
        reloaded.handle.refresh();
        assert(textOf(reloaded.messages).includes('會帶入'));
        assert.equal(reloaded.messageButton('還原'), null, '還原會蓋掉剛改的條件');
        assert(reloaded.messageButton('帶入條件'));
    },

    // 同一次載入裡帶入後自己又改了條件：「還原」會把剛改的一起蓋回去
    async findChangedByHandWithoutReloadDropsRestore() {
        const query = { value: 'from=2026-12-17' };
        const page = await openPage({ script: 'audit', register: { getQuery: () => query.value, applyQuery: q => { query.value = q; } } });
        page.open();
        page.tab('找資料');
        await askAndAnswer(page, '昨天的登入失敗', found({ page: 'audit', query: 'actions=login_failed', applied: [{ label: '動作', value: '登入失敗', isDefault: false }] }));
        assert(page.messageButton('還原'), '前提：剛帶入時可以還原');
        query.value = 'actions=login_failed&sort=user&page=2';
        page.handle.refresh();
        assert(page.messageButton('還原'), '只是排序翻頁，還是同一組條件');
        query.value = 'actions=login_failed&result=denied';
        page.handle.refresh();
        assert.equal(page.messageButton('還原'), null);
        page.messageButton('帶入條件').click();
        await advance(600);
        page.messageButton('還原').click();
        assert.equal(query.value, 'actions=login_failed&result=denied', '還原回到的是這次帶入前');
        query.value = 'from=2026-12-01';
        page.handle.refresh();
        assert(!textOf(page.messages).includes('已還原'), '還原後又改了條件，不再寫已還原');
    },

    async findForUnknownPageShowsConditionsOnly() {
        const page = await openPage({ script: 'dashboard' });
        page.open();
        page.tab('找資料');
        await askAndAnswer(page, '找主機', found({ page: 'hosts', query: 'q=dc', applied: [{ label: '主機', value: 'dc', isDefault: false }] }));
        assert(textOf(page.messages).includes('主機'));
        assert.equal(page.links().length, 0, '這一版還不認得的頁面不給連結，也不出錯');
        assert.equal(page.input.disabled, false);
    },

    async findElsewhereGivesLink() {
        const page = await openPage({ script: 'dashboard', base: '' });
        page.open();
        page.tab('找資料');
        await askAndAnswer(page, '上週高風險', found({ query: 'view=issue&risks=High' }));
        assert.deepEqual(page.links().map(a => [textOf(a), a.href]), [['開啟問題查詢', '/records?view=issue&risks=High']]);
        assert.equal(page.messageButton('還原'), null);
        page.links()[0].fire('click');
        assert.equal(page.isOpen, true, '桌機的面板不擋頁面，開著過去');

        const phone = await openPage({ script: 'dashboard', base: '', narrow: true });
        phone.links()[0].fire('click');
        assert.equal(phone.isOpen, false, '手機的面板蓋住整頁，先收起才看得到清單');
    },

    async findCarriedOverCountsAsApplied() {
        const from = await openPage({ script: 'dashboard', base: '' });
        from.open();
        from.tab('找資料');
        await askAndAnswer(from, '上週高風險', found({ query: 'riskLevels=高&from=2026-12-14&view=issue', applied: [{ label: '風險', value: '高', isDefault: false }] }));

        const query = { value: '?view=issue&from=2026-12-14&riskLevels=%E9%AB%98&pageSize=20' };   // 頁面寫回網址的順序不同
        const page = await openPage({ register: recordsPage(query, { applyQuery: q => { query.value = q; } }) });
        page.tab('找資料');
        assert(textOf(page.messages).includes('已帶入：風險 高'), '條件已經在畫面上');
        assert.equal(page.messageButton('帶入條件'), null);
        assert.equal(page.messageButton('還原'), null, '這一頁沒有帶入前的條件可以還原');

        query.value = '?view=issue';
        page.handle.refresh();
        page.messageButton('帶入條件').click();
        assert.equal(query.value, 'riskLevels=高&from=2026-12-14&view=issue', '自己改過條件後仍可再帶入一次');
        assert(page.messageButton('還原'));
    },

    async findNothingUsableExplains() {
        const page = await openPage({ register: recordsPage(undefined, { applyQuery: () => { throw new Error('不該呼叫'); } }) });
        page.open();
        page.tab('找資料');
        await askAndAnswer(page, '天氣如何', found({ notes: ['看不出要找什麼'] }));
        assert(textOf(page.messages).includes('看不出要找什麼'));
        assert.equal(page.links().length, 0);
    },

    // ── 放大 ─────────────────────────────────────────────────────────────

    async wideSurvivesNavigationAndCloseBringsIconBack() {
        const page = await openPage({ register: recordsPage() });
        page.open();
        page.button('放大').click();
        assert(page.root.classList.contains('is-wide'));
        assert.equal(page.button('放大'), null, '按了變「縮小」');
        const next = await openPage({ register: recordsPage() });
        assert(next.root.classList.contains('is-wide'), '換頁保留');
        assert(next.button('縮小'));
        next.byClass('lf-ai__close').click();
        assert.equal(next.isOpen, false, '藏圓形圖示的樣式要 is-wide 加 is-open，收起後圖示就回來');
        next.toggle.click();
        assert.equal(next.isOpen, true, '按圖示打得開');
        next.button('縮小').click();
        assert.equal(next.root.classList.contains('is-wide'), false);
    },

    async linkLeavingPageShrinks() {
        const page = await openPage({ register: recordsPage() });
        page.open();
        await askAndAnswer(page, '怎麼轉派', { text: '這樣做', chapters: [{ id: '05-handling', title: '處理' }] });
        page.button('放大').click();
        page.links()[0].click();
        assert.equal(page.root.classList.contains('is-wide'), false, '點連結離開時縮回');
        const next = await openPage({ register: recordsPage() });
        assert.equal(next.root.classList.contains('is-wide'), false, '下一頁是預設大小');
    },

    async keyboardFocusUnderWidePanelShrinks() {
        const page = await openPage({ register: recordsPage() });
        page.open();
        page.button('放大').click();
        page.panel.getBoundingClientRect = () => ({ left: 600, width: 700 });
        const link = left => Object.assign(document.createElement('a'), { getBoundingClientRect: () => ({ left, width: 80 }) });
        const wide = () => page.root.classList.contains('is-wide');

        page.fireDocument('focusin', link(100));
        assert(wide(), '沒被蓋住的不受影響');
        page.fireDocument('pointerdown');
        page.fireDocument('focusin', link(900));
        assert(wide(), '滑鼠點出來的焦點不算');
        page.fireDocument('keydown');
        const container = link(900);
        container.setAttribute('tabindex', '-1');
        page.fireDocument('focusin', container);
        assert(wide(), '程式聚焦用的容器不算');
        page.fireDocument('focusin', link(900));
        assert.equal(wide(), false, '鍵盤走到面板底下就縮回');
    },

    // 頁面要知道放大的面板蓋到哪裡、也要能把它收起來；面板寬窄開合一變就通知
    async pageCanAskWhereWidePanelCoversAndCloseIt() {
        let changes = 0;
        const page = await openPage({ register: { ...recordsPage(), onCoverChange: () => { changes++; } } });
        page.open();
        document.documentElement = { clientWidth: 1440 };
        page.panel.offsetWidth = 768;
        assert.equal(page.handle.coveredFrom(), null, '一般大小不算蓋住');
        let before = changes;
        page.button('放大').click();
        assert(changes > before, '放大時通知');
        assert.equal(page.handle.coveredFrom(), 672);
        before = changes;
        page.handle.close();
        assert(changes > before, '收起時通知');
        assert.equal(page.root.classList.contains('is-open'), false);
        assert.equal(page.root.classList.contains('is-wide'), true, '寬窄是使用者選的，收起不改');
        assert.equal(page.handle.coveredFrom(), null);
    },

    // 「上一頁」原樣放回舊頁：大小照後一頁最後的選擇，按鈕的字要跟著換
    async backButtonShowsCurrentSize() {
        const first = await openPage({ register: recordsPage() });
        first.open();
        for (const [press, wide, label] of [['放大', true, '縮小'], ['縮小', false, '放大']]) {
            const second = await openPage({ register: recordsPage() });
            second.button(press).click();
            await first.back();
            assert.equal(first.root.classList.contains('is-wide'), wide, `後一頁按了「${press}」`);
            assert(first.button(label), `後一頁按了「${press}」，回來的按鈕要寫「${label}」`);
        }
    },

    async linkOpenedElsewhereKeepsPanel() {
        for (const narrow of [false, true]) {
            const page = await openPage({ narrow, userId: narrow ? 8 : 7, register: recordsPage() });
            page.open();
            await askAndAnswer(page, '怎麼轉派', { text: '這樣做', chapters: [{ id: '05-handling', title: '處理' }] });
            if (!narrow) page.button('放大').click();
            for (const key of ['ctrlKey', 'metaKey', 'shiftKey']) {
                page.links()[0].fire('click', { [key]: true });
                assert.equal(page.isOpen, true, `${key}：這一頁沒有離開，不收起`);
                assert.equal(page.root.classList.contains('is-wide'), !narrow, `${key}：也不縮回`);
            }
        }
    },

    // ── 說明與輸入區 ─────────────────────────────────────────────────────

    async eachTabExplainsItself() {
        const page = await openPage({ register: recordsPage(undefined, { intro: '可以寫出主機名稱。' }) });
        page.open();
        const intro = () => textOf(page.byClass('lf-ai__intro'));
        assert.equal(intro(), 'AI 會看這一頁現在顯示的資料來回答。可以寫出主機名稱。');
        assert.equal(page.input.placeholder, '問這一頁的內容');
        page.tab('問操作');
        assert.equal(intro(), 'AI 會查操作說明書來回答，不看這一頁的資料。', '頁面補的那一句只接在「問這頁」');
        assert.equal(page.input.placeholder, '問系統怎麼操作');
        page.tab('找資料');
        assert.equal(intro(), '用一句話說要找什麼，AI 會換成篩選條件，帶你到結果。');
        assert.equal(page.input.placeholder, '描述要找的資料');

        const plain = await openPage({ userId: 8, register: recordsPage() });
        plain.open();
        assert.equal(textOf(plain.byClass('lf-ai__intro')), 'AI 會看這一頁現在顯示的資料來回答。');
    },

    async blankInputCannotSend() {
        const page = await openPage({ register: recordsPage() });
        page.open();
        assert.equal(page.send.disabled, true, '空白時停用');
        type(page, '   \n ');
        assert.equal(page.send.disabled, true, '只有空白字元也停用');
        type(page, '甲');
        assert.equal(page.send.disabled, false);
    },

    async inputHeightFollowsContentAndResetsAfterSend() {
        const page = await openPage({ register: recordsPage() });
        page.open();
        fakeHeight(page);
        const height = () => page.input.style['--lf-ai-input-height'];
        type(page, '一\n二\n三');
        assert.equal(height(), '90px', '打字會長高');
        await page.ask('一\n二\n三');
        assert.equal(height(), '30px', '送出後恢復一行');
    },

    async inputHeightFollowsWindowWidth() {
        const page = await openPage({ register: recordsPage() });
        page.open();
        let lines = 90;
        Object.defineProperty(page.input, 'scrollHeight', { configurable: true, get: () => lines });
        type(page, '很長的一句');
        lines = 150;   // 視窗縮窄，同樣的字多折了幾行
        page.resizeWindow();
        assert.equal(page.input.style['--lf-ai-input-height'], '150px');
    },

    // 佔寬度的捲軸：高度還是一行時量，多行內容會因捲軸變窄而多折一行
    async inputHeightIsMeasuredWithoutScrollbar() {
        const page = await openPage({ register: recordsPage() });
        page.open();
        Object.defineProperty(page.input, 'scrollHeight', { configurable: true, get() { return this.classList.contains('is-measuring') ? 58 : 82; } });
        type(page, '剛好兩行的字');
        assert.equal(page.input.style['--lf-ai-input-height'], '58px');
        assert.equal(page.input.classList.contains('is-measuring'), false, '量完要拿掉，超過上限才捲得動');
    },

    async failedQuestionPutBackCanBeSentAgain() {
        const page = await openPage({ register: recordsPage() });
        page.open();
        fakeHeight(page);
        const question = await page.ask('甲\n乙');
        question.reject('壞了');
        await tick();
        assert.equal(page.input.value, '甲\n乙', '前提：問題放回輸入框');
        assert.equal(page.send.disabled, false, '放回來的問題可以直接再送');
        assert.equal(page.input.style['--lf-ai-input-height'], '90px', '高度跟著內容');
    },

    async clearingDisablesSend() {
        const page = await openPage({ register: recordsPage() });
        page.open();
        fakeHeight(page);
        type(page, '甲');
        page.clear.click();
        assert.equal(page.send.disabled, true);
        assert.equal(page.input.style['--lf-ai-input-height'], '30px');
    },

    async waitingBlocksSendEvenWithText() {
        const page = await openPage({ register: recordsPage() });
        page.open();
        await page.ask('甲');
        type(page, '乙');
        assert.equal(page.send.disabled, true);
    }
};

await run(cases);
