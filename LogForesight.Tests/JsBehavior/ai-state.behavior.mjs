/**
 * AI 狀態徽章的行為測試：清單、風險日詳情、主機彙總與儀表板的「最新狀況」、每一處放不放與寫什麼。
 *
 * core/format.js 直接載入 production 版本；records.js 的 headlineCell、record-detail.js 的 aiStatusBadge 與
 * aiSummaryBlock 抽出原文執行，只替換 DOM 與無關的徽章工廠；
 * 由 AiStateBehaviorTests 以 `node ai-state.behavior.mjs <案例名>` 逐案執行。
 */

import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { installDom } from './mini-dom.mjs';
import { loadButton } from './load-elements.mjs';

const { copyText } = await import('../../LogForesight.Web/wwwroot/js/core/clipboard.js');   // production 的剪貼簿出口（非替身）

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const jsRoot = path.join(scriptDir, '..', '..', 'LogForesight.Web', 'wwwroot', 'js');

function sourceOf(...parts) {
    return fs.readFileSync(path.join(jsRoot, ...parts), 'utf8').replaceAll('\r\n', '\n');
}

function extractFunction(source, declaration) {
    const start = source.indexOf(declaration);
    assert(start >= 0, `找不到 production 函式：${declaration}`);
    const open = source.indexOf('{', source.indexOf(')', start));
    let depth = 0;
    for (let i = open; i < source.length; i++) {
        if (source[i] === '{') depth++;
        else if (source[i] === '}' && --depth === 0) return source.slice(start, i + 1);
    }
    throw new Error(`production 函式未閉合：${declaration}`);
}

const dom = installDom();
const button = loadButton(dom);

const format = await import(pathToFileURL(path.join(jsRoot, 'core', 'format.js')).href);
const { aiStateOf, aiStateText, aiStateBadge, hasNoAiSummary, latestStatusCell, AI_DEGRADED_MAX_ATTEMPTS } = format;

const { headlineCell } = new Function('aiStateBadge', 'hasNoAiSummary', 'aiPlainText', 'statusBadge', `
    ${extractFunction(sourceOf('pages', 'records.js'), 'function headlineCell(')}
    return { headlineCell };
`)(aiStateBadge, hasNoAiSummary, String, (text) => {
    const node = document.createElement('span');
    node.className = 'lf-badge';
    node.textContent = text;
    node.classList.add = node.classList.add.bind(node.classList);
    return node;
});

const { aiStatusBadge } = new Function('aiStateBadge', `
    ${extractFunction(sourceOf('pages', 'record-detail.js'), 'function aiStatusBadge(')}
    return { aiStatusBadge };
`)(aiStateBadge);

// 第 66 輪 C：AI 摘要區塊（含重點速報）；renderAiInline 以 textContent 附加，等同 production 對純文字的行為
const briefToasts = [];
const { aiSummaryBlock } = new Function('renderAiInline', 'toast', 'button', 'copyText', 'aiStateText', 'hasNoAiSummary', `
    ${extractFunction(sourceOf('pages', 'record-detail.js'), 'function aiSummaryBlock(')}
    ${extractFunction(sourceOf('pages', 'record-detail.js'), 'function briefBlock(')}
    return { aiSummaryBlock };
`)((el, text) => { el.appendChild(document.createTextNode(text)); }, (message, kind) => briefToasts.push([message, kind]), button, copyText, aiStateText, hasNoAiSummary);

const briefDetail = (over) => ({ aiAnalyzed: true, aiState: 'done', headline: 'H', brief: 'X', summary: 'S', trendAssessment: '', action: 'A', ...over });

/** 只收「徽章」節點（class 含 lf-badge）的文字 */
function badgeTexts(node) {
    const found = [];
    const walk = (n) => {
        if (String(n.className || '').split(' ').includes('lf-badge')) found.push(n);
        (n.children || []).forEach(walk);
    };
    walk(node);
    return found.map((n) => n.textContent);
}

const RULE = '磁碟錯誤偏多';
const ACTION = '更換磁碟';

/** 紀錄形狀：aiState 由後端判定；aiAnalyzed 只代表有沒有 AI 寫的內容可以顯示 */
const rec = (aiState, over = {}) => ({ aiState, aiAnalyzed: true, aiDegradedAttempts: 0, headline: RULE, ...over });
const retry = (attempts) => rec('retry', { aiDegradedAttempts: attempts });

const LIST_TABLE = [
    ['已完成', rec('done'), ['AI']],
    ['待補', rec('pending', { aiAnalyzed: false }), ['AI 待補']],
    ['強制重新分析中（舊結論保留）', rec('pending'), ['AI 待補']],
    ['格式異常待補第 1 次', retry(1), ['AI 待補（第 1 次格式異常）']],
    ['格式異常待補第 2 次', retry(2), ['AI 待補（第 2 次格式異常）']],
    ['已放棄', rec('abandoned', { aiDegradedAttempts: 3 }), ['AI 已放棄（格式異常）']],
    ['低風險', rec('not-needed', { aiAnalyzed: false }), []],
    ['沒有摘要', rec('none', { aiAnalyzed: false }), []],
    ['只有 PRTG 的高風險日（AI 已分析旗標為真）', rec('none'), []]
];

const DETAIL_TABLE = [
    ['已完成', rec('done'), ['AI 摘要']],
    ['待補', rec('pending', { aiAnalyzed: false }), ['AI 待補']],
    ['強制重新分析中（舊結論保留）', rec('pending'), ['AI 待補']],
    ['格式異常待補第 2 次', retry(2), ['AI 待補（第 2 次格式異常）']],
    ['已放棄', rec('abandoned', { aiDegradedAttempts: 3 }), ['AI 已放棄（格式異常）']],
    ['低風險', rec('not-needed', { aiAnalyzed: false }), ['低風險，不需 AI']],
    ['沒有摘要', rec('none', { aiAnalyzed: false }), ['沒有 AI 摘要']],
    ['只有 PRTG 的高風險日（AI 已分析旗標為真）', rec('none'), ['沒有 AI 摘要']]
];

/** 主機彙總與儀表板的主機列：格式異常次數的欄名是 latestAiDegradedAttempts */
const LATEST_TABLE = [
    ['done', 0, []],
    ['pending', 0, ['AI 待補']],
    ['retry', 2, ['AI 待補']],
    ['abandoned', 3, ['AI 已放棄']],
    ['not-needed', 0, []],
    ['none', 0, []]
];

/** 風險日詳情頁首實際放出的徽章：狀態徽章與白話總覽的「AI 摘要」 */
const detailHeader = (record) => aiSummaryBlock({ action: ACTION, ...record }, aiStatusBadge(record));

const cases = {
    aiStateOf只把後端代碼換成文字() {
        // 其他欄位寫什麼都不影響：狀態只由後端判定
        const noise = { aiPending: true, aiAnalyzed: false, detailPruned: true, headline: '（統計已完成，AI 分析排隊中）' };
        for (const code of ['retry', 'pending', 'abandoned', 'done', 'not-needed', 'none'])
            assert.deepEqual(aiStateOf({ ...noise, aiState: code, aiDegradedAttempts: 2 }), aiStateText(code, 2), code);
        assert.equal(aiStateOf({ aiState: 'retry', aiDegradedAttempts: '2' }).badge, 'AI 待補（第 2 次格式異常）');
        for (const record of [{}, null, { aiPending: true }, { aiState: 'weird' }]) assert.equal(aiStateOf(record), null);
    },
    上限常數是3() {
        assert.equal(AI_DEGRADED_MAX_ATTEMPTS, 3);
        assert(aiStateText('abandoned').short.includes('連續 3 次'));
    },
    徽章用色與說明() {
        const degraded = aiStateBadge(retry(2), 'list', 'me-1');
        assert(degraded.className.includes('lf-badge--warning'), degraded.className);
        assert(degraded.className.includes('me-1'), degraded.className);
        assert(degraded.title.includes('下一次 AI 排程自動再試'), degraded.title);
        assert(degraded.title.includes('連續 3 次'), degraded.title);

        const abandoned = aiStateBadge(rec('abandoned'), 'detail');
        assert(abandoned.className.includes('lf-badge--danger'), abandoned.className);
        assert(abandoned.title.includes('不再自動補跑'), abandoned.title);

        const pending = aiStateBadge(rec('pending'), 'list');
        assert(pending.className.includes('lf-badge--info'), pending.className);
        assert.equal(pending.title, '統計已完成，AI 摘要還沒產生。一直沒有補上時，請管理員看「排程作業」的 AI 卡');
        assert(!pending.title.includes('自動補'), pending.title);

        assert.equal(aiStateBadge(rec('done'), 'list').title, 'AI 產出摘要');
        assert.equal(aiStateBadge(rec('not-needed'), 'detail').title, '當天低風險，直接用規則判斷');
        assert.equal(aiStateBadge(rec('none'), 'detail').title, '分析當時沒有設定 AI（統計模式），或詳細資料已清除');
    },
    清單徽章文字對照() {
        for (const [label, record, expected] of LIST_TABLE) {
            const wrap = headlineCell({ ...record, handlingStatus: 'open' });
            assert.deepEqual(badgeTexts(wrap), expected, `清單：${label}`);
        }
    },
    清單降級時標題文字照常顯示() {
        const wrap = headlineCell(retry(1));
        assert(wrap.textContent.includes(RULE), wrap.textContent);
    },
    清單沒有AI摘要的標題用淡字() {
        const textOf = (record) => headlineCell(record).children.at(-1);
        for (const code of ['not-needed', 'none']) assert.equal(textOf(rec(code)).className, 'lf-text-meta', code);
        for (const code of ['done', 'pending', 'abandoned']) assert.notEqual(textOf(rec(code)).className, 'lf-text-meta', code);
    },
    最新狀況一格照矩陣加徽章() {
        for (const [code, attempts, expected] of LATEST_TABLE) {
            const cell = latestStatusCell({ aiState: code, latestAiDegradedAttempts: attempts }, RULE);
            if (expected.length === 0) assert.equal(cell, RULE, `${code} 維持純文字`);
            else {
                assert.deepEqual(badgeTexts(cell), expected, code);
                assert(cell.textContent.includes(RULE), cell.textContent);
                // 窄欄只放短徽章，完整說明在 title
                assert.equal(cell.children[0].title, aiStateText(code, attempts).hint, code);
            }
        }
    },
    詳情徽章文字對照() {
        for (const [label, record, expected] of DETAIL_TABLE)
            assert.deepEqual(badgeTexts(detailHeader(record)), expected, `詳情：${label}`);
    },
    沒有AI摘要的日子沒有速報與底色() {
        const tinted = (record) => detailHeader({ brief: 'X', ...record }).querySelectorAll('.lf-briefing__action--tinted').length;
        const briefs = (record) => detailHeader({ brief: 'X', ...record }).querySelectorAll('.lf-briefing__brief').length;
        for (const record of [rec('none'), rec('not-needed')]) {
            assert.equal(briefs(record), 0, record.aiState);
            assert.equal(tinted(record), 0, record.aiState);
        }
    },
    重新分析中仍顯示舊的AI內容() {
        const block = detailHeader(rec('pending', { brief: '舊速報' }));
        assert(block.textContent.includes('舊速報'), block.textContent);
        assert.equal(block.querySelectorAll('.lf-briefing__action--tinted').length, 1);
        assert.deepEqual(badgeTexts(block), ['AI 待補']);
    },
    已放棄的詳情常駐重新分析那一行() {
        const line = '想再試一次，請管理員到「排程作業」重新分析';
        assert(detailHeader(rec('abandoned')).textContent.includes(line));
        for (const code of ['pending', 'retry', 'done', 'not-needed', 'none'])
            assert(!detailHeader(rec(code)).textContent.includes(line), code);
        assert.equal(aiSummaryBlock({ ...rec('abandoned'), caseGrantOnly: true, headline: '' }), null);
    },
    摘要區塊重點速報位置與複製鈕() {
        const block = aiSummaryBlock(briefDetail());
        const text = block.textContent;
        assert(text.includes('重點速報'), text);
        const headlineAt = text.indexOf('H');
        const briefAt = text.indexOf('重點速報');
        const summaryAt = text.indexOf('狀況');
        assert(headlineAt < briefAt && briefAt < summaryAt, `順序錯誤：${text}`);
        const brief = block.find((n) => String(n.className || '').split(' ').includes('lf-briefing__brief'));
        assert(brief, '找不到 lf-briefing__brief');
        const copyButton = brief.find((n) => n.tagName === 'BUTTON');
        assert.equal(copyButton.getAttribute('aria-label'), '複製重點速報', '單一動作用圖示按鈕，名稱在 aria-label');
        assert(!String(copyButton.className).includes('btn-link'));
        assert(String(copyButton.className).includes('lf-no-print'));
        const textNode = brief.find((n) => String(n.className || '').split(' ').includes('lf-briefing__brief-text'));
        assert.equal(textNode.textContent, 'X');
    },
    摘要區塊沒有brief或未分析時不建節點() {
        for (const detail of [briefDetail({ brief: '' }), briefDetail({ aiAnalyzed: false }), briefDetail({ brief: undefined })]) {
            const block = aiSummaryBlock(detail);
            assert(!block.textContent.includes('重點速報'), block.textContent);
            assert.equal(block.find((n) => String(n.className || '').split(' ').includes('lf-briefing__brief')), null);
        }
        assert.equal(aiSummaryBlock({ aiAnalyzed: true }), null);
    },
    摘要區塊複製鈕成功與失敗提示() {
        const brief = aiSummaryBlock(briefDetail()).find((n) => String(n.className || '').split(' ').includes('lf-briefing__brief'));
        const button = brief.find((n) => n.tagName === 'BUTTON');
        const wait = () => new Promise((r) => setTimeout(r, 0));
        return (async () => {
            const written = [];
            Object.defineProperty(globalThis, 'navigator', { value: { clipboard: { writeText: async (t) => written.push(t) } }, configurable: true });
            button.dispatch('click'); await wait();
            assert.deepEqual(written, ['X']);
            assert.deepEqual(briefToasts.at(-1), ['已複製', 'success']);
            Object.defineProperty(globalThis, 'navigator', { value: { clipboard: { writeText: async () => { throw new Error('denied'); } } }, configurable: true });
            button.dispatch('click'); await wait();
            assert.deepEqual(briefToasts.at(-1), ['無法複製：瀏覽器不允許存取剪貼簿，請手動選取文字複製', 'warning']);
        })();
    },
    詳情案件授與檢視不顯示AI狀態() {
        assert.equal(aiStatusBadge({ ...retry(2), caseGrantOnly: true }), null);
        assert.equal(aiStatusBadge({ ...rec('none'), caseGrantOnly: true }), null);
    }
};

const name = process.argv[2];
if (!name) {
    console.log(Object.keys(cases).join('\n'));
    process.exit(0);
}
const fn = cases[name];
assert(fn, `未知案例：${name}`);
await fn();
console.log(`PASS ${name}`);
