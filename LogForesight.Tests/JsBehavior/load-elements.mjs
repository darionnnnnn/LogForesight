/**
 * 載入 production 的 core/elements.js（disclosure、metaLine、statusNote）給行為測試用。
 * 只把 `import { icon } from './ui.js'` 換成替身——ui.js 牽動 paths／storage，與元素行為無關。
 * 多支測試（elements、collapsible-text、record-detail-issue-cell）共用這一份載入方式，
 * elements.js 的匯入改了只改這裡。動態出口 core/motion.js 用真正的程式（沒有其他匯入，直接併入）。
 */
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const repoRoot = path.resolve(scriptDir, '..', '..');
const IMPORT_LINE = "import { icon } from './ui.js';";
const MOTION_LINE = "import { reveal } from './motion.js';";

/** production 的 core/motion.js 原始碼，去掉 export，供切函式的測試併入 */
export const motionSource = () =>
    fs.readFileSync(path.join(repoRoot, 'LogForesight.Web', 'wwwroot', 'js', 'core', 'motion.js'), 'utf8').replaceAll('\r\n', '\n').replace(/^export /gm, '');

/** production 的 core/motion.js（不碰其他模組，可直接匯入）：切函式執行的頁面片段以參數帶入它的出口 */
export const motion = await import(pathToFileURL(path.join(repoRoot, 'LogForesight.Web', 'wwwroot', 'js', 'core', 'motion.js')).href);

/** production 的 ui.js button()：頁面模組的按鈕工廠（icon 換替身、ICON_FALLBACK_LABELS 給空表） */
export function loadButton(dom) {
    const source = fs.readFileSync(path.join(repoRoot, 'LogForesight.Web', 'wwwroot', 'js', 'core', 'ui.js'), 'utf8').replaceAll('\r\n', '\n');
    const start = source.indexOf('export function button(');
    assert(start >= 0, 'ui.js 找不到 button()');
    const open = source.indexOf('{', source.indexOf(')', start));
    let depth = 0, end = open;
    for (; end < source.length; end++) {
        if (source[end] === '{') depth++;
        else if (source[end] === '}' && --depth === 0) break;
    }
    const body = source.slice(start, end + 1).replace(/^export /, '');
    const iconStub = name => { const svg = dom.newElement('svg'); svg.setAttribute('data-icon', name); return svg; };
    return new Function('document', 'icon', 'ICON_FALLBACK_LABELS', `${body}\nreturn button;`)(document, iconStub, {});
}

export function loadElements(dom) {
    const source = fs.readFileSync(path.join(repoRoot, 'LogForesight.Web', 'wwwroot', 'js', 'core', 'elements.js'), 'utf8').replaceAll('\r\n', '\n');
    assert(source.includes(IMPORT_LINE), 'elements.js 的 ui.js 匯入改了，load-elements.mjs 的替身要跟著改');
    const iconStub = name => { const svg = dom.newElement('svg'); svg.setAttribute('data-icon', name); return svg; };
    assert(source.includes(MOTION_LINE), 'elements.js 的 motion.js 匯入改了，load-elements.mjs 要跟著改');
    const body = `${motionSource()}\n${source.replace(IMPORT_LINE, '').replace(MOTION_LINE, '').replace(/^export /gm, '')}`;
    return new Function('icon', `${body}\nreturn { disclosure, filterDisclosure, metaLine, statusNote, roleText, fact };`)(iconStub);
}
