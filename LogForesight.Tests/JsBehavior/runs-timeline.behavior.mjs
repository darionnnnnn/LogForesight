/**
 * core/run-timeline.js：階段時間軸與總表執行時間的文字與定位。
 */
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { installDom } from './mini-dom.mjs';

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const jsRoot = path.resolve(scriptDir, '..', '..', 'LogForesight.Web', 'wwwroot', 'js');
installDom();
const { renderPhaseTimeline, dayTimingText, renderDayTiming, renderDayTimingCell, catchUpText, phaseSeconds, formatDuration, prtgPauseLabel } =
    await import(pathToFileURL(path.join(jsRoot, 'core', 'run-timeline.js')).href);

const at = (h, m = 0) => `2026-11-02T${String(h).padStart(2, '0')}:${String(m).padStart(2, '0')}:00`;
const barOf = row => row.children[1].children[0];

const cases = {
    barsArePositionedByRunSpan() {
        const timeline = renderPhaseTimeline({
            startedAt: at(1), finishedAt: at(5),
            phases: [
                { key: 'local', startedAt: at(1), finishedAt: at(2), outcome: 'success' },
                { key: 'netiq', startedAt: at(1), finishedAt: at(5), outcome: 'partial', note: '分析 3 主機日' },
                { key: 'prtg-triggered', startedAt: at(3), finishedAt: at(4), outcome: 'failed' }
            ]
        });
        assert.equal(timeline.children.length, 3);
        const [local, netiq, sub] = timeline.children;
        assert.equal(barOf(local).style['--lf-phase-start'], '0.00%');
        assert.equal(barOf(local).style['--lf-phase-width'], '25.00%');
        assert.equal(barOf(netiq).style['--lf-phase-width'], '100.00%');
        assert.equal(barOf(sub).style['--lf-phase-start'], '50.00%');
        assert.ok(barOf(netiq).classList.contains('lf-phase-bar--partial'));
        assert.equal(netiq.children[0].textContent, 'NetIQ 機房分析');
        assert.equal(netiq.children[2].textContent, '01:00:00～05:00:00（4 時 0 分）　部分失敗　分析 3 主機日');
        assert.ok(sub.classList.contains('lf-phase-row--sub'));
    },

    valueFillIsTopLevelNotSubPhase() {
        const timeline = renderPhaseTimeline({
            startedAt: at(1), finishedAt: at(2),
            phases: [
                { key: 'prtg-value-fill', startedAt: at(1), finishedAt: at(2), outcome: 'success' },
                { key: 'prtg-sync', startedAt: at(1), finishedAt: at(1, 30), outcome: 'success' }
            ]
        });
        assert.ok(!timeline.children[0].classList.contains('lf-phase-row--sub'));
        assert.ok(timeline.children[1].classList.contains('lf-phase-row--sub'));
    },

    missingDayTimingFieldsShowDash() {
        assert.equal(dayTimingText({ firstStartedAt: null, totalSeconds: 5, lastFinishedAt: at(1), interruptedCount: 0 }), '—～01:00（5 秒）');
        assert.equal(dayTimingText({ totalSeconds: null, interruptedCount: 1, lastInterruptedActivityAt: null }), '異常中斷 1 趟（最後活動 —）');
    },

    skippedPhaseSaysSo() {
        const timeline = renderPhaseTimeline({
            startedAt: at(1), finishedAt: at(2),
            phases: [{ key: 'prtg', startedAt: at(1), finishedAt: at(1), outcome: 'skipped', note: 'PRTG 未啟用' }]
        });
        const row = timeline.children[0];
        assert.ok(barOf(row).classList.contains('lf-phase-bar--skipped'));
        assert.ok(row.children[2].textContent.includes('跳過'));
    },

    runningPhaseDrawsToNow() {
        const timeline = renderPhaseTimeline({
            startedAt: at(1),
            phases: [{ key: 'local', startedAt: at(1) }]
        }, at(3));
        const row = timeline.children[0];
        assert.ok(barOf(row).classList.contains('lf-phase-bar--running'));
        assert.equal(barOf(row).style['--lf-phase-width'], '100.00%');
        assert.ok(row.children[2].textContent.includes('進行中'));
    },

    interruptedRunStopsAtLastActivity() {
        const timeline = renderPhaseTimeline({
            startedAt: at(1), finishedAt: at(9), interrupted: true,
            phases: [
                { key: 'local', startedAt: at(1), finishedAt: at(2), outcome: 'success' },
                { key: 'netiq', startedAt: at(1) }
            ]
        }, at(23));
        const [local, netiq] = timeline.children;
        // 比例以最後活動 02:00 為終點，不含重啟前的停機時間
        assert.equal(barOf(local).style['--lf-phase-width'], '100.00%');
        assert.ok(barOf(netiq).classList.contains('lf-phase-bar--interrupted'));
        assert.ok(netiq.children[2].textContent.includes('異常中斷'));
    },

    legacyRunHasNoPhases() {
        const timeline = renderPhaseTimeline({ startedAt: at(1), finishedAt: at(2), phases: null });
        assert.equal(timeline.textContent, '這筆紀錄沒有階段資料。');
    },

    phaseSecondsIgnoresSkippedAndOpen() {
        const phases = [
            { key: 'local', startedAt: at(1), finishedAt: at(2), outcome: 'success' },
            { key: 'netiq', startedAt: at(1), finishedAt: at(1), outcome: 'skipped' },
            { key: 'prtg', startedAt: at(1) }
        ];
        assert.equal(phaseSeconds(phases, 'local'), 3600);
        assert.equal(phaseSeconds(phases, 'netiq'), null);
        assert.equal(phaseSeconds(phases, 'prtg'), null);
        assert.equal(phaseSeconds(null, 'local'), null);
        assert.equal(formatDuration(3660), '1 時 1 分');
    },

    dayTimingCellTexts() {
        assert.equal(dayTimingText(null), '—');
        assert.equal(dayTimingText({ firstStartedAt: at(1), lastFinishedAt: at(5, 47), totalSeconds: 7200, interruptedCount: 0 }),
            '01:00～05:47（2 時 0 分）');
        assert.equal(dayTimingText({ firstStartedAt: at(1), totalSeconds: null, interruptedCount: 1, lastInterruptedActivityAt: at(3, 10) }),
            '異常中斷 1 趟（最後活動 03:10）');
        assert.equal(dayTimingText({ firstStartedAt: null, totalSeconds: null, interruptedCount: 0 }), '—');
    },

    dayTimingBranchesShowEveryPath() {
        const wrap = renderDayTiming({ branches: [{ key: 'netiq', from: at(1), to: at(3), seconds: 7200 }] });
        assert.equal(wrap.children.length, 4);
        assert.equal(wrap.children[0].textContent, '本機分析　—');
        assert.equal(wrap.children[1].textContent, 'NetIQ 機房分析　01:00～03:00（2 時 0 分）');
    },

    dayTimingTwoLines() {
        const timing = { firstStartedAt: at(1), lastFinishedAt: at(1, 3), totalSeconds: 131, otherAiRuns: 0, interruptedCount: 0, branches: [{ key: 'netiq', seconds: 44 }, { key: 'ai', seconds: 87 }] };
        const cell = renderDayTimingCell(timing);
        assert.equal(cell.children.length, 2);
        assert.equal(cell.children[0].textContent, '01:00～01:03（2 分 11 秒）');
        assert.equal(cell.children[1].textContent, 'NetIQ 44 秒 · AI 1 分 27 秒');
        assert.ok(cell.children[1].classList.contains('lf-text-meta'), '第二行是次要資訊角色');
        const withOther = renderDayTimingCell({ ...timing, otherAiRuns: 2, otherAiSeconds: 2400 });
        assert.ok(withOther.children[1].textContent.includes('另有 AI 補跑 2 趟（'));
        // 沒有第二行內容時維持純文字
        assert.equal(renderDayTimingCell({ firstStartedAt: at(1), lastFinishedAt: at(2), totalSeconds: 3600, interruptedCount: 0 }), '01:00～02:00（1 時 0 分）');
    },

    // ── 第 73 輪 F：總表的列是資料日，這一格以處理日開頭，補跑另起一行 ──
    dayTimingCellStartsWithRunDate() {
        const timing = { firstStartedAt: at(1), lastFinishedAt: at(2), totalSeconds: 3600, interruptedCount: 0 };
        assert.equal(renderDayTimingCell(timing, { runDate: '2026-11-13' }), '11-13　01:00～02:00（1 時 0 分）');
        assert.equal(renderDayTimingCell(null, { runDate: '2026-11-13' }), '11-13　—', '處理日沒有任何趟仍寫出處理日');
        assert.equal(renderDayTimingCell(timing), '01:00～02:00（1 時 0 分）', '沒傳處理日時維持原樣');
    },
    dayTimingCellCatchUpLine() {
        const timing = { firstStartedAt: at(1), lastFinishedAt: at(2), totalSeconds: 3600, interruptedCount: 0 };
        const cell = renderDayTimingCell(timing, { runDate: '2026-11-03', catchUp: ['2026-11-05T08:00:00'], catchUpMore: 0 });
        assert.equal(cell.children.length, 2);
        assert.equal(cell.children[1].textContent, '另於 11-05 08:00 補跑');
        assert.ok(cell.children[1].classList.contains('lf-text-meta'));
        // 只有補跑、處理日沒有趟：第一行「—」，補跑照常
        const onlyCatchUp = renderDayTimingCell(null, { runDate: '2026-11-03', catchUp: ['2026-11-05T08:00:00'] });
        assert.equal(onlyCatchUp.children[0].textContent, '11-03　—');
        assert.equal(onlyCatchUp.children[1].textContent, '另於 11-05 08:00 補跑');
        // 沒有補跑：不出現這一行（邊界另一側）
        assert.equal(renderDayTimingCell(timing, { runDate: '2026-11-03', catchUp: [], catchUpMore: 0 }), '11-03　01:00～02:00（1 時 0 分）');
    },
    catchUpTextListsTwoAndCountsRest() {
        assert.equal(catchUpText([]), '');
        assert.equal(catchUpText(null), '');
        assert.equal(catchUpText(['2026-11-06T09:12:00', '2026-11-05T08:00:00']), '另於 11-06 09:12、11-05 08:00 補跑');
        assert.equal(catchUpText(['2026-11-06T09:12:00', '2026-11-05T08:00:00'], 3), '另於 11-06 09:12、11-05 08:00 等 5 趟補跑');
    },

    dayTimingFourPathsAndSubPhases() {
        const timing = {
            firstStartedAt: at(1), lastFinishedAt: at(2), totalSeconds: 3600, fetchRuns: 3, fetchRunsWithoutPhases: 0, otherAiRuns: 0, interruptedCount: 0,
            branches: [
                { key: 'local', from: at(1), to: at(1), seconds: 2 },
                { key: 'netiq', from: at(1), to: at(1), seconds: 44 },
                { key: 'prtg', from: at(1), to: at(2), seconds: 1808, subPhases: [{ key: 'prtg-value-fill', from: at(1), to: at(2), seconds: 1748 }] },
                { key: 'ai', from: at(1), to: at(1), seconds: 87 }
            ]
        };
        const cell = renderDayTimingCell(timing);
        assert.ok(cell.children[0].textContent.includes('共 3 趟'));
        assert.equal(cell.children[1].textContent, '本機 2 秒 · NetIQ 44 秒 · PRTG 30 分 8 秒 · AI 1 分 27 秒');
        const wrap = renderDayTiming(timing);
        assert.ok(wrap.textContent.includes('補 PRTG 數值'));
        // 舊趟沒有階段資料：講清楚不是沒跑
        const legacy = renderDayTimingCell({ firstStartedAt: at(1), lastFinishedAt: at(2), totalSeconds: 3600, fetchRuns: 1, fetchRunsWithoutPhases: 1, otherAiRuns: 0, interruptedCount: 0, branches: [] });
        assert.equal(legacy.children[1].textContent, '無階段資料（升級前紀錄）');
    },

    prtgPauseLabelText() {
        const now = new Date('2026-11-05T01:00:00');
        assert.equal(prtgPauseLabel({}, now), null);
        assert.equal(prtgPauseLabel({ prtgResumeAt: '2026-11-05T01:00:15', prtgPausedCount: 2 }, now), 'PRTG 回應異常，暫停中（第 2 次，約 15 秒後重試）');
        assert.equal(prtgPauseLabel({ prtgResumeAt: '2026-11-05T00:59:00', prtgPausedCount: 2 }, now), null);
        assert.equal(prtgPauseLabel({ prtgHaltedPending: 30, prtgResumeAt: '2026-11-05T01:00:15' }, now), 'PRTG 已停止本趟取數，30 台待補');
    },

    dayTimingOtherAiOnlyDay() {
        const timing = { totalSeconds: null, otherAiRuns: 1, otherAiSeconds: 1800, interruptedCount: 0 };
        assert.ok(dayTimingText(timing).startsWith('AI 補跑 1 趟（'));
        assert.equal(renderDayTimingCell(timing), dayTimingText(timing));
        assert.equal(renderDayTimingCell(null), '—');
        assert.equal(dayTimingText({ totalSeconds: null, otherAiRuns: 0, interruptedCount: 0 }), '—');
    },

    dayTimingLegacyNoPhases() {
        const wrap = renderDayTiming({ fetchRuns: 2, fetchRunsWithoutPhases: 2, totalSeconds: 7200, firstStartedAt: at(1), lastFinishedAt: at(6), branches: [] });
        assert.equal(wrap.children[0].textContent, '本機分析　無階段資料（升級前紀錄）');
        assert.equal(wrap.children[1].textContent, 'NetIQ 機房分析　無階段資料（升級前紀錄）');
        assert.ok(wrap.children[2].textContent.includes('無階段資料（升級前紀錄）'));
        assert.equal(wrap.children[3].textContent, 'AI 分析　—');
        // 新舊混合不標示；當天完全沒有趟次是「—」
        const mixed = renderDayTiming({ fetchRuns: 2, fetchRunsWithoutPhases: 1, branches: [] });
        assert.equal(mixed.children[0].textContent, '本機分析　—');
        assert.equal(renderDayTiming(null).children[0].textContent, '本機分析　—');
    },

    dayTimingTotalRow() {
        const wrap = renderDayTiming({ firstStartedAt: at(1), lastFinishedAt: at(1, 3), totalSeconds: 131, branches: [] });
        assert.equal(wrap.children.length, 5);
        assert.equal(wrap.children[4].textContent, '總計　01:00～01:03（2 分 11 秒）');
        assert.equal(renderDayTiming({ branches: [] }).children.length, 4);
    },

    dayTimingCellPendingText() {
        const timing = { firstStartedAt: at(1), lastFinishedAt: at(2), totalSeconds: 3600, interruptedCount: 0 };
        // 沒有第二行也要加一行待補小字
        const cell = renderDayTimingCell(timing, { pendingText: 'X' });
        assert.ok(cell.textContent.includes('X'));
        assert.equal(cell.children[cell.children.length - 1].textContent, 'X');
        assert.ok(cell.children[cell.children.length - 1].classList.contains('lf-text-meta'), '待補說明是次要資訊角色');
        // 有第二行時待補排在它之後
        const two = renderDayTimingCell({ ...timing, branches: [{ key: 'netiq', seconds: 44 }] }, { pendingText: 'X' });
        assert.equal(two.children.length, 3);
        assert.equal(two.children[1].textContent, 'NetIQ 44 秒');
        assert.equal(two.children[2].textContent, 'X');
        // 不帶第二參數或空字串：與原本相同
        assert.equal(renderDayTimingCell(timing), '01:00～02:00（1 時 0 分）');
        assert.equal(renderDayTimingCell(timing, { pendingText: '' }), '01:00～02:00（1 時 0 分）');
    },

    dayTimingCellInProgress() {
        assert.equal(renderDayTimingCell(null, { inProgress: true }), '進行中');
        assert.equal(renderDayTimingCell({ firstStartedAt: at(1), totalSeconds: null, interruptedCount: 0 }, { inProgress: true }), '進行中');
        // 已有總耗時就不取代；沒進行中時維持原樣
        assert.equal(renderDayTimingCell({ firstStartedAt: at(1), lastFinishedAt: at(2), totalSeconds: 3600, interruptedCount: 0 }, { inProgress: true }), '01:00～02:00（1 時 0 分）');
        assert.equal(renderDayTimingCell(null), dayTimingText(null));
    },

    // 今天有新一趟在跑、但前面有異常中斷：第一行不可被「進行中」蓋掉
    dayTimingCellInProgressKeepsInterrupted() {
        const timing = { firstStartedAt: at(1), lastFinishedAt: null, totalSeconds: null, interruptedCount: 1, lastInterruptedActivityAt: at(2) };
        const cell = renderDayTimingCell(timing, { inProgress: true });
        const first = typeof cell === 'string' ? cell : cell.children[0].textContent;
        assert.ok(first.includes('異常中斷'), first);
        assert.ok(!first.includes('進行中'), first);
        // AI 補跑文字同理
        const ai = { firstStartedAt: at(1), totalSeconds: null, interruptedCount: 0, otherAiRuns: 1, otherAiSeconds: 60 };
        assert.equal(renderDayTimingCell(ai, { inProgress: true }), dayTimingText(ai));
    },

    // 總表「未執行」與「空資料待複查」兩欄各自獨立（切出 runs.js 的 notRunCell／recheckCell／countCell 本體執行）
    notRunCellCombos() {
        const src = fs.readFileSync(path.join(jsRoot, 'pages', 'runs.js'), 'utf8');
        const extract = decl => {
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
        const STATUS_META = { none: { color: '--lf-gray-200' }, recheck: { color: '--lf-info' } };
        const [notRunCell, recheckCell] = new Function('document', 'STATUS_META',
            `${extract('function notRunCell')}
${extract('function recheckCell')}
${extract('function countCell')}
return [notRunCell, recheckCell];`)(document, STATUS_META);
        const text = cell => typeof cell === 'string' ? cell : cell.textContent;
        // 「未執行」只算未執行：空資料待複查在自己的欄，不再接在這一格
        assert.equal(text(notRunCell({ isToday: true, notRunCount: 3, recheckCount: 2 })), '3（尚未處理）');
        assert.equal(text(notRunCell({ isToday: false, notRunCount: 1, recheckCount: 2 })), '1');
        assert.equal(text(notRunCell({ isToday: false, notRunCount: 0, recheckCount: 2 })), '');
        // 「空資料待複查」：0 為空；有說明（還在進行的那一天）時數字下方接說明
        assert.equal(text(recheckCell({ recheckCount: 0, recheckNote: null })), '');
        assert.equal(text(recheckCell({ recheckCount: 2, recheckNote: null })), '2');
        assert.equal(text(recheckCell({ recheckCount: 2, recheckNote: '下一窗口複查' })), '2下一窗口複查');
        assert.equal(text(recheckCell({ recheckCount: 2, recheckNote: '約 02:00 複查' })), '2約 02:00 複查');
    },

    // 「未執行」的數字用次要文字色：圖例色塊的淺灰（gray-200）在白底上看不見；色塊顏色不變
    notRunCountUsesTextColor() {
        const src = fs.readFileSync(path.join(jsRoot, 'pages', 'runs.js'), 'utf8');
        const start = src.indexOf('function countCell');
        const open = src.indexOf('{', src.indexOf(')', start));
        let depth = 0, end = open;
        for (; end < src.length; end++) { if (src[end] === '{') depth++; else if (src[end] === '}' && --depth === 0) break; }
        const STATUS_META = {
            none: { color: 'GRAY200', textColor: 'MUTED' },
            success: { color: 'GREEN' }
        };
        const countCell = new Function('document', 'STATUS_META', `${src.slice(start, end + 1)}\nreturn countCell;`)(document, STATUS_META);
        assert.equal(countCell(3, 'none').style['--lf-status-color'], 'MUTED');
        // 沒有另定文字色的狀態沿用色塊色
        assert.equal(countCell(3, 'success').style['--lf-status-color'], 'GREEN');
        const runs = src.replaceAll('\r\n', '\n');
        assert.match(runs, /none: statusMeta\('未執行', '--lf-gray-200', '--lf-text-muted'\)/);
        assert.match(runs, /local_disabled: statusMeta\('本機分析已停用', '--lf-gray-400', '--lf-text-muted'\)/);
        // statusMeta 本身：有另定文字色就回文字色，沒有就回色塊色
        const ms = runs.indexOf('function statusMeta');
        const mo = runs.indexOf('{', runs.indexOf(')', ms));
        let d = 0, me = mo;
        for (; me < runs.length; me++) { if (runs[me] === '{') d++; else if (runs[me] === '}' && --d === 0) break; }
        const statusMeta = new Function('cssVar', `${runs.slice(ms, me + 1)}\nreturn statusMeta;`)(name => `VAR(${name})`);
        assert.equal(statusMeta('未執行', '--lf-gray-200', '--lf-text-muted').textColor, 'VAR(--lf-text-muted)');
        assert.equal(statusMeta('未執行', '--lf-gray-200', '--lf-text-muted').color, 'VAR(--lf-gray-200)');
        assert.equal(statusMeta('成功', '--lf-success').textColor, 'VAR(--lf-success)');
    },

    // 保守策略的說明：清單只留 PRTG 狀態，詳情收在「PRTG 逐日」旁的 ?
    async conservativeExplanationOnlyInDetailHelp() {
        const src = fs.readFileSync(path.join(jsRoot, 'pages', 'runs.js'), 'utf8').replaceAll('\r\n', '\n');
        const extract = decl => {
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
        const badge = text => Object.assign(document.createElement('span'), { textContent: text });
        const cell = new Function('document', 'renderPrtgBadge', `${extract('function renderPrtgCell')}\nreturn renderPrtgCell;`)(document, () => badge('成功'));
        assert.equal(cell('success', 0, 0, 0, 'conservative').textContent, '成功');

        const body = document.createElement('div');
        const stubs = {
            document, api: { get: async () => ({ prtgStrategy: 'conservative', logs: [], prtgDays: [{ date: '2026-11-12' }] }) },
            renderLoading: () => { }, renderError: () => { }, showDetailModal: () => { }, renderStats: () => { },
            renderPhaseTimeline: () => null, runMemoryText: () => '', renderTable: () => { }, renderPrtgBadge: () => null,
            formatNumber: String, formatDateTime: String,
            helpIcon: content => Object.assign(document.createElement('button'), { className: 'lf-help', help: content })
        };
        const names = Object.keys(stubs);
        const showDetail = new Function(...names, `${extract('async function showDetail')}\nreturn showDetail;`)(...names.map(n => stubs[n]));
        await showDetail(1, body);
        assert.ok(body.querySelector('.lf-help').help.includes('由快照供應'));
        assert.ok(!body.textContent.includes('由快照供應'), body.textContent);
    },

    // PRTG 欄：備註與徽章說的是同一件事（PRTG 未啟用）時不重印；其他原因照印
    prtgNoteNotRepeatedWhenSameAsBadge() {
        const src = fs.readFileSync(path.join(jsRoot, 'pages', 'runs.js'), 'utf8').replaceAll('\r\n', '\n');
        const block = (decl, opener) => {
            const start = src.indexOf(decl);
            assert(start >= 0, `找不到 ${decl}`);
            const open = src.indexOf(opener, start);
            let depth = 0;
            for (let i = open; i < src.length; i++) {
                if (src[i] === '{') depth++;
                else if (src[i] === '}' && --depth === 0) return src.slice(start, i + 1);
            }
            throw new Error(`未閉合 ${decl}`);
        };
        const meta = block('const PRTG_OUTCOME_META', '{');
        const badge = block('function renderPrtgBadge', '{');
        const cell = block('function renderPrtgDaySummaryCell', '{');
        const statusBadge = (text, variant) => {
            const el = document.createElement('span');
            el.className = `lf-badge lf-badge--${variant}`;
            el.textContent = text;
            return el;
        };
        const render = new Function('document', 'statusBadge', `${meta};\n${badge}\n${cell}\nreturn renderPrtgDaySummaryCell;`)(document, statusBadge);
        const notes = el => (el.children || []).filter(c => c.className === 'lf-text-meta').map(c => c.textContent);
        const same = render({ date: '2026-11-12', prtgOutcome: 'disabled', prtgNote: 'PRTG 未啟用' });
        assert.deepEqual(notes(same), [], '同義的備註不重印');
        assert(same.textContent.includes('未啟用'));
        const other = render({ date: '2026-11-12', prtgOutcome: 'disabled', prtgNote: '憑證無法解密，請重新輸入' });
        assert.deepEqual(notes(other), ['憑證無法解密，請重新輸入']);
        const none = render({ date: '2026-11-12', prtgOutcome: 'success', prtgNote: null });
        assert.deepEqual(notes(none), []);

        // D-2：五種結局各對到設計系統標記的變體（只有失敗是 danger，部分失敗與無產出是 warning）
        const expected = { disabled: ['未啟用', 'neutral'], success: ['成功', 'success'], partial: ['部分失敗', 'warning'],
            failed: ['失敗', 'danger'], no_output: ['無產出', 'warning'] };
        for (const [outcome, [text, variant]] of Object.entries(expected)) {
            const badge = render({ date: '2026-11-12', prtgOutcome: outcome, prtgNote: null }).children[0].children[0];
            assert.equal(badge.className, `lf-badge lf-badge--${variant}`, outcome);
            assert.equal(badge.textContent, text, outcome);
        }
    }
};

const name = process.argv[2];
if (!name) {
    Object.keys(cases).forEach(key => console.log(key));
    process.exit(0);
}
if (!cases[name]) {
    console.error(`未知案例：${name}`);
    process.exit(2);
}
await cases[name]();
console.log(`PASS ${name}`);
