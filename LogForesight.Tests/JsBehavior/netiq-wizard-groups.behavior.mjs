/**
 * NetIQ 匯入精靈的群組步驟：沒有主機群組時預設建立新群組並帶入網段；已有群組時必須選一個；
 * 匯入成功後以增減式授權端點授權勾選的使用者群組，失敗時說明授權未完成並附連結。
 * 帶入欄位用真的 prefill，API、DOM 與其他共用函式用替身。
 */
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { motion } from './load-elements.mjs';

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const jsRoot = path.resolve(scriptDir, '..', '..', 'LogForesight.Web', 'wwwroot', 'js');
const src = fs.readFileSync(path.join(jsRoot, 'pages', 'netiq-import-wizard.js'), 'utf8').replaceAll('\r\n', '\n');
const assist = fs.readFileSync(path.join(jsRoot, 'core', 'form-assist.js'), 'utf8').replaceAll('\r\n', '\n');

const extract = (source, decl) => {
    const start = source.indexOf(decl);
    assert(start >= 0, `找不到 ${decl}`);
    const open = source.indexOf(') {', start) + 2;
    let depth = 0;
    for (let i = open; i < source.length; i++) {
        if (source[i] === '{') depth++;
        else if (source[i] === '}' && --depth === 0) return source.slice(start, i + 1).replace(/^export /, '');
    }
    throw new Error(`未閉合 ${decl}`);
};
const line = prefix => {
    const start = src.indexOf(prefix);
    assert(start >= 0, `找不到 ${prefix}`);
    return src.slice(start, src.indexOf('\n', start));
};
const between = (from, to) => {
    const start = src.indexOf(from);
    assert(start >= 0, `找不到 ${from}`);
    return src.slice(start + from.length, src.indexOf(to, start));
};
const ui = fs.readFileSync(path.join(jsRoot, 'core', 'ui.js'), 'utf8').replaceAll('\r\n', '\n');

class El {
    constructor(tag) { this.tag = tag; this.children = []; this.dataset = {}; this.className = ''; this._text = ''; this._value = ''; this.listeners = {}; }
    get classList() {
        const names = () => this.className.split(' ').filter(Boolean);
        return {
            contains: c => names().includes(c),
            toggle: (c, on) => { this.className = [...names().filter(n => n !== c), ...(on ? [c] : [])].join(' '); },
            remove: (...gone) => { this.className = names().filter(n => !gone.includes(n)).join(' '); }
        };
    }
    get textContent() { return this._text + this.children.map(c => (typeof c === 'string' ? c : c.textContent)).join(''); }
    set textContent(v) { this._text = v; this.children = []; }
    get childElementCount() { return this.children.length; }
    get childNodes() { return this._text ? [this._text] : [...this.children]; }
    get value() { return this._value; }
    set value(v) { this._value = String(v); }
    append(...n) { this.children.push(...n); }
    appendChild(n) {
        this.children.push(n);
        // 同瀏覽器：沒有指定選取時，下拉選單預設選第一個選項
        if (n.isOption && (n.selected || this.children.length === 1)) this._value = n.value;
        return n;
    }
    replaceChildren(...n) { this._text = ''; this.children = n; }
    after() { }
    /** 精靈裡沒有頁籤；換步驟時會問有焦點的東西是不是被藏起來了 */
    closest(sel) { return sel === '.d-none' && this.classList.contains('d-none') ? this : null; }
    setAttribute() { }
    addEventListener(t, h) { (this.listeners[t] ??= []).push(h); }
    fire(t) { for (const h of this.listeners[t] ?? []) h(); }
    focus() { El.active = this; }
    scrollIntoView() { }
    all() { return [this, ...this.children.filter(c => c instanceof El).flatMap(c => c.all())]; }
    get firstChild() { return this.children[0]; }
    querySelector(sel) { return this.all().find(e => e.classList.contains(sel.slice(1))); }
    querySelectorAll() { return this.all().filter(e => e.tag === 'select' || e.tag === 'input'); }
}

const SUBNET = { cidr: '10.1.2.0/24', hosts: [{ ipAddress: '10.1.2.11' }] };

function load({ hostGroups = [], userGroups = [], assignedGroupIds = [31], added = 1, selected = ['10.1.2.11'], subnet = SUBNET, put = async () => { }, counts = { updated: 0, revived: 0 }, accessGet = null, post = null, loadLogs = () => { } } = {}) {
    const byId = new Map();
    const el = id => byId.get(id) ?? byId.set(id, new El('div')).get(id);
    const spy = { errors: [], posts: [], puts: [], toasts: [], gets: 0, shown: 0, cleared: 0 };
    const primary = new El('button'), back = new El('button'), hint = new El('div');
    const stubs = {
        document: {
            get activeElement() { return El.active; },
            createElement: tag => new El(tag),
            getElementById: el,
            querySelectorAll: sel => {
                if (sel === '#wizard-group-assign > .row[data-cidr]') return el('wizard-group-assign').children.filter(r => r.dataset.cidr);
                if (sel === '#wizard-access-checks input:checked') return el('wizard-access-checks').children.filter(c => c.checked);
                throw new Error(`未預期的選擇器 ${sel}`);
            }
        },
        Option: function (text, value, _def, selected) { return Object.assign(new El('option'), { isOption: true, _text: text, _value: value, selected: Boolean(selected) }); },
        api: {
            get: async url => {
                assert.equal(url, '/api/admin/access');
                spy.gets++;
                if (accessGet) await accessGet(spy.gets);
                return { hostGroups, userGroups };
            },
            post: async (url, body) => {
                if (url === '/api/admin/netiq/scan') return { jobId: 'j1' };
                spy.posts.push(body);
                if (post) await post();
                return { importedCount: 1, groupCount: 1, ungroupedCount: 0, added, ...counts, assignedGroupIds, assignedGroupNames: assignedGroupIds.map(id => `群組${id}`) };
            },
            put: async (url, body) => { spy.puts.push({ url, body }); return put(url); }
        },
        checkboxList: (container, items) => container.replaceChildren(...items.map(i => Object.assign(new El('input'), { _value: String(i.id), checked: i.checked, label: i.label }))),
        setFieldError: (field, message) => { spy.errors.push(message); return { classList: { add() { } } }; },
        clearFieldError: () => { },
        statusNote: (tone, text) => Object.assign(new El('div'), { tone, _text: text }),
        appUrl: p => `/sub${p}`,
        toast: (text, tone, _delay, options) => spy.toasts.push({ text, tone, ...(options?.link && { link: options.link.href }) }),
        reveal: motion.reveal, swap: motion.swap,
        selectedWizardIps: () => selected,
        wizardScan: { token: 't', subnets: [subnet] },
        wizardPrimaryButton: primary, wizardBackButton: back, wizardTitle: new El('h5'), wizardHint: hint, wizardDonePane: el('done'),
        onSentinelsChanged: null, loadImportLogs: async () => loadLogs(),
        clearModalGuard: () => { spy.cleared++; },
        holdOpening: () => Object.assign(() => true, { done() { } }), reportSaveFailure: () => { },
        stopPolling: () => { }, startPolling: () => { }, renderSpinner: () => { }, wizardModal: { show: () => spy.shown++, hide: () => { } },
        renderEmpty: (container, { title }) => { const box = Object.assign(new El('div'), { _text: title }); container.replaceChildren(box); return box; },
        renderLoading: () => { },
        button: (text, { onClick } = {}) => { const b = Object.assign(new El('button'), { _text: text }); if (onClick) b.addEventListener('click', onClick); return b; },
        console: { error: () => { } }
    };
    const names = Object.keys(stubs);
    const body = [
        "const PREFILL_NOTE = '';", extract(assist, 'export function clearPrefill'), extract(assist, 'export function prefill'),
        'let accessGroupNames = new Map(); let wizardPane, wizardServer, currentJobId = null;',
        line('let importing'), line('const isNewHost'), line('let accessRequest'), line('let assignReady'), line('const assignRows'), line('let accessRendered'),
        extract(ui, 'export async function guardLoad'), extract(ui, 'function retryNode'), extract(ui, 'export function withBusy('),
        ...['function setImporting', 'async function openWizard', 'function renderWizardPane', 'function wizardAdvanceToGroups', 'function fillGroupAssignment',
            'function focusWizard', 'function wizardNote', 'function addedButUngrouped', 'function nextStepLink', 'function renderImportDone', 'async function wizardSubmitImport', 'function selectedAccessGroups',
            'async function grantImportedGroups', 'function loadAccess', 'async function renderGroupAssignment', 'function renderAccessChecks',
            'function clearAssignmentError', 'function markAssignmentError', 'function collectGroupAssignments', 'function wizardHostRow', 'function updateSubnetSelectionHint'].map(d => extract(src, d)),
        `const onPrimary = ${between("wizardPrimaryButton.addEventListener('click', ", '\n    });')}\n};`,
        `const onHidden = ${between("modalEl.addEventListener('hidden.bs.modal', ", '\n    });')}\n};`,
        `return {
            render: renderGroupAssignment, collect: collectGroupAssignments,
            submit: () => { wizardPrimaryButton.focus(); return wizardSubmitImport(); },   // 同瀏覽器：按下去的按鈕取得焦點
            open: openWizard, next: wizardAdvanceToGroups, setScan: scan => { wizardScan = scan; },
            back: () => { wizardPane = 'subnets'; renderWizardPane(); }, pane: () => wizardPane,
            press: detail => onPrimary({ detail }), closed: () => onHidden(), start: () => { wizardPane = 'subnets'; renderWizardPane(); }, hostRow: wizardHostRow
        };`
    ].join('\n');
    const fns = new Function(...names, body)(...names.map(n => stubs[n]));
    return {
        ...fns, spy, done: el('done'), primary, backButton: back, cancel: el('wizard-cancel'), hint: () => hint.textContent,
        modal: el('netiq-wizard-modal'), assign: el('wizard-group-assign'),
        rows: () => el('wizard-group-assign').children.filter(r => r.dataset.cidr),
        retry: () => el('wizard-group-assign').all().find(e => e.tag === 'button' && e.textContent === '重試'),
        row: () => el('wizard-group-assign').children[0],
        select: () => el('wizard-group-assign').children[0].querySelector('.lf-wizard-group-mode'),
        choose: ips => { selected = ips; },
        nameInput: () => el('wizard-group-assign').children[0].querySelector('.lf-wizard-group-new'),
        access: () => el('wizard-access-checks').children,
        /** 只作用在新主機的兩塊（作業系統與分級、授權）看不看得到 */
        newHostParts: () => ['wizard-new-host-options', 'wizard-access'].map(id => !el(id).classList.contains('d-none'))
    };
}

const EXISTING = [{ groupId: 5, groupName: '機房', active: true }, { groupId: 6, groupName: '已撤除機房', active: false }];
const USERS = [
    { userGroupId: 8, userGroupName: '維運', active: true },
    { userGroupId: 9, userGroupName: '網管', active: true },
    { userGroupId: 10, userGroupName: '已停用', active: false }
];

const settle = () => new Promise(resolve => setImmediate(resolve));
const deferred = () => { let resolve, reject; const promise = new Promise((a, b) => { resolve = a; reject = b; }); return { promise, resolve, reject }; };
const scanOf = () => ({ token: 't', subnets: [SUBNET] });

const cases = {
    async listNotReadyKeepsPrimaryDisabledAndSendsNothing() {
        const gate = deferred();
        const page = load({ accessGet: () => gate.promise });
        page.next();
        await settle();
        assert.equal(page.primary.disabled, true, '載入中');
        assert.equal(El.active, page.modal, '主按鈕停用後焦點留在視窗，按 Esc 才有反應');
        await page.submit();
        assert.equal(page.spy.posts.length, 0, '載入中不送');
        gate.reject(new Error('x'));
        await settle();
        assert.equal(page.primary.disabled, true, '載入失敗');
        assert.ok(page.retry(), '失敗要能重試');
        await page.submit();
        assert.equal(page.spy.posts.length, 0, '載入失敗不送');
    },
    async retryAfterFailureEnablesSubmit() {
        const page = load({ accessGet: async n => { if (n === 1) throw new Error('x'); } });
        page.next();
        await settle();
        El.active = null;
        page.retry().fire('click');
        await settle();
        assert.equal(El.active, page.modal, '「重試」按了就被換掉，焦點留在視窗');
        assert.equal(page.spy.gets, 2, '失敗後重問一次');
        assert.equal(page.primary.disabled, false);
        assert.equal(page.rows().length, 1);
    },
    async reopeningStartsWithEmptyChoices() {
        const gate = deferred();
        const page = load({ hostGroups: EXISTING, userGroups: USERS, accessGet: n => (n === 2 ? gate.promise : null) });
        page.next();
        await settle();
        page.select().value = 'existing:5';
        page.access()[0].checked = true;
        await page.open({ name: 'S', os: 'windows' }, '10.1');
        assert.equal(page.access().length, 0, '重開當下就清掉上一輪的勾選');
        page.setScan(scanOf());
        page.next();
        await settle();
        assert.equal(page.access().length, 0, '清單還沒回來時不得留著上一輪的勾選');
        gate.resolve();
        await settle();
        assert.equal(page.select().value, '', '指派回到未選');
        assert.deepEqual(page.access().map(c => c.checked), [false, false], '授權選項都在、不沿用上一輪的勾選');
    },
    async lateListAnswerDoesNotLeakIntoReopenedWizard() {
        const gate = deferred();
        const page = load({ hostGroups: EXISTING, userGroups: USERS, accessGet: n => (n === 1 ? gate.promise : null) });
        page.next();
        await settle();
        await page.open({ name: 'S', os: 'windows' }, '10.1');
        page.setScan(scanOf());
        gate.resolve();
        await settle();
        assert.equal(page.rows().length, 0, '上一輪晚到的清單不得畫進重開的精靈');
        assert.equal(page.access().length, 0);
        assert.equal(page.pane(), 'subnets');
    },
    async lateListFailureDoesNotReplaceReopenedWizard() {
        const gate = deferred();
        const page = load({ hostGroups: EXISTING, userGroups: USERS, accessGet: n => (n === 1 ? gate.promise : null) });
        page.next();
        await settle();
        await page.open({ name: 'S', os: 'windows' }, '10.1');
        page.setScan(scanOf());
        page.next();
        await settle();
        page.select().value = 'existing:5';
        gate.reject(new Error('x'));
        await settle();
        assert.equal(page.rows().length, 1, '上一輪晚到的失敗不得蓋掉已經畫好的網段');
        assert.equal(page.select().value, 'existing:5');
        assert.equal(page.retry(), undefined);
        page.back();
        page.next();
        await settle();
        assert.equal(page.spy.gets, 2, '這一輪的清單還在，不用再問');
    },
    async backAndNextKeepsChoices() {
        const page = load({ hostGroups: EXISTING, userGroups: USERS });
        page.next();
        await settle();
        page.select().value = 'new';
        page.nameInput().value = '我的群組';
        page.access()[1].checked = true;
        page.backButton.focus();
        page.back();
        assert.equal(El.active, page.modal, '「上一步」按了就藏起來，焦點留在視窗，按 Esc 才有反應');
        page.next();
        await settle();
        assert.equal(page.select().value, 'new');
        assert.equal(page.nameInput().value, '我的群組');
        assert.deepEqual(page.access().map(c => c.checked), [false, true]);
        assert.equal(page.spy.gets, 1, '同一次精靈只問一次');
    },
    async sendingOffersCloseAndDoesNotAsk() {
        const gate = deferred();
        const page = load({ post: () => gate.promise });
        page.next();
        await settle();
        page.closed();
        assert.deepEqual(page.spy.toasts, [], '還沒送出時關閉不提匯入');
        assert.equal(page.cancel.textContent, '', '送出前不動頁面上的「取消」');
        const sending = page.submit();
        await settle();
        assert.equal(page.backButton.disabled, true);
        assert.equal(page.cancel.textContent, '關閉', '關閉不會取消匯入，按鈕不能寫「取消」');
        assert.equal(page.modal.dataset.lfGuard, 'off', '已經送出就不問要不要放棄');
        page.closed();
        assert.match(page.spy.toasts[0].text, /匯入已送出，關閉視窗不會取消；請留在這一頁，完成後會通知。/);
        assert.equal(El.active, page.modal, '主按鈕停用後焦點留在視窗，按 Esc 才有反應');
        await page.open({ name: 'S', os: 'windows' }, '10.1');
        assert.equal(page.spy.shown, 0, '匯入還在進行，不另開掃描');
        assert.match(page.spy.toasts.at(-1).text, /上一批匯入還在進行/);
        gate.resolve();
        await sending;
        assert.equal(page.backButton.disabled, false);
        assert.equal(page.cancel.textContent, '取消');
        assert.equal(page.modal.dataset.lfGuard, undefined, '下一次開精靈照常保護');
        assert.equal(page.spy.cleared, 1, '匯入完成後關閉不再問');
        page.closed();
        assert.equal(page.spy.toasts.filter(t => /關閉視窗不會取消/.test(t.text)).length, 1, '完成後關閉不再提');
    },
    async failedImportKeepsGuardAndAllowsRetry() {
        let failed = false;
        const page = load({ post: async () => { if (!failed) { failed = true; throw Object.assign(new Error('x'), { status: 400 }); } } });
        page.next();
        await settle();
        await page.submit();
        assert.equal(page.pane(), 'groups', '失敗留在原步驟');
        assert.deepEqual(page.spy.toasts, [{ text: '這次沒有匯入：x', tone: 'danger' }], '視窗可能已經關掉，通知要說得出是匯入');
        assert.equal(page.spy.cleared, 0, '填好的內容還沒送成，關閉仍要問');
        assert.equal(El.active, page.primary, '焦點還給主按鈕，按 Enter 就能再送');
        assert.equal(page.modal.dataset.lfGuard, undefined, '已經不是送出中，恢復保護');
        assert.equal(page.cancel.textContent, '取消');
        assert.equal(page.backButton.disabled, false);
        await page.submit();
        assert.equal(page.pane(), 'done');
        assert.equal(El.active, page.primary, '沒有藏起來的按鈕不搶走焦點');
    },
    async lostAnswerDoesNotClaimFailure() {
        // 斷線、5xx、回應傳到一半（狀態碼 200）：伺服器可能已經匯完。同樣的內容再送一次，伺服器回上一次的結果，授權也接著做
        const lose = async status => {
            let logs = 0;
            const answer = { lost: true };
            const page = load({
                userGroups: USERS,
                post: async () => { if (answer.lost) throw Object.assign(new Error('無法連線到伺服器'), { status }); },
                loadLogs: () => { logs++; }
            });
            page.modal.classList.toggle('show', true);
            page.next();
            await settle();
            page.access()[0].checked = true;
            return { page, answer, logs: () => logs };
        };
        for (const status of [0, 200, 500, 502, 504]) {
            const { page, answer, logs } = await lose(status);
            await page.submit();
            assert.deepEqual(page.spy.toasts, [{
                text: '沒有收到匯入結果，主機可能已經匯入。請再按一次「完成匯入」確認，不會重複匯入；持續失敗請聯絡系統管理員。', tone: 'warning'
            }], String(status));
            assert.equal(logs(), 1, '匯入紀錄要重新載入，才看得到有沒有這一筆');
            answer.lost = false;
            await page.submit();
            assert.equal(page.pane(), 'done');
            assert.deepEqual(page.spy.posts[1], page.spy.posts[0], '內容要一樣，伺服器才認得是重送');
            assert.equal(page.spy.puts.length, 1, '授權接著做');
        }
        // 視窗已經關掉：沒有按鈕可以再按，改說怎麼確認、哪件事還沒做
        const closed = await lose(0);
        const sending = closed.page.submit();
        closed.page.modal.classList.toggle('show', false);
        await sending;
        assert.equal(closed.page.spy.toasts[0].text, '沒有收到匯入結果，主機可能已經匯入。重新掃描就看得到哪些已經登錄。勾選的使用者群組還沒有授權。');
    },
    async refusalSpeaksOnlyForThisAttempt() {
        // 前一次沒收到回應、其實已經匯完：改了內容再送、或掃描結果已清掉，都會被拒絕。
        // 只能說「這次」沒有匯入，不能連前一次一起否定；授權確定還沒做，要講。
        // 前一次沒有遺失時，再送一次就會連授權一起做，不提（清除作業進行中的 409 也是這一種）
        const submitOnce = async (page, ticked) => {
            page.next();
            await settle();
            page.access()[0].checked = ticked;
            await page.submit();
        };
        for (const [status, reason] of [[409, '這批已經匯入過。'], [400, '掃描結果已逾期。'], [409, '監看範圍正在清除中。']]) {
            for (const lost of [true, false]) {
                for (const ticked of [true, false]) {
                    const answers = [...(lost ? [Object.assign(new Error('斷線'), { status: 0 })] : []), Object.assign(new Error(reason), { status })];
                    const page = load({ userGroups: USERS, post: async () => { throw answers.shift(); } });
                    await submitOnce(page, ticked);
                    if (lost) await page.submit();
                    const tail = lost && ticked ? '勾選的使用者群組還沒有授權。' : '';
                    assert.deepEqual(page.spy.toasts.at(-1), { text: `這次沒有匯入：${reason}${tail}`, tone: 'danger' }, `${status} ${lost} ${ticked}`);
                    assert.equal(page.spy.puts.length, 0);
                    assert.equal(page.pane(), 'groups');
                }
            }
        }
    },
    async doneLeavesOnlyOneCloseButton() {
        const gate = deferred();
        const page = load({ post: () => gate.promise });
        page.next();
        await settle();
        const sending = page.submit();
        page.cancel.focus();   // 送出中用鍵盤走到「關閉」
        gate.resolve();
        await sending;
        assert.equal(page.pane(), 'done');
        assert.equal(El.active, page.modal, '有焦點的「關閉」藏起來，焦點留在視窗');
        assert.equal(page.primary.textContent, '關閉');
        assert.equal(page.primary.disabled, false);
        assert.ok(page.cancel.classList.contains('d-none'), '「取消」藏起來');
        assert.ok(page.backButton.classList.contains('d-none'), '「上一步」藏起來');
    },
    async noHostGroupsDefaultsToNewGroupNamedAfterSubnet() {
        const page = load();
        await page.render();
        assert.equal(page.select().value, 'new');
        assert.deepEqual(page.collect(), [{ cidr: SUBNET.cidr, mode: 'new', newGroupName: SUBNET.cidr }]);
    },
    async existingHostGroupsRequireAChoice() {
        const page = load({ hostGroups: EXISTING });
        await page.render();
        assert.equal(page.select().value, '', '已有群組時不預選');
        const offered = page.select().children.map(o => o._value);
        assert.ok(offered.includes('existing:5') && !offered.includes('existing:6'), `停用的群組不列出：${offered}`);
        await page.submit();
        assert.equal(page.spy.posts.length, 0, '沒選就不能完成');
        assert.match(page.spy.errors[0], /請選擇群組/);
        assert.equal(El.active, page.select());
        page.select().value = 'existing:5';
        assert.deepEqual(page.collect(), [{ cidr: SUBNET.cidr, mode: 'existing', hostGroupId: 5 }]);
        page.select().value = 'skip';
        assert.deepEqual(page.collect(), [{ cidr: SUBNET.cidr, mode: 'skip' }], '未分組仍可選');
    },
    async importThenGrantsOnlyCheckedUserGroups() {
        const page = load({ userGroups: USERS });
        await page.render();
        assert.deepEqual(page.access().map(c => c.label), ['維運', '網管'], '停用的群組不列');
        assert.equal(page.access().some(c => c.checked), false, '不預先勾選');
        page.access()[0].checked = true;
        await page.submit();
        assert.deepEqual(page.spy.puts, [{ url: '/api/admin/access/8', body: { grant: [31] } }], '只送新增，不動既有授權');
        assert.match(page.done.textContent, /已授權使用者群組「維運」檢視主機群組「群組31」/, '寫出實際授權的群組');
    },
    async nothingCheckedGrantsNothing() {
        const page = load({ userGroups: USERS });
        await page.render();
        await page.submit();
        assert.equal(page.spy.posts.length, 1);
        assert.equal(page.spy.puts.length, 0);
        assert.match(page.done.textContent, /下一步：設定群組授權/);
    },
    async checkedGroupsWithoutHostGroupAreExplained() {
        const page = load({ userGroups: USERS, assignedGroupIds: [] });
        await page.render();
        page.access()[0].checked = true;
        await page.submit();
        assert.equal(page.spy.puts.length, 0);
        assert.match(page.done.textContent, /沒有授權使用者群組「維運」：這次新增的主機都沒有分組/);
        assert.match(page.done.textContent, /下一步：把主機加進主機群組——讓部門使用者看得到這些主機。/, '沒有分組時授權沒有對象，要先分組');
        assert.equal(page.done.all().find(e => e.tag === 'a').href, '/sub/admin/groups#host-groups');
        assert.deepEqual(page.spy.toasts, [{ text: '已匯入，但授權未完成', tone: 'warning', link: '/sub/admin/groups#host-groups' }], '視窗可能已經關掉，通知也要講');
    },
    async onlyExistingHostsLeaveGroupsAlone() {
        const mixed = { cidr: '10.1.2.0/24', hosts: [{ ipAddress: '10.1.2.11', exists: true }, { ipAddress: '10.1.2.12' }, { ipAddress: '10.1.2.13', orphanOverlap: true }] };
        const page = load({ hostGroups: EXISTING, userGroups: USERS, subnet: mixed, selected: ['10.1.2.11', '10.1.2.13'], assignedGroupIds: [], added: 0 });
        page.next();
        await settle();
        assert.equal(page.select(), undefined, '既有與可復活的主機不給選群組');
        assert.match(page.row().textContent, /10\.1\.2\.0\/24（2 台）只有既有主機，群組不變/);
        assert.deepEqual(page.collect(), [{ cidr: '10.1.2.0/24', mode: 'skip' }], '仍要送出這個網段的指派');
        assert.deepEqual(page.newHostParts(), [false, false], '沒有新主機：作業系統、分級與授權都沒有作用，不給填');

        page.back();
        page.choose(['10.1.2.11', '10.1.2.12']);
        page.next();
        await settle();
        assert.deepEqual(page.newHostParts(), [true, true], '勾了新主機就要能填');
        page.select().value = 'existing:5';
        page.access()[0].checked = true;
        page.back();
        page.choose(['10.1.2.11']);
        page.next();
        await settle();
        assert.equal(page.select(), undefined);
        page.back();
        page.choose(['10.1.2.12']);
        page.next();
        await settle();
        assert.equal(page.select().value, 'existing:5', '再勾回新主機時保留先前選的群組');
        assert.match(page.row().textContent, /（1 台）/, '沿用的列要更新台數');

        page.back();
        page.choose(['10.1.2.11']);   // 先勾了授權，又回上一步把新主機取消
        page.next();
        await settle();
        assert.deepEqual(page.newHostParts(), [false, false]);
        await page.submit();
        assert.match(page.done.textContent, /沒有授權使用者群組「維運」：這次沒有新增主機，既有主機的群組與授權都不變。/);
        assert.deepEqual(page.spy.toasts, [{ text: '已匯入 1 台', tone: 'success' }], '沒有新主機時本來就不動授權，不算沒做到');
    },
    async existingOnlyHidesNewHostPartsWhileLoadingAndOnFailure() {
        const gate = deferred();
        const page = load({ subnet: { cidr: SUBNET.cidr, hosts: [{ ipAddress: '10.1.2.11', exists: true }] }, accessGet: () => gate.promise });
        page.next();
        await settle();
        assert.deepEqual(page.newHostParts(), [false, false], '載入中');
        gate.reject(new Error('x'));
        await settle();
        assert.ok(page.retry());
        assert.deepEqual(page.newHostParts(), [false, false], '讀取失敗');
    },
    async mergedHostCannotBePicked() {
        const page = load();
        const row = page.hostRow({ ipAddress: '10.1.2.11', hostName: 'OLD', merged: true });
        assert.equal(row.children[0].disabled, true);
        assert.equal(row.children[0].checked, false);
        assert.match(row.textContent, /已併入/);
        const fresh = page.hostRow({ ipAddress: '10.1.2.12', hostName: 'NEW' });
        assert.equal(fresh.children[0].checked, true, '新主機照舊預設勾選');
        assert.ok(!fresh.children[0].disabled);
    },
    async inactiveHostIsLabelledAndPickingItSaysSo() {
        const hosts = [{ ipAddress: '10.1.2.11', hostName: 'OFF', exists: true, inactive: true }, { ipAddress: '10.1.2.12', hostName: 'NEW' }];
        const page = load({ subnet: { cidr: SUBNET.cidr, hosts }, selected: ['10.1.2.12'] });
        const row = page.hostRow(hosts[0]);
        assert.equal(row.children[0].checked, false, '預設不勾');
        assert.ok(!row.children[0].disabled, '可以勾');
        assert.match(row.textContent, /停用中/);
        page.start();
        assert.equal(page.hint(), '已選 1 台');
        page.choose(['10.1.2.11', '10.1.2.12']);
        row.children[0].fire('change');
        assert.equal(page.hint(), '已選 2 台，其中 1 台目前停用，匯入後會重新啟用');
        const active = page.hostRow({ ipAddress: '10.1.2.13', hostName: 'ON', exists: true });
        assert.equal('title' in active.children.at(-1), false, '徽章沒有說明時不蓋掉整列的提示');
        assert.match(active.textContent, /已登錄/);
        assert.doesNotMatch(active.textContent, /停用中/);
    },
    async secondPressOfDoubleClickIsIgnored() {
        const page = load();
        page.start();
        page.press(1);
        await settle();
        assert.equal(page.pane(), 'groups');
        page.press(2);
        await settle();
        assert.equal(page.spy.posts.length, 0, '連按的第二下不得送出');
        page.press(0);
        await settle();
        assert.equal(page.spy.posts.length, 1, '鍵盤觸發（detail 為 0）照常送出');
    },
    async resultCountsReactivatedSeparately() {
        const page = load({ userGroups: USERS, counts: { updated: 1, revived: 1 } });
        await page.render();
        await page.submit();
        assert.match(page.done.textContent, /更新 1、來源移除後重新啟用 1/);
    },
    async removedSourceHostCarriesBadge() {
        const page = load();
        const row = page.hostRow({ ipAddress: '10.1.2.13', hostName: 'ORPHAN', orphanOverlap: true, orphanedFrom: 'S0' });
        const badges = row.all().filter(e => e.className.includes('lf-badge')).map(e => e.textContent);
        assert.deepEqual(badges, ['停用（來源已移除）']);
    },
    async grantFailureSaysImportedButNotGranted() {
        const page = load({ userGroups: USERS, put: async url => { if (url.endsWith('/8')) throw new Error('x'); } });
        await page.render();
        for (const box of page.access()) box.checked = true;
        await page.submit();
        assert.equal(page.spy.puts.length, 2, '一個群組失敗不擋其他群組');
        const text = page.done.textContent;
        assert.match(text, /已匯入，但授權未完成：使用者群組「維運」還看不到這些主機。原因：x/, '失敗原因寫在完成畫面（請求不出 toast）');
        assert.match(text, /已授權使用者群組「網管」/);
        assert.equal(page.done.all().find(e => e.tag === 'a').href, '/sub/admin/groups#access');
        assert.deepEqual(page.spy.toasts, [{ text: '已匯入，但授權未完成', tone: 'warning', link: '/sub/admin/groups#access' }]);
    }
};

const name = process.argv[2];
if (!name) { Object.keys(cases).forEach(key => console.log(key)); process.exit(0); }
if (!cases[name]) { console.error(`未知案例：${name}`); process.exit(2); }
await cases[name]();
console.log(`PASS ${name}`);
