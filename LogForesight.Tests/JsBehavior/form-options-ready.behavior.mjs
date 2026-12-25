/**
 * 主機、使用者、群組、問題負責四頁：表單選項沒載好時「新增」不能按，
 * 載好但清單本來就是空的照常開表單。整支頁面模組執行（load-page.mjs），
 * 按鈕一開始的狀態照 View 的標記（問題負責頁的按鈕由程式建立，不在 View）。
 */
import assert from 'node:assert/strict';
import fs from 'node:fs';
import { loadPage, settle, textOf } from './load-page.mjs';

const EMPTY = url => {
    if (url === '/api/admin/netiq/overview') return { sentinelNames: [], ipConflicts: [], pendingAssignmentCount: 0, ipConflictCount: 0, ungroupedCount: 0 };
    if (url === '/api/admin/access') return { hostGroups: [], userGroups: [] };
    if (url.startsWith('/api/admin/hosts?')) return { items: [], total: 0, page: 1, pageSize: 25 };
    return [];
};

const PAGES = {
    hosts: { file: 'hosts.js', view: 'Hosts', buttons: ['btn-new-host', 'btn-bulk-hosts'], list: 'host-list', form: 'host-groups', emptyText: '尚無主機群組' },
    users: { file: 'users.js', view: 'Users', buttons: ['btn-new-user'], list: 'user-list', form: 'user-groups', emptyText: '尚無群組' },
    groups: { file: 'groups.js', view: 'Groups', buttons: ['new-user-group', 'new-host-group'], list: 'user-group-list', form: 'group-host-access-checks', emptyText: '尚無主機群組' },
    issueOwners: { file: 'issue-owners.js', buttons: ['issue-owner-new'], list: 'issue-owner-list', form: 'issue-owner-users', emptyText: '尚無使用者' }
};

/** View 裡帶 disabled 的按鈕（id 或 data 屬性含這個名稱） */
function disabledInView({ view, buttons }) {
    if (!view) return [];
    const markup = fs.readFileSync(new URL(`../../LogForesight.Web/Views/Pages/${view}.cshtml`, import.meta.url), 'utf8');
    return buttons.filter(id => new RegExp(`<button[^>]*\\b${id}\\b[^>]*\\bdisabled\\b[^>]*>`).test(markup));
}

async function run(spec) {
    let fail = true;
    let release;
    const gate = new Promise(resolve => { release = resolve; });
    let first = true;
    const env = loadPage(spec.file, {
        disabled: disabledInView(spec),
        get: async url => {
            if (first) await gate;
            if (fail) throw new Error('讀不到');
            return EMPTY(url);
        }
    });
    const disabled = () => spec.buttons.map(id => env.el(id).disabled);
    const every = value => spec.buttons.map(() => value);

    await settle();
    assert.deepEqual(disabled(), every(true), '載入中不能按');

    first = false;
    release();
    await settle();
    assert.deepEqual(disabled(), every(true), '載入失敗維持停用');
    const retry = env.buttonIn(spec.list, '重試');
    assert.ok(retry, '失敗要能重試');

    fail = false;
    retry.click();
    await settle();
    assert.deepEqual(disabled(), every(false), '重試成功後可按');

    env.click(spec.buttons[0]);
    assert.equal(env.shown.length, 1, '清單是空的照常開表單');
    assert.ok(textOf(env.el(spec.form)).includes(spec.emptyText), `表單顯示「${spec.emptyText}」，實際：${textOf(env.el(spec.form))}`);
}

const cases = Object.fromEntries(Object.entries(PAGES).map(([key, spec]) => [`${key}CreateWaitsForOptions`, () => run(spec)]));

/** 使用者頁的搜尋是就地篩選：載入失敗後打字，不能把「重試」換成「尚無使用者」 */
cases.usersSearchKeepsRetryUntilLoaded = async () => {
    let fail = true;
    const env = loadPage('users.js', {
        disabled: disabledInView(PAGES.users),
        get: async url => {
            if (fail) throw new Error('讀不到');
            return url === '/api/admin/users' ? [{ userId: 1, account: 'amy', displayName: 'Amy', active: true, groupIds: [] }] : [];
        }
    });
    const search = text => { env.el('user-search').value = text; env.el('user-search').dispatch('input'); };
    await settle();
    search('amy');
    assert.equal(env.rows.length, 0, '還沒載好不畫清單');
    const retry = env.buttonIn('user-list', '重試');
    assert.ok(retry, '「重試」要留著');

    fail = false;
    retry.click();
    await settle();
    assert.deepEqual(env.rows.at(-1).rows.map(u => u.account), ['amy'], '載好後照目前的關鍵字畫');
    search('bob');
    assert.deepEqual(env.rows.at(-1).rows, [], '載好之後打字照常篩選');
};

/** 規則頁同樣是就地篩選：搜尋、篩選與切換平台都不能把「重試」換成「沒有符合條件的規則」 */
cases.rulesSearchKeepsRetryUntilLoaded = async () => {
    let fail = true;
    let platform;
    const env = loadPage('rules.js', {
        get: async url => {
            if (fail) throw new Error('讀不到');
            return url === '/api/rules' ? [{ id: 'r1', description: '磁碟', platform: 'linux', programPattern: '', eventNamePattern: '', messagePatterns: [] }] : [];
        },
        stubs: {
            bindTabs: (tabs, options) => { if (tabs.id === 'rule-tabs') platform = name => options.onChange('rules', { dataset: { platform: name } }); },
            CATEGORY_NAMES: {}, SEVERITY_ORDER: []
        }
    });
    await settle();
    platform('linux');
    env.el('rule-search').value = '磁碟';
    env.el('rule-search').dispatch('input');
    assert.equal(env.rows.length, 0, '還沒載好不畫清單');
    const retry = env.buttonIn('rule-list', '重試');
    assert.ok(retry, '「重試」要留著');

    fail = false;
    retry.click();
    await settle();
    assert.deepEqual(env.rows.find(t => t.empty.title === '沒有符合條件的規則').rows.map(r => r.id), ['r1'], '載好後照目前的平台與關鍵字畫');
};

/** NetIQ 的連線參數：空白表單存下去會清掉信任的憑證指紋 */
cases.netiqOptionsSaveWaitsForOptions = async () => {
    let fail = true;
    const env = loadPage('netiq.js', {
        disabled: disabledInView({ view: 'Netiq', buttons: ['netiq-options-save'] }),
        get: async url => {
            if (url !== '/api/admin/netiq/options') return [];
            if (fail) throw new Error('讀不到');
            return { trustedCertificateSha256: 'AA,BB', maxBackfillDays: 30 };
        },
        stubs: { disclosure: () => document.createElement('button') }
    });
    const save = env.el('netiq-options-save');
    await settle();
    assert.equal(save.disabled, true, '讀不到時不能儲存');
    const retry = env.buttonIn('netiq-options-state', '重試');
    assert.ok(retry, '失敗要能重試');

    fail = false;
    retry.click();
    await settle();
    assert.equal(save.disabled, false);
    assert.equal(env.el('opt-trusted-cert').value, 'AA\nBB');
    assert.equal(env.el('netiq-options-state').children.length, 0, '失敗說明要收掉');
};

const name = process.argv[2];
if (!name) { console.log(Object.keys(cases).join('\n')); process.exit(0); }
if (!cases[name]) { console.error(`未知案例：${name}`); process.exit(2); }
await cases[name]();
console.log(`PASS ${name}`);
process.exit(0);
