/**
 * 問題查詢與稽核頁「以查詢字串整組套用條件」（records.js／audit.js 的 applyQuery）與稽核頁的網址同步。
 * 執行整份 production 頁面模組（只去掉 import／export），篩選列的選項取自真正的 cshtml；
 * 替身只有 API、清單呈現與網址列。由 ApplyConditionsBehaviorTests 逐案執行。
 */
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { pathToFileURL } from 'node:url';
import { installDom } from './mini-dom.mjs';
import { read, jsRoot, extract } from './load-reply-modal.mjs';

const view = name => fs.readFileSync(path.join(jsRoot, '..', '..', 'Views', 'Pages', name), 'utf8');
const load = (...p) => import(pathToFileURL(path.join(jsRoot, ...p)).href);

/** 網址列替身：location 與 history 讀寫同一份狀態 */
function makeAddressBar(pathname, search) {
    const location = { pathname, search };
    const history = {
        replaceState(_s, _t, url) { location.search = url.startsWith('?') ? url : ''; }
    };
    return { location, history };
}

/** 執行整份頁面模組；沒列在 provided 的匯入一律是不做事的替身 */
function runPage(file, provided, { document, location, history }, exposed) {
    const source = read('pages', file);
    const imports = [...source.matchAll(/^import \{([\s\S]*?)\} from .*;$/gm)]
        .flatMap(m => m[1].split(',').map(n => n.trim()).filter(Boolean));
    const body = source.replace(/^import [\s\S]*?;$/gm, '').replace(/^export /gm, '');
    const names = ['document', 'location', 'history', ...imports];
    const values = [document, location, history, ...imports.map(n => provided[n] ?? (n === 'watchChanges' ? () => () => { } : () => ({ classList: { add() { } }, append() { }, refresh() { } })))];
    return new Function(...names, `${body}\nreturn { ${exposed} };`)(...values);
}

/** 依 id 取得節點，沒有就建一個（篩選列以外的節點只需要存在） */
function makeDocument(dom) {
    const nodes = new Map();
    const get = id => {
        if (!nodes.has(id)) {
            const node = dom.newElement('div');
            node.id = id;
            node.value = '';
            node.checked = false;
            dom.newElement('div').appendChild(node);
            nodes.set(id, node);
        }
        return nodes.get(id);
    };
    return { nodes, get };
}

/** 等頁面自己的 init（guardLoad 觸發）與其中的替身請求跑完 */
const settle = async () => { for (let i = 0; i < 20; i++) await Promise.resolve(); await new Promise(r => setTimeout(r, 0)); };

async function openRecords(search, { hosts = {}, holdHosts = null } = {}) {
    const dom = installDom();
    const { get } = makeDocument(dom);
    const bar = makeAddressBar('/records', search);
    const html = view('Records.cshtml');

    for (const [id, attr] of [['filter-risk-chips', 'risk'], ['filter-category-chips', 'category'], ['filter-status-chips', 'status'], ['view-toggle', 'view']]) {
        for (const m of html.matchAll(new RegExp(`data-${attr}="([^"]+)"`, 'g'))) {
            const btn = dom.newElement('button');
            btn.dataset[attr] = m[1];
            get(id).appendChild(btn);
        }
        assert(get(id).children.length > 0, `Records.cshtml 找不到 data-${attr}`);
    }

    const document = {
        createElement: tag => dom.newElement(tag),
        createTextNode: globalThis.document.createTextNode,
        addEventListener() { },
        getElementById: get,
        querySelectorAll(selector) {
            if (selector.startsWith('.lf-toolbar__field')) return [];   // 只供閃動，另由 motion.behavior.mjs 驗
            const m = /^#([\w-]+) (?:\[data-([\w-]+)\](\.active)?|button)$/.exec(selector);
            assert(m, `未支援的選擇器：${selector}`);
            return get(m[1]).children.filter(b => (!m[2] || m[2] in b.dataset) && (!m[3] || b.classList.contains('active')));
        }
    };
    globalThis.document = document;

    const queries = [];
    const api = {
        async get(url) {
            if (url === '/api/hosts/groups') return [{ groupId: 1, groupName: '業務' }, { groupId: 2, groupName: '財務' }];
            if (url.startsWith('/api/hosts?ids=')) {
                const ids = decodeURIComponent(url.split('=')[1]).split(',');
                if (holdHosts) await holdHosts(ids);
                return { items: ids.filter(id => hosts[id]).map(id => ({ hostId: Number(id), hostName: hosts[id] })) };
            }
            queries.push(url);
            return { items: [], total: 0 };
        }
    };
    const expandedWith = [];
    const format = await load('core', 'format.js');
    const ui = read('core', 'ui.js');
    const page = runPage('records.js', {
        ...format, api,
        createSeqGuard: (await load('core', 'async-guards.js')).createSeqGuard,
        hostLabel: new Function(`${extract(read('core', 'host-quick-search.js'), 'export function hostLabel(')}\nreturn hostLabel;`)(),
        renderChips: new Function('document', `${extract(ui, 'export function renderChips(')}\nreturn renderChips;`)(document),
        filterDisclosure: (_target, count) => ({ button: dom.newElement('button'), refresh({ expand } = {}) { expandedWith.push(expand === true && count() > 0); } }),
        showRangeProblem: () => null, bindRangeChips() { }, loadPageSize: () => 20, PAGE_SIZE_OPTIONS: [20, 50, 100],
        getAiAvailable: async () => false, getCurrentUser: async () => ({ capabilities: [] }),
        getDisplaySettings: async () => ({ visibleDayRiskLevels: ['高', '中', '低'] }),
        guardLoad: (_c, fn) => fn(), showHeatDrillNote() { }, hasCapability: () => false
    }, { document, ...bar }, 'applyQuery, collectFilters, search');
    await settle();

    const active = id => get(id).children.filter(b => b.classList.contains('active')).map(b => Object.values(b.dataset)[0]);
    return {
        page, queries, location: bar.location, expandedWith,
        hostChips: () => get('filter-host-chips').children.map(chip => chip.children[0].textContent),
        form: () => ({
            hosts: page.collectFilters().hostIds,
            groups: active('filter-group-chips'), risks: active('filter-risk-chips'), categories: active('filter-category-chips'),
            statuses: active('filter-status-chips'), view: active('view-toggle')[0],
            from: get('filter-from').value, to: get('filter-to').value,
            eventId: get('filter-event-id').value, source: get('filter-source').value
        })
    };
}

const paramsOf = text => new URL(text, 'http://x').searchParams;

async function openAudit(search, { failUsers = false } = {}) {
    const dom = installDom();
    const { get } = makeDocument(dom);
    const bar = makeAddressBar('/audit', search);
    const actionNames = { login: '登入', logout: '登出', login_failed: '登入失敗', host_update: '更新主機' };

    // 動作下拉：options／selectedOptions 依掛上去的 option 推得
    const actionsSelect = get('audit-actions');
    const options = () => actionsSelect.children.flatMap(g => g.children);
    Object.defineProperty(actionsSelect, 'options', { get: options });
    Object.defineProperty(actionsSelect, 'selectedOptions', { get: () => options().filter(o => o.selected) });

    const document = {
        createElement: tag => Object.assign(dom.newElement(tag), { value: '' }),
        getElementById(id) {
            // 帳號選單由頁面建立並掛進欄位，要從樹上找
            return id === 'audit-account' ? get('audit-account-field').find(n => n.id === id) : get(id);
        },
        querySelectorAll: () => []   // 只供閃動，另由 motion.behavior.mjs 驗
    };
    globalThis.document = document;

    const queries = [];
    const users = [
        { userId: 7, account: 'amy', displayName: '王小美', active: true },
        { userId: 9, account: 'bob', displayName: '李大明', active: false }];
    const api = {
        async get(url) {
            if (url === '/api/audit/actions') return actionNames;
            if (url === '/api/admin/users') { if (failUsers) throw new Error('讀不到'); return users; }
            queries.push(url);
            return { items: [], total: 0 };
        }
    };
    const told = [];   // 每次通知對話時，網址上的條件
    const format = await load('core', 'format.js');
    const { compareText } = await load('core', 'collation.js');
    const page = runPage('audit.js', {
        ...format, api, compareText,
        createSeqGuard: (await load('core', 'async-guards.js')).createSeqGuard,
        searchableUserSelect: new Function('document', 'formatUserName', 'compareText',
            `${extract(read('core', 'ui.js'), 'export function searchableUserSelect(')}\nreturn searchableUserSelect;`)(document, format.formatUserName, compareText),
        showRangeProblem: () => null, loadPageSize: () => 20, guardLoad: (_c, fn) => fn(),
        registerAiPage: ({ getQuery }) => ({ refresh() { told.push(getQuery()); } })
    }, { document, ...bar }, 'applyQuery, search');
    await settle();

    return {
        page, queries, location: bar.location, get, told,
        account: () => document.getElementById('audit-account'),
        form: () => ({
            from: get('audit-from').value, to: get('audit-to').value, result: get('audit-result').value,
            userId: document.getElementById('audit-account').value, hideLogins: get('audit-hide-logins').checked,
            actions: options().filter(o => o.selected).map(o => o.value)
        })
    };
}

/** 送給 API 的條件與網址列上的條件要相同（分頁、排序、視角只影響呈現，不比） */
function assertUrlMatchesQuery(page) {
    const conditions = params => [...params].filter(([k]) => !['page', 'pageSize', 'dir', 'sort', 'view'].includes(k)).sort();
    assert.deepEqual(conditions(paramsOf(page.location.search)), conditions(paramsOf(page.queries.at(-1))));
}

const cases = {
    // 「找資料」產生的查詢字串（與 FindQuestionBrieferTests 共用同一份）套到該頁後，網址逐字相同、只多了該頁自己的分頁筆數
    async findQueriesBecomeThePageUrl() {
        const file = path.join(jsRoot, '..', '..', '..', 'LogForesight.Tests', 'Fixtures', 'find-queries.json');
        for (const { page, query } of JSON.parse(fs.readFileSync(file, 'utf8'))) {
            const p = page === 'audit' ? await openAudit('') : await openRecords('', { hosts: { 4: 'DB07' } });
            await p.page.applyQuery(query);
            assert.equal(p.location.search, page === 'audit' ? `?${query}` : `?${query}&pageSize=20`);
            assertUrlMatchesQuery(p);
        }
    },

    // 連續套用兩句：第一句的群組、主機、類型、狀態都不殘留，表單、網址、送出的查詢三者一致
    async recordsSecondApplyLeavesNothingBehind() {
        const p = await openRecords('', { hosts: { 5: 'WEB01', 6: 'DB02' } });
        await p.page.applyQuery('groupIds=1&hostIds=5&riskLevels=高&categories=Storage&statuses=open&eventId=153&source=disk&from=2026-12-01&to=2026-12-07&view=issue');
        assert.deepEqual(p.form(), {
            hosts: ['5'], groups: ['1'], risks: ['高'], categories: ['Storage'], statuses: ['open'], view: 'issue',
            from: '2026-12-01', to: '2026-12-07', eventId: '153', source: 'disk'
        });
        assertUrlMatchesQuery(p);

        await p.page.applyQuery('groupIds=2&hostIds=6&riskLevels=高,中&from=2026-12-10&to=2026-12-11&view=issue');
        assert.deepEqual(p.form(), {
            hosts: ['6'], groups: ['2'], risks: ['高', '中'], categories: [], statuses: [], view: 'issue',
            from: '2026-12-10', to: '2026-12-11', eventId: '', source: ''
        });
        assertUrlMatchesQuery(p);
        assert.equal(paramsOf(p.location.search).get('groupIds'), '2');
    },

    // 還原：以套用前的網址再套一次，網址逐字相同
    async recordsRestoreGivesIdenticalUrl() {
        const p = await openRecords('?groupIds=1&riskLevels=高&from=2026-12-01&to=2026-12-07&view=issue');
        const before = p.location.search;
        await p.page.applyQuery('groupIds=2&riskLevels=低&overdue=true&from=2026-12-10&to=2026-12-11');
        assert.notEqual(p.location.search, before);
        await p.page.applyQuery(before.slice(1));
        assert.equal(p.location.search, before);
        assert.deepEqual(p.form().groups, ['1']);
    },

    // 逾期只在明細有效：不帶 view 的查詢字串落在明細，條件真的送出去
    async recordsOverdueIsSentInDetailView() {
        const p = await openRecords('');
        assert.equal(p.form().view, 'issue');
        await p.page.applyQuery('riskLevels=高,中&overdue=true&from=2026-12-01&to=2026-12-07');
        assert.equal(p.form().view, 'detail');
        assert.ok(p.queries.at(-1).startsWith('/api/records?'), p.queries.at(-1));
        assert.equal(paramsOf(p.queries.at(-1)).get('overdue'), 'true');
    },

    // 前一次的主機名稱晚到：不得混進後一次的條件，也不多送一次查詢
    async recordsLateHostNamesDoNotLeakIntoNextApply() {
        let release;
        const held = new Promise(r => { release = r; });
        const p = await openRecords('', { hosts: { 5: 'WEB01', 6: 'DB02' }, holdHosts: ids => ids.includes('5') ? held : null });
        const before = p.queries.length;
        const first = p.page.applyQuery('hostIds=5&riskLevels=高&from=2026-12-01&to=2026-12-07');
        await p.page.applyQuery('hostIds=6&riskLevels=高&from=2026-12-01&to=2026-12-07');
        release();
        await first;
        assert.deepEqual(p.form().hosts, ['6']);
        assert.equal(p.queries.length, before + 1);
        assert.equal(paramsOf(p.queries.at(-1)).get('hostIds'), '6');
    },

    // 主機名稱還沒回來就按查詢：送出去的已經是新的主機，不是前一組、也不是全部
    async recordsHostConditionCountsBeforeNamesArrive() {
        let release;
        const held = new Promise(r => { release = r; });
        const p = await openRecords('?hostIds=6&view=issue', { hosts: { 5: 'WEB01', 6: 'DB02' }, holdHosts: ids => ids.includes('5') ? held : null });
        const applying = p.page.applyQuery('hostIds=5&riskLevels=高&from=2026-12-01&to=2026-12-07');
        await p.page.search();
        assert.equal(paramsOf(p.queries.at(-1)).get('hostIds'), '5');
        release();
        await applying;
        assert.deepEqual(p.hostChips(), ['WEB01']);
        assert.equal(paramsOf(p.location.search).get('hostIds'), '5');
    },

    // 名稱查不到（已停用、看不到）的主機仍是條件：丟掉就變成查全部主機
    async recordsKeepsHostsWithoutNames() {
        const p = await openRecords('?hostIds=5,9&view=issue', { hosts: { 5: 'WEB01' } });
        assert.deepEqual(p.hostChips(), ['WEB01', '主機 #9']);
        assert.equal(paramsOf(p.queries.at(-1)).get('hostIds'), '5,9');
    },

    // 條件落在「更多條件」裡時要展開，否則畫面上看不出多了什麼
    async recordsOpensMoreFiltersWhenApplied() {
        const p = await openRecords('');
        await p.page.applyQuery('riskLevels=高&from=2026-12-01&to=2026-12-07');
        assert.equal(p.expandedWith.at(-1), false);
        await p.page.applyQuery('source=disk&from=2026-12-01&to=2026-12-07');
        assert.equal(p.expandedWith.at(-1), true);
    },

    // 之前搜尋動作時藏起來的選項，套用後要看得到選了哪些
    async auditApplyShowsHiddenActions() {
        const p = await openAudit('');
        const options = () => p.get('audit-actions').children.flatMap(g => g.children);
        p.get('audit-actions-search').value = '主機';
        for (const o of options()) o.hidden = o.value !== 'host_update';
        await p.page.applyQuery('actions=login_failed&from=2026-12-01&to=2026-12-07');
        assert.equal(p.get('audit-actions-search').value, '');
        assert.deepEqual(options().filter(o => o.hidden).map(o => o.value), []);
    },

    async auditSecondApplyLeavesNothingBehind() {
        const p = await openAudit('');
        await p.page.applyQuery('from=2026-12-01&to=2026-12-07&userId=7&actions=login_failed&result=Failed');
        assert.deepEqual(p.form(), { from: '2026-12-01', to: '2026-12-07', result: 'Failed', userId: '7', hideLogins: false, actions: ['login_failed'] });
        assertUrlMatchesQuery(p);

        await p.page.applyQuery('from=2026-12-10&to=2026-12-11&excludeActions=login%2Clogout');
        assert.deepEqual(p.form(), { from: '2026-12-10', to: '2026-12-11', result: '', userId: '', hideLogins: true, actions: [] });
        assertUrlMatchesQuery(p);
    },

    // 自己改條件再查詢：詢問 AI 的面板要知道畫面上的條件已經不同
    async auditTellsAssistantTheNewConditions() {
        const p = await openAudit('');
        p.get('audit-result').value = 'Denied';
        await p.page.search();
        assert.equal(p.told.at(-1), p.location.search);
        assert(p.location.search.includes('result=Denied'));
    },

    // 重新整理＝用網址列當下的內容再開一次頁
    async auditReloadKeepsConditions() {
        const p = await openAudit('');
        p.account().value = '7';
        p.get('audit-result').value = 'Denied';
        p.get('audit-from').value = '2026-12-01';
        p.get('audit-hide-logins').checked = false;
        await p.page.search();
        const reopened = await openAudit(p.location.search);
        assert.deepEqual(reopened.form(), p.form());
        assert.equal(paramsOf(reopened.queries.at(-1)).get('userId'), '7');
    },

    // 按過「不限日期」、其他條件也都清掉時，重新整理不得變回預設的近 7 天
    async auditReloadKeepsUnlimitedDates() {
        const p = await openAudit('');
        assert.equal(p.form().hideLogins, true);
        for (const id of ['audit-from', 'audit-to']) p.get(id).value = '';
        p.get('audit-hide-logins').checked = false;
        await p.page.search();
        const reopened = await openAudit(p.location.search);
        assert.equal(reopened.form().from, '');
        assert.equal(reopened.form().hideLogins, false);
    },

    // 帳號：可清除；停用的帳號也列得出來
    async auditAccountCanBeClearedAndListsInactive() {
        const p = await openAudit('?from=2026-12-01&to=2026-12-07&userId=9');
        assert.equal(paramsOf(p.queries.at(-1)).get('userId'), '9');
        assert.deepEqual(p.account().children.map(o => o.textContent).sort(), ['全部', '李大明(bob)・已停用', '王小美(amy)'].sort());
        p.account().value = '';
        await p.page.search();
        assert.equal(paramsOf(p.queries.at(-1)).has('userId'), false);
        assert.equal(paramsOf(p.location.search).has('userId'), false);
    },

    // 帳號清單讀不到時，網址帶的帳號條件仍然有效、看得到
    async auditKeepsAccountWhenListUnavailable() {
        const p = await openAudit('?from=2026-12-01&to=2026-12-07&userId=9', { failUsers: true });
        assert.equal(paramsOf(p.queries.at(-1)).get('userId'), '9');
        assert.ok(p.account().children.some(o => o.textContent === '帳號 #9'));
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
