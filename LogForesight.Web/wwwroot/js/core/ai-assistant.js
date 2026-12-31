/**
 * 詢問 AI 的浮動對話（右下角圖示＋面板），由 core/layout.js 在每頁裝一次。
 *
 * 這裡只負責開合、分頁、訊息流程與等待；頁面以 registerAiPage 說明自己是誰，沒登記的頁面只有「問操作」與「找資料」。
 * 資料由伺服器依本人權限重取，前端只送「在哪一頁、當下的條件、問了什麼」。
 *
 * 分工：對話保留在 ai-assistant-store.js、送出與查進度在 ai-assistant-question.js、
 * 訊息呈現在 ai-assistant-messages.js、找資料的結果在 ai-assistant-find.js、預設提問在 ai-prompts.js。
 */
import { getAiAvailable } from './api.js';
import { pollWhile } from './async-guards.js';
import { button, icon, loadRunHint, toast } from './ui.js';
import { roleText } from './elements.js';
import { FONT_SCALE_EVENT } from './reveal.js';
import { createConversationStore, pageThreadKey, sameConditions, FIND_KEY, MANUAL_KEY } from './ai-assistant-store.js';
import { createQuestionRunner, newQuestionId } from './ai-assistant-question.js';
import { focusHint, renderMessage, renderThinking } from './ai-assistant-messages.js';
import { isReady, renderFind } from './ai-assistant-find.js';
import { promptsFor } from './ai-prompts.js';

const MAX_TURNS = 10;             // 與後端 AiConversationRules 一致；真正的防線在後端
const MAX_ANSWER_CHARS = 1500;    // 送回歷史時一則 AI 回答的上限，同上
const FULLSCREEN_QUERY = '(max-width: 767.98px)';   // 與 components.css 詢問 AI 的全螢幕斷點一致
const WIDE_QUERY = '(min-width: 992px)';            // 與 components.css、layout.css 詢問 AI 放大的斷點一致

const MODES = {
    page: {
        label: '問這頁',
        intro: 'AI 會看這一頁現在顯示的資料來回答。',
        placeholder: '問這一頁的內容'
    },
    manual: {
        label: '問操作',
        intro: 'AI 會查操作說明書來回答，不看這一頁的資料。',
        placeholder: '問系統怎麼操作'
    },
    find: {
        label: '找資料',
        intro: '用一句話說要找什麼，AI 會換成篩選條件，帶你到結果。',
        placeholder: '描述要找的資料'
    }
};

let page = {};       // 目前頁面登記的內容
let shell = null;    // 裝好之後才有；AI 未設定、登入頁與錯誤頁都不裝

/**
 * 頁面登記自己。可重複呼叫（資料重載後再登記一次），不影響已有的對話。
 *
 * @param {object} options
 * @param {() => string} [options.getQuery] 目前條件的查詢字串（參數名與該頁查詢端點相同，不含問號）
 * @param {boolean} [options.askPage] 有沒有「問這頁」
 * @param {boolean} [options.experimental] 標「實驗性」並在輸入框下常駐提醒
 * @param {string} [options.intro] 接在「問這頁」說明後面的一句
 * @param {{ mount: Function }} [options.focus] 指定焦點的呈現（樣板：pages/issue-focus.js）
 * @param {(query: string) => void} [options.applyQuery] 找資料時當場換成整組條件並重新查詢，載入與失敗由頁面自己呈現；沒有就給前往目標頁的按鈕
 * @param {() => ({ message: string, actionText: string, onAction: Function } | null)} [options.getBlocked] 這頁暫時不能問的說明與切換
 * @param {() => void} [options.onCoverChange] 面板開合或寬窄變了：頁面要重看自己的東西有沒有被蓋住
 * @returns {{ refresh(): void, close(): void, coveredFrom(): number | null }}
 *   條件或能不能問改變後呼叫 refresh()；close() 收起面板（對話與寬窄都留著），使用者要去的地方會被它蓋住時用；
 *   coveredFrom() 是放大的面板左緣（畫面座標），沒有放大時是 null
 */
export function registerAiPage(options) {
    page = options;
    shell?.refresh(true);
    return {
        refresh: () => shell?.refresh(),
        close: () => shell?.close(),
        coveredFrom: () => shell?.coveredFrom() ?? null
    };
}

/** 頁面代號＝頁面模組的檔名；沒有頁面模組的（找不到頁面、沒有權限）是 null */
function pageModuleName() {
    const script = document.querySelector('script[src*="/js/pages/"]');
    return /\/js\/pages\/([a-z-]+)\.js/.exec(script?.getAttribute('src') ?? '')?.[1] ?? null;
}

export async function initAiAssistant(user) {
    const code = pageModuleName();
    if (!code || !await getAiAvailable()) return;
    // 救援帳號看不到業務資料，只有在稽核頁才找得到東西
    const canFind = !user.isServerAdmin || code === 'audit';
    const siteVersion = document.querySelector('.lf-sidebar__version')?.textContent;
    shell = createShell(createConversationStore(user.userId, siteVersion), code, user.capabilities, canFind);
}

function createShell(store, pageCode, capabilities, canFind) {
    const { state } = store;
    const media = window.matchMedia(FULLSCREEN_QUERY);
    const wideMedia = window.matchMedia(WIDE_QUERY);
    const ui = buildDom();

    let mode = null;                            // 使用者選的分頁；沒選過就用這頁的預設
    let suspended = false;                      // 彈出視窗開著
    let looseFocus = [];                        // 還沒問第一題之前選的焦點
    let focusView = null;
    let mountedFocus = null;
    let progress = null;                        // 進行中那題的 { stage, ticker }
    let greeted = false;
    let runHintLoaded = false;
    let pageKey = null;                         // 目前條件的「問這頁」串
    let blockedText = null;
    const shownViews = new Map();               // 分頁 → 上次畫的是哪幾串、各到哪一則，與當時讀到的位置
    let shownMode = null;
    let latestNode = null;                      // 最新的一則，捲動從這裡看起
    // 不屬於目前條件、但這次載入中看得到的「問這頁」串：換條件前的、換頁時還在等或還沒看的
    const earlierKeys = new Set();
    const appliedHere = new Set();              // 這次載入中帶入或還原過的找資料訊息

    const runner = createQuestionRunner({
        onProgress: question => setStage(question.state === 'queued' ? `排在第 ${question.position} 位` : 'AI 回答中'),
        onAnswer: receiveAnswer,
        onFailure: receiveFailure
    });

    // ── 頁面狀態 ─────────────────────────────────────────────────────────

    const pageQuery = () => (page.getQuery?.() ?? '').replace(/^\?/, '');
    const blocked = () => page.getBlocked?.() ?? null;
    // 提問與重送共用。擋下說明講的是目前條件：先前條件與別頁的題目重送時帶自己的條件，不受影響
    const refused = key => key === pageKey && !!blocked();
    const earlierThreads = () => state.threads.filter(t => earlierKeys.has(t.key) && t.key !== pageKey);

    function availableModes() {
        return [page.askPage || earlierThreads().length > 0 ? 'page' : null, 'manual', canFind ? 'find' : null].filter(Boolean);
    }

    function activeMode() {
        const modes = availableModes();
        if (modes.includes(mode)) return mode;
        // 沒選過分頁時不停在不能問的那一頁
        return blocked() && earlierThreads().length === 0 ? 'manual' : modes[0];
    }

    const threadKey = m => (m === 'page' ? pageKey : m === 'manual' ? MANUAL_KEY : FIND_KEY);
    const currentThread = () => store.get(threadKey(activeMode()));
    const turnsOf = thread => (thread?.messages ?? []).filter(m => m.role === 'user' && !m.failed).length;

    /** 對照頁面目前的條件；有變才回 true。只能找資料的頁面也要比：帶入的條件還在不在畫面上會跟著變 */
    function syncPage() {
        const nextKey = page.askPage || page.applyQuery ? pageThreadKey(pageCode, pageQuery()) : null;
        const nextBlocked = blocked()?.message ?? null;
        if (nextKey === pageKey && nextBlocked === blockedText) return false;
        if (nextKey !== pageKey) {
            if (pageKey && store.get(pageKey)) earlierKeys.add(pageKey);
            looseFocus = [];
        }
        pageKey = nextKey;
        blockedText = nextBlocked;
        return true;
    }

    // ── 開合 ─────────────────────────────────────────────────────────────

    const isShown = () => state.open && !suspended;

    function applyVisibility() {
        const shown = isShown();
        const covering = shown && media.matches;
        ui.root.classList.toggle('is-open', shown);
        // 只記使用者的選擇；要不要照著顯示由樣式依寬度與開合決定，視窗縮窄不清掉它
        ui.root.classList.toggle('is-wide', !!state.wide);
        drawWideButton();
        ui.root.classList.toggle('is-suspended', suspended);
        ui.panel.inert = !shown;
        ui.panel.setAttribute('aria-modal', String(covering));
        ui.toggle.setAttribute('aria-expanded', String(shown));
        // 手機全螢幕時背景不可操作；桌機面板開著仍可操作頁面
        ui.toggle.inert = covering;
        for (const id of ['lf-skip-link', 'lf-main-content']) {
            const node = document.getElementById(id);
            if (node) (node.closest('.lf-layout') ?? node).inert = covering;
        }
        page.onCoverChange?.();
    }

    function drawWideButton() {
        const label = document.createElement('span');
        label.textContent = state.wide ? '縮小' : '放大';
        ui.wide.replaceChildren(icon(state.wide ? 'arrows-angle-contract' : 'arrows-angle-expand'), label);
    }

    /** 放大或縮小；閱讀位置交給瀏覽器的捲動錨定，這裡不捲動 */
    function setWide(wide) {
        state.wide = wide;
        applyVisibility();
        syncInput();   // 寬度變了，同樣的字佔的行數不同
        store.save();
    }

    /** 輸入框的高度與「送出」能不能按都跟著內容走 */
    function syncInput() {
        // 高度還是一行時，多行內容會長出捲軸；佔寬度的捲軸讓字多折一行，量到的高度就偏高
        ui.input.classList.add('is-measuring');
        ui.input.style.setProperty('--lf-ai-input-height', 'auto');
        // 沒有版面時量到 0，留給樣式的一行高
        if (ui.input.scrollHeight) ui.input.style.setProperty('--lf-ai-input-height', `${ui.input.scrollHeight}px`);
        ui.input.classList.remove('is-measuring');
        ui.send.disabled = !!state.pending || !ui.input.value.trim();
    }

    /** 程式改輸入框內容的唯一寫法：瀏覽器不會為此發 input 事件 */
    function setInput(value) {
        ui.input.value = value;
        syncInput();
    }

    function setOpen(open) {
        state.open = open;
        if (open) {
            const unread = state.threads.find(t => t.unread);
            if (unread) mode = unread.mode;
            showRunHint();
            syncPage();
        }
        applyVisibility();
        render({ greet: open && !greeted });
        if (open) {
            greeted = true;
            focusInput();
        } else {
            ui.toggle.focus();
        }
        saveView();
    }

    function showRunHint() {
        if (runHintLoaded) return;
        runHintLoaded = true;
        loadRunHint(ui.runHint);
    }

    function saveView() {
        state.tab = activeMode();
        store.save();
    }

    /** 全螢幕時不直接聚焦輸入框：一打開就跳出鍵盤會蓋掉大半畫面 */
    const canType = () => !media.matches && !ui.input.disabled && !ui.form.classList.contains('d-none');

    /** 輸入框不能用時落在標題：焦點留在面板內，Esc 才收得起來 */
    function focusInput() {
        (canType() ? ui.input : ui.title).focus();
    }

    function setMode(next) {
        mode = next;
        syncPage();
        render();
        saveView();
    }

    // ── 送出與回覆 ───────────────────────────────────────────────────────

    /** 送給伺服器的歷史：只含有回答的往返加這次的問題，角色必然交替；找資料一句話就是完整條件，不帶歷史 */
    function historyOf(thread) {
        const usable = thread.mode === 'find' ? thread.messages.slice(-1) : thread.messages.filter(m => !m.failed);
        return usable.map(m => ({
            role: m.role,
            // 切在字中間會留下半個表情符號，伺服器解不開
            content: m.role === 'assistant' ? m.content.slice(0, MAX_ANSWER_CHARS).replace(/[\uD800-\uDBFF]$/, '') : m.content
        }));
    }

    function ask(content, askMode = activeMode()) {
        syncPage();
        const key = threadKey(askMode);
        if (!content || state.pending || !key || refused(key)) return false;
        const existing = store.get(key);
        if (askMode !== 'find' && turnsOf(existing) >= MAX_TURNS) {
            if (askMode !== activeMode()) setMode(askMode);   // 要清的是那一串，先切過去才不會清錯
            toast('對話已達 10 輪上限，請清除重來。', 'warning');
            return false;
        }
        const thread = store.ensure(key, {
            mode: askMode, page: pageCode, query: pageQuery(), focus: looseFocus,
            title: document.querySelector('.lf-topbar__title')?.textContent ?? ''
        });
        mode = askMode;
        submit(thread, content);
        return true;
    }

    function submit(thread, content) {
        // 同一句話再問一次就是重送，不留下兩則一樣的問題
        const last = thread.messages.at(-1);
        if (last?.failed && last.content === content) thread.messages.pop();
        const message = { role: 'user', content, at: Date.now() };
        thread.messages.push(message);
        state.pending = { id: newQuestionId(), key: thread.key, at: message.at };
        startProgress('送出中');
        render({ fresh: message });
        saveView();
        // 輸入框在等待中停用，焦點先移到訊息區，Esc 與方向鍵才有作用
        if (isShown()) ui.messages.focus({ preventScroll: true });

        const isPage = thread.mode === 'page';
        runner.ask({
            id: state.pending.id,
            mode: thread.mode,
            page: isPage ? thread.page : pageCode,
            query: isPage ? thread.query : pageQuery(),
            ...(isPage && { focusKeys: thread.focus.map(f => f.issueKey) }),
            messages: historyOf(thread)
        });
    }

    function resend(thread, message) {
        if (state.pending) return;
        if (refused(thread.key)) { refresh(); return; }   // 畫面還沒重畫：換成擋下說明
        thread.messages = thread.messages.filter(m => m !== message);
        if (ui.input.value.trim() === message.content) setInput('');
        submit(thread, message.content);
    }

    function receiveAnswer(answer) {
        const thread = store.get(state.pending.key);
        const { find } = answer;
        if (!answer.text && !find) {
            receiveFailure('AI 目前忙碌或無法回應，稍後再試。');
            return;
        }
        const message = {
            role: 'assistant', content: answer.text, at: Date.now(),
            question: thread.messages.at(-1).content,
            hint: focusHint(answer), fetchedLogCount: answer.fetchedLogCount,
            basis: answer.basis, truncated: answer.truncated, chapters: answer.chapters, elsewhere: answer.elsewhere, find
        };
        // 以伺服器實際採用的焦點為準。預設焦點（系統取的最嚴重幾項）只用於這一輪：
        // 存起來下一輪會被當成使用者指定，之後問別的問題時一直夾帶這幾項
        if (Array.isArray(answer.focus) && answer.focusSource !== 'default') {
            thread.focus = answer.focus.map(({ issueKey, label }) => ({ issueKey, label }));
        }
        thread.messages.push(message);
        if (find && isReady(find) && canApply(find)) applyFind(message, find.query);
        settle(thread, message);
    }

    function receiveFailure(reason) {
        const thread = store.get(state.pending.key);
        const message = thread.messages.at(-1);
        message.failed = reason;
        settle(thread, null);
        // 失敗的問題放回輸入框，改幾個字就能再送
        if (thread === currentThread() && !ui.input.value) {
            setInput(message.content);
            scrollToLatest();   // 輸入框長高後訊息區變矮，「重送」仍要看得到
        }
    }

    /** 一題結束（回答或失敗）：看得到就直接呈現，看不到就在圖示與分頁上留提示 */
    function settle(thread, fresh) {
        state.pending = null;
        stopProgress();
        const visible = isShown() && (thread === currentThread() || (activeMode() === 'page' && earlierThreads().includes(thread)));
        thread.unread = !visible;
        const hadFocus = ui.panel.contains(document.activeElement);
        render({ fresh });
        store.save();
        ui.live.textContent = fresh ? 'AI 已回覆' : 'AI 沒有回覆，可以重送';
        if (!isShown()) ui.toggle.classList.add('is-nudged');
        // 使用者已經回到頁面上做別的事，就不把焦點搶回來
        if (visible && hadFocus && canType()) ui.input.focus();
    }

    function cancel() {
        if (!state.pending) return;
        runner.cancel();
        receiveFailure('已取消。');
        focusInput();
    }

    /** 清除目前這個分頁看得到的對話；這裡有題目在等時按鈕是停用的 */
    function clear() {
        const keys = [threadKey(activeMode()), ...(activeMode() === 'page' ? earlierThreads().map(t => t.key) : [])];
        for (const key of keys) {
            store.remove(key);
            earlierKeys.delete(key);
        }
        looseFocus = [];
        setInput('');
        render();
        store.save();
        focusInput();
    }

    // ── 找資料 ───────────────────────────────────────────────────────────

    const canApply = find => !!page.applyQuery && find.page === pageCode;

    /** 這一頁的結果要換了：放大的面板會蓋住它。窄視窗本來就是一般大小，記住的選擇不動 */
    function uncoverPage() {
        if (state.wide && wideMedia.matches) setWide(false);
    }

    /** 條件當場就換好，不等清單載完：等待中按取消、重新整理，都還找得到還原。choice：符合的不只一個時使用者選的那一項 */
    function applyFind(message, query, choice) {
        uncoverPage();
        message.applied = { query, choice, before: pageQuery() };
        appliedHere.add(message);
        page.applyQuery(query);
        message.applied.seen = pageQuery();
        syncPage();
    }

    function restoreFind(message) {
        uncoverPage();
        message.applied.restored = true;
        appliedHere.add(message);
        page.applyQuery(message.applied.before);
        message.applied.seen = pageQuery();
        syncPage();
    }

    /** 按下訊息裡的按鈕之後：那顆按鈕已重畫，焦點移回輸入框 */
    function runInMessage(action) {
        action();
        refresh(true);
        store.save();
        focusInput();
    }

    /**
     * 帶入的紀錄；undefined＝還沒帶入。帶入或還原之後使用者又自己改了條件就不算：「還原」會把他剛改的一起蓋掉。
     * 這次載入之前的紀錄只在條件仍在畫面上時才算：離開再回來已是另一組條件，讓人可以再帶入一次。
     * 反過來，從別頁帶著條件開過來的沒有紀錄，但條件已經在畫面上，不再請使用者帶入。
     */
    function appliedOf(message) {
        if (appliedHere.has(message) && sameConditions(message.applied.seen, pageQuery())) return message.applied;
        const query = message.applied?.query ?? message.find.query;
        const inPlace = query !== null && sameConditions(query, pageQuery());
        return inPlace ? { ...message.applied, restored: false } : undefined;
    }

    function findNodes(message, thread, onNavigate) {
        const { find } = message;
        if (!find) return [];
        if (!canApply(find)) return renderFind(find, { onNavigate });
        const applied = appliedOf(message);
        const latest = thread.messages.findLast(m => m.applied && !m.applied.restored);
        return renderFind(find, {
            applied,
            apply: (query, choice) => runInMessage(() => applyFind(message, query, choice)),
            restore: applied && message === latest ? () => runInMessage(() => restoreFind(message)) : null
        });
    }

    // ── 等待 ─────────────────────────────────────────────────────────────

    function startProgress(stage) {
        progress = { stage: null, ticker: pollWhile(renderElapsed, 1000) };
        setStage(stage);
    }

    function stopProgress() {
        progress?.ticker.stop();
        progress = null;
    }

    function setStage(stage) {
        if (!progress || progress.stage === stage) return;
        progress.stage = stage;
        ui.stage.textContent = stage;
        ui.live.textContent = stage;
        renderElapsed();
    }

    function renderElapsed() {
        if (!state.pending) return false;
        ui.elapsed.textContent = `已等 ${Math.max(0, Math.floor((Date.now() - state.pending.at) / 1000))} 秒`;
        return true;
    }

    // ── 畫面 ─────────────────────────────────────────────────────────────

    /** 畫面上的對話沒有變，就留在讀到的地方；否則從最新一則看起 */
    function render({ fresh = null, greet = false } = {}) {
        const active = activeMode();
        const reading = ui.messages.scrollTop;
        const thread = currentThread();
        const earlier = active === 'page' ? earlierThreads() : [];
        const shown = [...earlier, thread].filter(Boolean);
        const waitingHere = shown.some(t => t.key === state.pending?.key);
        const readOnly = active === 'page' && !page.askPage;   // 換頁前問的，這一頁沒有「問這頁」
        const block = active === 'page' && !readOnly ? blocked() : null;

        const newest = fresh ?? shown.find(t => t.unread)?.messages.at(-1);
        if (isShown()) for (const t of shown) t.unread = false;

        // 按鈕只建一次：重建會讓剛按下的那顆失去鍵盤焦點
        const modes = availableModes();
        for (const [m, tab] of ui.tabButtons) {
            tab.textContent = m === 'page' && !page.askPage ? '前一頁' : MODES[m].label;
            tab.classList.toggle('d-none', !modes.includes(m));
            tab.classList.toggle('has-unread', state.threads.some(t => t.unread && t.mode === m));
            tab.setAttribute('aria-pressed', String(m === active));
        }
        const unread = state.threads.some(t => t.unread);
        ui.toggle.classList.toggle('has-unread', unread);
        ui.toggle.setAttribute('aria-label', isShown() ? '收起詢問 AI' : unread ? '詢問 AI，有新的回覆' : '詢問 AI');

        const experimental = active === 'page' && !readOnly && page.experimental === true;
        ui.experimental.classList.toggle('d-none', !experimental);
        ui.caution.classList.toggle('d-none', !experimental);
        renderTurns(active === 'find' || readOnly ? null : turnsOf(thread));
        ui.clear.disabled = waitingHere;

        renderFocusView(active === 'page' && !readOnly && !block, waitingHere, thread);
        renderMessages({ thread, earlier, active, fresh, newest, greet, block, readOnly });

        ui.status.classList.toggle('d-none', !state.pending);
        ui.form.classList.toggle('d-none', !!block || readOnly);
        ui.input.placeholder = MODES[active].placeholder;
        ui.input.disabled = !!state.pending;
        syncInput();
        // 切到別的分頁看一眼再回來也算沒有變
        if (shownMode) shownViews.get(shownMode).top = reading;
        const view = JSON.stringify([!!block, waitingHere, shown.map(t => [t.key, t.messages.length])]);
        const last = shownViews.get(active);
        if (last?.view === view) ui.messages.scrollTop = last.top;
        else scrollToLatest();
        shownViews.set(active, { view, top: ui.messages.scrollTop });
        shownMode = active;
    }

    /** 窄螢幕（< 768px）由樣式藏掉前後的字、只留「1／10」：寫長的會把標題列擠成兩行 */
    function renderTurns(count) {
        if (count === null) {
            ui.turns.replaceChildren();
            return;
        }
        const part = (className, text) => Object.assign(document.createElement('span'), { className, textContent: text });
        ui.turns.replaceChildren(part('lf-ai__turns-word', '已問 '), part('', `${count}／${MAX_TURNS}`), part('lf-ai__turns-word', ' 題'));
    }

    /** 回答比面板長時從開頭讀起；自己問的看最下面，等待與沒有回覆的說明在那裡 */
    function scrollToLatest() {
        const mine = latestNode.classList.contains('lf-ai__message--mine');
        ui.messages.scrollTop = mine ? ui.messages.scrollHeight : latestNode.offsetTop;
    }

    function renderFocusView(show, locked, thread) {
        ui.focus.classList.toggle('d-none', !show || !page.focus);
        if (!page.focus) return;
        if (mountedFocus !== page.focus) {
            mountedFocus = page.focus;
            focusView = page.focus.mount(ui.focus, {
                onChange(items) {
                    const current = store.get(pageKey);
                    if (current) current.focus = items;
                    else looseFocus = items;
                    store.save();
                }
            });
        }
        focusView.update({ items: thread?.focus ?? looseFocus, locked });
    }

    function renderMessages({ thread, earlier, active, fresh, newest, greet, block, readOnly }) {
        const nodes = [];
        latestNode = null;
        // 手機的面板蓋住整頁：點連結離開前先收起，新的一頁才看得到；放大的面板同樣要縮回
        const onNavigate = event => {
            // 按著修飾鍵是開在新分頁或新視窗，這一頁沒有離開，面板不會擋到要看的結果
            if (event.ctrlKey || event.metaKey || event.shiftKey) return;
            if (state.wide) setWide(false);
            if (media.matches) setOpen(false);
        };
        const append = source => {
            for (const message of source.messages) {
                const node = renderMessage(message, {
                    fresh: message === fresh,
                    // 不能問時只停用提問列的「重送」；回答列的「改用問操作」不受頁面條件限制
                    locked: !!state.pending || (message.role === 'user' && refused(source.key)),
                    resend: m => resend(source, m),
                    askManual: source.mode === 'manual' ? null : question => ask(question, 'manual'),
                    renderExtra: m => findNodes(m, source, onNavigate),
                    onNavigate
                });
                nodes.push(node);
                if (message === newest) latestNode = node;
            }
            if (source.key === state.pending?.key) nodes.push(renderThinking());
        };

        for (const source of earlier) {
            const elsewhere = source.page !== pageCode;
            nodes.push(roleText('lf-ai__divider lf-text-meta', elsewhere ? `在「${source.title}」問的，依先前的條件` : '依先前的條件'));
            append(source);
        }
        if (earlier.length > 0 && !readOnly) nodes.push(roleText('lf-ai__divider lf-text-meta', '以下依目前的條件'));

        if (block) {
            if (thread) append(thread);   // 問過的留著看，說明接在後面
            nodes.push(roleText('lf-ai__intro', block.message));
            if (block.actionText) nodes.push(button(block.actionText, { onClick: () => { block.onAction(); refresh(); focusInput(); } }));
        } else if (thread) {
            append(thread);
        } else if (!readOnly) {
            const extra = active === 'page' ? page.intro ?? '' : '';
            nodes.push(roleText('lf-ai__intro', MODES[active].intro + extra), promptList(active, greet));
        }
        ui.messages.replaceChildren(...nodes);
        latestNode ??= nodes.at(-1);   // 剛到的、還沒看的那則後面，可能還接著依目前條件的一串
    }

    /** 預設提問：點了直接送出 */
    function promptList(active, greet) {
        const list = document.createElement('div');
        list.className = greet ? 'lf-ai__prompts is-fresh' : 'lf-ai__prompts';
        list.append(...promptsFor(pageCode, active, capabilities)
            .map(text => button(text, { disabled: !!state.pending, onClick: () => ask(text) })));
        return list;
    }

    function refresh(force = false) {
        if (syncPage() || force) render();
    }

    // ── 事件 ─────────────────────────────────────────────────────────────

    for (const [m, tab] of ui.tabButtons) tab.addEventListener('click', () => setMode(m));
    ui.toggle.addEventListener('click', () => setOpen(!state.open));
    ui.toggle.addEventListener('animationend', () => ui.toggle.classList.remove('is-nudged'));
    ui.close.addEventListener('click', () => setOpen(false));
    ui.wide.addEventListener('click', () => setWide(!state.wide));
    ui.clear.addEventListener('click', clear);
    ui.cancel.addEventListener('click', cancel);
    ui.root.addEventListener('keydown', event => {
        if (event.key !== 'Escape' || event.defaultPrevented || event.isComposing || !state.open) return;
        event.preventDefault();
        setOpen(false);
    });
    ui.form.addEventListener('submit', event => {
        event.preventDefault();
        if (ask(ui.input.value.trim())) setInput('');
    });
    ui.input.addEventListener('keydown', event => {
        // 中文輸入法選字中的 Enter 是在選字；Safari 選完字那一下 isComposing 已是 false，要另看 keyCode 229
        if (event.key !== 'Enter' || event.shiftKey || event.isComposing || event.keyCode === 229) return;
        event.preventDefault();
        ui.form.requestSubmit();
    });
    // 開始打字就固定在這個分頁：頁面晚一步登記時，不把使用者正在打的字換到另一個分頁去
    ui.input.addEventListener('input', () => { mode ??= activeMode(); syncInput(); });
    ui.panel.addEventListener('focusin', () => refresh());

    // 放大時用鍵盤走到被面板蓋住的按鈕或連結就縮回預設大小：不然按 Enter 會打開看不到的東西。
    // 滑鼠只點得到沒被蓋住的地方，點了不算
    let pointing = false;
    document.addEventListener('pointerdown', () => { pointing = true; });
    document.addEventListener('keydown', () => { pointing = false; });
    document.addEventListener('focusin', event => {
        if (pointing || !state.wide || !isShown() || !wideMedia.matches || ui.root.contains(event.target)) return;
        // tabindex="-1" 是程式聚焦用的容器（整個主內容區之類），鍵盤走不到
        if (event.target.getAttribute?.('tabindex') === '-1') return;
        const rect = event.target.getBoundingClientRect?.();
        if (rect?.width && rect.left + rect.width / 2 > ui.panel.getBoundingClientRect().left) setWide(false);
    });
    media.addEventListener('change', applyVisibility);
    window.addEventListener('resize', syncInput);   // 面板寬度跟著視窗變，同樣的字佔的行數不同
    window.addEventListener(FONT_SCALE_EVENT, syncInput);   // 換站台字級，行高跟著變

    // 彈出視窗會把焦點鎖在自己裡面，面板開著就搶焦點：視窗開著時收起，全部關掉後還原
    document.addEventListener('show.bs.modal', event => {
        if (event.defaultPrevented) return;
        suspended = true;
        applyVisibility();
    });
    document.addEventListener('hidden.bs.modal', () => {
        if (document.querySelector('.modal.show')) return;
        suspended = false;
        applyVisibility();
        render();
        store.save();   // 視窗開著時到的回答，現在看到了
    });

    // 螢幕鍵盤彈出時，看得到的高度變小但版面不變：全螢幕面板跟著縮，輸入框才不會被鍵盤蓋住（放大頁面時不跟）
    const viewport = window.visualViewport;
    const fitViewport = () => {
        if (viewport.scale > 1) return;
        ui.panel.style.setProperty('--lf-ai-viewport', `${viewport.height}px`);
        ui.panel.style.setProperty('--lf-ai-offset', `${viewport.offsetTop}px`);
    };
    viewport?.addEventListener('resize', fitViewport);
    viewport?.addEventListener('scroll', fitViewport);

    // ── 起始 ─────────────────────────────────────────────────────────────

    /** 從存下的內容接續。上一頁問的題目接著等；沒送到伺服器的查不到，留著讓使用者重送 */
    function resume() {
        mode = state.open ? state.tab : null;
        earlierKeys.clear();
        for (const t of state.threads) if (t.mode === 'page' && (t.unread || t.key === state.pending?.key)) earlierKeys.add(t.key);
        if (state.open) showRunHint();
        syncPage();
        applyVisibility();
        stopProgress();
        if (state.pending) startProgress('等待回覆');
        runner.resume(state.pending?.id);
        render();
    }

    resume();
    document.body.appendChild(ui.root);   // 狀態套好才掛上：原本開著就直接開著，不播動畫、不搶焦點
    scrollToLatest();                     // 掛上之後才有版面可以算位置

    // 按「上一頁」時瀏覽器會把整頁原樣放回來，記憶體裡還是離開當時的對話
    window.addEventListener('pageshow', event => {
        if (!event.persisted) return;
        store.reload();
        resume();
    });

    /** 放大的面板整條貼著右緣；用版面寬度算，不受開合動畫影響 */
    const coveredFrom = () => (state.wide && wideMedia.matches && isShown()
        ? document.documentElement.clientWidth - ui.panel.offsetWidth
        : null);

    const close = () => { if (state.open) setOpen(false); };

    return { refresh, close, coveredFrom };
}

function buildDom() {
    const make = (tag, className, ...children) => {
        const node = document.createElement(tag);
        node.className = className;
        node.append(...children);
        return node;
    };

    const toggle = make('button', 'lf-ai__toggle', icon('chat-dots', 'lf-ai__toggle-open'), icon('x-lg', 'lf-ai__toggle-close'));
    toggle.type = 'button';
    toggle.setAttribute('aria-controls', 'lf-ai-panel');

    const title = make('h2', 'lf-ai__title', '詢問 AI');
    title.id = 'lf-ai-title';
    title.tabIndex = -1;
    const experimental = make('span', 'lf-badge lf-badge--warning d-none', '實驗性');
    const turns = make('span', 'lf-ai__turns lf-text-meta');
    const clear = button('清除重來', { icon: 'arrow-counterclockwise' });
    const close = button('', { icon: 'x-lg', title: '收起', className: 'lf-ai__close' });
    const wide = button('', { className: 'lf-ai__wide' });   // 文字與圖示由 drawWideButton 畫
    const header = make('div', 'lf-ai__header', title, experimental, turns, clear, wide, close);

    const tabButtons = new Map(Object.entries(MODES).map(([m, { label }]) => [m, button(label)]));
    const tabs = make('div', 'lf-ai__tabs', ...tabButtons.values());
    tabs.setAttribute('role', 'group');
    tabs.setAttribute('aria-label', '要問什麼');
    const focus = make('div', 'lf-ai__focus d-none');
    const messages = make('div', 'lf-ai__messages');
    messages.tabIndex = 0;
    messages.setAttribute('role', 'region');
    messages.setAttribute('aria-label', '對話內容');

    const runHint = make('div', 'lf-text-meta d-none', '分析執行中，AI 回應可能較慢。');
    const stage = make('span', '');
    const elapsed = make('span', '');
    const cancel = button('取消');
    const status = make('div', 'lf-ai__status lf-text-meta d-none', stage, elapsed, cancel);

    const label = make('label', 'visually-hidden', '發問');
    label.setAttribute('for', 'lf-ai-input');
    const input = make('textarea', 'form-control');
    input.id = 'lf-ai-input';
    input.rows = 1;
    input.maxLength = 500;
    const send = button('送出', { variant: 'primary', type: 'submit' });
    const form = make('form', 'lf-ai__form', label, input, send);
    const caution = make('div', 'lf-text-meta d-none', 'AI 可能答錯，數字請以畫面為準。');

    const live = make('div', 'visually-hidden');
    live.setAttribute('role', 'status');
    const panel = make('div', 'lf-ai__panel', header, tabs, focus, messages, runHint, status, form, caution);
    panel.id = 'lf-ai-panel';
    panel.setAttribute('role', 'dialog');
    panel.setAttribute('aria-labelledby', title.id);

    const root = make('div', 'lf-ai lf-no-print', toggle, panel, live);
    return { root, toggle, panel, title, experimental, turns, clear, wide, close, tabButtons, focus, messages, runHint, status, stage, elapsed, cancel, form, input, send, caution, live };
}
