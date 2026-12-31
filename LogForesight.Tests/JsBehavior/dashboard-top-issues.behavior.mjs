/**
 * 儀表板「重點問題」表（dashboard.js renderTopIssues）：欄位組成、主機數格的基準徽章、首見格。
 * 切出 production 函式本體、注入替身執行；elements.js 與 format.js 用 production 版本。
 */
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { installDom } from './mini-dom.mjs';

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const jsRoot = path.resolve(scriptDir, '..', '..', 'LogForesight.Web', 'wwwroot', 'js');
installDom();
const src = fs.readFileSync(path.join(jsRoot, 'pages', 'dashboard.js'), 'utf8').replaceAll('\r\n', '\n');
const format = await import(pathToFileURL(path.join(jsRoot, 'core', 'format.js')).href);

const extract = name => {
    const start = src.indexOf(`\nfunction ${name}(`);
    assert(start >= 0, `找不到 ${name}`);
    return src.slice(start, src.indexOf('\n}\n', start) + 2);
};

function columns() {
    let options;
    const names = ['renderTopIssues', 'issueHostCell', 'issueFirstSeenCell'];
    const stubs = {
        document, renderTable: (_el, o) => { options = o; }, renderStatsPendingNote() { }, renderConcludedNote() { },
        issueNameCell() { }, issuePriorityScoreCell() { }, severityCell() { }, issueOpenCell() { }, issueChangeCell() { },
        headerWithHelp: (title, help) => { const s = document.createElement('span'); s.textContent = title; s.help = help; return s; },
        issueDensityCell: format.issueDensityCell, formatNumber: String, recordsUrl() { }, EMPTY_SCOPE_HINT: '',
        issueBaselineBadge: format.issueBaselineBadge, issueBaselineText: format.issueBaselineText
    };
    const run = new Function(...Object.keys(stubs), `${names.map(extract).join('\n')}\nreturn renderTopIssues;`)(...Object.values(stubs));
    run({ topIssues: [] });
    return options.columns;
}

function groupRiskColumns() {
    let options;
    const stubs = {
        document, renderTable: (_el, o) => { options = o; }, hasCapability: () => true,
        roleText() { }, formatNumber: String, recordsUrl() { }
    };
    const run = new Function(...Object.keys(stubs), `${extract('renderGroupRisk')}\nreturn renderGroupRisk;`)(...Object.values(stubs));
    run({ groupRisk: [] }, {});
    return options.columns;
}

const cell = (title, issue) => columns().find(c => c.title === title).render(issue);
const issue = (over = {}) => ({
    hostCount: 12, hostRatio: 0.3, firstSeen: '2026-11-03', fleetFirstSeen: '2026-05-06', daysSinceLastSeen: 0,
    baselineOccurrenceDays: 10, baselineMedianHostCount: 4, baselineLatestHostCount: 12, baselineDeviationMultiplier: 3, ...over
});

const cases = {
    columnsFitNarrowScreens() {
        assert.deepEqual(columns().map(c => c.title),
            ['問題', '分數', '嚴重度', '主機數', '未處理台數', '首見', '出現密度', '變化', '總次數']);
    },
    groupRiskCountsIssues() {
        const titles = groupRiskColumns().map(c => c.title);
        assert.ok(titles.includes('未處理問題') && !titles.includes('未處理'), titles.join('、'));
    },
    scoreColumnHasHelp() {
        const header = columns().find(c => c.title === '分數').renderHeader();
        assert.match(header.textContent, /分數/);
        assert.match(header.help, /嚴重度.*影響率.*異常擴散.*新穎度.*未處理比例.*主機分級/);
    },
    hostCellShowsBaseline() {
        const node = cell('主機數', issue());
        assert.match(node.textContent, /12/);
        assert.match(node.textContent, /30%/);
        assert.match(node.textContent, /×3\.0 擴散/);
        assert.match(node.children.at(-1).title, /基準 4 台/, '平常幾台看得到');
    },
    hostCellWithoutBaseline() {
        const node = cell('主機數', issue({ baselineOccurrenceDays: 2, baselineMedianHostCount: null, baselineDeviationMultiplier: null }));
        assert.equal(node.textContent, '1230%', '沒有基準時只有台數與影響率');
    },
    firstSeenPrefersFleet() {
        const node = cell('首見', issue());
        assert.equal(node.children[0].textContent, '2026-05-06');
        assert.equal(node.children[0].title, '本期首見 2026-11-03');
        assert.equal(node.children[1].textContent, '昨日仍在發生');
    },
    firstSeenWithoutFleet() {
        const node = cell('首見', issue({ fleetFirstSeen: null, daysSinceLastSeen: 3 }));
        assert.equal(node.children[0].textContent, '2026-11-03');
        assert.equal(node.children[0].title ?? '', '');
        assert.equal(node.children[1].textContent, '最近 3 天前');
    }
};

const name = process.argv[2];
if (!name) {
    console.log(Object.keys(cases).join('\n'));
    process.exit(0);
}
if (!cases[name]) throw new Error(`未知案例：${name}`);
await cases[name]();
console.log(`PASS ${name}`);
