/**
 * 問題查詢「依問題」表（records.js）：七欄、移到展開列首行的欄位、排序選單、主機群組收進「更多條件」。
 * 切出 production 函式本體、注入替身執行；elements.js 與 format.js 用 production 版本。
 * 由 RecordsIssueColumnsBehaviorTests 以 `node records-issue-columns.behavior.mjs <案例名>` 逐案執行。
 */
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { installDom } from './mini-dom.mjs';
import { loadElements } from './load-elements.mjs';

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const webRoot = path.resolve(scriptDir, '..', '..', 'LogForesight.Web');
const dom = installDom();
const read = (...parts) => fs.readFileSync(path.join(webRoot, ...parts), 'utf8').replaceAll('\r\n', '\n');
const src = read('wwwroot', 'js', 'pages', 'records.js');
const format = await import(pathToFileURL(path.join(webRoot, 'wwwroot', 'js', 'core', 'format.js')).href);
const elements = loadElements(dom);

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

/** 把 production 函式接上替身，回傳 exports 指名的那些 */
function load(declarations, stubs, exports) {
    const names = Object.keys(stubs);
    const body = `${declarations.map(extract).join('\n')}\nreturn { ${exports.join(', ')} };`;
    return new Function(...names, body)(...names.map(n => stubs[n]));
}

const base = {
    document, roleText: elements.roleText, metaLine: elements.metaLine, fact: elements.fact,
    formatNumber: n => String(n), categoryName: c => `分類-${c}`, severityName: s => s,
    issueBaselineBadge: format.issueBaselineBadge, issueBaselineText: format.issueBaselineText,
    issueDensityCell: format.issueDensityCell
};

const group = (over = {}) => ({
    source: 'disk', eventId: 153, issueLabel: 'disk 153', category: 'Storage', hostCount: 5, dayCount: 9,
    firstSeen: '2026-11-03', fleetFirstSeen: '2026-05-06', lastSeen: '2026-11-09', activeDays: 3, periodDays: 7,
    totalCount: 42, baselineOccurrenceDays: 10, baselineMedianHostCount: 2, baselineLatestHostCount: 5,
    baselineDeviationMultiplier: 2.5, maxSeverity: 'High', handlingSummary: '1 台未處理', handlers: [{ handlerId: 1, displayName: '王' }],
    ...over
});

const noBaseline = { baselineOccurrenceDays: 2, baselineMedianHostCount: null, baselineDeviationMultiplier: null };
const badges = node => node.findAll ? node.findAll(n => n.classList.contains('lf-badge')) : [];

const cases = {
    sevenColumns() {
        let options;
        const { renderIssueView } = load(['function renderIssueView'], {
            ...base, document: { getElementById: () => ({}) }, sort: { key: '', dir: 'desc' }, lastResult: { items: [group()] },
            listContainer: {}, renderTable: (c, o) => { options = o; }, headerWithHelp: t => t, applySort: () => { },
            renderIssueOccurrences: () => { }
        }, ['renderIssueView']);
        renderIssueView();
        assert.deepEqual(options.columns.map(c => c.title), ['問題', '嚴重度', '主機數', '最近出現', '處理概況', '處理人', '']);
        assert.deepEqual(options.columns.filter(c => c.sortKey).map(c => c.sortKey), ['severity', 'hostCount', 'lastSeen']);
        assert.equal(options.columns[0].className, 'lf-issue-col', '問題欄是唯一的吸收欄');
        for (const title of ['嚴重度', '主機數', '最近出現', '處理概況']) {
            assert.ok(options.columns.find(c => c.title === title).className.includes('lf-col-nowrap'), title);
        }
    },

    hostCountCellKeepsSpreadWarning() {
        const { issueHostCountCell } = load(['function issueHostCountCell'], base, ['issueHostCountCell']);
        const spread = issueHostCountCell(group());
        assert.ok(spread.textContent.includes('5 台') && spread.textContent.includes('9 主機日'));
        assert.ok(spread.textContent.includes('×2.5 擴散'));
        assert.ok(!spread.textContent.includes('基準 2 台/日'), '基準說明在展開列');
        const fresh = issueHostCountCell(group(noBaseline));
        assert.ok(!fresh.textContent.includes('×') && !fresh.textContent.includes('基準'), '沒有基準不畫徽章');
    },

    ownershipCellHasHandlersAndAssigned() {
        const stubs = { ...base, issueHandlersCell: g => g.handlers.length ? elements.roleText('h', '王') : '', issueAssignedCell: () => elements.roleText('a', '未交辦') };
        const { issueOwnershipCell } = load(['function issueOwnershipCell'], stubs, ['issueOwnershipCell']);
        assert.equal(issueOwnershipCell(group()).textContent, '王未交辦');
        assert.equal(issueOwnershipCell(group({ handlers: [] })).textContent, '未交辦');
    },

    issueCellShowsCategory() {
        const { issueGroupCell } = load(['function issueGroupCell'], base, ['issueGroupCell']);
        assert.ok(issueGroupCell(group()).textContent.includes('分類-Storage'));
    },

    issueCellWithoutExplanationSaysNone() {
        const { issueGroupCell } = load(['function issueGroupCell'], base, ['issueGroupCell']);
        for (const [category, sentence] of [['Other', '未命中任何規則的事件，分類為其他'], ['Storage', '這個問題的規則沒有填寫白話說明']]) {
            const cell = issueGroupCell(group({ category, handlers: [] }));
            const note = cell.find(n => n.classList.contains('lf-issue-explanation'));
            assert.equal(note.textContent, '無說明');
            assert.equal(note.title, sentence, '原句放提示');
        }
        const explained = issueGroupCell(group({ plainExplanation: '磁碟有壞軌' }));
        assert.ok(explained.textContent.includes('磁碟有壞軌') && !explained.textContent.includes('無說明'));
        assert.ok(!issueGroupCell(group({ knownIssue: '已知' })).textContent.includes('無說明'), '有規則描述就不補');
    },

    listProgressAndCoverageWording() {
        const badge = text => elements.roleText('lf-badge', text);
        const stubs = {
            ...base, handlingBadge: () => badge('處理中'), statusBadge: text => badge(text),
            aiStateBadge: () => badge('x'), hasNoAiSummary: () => false, renderAiText() { }, aiPlainText: t => t
        };
        const { handlingCell, headlineCell } = load(['function handlingCell', 'function headlineCell'], stubs, ['handlingCell', 'headlineCell']);
        assert.ok(handlingCell({ handlingStatus: 'open', totalIssues: 5, closedIssues: 2 }).textContent.includes('結案 2/5'));
        const gap = headlineCell({ headline: 'H', hasCoverageGap: true, aiAnalyzed: true }).textContent;
        assert.ok(gap.includes('資料不完整') && !gap.includes('涵蓋不完整'), gap);
    },

    evidenceLineHasMovedFields() {
        const { issueEvidenceLine } = load(['function issueEvidenceLine'], base, ['issueEvidenceLine']);
        const text = issueEvidenceLine(group()).textContent;
        for (const part of ['首見 2026-05-06', '本期首見 2026-11-03', '出現密度 3/7', '總次數 42', '基準 2 台/日 → 5 台']) {
            assert.ok(text.includes(part), `${part} 不在：${text}`);
        }
        const same = issueEvidenceLine(group({ fleetFirstSeen: '2026-11-03', ...noBaseline })).textContent;
        assert.ok(same.includes('首見 2026-11-03') && !same.includes('本期首見'), same);
        assert.ok(same.includes('新問題，無基準'), same);
    },

    async expandedRowStartsWithEvidenceLine() {
        for (const items of [[], [{ hostId: 1 }]]) {
            const { renderIssueOccurrences } = load(['const ISSUE_HOSTS_PAGE_SIZE', 'async function renderIssueOccurrences'], {
                ...base, issueEvidenceLine: () => elements.roleText('e', '首行'), buildQueryString: () => '', collectFilters: () => ({}),
                renderLoading: () => { }, renderError: () => { }, renderEmpty: () => { }, renderTable: () => { }, renderPagination: () => { },
                detailForIssue: () => '?', api: { get: async () => ({ items, total: items.length, page: 1, pageSize: 20 }) }
            }, ['renderIssueOccurrences']);
            const cell = document.createElement('td');
            await renderIssueOccurrences(cell, group());
            assert.equal(cell.children[0].textContent, '首行');
            assert.equal(cell.children.length, 2);
        }
    },

    csvKeepsMovedFields() {
        const { csvHeader, csvRow } = load(['function csvHeader', 'function csvRow', 'function quote'],
            { ...base, currentView: 'issue' }, ['csvHeader', 'csvRow']);
        const header = csvHeader();
        const row = csvRow(group());
        assert.equal(header.length, row.length);
        for (const [name, value] of [['首見（機房）', '2026-05-06'], ['本期首見', '2026-11-03'], ['出現天數', 3], ['期間天數', 7],
            ['總次數', 42], ['基準台數／日', 2], ['偏離倍數', 2.5], ['分類', '分類-Storage']]) {
            assert.equal(row[header.indexOf(name)], value, name);
        }
    },

    csvAiStateIsLastColumn() {
        const codes = ['retry', 'pending', 'abandoned', 'done', 'not-needed', 'none'];
        const quote = v => String(v ?? '');
        const views = {
            date: { title: 'AI 狀態', header: ['日期', '主機', '風險', '狀況', '類型', '處理狀態', '處理人'],
                item: code => ({ date: 'd', hostName: 'h', riskLevel: '中', aiState: code, aiDegradedAttempts: 2 }) },
            host: { title: '最新 AI 狀態', header: ['主機', '高風險', '中風險', '低風險', '關聯訊號', '類型', '最新日期', '最新狀況'],
                item: code => ({ hostName: 'h', aiState: code, latestAiDegradedAttempts: 2 }) }
        };
        for (const [view, spec] of Object.entries(views)) {
            const { csvHeader, csvRow } = load(['function csvHeader', 'function csvRow', 'function quote'], {
                ...base, currentView: view === 'date' ? 'detail' : view, aiStateOf: format.aiStateOf,
                formatUserName: quote, aiPlainText: quote
            }, ['csvHeader', 'csvRow']);
            assert.deepEqual(csvHeader(), [...spec.header, spec.title]);
            const words = codes.map(code => {
                const row = csvRow(spec.item(code));
                assert.equal(row.length, csvHeader().length);
                return row.at(-1);
            });
            assert.deepEqual(words, codes.map(code => format.aiStateText(code, 2).short), view);
            assert.equal(new Set(words).size, 6);
            assert(words.every(w => w && /[\u4e00-\u9fff]/.test(w)), words.join('｜'));
            // 後端多了新代碼而前端還沒跟上時，欄位不能空著
            assert.equal(csvRow(spec.item('someday')).at(-1), '未知', view);
        }
    },

    sortMenuListsEverySort() {
        const view = read('Views', 'Pages', 'Records.cshtml');
        const select = view.slice(view.indexOf('id="issue-sort"'), view.indexOf('</select>', view.indexOf('id="issue-sort"')));
        const values = [...select.matchAll(/<option value="([^"]*)"/g)].map(m => m[1]);
        assert.deepEqual(values, ['', ...['severity', 'hostCount', 'totalCount', 'lastSeen'].flatMap(k => [`${k}:desc`, `${k}:asc`])]);
    },

    sortMenuAppliesAndReflects() {
        const applied = [];
        const { applyIssueSort } = load(['function applyIssueSort'], { ...base, applySort: (...a) => applied.push(a) }, ['applyIssueSort']);
        applyIssueSort('totalCount:asc');
        applyIssueSort('');
        assert.deepEqual(applied, [['totalCount', 'asc'], ['', 'desc']]);

        const select = {};
        for (const [sort, value] of [[{ key: 'totalCount', dir: 'desc' }, 'totalCount:desc'], [{ key: '', dir: 'desc' }, '']]) {
            const { renderIssueView } = load(['function renderIssueView'], {
                ...base, document: { getElementById: id => { assert.equal(id, 'issue-sort'); return select; } }, sort,
                lastResult: { items: [] }, listContainer: {}, renderTable: () => { }, headerWithHelp: t => t,
                applySort: () => { }, renderIssueOccurrences: () => { }
            }, ['renderIssueView']);
            renderIssueView();
            assert.equal(select.value, value);
        }
    },

    groupFilterCountsInMoreFilters() {
        for (const [ids, label, expanded] of [[['3', '4'], '更多條件 1', 'true'], [[], '更多條件', 'false']]) {
            const actions = document.createElement('div');
            const more = document.createElement('div');
            more.id = 'filter-more';
            const input = () => Object.assign(document.createElement('input'), { value: '' });
            const nodes = { 'filter-more': more, 'filter-actions': actions, 'filter-event-id': input(), 'filter-source': input() };
            const { setupMoreFilters } = load(['function setupMoreFilters'], {
                document: { getElementById: id => nodes[id] }, filterDisclosure: elements.filterDisclosure,
                activeGroupIds: new Set(ids)
            }, ['setupMoreFilters']);
            const refresh = setupMoreFilters();
            const button = actions.children[0];
            assert.equal(button.textContent, label);
            assert.equal(button.getAttribute('aria-expanded'), expanded);
            assert.equal(typeof refresh, 'function');
        }
        // 主機群組列在「更多條件」面板內
        const view = read('Views', 'Pages', 'Records.cshtml');
        const more = view.indexOf('id="filter-more"');
        const group = view.indexOf('id="filter-group-row"');
        const form = view.slice(view.indexOf('id="filter-form"'), view.indexOf('</form>'));
        // 畫面順序與 Tab 順序一致：按鈕那一組在前，展開的欄位在它下面、仍在表單裡
        assert.ok(more > 0 && group > more);
        assert.ok(form.indexOf('type="submit"') > 0 && form.indexOf('type="submit"') < form.indexOf('id="filter-more"'));
        assert.ok(form.includes('id="filter-group-row"'));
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
