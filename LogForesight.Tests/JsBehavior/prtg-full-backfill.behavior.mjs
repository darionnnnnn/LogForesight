import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { installDom } from './mini-dom.mjs';

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const repoRoot = path.resolve(scriptDir, '..', '..');
const source = fs.readFileSync(path.join(repoRoot, 'LogForesight.Web', 'wwwroot', 'js', 'pages', 'prtg-admin.js'), 'utf8').replaceAll('\r\n', '\n');

function extractFunction(declaration) {
    const start = source.indexOf(declaration);
    assert(start >= 0, `找不到 production 函式：${declaration}`);
    const open = source.indexOf('{', start);
    let depth = 0;
    for (let i = open; i < source.length; i++) {
        if (source[i] === '{') depth++;
        else if (source[i] === '}' && --depth === 0) return source.slice(start, i + 1);
    }
    throw new Error(`production 函式未閉合：${declaration}`);
}

// 只替身 getElementById：這兩個函式不碰其他 DOM API
function load(elements) {
    const document = { getElementById: id => elements[id] ?? null };
    const factory = new Function('document', `${extractFunction('function fullBackfillRedoChecked()')}
${extractFunction('function syncFullBackfillStart(preview)')}
return { syncFullBackfillStart };`);
    return factory(document);
}

const ui = fs.readFileSync(path.join(repoRoot, 'LogForesight.Web', 'wwwroot', 'js', 'core', 'ui.js'), 'utf8').replaceAll('\r\n', '\n');

/** 整段 bindFullBackfill 接 production withBusy，回傳「啟動」按鈕與按下它的函式 */
async function launch(post) {
    const dom = installDom();
    const withBusy = new Function(`${/^export (function withBusy\([\s\S]*?^\})/m.exec(ui)[1]}\nreturn withBusy;`)();
    const elements = {
        'prtg-full-backfill-preview': dom.newElement('button'),
        'prtg-full-backfill-start': dom.newElement('button'),
        'prtg-full-backfill-preview-result': dom.newElement('div')
    };
    const start = elements['prtg-full-backfill-start'];
    start.appendChild(document.createTextNode('確認並開始全量回填'));   // 同瀏覽器：按鈕字是子節點，withBusy 才換得回
    const getById = document.getElementById;
    document.getElementById = id => elements[id] ?? getById(id);
    const preview = { previewId: 'p', completedDays: 0, dayCount: 1, fromDate: '2026-01-01', toDate: '2026-01-02', estimatedHistoricRequests: 1, historicQuotaLowerBoundSeconds: 1, stateChangeObjects: 0 };
    const seen = [];
    new Function('document', 'withBusy', 'api', 'toast', 'confirmAction', 'formatNumber', 'renderFullBackfillPreview',
        `let fullBackfillPreview = null;\n${extractFunction('function fullBackfillRedoChecked()')}\n${extractFunction('function syncFullBackfillStart(preview)')}\n${extractFunction('function bindFullBackfill()')}\nbindFullBackfill();`)(
        document, withBusy, { get: async () => preview, post: async () => { seen.push(start.textContent); return post(); } },
        () => { }, async () => true, String, () => { });
    await elements['prtg-full-backfill-preview'].listeners.click[0]({ currentTarget: elements['prtg-full-backfill-preview'] });
    start.disabled = false;
    await start.listeners.click[0]({ currentTarget: start });
    return { start, seen };
}

const cases = {
    async startButtonTextReturnsAfterLaunch() {
        for (const post of [async () => ({}), async () => { throw new Error('伺服器忙碌'); }]) {
            const { start, seen } = await launch(post);
            assert.deepEqual(seen, ['啟動中']);
            assert.equal(start.textContent, '確認並開始全量回填');
        }
    },
    startButtonFollowsCompletionAndRedo() {
        const start = { disabled: false };
        const hint = { hidden: true };
        const redo = { checked: false };
        const { syncFullBackfillStart } = load({ 'prtg-full-backfill-start': start, 'prtg-full-backfill-redo-hint': hint, 'prtg-full-backfill-redo': redo });

        // 全部完成、沒勾全部重做：後端必拒，按鈕停用並顯示說明
        syncFullBackfillStart({ previewId: 'p', completedDays: 2, dayCount: 2 });
        assert.equal(start.disabled, true);
        assert.equal(hint.hidden, false);

        // 勾了全部重做：可以送出
        redo.checked = true;
        syncFullBackfillStart({ previewId: 'p', completedDays: 2, dayCount: 2 });
        assert.equal(start.disabled, false);
        assert.equal(hint.hidden, true);

        // 只完成部分：不必勾也能送出
        redo.checked = false;
        syncFullBackfillStart({ previewId: 'p', completedDays: 1, dayCount: 2 });
        assert.equal(start.disabled, false);

        // 沒有預覽 id 一律停用
        syncFullBackfillStart({ previewId: '', completedDays: 0, dayCount: 2 });
        assert.equal(start.disabled, true);
    },
    noCompletedDaysHasNoRedoCheckbox() {
        const start = { disabled: true };
        const { syncFullBackfillStart } = load({ 'prtg-full-backfill-start': start });
        syncFullBackfillStart({ previewId: 'p', completedDays: 0, dayCount: 3 });
        assert.equal(start.disabled, false);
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
