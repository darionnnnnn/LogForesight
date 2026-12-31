/**
 * 第 76-2 輪批次 C-4：健康整體狀態的兩個消費端。
 *  - 健康頁頂端（health.js 的 renderHealthOverall）：顯示狀態與原因；正常時不顯示原因清單。
 *  - 導覽健康告示（core/layout.js 的 loadHealthBanner）：狀態不正常時列出原因；沒有維護與開發監看能力的角色不發請求。
 * 以 production 原始碼切出函式本體執行，只替換外部相依（API／能力判斷／共用元件）。
 * 由 HealthAttentionBehaviorTests 以 `node health-attention.behavior.mjs <案例名>` 逐案執行。
 */
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { installDom } from './mini-dom.mjs';
import { loadElements } from './load-elements.mjs';

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const jsRoot = path.resolve(scriptDir, '..', '..', 'LogForesight.Web', 'wwwroot', 'js');
const read = rel => fs.readFileSync(path.join(jsRoot, rel), 'utf8').replaceAll('\r\n', '\n').replace(/^﻿/, '');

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

const find = (node, predicate) => { const out = []; node.find(n => { if (predicate(n)) out.push(n); return false; }); return out; };

// ── 健康頁頂端 ─────────────────────────────────────────────

function overallEnv() {
    const dom = installDom();
    const { statusNote } = loadElements(dom);
    const host = document.createElement('div');
    const docStub = { getElementById: id => (id === 'health-overall' ? host : null), createElement: t => document.createElement(t) };
    const source = read('pages/health.js');
    const factory = new Function('document', 'statusNote', 'formatNumber',
        `${extractFunction(source, 'function renderHealthOverall(')}\nreturn renderHealthOverall;`);
    return { render: factory(docStub, statusNote, n => String(n)), host };
}

const reasonRows = host => find(host, n => n.tagName === 'LI');

/** PRTG 快照卡：回傳畫面上每一行文字 */
function snapshotLines(snapshot) {
    const dom = installDom();
    const host = document.createElement('div');
    const docStub = { getElementById: id => (id === 'health-prtg-snapshot' ? host : null), createElement: t => document.createElement(t) };
    const statusBadge = text => { const badge = dom.newElement('span'); badge.textContent = text; return badge; };
    new Function('document', 'statusBadge', 'formatDateTime',
        `${extractFunction(read('pages/health.js'), 'function renderPrtgSnapshotHealth(')}\nreturn renderPrtgSnapshotHealth;`)(
        docStub, statusBadge, v => String(v))(snapshot);
    return host.children.map(child => child.textContent);
}

// ── 導覽告示 ───────────────────────────────────────────────

function bannerEnv({ capabilities, freshness = { stale: false }, attention = { status: 'ok', reasons: [] }, attentionFails = false }) {
    const dom = installDom();
    const { disclosure } = loadElements(dom);
    const calls = [];
    let bar = 'untouched';
    const api = {
        get: async url => {
            calls.push(url);
            if (url === '/api/health/attention') { if (attentionFails) throw new Error('boom'); return attention; }
            return freshness;
        }
    };
    const source = read('core/layout.js');
    const body = ['function freshnessReason(', 'async function loadHealthBanner('].map(d => extractFunction(source, d)).join('\n');
    const factory = new Function('api', 'hasCapability', 'registerAlert', 'formatDateTime', 'appUrl', 'document', 'disclosure',
        `${body}\nreturn loadHealthBanner;`);
    const load = factory(api, (_, c) => capabilities.includes(c), (_, node) => { bar = node; }, v => String(v), p => p, document, disclosure);
    return { load, calls, bar: () => bar };
}

const reasons = [
    { key: 'retention', text: '保留清除有 1 段失敗（歷史紀錄），其餘段已照常執行。' },
    { key: 'lastRun', text: '最近一趟分析執行失敗。' },
    { key: 'freshness', text: '排程資料已超過 48 小時沒有成功更新。' }
];

// ── 站台連續性卡片（第 85 輪 C1） ─────────────────────────

function siteEnv() {
    const dom = installDom();
    const { statusNote } = loadElements(dom);
    const host = document.createElement('div');
    const eventsHost = document.createElement('div');
    const tables = [];
    const docStub = {
        getElementById: id => (id === 'health-site-continuity' ? host : id === 'health-site-continuity-events' ? eventsHost : null),
        createElement: t => document.createElement(t)
    };
    const source = read('pages/health.js');
    const factory = new Function('document', 'statusNote', 'formatNumber', 'formatDateTime', 'renderTable',
        `${extractFunction(source, 'function renderSiteContinuity(')}\nreturn renderSiteContinuity;`);
    const render = factory(docStub, statusNote, n => String(n), v => `T(${v})`, (container, spec) => tables.push({ container, spec }));
    return { render, host, tables };
}

const site = events => ({ processStartedAt: '2026-12-10T08:00:00', lastHeartbeatAt: '2026-12-10T09:00:00', downtimeMinutes24h: 45, events });

// ── 健康頁卡片收合 ─────────────────────────────────────────

/** 卡片清單取自 Health.cshtml 的宣告，展開邏輯取自 health.js */
function cardEnv() {
    const view = fs.readFileSync(path.resolve(jsRoot, '..', '..', 'Views', 'Pages', 'Health.cshtml'), 'utf8');
    const list = [...view.matchAll(/<details class="lf-card[^>]*data-health-alert="([^"]+)"/g)]
        .map(m => ({ open: false, dataset: { healthAlert: m[1] } }));
    assert.ok(list.length >= 9, `健康頁卡片都要是可收合的 details：${list.length}`);
    const open = new Function('document', `${extractFunction(read('pages/health.js'), 'function openAlertedCards(')}\nreturn openAlertedCards;`)(
        { querySelectorAll: () => list });
    return { cards: () => list, open };
}

/** 背景工作表的每一列；階段對照表取自 core/run-phases.js 原文 */
function backgroundRows(detail) {
    let rows;
    const phases = read('core/run-phases.js').replaceAll('export ', '');
    const stubs = {
        document: { getElementById: () => ({ appendChild: () => { } }) },
        renderTable: (_, spec) => { rows = spec.rows; },
        formatNumber: n => String(n), cryptoStatus: () => '', aiProbeStatusText: () => '',
        aiQuestionRows: () => [], hostDayRecoveryStatus: () => '', mailLedgerNotice: () => null, prtgFreshnessLabel: s => s
    };
    const source = read('pages/health.js');
    const functions = ['function jobStateText(', 'function upgradeRows(', 'function renderBackgroundJobs('].map(d => extractFunction(source, d)).join('\n');
    new Function(...Object.keys(stubs), `${phases}\n${functions}\nreturn renderBackgroundJobs;`)(...Object.values(stubs))(detail);
    return rows;
}

const analysisStatus = analysisPhase => backgroundRows({ analysisRunning: true, analysisPhase }).find(r => r.item === '分析執行').status;

/** 升級期的六項全部做完時後端回的值 */
const UPGRADE_DONE = {
    backfillInProgress: false, sourceKeyBackfillComplete: true, riskySourceKeyBackfillComplete: true,
    migrationState: 'completed', permissionChangeMigrationState: 'completed',
    issueFirstSeenSeedState: 'completed', issueFirstSeenSeedFailures: 0
};
const UPGRADE_ITEMS = ['升級資料整理', '問題排行資料整理', '來源名稱鍵回填', '處理狀態遷移', '權限異動遷移', '首見日合併', '風險事件資料整理'];
const upgradeRows = overrides => backgroundRows({ ...UPGRADE_DONE, ...overrides })
    .filter(r => UPGRADE_ITEMS.includes(r.item)).map(r => [r.item, r.status]);

const cases = {
    upgradeAllDoneIsOneRow() {
        assert.deepEqual(upgradeRows({ permissionChangeMigrationState: 'skipped', issueFirstSeenSeedState: 'skipped' }),
            [['升級資料整理', '完成']]);
    },
    upgradeRunningItemExpands() {
        assert.deepEqual(upgradeRows({ backfillInProgress: true, backfillDone: 3, backfillTotal: 9, sourceKeyBackfillComplete: false,
            sourceKeyBackfillDone: 0, sourceKeyBackfillTotal: 0, migrationState: 'running' }),
            [['問題排行資料整理', '進行中（3 / 9）'], ['來源名稱鍵回填', '進行中（0 / 0）'], ['處理狀態遷移', '進行中']]);
    },
    upgradeCompletedWithFailuresExpands() {
        assert.deepEqual(upgradeRows({ issueFirstSeenSeedFailures: 2 }), [['首見日合併', '完成，失敗 2 次']]);
    },
    upgradeRiskyEventsStillRunningExpands() {
        const rows = upgradeRows({ riskySourceKeyBackfillComplete: false, riskySourceKeyBackfillDone: 0, riskySourceKeyBackfillTotal: 0 });
        assert.deepEqual(rows, [['風險事件資料整理', '尚未完成']]);
        assert(!JSON.stringify(rows).includes('"完成'), '前五項做完、第六項還在跑時不得出現「完成」');
    },
    snapshotStateWords() {
        const words = { healthy: '正常', covered: '歷史值補足', insufficient: '未達標', unknown: '資料未知', other: '資料未知' };
        for (const [state, word] of Object.entries(words))
            assert.equal(snapshotLines({ state, message: '', recentHours: [] })[0], word, state);
    },
    analysisPhaseIsChinese() {
        const source = read('core/run-phases.js');
        const table = source.slice(source.indexOf('PROGRESS_PHASE_LABEL = {'), source.indexOf('};', source.indexOf('PROGRESS_PHASE_LABEL = {')));
        const codes = [...table.matchAll(/^\s*'?([a-z-]+)'?:/gm)].map(m => m[1]);
        assert(codes.includes('netiq') && codes.includes('prtg-sync-devices'), `代碼清單沒抓到：${codes}`);
        for (const code of codes) {
            const status = analysisStatus(code);
            assert.match(status, /^執行中（.*[\u4e00-\u9fff].*）$/, code);
            assert(!status.includes(code), `${code} 原樣露出：${status}`);
        }
        assert.equal(analysisStatus('brand-new-phase'), '執行中', '沒有對照的代碼不露出英文');
        assert.equal(analysisStatus(null), '執行中');
        assert.match(read('pages/health.js'), /import \{ PROGRESS_PHASE_LABEL \} from '\.\.\/core\/run-phases\.js';/);
    },
    // 每一種 data-health-alert 發生時，宣告它的卡片展開、其他維持收合
    healthCardsOpenForEveryReason() {
        const { cards, open } = cardEnv();
        const keys = [...new Set(cards().flatMap(c => c.dataset.healthAlert.split(',')))].filter(k => k !== 'none');
        assert.ok(keys.length >= 19, `健康頁宣告的原因種類太少：${keys.length}`);
        for (const key of keys) {
            const fresh = cardEnv();
            fresh.open([{ key }]);
            for (const card of fresh.cards()) {
                assert.equal(card.open, card.dataset.healthAlert.split(',').includes(key), `${key} → ${card.dataset.healthAlert}`);
            }
        }
    },

    // 全部正常時沒有展開的卡片；背景更新只展開不收合，使用者自己展開的保持原樣
    healthCardsStayCollapsedWhenNormalAndKeepUserChoice() {
        const { cards, open } = cardEnv();
        open([]);
        assert.ok(cards().every(c => !c.open));
        const manual = cards()[1];
        manual.open = true;
        open([]);
        assert.ok(manual.open);
    },

    // 由設定頁、精靈帶 #dispatch-readiness 進來時展開派工就緒卡
    healthDispatchReadinessHashOpensCard() {
        const run = hash => {
            const card = { open: false };
            new Function('location', 'document', `${extractFunction(read('pages/health.js'), 'function openHashCard(')}\nreturn openHashCard;`)(
                { hash }, { getElementById: id => (id === 'health-dispatch-readiness-card' ? card : null) })();
            return card.open;
        };
        assert.equal(run('#dispatch-readiness'), true);
        assert.equal(run(''), false);
    },

    // 逐小時明細是寫入筆數：資料不足時不能寫「58 / 58 個目標有可用值」，和上面的結論打架
    snapshotHourLineSaysWrittenNotUsable() {
        const hour = { hour: '01:00', targets: 58, availableValues: 58, writeFailures: 0 };
        const lines = snapshotLines({
            state: 'insufficient', warning: true, message: '連續兩個完整小時快照資料不足或寫入失敗。',
            recentHours: [hour, { ...hour, hour: '02:00', availableValues: 116, writeFailures: 2 }, { ...hour, hour: '03:00', targets: -1, availableValues: 0 }]
        });
        assert.deepEqual(lines.slice(2), [
            '01:00：快照寫入 58 筆，目標 58 個',
            '02:00：快照寫入 116 筆，目標 58 個，寫入失敗 2 次',
            '03:00：快照寫入 0 筆，目標數未知'
        ]);
        assert.ok(!lines.join('').includes('可用值'), lines.join('／'));
    },

    // 讀取失敗：頂端顯示錯誤（不在收合的卡片裡），不顯示正常、不展開任何卡片
    async healthLoadFailureShowsErrorOnTop() {
        const host = { id: 'health-overall' };
        const errors = [];
        const calls = [];
        const fn = new Function('document', 'api', 'renderError', 'loadSetupGuideHealth', 'renderHealthOverall', 'openAlertedCards',
            `${extractFunction(read('pages/health.js'), 'async function loadHealth(')}\nreturn loadHealth;`)(
            { getElementById: id => (id === 'health-overall' ? host : null) },
            { get: async () => { throw new Error('boom'); } },
            (target, options) => errors.push({ target, options }),
            async () => {}, () => calls.push('overall'), () => calls.push('open'));
        await fn();
        assert.equal(errors.length, 1);
        assert.equal(errors[0].target, host);
        assert.equal(errors[0].options.message, '無法載入系統健康資訊');
        assert.equal(errors[0].options.onRetry, fn);
        assert.deepEqual(calls, []);
    },

    // 指向 #health 的舊連結由設定頁轉到健康頁；子路徑部署帶掛載前綴，其他 hash 不動
    oldHealthHashRedirects() {
        const appUrl = new Function('window',
            `${extractFunction(read('core/paths.js'), 'function appUrl(')}\nconst BASE = window.LF_BASE;\nreturn appUrl;`)({ LF_BASE: '/LogForesight' });
        const run = hash => {
            const replaced = [];
            new Function('location', 'appUrl', `${extractFunction(read('pages/settings.js'), 'function redirectHealthHash(')}\nreturn redirectHealthHash;`)(
                { hash, replace: url => replaced.push(url) }, appUrl)();
            return replaced;
        };
        assert.deepEqual(run('#health'), ['/LogForesight/admin/health']);
        assert.deepEqual(run('#retention'), []);
        assert.deepEqual(run(''), []);
    },

    // 資料保留面板：回填進行中時顯示狀態，沒有回填時不顯示
    async retentionShowsBackfill() {
        const run = async detail => {
            const dom = installDom();
            const el = dom.newElement('div');
            el.classList.add('d-none');
            const fn = new Function('document', 'api', `${extractFunction(read('pages/settings.js'), 'async function loadBackfillStatus(')}\nreturn loadBackfillStatus;`)(
                { getElementById: id => (id === 'backfill-status' ? el : null) }, { get: async () => detail });
            await fn();
            return el;
        };
        const busy = await run({ backfillInProgress: true, backfillDone: 3, backfillTotal: 9 });
        assert.ok(!busy.classList.contains('d-none'));
        assert.match(busy.textContent, /3 \/ 9/);
        assert.ok((await run({ backfillInProgress: false })).classList.contains('d-none'));
    },

    // C1-8／C1-10：警示文字取自後端原因（不重算門檻）、外部字串原樣成為文字
    siteContinuityAlertFromReason() {
        const { render, host, tables } = siteEnv();
        const evil = '<img src=x onerror=alert(1)>';
        render(site([{ kind: 'environment', from: 'a', through: 'a', minutes: 0, detail: `主機名稱 ${evil}` },
                     { kind: 'downtime', from: 'b', through: 'c', minutes: 120, detail: null }]),
               [{ key: 'siteDowntime', text: '站台近 24 小時停止執行合計 45 分鐘。' }]);
        const notes = find(host, n => (n.className ?? '').includes('lf-status-note--warning'));
        assert.equal(notes.length, 1);
        assert.ok(notes[0].textContent.includes('合計 45 分鐘'));
        assert.ok(host.textContent.includes('T(2026-12-10T08:00:00)'));
        const detail = tables[0].spec.columns.find(c => c.key === 'detail');
        assert.equal(detail.render(tables[0].spec.rows[0]), `主機名稱 ${evil}`);   // 字串交給 renderTable 走 createTextNode
        assert.equal(detail.render(tables[0].spec.rows[1]), '停止 120 分鐘');
    },
    // C1-10：沒有原因時不出警示；沒有紀錄時表格顯示說明句
    siteContinuityEmptyShowsHint() {
        const { render, host, tables } = siteEnv();
        render(site([]), [{ key: 'lastRun', text: '最近一趟分析執行失敗。' }]);
        assert.equal(find(host, n => (n.className ?? '').includes('lf-status-note')).length, 0);
        assert.equal(tables[0].spec.rows.length, 0);
        assert.equal(tables[0].spec.empty.title, '近 30 天沒有停機或環境變更');
        assert.ok(tables[0].spec.empty.hint.includes('15 分鐘'));
    },
    // 後端的狀態代碼與快取類別名不直接上畫面
    backgroundCodesAreTranslated() {
        const source = read('pages/health.js');
        const build = name => new Function(`${extractFunction(source, `function ${name}(`)}\nreturn ${name};`)();
        const state = build('jobStateText');
        assert.deepEqual(['completed', 'not_started', 'running', 'pending', 'skipped', 'failed', 'unknown'].map(state),
            ['完成', '尚未開始', '進行中', '等待中', '略過', '失敗', '尚未確認']);
        assert.equal(state(null), '尚未確認');
        const cache = build('cacheName');
        assert.equal(cache('SummaryCache'), '儀表板與報表摘要');
        assert.equal(cache('其他'), '其他');
    },
    // 詢問 AI 的計數接在「AI 服務連線」後面；後端沒帶時整組不顯示
    backgroundShowsAiQuestionCounts() {
        const source = read('pages/health.js');
        const tables = [];
        const names = ['renderBackgroundJobs', 'upgradeRows', 'jobStateText', 'aiProbeStatusText', 'aiQuestionRows'];
        const render = new Function('document', 'renderTable', 'formatNumber', 'cryptoStatus', 'mailLedgerNotice', 'PROGRESS_PHASE_LABEL',
            `${names.map(n => extractFunction(source, `function ${n}(`)).join('\n')}\nreturn renderBackgroundJobs;`)(
            { getElementById: () => ({ appendChild() {} }) }, (host, spec) => tables.push(spec),
            v => Number(v).toLocaleString('en-US'), () => '正常', () => null, {});

        render({ aiQuestions: { asked: 1200, queued: 4, rejectedFull: 2, failed: 1, within15Seconds: 1190, within30Seconds: 7, over30Seconds: 2 } });
        const rows = tables[0].rows;
        const at = rows.findIndex(r => r.item === 'AI 服務連線');
        assert.deepEqual(rows.slice(at + 1, at + 3).map(r => [r.item, r.status]), [
            ['詢問 AI（站台啟動後）', '問了 1,200 題，其中排過隊 4 題、失敗 1 題；另有 2 次因人多被拒'],
            ['詢問 AI 的回覆時間', '15 秒內 1,190 題、15～30 秒 7 題、超過 30 秒 2 題']
        ]);

        render({});
        assert.ok(!tables[1].rows.some(r => r.item.startsWith('詢問 AI')));
    },
    // C14-a：需要注意 → 一則警告＋逐項原因（每項一行，文字原樣）
    overallShowsStatusAndReasons() {
        const { render, host } = overallEnv();
        render({ status: 'degraded', statusReasons: reasons });
        const notes = find(host, n => (n.className || '').includes('lf-status-note'));
        assert.equal(notes.length, 1);
        assert.ok(notes[0].className.includes('lf-status-note--warning'));
        assert.ok(notes[0].textContent.includes('3 項'), notes[0].textContent);
        const rows = reasonRows(host);
        assert.deepEqual(rows.map(r => r.textContent), reasons.map(r => r.text));
        assert.deepEqual(rows.map(r => r.attributes['data-reason-key']), ['retention', 'lastRun', 'freshness']);
    },

    // C14-a：正常 → 只有「系統狀態正常」，沒有原因清單
    overallNormalShowsNoReasonList() {
        const { render, host } = overallEnv();
        render({ status: 'ok', statusReasons: [] });
        const notes = find(host, n => (n.className || '').includes('lf-status-note'));
        assert.equal(notes.length, 1);
        assert.ok(notes[0].className.includes('lf-status-note--success'));
        assert.ok(notes[0].textContent.includes('系統狀態正常'));
        assert.equal(find(host, n => n.attributes?.['data-health-reasons'] === '1').length, 0);
        assert.equal(reasonRows(host).length, 0);
    },

    // 重畫：先有原因、再變正常，原因清單消失（不留殘影）
    overallRerenderClearsReasons() {
        const { render, host } = overallEnv();
        render({ status: 'degraded', statusReasons: reasons });
        assert.equal(reasonRows(host).length, 3);
        render({ status: 'ok', statusReasons: [] });
        assert.equal(reasonRows(host).length, 0);
    },

    // down：錯誤型訊息（role=alert）
    overallDownUsesErrorNote() {
        const { render, host } = overallEnv();
        render({ status: 'down', statusReasons: [{ key: 'storage', text: '資料庫無法連線，請檢查儲存設定與資料庫服務。' }] });
        const note = find(host, n => (n.className || '').includes('lf-status-note--error'))[0];
        assert.ok(note, '應有錯誤型訊息');
        assert.equal(note.getAttribute('role'), 'alert');
        assert.equal(reasonRows(host).length, 1);
    },

    // 原因文字走 textContent：帶標籤字元的外部字串不被當成 HTML
    overallReasonTextIsPlainText() {
        const { render, host } = overallEnv();
        render({ status: 'degraded', statusReasons: [{ key: 'prtgDevicesPurged', text: '<img src=x onerror=alert(1)>' }] });
        const row = reasonRows(host)[0];
        assert.equal(row.textContent, '<img src=x onerror=alert(1)>');
        assert.equal(find(host, n => n.tagName === 'IMG').length, 0);
    },

    // C14-b：狀態不正常 → 告示列出原因（「排程資料過期」由原本那一條負責，不重複列）
    async bannerListsReasonsWhenNotOk() {
        const { load, bar } = bannerEnv({ capabilities: ['Maintain'], attention: { status: 'degraded', reasons } });
        await load({});
        const node = bar();
        assert.ok(node && node !== 'untouched');
        const items = find(node, n => n.tagName === 'LI').map(n => n.textContent);
        assert.deepEqual(items, [reasons[0].text, reasons[1].text]);
        const links = find(node, n => n.tagName === 'A').map(a => a.href);
        assert.deepEqual(links, ['/admin/health']);
        assert.ok(node.children[0].textContent.includes('需要注意'));
    },

    // 同時有排程過期告示與其他原因：原本那條保留，下面多列原因
    async bannerKeepsStaleBarAndAddsReasons() {
        const { load, bar } = bannerEnv({
            capabilities: ['Maintain'],
            freshness: { stale: true, acked: false, lastSuccessAt: 'x', adminContacts: [] },
            attention: { status: 'degraded', reasons }
        });
        await load({});
        const node = bar();
        assert.ok(node.children[0].textContent.includes('排程資料已超過 48 小時沒有成功更新'));
        assert.equal(find(node, n => n.tagName === 'LI').length, 2);
        assert.deepEqual(find(node, n => n.tagName === 'A').map(a => a.href), ['/runs', '/admin/health']);
    },

    // 原因清單一律收進揭露（預設收合、按鈕寫明項數），告示才只佔一行
    async bannerCollapsesReasonsBeyondTwo() {
        const many = [
            { key: 'a', text: '原因甲。' }, { key: 'b', text: '原因乙。' }, { key: 'c', text: '原因丙。' }
        ];
        const { load, bar } = bannerEnv({ capabilities: ['Maintain'], attention: { status: 'degraded', reasons: many } });
        await load({});
        const node = bar();
        const list = find(node, n => n.attributes?.['data-health-reasons'] === '1')[0];
        assert.equal(find(list, n => n.tagName === 'LI').length, 3);
        assert.ok(list.className.includes('d-none'), '預設收合');
        const toggle = find(node, n => n.tagName === 'BUTTON')[0];
        assert.ok(toggle.textContent.includes('3 項'), toggle.textContent);
        assert.equal(toggle.getAttribute('aria-controls'), list.id);
        assert.equal(toggle.getAttribute('aria-expanded'), 'false');
        toggle.listeners.click[0]({ stopPropagation() {} });
        assert.ok(!list.className.includes('d-none'), '展開後可見');
        const few = bannerEnv({ capabilities: ['Maintain'], attention: { status: 'degraded', reasons: many.slice(0, 2) } });
        await few.load({});
        assert.equal(find(few.bar(), n => n.tagName === 'BUTTON').length, 1);
        assert.ok(find(few.bar(), n => n.attributes?.['data-health-reasons'] === '1')[0].className.includes('d-none'));
    },

    // 正常且排程沒過期 → 不顯示
    async bannerHiddenWhenOk() {
        const { load, bar } = bannerEnv({ capabilities: ['Maintain'] });
        await load({});
        assert.equal(bar(), null);
    },

    // 只有開發監看能力：照樣查、照樣列原因，但不給進不去的設定頁連結
    async bannerDevMonitorSeesReasonsWithoutSettingsLink() {
        const { load, bar, calls } = bannerEnv({ capabilities: ['DevMonitor'], attention: { status: 'degraded', reasons } });
        await load({});
        assert.deepEqual(calls.sort(), ['/api/health/attention', '/api/health/freshness']);
        assert.equal(find(bar(), n => n.tagName === 'LI').length, 2);
        assert.equal(find(bar(), n => n.tagName === 'A').length, 0);
        assert.ok(bar().textContent.includes('請聯絡系統管理員'), '沒有 Maintain 的人看到原因後要有下一步');
    },

    // 主文已寫出「請聯絡：A、B。」就不再多一行「請聯絡系統管理員。」；主文沒有聯絡人才補
    async bannerContactLineNotRepeatedWhenMainTextHasContacts() {
        const stale = { stale: true, acked: false, lastSuccessAt: 'x', adminContacts: ['王小明', '林小華'] };
        const withContacts = bannerEnv({ capabilities: ['DevMonitor'], freshness: stale, attention: { status: 'degraded', reasons } });
        await withContacts.load({});
        const node = withContacts.bar();
        assert.ok(node.children[0].textContent.includes('請聯絡：王小明、林小華。'));
        assert.ok(!node.textContent.includes('請聯絡系統管理員'), '主文已有聯絡人，不可再多一行');
        const without = bannerEnv({ capabilities: ['DevMonitor'], freshness: { ...stale, adminContacts: [] }, attention: { status: 'degraded', reasons } });
        await without.load({});
        assert.ok(without.bar().textContent.includes('請聯絡系統管理員'), '沒有聯絡人時仍補下一步');
    },

    // 有 Maintain 的人有連結可處理，不多寫「請聯絡」
    async bannerMaintainHasNoContactLine() {
        const { load, bar } = bannerEnv({ capabilities: ['Maintain'], attention: { status: 'degraded', reasons } });
        await load({});
        assert.ok(!bar().textContent.includes('請聯絡系統管理員'));
    },

    // C14-b：沒有維護與開發監看能力 → 一個請求都不發，告示向協調器移除
    async bannerNoCapabilityMakesNoRequest() {
        const { load, bar, calls } = bannerEnv({ capabilities: ['ViewAll', 'Assign'], attention: { status: 'degraded', reasons } });
        await load({});
        assert.deepEqual(calls, []);
        assert.equal(bar(), null);
    },

    // 原因端點失敗：當作沒有原因，排程過期告示照常
    async bannerAttentionFailureKeepsStaleBar() {
        const { load, bar } = bannerEnv({
            capabilities: ['Maintain'], attentionFails: true,
            freshness: { stale: true, acked: false, lastSuccessAt: 'x', adminContacts: [] }
        });
        await load({});
        assert.ok(bar().children[0].textContent.includes('排程資料已超過 48 小時'));
        assert.equal(find(bar(), n => n.tagName === 'LI').length, 0);
    },

    // 原因端點失敗且排程正常：不顯示、不擲例外
    async bannerAttentionFailureAloneShowsNothing() {
        const { load, bar } = bannerEnv({ capabilities: ['Maintain'], attentionFails: true });
        await load({});
        assert.equal(bar(), null);
    }
};

const name = process.argv[2];
if (!name) {
    console.log(Object.keys(cases).join('\n'));
    process.exit(0);
}
assert(cases[name], `未知案例：${name}`);
await cases[name]();
console.log(`PASS ${name}`);
