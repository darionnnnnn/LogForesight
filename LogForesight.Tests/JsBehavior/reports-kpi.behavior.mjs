/**
 * 報表頁（pages/reports.js）總覽的三個數字、結論句、兩份清單與走勢圖的行為測試。
 *
 * 從 production 原始碼切出函式並執行，只替換 DOM、Chart 包裝層與 api 邊界；
 * 文字角色與 metaLine／fact 載入 production 的 core/elements.js，下鑽網址用 production 的 recordsUrl。
 * 由 ReportsKpiBehaviorTests 以 `node reports-kpi.behavior.mjs <案例名>` 逐案執行。
 */
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { installDom } from './mini-dom.mjs';
import { loadElements } from './load-elements.mjs';

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const jsRoot = path.join(scriptDir, '..', '..', 'LogForesight.Web', 'wwwroot', 'js');
const source = fs.readFileSync(path.join(jsRoot, 'pages', 'reports.js'), 'utf8').replaceAll('\r\n', '\n');

const dom = installDom();
const { issueBaselineText } = await import(pathToFileURL(path.join(jsRoot, 'core', 'format.js')).href);
const { recordsUrl } = await import(pathToFileURL(path.join(jsRoot, 'core', 'paths.js')).href);
const { roleText, fact, metaLine } = loadElements(dom);

function extractFunction(declaration) {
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

/** 單行 const 宣告（PRESET_TITLES、SCOPE_LABEL 這類對照表），直接用 production 那一份 */
function extractConst(name) {
    const match = new RegExp(`const ${name} = [^;]+;`).exec(source);
    assert(match, `找不到 production 常數：${name}`);
    return match[0];
}

/** 以 production 函式原文建立可執行實例；prelude 提供該函式用到的外部變數與替身 */
function build(declarations, prelude, exportsExpr, args = {}) {
    const names = Object.keys(args);
    const body = declarations.map(d => d.startsWith('const ') ? extractConst(d.slice(6)) : extractFunction(d)).join('\n');
    return new Function(...names, `${prelude}\n${body}\nreturn ${exportsExpr};`)(...names.map(n => args[n]));
}

const formatNumber = n => (n === null || n === undefined ? '' : Number(n).toLocaleString('zh-TW'));

const STATUS_COLORS = { success: 'c-done', inProgress: 'c-progress', unhandled: 'c-open' };

/** 三個數字：以指定的資料、顯示範圍與可見風險等級建出卡片陣列 */
function makeKpi(data, scope = 'all', visibleRisk = ['高', '中', '低']) {
    return build(['const SCOPE_LABEL', 'function compareSub(', 'function scopeDrillParams(', 'function hostListUrl(',
        'function handlingSub(', 'function buildKpiCards('], `
        const currentData = data;
        const currentScope = scope;
        const visibleDayRisk = new Set(visibleRisk);
    `, '{ buildKpiCards }', { data, scope, visibleRisk, formatNumber, recordsUrl, charts: { statusColors: () => STATUS_COLORS } });
}

function baseData(overrides = {}) {
    return {
        from: '2026-10-12',
        to: '2026-11-10',
        totalHosts: 14,
        comparisonLabel: '前 30 天',
        highRiskDaysDelta: -3,
        affectedHostsDelta: 1,
        previousIssuesComparable: true,
        kpi: { highRiskDays: 150, highRiskDaysPrevious: 153, affectedHosts: 12, affectedHostsPrevious: 11 },
        handling: { openCount: 17, inProgressCount: 38, resolvedCount: 143, overdueCount: 6, totalCount: 198 },
        trend: [{ highRisk: 150, mediumRisk: 48 }],
        verdict: { lead: [], notes: [], dataNotes: [] },
        hostRanking: [], rankedHostCount: 0, issueRanking: [], rankedIssueCount: 0,
        concludedIssueCount: 0, mutedIssueCount: 0, issueStatsPending: false,
        ...overrides
    };
}

const has = (node, cls) => node.classList.contains(cls);
const walk = (node, visit) => { visit(node); (node.children ?? []).forEach(c => walk(c, visit)); };
const collect = (root, predicate) => { const found = []; walk(root, n => { if (predicate(n)) found.push(n); }); return found; };
const byClass = (root, cls) => collect(root, n => n.classList?.contains(cls));
const params = url => new URL(url, 'http://x').searchParams;

/** 兩份清單：以 production 的繪製函式填進兩個容器 */
function makeLists(overrides = {}, { scope = 'all', wall = false, days = 30 } = {}) {
    for (const id of ['host-wrapper', 'issue-wrapper', 'issue-rank-subtitle']) dom.byId.set(id, dom.newElement('div'));
    for (const id of ['host-view-all', 'host-csv', 'issue-view-all', 'issue-csv']) {
        const link = dom.newElement('a');
        link.classList.add('d-none');
        dom.byId.set(id, link);
    }
    const data = baseData({ trend: Array.from({ length: days }, () => ({ highRisk: 0, mediumRisk: 0 })), ...overrides });
    const empty = [];
    const inst = build(['const LIST_ROWS', 'const SCOPE_LABEL', 'function hostRankLabel(', 'function listRow(', 'function emptyText(', 'function renderList(', 'function hostDaysText(',
        'function issueTitle(', 'function renderLists(', 'function renderHostList(', 'function renderIssueList(', 'function renderListActions(',
        'function renderIssueRankMeta(', 'function hostListUrl(', 'function scopeDrillParams(', 'function reportCsvHref('], `
        const currentData = data;
        const currentScope = scope;
        const wall = { isActive: () => isWall };
    `, '{ renderLists, hostDaysText }', {
        data, scope, isWall: wall, formatNumber, recordsUrl, roleText, appUrl: p => p, aiPlainText: String,
        categoryName: c => `${c}類`, charts: { renderNoData: (_w, message) => empty.push(message) }
    });
    inst.renderLists(5);
    const el = id => dom.byId.get(id);
    const rows = id => byClass(el(id), 'lf-report-list__row');
    const text = (row, cls) => byClass(row, cls)[0]?.textContent ?? '';
    return { ...inst, el, rows, text, empty, data };
}

const issueRow = (over = {}) => ({
    source: 'disk', eventId: 153, issueLabel: '磁碟重試', category: 'Storage', plainExplanation: '磁碟讀寫變慢，可能快壞了。',
    hostCount: 7, dayCount: 210, activeDays: 30, isNew: false, ...over
});
const hostRow = (hostName, highRiskDays, mediumRiskDays, over = {}) =>
    ({ hostId: 3, hostName, displayName: null, highRiskDays, mediumRiskDays, latestHeadline: '每天重複失敗登入', ...over });

function makeVerdict(verdict, { scope = 'all', wall = false } = {}) {
    dom.byId.set('report-verdict', dom.newElement('div'));
    const help = [];
    const inst = build(['const VERDICT_HELP', 'function renderVerdict(', 'function scopeDrillParams('], `
        const currentData = data;
        const currentScope = scope;
        const wall = { isActive: () => isWall };
    `, '{ renderVerdict }', {
        data: baseData({ verdict }), scope, isWall: wall, recordsUrl, appUrl: p => p,
        helpIcon: text => { help.push(text); const b = dom.newElement('button'); b.className = 'lf-help'; return b; }
    });
    inst.renderVerdict();
    return { el: dom.byId.get('report-verdict'), help };
}

function makeTrend(points, { visibleRisk = ['高', '中', '低'], scope = 'all', previousTrend = [], noData = false, total = 0 } = {}) {
    for (const id of ['trend-wrapper', 'trend-toolbar', 'trend-chart']) dom.byId.set(id, dom.newElement(id === 'trend-chart' ? 'canvas' : 'div'));
    const calls = { bar: 0, line: [], noData: [], toolbar: [] };
    const charts = {
        riskColors: () => ({ 高: 'c-high', 中: 'c-mid', 低: 'c-low' }),
        bar: () => { calls.bar++; return { destroy() { } }; },
        line: (canvas, spec) => { calls.line.push(spec); return { destroy() { } }; },
        renderNoData: (_w, message) => { calls.noData.push(message); },
        attachToolbar: (_c, spec) => { calls.toolbar.push(spec); }
    };
    const cssVar = name => `var(${name})`;
    const inst = build(['const SCOPE_LABEL', 'function renderTrendChart(', 'function emptyText(', 'function mountToolbar(', 'function clearToolbar(', 'function scopeDrillParams(', 'function reportCsvHref('], `
        const currentData = { from: '2026-10-12', to: '2026-11-10', handlingScope: 'all', comparisonMode: 'previous', trend: points, previousTrend, coverage: { noData }, handling: { totalCount: total } };
        const currentScope = ${JSON.stringify(scope)};
        const visibleDayRisk = new Set(visibleRisk);
        const chartInstances = {};
    `, '{ renderTrendChart }', { points, previousTrend, noData, total, visibleRisk, charts, recordsUrl, cssVar, appUrl: p => p });
    inst.calls = calls;
    return inst;
}

const cases = {
    // ── 三個數字 ──────────────────────────────────────────────────────────
    三張卡的標籤數值與增減() {
        const cards = makeKpi(baseData()).buildKpiCards();
        assert.deepEqual(cards.map(c => c.label), ['還沒結案（一台主機一天算一筆）', '高風險', '出現過風險的主機'], '沒有資料完整度卡');
        assert.deepEqual(cards.map(c => c.value), ['55 筆', '150 筆', '12 / 14 台']);
        assert.equal(cards[1].sub, '比前 30 天少 3 筆');
        assert.equal(cards[2].sub, '比前 30 天多 1 台');
        const same = makeKpi(baseData({ highRiskDaysDelta: 0 })).buildKpiCards();
        assert.equal(same[1].sub, '和前 30 天一樣多');
        // 不能比時後端不給差；卡片不自己拿本期減前期
        const none = makeKpi(baseData({ comparisonLabel: null, highRiskDaysDelta: null, affectedHostsDelta: null })).buildKpiCards();
        assert.deepEqual([none[1].sub, none[2].sub], [undefined, undefined], '沒有可比的前期就不寫增減');
    },
    結論句與高風險卡讀同一個增減() {
        const data = baseData({ highRiskDaysDelta: -7, verdict: { lead: [], notes: ['高風險比前 30 天少 7 筆'], dataNotes: [] } });
        const card = makeKpi(data).buildKpiCards()[1].sub;
        assert(makeVerdict(data.verdict).el.textContent.includes(`高風險${card}`), card);
    },
    基準說明_和後端共用案例() {
        const cases = JSON.parse(fs.readFileSync(path.join(scriptDir, 'baseline-text-cases.json'), 'utf8'));
        for (const c of cases) {
            assert.equal(issueBaselineText({
                baselineOccurrenceDays: c.days, baselineMedianHostCount: c.median,
                baselineLatestHostCount: c.latest, baselineDeviationMultiplier: c.multiplier
            }), c.want);
        }
    },
    第一張卡_有進展時畫三段進度條() {
        const sub = makeKpi(baseData()).buildKpiCards()[0].sub;
        assert(sub.textContent.includes('這段期間共 198 筆：高風險 150、中風險 48'), sub.textContent);
        const bar = byClass(sub, 'lf-stack-bar')[0];
        assert.deepEqual(bar.children.map(seg => seg.style['--lf-swatch']), ['c-done', 'c-progress', 'c-open']);
        assert(Math.abs(bar.children.reduce((sum, seg) => sum + Number(seg.style['--lf-share']), 0) - 100) < 1e-9);
        for (const t of ['已處理 143', '處理中 38', '未處理 17']) assert(sub.textContent.includes(t), t);
    },
    第一張卡_全部未處理不畫進度條() {
        const data = baseData({ handling: { openCount: 198, inProgressCount: 0, resolvedCount: 0, overdueCount: 0, totalCount: 198 } });
        const sub = makeKpi(data).buildKpiCards()[0].sub;
        assert(sub.textContent.includes('還沒有任何一筆開始處理'), sub.textContent);
        assert.equal(byClass(sub, 'lf-stack-bar').length, 0);
    },
    第一張卡_中風險被藏起來只寫高風險() {
        const sub = makeKpi(baseData(), 'all', ['高']).buildKpiCards()[0].sub;
        assert(sub.textContent.includes('高風險 150'));
        assert(!sub.textContent.includes('中風險'), sub.textContent);
    },
    第一張卡_縮小顯示範圍時不說成整體() {
        const data = baseData({ trend: [{ highRisk: 40, mediumRisk: 15 }], handling: { openCount: 55, inProgressCount: 0, resolvedCount: 0, overdueCount: 0, totalCount: 55 } });
        const sub = makeKpi(data, 'unassigned').buildKpiCards()[0].sub;
        assert.equal(sub.textContent, '符合「未指派」的 55 筆（含已結案）：高風險 40、中風險 15');
        assert.equal(byClass(sub, 'lf-stack-bar').length, 0);
    },
    第一張卡_未結案與未處理的範圍本來就沒有已結案() {
        const data = baseData({ trend: [{ highRisk: 40, mediumRisk: 15 }], handling: { openCount: 55, inProgressCount: 0, resolvedCount: 0, overdueCount: 0, totalCount: 55 } });
        for (const [scope, label] of [['unresolved', '未結案'], ['open', '未處理']]) {
            assert.equal(makeKpi(data, scope).buildKpiCards()[0].sub.textContent, `符合「${label}」的 55 筆：高風險 40、中風險 15`);
        }
    },
    三張卡的下鑽網址_全部與未指派() {
        const all = makeKpi(baseData()).buildKpiCards().map(c => c.url);
        assert.equal(params(all[0]).get('statuses'), 'open,in_progress');
        assert.equal(params(all[0]).get('riskLevels'), '高,中');
        assert.equal(params(all[1]).get('riskLevels'), '高');
        assert.equal(params(all[2]).get('view'), 'host', '主機卡點進依主機的視角，台數才對得上');
        for (const url of all) assert.deepEqual([params(url).get('from'), params(url).get('to')], ['2026-10-12', '2026-11-10']);

        const mine = makeKpi(baseData(), 'unassigned').buildKpiCards().map(c => c.url);
        for (const url of mine) assert.equal(params(url).get('unassigned'), 'true', url);
        assert.equal(params(mine[2]).get('view'), null, '依主機的視角不支援處理狀態條件，改連明細清單');
        assert.equal(params(makeKpi(baseData(), 'open').buildKpiCards()[0].url).getAll('statuses').join(), 'open', '不得重複帶 statuses');
    },

    // ── 結論句 ────────────────────────────────────────────────────────────
    結論句_逾期是連結_其他照文字() {
        const verdict = { lead: [{ text: '還有 55 筆風險沒結案，其中 ', alert: false }, { text: '6 筆逾期', alert: true }, { text: '。', alert: false }],
            notes: ['5 台主機幾乎天天高風險', '高風險和前 30 天一樣多'], dataNotes: ['資料只到 12/27'] };
        const { el, help } = makeVerdict(verdict);
        const alerts = byClass(el, 'lf-text-alert');
        assert.equal(alerts.length, 1);
        assert.equal(alerts[0].tagName, 'A');
        assert.equal(alerts[0].textContent, '6 筆逾期');
        const q = params(alerts[0].href);
        assert.deepEqual([q.get('overdue'), q.get('from'), q.get('to'), q.get('riskLevels'), q.get('unassigned')], ['true', '2026-10-12', '2026-11-10', '高,中', null]);
        assert(el.textContent.includes('5 台主機幾乎天天高風險；高風險和前 30 天一樣多。'));
        assert.equal(byClass(el, 'lf-progress-dot').length, 1, '資料狀況前面有圓點');
        assert.equal(help.length, 1);
        assert.equal(params(byClass(makeVerdict(verdict, { scope: 'unassigned' }).el, 'lf-text-alert')[0].href).get('unassigned'), 'true');
    },
    結論句_沒有缺資料時問號仍在_沒有圓點() {
        const { el, help } = makeVerdict({ lead: [{ text: '這段期間沒有主機出現風險。', alert: false }], notes: [], dataNotes: [] });
        assert.equal(help.length, 1);
        assert.equal(byClass(el, 'lf-help').length, 1);
        assert.equal(byClass(el, 'lf-progress-dot').length, 0);
    },
    結論句_大螢幕不輸出連結() {
        const { el } = makeVerdict({ lead: [{ text: '6 筆逾期', alert: true }], notes: [], dataNotes: [] }, { wall: true });
        assert.equal(collect(el, n => n.tagName === 'A').length, 0);
        assert.equal(byClass(el, 'lf-text-alert')[0].tagName, 'SPAN');
    },

    // ── 兩份清單 ──────────────────────────────────────────────────────────
    問題清單_天數用不重複的日子() {
        const r = makeLists({ issueRanking: [issueRow()], rankedIssueCount: 1 });
        const [row] = r.rows('issue-wrapper');
        assert.equal(r.text(row, 'lf-report-list__figure'), '7 台，出現 30 天', '用 activeDays，不是每台各算一次的 dayCount');
        assert.equal(r.text(row, 'lf-report-list__name'), '磁碟讀寫變慢');
        assert.equal(r.text(row, 'lf-report-list__detail'), '', '沒有第二行');
        assert.equal(row.title, '磁碟重試');
        assert(row.textContent.includes('磁碟重試'), '正式名稱讀得到');
    },
    問題清單_標題重複或沒有白話說明時寫正式名稱() {
        const r = makeLists({ issueRanking: [
            issueRow({ issueLabel: '規則甲' }), issueRow({ issueLabel: '規則乙', eventId: 2, isNew: true }),
            issueRow({ issueLabel: 'Auditing EventId 4672', eventId: 3, plainExplanation: null, category: 'Security' })
        ], rankedIssueCount: 3 });
        const rows = r.rows('issue-wrapper');
        assert.deepEqual(rows.map(row => r.text(row, 'lf-report-list__detail')), ['規則甲', '規則乙・本期新出現', 'Auditing EventId 4672']);
        assert.equal(r.text(rows[2], 'lf-report-list__name'), 'Security類問題（還沒有白話說明）');
    },
    問題清單_前面那段不可比時不標新出現() {
        const r = makeLists({ issueRanking: [issueRow({ isNew: true })], rankedIssueCount: 1, previousIssuesComparable: false });
        assert.equal(r.text(r.rows('issue-wrapper')[0], 'lf-report-list__detail'), '');
    },
    清單_各最多五列_超過五筆才有看全部() {
        const many = n => ({
            hostRanking: Array.from({ length: n }, (_, i) => hostRow(`H${i}`, 1, 0)), rankedHostCount: n,
            issueRanking: Array.from({ length: n }, (_, i) => issueRow({ eventId: i })), rankedIssueCount: n
        });
        const five = makeLists(many(5));
        assert.equal(five.rows('host-wrapper').length, 5);
        assert(has(five.el('host-view-all'), 'd-none') && has(five.el('issue-view-all'), 'd-none'), '5 筆全看得到，不用看全部');
        const six = makeLists(many(6));
        assert.equal(six.rows('host-wrapper').length, 5);
        assert.equal(six.rows('issue-wrapper').length, 5);
        assert(!has(six.el('host-view-all'), 'd-none') && !has(six.el('issue-view-all'), 'd-none'));
        assert.equal(six.el('host-view-all').textContent, '看全部 6 台');
        assert.equal(six.el('issue-view-all').textContent, '看全部問題');
    },
    清單_下鑽網址_全部與未指派() {
        const over = { hostRanking: [hostRow('H1', 2, 0)], rankedHostCount: 12, issueRanking: [issueRow()], rankedIssueCount: 9 };
        const all = makeLists(over);
        assert.equal(all.rows('host-wrapper')[0].href, '/hosts/3');
        const issue = params(all.rows('issue-wrapper')[0].href);
        assert.deepEqual([issue.get('view'), issue.get('source'), issue.get('eventId'), issue.get('riskLevels'), issue.get('from')],
            ['issue', 'disk', '153', '高,中,低', '2026-10-12']);
        assert.equal(params(all.el('host-view-all').href).get('view'), 'host');
        assert.equal(params(all.el('issue-view-all').href).get('view'), 'issue');

        const mine = makeLists(over, { scope: 'unassigned' });
        assert.equal(params(mine.el('host-view-all').href).get('view'), null);
        assert.equal(params(mine.el('host-view-all').href).get('unassigned'), 'true');
        assert.equal(mine.el('host-view-all').textContent, '看全部', '另一份清單的筆數不是台數');
        assert.equal(params(mine.rows('issue-wrapper')[0].href).get('unassigned'), null, '問題清單不帶顯示範圍');
    },
    清單_下載CSV不管幾筆都在() {
        const r = makeLists();
        assert(r.el('host-csv').href.startsWith('/api/reports/export/hosts?from=2026-10-12'), r.el('host-csv').href);
        assert(r.el('issue-csv').href.startsWith('/api/reports/export/issues?from=2026-10-12'));
    },
    清單_沒有資料時各寫一句() {
        const r = makeLists();
        for (const [id, text] of [['host-wrapper', '沒有主機出現風險'], ['issue-wrapper', '沒有需要注意的問題']]) {
            // 一般文字流的一行字：圖表用的絕對定位空狀態放進沒有定位的清單容器會跑到卡片外
            const [line] = r.el(id).children;
            assert.deepEqual([line.tagName, line.textContent], ['P', text]);
        }
        assert.deepEqual(r.empty, []);
        assert.equal(r.rows('host-wrapper').length, 0);
    },
    // 沒收到資料不能寫成沒有風險：與結論句「這段期間還沒有資料」同一個判斷
    沒有資料的期間_走勢與清單都寫還沒有資料() {
        const zero = [{ date: '2026-11-08', highRisk: 0, mediumRisk: 0, errorCount: 0 }];
        const empty = { handling: { totalCount: 0 }, coverage: { noData: true } };
        const lists = makeLists(empty);
        for (const id of ['host-wrapper', 'issue-wrapper']) assert.equal(lists.el(id).children[0].textContent, '這段期間還沒有資料');
        const trend = makeTrend(zero, { noData: true });
        trend.renderTrendChart();
        assert.deepEqual(trend.calls.noData, ['這段期間還沒有資料']);

        // 資料還沒收齊、但已經收到風險：結論句照算，清單也不能說沒有資料
        const partly = makeLists({ handling: { totalCount: 3 }, coverage: { noData: true }, hostRanking: [hostRow('H1', 3, 0)] });
        assert.equal(partly.el('issue-wrapper').children[0].textContent, '沒有需要注意的問題');

        // 選了顯示範圍：空的只代表沒有符合的；問題清單不吃顯示範圍，不改
        const scoped = makeLists({ handling: { totalCount: 0 }, coverage: { noData: false } }, { scope: 'open' });
        assert.equal(scoped.el('host-wrapper').children[0].textContent, '沒有符合「未處理」的主機');
        assert.equal(scoped.el('issue-wrapper').children[0].textContent, '沒有需要注意的問題');
        const scopedTrend = makeTrend(zero, { scope: 'open' });
        scopedTrend.renderTrendChart();
        assert.deepEqual(scopedTrend.calls.noData, ['沒有符合「未處理」的主機']);
    },
    清單_大螢幕不輸出連結() {
        const r = makeLists({ hostRanking: [hostRow('H1', 2, 0)], issueRanking: [issueRow()] }, { wall: true });
        for (const id of ['host-wrapper', 'issue-wrapper']) {
            assert.equal(collect(r.el(id), n => n.tagName === 'A').length, 0);
            assert.equal(byClass(r.el(id), 'lf-report-list__go').length, 0);
        }
    },
    主機天數的寫法() {
        const { hostDaysText } = makeLists();
        assert.equal(hostDaysText(hostRow('a', 30, 0), 30), '30 天都高風險');
        assert.equal(hostDaysText(hostRow('a', 25, 3), 30), '30 天中 25 天高風險');
        assert.equal(hostDaysText(hostRow('a', 0, 9), 30), '中風險 9 天');
        assert.equal(hostDaysText(hostRow('a', 34, 0), 30), '30 天都高風險', '合併過的主機同一天兩筆，不寫超過期間天數');
        assert.equal(hostDaysText(hostRow('a', 0, 34), 30), '中風險 30 天');
        assert.equal(hostDaysText(hostRow('a', 1, 0), 1), '高風險');
        assert.equal(hostDaysText(hostRow('a', 0, 1), 1), '中風險');
    },
    問題清單的四種說明() {
        const note = over => makeLists(over.data ?? over, over.options).el('issue-rank-subtitle');
        assert.equal(note({}).hidden, true);
        assert.equal(note({ data: {}, options: { scope: 'open' } }).textContent, '不受「顯示範圍」影響');
        assert.equal(note({ issueStatsPending: true, issueStatsPendingHint: '回填中' }).textContent, '回填中');
        assert.equal(note({ concludedIssueCount: 61 }).textContent, '另有 61 個已有結論（未列入）');
        assert.equal(note({ concludedIssueCount: 2, mutedIssueCount: 3 }).textContent, '另有 2 個已有結論（未列入）・3 個靜音中（未列入）');
    },

    // ── 排行標籤 ──────────────────────────────────────────────────────────
    排行標籤_有顯示名() {
        const { hostRankLabel } = build(['function hostRankLabel('], '', '{ hostRankLabel }');
        assert.equal(hostRankLabel({ hostName: '10.1.2.3', displayName: '檔案伺服器' }), '檔案伺服器（10.1.2.3）');
    },
    排行標籤_沒有顯示名() {
        const { hostRankLabel } = build(['function hostRankLabel('], '', '{ hostRankLabel }');
        assert.equal(hostRankLabel({ hostName: 'SRV-01', displayName: null }), 'SRV-01');
        assert.equal(hostRankLabel({ hostName: 'SRV-01' }), 'SRV-01');
        assert.equal(hostRankLabel({ hostName: 'SRV-01', displayName: '' }), 'SRV-01');
    },

    // ── 風險趨勢（折線）───────────────────────────────────────────────────
    走勢是折線_不填色_高中實線_前期灰虛線() {
        const points = [
            { date: '2026-11-08', highRisk: 3, mediumRisk: 1, errorCount: 0 },
            { date: '2026-11-09', highRisk: 0, mediumRisk: 2, errorCount: 1 }
        ];
        const previousTrend = [
            { dayIndex: 0, date: '2026-10-09', highRisk: 5, mediumRisk: 0 },
            { dayIndex: 1, date: '2026-10-10', highRisk: 2, mediumRisk: 1 }
        ];
        const t = makeTrend(points, { previousTrend });
        t.renderTrendChart();
        assert.equal(t.calls.bar, 0, '不得再用 charts.bar');
        assert.equal(t.calls.line.length, 1, '要經 charts.line 建立折線');
        const spec = t.calls.line[0];
        const [high, medium, previous] = spec.data.datasets;
        assert.deepEqual(spec.data.datasets.map(d => d.label), ['高風險', '中風險', '前期高風險'], '最多三條');
        for (const ds of spec.data.datasets) assert.equal(ds.fill, false, '三條都不填色');
        assert.deepEqual([high.borderColor, high.borderWidth], ['c-high', 2.5]);
        assert.deepEqual([medium.borderColor, medium.borderWidth], ['c-mid', 1.5]);
        assert.equal(previous.borderColor, 'var(--lf-gray-400)', '前期用灰色，紅橘只給本期兩條');
        assert.equal(high.pointRadius, 0, '兩天以上不畫點');
        assert(!('borderDash' in high) && !('borderDash' in medium), '本期兩條都是實線');
        assert.deepEqual(previous.borderDash, [6, 4], '前期高風險是虛線（線型不同，不只靠顏色）');
        assert.deepEqual(previous.data, [5, 2], '前期依期間第幾天對齊');
        assert.deepEqual(spec.data.labels, ['11-08', '11-09']);
        for (const ds of spec.data.datasets) assert(!('kind' in ds), '內部標記不得傳給圖表庫');
        assert.equal(spec.options.interaction.intersect, true, '點資料點才下鑽');
        assert.equal(spec.options.scales.x.ticks.autoSkip, true, '長期間靠 autoSkip 省略刻度');
        assert.equal(t.calls.toolbar.length, 1, '保留表格切換');
        assert.equal(t.calls.toolbar[0].title, '每天有幾台主機有風險');
        assert.deepEqual(t.calls.toolbar[0].tableColumns, ['日期', '高風險', '中風險', '錯誤數', '前期高風險']);
        assert.deepEqual(t.calls.toolbar[0].tableRows[0], ['2026-11-08', 3, 1, 0, 5]);
    },
    走勢_只有一天時畫出資料點() {
        const t = makeTrend([{ date: '2026-11-08', highRisk: 3, mediumRisk: 1, errorCount: 0 }], { previousTrend: [] });
        t.renderTrendChart();
        for (const ds of t.calls.line[0].data.datasets) assert(ds.pointRadius > 0, '一個點連不成線，不畫點整張圖是空的');
    },
    趨勢圖_工具列帶完整CSV下載連結() {
        const t = makeTrend([{ date: '2026-11-08', highRisk: 3, mediumRisk: 1, errorCount: 0 }], { previousTrend: [] });
        t.renderTrendChart();
        const spec = t.calls.toolbar[0];
        assert.equal(spec.csvHref, '/api/reports/export/trend?from=2026-10-12&to=2026-11-10&handlingScope=all&compare=previous',
            '下載連結帶同一組期間與顯示範圍，由伺服器輸出完整資料');
        assert(!('csvTable' in spec), '內部標記不得傳給圖表庫');
    },
    趨勢圖下鑽_高_中_前期各帶各的日期與層級() {
        const points = [{ date: '2026-11-08', highRisk: 3, mediumRisk: 1, errorCount: 0 }];
        const previousTrend = [{ dayIndex: 0, date: '2026-10-09', highRisk: 5, mediumRisk: 0 }];
        const t = makeTrend(points, { previousTrend });
        t.renderTrendChart();
        const drill = t.calls.line[0].drillTo;
        const high = new URL(drill({ index: 0, datasetIndex: 0 }), 'http://x');
        assert.equal(high.searchParams.get('riskLevels'), '高');
        assert.equal(high.searchParams.get('from'), '2026-11-08');
        assert.equal(high.searchParams.get('to'), '2026-11-08');
        assert.equal(new URL(drill({ index: 0, datasetIndex: 1 }), 'http://x').searchParams.get('riskLevels'), '中');
        const prev = new URL(drill({ index: 0, datasetIndex: 2 }), 'http://x');
        assert.equal(prev.searchParams.get('from'), '2026-10-09', '前期線的點下鑽到前期那一天');
        assert.equal(prev.searchParams.get('riskLevels'), '高');
        assert.equal(drill({ index: 5, datasetIndex: 2 }), null, '前期沒有那一天就不下鑽');
    },
    趨勢圖_前期早於保留線的點為null_不畫點_表格留白_不下鑽() {
        const points = [
            { date: '2026-11-08', highRisk: 3, mediumRisk: 1, errorCount: 0 },
            { date: '2026-11-09', highRisk: 1, mediumRisk: 0, errorCount: 0 },
            { date: '2026-11-10', highRisk: 0, mediumRisk: 0, errorCount: 0 }
        ];
        const previousTrend = [
            { dayIndex: 0, date: '2026-05-01', highRisk: null, mediumRisk: null },
            { dayIndex: 1, date: '2026-05-02', highRisk: 4, mediumRisk: 0 },
            { dayIndex: 2, date: '2026-05-03', highRisk: 0, mediumRisk: 0 }
        ];
        const t = makeTrend(points, { previousTrend });
        t.renderTrendChart();
        const spec = t.calls.line[0];
        const previous = spec.data.datasets.find(d => d.label === '前期高風險');
        assert.deepEqual(previous.data, [null, 4, 0], 'null 不畫點（斷線），真的 0 仍是 0');
        assert.deepEqual(t.calls.toolbar[0].tableRows.map(r => r[4]), ['', 4, 0], '表格／CSV 對 null 留白、0 照寫');
        const drill = spec.drillTo;
        assert.equal(drill({ index: 0, datasetIndex: 2 }), null, 'null 的前期日沒有資料可下鑽');
        assert(drill({ index: 1, datasetIndex: 2 }), '有資料的前期日仍可下鑽');
        assert(drill({ index: 2, datasetIndex: 2 }), '值為 0 的前期日仍可下鑽');
    },
    趨勢圖下鑽帶上顯示範圍() {
        const points = [{ date: '2026-11-08', highRisk: 3, mediumRisk: 1, errorCount: 0 }];
        const all = makeTrend(points);
        all.renderTrendChart();
        assert.equal(new URL(all.calls.line[0].drillTo({ index: 0, datasetIndex: 0 }), 'http://x').searchParams.get('statuses'), null, '全部範圍不帶條件');
        const open = makeTrend(points, { scope: 'open' });
        open.renderTrendChart();
        assert.equal(new URL(open.calls.line[0].drillTo({ index: 0, datasetIndex: 0 }), 'http://x').searchParams.get('statuses'), 'open', '線只算未處理時，下鑽也只看未處理');
    },
    趨勢圖_沒有前期資料時不畫前期線() {
        const t = makeTrend([{ date: '2026-11-08', highRisk: 3, mediumRisk: 1, errorCount: 0 }], { previousTrend: [] });
        t.renderTrendChart();
        assert.deepEqual(t.calls.line[0].data.datasets.map(d => d.label), ['高風險', '中風險'], '比較期整段超出保留期時前期線不畫');
        assert.deepEqual(t.calls.toolbar[0].tableColumns, ['日期', '高風險', '中風險', '錯誤數']);
    },
    趨勢圖_中風險被隱藏時只畫高() {
        const t = makeTrend([{ date: '2026-11-08', highRisk: 3, mediumRisk: 0, errorCount: 0 }], { visibleRisk: ['高'] });
        t.renderTrendChart();
        assert.deepEqual(t.calls.line[0].data.datasets.map(d => d.label), ['高風險']);
    },
    趨勢圖_期間全為0顯示無資料() {
        const t = makeTrend([
            { date: '2026-11-08', highRisk: 0, mediumRisk: 0, errorCount: 0 },
            { date: '2026-11-09', highRisk: 0, mediumRisk: 0, errorCount: 0 }
        ]);
        t.renderTrendChart();
        assert.equal(t.calls.line.length, 0, '全為 0 不畫圖');
        assert.deepEqual(t.calls.noData, ['這段期間每天都是 0 台']);
    },

    // ── 工具列條件文字 ────────────────────────────────────────────────────
    條件文字只讀已套用的快照_不讀還沒套用的輸入() {
        for (const id of ['report-period-title', 'report-period-meta', 'wall-period-title', 'wall-period-meta']) dom.byId.set(id, dom.newElement('span'));
        // 使用者在「更多條件」改了日期與比較模式但還沒按套用（activePresetDays 已是 null、輸入欄是去年同期），
        // 這時重繪（進大螢幕、視窗縮放）不得把沒套用的條件畫成已套用
        dom.byId.set('report-compare', Object.assign(dom.newElement('select'), { value: 'yoy' }));
        const inst = build(['const PRESET_TITLES', 'const SCOPE_LABEL', 'function shortDate(', 'function periodSummary(', 'function renderToolbarSummary('], `
            const currentData = { from: '2026-10-12', to: '2026-11-10' };
            const currentScope = 'all';
            const activePresetDays = null;
            const appliedView = { presetDays: 30, compare: 'previous' };
            const filterMore = null;
        `, '{ renderToolbarSummary }');
        inst.renderToolbarSummary();
        assert.equal(dom.byId.get('report-period-title').textContent, '近 30 天');
        assert.equal(dom.byId.get('report-period-meta').textContent, '10/12–11/10 · 對比前一期');
        assert.equal(dom.byId.get('wall-period-title').textContent, '近 30 天', '大螢幕標頭同一份');
    },
    工具列條件文字() {
        const { periodSummary } = build(['const PRESET_TITLES', 'const SCOPE_LABEL', 'function shortDate(', 'function periodSummary('], '', '{ periodSummary }');
        assert.deepEqual(
            periodSummary({ presetDays: 30, from: '2026-10-12', to: '2026-11-10', compare: 'previous', scope: 'all' }),
            { title: '近 30 天', meta: '10/12–11/10 · 對比前一期' });
        assert.deepEqual(
            periodSummary({ presetDays: null, from: '2026-10-01', to: '2026-10-05', compare: 'yoy', scope: 'unresolved' }),
            { title: '自訂期間', meta: '10/01–10/05 · 對比去年同期 · 僅未結案' });
        assert.equal(periodSummary({ presetDays: 1, from: '2026-11-10', to: '2026-11-10', compare: 'previous', scope: 'all' }).meta, '11/10 · 對比前一期');
        assert.equal(periodSummary({ presetDays: 90, from: '2025-12-12', to: '2026-03-10', compare: 'previous', scope: 'all' }).meta,
            '2025/12/12–2026/03/10 · 對比前一期', '跨年的區間要帶年份');
    }
};

const name = process.argv[2];
if (!name) {
    console.log(Object.keys(cases).join('\n'));
    process.exit(0);
}
assert(cases[name], `未知的案例：${name}`);
await cases[name]();
console.log(`PASS ${name}`);
