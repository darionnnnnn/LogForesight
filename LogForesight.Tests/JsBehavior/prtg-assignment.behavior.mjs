/** PRTG 裝置指派：先看到目前對到哪台、會改動原有對應時先確認、別人改過之後重讀再選一次。 */
import { readFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import assert from 'node:assert/strict';
import { installDom } from './mini-dom.mjs';

const repo = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
const js = (...p) => path.join(repo, 'LogForesight.Web', 'wwwroot', 'js', ...p);
const read = (...p) => readFileSync(js(...p), 'utf8').replace(/^\uFEFF/, '').replace(/\r\n/g, '\n');
const guards = await import(pathToFileURL(js('core', 'async-guards.js')).href);
const admin = read('pages', 'prtg-admin.js');

/** 切出頂層函式（到第一個「行首 }」為止） */
function slice(name) {
    const m = new RegExp(`^(async )?function ${name}\\(`, 'm').exec(admin);
    assert.ok(m, `找不到函式 ${name}`);
    return admin.slice(m.index, admin.indexOf('\n}\n', m.index) + 3);
}
const staleText = /^const STALE_MAPPING_TEXT = .*$/m.exec(admin)[0];

const settle = async () => { for (let i = 0; i < 10; i++) await new Promise(r => setTimeout(r, 0)); };
const visibleText = node => node.classList?.contains('d-none') ? '' : node._text || node.children.map(visibleText).join('\n');

/** @param {object} options confirm：確認框的回答；fail：第幾次寫入要擲的錯；revision：伺服器目前的版本 */
function env({ confirm = () => true, fail = () => null, revision = 1 } = {}) {
    const dom = installDom();
    const e = { dom, toasts: [], writes: [], confirms: [], searches: 0, refreshes: 0, hidden: 0, reopened: [], revision, items: [], conflicts: [] };
    e.confirmAction = async options => { e.confirms.push(options); return confirm(options); };
    e.toast = (message, type) => e.toasts.push({ message, type });
    const write = async (url, body) => {
        e.writes.push({ url, body: body && structuredClone(body) });
        const error = fail(e.writes.length);
        if (error) throw Object.assign(new Error(error), { name: 'ApiError', status: 409 });
        return {};
    };
    e.api = {
        put: write,
        delete: write,
        get: async url => {
            if (url.endsWith('/prtg-scope-revision')) return e.revision;
            e.searches++;
            return { items: e.items, nameMatched: e.nameMatched };
        }
    };
    e.element = (id, tag = 'div', props = {}) => {
        const el = Object.assign(dom.newElement(tag), props);
        dom.byId.set(id, el);
        return el;
    };
    e.button = (text, { onClick } = {}) => {
        const b = dom.newElement('button');
        b.textContent = text;
        if (onClick) b.addEventListener('click', onClick);
        return b;
    };
    return e;
}

const shared = e => {
    const source = read('pages', 'prtg-assignment.js').replace(/^import[^\n]*$/gm, '').replace(/^export /gm, '');
    return new Function('confirmAction',
        `${source}\nreturn { currentAssignmentText, reassignmentWarning, confirmReassignment };`)(e.confirmAction);
};

/** 把頁面的函式連同共用的失敗處理一起組起來；重讀後兩個版本都換成伺服器目前的，syncDone 只換頁面的（背景同步結束、按重試） */
function build(e, names, stubs, prefix = '') {
    const all = {
        ...shared(e), e, api: e.api, toast: e.toast, confirmAction: e.confirmAction, withBusy: () => () => { },
        holdOpening: () => Object.assign(() => true, { done() { } }), reportSaveFailure: error => e.toast(error.message, 'danger'),
        requireScopeRevision: () => true, notifyRemapWarning: () => { }, refreshPrtgMirror: async () => { },
        refreshUnmappedHosts: async () => { }, refreshNameMismatch: async () => { }, refreshScopePurge: async () => { },
        refreshConflicts: async () => { }, updateConflictBatchBar: () => { }, conflictPage: 1, unmappedPage: 1, ...stubs
    };
    const all_names = ['recoverFromStaleMapping', 'showStaleNote', 'reportMappingFailure', ...names];
    return new Function(...Object.keys(all),
        `let scopeRevision = 1, conflictsRevision = 1;\nconst refreshMirrorViews = async () => { e.refreshes++; scopeRevision = conflictsRevision = e.revision; };\n` +
        `${staleText}\n${prefix}\n${all_names.map(slice).join('\n')}\nreturn { ${names.join(', ')}, syncDone: () => { scopeRevision = e.revision; }, listRevision: () => conflictsRevision };`)(...Object.values(all));
}

const current = (source, hostId = null, hostName = null, sharedHostCount = 0) => ({ source, hostId, hostName, sharedHostCount });
const device = (objid, cur, sameIp = []) => ({ objid, deviceObjid: objid, name: `dev-${objid}`, deviceName: `dev-${objid}`, ip: '10.0.0.1', groupPath: 'g', current: cur, sameIp });

/** 依主機指派：開好搜尋結果，回傳「勾第一筆」與「送出」 */
async function hostAssign(e, item, targetHostId) {
    for (const id of ['prtg-host-assign-submit', 'prtg-host-assign-search', 'prtg-host-assign-results',
        'prtg-host-assign-more']) e.element(id);
    e.element('prtg-host-assign-note', 'input', { value: '' });
    e.element('prtg-host-assign-query', 'input', { value: 'dev' });
    e.element('prtg-host-assign-stale').classList.add('d-none');
    const form = e.element('prtg-host-assign-form', 'form');
    e.items = [item];
    const page = build(e, ['searchPrtgDevicesForHost', 'bindHostAssignModal'], {
        hostAssignSearchGuard: guards.createSeqGuard(), renderSpinner: () => { }, renderError: (_b, o) => { throw new Error(o.message); },
        hostAssignModal: { hide: () => e.hidden++ }, target: { hostId: targetHostId, hostName: 'TARGET' }
    }, 'let hostAssignTarget = target, hostAssignSelectedObjid = null, hostAssignSelectedDevice = null, hostAssignRevision = null;');
    page.bindHostAssignModal();
    await page.searchPrtgDevicesForHost();
    const box = e.dom.byId.get('prtg-host-assign-results');
    return {
        syncDone: page.syncDone,
        resultText: () => visibleText(box),
        pick: () => box.find(n => n.tagName === 'INPUT').dispatch('change'),
        submit: async () => { await form.listeners.submit[0]({ preventDefault() { } }); await settle(); }
    };
}

/** 衝突清單的單筆指派 */
function singleAssign(e, item) {
    const form = e.element('prtg-assign-form', 'form');
    e.element('prtg-assign-submit');
    e.element('prtg-assign-note', 'input', { value: '我的備註' });
    e.element('prtg-assign-host', 'select', { value: '9' });
    e.element('prtg-assign-stale').classList.add('d-none');
    for (const id of ['prtg-assign-modal', 'prtg-assign-modal-title', 'prtg-assign-device-choice',
        'prtg-assign-host-fixed', 'prtg-assign-host-search', 'prtg-assign-host-select-group']) e.element(id);
    globalThis.Option = function (text, value) {
        return Object.assign(e.dom.newElement('option'), { textContent: text, value });
    };
    const page = build(e, ['openAssignModal', 'bindAssignForm', 'reopenStaleAssign'], {
        currentAssignItem: item, currentAssignRevision: null, currentFixedHostId: null, assignHostWidget: null,
        assignModal: { hide: () => e.hidden++, show: () => e.reopened.push(item) },
        currentConflictItems: e.conflicts, searchableHostSelect: () => { throw new Error('有候選主機不該開搜尋下拉'); }
    });
    page.bindAssignForm();
    const submit = async () => { await form.listeners.submit[0]({ preventDefault() { } }); await settle(); };
    return Object.assign(submit, { open: () => page.openAssignModal(item), syncDone: page.syncDone });
}

/** 批次指派；before：按下去之前發生的事 */
async function batchAssign(e, items, before = () => { }) {
    const button = e.element('prtg-conflict-batch-submit', 'button');
    e.element('prtg-conflict-batch-note', 'input', { value: '' });
    e.element('prtg-conflict-batch-host', 'select').replaceWith = () => { };
    const select = Object.assign(e.dom.newElement('select'), { value: '9', options: [{ textContent: 'TARGET' }], selectedIndex: 0 });
    const page = build(e, ['bindConflictBatchControls'], {
        currentConflictItems: items, selectedConflictDeviceObjids: new Set(items.map(i => i.deviceObjid)),
        searchableHostSelect: () => ({ element: e.dom.newElement('div'), select, search: e.dom.newElement('input') })
    });
    e.syncDone = page.syncDone;
    page.bindConflictBatchControls();
    before();
    await button.listeners.click[0]();
    await settle();
}

const REMOVALS = {
    人工對應: { table: 'prtg-mirror-manual-maps-table', render: 'renderManualMaps', row: { deviceObjid: 1, hostId: 5, hostName: 'SRV-A' } },
    'IP 排除': { table: 'prtg-ip-excludes-table', render: 'renderIpExcludes', row: { ip: '10.0.0.1' } }
};

/** 兩張「移除」清單：按第一列的移除。e.steps 記下停用、送出、重畫的先後 */
async function removeRow(e, { table: id, render, row } = REMOVALS.人工對應) {
    const table = e.element(id);
    e.steps = [];
    const send = e.api.delete;
    e.api.delete = (...args) => { e.steps.push('送出'); return send(...args); };
    let remove;
    const page = build(e, [render], {
        statusBadge: () => e.dom.newElement('span'),
        renderLoading: (container, _rows, options) => { if (container === table && options.refresh) e.steps.push('停用'); },
        refreshPrtgMirror: async () => { e.steps.push('重畫'); },
        makeButton: text => (remove = e.button(text)),
        renderTable: (_c, { columns, rows }) => rows.forEach(r => columns.forEach(c => c.render(r)))
    });
    e.syncDone = page.syncDone;
    page[render]([row]);
    await remove.listeners.click[0]();
    await settle();
}

/** 衝突清單的「排除此 IP」；before：按下去之前發生的事 */
async function excludeIp(e, before = () => { }) {
    const made = [];
    const page = build(e, ['mirrorAssignExcludeActions'], { openAssignModal: () => { }, makeButton: text => (made.push(e.button(text)), made.at(-1)) });
    e.syncDone = page.syncDone;
    page.mirrorAssignExcludeActions({ deviceObjid: 1, ip: '10.0.0.1' });
    before();
    await made[1].listeners.click[0]();
    await settle();
}

const sibling = hostId => [{ objid: 2, name: 'dev-2', current: current('auto', hostId, hostId === 9 ? 'TARGET' : 'SRV-A') }];

async function assignOnce(item, answer, targetHostId = 9) {
    const e = env({ confirm: () => answer });
    const page = await hostAssign(e, item, targetHostId);
    page.pick();
    await page.submit();
    return e;
}

const cases = {
    async confirmWhenMovingToAnotherHost() {
        const e = await assignOnce(device(1, current('manual', 5, 'SRV-A')), false);
        assert.equal(e.confirms.length, 1, '改到別台沒有先確認');
        assert.equal(e.writes.length, 0);
    },
    async confirmWhenSameHostButSiblingsStop() {
        const e = await assignOnce(device(1, current('auto', 9, 'TARGET'), sibling(9)), null);
        assert.equal(e.confirms.length, 1, '指派到同一台、同 IP 有自動對應的裝置，沒有先確認');
        assert.equal(e.writes.length, 0);
        const message = e.confirms[0].message;
        assert.match(message, /「dev-1」目前對到 TARGET（自動對應），要指派給 TARGET。/);
        assert.match(message, /不自動對應.*dev-2/);
        assert.doesNotMatch(message, /過去的紀錄|重新累積/, '沒有換主機不寫後兩件');
    },
    async noConfirmWhenSameHostAlone() {
        const e = await assignOnce(device(1, current('auto', 9, 'TARGET')), false);
        assert.equal(e.confirms.length, 0);
        assert.equal(e.writes.length, 1);
    },
    async noConfirmWhenSiblingIsManual() {
        const manualSibling = [{ objid: 2, name: 'dev-2', current: current('manual', 9, 'TARGET') }];
        const e = await assignOnce(device(1, current('auto', 9, 'TARGET'), manualSibling), false);
        assert.equal(e.confirms.length, 0, '人工指定的裝置不會停收');
        assert.equal(e.writes.length, 1);
    },
    async confirmWhenNameMatchedDevicesStop() {
        const named = [{ objid: 2, name: 'dev-2', current: current('auto', 9, 'TARGET') }];
        // 整份回應一份的清單，由搜尋與衝突清單掛到每台裝置上
        const e = env({ confirm: () => false });
        e.nameMatched = named;
        const page = await hostAssign(e, device(1, current('none')), 9);
        page.pick();
        await page.submit();
        assert.equal(e.confirms.length, 1, '靠名稱對到目標主機的裝置會停收，沒有先確認');
        assert.match(e.confirms[0].message, /靠名稱對到這台主機[^\n]*dev-2（目前對到 TARGET）/);
        assert.equal(e.writes.length, 0);

        const elsewhere = env({ confirm: () => false });
        elsewhere.nameMatched = named;
        const other = await hostAssign(elsewhere, device(1, current('none')), 7);
        other.pick();
        await other.submit();
        assert.equal(elsewhere.confirms.length, 0, '指派到別台不影響它');

        const batch = env({ confirm: () => false });
        await batchAssign(batch, [{ ...device(1, current('none')), nameMatched: named }]);
        assert.match(batch.confirms[0].message, /靠名稱對到這台主機[^\n]*dev-2/);
    },
    async conflictListCarriesNameMatched() {
        const e = env();
        const table = e.element('prtg-conflict-table');
        const items = [device(1, current('none'))];
        const page = build(e, ['refreshConflicts'], {
            api: { get: async () => ({ items, total: 1, page: 1, pageSize: 20, nameMatched: ['N'] }) },
            conflictsGuard: guards.createSeqGuard(), currentConflictItems: [], selectedConflictDeviceObjids: new Set(),
            renderConflicts: () => { }, renderConflictsLoading: () => { }, renderConflictPagination: () => { },
            conflictPageSize: 20, renderConflictsError: message => { throw new Error(message); },
            clearConflictSelection: () => { }, conflictPage: 1
        });
        await page.refreshConflicts(1);
        assert.deepEqual(items[0].nameMatched, ['N']);
    },
    async noConfirmWhenUnmappedAlone() {
        for (const cur of [current('none'), current('conflict', null, null, 3)]) {
            const e = await assignOnce(device(1, cur), false);
            assert.equal(e.confirms.length, 0);
            assert.equal(e.writes.length, 1);
        }
    },
    async searchRowAndConfirmContent() {
        const e = env();
        const page = await hostAssign(e, device(1, current('manual', 5, 'SRV-A'), sibling(5)), 9);
        assert.ok(page.resultText().includes('目前對到 SRV-A（人工指定）'), page.resultText());
        page.pick();
        await page.submit();
        const message = e.confirms[0].message;
        assert.match(message, /「dev-1」目前對到 SRV-A（人工指定），要改派給 TARGET。/);
        for (const part of ['dev-2', '過去的紀錄留在原主機', '重新累積']) assert.ok(message.includes(part), `確認框缺「${part}」：${message}`);
        assert.equal(e.writes.length, 1);

        const conflict = await hostAssign(env(), device(1, current('conflict', null, null, 3)), 9);
        assert.ok(conflict.resultText().includes('目前沒有歸到任何主機（這個 IP 有 3 台主機共用）'), conflict.resultText());
        const auto = await hostAssign(env(), device(1, current('auto', 5, 'SRV-A')), 9);
        assert.ok(auto.resultText().includes('目前對到 SRV-A（自動對應）'), auto.resultText());
        const none = await hostAssign(env(), device(1, current('none')), 9);
        assert.ok(!none.resultText().includes('目前'), none.resultText());
    },
    async otherEntriesConfirmAndCancel() {
        // Esc、點遮罩、右上角關閉回 null，取消鈕回 false：都不可以送出
        for (const answer of [null, false]) {
            const item = device(1, current('manual', 5, 'SRV-A'));
            const single = env({ confirm: () => answer });
            await singleAssign(single, item)();
            assert.equal(single.confirms.length, 1, '衝突清單單筆指派沒有確認');
            assert.equal(single.writes.length, 0);

            const batch = env({ confirm: () => answer });
            await batchAssign(batch, [item]);
            assert.equal(batch.confirms.length, 1, '批次只問一次');
            assert.match(batch.confirms[0].message, /指派給主機「TARGET」[\s\S]*其中 1 台目前對到別的主機：dev-1（目前對到 SRV-A）/);
            assert.match(batch.confirms[0].message, /過去的紀錄/);
            assert.equal(batch.writes.length, 0);

            const removal = env({ confirm: () => answer });
            await removeRow(removal);
            assert.match(removal.confirms[0].message, /目前對到 SRV-A/);
            assert.equal(removal.writes.length, 0);
        }
        const ok = env();
        await batchAssign(ok, [device(1, current('manual', 5, 'SRV-A'))]);
        assert.equal(ok.confirms.length, 1);
        assert.equal(ok.writes.length, 1);
    },
    async hostAssignRecoversFromStaleRevision() {
        const e = env({ fail: n => n === 1 ? '已被修改' : null });
        const page = await hostAssign(e, device(1, current('none')), 9);
        page.pick();
        e.revision = 2;   // 搜尋之後別人改過
        await page.submit();
        assert.equal(e.writes.length, 1, '不自動重送');
        assert.equal(e.refreshes, 1);
        assert.equal(e.searches, 2, '沒有重跑目前的搜尋');
        assert.equal(e.dom.byId.get('prtg-host-assign-submit').disabled, true, '已選的裝置沒有清掉');
        assert.equal(e.dom.byId.get('prtg-host-assign-query').focused, true, '送出鈕停用後焦點掉出視窗，Esc 沒有作用');
        assert.equal(visibleText(e.dom.byId.get('prtg-host-assign-stale')), '對應剛被別人改過，已經換成最新的，請重新選一次。');
        assert.equal(e.toasts.length, 0, '視窗裡已經寫了，不另外跳通知');
        assert.equal(e.hidden, 0);
        page.pick();
        await page.submit();
        assert.equal(e.writes[1].body.expectedScopeRevision, 2);
        assert.equal(e.hidden, 1);
    },
    async conflictAssignRecoversFromStaleRevision() {
        // 清單帶著主機名稱（共用 IP 時是編號最小那台），重開後不可以替使用者選它
        const item = { ...device(1, current('none')), hostName: 'SRV-A', candidateHosts: [{ hostId: 8, hostName: 'SRV-A' }, { hostId: 9, hostName: 'TARGET' }] };
        const e = env({ fail: n => n === 1 ? '已被修改' : null, revision: 2 });
        e.conflicts = [item];
        const submit = singleAssign(e, item);
        await submit();
        assert.equal(e.writes.length, 1);
        assert.deepEqual(e.reopened, [item]);
        assert.equal(e.dom.byId.get('prtg-assign-note').value, '我的備註');
        assert.match(visibleText(e.dom.byId.get('prtg-assign-stale')), /請重新選一次/);
        const hostSelect = e.dom.byId.get('prtg-assign-host');
        assert.equal(hostSelect.value, '', '重開後還選著某台主機');
        await submit();
        assert.equal(e.writes.length, 1, '沒有重新選主機就送出了');
        assert.equal(e.toasts.at(-1).message, '請選擇目標主機');
        hostSelect.value = '9';
        await submit();
        assert.deepEqual([e.writes[1].body.hostId, e.writes[1].body.expectedScopeRevision], [9, 2]);

        const gone = env({ fail: () => '已被修改', revision: 2 });
        await singleAssign(gone, item)();
        assert.equal(gone.hidden, 1, '裝置已經不在清單上，視窗要關掉');
        assert.match(gone.toasts[0].message, /不在目前的衝突清單/);
    },
    // 視窗開著時背景同步結束、頁面的版本變新：仍要送使用者看到資料當時的版本，否則會蓋掉別人剛做的指派
    async syncWhileOpenStillSendsTheSeenRevision() {
        const e = env({ fail: n => n === 1 ? '已被修改' : null });
        const page = await hostAssign(e, device(1, current('none')), 9);
        page.pick();
        e.revision = 2;
        page.syncDone();
        await page.submit();
        assert.equal(e.writes[0].body.expectedScopeRevision, 1);
        assert.match(visibleText(e.dom.byId.get('prtg-host-assign-stale')), /請重新選一次/);
        page.pick();
        await page.submit();
        assert.equal(e.writes[1].body.expectedScopeRevision, 2, '重新搜尋後送新的版本');
        assert.equal(e.hidden, 1);

        const item = { ...device(1, current('none')), hostName: 'SRV-A', candidateHosts: [{ hostId: 8, hostName: 'SRV-A' }, { hostId: 9, hostName: 'TARGET' }] };
        const single = env({ fail: n => n === 1 ? '已被修改' : null });
        single.conflicts = [item];
        const submit = singleAssign(single, item);
        await submit.open();
        single.dom.byId.get('prtg-assign-host').value = '9';
        single.revision = 2;
        submit.syncDone();
        await submit();
        assert.equal(single.writes[0].body.expectedScopeRevision, 1);
        assert.match(visibleText(single.dom.byId.get('prtg-assign-stale')), /請重新選一次/);
        single.dom.byId.get('prtg-assign-host').value = '9';
        await submit();
        assert.equal(single.writes[1].body.expectedScopeRevision, 2);
    },
    // 頁面的版本先換新（背景同步結束、按「重試」）、衝突清單還是舊的：清單上的動作送清單自己的版本，才會被擋下
    async conflictListActionsSendTheListRevision() {
        const items = [device(1, current('none'))];
        const changed = e => () => { e.revision = 2; e.syncDone(); };
        const batch = env({ fail: () => '已被修改' });
        await batchAssign(batch, items, changed(batch));
        const exclude = env({ fail: () => '已被修改' });
        await excludeIp(exclude, changed(exclude));
        for (const e of [batch, exclude]) {
            assert.equal(e.writes[0].body.expectedScopeRevision, 1);
            assert.match(e.toasts[0].message, /已經換成最新的/, '被擋時沒有說明是別人改過');
        }
        const item = { ...items[0], hostName: 'SRV-A', candidateHosts: [{ hostId: 9, hostName: 'TARGET' }] };
        const single = env();
        const submit = singleAssign(single, item);
        changed(Object.assign(single, { syncDone: submit.syncDone }))();
        await submit.open();
        single.dom.byId.get('prtg-assign-host').value = '9';
        await submit();
        assert.equal(single.writes[0].body.expectedScopeRevision, 1);
    },
    // 移除人工對應與 IP 排除的確認框開著時版本換新：送按下當時的那一個
    async removalSendsTheRevisionSeenBeforeConfirming() {
        for (const [name, list] of Object.entries(REMOVALS)) {
            const e = env({ confirm: () => { e.revision = 2; e.syncDone(); return true; }, fail: () => '已被修改' });
            await removeRow(e, list);
            assert.match(e.writes[0].url, /expectedScopeRevision=1$/, name);
            assert.match(e.toasts[0].message, /已經換成最新的/, name);
            // 送出之前先停用整張表（列與版本都是舊的），失敗也要重畫才會解除
            assert.deepEqual(e.steps, ['停用', '送出', '重畫'], name);
            const cancelled = env({ confirm: () => false });
            await removeRow(cancelled, list);
            assert.deepEqual(cancelled.steps, [], `${name}：取消時不能把表停用`);
        }
    },
    // 清單的版本在讀清單之前問；讀失敗就留著舊的；晚到的舊頁不蓋掉新頁
    async conflictListRemembersTheRevisionItWasReadWith() {
        const e = env();
        const calls = [];
        const drawn = [];
        const waiting = {};
        let failList = false;
        const page = build(e, ['refreshConflicts'], {
            api: {
                get: async url => {
                    if (url.endsWith('/prtg-scope-revision')) { calls.push('revision'); return e.revision; }
                    const n = Number(/&page=(\d+)/.exec(url)[1]);
                    calls.push(`page${n}`);
                    if (failList) throw new Error('500');
                    if (waiting[n]) await waiting[n];
                    return { items: [device(n, current('none'))], total: 60 };
                }
            },
            conflictsGuard: guards.createSeqGuard(), currentConflictItems: [], selectedConflictDeviceObjids: new Set(),
            renderConflicts: items => drawn.push(items[0].objid), renderConflictsLoading: () => { }, renderConflictPagination: () => { },
            conflictPageSize: 20, renderConflictsError: () => drawn.push('error'), clearConflictSelection: () => { }
        });
        e.revision = 5;
        await page.refreshConflicts(1);
        assert.deepEqual(calls, ['revision', 'page1']);
        assert.equal(page.listRevision(), 5);

        e.revision = 6;
        failList = true;
        await page.refreshConflicts(1);
        assert.equal(page.listRevision(), 5, '清單沒換，版本不能換');
        failList = false;

        let release;
        waiting[1] = new Promise(r => { release = r; });
        const slow = page.refreshConflicts(1);
        await settle();
        await page.refreshConflicts(3);
        release();
        await slow;
        assert.deepEqual(drawn, [1, 'error', 3], '晚到的第 1 頁蓋掉了第 3 頁');
        assert.equal(page.listRevision(), 6);
    },
    // 自己剛送出一筆、頁面的版本還沒跟上時就搜尋下一台：搜尋前先問一次版本，不會被自己擋下
    async searchAsksForTheLatestRevisionFirst() {
        const e = env();
        e.revision = 5;
        const page = await hostAssign(e, device(1, current('none')), 9);
        page.pick();
        await page.submit();
        assert.equal(e.writes[0].body.expectedScopeRevision, 5);
        // 問不到版本時照頁面目前的送，交給伺服器比對
        const offline = env();
        const get = offline.api.get;
        offline.api.get = async url => { if (url.endsWith('/prtg-scope-revision')) throw new Error('逾時'); return get(url); };
        const second = await hostAssign(offline, device(1, current('none')), 9);
        second.pick();
        await second.submit();
        assert.equal(offline.writes[0].body.expectedScopeRevision, 1);
    },
    async otherConflictReasonsStayOrdinaryFailures() {
        // 清除作業執行中同樣回 409，版本沒變就照一般失敗
        const e = env({ fail: () => '清除作業執行中', revision: 1 });
        const page = await hostAssign(e, device(1, current('none')), 9);
        page.pick();
        await page.submit();
        assert.equal(e.refreshes, 0);
        assert.deepEqual(e.toasts.map(t => t.message), ['清除作業執行中']);
    },
    async batchAndRemovalRefreshOnStaleRevision() {
        const batch = env({ fail: () => '已被修改', revision: 2 });
        await batchAssign(batch, [device(1, current('none'))]);
        const removal = env({ fail: () => '已被修改', revision: 2 });
        await removeRow(removal);
        for (const e of [batch, removal]) {
            assert.equal(e.refreshes, 1);
            assert.equal(e.writes.length, 1);
            assert.match(e.toasts[0].message, /已經換成最新的/);
        }
    }
};

const name = process.argv[2];
if (!name) { console.log(Object.keys(cases).join('\n')); process.exit(0); }
await cases[name]();
console.log(`PASS ${name}`);
