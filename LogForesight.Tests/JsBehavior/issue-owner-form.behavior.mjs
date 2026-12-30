/**
 * 問題負責表單（pages/issue-owners.js）：新增帶 isNew、指到已有設定的問題時改開啟既有設定、
 * 手動輸入的摘要不出現 undefined、已停用的原負責人保留。整支頁面模組執行（load-page.mjs）。
 */
import assert from 'node:assert/strict';
import { loadPage, settle, fire, textOf, all } from './load-page.mjs';

const USERS = [
    { userId: 1, account: 'amy', displayName: 'Amy', active: true },
    { userId: 2, account: 'bob', displayName: 'Bob', active: false },
    { userId: 9, account: 'zed', displayName: 'Zed', active: false }
];
const RULE = { sourceName: 'Disk', eventId: 7, displayLabel: 'Disk 7', ownerUserIds: [1, 2], ownerNames: ['Amy', 'Bob'], note: '既有備註', muteHistory: [] };
const RECENT = [
    { sourceName: 'Disk', eventId: 7, displayLabel: 'Disk 7', hostCount: 2, hasOwner: true },
    { sourceName: 'DCOM', eventId: 10016, displayLabel: 'DCOM 10016', hostCount: 1, hasOwner: false }
];

async function page({ rules = [RULE], putError = 0, hold = null, stubs = {} } = {}) {
    let error = putError;
    const env = loadPage('issue-owners.js', {
        stubs,
        get: url => {
            if (url === '/api/admin/issue-owners') return rules;
            if (url === '/api/admin/issue-owners/recent-issues') return RECENT;
            return USERS;
        },
        send: () => {
            if (!error) return hold ?? {};
            const status = error;
            error = 0;
            throw Object.assign(new Error('x'), { status });
        }
    });
    await settle();
    // 正式頁面的初始 class（Views/Pages/IssueOwners.cshtml）
    env.el('issue-owner-manual-field').classList.add('d-none');
    env.el('issue-owner-existing').classList.add('d-none');
    env.open = () => env.click('issue-owner-new');
    env.pick = value => { env.el('issue-owner-picker').value = value; env.el('issue-owner-picker').dispatch('change'); };
    env.type = (source, id) => {
        env.click('issue-owner-manual-toggle');
        env.el('issue-owner-source').value = source;
        env.el('issue-owner-event-id').value = id;
        env.el('issue-owner-event-id').dispatch('input');
    };
    env.submit = async () => { await fire(env.el('issue-owner-form'), 'submit'); await settle(); };
    env.saveDisabled = () => env.el('issue-owner-save').disabled;
    env.notice = () => textOf(env.el('issue-owner-existing'));
    env.loads = () => env.gets.filter(url => url === '/api/admin/issue-owners').length;
    return env;
}

const unpick = (env, value) => { env.checkboxes('issue-owner-users').find(box => Number(box.value) === value).checked = false; };

const cases = {
    async newRuleSendsIsNewAndEditDoesNot() {
        const env = await page();
        env.open();
        env.pick('DCOM|10016');
        assert.equal(env.saveDisabled(), false);
        await env.submit();
        assert.equal(env.sends[0].body.isNew, true);

        env.buttonIn('issue-owner-list', '編輯').click();
        await env.submit();
        assert.equal(env.sends[1].body.isNew, false);
    },
    async savedToastNamesTheIssue() {
        const toasts = [];
        const env = await page({ stubs: { toast: message => toasts.push(message) } });
        env.open();
        env.pick('DCOM|10016');
        await env.submit();
        assert.deepEqual(toasts, ['已儲存問題設定 DCOM 10016']);
    },
    async configuredIssueDisablesSaveAndOffersToOpen() {
        const env = await page();
        env.open();
        assert.equal(env.el('issue-owner-picker').children[1].textContent, 'Disk 7 — 2 台主機（已有設定）');
        env.pick('Disk|7');
        assert.equal(env.saveDisabled(), true);
        assert.ok(env.notice().includes('這個問題已有設定。'), env.notice());
        env.pick('DCOM|10016');
        assert.equal(env.saveDisabled(), false);
        assert.equal(env.notice(), '');
        env.type('disk', '7');
        assert.equal(env.saveDisabled(), true, '手動輸入同一個問題（來源不分大小寫）也算');
    },
    async openExistingLoadsRuleAndClearsGuard() {
        const env = await page();
        env.open();
        env.pick('Disk|7');
        env.buttonIn('issue-owner-existing', '開啟現有設定').click();
        assert.equal(env.el('issue-owner-modal-title').textContent, '編輯問題設定');
        assert.equal(env.el('issue-owner-note').value, '既有備註', '備註欄沒打字就直接開啟');
        assert.equal(env.cleared, 1, '關閉保護歸零');
        assert.deepEqual(env.checkboxes('issue-owner-users').map(b => b.checked), [true, true]);
        assert.equal(env.saveDisabled(), false);
        assert.equal(env.notice(), '');
        assert.equal(env.shown.length, 1, '同一個視窗');
    },
    async typedNoteIsConfirmedBeforeItIsDropped() {
        const env = await page();
        env.open();
        env.el('issue-owner-note').value = '剛打的';
        env.pick('Disk|7');
        env.buttonIn('issue-owner-existing', '開啟現有設定').click();
        assert.ok(env.notice().includes('剛輸入的內容不會保留'), env.notice());
        assert.equal(env.el('issue-owner-note').value, '剛打的', '確認前不動');
        assert.equal(document.activeElement, env.buttonIn('issue-owner-existing', '取消'), '剛按的按鈕被換掉，焦點要接到新的按鈕');
        env.buttonIn('issue-owner-existing', '取消').click();
        assert.equal(document.activeElement, env.buttonIn('issue-owner-existing', '開啟現有設定'));
        assert.equal(env.el('issue-owner-note').value, '剛打的');
        assert.ok(env.notice().includes('這個問題已有設定。'));
        assert.equal(env.cleared, 0);
        env.buttonIn('issue-owner-existing', '開啟現有設定').click();
        env.buttonIn('issue-owner-existing', '仍要開啟').click();
        assert.equal(env.el('issue-owner-note').value, '既有備註');
        assert.equal(env.cleared, 1);
    },
    async tickedOwnersAreConfirmedToo() {
        const env = await page();
        env.open();
        env.checkboxes('issue-owner-users')[0].checked = true;
        env.pick('Disk|7');
        env.buttonIn('issue-owner-existing', '開啟現有設定').click();
        assert.ok(env.notice().includes('剛輸入的內容不會保留'), env.notice());
        assert.equal(env.checkboxes('issue-owner-users')[0].checked, true, '確認前不動');
        assert.equal(env.cleared, 0);
        env.buttonIn('issue-owner-existing', '仍要開啟').click();
        assert.equal(env.el('issue-owner-modal-title').textContent, '編輯問題設定');
    },
    async rejectedNewRuleReloadsAndOffersToOpen() {
        const rules = [];
        const env = await page({ rules, putError: 400 });
        env.open();
        env.pick('Disk|7');
        assert.equal(env.saveDisabled(), false);
        rules.push(RULE);   // 別人剛建立
        const before = env.loads();
        await env.submit();
        assert.equal(env.loads(), before + 1);
        assert.deepEqual(env.hidden, []);
        assert.equal(env.saveDisabled(), true);
        assert.ok(env.notice().includes('這個問題已有設定。'), env.notice());
    },
    async earlierSaveLeavesLaterWindowAlone() {
        // 儲存中關掉視窗、改開別的問題：結論仍是送出當下填的那一份，後來的視窗不動
        let release;
        const other = { ...RULE, sourceName: 'DCOM', eventId: 10016, displayLabel: 'DCOM 10016', note: '另一個問題' };
        const env = await page({ rules: [RULE, other], hold: new Promise(resolve => { release = () => resolve({}); }) });
        const edit = index => all(env.el('issue-owner-list')).filter(n => n.tagName === 'BUTTON' && textOf(n) === '編輯')[index].click();
        edit(0);
        env.el('issue-owner-conclusion-status').value = 'known_noise';
        env.el('issue-owner-conclusion-note').value = '備援切換';
        env.el('issue-owner-conclusion-auto-apply').checked = true;
        env.submit();
        await settle();
        edit(1);
        release();
        await settle();
        assert.deepEqual(env.sends[1], {
            method: 'put', url: '/api/admin/issue-owners/Disk/7/conclusion',
            body: { status: 'known_noise', note: '備援切換', autoApply: true }
        });
        assert.deepEqual(env.hidden, [], '後來開的視窗留著');
        assert.equal(env.el('issue-owner-note').value, '另一個問題');
    },
    async earlierNewSaveLeavesLaterNewWindowAlone() {
        // 兩次都是「新增」：分不出是哪一次開的，前一次存完就會把後來的視窗關掉
        let release;
        const env = await page({ rules: [], hold: new Promise(resolve => { release = () => resolve({}); }) });
        env.open();
        env.pick('DCOM|10016');
        env.submit();
        await settle();
        env.open();
        env.pick('Disk|7');
        env.el('issue-owner-note').value = '後來打的';
        release();
        await settle();
        assert.deepEqual(env.hidden, [], '後來開的視窗留著');
        assert.equal(env.el('issue-owner-note').value, '後來打的');
        assert.equal(env.saveDisabled(), false, '前一次存完，後來的視窗要能存');
    },
    async editingWhileSavingKeepsSaveDisabled() {
        let release;
        const env = await page({ hold: new Promise(resolve => { release = () => resolve({}); }) });
        env.open();
        env.pick('DCOM|10016');
        env.submit();
        await settle();
        env.type('sshd', '0');
        assert.equal(env.saveDisabled(), true, '還在送出，改欄位不能把儲存鈕放開');
        release();
        await settle();
        assert.equal(env.sends.length, 1);
    },
    async earlierClearedConclusionLeavesLaterWindowAlone() {
        let release;
        const env = await page({
            rules: [{ ...RULE, conclusionStatus: 'known', conclusionStatusText: '已知', conclusionNote: '例行' }],
            hold: new Promise(resolve => { release = () => resolve({}); }),
            stubs: { confirmAction: async () => true }
        });
        env.buttonIn('issue-owner-list', '編輯').click();
        env.click('issue-owner-conclusion-clear');
        await settle();
        env.open();
        env.el('issue-owner-note').value = '後來打的';
        release();
        await settle();
        assert.equal(env.sends[0].method, 'delete');
        assert.deepEqual(env.hidden, [], '後來開的視窗留著');
        assert.equal(env.el('issue-owner-note').value, '後來打的');
    },
    async noticeRedrawKeepsFocusInTheForm() {
        // 前一次儲存回來會重畫提示列：正停在「仍要開啟」的確認時，焦點不能掉到頁面上（Esc 會沒有反應）
        let release;
        const env = await page({ hold: new Promise(resolve => { release = () => resolve({}); }) });
        env.open();
        env.pick('DCOM|10016');
        env.submit();
        await settle();
        env.open();
        env.pick('Disk|7');
        env.el('issue-owner-note').value = '後來打的';
        env.buttonIn('issue-owner-existing', '開啟現有設定').click();
        assert.equal(textOf(document.activeElement), '取消');
        release();
        await settle();
        const active = document.activeElement;
        assert.ok(env.el('issue-owner-existing').contains(active), `焦點在 ${textOf(active)}`);
        assert.equal(textOf(active), '開啟現有設定');
        assert.equal(env.saveDisabled(), true);

        // 反過來：提示列在打字途中跳出來，焦點要留在欄位，不能被新的按鈕搶走
        const typing = await page();
        typing.open();
        typing.type('Disk', '70');
        const field = typing.el('issue-owner-event-id');
        field.focus();
        field.value = '7';
        field.dispatch('input');
        assert.ok(typing.notice().includes('這個問題已有設定。'), typing.notice());
        assert.equal(document.activeElement, field);
    },
    async failedSaveRechecksTheIssueChosenMeanwhile() {
        // 儲存中改選已有設定的問題、這次又存失敗：按鈕恢復時要照目前選的問題判斷
        const env = await page({ putError: 500 });
        env.open();
        env.pick('DCOM|10016');
        const sending = env.submit();
        env.pick('Disk|7');
        await sending;
        assert.equal(env.saveDisabled(), true);
        assert.ok(env.notice().includes('這個問題已有設定。'), env.notice());
    },
    async manualSummaryNeverSaysUndefined() {
        const env = await page();
        env.open();
        env.type('disk2', '153');
        assert.equal(env.el('issue-owner-selected-summary').textContent, '');
        env.type('sshd', '0');
        assert.equal(env.el('issue-owner-selected-summary').textContent, '');
    },
    async inactiveOwnerStaysUnlessUnchecked() {
        const env = await page();
        env.buttonIn('issue-owner-list', '編輯').click();
        assert.deepEqual(env.labels('issue-owner-users'), ['Amy(amy)', 'Bob(bob)（已停用）']);
        env.el('issue-owner-note').value = '新備註';
        await env.submit();
        assert.deepEqual(env.sends[0].body.ownerUserIds, [1, 2]);

        env.buttonIn('issue-owner-list', '編輯').click();
        unpick(env, 2);
        await env.submit();
        assert.deepEqual(env.sends[1].body.ownerUserIds, [1]);

        env.open();
        assert.deepEqual(env.labels('issue-owner-users'), ['Amy(amy)']);
    }
};

const name = process.argv[2];
if (!name) { console.log(Object.keys(cases).join('\n')); process.exit(0); }
if (!cases[name]) { console.error(`未知案例：${name}`); process.exit(2); }
await cases[name]();
console.log(`PASS ${name}`);
process.exit(0);
