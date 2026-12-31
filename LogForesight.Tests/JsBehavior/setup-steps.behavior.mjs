/**
 * 初始設定精靈一次攤開一步：只有第一個未完成步驟的就地表單自動攤開，其他給「展開設定」；
 * 使用者展開過或填過的表單不自動收起，重畫不清掉輸入。切出 setup.js 的 renderSteps，表單工廠換替身。
 */
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { installDom } from './mini-dom.mjs';
import { loadButton, loadElements, motionSource } from './load-elements.mjs';

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const setupSrc = fs.readFileSync(path.resolve(scriptDir, '..', '..', 'LogForesight.Web', 'wwwroot', 'js', 'pages', 'setup.js'), 'utf8')
    .replaceAll('\r\n', '\n');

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

const line = prefix => setupSrc.split('\n').find(l => l.startsWith(prefix)) ?? assert.fail(`找不到 ${prefix}`);

/** @param {string} hash 網址指定的步驟 */
function load({ hash = '', done = [], skipped = [] } = {}) {
    const dom = installDom();
    const { disclosure, roleText } = loadElements(dom);
    const button = loadButton(dom);
    const container = dom.newElement('div');
    const status = {
        steps: ['storage', 'ad', 'mail', 'ai'].map(id => ({
            id, title: id, detail: '', canSkip: true,
            done: id === 'storage' || done.includes(id), skipped: skipped.includes(id)
        }))
    };
    const listeners = {};
    const factory = id => () => {
        const form = dom.newElement('div');
        form.id = `setup-${id}-form`;
        const input = dom.newElement('input');
        form.appendChild(input);
        return form;
    };
    const stubs = {
        document, stepsContainer: container, status, disclosure, roleText, button,
        linkButton: () => dom.newElement('a'),
        statusBadge: () => dom.newElement('span'),
        renderAdInlineForm: factory('ad'), renderMailInlineForm: factory('mail'), renderAiInlineForm: factory('ai'),
        renderDispatchMissing: () => dom.newElement('div'),
        buildSetupTargetUrl: u => u, toggleSkip: () => { },
        currentHashId: () => hash,
        findByData: () => null,
        window: { addEventListener: (name, fn) => { listeners[name] = fn; } }
    };
    const metaStart = setupSrc.indexOf('const STEP_STATE_META = {');
    const hashStart = setupSrc.indexOf("window.addEventListener('hashchange'");
    const body = [
        setupSrc.slice(metaStart, setupSrc.indexOf('\n};', metaStart) + 3),
        'const stepViews = new Map(); let recheckExhausted = false;',
        line('const formCache'), line('const openChoice'), line('if (currentHashId())'),
        extract(setupSrc, 'function stepState'),
        extract(setupSrc, 'function inlineFormNodes'),
        extract(setupSrc, 'function renderSteps'),
        setupSrc.slice(hashStart, setupSrc.indexOf('\n});', hashStart) + 4)
    ].join('\n');
    const names = Object.keys(stubs);
    const render = new Function(...names, `${motionSource()}\n${body}\nreturn renderSteps;`)(...names.map(n => stubs[n]));
    render();

    const row = id => container.find(n => n.dataset?.stepRow === id);
    const form = id => row(id)?.find(n => n.id === `setup-${id}-form`) ?? null;
    const toggle = id => row(id).find(n => n.tagName === 'BUTTON' && n.textContent === '展開設定');
    const isOpen = id => Boolean(form(id)) && !form(id).classList.contains('d-none');
    const type = (id, value) => {
        const input = form(id).find(n => n.tagName === 'INPUT');
        input.value = value;
        for (const fn of form(id).listeners.input ?? []) fn({ target: input });
        return input;
    };
    const click = id => toggle(id).listeners.click[0]({ stopPropagation() { } });
    const goTo = stepId => { hash = stepId; listeners.hashchange(); };
    return { status, render, form, toggle, isOpen, type, click, goTo, done: id => { status.steps.find(s => s.id === id).done = true; } };
}

/** 精靈頁頂端的進度文字 */
function progressTexts(steps) {
    const nodes = {};
    const node = id => nodes[id] ??= { textContent: '', classList: { toggle() { } } };
    new Function('document', 'status', 'setProgress', `${extract(setupSrc, 'function renderProgress')}\nreturn renderProgress;`)(
        { getElementById: node }, { steps }, () => { })();
    return [nodes['setup-progress-text'].textContent, nodes['setup-progress-detail'].textContent];
}

const cases = {
    skippedStepsCountAsHandledNotDone() {
        const [text, detail] = progressTexts([{ done: true }, { skipped: true }, {}]);
        assert.equal(text, '已處理 2 / 3 步');
        assert.equal(detail, '已完成 1 步，跳過 1 步');
    },
    onlyFirstIncompleteStepIsOpen() {
        const s = load();
        assert.deepEqual(['ad', 'mail', 'ai'].map(s.isOpen), [true, false, false]);
        assert.equal(s.toggle('ad'), null, '目前這一步不需要展開鈕');
        assert.ok(s.toggle('mail') && s.toggle('ai'));
        s.click('mail');
        assert.equal(s.isOpen('mail'), true);
    },
    completingMovesToNextIncompleteStep() {
        const s = load({ skipped: ['mail'] });
        s.done('ad');
        s.render();
        assert.equal(s.form('ad'), null, '完成的步驟只剩一行');
        assert.deepEqual(['mail', 'ai'].map(s.isOpen), [false, true], '跳過的步驟不算目前要做的');
    },
    userOpenedFormStaysOpenAndClosedStaysClosed() {
        const s = load();
        s.click('ai');
        s.done('ad');
        s.render();
        assert.equal(s.isOpen('ai'), true, '自己展開的不收起');
        assert.equal(s.isOpen('mail'), true, '下一個未完成步驟自動攤開');
        s.click('ai');
        s.render();
        assert.equal(s.isOpen('ai'), false);
    },
    typedInputSurvivesRerender() {
        const s = load();
        s.click('mail');
        const input = s.type('mail', 'smtp.test');
        document.activeElement = input;
        input.isConnected = true;
        s.done('ad');
        s.render();
        assert.equal(s.form('mail').find(n => n.tagName === 'INPUT'), input, '沿用填過的表單');
        assert.equal(input.value, 'smtp.test');
        assert.equal(input.focused, true, '游標留在原欄位');
    },
    untouchedFormIsRebuiltWithLatestSettings() {
        const s = load();
        const before = s.form('ad');
        s.render();
        assert.notEqual(s.form('ad'), before);
    },
    directLinkOpensThatStep() {
        const s = load({ hash: 'ai' });
        assert.deepEqual(['ad', 'mail', 'ai'].map(s.isOpen), [true, false, true]);
        s.goTo('mail');
        assert.equal(s.isOpen('mail'), true);
    }
};

const name = process.argv[2];
if (!name) { Object.keys(cases).forEach(key => console.log(key)); process.exit(0); }
if (!cases[name]) { console.error(`未知案例：${name}`); process.exit(2); }
await cases[name]();
console.log(`PASS ${name}`);
