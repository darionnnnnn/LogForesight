/**
 * 規則編輯視窗的「AI 草擬說明」（pages/rule-draft.js）。直接 import production 模組與真的彈窗關閉保護，
 * 只替換 DOM、fetch 與 Bootstrap；由 RuleDraftBehaviorTests 以 `node rule-draft.behavior.mjs <案例名>` 逐案執行。
 */
import assert from 'node:assert/strict';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { installDom } from './mini-dom.mjs';

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const jsRoot = path.join(scriptDir, '..', '..', 'LogForesight.Web', 'wwwroot', 'js');

installDom();
globalThis.window = { LF_BASE: '', matchMedia: () => ({ matches: false }) };
globalThis.bootstrap.Modal = { getInstance: () => ({ hide() { } }) };

const realCreate = document.createElement;
document.createElement = tag => {
    const el = realCreate(tag);
    el.value = '';
    el.focus = () => { document.activeElement = el; };
    el.closest = selector => {
        for (let node = el; node; node = node._parent) {
            if (selector === '.modal' && node.classList.contains('modal')) return node;
        }
        return null;
    };
    return el;
};

let aiStatus = { available: true, external: false, batchBusy: false };
let draftReply = null;          // () => Promise<回應>
const requests = [];
const ok = data => ({ ok: true, status: 200, headers: { get: () => null }, json: async () => ({ success: true, data }) });
globalThis.fetch = async (url, options = {}) => {
    const u = String(url);
    requests.push({ url: u, method: options.method ?? 'GET', body: options.body, signal: options.signal });
    if (u.endsWith('/api/ai/status')) return ok(aiStatus);
    if (u.endsWith('/api/rules/ai-draft')) return draftReply();
    throw new Error(`未預期的請求：${u}`);
};

const load = file => import(pathToFileURL(path.join(jsRoot, ...file)).href);
const { attachRuleDraft } = await load(['pages', 'rule-draft.js']);
const { installModalGuard } = await load(['core', 'modal-guard.js']);

const wait = () => new Promise(resolve => setTimeout(resolve, 20));
const full = {
    plainExplanation: '磁碟讀寫出錯', impact: '資料可能毀損',
    likelyCauses: ['磁碟老化', '線材鬆脫'], nextSteps: ['備份', '更換磁碟']
};

function setup() {
    requests.length = 0;
    aiStatus = { available: true, external: false, batchBusy: false };
    draftReply = async () => ok(full);
    const node = (tag, className, parent) => {
        const el = document.createElement(tag);
        if (className) el.className = className;
        parent?.appendChild(el);
        return el;
    };
    const modal = node('div', 'modal');
    const content = node('div', 'modal-content', modal);
    const body = node('div', 'modal-body', content);
    const footer = node('div', 'modal-footer', content);
    node('button', '', footer).textContent = '儲存';
    const trigger = node('button', 'd-none', body);
    trigger.append('AI 草擬說明');
    const panel = node('div', '', body);
    const fields = Object.fromEntries(['plainExplanation', 'impact', 'likelyCauses', 'nextSteps']
        .map(key => [key, node('textarea', '', node('div', '', body))]));
    const drafts = [];
    const draft = attachRuleDraft({
        trigger, panel, fields,
        collect: () => ({ ruleId: 'custom-a' }),
        onDraft: () => drafts.push(true)
    });

    const listeners = {};
    installModalGuard({ addEventListener: (type, handler) => (listeners[type] ||= []).push(handler) });
    const fire = (type, target, extra) => {
        const event = {
            type, target, isTrusted: true, eventPhase: 1, defaultPrevented: false,
            preventDefault() { this.defaultPrevented = true; }, ...extra
        };
        for (const handler of listeners[type] || []) handler(event);
        return event;
    };
    /** 使用者按 Esc：回傳關閉是否被攔下（攔下＝頁尾出現放棄詢問） */
    const escAsks = () => {
        const key = fire('keydown', modal, { key: 'Escape' });
        const hide = fire('hide.bs.modal', modal);
        key.eventPhase = 0;
        return hide.defaultPrevented;
    };

    const text = () => panel.textContent;
    const noteOf = key => {
        const note = fields[key].nextElementSibling;
        return note.classList.contains('d-none') ? '' : note.textContent;
    };
    const buttonNamed = name => content.find(n => n.tagName === 'BUTTON' && n.textContent === name);
    const values = () => Object.fromEntries(Object.entries(fields).map(([k, f]) => [k, f.value]));
    const run = async () => { trigger.click(); await wait(); };
    return { draft, trigger, panel, fields, drafts, escAsks, text, noteOf, buttonNamed, values, run };
}

/** 回覆扣住不放，回傳放行函式 */
function hold(data = full) {
    let release;
    const gate = new Promise(resolve => { release = resolve; });
    draftReply = async () => { await gate; return ok(data); };
    return async () => { release(); await wait(); };
}

const empty = { plainExplanation: '', impact: '', likelyCauses: '', nextSteps: '' };

const cases = {
    async AI未設定時按鈕不出現() {
        const env = setup();
        aiStatus = { available: false };
        env.draft.open();
        await wait();
        assert(env.trigger.classList.contains('d-none'));
    },
    async AI可用時顯示按鈕與外部服務提示() {
        const env = setup();
        aiStatus = { available: true, external: true, batchBusy: true };
        env.draft.open();
        await wait();
        assert(!env.trigger.classList.contains('d-none'));
        assert(env.text().includes('內容會送至外部 AI 服務'));
        assert(env.text().includes('AI 分析排程執行中'));
    },
    async 空欄直接填入且清單一行一項() {
        const env = setup();
        env.draft.open();
        assert.equal(env.escAsks(), false, '還沒草擬時關閉不詢問');
        await env.run();
        assert.equal(env.fields.plainExplanation.value, '磁碟讀寫出錯');
        assert.equal(env.fields.likelyCauses.value, '磁碟老化\n線材鬆脫');
        assert.equal(env.fields.nextSteps.value, '備份\n更換磁碟');
        assert(env.text().includes('以下由 AI 草擬，請核對後再儲存'));
        assert.equal(env.drafts.length, 1);
        assert.equal(document.activeElement, env.trigger, '等待中焦點在「放棄」，它藏起來前先還給按鈕');
        assert.deepEqual(requests.filter(r => r.method !== 'GET').map(r => r.url), ['/api/rules/ai-draft'], '草擬不儲存規則');
    },
    async 草稿填入後按Esc會詢問() {
        const env = setup();
        env.draft.open();
        await env.run();
        assert.equal(env.escAsks(), true);
    },
    async 已有內容沒確認前不變_覆蓋後才換() {
        const env = setup();
        env.draft.open();
        env.fields.plainExplanation.value = '我自己寫的';
        await env.run();
        assert.equal(env.fields.plainExplanation.value, '我自己寫的');
        assert.equal(env.fields.impact.value, '資料可能毀損', '空欄照填');
        assert(env.text().includes('「白話說明」已有內容'));
        assert(env.noteOf('plainExplanation').includes('磁碟讀寫出錯'), '確認前看得到草稿');
        env.buttonNamed('覆蓋').click();
        assert.equal(env.fields.plainExplanation.value, '磁碟讀寫出錯');
        assert.equal(env.noteOf('plainExplanation'), '');
        assert(env.text().includes('以下由 AI 草擬'));
    },
    async 保留原內容() {
        const env = setup();
        env.draft.open();
        for (const field of Object.values(env.fields)) field.value = '原本';
        await env.run();
        assert.equal(env.escAsks(), false, '一欄都沒填入就不算編輯');
        env.buttonNamed('保留原內容').click();
        assert.deepEqual(env.values(), { plainExplanation: '原本', impact: '原本', likelyCauses: '原本', nextSteps: '原本' });
        assert.equal(env.buttonNamed('覆蓋'), null);
        assert.equal(env.noteOf('impact'), '');
    },
    async 確認前自己改過的欄位不被覆蓋() {
        const env = setup();
        env.draft.open();
        for (const field of Object.values(env.fields)) field.value = '原本';
        await env.run();
        env.fields.impact.value = '我剛改的';
        env.fields.impact.dispatch('input');
        assert(!env.text().includes('「不處理的影響」') && env.text().includes('「白話說明」'), '提問只剩還沒動過的欄位');
        assert(env.noteOf('impact').includes('資料可能毀損'), '草稿留著給人對照');
        env.buttonNamed('覆蓋').click();
        assert.equal(env.fields.impact.value, '我剛改的');
        assert.equal(env.fields.plainExplanation.value, '磁碟讀寫出錯');

        for (const key of Object.keys(env.fields)) env.fields[key].value = '原本';
        await env.run();
        for (const field of Object.values(env.fields)) field.dispatch('input');
        assert.equal(env.buttonNamed('覆蓋'), null, '每一欄都自己改過就不再問');
    },
    async AI全部沒把握時照實說() {
        const env = setup();
        env.draft.open();
        for (const field of Object.values(env.fields)) field.value = '原本';
        draftReply = async () => ok({ plainExplanation: '', impact: '', likelyCauses: [], nextSteps: [] });
        await env.run();
        assert(env.text().includes('AI 沒有把握，沒有填入任何欄位'));
        draftReply = async () => ok({ plainExplanation: '原本', impact: '', likelyCauses: ['原本'], nextSteps: [] });
        await env.run();
        assert(env.text().includes('AI 的草稿與目前內容相同'));
    },
    async 覆蓋後按Esc會詢問() {
        const env = setup();
        env.draft.open();
        for (const field of Object.values(env.fields)) field.value = '原本';
        await env.run();
        env.buttonNamed('覆蓋').click();
        assert.equal(env.escAsks(), true);
    },
    async 只回兩欄時另兩欄有提示() {
        const env = setup();
        env.draft.open();
        draftReply = async () => ok({ plainExplanation: '說明', impact: '', likelyCauses: ['原因'], nextSteps: [] });
        await env.run();
        assert.equal(env.noteOf('impact'), 'AI 沒有把握，請自行填寫');
        assert.equal(env.noteOf('nextSteps'), 'AI 沒有把握，請自行填寫');
        assert.equal(env.noteOf('plainExplanation'), '');
        assert.equal(env.noteOf('likelyCauses'), '');
        env.fields.impact.value = '自己填';
        env.fields.impact.dispatch('input');
        assert.equal(env.noteOf('impact'), '', '開始自行填寫後提示收掉');
    },
    async 關閉後晚到的回覆不填入() {
        const env = setup();
        env.draft.open();
        const release = hold();
        env.trigger.click();
        env.draft.close();
        await release();
        assert.deepEqual(env.values(), empty);
        assert.equal(env.text(), '');
        assert.equal(env.drafts.length, 0);
    },
    async 換一條規則後晚到的回覆不填入() {
        const env = setup();
        env.draft.open();
        const release = hold();
        env.trigger.click();
        env.draft.open();
        await release();
        assert.deepEqual(env.values(), empty);
        assert(!env.text().includes('AI 草擬，請核對'));
        assert.equal(env.trigger.disabled, false);
        assert.equal(env.trigger.textContent, 'AI 草擬說明');
    },
    async 放棄後回覆不填入() {
        const env = setup();
        env.draft.open();
        const release = hold();
        env.trigger.click();
        assert.equal(env.trigger.disabled, true);
        assert.equal(document.activeElement, env.buttonNamed('放棄'), '等待中焦點留在視窗裡，Esc 才有作用');
        const draftSignal = () => requests.findLast(r => r.method === 'POST').signal;
        env.buttonNamed('放棄').click();
        assert.equal(draftSignal().aborted, true, '連線一併中斷，伺服器才會停下來');
        await release();
        assert.deepEqual(env.values(), empty);
        assert.equal(env.trigger.disabled, false);
        assert.equal(document.activeElement, env.trigger, '「放棄」藏起來後焦點回到按鈕');
        hold();
        env.trigger.click();
        assert.equal(draftSignal().aborted, false);
        env.draft.close();
        assert.equal(draftSignal().aborted, true, '關閉視窗也一樣');
    },
    async 重開不殘留提示() {
        const env = setup();
        env.draft.open();
        env.fields.plainExplanation.value = '原本';
        draftReply = async () => ok({ plainExplanation: '草稿', impact: '', likelyCauses: ['原因'], nextSteps: [] });
        await env.run();
        env.draft.close();
        env.draft.open();
        await wait();
        for (const key of Object.keys(env.fields)) assert.equal(env.noteOf(key), '', key);
        assert.equal(env.text(), '');
        assert.equal(env.buttonNamed('覆蓋'), null);
    },
    async 失敗就地說明且表單不變() {
        const env = setup();
        env.draft.open();
        env.fields.impact.value = '原本';
        for (const reply of [
            async () => ok({ failed: true }),
            async () => ok({ unavailable: true }),
            async () => { throw new TypeError('network'); }
        ]) {
            draftReply = reply;
            await env.run();
            assert(env.text().includes('AI 目前無法回應，請稍後再試'));
            assert.equal(env.trigger.disabled, false);
        }
        draftReply = async () => ({
            ok: false, status: 429, headers: { get: () => null },
            json: async () => ({ success: false, error: { code: 'rate_limited', message: 'AI 使用太頻繁，請約 9 秒後再試' } })
        });
        await env.run();
        assert(env.text().includes('請約 9 秒後再試'));
        assert.deepEqual(env.values(), { ...empty, impact: '原本' });
        assert.equal(env.escAsks(), false);
    }
};

const name = process.argv[2];
if (!name) { console.log(Object.keys(cases).join('\n')); process.exit(0); }
assert(cases[name], `未知案例：${name}`);
await cases[name]();
console.log(`PASS ${name}`);
process.exit(0);
