/**
 * 排程設定表單的「分析本機主機」初始值：設定從未存過而主機已由 NetIQ 收集時預設不勾並說明；
 * 存過就照存的值。切出 runs.js 的 applyScheduleOptions 執行。
 */
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const jsRoot = path.resolve(scriptDir, '..', '..', 'LogForesight.Web', 'wwwroot', 'js', 'pages');
const runsSrc = fs.readFileSync(path.join(jsRoot, 'runs.js'), 'utf8').replaceAll('\r\n', '\n');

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

function apply(options, canMaintain = true) {
    const els = new Map();
    const el = id => {
        if (!els.has(id)) {
            const classes = new Set();
            els.set(id, {
                checked: undefined, textContent: '', value: '',
                classList: { toggle: (c, on) => { if (on) classes.add(c); else classes.delete(c); }, contains: c => classes.has(c) }
            });
        }
        return els.get(id);
    };
    const stubs = {
        document: { getElementById: el },
        canMaintainSchedule: canMaintain, aiAvailable: false,
        renderScheduleWindows: () => { }, renderAiWindowState: () => { }, renderAiWindowProposal: () => { }, applyBackfillDaysLimit: () => { },
        formatDateTime: v => v, formatUserName: v => v
    };
    const names = Object.keys(stubs);
    const fn = new Function(...names,
        `let scheduleWindows, scheduleAiWindows, localAnalysisEnabled;\n${extract(runsSrc, 'function applyScheduleOptions')}\nreturn applyScheduleOptions;`)(...names.map(n => stubs[n]));
    fn({ windows: [], aiWindows: [], enabled: false, localAnalysisEnabled: true, updatedAt: null, hasNetiqHosts: false, ...options });
    return {
        checked: el('schedule-local-analysis').checked,
        hintShown: !el('schedule-local-analysis-hint').classList.contains('d-none'),
        scopeText: el('run-now-scope-all-label').textContent
    };
}

const cases = {
    neverSavedWithNetiqHostsDefaultsOffWithHint() {
        const r = apply({ hasNetiqHosts: true });
        assert.equal(r.checked, false);
        assert.equal(r.hintShown, true);
        assert.match(r.scopeText, /等同排程觸發/);
        assert.doesNotMatch(r.scopeText, /已停用/, '還沒存檔：立即執行仍會分析本機，範圍說明照實際行為');
    },
    neverSavedWithoutNetiqHostsStaysOn() {
        const r = apply({ hasNetiqHosts: false });
        assert.equal(r.checked, true);
        assert.equal(r.hintShown, false);
    },
    savedKeepsSavedValue() {
        for (const saved of [true, false]) {
            const r = apply({ hasNetiqHosts: true, updatedAt: '2026-12-01T00:00:00', localAnalysisEnabled: saved });
            assert.equal(r.checked, saved);
            assert.equal(r.hintShown, false);
        }
    },
    readOnlyViewerSeesEffectiveValue() {
        const r = apply({ hasNetiqHosts: true }, false);
        assert.equal(r.checked, true);
        assert.equal(r.hintShown, false);
    }
};

const name = process.argv[2];
if (!name) { Object.keys(cases).forEach(key => console.log(key)); process.exit(0); }
if (!cases[name]) { console.error(`未知案例：${name}`); process.exit(2); }
await cases[name]();
console.log(`PASS ${name}`);
