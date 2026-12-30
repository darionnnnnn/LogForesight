/**
 * 代為結案對話框與處理人回覆表單的「後果說明」行為測試（第 76-2 輪 B5-a／B5-b）。
 *
 * 實際執行 production 的 openAdminCloseModal（pages/work-order-detail.js）與
 * openWorkOrderReplyModal（pages/issue-status-reply.js），狀態目錄、statusNote、button 也用 production 版；
 * 只替換 api／toast／showDetailModal／attachNoteEditor 等邊界。
 */
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { installDom } from './mini-dom.mjs';
import { loadElements, loadButton, motion } from './load-elements.mjs';
import { loadReplyModule, openReply, fire } from './load-reply-modal.mjs';
import { sendingGuard, apiError } from './sending-guard.mjs';

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const jsRoot = path.resolve(scriptDir, '..', '..', 'LogForesight.Web', 'wwwroot', 'js');
const read = (...p) => fs.readFileSync(path.join(jsRoot, ...p), 'utf8').replaceAll('\r\n', '\n').replace(/^﻿+/, '');
const catalog = await import(pathToFileURL(path.join(jsRoot, 'core', 'handling-statuses.js')).href);
const { mailNotifyText } = await import(pathToFileURL(path.join(jsRoot, 'core', 'mail-notify.js')).href);
const { exclusive } = await import(pathToFileURL(path.join(jsRoot, 'core', 'async-guards.js')).href);
const NEUTRAL = '依「交辦單通知」設定而定';

function extract(source, declaration) {
    const start = source.indexOf(declaration);
    assert(start >= 0, `找不到 production 函式：${declaration}`);
    const open = source.indexOf('{', source.indexOf(')', start));
    let depth = 0;
    for (let i = open; i < source.length; i++) {
        if (source[i] === '{') depth++;
        else if (source[i] === '}' && --depth === 0) return source.slice(start, i + 1);
    }
    throw new Error(`production 函式未閉合：${declaration}`);
}

function extractLine(source, startsWith) {
    const line = source.split('\n').find(l => l.startsWith(startsWith));
    assert(line, `找不到 production 敘述：${startsWith}`);
    return line;
}

function deferred() {
    let resolve;
    const promise = new Promise(r => { resolve = r; });
    return { promise, resolve };
}

function makeEnv() {
    const dom = installDom();
    const originalCreate = document.createElement;
    document.createElement = tag => {
        const el = originalCreate(tag);
        if (tag === 'textarea' || tag === 'input') el.value = '';
        return el;
    };
    const { statusNote } = loadElements(dom);
    const button = loadButton(dom);
    const shown = [];
    const element = { dataset: {} };
    const closed = { count: 0 };
    const showDetailModal = ({ title, body, actions = [] }) => { shown.push({ title, body, actions }); return { close() { closed.count++; }, element }; };
    const posts = [];
    const toasts = [];
    const guard = sendingGuard((m, t, delay) => toasts.push({ m, t, delay }));
    return { dom, statusNote, button, shown, showDetailModal, posts, toasts, element, closed, guard };
}

const all = node => { const out = []; const walk = n => { out.push(n); n.children.forEach(walk); }; walk(node); return out; };
const byId = (root, id) => all(root).find(n => n.id === id) ?? null;
const hidden = n => n.classList.contains('d-none');
const textOf = node => node.textContent;
const notes = root => all(root).filter(n => n.classList?.contains('lf-status-note'));

function buildMuteModal(settings, gate) {
    const env = makeEnv();
    const source = read('pages', 'issue-mute-modal.js');
    const fn = [
        extractLine(source, 'export const MUTE_UNKNOWN_TEXT = ').replace(/^export /, ''),
        extract(source, 'function muteEndDate('), extract(source, 'function muteRangeText('), extract(source, 'function dateOnly('), extract(source, 'async function loadActiveOrders('),
        extract(source, 'async function loadCurrentMute('), extract(source, 'async function buildIssueMuteModal('),
        extractLine(source, 'export const openIssueMuteModal = ').replace(/^export /, '')
    ].join('\n');
    const api = { get: async url => (url === '/api/admin/issue-owners' ? [] : { total: 1, items: [{ counts: { active: 2 } }] }), put: async (url, body, options) => { env.posts.push({ url, body, options }); return env.send ? env.send() : {}; } };
    const user = { capabilities: ['Assign', 'Handle'] };
    const run = new Function('api', 'getCurrentUser', 'hasCapability', 'getDisplaySettings', 'button', 'statusNote', 'showDetailModal', 'toast', 'withBusy',
        'formatDateTime', 'toLocalDateString', 'mailNotifyText', 'exclusive', 'DURATION_OPTIONS', 'MIN_DAYS', 'MAX_DAYS', 'DEFAULT_CUSTOM_DAYS', 'reveal', 'holdOpening', 'reportSaveFailure',
        `${fn}\nreturn openIssueMuteModal;`)(
        api, async () => user, () => true,
        async () => { if (gate) await gate.promise; return settings; },
        env.button, env.statusNote, env.showDetailModal, (...args) => env.toast?.(...args), () => () => { },
        v => String(v), () => '2026-01-01', mailNotifyText, exclusive,
        [{ label: '1 天', days: 1 }, { label: '1 週', days: 7 }, { label: '自訂', days: null }], 1, 365, 30, motion.reveal,
        env.guard.holdOpening, env.guard.reportSaveFailure);
    return { env, run };
}

/** 送出後由案例決定何時失敗 */
function rejectable() {
    let reject;
    const promise = new Promise((_, r) => { reject = r; });
    return { promise, reject };
}
function assertNamedFailure(env, name) {
    assert.equal(env.posts.at(-1).options?.silent, true, '否則同一次失敗跳兩則');
    assert.equal(env.closed.count, 0, '使用者已經關掉，不能再關一次');
    const toast = env.toasts.at(-1);
    assert.ok(toast?.m.includes(name) && toast.m.includes('伺服器忙碌'), JSON.stringify(env.toasts));
    assert.equal(toast.delay, 0);
}

// ── 代為結案對話框 ───────────────────────────────────────────────
const realWithBusy = new Function(`${extract(read('core', 'ui.js'), 'export function withBusy(').replace(/^export /, '')}\nreturn withBusy;`)();
const scopeCountText = new Function(`${extract(read('core', 'format.js'), 'export function scopeCountText(').replace(/^export /, '')}\nreturn scopeCountText;`)();
function loadAdminClose(env, { settings, currentDetail, getDisplaySettings, selectedCaseIds }) {
    const source = read('pages', 'work-order-detail.js');
    const fn = extract(source, 'async function buildAdminCloseModal(');
    const wiring = extractLine(source, 'const openAdminCloseModal = ');
    const blockTargetText = extract(source, 'function blockTargetText(');
    // 範圍選項的組法在 work-order-reference.js（production 版）；勾選的案件由呼叫端以 selectedCaseIds（Map）帶入
    const reference = read('pages', 'work-order-reference.js');
    const scopeFns = `${extract(reference, 'export function adminCloseScopeOptions(').replace(/^export /, '')}\n${extract(reference, 'export function defaultAdminCloseScope(').replace(/^export /, '')}`;
    const api = { post: async (url, payload, options) => { env.posts.push({ url, payload, options }); return env.send ? env.send() : { closedCases: 1 }; } };
    return new Function('button', 'statusNote', 'statusesWhere', 'isNoFixClosure', 'showDetailModal', 'api', 'toast', 'withBusy',
        'currentDetail', 'workOrderId', 'reloadAll', 'getDisplaySettings', 'mailNotifyText', 'exclusive', 'selectedCaseIds', 'scopeCountText', 'distinctHosts', 'holdOpening', 'reportSaveFailure',
        `${scopeFns}\n${blockTargetText}\n${fn}\n${wiring}\nreturn openAdminCloseModal;`)(
        env.button, env.statusNote, catalog.statusesWhere, catalog.isNoFixClosure, env.showDetailModal, api,
        (m, t) => env.toasts.push({ m, t }), realWithBusy, currentDetail, 7, async () => { },
        getDisplaySettings ?? (async () => settings), mailNotifyText, exclusive, selectedCaseIds ?? new Map(), scopeCountText,
        members => new Set(members.map(m => m?.hostName)).size,
        env.guard.holdOpening, env.guard.reportSaveFailure);
}

async function openAdminClose(activeCount = 3, onDisabled = 0, { mail = true, issueSource = 'Security', settings, escalatedCaseIds, selectedCaseIds } = {}) {
    const env = makeEnv();
    const detail = { source: issueSource, counts: { active: activeCount, activeOnDisabledHosts: onDisabled }, replyableHosts: activeCount + onDisabled, escalatedCaseIds };
    const run = loadAdminClose(env, { settings: settings ?? { mailWorkOrdersEnabled: mail }, currentDetail: detail, selectedCaseIds });
    await run();
    const body = env.shown[0].body;
    const form = body.children[0];
    const block = byId(body, 'wo-close-block');
    return {
        env, body, form, block,
        select: byId(body, 'wo-close-status'),
        blockWrap: block._parent,
        reason: byId(body, 'wo-close-reason'),
        consequence: byId(body, 'wo-close-consequence'),
        submit: env.shown[0].actions.find(n => n.type === 'submit'),
        pick(value) { this.select.value = value; this.select.dispatch('change'); },
        write(text) { this.reason.value = text; this.reason.dispatch('input'); },
        tick() { this.block.dispatch('change'); },
        async send() { await form.listeners.submit[0]({ preventDefault() { } }); }
    };
}

// ── 交辦單詳情動作列（renderActions）─────────────────────────────
function loadActions({ counts, settings = { mailWorkOrdersEnabled: true } }) {
    const env = makeEnv();
    const source = read('pages', 'work-order-detail.js');
    const fn = extract(source, 'function renderActions(');
    const optional = extract(source, 'function blockTargetText(');
    const actionsContainer = document.createElement('div');
    const memberStatusSelect = { value: '' };
    const opened = [];
    const confirms = [];
    const api = {
        get: async url => (url.includes('/members?') ? { items: [{ caseId: 55, hostName: 'HOST-D' }] } : {}),
        post: async () => ({})
    };
    const detail = {
        viewerCanReply: true, viewerCanAssign: true, closedAt: null, handlerId: 1, source: 'Security',
        counts: { total: 1, ...counts },
        replyableHosts: (counts.active ?? 0) + (counts.activeOnDisabledHosts ?? 0)
    };
    const run = new Function('actionsContainer', 'button', 'toast', 'memberStatusSelect', 'selectedCaseIds', 'guardLoad', 'loadMembersOnly', 'membersContainer',
        'api', 'workOrderId', 'openMemberReply', 'hasCapability', 'openSelectHandlerModal', 'loadedMemberHosts', 'reloadAll', 'confirmActionWithReason', 'withBusy',
        'getDisplaySettings', 'mailNotifyText', 'replyableCount', 'appUrl', 'location', 'openAdminCloseModal', 'undoCloseButton', 'scopeCountText', 'exclusive',
        `let memberPage = 1;\n${optional}\n${fn}\nreturn renderActions;`)(
        actionsContainer, env.button, (m, t) => env.toasts.push({ m, t }), memberStatusSelect, new Set(), async (_c, f) => f(), async () => { },
        { scrollIntoView() { } }, api, 7, (caseIds, targetText) => opened.push({ caseIds, targetText }), () => true, () => { }, new Map(), async () => { },
        async options => { confirms.push(options); return null; }, () => () => { }, async () => settings, mailNotifyText, catalog.replyableCount, p => p, {}, async () => { }, () => null,
        (hosts, cases) => hosts === cases ? `${hosts} 台` : `${hosts} 台、${cases} 件`, f => f);
    run(detail, {});
    return {
        env, opened, confirms, memberStatusSelect, toasts: env.toasts,
        async click(label) {
            const btn = all(actionsContainer).find(n => n.tagName === 'BUTTON' && n.textContent.includes(label));
            assert.ok(btn, `找不到按鈕：${label}`);
            await btn.listeners.click[0]();
        }
    };
}

const cases = {
    // B5-a：打開時沒有預選、確認鈕停用
    async adminCloseOpensWithoutPreselection() {
        const m = await openAdminClose();
        assert.equal(m.select.value, '', '結案狀態不預選');
        assert.equal(m.submit.disabled, true, '未選狀態、未填原因時確認鈕停用');
        m.write('原因');
        assert.equal(m.submit.disabled, true, '只填原因不選狀態仍停用');
        m.pick('resolved');
        assert.equal(m.submit.disabled, false, '選了狀態又填了原因才可按');
        m.write('   ');
        assert.equal(m.submit.disabled, true, '原因只有空白視為未填');
    },
    // B5-a：勾選框只在不處理類出現、預設不勾、改選已處理時清掉
    async adminCloseBlockCheckboxOnlyForNoFix() {
        const m = await openAdminClose();
        assert.equal(hidden(m.blockWrap), true, '未選狀態時不出現');
        m.pick('resolved');
        assert.equal(hidden(m.blockWrap), true, '已處理不出現');
        for (const status of ['wont_fix', 'false_positive', 'known_noise']) {
            m.pick(status);
            assert.equal(hidden(m.blockWrap), false, `${status} 要出現勾選框`);
            assert.equal(m.block.checked, false, '預設不勾');
            m.block.checked = true;
            m.tick();
            m.pick('resolved');
            assert.equal(m.block.checked, false, '改選已處理後值清掉');
        }
        m.pick('wont_fix');
        assert.equal(m.block.checked, false, '再選回不處理也不會殘留舊值');
        assert.ok(textOf(m.blockWrap).includes('之後不再自動派工'));
    },
    // B5-a：後果說明三件事都看得到、確認鈕寫出台數
    async adminCloseExplainsConsequences() {
        const m = await openAdminClose(5);
        m.pick('wont_fix');
        const text = notes(m.consequence).map(textOf).join('｜');
        assert.ok(text.includes('結案通知'), '通知開啟時說處理人會收到結案通知');
        assert.ok(text.includes('重新派工'), '不勾時問題再出現會重新派工');
        assert.ok(text.includes('勾選') && text.includes('靜音'), '可以勾選或改用靜音');
        assert.ok(notes(m.consequence).some(n => n.classList.contains('lf-status-note--warning')), '後果用 warning 型提示');
        m.block.checked = true;
        m.tick();
        assert.ok(!notes(m.consequence).map(textOf).join('').includes('會重新派工'), '勾選後不再說會重新派工');
        m.pick('resolved');
        assert.ok(!notes(m.consequence).some(n => n.classList.contains('lf-status-note--warning')), '已處理沒有警示');
        assert.ok(notes(m.consequence).map(textOf).join('').includes('結案通知'), '已處理也要說處理人會收到通知');
        assert.ok(textOf(m.submit).includes('代為結案 5 台'), `確認鈕要含台數：${textOf(m.submit)}`);
    },
    // 單上只剩停用主機的進行中成員：後端仍會結案它們，按鈕台數不能是 0，後果說明帶出停用台數
    async adminCloseCountsMembersOnDisabledHosts() {
        const m = await openAdminClose(0, 2);
        assert.ok(textOf(m.submit).includes('代為結案 2 台'), `只剩停用主機時台數不是 0：${textOf(m.submit)}`);
        m.pick('resolved');
        assert.ok(notes(m.consequence).map(textOf).join('').includes('含已停用主機上的 2 件'));
        const mixed = await openAdminClose(3, 1);
        assert.ok(textOf(mixed.submit).includes('代為結案 4 台'));
        const none = await openAdminClose(3, 0);
        none.pick('resolved');
        assert.ok(!notes(none.consequence).map(textOf).join('').includes('已停用主機'));
    },
    // 續掛已停止的提示帶停止日期；沒有日期就不寫括號
    async continuationStopNoteShowsDate() {
        const env = makeEnv();
        const fn = extract(read('pages', 'work-order-detail.js'), 'function continuationStopNote(');
        const run = new Function('statusNote', 'formatDate', 'viewerIsAdminLike', `${fn}\nreturn continuationStopNote;`)(env.statusNote, v => `D:${v}`, () => true);
        const withDate = run({ continuationStopped: true, continuationStoppedLabel: '處理人停用', continuationStoppedAt: '2026-11-03T02:00:00' });
        assert.ok(textOf(withDate).includes('續掛已停止（D:2026-11-03T02:00:00）：處理人停用'), textOf(withDate));
        const without = run({ continuationStopped: true, continuationStoppedLabel: '處理人停用', continuationStoppedAt: null });
        assert.ok(textOf(without).includes('續掛已停止：處理人停用'));
        assert.equal(run({ continuationStopped: false }), null);
    },
    // 結案通知依「交辦單通知」切換：關閉時不承諾信會寄出，改請自行告知（與退回、取消同句型）
    async adminCloseNotifyTextFollowsMailSetting() {
        const on = await openAdminClose(3, 0, { mail: true });
        on.pick('resolved');
        const onText = notes(on.consequence).map(textOf).join('');
        assert.ok(onText.includes('下一封交辦摘要收到結案通知'), onText);
        assert.ok(!onText.includes('未啟用'));
        const off = await openAdminClose(3, 0, { mail: false });
        off.pick('resolved');
        const offText = notes(off.consequence).map(textOf).join('');
        assert.ok(offText.includes('目前未啟用交辦單通知，請自行告知處理人'), offText);
        assert.ok(!offText.includes('會在下一封'), '關閉時不可承諾會寄信');
    },
    // 多問題單（沒有單一來源）的勾選框不指稱「這個問題」
    async adminCloseCheckboxWordingForMultiIssueOrder() {
        const single = await openAdminClose(3, 0, { issueSource: 'Security' });
        assert.ok(textOf(single.blockWrap).includes('這 3 台主機的這個問題之後不再自動派工'), textOf(single.blockWrap));
        const multi = await openAdminClose(3, 0, { issueSource: null });
        const text = textOf(multi.blockWrap);
        assert.ok(text.includes('這 3 台主機上的問題之後不再自動派工'), text);
        assert.ok(!text.includes('這個問題'));
        multi.pick('wont_fix');
        const consequence = notes(multi.consequence).map(textOf).join('｜');
        assert.ok(consequence.includes('這 3 台主機上的問題之後再出現時會重新派工') && !consequence.includes('這個問題'), consequence);
        const one = await openAdminClose(1, 0, { issueSource: null });
        assert.ok(textOf(one.blockWrap).includes('這台主機上的問題之後不再自動派工'));
    },
    // 後果說明與勾選框指稱同一個對象（單台／多台、單一問題／多問題）：不寫死「這台主機的這個問題」
    async adminCloseConsequenceNamesSameTargetAsCheckbox() {
        const consequenceOf = m => notes(m.consequence).map(textOf).join('｜');
        const single = await openAdminClose(3, 0, { issueSource: 'Security' });
        single.pick('wont_fix');
        assert.ok(consequenceOf(single).includes('未勾選：這 3 台主機的這個問題之後再出現時會重新派工'), consequenceOf(single));
        single.block.checked = true;
        single.tick();
        assert.ok(consequenceOf(single).includes('已勾選：這 3 台主機的這個問題之後不會再自動派工'), consequenceOf(single));

        const multi = await openAdminClose(3, 0, { issueSource: null });
        multi.pick('wont_fix');
        assert.ok(consequenceOf(multi).includes('未勾選：這 3 台主機上的問題之後再出現時會重新派工'), consequenceOf(multi));
        multi.block.checked = true;
        multi.tick();
        const checked = consequenceOf(multi);
        assert.ok(checked.includes('已勾選：這 3 台主機上的問題之後不會再自動派工'), checked);
        assert.ok(!checked.includes('這個問題'), '多問題單不指稱「這個問題」');

        const one = await openAdminClose(1, 0, { issueSource: null });
        one.pick('wont_fix');
        assert.ok(consequenceOf(one).includes('未勾選：這台主機上的問題之後再出現時會重新派工'), consequenceOf(one));
        one.block.checked = true;
        one.tick();
        assert.ok(consequenceOf(one).includes('已勾選：這台主機上的問題之後不會再自動派工'), consequenceOf(one));
        // 台數含停用主機：後果說明與勾選框同一個台數
        const disabled = await openAdminClose(1, 2, { issueSource: 'Security' });
        disabled.pick('wont_fix');
        assert.ok(consequenceOf(disabled).includes('未勾選：這 3 台主機的這個問題'), consequenceOf(disabled));
        assert.ok(textOf(disabled.blockWrap).includes('這 3 台主機的這個問題'));
    },
    // 設定讀不到（沒有 mailWorkOrdersEnabled）：中性句，不說「未啟用」、也不承諾會收到
    async adminCloseUnknownMailSettingUsesNeutralText() {
        const m = await openAdminClose(3, 0, { settings: { visibleDayRiskLevels: ['高'] } });
        m.pick('resolved');
        const text = notes(m.consequence).map(textOf).join('');
        assert.ok(text.includes(NEUTRAL), text);
        assert.ok(!text.includes('未啟用'), '讀不到設定不可說未啟用');
        assert.ok(!text.includes('會在下一封'), '讀不到設定不可承諾會寄信');
    },
    // 設定請求回來前再按一次：只開一個對話框；開完之後可以再開
    async adminCloseIgnoresRepeatTriggerWhileLoading() {
        const env = makeEnv();
        const gate = deferred();
        let settingsCalls = 0;
        const run = loadAdminClose(env, {
            currentDetail: { source: 'Security', counts: { active: 2, activeOnDisabledHosts: 0 } },
            getDisplaySettings: async () => { settingsCalls++; await gate.promise; return { mailWorkOrdersEnabled: true }; }
        });
        const first = run();
        const second = run();
        gate.resolve();
        await Promise.all([first, second]);
        assert.equal(env.shown.length, 1, '等待期間的重複觸發要被忽略');
        assert.equal(settingsCalls, 1);
        await run();
        assert.equal(env.shown.length, 2, '第一個開完後可以再開');
    },
    // B5-a：送出請求帶 blockRedispatch
    // 範圍（第 81 輪批次 T）：有上報成員時預設「只有上報中的」、只送這些案件；選回「全部進行中」不帶案件清單
    async adminCloseScopeDefaultsToEscalatedAndSendsCaseIds() {
        const dlg = await openAdminClose(60, 0, { escalatedCaseIds: ['e1', 'e2'] });
        const radios = all(dlg.body).filter(n => n.tagName === 'INPUT' && n.type === 'radio');
        assert.deepEqual(radios.map(r => r.value), ['all', 'escalated']);
        assert.deepEqual(radios.map(r => r.checked), [false, true], '預設選「只有上報中的」');
        assert(textOf(dlg.submit).includes('代為結案 2 件'), textOf(dlg.submit));
        assert(!hidden(radios[0]._parent._parent), '有範圍可選時範圍區塊顯示');

        dlg.pick('wont_fix');
        dlg.write('不處理');
        await dlg.send();
        assert.deepEqual(dlg.env.posts[0].payload, { status: 'wont_fix', reason: '不處理', blockRedispatch: false, caseIds: ['e1', 'e2'] });

        // 改選全部：按鈕台數與請求都回到整張單（不帶 caseIds）
        const all2 = await openAdminClose(60, 0, { escalatedCaseIds: ['e1', 'e2'] });
        const allRadio = all(all2.body).find(n => n.tagName === 'INPUT' && n.type === 'radio' && n.value === 'all');
        allRadio.checked = true;
        allRadio.dispatch('change');
        assert(textOf(all2.submit).includes('代為結案 60 台'), textOf(all2.submit));
        all2.pick('resolved');
        all2.write('全部處理完');
        await all2.send();
        assert.equal('caseIds' in all2.env.posts[0].payload, false, '全部進行中＝不帶案件清單');
    },
    async adminCloseScopeSelectedMembersAndNoExtraScope() {
        const picked = new Map([['s1', {}], ['s2', {}], ['s3', {}]]);
        const dlg = await openAdminClose(60, 0, { selectedCaseIds: picked });
        const radios = all(dlg.body).filter(n => n.tagName === 'INPUT' && n.type === 'radio');
        assert.deepEqual(radios.map(r => [r.value, r.checked]), [['all', true], ['selected', false]], '只有勾選、沒有上報成員：預設全部');
        radios[1].checked = true;
        radios[1].dispatch('change');
        dlg.pick('resolved');
        dlg.write('勾選的處理完');
        await dlg.send();
        assert.deepEqual(dlg.env.posts[0].payload.caseIds, ['s1', 's2', 's3']);

        const plain = await openAdminClose(60, 0);
        const group = all(plain.body).find(n => n.tagName === 'FIELDSET');
        assert(hidden(group), '沒有上報成員也沒有勾選時不顯示範圍選項');
        assert(textOf(plain.submit).includes('代為結案 60 台'));
    },
    async adminCloseSendsBlockRedispatch() {
        const checked = await openAdminClose();
        checked.pick('false_positive');
        checked.block.checked = true;
        checked.tick();
        checked.write('誤報');
        await checked.send();
        assert.equal(checked.env.posts.length, 1);
        assert.equal(checked.env.posts[0].url, '/api/work-orders/7/admin-close');
        assert.deepEqual(checked.env.posts[0].payload, { status: 'false_positive', reason: '誤報', blockRedispatch: true });

        const unchecked = await openAdminClose();
        unchecked.pick('wont_fix');
        unchecked.write('不處理');
        await unchecked.send();
        assert.equal(unchecked.env.posts[0].payload.blockRedispatch, false);

        const resolved = await openAdminClose();
        resolved.pick('wont_fix');
        resolved.block.checked = true;
        resolved.tick();
        resolved.pick('resolved');
        resolved.write('已修好');
        await resolved.send();
        assert.equal(resolved.env.posts[0].payload.blockRedispatch, false, '改選已處理後不帶停派');
    },
    // 未選狀態硬送（例如 Enter 鍵）也不會打出請求
    async adminCloseRefusesWithoutStatus() {
        const m = await openAdminClose();
        m.write('原因');
        await m.send();
        assert.equal(m.env.posts.length, 0);
    },

    // 「回覆這張單」台數含停用主機：只剩停用主機上的一台時直接開回覆；一啟用加一停用要走多台的勾選流程
    async actionsReplyCountsMembersOnDisabledHosts() {
        const run = async counts => {
            const h = loadActions({ counts });
            await h.click('回覆這張單');
            return h;
        };
        const onlyDisabled = await run({ active: 0, activeOnDisabledHosts: 1 });
        assert.deepEqual(onlyDisabled.opened, [{ caseIds: [55], targetText: '主機 HOST-D' }], '只剩停用主機的一台要開單台回覆');
        assert.ok(!onlyDisabled.toasts.some(t => t.m.includes('已沒有進行中')), '不可被擋成沒有進行中的主機');

        // 一啟用加一停用：合計 2 台，一律開整單彈窗（caseIds 為空），不再只捲到成員表
        const mixed = await run({ active: 1, activeOnDisabledHosts: 1 });
        assert.deepEqual(mixed.opened, [{ caseIds: [], targetText: '全部進行中主機（2 台）' }], '兩台合計要開整單彈窗');
        assert.equal(mixed.toasts.length, 0);

        const single = await run({ active: 1, activeOnDisabledHosts: 0 });
        assert.equal(single.opened.length, 1);

        const none = await run({ active: 0, activeOnDisabledHosts: 0 });
        assert.equal(none.opened.length, 0);
        assert.deepEqual(none.toasts.map(t => t.m), ['這張單已沒有進行中的主機']);
    },
    // 退回處理人、取消交辦：設定三態各說各的話；讀不到不說「未啟用」
    async actionsNotifyTextFollowsMailSettingThreeStates() {
        for (const [label, expectOn] of [['退回處理人', '下一封交辦摘要收到退回通知'], ['取消交辦', '下一封交辦摘要收到取消通知']]) {
            const on = loadActions({ counts: { active: 1, escalated: 1 }, settings: { mailWorkOrdersEnabled: true } });
            await on.click(label);
            assert.ok(on.confirms[0].message.includes(expectOn), on.confirms[0].message);
            const off = loadActions({ counts: { active: 1, escalated: 1 }, settings: { mailWorkOrdersEnabled: false } });
            await off.click(label);
            assert.ok(off.confirms[0].message.includes('目前未啟用交辦通知，請自行告知處理人'), off.confirms[0].message);
            const unknown = loadActions({ counts: { active: 1, escalated: 1 }, settings: { visibleDayRiskLevels: ['高'] } });
            await unknown.click(label);
            const message = unknown.confirms[0].message;
            assert.ok(message.includes(NEUTRAL), message);
            assert.ok(!message.includes('未啟用') && !message.includes('下一封'), `${label}：讀不到設定不可承諾也不可否認：${message}`);
        }
    },
    // 解除靜音：三態
    async clearMuteNotifyTextFollowsMailSettingThreeStates() {
        const source = read('core', 'ui.js');
        const fn = extract(source, 'export async function confirmAndClearMute(').replace(/^export /, '');
        const run = async settings => {
            const messages = [];
            const f = new Function('getDisplaySettings', 'mailNotifyText', 'confirmAction', 'api', 'toast', `${fn}\nreturn confirmAndClearMute;`)(
                async () => settings, mailNotifyText, async ({ message }) => { messages.push(message); return false; }, {}, () => { });
            await f({ sourceName: 'S', eventId: 1 });
            return messages[0];
        };
        const on = await run({ mailWorkOrdersEnabled: true });
        assert.ok(on.includes('下一封交辦摘要收到恢復通知'), on);
        const off = await run({ mailWorkOrdersEnabled: false });
        assert.ok(off.includes('目前未啟用交辦單通知'), off);
        const unknown = await run({ visibleDayRiskLevels: ['高'] });
        assert.ok(unknown.includes(NEUTRAL), unknown);
        assert.ok(!unknown.includes('未啟用') && !unknown.includes('下一封'), unknown);
    },
    // F16-2：時長按鈕下方寫明迄日與「含今天共 N 天」；自訂天數不合法時改提示範圍
    async muteRangeHintStatesInclusiveDays() {
        const source = read('pages', 'issue-mute-modal.js');
        const text = new Function('toLocalDateString', 'MIN_DAYS', 'MAX_DAYS',
            `${extract(source, 'function muteEndDate(')}\n${extract(source, 'function muteRangeText(')}\nreturn muteRangeText;`)(
            d => `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`, 1, 365);
        const addDays = n => { const d = new Date(); d.setDate(d.getDate() + n); return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`; };
        assert.equal(text(7), `靜音至 ${addDays(6)}（含今天共 7 天）`, '1 週＝迄日是今天後第 6 天（共 7 天），不是第 7 天');
        assert.equal(text(1), `靜音至 ${addDays(0)}（含今天共 1 天）`, '1 天＝只有今天');
        assert.equal(text(365), `靜音至 ${addDays(364)}（含今天共 365 天）`, '上限');
        assert.equal(text(0), '請輸入 1～365 的天數', '下限外');
        assert.equal(text(366), '請輸入 1～365 的天數', '上限外');
        assert.equal(text(Number('')), '請輸入 1～365 的天數', '自訂欄空白（Number("") 是 0）');
        assert.equal(text(2.5), '請輸入 1～365 的天數', '非整數');
        assert.equal(text(7, addDays(7)), `靜音至 ${addDays(6)}（含今天共 7 天，比目前的靜音短）`, '目前靜音晚一天結束');
        assert.equal(text(7, addDays(6)), `靜音至 ${addDays(6)}（含今天共 7 天）`, '同一天結束');
        assert.equal(text(0, addDays(30)), '請輸入 1～365 的天數', '天數不合法時不談長短');
        assert.ok(/rangeHint\.textContent = muteRangeText\(/.test(source), '畫面要顯示它');
    },
    // 靜音對話框：代為結案附註的三態，以及設定請求回來前重複觸發只開一個
    async muteModalNotifyTextThreeStatesAndRepeatTrigger() {
        const noteOf = async settings => {
            const { env, run } = buildMuteModal(settings);
            await run({ source: 'Security', eventId: 1, issueLabel: 'L' });
            return all(env.shown[0].body).filter(n => n.classList?.contains('form-text')).map(textOf).join('｜');
        };
        assert.ok((await noteOf({ mailWorkOrdersEnabled: true })).includes('處理人會在下一封交辦摘要收到通知'));
        assert.ok((await noteOf({ mailWorkOrdersEnabled: false })).includes('目前未啟用交辦單通知，請自行告知處理人'));
        const unknown = await noteOf({});
        // 原因實際必填：標籤要先講，不是送出後才跳錯誤
        const labelled = buildMuteModal({});
        await labelled.run({ source: 'Security', eventId: 1, issueLabel: 'L' });
        assert.ok(all(labelled.env.shown[0].body).some(n => n.tagName === 'LABEL' && textOf(n) === '原因（必填）'), '靜音原因欄標示必填');
        assert.ok(unknown.includes(NEUTRAL), unknown);
        assert.ok(!unknown.includes('未啟用') && !unknown.includes('下一封'), unknown);

        const gate = deferred();
        const { env, run } = buildMuteModal({ mailWorkOrdersEnabled: true }, gate);
        const a = run({ source: 'Security', eventId: 1, issueLabel: 'L' });
        const b = run({ source: 'Security', eventId: 1, issueLabel: 'L' });
        gate.resolve();
        await Promise.all([a, b]);
        assert.equal(env.shown.length, 1, '等待期間的重複觸發要被忽略');
    },

    // 送出中按 Esc 直接關（內容已經送出）；關掉後失敗要有不自己消失、寫出哪一筆的通知
    async adminCloseSendingClosesWithoutAskingAndNamesFailure() {
        const m = await openAdminClose();
        const gate = rejectable();
        m.env.send = () => gate.promise;
        m.select.value = 'resolved';
        m.reason.value = '已處理';
        assert.equal(m.env.guard.escape(m.env.element), true, '對照：還沒送出時關閉要詢問');
        const sending = fire(m.form, 'submit');
        assert.equal(m.env.guard.escape(m.env.element), false);
        gate.reject(apiError('伺服器忙碌。'));
        await sending;
        assertNamedFailure(m.env, '交辦單 #7 代為結案');
    },
    async muteSendingClosesWithoutAskingAndNamesFailure() {
        const source = read('pages', 'issue-mute-modal.js');
        assert.ok(source.includes('holdOpening(modal.element)'));
        const { env, run } = buildMuteModal({ mailWorkOrdersEnabled: true });
        await run({ source: 'Security', eventId: 1, issueLabel: '磁碟' });
        const form = env.shown[0].body.children[0];
        all(form).find(n => n.tagName === 'TEXTAREA').value = '維護';
        const gate = rejectable();
        env.send = () => gate.promise;
        assert.equal(env.guard.escape(env.element), true, '對照：還沒送出時關閉要詢問');
        const sending = fire(form, 'submit');
        assert.equal(env.guard.escape(env.element), false);
        gate.reject(apiError('伺服器忙碌。'));
        await sending;
        assertNamedFailure(env, '磁碟');
    },
    async adminCloseSuccessClosesOnce() {
        const m = await openAdminClose();
        m.select.value = 'resolved';
        m.reason.value = '已處理';
        await m.send();
        assert.equal(m.env.closed.count, 1);
    },
    async muteSuccessClosesOnce() {
        const { env, run } = buildMuteModal({ mailWorkOrdersEnabled: true });
        await run({ source: 'Security', eventId: 1, issueLabel: '磁碟' });
        const form = env.shown[0].body.children[0];
        all(form).find(n => n.tagName === 'TEXTAREA').value = '維護';
        await fire(form, 'submit');
        assert.equal(env.closed.count, 1);
    },
    async mutePartialFailureAfterCloseStaysAndNamesIssue() {
        const { env, run } = buildMuteModal({ mailWorkOrdersEnabled: true });
        const toasts = [];
        env.toast = (m, t, delay) => toasts.push({ m, t, delay });
        await run({ source: 'Security', eventId: 1, issueLabel: '磁碟' });
        const form = env.shown[0].body.children[0];
        all(form).find(n => n.tagName === 'TEXTAREA').value = '維護';
        let resolve;
        env.send = () => new Promise(r => { resolve = r; });
        const sending = fire(form, 'submit');
        env.guard.escape(env.element);
        resolve({ muteCloseOutcome: { failedWorkOrderId: 12, succeeded: [11], notProcessed: [] } });
        await sending;
        assert.ok(toasts.at(-1)?.m.includes('『磁碟』') && toasts.at(-1).m.includes('#12'), JSON.stringify(toasts));
        assert.equal(toasts.at(-1).delay, 0);
    },
    // 送出中改選範圍：按鈕不放開、失敗後寫的是目前範圍、成功訊息講送出的範圍
    async adminCloseScopeChangeWhileSendingKeepsButtonTruthful() {
        const open = async () => {
            const m = await openAdminClose(5, 0, { selectedCaseIds: new Map([[1, { hostName: 'A' }], [2, { hostName: 'B' }]]) });
            m.pick('resolved');
            m.write('原因');
            const radio = byId(m.body, 'wo-close-scope-all');
            const selectedRadio = byId(m.body, 'wo-close-scope-selected');
            selectedRadio.checked = true;
            selectedRadio.dispatch('change');
            return { ...m, chooseAll() { radio.checked = true; radio.dispatch('change'); } };
        };
        const failed = await open();
        assert.ok(textOf(failed.submit).includes('2 台'), textOf(failed.submit));
        const gate = rejectable();
        failed.env.send = () => gate.promise;
        const sending = fire(failed.form, 'submit');
        failed.chooseAll();
        assert.equal(failed.submit.disabled, true, '送出中不能再送一次');
        assert.ok(textOf(failed.submit).includes('處理中'), textOf(failed.submit));
        gate.reject(apiError('伺服器忙碌。'));
        await sending;
        assert.ok(textOf(failed.submit).includes('代為結案 5 台'), textOf(failed.submit));
        assert.equal(failed.submit.disabled, false);

        const done = await open();
        let resolve;
        done.env.send = () => new Promise(r => { resolve = r; });
        const ok = fire(done.form, 'submit');
        done.chooseAll();
        resolve({ closedCases: 2 });
        await ok;
        assert.ok(done.env.toasts.at(-1).m.includes('2 台'), JSON.stringify(done.env.toasts));
    },
    // 拆出：送出的是開啟視窗當下勾選的那幾件，清單之後的勾選變動不影響
    async splitSendsSelectionTakenWhenOpened() {
        const source = read('pages', 'work-order-detail.js');
        const start = source.indexOf("memberSplitBtn.addEventListener('click'");
        const end = source.indexOf("memberReplyBtn.addEventListener('click'");
        assert.ok(start >= 0 && end > start);
        const selected = new Map([[1, { hostId: 10 }]]);
        const posts = [];
        let click, onSubmit;
        new Function('memberSplitBtn', 'selectedCaseIds', 'openSelectHandlerModal', 'currentDetail', 'api', 'workOrderId', 'toast', 'selection', 'reloadAll',
            source.slice(start, end))(
            { addEventListener: (_, fn) => { click = fn; } }, selected, options => { onSubmit = options.onSubmit; },
            { handlerId: 1 }, { post: async (url, body) => { posts.push(body); return { movedCases: 1 }; } }, 7,
            () => { }, { clear: () => selected.clear() }, async () => { });
        click();
        selected.clear();
        await onSubmit(2, () => { });
        assert.deepEqual(posts[0].caseIds, [1]);
    },

    // B5-b：回覆表單的不處理類說明行（結論改成一排按鈕後，以 production 整份模組執行）
    async replyFormShowsNoFixNoteOnlyForNoFix() {
        const loaded = loadReplyModule();
        const open = (extra = {}) => {
            const m = openReply(loaded, { targetText: '本單 3 台', draftKey: 'k', ...extra });
            return { ...m, note: byId(m.body, 'wo-reply-no-fix-note') };
        };

        const m = open();
        assert.ok(m.note, '回覆表單有說明行節點');
        assert.ok(textOf(m.note).includes('這台主機的這個問題之後不會再派給任何人；需要恢復請找管理者。'));
        assert.ok(m.note.classList.contains('lf-status-note--warning'), '用 warning 型提示');
        assert.equal(hidden(m.note), true, '沒選結論時不顯示');
        const options = m.chips.map(n => n.dataset.status);
        assert.deepEqual(options.filter(v => ['wont_fix', 'false_positive', 'known_noise'].includes(v)).sort(), ['false_positive', 'known_noise', 'wont_fix']);
        for (const value of options) {
            m.pick(value);
            const expected = ['wont_fix', 'false_positive', 'known_noise'].includes(value);
            assert.equal(hidden(m.note), !expected, `${value}：說明行${expected ? '要' : '不可'}出現`);
        }
        for (const value of ['resolved', 'in_progress', 'observing', 'escalated']) {
            assert.ok(options.includes(value), `${value} 在回覆選項內`);
            m.pick(value);
            assert.equal(hidden(m.note), true, `${value} 不出現說明行`);
        }
        // 一次涵蓋多台主機或多張單：改用複數說法，不說「這台主機」
        const many = open({ multiTarget: true });
        assert.ok(textOf(many.note).includes('這些主機的這個問題之後不會再派給任何人'), textOf(many.note));
        assert.ok(!textOf(many.note).includes('這台主機'));
        // 「下一張」沿用上一張的初始狀態為不處理類時，一打開就要看得到
        const carried = open({ initialStatus: 'wont_fix' });
        assert.equal(hidden(carried.note), false, '初始就是不處理時一打開就顯示');
    },

    // 批次 S：伺服器標示「不再打擾滿 30 天會自動解除」（dismissalReleases）時，後果提示改成會重新派工；沒標就維持永久說法
    async replyFormNoFixNoteSaysReleaseOnlyWhenServerFlagsIt() {
        const loaded = loadReplyModule();
        const open = (extra = {}) => {
            const m = openReply(loaded, { targetText: '本單 3 台', draftKey: 'k', ...extra });
            return { ...m, note: byId(m.body, 'wo-reply-no-fix-note') };
        };

        const flagged = open({ dismissalReleases: true });
        assert.ok(textOf(flagged.note).includes('這台主機的這個問題30 天內不再派工，之後仍在發生會重新派工。'), textOf(flagged.note));
        assert.ok(!textOf(flagged.note).includes('不會再派給任何人'), '不可同時留著永久說法');
        const flaggedMany = open({ dismissalReleases: true, multiTarget: true });
        assert.ok(textOf(flaggedMany.note).includes('這些主機的這個問題30 天內不再派工'), textOf(flaggedMany.note));

        const plain = open({ dismissalReleases: false });
        assert.ok(textOf(plain.note).includes('之後不會再派給任何人；需要恢復請找管理者。'));
        assert.ok(!textOf(plain.note).includes('30 天'));
        const absent = open();
        assert.ok(textOf(absent.note).includes('之後不會再派給任何人'), '沒有欄位（舊回應）維持永久說法');
    }
};

const name = process.argv[2];
if (!name) {
    console.log(Object.keys(cases).join('\n'));
    process.exit(0);
}
assert(cases[name], `未知的案例：${name}`);
await cases[name]();
console.log(`PASS ${name}`);
