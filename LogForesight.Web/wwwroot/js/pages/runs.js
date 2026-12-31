/**
 * 執行監控（docs/WEB-SPEC.md §9.10）——dev 每天早上的第一個畫面。
 *
 * 「昨晚哪幾台沒跑」是這頁存在的理由：批次沒跑就不會有任何風險紀錄，
 * 而「沒有紀錄」看起來跟「一切正常」一模一樣。
 */

import { holdOpening, reportSaveFailure } from '../core/modal-guard.js';
import { api, getAiAvailable, getCurrentUser, hasCapability, saveBlobAsFile } from '../core/api.js';
import { PROGRESS_PHASE_LABEL, PROGRESS_PHASE_UNIT } from '../core/run-phases.js';
import {
    renderTable, renderLoading, renderEmpty, renderError, labelValue, renderPagination, sortRows, loadPageSize, savePageSize,
    toast, withBusy, confirmAction, showDetailModal, guardLoad, bindTabs, showTab, applyBackfillDaysLimit, setSpinnerText, cssVar, button, setProgress,
    headerWithHelp, helpIcon
} from '../core/ui.js';
import { aiStateText, elapsedSinceText, formatDateTime, formatNumber, formatUserName, recoveryReasonText, statusBadge } from '../core/format.js';
import { formatDuration, phaseSeconds, prtgPauseLabel, renderDayTiming, renderDayTimingCell, renderPhaseTimeline } from '../core/run-timeline.js';
import { prtgHostMapSummary, prtgModuleStateText } from '../core/prtg-scope-labels.js';
import { appUrl } from '../core/paths.js';
import { createSeqGuard, pollWhile } from '../core/async-guards.js';
import { disclosure, fact, metaLine, statusNote } from '../core/elements.js';
import { reveal } from '../core/motion.js';

/* 色值於執行期讀樣式表語意 token（§8.2 原則 3：同一語意全站同色）——狀態色塊/狀態字
   是 style 直塗、吃不到 CSS class，故以 cssVar 取值：success=--lf-success、
   backfilled=--lf-success-muted、warning=--lf-warning、failed=--lf-danger、
   stopped=--lf-severity-high、running=--lf-primary、stuck=--lf-cat-hardware、
   none=--lf-gray-200、local_disabled=--lf-gray-400。color 用 getter，每次取用才讀 token。
   textToken（選填）：數字的文字色另取——淺灰當色塊分得出，當成白底上的文字卻看不見 */
function statusMeta(label, tokenName, textToken = null) {
    return {
        label,
        get color() { return cssVar(tokenName); },
        get textColor() { return textToken ? cssVar(textToken) : cssVar(tokenName); }
    };
}

const STATUS_META = {
    success: statusMeta('成功', '--lf-success'),
    // 已回補（§3）：當天沒有 BatchRun，但事後回補的分析紀錄補上了這天——與「當天真的有跑」
    // 分色（淺綠），符合本頁「沒跑不能冒充有跑」的誠實原則
    backfilled: statusMeta('已回補', '--lf-success-muted'),
    warning: statusMeta('有警告', '--lf-warning'),
    failed: statusMeta('失敗', '--lf-danger'),
    stopped: statusMeta('已停止', '--lf-severity-high'),   // 優雅停止（手動或窗口結束）——不是失敗
    running: statusMeta('執行中', '--lf-primary'),
    stuck: statusMeta('異常中斷', '--lf-cat-hardware'),
    none: statusMeta('未執行', '--lf-gray-200', '--lf-text-muted'),
    // NetIQ 回空資料、等複查（同窗口約 60 分後或下一窗口）：不是漏跑，所以不併進「未執行」
    recheck: statusMeta('空資料待複查', '--lf-info'),
    // 本機分析已停用（批次D）：設定行為不是漏跑，與「未執行」分開顯示（--lf-gray-400）
    local_disabled: statusMeta('本機分析已停用', '--lf-gray-400', '--lf-text-muted')
};

const PRTG_OUTCOME_META = {
    // note：後端寫入的備註若與徽章說的是同一件事，總表不重印（後端文字給匯出與其他畫面用，不改）
    disabled: { text: '未啟用', variant: 'neutral', note: 'PRTG 未啟用' },
    success: { text: '成功', variant: 'success' },
    partial: { text: '部分失敗', variant: 'warning' },
    failed: { text: '失敗', variant: 'danger' },
    // 階段全部成功但沒有可評估的對象（無規則／鏡像空／無主機對應），原因在 prtgNote
    no_output: { text: '無產出', variant: 'warning' }
};

function renderPrtgBadge(outcome) {
    const meta = PRTG_OUTCOME_META[outcome];
    if (!meta) return null;
    return statusBadge(meta.text, meta.variant);
}

// 執行總表 PRTG 欄：該列資料日的徽章＋finding／sensor 數字；原因放徽章滑鼠提示並在下方小字顯示。
// 沒有任何趟處理過這個資料日時「—」帶提示，分得出「沒跑」與「漏顯示」（第 73 輪 F）
function renderPrtgDaySummaryCell(s) {
    const badge = s.prtgOutcome == null ? null : renderPrtgBadge(s.prtgOutcome);
    if (!badge) {
        const none = document.createElement('span');
        none.textContent = '—';
        none.title = '這個資料日沒有 PRTG 處理紀錄';
        return none;
    }
    badge.title = `資料日 ${s.date}`;
    const wrap = document.createElement('div');
    const line = document.createElement('span');
    line.className = 'd-inline-flex align-items-center gap-1';
    line.appendChild(badge);
    if (s.prtgFindings != null) {
        const findings = document.createElement('small');
        findings.textContent = `問題 ${s.prtgFindings}`;
        line.appendChild(findings);
    }
    if (s.prtgTargetSensors != null && s.prtgTargetSensors > 0) {
        const sensors = document.createElement('small');
        sensors.textContent = `sensor ${s.prtgTargetSensors}`;
        line.appendChild(sensors);
    }
    wrap.appendChild(line);
    if (s.prtgNote != null) {
        badge.title = `資料日 ${s.date}：${s.prtgNote}`;
        if (PRTG_OUTCOME_META[s.prtgOutcome]?.note === s.prtgNote) return wrap;
        const note = document.createElement('div');
        note.className = 'lf-text-meta';
        note.textContent = s.prtgNote;
        wrap.appendChild(note);
    }
    return wrap;
}

function formatLocalBranch(analyzed, failed) {
    if (analyzed == null) return '—';
    return `${analyzed}${failed > 0 ? `（失敗 ${failed}）` : ''}`;
}

function formatNetiqBranch(analyzed, failed, skipped) {
    if (analyzed == null) return '—';
    let text = `${analyzed}`;
    if (failed > 0) text += `（失敗 ${failed}）`;
    if (skipped > 0) text += `（跳過 ${skipped}）`;
    return text;
}

// 清單與詳情的 PRTG 欄：note 是趟次層原因（disabled 早退：未啟用／尚未設定認證資訊／憑證無法解密），
// 徽章旁直接顯示文字，不只放在滑鼠提示；文字一律走 textContent
function renderPrtgCell(outcome, fetched, failed, triggeredHosts, strategy, note = null) {
    if (outcome == null) return document.createTextNode('—');
    const badge = renderPrtgBadge(outcome);
    if (!badge) return document.createTextNode('—');
    if (outcome === 'disabled') {
        if (!note) return badge;
        badge.title = note;
        const disabledWrap = document.createElement('span');
        disabledWrap.className = 'd-inline-flex align-items-center gap-1';
        disabledWrap.appendChild(badge);
        const reason = document.createElement('span');
        reason.className = 'lf-text-meta';
        reason.textContent = note;
        disabledWrap.appendChild(reason);
        return disabledWrap;
    }
    const wrap = document.createElement('span');
    wrap.className = 'd-inline-flex align-items-center gap-1';
    wrap.appendChild(badge);
    // 保守策略夜間不逐顆取數，sensor 數恆為 0——顯示「sensor 0」會被讀成「什麼都沒抓到」；
    // 清單只留狀態，原因在執行詳情「PRTG 逐日」旁的 ?
    if (strategy === 'conservative') return wrap;
    let text = `sensor ${fetched ?? 0}`;
    if ((failed ?? 0) > 0) {
        text += `／失敗 ${failed}`;
    }
    // 觸發主機數：sensor 數是「抓了多少」，觸發主機數才答得出「為誰抓的」，
    // 兩者一起看才知道當晚的觸發式取數規模是否合理。
    if ((triggeredHosts ?? 0) > 0) {
        text += `（觸發主機 ${triggeredHosts} 台）`;
    }
    const sensorSpan = document.createElement('span');
    sensorSpan.textContent = text;
    wrap.appendChild(sensorSpan);
    return wrap;
}

let currentDays = 14;
// 「全部」按鈕的天數由後端 MaxDays（RunLogRetentionDays）決定，不寫死
let summaryMaxDays = null;
// 執行總表分頁狀態（批次G）：切換天數時重設為第 1 頁
let currentSummaryPage = 1;

// 異常彙總（本地排序，筆數通常不多，不加分頁）
let currentErrors = [];
let errorsSort = { key: 'count', dir: 'desc' };
// 異常彙總的等級門檻（error＝Error 以上、warn＝Warn 以上）：整頁 load() 與單獨換等級共用同一份
/** 等級下拉的值只認 warn，其餘一律 error（送後端的值也只有這兩種） */
function normalizeMinLevel(value) {
    return value === 'warn' ? 'warn' : 'error';
}

// 初值讀下拉目前的值：瀏覽器重新整理時可能還原表單狀態，寫死 'error' 會讓畫面與選單不一致
let errorsMinLevel = normalizeMinLevel(document.getElementById('run-errors-level')?.value);

// load（整頁三塊）與 loadSummary（只換總表）共用同一個序號守門：任一方開始就讓更早的總表回應過期，
// 慢的舊 loadSummary 不得覆寫剛換天數的總表。load 自己另有一個序號，連點天數時舊的整批回應整份丟掉。
const summaryGuard = createSeqGuard();
const loadGuard = createSeqGuard();
// 異常彙總另有序號：換等級只重取這一塊，慢的舊回應不得覆寫較新的結果（整頁 load 也會推進它）
const errorsGuard = createSeqGuard();

async function load() {
    const seq = loadGuard.next();
    const summarySeq = summaryGuard.next();
    const errorsSeq = errorsGuard.next();
    hideErrorsNotice();
    renderLoading(document.getElementById('run-summary'), 4, { refresh: true });
    renderLoading(document.getElementById('run-errors'), 3, { refresh: true });
    renderLoading(document.getElementById('run-list'), 4, { refresh: true });

    let summaryPage, errors, runList;
    try {
        [summaryPage, errors, runList] = await Promise.all([
            api.get(`/api/runs/summary?days=${currentDays}&page=${currentSummaryPage}`),
            api.get(`/api/runs/errors?days=${currentDays}&minLevel=${errorsMinLevel}`),
            api.get(`/api/runs/list?days=${currentDays}`)
        ]);
    } catch (err) {
        // 過期請求的失敗不處理：失敗態只該屬於最新一次載入（交給 guardLoad 呈現）
        if (!loadGuard.isCurrent(seq)) return;
        throw err;
    }
    if (!loadGuard.isCurrent(seq)) return;

    // 記住後端告知的最大天數供「全部」按鈕使用（不寫死）
    if (summaryPage.maxDays != null) summaryMaxDays = summaryPage.maxDays;

    // 載入期間若使用者又換了總表頁（loadSummary 推進了序號），總表交給較新的那次，errors／list 照常渲染
    if (summaryGuard.isCurrent(summarySeq)) renderSummary(summaryPage);
    // 載入期間若使用者換了等級（loadErrors 推進了序號），異常彙總交給較新的那次
    if (errorsGuard.isCurrent(errorsSeq)) renderErrors(errors);
    renderRunList(runList);
}

/** 只重新取異常彙總（換等級時用）；失敗走 guardLoad 的失敗態，不影響總表與執行紀錄 */
function reloadErrors() {
    return guardLoad([document.getElementById('run-errors')], loadErrors);
}

async function loadErrors() {
    const seq = errorsGuard.next();
    hideErrorsNotice();
    renderLoading(document.getElementById('run-errors'), 3, { refresh: true });
    let errors;
    try {
        errors = await api.get(`/api/runs/errors?days=${currentDays}&minLevel=${errorsMinLevel}`);
    } catch (err) {
        // 過期請求的失敗不處理：失敗態只該屬於最新一次
        if (!errorsGuard.isCurrent(seq)) return;
        throw err;
    }
    if (!errorsGuard.isCurrent(seq)) return;
    renderErrors(errors);
}

function runLoadContainers() {
    return [
        document.getElementById('run-summary'),
        document.getElementById('run-errors'),
        document.getElementById('run-list'),
        document.getElementById('run-summary-pager')
    ];
}

/** 重新載入整頁三塊；失敗走 guardLoad 的失敗態，不留未處理的 rejection */
function reloadRuns() {
    return guardLoad(runLoadContainers(), load);
}

/** 只重新取執行總表（換頁時用，errors/list 不必重取） */
async function loadSummary() {
    const seq = summaryGuard.next();
    const summaryEl = document.getElementById('run-summary');
    renderLoading(summaryEl, 4, { refresh: true });
    let summaryPage;
    try {
        summaryPage = await api.get(`/api/runs/summary?days=${currentDays}&page=${currentSummaryPage}`);
    } catch {
        if (summaryGuard.isCurrent(seq)) {
            document.getElementById('run-summary-pager').replaceChildren();
            renderError(summaryEl, { onRetry: loadSummary });
        }
        return;
    }
    // 連續換頁時舊回應晚到不得蓋掉新頁
    if (!summaryGuard.isCurrent(seq)) return;
    if (summaryPage.maxDays != null) summaryMaxDays = summaryPage.maxDays;
    renderSummary(summaryPage);
}

/**
 * 執行總表改每日一列（§5.4 D-4）：取代舊版「主機×日期」矩陣——
 * 兩千台規模下矩陣會炸出過大的 DOM（2000×90 格），彙總後點日期才下鑽看逐主機明細。
 * 批次G：改接收 summaryPage 物件（含 items 清單與分頁資訊）。
 */
function renderSummary(summaryPage) {
    const container = document.getElementById('run-summary');
    const pagerEl = document.getElementById('run-summary-pager');
    const summaries = summaryPage.items;

    if (summaries.every(s => s.totalHosts === 0)) {
        renderEmpty(container, {
            title: '尚無執行紀錄',
            hint: '分析執行後會自動登記；請至上方「排程設定」啟用排程，或按「立即執行」手動觸發。'
        });
        if (pagerEl) pagerEl.replaceChildren();
        return;
    }

    renderTable(container, {
        columns: [
            // 每列是資料日（事件發生的那一天）；執行日只出現在「執行日與時間」欄（第 73 輪 F）
            { title: '資料日', className: 'text-nowrap', render: dataDateCell },
            { title: '執行日與時間', className: 'lf-minw-sm', render: s => renderDayTimingCell(s.timing, { runDate: s.runDate, pendingText: s.pendingSummary, inProgress: s.inProgress, catchUp: s.catchUpStartedAt, catchUpMore: s.catchUpMore }) },
            // 一句結論由後端產生（RunDayConclusion）；十多欄計數收進展開（renderDayCounts）
            { title: '結論', className: 'lf-minw-sm', render: s => conclusionCell(s) },
            { title: 'PRTG', render: s => renderPrtgDaySummaryCell(s) },
            { title: '', className: 'text-end', render: s => rerunCell(s) }
        ],
        rows: [...summaries].reverse(),   // 最新日期在最上面，跟其他頁的時間排序習慣一致
        // 點日期就地展開該天每台主機的狀態（§2）：懶載入，展開才 fetch，各列狀態獨立
        onRowExpand: (summary, cell) => {
            const hosts = document.createElement('div');
            cell.replaceChildren(renderDayCounts(summary), renderDayTiming(summary.timing), hosts);
            return renderDayDetailInto(hosts, summary.date);
        },
        empty: { title: '尚無執行紀錄', hint: '分析執行後會自動登記；請至上方「排程設定」啟用排程，或按「立即執行」手動觸發。' }
    });

    // 分頁控制（批次G）：總頁數由後端回傳，只有多頁時才顯示（renderPagination 自動判定）
    if (pagerEl && summaryPage.totalPages != null) {
        renderPagination(pagerEl, {
            page: summaryPage.page,
            totalPages: summaryPage.totalPages,
            onPage: p => { currentSummaryPage = p; loadSummary(); }
        });
    }
}

/** 「資料日」格：日期；今天處理的那一列下方標「今日處理」（執行中再加「・執行中」） */
function dataDateCell(s) {
    if (!s.isToday) return s.date;
    const wrap = document.createElement('div');
    const day = document.createElement('div');
    day.textContent = s.date;
    const tag = document.createElement('div');
    tag.className = 'lf-text-meta';
    tag.textContent = s.inProgress ? '今日處理・執行中' : '今日處理';
    wrap.append(day, tag);
    return wrap;
}

function notRunCell(s) {
    return s.isToday && s.notRunCount > 0 ? `${s.notRunCount}（尚未處理）` : countCell(s.notRunCount, 'none');
}

/** 「空資料待複查」格：台數；還在進行的那一天下方寫何時再查（後端 RecheckTiming 產生，不在這裡組字） */
function recheckCell(s) {
    const count = countCell(s.recheckCount, 'recheck');
    if (!(s.recheckCount > 0) || !s.recheckNote) return count;
    const wrap = document.createElement('div');
    const note = document.createElement('div');
    note.className = 'lf-text-meta text-nowrap';
    note.textContent = s.recheckNote;
    wrap.append(count, note);
    return wrap;
}

function countCell(count, status) {
    if (count === 0) return document.createTextNode('');
    const span = document.createElement('span');
    span.className = 'lf-status-count';
    const meta = STATUS_META[status];
    span.style.setProperty('--lf-status-color', meta.textColor ?? meta.color);
    span.textContent = String(count);
    return span;
}

/** 結論格：後端一句話；失敗或異常中斷時用警示色（顏色之外文字本身已說明，不靠顏色傳達） */
function conclusionCell(s) {
    const span = document.createElement('span');
    span.textContent = s.conclusion || '';
    return span;
}

/** 十多欄計數收進展開：只列不為 0 的狀態，加上 PRTG 與失敗主機的完整名單 */
function renderDayCounts(s) {
    const wrap = document.createElement('div');
    wrap.className = 'd-flex flex-wrap gap-3 mb-2 lf-day-counts';
    const items = [
        ['成功', s.successCount, 'success'], ['已回補', s.backfilledCount, 'backfilled'], ['有警告', s.warningCount, 'warning'],
        ['失敗', s.failedCount, 'failed'], ['已停止', s.stoppedCount, 'stopped'], ['異常中斷', s.stuckCount, 'stuck'],
        ['執行中', s.runningCount, 'running'], ['未執行', s.notRunCount, 'none'], ['空資料待複查', s.recheckCount, 'recheck'],
        ['本機分析已停用', s.localDisabledCount, 'local_disabled']
    ];
    for (const [label, count, status] of items) {
        if (!(count > 0)) continue;
        const item = document.createElement('span');
        item.className = 'text-nowrap';
        const name = document.createElement('span');
        name.className = 'lf-text-label me-1';
        name.textContent = `${label}`;
        item.append(name, countCell(count, status));
        wrap.appendChild(item);
    }
    const failed = s.failedCount + s.stuckCount;
    if (failed > 0 && s.failedHostNames?.length) {
        const names = document.createElement('div');
        names.className = 'w-100';
        const label = document.createElement('span');
        label.className = 'lf-text-label me-1';
        label.textContent = '失敗主機';
        const text = document.createElement('span');
        text.textContent = s.failedHostNames.join('、') + (s.otherFailedCount > 0 ? `　其他 ${s.otherFailedCount} 台` : '');
        names.append(label, text);
        wrap.appendChild(names);
    }
    return wrap;
}

/**
 * 立即執行要帶入的參數（執行總表「補跑這些主機」）：模式固定「只補跑失敗或未執行」；
 * 資料日換成回望天數（立即執行以回望天數涵蓋日子，從今天往前數到那個資料日）；
 * 主機是後端算好的可補跑名單（超過上限為空，改用全部主機）。
 * @returns {{mode: string, backfillDays: number, dataDate: string, hostNames: string[], hostCount: number}}
 */
function runNowCarryFor(summary, now = new Date()) {
    const [y, m, d] = summary.date.split('-').map(Number);
    const dataDay = new Date(y, m - 1, d);
    const today = new Date(now.getFullYear(), now.getMonth(), now.getDate());
    const backfillDays = Math.max(1, Math.round((today - dataDay) / 86400000));
    return {
        mode: 'None',
        backfillDays,
        dataDate: summary.date,
        hostNames: summary.rerunHostNames ?? [],
        hostCount: summary.rerunHostCount ?? 0
    };
}

/** 把補跑參數帶進既有的立即執行彈窗；預覽與確認流程完全沿用 */
function openRunNowForDay(summary) {
    const carry = runNowCarryFor(summary);
    document.getElementById('run-now-form').reset();
    const useHosts = carry.hostNames.length > 0;
    document.getElementById('run-now-scope-hosts-row').classList.toggle('d-none', !useHosts);
    document.getElementById('run-now-scope-hosts').checked = useHosts;
    document.getElementById('run-now-scope-all').checked = !useHosts;
    document.getElementById('run-now-scope-hosts-label').textContent =
        `指定主機（${carry.hostCount} 台：${carry.hostNames.slice(0, 3).join('、')}${carry.hostNames.length > 3 ? ' 等' : ''}）`;
    runNowHostNames = useHosts ? carry.hostNames : [];
    reveal(document.getElementById('run-now-segment-field'), false);
    document.getElementById('run-now-backfill').value = String(carry.backfillDays);
    document.getElementById('run-now-rerun-mode').value = carry.mode;
    updateRerunModeUI();
    updateRunNowPreview();
    refreshScheduleStatus();
    runNowModal.show();
}

/** 「補跑這些主機」鈕：只給有 Maintain 的人（data-maintain-only；沒有可補跑的主機不出現） */
function rerunCell(s) {
    if (!s.canRerun) return document.createTextNode('');
    const btn = button('補跑這些主機', {
        variant: 'outline-primary', opens: 'dialog',
        title: `只補跑 ${s.date} 失敗或未執行、而且目前會被查詢的 ${s.rerunHostCount} 台`,
        onClick: event => { event.stopPropagation(); openRunNowForDay(s); }
    });
    btn.dataset.maintainOnly = '';
    btn.dataset.maintainAction = '';
    // 沒有 Maintain 時整顆隱藏；Maintain 判定在排程設定載入時完成，先到的列由 loadSchedule 的 data-maintain-action 揭開
    if (canMaintainSchedule !== true) btn.classList.add('d-none');
    return btn;
}

/* ── 單日主機明細：主機、狀態、處理進度 ─────────────────────────────── */

/* 步驟的後端代碼 → [分類, 顯示字]。分類 problem＝需要注意（橘點）、wait＝系統自己會做（藍點）、
   done＝做完或不需要做。「整天有沒有問題」以後端的 workflowOutcome 為準，這裡只決定哪一步標什麼。 */
const LEG_TEXT = {
    succeeded: ['done', '完成'], waiting: ['wait', '待補'], running: ['wait', '待補'], deferred: ['wait', '待補'],
    overdue: ['wait', '待補'], disabled: ['done', '不適用'], degraded: ['problem', '部分失敗'], failed: ['problem', '失敗']
};
const PRTG_LEG_TEXT = {
    ...LEG_TEXT, overdue: ['wait', '待補，已超過等待時間'], disabled: ['done', '未啟用'], 'not-required': ['done', '不適用']
};
const MAIL_LEG_TEXT = {
    'smtp-accepted': ['done', '已寄出'], none: ['done', '不需通知'], pending: ['wait', '待寄'],
    partial: ['problem', '部分寄出'], failed: ['problem', '寄送失敗']
};
const AI_STATE_KIND = { retry: 'wait', pending: 'wait', abandoned: 'problem', done: 'done', 'not-needed': 'done', none: 'done' };
const UNKNOWN_STEP = ['problem', '未知'];
// 要人檢查的恢復原因；其他（認不得的代碼）是系統排隊恢復。與後端 HasProblem 相同
const RECOVERY_NEEDS_CHECK = ['recovery-payload-invalid', 'recovery-host-id-invalid', 'recovery-payload-over-limit'];

const STATUS_HELP = '已回補：之後的執行補上了。異常中斷：跑到一半站台停了。空資料待複查：查回 0 筆，會再查一次。';
const PROGRESS_HELP = '完成＝該做的步驟都跑完；資料有沒有收齊看「狀態」。';
const statusHeader = () => headerWithHelp('狀態', STATUS_HELP, '狀態');

// 排序在後端（RunMonitorService.GetDayDetailPage），這裡只宣告可排序的鍵。
// 992px 以下（側欄還在，內容只剩四百多）只留主機欄，狀態與處理進度排在主機名下面
const DAY_DETAIL_COLUMNS = [
    { title: '主機', sortKey: 'hostName', className: 'lf-truncate-lg', render: h => dayHostCell(h) },
    { title: '狀態', sortKey: 'status', className: 'd-none d-lg-table-cell', renderHeader: statusHeader, render: h => dayStatusCell(h) },
    {
        title: '處理進度', sortKey: 'workflowComplete', className: 'd-none d-lg-table-cell',
        renderHeader: () => headerWithHelp('處理進度', PROGRESS_HELP, '處理進度'),
        render: h => progressCell(h)
    }
];

/** 原因只寫後端給的 statusNote，放在狀態下面（觸控與鍵盤也看得到） */
function statusNoteLine(host) {
    if (!host.statusNote) return null;
    const line = document.createElement('div');
    line.className = 'lf-text-meta';
    line.textContent = host.statusNote;
    return line;
}

function dayStatusCell(host) {
    const badge = statusBadgeCell(host.status);
    const note = statusNoteLine(host);
    if (!note) return badge;
    const wrap = document.createElement('div');
    wrap.append(badge, note);
    return wrap;
}

function dayHostCell(host) {
    const cell = document.createElement('span');
    const name = document.createElement('span');
    name.title = host.hostName;
    name.textContent = host.hostName;

    const narrow = document.createElement('div');
    narrow.className = 'd-lg-none mt-1';
    const status = document.createElement('div');
    status.appendChild(fact('狀態', statusBadgeCell(host.status)));
    const note = statusNoteLine(host);
    if (note) status.appendChild(note);
    const progress = document.createElement('div');
    progress.appendChild(fact('進度', progressCell(host)));
    narrow.append(status, progress);

    cell.append(name, narrow);
    return cell;
}

/** 五個步驟各自的分類與顯示字；detail 是展開區才寫的較完整說法 */
function progressSteps(host) {
    const step = (name, table, code) => {
        const [kind, text] = Object.hasOwn(table, code) ? table[code] : UNKNOWN_STEP;
        return { name, kind, text };
    };
    const ai = aiStateText(host.aiState, host.aiDegradedAttempts);
    const aiStep = {
        name: 'AI 摘要',
        kind: ai ? AI_STATE_KIND[host.aiState] : UNKNOWN_STEP[0],
        text: ai ? ai.short : UNKNOWN_STEP[1],
        detail: host.aiState === 'pending' && host.aiWorkflowState === 'failed' ? '待補（上次沒有成功）' : null
    };
    return [
        step(host.isLocal ? '本機分析' : 'NetIQ 分析', LEG_TEXT, host.parentWorkflowState),
        step('PRTG', PRTG_LEG_TEXT, host.prtgWorkflowState),
        aiStep,
        step('案件', LEG_TEXT, host.caseWorkflowState),
        step('郵件', MAIL_LEG_TEXT, host.mailWorkflowState)
    ];
}

/** 不屬於任何一步的事項：資料等待恢復、整天需注意但看不出是哪一步；fact 是展開區的「標籤 值」 */
function progressExtras(host, steps) {
    const extras = [];
    if (host.workflowRecoveryState === 'waiting') {
        const reason = recoveryReasonText(host.workflowRecoveryReason);
        const suffix = reason ? `（${reason}）` : '';
        extras.push(RECOVERY_NEEDS_CHECK.includes(host.workflowRecoveryReason)
            ? { kind: 'problem', text: '資料需檢查', fact: ['資料', `需檢查${suffix}`] }
            : { kind: 'wait', text: '資料排隊恢復中', fact: ['資料', `排隊恢復中${suffix}`] });
    }
    const flagged = host.workflowOutcome === 'partial' || host.workflowOutcome === 'failed';
    if (flagged && ![...steps, ...extras].some(item => item.kind === 'problem')) {
        extras.push({ kind: 'problem', text: '需注意', fact: ['需注意', '案件或郵件的紀錄不完整'] });
    }
    return extras;
}

/** 「處理進度」格：都做完寫一個詞；否則只列有問題的（在前）與還沒做完的 */
function progressCell(host) {
    if (host.decisionVersion == null) return '—';
    const steps = progressSteps(host);
    const items = [
        ...steps.filter(s => s.kind !== 'done').map(s => ({ kind: s.kind, text: `${s.name} ${s.text}` })),
        ...progressExtras(host, steps)
    ];
    if (items.length === 0) {
        // 整天還沒做完而各步驟看不出是哪一步時，不能寫「完成」
        if (host.workflowOutcome !== 'complete') items.push({ kind: 'wait', text: '待補' });
        else return host.aiState === 'none' ? '完成（沒有 AI 摘要）' : '完成';
    }
    const wrap = document.createElement('div');
    wrap.className = 'd-inline-flex flex-column';
    for (const item of [...items.filter(i => i.kind === 'problem'), ...items.filter(i => i.kind !== 'problem')]) {
        const line = document.createElement('div');
        line.className = 'd-flex align-items-center gap-2';
        const swatch = document.createElement('span');
        swatch.className = 'rounded d-inline-block flex-shrink-0 lf-swatch lf-swatch--sm';
        swatch.style.setProperty('--lf-swatch', item.kind === 'problem' ? 'var(--lf-warning)' : 'var(--lf-info)');
        const text = document.createElement('span');
        text.textContent = item.text;
        line.append(swatch, text);
        wrap.appendChild(line);
    }
    return wrap;
}

/** 展開區：每一步的狀態詞、檢視執行、說明書連結。沒有進度紀錄也沒有執行可檢視時不能展開 */
function progressDetail(host) {
    if (host.decisionVersion == null && host.runId == null) return null;
    const items = [];
    if (host.decisionVersion != null) {
        const steps = progressSteps(host);
        items.push(...steps.map(s => fact(s.name, s.detail ?? s.text)));
        items.push(...progressExtras(host, steps).map(e => fact(...e.fact)));
    }
    if (host.legacy) items.push('無階段資料（升級前紀錄）');
    if (host.runId != null) items.push(viewRunButton(host.runId));
    // 另開分頁：同一頁開的話，展開的日期、篩選與頁碼都會不見
    const help = document.createElement('a');
    help.href = appUrl('/help/manual') + '#scheduler/主機表的狀態與處理進度怎麼看';
    help.target = '_blank';
    help.rel = 'noopener';
    help.textContent = '這些狀態與步驟是什麼？';
    items.push(help);
    return metaLine(items);
}

/**
 * 日期列就地展開（§2）：該天每台主機的狀態，render 進展開列。
 * 排序與分頁在後端（3000 台時整份回傳約數 MB）；每個日期各持有獨立的排序／分頁狀態，允許同時展開多天、互不干擾。
 */
async function renderDayDetailInto(cell, date) {
    cell.replaceChildren();
    const listEl = document.createElement('div');
    const pagerEl = document.createElement('nav');
    pagerEl.className = 'mt-2';

    const state = { sort: { key: 'hostName', dir: 'asc' }, page: 1, pageSize: loadPageSize('runs-day-detail'), status: '' };
    const dayPageGuard = createSeqGuard();

    // 狀態篩選（後端篩、總數跟著變）：3000 台時要找「這天失敗的那幾台」不必翻頁；換狀態回到第 1 頁
    const bar = document.createElement('div');
    bar.className = 'd-flex flex-wrap align-items-center gap-2 mb-2';
    const statusLabel = document.createElement('label');
    statusLabel.className = 'lf-text-label text-nowrap';
    statusLabel.textContent = '狀態';
    const statusSelect = document.createElement('select');
    statusSelect.className = 'form-select form-select-sm w-auto';
    statusSelect.id = `runs-day-status-${date}`;
    statusLabel.htmlFor = statusSelect.id;
    for (const [value, label] of [['', '全部'], ...Object.entries(STATUS_META).map(([key, meta]) => [key, meta.label])]) {
        const option = document.createElement('option');
        option.value = value;
        option.textContent = label;
        statusSelect.appendChild(option);
    }
    statusSelect.addEventListener('change', () => { state.status = statusSelect.value; state.page = 1; loadDayPage(); });
    bar.append(statusLabel, statusSelect);
    cell.append(bar, listEl, pagerEl);

    async function loadDayPage() {
        const mine = dayPageGuard.next();
        renderLoading(listEl, 6, { refresh: true });
        const params = new URLSearchParams({
            page: String(state.page), pageSize: String(state.pageSize), sort: state.sort.key, dir: state.sort.dir
        });
        if (state.status) params.set('status', state.status);
        let result;
        try {
            result = await api.get(`/api/runs/day/${date}?${params}`);
        } catch {
            if (dayPageGuard.isCurrent(mine)) {
                pagerEl.replaceChildren();
                renderError(listEl, { message: '載入當日明細失敗', onRetry: () => loadDayPage() });
            }
            return;
        }
        if (!dayPageGuard.isCurrent(mine)) return;   // 連點排序或換頁時，只畫最後一次的結果

        renderTable(listEl, {
            columns: DAY_DETAIL_COLUMNS,
            rows: result.items,
            rowDetail: progressDetail,
            sort: state.sort,
            onSort: (key, dir) => { state.sort = { key, dir }; state.page = 1; loadDayPage(); },
            empty: state.status
                ? { title: '這天沒有這個狀態的主機', hint: '可把「狀態」改回「全部」查看這天的所有主機。' }
                : { title: '這天沒有任何主機資料', hint: '目前查無該日主機分析資料。需要回補時，可按「立即執行」並設定回望天數。' }
        });

        renderPagination(pagerEl, {
            page: result.page,
            totalPages: result.total ? Math.ceil(result.total / result.pageSize) : 0,
            onPage: page => { state.page = page; loadDayPage(); },
            pageSize: state.pageSize,
            onPageSize: size => {
                state.pageSize = size;
                savePageSize('runs-day-detail', size);
                state.page = 1;
                loadDayPage();
            }
        });
    }

    await loadDayPage();
}

function statusBadgeCell(status, note = null) {
    const meta = STATUS_META[status] ?? STATUS_META.none;
    const span = document.createElement('span');
    span.className = 'd-inline-flex align-items-center gap-2';
    if (note) span.title = note;

    const swatch = document.createElement('span');
    swatch.className = 'rounded d-inline-block lf-swatch lf-swatch--sm';
    swatch.style.setProperty('--lf-swatch', meta.color);

    const text = document.createElement('span');
    text.textContent = meta.label;

    span.append(swatch, text);
    return span;
}

function viewRunButton(runId) {
    return button('檢視執行', { variant: 'outline-primary', opens: 'dialog', onClick: () => showDetail(runId) });
}

/** 站台清單缺欄時當空清單，一列壞資料不讓整張表渲染失敗 */
function hostsOf(group) {
    return Array.isArray(group.affectedHosts) ? group.affectedHosts : [];
}

const ERROR_COLUMNS = [
    { title: '等級', sortKey: 'level', sortValue: e => e.level, render: e => errorLevelCell(e) },
    { title: '訊息', render: e => messageCell(e) },
    { title: '次數', className: 'text-end', sortKey: 'count', sortDefaultDir: 'desc', sortValue: e => e.count, render: e => formatNumber(e.count) },
    // 影響趟數＝組內去重後的執行趟數；「次數」是診斷行數，同一趟可以出現很多次
    { title: '影響趟數', className: 'text-end', sortKey: 'affectedRuns', sortDefaultDir: 'desc', sortValue: e => e.affectedRuns, render: e => formatNumber(e.affectedRuns) },
    // 這一欄的資料來源是 BatchRun.HostName＝**跑批次的站台**，不是被分析的主機。
    // 標成「影響主機」會讓人把站台名誤讀成問題主機（回饋 2.5 的誤判成因之一）。
    { title: '執行站台', sortKey: 'affectedHosts', sortDefaultDir: 'desc', sortValue: e => hostsOf(e).length, render: e => hostsOf(e).join('、') },
    { title: '最近發生', sortKey: 'lastSeen', sortDefaultDir: 'desc', sortValue: e => e.lastSeen, render: e => formatDateTime(e.lastSeen) },
    { title: '', className: 'text-end', render: e => detailButton(e.latestRunId) }
];

/** 接收完整回應 { groups, failedWithoutErrorRuns } */
function renderErrors(data) {
    currentErrors = data?.groups ?? [];
    renderErrorsNotice(data?.failedWithoutErrorRuns);
    renderErrorsTable();
}

function hideErrorsNotice() {
    document.getElementById('run-errors-notice')?.classList.add('d-none');
}

/** 沒有錯誤紀錄卻失敗或中斷的趟數：大於 0 才顯示，等於 0 不佔版面 */
function renderErrorsNotice(count) {
    const box = document.getElementById('run-errors-notice');
    if (!box) return;
    const n = Number(count) || 0;
    if (n > 0) {
        document.getElementById('run-errors-notice-text').textContent = `另有 ${formatNumber(n)} 趟中斷或失敗，但沒有錯誤紀錄。`;
        box.classList.remove('d-none');
    } else {
        box.classList.add('d-none');
    }
}

/** 等級徽章；Warn 組若不計入該趟警告數（慢 SQL 監控），加小標說明 */
function errorLevelCell(group) {
    const wrap = document.createElement('div');
    wrap.appendChild(levelBadge(group.level));
    if (group.excludedFromWarnCount) {
        const note = document.createElement('div');
        note.className = 'lf-text-meta';
        note.textContent = '不計入警告數';
        wrap.appendChild(note);
    }
    return wrap;
}

/** 空狀態文字隨等級門檻變：Error 組不能暗示一切正常 */
function errorsEmptyState() {
    if (errorsMinLevel === 'warn') {
        return { title: '此期間沒有 Warn 以上的紀錄', hint: '這段期間的執行紀錄中沒有警告、錯誤或嚴重錯誤等級的訊息。' };
    }
    return {
        title: '此期間沒有 Error 或 Fatal 等級的紀錄',
        hint: '這不代表一切正常：可把「顯示等級」改成 Warn 以上，或到「執行紀錄」頁籤逐趟檢視。'
    };
}

function renderErrorsTable() {
    renderTable(document.getElementById('run-errors'), {
        columns: ERROR_COLUMNS,
        rows: sortRows(currentErrors, ERROR_COLUMNS, errorsSort),
        sort: errorsSort,
        onSort: (key, dir) => {
            errorsSort = { key, dir };
            renderErrorsTable();
        },
        empty: errorsEmptyState()
    });
}

// ── 執行紀錄（回饋十七輪批次F-3）：每一筆 BatchRun 的扁平清單，不像執行總表按日期彙總 ──

let currentRunList = [];
let runListSort = { key: 'startedAt', dir: 'desc' };

const RUN_SCOPE_TEXT = { full: '完整', local: '僅本機', 'netiq-hosts': '指定主機' };

/** 清單的觸發來源：範圍縮小的趟次要一眼看得出來（它不算資料更新）；完整範圍是常態，不多寫 */
function runTriggerText(run) {
    return run.scope && run.scope !== 'full' && RUN_SCOPE_TEXT[run.scope]
        ? `${run.triggerText}・${RUN_SCOPE_TEXT[run.scope]}`
        : run.triggerText;
}

const RUN_LIST_COLUMNS = [
    { title: '主機', sortKey: 'hostName', sortValue: r => r.hostName, truncate: true, render: r => r.hostName },
    // 作業類型（批次D）：取數分析與 AI 分析的執行同列在這張表，一眼分得出來
    { title: '作業', sortKey: 'jobTypeText', sortValue: r => r.jobTypeText, render: r => r.jobTypeText },
    {
        title: '狀態', sortKey: 'status', sortValue: r => r.status, renderHeader: statusHeader,
        render: r => {
            const badge = statusBadgeCell(r.status);
            if (!r.resumeSummary) return badge;
            const wrap = document.createElement('div');
            const pending = document.createElement('div');
            pending.className = 'lf-text-meta';
            pending.textContent = `仍待補：${r.resumeSummary}`;
            wrap.append(badge, pending);
            return wrap;
        }
    },
    { title: '開始時間', sortKey: 'startedAt', sortDefaultDir: 'desc', sortValue: r => r.startedAt, render: r => formatDateTime(r.startedAt) },
    {
        title: '耗時', className: 'text-end', sortKey: 'durationSeconds', sortDefaultDir: 'desc',
        sortValue: r => r.durationSeconds ?? -1,
        render: r => r.interrupted ? '—（異常中斷）' : (r.durationSeconds != null ? formatDuration(r.durationSeconds) : '進行中')
    },
    { title: '觸發來源', sortKey: 'triggerText', sortValue: r => r.triggerText, render: r => runTriggerText(r) },
    { title: '分析天數', className: 'text-end', sortKey: 'daysAnalyzed', sortDefaultDir: 'desc', sortValue: r => r.daysAnalyzed, render: r => String(r.daysAnalyzed) },
    {
        title: '本機', className: 'text-end', sortKey: 'localDaysAnalyzed', sortDefaultDir: 'desc',
        sortValue: r => r.localDaysAnalyzed ?? -1,
        render: r => withPhaseDuration(formatLocalBranch(r.localDaysAnalyzed, r.localDaysFailed), r, 'local')
    },
    {
        title: 'NetIQ', className: 'text-end', sortKey: 'netiqDaysAnalyzed', sortDefaultDir: 'desc',
        sortValue: r => r.netiqDaysAnalyzed ?? -1,
        render: r => withPhaseDuration(formatNetiqBranch(r.netiqDaysAnalyzed, r.netiqDaysFailed, r.netiqHostsSkipped), r, 'netiq')
    },
    {
        title: 'PRTG', className: 'text-end', sortKey: 'prtgOutcome',
        sortValue: r => r.prtgOutcome ?? '',
        render: r => withPhaseDuration(renderPrtgCell(r.prtgOutcome, r.prtgSensorsFetched, r.prtgSensorsFailed, r.prtgTriggeredHosts, r.prtgStrategy, r.prtgOutcomeNote), r, 'prtg')
    },
    {
        title: '警告 / 錯誤', className: 'text-end', sortKey: 'errorCount', sortDefaultDir: 'desc',
        sortValue: r => r.errorCount, render: r => `${r.warnCount} / ${r.errorCount}`
    },
    { title: '', className: 'text-end', render: r => viewRunButton(r.runId) }
];

/** 分路欄：原本的內容下面加一行小字耗時，不加新欄（手機上表格已經夠寬） */
function withPhaseDuration(content, run, key) {
    const seconds = phaseSeconds(run.phases, key);
    if (seconds == null) return content;
    const wrap = document.createElement('div');
    wrap.append(content);
    const time = document.createElement('div');
    time.className = 'lf-text-meta';
    time.textContent = formatDuration(seconds);
    wrap.appendChild(time);
    return wrap;
}

function renderRunList(runs) {
    currentRunList = runs;
    renderRunListTable();
}

function renderRunListTable() {
    renderTable(document.getElementById('run-list'), {
        columns: RUN_LIST_COLUMNS,
        rows: sortRows(currentRunList, RUN_LIST_COLUMNS, runListSort),
        sort: runListSort,
        onSort: (key, dir) => {
            runListSort = { key, dir };
            renderRunListTable();
        },
        onRowExpand: (run, cell) => cell.replaceChildren(renderPhaseTimeline(run)),
        empty: { title: '此期間沒有執行紀錄', hint: '請調整上方的查詢期間，或至排程設定確認執行週期。' }
    });
}

function messageCell(group) {
    const div = document.createElement('div');
    div.className = 'lf-maxw-xl';
    div.textContent = group.message;
    return div;
}

function levelBadge(level) {
    const span = document.createElement('span');
    span.className = `lf-badge lf-badge--${level === 'Fatal' ? 'dark' : (level === 'Warn' ? 'warning' : 'danger')}`;
    span.textContent = level;
    return span;
}

function detailButton(runId) {
    return button('檢視執行', { variant: 'outline-primary', opens: 'dialog', onClick: () => showDetail(runId) });
}

// ── 執行詳情（改 modal，§2：取代舊版跳到頁面最下方的 run-detail-card）──────────────

/** bytes 轉 MB 文字（整數、千分位）；null 或非數字回傳 null 讓呼叫端省略該項 */
function megabytesOrNull(bytes) {
    if (bytes === null || bytes === undefined || !Number.isFinite(bytes)) return null;
    return `${formatNumber(Math.round(bytes / 1048576))} MB`;
}

/** 執行詳情的記憶體一行：開始｜結束；null 項目省略，一邊沒有就只顯示另一邊，都沒有回傳空字串 */
function runMemoryText(start, end) {
    const part = (label, value) => {
        const text = megabytesOrNull(value);
        return text === null ? null : `${label} ${text}`;
    };
    const join = items => items.filter(Boolean).join('、');
    const startText = start ? join([part('工作集', start.workingSetBytes), part('.NET 堆', start.managedHeapBytes)]) : '';
    const endText = end ? join([
        part('工作集', end.workingSetBytes), part('.NET 堆', end.managedHeapBytes),
        part('峰值', end.peakWorkingSetBytes), part('SQLite 峰值', end.sqliteHeapHighwaterBytes)
    ]) : '';
    const sides = [];
    if (startText) sides.push(`開始：${startText}`);
    if (endText) sides.push(`結束：${endText}`);
    return sides.join('｜');
}

async function showDetail(runId, retryBody = null) {
    const body = retryBody ?? document.createElement('div');
    renderLoading(body, 5);
    if (!retryBody) showDetailModal({ title: '執行詳情', body, size: 'modal-xl' });

    let detail;
    try {
        detail = await api.get(`/api/runs/${runId}`);
    } catch {
        body.replaceChildren();
        renderError(body, { message: '載入執行詳情失敗', onRetry: () => showDetail(runId, body) });
        return;
    }

    body.replaceChildren();

    // 主機＋起始時間放在 body 標頭（modal 標題已固定「執行詳情」）
    const heading = document.createElement('div');
    heading.className = 'lf-text-title mb-3';
    heading.textContent = `${detail.hostName}　${formatDateTime(detail.startedAt)}`;
    body.appendChild(heading);

    const statsRow = document.createElement('div');
    statsRow.className = 'row g-3 mb-3';
    renderStats(statsRow, detail);
    body.appendChild(statsRow);

    if (detail.phases?.length) {
        const timeline = renderPhaseTimeline(detail);
        timeline.classList.add('mb-3');
        body.appendChild(timeline);
    }

    // 記憶體：每趟開始與結束的標記（舊紀錄或讀不到時為 null，兩邊都沒有就不顯示）
    const memoryText = runMemoryText(detail.memoryStart, detail.memoryEnd);
    if (memoryText) {
        const memoryTitle = document.createElement('div');
        memoryTitle.className = 'lf-text-label d-block mb-2';
        memoryTitle.textContent = '記憶體';
        const memoryLine = document.createElement('div');
        memoryLine.className = 'lf-text-meta mb-3';
        memoryLine.textContent = memoryText;
        body.append(memoryTitle, memoryLine);
    }

    // PRTG 逐日：每個資料日的結局與取數數字（舊紀錄或 PRTG 未產出時沒有這張表）
    if (Array.isArray(detail.prtgDays) && detail.prtgDays.length > 0) {
        const prtgTitle = document.createElement('div');
        prtgTitle.className = 'lf-text-label d-block mb-2';
        prtgTitle.textContent = 'PRTG 逐日';
        // 觸發主機／目標 sensor／失敗 sensor 只屬於激進策略的夜間逐顆取數；保守策略下顯示「—」並在 ? 說明
        const conservative = detail.prtgStrategy === 'conservative';
        if (conservative) {
            prtgTitle.appendChild(helpIcon('保守策略：夜間不逐顆查詢數值（數值由快照供應），觸發主機、目標 sensor、失敗 sensor 不適用。', 'PRTG 逐日'));
        }
        const prtgEl = document.createElement('div');
        prtgEl.className = 'mb-3';
        body.append(prtgTitle, prtgEl);
        const triggerCount = value => (conservative ? '—' : formatNumber(value));
        renderTable(prtgEl, {
            columns: [
                { title: '資料日', className: 'text-nowrap', render: d => String(d.date).slice(0, 10) },
                { title: '結局', render: d => renderPrtgBadge(d.outcome) ?? d.outcome },
                { title: '問題', render: d => formatNumber(d.findings) },
                { title: '歸戶主機', render: d => formatNumber(d.attributedHosts) },
                { title: '對應', render: d => (d.mapAvailable ? '有' : '無') },
                { title: '觸發主機', render: d => triggerCount(d.triggerHosts) },
                { title: '目標 sensor', render: d => triggerCount(d.targetSensors) },
                { title: '失敗 sensor', render: d => triggerCount(d.failedSensors) },
                { title: '說明', render: d => d.note || '—' }
            ],
            rows: detail.prtgDays
        });
    }

    // 等級過濾（原本在 cshtml 的 log-level-filter，改建在 modal 內）
    const filterWrap = document.createElement('div');
    filterWrap.className = 'd-flex justify-content-end mb-2';
    const levelSelect = document.createElement('select');
    levelSelect.className = 'form-select form-select-sm lf-w-lg';
    levelSelect.setAttribute('aria-label', '紀錄等級');
    levelSelect.dataset.lfView = '';
    // 預設「重要紀錄」：執行輸出（Logger=Output）量大，預設隱藏，只看里程碑／警告／錯誤
    for (const [value, text] of [['important', '重要紀錄'], ['', '全部（含執行輸出）'], ['Warn', 'Warn 以上'], ['Error', 'Error 以上']]) {
        const option = document.createElement('option');
        option.value = value;
        option.textContent = text;
        levelSelect.appendChild(option);
    }
    filterWrap.appendChild(levelSelect);
    body.appendChild(filterWrap);

    const logsEl = document.createElement('div');
    body.appendChild(logsEl);

    function renderLogs() {
        const level = levelSelect.value;
        const order = { Info: 0, Warn: 1, Error: 2, Fatal: 3 };
        const filtered = level === 'important'
            ? detail.logs.filter(l => l.logger !== 'Output')
            : level
                ? detail.logs.filter(l => (order[l.level] ?? 0) >= (order[level] ?? 0))
                : detail.logs;

        renderTable(logsEl, {
            columns: [
                { title: '時間', render: l => formatDateTime(l.loggedAt) },
                { title: '等級', render: l => logLevelBadge(l.level) },
                { title: '來源', render: l => logSourceText(l.logger) },
                { title: '訊息', render: l => logMessageCell(l) }
            ],
            rows: filtered,
            empty: { title: '沒有符合等級的紀錄', hint: '此次執行未產生該等級以上的訊息。' }
        });
    }

    levelSelect.addEventListener('change', renderLogs);
    renderLogs();
}

function renderStats(container, detail) {
    const stats = [
        { label: '狀態', value: statusText(detail) },
        { label: '耗時', value: detail.interrupted ? '—（異常中斷）' : detail.durationSeconds != null ? formatDuration(detail.durationSeconds) : '—' },
        { label: '分析天數', value: detail.daysAnalyzed },
        // AI 未設定時這欄多半是「0（失敗 0）」的雜訊；歷史上真的呼叫過 AI 的執行紀錄仍如實顯示
        // （docs/archive/FEEDBACK-7-PLAN.md）
        ...(aiAvailable === true || detail.aiCalls > 0
            ? [{ label: 'AI 呼叫', value: `${detail.aiCalls}（失敗 ${detail.aiFailures}）` }]
            : []),
        { label: '警告 / 錯誤', value: `${detail.warnCount} / ${detail.errorCount}` },
        { label: '版本', value: detail.appVersion },
        ...(RUN_SCOPE_TEXT[detail.scope] ? [{ label: '範圍', value: RUN_SCOPE_TEXT[detail.scope] }] : []),
        { label: '本機', value: formatLocalBranch(detail.localDaysAnalyzed, detail.localDaysFailed) },
        { label: 'NetIQ', value: formatNetiqBranch(detail.netiqDaysAnalyzed, detail.netiqDaysFailed, detail.netiqHostsSkipped) },
        { label: 'PRTG', node: renderPrtgCell(detail.prtgOutcome, detail.prtgSensorsFetched, detail.prtgSensorsFailed, detail.prtgTriggeredHosts, detail.prtgStrategy, detail.prtgOutcomeNote) }
    ];

    for (const stat of stats) {
        const col = document.createElement('div');
        col.className = 'col-6 col-md-2';
        if (stat.node) {
            const labelEl = document.createElement('div');
            labelEl.className = 'lf-stat__label';
            labelEl.textContent = stat.label;
            const valueEl = document.createElement('div');
            valueEl.className = 'lf-text-title';
            valueEl.appendChild(stat.node);
            col.append(labelEl, valueEl);
        } else {
            col.append(...labelValue(stat.label, stat.value, { labelClass: 'lf-stat__label' }));
        }
        container.appendChild(col);
    }
}

// 狀態與列表同一份判定（後端 BatchRunStatus.Compute），這裡只負責文字
function statusText(detail) {
    if (detail.status === 'stopped') return '已停止（手動停止或執行窗口結束）';
    return STATUS_META[detail.status]?.label ?? detail.status;
}

// 執行詳情「來源」欄：紀錄器內建的兩種來源顯示中文，其他（NLog logger 短名）照舊
function logSourceText(logger) {
    if (logger === 'Output') return '執行輸出';
    if (logger === 'Milestone') return '里程碑';
    return logger;
}

function logLevelBadge(level) {
    const variants = { Info: 'light', Warn: 'warning', Error: 'danger', Fatal: 'dark' };
    const span = document.createElement('span');
    span.className = `lf-badge lf-badge--${variants[level] ?? 'secondary'}`;
    span.textContent = level;
    return span;
}

function logMessageCell(log) {
    const wrap = document.createElement('div');

    const message = document.createElement('div');
    message.textContent = log.message;
    wrap.appendChild(message);

    // 完整堆疊只有 Error/Fatal 有，展開才顯示——清單要保持可掃視
    if (log.exceptionText) {
        const box = document.createElement('pre');
        box.className = 'report-text small mt-1';
        box.textContent = log.exceptionText;

        wrap.append(disclosure('完整堆疊', box), box);
    }

    return wrap;
}

/** 依天數鈕的值更新 currentDays；「全部」尚未收到後端最大天數時回 false（不動作） */
function applyDaysSelection(raw) {
    if (raw === 'all') {
        // 「全部」：天數來自後端告知的 MaxDays（RunLogRetentionDays），不寫死
        if (summaryMaxDays == null) return false;
        currentDays = summaryMaxDays;
    } else {
        currentDays = Number(raw);
    }
    return true;
}

for (const button of document.querySelectorAll('[data-days]')) {
    button.addEventListener('click', () => {
        if (!applyDaysSelection(button.dataset.days)) return;
        // 切換天數時重設為第 1 頁
        currentSummaryPage = 1;
        for (const other of document.querySelectorAll('[data-days]')) {
            other.classList.toggle('active', other === button);
        }
        reloadRuns();
    });
}

// 異常彙總的等級下拉：只重取這一塊，不重整總表與執行紀錄
document.getElementById('run-errors-level')?.addEventListener('change', (event) => {
    errorsMinLevel = normalizeMinLevel(event.target.value);
    reloadErrors();
});

// 提示列的按鈕：切到「執行紀錄」頁籤（走 showTab，與使用者點頁籤同一條路：同步更新 hash）
document.getElementById('run-errors-notice-go')?.addEventListener('click', () => {
    showTab('runs-tabs', 'list');
});

// ── 匯出分析資料（批次D）：需要 ViewAll；範圍就是目前選的天數 ──────────────────────────
async function initExportButton() {
    try {
        const user = await getCurrentUser();
        if (hasCapability(user, 'ViewAll')) {
            document.getElementById('runs-export-wrap')?.classList.remove('d-none');
        }
    } catch {
        // 取不到使用者就維持隱藏；頁面其餘功能不受影響
    }
}

/** 讀檔案的 meta.hasData 決定提示文字；讀不到時當作有資料，提示不得影響已完成的下載 */
async function hasExportData(blob) {
    try {
        return JSON.parse(await blob.text())?.meta?.hasData !== false;
    } catch {
        return true;
    }
}

async function exportDiagnostics() {
    const button = document.getElementById('runs-export-btn');
    const days = currentDays;
    const restore = withBusy(button, '匯出中…');
    try {
        const { blob, filename } = await api.download(`/api/runs/export?days=${days}`,
            { timeoutMs: 300000, silent: true });
        saveBlobAsFile(blob, filename || `run-diagnostics-${days}d.json`);
        toast(await hasExportData(blob)
            ? `已匯出最近 ${days} 天的分析資料，交給外部 AI 前請先瀏覽內容。`
            : `已匯出，但最近 ${days} 天沒有執行紀錄，檔案只有設定與說明。`, 'success');
    } catch (error) {
        toast(error?.message || '匯出失敗，請稍後再試。', 'danger');
    } finally {
        restore();
    }
}

document.getElementById('runs-export-btn')?.addEventListener('click', exportDiagnostics);

// ── 排程設定（docs/archive/WEB-SCHEDULER-PLAN.md §1.4.5）──────────────────────────────
// 這頁的權限是 DevMonitor 或 Maintain 任一（見 PagesController.Runs）：dev 進得來但只能看，
// 排程設定/立即執行/停止這些會動到系統的操作只給 Maintain——data-maintain-only 標記的元素
// 在沒有 Maintain 時整批隱藏，而不是逐一判斷。

let scheduleWindows = [];
let scheduleAiWindows = [];
let canMaintainSchedule = false;
// AI 未設定時「AI 診斷傾印」開關與徽章整組隱藏（docs/archive/FEEDBACK-7-PLAN.md）：這是除錯用的手動
// 開關，本身不預設開啟，但 AI 沒設定時這個功能沒有意義，不該佔畫面。開關值照常載入/回傳，
// 只是不顯示——避免隱藏期間存檔把設定意外歸零。
// 三態（回饋第 45 輪終檢）：null＝還沒問到。初值用 false 的話，狀態卡可能在 AI 狀態回來之前
// 先把兩顆啟動鈕藏起來並顯示「AI 服務未設定」——把「還不知道」畫成「已知是關的」，
// 與同頁 prtgModuleEnabled 的三態原則同一個理由。
let aiAvailable = null;
let lastAiScheduleStatus = null;
/**
 * 取數排程是否執行中（回饋四十五輪批次A2）。AI 卡的兩顆啟動鈕要在取數執行中隱藏，
 * 而取數與 AI 兩份狀態同在 `refreshScheduleStatus` 取得、取數先套用，因此存下來給 AI 卡讀，
 * 不另打 API。
 * **null＝尚未得知**（還沒取得或那支請求失敗）：未知時不隱藏——隱藏表達的是「暫時互斥」，
 * 未知就藏會讓人以為功能不見了；後端的 409 才是最後防線。
 * 這與 PRTG 的 `prtgModuleEnabled`（未知視同未啟用）刻意相反：那裡擋的是「功能未啟用」。
 */
let fetchScheduleRunning = null;
// 分析本機主機開關（回饋十八輪批次D）：影響「立即執行」modal 的「全部主機」描述文字。
let localAnalysisEnabled = true;
const runNowModal = new bootstrap.Modal(document.getElementById('run-now-modal'));
const aiRerunModalEl = document.getElementById('schedule-ai-rerun-modal');
const aiRerunModal = aiRerunModalEl ? new bootstrap.Modal(aiRerunModalEl) : null;
/** 強制重新分析 modal 是否開啟中，以及開啟期間是否已有別的 AI 執行開始（回饋四十五輪批次A2）。 */
let aiRerunModalOpen = false;
let aiRerunModalBlocked = false;
aiRerunModalEl?.addEventListener('show.bs.modal', () => {
    aiRerunModalOpen = true;
    aiRerunModalBlocked = false;
    // 開啟當下先依最後一次狀態把文案與防護套好，不必等下一輪輪詢
    if (lastAiScheduleStatus) renderAiRerunModal(lastAiScheduleStatus);
});
aiRerunModalEl?.addEventListener('hidden.bs.modal', () => {
    // 關閉即解除封鎖：使用者重新確認一次，代表他知道現在有執行在跑
    aiRerunModalOpen = false;
    aiRerunModalBlocked = false;
    const confirmBtn = document.getElementById('schedule-ai-rerun-confirm');
    if (confirmBtn) confirmBtn.disabled = false;
    document.getElementById('schedule-ai-rerun-blocked')?.classList.add('d-none');
});

/** 沒有 Maintain 時，PRTG 設定、結構同步、回填三個端點都會被拒（且每次寫一筆被拒稽核）：不送請求，直接標明原因 */
const NEEDS_MAINTAIN_TEXT = '需要維護權限才能檢視';

async function loadSchedule() {
    const user = await getCurrentUser();
    canMaintainSchedule = hasCapability(user, 'Maintain');
    if (!canMaintainSchedule) {
        // 動作類（按鈕）隱藏；設定類（輸入控制項）改成唯讀——整塊藏起來會連「目前設定是什麼」
        // 都看不到，而那正是 DevMonitor 需要的資訊。
        for (const el of document.querySelectorAll('[data-maintain-only]')) {
            if (el.tagName === 'BUTTON' || el.querySelector('button')) {
                el.classList.add('d-none');
            } else {
                el.disabled = true;
            }
        }
        document.getElementById('schedule-readonly-hint')?.classList.remove('d-none');
    } else {
        for (const el of document.querySelectorAll('[data-maintain-action]')) el.classList.remove('d-none');
        for (const el of document.querySelectorAll('[data-maintain-only]')) {
            if (el.matches('input, select, textarea')) el.disabled = false;
        }
    }

    const statusPromise = refreshScheduleStatus();
    const [options, aiReady, settings, scheduleStatus] = await Promise.all([
        api.get('/api/admin/schedule/options'),
        getAiAvailable(),
        // /api/admin/settings 需要 Maintain：沒有就不送（DevMonitor 的 PRTG 狀態改由排程狀態的精簡投影帶）
        canMaintainSchedule ? api.get('/api/admin/settings', { silent: true }).catch(() => null) : Promise.resolve(null),
        statusPromise
    ]);
    aiAvailable = aiReady;
    document.getElementById('schedule-debug-dump-wrap').classList.toggle('d-none', aiAvailable !== true);
    if (lastAiScheduleStatus) applyAiScheduleStatus(lastAiScheduleStatus);

    applyScheduleOptions(options);
    document.getElementById('schedule-form').classList.remove('d-none');
    if (settings) {
        // 啟用開關在 PRTG 維護頁「擷取參數」的「啟用 PRTG 擷取」勾選框，本頁只顯示狀態。
        prtgFetchStrategy = settings.prtgFetchStrategy ?? null;
        renderPrtgModuleState(Boolean(settings.prtgEnabled), settings.prtgValueFetchScope, prtgFetchStrategy, settings.prtgCredentialState);
        // 立即執行前要判斷「連線已設定但擷取未啟用」：位址已填且後端判定憑證可用（單一出口 prtgCredentialState，前端不再自己湊判定）
        prtgConnectionConfigured = Boolean(settings.prtgUrl) && settings.prtgCredentialState === 'ok';
        // 天數設定在 PRTG 維護頁，這裡只顯示按下去會回填幾天（沿用同一次整包設定，不另打 API）
        const daysHintEl = document.getElementById('prtg-backfill-days-hint');
        if (daysHintEl && settings.prtgBackfillDays) {
            daysHintEl.textContent = `往前 ${settings.prtgBackfillDays} 天`;
        }
    } else if (scheduleStatus) {
        // DevMonitor cannot read the settings endpoint. The schedule status route exposes this
        // small operational projection without connection details or credentials.
        prtgFetchStrategy = scheduleStatus.prtgFetchStrategy ?? null;
        renderPrtgModuleState(Boolean(scheduleStatus.prtgEnabled), scheduleStatus.prtgValueFetchScope, prtgFetchStrategy, scheduleStatus.prtgCredentialState);
        prtgConnectionConfigured = false;
        const daysHintEl = document.getElementById('prtg-backfill-days-hint');
        if (daysHintEl && scheduleStatus.prtgBackfillDays) {
            daysHintEl.textContent = `往前 ${scheduleStatus.prtgBackfillDays} 天`;
        }
    } else {
        // 設定 API 需要 Maintain：沒有 Maintain 就明講原因，不能讓「載入中…」永遠掛著
        const stateEl = document.getElementById('prtg-module-state');
        if (stateEl) stateEl.textContent = canMaintainSchedule ? '—' : NEEDS_MAINTAIN_TEXT;
    }
}

function applyScheduleOptions(options) {
    scheduleWindows = options.windows.map(w => ({ ...w }));
    scheduleAiWindows = (options.aiWindows && options.aiWindows.length > 0 ? options.aiWindows : [{ start: '00:00', end: '23:59' }]).map(w => ({ ...w }));
    document.getElementById('schedule-enabled').checked = options.enabled;
    document.getElementById('schedule-debug-dump').checked = options.debugDump;
    document.getElementById('schedule-debug-dump-badge').classList.toggle('d-none', !options.debugDump || aiAvailable !== true);
    // 排程設定從未存過、主機又已由 NetIQ 收集：預設不勾並說明，管理員存檔才生效。
    // 沒有維護權限的人存不了檔，照實顯示目前生效的值
    const suggestLocalOff = canMaintainSchedule && !options.updatedAt && options.hasNetiqHosts;
    document.getElementById('schedule-local-analysis').checked = options.localAnalysisEnabled && !suggestLocalOff;
    document.getElementById('schedule-local-analysis-hint').classList.toggle('d-none', !suggestLocalOff);
    document.getElementById('schedule-auto-catchup').checked = options.autoCatchUp;
    localAnalysisEnabled = options.localAnalysisEnabled;
    const scopeAllLabel = document.getElementById('run-now-scope-all-label');
    if (scopeAllLabel) {
        scopeAllLabel.textContent = localAnalysisEnabled
            ? '全部主機（等同排程觸發的完整執行）'
            : '全部主機（不含本機——本機分析已停用，等同排程觸發的完整執行）';
    }


    const aiConcurrencyInput = document.getElementById('schedule-ai-concurrency');
    if (aiConcurrencyInput) {
        aiConcurrencyInput.value = options.aiConcurrency ?? 1;
        aiConcurrencyInput.disabled = !canMaintainSchedule;
    }

    renderScheduleWindows('schedule-windows', scheduleWindows);
    renderScheduleWindows('schedule-ai-windows', scheduleAiWindows);
    renderAiWindowProposal(options);

    document.getElementById('schedule-updated').textContent = options.updatedAt
        ? `最後更新：${formatDateTime(options.updatedAt)}${options.updatedByAccount ? `（${formatUserName(options.updatedByDisplayName, options.updatedByAccount)}）` : ''}`
        : '尚未設定過（沿用預設：關閉）';

    if (!options.enabled) {
        document.getElementById('schedule-next-trigger').textContent = '排程未啟用';
    } else if (options.nextTriggerTime) {
        document.getElementById('schedule-next-trigger').textContent = formatDateTime(options.nextTriggerTime);
    }

    const aiNextTriggerEl = document.getElementById('schedule-ai-next-trigger');
    if (aiNextTriggerEl) {
        // AI 沒有啟用開關：這一列說的是背景補跑窗口。後端在窗口內時回 null。
        // 與 ai-status 那條路徑同一套判斷，否則載入瞬間會先閃「隨時可跑」再被改成「未設定」。
        renderAiWindowState(aiNextTriggerEl, aiAvailable, options.nextAiTriggerTime, options.aiWindowConfigured);
    }

    // 回望天數是缺漏補跑與重新分析共用的單一欄位（回饋三十四輪 C），
    // 有效上限＝歷史資料保留天數：不在前端擋的話，使用者要送出後才被後端 400 打回
    applyBackfillDaysLimit(
        'run-now-backfill',
        'run-now-backfill-help',
        options.maxBackfillDays,
        `檢查最近幾天內的日子（上限 ${options.maxBackfillDays} 天）：沒有分析紀錄的補跑，已有紀錄的依下方「執行模式」重新分析。本機主機與 NetIQ 主機都適用。只作用於這次執行、不會改到設定值；留空則沿用 NetIQ 維護頁設定的回望天數（本機主機留空時回補趨勢窗口內的缺漏日）。`
    );
}

/** 建議的背景補跑窗口：接在排程第一個窗口結束之後，到下一次排程開始為止；空檔不到一小時就不建議 */
function proposedAiWindow(windows) {
    if (windows.length === 0) return null;
    const minutes = time => Number(time.slice(0, 2)) * 60 + Number(time.slice(3, 5));
    const sorted = [...windows].sort((a, b) => minutes(a.start) - minutes(b.start));
    const start = sorted[0].end;
    const end = (sorted[1] ?? sorted[0]).start;
    return (minutes(end) - minutes(start) + 1440) % 1440 >= 60 ? { start, end } : null;
}

/** AI 已設定卻沒有任何背景補跑窗口時提議一組；按了才帶入表單，仍要按儲存 */
function renderAiWindowProposal(options) {
    const proposal = proposedAiWindow(scheduleWindows);
    const show = canMaintainSchedule && aiAvailable === true && !options.aiWindowConfigured && proposal !== null;
    document.getElementById('schedule-ai-window-proposal').classList.toggle('d-none', !show);
    if (show) {
        document.getElementById('schedule-ai-window-proposal-text').textContent =
            `背景補跑窗口還沒存過，AI 不會自動補跑。直接儲存會用下面的全天時段；建議接在排程之後：${proposal.start}→${proposal.end}。`;
    }
}

function applyAiWindowProposal() {
    const proposal = proposedAiWindow(scheduleWindows);
    if (!proposal) return;
    scheduleAiWindows.splice(0, scheduleAiWindows.length, proposal);
    renderScheduleWindows('schedule-ai-windows', scheduleAiWindows);
    document.getElementById('schedule-ai-window-proposal').classList.toggle('d-none', true);
}

document.getElementById('schedule-ai-window-apply')?.addEventListener('click', applyAiWindowProposal);

function renderScheduleWindows(containerId = 'schedule-windows', windowsList = scheduleWindows) {
    const container = document.getElementById(containerId);
    if (!container) return;
    container.replaceChildren();

    windowsList.forEach((window_, index) => {
        const row = document.createElement('div');
        // lf-list-row：每個窗口一列，列尾的「移除」是清單列內重複動作
        row.className = 'd-flex flex-wrap align-items-center gap-2 mb-2 lf-list-row';

        const start = document.createElement('input');
        start.type = 'time';
        // 寬度交給 .lf-time-input 的 min-width：原生 time picker 在 12 小時制地區
        // （「上午 01:00」＋時鐘圖示）比固定值寬，寫死 px 會把數字裁掉。
        start.className = 'form-control form-control-sm lf-time-input';
        start.value = window_.start;
        start.setAttribute('aria-label', `窗口 ${index + 1} 開始時間`);
        start.disabled = !canMaintainSchedule;
        start.addEventListener('change', () => { window_.start = start.value; });

        const arrow = document.createElement('span');
        arrow.className = 'lf-text-meta';
        arrow.textContent = '→';

        const end = document.createElement('input');
        end.type = 'time';
        end.className = 'form-control form-control-sm lf-time-input';
        end.value = window_.end;
        end.setAttribute('aria-label', `窗口 ${index + 1} 結束時間`);
        end.disabled = !canMaintainSchedule;
        end.addEventListener('change', () => { window_.end = end.value; });

        row.append(start, arrow, end);

        if (canMaintainSchedule) {
            const remove = button('移除', {
                variant: 'outline-danger',
                title: windowsList.length <= 1 ? '至少要保留一個窗口' : '',
                onClick: () => {
                    windowsList.splice(index, 1);
                    renderScheduleWindows(containerId, windowsList);
                }
            });
            remove.disabled = windowsList.length <= 1;
            row.appendChild(remove);
        }

        container.appendChild(row);
    });
}

function addScheduleWindow(containerId, windowsList) {
    if (windowsList.length >= 4) {
        toast('執行窗口最多 4 組', 'warning');
        return;
    }
    windowsList.push({ start: '01:00', end: '07:00' });
    renderScheduleWindows(containerId, windowsList);
}

document.getElementById('schedule-add-window')?.addEventListener('click', () => {
    addScheduleWindow('schedule-windows', scheduleWindows);
});

document.getElementById('schedule-ai-add-window')?.addEventListener('click', () => {
    addScheduleWindow('schedule-ai-windows', scheduleAiWindows);
});

document.getElementById('schedule-form').addEventListener('submit', async event => {
    event.preventDefault();

    const concurrencyInput = document.getElementById('schedule-ai-concurrency');
    const concurrencyVal = parseInt(concurrencyInput?.value, 10);
    if (isNaN(concurrencyVal) || concurrencyVal < 1 || concurrencyVal > 8) {
        toast('AI 分析併發數必須在 1 到 8 之間。', 'warning');
        return;
    }

    const saveButton = document.getElementById('schedule-save');
    const restore = withBusy(saveButton, '儲存中');
    try {
        const saved = await api.put('/api/admin/schedule/options', {
            enabled: document.getElementById('schedule-enabled').checked,
            windows: scheduleWindows,
            debugDump: document.getElementById('schedule-debug-dump').checked,
            localAnalysisEnabled: document.getElementById('schedule-local-analysis').checked,
            autoCatchUp: document.getElementById('schedule-auto-catchup').checked,
            aiWindows: scheduleAiWindows,
            aiConcurrency: concurrencyVal
        });
        applyScheduleOptions(saved);
        toast('已儲存排程設定', 'success');
    } catch {
        // 錯誤已由 api.js 顯示
    } finally {
        restore();
    }
});

// 執行中／閒置輪詢間隔不同（docs/archive/FEEDBACK-8-PLAN.md #2）：執行中要讓進度條「看得出在動」，
// 閒置時沒有進度可看，維持原本的低頻率即可。走共用輪詢 pollWhile：間隔函式依上一次
// 拿到的狀態決定下一輪，背景分頁暫停、回前景立即補一次。
let wasScheduleRunning = false;
let wasAiScheduleRunning = false;
let scheduleAnyRunning = false;   // 取數或 AI 排程任一在跑：決定下一輪輪詢間隔
let scheduleStatusPoll = null;

/**
 * @param {{background?: boolean}} [options] background＝常駐輪詢那一輪（不是使用者操作）：請求帶背景標頭，
 *   伺服器不滑動延長閒置時限，否則開著這一頁就永遠不會閒置登出。按鈕觸發的更新不帶。
 */
async function refreshScheduleStatus(options) {
    const background = options?.background === true;   // 簽章不用解構：測試以第一個大括號擷取函式主體
    let status = null;
    let aiStatus = null;
    try {
        [status, aiStatus] = await Promise.all([
            api.get('/api/admin/schedule/status', { silent: true, background }).catch(() => null),
            api.get('/api/admin/schedule/ai-status', { silent: true, background }).catch(() => null),
            // PRTG 同步／回填卡跟著常駐輪詢：夜間排程或其他分頁啟動的也要看得到進度與停止鈕。
            // 兩者自帶錯誤吞掉，且快速輪詢「執行中才開、已存在就不重建」，重複呼叫不會疊輪詢
            refreshPrtgSyncStatus({ background }),
            refreshPrtgBackfillStatus({ background })
        ]);
        if (status) {
            applyScheduleStatus(status);
            applyPrtgOperationalStatus(status);
        }
        if (aiStatus) applyAiScheduleStatus(aiStatus);
    } finally {
        // 任一 apply 擲例外也要記下狀態並確保常駐輪詢存在（pollWhile 吞例外續排），否則常駐輪詢整條靜默死亡
        scheduleAnyRunning = (status?.isRunning ?? false) || (aiStatus?.isRunning ?? false);
        scheduleStatusPoll ??= pollWhile(() => refreshScheduleStatus({ background: true }),
            () => (scheduleAnyRunning ? 3000 : 10000), { pauseWhenHidden: true });
    }
    return status;
}

// This projection is available to DevMonitor as well as Maintain. It contains only
// non-secret operational settings; connection configuration remains a Maintain-only read.
function applyPrtgOperationalStatus(status) {
    if (!status) return;
    prtgFetchStrategy = status.prtgFetchStrategy ?? null;
    renderPrtgModuleState(Boolean(status.prtgEnabled), status.prtgValueFetchScope, prtgFetchStrategy, status.prtgCredentialState);
    const daysHintEl = document.getElementById('prtg-backfill-days-hint');
    if (daysHintEl && status.prtgBackfillDays) {
        daysHintEl.textContent = `往前 ${status.prtgBackfillDays} 天`;
    }

    const pendingRow = document.getElementById('prtg-pending-reeval-row');
    const pendingVal = document.getElementById('prtg-pending-reeval');
    const pendingDays = status.prtgPendingDays;
    if (pendingRow && pendingVal) {
        if (pendingDays && pendingDays.length > 0) {
            const earliest = pendingDays[pendingDays.length - 1];
            const [y, m, d] = earliest.split('-').map(Number);
            const earliestDate = new Date(y, m - 1, d);
            const now = new Date();
            const today = new Date(now.getFullYear(), now.getMonth(), now.getDate());
            const diffDays = Math.max(1, Math.round((today - earliestDate) / (1000 * 60 * 60 * 24)));
            const devices = status.prtgPendingDevices > 0 ? `，含 ${status.prtgPendingDevices} 台裝置` : '';
            pendingVal.textContent = `${pendingDays.length} 天待補（最早 ${earliest}${devices}），下一次排程自動補；要現在補請用「立即執行」回望 ${diffDays} 天`;
            pendingRow.classList.remove('d-none');
        } else if (status.prtgPendingDevices > 0) {
            // 待補評估日不含昨天，但昨天的裝置也可能還沒補完
            pendingVal.textContent = `${status.prtgPendingDevices} 台裝置待補，下一次排程自動補`;
            pendingRow.classList.remove('d-none');
        } else {
            pendingRow.classList.add('d-none');
        }
    }

    const lastIssueRow = document.getElementById('prtg-last-issue-row');
    const lastIssueVal = document.getElementById('prtg-last-issue');
    if (lastIssueRow && lastIssueVal) {
        if (status.prtgLastIssueOutcome) {
            const outcomeMeta = PRTG_OUTCOME_META[status.prtgLastIssueOutcome];
            const outcomeText = outcomeMeta ? outcomeMeta.text : status.prtgLastIssueOutcome;
            const note = status.prtgLastIssueNote ?? '';
            lastIssueVal.textContent = note
                ? `${status.prtgLastIssueDate} ${outcomeText}：${note}`
                : `${status.prtgLastIssueDate} ${outcomeText}`;
            if (note.startsWith('規則庫沒有啟用中的 PRTG 規則')) {
                const link = document.createElement('a');
                link.href = appUrl('/admin/rules');
                link.className = 'ms-1';
                link.textContent = '前往規則維護';
                lastIssueVal.appendChild(link);
            }
            lastIssueRow.classList.remove('d-none');
        } else {
            lastIssueRow.classList.add('d-none');
        }
    }
}

/**
 * 開始時間／已耗時（回饋十七輪批次F-2）：後端 status.startedAt 早就有了，只是畫面上原本
 * 只顯示「執行中」，看不出何時開始、跑了多久。每秒本地計時（不是等輪詢間隔才更新，執行中
 * 輪詢是 3 秒一次，數字跳動會不夠即時），輪詢回來時用 status.startedAt 重設一次校正飄移
 * （分頁背景分頁、系統睡眠都可能讓計時累積誤差）。
 */
const elapsedTicks = new Map();

/**
 * 已耗時計時器：取數排程與 AI 排程各有一個顯示元素，行為完全相同，
 * 因此共用同一份實作，以元素 id 為鍵各自持有自己的輪詢控制代碼。
 */
function startElapsedTicker(startedAt, elementId = 'schedule-elapsed') {
    const el = document.getElementById(elementId);
    if (!el) return;

    const start = new Date(startedAt).getTime();
    // 值本身在 lf-kv 列裡，要顯示／隱藏的是整列（標籤＋值），不是值本身
    (document.getElementById(`${elementId}-row`) ?? el).classList.remove('d-none');

    elapsedTicks.get(elementId)?.stop();
    function tick() {
        const seconds = Math.max(0, Math.floor((Date.now() - start) / 1000));
        el.textContent = `${formatDuration(seconds)}（開始於 ${formatDateTime(startedAt)}）`;
    }
    tick();
    elapsedTicks.set(elementId, pollWhile(tick, 1000));
}

function stopElapsedTicker(elementId = 'schedule-elapsed') {
    elapsedTicks.get(elementId)?.stop();
    elapsedTicks.delete(elementId);
    const el = document.getElementById(elementId);
    (document.getElementById(`${elementId}-row`) ?? el)?.classList.add('d-none');
}

function applyScheduleStatus(status) {
    fetchScheduleRunning = status.isRunning;

    // 立即執行 modal 的提示：手動回填執行中時，這趟的 PRTG 日路徑會先等它（docs/PRTG-SPEC.md §5a）。
    // 看排程狀態的布林而不看回填狀態端點：後者對權限只及部分主機的維護者回 403，提示會永遠不出現（體檢輪）。
    const backfillHint = document.getElementById('run-now-prtg-backfill-hint');
    if (backfillHint) backfillHint.hidden = !status.prtgBackfillWaiting;

    const pausedBadge = document.getElementById('schedule-paused-badge');
    if (pausedBadge) {
        if (status.pausedReason) {
            pausedBadge.textContent = status.pausedReason;
            pausedBadge.classList.remove('d-none');
        } else {
            pausedBadge.classList.add('d-none');
            pausedBadge.textContent = '';
        }
    }

    document.getElementById('schedule-run-state').textContent = status.isRunning
        ? `執行中（${status.triggerText}${status.catchUpDeadline ? `，補跑到 ${formatDateTime(status.catchUpDeadline)} 停止` : status.windowEnd ? `，本趟到 ${formatDateTime(status.windowEnd)} 停止` : ''}）${status.windowNote ? `　${status.windowNote}` : ''}`
        : '閒置';

    if (status.isRunning && status.startedAt) {
        startElapsedTicker(status.startedAt);
    } else {
        stopElapsedTicker();
    }

    renderScheduleProgress(status);

    const messageEl = document.getElementById('schedule-latest-message');
    if (status.isRunning) {
        messageEl.textContent = status.latestMessage ?? '';
        setMessageTone(messageEl, false);
    } else {
        // 閒置時顯示「上次執行到底成不成功」（docs/archive/FEEDBACK-7-PLAN.md）：原本失敗只寫 log，
        // 使用者看到「已開始執行」的 toast 之後就再也沒有回饋，只能翻 log 檔才知道其實炸了。
        renderLastRunOutcome(messageEl, status);
    }

    // 執行中只留「停止執行」，閒置只留「立即執行」——兩顆並排時使用者得自己判斷哪顆有效。
    // 用 d-none 而非 disabled：灰掉的鈕仍佔位，讀起來像「壞了」而不是「現在不適用」。
    if (canMaintainSchedule) {
        const runNowButton = document.getElementById('schedule-run-now');
        const stopButton = document.getElementById('schedule-stop');
        runNowButton?.classList.toggle('d-none', status.isRunning);
        stopButton?.classList.toggle('d-none', !status.canStop);
    }

    const nextTriggerEl = document.getElementById('schedule-next-trigger');
    if (status.scheduleEnabled && status.nextTriggerTime) {
        nextTriggerEl.textContent = formatDateTime(status.nextTriggerTime);
    } else if (!status.scheduleEnabled) {
        nextTriggerEl.textContent = '排程未啟用';
    }

    // 手動執行佔用了排程窗口：手動觸發不受窗口 End 停止，一趟大回填可以吃掉整段窗口，
    // 而畫面上原本只看得到「排程設了卻沒跑」。
    const skippedEl = document.getElementById('schedule-skipped-window');
    if (skippedEl) {
        if (status.skippedScheduleAt) {
            skippedEl.textContent =
                `排程窗口（${formatDateTime(status.skippedScheduleAt)}）已被本次手動執行佔用；結束後若仍在窗口內會立即補跑，否則等下一個窗口。`;
            skippedEl.classList.remove('d-none');
        } else {
            skippedEl.textContent = '';
            skippedEl.classList.add('d-none');
        }
    }

    // 執行完自動刷新總表（docs/archive/FEEDBACK-8-PLAN.md #2）：isRunning 由 true → false 時，
    // 使用者不必手動重新整理才看得到剛跑完的這趟（手動與排程觸發都經過這條輪詢，天然涵蓋兩者）
    if (wasScheduleRunning && !status.isRunning) {
        toast('執行已結束，執行總表已更新', 'info');
        currentSummaryPage = 1;   // 重設回最新頁，讓使用者一眼看到剛跑完的結果
        reloadRuns();
    }
    wasScheduleRunning = status.isRunning;
}

/**
 * 「背景補跑窗口」那一列的唯一出口（設定載入與狀態輪詢共用）。四種狀態各一句：
 * AI 未設定；還不知道（—）；沒有設定任何窗口（寫「未設定」並連到窗口設定，後果與做法由閒置原因那一列說）；有窗口（下一次時間，在窗口內時為「窗口內，隨時可跑」）。
 * 後端在「窗口內」與「沒有任何窗口」兩種情況都把下一次時間回成 null，所以要看 windowConfigured 才分得出來；
 * windowConfigured 沒帶（舊回應）時照「有窗口」處理，不誤報沒設定。
 */
function renderAiWindowState(el, available, nextTriggerTime, windowConfigured) {
    el.replaceChildren();
    if (available === false) {
        el.textContent = 'AI 服務未設定';
    } else if (available === null) {
        el.textContent = '—';   // 還不知道 AI 設定狀態，不落到最樂觀的那句
    } else if (windowConfigured === false) {
        if (canMaintainSchedule) {
            el.append('未設定　');
            const link = document.createElement('a');
            link.href = `${appUrl('/runs')}#settings`;   // bindTabs 只認頁籤名；窗口設定在「設定」頁籤
            link.textContent = '前往設定窗口';
            el.append(link);
        } else {
            el.textContent = '未設定';
        }
    } else if (nextTriggerTime) {
        el.textContent = formatDateTime(nextTriggerTime);
    } else {
        el.textContent = '窗口內，隨時可跑';
    }
}

// AI 排程閒置原因的文案（後端 AiIdleReasons 的字面值）。
// 'disabled' 另有帶件數的既有文案；'no-pending' 不需要說明（待補為 0 本身就講完了）。
// 對照表查無此值時不顯示提示，絕不把裸值印給使用者。
const AI_IDLE_REASON_TEXT = {
    'disabled': 'AI 服務未設定，待補不會被處理；請到「設定 > AI 服務」完成設定。',
    'backfill-pending': '站台啟動後正在校正既有分析資料，完成前 AI 分析不會開始；稍後重新整理即可。',
    'outside-window': '目前不在 AI 執行窗口內，待補會等到下一個窗口才處理。',
    'no-window': '未設定窗口，AI 不會自動執行；請到「AI 分析」設定背景補跑窗口，或按「立即補跑 AI」。',
    'waiting-fetch': '取數執行中，最近兩天的待補要等當日 PRTG 訊號算完才會判讀。',
    'backoff': '上一輪沒有進度，暫停自動重試中（可按「立即補跑 AI」）'
};

/** 沒有維護權限的人看不到設定與「立即補跑」：同一原因改請管理員處理 */
const AI_IDLE_REASON_TEXT_NO_MAINTAIN = {
    'disabled': 'AI 服務未設定，待補不會被處理；請管理員完成 AI 服務設定。',
    'no-window': '未設定窗口，AI 不會自動執行；請管理員設定背景補跑窗口。',
    'backoff': '上一輪沒有進度，暫停自動重試中'
};

// 閒置提示文案：退避中且後端給了 nextRetryAt 時，句尾補「，約 HH:mm 再試」；其餘原樣取對照表
function aiIdleHintText(status) {
    const own = canMaintainSchedule ? null : AI_IDLE_REASON_TEXT_NO_MAINTAIN[status.idleReason];
    const base = own ?? AI_IDLE_REASON_TEXT[status.idleReason] ?? '';
    if (status.idleReason === 'backoff' && status.nextRetryAt) {
        const clock = formatDateTime(status.nextRetryAt).slice(-5);
        if (clock) return `${base}，約 ${clock} 再試`;
    }
    return base;
}

function applyAiScheduleStatus(status) {
    lastAiScheduleStatus = status;
    // idleReason 是即時判定（docs/WEB-SPEC.md §9.10）：AI 設定狀態跟著它走，別的分頁改了設定這張卡不會一半新一半舊
    aiAvailable = status.idleReason !== 'disabled';
    const runStateEl = document.getElementById('schedule-ai-run-state');
    if (runStateEl) {
        runStateEl.textContent = status.isRunning
            ? `執行中（${status.triggerText ?? '手動'}）`
            : '閒置';
    }

    if (status.isRunning && status.startedAt) {
        startElapsedTicker(status.startedAt, 'schedule-ai-elapsed');
    } else {
        stopElapsedTicker('schedule-ai-elapsed');
    }

    const pendingEl = document.getElementById('schedule-ai-pending-total');
    if (pendingEl) {
        if (status.pendingTotal > 0) {
            pendingEl.textContent = `${formatNumber(status.pendingTotal)} 件`;
            pendingEl.classList.add('lf-text-accent');
            pendingEl.classList.remove('text-muted');
        } else {
            // pendingTotal 只數待處理項目；目前批次可能已領走最後一件但尚未完成。
            // 執行中時不可把零待補誤報成整輪工作已完成；AI 未設定或資料校正中時，0 件也不代表做完了。
            pendingEl.textContent = status.isRunning ? '0 件（本次分析尚未結束）'
                : status.idleReason === 'disabled' ? '0 件（AI 服務未設定）'
                : status.idleReason === 'backfill-pending' ? '0 件（資料校正中，稍後再看）'
                : '0 件（已全部完成）';
            pendingEl.classList.remove('lf-text-accent');
            pendingEl.classList.add('text-muted');
        }
    }

    const hintEl = document.getElementById('ai-schedule-disabled-hint');
    if (hintEl) {
        // 閒置時說明「為什麼沒在跑」：只顯示「閒置 + N 件待補」的話，
        // 使用者無從分辨是設定沒開、不在窗口、還是真的沒事做。
        let hint = '';
        // 不以 aiAvailable 為前提：AI 未設定正是 `disabled` 這條原因要說的事。
        // 這兩種原因即使待補 0 件也要說：0 件此時不代表做完了
        if (!status.isRunning && (status.pendingTotal > 0 || ['disabled', 'backfill-pending', 'no-window'].includes(status.idleReason))) {
            hint = aiIdleHintText(status);
        }

        hintEl.textContent = hint;
        hintEl.classList.toggle('d-none', hint === '');
    }

    renderAiScheduleProgress(status);

    const messageEl = document.getElementById('schedule-ai-latest-message');
    if (messageEl) {
        if (status.isRunning) {
            messageEl.textContent = status.latestMessage ?? '';
            setMessageTone(messageEl, false);
        } else {
            renderLastRunOutcome(messageEl, status, 'AI 分析');
        }
    }

    // 同取數卡：執行中只留「停止」，閒置只留兩顆啟動鈕（見 docs/WEB-SPEC.md §9.10）
    // 兩顆啟動鈕的隱藏條件是三個因子的 OR（回饋四十五輪批次A2）：
    //   1) AI 自己執行中　2) 取數排程執行中（按了會被後端 409）　3) AI 服務未設定（按了只會空跑）
    // 取數狀態未知（null）時不算執行中，故用 `=== true`。
    if (canMaintainSchedule) {
        const fetchRunning = fetchScheduleRunning === true;
        // aiAvailable 為 null（還沒問到）時不隱藏：未知不等於未設定
        const hideAiStart = status.isRunning || fetchRunning || aiAvailable === false;
        document.getElementById('schedule-ai-stop')?.classList.toggle('d-none', !status.canStop);
        document.getElementById('schedule-ai-run-now')?.classList.toggle('d-none', hideAiStart);
        document.getElementById('schedule-ai-force-rerun')?.classList.toggle('d-none', hideAiStart);
        renderAiActionsHint(fetchRunning);
    }

    renderAiRerunModal(status);

    const nextTriggerEl = document.getElementById('schedule-ai-next-trigger');
    if (nextTriggerEl) {
        // AI 一律啟用；這一列說的是「積壓什麼時候會被背景消化」。
        // 已在窗口內時後端回 null，代表現在就會跑。
        renderAiWindowState(nextTriggerEl, aiAvailable, status.nextTriggerTime, status.aiWindowConfigured);
    }

    if (wasAiScheduleRunning && !status.isRunning) {
        toast('AI 分析已結束', 'info');
        reloadRuns();
    }
    wasAiScheduleRunning = status.isRunning;
}

/**
 * AI 卡按鈕列的說明（回饋四十五輪批次A2）：兩顆啟動鈕被藏起來時，那一列不能只剩空白——
 * 使用者會以為功能消失。說明元素放在按鈕列容器內，也讓三張卡靠 `.lf-run-actions`
 * 的 `margin-top:auto` 撐出的等高不會因為整列變空而塌掉。
 * 兩條原因互斥、只顯示一條：未設定優先（那是要先解決的前提），其次才是取數執行中。
 */
function renderAiActionsHint(fetchRunning) {
    const el = document.getElementById('schedule-ai-actions-hint');
    if (!el) return;
    const textEl = document.getElementById('schedule-ai-actions-hint-text');
    const linkEl = document.getElementById('schedule-ai-actions-hint-link');

    let text = '';
    let showLink = false;
    if (aiAvailable === false) {
        text = 'AI 服務未設定，請先到系統設定完成設定：';
        showLink = true;
    } else if (fetchRunning) {
        text = '取數執行中，AI 會自動跟隨取數進度判讀；結束後可手動補跑。';
    }

    if (textEl) textEl.textContent = text;
    linkEl?.classList.toggle('d-none', !showLink);
    el.classList.toggle('d-none', text === '');
}

/**
 * 強制重新分析 modal 的即時防護與文案（回饋四十五輪批次A2）。
 * 後端在 AI 已執行中時會先優雅停止當前執行再整批重標重跑；而 modal 開著時狀態輪詢
 * 不會關掉它，於是 3 秒窗口內仍可能按下確認、把別人剛啟動的執行砍掉。
 * 因此：modal 開啟期間偵測到 AI 由「非執行中」變成「執行中」就停用確認鈕，並說明要關閉後重確認。
 * `wasAiScheduleRunning` 在 applyAiScheduleStatus 尾端才更新，這裡讀到的仍是上一輪的值。
 */
function renderAiRerunModal(status) {
    const currentEl = document.getElementById('schedule-ai-rerun-current');
    if (currentEl) {
        // 帶出觸發者：使用者要知道自己會中斷的是誰的執行。AI 沒在跑就不顯示這一句。
        if (status.isRunning) {
            currentEl.textContent =
                `目前由${status.triggerText ?? '手動'}觸發的 AI 執行將被停止後重新開始。`;
            currentEl.classList.remove('d-none');
        } else {
            currentEl.textContent = '';
            currentEl.classList.add('d-none');
        }
    }

    if (aiRerunModalOpen && status.isRunning && !wasAiScheduleRunning) {
        aiRerunModalBlocked = true;
    }

    const blocked = aiRerunModalOpen && aiRerunModalBlocked;
    const confirmBtn = document.getElementById('schedule-ai-rerun-confirm');
    if (confirmBtn) confirmBtn.disabled = blocked;
    document.getElementById('schedule-ai-rerun-blocked')?.classList.toggle('d-none', !blocked);
}

// 取數執行進度軌：本機、NetIQ、PRTG（AI 補寫已拆成獨立排程，進度在 AI 分析狀態卡）。
// 放模組層而非函式內：狀態卡執行中每 3 秒重繪一次，對照表是常數，不必每次重建。
/**
 * PRTG 模組總開關的目前值。完工文字要靠它分辨「沒開」與「開了但沒抓到」，
 * 而那個判斷發生在狀態輪詢裡（每 3 秒一次），不能每次都重打設定 API。
 * **null＝尚未從設定得知**：狀態輪詢與設定查詢是並行發出的，狀態可能先回來。
 * 判斷一律只認明確的 `true`（回饋四十五輪批次A2）：`null` 與 `false` 都視為未啟用。
 * 原本寫成 `=== false` 時，設定還沒回來的空窗期會讓「同步結構與對應」與「開始回填」
 * 被輪詢設成可按，點擊時的第二道檢查也擋不住，請求會真的送出去。
 */
let prtgModuleEnabled = null;
/** PRTG 連線是否已設定（位址＋認證齊備）。立即執行的提醒條件之一。 */
let prtgConnectionConfigured = false;
/** PRTG 取數策略（aggressive | conservative）。立即執行的提醒條件之一。 */
let prtgFetchStrategy = null;


/**
 * 進度條渲染邏輯共用函式（窗口與進度條渲染皆僅維持單一實作）。
 * 執行中且有量化進度（total > 0）畫百分比進度條＋文字；total=0 畫不定進度（有 labelPrefix 則「${labelPrefix}　準備中…」）；非執行中整組隱藏。
 * 若 completed 為 true，畫滿格（100%）、移除條紋動畫，並顯示「已完成」文字。
 */
function updateProgressBar({ wrapEl, barEl, textEl }, isVisible, done, total, labelPrefix, unit = '主機日', customLabel = null, completed = false) {
    if (!isVisible) {
        wrapEl?.classList.add('d-none');
        textEl?.classList.add('d-none');
        return;
    }
    wrapEl?.classList.remove('d-none');
    textEl?.classList.remove('d-none');

    if (completed) {
        const defaultLabel = total > 0
            ? (labelPrefix ? `${labelPrefix}　已完成 ${done} / ${total} ${unit}` : `已完成 ${done} / ${total} ${unit}`)
            : (labelPrefix ? `${labelPrefix}　已完成` : '已完成');
        const label = customLabel || defaultLabel;
        barEl?.classList.remove('progress-bar-striped', 'progress-bar-animated');
        if (barEl) {
            setProgress(barEl, 100);
            barEl.title = label;
        }
        if (textEl) textEl.textContent = label;
        return;
    }

    if (total > 0) {
        const pct = Math.min(100, Math.round((done / total) * 100));
        const label = customLabel || (labelPrefix ? `${labelPrefix}　${done} / ${total} ${unit}` : `${done} / ${total} ${unit}`);
        barEl?.classList.remove('progress-bar-striped', 'progress-bar-animated');
        if (barEl) {
            setProgress(barEl, pct);
            barEl.title = label;
        }
        if (textEl) textEl.textContent = label;
    } else {
        const label = customLabel || (labelPrefix ? `${labelPrefix}　準備中…` : '準備中…');
        barEl?.classList.add('progress-bar-striped', 'progress-bar-animated');
        if (barEl) {
            setProgress(barEl, null);
            barEl.title = label;
        }
        if (textEl) textEl.textContent = label;
    }
}

/** 執行中且有量化進度（total>0）畫百分比進度條＋「階段　x / y 主機日」文字（數字自己會說話，
 * 不只給百分比）；剛啟動／清理階段（total=0）畫不定進度；閒置時整組隱藏。
 * （docs/archive/FEEDBACK-8-PLAN.md #2）
 *
 * （原「子進度」netiq-ai 軌已隨 AI 拆離移除：取數執行不再含 AI 段，
 * AI 補寫進度改在 AI 分析狀態卡自己那條進度條。）
 *
 * 本機進度（回饋十七輪批次E）：本機與 NetIQ 改並行執行後，本機也是獨立一條軌，畫在主進度
 * 之上。與子進度同樣採「有值才顯示」——不像主進度（NetIQ）執行中就無條件顯示「NetIQ 機房分析　準備中…」，
 * 因為 NetiqHosts 範圍（僅指定 NetIQ 主機）時本機根本不會執行，不該一直顯示一條空的
 * 「本機分析　準備中…」軌。 */
function renderScheduleProgress(status) {
    const localWrap = document.getElementById('schedule-local-progress-wrap');
    const localBar = document.getElementById('schedule-local-progress-bar');
    const localText = document.getElementById('schedule-local-progress-text');
    const wrap = document.getElementById('schedule-progress-wrap');
    const bar = document.getElementById('schedule-progress-bar');
    const text = document.getElementById('schedule-progress-text');
    const prtgWrap = document.getElementById('schedule-prtg-progress-wrap');
    const prtgBar = document.getElementById('schedule-prtg-progress-bar');
    const prtgText = document.getElementById('schedule-prtg-progress-text');

    updateProgressBar(
        { wrapEl: localWrap, barEl: localBar, textEl: localText },
        status.isRunning && (!!status.localProgressPhase || !!status.localCompleted),
        status.localProgressDone,
        status.localProgressTotal,
        PROGRESS_PHASE_LABEL[status.localProgressPhase] ?? (status.localProgressPhase || '本機分析'),
        PROGRESS_PHASE_UNIT[status.localProgressPhase] ?? '主機日',
        null,
        status.localCompleted
    );

    updateProgressBar(
        { wrapEl: wrap, barEl: bar, textEl: text },
        status.isRunning && (!!status.progressPhase || !!status.netiqCompleted),
        status.progressDone,
        status.progressTotal,
        PROGRESS_PHASE_LABEL[status.progressPhase] ?? (status.progressPhase || 'NetIQ 機房分析'),
        PROGRESS_PHASE_UNIT[status.progressPhase] ?? '主機日',
        null,
        status.netiqCompleted
    );

    let prtgPhaseLabel = PROGRESS_PHASE_LABEL[status.prtgProgressPhase] ?? (status.prtgProgressPhase || 'PRTG 擷取');
    if (status.prtgDayCount > 1 && status.prtgDayIndex > 0) {
        prtgPhaseLabel += `（第 ${status.prtgDayIndex}／${status.prtgDayCount} 天）`;
    }

    let prtgCustomLabel = status.isRunning ? prtgPauseLabel(status) : null;
    if (prtgCustomLabel) {
        // 暫停或停損優先：這時進度數字不動，使用者要知道的是「為什麼不動」
    } else if (!status.prtgCompleted && status.prtgProgressPhase === 'prtg-triggered' && status.prtgProgressTotal === 0 && status.prtgProgressDone > 0) {
        prtgCustomLabel = `${prtgPhaseLabel}　已取 ${status.prtgProgressDone} 個 sensor（等待分析結果）`;
    } else if (status.prtgCompleted) {
        // prtg-done(0,0) 會保留前一階段的進度；那可能是「同步 20 台中的 20 台」，
        // 不能把它解讀成「取了 20 個 sensor」。數值結果應讀執行詳情。
        if (prtgModuleEnabled !== true) {
            prtgCustomLabel = 'PRTG 擷取　未啟用';
        } else if (prtgFetchStrategy === 'conservative') {
            prtgCustomLabel = 'PRTG 擷取　已完成；保守策略的數值由快照累積，歷史數值請用回填';
        } else {
            prtgCustomLabel = 'PRTG 擷取　已完成；實際數值筆數與感測器數請看執行詳情';
        }
    }

    updateProgressBar(
        { wrapEl: prtgWrap, barEl: prtgBar, textEl: prtgText },
        status.isRunning && (!!status.prtgProgressPhase || !!status.prtgCompleted),
        status.prtgProgressDone,
        status.prtgProgressTotal,
        prtgPhaseLabel,
        PROGRESS_PHASE_UNIT[status.prtgProgressPhase] ?? 'sensor',
        prtgCustomLabel,
        status.prtgCompleted
    );
}

// ── PRTG 卡：模組狀態與結構同步摘要（回饋第 40 輪批次A）────────────────

let prtgSyncTimer = null;

/**
 * 「尚未同步」與「同步到 0 筆」是兩件事，文案必須分得出來——
 * 前者要引導使用者去按同步，後者代表按過了但 PRTG 上沒有對得上的裝置。
 */
function renderPrtgSyncSummary(status) {
    const el = document.getElementById('prtg-sync-summary');
    if (!el) return;

    if (status.isRunning) {
        el.textContent = '同步中…';
        return;
    }

    if (!status.lastCompletedAt) {
        el.textContent = '尚未同步';
        return;
    }

    if (!status.lastSuccess) {
        el.textContent = `${formatDateTime(status.lastCompletedAt)} 未成功`;
        return;
    }

    const sourceLabel = status.lastSource === 'nightly' ? '（夜間取數）' : '（手動）';
    // 時間與對應數各成一段：窄卡片換行時整段換到下一行，不會把「台」單獨擠到第二行
    const when = document.createElement('span');
    when.className = 'lf-kv__part';
    when.textContent = `${formatDateTime(status.lastCompletedAt)}${sourceLabel}`;
    const mapped = document.createElement('span');
    mapped.className = 'lf-kv__part';
    mapped.textContent = prtgHostMapSummary(status);
    el.replaceChildren(when, mapped);
}

async function refreshPrtgSyncStatus(options) {
    const background = options?.background === true;   // 簽章不用解構：測試以第一個大括號擷取函式主體
    if (!canMaintainSchedule) {
        // 端點需要 Maintain：不送請求（否則每次輪詢都被拒並寫一筆被拒稽核）
        const summaryEl = document.getElementById('prtg-sync-summary');
        if (summaryEl) summaryEl.textContent = NEEDS_MAINTAIN_TEXT;
        return;
    }
    try {
        const status = await api.get('/api/admin/settings/prtg-structure-sync/status', { silent: true, background });
        renderPrtgSyncSummary(status);

        // 停止鈕只在真的有東西可停時出現：沒有執行中時後端一律回 409。
        // 這裡會動 d-none，而 data-maintain-only 的隱藏也是靠 d-none——沒有 Maintain 時
        // 不能碰它，否則輪詢會把唯讀使用者看不到的停止鈕重新露出來。
        const cancelBtn = document.getElementById('prtg-sync-cancel');
        if (cancelBtn && canMaintainSchedule) {
            cancelBtn.classList.toggle('d-none', !status.isRunning);
            if (!status.isRunning) cancelBtn.disabled = false;
        }

        if (status.isRunning) {
            if (!prtgSyncTimer) prtgSyncTimer = pollWhile(() => refreshPrtgSyncStatus({ background: true }), 3000);
        } else if (prtgSyncTimer) {
            prtgSyncTimer.stop();
            prtgSyncTimer = null;
        }
    } catch {
        // 失敗時不干擾整體頁面
    }
}

function bindPrtgSync() {
    const cancelBtn = document.getElementById('prtg-sync-cancel');
    cancelBtn?.addEventListener('click', async () => {
        const restore = withBusy(cancelBtn, '停止中');
        try {
            await api.post('/api/admin/settings/prtg-structure-sync/cancel', {});
            toast('已送出停止要求，進行中的查詢會被中斷', 'success');
            await refreshPrtgSyncStatus();
        } catch {
            // 錯誤已由 api.js 顯示
        } finally {
            restore();
        }
    });
}

/** PRTG 模組總開關的狀態文字：關閉時整條路徑短路，畫面要說得出來。 */
function renderPrtgModuleState(enabled, scope, strategy = prtgFetchStrategy, credentialState = null) {
    prtgModuleEnabled = enabled;
    const el = document.getElementById('prtg-module-state');
    if (el) {
        // 啟用時把生效範圍一起說出來——「已啟用」三個字看不出夜間到底會抓哪些主機；
        // 憑證解不開時改說憑證問題（夜間會因此略過 PRTG，不能讓卡片只寫「已啟用」）
        el.textContent = prtgModuleStateText(enabled, scope, strategy, credentialState);
        el.classList.toggle('text-muted', !enabled);
    }

    // 未啟用時指路
    document.getElementById('prtg-disabled-hint')?.classList.toggle('d-none', enabled === true);
    // 已啟用但憑證解不開：指到 PRTG 維護頁「連線」頁籤重新輸入
    document.getElementById('prtg-credential-hint')?.classList.toggle('d-none', !(enabled === true && credentialState === 'undecryptable'));
}

function renderAiScheduleProgress(status) {
    const wrap = document.getElementById('schedule-ai-progress-wrap');
    const bar = document.getElementById('schedule-ai-progress-bar');
    const text = document.getElementById('schedule-ai-progress-text');

    updateProgressBar(
        { wrapEl: wrap, barEl: bar, textEl: text },
        status.isRunning,
        status.progressDone,
        status.progressTotal,
        'AI 分析',
        status.unitText ?? '件'
    );
}

/**
 * 閒置時的「上次執行結果」（docs/archive/FEEDBACK-7-PLAN.md）：站台重啟後 lastRunEndedAt 為 null，
 * 顯示「—」即可。此處回報主程序是否正常結束；各來源、AI 與後續工作是否完整由執行總表判斷。
 * 使用者手動取消不算失敗（AnalysisOrchestrator 把取消也回報成 Success=false，
 * FailureMessage="使用者取消"），這裡特判成中性語氣，不用紅字嚇人。
 */
function setMessageTone(messageEl, failed) {
    messageEl.classList.toggle('lf-text-alert', failed);
    messageEl.classList.toggle('lf-text-meta', !failed);
}

function renderLastRunOutcome(messageEl, status, operation = '主程序') {
    const endedAt = status.lastRunEndedAt ?? status.completedAt;
    if (!endedAt) {
        messageEl.textContent = status.latestMessage ?? '';
        setMessageTone(messageEl, false);
        return;
    }

    const when = formatDateTime(endedAt);
    if (status.lastRunSuccess === true) {
        const trigger = status.lastRunTriggerText ? `${status.lastRunTriggerText}，` : '';
        const text = `上次${operation}：正常結束（${trigger}${when}）`;
        // 輪詢每幾秒重畫一次：同一句已經在畫面上就不換掉，開著的 ? 才不會被收走
        if (!(messageEl.querySelector('.lf-help') && messageEl.textContent === text)) {
            messageEl.replaceChildren(text, helpIcon('正常結束不代表 PRTG 與 AI 待補都做完', '正常結束'));
        }
        setMessageTone(messageEl, false);
    } else if (status.lastRunSuccess == null) {
        messageEl.textContent = `上次${operation}：結果未知（${when}）；請看執行總表核對。`;
        setMessageTone(messageEl, false);
    } else if (status.lastRunMessage === '使用者取消' || status.lastRunMessage === '執行已停止（優雅停止）。') {
        const trigger = status.lastRunTriggerText ? `（${status.lastRunTriggerText}，${when}）` : `（${when}）`;
        messageEl.textContent = `上次${operation}：已停止${trigger}`;
        setMessageTone(messageEl, false);
    } else {
        const trigger = status.lastRunTriggerText ? `（${status.lastRunTriggerText}，${when}）` : `（${when}）`;
        messageEl.textContent = `上次${operation}：失敗${trigger}— ${status.lastRunMessage ?? ''}`;
        setMessageTone(messageEl, true);
    }
}

document.getElementById('schedule-stop')?.addEventListener('click', async () => {
    const confirmed = await confirmAction({
        title: '停止執行',
        message: '將優雅停止目前進行中的分析（停在主機日邊界，已完成的部分保留，不會產生殘缺紀錄）。要繼續嗎？',
        confirmText: '停止',
        confirmVariant: 'danger'
    });
    if (!confirmed) return;

    // 防連點（回饋四十五輪批次A2）：第二下會打到已無執行中的後端而吐紅字
    const stopBtn = document.getElementById('schedule-stop');
    const restore = withBusy(stopBtn, '停止中');
    try {
        await api.post('/api/admin/schedule/cancel', {});
        toast('已送出停止要求', 'success');
        await refreshScheduleStatus();
    } catch {
        // 錯誤已由 api.js 顯示
    } finally {
        restore();
    }
});

document.getElementById('schedule-ai-run-now')?.addEventListener('click', async () => {
    const btn = document.getElementById('schedule-ai-run-now');
    const restore = withBusy(btn, '啟動中');
    try {
        const result = await api.post('/api/admin/schedule/ai-run', { forceRerun: false });
        toast(result.message, result.started ? 'success' : 'warning');
        await refreshScheduleStatus();
    } catch {
        // 錯誤已由 api.js 顯示
    } finally {
        restore();
    }
});

document.getElementById('schedule-ai-stop')?.addEventListener('click', async () => {
    const confirmed = await confirmAction({
        title: '停止 AI 分析',
        message: '將優雅停止目前進行中的 AI 分析（停在單筆邊界，已完成的部分保留）。要繼續嗎？',
        confirmText: '停止',
        confirmVariant: 'danger'
    });
    if (!confirmed) return;

    // 防連點（回饋四十五輪批次A2）：同取數卡的停止鈕
    const aiStopBtn = document.getElementById('schedule-ai-stop');
    const restore = withBusy(aiStopBtn, '停止中');
    try {
        await api.post('/api/admin/schedule/ai-cancel', {});
        toast('已送出停止 AI 分析要求', 'success');
        await refreshScheduleStatus();
    } catch {
        // 錯誤已由 api.js 顯示
    } finally {
        restore();
    }
});

document.getElementById('schedule-ai-force-rerun')?.addEventListener('click', () => {
    aiRerunModal?.show();
});

document.getElementById('schedule-ai-rerun-confirm')?.addEventListener('click', async () => {
    const confirmBtn = document.getElementById('schedule-ai-rerun-confirm');
    const rerunElement = document.getElementById('schedule-ai-rerun-modal');
    const restore = withBusy(confirmBtn, '啟動中', rerunElement);
    const sameOpening = holdOpening(rerunElement);
    try {
        const result = await api.post('/api/admin/schedule/ai-run', { forceRerun: true }, { silent: true });
        toast(result.message, result.started ? 'success' : 'warning');
        if (sameOpening()) aiRerunModal.hide();
        await refreshScheduleStatus();
    } catch (error) {
        reportSaveFailure(error, sameOpening, 'AI 重新分析', { form: false });
    } finally {
        sameOpening.done();
        restore();
    }
});

// ── 立即執行（docs/archive/WEB-SCHEDULER-PLAN.md §1.4.4，「host」範圍另放在主機詳情頁）──────

let runNowPreviewDebounce = null;
let runNowAiDisabled = null;
/** 執行總表「補跑這些主機」帶入的主機名單（scope=hosts 時送出）；一般的立即執行為空 */
let runNowHostNames = [];

const RERUN_MODE_CONFIG = {
    None: {
        label: '只補跑失敗或未執行（預設）',
        rebuilds: '缺漏或失敗日',
        keeps: '已有的成功結果與處理結論',
        variant: null,
        consequence: ''
    },
    Unhandled: {
        label: '重新分析未處理的日子',
        rebuilds: '未處理日的分析、AI 判讀與深度分析',
        keeps: '指派、處理過或改過整天狀態的日子。只因靜音而顯示已處理的日子，仍會重算。',
        variant: 'warning',
        consequence: '將刪除選定日子中「沒有指派、處理或改過整天狀態」的既有分析結果（含 AI 判讀與深度分析）並以目前的規則重新產生。來源已無資料的日子會保留原結果。'
    },
    UnhandledAndAssigned: {
        label: '重新分析未處理與處理中的日子',
        rebuilds: '未處理與處理中日的分析結果',
        keeps: '有問題或整天已結案的日子、處理結論。只因靜音而顯示已處理的日子，仍會重算。',
        variant: 'warning',
        consequence: '除了未處理的日子，處理中、且當天還沒有問題結案的日子也會被刪除並重新分析。處理結論本身不會被刪除，同一個問題會自動接回。'
    },
    All: {
        label: '全部重新分析（含已處理完的）',
        rebuilds: '所有選定日的分析結果',
        keeps: '處理結論；問題不再出現時原紀錄可能失去對應',
        variant: 'danger',
        consequence: '已處理完成的日子也會被刪除重建：這些日子的既有分析結果（含 AI 判讀與深度分析）會被刪除，並以目前的規則重新產生。處理結論本身不會被刪除，同一個問題會自動接回；若新規則不再產生該問題，舊的處理紀錄會留在歷史中，不再接到問題。'
    }
};

/** 重新分析會刪除重建的起訖日（來自預覽），一邊一行；還沒讀到為空陣列 */
let runNowRerunRange = [];
const runNowPreviewGuard = createSeqGuard();

function rerunRangeLines(result) {
    const short = date => date.slice(5).replace('-', '/');
    const line = (name, from, days) => from
        ? `${name}：${from === result.rerunTo ? short(from) : `${short(from)}～${short(result.rerunTo)}`}（${days} 天）`
        : null;
    return [line('NetIQ 主機', result.rerunFrom, result.rerunDays), line('本機', result.localRerunFrom, result.localRerunDays)]
        .filter(Boolean);
}

function updateRerunModeUI() {
    const rerunMode = document.getElementById('run-now-rerun-mode')?.value || 'None';
    const warningEl = document.getElementById('run-now-rerun-warning');
    const config = RERUN_MODE_CONFIG[rerunMode];
    const rebuildsEl = document.getElementById('run-now-rerun-rebuilds');
    const keepsEl = document.getElementById('run-now-rerun-keeps');
    if (rebuildsEl) rebuildsEl.textContent = config?.rebuilds ?? '';
    if (keepsEl) keepsEl.textContent = config?.keeps ?? '';

    // 重新分析會刪資料：送出鈕換成危險樣式並寫明動作
    const submit = document.getElementById('run-now-submit');
    const deletes = rerunMode !== 'None';
    if (submit) {
        submit.textContent = deletes ? '刪除並重新分析' : '開始執行';
        submit.classList.toggle('btn-danger', deletes);
        submit.classList.toggle('btn-primary', !deletes);
    }

    if (!config || rerunMode === 'None') {
        reveal(warningEl, false);
    } else {
        if (warningEl) {
            const range = runNowRerunRange.length ? ['會刪除並重新分析：', ...runNowRerunRange] : [];
            warningEl.replaceChildren(statusNote(config.variant === 'danger' ? 'error' : 'warning', [...range, config.consequence]));
            reveal(warningEl, true);
        }
    }
}

function updateRunNowAiDisabledHint() {
    const hint = document.getElementById('run-now-ai-disabled-hint');
    if (!hint) return;
    const rerunMode = document.getElementById('run-now-rerun-mode')?.value || 'None';
    const show = runNowAiDisabled === true && rerunMode === 'None';
    hint.textContent = show ? 'AI 未設定，此模式僅補跑失敗或未執行項目。' : '';
    hint.hidden = !show;
}

document.getElementById('schedule-run-now')?.addEventListener('click', () => {
    document.getElementById('run-now-form').reset();
    runNowHostNames = [];
    runNowRerunRange = [];
    document.getElementById('run-now-scope-hosts-row').classList.add('d-none');
    document.getElementById('run-now-scope-all').checked = true;
    reveal(document.getElementById('run-now-segment-field'), false);
    updateRerunModeUI();
    updateRunNowPreview();
    refreshScheduleStatus();
    runNowModal.show();
});

for (const radio of document.querySelectorAll('input[name="run-now-scope"]')) {
    radio.addEventListener('change', () => {
        reveal(document.getElementById('run-now-segment-field'), radio.value === 'segment');
        updateRunNowPreview();
    });
}

document.getElementById('run-now-segment').addEventListener('input', () => {
    clearTimeout(runNowPreviewDebounce);
    runNowPreviewDebounce = setTimeout(updateRunNowPreview, 400);
});

document.getElementById('run-now-backfill')?.addEventListener('input', () => {
    clearTimeout(runNowPreviewDebounce);
    runNowPreviewDebounce = setTimeout(updateRunNowPreview, 400);
});

document.getElementById('run-now-rerun-mode')?.addEventListener('change', () => {
    updateRerunModeUI();
    updateRunNowPreview();
});

/** 回傳這次讀到的起訖日（送出前以它為準）；讀取失敗回 null */
async function updateRunNowPreview() {
    const seq = runNowPreviewGuard.next();
    const scope = document.querySelector('input[name="run-now-scope"]:checked').value;
    const segment = document.getElementById('run-now-segment').value.trim();
    const rerunMode = document.getElementById('run-now-rerun-mode')?.value || 'None';
    const onlyMissingOrFailed = rerunMode === 'None';
    const backfillDays = document.getElementById('run-now-backfill')?.value;
    const previewEl = document.getElementById('run-now-preview');
    // Keep the hint synchronized even when the segment is empty and preview returns early.
    updateRunNowAiDisabledHint();

    if (scope === 'segment' && !segment) {
        previewEl.textContent = '請輸入要執行的網段（如 192.168.0 或 192.168.0.0/24）。';
        previewEl.className = 'alert alert-secondary py-2 px-3 mb-0';
        // 上一個範圍的起訖日不能留著
        runNowRerunRange = [];
        updateRerunModeUI();
        return [];
    }

    const params = new URLSearchParams({ scope });
    if (scope === 'segment') params.set('segment', segment);
    if (scope === 'hosts') for (const name of runNowHostNames) params.append('hostNames', name);
    if (onlyMissingOrFailed) params.set('onlyMissingOrFailed', 'true');
    if (backfillDays) params.set('backfillDays', backfillDays);

    try {
        const result = await api.get(`/api/admin/schedule/run-preview?${params}`, { silent: true });
        const range = rerunRangeLines(result);
        // 較早送出的預覽晚到：不能蓋掉目前選項的台數與日期
        if (!runNowPreviewGuard.isCurrent(seq)) return range;
        const heavy = result.hostCount >= 50;
        const suffix = onlyMissingOrFailed ? '待補跑或未執行。' : '符合條件。';
        const text = heavy
            ? `目前有 ${result.hostCount} 台主機${suffix.replace('。', '，')}數量較多——請留意白天對 Sentinel 的查詢負載，` +
              '必要時改用網段範圍縮小。'
            : `目前有 ${result.hostCount} 台主機${suffix}`;
        previewEl.textContent = text;
        previewEl.className = heavy ? 'alert alert-warning py-2 px-3 mb-0' : 'alert alert-secondary py-2 px-3 mb-0';

        runNowAiDisabled = result.aiDisabled === true;
        updateRunNowAiDisabledHint();
        runNowRerunRange = range;
        updateRerunModeUI();
        return range;
    } catch (err) {
        if (!runNowPreviewGuard.isCurrent(seq)) return null;
        runNowRerunRange = [];
        updateRerunModeUI();
        previewEl.textContent = err?.message || '無法預覽，請確認網段格式。';
        previewEl.className = 'alert alert-danger py-2 px-3 mb-0';
        return null;
    }
}

document.getElementById('run-now-form').addEventListener('submit', async event => {
    event.preventDefault();

    const scope = document.querySelector('input[name="run-now-scope"]:checked').value;
    const segment = document.getElementById('run-now-segment').value.trim();
    const backfillDays = document.getElementById('run-now-backfill').value;
    const rerunMode = document.getElementById('run-now-rerun-mode')?.value || 'None';
    const onlyMissingOrFailed = rerunMode === 'None';
    // 回望天數是缺漏補跑與重新分析共用的單一欄位（回饋三十四輪 C）：留空＝沿用設定天數
    const days = backfillDays.trim() === '' ? null : Number(backfillDays);
    if (days !== null && (!Number.isFinite(days) || days < 1)) {
        toast('回望天數必須是大於等於 1 的整數。', 'warning');
        return;
    }
    if (scope === 'segment' && !segment) {
        updateRunNowPreview();   // 預覽列寫著要輸入什麼
        document.getElementById('run-now-segment').focus();
        return;
    }

    // 還沒送出：等待中關掉要照常詢問，回來後視窗已經不是這一次就不再往下做
    const runNowElement = document.getElementById('run-now-modal');
    const opened = holdOpening(runNowElement, { sending: false });
    const abandoned = () => {
        if (opened()) return false;
        toast('沒有立即執行：還沒送出，視窗就關掉了', 'warning', 0);
        return true;
    };

    // 按送出之前再取一次起訖日：天數剛改完、預覽還在延遲中，畫面上的可能是舊的。讀不到就不送出（原因寫在預覽列）
    let range = [];
    if (rerunMode !== 'None') {
        clearTimeout(runNowPreviewDebounce);
        const restorePreview = withBusy(document.getElementById('run-now-submit'), '讀取中', document.getElementById('run-now-modal'));
        try {
            range = await updateRunNowPreview();
        } finally {
            restorePreview();
        }
        if (abandoned() || range === null) return;
    }

    if (rerunMode === 'UnhandledAndAssigned' || rerunMode === 'All') {
        const config = RERUN_MODE_CONFIG[rerunMode];
        const daysText = days !== null ? `${days} 天` : '沿用設定天數';
        const confirmed = await confirmAction({
            title: '確認重新分析',
            message: [`模式：${config.label}`, `回望天數：${daysText}`, ...range, '', config.consequence].join('\n'),
            confirmText: '確定重新分析',
            // 三種範圍都會刪除既有分析結果：確認鈕一律是危險樣式，輕重差別由上方提示框的顏色表達
            confirmVariant: 'danger'
        });
        if (!confirmed) return;
    }

    // 「連線填好了卻忘了開擷取」是最常見的踩雷，執行前提醒一次。
    // 完全沒設定 PRTG 的站台不提醒——每次手動執行都被問一次只會讓人麻痺。
    if (prtgModuleEnabled !== true && prtgConnectionConfigured) {
        const goOn = await confirmAction({
            title: 'PRTG 尚未啟用',
            message: '這次執行不會做 PRTG 擷取（連線已設定，但擷取未啟用）。\n'
                + '要啟用請到 PRTG 維護頁「擷取參數」勾選「啟用 PRTG 擷取」並儲存。\n\n仍要開始執行嗎？',
            confirmText: '仍要開始',
            confirmVariant: 'primary'
        });
        if (!goOn) return;
    }

    // 一併補齊 PRTG 逐小時數值：只有保守策略才問（激進本來就逐顆取），勾選結果隨請求送出，
    // 後端在同一趟結束前接續回填（回填若等這趟結束後另開，會被「取數執行中」擋下）
    let includePrtgValues = false;
    if (prtgModuleEnabled === true && days !== null && days > 1) {
        if (prtgFetchStrategy === 'aggressive') {
            if (scope === 'all') {
                const confirmed = await confirmAction({
                    title: 'PRTG 將逐日查詢歷史值',
                    message: `PRTG 採激進策略：這次會對 ${days} 天的觸發主機逐顆查詢歷史值，可能耗時數小時並明顯增加 PRTG 負載。\n可先縮小回望天數，或到 PRTG 維護頁「擷取參數」改為保守策略。\n\n仍要開始執行嗎？`,
                    confirmText: '仍要開始',
                    confirmVariant: 'primary'
                });
                if (!confirmed) return;
            }
        } else {
            const answer = await confirmRunWithPrtgValues(days, scope === 'segment' ? segment : null);
            if (!answer.confirmed) return;
            includePrtgValues = answer.includePrtgValues;
        }
    }

    if (abandoned()) return;
    const submitButton = document.getElementById('run-now-submit');
    const restore = withBusy(submitButton, '送出中', runNowElement);
    const sameOpening = holdOpening(runNowElement);
    try {
        const result = await api.post('/api/admin/schedule/run', {
            scope,
            segment: scope === 'segment' ? segment : null,
            hostNames: scope === 'hosts' ? runNowHostNames : null,
            backfillDays: days,
            onlyMissingOrFailed,
            rerunMode,
            includePrtgValues
        }, { silent: true });
        toast(result.message, result.started ? 'success' : 'warning');
        if (result.started) {
            if (sameOpening()) runNowModal.hide();
            await refreshScheduleStatus();
        }
    } catch (error) {
        reportSaveFailure(error, sameOpening, '立即執行', { form: false });
    } finally {
        sameOpening.done();
        restore();
    }
});

/**
 * 保守策略的立即執行確認框：多一個預設勾選的「一併補齊這 N 天的 PRTG 逐小時數值」。
 * confirmAction 不支援內嵌核取方塊（簽章不動），改用 showDetailModal 自組。
 * 估算取不到時只顯示不帶數字的勾選文字。
 * @param {number} days 回望天數
 * @param {string|null} segment 網段範圍（null＝全部主機）；估算只算那些主機
 * @returns {Promise<{confirmed: boolean, includePrtgValues: boolean}>}
 */
function confirmRunWithPrtgValues(days, segment) {
    return new Promise(resolve => {
        const body = document.createElement('div');
        const message = document.createElement('p');
        message.className = 'lf-pre-line';
        message.textContent = `PRTG 會補齊這 ${days} 天的狀態變更與規則評估，讓重跑的日子也帶到 PRTG 訊號。\n\n仍要開始執行嗎？`;

        const check = document.createElement('div');
        check.className = 'form-check mb-0';
        const input = document.createElement('input');
        input.type = 'checkbox';
        input.className = 'form-check-input';
        input.id = 'run-now-include-prtg-values';
        input.checked = true;
        const label = document.createElement('label');
        label.className = 'form-check-label';
        label.htmlFor = input.id;
        const baseText = `一併補齊這 ${days} 天的 PRTG 逐小時數值`;
        label.textContent = `${baseText}（估算中…）`;
        check.append(input, label);
        body.append(message, check);

        let confirmed = false;
        let modal = null;
        const okButton = button('仍要開始', {
            variant: 'primary',
            size: null,
            onClick: () => {
                confirmed = true;
                modal.close();
            }
        });
        // 估算回來前先停用「仍要開始」：查詢量大時勾選要改成預設不勾，太早按會用到預設的勾選
        okButton.disabled = true;
        modal = showDetailModal({
            title: 'PRTG 回望範圍',
            body,
            size: 'modal-dialog-centered',
            actions: [okButton],
            onClose: () => resolve({ confirmed, includePrtgValues: confirmed && input.checked })
        });
        modal.element.dataset.lfGuard = 'off';   // 只有一個執行選項，沒有要保存的內容

        const params = new URLSearchParams({ days: String(days) });
        if (segment) params.set('segment', segment);
        api.get(`/api/admin/settings/prtg-estimate?${params}`, { silent: true, timeoutMs: 15000 })
            .then(estimate => {
                okButton.disabled = false;
                label.textContent = baseText;
                if (!estimate || !Number.isFinite(estimate.queries)) return;
                if (estimate.blockedReason || estimate.sensors === 0) {
                    input.checked = false;
                    input.disabled = true;
                    label.textContent = estimate.blockedReason
                        ? `${baseText}（無法補：${estimate.blockedReason}）`
                        : `${baseText}（沒有可補的 sensor：尚無已對應主機或白名單 sensor）`;
                    return;
                }
                // 保守策略補的是全部已對應主機；量大時預設不勾，讓使用者看過估算再主動勾
                const minutesText = estimate.minutes > 0 ? `，至少約 ${formatNumber(estimate.minutes)} 分鐘` : '';
                label.textContent = `${baseText}（全部已對應主機 ${formatNumber(estimate.hosts)} 台、`
                    + `sensor ${formatNumber(estimate.sensors)} 顆、約 ${formatNumber(estimate.queries)} 次查詢${minutesText}）`;
                if (estimate.large) input.checked = false;
            })
            .catch(() => {
                okButton.disabled = false;
                label.textContent = baseText;
                // 取不到估算就不顯示數字，勾選照常可用
            });
    });
}

// ── PRTG 擷取開關與歷史回填 ─────────────────────────────────────────────────


let prtgBackfillPollTimer = null;
let prtgBackfillCancelTarget = null;

function renderPrtgBackfillStatus(status) {
    const statusEl = document.getElementById('prtg-backfill-status');
    const wrapEl = document.getElementById('prtg-backfill-progress-wrap');
    const barEl = document.getElementById('prtg-backfill-progress-bar');
    const textEl = document.getElementById('prtg-backfill-progress-text');

    if (!statusEl) return;

    // Capture only the authorized identity shown by this poll. A selected run requires its exact ID.
    prtgBackfillCancelTarget = status.isRunning && typeof status.runId === 'string' && status.runId.trim() &&
        ['full', 'tail', 'selected'].includes(status.runKind)
        ? { runId: status.runId, runKind: status.runKind } : null;

    const dateStr = status.currentDate ? String(status.currentDate).slice(0, 10) : '';
    // daysDone 是「已完成」天數，正在處理的是第 daysDone + 1 天
    const currentDayNo = Math.min(status.daysDone + 1, status.daysTotal || 0);
    const dayLabel = dateStr
        ? `第 ${currentDayNo} / ${status.daysTotal} 天（${dateStr}）：sensor ${status.sensorsDone} / ${status.sensorsTotal}`
        : `已完成 ${status.daysDone} / ${status.daysTotal} 天`;
    // 逐裝置查狀態變更在逐日之前、可能要好幾分鐘：這段不顯示進度，畫面會一直停在 sensor 0 / 0
    // stateChangesRead／stateChangesTotal 是「已完成台數／總台數」
    let label = status.daysTotal > 0 ? dayLabel : null;
    if (status.readingStateChanges) {
        const done = status.stateChangesRead || 0;
        const total = status.stateChangesTotal || 0;
        label = total > 0
            ? `讀取狀態變更：${formatNumber(done)} / ${formatNumber(total)} 台`
            : `讀取狀態變更：${formatNumber(done)} 台`;
    }

    updateProgressBar(
        { wrapEl, barEl, textEl },
        status.isRunning,
        status.daysDone,
        status.daysTotal,
        null,
        '天',
        label
    );

    // 停止鈕只在真的有東西可停時出現：沒有執行中時後端一律回 409。
    // 這裡會動 d-none，而 data-maintain-only 的隱藏也是靠 d-none——沒有 Maintain 時
    // 不能碰它，否則輪詢會把唯讀使用者看不到的停止鈕重新露出來。
    const cancelBtn = document.getElementById('prtg-backfill-cancel');
    if (cancelBtn && canMaintainSchedule) {
        cancelBtn.classList.toggle('d-none', !prtgBackfillCancelTarget);
        if (!status.isRunning) cancelBtn.disabled = false;
    }

    if (status.isRunning) {
        setSpinnerText(statusEl, `回填中…${elapsedSinceText(status.startedAt)}${status.latestMessage ? ' ' + status.latestMessage : ''}`);
        return;
    }

    if (!status.completedAt) {
        // 從未回填過：空白會讓人以為欄位壞了，「—」又說不出是「沒做過」還是「取不到」
        statusEl.textContent = '尚未回填';
        return;
    }
    if (status.cancelled) {
        statusEl.textContent = `上次執行：${formatDateTime(status.completedAt)} ■ 已停止`;
        return;
    }
    statusEl.textContent = `上次執行：${formatDateTime(status.completedAt)} ` +
        (status.success ? '✓ 完成（可至 PRTG 維護頁查看鏡像狀態）' : '✗ 執行中發生錯誤');
}

async function refreshPrtgBackfillStatus(options) {
    const background = options?.background === true;   // 簽章不用解構：測試以第一個大括號擷取函式主體
    if (!canMaintainSchedule) {
        // 端點需要 Maintain：不送請求（否則每次輪詢都被拒並寫一筆被拒稽核）
        const statusEl = document.getElementById('prtg-backfill-status');
        if (statusEl) statusEl.textContent = NEEDS_MAINTAIN_TEXT;
        return;
    }
    let status;
    try {
        status = await api.get('/api/admin/settings/prtg-backfill/status', { silent: true, background });
    } catch {
        return;
    }
    renderPrtgBackfillStatus(status);

    if (status.isRunning && !prtgBackfillPollTimer) {
        prtgBackfillPollTimer = pollWhile(async () => {
            const latest = await api.get('/api/admin/settings/prtg-backfill/status', { silent: true, background: true }).catch(() => null);
            if (!latest) return;
            renderPrtgBackfillStatus(latest);
            if (!latest.isRunning) {
                prtgBackfillPollTimer.stop();
                prtgBackfillPollTimer = null;
                return false;
            }
        }, 2000);
    }
}

function bindPrtgBackfill() {
    const cancelBtn = document.getElementById('prtg-backfill-cancel');
    cancelBtn?.addEventListener('click', async () => {
        const target = prtgBackfillCancelTarget;
        if (!target) return;
        const restore = withBusy(cancelBtn, '停止中');
        try {
            // Full/tail use the generic contract; selected never borrows a newer poll's identity.
            await api.post('/api/admin/settings/prtg-backfill/cancel',
                target.runKind === 'selected' ? { runId: target.runId } : null);
            toast('已送出停止，回填會在目前這一步結束後停下', 'success');
            await refreshPrtgBackfillStatus();
        } catch {
            // 錯誤已由 api.js 顯示
        } finally {
            restore();
        }
    });
}

// 三頁籤（回饋十七輪批次F-1）共用同一份天數篩選、同一次 load() 取回的資料——頁籤切換
// 只是顯示/隱藏面板，不重新打 API（三個面板的資料本來就一起抓，見 load()）
// 天數與圖例只對三個報表頁籤有意義；切到「排程設定」時整組隱藏，
// 留著會讓人以為那個天數也在篩設定。
bindTabs(document.getElementById('runs-tabs'), {
    hash: true,
    onChange: (tab) => {
        document.getElementById('runs-toolbar')?.classList.toggle('d-none', tab === 'settings');
    }
});

// 讀不到時寫明，不讓狀態格一直顯示「載入中…」；之後的輪詢讀到了會換上
const scheduleLoadState = document.getElementById('schedule-load-state');
renderLoading(scheduleLoadState);
guardLoad(scheduleLoadState, async () => {
    await loadSchedule();
    scheduleLoadState.replaceChildren();
}).finally(() => {
    for (const el of document.querySelectorAll('#schedule-run-state, #schedule-ai-run-state, #prtg-module-state')) {
        if (!el.textContent) el.textContent = '讀取失敗';
    }
});
initExportButton();
bindPrtgBackfill();
bindPrtgSync();
refreshPrtgBackfillStatus();
refreshPrtgSyncStatus();
reloadRuns();

// PRTG 維護頁「最近一次排程驗收」的「檢視執行」（core/prtg-acceptance.js）：?run=<id> 直接開該趟執行詳情
const linkedRunId = new URLSearchParams(location.search).get('run');
if (/^\d+$/.test(linkedRunId ?? '')) showDetail(Number(linkedRunId));
