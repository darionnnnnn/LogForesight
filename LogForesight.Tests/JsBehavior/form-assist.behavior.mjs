/**
 * 表單輔助（core/form-assist.js）與各頁的帶入接線：帶入與不帶入兩側各一例。
 */
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const jsRoot = path.resolve(scriptDir, '..', '..', 'LogForesight.Web', 'wwwroot', 'js');
const read = name => fs.readFileSync(path.join(jsRoot, name), 'utf8').replaceAll('\r\n', '\n');

const extract = (src, decl) => {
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

function element(initial = '') {
    const listeners = {};
    let value = String(initial);
    const el = {
        get value() { return value; }, set value(v) { value = String(v ?? ''); },
        checked: false, dataset: {}, notes: [], textContent: '',
        addEventListener: (type, h) => { (listeners[type] ??= []).push(h); },
        fire: type => (listeners[type] ?? []).forEach(h => h({ target: el })),
        type(v) { value = v; el.fire('input'); },
        after(note) { el.notes.push(note); note.remove = () => { el.notes.splice(el.notes.indexOf(note), 1); }; }
    };
    return el;
}

globalThis.window = { LF_BASE: '/lf' };
globalThis.document = { createElement: () => ({ textContent: '' }) };
const assist = await import(pathToFileURL(path.join(jsRoot, 'core', 'form-assist.js')));

const at = (hostname, origin = `https://${hostname}`) => ({ hostname, origin });

// ── 各頁接線 ────────────────────────────────────────────────────────────────

function run(source, names, stubs, result) {
    const keys = Object.keys(stubs);
    return new Function(...keys, `${names.map(n => extract(source, n)).join('\n')}\nreturn ${result};`)(...keys.map(k => stubs[k]));
}

function byId(initial = {}) {
    const map = new Map();
    const get = id => map.get(id) ?? map.set(id, element(initial[id])).get(id);
    return { get, document: { getElementById: get, createElement: () => ({ textContent: '' }) } };
}

function settingsPage({ saved = {}, email = 'me@example.test', host = 'lf.example.com' } = {}) {
    const dom = byId(saved);
    const fn = run(read('pages/settings.js'), ['function prefillDerivedDefaults'], {
        document: dom.document, currentUser: { email }, clearPrefill: assist.clearPrefill, prefill: assist.prefill,
        siteUrlSuggestion: () => assist.siteUrlSuggestion(at(host))
    }, 'prefillDerivedDefaults');
    fn();
    return { dom, again: fn };
}

function ruleModal(ids, platform, fields) {
    const dom = byId(fields);
    return run(read('pages/rules.js'), ['function suggestCustomId', 'function suggestRuleId'], {
        document: dom.document, rules: ids.map(id => ({ id }))
    }, `({ template: suggestCustomId, fresh: () => suggestRuleId('${platform}') })`);
}

function groupsPage(put) {
    const dom = byId();
    const toggled = {};
    const field = dom.get('group-dispatch-pool-field');
    field.classList = { toggle: (_name, hidden) => { toggled.hidden = hidden; }, contains: () => toggled.hidden };
    const spy = { puts: [], toasts: [] };
    const api = { put: async (url, body) => { spy.puts.push({ url, body }); return put?.(); } };
    const src = read('pages/groups.js');
    const fns = run(src, ['function syncDispatchPoolField', 'function wantsDispatchPool', 'async function joinDispatchPool'], {
        document: dom.document, api, toast: (text, tone) => spy.toasts.push({ text, tone }),
        reveal: (target, show) => { target.classList.toggle('d-none', !show); }
    }, '({ sync: syncDispatchPoolField, join: joinDispatchPool })');
    return { ...fns, dom, toggled, spy };
}

/** 渲染函式用的寬鬆 DOM：任何 id 都給一個元素，勾選框的外層記錄有沒有藏起來 */
function renderDom() {
    const dom = byId();
    const wraps = new Map();
    const get = id => {
        const el = dom.get(id);
        if (!el.closest) {
            const wrap = { hidden: undefined };
            wrap.classList = { toggle: (name, on) => { assert.equal(name, 'd-none'); wrap.hidden = on; } };
            wraps.set(id, wrap);
            el.closest = selector => { assert.equal(selector, '.form-check'); return wrap; };
            el.classList = { toggle() { } };
            el.replaceChildren = () => { };
        }
        return el;
    };
    return { get, document: { getElementById: get }, hidden: id => wraps.get(id).hidden, checked: id => get(id).checked };
}

const SECRETS = [
    ['pages/settings.js', 'function renderAiFields', 'aiHasApiKey', 'ai-api-key-clear'],
    ['pages/settings.js', 'function renderMailFields', 'smtpHasPassword', 'smtp-password-clear'],
    ['pages/prtg-admin.js', 'function renderPrtgFields', 'prtgHasApiToken', 'prtg-clear-token'],
    ['pages/prtg-admin.js', 'function renderPrtgFields', 'prtgHasPassword', 'prtg-clear-password'],
    ['pages/prtg-admin.js', 'function renderPrtgFields', 'prtgHasPasshash', 'prtg-clear-passhash']
];

function renderSecrets(file, decl, settings) {
    const dom = renderDom();
    const noop = () => { };
    const stubs = {
        document: dom.document, syncSecretClear: assist.syncSecretClear, setHint: noop, setNumber: noop,
        updateAiProviderFields: noop, calcAndRenderCost: noop, KEEP_EXISTING_PLACEHOLDER: '',
        undecryptableSecretHint: () => null, syncPrtgAuthFields: noop, toScopeSelectValue: () => '', syncScopeFields: noop,
        syncStrategyHint: noop, syncSmtpPortHint: noop, syncStructureSyncGate: noop, renderUpdatedAt: noop, prtgEnabled: false, prtgStructureConfigured: false
    };
    const render = run(read(file), [decl], stubs, decl.replace('function ', ''));
    return { dom, render: () => render(settings) };
}

function savePrefillable({ visible, edit = false }) {
    const dom = byId();
    for (const id of ['site-base-url', 'mail-recipients', 'ad-search-base']) {
        dom.get(id).closest = selector => { assert.equal(selector, '[data-panel].d-none'); return visible ? null : {}; };
    }
    assist.prefill(dom.get('site-base-url'), 'https://lf.example.com');
    assist.prefill(dom.get('mail-recipients'), 'me@example.test');
    assist.prefill(dom.get('ad-search-base'), 'DC=corp,DC=local');
    if (edit) {
        dom.get('site-base-url').type('https://other.example.com');
        dom.get('mail-recipients').type('ops@example.test');
        dom.get('ad-search-base').type('DC=other,DC=local');
    }
    const lines = id => dom.get(id).value.split('\n').filter(Boolean);
    return run(read('pages/settings.js'), ['function collectPrefillableFields'], {
        document: dom.document, current: { siteBaseUrl: '', mailRecipients: [], adSearchBase: '' },
        isUnseenPrefill: assist.isUnseenPrefill, collectMailRecipients: () => lines('mail-recipients')
    }, 'collectPrefillableFields')();
}

function portHint(port, useTls) {
    const els = { port: element(port), tls: element(), hint: element(), apply: element() };
    els.tls.checked = useTls;
    els.hint.classList = { toggle: (name, hidden) => { assert.equal(name, 'd-none'); els.hint.hidden = hidden; } };
    assist.bindSmtpPortHint(els);
    return els;
}

function aiWindowPage({ ai = true, configured = false, maintain = true, windows = [{ start: '01:00', end: '07:00' }] } = {}) {
    const dom = byId();
    const wrap = dom.get('schedule-ai-window-proposal');
    wrap.classList = { toggle: (_name, hidden) => { wrap.hidden = hidden; } };
    const aiWindows = [{ start: '00:00', end: '23:59' }];
    const spy = { renders: 0 };
    const fns = run(read('pages/runs.js'), ['function proposedAiWindow', 'function renderAiWindowProposal', 'function applyAiWindowProposal'], {
        document: dom.document, aiAvailable: ai, canMaintainSchedule: maintain, scheduleWindows: windows, scheduleAiWindows: aiWindows,
        renderScheduleWindows: () => { spy.renders++; }
    }, '({ render: renderAiWindowProposal, apply: applyAiWindowProposal })');
    fns.render({ aiWindowConfigured: configured });
    return { ...fns, dom, wrap, aiWindows, spy };
}

const cases = {
    smtpHintOnlyForTlsOnPort25() {
        assert.equal(portHint(25, true).hint.hidden, false);
        assert.equal(portHint(25, false).hint.hidden, true);
        assert.equal(portHint(587, true).hint.hidden, true);
    },
    smtpPortChangesOnlyWhenApplied() {
        const page = portHint(25, false);
        page.tls.checked = true;
        page.tls.fire('change');
        assert.equal(page.hint.hidden, false);
        assert.equal(page.port.value, '25', '只提示、不代改');
        page.apply.fire('click');
        assert.equal(page.port.value, '587');
        assert.equal(page.hint.hidden, true);
        page.port.type('25');
        assert.equal(page.hint.hidden, false);
    },
    aiWindowProposedOnlyWhenAiSetAndNoWindow() {
        assert.equal(aiWindowPage().wrap.hidden, false);
        for (const off of [{ ai: false }, { ai: null }, { configured: true }, { maintain: false }, { windows: [] },
            { windows: [{ start: '00:00', end: '23:59' }] }])
            assert.equal(aiWindowPage(off).wrap.hidden, true, JSON.stringify(off));
    },
    aiWindowAppliedOnlyOnClick() {
        const page = aiWindowPage({ windows: [{ start: '13:00', end: '14:00' }, { start: '01:00', end: '07:00' }] });
        assert.match(page.dom.get('schedule-ai-window-proposal-text').textContent, /07:00→13:00/);
        assert.deepEqual(page.aiWindows, [{ start: '00:00', end: '23:59' }], '沒按時送出的內容不變');
        page.apply();
        assert.deepEqual(page.aiWindows, [{ start: '07:00', end: '13:00' }]);
        assert.equal(page.spy.renders, 1);
        assert.equal(page.wrap.hidden, true);
        const single = aiWindowPage({ windows: [{ start: '22:00', end: '06:00' }] });
        single.apply();
        assert.deepEqual(single.aiWindows, [{ start: '06:00', end: '22:00' }]);
    },
    saveFromAnotherTabKeepsStoredValues() {
        assert.deepEqual(savePrefillable({ visible: false }), { siteBaseUrl: '', mailRecipients: [], adSearchBase: '' });
    },
    saveFromSameTabWritesPrefilledValues() {
        assert.deepEqual(savePrefillable({ visible: true }),
            { siteBaseUrl: 'https://lf.example.com', mailRecipients: ['me@example.test'], adSearchBase: 'DC=corp,DC=local' });
    },
    saveWritesUserEditedValuesFromAnyTab() {
        assert.deepEqual(savePrefillable({ visible: false, edit: true }),
            { siteBaseUrl: 'https://other.example.com', mailRecipients: ['ops@example.test'], adSearchBase: 'DC=other,DC=local' });
    },
    clearSecretOnlyShownWhenStored() {
        for (const [file, decl, flag, checkbox] of SECRETS) {
            const empty = renderSecrets(file, decl, {});
            empty.render();
            assert.equal(empty.dom.hidden(checkbox), true, `${checkbox} 沒存過不顯示`);
            const stored = renderSecrets(file, decl, { [flag]: true });
            stored.render();
            assert.equal(stored.dom.hidden(checkbox), false, `${checkbox} 存過才顯示`);
        }
    },
    clearSecretHiddenAgainIsUnchecked() {
        const dom = renderDom();
        const box = dom.get('ai-api-key-clear');
        box.checked = true;
        assist.syncSecretClear(box, false);
        assert.equal(box.checked, false, '藏起來的勾選不能跟著送出');
    },
    settingsFillsSiteUrlAndRecipients() {
        const { dom, again } = settingsPage();
        assert.equal(dom.get('site-base-url').value, 'https://lf.example.com/lf');
        assert.equal(dom.get('mail-recipients').value, 'me@example.test');
        assert.equal(dom.get('mail-recipients').notes.length, 1);
        // 存檔後重新載入：欄位裡是已存值，不再標示
        again();
        assert.equal(dom.get('mail-recipients').notes.length, 0);
        assert.equal(dom.get('mail-recipients').value, 'me@example.test');
    },
    settingsKeepsSavedAndSkipsWhenUnknown() {
        const kept = settingsPage({ saved: { 'site-base-url': 'https://old.example.com', 'mail-recipients': 'ops@example.test' } });
        assert.equal(kept.dom.get('site-base-url').value, 'https://old.example.com');
        assert.equal(kept.dom.get('mail-recipients').value, 'ops@example.test');
        const none = settingsPage({ email: null, host: '10.0.0.1' });
        assert.equal(none.dom.get('site-base-url').value, '');
        assert.equal(none.dom.get('mail-recipients').value, '');
    },
    ruleIdFromSourceAndEventWithSequence() {
        const win = ruleModal(['custom-disk-7', 'custom-disk-7-2'], 'windows', { 'rule-source': 'Disk', 'rule-event-ids': '7, 11' });
        assert.equal(win.fresh(), 'custom-disk-7-3');
        assert.equal(ruleModal([], 'windows', { 'rule-source': 'Microsoft-Windows-Ntfs' }).fresh(), 'custom-microsoft-windows-ntfs');
        assert.equal(ruleModal([], 'windows', {}).fresh(), 'custom-', '什麼都還沒填就維持前綴');
        assert.equal(ruleModal([], 'linux', { 'rule-program': 'sshd', 'rule-event-name': 'Auth Failure' }).fresh(), 'custom-sshd-auth-failure');
        assert.equal(ruleModal(['custom-ssh'], 'windows', {}).template('builtin-ssh'), 'custom-ssh-2', '以範本建立也不重複');
        assert.equal(ruleModal([], 'windows', {}).template('builtin-ssh'), 'custom-ssh');
    },
    ruleIdStopsFollowingAfterManualEdit() {
        const dom = byId({ 'rule-source': 'disk', 'rule-id': 'custom-' });
        const handler = run(read('pages/rules.js'), ['function suggestCustomId', 'function suggestRuleId', 'function followRuleId'], {
            document: dom.document, rules: [], currentPlatform: 'windows', ruleIdFollowsFields: true
        }, 'followRuleId');
        handler({ target: { id: 'rule-source' } });
        assert.equal(dom.get('rule-id').value, 'custom-disk');
        dom.get('rule-id').value = 'custom-mine';
        handler({ target: { id: 'rule-id' } });
        dom.get('rule-event-ids').value = '7';
        handler({ target: { id: 'rule-event-ids' } });
        assert.equal(dom.get('rule-id').value, 'custom-mine');
    },
    dispatchPoolShownOnlyForNewHandlerGroup() {
        const page = groupsPage();
        page.sync('user', null, 'User');
        assert.equal(page.toggled.hidden, false);
        for (const [kind, group, role] of [['user', { groupId: 1 }, 'User'], ['user', null, 'Admin'], ['host', null, 'User']]) {
            page.sync(kind, group, role);
            assert.equal(page.toggled.hidden, true, `${kind} ${role}`);
        }
    },
    async dispatchPoolWriteAndFailure() {
        const hidden = groupsPage();
        hidden.sync('user', { groupId: 5 }, 'User');
        hidden.dom.get('group-dispatch-pool').checked = true;
        await hidden.join({ groupId: 5 });
        const unchecked = groupsPage();
        unchecked.sync('user', null, 'User');
        await unchecked.join({ groupId: 5 });
        assert.deepEqual([...hidden.spy.puts, ...unchecked.spy.puts], [], '編輯既有群組或取消勾選都不寫');
        const newGroup = put => {
            const page = groupsPage(put);
            page.sync('user', null, 'User');
            page.dom.get('group-dispatch-pool').checked = true;
            return page;
        };
        const ok = newGroup();
        await ok.join({ groupId: 5, groupName: '網管' });
        assert.deepEqual(ok.spy.puts, [{ url: '/api/admin/groups/5/dispatch-pool', body: { inPool: true } }]);
        assert.equal(ok.spy.toasts.length, 0);
        const failed = newGroup(() => { throw new Error('寫入失敗'); });
        await failed.join({ groupId: 5, groupName: '網管' });
        assert.match(failed.spy.toasts[0].text, /「網管」已儲存.*加入派工池失敗/);
        assert.equal(failed.spy.toasts[0].tone, 'warning');
    },
    prefillFillsEmptyFieldAndMarksIt() {
        const input = element();
        assist.prefill(input, 'a@example.test');
        assert.equal(input.value, 'a@example.test');
        assert.deepEqual(input.notes.map(n => n.textContent), ['系統帶入，可修改']);
        input.type('b@example.test');
        assert.equal(input.notes.length, 0, '使用者一改就拿掉標示');
        assist.prefill(input, 'a@example.test');
        assert.equal(input.value, 'b@example.test');
    },
    prefillKeepsSavedValueAndSkipsUnknown() {
        const saved = element('old@example.test');
        assist.prefill(saved, 'a@example.test');
        assert.equal(saved.value, 'old@example.test');
        assert.equal(saved.notes.length, 0);
        const unknown = element();
        assist.prefill(unknown, null);
        assert.equal(unknown.value, '');
        assert.equal(unknown.notes.length, 0);
    },
    prefillDoesNotRefillWhatUserCleared() {
        const input = element();
        assist.prefill(input, 'x');
        input.type('');
        assist.prefill(input, 'x');
        assert.equal(input.value, '');
    },
    siteUrlKeepsSubPathAndSkipsLocalAndIp() {
        assert.equal(assist.siteUrlSuggestion(at('lf.example.com')), 'https://lf.example.com/lf');
        for (const host of ['localhost', 'app.localhost', '10.1.2.3', '127.0.0.1', '[::1]'])
            assert.equal(assist.siteUrlSuggestion(at(host)), '', host);
    },
    adBaseDnNeedsAFullyQualifiedName() {
        assert.equal(assist.adBaseDn('dc1.corp.example.com\ndc2.other.test'), 'DC=corp,DC=example,DC=com');
        assert.equal(assist.adBaseDn('ldaps://dc1.corp.local:636'), 'DC=corp,DC=local');
        for (const value of ['', 'dc1', 'corp.local', '10.1.2.3', 'fe80::1', 'dc1..local'])
            assert.equal(assist.adBaseDn(value), '', value);
    }
};

const name = process.argv[2];
if (!name) { Object.keys(cases).forEach(key => console.log(key)); process.exit(0); }
if (!cases[name]) { console.error(`未知案例：${name}`); process.exit(2); }
await cases[name]();
console.log(`PASS ${name}`);
