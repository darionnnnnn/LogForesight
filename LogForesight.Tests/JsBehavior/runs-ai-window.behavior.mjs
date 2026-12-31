/**
 * 排程作業頁（runs.js）「背景補跑窗口」那一列（D1）：沒有設定任何窗口、在窗口內、不在窗口內是三種不同的話。
 * 後端在前兩種都把下一次時間回成 null，畫面要靠 aiWindowConfigured 分辨。切出 renderAiWindowState 注入替身執行。
 */
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { installDom } from './mini-dom.mjs';

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const jsRoot = path.resolve(scriptDir, '..', '..', 'LogForesight.Web', 'wwwroot', 'js');
const dom = installDom();

const src = fs.readFileSync(path.join(jsRoot, 'pages', 'runs.js'), 'utf8').replaceAll('\r\n', '\n');
const extract = decl => {
    const start = src.indexOf(decl);
    assert(start >= 0, `找不到 ${decl}`);
    const open = src.indexOf('{', src.indexOf(')', start));
    let depth = 0;
    for (let i = open; i < src.length; i++) {
        if (src[i] === '{') depth++;
        else if (src[i] === '}' && --depth === 0) return src.slice(start, i + 1);
    }
    throw new Error(`未閉合 ${decl}`);
};

function load(canMaintain = true) {
    const stubs = {
        document,
        appUrl: p => `/app${p}`,
        formatDateTime: v => `T:${v}`,
        canMaintainSchedule: canMaintain
    };
    const names = Object.keys(stubs);
    const body = `${extract('function renderAiWindowState')}\nreturn renderAiWindowState;`;
    return new Function(...names, body)(...names.map(n => stubs[n]));
}

/** 閒置提示：兩份文案常數＋aiIdleHintText */
function loadHint(canMaintain) {
    const constant = name => {
        const start = src.indexOf(`const ${name} = {`);
        assert(start >= 0, `找不到 ${name}`);
        return src.slice(start, src.indexOf('\n};', start) + 3);
    };
    const body = `${constant('AI_IDLE_REASON_TEXT')}\n${constant('AI_IDLE_REASON_TEXT_NO_MAINTAIN')}\n${extract('function aiIdleHintText')}\nreturn aiIdleHintText;`;
    return new Function('canMaintainSchedule', 'formatDateTime', body)(canMaintain, v => v);
}

function loadOutcome() {
    const helpIcon = content => Object.assign(document.createElement('button'), { className: 'lf-help', help: content });
    const body = `${extract('function setMessageTone')}\n${extract('function renderLastRunOutcome')}\nreturn renderLastRunOutcome;`;
    return new Function('document', 'helpIcon', 'formatDateTime', body)(document, helpIcon, v => v);
}

const render = (...args) => {
    const render = load();
    const el = dom.newElement('span');
    render(el, ...args);
    return el;
};

const cases = {
    // 空窗口：後端 nextTriggerTime 為 null、aiWindowConfigured 為 false → 說明不會自動執行，並連到窗口設定
    async noWindowSaysNotAutomaticAndLinks() {
        const el = render(true, null, false);
        assert.equal(el.textContent, '未設定　前往設定窗口');
        assert.ok(!el.textContent.includes('窗口內，隨時可跑'), '沒有窗口不能說隨時可跑');
        const link = el.children.find(c => c.tagName?.toLowerCase() === 'a');
        assert.ok(link, '要有連結');
        assert.equal(link.href, '/app/runs#settings');
    },
    // 沒有維護權限：請管理員設定，不給進不去的連結
    async noWindowWithoutMaintainHasNoLink() {
        const el = dom.newElement('span');
        load(false)(el, true, null, false);
        assert.equal(el.textContent, '未設定');
        assert.ok(!el.children.some(c => c.tagName?.toLowerCase() === 'a'), '不得給連結');
        assert.ok(!el.textContent.includes('前往設定窗口'), el.textContent);
    },
    // 閒置提示：有維護權限指向設定與按鈕；沒有的只請管理員，不提看不到的按鈕
    async idleHintFollowsCapability() {
        assert.ok(loadHint(true)({ idleReason: 'no-window' }).includes('按「立即補跑 AI」'));
        assert.ok(loadHint(true)({ idleReason: 'backoff' }).includes('可按「立即補跑 AI」'));
        for (const reason of ['no-window', 'disabled', 'backoff']) {
            const hint = loadHint(false)({ idleReason: reason });
            assert.ok(hint && !hint.includes('立即補跑') && !hint.includes('設定 >'), `${reason}：${hint}`);
        }
        for (const reason of ['no-window', 'disabled']) assert.ok(loadHint(false)({ idleReason: reason }).includes('請管理員'), reason);
        assert.equal(loadHint(false)({ idleReason: 'outside-window' }), loadHint(true)({ idleReason: 'outside-window' }));
    },
    // 沒有窗口時整張 AI 卡（窗口列＋閒置原因）「不會自動執行」只說一次
    async noWindowConsequenceSaidOnce() {
        for (const canMaintain of [true, false]) {
            const row = dom.newElement('span');
            load(canMaintain)(row, true, null, false);
            const card = row.textContent + loadHint(canMaintain)({ idleReason: 'no-window' });
            assert.equal(card.split('不會自動執行').length - 1, 1, card);
        }
    },
    // 正常結束只寫一句，延伸說明收進 ?；輪詢重畫不換掉已掛上的 ?
    async successfulRunSaysOnlyThat() {
        const outcome = loadOutcome();
        for (const operation of ['主程序', 'AI 分析']) {
            const el = dom.newElement('div');
            const status = { lastRunEndedAt: '2026-11-26T01:00:00', lastRunSuccess: true, lastRunTriggerText: '手動' };
            outcome(el, status, operation);
            assert.equal(el.textContent, `上次${operation}：正常結束（手動，2026-11-26T01:00:00）`);
            const help = el.querySelector('.lf-help');
            assert.equal(help.help, '正常結束不代表 PRTG 與 AI 待補都做完');
            outcome(el, status, operation);
            assert.equal(el.querySelector('.lf-help'), help);
            outcome(el, { ...status, lastRunSuccess: null }, operation);
            assert.equal(el.querySelector('.lf-help'), null);
            outcome(el, status, operation);
            assert.equal(el.textContent, `上次${operation}：正常結束（手動，2026-11-26T01:00:00）`);
        }
    },
    // 窗口內：有窗口、下一次時間為 null → 隨時可跑
    async inWindowSaysAnytime() {
        const el = render(true, null, true);
        assert.equal(el.textContent, '窗口內，隨時可跑');
    },
    // 窗口外：有窗口、有下一次時間 → 顯示時間
    async outsideWindowShowsNextTime() {
        const el = render(true, '2026-11-26T01:00:00', true);
        assert.equal(el.textContent, 'T:2026-11-26T01:00:00');
    },
    // 舊回應沒帶 aiWindowConfigured：照有窗口處理，不誤報沒設定
    async missingFlagIsTreatedAsConfigured() {
        const el = render(true, null, undefined);
        assert.equal(el.textContent, '窗口內，隨時可跑');
    },
    // 兩個呼叫點（設定載入、狀態輪詢）都走同一個出口
    async bothCallSitesUseTheSharedExit() {
        assert.ok(src.includes('renderAiWindowState(aiNextTriggerEl, aiAvailable, options.nextAiTriggerTime, options.aiWindowConfigured)'));
        assert.ok(src.includes('renderAiWindowState(nextTriggerEl, aiAvailable, status.nextTriggerTime, status.aiWindowConfigured)'));
        assert.ok(!src.includes("'窗口內，隨時可跑';\n        }\n"), '不得在呼叫點各自寫一份');
    }
};

const name = process.argv[2];
if (!name) { Object.keys(cases).forEach(key => console.log(key)); process.exit(0); }
if (!cases[name]) { console.error(`未知案例：${name}`); process.exit(2); }
await cases[name]();
console.log(`PASS ${name}`);
