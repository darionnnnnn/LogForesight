// 版面細節量測：逐頁在「載入後」與「全部展開後」各量一次。
// 項目：相距 1.5～14px 的平行橫線（使用者看成雙線）、同列控制項高低差、被裁切的文字、過高的表格列、被固定欄蓋住的儲存格。
// 用法：node layout-probe.mjs <記錄器控制埠> <帳號> <寬度,寬度> <輸出.json> [路徑,路徑]
import { writeFileSync } from 'node:fs';
const [ctl, account, widths, out, only] = process.argv.slice(2);
const PAGES = only ? only.split(',') : ['/', '/records?view=issue', '/records?view=detail', '/records?view=host', '/work-orders', '/work-orders#load', '/work-orders#gaps', '/work-orders/11', '/handlers/3', '/hosts/1', '/reports', '/reports?view=effectiveness', '/reports?view=category', '/permission-changes', '/audit', '/runs', '/admin/rules', '/admin/hosts', '/admin/users', '/admin/groups', '/admin/issue-owners', '/admin/imports', '/admin/netiq', '/admin/prtg', '/admin/settings', '/admin/settings#ai', '/admin/settings#analysis', '/admin/settings#retention', '/admin/settings#health', '/admin/settings#guard', '/admin/settings#mail', '/admin/settings#dispatch', '/admin/settings#brand', '/setup', '/help/manual'];
const PROBE = `
const sel = e => e.tagName.toLowerCase() + (e.id ? '#' + e.id : '') + [...e.classList].slice(0, 3).map(c => '.' + c).join('');
const txt = e => norm(e.innerText).slice(0, 24);
const main = document.querySelector('main') || document.body;
const all = [...main.querySelectorAll('*')].filter(vis);
const seen = c => { const m = c.match(/[\\d.]+/g) || []; return !(m.length === 4 && +m[3] < 0.05); };
const lines = [];
for (const e of all) {
  if (/^(INPUT|SELECT|TEXTAREA|BUTTON|OPTION|SVG|PATH)$/i.test(e.tagName) || e.closest('button,.btn,.btn-group,svg,.badge')) continue;
  const c = getComputedStyle(e), r = e.getBoundingClientRect(); if (r.width < 200) continue;
  const y0 = r.top + scrollY;
  // 表格線畫在儲存格上：以整列為一條線；外框也可能是 box-shadow 畫的 1px 環
  if (e.tagName === 'TR' && e.cells.length) { const k = getComputedStyle(e.cells[e.cells.length > 1 ? 1 : 0]);
    if (parseFloat(k.borderBottomWidth) && k.borderBottomStyle !== 'none' && seen(k.borderBottomColor)) lines.push({ y: y0 + r.height - 1, a: r.left, b: r.right, e, s: '列下' }); }
  if (/0px 0px 0px 1px/.test(c.boxShadow) && !/rgba\\(0, 0, 0, 0\\) 0px 0px 0px 1px/.test(c.boxShadow)) { lines.push({ y: y0 - 1, a: r.left, b: r.right, e, s: '環上' }); lines.push({ y: y0 + r.height, a: r.left, b: r.right, e, s: '環下' }); }
  if (e.tagName === 'HR') { lines.push({ y: y0, a: r.left, b: r.right, e, s: 'hr' }); continue; }
  if (parseFloat(c.borderTopWidth) && c.borderTopStyle !== 'none' && seen(c.borderTopColor)) lines.push({ y: y0, a: r.left, b: r.right, e, s: '上' });
  if (parseFloat(c.borderBottomWidth) && c.borderBottomStyle !== 'none' && seen(c.borderBottomColor)) lines.push({ y: y0 + r.height - 1, a: r.left, b: r.right, e, s: '下' });
}
lines.sort((p, q) => p.y - q.y);
const dbl = []; for (let i = 0; i < lines.length; i++) for (let j = i + 1; j < lines.length && lines[j].y - lines[i].y <= 14; j++) {
  const p = lines[i], q = lines[j], d = q.y - p.y; if (d < 1.5 || p.e === q.e) continue;
  const o = Math.min(p.b, q.b) - Math.max(p.a, q.a); if (o < 0.7 * Math.min(p.b - p.a, q.b - q.a)) continue;
  dbl.push({ d: +d.toFixed(1), y: Math.round(p.y), p: sel(p.e) + p.s, q: sel(q.e) + q.s, near: txt(p.e) });
}
const uneven = []; const F = 'input:not([type=checkbox]):not([type=radio]):not([type=hidden]),select,button,a.btn';
for (const box of new Set(all.filter(e => e.matches(F)).map(e => e.closest('.row,.d-flex,.lf-filter-bar,form') || e.parentElement))) {
  const k = [...box.querySelectorAll(F)].filter(vis).filter(e => !e.closest('table')).map(e => ({ e, r: e.getBoundingClientRect() }));
  for (let i = 1; i < k.length; i++) { const p = k[i - 1].r, q = k[i].r; const dt = Math.abs(p.top - q.top), dh = Math.abs(p.height - q.height);
    if (dt > 0.9 && dt < 9 && q.left > p.left) uneven.push({ dt: +dt.toFixed(1), dh: +dh.toFixed(1), p: sel(k[i - 1].e) + ' ' + txt(k[i - 1].e).slice(0, 10), q: sel(k[i].e) + ' ' + txt(k[i].e).slice(0, 10) }); } }
const cut = all.filter(e => !e.children.length && norm(e.innerText) && e.scrollWidth > e.clientWidth + 1 && e.clientWidth && /hidden|clip/.test(getComputedStyle(e).overflowX)).map(e => ({ s: sel(e), t: norm(e.innerText).slice(0, 40), tip: !!(e.title || e.closest('[title]')) }));
const tall = []; const cover = []; const over = [];
for (const t of all.filter(e => e.tagName === 'TABLE')) {
  const rows = [...t.tBodies].flatMap(b => [...b.rows]).filter(vis); if (!rows.length) continue; const hs = rows.map(r => r.getBoundingClientRect().height).sort((a, b) => a - b);
  const mid = hs[hs.length >> 1]; if (mid > 100) tall.push({ s: sel(t), mid: Math.round(mid), n: rows.length });
  const w = t.parentElement; if (w.scrollWidth > w.clientWidth + 2) { over.push({ s: sel(t), need: w.scrollWidth, has: w.clientWidth });
    const th = [...(t.tHead?.rows[0]?.cells || [])].filter(vis); const st = th.find(c => getComputedStyle(c).position === 'sticky' && getComputedStyle(c).right !== 'auto');
    const edge = st ? st.getBoundingClientRect().left : w.getBoundingClientRect().right;
    cover.push({ s: sel(t), hidden: th.filter(c => c !== st && c.getBoundingClientRect().right > edge + 2).map(c => norm(c.innerText)) }); } }
const uniq = a => [...new Map(a.map(x => [JSON.stringify({ ...x, y: 0, near: 0, t: 0 }), x])).values()];
return { h: +(document.documentElement.scrollHeight / innerHeight).toFixed(1), dbl: uniq(dbl).slice(0, 12), uneven: uniq(uneven).slice(0, 12), cutN: cut.length, cutNoTip: cut.filter(c => !c.tip).slice(0, 6), tall, over, cover };`;
const EXPAND = `document.querySelectorAll('main details:not([open])').forEach(d => d.open = true); [...document.querySelectorAll('main [aria-expanded=false]')].filter(vis).filter(b => !b.matches('[data-bs-toggle=dropdown]')).slice(0, 25).forEach(b => b.click()); return 1`;
const res = {};
await Promise.all(widths.split(',').map(async w => {
    const s = `P-量測-${account}-${w}`;
    for (const p of PAGES) {
        const body = { s, account, w: +w, h: w < 600 ? 812 : 900, keep: true, acts: [{ goto: p, shot: false }, { eval: PROBE, shot: false }, { eval: EXPAND, shot: false }, { eval: PROBE, shot: false }] };
        const t = await (await fetch(`http://localhost:${ctl}/do`, { method: 'POST', body: JSON.stringify(body) })).text();
        const j = [...t.matchAll(/\n   → (\{.*)/g)].map(m => JSON.parse(m[1]));
        res[`${w} ${p}`] = j.length === 2 ? { 載入: j[0], 展開: j[1] } : { 錯誤: t.slice(0, 400) };
    }
}));
writeFileSync(out, JSON.stringify(res, null, 1));
for (const [k, v] of Object.entries(res).sort()) { if (v.錯誤) { console.log(k, '錯誤', v.錯誤.slice(0, 200)); continue; }
    const f = x => `屏${x.h} 雙線${x.dbl.length} 不齊${x.uneven.length} 裁切${x.cutN}/${x.cutNoTip.length} 高列${x.tall.map(t => t.mid).join(',') || 0} 橫捲${x.over.length}`; console.log(k, '｜載入', f(v.載入), '｜展開', f(v.展開)); }
