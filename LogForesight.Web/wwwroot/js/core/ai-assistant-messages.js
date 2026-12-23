/**
 * 詢問 AI 的訊息呈現。AI 的文字只走 markdown-lite，其餘一律 textContent。
 */
import { api } from './api.js';
import { appUrl } from './paths.js';
import { button, icon } from './ui.js';
import { disclosure, fact, roleText, statusNote } from './elements.js';
import { formatDateTime, toLocalDateString, todayLocal } from './format.js';
import { renderAiText } from './markdown-lite.js';

/** 今天只寫時間，更早的帶日期 */
function timeText(at) {
    const text = formatDateTime(at);
    return toLocalDateString(new Date(at)) === todayLocal() ? text.slice(11) : text;
}

function element(tag, className, ...children) {
    const node = document.createElement(tag);
    node.className = className;
    node.append(...children.filter(Boolean));
    return node;
}

/** 這輪採用哪些焦點問題的說明：依提問判定的列出名稱、退回最嚴重幾項的說明原因、自己指定的不說 */
export function focusHint({ focus, focusSource }) {
    if (focusSource === 'keyword' && Array.isArray(focus) && focus.length > 0) {
        return `已判定針對：${focus.map(f => f.label).join('、')}`;
    }
    return focusSource === 'default' ? '未偵測到指定問題，以最嚴重的幾項為主' : '';
}

/** 交給 AI 的資料，由伺服器列出；是查證用的佐證，預設收合 */
function basisBlock(basis) {
    const list = element('ul', 'lf-ai__basis');
    list.append(...basis.map(item => element('li', '', fact(item.label, item.value))));
    return element('div', '', disclosure(`依據的資料（${basis.length} 項）`, list), list);
}

/** 章節代號 → 名稱。只在回答帶了章節時才取一次；依能力看不到的章節不在清單裡，也就不列 */
let chapterTitles = null;
function loadChapterTitles() {
    chapterTitles ??= api.get('/api/help/manual', { silent: true })
        .then(manual => new Map(manual.chapters.map(chapter => [chapter.id, chapter.title])))
        .catch(() => { chapterTitles = null; return new Map(); });
    return chapterTitles;
}

function chapterBlock(chapterIds, onNavigate) {
    const block = element('div', 'lf-ai__chapters d-none');
    loadChapterTitles().then(titles => {
        const links = chapterIds.filter(id => titles.has(id)).map(id => {
            const link = element('a', 'lf-nav-item lf-nav-item--inline', icon('file-earmark-text'), ` ${titles.get(id)}`);
            link.href = `${appUrl('/help/manual')}#${id}`;
            link.addEventListener('click', onNavigate);
            return link;
        });
        if (links.length === 0) return;
        block.append(roleText('lf-text-label', '參考章節'), ...links);
        block.classList.remove('d-none');
    });
    return block;
}

function userMessage(message, { resend, locked }) {
    const bubble = element('div', 'lf-ai__bubble lf-ai__bubble--mine lf-pre-wrap');
    bubble.textContent = message.content;
    const row = element('div', 'lf-ai__message lf-ai__message--mine', bubble, roleText('lf-text-meta', timeText(message.at)));
    if (message.failed) {
        row.append(statusNote('error', message.failed),
            button('重送', { icon: 'arrow-counterclockwise', disabled: locked, onClick: () => resend(message) }));
    }
    return row;
}

function answerMessage(message, { askManual, renderExtra, locked, onNavigate }) {
    const answer = element('div', 'lf-ai__answer');
    if (message.content) renderAiText(answer, message.content);
    const bubble = element('div', 'lf-ai__bubble lf-ai-block',
        element('span', 'lf-badge lf-badge--secondary', 'AI 回覆'),
        message.hint && roleText('lf-text-meta', message.hint),
        message.fetchedLogCount > 0 && roleText('lf-text-meta', `已取回現場事件 ${message.fetchedLogCount} 則納入分析`),
        message.content && answer,
        message.truncated && roleText('lf-text-meta', '回答太長，後面被切斷了。可以把問題問得更小一點，或請 AI 接著說。'),
        ...(renderExtra?.(message) ?? []),
        message.basis?.length > 0 && basisBlock(message.basis),
        message.chapterIds?.length > 0 && chapterBlock(message.chapterIds, onNavigate));
    const foot = element('div', 'lf-ai__foot', roleText('lf-text-meta', timeText(message.at)));
    if (askManual) foot.append(button('改用問操作再問一次', { disabled: locked, onClick: () => askManual(message.question) }));
    return element('div', 'lf-ai__message', bubble, foot);
}

/** 一則訊息。fresh：剛發生的那一則，帶進場動畫；重畫舊訊息不再播 */
export function renderMessage(message, { fresh = false, ...actions } = {}) {
    const node = message.role === 'user' ? userMessage(message, actions) : answerMessage(message, actions);
    if (fresh) node.classList.add('is-fresh');
    return node;
}

/** 等待回覆的泡泡：三點。階段與秒數寫在輸入框上方的狀態列 */
export function renderThinking() {
    const dots = element('div', 'lf-typing', ...[0, 1, 2].map(() => document.createElement('span')));
    return element('div', 'lf-ai__message', element('div', 'lf-ai__bubble lf-ai-block', dots));
}
