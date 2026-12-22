/**
 * 初始設定精靈的「處理人員與派工」步驟：缺項逐項列出說明與連結；自動派工由管理員按下才開，
 * 儲存時只改這一欄。切出 setup.js 的相關函式，注入 DOM 與 API 替身執行。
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

const node = () => ({ children: [], textContent: '', append(...c) { this.children.push(...c); }, appendChild(c) { this.children.push(c); } });
const flat = n => [n, ...(n.children ?? []).flatMap(flat)];

const NO_POOL = { id: 'no-pool', detail: '沒有任何啟用中的派工池群組。', fixUrl: '/admin/groups', fixLabel: '前往群組與授權' };
const AUTO_OFF = { id: 'auto-dispatch-off', detail: '自動派工開關沒有開。', fixUrl: '/admin/settings#dispatch', fixLabel: '前往派工設定' };

function render(missing, put = async () => { }) {
    const spy = { puts: [], notes: [], loads: 0, restored: 0 };
    const control = (kind, text, variant, extra) => ({ kind, text, variant, children: [], ...extra });
    const stubs = {
        document: { createElement: node },
        appUrl: p => `/sub${p}`,
        button: (text, { variant, onClick }) => control('button', text, variant, { click: onClick }),
        linkButton: (text, href, { variant }) => control('link', text, variant, { href }),
        api: {
            get: async () => ({ revision: 7, autoDispatchEnabled: false, retentionDays: 90 }),
            put: async (url, body) => { spy.puts.push({ url, body }); return put(); }
        },
        withBusy: () => () => { spy.restored++; },
        toast: () => { },
        showNote: (_el, tone, text) => { if (tone) spy.notes.push({ tone, text }); },
        load: async () => { spy.loads++; }
    };
    const names = Object.keys(stubs);
    const body = [
        extract(setupSrc, 'function buildSetupTargetUrl'),
        extract(setupSrc, 'function renderDispatchMissing'),
        extract(setupSrc, 'async function enableAutoDispatch')
    ].join('\n');
    const fn = new Function(...names, `${body}\nreturn renderDispatchMissing;`)(...names.map(n => stubs[n]));
    const nodes = flat(fn(missing));
    return { spy, texts: nodes.map(n => n.textContent), controls: nodes.filter(n => n.kind) };
}

const cases = {
    missingItemsShowDetailAndLinkWithOnePrimary() {
        const { texts, controls } = render([NO_POOL, AUTO_OFF]);
        assert(texts.includes(NO_POOL.detail) && texts.includes(AUTO_OFF.detail));
        assert.equal(controls.find(c => c.text === '前往群組與授權').href, '/sub/admin/groups?from=setup');
        assert.equal(controls.find(c => c.text === '前往派工設定').href, '/sub/admin/settings?from=setup#dispatch');
        assert.equal(controls.find(c => c.text === '先看會派出哪些').href, '/sub/work-orders?section=dispatchable&from=setup#gaps');
        assert.deepEqual(controls.filter(c => c.variant === 'primary').map(c => c.text), ['前往群組與授權'], '一個步驟至多一顆主要按鈕');
    },
    async autoDispatchOnlySavesWhenPressed() {
        const { spy, controls } = render([AUTO_OFF]);
        assert.equal(spy.puts.length, 0, '畫出來不等於開啟');
        const enable = controls.find(c => c.kind === 'button');
        assert.equal(enable.variant, 'primary');
        await enable.click();
        assert.deepEqual(spy.puts, [{
            url: '/api/admin/settings',
            body: { revision: 7, autoDispatchEnabled: true, retentionDays: 90, expectedRevision: 7 }
        }]);
        assert.equal(spy.loads, 1);
    },
    async enableFailureShowsMessage() {
        const { spy, controls } = render([AUTO_OFF], async () => { throw new Error('設定已被其他人更新'); });
        await controls.find(c => c.kind === 'button').click();
        assert.deepEqual(spy.notes, [{ tone: 'error', text: '設定已被其他人更新' }]);
        assert.equal(spy.loads, 0);
        assert.equal(spy.restored, 1);
    }
};

const name = process.argv[2];
if (!name) { Object.keys(cases).forEach(key => console.log(key)); process.exit(0); }
if (!cases[name]) { console.error(`未知案例：${name}`); process.exit(2); }
await cases[name]();
console.log(`PASS ${name}`);
