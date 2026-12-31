/**
 * 風險日詳情「問題」欄的判斷層（issueCell）與列展開的佐證層（evidencePanel）——docs/archive/FEEDBACK-69-PLAN.md 批次B。
 * 以 extractFunction 切出 production 函式本體一起執行；只有 renderTable、severityCell、AI 與 modal 這類
 * 和本契約無關的外部相依用替身，collapsibleText、metaLine、button 都是 production 版本。
 */
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { installDom } from './mini-dom.mjs';
import { loadElements, loadButton } from './load-elements.mjs';

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const repoRoot = path.resolve(scriptDir, '..', '..');
const readJs = (...parts) => fs.readFileSync(path.join(repoRoot, 'LogForesight.Web', 'wwwroot', 'js', ...parts), 'utf8')
    .replaceAll('\r\n', '\n').replace(/^﻿/, '');
const recordDetail = readJs('pages', 'record-detail.js');
const uiSource = readJs('core', 'ui.js');

function extractFunction(source, declaration) {
    const start = source.indexOf(declaration);
    assert(start >= 0, `找不到 production 函式：${declaration}`);
    const open = source.indexOf('{', source.indexOf(')', start));
    let depth = 0;
    for (let i = open; i < source.length; i++) {
        if (source[i] === '{') depth++;
        else if (source[i] === '}' && --depth === 0) return source.slice(start, i + 1);
    }
    throw new Error(`production 函式未閉合：${declaration}`);
}
/** 這次才有的共用小函式：沒有時回空字串，讓案例紅在行為上而不是找不到宣告 */
const optionalFunction = (source, declaration) => source.includes(declaration) ? extractFunction(source, declaration) : '';
function extractLine(source, prefix) {
    const start = source.indexOf(prefix);
    assert(start >= 0, `找不到 production 宣告：${prefix}`);
    return source.slice(start, source.indexOf('\n', start));
}

const dom = installDom();
globalThis.window = { addEventListener: () => {} };
const { disclosure, metaLine } = loadElements(dom);

// production 的 collapsibleText 與 button
const printSetup = uiSource.slice(uiSource.indexOf('const printableCollapsibles'), uiSource.indexOf('function hookCollapsiblePrint'));
const collapsibleText = new Function('COLLAPSE_LIMIT', 'disclosure', `${printSetup}
${extractFunction(uiSource, 'function prunePrintableCollapsibles')}
${extractFunction(uiSource, 'function hookCollapsiblePrint')}
${extractFunction(uiSource, 'export function collapsibleText').replace(/^export /, '')}
return collapsibleText;`)(300, disclosure);
const button = loadButton(dom);

const mark = (cls, text = '') => { const el = document.createElement('div'); el.className = cls; el.textContent = text; return el; };
// renderTable 替身：逐列逐欄呼叫 production 的 render，把回傳元素（或字串）放進 td
const renderTableStub = (wrap, { columns, rows }) => {
    for (const row of rows) {
        const tr = document.createElement('tr');
        for (const col of columns) {
            const td = document.createElement('td');
            const v = col.render(row);
            if (typeof v === 'string') td.textContent = v; else td.appendChild(v);
            tr.appendChild(td);
        }
        wrap.appendChild(tr);
    }
};

const ctx = { currentDetail: { detailPruned: false }, aiAvailable: false, modals: [] };
const names = ['issueCell', 'issueStateBadges', 'evidencePanel', 'guidancePanel', 'appendList', 'sourceEvidenceBlock', 'sourceEvidenceSummaryParts', 'localDayKey',
    'formatSourceClock', 'formatSourceLocal', 'formatSourceUtc',
    'residualCredentialBlock', 'loginFailureDetailsTable', 'keyDetailsBlock', 'sampleMessagesTrigger', 'trendCell'];
const body = [
    extractLine(recordDetail, 'const TREND_WORDS'),
    recordDetail.includes('const SUPPRESSED_NOTE') ? extractLine(recordDetail, 'const SUPPRESSED_NOTE') : '',
    ...names.map(n => extractFunction(recordDetail, `function ${n}(`))
].join('\n');
const fns = new Function('document', 'collapsibleText', 'metaLine', 'disclosure', 'button', 'severityCell', 'formatNumber', 'renderTable',
    'renderAiInline', 'aiInterpretPanel', 'prtgTrendEvidenceBlock', 'showDetailModal', 'sampleMessagesBody', 'ctx',
    `const currentDetail = new Proxy({}, { get: (_, k) => ctx.currentDetail[k] });
     const aiAvailableRef = () => ctx.aiAvailable;
     ${body.replaceAll('aiAvailable ?', 'aiAvailableRef() ?')}
     return { ${names.join(', ')} };`)(
    document, collapsibleText, metaLine, disclosure, button, () => mark('severity', '高'), n => String(n), renderTableStub,
    (el, t) => { el.textContent = t; }, () => mark('ai-interpret', 'AI'), () => mark('prtg-evidence', 'PRTG'),
    opts => ctx.modals.push(opts), () => mark('samples'), ctx);

const baseIssue = (extra = {}) => ({
    sourceEventLabel: 'Security 4625', logName: 'Security', severity: 'High', count: 3,
    firstSeen: '01:00', lastSeen: '02:00', ...extra
});
const all = n => { const out = []; const walk = x => { out.push(x); (x.children || []).forEach(walk); }; walk(n); return out; };
const hasClass = (n, cls) => all(n).some(x => (x.className || '').split(' ').includes(cls));
const allText = n => all(n).map(x => x.textContent || '').join('|');
const labelsOf = panel => panel.children.map(s => s.children[0].textContent);
const reset = () => { ctx.currentDetail = { detailPruned: false }; ctx.aiAvailable = false; ctx.modals.length = 0; };
const obs = n => Array.from({ length: n }, (_, i) => ({
    sourceKind: 'Prtg', resourceScope: 'Host', exactHostKey: `h${i}`, exactResourceKey: `r${i}`,
    eventTimeUtc: i === 0 ? null : '2026-01-01T00:00:00Z', nativeReference: i === 2 ? 'ref' : null
}));
const hhmm = iso => { const d = new Date(iso); return `${String(d.getHours()).padStart(2, '0')}:${String(d.getMinutes()).padStart(2, '0')}`; };
// 來源觀測摘要不得出現的三句內部用語（第 81 輪批次 T）
const INTERNAL_PHRASES = ['無時間解讀，不能推定連續狀態', '群組顯示時段不是來源時間窗', '原生參照'];
const failure = (account, extra = {}) => ({ account, source: 'WS01', logonTypeText: '網路', reasonText: '密碼錯誤', count: 3, ...extra });
const clickOf = b => (b.listeners.click || []).forEach(h => h({ stopPropagation() { b._stopped = true; } }));
const LEGACY = 'TP-BKSVR02$ Account Domain: BRK Logon ID: 0x3E7 Group: Security ID: S-1-5-32-544 Group Name: Administrators Group Domain: Builtin Changed Attributes: SAM Account Name: - SID History: - Additional Information: Privileges: -';

const cases = {
    // ── 判斷層 ──
    judgmentLayerOrder() {
        reset();
        const { issueCell } = fns;
        const wrap = issueCell(baseIssue({ guidance: { explanation: '有人一直猜密碼' }, knownIssue: '已知問題 A' }));
        const [head, explain, known, meta] = wrap.children;
        assert(head.className.includes('lf-issue-cell__head'));
        assert.equal(head.children[0].textContent, '高', '嚴重度與標題同一行、在標題前');
        assert.equal(head.children[1].textContent, 'Security 4625');
        assert(explain.className.includes('lf-issue-cell__explain'));
        assert.equal(explain.textContent, '有人一直猜密碼');
        assert.equal(known.textContent, '已知問題 A');
        assert(meta.className.includes('lf-meta-line'));
        assert.deepEqual(meta.children.map(c => c.textContent), ['3 次', '最早 01:00、最晚 02:00', 'Security']);
        assert(!allText(wrap).includes('群組顯示時段 '), '判斷層不再出現「群組顯示時段」字樣');
        const once = fns.issueCell(baseIssue({ lastSeen: '01:00' }));
        assert(allText(once).includes('出現於 01:00'), '只有一個時間點就不寫最早最晚');
    },
    identicalTextShownOnce() {
        reset();
        const wrap = fns.issueCell(baseIssue({ guidance: { explanation: '同一句話' }, knownIssue: ' 同一句話 ' }));
        assert.equal(wrap.children.map(c => c.textContent).filter(t => t.trim() === '同一句話').length, 1);
    },
    noGuidanceLeavesNoEmptyNode() {
        reset();
        const plain = fns.issueCell(baseIssue({ guidance: null }));
        assert.equal(plain.children.length, 2, '只有標題列與次要資訊行');
        const impactOnly = fns.issueCell(baseIssue({ guidance: { impact: '有影響' } }));
        assert.equal(impactOnly.children.length, plain.children.length, '沒有白話說明時不得多出節點');
        assert(fns.issueCell(baseIssue({ distinctMessageCount: 4 })).children[1].textContent.includes('4 種訊息'));
    },
    judgmentExcludesEvidence() {
        reset();
        const issue = baseIssue({
            keyDetails: '相關帳號(1個): alice', sampleMessages: ['m1', 'm2'],
            loginFailureDetails: [failure('alice')], sourceObservations: obs(3), prtgTrendEvidence: { ruleCode: 'x' },
            residualCredentialBasis: '依據文字', residualCredentialRetry: true
        });
        const wrap = fns.issueCell(issue);
        const text = allText(wrap);
        assert(!text.includes('密碼錯誤'), '登入失敗明細不在判斷層');
        assert(!text.includes('來源事件編號') && !text.includes('技術細節'), '來源觀測不在判斷層');
        assert(!text.includes('依據文字'), '殘留憑證依據不在判斷層（徽章在）');
        assert(text.includes('疑似殘留憑證重試'));
        assert(hasClass(wrap, 'lf-key-details'), '帳號摘要留在判斷層');
        const sample = all(wrap).find(n => n.tagName === 'BUTTON' && (n.textContent || '').includes('原始訊息'));
        assert(sample, '原始訊息按鈕留在判斷層（一次點擊）');
        assert.equal(sample.getAttribute('aria-haspopup'), 'dialog');
        assert(!sample.className.includes('btn-link'));
        clickOf(sample);
        assert(sample._stopped, '列內按鈕不得連帶觸發列展開');
        assert.equal(ctx.modals.length, 1);
    },
    prunedDayShowsHintNotDetails() {
        reset();
        ctx.currentDetail = { detailPruned: true };
        const wrap = fns.issueCell(baseIssue({ keyDetails: '相關帳號(1個): alice', sampleMessages: ['m'], residualCredentialBasis: 'x' }));
        const text = allText(wrap);
        assert(text.includes('已超過保留期並清除'));
        assert(!hasClass(wrap, 'lf-key-details'));
        assert(!text.includes('原始訊息'));
        assert(!text.includes('殘留憑證'));
    },
    // ── 帳號／來源摘要：邊界兩側 ──
    keyDetailsNone() {
        reset();
        assert(!hasClass(fns.issueCell(baseIssue()), 'lf-key-details'));
    },
    keyDetailsOneAccount() {
        reset();
        const block = fns.keyDetailsBlock('相關帳號(1個): alice');
        assert.equal(block.children.length, 1);
        const row = block.children[0];
        assert.equal(row.children[0].textContent, '相關帳號(1個)');
        assert(row.children[0].className.includes('lf-text-label'));
        assert.equal(row.children[1].textContent, 'alice');
        assert(!all(block).some(n => (n.className || '').includes('text-danger')), '帳號是佐證不是風險訊號，不上紅字');
    },
    keyDetailsAccountsAndIps() {
        reset();
        const block = fns.keyDetailsBlock('相關帳號(2個): a, b；來源IP(1個): 10.0.0.1');
        assert.deepEqual(block.children.map(r => r.children[0].textContent), ['相關帳號(2個)', '來源IP(1個)']);
        const ipOnly = fns.keyDetailsBlock('來源IP(1個): 10.0.0.1');
        assert.equal(ipOnly.children.length, 1);
        assert.equal(ipOnly.children[0].children[1].textContent, '10.0.0.1');
    },
    keyDetailsManyAccountsCollapsible() {
        reset();
        const accounts = Array.from({ length: 50 }, (_, i) => `account-${String(i).padStart(2, '0')}`).join(', ');
        const block = fns.keyDetailsBlock(`相關帳號(50個): ${accounts}`);
        const toggle = all(block).find(n => (n.className || '').includes('lf-collapsible__toggle'));
        assert(toggle, '超過門檻的帳號清單收合，有切換鈕');
        clickOf(toggle);
        assert(allText(block).includes('account-49'), '展開後看得到全部帳號');
    },
    keyDetailsLegacyWholeMessage() {
        reset();
        const labeled = fns.keyDetailsBlock(`相關帳號(1個): ${LEGACY}`);
        assert.equal(labeled.children[0].children[0].textContent, '相關帳號(1個)', '在第一個冒號切開，值內的冒號保留');
        assert(allText(labeled).includes('Privileges: -'));
        const raw = fns.keyDetailsBlock(LEGACY);
        assert(raw.children[0].className.includes('lf-text-data'), '切不出「標籤：值」形狀時整段原樣顯示');
        assert.equal(raw.children[0].textContent, LEGACY);
        // 兩種形狀的值都在可任意折行的容器內：不帶的話，表格內 lf-text-data 不斷行，長值越過格子蓋住隔壁欄（第 73 輪 D）
        assert(labeled.className.split(' ').includes('lf-break-anywhere'), '有標籤的值可任意折行');
        assert(raw.className.split(' ').includes('lf-break-anywhere'), '整段原樣的值可任意折行');
    },
    // ── 佐證層 ──
    guidancePanelOmitsExplanationLabel() {
        reset();
        assert.equal(fns.guidancePanel({ guidance: { explanation: '只有說明' } }), null);
        const panel = fns.guidancePanel({ guidance: { explanation: '說明文字', impact: '會被入侵', nextSteps: ['改密碼'] } });
        assert(panel);
        assert(!allText(panel).includes('說明文字'), '白話說明已在判斷層，佐證不重複');
    },
    guidanceThreeLayers() {
        // 佐證層三層：小標用 lf-guidance__label；處置步驟有先後用編號清單；內文不再縮成小字
        reset();
        const panel = fns.guidancePanel({ guidance: { impact: '會被入侵', likelyCauses: ['甲', '乙'], nextSteps: ['先做', '再做'] } });
        const labels = all(panel).filter(n => (n.className || '').split(' ').includes('lf-guidance__label')).map(n => n.textContent);
        assert.deepEqual(labels, ['影響', '可能原因', '處置步驟']);
        const lists = all(panel).filter(n => n.tagName === 'OL' || n.tagName === 'UL');
        assert.deepEqual(lists.map(l => l.tagName), ['UL', 'OL'], '可能原因用項目符號、處置步驟用編號');
        assert.deepEqual(lists.map(l => l.children.length), [2, 2]);
        assert(!all(panel).some(n => (n.className || '').split(' ').includes('small')), '處置參考的內文與清單不帶 small');
    },
    sourceEvidenceKeysMuted() {
        // 來源觀測的欄位名與值分開包裝（在「技術細節」展開區內）；時間值是技術值
        reset();
        const block = fns.sourceEvidenceBlock({ sourceObservations: obs(3) });
        const row = block.children[2].children[1];
        const keys = all(row).filter(n => (n.className || '').split(' ').includes('lf-source-obs__key')).map(n => n.textContent);
        assert.deepEqual(keys, ['來源：', '範圍：', '主機：', '資源：', '時間：', 'UTC：']);
        assert.equal(row.children[0].textContent, '來源：PRTG；範圍：主機；主機：h1；資源：r1', '文字內容與順序不變');
        assert(all(row.children[1]).some(n => (n.className || '').split(' ').includes('lf-text-data')), '時間值是技術值');
    },
    evidencePanelAllSections() {
        reset();
        const panel = fns.evidencePanel(baseIssue({
            guidance: { impact: '會被入侵' }, loginFailureDetails: [failure('alice')],
            prtgTrendEvidence: { ruleCode: 'x' }, residualCredentialBasis: '依據', sourceObservations: obs(2)
        }));
        assert.deepEqual(labelsOf(panel), ['處置參考', '登入失敗明細', '數值趨勢', '殘留憑證判定', '來源觀測']);
        assert(panel.className.includes('lf-evidence'));
    },
    evidencePanelSingleSection() {
        reset();
        assert.deepEqual(labelsOf(fns.evidencePanel(baseIssue({ sourceObservations: obs(1) }))), ['來源觀測']);
        ctx.aiAvailable = true;
        assert.deepEqual(labelsOf(fns.evidencePanel(baseIssue())), ['AI 判讀', '來源觀測'], '沒有知識庫但 AI 可用時提供 AI 判讀');
    },
    // 第 81 輪 B5：區段標題與按鈕不同名——標題「AI 判讀」不動，按鈕是「產生判讀」，產生後的結果徽章維持「AI 判讀」
    aiInterpretButtonIsLabelledGenerate() {
        const real = new Function('document', 'makeButton', 'withBusy', 'api', 'renderAiText', 'collapsibleText',
            `const hostId = 1, date = '2026-01-01';\n${extractFunction(recordDetail, 'function aiInterpretPanel(')}\nreturn aiInterpretPanel;`)(
            document, button, () => () => {}, {}, () => {}, n => n);
        const panel = real({ issueKey: 'k' });
        const btn = panel.children[0];
        assert.equal(btn.tagName, 'BUTTON');
        assert.equal(btn.textContent, '產生判讀');
        assert(recordDetail.includes("badge: 'AI 判讀'"), '結果徽章維持「AI 判讀」');
        reset();
        ctx.aiAvailable = true;
        assert.deepEqual(labelsOf(fns.evidencePanel(baseIssue())), ['AI 判讀', '來源觀測'], '區段標題清單不變');
    },
    evidencePanelStatesMissingSourceObservations() {
        // 面板有其他佐證但沒有來源觀測：要明講「未保存」（分得出「沒有」與「漏顯示」），截斷也要講
        reset();
        const panel = fns.evidencePanel(baseIssue({ loginFailureDetails: [failure('alice')], sourceObservationsTruncated: true }));
        assert.deepEqual(labelsOf(panel), ['登入失敗明細', '來源觀測']);
        assert(allText(panel).includes('未儲存可核對的來源觀測'));
        assert(allText(panel).includes('清單已截斷'));
        // 有觀測時不出現這一句
        assert(!allText(fns.evidencePanel(baseIssue({ sourceObservations: obs(1) }))).includes('未儲存'));
    },
    evidencePanelNoneReturnsNull() {
        reset();
        assert.equal(fns.evidencePanel(baseIssue()), null, '四區皆無時不可展開、不出現空面板');
        assert.equal(fns.evidencePanel(baseIssue({ guidance: { explanation: '只有說明' }, sourceObservations: [] })), null);
    },
    evidencePanelPrunedKeepsGuidanceOnly() {
        reset();
        ctx.currentDetail = { detailPruned: true };
        const issue = baseIssue({ guidance: { impact: '會被入侵' }, loginFailureDetails: [failure('a')], sourceObservations: obs(2) });
        assert.deepEqual(labelsOf(fns.evidencePanel(issue)), ['處置參考'], '詳情已清除時只剩知識庫的處置參考');
        assert.equal(fns.evidencePanel(baseIssue({ loginFailureDetails: [failure('a')] })), null);
    },
    sourceEvidenceList() {
        reset();
        const block = fns.sourceEvidenceBlock({ sourceObservations: obs(3) });
        const summary = block.children[0].children.map(c => c.textContent);
        // obs(3)：第 1 筆沒有時間、第 2、3 筆是 2026-01-01T00:00Z 的事件
        assert.deepEqual(summary, [`2 筆事件：${hhmm('2026-01-01T00:00:00Z')}、${hhmm('2026-01-01T00:00:00Z')}`, '1 筆沒有時間資訊']);
        assert.equal(block.children[2].children.length, 3, '三筆各一列（在技術細節內）');
        assert(!all(block).some(n => n.tagName === 'A'), '佐證層內不產生連結');
        const buttons = all(block).filter(n => n.tagName === 'BUTTON');
        assert.deepEqual(buttons.map(b => b.textContent), ['技術細節'], '只有技術細節的展開鈕');
        assert(block.children[2].className.split(' ').includes('d-none'), '原始欄位預設收合');
        // 三句內部用語零命中
        const text = allText(block);
        for (const phrase of INTERNAL_PHRASES) assert(!text.includes(phrase), `不得出現內部用語：${phrase}`);
    },
    // 摘要用當地時間：同一天只列時分、跨日帶月-日；區間與事件分開寫
    sourceEvidenceLocalTimeSummary() {
        reset();
        const at = (h, m, day = 1) => new Date(2026, 0, day, h, m).toISOString();
        const ev = iso => ({ sourceKind: 'Prtg', resourceScope: 'Host', exactHostKey: 'h', exactResourceKey: 'h', eventTimeUtc: iso, windowResolution: 'x' });
        const sameDay = fns.sourceEvidenceBlock({ sourceObservations: [ev(at(1, 4)), ev(at(1, 0)), ev(at(1, 2))] });
        assert.deepEqual(sameDay.children[0].children.map(c => c.textContent), ['3 筆事件：01:00、01:02、01:04'], '事件依時間排序、當地時間');
        const crossDay = fns.sourceEvidenceBlock({ sourceObservations: [ev(at(23, 50, 1)), ev(at(0, 10, 2))] });
        assert.deepEqual(crossDay.children[0].children.map(c => c.textContent), ['2 筆事件：01-01 23:50、01-02 00:10'], '跨日時帶月-日');
        const win = { sourceKind: 'Prtg', resourceScope: 'Host', exactHostKey: 'h', exactResourceKey: 'h', windowStartUtc: at(1, 0), windowEndUtc: at(2, 0), windowResolution: 'x' };
        const mixed = fns.sourceEvidenceBlock({ sourceObservations: [ev(at(1, 30)), win] });
        assert.deepEqual(mixed.children[0].children.map(c => c.textContent), ['1 筆事件：01:30', '1 筆時間區間：01:00–02:00']);
        const many = fns.sourceEvidenceBlock({ sourceObservations: Array.from({ length: 10 }, (_, i) => ev(at(1, i))) });
        assert(many.children[0].children[0].textContent.endsWith('…'), '時間點太多時以「…」收尾');
    },
    // 反例先確認守門會中，再確認 production 原始碼零命中
    sourceEvidenceNoInternalPhrases() {
        const hit = text => INTERNAL_PHRASES.filter(p => text.includes(p));
        assert.deepEqual(hit('3 筆無時間解讀，不能推定連續狀態；群組顯示時段不是來源時間窗；1 筆有原生參照'), INTERNAL_PHRASES, '舊文字三句都會被守門抓到');
        assert.deepEqual(hit(recordDetail), [], 'record-detail.js 不得再出現內部用語');
    },
    // ── 第 73 輪 E：沒有值的行不逐筆印、警語移到摘要行、本頁主機顯示名稱 ──
    sourceEvidenceUnknownLinesOmitted() {
        reset();
        const block = fns.sourceEvidenceBlock({ sourceObservations: obs(3) });
        const rows = block.children[2].children;
        assert.deepEqual(rows.map(r => r.children.length), [2, 2, 3], '只印來源與時間兩行；有來源事件編號的那筆多一行');
        assert(!allText(block).includes('來源事件編號：未知'), '不逐筆印未知的來源事件編號');
        assert(!allText(block).includes('時間依據：'), '沒有時間依據時不逐筆印');
        assert(allText(rows[2]).includes('來源事件編號：ref'), '有值的來源事件編號照印');
    },
    sourceEvidencePartialResolution() {
        reset();
        const items = obs(3);
        items[1].windowResolution = '整日彙總';
        const block = fns.sourceEvidenceBlock({ sourceObservations: items });
        const summary = block.children[0].children.map(c => c.textContent);
        assert(!summary.some(t => t.includes('缺少時間依據')), '已列出時間的摘要不再說缺少時間依據');
        assert(allText(block.children[2].children[1]).includes('時間依據：整日彙總'), '有值的時間依據照印');
    },
    sourceEvidenceOwnHostName() {
        reset();
        ctx.currentDetail = { detailPruned: false, hostId: 12, hostName: 'SRV-01' };
        const own = { sourceKind: 'SentinelWindows', resourceScope: 'Host', exactHostKey: 'host-id:12', exactResourceKey: 'host-id:12', eventTimeUtc: '2026-01-01T00:00:00Z' };
        const other = { ...own, exactHostKey: 'host-id:99', exactResourceKey: 'vol-C' };
        const text = allText(fns.sourceEvidenceBlock({ sourceObservations: [own, other] }));
        assert(text.includes('主機：SRV-01'), '本頁主機的內部鍵顯示主機名稱');
        assert(!text.includes('資源：host-id:12'), '資源鍵與主機鍵相同時不重複');
        assert(text.includes('主機：host-id:99'), '別台主機的鍵原樣顯示，不猜名稱');
        assert(text.includes('資源：vol-C'), '資源鍵不同時照印');
    },
    sourceEvidenceTruncatedMarker() {
        reset();
        assert(allText(fns.sourceEvidenceBlock({ sourceObservations: obs(1), sourceObservationsTruncated: true })).includes('清單已截斷'));
    },
    sourceEvidenceZeroReturnsNull() {
        reset();
        assert.equal(fns.sourceEvidenceBlock({ sourceObservations: [], sourceObservationsTruncated: true }), null);
        assert.equal(fns.sourceEvidenceBlock({}), null);
    },
    loginFailureLongAccountCollapses() {
        reset();
        const long = fns.loginFailureDetailsTable({ loginFailureDetails: [failure('a'.repeat(200))] });
        assert(hasClass(long, 'lf-collapsible__toggle'), '200 字帳號應被收合');
        const short = fns.loginFailureDetailsTable({ loginFailureDetails: [failure('a'.repeat(10), { isComputerAccount: true })] });
        assert(!hasClass(short, 'lf-collapsible__toggle'), '10 字帳號不得收合');
        assert(allText(short).includes('（電腦帳號）'));
    },
    loginFailureLongSourceAndReasonCollapse() {
        reset();
        const wrap = fns.loginFailureDetailsTable({ loginFailureDetails: [failure('u', { source: 's'.repeat(100), reasonText: 'r'.repeat(100) })] });
        assert.equal(all(wrap).filter(n => (n.className || '').includes('lf-collapsible__toggle')).length, 2);
    },
    // ── 趨勢欄 ──
    trendCellSplitsWordAndNumbers() {
        reset();
        const cell = fns.trendCell('頻率上升\n前一日 3 次\n歷史基準 1 次');
        assert.equal(cell.children[0].textContent, '頻率上升');
        assert(cell.children[0].className.includes('lf-trend__word--up'));
        assert.deepEqual(cell.children[1].children.map(c => c.textContent), ['前一日 3 次', '歷史基準 1 次']);
        const steady = fns.trendCell('重複發生\n前一日 3 次');
        assert(!steady.children[0].className.includes('--up'));
        const numbersOnly = fns.trendCell('前一日 3 次');
        assert.equal(numbersOnly.children.length, 1, '沒有狀態詞時整段都是數字');
        assert(numbersOnly.children[0].className.includes('lf-meta-line'));
        assert.equal(fns.trendCell('').textContent, '');
        assert.equal(fns.trendCell('首次出現').children.length, 1, '只有狀態詞時不留空的數字行');
    },
    // ── 問題狀態、計數與處理面板 ──
    defaultUnhandledBadgeWording() {
        for (const canHandle of [true, false]) {
            const statusControl = new Function('document', 'currentDetail', 'smallActionButton', 'isHandledByOthers', 'severityNeutralBadge', `
                ${optionalFunction(recordDetail, 'function defaultUnhandledBadge(')}
                ${extractFunction(recordDetail, 'function statusControl(')}
                ${extractFunction(recordDetail, 'function defaultUnhandledControl(')}
                return statusControl;`)(document, { canHandle }, text => button(text), () => false,
                new Function('document', `${extractFunction(recordDetail, 'function severityNeutralBadge(')} return severityNeutralBadge;`)(document));
            const node = statusControl({ isDefaultUnhandled: true });
            const badge = all(node).find(n => (n.className || '').includes('lf-badge'));
            assert.equal(badge.textContent, '預設不處理', `canHandle=${canHandle}`);
            assert.equal(badge.title, '依設定，這個嚴重度不列入未處理');
        }
    },
    progressCountsSkipMutedAndOmitResolved() {
        const progress = document.createElement('div');
        const render = issues => new Function('document', 'currentDetail', `
            ${extractFunction(recordDetail, 'function isUnresolvedIssue(')}
            ${extractFunction(recordDetail, 'function isInProgressIssue(')}
            ${extractFunction(recordDetail, 'function renderProgress(')}
            renderProgress();`)({ getElementById: () => progress }, { topIssues: issues });
        render([{ isMuted: true }, { handlingStatus: 'false_positive' }, { handlingStatus: 'in_progress' }, {}]);
        assert.equal(progress.textContent, '處理中 1／未處理 1');
        render([{ handlingStatus: 'resolved' }, { isMuted: true, handlingStatus: 'in_progress' }]);
        assert.equal(progress.textContent, '', '已結案不在這裡數；靜音中的不算');
    },
    handlingHintOnlyWhenCanHandle() {
        const panel = readJs('pages', 'handling-panel.js');
        const summary = new Function('document', 'derivedStatusLabel', 'formatDateTime', `
            ${extractFunction(panel, 'function statusSummary(')}
            return statusSummary;`)(document, () => '未處理', v => v);
        const HINT = '沒有勾選問題時，儲存會改整天的狀態';
        assert(allText(summary({ canHandle: true, openCaseCount: 0 })).includes(HINT));
        const readOnly = allText(summary({ canHandle: false, openCaseCount: 0 }));
        assert(!readOnly.includes(HINT) && !readOnly.includes('勾選'), '唯讀的人不顯示');
    },
    evidencePanelShowsMuteReason() {
        reset();
        const panel = fns.evidencePanel(baseIssue({ isMuted: true, muteTo: '2026-12-31', muteReason: '換硬碟前先觀察', mutedByAccount: 'DOMAIN\\a' }));
        assert.deepEqual(labelsOf(panel), ['靜音'], '不因靜音多出「來源觀測未儲存」');
        assert(allText(panel).includes('原因：換硬碟前先觀察'));
        assert(allText(panel).includes('設定者：DOMAIN\\a'));
    },
    evidencePanelShowsSuppressionNote() {
        reset();
        ctx.currentDetail = { detailPruned: true };
        const panel = fns.evidencePanel(baseIssue({ suppressed: true }));
        assert.deepEqual(labelsOf(panel), ['抑制'], '詳情清除後仍要說明');
        assert(allText(panel).includes('此規則已被本機抑制：只關掉通知與風險升級，事件仍照常紀錄'));
    },
    // ── 先前處理 ──
    // 視窗關閉後焦點要回到這顆按鈕；停用中的按鈕留不住焦點，所以要先還原才開視窗
    async priorHandlingRestoresButtonBeforeOpening() {
        const run = async get => {
            const steps = [];
            const trigger = new Function('button', 'withBusy', 'api', 'showDetailModal', 'issueHistoryBody', 'hostId', 'date',
                `${extractFunction(recordDetail, 'function priorHandlingTrigger(')} return priorHandlingTrigger;`)(
                button, () => () => steps.push('還原按鈕'), { get }, o => steps.push(o.title), h => h, 1, '2026-01-01');
            await trigger(baseIssue({ issueKey: 'k' })).listeners.click[0]({ stopPropagation() { } });
            return steps;
        };
        assert.deepEqual(await run(async () => ({})), ['還原按鈕', '先前處理（Security 4625）']);
        assert.deepEqual(await run(async () => { throw new Error('讀不到'); }), ['還原按鈕'], '讀取失敗不開空視窗，按鈕要能再按');
    }
};

const name = process.argv[2];
if (!name) {
    console.log(Object.keys(cases).join('\n'));
    process.exit(0);
}
assert(cases[name], `未知案例：${name}`);
await cases[name]();
console.log(`PASS ${name}`);
