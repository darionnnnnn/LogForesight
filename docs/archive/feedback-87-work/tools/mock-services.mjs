// 初始設定實測用的本機模擬服務：Sentinel（:5181）、OpenAI 相容 AI（:5182）、SMTP（:5183）。只監聽 127.0.0.1。
// 用法：node mock-services.mjs [主機數=120]
import { createServer } from 'node:http';
import net from 'node:net';
const N = Number(process.argv[2] || 120);
const hosts = Array.from({ length: N }, (_, i) => ({ ip: `10.60.${Math.floor(i / 60) + 1}.${i % 60 + 10}`, name: `SRV-${['AD', 'FILE', 'SQL', 'WEB', 'APP'][i % 5]}${String(i + 1).padStart(3, '0')}`, i }));
const jobs = new Map(); let seq = 0;
const KIND = [
    h => h.i % 3 === 0 && ['System', 'Service Control Manager', 7034, 4, 'The Print Spooler service terminated unexpectedly.'],
    h => h.i % 11 === 0 && ['System', 'disk', 153, 3, 'The IO operation at logical block address 0x1 for Disk 0 was retried.'],
    h => h.i % 7 === 0 && ['Application', 'Application Error', 1000, 4, 'Faulting application name: app.exe'],
    () => ['System', 'Microsoft-Windows-DistributedCOM', 10016, 3, 'The application-specific permission settings do not grant Local Activation permission']];
function events(q) {
    const f = q.filter || '', from = Date.parse(q.start), to = Date.parse(q.end); const out = [];
    const [pos, neg = ''] = f.split(' AND NOT ');
    const ips = new Set([...pos.matchAll(/repip:(\d+\.\d+\.\d+\.\d+)/g)].map(m => m[1])), pre = [...pos.matchAll(/repip:([\d.]+)\*/g)].map(m => m[1]);
    for (const h of hosts) {
        if (!(ips.has(h.ip) || pre.some(p => h.ip.startsWith(p))) || neg.includes(h.ip + ' ') || neg.includes(h.ip + ')')) continue;
        for (let d = from; d < to; d += 86400000) for (const k of KIND) { const e = k(h); if (e) for (let n = 0; n < 3; n++) out.push({ dt: new Date(d + 3600000 * (3 + n)).toISOString(), rv40: String(e[2]), obssvcname: e[1], rv150: e[0], repip: h.ip, sn: h.name, dhn: h.name, sev: String(e[3]), msg: e[4], evt: e[1] }); }
    }
    return out;
}
const J = (r, o, c = 200) => { r.writeHead(c, { 'Content-Type': 'application/json' }); r.end(JSON.stringify(o)); };
createServer((q, r) => { let b = ''; q.on('data', d => b += d); q.on('end', () => {
    const u = new URL(q.url, 'http://127.0.0.1:5181'); console.log('sentinel', q.method, u.pathname, b.slice(0, 200));
    if (u.pathname.endsWith('/auth/tokens')) return J(r, { Token: 'mock-token' });
    if (q.method === 'DELETE') return J(r, {});
    if (q.method === 'POST') { const id = ++seq; jobs.set(String(id), events(JSON.parse(b))); return J(r, { '@href': `http://127.0.0.1:5181/SentinelRESTServices/objects/event-search/${id}` }, 201); }
    const m = u.pathname.match(/event-search\/(\d+)(\/results)?/);
    if (m && m[2]) { const p = Number(u.searchParams.get('page') || 1), s = Number(u.searchParams.get('pgsize') || 500); return J(r, { objects: jobs.get(m[1]).slice((p - 1) * s, p * s) }); }
    if (m) { const n = jobs.get(m[1])?.length || 0; return J(r, { status: 2, found: n, avail: n, results: `http://127.0.0.1:5181/SentinelRESTServices/objects/event-search/${m[1]}/results?page=1&pgsize=500` }); }
    J(r, { Authorized: 'true' }); }); }).listen(5181, '127.0.0.1');
createServer((q, r) => { let b = ''; q.on('data', d => b += d); q.on('end', () => { console.log('ai', q.method, q.url); q.url.endsWith('/models') ? J(r, { data: [{ id: 'local-model', object: 'model' }] }) : J(r, { id: 'x', object: 'chat.completion', model: 'local-model', choices: [{ index: 0, finish_reason: 'stop', message: { role: 'assistant', content: 'OK' } }], usage: { prompt_tokens: 1, completion_tokens: 1, total_tokens: 2 } }); }); }).listen(5182, '127.0.0.1');
net.createServer(s => { let data = false; s.write('220 mock\r\n'); s.on('error', () => { }); s.on('data', d => { for (const l of d.toString().split('\r\n')) { if (data) { if (l === '.') { data = false; s.write('250 ok\r\n'); } continue; } if (!l) continue; const c = l.slice(0, 4).toUpperCase(); console.log('smtp', l.slice(0, 80)); if (c === 'DATA') { data = true; s.write('354 go\r\n'); } else if (c === 'QUIT') { s.end('221 bye\r\n'); } else s.write('250 ok\r\n'); } }); }).listen(5183, '127.0.0.1');
console.log('mock ready', N);
