// 角色逐步操作記錄器：常駐一個無頭 Chrome，每個工作階段是一位隔離登入的使用者。
// 以真實滑鼠與鍵盤事件操作（被遮住的按鈕點不到就記為失敗），每一步都截圖並記錄畫面負擔與 API。
// 用法：node persona-walk.mjs --base http://localhost:5199 --out <目錄> --port 5180
//   POST /do {"s":"A1-admin","account":"ui-admin","w":1440,"h":900,"acts":[{...}]}
//   動作：goto、click（文字）、sel（選擇器）、in（範圍選擇器）、row（列文字）、type＋sel、select＋sel、key、wait、note、eval、full（整頁截圖）
import { spawn } from 'node:child_process';
import { createServer } from 'node:http';
import { mkdirSync, mkdtempSync, writeFileSync, appendFileSync, readdirSync, existsSync, readFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

const args = Object.fromEntries(process.argv.slice(2).reduce((a, v, i, all) => { if (v.startsWith('--')) a.push([v.slice(2), all[i + 1]]); return a; }, []));
const base = args.base, out = args.out, ctl = Number(args.port || 5180);
const sleep = ms => new Promise(r => setTimeout(r, ms));
mkdirSync(join(out, 'logs'), { recursive: true });

const dbg = 9300 + Math.floor(Math.random() * 90);
const chrome = spawn('/Applications/Google Chrome.app/Contents/MacOS/Google Chrome',
    ['--headless=new', `--remote-debugging-port=${dbg}`, `--user-data-dir=${mkdtempSync(join(tmpdir(), 'lf-pw-'))}`, '--no-first-run', '--disable-gpu', '--hide-scrollbars=false'], { stdio: 'ignore' });
let ver; for (let i = 0; i < 60 && !ver; i++) { await sleep(250); try { ver = await (await fetch(`http://127.0.0.1:${dbg}/json/version`)).json(); } catch { } }
const ws = new WebSocket(ver.webSocketDebuggerUrl); await new Promise(r => ws.addEventListener('open', r));
let id = 0; const pend = new Map(), subs = new Map();
ws.addEventListener('message', e => { const m = JSON.parse(e.data); if (m.id) { const p = pend.get(m.id); pend.delete(m.id); m.error ? p.no(new Error(m.error.message)) : p.ok(m.result); } else subs.get(m.sessionId)?.(m.method, m.params); });
const send = (method, params = {}, sessionId) => new Promise((ok, no) => { pend.set(++id, { ok, no }); ws.send(JSON.stringify({ id, method, params, sessionId })); });

const HELP = `
const vis = e => { if (!e || !e.getClientRects().length) return false; const c = getComputedStyle(e); return c.visibility !== 'hidden' && c.display !== 'none'; };
const norm = s => (s || '').replace(/\\s+/g, ' ').trim();
const top = () => [...document.querySelectorAll('.modal.show')].pop();
const label = e => norm(e.innerText || e.getAttribute('aria-label') || e.title || e.value);
function find(a) {
  let scope = a.in ? document.querySelector(a.in) : (top() || document);
  if (!scope) return null;
  if (a.row) { scope = [...scope.querySelectorAll('tbody tr, .list-group-item, .lf-list-row')].filter(vis).find(r => norm(r.innerText).includes(a.row)); if (!scope) return null; }
  if (a.sel) return [...scope.querySelectorAll(a.sel)].filter(vis)[a.nth || 0] || null;
  const l = [...scope.querySelectorAll('button, a, summary, label, [role=button], [role=tab]')].filter(vis);
  return l.filter(e => label(e) === a.click)[a.nth || 0] || l.filter(e => label(e).startsWith(a.click))[a.nth || 0] || l.find(e => label(e).includes(a.click)) || null;
}`;
const METRICS = `(() => { ${HELP}
  const box = top() || document.querySelector('main') || document.body;
  const inView = e => { const r = e.getBoundingClientRect(); return r.bottom > 0 && r.top < innerHeight; };
  const act = [...box.querySelectorAll('button, a[href], summary, input:not([type=hidden]), select, textarea')].filter(vis);
  const fields = act.filter(e => /INPUT|SELECT|TEXTAREA/.test(e.tagName));
  return { url: location.pathname + location.search + location.hash, title: document.title, modal: top() ? norm(top().querySelector('.modal-title')?.innerText) : null,
    controls: act.length, controlsInView: act.filter(inView).length, fields: fields.length, chars: norm(box.innerText).length,
    rows: [...box.querySelectorAll('tbody tr')].filter(vis).length, cards: [...box.querySelectorAll('.lf-card')].filter(vis).length,
    screens: +(document.documentElement.scrollHeight / innerHeight).toFixed(1),
    toast: [...document.querySelectorAll('.toast')].filter(vis).map(t => norm(t.innerText)), text: norm(box.innerText).slice(0, 1500) }; })()`;

const S = new Map();
async function open(name, account, w, h) {
    const { browserContextId } = await send('Target.createBrowserContext');
    const { targetId } = await send('Target.createTarget', { url: 'about:blank', browserContextId });
    const { sessionId } = await send('Target.attachToTarget', { targetId, flatten: true });
    const u = { name, sid: sessionId, n: 0, steps: 0, inflight: new Map(), api: [], err: [], t0: Date.now() };
    u.c = (m, p) => send(m, p, sessionId);
    u.ev = async x => { const r = await u.c('Runtime.evaluate', { expression: x, awaitPromise: true, returnByValue: true }); if (r.exceptionDetails) throw new Error(r.exceptionDetails.exception?.description?.split('\n')[0]); return r.result.value; };
    subs.set(sessionId, (m, p) => {
        if (m === 'Network.requestWillBeSent' && p.request.url.includes('/api/')) u.inflight.set(p.requestId, { m: p.request.method, p: p.request.url.replace(base, ''), t: Date.now() });
        else if (m === 'Network.responseReceived' && u.inflight.has(p.requestId)) u.inflight.get(p.requestId).st = p.response.status;
        else if ((m === 'Network.loadingFinished' || m === 'Network.loadingFailed') && u.inflight.has(p.requestId)) { const r = u.inflight.get(p.requestId); u.inflight.delete(p.requestId); u.api.push(`${r.m} ${r.p} ${r.st || '失敗'} ${Date.now() - r.t}ms`); }
        else if (m === 'Runtime.exceptionThrown') u.err.push((p.exceptionDetails.exception?.description || p.exceptionDetails.text).slice(0, 300));
        else if (m === 'Runtime.consoleAPICalled' && p.type === 'error') u.err.push(p.args.map(a => a.value ?? a.description).join(' ').slice(0, 300));
        else if (m === 'Page.javascriptDialogOpening') { u.err.push('瀏覽器對話框：' + p.message); u.c('Page.handleJavaScriptDialog', { accept: true }); }
    });
    for (const d of ['Page', 'Runtime', 'Network']) await u.c(d + '.enable');
    await size(u, w, h);
    mkdirSync(join(out, 'shots', name), { recursive: true });
    // 記錄器重啟後接續同一份紀錄：截圖編號與步數不重來
    u.n = readdirSync(join(out, 'shots', name)).length;
    const lf = join(out, 'logs', name + '.jsonl');
    if (existsSync(lf)) u.steps = JSON.parse(readFileSync(lf, 'utf8').trim().split('\n').pop()).step;
    if (account) {
        await nav(u, '/login');
        const st = await u.ev(`fetch('/api/auth/login',{method:'POST',headers:{'Content-Type':'application/json','X-Requested-By':'LogForesight'},body:JSON.stringify({account:${JSON.stringify(account)},password:'x'})}).then(r=>r.json())`);
        u.landing = st?.data?.landingPath; if (!st?.data) throw new Error('登入失敗 ' + JSON.stringify(st));
        u.api = []; u.err = [];
    }
    S.set(name, u); return u;
}
const size = (u, w = 1440, h = 900) => u.c('Emulation.setDeviceMetricsOverride', { width: w, height: h, deviceScaleFactor: 1, mobile: w < 600 });
async function settle(u, max = 25000) { const end = Date.now() + max; let calm = Date.now(); while (Date.now() < end) { if (u.inflight.size) calm = Date.now(); if (Date.now() - calm > 220) return; await sleep(50); } }
async function nav(u, p) { await u.c('Page.navigate', { url: base + p }); for (let i = 0; i < 200; i++) { await sleep(80); try { if (await u.ev(`document.readyState==='complete'&&location.href.startsWith('http')`)) break; } catch { } } await settle(u); }
async function act(u, a) {
    if (a.goto !== undefined) return nav(u, a.goto);
    if (a.size) return size(u, ...a.size);
    if (a.wait) return sleep(a.wait);
    if (a.eval) return u.ev(`(async()=>{${HELP}${a.eval}})()`);
    if (a.key) { const k = { Enter: 13, Escape: 27, Tab: 9, ' ': 32, ArrowDown: 40 }[a.key]; for (const type of ['keyDown', 'keyUp']) await u.c('Input.dispatchKeyEvent', { type, key: a.key, code: a.key, windowsVirtualKeyCode: k, text: type === 'keyDown' && a.key === 'Enter' ? '\r' : undefined }); return; }
    if (a.note || a.full) return;
    let p; for (let i = 0; i < 40 && !p; i++) {
        p = await u.ev(`(()=>{${HELP} const e=find(${JSON.stringify(a)}); if(!e) return null; e.scrollIntoView({block:'center',behavior:'instant'}); const r=e.getClientRects()[0]; const x=r.left+r.width/2,y=r.top+r.height/2; const h=document.elementFromPoint(x,y); return {x,y,off:!!e.disabled,hit:!!h&&(e===h||e.contains(h)||h.contains(e)||!!e.closest('label')?.contains(h)),by:h?h.tagName+'.'+h.className:null,tag:e.tagName,name:label(e).slice(0,60)}})()`);
        if (!p) await sleep(100);
    }
    if (!p) throw new Error('畫面上找不到：' + JSON.stringify(a));
    if (p.off) throw new Error('按鈕停用中：' + p.name);
    if (!p.hit) throw new Error('被其他元素遮住：' + p.by);
    if (a.select !== undefined) return u.ev(`(()=>{${HELP} const e=find(${JSON.stringify(a)}); const o=[...e.options].find(o=>o.value===${JSON.stringify(a.select)}||norm(o.text).includes(${JSON.stringify(a.select)})); if(!o) throw new Error('沒有選項'); e.value=o.value; e.dispatchEvent(new Event('input',{bubbles:true})); e.dispatchEvent(new Event('change',{bubbles:true})); return o.text;})()`);
    await u.c('Input.dispatchMouseEvent', { type: 'mouseMoved', x: p.x, y: p.y });
    if (a.hover) return;
    for (const type of ['mousePressed', 'mouseReleased']) await u.c('Input.dispatchMouseEvent', { type, x: p.x, y: p.y, button: 'left', clickCount: 1 });
    if (a.type !== undefined) { await u.ev(`(()=>{const e=document.activeElement; if(e&&e.select) e.select();})()`); await u.c('Input.insertText', { text: a.type }); await u.ev(`document.activeElement.dispatchEvent(new Event('change',{bubbles:true}))`); }
}
async function run(u, a) {
    u.api = []; u.err = []; const t = Date.now(); let ok = true, error, ret;
    const counts = !!(a.click || a.type !== undefined || a.select !== undefined || (a.sel && !a.hover) || a.key);
    try { ret = await act(u, a); await sleep(120); await settle(u); await sleep(80); } catch (e) { ok = false; error = e.message; }
    if (counts && ok) u.steps++;
    const ms = Date.now() - t; let m = {}; try { m = await u.ev(METRICS); } catch { }
    let shot = null;
    if (a.shot !== false) {
        shot = `${String(++u.n).padStart(2, '0')}.webp`; let clip;
        if (a.full) { const r = await u.ev(`({w:innerWidth,h:Math.min(document.documentElement.scrollHeight,9000)})`); clip = { x: 0, y: 0, width: r.w, height: r.h, scale: 1 }; }
        const r = await u.c('Page.captureScreenshot', { format: 'webp', quality: 72, clip, captureBeyondViewport: !!a.full });
        writeFileSync(join(out, 'shots', u.name, shot), Buffer.from(r.data, 'base64'));
    }
    const { text, ...rest } = m;
    const rec = { at: new Date().toISOString(), session: u.name, step: u.steps, counted: counts, act: /password|pwd|key/i.test(a.sel || '') && a.type ? { ...a, type: '（已遮蔽）' } : a, ok, error, ms, ...rest, api: u.api, console: u.err, shot, ret, text };
    appendFileSync(join(out, 'logs', u.name + '.jsonl'), JSON.stringify(rec) + '\n');
    return rec;
}
createServer((q, r) => { let b = ''; q.on('data', d => b += d); q.on('end', async () => {
    const res = []; try {
        if (q.url === '/quit') { r.end('bye'); chrome.kill(); process.exit(0); }
        const j = JSON.parse(b); let u = S.get(j.s); if (!u) { u = await open(j.s, j.account, j.w, j.h); res.push(`登入落點：${u.landing}`); }
        for (const a of j.acts) { const x = await run(u, a); res.push(`[${x.shot}] 步${x.step} ${x.ok ? 'OK' : '失敗 ' + x.error} ${JSON.stringify(a).slice(0, 110)} ${x.ms}ms url=${x.url} 控制項${x.controls}/${x.controlsInView} 欄${x.fields} 字${x.chars} 列${x.rows} 屏${x.screens}${x.modal ? ' 彈窗=' + x.modal : ''}${x.toast?.length ? ' 提示=' + x.toast.join('／') : ''}${x.api.filter(p => / (4|5)\d\d |失敗/.test(p)).map(p => ' !API ' + p).join('')}${x.console.length ? ' !console ' + x.console.join('|') : ''}${x.ret !== undefined && x.ret !== null && a.eval ? '\n   → ' + (typeof x.ret === 'string' ? x.ret : JSON.stringify(x.ret)) : ''}${j.text ? '\n   ' + (x.text || '').slice(0, j.text) : ''}`); if (!x.ok && !j.keep) break; }
    } catch (e) { res.push('錯誤 ' + e.message); }
    r.end(res.join('\n') + '\n'); }); }).listen(ctl, () => console.log('ready ' + ctl));
