/**
 * 彈窗關閉保護（core/modal-guard.js）的行為測試。實際執行 production 模組，只替換 DOM、window 事件與 Bootstrap。
 * 事件的 eventPhase 模擬瀏覽器：派發中非 0、派發完為 0（保護以它分辨「這次關閉是使用者觸發」）。
 */
import assert from 'node:assert/strict';
import { installDom } from './mini-dom.mjs';
import { loadButton } from './load-elements.mjs';
import { read } from './load-reply-modal.mjs';

function setup() {
    const dom = installDom();
    const originalCreate = document.createElement;
    let focused = null;
    const make = tag => {
        const el = originalCreate(tag);
        el.focus = () => { focused = el; };
        return el;
    };
    document.createElement = make;
    const hidden = [];
    const bootstrap = { Modal: { getInstance: modal => ({ hide: () => hidden.push(modal) }) } };
    const source = read('core', 'modal-guard.js').replace(/^import .*;$/gm, '').replace(/^export /gm, '');
    const guard = new Function('button', 'document', 'bootstrap', `${source}\nreturn { installModalGuard, clearModalGuard, markModalEdited, holdOpening: typeof holdOpening === 'function' ? holdOpening : undefined };`)(
        loadButton(dom), document, bootstrap);

    const listeners = {};
    const win = {
        addEventListener(type, handler, capture) {
            assert.equal(capture, true, `${type} 要掛在捕獲階段`);
            (listeners[type] ||= []).push(handler);
        }
    };
    guard.installModalGuard(win);

    const event = (type, target, extra = {}) => ({
        type, target, isTrusted: true, eventPhase: 0, defaultPrevented: false,
        preventDefault() { this.defaultPrevented = true; }, ...extra
    });
    const dispatch = ev => {
        ev.eventPhase = 1;
        for (const handler of listeners[ev.type] || []) handler(ev);
        return ev;
    };
    const fire = (type, target, extra) => { const ev = dispatch(event(type, target, extra)); ev.eventPhase = 0; return ev; };

    /** 一個彈窗：content 內有內文欄位與（可選的）頁尾兩顆按鈕 */
    function modal({ footer = true } = {}) {
        const node = (tag, className, parent) => {
            const el = make(tag);
            if (className) el.className = className;
            el.closest = selector => {
                for (let n = el; n; n = n._parent) {
                    if (selector === '.modal' && n.classList.contains('modal')) return n;
                    if (selector.includes('[aria-pressed]') && n.tagName === 'BUTTON'
                        && (n.getAttribute('aria-pressed') !== null || n.dataset.lfEdits !== undefined || n._parent?.dataset.lfEdits !== undefined)) return n;
                    if (selector === '[data-lf-view]' && n.dataset.lfView !== undefined) return n;
                    if (selector === '[data-bs-dismiss="modal"]' && n.getAttribute('data-bs-dismiss') === 'modal') return n;
                }
                return null;
            };
            parent?.appendChild(el);
            return el;
        };
        const root = node('div', 'modal');
        const content = node('div', 'modal-content', root);
        const body = node('div', 'modal-body', content);
        const field = node('textarea', '', body);
        field.isConnected = true;
        const parts = { root, content, body, field };
        if (footer) {
            parts.footer = node('div', 'modal-footer', content);
            parts.cancel = node('button', '', parts.footer);
            parts.cancel.setAttribute('data-bs-dismiss', 'modal');
            parts.cancel.textContent = '取消';
            parts.save = node('button', '', parts.footer);
            parts.save.textContent = '儲存';
        }
        parts.node = node;
        return parts;
    }

    /** 使用者的關閉動作：觸發事件派發到一半時 Bootstrap 同步發出 hide.bs.modal */
    function userClose(m, how = 'escape') {
        const trigger = how === 'escape' ? event('keydown', m.field, { key: 'Escape' })
            : event('click', how === 'backdrop' ? m.root : m.cancel);
        dispatch(trigger);
        const hide = fire('hide.bs.modal', m.root);
        trigger.eventPhase = 0;
        return hide.defaultPrevented;
    }
    const type = (m, target = m.field, extra) => fire('input', target, extra);
    const prompt = m => m.content.querySelector('.me-auto');
    const promptButton = (m, text) => {
        const out = [];
        const walk = n => { if (n.tagName === 'BUTTON' && n.textContent === text) out.push(n); n.children.forEach(walk); };
        walk(m.content);
        return out[0] ?? null;
    };
    return { guard, fire, event, dispatch, modal, userClose, type, prompt, promptButton, hidden, focused: () => focused };
}

const ways = ['escape', 'backdrop', 'cancel'];

const cases = {
    untouchedClosesDirectly() {
        const env = setup();
        const m = env.modal();
        for (const how of ways) assert.equal(env.userClose(m, how), false, how);
        assert.equal(env.prompt(m), null);
    },
    editedAsksForEveryUserClose() {
        for (const how of ways) {
            const env = setup();
            const m = env.modal();
            env.type(m);
            assert.equal(env.userClose(m, how), true, how);
            assert.equal(env.prompt(m).textContent, '尚未儲存，要放棄嗎？');
            assert.equal(env.focused().textContent, '繼續編輯', '焦點移到「繼續編輯」');
            assert.equal(m.root.classList.contains('lf-modal-asking'), true, '原頁尾由樣式藏起來');
        }
    },
    changeAlsoCounts() {
        const env = setup();
        const m = env.modal();
        env.fire('change', m.field);
        assert.equal(env.userClose(m), true);
    },
    askingTwiceKeepsOnePrompt() {
        const env = setup();
        const m = env.modal();
        env.type(m);
        env.userClose(m);
        assert.equal(env.userClose(m, 'backdrop'), true);
        assert.equal(m.footer.children.length, 2, '原頁尾不動');
        assert.equal(m.content.querySelectorAll('.lf-modal-guard').length, 1, '只有一列詢問');
    },
    keepEditingRestoresFooterAndFocus() {
        const env = setup();
        const m = env.modal();
        m.save.classList.add('d-none');   // 原本就藏著的按鈕不能被放出來
        m.field.value = '寫到一半';
        env.type(m);
        env.userClose(m);
        env.promptButton(m, '繼續編輯').click();
        assert.equal(env.prompt(m), null);
        assert.equal(m.cancel.classList.contains('d-none'), false);
        assert.equal(m.save.classList.contains('d-none'), true);
        assert.equal(env.focused(), m.field, '焦點回原欄位');
        assert.equal(m.field.value, '寫到一半');
        assert.equal(env.hidden.length, 0);
        assert.equal(env.userClose(m), true, '再關一次仍要問');
    },
    discardCloses() {
        const env = setup();
        const m = env.modal();
        env.type(m);
        env.userClose(m);
        env.promptButton(m, '放棄').click();
        assert.deepEqual(env.hidden, [m.root]);
        assert.equal(env.fire('hide.bs.modal', m.root).defaultPrevented, false);
        assert.equal(env.prompt(m), null);
        assert.equal(m.root.classList.contains('lf-modal-asking'), false, '頁尾要還原：視窗下次打開時按鈕不能還藏著');
    },
    programmaticHideIsNotBlocked() {
        const env = setup();
        const m = env.modal();
        env.type(m);
        assert.equal(env.fire('hide.bs.modal', m.root).defaultPrevented, false, '沒有任何使用者關閉動作');
        // 先前的 Esc／點擊沒有導致關閉（例如被下拉選單接走），之後的程式關閉不攔
        env.fire('keydown', m.field, { key: 'Escape' });
        env.fire('click', m.cancel);
        assert.equal(env.fire('hide.bs.modal', m.root).defaultPrevented, false);
    },
    otherClicksAndKeysAreNotCloseActions() {
        const env = setup();
        const m = env.modal();
        env.type(m);
        for (const trigger of [env.event('click', m.save), env.event('keydown', m.field, { key: 'Enter' })]) {
            env.dispatch(trigger);
            assert.equal(env.fire('hide.bs.modal', m.root).defaultPrevented, false, trigger.type);
            trigger.eventPhase = 0;
        }
    },
    reopenStartsOver() {
        const env = setup();
        const m = env.modal();
        env.type(m);
        env.userClose(m);
        env.fire('show.bs.modal', m.root);
        assert.equal(env.prompt(m), null, '上次的詢問收掉');
        assert.equal(m.root.classList.contains('lf-modal-asking'), false, '頁尾要還原');
        assert.equal(env.userClose(m), false);
    },
    clearedGuardStartsOver() {
        const env = setup();
        const m = env.modal();
        env.type(m);
        env.guard.clearModalGuard(m.root);
        assert.equal(env.userClose(m), false);
    },
    searchAndProgramEventsDoNotCount() {
        const env = setup();
        const m = env.modal();
        const search = m.node('input', '', m.body);
        search.type = 'search';
        env.type(m, search);
        env.fire('change', search);
        env.type(m, m.field, { isTrusted: false });
        env.fire('change', m.field, { isTrusted: false });
        assert.equal(env.userClose(m), false);
    },
    buttonChoicesCount() {
        // 切換鈕、標了 data-lf-edits 的快捷鈕（標在按鈕或外層）：沒打字也算改過
        const marks = {
            pressed: (m, btn) => btn.setAttribute('aria-pressed', 'false'),
            self: (m, btn) => { btn.dataset.lfEdits = ''; },
            parent: (m, btn) => { btn._parent.dataset.lfEdits = ''; }
        };
        for (const [kind, mark] of Object.entries(marks)) {
            const env = setup();
            const m = env.modal();
            const btn = m.node('button', '', m.node('div', '', m.body));
            btn.isConnected = true;
            mark(m, btn);
            env.fire('click', btn);
            assert.equal(env.userClose(m), true, kind);
            env.promptButton(m, '繼續編輯').click();
            assert.equal(env.focused(), btn, `${kind}：焦點回到剛才的選擇`);
        }
    },
    viewOnlyControlsDoNotCount() {
        // 檢視用的篩選（標在欄位或外層）不算；同一個彈窗的其他欄位照樣算
        for (const target of ['field', 'body']) {
            const env = setup();
            const m = env.modal();
            m[target].dataset.lfView = '';
            env.type(m);
            env.fire('change', m.field);
            assert.equal(env.userClose(m), false, target);
            env.type(m, m.save);
            assert.equal(env.userClose(m), true, target);
        }
    },
    programmaticEditCanBeMarked() {
        // 貼上清單後由程式勾選：沒有使用者事件，頁面自己記一筆；檢視用欄位也可以當回到的位置
        const env = setup();
        const m = env.modal();
        m.field.dataset.lfView = '';
        env.guard.markModalEdited(m.field);
        assert.equal(env.userClose(m), true);
        env.promptButton(m, '繼續編輯').click();
        assert.equal(env.focused(), m.field);
    },
    hiddenFieldFallsBackToModal() {
        const env = setup();
        const m = env.modal();
        let modalFocused = false;
        m.root.focus = () => { modalFocused = true; };
        env.type(m);
        m.field.offsetParent = null;   // 還在文件裡但被藏起來
        env.userClose(m);
        env.promptButton(m, '繼續編輯').click();
        assert.equal(modalFocused, true, '焦點退到彈窗本身，Esc 仍有作用');
    },
    plainButtonsDoNotCount() {
        const env = setup();
        const m = env.modal();
        env.fire('click', m.node('button', '', m.body));
        const chip = m.node('button', '', m.body);
        chip.setAttribute('aria-pressed', 'false');
        env.fire('click', chip, { isTrusted: false });
        assert.equal(env.userClose(m), false);
    },
    exemptModalIsNotGuarded() {
        const env = setup();
        const m = env.modal();
        m.root.dataset.lfGuard = 'off';
        env.type(m);
        assert.equal(env.userClose(m), false);
    },
    noteIsShownUnderQuestion() {
        const env = setup();
        const m = env.modal();
        m.root.dataset.lfGuardNote = '草稿已自動保留。';
        env.type(m);
        env.userClose(m);
        assert.equal(env.prompt(m).children[1].textContent, '草稿已自動保留。');
    },
    promptIsItsOwnRowAndLeavesFootersAlone() {
        // 兩個頁尾、頁面自己以 d-none 切換顯示（群組成員視窗）：詢問列不寄放在任何一個裡面
        const env = setup();
        const m = env.modal();
        const second = m.node('div', 'modal-footer', m.content);
        m.node('button', '', second);
        m.footer.classList.add('d-none');   // 回報的情境：第一個頁尾藏著
        const snapshot = () => [m.footer, second].map(f => [f.className, f.children.length, f.children.map(c => c.className)]);
        const before = snapshot();
        env.type(m);
        env.userClose(m);
        const row = m.content.querySelector('.lf-modal-guard');
        assert.ok(row.classList.contains('modal-footer'), '自己是一列頁尾');
        assert.equal(row.parentNode, m.content, '直接掛在彈窗內容下');
        assert.ok(m.root.classList.contains('lf-modal-asking'));
        assert.deepEqual(snapshot(), before, '原頁尾的類別與子節點數不變');

        // 詢問期間頁面換頁尾、藏按鈕
        m.footer.classList.remove('d-none');
        second.classList.add('d-none');
        m.save.classList.add('d-none');
        assert.equal(row.parentNode, m.content);
        assert.equal(row.classList.contains('d-none'), false, '詢問列還在');
        const during = snapshot();

        env.promptButton(m, '繼續編輯').click();
        assert.equal(m.content.querySelector('.lf-modal-guard'), null);
        assert.equal(m.root.classList.contains('lf-modal-asking'), false);
        assert.deepEqual(snapshot(), during, '詢問期間頁面做的改動保留');
    },
    secondCloseOnlyRefocusesKeep() {
        const env = setup();
        const m = env.modal();
        env.type(m);
        env.userClose(m);
        const keep = env.promptButton(m, '繼續編輯');
        env.promptButton(m, '放棄').focus();
        assert.equal(env.userClose(m), true);
        assert.equal(env.focused(), keep);
        assert.equal(m.content.querySelectorAll('.lf-modal-guard').length, 1);
    },
    sendingClosesWithoutAsking() {
        for (const how of ways) {
            const env = setup();
            const m = env.modal();
            env.type(m);
            env.guard.holdOpening(m.root);
            assert.equal(env.userClose(m, how), false, how);
            assert.equal(env.prompt(m), null);
        }
    },
    checkingWhileSavingStillClosesWithoutAsking() {
        const env = setup();
        const m = env.modal();
        env.type(m);
        const saving = env.guard.holdOpening(m.root);
        const checking = env.guard.holdOpening(m.root, { sending: false });   // 儲存還沒回來時按了「先驗證」
        assert.equal(checking(), true);
        checking.done();
        assert.equal(env.userClose(m), false, '內容已經送出：檢查不能讓它變成「還沒送出」');
        saving.done();
        const env2 = setup(), m2 = env2.modal();
        env2.type(m2);
        env2.guard.holdOpening(m2.root, { sending: false });
        assert.equal(env2.userClose(m2), true, '只是檢查、沒有送出：照常詢問');
    },
    finishedSendingAsksAgain() {
        const env = setup();
        const m = env.modal();
        env.type(m);
        const opening = env.guard.holdOpening(m.root);
        opening.done();
        assert.equal(opening(), true, '視窗沒關過：仍是同一次');
        assert.equal(env.userClose(m), true);
    },
    closedOrReopenedIsNotTheSameOpening() {
        const env = setup();
        const m = env.modal();
        const first = env.guard.holdOpening(m.root);
        env.fire('hide.bs.modal', m.root);
        assert.equal(first(), false, '關掉了');
        env.fire('show.bs.modal', m.root);
        assert.equal(first(), false, '改開別的');
        env.type(m);
        first.done();
        assert.equal(env.userClose(m), true, '前一次的結束不影響這一次');
    },
    askingKeepsTheSameOpening() {
        const env = setup();
        const m = env.modal();
        const opening = env.guard.holdOpening(m.root);
        opening.done();
        env.type(m);
        env.userClose(m);   // 被攔下：視窗沒關
        assert.equal(opening(), true);
    },
    modalWithoutFooterStillAsks() {
        const env = setup();
        const m = env.modal({ footer: false });
        env.type(m);
        assert.equal(env.userClose(m), true);
        assert.ok(m.content.querySelector('.modal-footer'), '補一個頁尾放詢問');
        env.promptButton(m, '繼續編輯').click();
        assert.equal(m.content.querySelector('.modal-footer'), null);
    }
};

const name = process.argv[2];
if (!name) {
    console.log(Object.keys(cases).join('\n'));
    process.exit(0);
}
await cases[name]();
console.log(`PASS ${name}`);
