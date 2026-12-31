/**
 * 頁頂告示（core/layout.js）：平常只留最重要的一則、「另有 N 則提醒」展開全部；
 * 初始設定提示只在儀表板，從精靈前往時在目標頁仍給返回鈕。
 * 以 production 原始碼切出函式執行，只替換外部相依。由 FocusFirstBehaviorTests 逐案執行。
 */
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { installDom } from './mini-dom.mjs';
import { loadElements } from './load-elements.mjs';

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const jsRoot = path.resolve(scriptDir, '..', '..', 'LogForesight.Web', 'wwwroot', 'js');
const source = fs.readFileSync(path.join(jsRoot, 'core', 'layout.js'), 'utf8').replaceAll('\r\n', '\n').replace(/^﻿/, '');

function cut(start, end) {
    const from = source.indexOf(start);
    const to = source.indexOf(end, from);
    assert(from >= 0 && to > from, `找不到 production 區段：${start}`);
    return source.slice(from, to);
}

function env({ steps = [{ id: 'mail', title: '郵件', detail: '第二行說明', done: false }],  path: pagePath = '/', fromSetup = false } = {}) {
    const dom = installDom();
    const nodes = {};
    for (const id of ['lf-top-alerts', 'lf-setup-return-banner', 'lf-health-banner', 'lf-run-activity-banner', 'lf-alerts-summary']) {
        nodes[id] = dom.newElement('div');
        nodes[id].id = id;
    }
    for (const id of Object.keys(nodes).slice(1)) nodes['lf-top-alerts'].appendChild(nodes[id]);
    const doc = {
        getElementById: id => nodes[id] ?? nodes['lf-top-alerts'].find(n => n.id === id),
        createElement: tag => dom.newElement(tag)
    };
    const { disclosure } = loadElements(dom);
    const button = text => { const b = dom.newElement('button'); b.textContent = text; return b; };
    const calls = [];
    const api = {
        get: async url => {
            calls.push(url);
            return url.endsWith('/status')
                ? { allSettled: false, steps }
                : { hidden: false };
        }
    };
    const body = [
        cut('export const ALERT_PRIORITIES', 'export function resolveAlerts').replace('export ', ''),
        cut('export function resolveAlerts', 'const activeAlerts').replace('export ', ''),
        cut('const activeAlerts', 'export function registerAlert'),
        cut('export function registerAlert', '// ── 初始設定引導').replace('export ', ''),
        cut('function setupGuideSessionKey', '// ── 全站執行中告示')
    ].join('\n');
    const factory = new Function('document', 'button', 'api', 'hasCapability', 'appPath', 'appUrl', 'linkButton', 'isFromSetup', 'disclosure',
        `${body}\nreturn { registerAlert, loadSetupGuide };`);
    const link = text => { const a = dom.newElement('a'); a.textContent = text; return a; };
    const layout = factory(doc, button, api, () => true, () => pagePath, p => p, link, fromSetup, disclosure);
    const top = nodes['lf-top-alerts'];
    const alertNode = name => { const n = dom.newElement('div'); n.name = name; return n; };
    const shown = () => {
        const names = [];
        top.find(n => { if (n.name) names.push(n.name); return false; });
        return names;
    };
    const toggle = () => top.find(n => n.tagName === 'BUTTON' && /提醒/.test(n.textContent));
    const register = (...keys) => keys.forEach(k => layout.registerAlert(k, alertNode(k)));
    return { layout, top, shown, toggle, register, alertNode, calls };
}

const cases = {
    noAlertNoButton() {
        const { layout, shown, toggle } = env();
        layout.registerAlert('health', null);
        assert.deepEqual(shown(), []);
        assert.ok(!toggle());
    },
    oneAlertNoButton() {
        const { shown, toggle, register } = env();
        register('run');
        assert.deepEqual(shown(), ['run']);
        assert.ok(!toggle());
    },
    twoAlertsKeepTheImportantOne() {
        const { shown, toggle, register } = env();
        register('run', 'health');
        assert.deepEqual(shown(), ['health']);
        assert.equal(toggle().textContent, '另有 1 則提醒');
        assert.equal(toggle().getAttribute('aria-expanded'), 'false');
    },
    // 從精靈前往設定頁：「返回啟動精靈」不論有幾則更重要的告示都看得到，不佔那一則的名額
    returnToSetupStaysVisibleBesideMoreImportantAlerts() {
        const { shown, toggle, register } = env({ fromSetup: true });
        register('setup', 'run', 'health');
        assert.deepEqual(shown().sort(), ['health', 'setup']);
        assert.equal(toggle().textContent, '另有 1 則提醒');
        const plain = env();
        plain.register('setup', 'health');
        assert.deepEqual(plain.shown(), ['health'], '平常照排序只留一則');
    },
    fourAlertsExpandShowsAllAndSurvivesRerender() {
        const { layout, shown, toggle, register, alertNode } = env();
        register('setup', 'case-sync', 'run', 'health');
        assert.deepEqual(shown(), ['health']);
        assert.equal(toggle().textContent, '另有 3 則提醒');
        toggle().click();
        assert.deepEqual(shown(), ['health', 'run', 'case-sync', 'setup']);
        assert.equal(toggle().getAttribute('aria-expanded'), 'true');
        // 背景輪詢換掉告示節點後仍維持展開，且切換鈕還在
        layout.registerAlert('run', alertNode('run'));
        layout.registerAlert('health', alertNode('health'));
        assert.deepEqual(shown(), ['health', 'run', 'case-sync', 'setup']);
        toggle().click();
        assert.deepEqual(shown(), ['health']);
    },
    async setupGuideOnlyOnDashboard() {
        const other = env({ path: '/admin/users' });
        await other.layout.loadSetupGuide({});
        assert.deepEqual(other.calls, []);
        assert.equal(other.top.textContent, '');

        const home = env({ path: '/' });
        await home.layout.loadSetupGuide({});
        assert.ok(home.top.textContent.includes('下一步：郵件'));
        assert.ok(!home.top.textContent.includes('第二行說明'));
    },
    async skippedStepsHintDoesNotSayDone() {
        const home = env({ path: '/', steps: [{ id: 'ad', title: 'AD', skipped: true }, { id: 'mail', title: '郵件' }] });
        await home.layout.loadSetupGuide({});
        assert.ok(home.top.textContent.includes('已處理 1 / 2 步'), home.top.textContent);
        assert.ok(!home.top.textContent.includes('完成'), home.top.textContent);
    },
    async returnToWizardOnTargetPage() {
        const { layout, top } = env({ path: '/admin/users', fromSetup: true });
        await layout.loadSetupGuide({});
        assert.ok(top.textContent.includes('返回初始設定精靈'), top.textContent);
    }
};

const name = process.argv[2];
if (cases[name]) {
    await cases[name]();
    console.log(`PASS ${name}`);
} else {
    console.log(Object.keys(cases).join('\n'));
}
