/**
 * NetIQ 匯入精靈的群組步驟：沒有主機群組時預設建立新群組並帶入網段；已有群組時必須選一個；
 * 匯入成功後以增減式授權端點授權勾選的使用者群組，失敗時說明授權未完成並附連結。
 * 帶入欄位用真的 prefill，API、DOM 與其他共用函式用替身。
 */
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { motion } from './load-elements.mjs';

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const jsRoot = path.resolve(scriptDir, '..', '..', 'LogForesight.Web', 'wwwroot', 'js');
const src = fs.readFileSync(path.join(jsRoot, 'pages', 'netiq-import-wizard.js'), 'utf8').replaceAll('\r\n', '\n');
const assist = fs.readFileSync(path.join(jsRoot, 'core', 'form-assist.js'), 'utf8').replaceAll('\r\n', '\n');

const extract = (source, decl) => {
    const start = source.indexOf(decl);
    assert(start >= 0, `找不到 ${decl}`);
    const open = source.indexOf(') {', start) + 2;
    let depth = 0;
    for (let i = open; i < source.length; i++) {
        if (source[i] === '{') depth++;
        else if (source[i] === '}' && --depth === 0) return source.slice(start, i + 1).replace(/^export /, '');
    }
    throw new Error(`未閉合 ${decl}`);
};

class El {
    constructor(tag) { this.tag = tag; this.children = []; this.dataset = {}; this.className = ''; this._text = ''; this._value = ''; this.listeners = {}; }
    get classList() {
        const names = () => this.className.split(' ').filter(Boolean);
        return {
            contains: c => names().includes(c),
            toggle: (c, on) => { this.className = [...names().filter(n => n !== c), ...(on ? [c] : [])].join(' '); }
        };
    }
    get textContent() { return this._text + this.children.map(c => (typeof c === 'string' ? c : c.textContent)).join(''); }
    set textContent(v) { this._text = v; this.children = []; }
    get childElementCount() { return this.children.length; }
    get value() { return this._value; }
    set value(v) { this._value = String(v); }
    append(...n) { this.children.push(...n); }
    appendChild(n) {
        this.children.push(n);
        // 同瀏覽器：沒有指定選取時，下拉選單預設選第一個選項
        if (n.isOption && (n.selected || this.children.length === 1)) this._value = n.value;
        return n;
    }
    replaceChildren(...n) { this._text = ''; this.children = n; }
    after() { }
    setAttribute() { }
    addEventListener(t, h) { (this.listeners[t] ??= []).push(h); }
    fire(t) { for (const h of this.listeners[t] ?? []) h(); }
    focus() { this.focused = true; }
    scrollIntoView() { }
    all() { return [this, ...this.children.filter(c => c instanceof El).flatMap(c => c.all())]; }
    querySelector(sel) { return this.all().find(e => e.classList.contains(sel.slice(1))); }
    querySelectorAll() { return this.all().filter(e => e.tag === 'select' || e.tag === 'input'); }
}

const SUBNET = { cidr: '10.1.2.0/24', hosts: [{ ipAddress: '10.1.2.11' }] };

function load({ hostGroups = [], userGroups = [], assignedGroupIds = [31], put = async () => { } } = {}) {
    const byId = new Map();
    const el = id => byId.get(id) ?? byId.set(id, new El('div')).get(id);
    const spy = { errors: [], posts: [], puts: [], toasts: [] };
    const stubs = {
        document: {
            createElement: tag => new El(tag),
            getElementById: el,
            querySelectorAll: sel => {
                if (sel === '#wizard-group-assign > .row[data-cidr]') return el('wizard-group-assign').children.filter(r => r.dataset.cidr);
                if (sel === '#wizard-access-checks input:checked') return el('wizard-access-checks').children.filter(c => c.checked);
                throw new Error(`未預期的選擇器 ${sel}`);
            }
        },
        Option: function (text, value, _def, selected) { return Object.assign(new El('option'), { isOption: true, _text: text, _value: value, selected: Boolean(selected) }); },
        api: {
            get: async url => { assert.equal(url, '/api/admin/access'); return { hostGroups, userGroups }; },
            post: async (url, body) => { spy.posts.push(body); return { importedCount: 1, groupCount: 1, ungroupedCount: 0, added: 1, updated: 0, revived: 0, assignedGroupIds }; },
            put: async (url, body) => { spy.puts.push({ url, body }); return put(url); }
        },
        checkboxList: (container, items) => container.replaceChildren(...items.map(i => Object.assign(new El('input'), { _value: String(i.id), checked: i.checked, label: i.label }))),
        setFieldError: (field, message) => { spy.errors.push(message); return { classList: { add() { } } }; },
        clearFieldError: () => { },
        statusNote: (tone, text) => Object.assign(new El('div'), { tone, _text: text }),
        appUrl: p => `/sub${p}`,
        toast: (text, tone) => spy.toasts.push({ text, tone }),
        withBusy: () => () => { },
        reveal: motion.reveal,
        selectedWizardIps: () => ['10.1.2.11'],
        wizardScan: { token: 't', subnets: [SUBNET] },
        wizardPrimaryButton: {}, wizardDonePane: el('done'),
        renderWizardPane: () => { }, onSentinelsChanged: null, loadImportLogs: async () => { }
    };
    const names = Object.keys(stubs);
    const body = [
        "const PREFILL_NOTE = '';", extract(assist, 'export function clearPrefill'), extract(assist, 'export function prefill'),
        'let accessGroupNames = new Map(); let wizardPane;',
        ...['function wizardNote', 'function renderImportDone', 'async function wizardSubmitImport', 'function selectedAccessGroups',
            'async function grantImportedGroups', 'async function renderGroupAssignment', 'function renderAccessChecks',
            'function clearAssignmentError', 'function markAssignmentError', 'function collectGroupAssignments'].map(d => extract(src, d)),
        'return { render: renderGroupAssignment, collect: collectGroupAssignments, submit: wizardSubmitImport };'
    ].join('\n');
    const fns = new Function(...names, body)(...names.map(n => stubs[n]));
    return {
        ...fns, spy, done: el('done'),
        row: () => el('wizard-group-assign').children[0],
        select: () => el('wizard-group-assign').children[0].querySelector('.lf-wizard-group-mode'),
        nameInput: () => el('wizard-group-assign').children[0].querySelector('.lf-wizard-group-new'),
        access: () => el('wizard-access-checks').children
    };
}

const EXISTING = [{ groupId: 5, groupName: '機房', active: true }, { groupId: 6, groupName: '已撤除機房', active: false }];
const USERS = [
    { userGroupId: 8, userGroupName: '維運', active: true },
    { userGroupId: 9, userGroupName: '網管', active: true },
    { userGroupId: 10, userGroupName: '已停用', active: false }
];

const cases = {
    async noHostGroupsDefaultsToNewGroupNamedAfterSubnet() {
        const page = load();
        await page.render();
        assert.equal(page.select().value, 'new');
        assert.deepEqual(page.collect(), [{ cidr: SUBNET.cidr, mode: 'new', newGroupName: SUBNET.cidr }]);
    },
    async existingHostGroupsRequireAChoice() {
        const page = load({ hostGroups: EXISTING });
        await page.render();
        assert.equal(page.select().value, '', '已有群組時不預選');
        const offered = page.select().children.map(o => o._value);
        assert.ok(offered.includes('existing:5') && !offered.includes('existing:6'), `停用的群組不列出：${offered}`);
        await page.submit();
        assert.equal(page.spy.posts.length, 0, '沒選就不能完成');
        assert.match(page.spy.errors[0], /請選擇群組/);
        assert.equal(page.select().focused, true);
        page.select().value = 'existing:5';
        assert.deepEqual(page.collect(), [{ cidr: SUBNET.cidr, mode: 'existing', hostGroupId: 5 }]);
        page.select().value = 'skip';
        assert.deepEqual(page.collect(), [{ cidr: SUBNET.cidr, mode: 'skip' }], '未分組仍可選');
    },
    async importThenGrantsOnlyCheckedUserGroups() {
        const page = load({ userGroups: USERS });
        await page.render();
        assert.deepEqual(page.access().map(c => c.label), ['維運', '網管'], '停用的群組不列');
        assert.equal(page.access().some(c => c.checked), false, '不預先勾選');
        page.access()[0].checked = true;
        await page.submit();
        assert.deepEqual(page.spy.puts, [{ url: '/api/admin/access/8', body: { grant: [31] } }], '只送新增，不動既有授權');
        assert.match(page.done.textContent, /已授權使用者群組「維運」/);
    },
    async nothingCheckedGrantsNothing() {
        const page = load({ userGroups: USERS });
        await page.render();
        await page.submit();
        assert.equal(page.spy.posts.length, 1);
        assert.equal(page.spy.puts.length, 0);
        assert.match(page.done.textContent, /下一步：設定群組授權/);
    },
    async checkedGroupsWithoutHostGroupAreExplained() {
        const page = load({ userGroups: USERS, assignedGroupIds: [] });
        await page.render();
        page.access()[0].checked = true;
        await page.submit();
        assert.equal(page.spy.puts.length, 0);
        assert.match(page.done.textContent, /沒有授權使用者群組「維運」：這批主機都沒有分組/);
    },
    async grantFailureSaysImportedButNotGranted() {
        const page = load({ userGroups: USERS, put: async url => { if (url.endsWith('/8')) throw new Error('x'); } });
        await page.render();
        for (const box of page.access()) box.checked = true;
        await page.submit();
        assert.equal(page.spy.puts.length, 2, '一個群組失敗不擋其他群組');
        const text = page.done.textContent;
        assert.match(text, /已匯入，但授權未完成：使用者群組「維運」還看不到這些主機。原因：x/, '失敗原因寫在完成畫面（請求不出 toast）');
        assert.match(text, /已授權使用者群組「網管」/);
        assert.equal(page.done.all().find(e => e.tag === 'a').href, '/sub/admin/groups#access');
        assert.deepEqual(page.spy.toasts, [{ text: '已匯入，但授權未完成', tone: 'warning' }]);
    }
};

const name = process.argv[2];
if (!name) { Object.keys(cases).forEach(key => console.log(key)); process.exit(0); }
if (!cases[name]) { console.error(`未知案例：${name}`); process.exit(2); }
await cases[name]();
console.log(`PASS ${name}`);
