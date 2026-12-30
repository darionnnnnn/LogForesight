/**
 * 主機表單與批次視窗（pages/hosts.js）：新增帶 isNew、群組與負責人同一個請求且沒改送 null、版本衝突保留輸入、
 * 已停用的原負責人保留在清單上。整支頁面模組執行（load-page.mjs）。
 */
import assert from 'node:assert/strict';
import { loadPage, settle, fire, textOf } from './load-page.mjs';

const GROUPS = [{ groupId: 3, groupName: '機房' }, { groupId: 4, groupName: '辦公室' }];
const USERS = [
    { userId: 1, account: 'amy', displayName: 'Amy', active: true },
    { userId: 2, account: 'bob', displayName: 'Bob', active: false },
    { userId: 9, account: 'zed', displayName: 'Zed', active: false }
];
const HOST = {
    hostId: 7, hostName: 'SRV01', ipAddress: '10.0.0.7', netiqServer: '', roleDesc: '舊描述', os: 'windows', tier: 'standard', active: true,
    groupIds: [3], ownerUserIds: [1, 2], groupNames: ['機房'], ownerNames: ['Amy', 'Bob'], source: 'netiq'
};
const apiError = (status, code = 'conflict', message = 'x') => Object.assign(new Error(message), { name: 'ApiError', status, code });
const coded = (code, message) => Object.assign(new Error(message), { name: 'ApiError', status: 400, code });

async function page({ fail = {}, hosts = [HOST], bulk = null, hold = {}, one = null, ids = null, stubs = {} } = {}) {
    const scrolledTo = [];
    let gate = null;   // 懸著清單的讀取，由案例決定何時回來
    const env = loadPage('hosts.js', {
        get: async url => {
            await gate;
            if (url === '/api/admin/host-groups') return GROUPS;
            if (url === '/api/admin/users') return USERS;
            if (url === '/api/admin/netiq/overview') return { sentinelNames: [], ipConflicts: [], pendingAssignmentCount: 0, ipConflictCount: 0, ungroupedCount: 0 };
            if (url === '/api/admin/hosts/7') return one;
            if (url.startsWith('/api/admin/hosts/ids?')) return ids;
            return { items: hosts, total: hosts.length, page: 1, pageSize: 25 };
        },
        send: (method, url, body) => {
            if (url === '/api/admin/netiq/hosts/bulk') return bulk;
            const kind = url.endsWith('/batch') ? 'batch' : 'host';
            if (fail[kind]?.length) { const status = fail[kind].shift(); if (status) throw (typeof status === 'object' ? status : apiError(status)); }
            const reply = kind === 'host'
                ? { hostId: 7, hostName: body.hostName, groupIds: [], ownerUserIds: [] }
                : { updatedCount: body.hostIds.length, skipped: [], hosts: [] };
            const wait = hold[kind];   // 懸著這一支（一次），由案例決定何時回來
            delete hold[kind];
            return wait ? wait.then(() => reply) : reply;
        },
        stubs: { scrollToElement: target => scrolledTo.push(target), ...stubs }
    });
    env.scrolledTo = scrolledTo;
    await settle();
    env.holdLoads = promise => { gate = promise; };
    env.loads = () => env.gets.filter(url => url === '/api/admin/host-groups').length;
    env.submit = async () => { await fire(env.el('host-form'), 'submit'); await settle(); };
    env.edit = () => env.buttonIn('host-list', '編輯').click();
    env.check = (id, value) => { env.checkboxes(id).find(box => box.id && env.boxValue(box) === value).checked = true; };
    env.boxValue = box => Number(box.value);
    // 有改的清單才帶值
    env.lists = () => env.sends.filter(s => s.url === '/api/admin/hosts')
        .flatMap(s => [['groups', s.body.groupIds], ['owners', s.body.ownerUserIds]].filter(([, ids]) => ids != null));
    return env;
}

const fill = (env, name) => { env.el('host-name').value = name; };
const pick = (env, id, value) => { env.checkboxes(id).find(box => Number(box.value) === value).checked = true; };
const unpick = (env, id, value) => { env.checkboxes(id).find(box => Number(box.value) === value).checked = false; };

const bulkResult = over => ({ addedCount: 0, updatedCount: 0, skipped: [], reactivated: [], ...over });

/** 同瀏覽器的 select：設成沒有的選項值會變空字串 */
function asSelect(el) {
    let value = '';
    Object.defineProperty(el, 'value', { get: () => value, set: v => { value = el.children.some(o => o.value === v) ? v : ''; } });
}

const VERSIONED = { ...HOST, version: 'v1' };

/** 勾選狀態的替身：案例直接讀寫 selected */
function selectionStub() {
    const selected = new Map();
    const createPageSelection = () => ({
        selected, clear: () => selected.clear(), renderBar: () => { },
        selectAllHeaderCheckbox: () => document.createElement('input'), rowCheckboxCell: () => document.createElement('input')
    });
    return { selected, createPageSelection };
}

const cases = {
    async listsGoInTheSameRequestAsTheFields() {
        const env = await page({ hosts: [VERSIONED] });
        env.edit();
        pick(env, 'host-groups', 4);
        await env.submit();
        assert.deepEqual(env.sends.map(s => s.url), ['/api/admin/hosts']);
        const body = env.sends[0].body;
        assert.equal(body.version, 'v1');
        assert.deepEqual(body.groupIds, [3, 4]);
        assert.equal(body.ownerUserIds, null, '沒改就送 null');

        env.click('btn-new-host');
        fill(env, 'NEW1');
        pick(env, 'host-groups', 4);
        pick(env, 'host-owners', 1);
        env.sends.length = 0;
        await env.submit();
        assert.equal(env.sends.length, 1);
        assert.deepEqual([env.sends[0].body.groupIds, env.sends[0].body.ownerUserIds], [[4], [1]]);
    },
    async sentinelMissingFromOptionsIsKept() {
        const env = await page({ hosts: [{ ...HOST, netiqServer: 'SENTINEL-OLD' }] });
        asSelect(env.el('host-netiq'));
        env.edit();
        env.el('host-role-desc').value = '新描述';
        await env.submit();
        assert.equal(env.sends[0].body.netiqServer, 'SENTINEL-OLD');

        env.click('btn-new-host');
        assert.equal(env.el('host-netiq').children.length, 0, '保留的選項不留到下一次開窗');
    },
    // 掛的 Sentinel 已刪除、又撞到別人剛改過：重新載入後清單晚到，保留的選項不能被重建清掉（清掉再存就失去歸屬）
    async lateSentinelListKeepsTheHostsValueAfterReload() {
        const host = { ...HOST, netiqServer: 'SENTINEL-OLD', version: 'v1' };
        const env = await page({ hosts: [host], fail: { host: [409] }, one: { ...host, version: 'v2' } });
        const select = env.el('host-netiq');
        asSelect(select);
        const pending = document.createElement('option');   // View 裡固定的第一個選項（待歸屬）
        pending.value = '';
        select.appendChild(pending);
        env.edit();
        await env.submit();
        const reload = env.buttonIn('host-conflict', '重新載入');
        reload.offsetParent = env.el('host-conflict');
        const clicked = reload.listeners.click[0]({ currentTarget: reload });
        let release;
        env.holdLoads(new Promise(resolve => { release = resolve; }));
        await clicked;
        await settle();
        assert.equal(select.value, 'SENTINEL-OLD', '重新載入後視窗帶出目前的值');
        release();
        await settle();
        assert.equal(select.value, 'SENTINEL-OLD', '清單重讀完成後值還在');
        await env.submit();
        assert.equal(env.sends.at(-1).body.netiqServer, 'SENTINEL-OLD');
    },
    async groupAndOwnerMissingFromOptionsAreKept() {
        const env = await page({ hosts: [{ ...HOST, groupIds: [3, 77], groupNames: ['機房', '新群組'], ownerUserIds: [1, 88], ownerNames: ['Amy', '新人'] }] });
        env.edit();
        assert.deepEqual(env.labels('host-groups'), ['機房', '辦公室', '新群組']);
        env.el('host-role-desc').value = '新描述';
        await env.submit();
        assert.deepEqual(env.lists(), [], '只改描述：兩份清單都不送');

        env.edit();
        pick(env, 'host-groups', 4);
        unpick(env, 'host-owners', 1);
        await env.submit();
        assert.deepEqual(env.sends.at(-1).body.groupIds, [3, 4, 77]);
        assert.deepEqual(env.sends.at(-1).body.ownerUserIds, [88]);
    },
    async conflictKeepsInputAndReloadShowsLatest() {
        const latest = { ...HOST, roleDesc: '別人改的', version: 'v2' };
        const hosts = [VERSIONED];
        const env = await page({ hosts, fail: { host: [409] }, one: latest });
        env.edit();
        env.el('host-role-desc').value = '我填的';
        await env.submit();
        assert.deepEqual(env.hidden, [], '視窗留著');
        assert.deepEqual(env.toasts, [], '視窗裡已經說了，不另外跳通知');
        assert.equal(env.el('host-role-desc').value, '我填的');
        const note = textOf(env.el('host-conflict'));
        assert.ok(note.includes('這筆資料剛被其他人修改，請重新載入後再改。'), note);
        assert.ok(note.includes('重新載入會換成最新內容，剛才填的不會保留。'), note);
        const reload = env.buttonIn('host-conflict', '重新載入');
        reload.offsetParent = env.el('host-conflict');
        hosts[0] = latest;
        reload.listeners.click[0]({ currentTarget: reload });
        await settle();
        assert.equal(env.el('host-role-desc').value, '別人改的');
        assert.equal(textOf(env.el('host-conflict')), '');
        await env.submit();
        assert.equal(env.sends.at(-1).body.version, 'v2');
        assert.deepEqual(env.hidden, ['host-modal']);
    },
    // 重新載入後不存就關窗：清單也要是新版本，再按「編輯」不可以又拿到舊的
    async reloadAlsoRefreshesTheList() {
        const latest = { ...HOST, roleDesc: '別人改的', version: 'v2' };
        const hosts = [VERSIONED];
        const { selected, createPageSelection } = selectionStub();
        const env = await page({ hosts, fail: { host: [409] }, one: latest, stubs: { createPageSelection } });
        selected.set(7, VERSIONED);
        env.edit();
        await env.submit();
        const reload = env.buttonIn('host-conflict', '重新載入');
        reload.offsetParent = env.el('host-conflict');
        hosts[0] = latest;
        reload.listeners.click[0]({ currentTarget: reload });
        await settle();
        assert.equal(selected.get(7).version, 'v2', '勾選中的同一台也換新');
        env.edit();
        assert.equal(env.el('host-role-desc').value, '別人改的');
        await env.submit();
        assert.equal(env.sends.at(-1).body.version, 'v2');
    },
    // 監看範圍清除中也是 409：新增與編輯都照後端訊息說，不叫人重新載入
    async scopePurgeBusyShowsServerMessage() {
        const busy = () => apiError(409, 'scope_purge_busy', '監看範圍正在清除中');
        const env = await page({ hosts: [VERSIONED], fail: { host: [busy(), busy()] } });
        for (const open of [() => env.click('btn-new-host'), env.edit]) {
            open();
            fill(env, 'NEW1');
            env.toasts.length = 0;
            await env.submit();
            assert.equal(textOf(env.el('host-conflict')), '');
            assert.deepEqual(env.toasts, [{ message: '監看範圍正在清除中', type: 'danger' }]);
            assert.deepEqual(env.hidden, [], '視窗留著');
        }
    },
    // 全選的主機多半不在本頁：它們掛著的停用者也要能在「移除」清單上
    async selectAllThenRemoveListsInactiveOwnersFromOtherPages() {
        const { createPageSelection } = selectionStub();
        const env = await page({
            hosts: [{ ...HOST, ownerUserIds: [1] }],   // 本頁這台只掛啟用中的人，停用的 Bob 只在別頁那台
            ids: { hostIds: [7, 9], total: 2, truncated: false, ownerUserIds: { 7: [1], 9: [2] } },
            stubs: { createPageSelection }
        });
        const mode = { value: 'add' };
        document.querySelector = () => mode;
        const selectAll = env.el('btn-select-all-matching');
        selectAll.listeners.click[0]({ currentTarget: selectAll });
        await settle();
        env.click('btn-batch-owners');
        mode.value = 'remove';
        env.click('btn-batch-owners');
        assert.deepEqual(env.labels('batch-owners-checks'), ['Amy(amy)', 'Bob(bob)（已停用）'], '沒掛在勾選主機上的停用者 Zed 不列');
    },
    // 批次群組「取代」成空的：Esc、點背景回 null，取消回 false，兩者都不可以送出
    async replaceWithNoGroupSendsOnlyAfterConfirm() {
        for (const [answer, ticked, sends, asks] of [[null, false, 0, 1], [false, false, 0, 1], [true, false, 1, 1], [null, true, 1, 0]]) {
            const { selected, createPageSelection } = selectionStub();
            let asked = 0;
            const env = await page({ stubs: { createPageSelection, confirmAction: async () => { asked++; return answer; } } });
            selected.set(7, HOST);
            document.querySelector = () => ({ value: 'replace' });
            env.click('btn-batch-groups');
            if (ticked) pick(env, 'batch-groups-checks', 4);
            await fire(env.el('batch-groups-form'), 'submit');
            await settle();
            assert.deepEqual([env.sends.length, asked], [sends, asks], `回答 ${answer}、有勾群組 ${ticked}`);
        }
    },
    // 「加入」「移除」沒有勾任何群組：什麼都不會改，不送出也不報成功
    async addWithNoGroupIsNotSent() {
        for (const mode of ['add', 'remove']) {
            const { selected, createPageSelection } = selectionStub();
            const env = await page({ stubs: { createPageSelection } });
            selected.set(7, HOST);
            document.querySelector = () => ({ value: mode });
            env.click('btn-batch-groups');
            await fire(env.el('batch-groups-form'), 'submit');
            await settle();
            assert.equal(env.sends.length, 0, mode);
            assert.deepEqual(env.hidden, [], '視窗留著');
        }
    },
    async rejectedNewOwnerKeepsInput() {
        const env = await page({ fail: { host: [coded('validation_failed', '指定的使用者已停用：bob。')] } });
        env.click('btn-new-host');
        fill(env, 'NEW1');
        pick(env, 'host-owners', 1);
        await env.submit();
        assert.equal(env.sends.length, 1);
        assert.deepEqual(env.hidden, [], '視窗留著');
        assert.equal(env.el('host-name').value, 'NEW1');
        assert.equal(env.el('host-name').disabled, false, '整筆沒有建立，仍是新增');
        assert.equal(env.checkboxes('host-owners').find(b => Number(b.value) === 1).checked, true);
    },
    // 回應回來就結束「送出中」：否則失敗後關視窗不再詢問，填的內容直接丟掉
    async failedSaveEndsTheSendingState() {
        let done = 0;
        const holdOpening = () => Object.assign(() => true, { done: () => { done++; } });
        const env = await page({ fail: { host: [409] }, stubs: { holdOpening } });
        env.edit();
        await env.submit();
        assert.equal(done, 1);
    },

    // 送出途中關掉、再開批次視窗，前一次成功會清掉勾選：後開的那次仍送開窗當下勾的主機。
    // 指派負責人成功時不清勾選，所以它要接在「改群組」後面才驗得到
    async batchTargetsAreTheOnesTickedWhenOpened() {
        const second = { ...HOST, hostId: 8, hostName: 'SRV02' };
        for (const [first, then] of [['groups', 'groups'], ['tier', 'tier'], ['groups', 'owners']]) {
            let release;
            const { selected, createPageSelection } = selectionStub();
            const env = await page({
                hosts: [HOST, second], hold: { batch: new Promise(resolve => { release = resolve; }) }, stubs: { createPageSelection }
            });
            selected.set(7, HOST).set(8, second);
            const mode = { value: 'add' };
            document.querySelector = () => mode;
            const send = name => { fire(env.el(`batch-${name}-form`), 'submit'); return settle(); };
            const tickOne = () => env.checkboxes('batch-owners-checks').forEach(b => { b.checked = Number(b.value) === 1; });
            env.click(`btn-batch-${first}`);
            if (first === 'groups') pick(env, 'batch-groups-checks', 4);
            await send(first);
            env.click(`btn-batch-${then}`);
            if (then === 'groups') pick(env, 'batch-groups-checks', 4);
            tickOne();
            release();
            await settle();
            assert.equal(selected.size, 0, `${first}：前一次成功清掉勾選`);
            await send(then);
            assert.deepEqual(env.sends.map(s => s.body.hostIds), [[7, 8], [7, 8]], `${first} → ${then}`);
        }
    },
    async bulkNamesReactivatedHosts() {
        const env = await page({ bulk: bulkResult({ updatedCount: 2, reactivated: ['10.0.0.8', '10.0.0.9'] }) });
        env.click('btn-bulk-hosts');
        env.el('bulk-lines').value = '10.0.0.8\n10.0.0.9';
        await fire(env.el('bulk-form'), 'submit');
        await settle();
        assert.ok(textOf(env.el('bulk-result')).includes('原本停用、這次重新啟用：10.0.0.8、10.0.0.9。'), textOf(env.el('bulk-result')));
        assert.deepEqual(env.toasts.at(-1), { message: '已新增 0 台、更新 2 台', type: 'success' });
    },
    async bulkAllSkippedIsNotSuccess() {
        const env = await page({ bulk: bulkResult({ skipped: [{ lineNumber: 1, rawLine: '10.0.0.8', reason: '這台已併入「SRV02」；要分開使用請先在主機清單解除合併' }] }) });
        env.click('btn-bulk-hosts');
        env.el('bulk-lines').value = '10.0.0.8';
        await fire(env.el('bulk-form'), 'submit');
        await settle();
        assert.deepEqual(env.toasts.at(-1), { message: '沒有登錄任何主機，請看略過的原因', type: 'warning' });
        assert.ok(textOf(env.el('bulk-result')).includes('這台已併入「SRV02」'));
    },
    async newHostSendsIsNewAndSkipsEmptyLists() {
        const env = await page();
        env.click('btn-new-host');
        fill(env, 'NEW1');
        await env.submit();
        assert.equal(env.sends[0].body.isNew, true);
        assert.deepEqual(env.lists(), [], '什麼都沒勾就不送群組與負責人');
        assert.deepEqual(env.hidden, ['host-modal']);
    },
    async rejectedNewHostSendsNothingElseAndReloads() {
        const env = await page({ fail: { host: [400] } });
        env.click('btn-new-host');
        fill(env, 'SRV01');
        pick(env, 'host-groups', 4);
        pick(env, 'host-owners', 1);
        const before = env.loads();
        let release;
        env.holdLoads(new Promise(resolve => { release = resolve; }));
        fire(env.el('host-form'), 'submit');
        await settle();
        assert.equal(env.el('host-save').disabled, false, '清單還在重載，儲存鈕已經能再按');
        release();
        await settle();
        assert.equal(env.sends.length, 1, '不送群組與負責人');
        assert.deepEqual(env.hidden, [], '視窗留著');
        assert.equal(env.el('host-name').value, 'SRV01', '輸入保留');
        assert.equal(env.el('host-name').disabled, false, '仍是新增');
        assert.equal(env.loads(), before + 1, '清單重載');
    },
    async editSendsOnlyWhatChanged() {
        const env = await page();
        env.edit();
        env.el('host-role-desc').value = '新描述';
        await env.submit();
        assert.equal(env.sends[0].body.isNew, false);
        assert.deepEqual(env.lists(), [], '只改角色描述不送群組與負責人');

        env.edit();
        pick(env, 'host-groups', 4);
        await env.submit();
        assert.deepEqual(env.lists(), [['groups', [3, 4]]]);
    },
    async earlierSaveLeavesLaterWindowAlone() {
        // 儲存中關掉視窗、改開別台（剛好同群組、同負責人）：前一次照樣送完自己勾的，後來的視窗不動
        const other = { ...HOST, hostId: 8, hostName: 'SRV02', groupIds: [4], ownerUserIds: [1] };
        const start = async hold => {
            const env = await page({ hosts: [other], hold });
            env.click('btn-new-host');
            fill(env, 'NEW1');
            pick(env, 'host-groups', 4);
            pick(env, 'host-owners', 1);
            fire(env.el('host-form'), 'submit');
            await settle();
            env.edit();
            return env;
        };
        let release;
        let env = await start({ host: new Promise(resolve => { release = resolve; }) });
        release();
        await settle();
        assert.deepEqual(env.lists(), [['groups', [4]], ['owners', [1]]]);
        assert.deepEqual(env.hidden, [], '後來開的視窗留著');
        assert.equal(env.toasts.at(-1).message, '已新增主機 NEW1');

        env = await start({ host: new Promise((_, reject) => { release = () => reject(apiError(409)); }) });
        release();
        await settle();
        assert.equal(env.el('host-name').value, 'SRV02');
        assert.equal(textOf(env.el('host-conflict')), '', '衝突訊息不畫到後開的視窗');
        assert.ok(env.toasts.at(-1).message.startsWith('NEW1 沒有存成功'), JSON.stringify(env.toasts));
    },
    // 撞名標在欄位上，其他錯誤不可以標在名稱欄位
    async nameTakenMarksNameField() {
        const env = await page({ fail: { host: [coded('name_taken', '「SRV01」已存在')] } });
        env.click('btn-new-host');
        fill(env, 'SRV01');
        await env.submit();
        const input = env.el('host-name');
        assert.ok(input.classList.contains('is-invalid'), '名稱欄要標成有錯');
        assert.equal(document.activeElement, input, '焦點在名稱欄');
        assert.ok(textOf(input.parentNode).includes('「SRV01」已存在'), '說明寫在欄位下面');
        assert.deepEqual(env.toasts, [], '不另外跳通知');
    },
    async ipErrorDoesNotMarkNameField() {
        const env = await page({ fail: { host: [coded('validation_failed', 'IP 格式不合法')] } });
        env.click('btn-new-host');
        fill(env, 'NEW1');
        await env.submit();
        assert.ok(!env.el('host-name').classList.contains('is-invalid'));
        assert.deepEqual(env.toasts, [{ message: 'IP 格式不合法', type: 'danger' }]);
    },
    async inactiveOwnerStaysUnlessUnchecked() {
        const env = await page();
        env.edit();
        assert.deepEqual(env.labels('host-owners'), ['Amy(amy)', 'Bob(bob)（已停用）'], '原本掛著的停用者列出，其他停用者不列');
        assert.deepEqual(env.checkboxes('host-owners').map(b => b.checked), [true, true]);
        env.el('host-role-desc').value = '新描述';
        await env.submit();
        assert.deepEqual(env.lists(), [], '沒動負責人就不送 owners');

        env.edit();
        unpick(env, 'host-owners', 2);
        await env.submit();
        assert.deepEqual(env.lists(), [['owners', [1]]]);

        env.click('btn-new-host');
        assert.deepEqual(env.labels('host-owners'), ['Amy(amy)'], '新增只列啟用中的人');
    }
};

const name = process.argv[2];
if (!name) { console.log(Object.keys(cases).join('\n')); process.exit(0); }
if (!cases[name]) { console.error(`未知案例：${name}`); process.exit(2); }
await cases[name]();
console.log(`PASS ${name}`);
process.exit(0);
