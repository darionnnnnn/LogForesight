/**
 * 初始設定精靈的郵件步驟：測試寄信成功且沒有任何通知觸發時代勾兩項（仍要管理員按儲存）。
 * 切出 setup.js 的 renderMailInlineForm，注入表單與 API 替身執行。
 */
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const jsRoot = path.resolve(scriptDir, '..', '..', 'LogForesight.Web', 'wwwroot', 'js', 'pages');
const setupSrc = fs.readFileSync(path.join(jsRoot, 'setup.js'), 'utf8').replaceAll('\r\n', '\n');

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

function element() {
    const listeners = {};
    let value = '';
    return {
        get value() { return value; }, set value(v) { value = String(v ?? ''); },
        checked: false, listeners,
        addEventListener: (type, h) => { (listeners[type] ??= []).push(h); },
        dispatchEvent(event) { this.dispatched = event; },
        fire: async type => { for (const h of listeners[type] ?? []) await h(); },
        setAttribute() { }, focus() { }
    };
}

function load(snapshot, testResult = { success: true, message: '測試信已寄出' }, email = 'me@example.test') {
    const elements = new Map();
    const get = id => elements.get(id) ?? elements.set(id, element()).get(id);
    const form = { querySelector: selector => get(selector.slice(1)) };
    const spy = { puts: 0, notes: [] };
    const stubs = {
        document: { getElementById: () => ({ content: { firstElementChild: { cloneNode: () => form } } }) },
        settingsSnapshot: snapshot,
        currentUser: { email },
        bindSmtpPortHint: elements => { spy.portHint = elements; },
        prefill: (input, value) => { if (!input.value && value) input.value = value; },
        api: {
            post: async () => { if (testResult instanceof Error) throw testResult; return testResult; },
            get: async () => snapshot,
            put: async () => { spy.puts++; }
        },
        withBusy: () => () => { },
        showNote: (_el, tone, text) => { if (tone) spy.notes.push({ tone, text }); },
        parseRecipients: raw => String(raw || '').split('\n').map(s => s.trim()).filter(Boolean)
    };
    const names = Object.keys(stubs);
    const render = new Function(...names, `${extract(setupSrc, 'function renderMailInlineForm')}\nreturn renderMailInlineForm;`)(...names.map(n => stubs[n]));
    render({ id: 'mail' });
    get('setup-smtp-server').value = 'smtp.example.test';
    get('setup-mail-from').value = 'a@example.test';
    const prefilledRecipients = get('setup-mail-recipients').value;
    get('setup-mail-recipients').value = 'b@example.test';
    return {
        spy,
        prefilledRecipients,
        enabled: get('setup-mail-enabled'),
        runCompleted: get('setup-mail-on-run-completed'),
        test: () => get('setup-mail-test-btn').fire('click')
    };
}

const cases = {
    async smtpPortHintBoundToThisForm() {
        const page = load({ smtpUseTls: true });
        assert.equal(page.spy.portHint.port.value, '25');
        assert.equal(page.spy.portHint.tls.checked, true, '綁定時已套用已存值');
        assert.ok(page.spy.portHint.hint && page.spy.portHint.apply);
    },
    async recipientsPrefillLoginEmailOnlyWhenEmpty() {
        assert.equal(load({}).prefilledRecipients, 'me@example.test');
        assert.equal(load({ mailRecipients: ['ops@example.test'] }).prefilledRecipients, 'ops@example.test');
        assert.equal(load({}, undefined, null).prefilledRecipients, '');
    },
    async successWithoutTriggerChecksBothAndDoesNotSave() {
        const page = load({});
        await page.test();
        assert.equal(page.enabled.checked, true);
        assert.equal(page.runCompleted.checked, true);
        assert.equal(page.enabled.dispatched?.type, 'change', '代勾也算動過表單，重畫時才不會不見');
        assert.equal(page.enabled.dispatched.bubbles, true);
        assert.equal(page.spy.puts, 0, '只代勾，不儲存');
        assert.match(page.spy.notes.at(-1).text, /儲存並繼續/);
    },
    async failureChangesNothing() {
        for (const result of [{ success: false, message: '寄送失敗' }, new Error('連不上')]) {
            const page = load({}, result);
            await page.test();
            assert.equal(page.enabled.checked, false);
            assert.equal(page.runCompleted.checked, false);
        }
    },
    async existingTriggerChangesNothing() {
        for (const key of ['mailOnRunCompleted', 'mailDailyEnabled', 'mailWeeklyEnabled', 'mailUrgentEnabled']) {
            const page = load({ [key]: true });
            await page.test();
            assert.equal(page.enabled.checked, false, key);
            assert.equal(page.runCompleted.checked, key === 'mailOnRunCompleted', key);
        }
    },
    async uncheckedAfterTestStaysUnchecked() {
        const page = load({});
        await page.test();
        page.enabled.checked = false;
        page.runCompleted.checked = false;
        await page.test();
        assert.equal(page.enabled.checked, false);
        assert.equal(page.runCompleted.checked, false);
    }
};

const name = process.argv[2];
if (!name) { Object.keys(cases).forEach(key => console.log(key)); process.exit(0); }
if (!cases[name]) { console.error(`未知案例：${name}`); process.exit(2); }
await cases[name]();
console.log(`PASS ${name}`);
