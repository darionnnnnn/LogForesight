// 第 87 輪畫面類驗收：每項量一個數字並與目標比對；未修正的版本應該多數不合格，修正後全部合格。
// 用法：node acceptance-probe.mjs <D1 記錄器控制埠> <D2 記錄器控制埠> [只跑的編號,編號]
const [c1, c2, only] = process.argv.slice(2);
const CARD = `[...document.querySelectorAll('main .lf-card')].filter(vis)`;
const SCREENS = `return +(document.documentElement.scrollHeight/innerHeight).toFixed(1)`;
const DBL = `const v=[...document.querySelectorAll('main .table')].filter(vis).flatMap(t=>{const rows=[...t.tBodies].flatMap(b=>[...b.rows]).filter(vis);const r=rows.at(-1);const card=t.closest('.lf-card');if(!r||!card)return [];const k=getComputedStyle(r.cells[0]);const gap=card.getBoundingClientRect().bottom-r.getBoundingClientRect().bottom;return parseFloat(k.borderBottomWidth)>0&&k.borderBottomStyle!=='none'&&gap>0&&gap<=6?[1]:[];});return v.length`;
const name = `(e=>e.getAttribute('aria-label')||e.getAttribute('aria-labelledby')||norm(e.innerText)||e.title||(e.labels&&[...e.labels].map(l=>norm(l.innerText)).join(''))||'')`;
const T = [
  ['A1', '交辦視窗的主要按鈕落在視窗外的 px（1280×720）', '=0', 1, 'ui-admin', '/records?view=issue', 1280, 720, [{ row: 'disk', click: '交辦' }, { wait: 900 }], `const b=[...top().querySelectorAll('.btn-primary')].filter(vis).at(-1);return Math.max(0,Math.round(b.getBoundingClientRect().bottom-innerHeight))`],
  ['A4', '新增使用者填到一半按 Esc 後，是否仍看得到視窗或確認（1＝是）', '=1', 1, 'ui-admin', '/admin/users', 1440, 900, [{ click: '新增使用者' }, { wait: 400 }, { sel: '.modal.show input[type=text]', type: 'abc' }, { key: 'Escape' }, { wait: 600 }], `return document.querySelector('.modal.show')?1:0`],
  ['A6', '日期填反時，日期欄旁的錯誤說明數', '>=1', 1, 'ui-manager', '/records?view=issue&from=2026-12-21&to=2026-12-01', 1440, 900, [], `return [...document.querySelectorAll('main .invalid-feedback,main [role=alert]')].filter(vis).length`],
  ['A7a', '問題查詢的末列雙線數', '=0', 1, 'ui-admin', '/records?view=issue', 1440, 900, [], DBL],
  ['A7b', '主機詳情的末列雙線數', '=0', 1, 'ui-admin', '/hosts/1', 1440, 900, [], DBL],
  ['A7c', '權限異動的末列雙線數', '=0', 1, 'ui-admin', '/permission-changes', 1440, 900, [], DBL],
  ['A9', '找不到主機時，頁面上的卡片數', '<=1', 1, 'ui-admin', '/hosts/999999', 1440, 900, [], `return ${CARD}.length`],
  ['A11a', '沒有名稱的按鈕與輸入欄（設定頁）', '=0', 1, 'ui-admin', '/admin/settings', 1440, 900, [], `return [...document.querySelectorAll('button,input:not([type=hidden]),select,textarea')].filter(vis).filter(e=>!${name}(e)).length`],
  ['A11b', '沒有名稱的按鈕與輸入欄（問題查詢）', '=0', 1, 'ui-admin', '/records?view=issue', 1440, 900, [], `return [...document.querySelectorAll('button,input:not([type=hidden]),select,textarea')].filter(vis).filter(e=>!${name}(e)).length`],
  ['A12', '第一次按 Tab 是否落在「跳到主要內容」（1＝是）', '=1', 1, 'ui-admin', '/', 1440, 900, [{ key: 'Tab' }], `return /跳到主要內容/.test(document.activeElement.innerText||'')?1:0`],
  ['C1a', '問題查詢名稱欄寬度 px', '>=260', 2, 'a-admin', '/records?view=issue', 1440, 900, [], `return Math.round([...document.querySelectorAll('main .lf-issue-col')].filter(vis).filter(e=>e.tagName==='TD')[0].getBoundingClientRect().width)`],
  ['C1b', '問題查詢（6 個問題）屏數（E2 完成後另要 <=1.5）', '<=1.65', 2, 'a-admin', '/records?view=issue', 1440, 900, [], SCREENS],
  ['C2', '側欄徽章與「待我處理」的差', '=0', 2, 'h-tsai', '/handlers/7', 1440, 900, [{ wait: 800 }], `const b=document.querySelector('[data-badge-source="my-work"]');const n=+(norm(b.innerText).match(/[\\d,]+/)||['0'])[0].replace(/,/g,'');const s=await (await fetch('/api/handlers/me/badge',{headers:{'X-Requested-By':'LogForesight'}})).json();return n-s.data.todoHosts`],
  ['C4', '交辦總覽表格要橫捲的 px', '<=0', 2, 'a-admin', '/work-orders', 1440, 900, [], `const t=[...document.querySelectorAll('main table')].filter(vis)[0].parentElement;return t.scrollWidth-t.clientWidth`],
  ['C5', '交辦單處理歷程一次列出的筆數', '<=10', 2, 'h-chen', '/work-orders/23', 1440, 900, [], `const t=document.getElementById('wo-timeline');return (t.innerText.match(/\\d{4}-\\d{2}-\\d{2} \\d{2}:\\d{2}/g)||[]).length`],
  ['D1', '列印時圖表寬度佔卡片內寬 %（取最小）', '>=95', 1, 'ui-manager', '/reports', 1280, 900, [{ wait: 1500 }, { eval: `window.__p=[];matchMedia('print').addEventListener('change',e=>{if(e.matches)window.__p=[...document.querySelectorAll('main canvas')].filter(vis).map(c=>{const p=c.parentElement;return Math.round(100*c.getBoundingClientRect().width/p.getBoundingClientRect().width)})});return 1` }, { pdf: 'p.pdf' }], `return window.__p.length?Math.min(...window.__p):-1`],
  ['D4', '稽核第一頁是登入成功的列數', '=0', 1, 'ui-admin', '/audit', 1440, 900, [], `return [...document.querySelectorAll('main tbody tr')].filter(vis).filter(r=>/登入成功|^.*\\t登入\\t/.test(r.innerText)).length`],
  ['E2', '頂部告示總高 px', '<=48', 1, 'ui-admin', '/admin/users', 1440, 900, [], `return Math.round(['lf-setup-return-banner','lf-health-banner'].map(i=>document.getElementById(i)?.getBoundingClientRect().height||0).reduce((a,b)=>a+b,0)+[...document.querySelectorAll('.lf-setup-bar')].filter(e=>!e.closest('#lf-setup-return-banner,#lf-health-banner')).filter(vis).reduce((a,e)=>a+e.getBoundingClientRect().height,0))`],
  ['E3', '主機詳情載入後屏數', '<=3.5', 1, 'ui-admin', '/hosts/1', 1440, 900, [], SCREENS],
  ['F2a', '手機第一張單的上緣（視窗高 812）', '<=812', 1, 'ui-handler', '/handlers/3', 375, 812, [], `const r=[...document.querySelectorAll('main tbody tr,main .list-group-item,main .lf-list-row')].filter(vis)[0];return Math.round(r.getBoundingClientRect().top+scrollY)`],
  ['F2b', '手機交辦單（22 台）要橫捲的 px', '<=0', 2, 'h-chen', '/work-orders/23', 375, 812, [], `const t=[...document.querySelectorAll('main table')].filter(vis)[0];return t?t.parentElement.scrollWidth-t.parentElement.clientWidth:0`],
];
const ok = (v, g) => { const [, op, n] = g.match(/(>=|<=|=)([\d.]+)/); return op === '=' ? v === +n : op === '>=' ? v >= +n : v <= +n; };
let bad = 0;
const pick = T.filter(t => !only || only.split(',').some(p => t[0].startsWith(p)));
const run = async ([id, what, goal, site, account, page, w, h, acts, body]) => {
  const req = { s: `ACC-${id}`, account, w, h, text: 0, acts: [{ goto: page, shot: false }, ...acts.map(a => ({ ...a, shot: false })), { eval: body, shot: false }] };
  const t = await (await fetch(`http://localhost:${site === 1 ? c1 : c2}/do`, { method: 'POST', body: JSON.stringify(req) })).text();
  const m = [...t.matchAll(/\n   → (.*)/g)].at(-1), v = m ? Number(m[1]) : NaN, pass = Number.isFinite(v) && ok(v, goal);
  if (!pass) bad++;
  return `${id}\t${Number.isFinite(v) ? (pass ? '合格' : '不合格') : '量不到'}\t${Number.isFinite(v) ? v : t.slice(-160).replace(/\n/g, ' ')}\t目標 ${goal}\t${what}`;
};
const out = []; let i = 0;
await Promise.all([0, 1, 2, 3].map(async () => { while (i < pick.length) { const k = i++; out[k] = await run(pick[k]); } }));
console.log(out.join('\n')); console.log(`不合格或量不到 ${bad}／${pick.length}`);
process.exitCode = bad ? 1 : 0;
