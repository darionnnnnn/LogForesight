/**
 * 執行總表（runs.js）展開某日：renderDayDetailInto 各日期各持有獨立的排序／篩選／分頁狀態。
 * 切出函式本體、注入替身執行。
 */
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { installDom } from './mini-dom.mjs';

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const jsRoot = path.resolve(scriptDir, '..', '..', 'LogForesight.Web', 'wwwroot', 'js');
installDom();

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

const repoRoot = path.resolve(scriptDir, '..', '..');
const readRepo = file => fs.readFileSync(path.join(repoRoot, file), 'utf8').replaceAll('\r\n', '\n');
const enumMembers = (file, name) => new RegExp(`enum ${name} \\{([^}]*)\\}`).exec(readRepo(file))[1]
    .split(',').map(m => m.trim().toLowerCase()).filter(Boolean);
const stringConstants = file => [...readRepo(file).matchAll(/public const string \w+ = "([^"]+)";/g)].map(m => m[1]);

const { fact, metaLine } = await import(pathToFileURL(path.join(jsRoot, 'core', 'elements.js')));
const { aiStateText, recoveryReasonText } = await import(pathToFileURL(path.join(jsRoot, 'core', 'format.js')));

/** 單日主機明細的欄位與展開內容：production 原文，畫面元件為替身 */
function loadColumns() {
    const from = src.indexOf('/* ── 單日主機明細');
    const to = src.indexOf('* 日期列就地展開');
    assert(from >= 0 && to > from, '找不到單日主機明細區段');
    const block = src.slice(from, src.lastIndexOf('/**', to));
    const listStart = src.indexOf('const RUN_LIST_COLUMNS');
    const list = src.slice(listStart, src.indexOf('\n];', listStart) + 3);
    const stubs = {
        document, fact, metaLine, aiStateText, recoveryReasonText,
        runTriggerText: r => r.triggerText,
        STATUS_META: { success: { label: '成功' }, warning: { label: '有警告' }, none: { label: '未執行' } },
        appUrl: value => `/lf${value}`,
        headerWithHelp: (title, content) => Object.assign(document.createElement('span'), { help: { title, content } }),
        button: label => Object.assign(document.createElement('button'), { textContent: label }),
        showDetail: () => { }, formatDateTime: v => v, formatDuration: v => v
    };
    const names = Object.keys(stubs);
    const body = [extract('function statusBadgeCell'), extract('function viewRunButton'), block, list,
        'return { DAY_DETAIL_COLUMNS, RUN_LIST_COLUMNS, progressDetail };'].join('\n');
    const made = new Function(...names, body)(...names.map(n => stubs[n]));
    return {
        columns: made.DAY_DETAIL_COLUMNS,
        progress: row => made.DAY_DETAIL_COLUMNS[2].render(row),
        detail: row => made.progressDetail(row),
        runListStatus: made.RUN_LIST_COLUMNS.find(c => c.title === '狀態'),
        runListTrigger: made.RUN_LIST_COLUMNS.find(c => c.title === '觸發來源')
    };
}

/** 每一步都做完的一列，個別案例只改要驗的欄位 */
const host = overrides => ({
    hostName: 'WEB01', status: 'success', isLocal: false, runId: 1, decisionVersion: 1, workflowOutcome: 'complete',
    parentWorkflowState: 'succeeded', prtgWorkflowState: 'succeeded', aiState: 'done', aiWorkflowState: 'succeeded',
    caseWorkflowState: 'succeeded', mailWorkflowState: 'none', ...overrides
});
const text = cell => typeof cell === 'string' ? cell : cell.textContent;
const lines = cell => typeof cell === 'string' ? [cell] : cell.children.map(c => c.textContent);
const swatches = cell => typeof cell === 'string' ? [] : cell.querySelectorAll('.lf-swatch').map(s => s.style['--lf-swatch']);
/** 展開區的「標籤 值」 */
const facts = detail => Object.fromEntries(detail.querySelectorAll('.lf-text-label')
    .map(label => [label.textContent, label.parentElement.textContent.slice(label.textContent.length + 1)]));

const tick = () => new Promise(resolve => setImmediate(resolve));
const tickMany = async () => { for (let i = 0; i < 5; i++) await tick(); };

function load() {
    const spy = { urls: [], tables: new Map(), pagers: new Map() };
    const stubs = {
        document,
        DAY_DETAIL_COLUMNS: [],
        progressDetail: () => null,
        STATUS_META: { success: { label: '成功' }, failed: { label: '失敗' }, recheck: { label: '空資料待複查' } },
        createSeqGuard: () => { let latest = 0; return { next: () => ++latest, isCurrent: seq => seq === latest }; },
        loadPageSize: () => 20,
        savePageSize: () => { },
        renderLoading: () => { },
        renderError: () => { },
        renderTable: (container, opts) => spy.tables.set(container, opts),
        renderPagination: (container, opts) => spy.pagers.set(container, opts),
        api: {
            get: async url => {
                spy.urls.push(url);
                return { items: [], page: 1, pageSize: 20, total: 100 };
            }
        }
    };
    const names = Object.keys(stubs);
    const body = `${extract('async function renderDayDetailInto')}\nreturn renderDayDetailInto;`;
    return { render: new Function(...names, body)(...names.map(n => stubs[n])), spy };
}

/** 一個儲存格展開後的三個容器（狀態篩選列、列表、分頁）與目前註冊的處理常式 */
const handles = (spy, cell) => ({
    select: () => cell.children[0].children[1],
    table: () => spy.tables.get(cell.children[1]),
    pager: () => spy.pagers.get(cell.children[2])
});
const query = url => new URLSearchParams(url.split('?')[1]);
const lastUrl = spy => spy.urls[spy.urls.length - 1];

const cases = {
    async eachDayKeepsItsOwnSortAndPage() {
        const { render, spy } = load();
        const cellA = document.createElement('div');
        const cellB = document.createElement('div');
        const A = handles(spy, cellA), B = handles(spy, cellB);

        await render(cellA, '2026-11-01');
        assert.ok(lastUrl(spy).startsWith('/api/runs/day/2026-11-01?'), lastUrl(spy));
        assert.equal(query(lastUrl(spy)).get('page'), '1');
        assert.equal(query(lastUrl(spy)).get('sort'), 'hostName');
        assert.equal(query(lastUrl(spy)).get('dir'), 'asc');

        // 第一天：換到第 2 頁、再改排序（改排序回第 1 頁），之後再換到第 3 頁
        A.pager().onPage(2);
        await tickMany();
        assert.equal(query(lastUrl(spy)).get('page'), '2');
        A.table().onSort('status', 'desc');
        await tickMany();
        assert.equal(query(lastUrl(spy)).get('sort'), 'status');
        assert.equal(query(lastUrl(spy)).get('dir'), 'desc');
        assert.equal(query(lastUrl(spy)).get('page'), '1', '改排序回第 1 頁');
        A.pager().onPage(2);
        await tickMany();

        // 第二天此時才展開：必須是預設狀態，且網址是自己的日期
        const before = spy.urls.length;
        await render(cellB, '2026-11-02');
        assert.equal(spy.urls.length, before + 1);
        const bFirst = lastUrl(spy);
        assert.ok(bFirst.startsWith('/api/runs/day/2026-11-02?'), bFirst);
        assert.equal(query(bFirst).get('page'), '1', '第二天不沿用第一天的頁碼');
        assert.equal(query(bFirst).get('sort'), 'hostName', '第二天不沿用第一天的排序');
        assert.equal(query(bFirst).get('dir'), 'asc');

        // 第二天換頁：只動自己
        B.pager().onPage(3);
        await tickMany();
        assert.ok(lastUrl(spy).startsWith('/api/runs/day/2026-11-02?'));
        assert.equal(query(lastUrl(spy)).get('page'), '3');
        assert.equal(query(lastUrl(spy)).get('sort'), 'hostName');

        // 第一天再動一次：保留自己的排序、日期仍是第一天，不被第二天的頁碼帶走
        A.pager().onPage(4);
        await tickMany();
        const aNext = lastUrl(spy);
        assert.ok(aNext.startsWith('/api/runs/day/2026-11-01?'), aNext);
        assert.equal(query(aNext).get('page'), '4');
        assert.equal(query(aNext).get('sort'), 'status');
        assert.equal(query(aNext).get('dir'), 'desc');

        // 兩個儲存格各有自己的列表／分頁容器
        assert.notEqual(cellA.children[1], cellB.children[1]);
        assert.notEqual(cellA.children[2], cellB.children[2]);
    },

    // F-1b：狀態篩選帶到後端、換狀態回第 1 頁；選回「全部」不帶 status；另一天不受影響
    async statusFilterResetsPageAndStaysPerDay() {
        const { render, spy } = load();
        const cellA = document.createElement('div');
        const cellB = document.createElement('div');
        const A = handles(spy, cellA);
        await render(cellA, '2026-11-01');
        await render(cellB, '2026-11-02');
        assert.equal(query(lastUrl(spy)).get('status'), null, '預設不篩選');

        const labels = A.select().children.map(o => o.textContent);
        assert.deepEqual(labels, ['全部', '成功', '失敗', '空資料待複查']);

        A.pager().onPage(3);
        await tickMany();
        A.select().value = 'failed';
        A.select().dispatch('change');
        await tickMany();
        const filtered = lastUrl(spy);
        assert.ok(filtered.startsWith('/api/runs/day/2026-11-01?'), filtered);
        assert.equal(query(filtered).get('status'), 'failed');
        assert.equal(query(filtered).get('page'), '1', '換狀態回第 1 頁');

        A.select().value = '';
        A.select().dispatch('change');
        await tickMany();
        assert.equal(query(lastUrl(spy)).get('status'), null, '選回全部不帶 status');

        handles(spy, cellB).pager().onPage(2);
        await tickMany();
        assert.ok(lastUrl(spy).startsWith('/api/runs/day/2026-11-02?'));
        assert.equal(query(lastUrl(spy)).get('status'), null, '另一天的篩選不受影響');
    },

    /** 欄位只有三欄；手機寬度只留主機欄，狀態與進度排在主機名下面 */
    threeColumnsAndNarrowLayout() {
        const ui = loadColumns();
        assert.deepEqual(ui.columns.map(c => c.title), ['主機', '狀態', '處理進度']);
        const [hostColumn, statusColumn, progressColumn] = ui.columns;
        assert.equal(hostColumn.className, 'lf-truncate-lg');
        assert.ok(!hostColumn.truncate, '整格截斷會把原因一起切掉');
        for (const column of [statusColumn, progressColumn]) assert.equal(column.className, 'd-none d-lg-table-cell');
        assert.deepEqual([hostColumn.sortKey, statusColumn.sortKey, progressColumn.sortKey], ['hostName', 'status', 'workflowComplete']);

        const cell = hostColumn.render(host({ status: 'warning', statusNote: '讀不到 Security 記錄檔', mailWorkflowState: 'pending', workflowOutcome: 'pending' }));
        const narrow = cell.find(n => n.className?.split(' ').includes('d-lg-none'));
        assert.ok(narrow, '缺少窄螢幕區塊');
        const labels = narrow.querySelectorAll('.lf-text-label').map(n => n.textContent);
        assert.deepEqual(labels, ['狀態', '進度']);
        assert.ok(narrow.textContent.includes('讀不到 Security 記錄檔'), narrow.textContent);
        assert.ok(narrow.textContent.includes('郵件 待寄'), narrow.textContent);
    },

    /** 每一步都做完寫「完成」；中高風險沒有 AI 摘要要說出來；正常的列沒有色點 */
    allDoneReadsAsComplete() {
        const ui = loadColumns();
        for (const aiState of ['done', 'not-needed']) {
            const cell = ui.progress(host({ aiState }));
            assert.equal(text(cell), '完成');
            assert.equal(swatches(cell).length, 0);
        }
        const none = ui.progress(host({ aiState: 'none' }));
        assert.equal(text(none), '完成（沒有 AI 摘要）');
        assert.equal(swatches(none).length, 0);
    },

    /** 只列有問題或沒做完的步驟，有問題的在前（橘點），等系統自己做的在後（藍點） */
    onlyExceptionsProblemsFirst() {
        const ui = loadColumns();
        const cell = ui.progress(host({ aiState: 'pending', prtgWorkflowState: 'degraded', mailWorkflowState: 'failed', workflowOutcome: 'partial' }));
        assert.deepEqual(lines(cell), ['PRTG 部分失敗', '郵件 寄送失敗', 'AI 摘要 待補']);
        assert.deepEqual(swatches(cell), ['var(--lf-warning)', 'var(--lf-warning)', 'var(--lf-info)']);
        const retry = ui.progress(host({ aiState: 'retry', aiDegradedAttempts: 2, workflowOutcome: 'pending' }));
        assert.deepEqual(lines(retry), ['AI 摘要 待補（第 2 次格式異常）']);
    },

    /** 上次呼叫沒成功只在展開區說 */
    aiLastFailureOnlyInDetail() {
        const ui = loadColumns();
        const failed = host({ aiState: 'pending', aiWorkflowState: 'failed', workflowOutcome: 'pending' });
        assert.deepEqual(lines(ui.progress(failed)), ['AI 摘要 待補']);
        assert.equal(facts(ui.detail(failed))['AI 摘要'], '待補（上次沒有成功）');
        const waiting = host({ aiState: 'pending', aiWorkflowState: 'waiting', workflowOutcome: 'pending' });
        assert.equal(facts(ui.detail(waiting))['AI 摘要'], '待補');
    },

    /** 整體需注意但看不出是哪一步時，不能寫「完成」 */
    flaggedWithoutStepSaysAttention() {
        const ui = loadColumns();
        const row = host({ workflowOutcome: 'partial' });
        const cell = ui.progress(row);
        assert.deepEqual(lines(cell), ['需注意']);
        assert.deepEqual(swatches(cell), ['var(--lf-warning)']);
        assert.ok(ui.detail(row).textContent.includes('案件或郵件的紀錄不完整'));
        // 只有藍點卻判定需注意：一樣要多一行，並排在前面
        assert.deepEqual(lines(ui.progress(host({ mailWorkflowState: 'pending', workflowOutcome: 'partial' }))), ['需注意', '郵件 待寄']);
        // 整體還沒做完而各步驟看不出來：不寫「完成」
        assert.deepEqual(lines(ui.progress(host({ workflowOutcome: 'pending' }))), ['待補']);
    },

    /** 資料等待恢復：認不得的代碼是系統自己排隊，內容無效、主機識別無效與內容過大要人看 */
    resumeSummarySitsUnderStatus() {
        const ui = loadColumns();
        const run = { status: 'warning', triggerText: '排程', resumeSummary: '3 台裝置待補' };
        assert.ok(text(ui.runListStatus.render(run)).includes('仍待補：3 台裝置待補'));
        assert.equal(text(ui.runListTrigger.render(run)), '排程');
        assert.equal(text(ui.runListStatus.render({ ...run, resumeSummary: null })), '有警告');
    },

    // 展開區的恢復原因寫中文；不認得的代碼只寫狀態，不印出英文
    recoveryReasonInChinese() {
        const ui = loadColumns();
        const shown = reason => facts(ui.detail(host({ workflowRecoveryState: 'waiting', workflowRecoveryReason: reason, workflowOutcome: 'pending' })))['資料'];
        assert.equal(shown('recovery-payload-invalid'), '需檢查（內容無法解析）');
        assert.equal(shown('recovery-host-id-invalid'), '需檢查（主機編號無效）');
        assert.equal(shown('recovery-payload-over-limit'), '需檢查（內容過大）');
        assert.equal(shown('recovery-something-new'), '排隊恢復中');
    },

    recoveryStates() {
        const ui = loadColumns();
        const recovery = (reason, outcome) => host({ workflowRecoveryState: 'waiting', workflowRecoveryReason: reason, workflowOutcome: outcome });
        for (const reason of ['recovery-something-new']) {
            const cell = ui.progress(recovery(reason, 'pending'));
            assert.deepEqual(lines(cell), ['資料排隊恢復中']);
            assert.deepEqual(swatches(cell), ['var(--lf-info)']);
            assert.ok(!ui.detail(recovery(reason, 'pending')).textContent.includes('recovery-'));
        }
        for (const reason of ['recovery-payload-invalid', 'recovery-host-id-invalid', 'recovery-payload-over-limit']) {
            const cell = ui.progress(recovery(reason, 'partial'));
            assert.deepEqual(lines(cell), ['資料需檢查']);
            assert.deepEqual(swatches(cell), ['var(--lf-warning)']);
        }
    },

    /** 後端每個步驟代碼寫的字逐字固定；不認得的代碼寫「未知」、不把代碼印出來 */
    everyStepCodeHasExactWords() {
        const ui = loadColumns();
        const members = enumMembers('LogForesight.Core/Service/HostDayWorkflowState.cs', 'WorkflowLegState');
        assert.equal(members.length, 8, members.join());
        const leg = { succeeded: '完成', waiting: '待補', running: '待補', deferred: '待補', overdue: '待補', disabled: '不適用', degraded: '部分失敗', failed: '失敗' };
        const prtg = { ...leg, overdue: '待補，已超過等待時間', disabled: '未啟用' };
        const steps = [
            ['parentWorkflowState', 'NetIQ 分析', leg], ['prtgWorkflowState', 'PRTG', prtg], ['caseWorkflowState', '案件', leg]
        ];
        for (const [field, name, expected] of steps) {
            for (const code of members) assert.equal(facts(ui.detail(host({ [field]: code })))[name], expected[code], `${name} ${code}`);
        }
        assert.equal(facts(ui.detail(host({ prtgWorkflowState: 'not-required' })))['PRTG'], '不適用');
        const mail = { 'smtp-accepted': '已寄出', none: '不需通知', pending: '待寄', partial: '部分寄出', failed: '寄送失敗' };
        for (const [code, expected] of Object.entries(mail)) assert.equal(facts(ui.detail(host({ mailWorkflowState: code })))['郵件'], expected, code);
        const ai = {
            retry: '待補（第 2 次格式異常）', pending: '待補', abandoned: '已放棄（連續 3 次格式異常）', done: '完成',
            'not-needed': '不需要（當天低風險，不送 AI）', none: '沒有摘要（分析當時沒有設定 AI，或詳細資料已清除）'
        };
        assert.deepEqual(stringConstants('LogForesight.Core/Service/HostDayAiStatus.cs').sort(), Object.keys(ai).sort());
        for (const [code, expected] of Object.entries(ai)) assert.equal(facts(ui.detail(host({ aiState: code, aiDegradedAttempts: 2 })))['AI 摘要'], expected, code);
        for (const [field, name] of [['parentWorkflowState', 'NetIQ 分析'], ['prtgWorkflowState', 'PRTG'], ['aiState', 'AI 摘要'], ['caseWorkflowState', '案件'], ['mailWorkflowState', '郵件']]) {
            const row = host({ [field]: 'brand-new-code' });
            assert.equal(facts(ui.detail(row))[name], '未知');
            assert.ok(lines(ui.progress(row)).includes(`${name} 未知`));
            assert.equal(swatches(ui.progress(row))[0], 'var(--lf-warning)');
            assert.ok(!ui.detail(row).textContent.includes('brand-new-code'));
        }
    },

    /** 第一步的名稱依主機來源 */
    firstStepNamedBySource() {
        const ui = loadColumns();
        const local = host({ isLocal: true, parentWorkflowState: 'failed', workflowOutcome: 'failed' });
        assert.equal(facts(ui.detail(local))['本機分析'], '失敗');
        assert.ok(!ui.detail(local).textContent.includes('NetIQ'));
        assert.deepEqual(lines(ui.progress(local)), ['本機分析 失敗']);
        assert.equal(facts(ui.detail(host({ isLocal: false })))['NetIQ 分析'], '完成');
    },

    /** 沒有進度紀錄寫「—」；連執行都沒有的列不能展開 */
    rowsWithoutProgress() {
        const ui = loadColumns();
        const empty = host({ decisionVersion: null, runId: null });
        assert.equal(text(ui.progress(empty)), '—');
        assert.equal(ui.detail(empty), null);
        const ran = host({ decisionVersion: null, runId: 7 });
        assert.equal(text(ui.progress(ran)), '—');
        assert.ok(ui.detail(ran).find(n => n.tagName === 'BUTTON' && n.textContent === '檢視執行'));
    },

    /** 原因行只用後端的 statusNote；舊紀錄的「無階段資料」收在展開區 */
    statusNoteVisibleAndLegacyInDetail() {
        const ui = loadColumns();
        const status = ui.columns[1];
        const warned = status.render(host({ status: 'warning', statusNote: '只取到部分資料' }));
        assert.ok(warned.find(n => n.className === 'lf-text-meta' && n.textContent === '只取到部分資料'), warned.textContent);
        const legacy = host({ legacy: true, decisionVersion: null, runId: 3 });
        assert.equal(status.render(legacy).textContent, '成功');
        assert.ok(!ui.columns[0].render(legacy).textContent.includes('無階段資料'));
        assert.ok(ui.detail(legacy).textContent.includes('無階段資料'));
    },

    /** 展開區最後是說明書那一節的連結，另開分頁 */
    detailEndsWithHelpLink() {
        const ui = loadColumns();
        const detail = ui.detail(host({ runId: 5 }));
        const link = detail.children[detail.children.length - 1];
        assert.equal(link.tagName, 'A');
        assert.equal(link.textContent, '這些狀態與步驟是什麼？');
        assert.equal(link.href, '/lf/help/manual#scheduler/主機表的狀態與處理進度怎麼看');
        assert.equal(link.target, '_blank');
    },

    /** 兩張表的「狀態」欄用同一段說明；處理進度另有一段 */
    statusAndProgressHeadersHaveHelp() {
        const ui = loadColumns();
        const [, status, progress] = ui.columns;
        const dayStatus = status.renderHeader();
        const listStatus = ui.runListStatus.renderHeader();
        assert.equal(dayStatus.help.content, listStatus.help.content);
        for (const word of ['已回補', '異常中斷', '空資料待複查']) assert.ok(dayStatus.help.content.includes(word), word);
        assert.ok(progress.renderHeader().help.content.includes('完成＝該做的步驟都跑完；資料有沒有收齊看「狀態」。'));
    }
};

const name = process.argv[2];
if (!name) {
    Object.keys(cases).forEach(key => console.log(key));
    process.exit(0);
}
if (!cases[name]) {
    console.error(`未知案例：${name}`);
    process.exit(2);
}
await cases[name]();
console.log(`PASS ${name}`);
