// UI 截圖與版面量測工具（docs/archive/FEEDBACK-69-PLAN.md A-0）。
//
// 以無頭 Edge 加 Node 內建 WebSocket 走 Chrome DevTools Protocol，零第三方相依。
// 逐情境 × 寬度 × 字級截整頁圖，並量測六項「0 才通過」的版面指標：
//   hscroll  頁面水平捲軸
//   overflow 元素超出所屬卡片或表格格子右緣，或文字溢出自身方框而越過格子右緣（中間有宣告捲動或裁切的容器不算）
//   target   可點擊元素小於 24×24（行內文字連結依 WCAG 2.5.8 例外不算）
//   console  console error、未攔截例外、失敗或 4xx/5xx 的網路請求
//   stuck    頁面停在骨架列（載入中）或錯誤狀態
//   assert   情境步驟中的斷言失敗
//
// 用法：
//   node ui-shots.mjs --base http://localhost:5099 --scenarios scenarios.json --out <目錄>
//     [--fixture <資料集目錄>] [--matrix full|widths|quick|screens|fontscale] [--only 情境名稱子字串] [--edge <msedge.exe>] [--font-default <px>] [--no-fail]
// 情境檔格式見 ui-scenarios.json；--fixture 另讀資料集產生的 ui-fixture-scenarios.json（路徑含相對今天的日期，不進版控）。
// 情境的 widths 項目可寫數字（寬度，視窗高度取 --height）或 { width, height }（指定視窗高度，量一屏內看完的頁）。
// 矩陣：full＝五個寬度＋375／1280 的小、大字級；widths＝五個寬度、字級中；quick＝1280 一格；
//   screens＝FHD 1920×1080、2K 2560×1440、4K 3840×2160 三種螢幕（視窗高度跟著螢幕，字級中）；
//   fontscale＝特大在五個寬度、最大在 1280／1920／2560（最大只保證 1600px 以上，1280 用來確認較窄時仍可操作）。
// 輸出 <out>/summary.json、<out>/<情境>/<寬>-<字級>[-print].png（整頁）與 <寬>-<字級>-first.png（首屏，即視窗看到的範圍）。
// --font-default：模擬使用者把瀏覽器預設字級改成指定 px（驗證頁面尊重瀏覽器字級設定）。
// 整頁截圖先把視窗撐到整頁高度再拍，不用 captureBeyondViewport：後者在截圖當下改變版面尺寸，
//   部分頁面會重新排版成較小的字級，Chart.js 也會因尺寸改變從 0 重播動畫，拍到空白的圖表。
// 任一量測項非零時結束代碼為 1（--no-fail 時一律 0）。
//
// 輪詢穩定性（排程作業、PRTG 維護）用三個步驟組合：
//   { patchApi: { "<網址片段>": { 欄位: 值 } }, }  以真實回應為底覆蓋欄位（"$now-90" ＝ 90 秒前的 ISO 時間），
//       同時登記為「新文件載入前先安裝」，所以接著 { reload: true } 後頁面第一次載入就看到被覆蓋的資料（例如執行中）
//   { clickIf: "選擇器" }                            選擇器有符合才點（不符合不算失敗）
//   { markRect: ["選擇器", …] }                      記下元素的頁面座標與大小
//   { sameRect: 0.5 }                                與 markRect 比對，位置或大小差超過容許值（px）就是失敗
//
// 離開頁面提醒（瀏覽器原生 beforeunload 對話框量不到）：
//   { beforeUnload: true|false }                     在頁面派送可取消的 beforeunload 事件，斷言頁面是否掛了「有未儲存變更」的提醒
//                                                    （true＝處理常式呼叫了 preventDefault；不會真的離開頁面）
// 流程：patchApi → reload → waitFor（執行中的畫面出現）→ markRect → wait（一個輪詢週期以上）→ sameRect。
//
// 載入中與錯誤狀態：
//   { faultApi: { delay: { "<網址片段>": 毫秒 }, fail: { "<網址片段>": 狀態碼 } } }  接著 { reload: true }，
//       頁面載入時該 API 延遲回應或直接回失敗（失敗回應的狀態碼要列進情境的 allowStatus，頁面記下的錯誤以 allowConsole 子字串排除）
//
// 任意量測：
//   { evalAssert: "函式本體" }                       在頁面執行，回傳 null 通過、回傳字串即為失敗訊息（例：圖示外框落在按鈕內、字高下限）
//   { hover: "選擇器" }                              真實滑鼠移入該元素（:hover 會成立）；{ hover: null } 移到視窗左上角離開所有元素
//   { key: "Enter" | "Escape" | "ArrowDown" | "ArrowUp" | "Tab" | " " }   真實按鍵，送給目前有焦點的元素
//
// 填表與送出（找不到元素一律失敗，沒有條件式版本；送出用 click 點按鈕）：
//   { type: ["選擇器", "文字"] }                     設定輸入欄的值並觸發 input／change
//   { select: ["選擇器", "值或顯示文字"] }           下拉選值：先比 option 的 value、再比顯示文字；下拉或選項不存在都是失敗
//
// 過程動畫：情境標 "motion": true 時不模擬「減少動態」，並先當作使用者已操作過頁面。步驟之間會等頁面靜止，要量動畫途中的狀態，
//   在同一個 evalAssert 內觸發並取樣（可回傳 Promise），例如點擊後立刻讀 document.getAnimations()。
//   "untouched": true                                量「還沒操作過」的頁面（進頁時不該自己動）
//   { media: "print" }                               中途切成列印樣式：量開著的頁面拿去印時的樣子
//   { resize: { width: 900, height: 900 } }          中途改視窗大小：量開著的面板或視窗遇到縮放時的樣子（height 可省略；下一個情境會重設）
//   { steady: { click: "選擇器", keep: ["選擇器"], sideways: 0, jump: 0 } }
//                                                    按下去，把過程停在幾個時間點逐一比對畫面上原有的元素：
//                                                    開頭、途中與最後一格不得跳動、不得橫移、不得超出起點與終點、內容不得晚到再推一次；
//                                                    等資料回來才開始的動畫，從它自己的第一格量起。
//                                                    按的那一顆與 keep 列的元素（例：主要按鈕）前後位置不變。容許值預設 2px（橫移與晚到 4px），
//                                                    sideways／jump 放寬橫移與垂直跳動（要在情境名稱說明為什麼）。畫面沒有任何變化算失敗，避免沒點到卻恆綠。
//                                                    follow: true：按的是清單尾端的「顯示其餘」，跟著內容往下走，不比對它自己的位置。
//                                                    視窗內的操作只比對視窗內的元素；select: ["選擇器", "值"] 可取代 click
//
// 全域斷言（每個情境都跑）：tools/ui-global-asserts.json（[{ name, body }]，body 同 evalAssert 的函式本體），
//   在頁面載入完成後與情境步驟跑完後各執行一次，失敗計入 assert 項（不另增量測項）。
//   --global <檔案> 改用別的清單；--no-global 不跑。

import { spawn } from 'node:child_process';
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

const args = parseArgs(process.argv.slice(2));
const base = (args.base || 'http://localhost:5041').replace(/\/$/, '');
const outDir = args.out || join(tmpdir(), 'lf-ui-shots');
const edgePath = args.edge || 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe';
const fixtureScenarios = args.fixture
    ? JSON.parse(readFileSync(join(args.fixture, 'ui-fixture-scenarios.json'), 'utf8')).scenarios
        // 停用與已合併的主機本來就打不開（詳情 API 回 404、畫面顯示錯誤態），不是版面情境
        .filter(s => !['host.disabled', 'host.tomb'].includes(s.Key))
        .map(s => ({ name: s.Key, role: s.Role || 'ui-admin', path: s.Path }))
    : [];
// 情境檔的 path 可寫成 "fixture:<資料集情境鍵>"，執行時換成資料集裡的實際網址（日期相對今天，不寫死在情境檔）
const fixturePaths = new Map(fixtureScenarios.map(s => [s.name, s.path]));
const globalAsserts = args['no-global'] ? []
    : JSON.parse(readFileSync(args.global || new URL('./ui-global-asserts.json', import.meta.url), 'utf8'));
const scenarios = [...JSON.parse(readFileSync(args.scenarios || new URL('./ui-scenarios.json', import.meta.url), 'utf8')), ...fixtureScenarios]
    .filter(s => !args.only || s.name.includes(args.only))
    .filter(s => {
        if (!s.path.startsWith('fixture:') || fixturePaths.has(s.path.slice(8))) return true;
        // 給了資料集卻找不到鍵＝情境寫錯，不能靜默少量一個
        if (args.fixture) console.warn(`略過「${s.name}」：資料集沒有 ${s.path.slice(8)}`);
        return false;
    })
    .map(s => (s.path.startsWith('fixture:') ? { ...s, path: fixturePaths.get(s.path.slice(8)) } : s));

const FULL_MATRIX = [
    ...[375, 768, 1280, 1920, 2560].map(width => ({ width, scale: 'medium' })),
    ...[375, 1280].flatMap(width => ['small', 'large'].map(scale => ({ width, scale })))
];
const WIDTHS_MATRIX = [375, 768, 1280, 1920, 2560].map(width => ({ width, scale: 'medium' }));
const QUICK_MATRIX = [{ width: 1280, scale: 'medium' }];
const FONTSCALE_MATRIX = [
    ...[375, 768, 1280, 1920, 2560].map(width => ({ width, scale: 'xlarge' })),
    ...[1280, 1920, 2560].map(width => ({ width, scale: 'xxlarge' }))
];
const SCREENS_MATRIX = [[1920, 1080], [2560, 1440], [3840, 2160]].map(([width, height]) => ({ width, height, scale: 'medium' }));
const VIEWPORT_HEIGHT = Number(args.height) || 900;   // --height 800 之類：量「一屏內看完」的頁（報表）
const MAX_SHOT_HEIGHT = 16000;
const METRICS = ['hscroll', 'overflow', 'target', 'console', 'stuck', 'assert'];

const sleep = ms => new Promise(r => setTimeout(r, ms));

function parseArgs(list) {
    const out = {};
    for (let i = 0; i < list.length; i++) {
        if (!list[i].startsWith('--')) continue;
        const key = list[i].slice(2);
        const next = list[i + 1];
        if (next === undefined || next.startsWith('--')) out[key] = true;
        else { out[key] = next; i++; }
    }
    return out;
}

// ── CDP 連線 ───────────────────────────────────────────────────────────────

async function launchBrowser() {
    const profile = mkdtempSync(join(tmpdir(), 'lf-edge-'));
    const proc = spawn(edgePath, ['--headless=new', '--remote-debugging-port=0', `--user-data-dir=${profile}`,
        '--no-first-run', '--no-default-browser-check', '--disable-gpu', '--disable-extensions', '--disable-component-extensions-with-background-pages', '--hide-scrollbars', '--force-color-profile=srgb',
        '--font-render-hinting=none', 'about:blank'], { stdio: 'ignore' });
    let page;
    for (let i = 0; i < 100 && !page; i++) {
        // 連接埠由瀏覽器自己挑、寫在自己的設定檔目錄：自己猜號碼會撞上別人開著的瀏覽器，連進去操作到別人的分頁
        try {
            const port = readFileSync(join(profile, 'DevToolsActivePort'), 'utf8').split('\n')[0];
            page = (await (await fetch(`http://127.0.0.1:${port}/json/list`)).json()).find(t => t.type === 'page');
        } catch { /* 還沒起來 */ }
        if (!page) await sleep(200);
    }
    if (!page) throw new Error('Edge 沒有在 20 秒內開出可連線的分頁，確認 --edge 路徑');
    const ws = new WebSocket(page.webSocketDebuggerUrl);
    await new Promise((resolve, reject) => { ws.addEventListener('open', resolve, { once: true }); ws.addEventListener('error', reject, { once: true }); });

    let seq = 0;
    const pending = new Map();
    const listeners = new Set();
    ws.addEventListener('message', e => {
        const msg = JSON.parse(e.data);
        if (msg.id && pending.has(msg.id)) {
            const { resolve, reject } = pending.get(msg.id);
            pending.delete(msg.id);
            msg.error ? reject(new Error(`${msg.error.message}`)) : resolve(msg.result);
        } else if (msg.method) {
            for (const fn of listeners) fn(msg);
        }
    });
    const send = (method, params = {}) => new Promise((resolve, reject) => {
        const id = ++seq;
        pending.set(id, { resolve, reject });
        ws.send(JSON.stringify({ id, method, params }));
    });
    // 情境動過表單後離開，瀏覽器會跳「有未儲存變更」的原生確認框；沒有人按的話，下一次換頁就永遠等不到回應
    listeners.add(msg => {
        if (msg.method !== 'Page.javascriptDialogOpening') return;
        send('Page.handleJavaScriptDialog', { accept: msg.params.type === 'beforeunload' }).catch(() => { });
    });
    const close = () => {
        try { ws.close(); } catch { /* 已關 */ }
        proc.kill();
        setTimeout(() => { try { rmSync(profile, { recursive: true, force: true }); } catch { /* Edge 還鎖著檔，留在暫存區 */ } }, 1500);
    };
    await Promise.all(['Page.enable', 'Runtime.enable', 'Network.enable', 'Log.enable'].map(m => send(m)));
    await send('Emulation.setFocusEmulationEnabled', { enabled: true });   // 使用者看的頁面一定有焦點；不模擬的話 focusin 不觸發，焦點類情境時好時壞
    if (args['font-default']) await send('Page.setFontSizes', { fontSizes: { standard: Number(args['font-default']) } });
    return { send, on: fn => listeners.add(fn), off: fn => listeners.delete(fn), close };
}

async function evaluate(browser, expression) {
    const r = await browser.send('Runtime.evaluate', { expression, returnByValue: true, awaitPromise: true });
    if (r.exceptionDetails) throw new Error(`頁面內執行失敗：${r.exceptionDetails.exception?.description || r.exceptionDetails.text}`);
    return r.result.value;
}

/**
 * 等網路靜止：連續 500ms 沒有「剛發出的」請求（上限 20 秒），再等字型；有 canvas 時多等圖表動畫。
 * 在途超過 2 秒的請求不算（頁面的長輪詢、徽章輪詢會一直掛著，等它們就永遠等不到靜止）。
 */
async function settle(browser, inflight) {
    const deadline = Date.now() + 20000;
    let quietSince = Date.now();
    while (Date.now() < deadline) {
        const now = Date.now();
        const fresh = [...inflight.values()].some(started => now - started < 2000);
        if (fresh) quietSince = now;
        else if (now - quietSince >= 500) break;
        await sleep(100);
    }
    await evaluate(browser, 'document.fonts ? document.fonts.ready.then(() => true) : true');
    if (await evaluate(browser, '!!document.querySelector("canvas")')) await sleep(1200);
    else await sleep(200);
}

// ── 頁面內量測（序列化後在頁面執行）──────────────────────────────────────

function pageMeasure() {
    const path = el => {
        const parts = [];
        for (let n = el; n && n.nodeType === 1 && parts.length < 4; n = n.parentElement) {
            let s = n.tagName.toLowerCase();
            if (n.id) { s += `#${n.id}`; parts.unshift(s); break; }
            const cls = [...n.classList].filter(c => !c.startsWith('d-') && !/^(m|p)[tbsexy]?-\d$/.test(c)).slice(0, 2);
            if (cls.length) s += `.${cls.join('.')}`;
            parts.unshift(s);
        }
        return parts.join(' > ');
    };
    const visible = el => {
        const r = el.getBoundingClientRect();
        if (r.width === 0 && r.height === 0) return false;
        const cs = getComputedStyle(el);
        return cs.visibility !== 'hidden' && cs.display !== 'none' && !el.closest('[hidden], .visually-hidden, .visually-hidden-focusable:not(:focus, :focus-within), .modal:not(.show)');
    };
    const doc = document.documentElement;
    const result = { hscroll: [], overflow: [], target: [], stuck: [] };

    if (doc.scrollWidth > doc.clientWidth + 1) {
        // 一併指出最外層撐出視窗的元素（祖先沒有超出的那一層），修的時候才知道從哪裡下手
        const culprits = [...document.querySelectorAll('body *')].filter(el => {
            if (el.getBoundingClientRect().right <= doc.clientWidth + 1 || !visible(el)) return false;
            for (let n = el.parentElement; n && n !== document.body; n = n.parentElement) {
                if (getComputedStyle(n).overflowX !== 'visible') return false;
                if (n.getBoundingClientRect().right > doc.clientWidth + 1) return false;
            }
            return true;
        }).slice(0, 3).map(el => `${path(el)} 右緣 ${Math.round(el.getBoundingClientRect().right)}`);
        result.hscroll.push(`scrollWidth ${doc.scrollWidth} > clientWidth ${doc.clientWidth}${culprits.length ? '：' + culprits.join('；') : ''}`);
    }

    // 元素超出所屬卡片／表格格子右緣：只看有自己文字或是替換元素的節點，避免父子重複計數
    const leaves = [...document.querySelectorAll('body *')].filter(el =>
        ['IMG', 'SVG', 'svg', 'CANVAS', 'INPUT', 'SELECT', 'TEXTAREA', 'BUTTON'].includes(el.tagName)
        || [...el.childNodes].some(n => n.nodeType === 3 && n.textContent.trim()));
    for (const el of leaves) {
        const box = el.parentElement?.closest('td, th, .lf-card, .card, .modal-content');
        if (!box || !visible(el)) continue;
        let clipped = false;
        for (let n = el.parentElement; n && n !== box; n = n.parentElement) {
            const ox = getComputedStyle(n).overflowX;
            if (ox !== 'visible') { clipped = true; break; }
        }
        if (clipped || getComputedStyle(box).overflowX !== 'visible') continue;
        const r = el.getBoundingClientRect();
        const b = box.getBoundingClientRect();
        if (r.right > b.right + 1) { result.overflow.push(`${path(el)} 超出 ${path(box)} ${Math.round(r.right - b.right)}px`); continue; }
        // 方框在格子內、文字卻溢出方框：格線欄 minmax(0, 1fr) 把最小寬度算成 0，不斷行的長值會蓋到隔壁欄，
        // 但元素自己的方框仍在格子裡，上一條量不到（第 73 輪 D：重點問題的帳號值蓋住趨勢與處理狀態欄）
        const cs = getComputedStyle(el);
        if (cs.display !== 'inline' && cs.overflowX === 'visible' && el.clientWidth > 0 && el.scrollWidth > el.clientWidth + 1
            && r.left + el.scrollWidth > b.right + 1) {
            result.overflow.push(`${path(el)} 文字溢出自身方框 ${el.scrollWidth - el.clientWidth}px（超出 ${path(box)}）`);
        }
    }

    const targets = document.querySelectorAll('a[href], button, [role="button"], input:not([type="hidden"]), select, summary, [tabindex="0"]');
    for (const el of targets) {
        if (!visible(el) || el.disabled) continue;
        if (el.id === 'lf-skip-link') continue;   // 「跳到主要內容」平時縮成 1px，取得焦點才放大，不是滑鼠的點擊目標
        const cs = getComputedStyle(el);
        if (el.tagName === 'A' && cs.display === 'inline') continue;   // WCAG 2.5.8 行內例外
        // 有可見 <label> 的勾選框／單選鈕：點標籤也會切換，等同擴大的點擊範圍（WCAG 2.5.8 的同等控制例外）
        if (el.tagName === 'INPUT' && /^(checkbox|radio)$/.test(el.type) && [...(el.labels || [])].some(l => visible(l) && l.getBoundingClientRect().height >= 20)) continue;
        const r = el.getBoundingClientRect();
        if (r.width < 23.5 || r.height < 23.5) result.target.push(`${path(el)} ${Math.round(r.width)}×${Math.round(r.height)}`);
    }

    for (const el of document.querySelectorAll('.lf-skeleton, .lf-error')) {
        if (visible(el)) result.stuck.push(path(el));
    }

    const sheets = [...document.styleSheets].reduce((sum, s) => { try { return sum + [...s.cssRules].reduce((a, r) => a + r.cssText.length, 0); } catch { return sum; } }, 0);
    const content = document.querySelector('.lf-content');
    // contentOverflowY：主內容區被內容撐出的高度（一屏化頁面 > 0 代表要在內容區內捲動）
    return { ...result, observe: { domNodes: document.getElementsByTagName('*').length, cssChars: sheets, contentOverflowY: content ? content.scrollHeight - content.clientHeight : 0 } };
}

function assertInPage(spec) {
    const els = [...document.querySelectorAll(spec.sel)];
    const shown = els.filter(el => {
        const r = el.getBoundingClientRect();
        return (r.width > 0 || r.height > 0) && getComputedStyle(el).visibility !== 'hidden';
    });
    if (spec.visible === true && shown.length === 0) return `預期可見：${spec.sel}`;
    if (spec.visible === false && shown.length > 0) return `預期不可見：${spec.sel}（${shown.length} 個可見）`;
    if (spec.count !== undefined && els.length !== spec.count) return `預期 ${spec.count} 個 ${spec.sel}，實際 ${els.length}`;
    if (spec.text !== undefined && !els.some(el => el.textContent.includes(spec.text))) return `${spec.sel} 不含文字「${spec.text}」`;
    if (spec.notText !== undefined && els.some(el => el.textContent.includes(spec.notText))) return `${spec.sel} 不應含文字「${spec.notText}」`;
    if (spec.style) {
        for (const [prop, value] of Object.entries(spec.style)) {
            const el = els[0];
            const actual = el ? getComputedStyle(el).getPropertyValue(prop).trim() : '(無元素)';
            if (actual !== value) return `${spec.sel} 的 ${prop} 預期 ${value}，實際 ${actual}`;
        }
    }
    return null;
}

// ── 步驟 ─────────────────────────────────────────────────────────────────

/** 頁面內：以真實回應為底覆蓋欄位的 fetch 包裝（輪詢穩定情境用）；"$now-N" 換成 N 秒前的 ISO 時間 */
function installApiPatch(patches) {
    if (window.__lfPatches) { window.__lfPatches = patches; return true; }
    window.__lfPatches = patches;
    const realFetch = window.fetch.bind(window);
    const resolve = v => (typeof v === 'string' && v.startsWith('$now-') ? new Date(Date.now() - Number(v.slice(5)) * 1000).toISOString() : v);
    window.fetch = async (input, init) => {
        const response = await realFetch(input, init);
        const url = typeof input === 'string' ? input : input.url;
        for (const [part, patch] of Object.entries(window.__lfPatches)) {
            if (!response.ok || !url.includes(part)) continue;
            const data = await response.clone().json();
            const overrides = Object.fromEntries(Object.entries(patch).map(([k, v]) => [k, resolve(v)]));
            // API 信封是 { success, data }：覆蓋的是 data 內的欄位
            const merged = data && data.data && typeof data.data === 'object' && !Array.isArray(data.data)
                ? { ...data, data: { ...data.data, ...overrides } }
                : { ...data, ...overrides };
            return new Response(JSON.stringify(merged), { status: response.status, headers: response.headers });
        }
        return response;
    };
    return true;
}

/**
 * 頁面內：讓符合網址片段的 API 延遲回應或直接失敗（載入中、錯誤狀態情境用）。
 * spec = { delay: { "<網址片段>": 毫秒 }, fail: { "<網址片段>": HTTP 狀態碼 } }；同一頁再呼叫一次會換成新的設定。
 */
function installApiFault(spec) {
    if (window.__lfFaults) { window.__lfFaults = spec; return true; }
    window.__lfFaults = spec;
    const realFetch = window.fetch.bind(window);
    window.fetch = async (input, init) => {
        const url = typeof input === 'string' ? input : input.url;
        for (const [part, status] of Object.entries(window.__lfFaults.fail || {})) {
            if (url.includes(part)) {
                return new Response(JSON.stringify({ success: false, error: { code: 'UI_FAULT', message: '量測工具模擬的失敗' } }),
                    { status: Number(status), headers: { 'Content-Type': 'application/json' } });
            }
        }
        for (const [part, ms] of Object.entries(window.__lfFaults.delay || {})) {
            if (url.includes(part)) await new Promise(r => setTimeout(r, Number(ms)));
        }
        return realFetch(input, init);
    };
    return true;
}

/** 頁面內：各選擇器第一個元素的頁面座標與大小（找不到回 null） */
function measureRects(selectors) {
    return selectors.map(sel => {
        const el = document.querySelector(sel);
        if (!el) return null;
        const r = el.getBoundingClientRect();
        const round = n => Math.round(n * 10) / 10;
        return { x: round(r.left + window.scrollX), y: round(r.top + window.scrollY), width: round(r.width), height: round(r.height) };
    });
}

/** sameRect 比對的選擇器＝最近一個 markRect 的選擇器 */
function marksSelectors(steps, current) {
    const list = steps.slice(0, steps.indexOf(current)).filter(s => s.markRect);
    return list[list.length - 1].markRect;
}

/** steady 的取樣器：裝在頁面上，動畫一出現就停住，由 at(毫秒) 逐點前進。顏色類過渡不影響版面，不管 */
function installSteadyProbe(spec) {
    const target = document.querySelector(spec.click || spec.select[0]);
    if (!target) return `找不到要操作的元素：${spec.click || spec.select[0]}`;
    const inModal = document.querySelector('.modal.show');
    const host = target.closest('.modal.show, .offcanvas.show') || inModal || document.querySelector('main') || document.body;
    const kinds = 'button,input,select,textarea,label,a.btn,h1,h2,h3,h4,h5,h6,p,summary,li,td,tr,canvas,legend,nav,.lf-card,.lf-card__header,.modal-content,.modal-footer,.alert,.lf-badge,.form-text,.lf-text-meta';
    const keep = (spec.keep || []).map(sel => [sel, document.querySelector(sel)]);
    const lost = keep.find(([, el]) => !el);
    if (lost) return `keep 找不到元素：${lost[0]}`;
    const els = [...new Set([target, ...keep.map(k => k[1]), host, ...host.querySelectorAll(kinds)])].slice(0, 1500);
    const page = target.closest('.modal') ? () => 0 : () => window.scrollY;
    const snap = () => els.map(el => {
        if (!el.isConnected || !el.checkVisibility({ visibilityProperty: true })) return null;
        const r = el.getBoundingClientRect();
        return { x: r.left, y: r.top + page(), h: r.height };
    });
    const probe = window.__steady = { target, keep, els, snap, frames: [], slips: [], starts: new WeakMap(), now: 0, top: 0 };
    const still = /^(offset|computedOffset|easing|composite|opacity|transform|rotate|scale|translate|visibility|display)$/;
    // 每段動畫從自己開始的那一刻算起：等資料才展開的那一段比別人晚，用同一個時間點會跳過它的第一格。
    // 回傳還沒跑完的有幾段；moving 另記其中會推動版面的（箭頭轉向、淡入不算）
    probe.hold = () => {
        let running = 0;
        probe.moving = 0;
        for (const a of document.getAnimations()) {
            const timing = a.effect?.getTiming();
            if (!timing || timing.iterations === Infinity || /^(color|background|border-(?:\w+-)*color|box-shadow|outline)/.test(a.transitionProperty || '')) continue;
            if (!probe.starts.has(a)) probe.starts.set(a, probe.now);
            const last = timing.delay + timing.duration - 1;
            const at = probe.now - probe.starts.get(a);
            if (at < last) {
                running++;
                if (a.effect.getKeyframes().some(k => Object.keys(k).some(name => !still.test(name)))) probe.moving++;
            }
            a.pause();
            a.currentTime = Math.min(at, last);
        }
        return running;
    };
    // 按的那一顆太靠近上下緣就捲到中間：在最下緣時，被推走的東西都在畫面外，等於沒量到。
    // 全站有平滑捲動，不指定 instant 會在還沒捲到位時就開始比對
    const spot = target.getBoundingClientRect();
    if (spot.top < innerHeight * 0.1 || spot.bottom > innerHeight * 0.75) target.scrollIntoView({ block: 'center', behavior: 'instant' });
    probe.top = page();
    const at = target.getBoundingClientRect();
    if (at.bottom <= 0 || at.top >= innerHeight) return '要按的那一顆捲不進畫面，等於沒量到';
    probe.before = snap();
    probe.timer = setInterval(probe.hold, 0);
    if (spec.select) {
        const option = [...target.options].find(o => o.value === spec.select[1] || o.text.trim() === spec.select[1]);
        if (!option) return `下拉沒有這個選項：${spec.select[1]}`;
        target.value = option.value;
        target.dispatchEvent(new Event('change', { bubbles: true }));
    } else target.click();
    return null;
}

/**
 * 前進到 ms 並記一格，回傳還有沒有沒跑完的動畫；ms 為 null 時把過程跑完、量最後的位置。
 * 前進之前先量一次：時間沒走而位置變了，就是有東西瞬間換掉（記在 slips）
 */
async function sampleSteady(ms) {
    const probe = window.__steady;
    const frame = () => new Promise(resolve => requestAnimationFrame(() => resolve()));
    if (ms === null) {
        clearInterval(probe.timer);
        for (let i = 0; i < 3; i++) {
            document.getAnimations().forEach(a => { if (a.effect?.getTiming().iterations !== Infinity) { a.play(); a.finish(); } });
            await new Promise(resolve => setTimeout(resolve, 20));
        }
        await frame();
        probe.end = probe.snap();
        return;
    }
    let held = null;
    if (probe.frames.length) {
        probe.hold();
        await frame();
        if (!probe.moving) held = probe.snap();
        probe.slips.push([probe.frames.at(-1), held ?? probe.snap()]);
    }
    probe.now = ms;
    const running = probe.hold();
    await frame();
    probe.frames.push(probe.snap());
    // 前進前沒有東西在推動版面，前進後位置卻變了：剛好在這一格開始的動畫，第一格就跳
    if (held) probe.slips.push([held, probe.frames.at(-1)]);
    return running > 0;
}

/** 比對各格，回傳失敗訊息陣列。late＝過程跑完之後又等到頁面靜止的位置（內容晚到會再推一次） */
function reportSteady(spec) {
    const { target, keep, els, before, frames, slips, end, top, snap } = window.__steady;
    const late = snap();
    const jump = 2 + (spec.jump || 0);
    const sideways = 4 + (spec.sideways || 0);
    const inView = r => r && r.y - top < innerHeight && r.y + r.h - top > 0;
    const name = el => `${el.tagName.toLowerCase()}${el.id ? '#' + el.id : ''}「${(el.innerText || el.getAttribute('aria-label') || '').trim().replace(/\s+/g, ' ').slice(0, 14)}」`;
    const worst = {};
    const note = (kind, px, el, limit) => { if (Math.abs(px) > limit && Math.abs(px) > Math.abs(worst[kind]?.px || 0)) worst[kind] = { px, el }; };
    let changed = els.some((_, i) => !before[i] !== !late[i]);
    els.forEach((el, i) => {
        const from = before[i];
        const to = end[i];
        if (!from || !to || !(inView(from) || inView(to))) return;
        const seq = [from, ...frames.map(f => f[i]).filter(Boolean), to];
        const ys = seq.map(r => r.y);
        const xs = seq.map(r => r.x);
        if (['x', 'y', 'h'].some(k => Math.abs(to[k] - from[k]) >= 1)) changed = true;
        if (frames[0][i] && (inView(from) || inView(frames[0][i]))) note('開頭跳動', frames[0][i].y - from.y, el, jump);
        const last = frames.at(-1)[i];
        if (last && (inView(last) || inView(to))) note('結尾跳動', to.y - last.y, el, jump + 1);
        note('橫移', Math.max(...xs) - Math.min(...xs), el, sideways);
        note('超出起訖', Math.max(Math.max(...ys) - Math.max(from.y, to.y), Math.min(from.y, to.y) - Math.min(...ys)), el, jump + 2);
        for (const [was, still] of slips)
            if (was[i] && still[i] && (inView(was[i]) || inView(still[i]))) note('途中跳動', still[i].y - was[i].y, el, jump);
        if (late[i]) note('內容晚到再推', late[i].y - to.y, el, 4 + (spec.jump || 0));
    });
    const failures = Object.entries(worst).map(([kind, { px, el }]) => `${kind} ${Math.round(px)}px：${name(el)}`);
    for (const [label, el] of [...(spec.follow ? [] : [['按的那一顆', target]]), ...keep]) {
        const i = els.indexOf(el);
        const spots = [before[i], ...frames.map(f => f[i]), late[i]];
        if (spots.some(r => !r)) { if (label !== '按的那一顆') failures.push(`${label} 中途不見了`); continue; }
        const far = Math.max(...spots.map(r => Math.max(Math.abs(r.x - before[i].x), Math.abs(r.y - before[i].y))));
        if (far > 2) failures.push(`${label} 移動 ${Math.round(far)}px`);
    }
    if (!changed) failures.push('按下去畫面沒有變化，等於沒量到');
    return failures;
}

/** 按一下不影響內容的鍵：頁面在使用者操作過之後才加過渡（core/motion.js），元素的 click() 不算操作 */
async function touchPage(browser) {
    for (const type of ['rawKeyDown', 'keyUp']) await browser.send('Input.dispatchKeyEvent', { type, key: 'Shift', code: 'ShiftLeft', windowsVirtualKeyCode: 16 });
}

async function runSteps(browser, scenario, inflight, width, patchScripts) {
    const failures = [];
    const steps = scenario.steps || [];
    const acts = scenario.motion && !scenario.untouched;
    if (acts) await touchPage(browser);
    let marked = null;
    let marks = null;
    for (const step of steps) {
        if (step.click) {
            // scrollIntoView 只在元素不在視窗內時才捲，避免「量捲動是否跳動」的情境被工具自己捲動
            const ok = await evaluate(browser, `(() => { const el = document.querySelector(${JSON.stringify(step.click)}); if (!el) return false; el.scrollIntoView({ block: 'nearest' }); el.click(); return true; })()`);
            if (!ok) failures.push(`找不到可點選的元素：${step.click}`);
            await settle(browser, inflight);
        } else if (step.clickIf) {
            // 條件式點選：選擇器符合才點（展開狀態會被頁面記在 localStorage，同一瀏覽器的下一格寬度進來已是展開）
            const ok = await evaluate(browser, `(() => { const el = document.querySelector(${JSON.stringify(step.clickIf)}); if (!el) return false; el.scrollIntoView({ block: 'nearest' }); el.click(); return true; })()`);
            if (ok) await settle(browser, inflight);
        } else if (step.type) {
            const [sel, text] = step.type;
            const ok = await evaluate(browser, `(() => { const el = document.querySelector(${JSON.stringify(sel)}); if (!el) return false; el.focus(); el.value = ${JSON.stringify(text)}; el.dispatchEvent(new Event('input', { bubbles: true })); el.dispatchEvent(new Event('change', { bubbles: true })); return true; })()`);
            if (!ok) failures.push(`找不到輸入欄：${sel}`);
            await settle(browser, inflight);
        } else if (step.select) {
            // 下拉選值：先比 option 的 value，再比顯示文字（去頭尾空白）；找不到下拉或選項都是失敗，不做條件式版本
            const [sel, wanted] = step.select;
            const res = await evaluate(browser, `(() => { const el = document.querySelector(${JSON.stringify(sel)}); if (!el || el.tagName !== 'SELECT') return 'no-select'; const w = ${JSON.stringify(String(wanted))}; const opt = [...el.options].find(o => o.value === w) || [...el.options].find(o => o.textContent.trim() === w); if (!opt) return 'no-option'; el.focus(); el.value = opt.value; el.dispatchEvent(new Event('input', { bubbles: true })); el.dispatchEvent(new Event('change', { bubbles: true })); return 'ok'; })()`);
            if (res === 'no-select') failures.push(`找不到下拉選單：${sel}`);
            else if (res === 'no-option') failures.push(`下拉選單 ${sel} 沒有選項：${wanted}`);
            await settle(browser, inflight);
        } else if (step.waitFor) {
            const deadline = Date.now() + (Number(step.timeout) || 10000);
            let found = false;
            while (!found && Date.now() < deadline) {
                found = await evaluate(browser, `!!document.querySelector(${JSON.stringify(step.waitFor)})`);
                if (!found) await sleep(150);
            }
            if (!found) failures.push(`等不到元素：${step.waitFor}`);
        } else if (step.assert || step.assertAt) {
            // assertAt：依寬度給不同斷言（{ "767": {...}, "768": {...} }），沒列到的寬度不驗
            const spec = step.assert || step.assertAt[String(width)];
            if (spec) {
                const msg = await evaluate(browser, `(${assertInPage.toString()})(${JSON.stringify(spec)})`);
                if (msg) failures.push(`${width}px：${msg}`);
            }
        } else if (step.key) {
            // 真實按鍵（CDP Input 事件，送給目前有焦點的元素）：量鍵盤操作（Enter 展開選單、方向鍵移動、Esc 關閉）
            const keys = { Enter: { code: 'Enter', keyCode: 13, text: '\r' }, Escape: { code: 'Escape', keyCode: 27 }, ArrowDown: { code: 'ArrowDown', keyCode: 40 }, ArrowUp: { code: 'ArrowUp', keyCode: 38 }, Tab: { code: 'Tab', keyCode: 9 }, ' ': { code: 'Space', keyCode: 32, text: ' ' } };
            const k = keys[step.key];
            if (!k) { failures.push(`不支援的按鍵：${step.key}`); continue; }
            // 不帶 nativeVirtualKeyCode：這裡的鍵碼是 Windows 的，macOS 的 Chrome 會當成別的快捷鍵，開出新分頁把受測頁蓋到背景
            const base = { key: step.key, code: k.code, windowsVirtualKeyCode: k.keyCode };
            await browser.send('Input.dispatchKeyEvent', { type: k.text ? 'keyDown' : 'rawKeyDown', ...base, ...(k.text ? { text: k.text } : {}) });
            await browser.send('Input.dispatchKeyEvent', { type: 'keyUp', ...base });
            await sleep(300);
        } else if (step.hover !== undefined) {
            // 真實滑鼠移入（CDP Input 事件），:hover 才會成立；hover: null 把滑鼠移到視窗左上角（離開所有元素）
            let point = { x: 0, y: 0 };
            if (step.hover !== null) {
                point = await evaluate(browser, `(() => { const el = document.querySelector(${JSON.stringify(step.hover)}); if (!el) return null; el.scrollIntoView({ block: 'nearest' }); const r = el.getBoundingClientRect(); return { x: r.left + r.width / 2, y: r.top + r.height / 2 }; })()`);
                if (!point) { failures.push(`找不到可移入的元素：${step.hover}`); continue; }
            }
            await browser.send('Input.dispatchMouseEvent', { type: 'mouseMoved', x: point.x, y: point.y });
            await sleep(250);   // 等滑過的轉場跑完（prefers-reduced-motion 下轉場仍可能有短暫時間）
        } else if (step.evalAssert) {
            // 任意量測：一段函式本體，回傳 null／空字串＝通過，回傳字串＝失敗訊息（例：圖示外框是否落在按鈕內、字高下限）
            const msg = await evaluate(browser, `(() => { ${step.evalAssert} })()`);
            // 忘了 return（undefined）或回傳非字串都不能當成通過：量測會靜默恆綠
            if (msg !== null && msg !== '') failures.push(`${width}px：${typeof msg === 'string' ? msg : `evalAssert 要回傳 null 或字串，實際回傳 ${JSON.stringify(msg) ?? 'undefined'}`}`);
        } else if (step.scroll !== undefined) {
            await evaluate(browser, `window.scrollTo(0, ${Number(step.scroll)})`);
        } else if (step.markScroll) {
            marked = await evaluate(browser, 'window.scrollY');
        } else if (step.scrollWithin !== undefined) {
            // 與 markScroll 記下的位置比較：就地重繪後捲動位置不得跳走
            const now = await evaluate(browser, 'window.scrollY');
            if (marked === null) failures.push('scrollWithin 之前沒有 markScroll');
            else if (Math.abs(now - marked) > Number(step.scrollWithin)) failures.push(`捲動位置跳動 ${Math.round(now - marked)}px（上限 ${step.scrollWithin}px）`);
        } else if (step.beforeUnload !== undefined) {
            const prevented = await evaluate(browser, `(() => { const e = new Event('beforeunload', { cancelable: true }); window.dispatchEvent(e); return e.defaultPrevented; })()`);
            if (prevented !== step.beforeUnload) failures.push(`${width}px：離開頁面提醒預期${step.beforeUnload ? '啟動' : '不啟動'}，實際${prevented ? '啟動' : '未啟動'}`);
        } else if (step.media !== undefined) {
            await browser.send('Emulation.setEmulatedMedia', { media: step.media, features: [{ name: 'prefers-reduced-motion', value: scenario.motion ? 'no-preference' : 'reduce' }] });
        } else if (step.resize) {
            await browser.send('Emulation.setDeviceMetricsOverride', { width: Number(step.resize.width), height: Number(step.resize.height) || 900, deviceScaleFactor: 1, mobile: false });
            await settle(browser, inflight);
        } else if (step.wait) {
            await sleep(Number(step.wait));
        } else if (step.faultApi) {
            // 只登記在新文件：接著要 { reload: true }，頁面第一次載入就吃到延遲或失敗
            const source = `(${installApiFault.toString()})(${JSON.stringify(step.faultApi)})`;
            const added = await browser.send('Page.addScriptToEvaluateOnNewDocument', { source });
            patchScripts.push(added.identifier);
        } else if (step.patchApi) {
            const source = `(${installApiPatch.toString()})(${JSON.stringify(step.patchApi)})`;
            const added = await browser.send('Page.addScriptToEvaluateOnNewDocument', { source });
            patchScripts.push(added.identifier);
            await evaluate(browser, source);
        } else if (step.reload) {
            await browser.send('Page.reload', {});
            await sleep(300);
            await settle(browser, inflight);
            if (acts) await touchPage(browser);
        } else if (step.steady) {
            const error = await evaluate(browser, `(${installSteadyProbe.toString()})(${JSON.stringify(step.steady)})`);
            if (error) { failures.push(error); continue; }
            await sleep(60);
            // 至少走完一輪；資料還沒回來、或晚開始的那一段還沒跑完就繼續，最多 3 秒
            const until = Date.now() + 3000;
            for (let ms = 0, running = true; ms < 240 || ((running || inflight.size > 0) && Date.now() < until); ms += 40) {
                running = await evaluate(browser, `(${sampleSteady.toString()})(${ms})`);
                if (ms >= 200 && !running) {
                    await sleep(60);   // 資料剛到，動畫可能下一刻才開始
                    running = await evaluate(browser, 'window.__steady.hold() > 0');
                }
            }
            await evaluate(browser, `(${sampleSteady.toString()})(null)`);
            await settle(browser, inflight);
            const found = await evaluate(browser, `(${reportSteady.toString()})(${JSON.stringify(step.steady)})`);
            failures.push(...found.map(f => `${width}px：${step.steady.click || step.steady.select[0]} ${f}`));
        } else if (step.markRect) {
            marks = await evaluate(browser, `(${measureRects.toString()})(${JSON.stringify(step.markRect)})`);
            const missing = step.markRect.filter((sel, i) => marks[i] === null);
            if (missing.length) failures.push(`markRect 找不到元素：${missing.join('、')}`);
        } else if (step.sameRect !== undefined) {
            if (!marks) { failures.push('sameRect 之前沒有 markRect'); continue; }
            const selectors = marksSelectors(steps, step);
            const now = await evaluate(browser, `(${measureRects.toString()})(${JSON.stringify(selectors)})`);
            const tolerance = Number(step.sameRect) || 0.5;
            selectors.forEach((sel, i) => {
                if (!marks[i] || !now[i]) { failures.push(`${width}px：輪詢後找不到元素：${sel}`); return; }
                const diffs = ['x', 'y', 'width', 'height'].filter(k => Math.abs(marks[i][k] - now[i][k]) > tolerance)
                    .map(k => `${k} ${marks[i][k]}→${now[i][k]}`);
                if (diffs.length) failures.push(`${width}px：輪詢重繪後 ${sel} 版面跳動（${diffs.join('，')}）`);
            });
        }
    }
    return failures;
}

/** 全域斷言：清單裡每一條在目前頁面執行一次；回傳字串就是失敗，訊息帶斷言名稱與時機（載入後／步驟後） */
async function runGlobalAsserts(browser, width, when) {
    const failures = [];
    for (const rule of globalAsserts) {
        const msg = await evaluate(browser, `(() => { ${rule.body} })()`);
        if (msg !== null && msg !== '' && msg !== undefined) failures.push(`${width}px［全域：${rule.name}／${when}］${msg}`);
    }
    return failures;
}

// ── 主流程 ───────────────────────────────────────────────────────────────

async function login(browser, account, inflight) {
    await browser.send('Page.navigate', { url: `${base}/login` });
    await settle(browser, inflight);
    const ok = await evaluate(browser, `(async () => {
        const res = await fetch(${JSON.stringify(base + '/api/auth/login')}, { method: 'POST', credentials: 'same-origin',
            headers: { 'Content-Type': 'application/json', 'X-Requested-By': 'LogForesight' }, body: JSON.stringify({ account: ${JSON.stringify(account)}, password: 'ui-fixture' }) });
        return res.ok;
    })()`);
    if (!ok) throw new Error(`以 ${account} 登入失敗：確認站台讀的是 UI 資料集、Auth:Provider=Stub`);
}

async function runScenario(browser, scenario, cell, state) {
    const { width, scale } = cell;
    const viewportHeight = cell.height || VIEWPORT_HEIGHT;
    const started = Date.now();
    const errors = [];
    const onEvent = msg => {
        if (msg.method === 'Network.loadingFailed') {
            if (!msg.params.canceled) errors.push(`請求失敗 ${msg.params.errorText}：${state.urls.get(msg.params.requestId) || ''}`);
        } else if (msg.method === 'Network.responseReceived') {
            state.urls.set(msg.params.requestId, msg.params.response.url);
            const status = msg.params.response.status;
            const allowed = (scenario.allowStatus || []).includes(status);
            if (status >= 400 && !allowed) errors.push(`HTTP ${status}：${msg.params.response.url.replace(base, '')}`);
        } else if (msg.method === 'Runtime.consoleAPICalled' && msg.params.type === 'error') {
            errors.push(`console.error：${msg.params.args.map(a => a.value ?? a.description ?? '').join(' ').slice(0, 300)}`);
        } else if (msg.method === 'Page.javascriptDialogOpening' && msg.params.type !== 'beforeunload') {
            errors.push(`跳出瀏覽器原生對話框：${msg.params.message.slice(0, 200)}`);
        } else if (msg.method === 'Runtime.exceptionThrown') {
            errors.push(`未攔截例外：${(msg.params.exceptionDetails.exception?.description || msg.params.exceptionDetails.text || '').slice(0, 300)}`);
        } else if (msg.method === 'Log.entryAdded' && msg.params.entry.level === 'error' && msg.params.entry.source !== 'network'
            && !msg.params.entry.text.includes("'beforeunload' confirmation panel")) {
            // 上面的 beforeunload 例外：離開「有未儲存變更」的頁面時，無頭瀏覽器因沒有使用者手勢而擋下原生確認框，是工具造成的訊息，不是頁面錯誤
            errors.push(`瀏覽器錯誤：${msg.params.entry.text.slice(0, 300)}`);
        }
    };
    browser.on(onEvent);
    try {
        await browser.send('Emulation.setDeviceMetricsOverride', { width, height: viewportHeight, deviceScaleFactor: 1, mobile: false });
        await browser.send('Emulation.setEmulatedMedia', {
            media: scenario.media === 'print' ? 'print' : '',
            // 預設量終點狀態；標了 motion 的情境看得到過程動畫
            features: [{ name: 'prefers-reduced-motion', value: scenario.motion ? 'no-preference' : 'reduce' }]
        });
        await evaluate(browser, `localStorage.setItem('lf.fontScale', ${JSON.stringify(scale)}); true`);
        // 網址帶 #片段且其餘與目前頁相同時（同一情境換寬度，或前一個情境停在同一頁），瀏覽器把導覽當成同文件內跳轉、
        // 不重新載入：頁面的進站行為不會再跑，前一個情境的 fetch 覆蓋也還在。這種情況先經過空白頁，每一格都是乾淨的進站
        const target = new URL(`${base}${scenario.path}`).href;
        const current = await evaluate(browser, 'location.href').catch(() => '');
        if (target.includes('#') && current.split('#')[0] === target.split('#')[0]) await browser.send('Page.navigate', { url: 'about:blank' });
        await browser.send('Page.navigate', { url: target });
        // 滑鼠位置跨情境保留：上一個情境的 hover 步驟會讓這一個情境的元素一載入就在滑過狀態
        await browser.send('Input.dispatchMouseEvent', { type: 'mouseMoved', x: 0, y: 0 });
        await settle(browser, state.inflight);
        const patchScripts = [];
        let assertFailures;
        try {
            const beforeSteps = await runGlobalAsserts(browser, width, '載入後');
            assertFailures = [...beforeSteps, ...await runSteps(browser, scenario, state.inflight, width, patchScripts)];
            if (scenario.steps?.length) assertFailures.push(...await runGlobalAsserts(browser, width, '步驟後'));
        } finally {
            // 登記在新文件的 fetch 覆蓋只屬於這個情境，之後的情境不能沿用
            for (const identifier of patchScripts) await browser.send('Page.removeScriptToEvaluateOnNewDocument', { identifier }).catch(() => { });
        }
        // 骨架列還在就多等最多 5 秒：分批載入的頁面在網路靜止後仍可能有最後一段在渲染，
        // 只在真的卡住時才記為 stuck（否則同一頁兩次量測結果會隨時序跳動）
        for (let i = 0; i < 25 && !scenario.allowStuck && await evaluate(browser, '!!document.querySelector(".lf-skeleton")'); i++) await sleep(200);
        const measured = await evaluate(browser, `(${pageMeasure.toString()})()`);

        const metrics = await browser.send('Page.getLayoutMetrics');
        const height = Math.min(MAX_SHOT_HEIGHT, Math.ceil(metrics.cssContentSize.height));
        const stem = join(outDir, safeName(scenario.name), `${width}-${scale}${scenario.media === 'print' ? '-print' : ''}`);
        mkdirSync(join(outDir, safeName(scenario.name)), { recursive: true });
        const firstScreen = await browser.send('Page.captureScreenshot', { format: 'png' });
        writeFileSync(`${stem}-first.png`, Buffer.from(firstScreen.data, 'base64'));
        // 整頁：把視窗撐到整頁高度再拍，拍完還原（理由見檔頭）
        await browser.send('Emulation.setDeviceMetricsOverride', { width, height: Math.max(viewportHeight, height), deviceScaleFactor: 1, mobile: false });
        await sleep(300);
        const shot = await browser.send('Page.captureScreenshot', { format: 'png' });
        await browser.send('Emulation.setDeviceMetricsOverride', { width, height: viewportHeight, deviceScaleFactor: 1, mobile: false });
        const file = `${stem}.png`;
        writeFileSync(file, Buffer.from(shot.data, 'base64'));

        return {
            scenario: scenario.name, role: scenario.role, path: scenario.path, width, scale, media: scenario.media || 'screen', file,
            hscroll: measured.hscroll, overflow: measured.overflow, target: measured.target,
            // allowConsole：錯誤狀態情境刻意讓 API 失敗，頁面記下的 [load] 錯誤是預期行為，以子字串排除
            console: [...new Set(errors)].filter(e => !(scenario.allowConsole || []).some(part => e.includes(part))),
            // allowStuck：「載入中」情境刻意停在骨架列，骨架是要拍的對象，不是卡住
            stuck: scenario.allowStuck ? [] : measured.stuck, assert: assertFailures,
            observe: { ...measured.observe, elapsedMs: Date.now() - started }
        };
    } finally {
        browser.off(onEvent);
    }
}

function safeName(name) {
    return name.replace(/[\\/:*?"<>|\s]+/g, '_');
}

async function main() {
    const matrix = { quick: QUICK_MATRIX, widths: WIDTHS_MATRIX, screens: SCREENS_MATRIX, fontscale: FONTSCALE_MATRIX }[args.matrix] || FULL_MATRIX;
    mkdirSync(outDir, { recursive: true });
    const results = [];
    const roles = [...new Set(scenarios.map(s => s.role || 'ui-admin'))];
    for (const role of roles) {
        const browser = await launchBrowser();
        const state = { inflight: new Map(), urls: new Map() };
        browser.on(msg => {
            if (msg.method === 'Network.requestWillBeSent') state.inflight.set(msg.params.requestId, Date.now());
            else if (msg.method === 'Network.loadingFinished' || msg.method === 'Network.loadingFailed') state.inflight.delete(msg.params.requestId);
        });
        try {
            await login(browser, role, state.inflight);
            for (const scenario of scenarios.filter(s => (s.role || 'ui-admin') === role)) {
                const cells = scenario.matrix === 'quick' ? QUICK_MATRIX : scenario.widths
                    ? scenario.widths.map(w => (typeof w === 'object' ? { scale: 'medium', ...w } : { width: w, scale: 'medium' })) : matrix;
                for (const cell of cells) {
                    try {
                        const r = await runScenario(browser, scenario, cell, state);
                        results.push(r);
                        const bad = METRICS.filter(m => r[m].length > 0).map(m => `${m}=${r[m].length}`);
                        console.log(`${bad.length ? '✗' : '✓'} ${scenario.name} ${cell.width}/${cell.scale} ${bad.join(' ')}`);
                    } catch (e) {
                        results.push({ scenario: scenario.name, width: cell.width, scale: cell.scale, hscroll: [], overflow: [], target: [], console: [], stuck: [], assert: [`工具執行失敗：${e.message}`], observe: {} });
                        console.log(`✗ ${scenario.name} ${cell.width}/${cell.scale} 工具執行失敗：${e.message}`);
                    }
                }
            }
        } finally {
            browser.close();
        }
    }

    const totals = Object.fromEntries(METRICS.map(m => [m, results.reduce((sum, r) => sum + r[m].length, 0)]));
    writeFileSync(join(outDir, 'summary.json'), JSON.stringify({ base, generatedAt: new Date().toISOString(), totals, results }, null, 2));
    console.log(`\n合計 ${JSON.stringify(totals)}；詳見 ${join(outDir, 'summary.json')}`);
    const failed = METRICS.some(m => totals[m] > 0);
    process.exit(failed && !args['no-fail'] ? 1 : 0);
}

main().catch(e => { console.error(e); process.exit(2); });
