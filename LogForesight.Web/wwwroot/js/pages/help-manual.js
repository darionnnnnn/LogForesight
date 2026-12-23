/**
 * 操作說明書（docs/archive/FEEDBACK-15-PLAN.md 批次E）：左側章節目錄＋右側內容。內容渲染沿用 markdown-lite.js 的安全子集——
 * 這是全站唯一不使用可解析 HTML/連結的 Markdown 庫的渲染方式，即使手冊內容是自家資源，
 * 仍照專案既有的 XSS 紀律走（不引入新的可解析 HTML 的路徑）。
 */

import { api } from '../core/api.js';
import { appUrl } from '../core/paths.js';
import { icon, guardLoad, renderLoading, linkButton } from '../core/ui.js';
import { registerAiPage } from '../core/ai-assistant.js';
import { renderAiText } from '../core/markdown-lite.js';
import { scrollToElement } from '../core/motion.js';

/** 沒有指定圖示的章節（理論上不會發生，manifest 十四章都已配置）退回這個通用圖示 */
const DEFAULT_CHAPTER_ICON = 'file-earmark-text';

let chapters = [];
let chapterById = new Map();
let currentId = null;

/**
 * 目錄與內容兩塊都是空的 div（回饋第 45 輪 B7）：manifest 還沒回來之前整頁空白，
 * 看起來像手冊沒有內容而不是還在載入。兩塊一起放骨架列，失敗時一起收掉。
 */
async function load() {
    const navEl = document.getElementById('help-chapter-nav');
    const contentEl = document.getElementById('help-chapter-content');
    renderLoading(navEl, 6);
    renderLoading(contentEl, 5);
    await guardLoad([contentEl, navEl], loadManual);
}

async function loadManual() {
    const manual = await api.get('/api/help/manual');
    chapters = manual.chapters;
    chapterById = new Map(chapters.map(c => [c.id, c]));

    renderNav();

    const hashId = location.hash.replace(/^#/, '');
    // 首次載入不捲動：頁面一開就跳到內文會讓人看不到頁首；只有換章（點擊、hashchange）才捲
    selectChapter(chapterById.has(hashId) ? hashId : chapters[0]?.id, { scroll: false });
}

function renderNav() {
    const nav = document.getElementById('help-chapter-nav');
    nav.replaceChildren();

    for (const chapter of chapters) {
        const btn = document.createElement('button');
        btn.type = 'button';
        btn.className = 'list-group-item list-group-item-action d-flex align-items-center gap-2';
        btn.dataset.chapterId = chapter.id;
        btn.append(icon(chapter.icon || DEFAULT_CHAPTER_ICON), document.createTextNode(chapter.title));
        btn.addEventListener('click', () => selectChapter(chapter.id));
        nav.appendChild(btn);
    }
}

function selectChapter(id, { scroll = true } = {}) {
    const chapter = chapterById.get(id);
    if (!chapter) return;

    currentId = id;
    history.replaceState(null, '', `#${id}`);

    for (const btn of document.querySelectorAll('#help-chapter-nav button')) {
        btn.classList.toggle('active', btn.dataset.chapterId === id);
    }

    document.getElementById('help-chapter-title').textContent = chapter.title;
    renderChapterContent(chapter);
    renderRelated(chapter);

    if (scroll) scrollToElement(document.getElementById('help-chapter-content'));
}

/** 章名已在卡片標題（h2）顯示，內文開頭的「# 章名」再印一次只會讓層次變平，渲染前拿掉 */
function withoutTitleLine(content) {
    return (content ?? '').replace(/^\s*#\s+[^\r\n]*(\r?\n)?/, '');
}

/**
 * type=link 章節（回饋十八輪批次H，目前只有啟動精靈）沒有 Markdown 內容可渲染——
 * markdown-lite 刻意不支援連結，這裡另外組一張導引卡。type=markdown（既有章節）
 * 走說明書文件排版的 renderAiText。
 */
function renderChapterContent(chapter) {
    const container = document.getElementById('help-chapter-content');
    container.replaceChildren();

    if (chapter.type !== 'link') {
        renderAiText(container, withoutTitleLine(chapter.content), { asDocument: true });
        return;
    }

    const card = document.createElement('div');
    card.className = 'lf-card p-3';

    const desc = document.createElement('p');
    desc.className = 'mb-3';
    desc.textContent = '透過就緒度檢查一步步完成初始設定：儲存體、管理員帳號、郵件通知、AI 服務、NetIQ、群組授權、排程，每一步都可以跳過稍後再回來。';
    card.appendChild(desc);

    card.appendChild(linkButton('開啟啟動精靈', appUrl(chapter.href), { variant: 'primary' }));

    container.appendChild(card);
}

function renderRelated(chapter) {
    const wrap = document.getElementById('help-chapter-related');
    wrap.replaceChildren();

    const relatedChapters = (chapter.related ?? []).map(id => chapterById.get(id)).filter(Boolean);
    if (relatedChapters.length === 0) {
        wrap.classList.add('d-none');
        return;
    }

    const label = document.createElement('div');
    label.className = 'lf-text-label mb-2';
    label.textContent = '相關功能';
    wrap.appendChild(label);

    const list = document.createElement('div');
    list.className = 'd-flex flex-wrap gap-2 lf-help-nav-links';
    for (const related of relatedChapters) {
        const btn = document.createElement('button');
        btn.type = 'button';
        btn.className = 'lf-nav-item lf-nav-item--inline';
        btn.textContent = related.title;
        btn.addEventListener('click', () => selectChapter(related.id));
        list.appendChild(btn);
    }
    wrap.appendChild(list);
    wrap.classList.remove('d-none');
}

window.addEventListener('hashchange', () => {
    const hashId = location.hash.replace(/^#/, '');
    if (chapterById.has(hashId) && hashId !== currentId) selectChapter(hashId);
});

registerAiPage({ prompts: { manual: ['怎麼看今天有沒有風險？', '怎麼把交辦單轉給別人？', '高風險是怎麼判定的？'] } });
load();
