/**
 * 主機表單（pages/hosts.js）：新增帶 isNew、群組與負責人有改才送、建立成功但後續失敗時轉成編輯、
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
const apiError = status => Object.assign(new Error('x'), { name: 'ApiError', status });
const coded = (code, message) => Object.assign(new Error(message), { name: 'ApiError', status: 400, code });

async function page({ fail = {}, hosts = [HOST], bulk = null, hold = {} } = {}) {
    const scrolledTo = [];
    let gate = null;   // 懸著清單的讀取，由案例決定何時回來
    const env = loadPage('hosts.js', {
        get: async url => {
            await gate;
            if (url === '/api/admin/host-groups') return GROUPS;
            if (url === '/api/admin/users') return USERS;
            if (url === '/api/admin/netiq/overview') return { sentinelNames: [], ipConflicts: [], pendingAssignmentCount: 0, ipConflictCount: 0, ungroupedCount: 0 };
            return { items: hosts, total: hosts.length, page: 1, pageSize: 25 };
        },
        send: (method, url, body) => {
            if (url === '/api/admin/netiq/hosts/bulk') return bulk;
            const kind = url.endsWith('/groups') ? 'groups' : url.endsWith('/owners') ? 'owners' : 'host';
            if (fail[kind]?.length) { const status = fail[kind].shift(); if (status) throw (typeof status === 'object' ? status : apiError(status)); }
            const reply = kind === 'host' ? { hostId: 7, hostName: body.hostName, groupIds: [], ownerUserIds: [] } : {};
            const wait = hold[kind];   // 懸著這一支（一次），由案例決定何時回來
            delete hold[kind];
            return wait ? wait.then(() => reply) : reply;
        },
        stubs: { scrollToElement: target => scrolledTo.push(target) }
    });
    env.scrolledTo = scrolledTo;
    await settle();
    env.holdLoads = promise => { gate = promise; };
    env.loads = () => env.gets.filter(url => url === '/api/admin/host-groups').length;
    env.submit = async () => { await fire(env.el('host-form'), 'submit'); await settle(); };
    env.edit = () => env.buttonIn('host-list', '編輯').click();
    env.check = (id, value) => { env.checkboxes(id).find(box => box.id && env.boxValue(box) === value).checked = true; };
    env.boxValue = box => Number(box.value);
    env.puts = () => env.sends.filter(s => s.method === 'put').map(s => [s.url.split('/').pop(), s.body.ids]);
    return env;
}

const fill = (env, name) => { env.el('host-name').value = name; };
const pick = (env, id, value) => { env.checkboxes(id).find(box => Number(box.value) === value).checked = true; };
const unpick = (env, id, value) => { env.checkboxes(id).find(box => Number(box.value) === value).checked = false; };

const bulkResult = over => ({ addedCount: 0, updatedCount: 0, skipped: [], reactivated: [], ...over });

const cases = {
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
        assert.deepEqual(env.puts(), [], '什麼都沒勾就不送群組與負責人');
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
        assert.deepEqual(env.puts(), [], '只改角色描述不送群組與負責人');

        env.edit();
        pick(env, 'host-groups', 4);
        await env.submit();
        assert.deepEqual(env.puts(), [['groups', [3, 4]]]);
    },
    async partialFailureTurnsIntoEditAndRetries() {
        const env = await page({ fail: { owners: [500] } });
        env.click('btn-new-host');
        fill(env, 'NEW1');
        pick(env, 'host-groups', 4);
        pick(env, 'host-owners', 1);
        const before = env.loads();
        await env.submit();
        assert.equal(env.loads(), before + 1, '清單重載');
        assert.deepEqual(env.hidden, [], '視窗留著');
        assert.equal(env.el('host-name').disabled, true, '名稱欄鎖住');
        assert.equal(env.el('host-modal-title').textContent, '編輯 NEW1');
        assert.ok(textOf(env.el('host-save-note')).includes('主機已建立，但群組或負責人沒有存成功；請確認後再按一次儲存。'));
        assert.deepEqual(env.scrolledTo, env.el('host-save-note').children, '說明在內文最上方，要捲到看得見');

        env.sends.length = 0;
        await env.submit();
        assert.equal(env.sends[0].body.isNew, false, '再按儲存走更新');
        assert.deepEqual(env.puts(), [['owners', [1]]], '群組上次已存好，只補負責人');
        assert.deepEqual(env.hidden, ['host-modal']);

        env.click('btn-new-host');
        assert.equal(textOf(env.el('host-save-note')), '', '下次開視窗不留舊說明');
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
        assert.deepEqual(env.puts(), [['groups', [4]], ['owners', [1]]]);
        assert.deepEqual(env.hidden, [], '後來開的視窗留著');
        assert.equal(env.toasts.at(-1).message, '已新增主機 NEW1');

        env = await start({ owners: new Promise((_, reject) => { release = () => reject(apiError(500)); }) });
        release();
        await settle();
        assert.equal(env.el('host-modal-title').textContent, '編輯 SRV02');
        assert.equal(env.el('host-name').value, 'SRV02');
        assert.equal(textOf(env.el('host-save-note')), '');
        assert.ok(env.toasts.at(-1).message.includes('主機「NEW1」已建立，但群組或負責人沒有存成功'), JSON.stringify(env.toasts));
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
        assert.deepEqual(env.puts(), [], '沒動負責人就不送 owners');

        env.edit();
        unpick(env, 'host-owners', 2);
        await env.submit();
        assert.deepEqual(env.puts(), [['owners', [1]]]);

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
