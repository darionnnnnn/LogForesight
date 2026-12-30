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

/** 存檔後重新載入失敗也一樣：搜尋與篩選不能把「重試」換成存檔前的清單 */
cases.usersReloadFailureKeepsRetry = async () => {
    let fail = false;
    const chips = {};
    const env = loadPage('users.js', {
        get: async url => {
            if (fail) throw new Error('讀不到');
            return url === '/api/admin/users' ? [{ userId: 1, account: 'amy', displayName: 'Amy', active: true, groupIds: [] }] : [];
        },
        stubs: { renderChips: (container, { onToggle }) => { chips[container.id] = onToggle; } }
    });
    await settle();
    const drawn = env.rows.length;
    assert.ok(drawn > 0, '前提：清單載好過');
    env.click('btn-new-user');
    env.el('user-account').value = 'bob';
    fail = true;
    env.el('user-form').listeners.submit[0]({ preventDefault() { } });
    await settle();
    assert.deepEqual(env.hidden, ['user-modal'], '前提：存檔成功');

    env.el('user-search').dispatch('input');
    chips['user-status-chips']('active');
    assert.equal(env.rows.length, drawn, '不畫存檔前的清單');
    assert.ok(env.buttonIn('user-list', '重試'), '「重試」要留著');
};

/** 規則頁：規則與告警抑制各在一個頁籤，讀不到時兩邊都要有「重試」，搜尋、篩選與切換平台不能換掉它 */
cases.rulesSearchKeepsRetryUntilLoaded = async () => {
    let fail = true;
    let platform;
    const chips = {};
    const loading = [];
    const env = loadPage('rules.js', {
        get: async url => {
            if (fail) throw new Error('讀不到');
            return url === '/api/rules' ? [{ id: 'r1', description: '磁碟', platform: 'linux', programPattern: '', eventNamePattern: '', messagePatterns: [] }] : [];
        },
        stubs: {
            bindTabs: (tabs, options) => { if (tabs.id === 'rule-tabs') platform = name => options.onChange('rules', { dataset: { platform: name } }); },
            renderChips: (container, { onToggle }) => { chips[container.id] = onToggle; },
            renderLoading: (container, rows, options) => loading.push(options?.refresh ? `${container.id}:refresh` : container.id),
            CATEGORY_NAMES: {}, SEVERITY_ORDER: []
        }
    });
    env.el('suppression-list').closest = () => 'suppressions';   // 替身沒有版面：標明它在另一個頁籤
    const touchEverything = () => {
        platform('windows');
        platform('linux');
        env.el('rule-search').value = '磁碟';
        env.el('rule-search').dispatch('input');
        chips['suppression-platform-chips']('');
        chips['suppression-target-type-chips']('');
    };
    const retries = () => ['rule-list', 'suppression-list'].map(id => env.buttonIn(id, '重試'));

    assert.deepEqual(loading.sort(), ['rule-list:refresh', 'suppression-list:refresh'], '第一次載入兩邊都看得到載入中');
    await settle();
    touchEverything();
    assert.equal(env.rows.length, 0, '還沒載好不畫清單');
    assert.ok(retries().every(Boolean), '兩個頁籤的「重試」都要留著');

    fail = false;
    retries()[1].click();
    await settle();
    assert.deepEqual(env.rows.find(t => t.empty.title === '沒有符合條件的規則').rows.map(r => r.id), ['r1'], '載好後照目前的平台與關鍵字畫');
    assert.ok(env.rows.some(t => t.empty.title === '目前沒有抑制設定'), '載好之後才說沒有抑制設定');

    const drawn = env.rows.length;
    const outside = ['rule-count', 'rule-pager', 'suppression-pager'];
    outside.forEach(id => { env.el(id).textContent = '上一次的筆數或頁碼'; });
    fail = true;
    loading.length = 0;
    env.click('restore-confirm');   // 任何一種存檔都會重新載入
    await settle();
    touchEverything();
    assert.deepEqual(loading.sort(), ['rule-list:refresh', 'suppression-list:refresh'], '重新載入時兩份清單都留到新的畫好才換');
    assert.equal(env.rows.length, drawn, '存檔後讀不到，不畫存檔前的清單');
    assert.ok(retries().every(Boolean), '存檔後讀不到也要能重試');
    assert.deepEqual(outside.filter(id => env.el(id).textContent !== ''), [], '存檔後讀不到，清單外的筆數與頁碼一起清掉');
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
