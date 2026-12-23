// 畫面測試用的假 AI（chat completions）。預設聽 8080，對上 UI 資料集「ai」變體的 AI 位址。
//
// 用法：node fake-ai.mjs [--port 8080] [--delay 毫秒] [--serial]
//   --serial：一次只處理一題，模擬地端模型主機。
// 執行中可調整與查詢（量測步驟以 fetch 呼叫，已開 CORS）：
//   POST /__fake/config  { delay, serial, status, finishReason, content, replies: [{ match, content }] }   只改有給的欄位；
//                        replies 由上而下以子字串比對使用者提示，命中就回該段內容
//   GET  /__fake/state   { requests, active, maxActive, prompts: [{ system, user }] }（提示只留最近 50 筆）
//   POST /__fake/reset   設定還原成啟動時、清空紀錄
// 前景執行，Ctrl+C 結束。

import { createServer } from 'node:http';

const argv = process.argv.slice(2);
const option = (name, fallback) => (argv.includes(`--${name}`) ? argv[argv.indexOf(`--${name}`) + 1] : fallback);
const port = Number(option('port', 8080));

const DEFAULT_REPLY = '這是假 AI 的回覆。\n\n- 第一點\n- 第二點\n\n以上是測試內容。';
const initial = () => ({ delay: Number(option('delay', 0)), serial: argv.includes('--serial'), status: 200, finishReason: 'stop', content: DEFAULT_REPLY, replies: [] });
let config = initial();
let state = { requests: 0, active: 0, maxActive: 0, prompts: [] };
let tail = Promise.resolve();

const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));

async function readBody(request) {
    const chunks = [];
    for await (const chunk of request) chunks.push(chunk);
    return Buffer.concat(chunks).toString('utf8');
}

function send(response, status, value) {
    response.writeHead(status, {
        'Content-Type': 'application/json; charset=utf-8',
        'Access-Control-Allow-Origin': '*', 'Access-Control-Allow-Headers': '*'
    });
    response.end(JSON.stringify(value));
}

async function complete(body, response) {
    const messages = JSON.parse(body).messages || [];
    const of = role => messages.filter(m => m.role === role).map(m => m.content).join('\n');
    const prompt = { system: of('system'), user: of('user') };
    state.requests++;
    state.prompts = [...state.prompts, prompt].slice(-50);
    state.maxActive = Math.max(state.maxActive, ++state.active);
    try {
        const work = () => sleep(config.delay);
        if (config.serial) {
            const mine = tail.then(work);
            tail = mine.catch(() => { });
            await mine;
        } else {
            await work();
        }
    } finally {
        state.active--;
    }
    if (config.status !== 200) return send(response, config.status, { error: '假 AI 設定為失敗' });
    const content = config.replies.find(r => prompt.user.includes(r.match))?.content ?? config.content;
    return send(response, 200, {
        choices: [{ message: { role: 'assistant', content }, finish_reason: config.finishReason }],
        usage: { prompt_tokens: 1, completion_tokens: 1, total_tokens: 2 }
    });
}

createServer(async (request, response) => {
    try {
        if (request.method === 'OPTIONS') return send(response, 200, {});
        const body = await readBody(request);
        if (request.url === '/__fake/state') return send(response, 200, state);
        if (request.url === '/__fake/config') { config = { ...config, ...JSON.parse(body) }; return send(response, 200, config); }
        if (request.url === '/__fake/reset') {
            config = initial();
            state = { requests: 0, active: state.active, maxActive: state.active, prompts: [] };
            return send(response, 200, config);
        }
        if (request.url.endsWith('/chat/completions')) return await complete(body, response);
        return send(response, 404, { error: 'not found' });
    } catch (error) {
        return send(response, 400, { error: String(error.message) });
    }
}).listen(port, '127.0.0.1', () => console.log(`假 AI：http://127.0.0.1:${port}`));
