/**
 * PRTG 維護（「系統管理 > PRTG 維護」頁）：連線設定、擷取參數、鏡像狀態與環境探測。
 */

import { holdOpening, reportSaveFailure } from '../core/modal-guard.js';
import { syncSecretClear } from '../core/form-assist.js';
import { api, getCurrentUser, hasCapability, saveBlobAsFile } from '../core/api.js';
import { appUrl } from '../core/paths.js';
import { createSeqGuard, pollWhile } from '../core/async-guards.js';
import { safeSession } from '../core/storage.js';
import { fadeIn, flash, reveal, scrollToElement, swap } from '../core/motion.js';
import { PROGRESS_PHASE_LABEL } from '../core/run-phases.js';
import { rangeProblem } from '../core/date-range.js';
import {
    bindTabs, showTab, toast, withBusy, setSpinnerText, confirmAction, guardLoad, renderLoading, renderSpinner,
    renderPagination, loadPageSize, savePageSize, PAGE_SIZE_OPTIONS, bindRememberedCollapse,
    collectLines, renderTable, renderError, renderUpdatedAt, button as makeButton, headerWithHelp,
    createHostSearcher, searchableHostSelect
} from '../core/ui.js';
import { statusNote } from '../core/elements.js';
import { formatDate, elapsedSinceText, formatDateTime, formatNumber, formatUserName, prtgFreshnessLabel, statusBadge, toLocalDateString } from '../core/format.js';
import { initCalibration } from './prtg-calibration.js';
import { initValueReadiness } from './prtg-value-readiness.js';
import { toScopeSelectValue, prtgScopeInapplicableText, prtgHostMapSummary } from '../core/prtg-scope-labels.js';
import { parseProbeSensorTypes } from '../core/prtg-probe-types.js';
import { uploadDiagnosticFile, getDiagnosticTransfer, abandonDiagnosticTransfer } from '../core/prtg-diagnostic-upload.js';
import { evaluateScheduledAcceptance } from '../core/prtg-acceptance.js';
import { copyText } from '../core/clipboard.js';
import { renderGapFill } from '../core/prtg-gap-fill.js';
import { currentAssignmentText, reassignmentWarning, confirmReassignment } from './prtg-assignment.js';

bindTabs(document.getElementById('prtg-tabs'), { hash: true });

let scopeRevision = null;
// 寫入前檢查取數範圍版本已載入；尚未載入就送出會讓後端以空版本比對，故在此擋下。
function requireScopeRevision() {
    if (scopeRevision !== null && scopeRevision !== undefined) return true;
    toast('取數範圍尚未載入完成，請稍候再試', 'warning');
    return false;
}
// 啟用準備與最近一次排程驗收的資料來源：undefined＝讀取中、null＝讀取失敗（同 core/prtg-acceptance.js）
const setupState = {
    settings: null, settingsLoading: true,
    // 環境探測另分 'running'（探測中）與 'never'（站台啟動後尚未執行）；true／false 是上次結果
    probe: undefined,
    sync: undefined, rules: undefined, schedule: undefined,
    scheduleStatus: undefined, aiStatus: undefined, snapshotHours: undefined,
    // 鏡像狀態回傳的快照警示：none｜stopped｜no-recent-success｜low-sampling
    snapshotAlert: undefined
};

// 啟用準備只用 ok／pending／loading／error，其餘是排程驗收的結果
const ACCEPTANCE_STATE_TEXT = {
    ok: '已確認', pending: '待確認', running: '進行中', backlog: '待補', failed: '未通過',
    na: '不適用', nodata: '無資料', loading: '讀取中', error: '無法確認'
};

/** 啟用準備全部確認後才出現：用最近一趟排程的實際結果驗收，而不是只看設定齊不齊。 */
function renderAcceptance(allConfirmed) {
    const host = document.getElementById('prtg-acceptance');
    if (!host) return;
    host.hidden = !allConfirmed;
    host.replaceChildren();
    if (!allConfirmed) return;
    const title = document.createElement('h3');
    title.className = 'h6 mb-1';
    title.textContent = '最近一次排程驗收';
    const list = document.createElement('ul');
    list.className = 'small mb-0';
    for (const item of evaluateScheduledAcceptance(setupState)) {
        const li = document.createElement('li');
        li.dataset.acceptance = item.key;
        li.dataset.state = item.state;
        li.append(document.createTextNode(`${ACCEPTANCE_STATE_TEXT[item.state]}：${item.label}。${item.detail}`));
        const link = document.createElement('a');
        link.href = item.path ? appUrl(item.path) : `#${item.tab}`;
        link.classList.add('ms-1');
        link.textContent = item.linkText;
        li.appendChild(link);
        if (item.state === 'error') {
            const retry = makeButton('重試', { onClick: () => retryAcceptance(item.key) });
            retry.classList.add('ms-2');
            li.appendChild(retry);
        }
        list.appendChild(li);
    }
    const refresh = makeButton('重新確認', { variant: 'outline-secondary', onClick: refreshAcceptance });
    refresh.classList.add('mt-1');
    host.append(title, list, refresh);
}

/** 三個來源都只在載入時讀一次；取數或 AI 跑完後按這顆重抓，不必重新整理整頁。 */
function refreshAcceptance() {
    setupState.scheduleStatus = undefined;
    setupState.aiStatus = undefined;
    setupState.snapshotHours = undefined;
    renderSetupSummary();
    refreshScheduleWarning();
    loadSnapshotDiagnostics();
    refreshAcceptanceAi();
}

/** 只重讀讀取失敗的那一項 */
function retryAcceptance(key) {
    const [field, reload] = {
        'scheduled-run': ['scheduleStatus', refreshScheduleWarning],
        ai: ['aiStatus', refreshAcceptanceAi],
        snapshot: ['snapshotHours', loadSnapshotDiagnostics]
    }[key];
    setupState[field] = undefined;
    renderSetupSummary();
    reload();
}

async function refreshAcceptanceAi() {
    try {
        setupState.aiStatus = await api.get('/api/admin/schedule/ai-status', { silent: true });
    } catch {
        setupState.aiStatus = null;
    }
    renderSetupSummary();
}

function renderSetupSummary() {
    const summary = document.getElementById('prtg-setup-summary');
    const steps = document.getElementById('prtg-setup-steps');
    if (!summary || !steps) return;
    const settings = setupState.settings;
    if (!settings) {
        if (setupState.settingsLoading) {
            summary.textContent = '正在確認已儲存設定…';
        } else {
            const retry = makeButton('重試', { onClick: loadSettings });
            retry.classList.add('ms-2');
            summary.replaceChildren('無法確認已儲存設定。', retry);
        }
        steps.replaceChildren();
        renderAcceptance(false);
        return;
    }
    // 憑證狀態以後端為準：密文存在但解不開時，這裡不能寫「已確認」，告示正是把人導來這一頁重新輸入
    const undecryptable = settings.prtgCredentialState === 'undecryptable';
    const done = ok => (ok ? 'ok' : 'pending');
    // 有讀取的項目：undefined 與 null 不是結果，不能落到「待確認」
    const read = (value, ok) => (value === undefined ? 'loading' : value === null ? 'error' : done(ok));
    // 重試先回到「讀取中」，再重讀那一項
    const reread = (field, reload) => () => {
        setupState[field] = undefined;
        renderSetupSummary();
        reload();
    };
    const checks = [
        { state: done(Boolean(settings.prtgUrl) && settings.prtgCredentialState === 'ok'), label: '已儲存的連線位址與認證', next: undecryptable ? '憑證無法解密，請重新輸入並儲存' : '設定連線並儲存', tab: 'connection' },
        { state: done(Boolean(settings.prtgEnabled)), label: 'PRTG 擷取', next: '到擷取參數啟用並儲存', tab: 'params' },
        {
            state: read(setupState.sync, !setupState.sync?.isRunning && setupState.sync?.lastSuccess === true && Boolean(setupState.sync?.lastCompletedAt)),
            label: '上次結構與主機對應同步', next: setupState.sync?.isRunning ? '同步進行中，稍後確認結果' : '同步結構並檢查主機對應', tab: 'mirror',
            retry: reread('sync', refreshStructureSyncStatus)
        },
        { state: read(setupState.rules, setupState.rules === true), label: 'PRTG 規則', next: '檢查並啟用 PRTG 規則', href: appUrl('/admin/rules'), retry: reread('rules', refreshPrtgRuleBanner) },
        { state: read(setupState.schedule, setupState.schedule === true), label: '每日排程', next: '前往排程設定檢查', href: appUrl('/runs#settings'), retry: reread('schedule', refreshScheduleWarning) },
        // 保守策略下快照停止或逾時沒有成功取樣才待確認；激進策略與目標為空由後端判為 none。
        // 未啟用時後端也回 none，要先以設定判定
        {
            label: '數值快照', tab: 'mirror',
            ...(settings.prtgEnabled
                ? { state: read(setupState.snapshotAlert, setupState.snapshotAlert === 'none'), next: '到鏡像狀態查看', retry: reread('snapshotAlert', refreshPrtgMirror) }
                : { state: 'pending', next: '先啟用 PRTG 擷取', tab: 'params' })
        }
    ];
    const probe = setupState.probe;
    checks.splice(1, 0, {
        state: read(probe, probe === true), label: '上次環境探測', tab: 'probe',
        detail: probe === 'running' ? '探測中。' : probe === 'never' ? '站台啟動後尚未執行。' : probe === null ? '狀態讀取失敗。' : '',
        next: probe === false ? '查看上次探測失敗原因並重試' : probe === 'running' ? '查看探測進度' : '執行環境探測，確認站台資料能力',
        retry: reread('probe', refreshPrtgProbeStatus)
    });
    steps.replaceChildren();
    for (const check of checks) {
        const item = document.createElement('li');
        item.append(document.createTextNode(`${ACCEPTANCE_STATE_TEXT[check.state]}：${check.label}。${check.detail ?? ''}`));
        if (check.state === 'pending') {
            const link = document.createElement('a');
            link.href = check.href || `#${check.tab}`;
            link.textContent = check.next;
            item.appendChild(link);
        } else if (check.state === 'error') {
            const retry = makeButton('重試', { onClick: check.retry });
            retry.classList.add('ms-2');
            item.appendChild(retry);
        }
        steps.appendChild(item);
    }
    const count = state => checks.filter(check => check.state === state).length;
    const open = [
        [count('pending'), n => `尚有 ${n} 項需確認`],
        [count('error'), n => `${n} 項無法確認`],
        [count('loading'), n => `${n} 項讀取中`]
    ].filter(([n]) => n > 0).map(([n, text]) => text(n));
    // 排程驗收要七項都已確認才出現：讀取中與讀不到都不算
    const pending = checks.length - count('ok');
    summary.textContent = pending ? `${open.join('、')}；下列步驟依已儲存設定與最近一次狀態顯示。`
        : '設定與最近一次檢查均已確認；下方以最近一趟排程的實際結果驗收，資料涵蓋另見數值資料就緒度與使用效果。';
    renderAcceptance(pending === 0);
}

function effectivenessRangeError(from, through) {
    if (!from || !through) return '請選擇起始與結束日期。';
    return rangeProblem(from, through, { maxDays: 366 });
}

function renderEffectiveness(summary) {
    const metrics = document.getElementById('prtg-effectiveness-metrics');
    const status = document.getElementById('prtg-effectiveness-status');
    const limitations = document.getElementById('prtg-effectiveness-limitations');
    const ruleMarks = document.getElementById('prtg-effectiveness-rule-marks');
    if (!metrics || !status || !limitations) return;
    metrics.replaceChildren();
    const definitions = [
        ['取樣不完整的小時', summary.lowCoverageSampledHours, '快照取樣涵蓋率低於門檻的小時列數；完全沒有資料的小時不算在內，也不代表全部的磁碟未就緒原因。'],
        ['問題訊號', summary.prtgFindings, 'PRTG TopIssue 列數；依主機日／特徵計數。'],
        ['僅有 PRTG 主要問題的主機日', summary.prtgOnlyHostDays, '該主機日的 TopIssue 全來自 PRTG；不表示沒有其他較低優先級日誌。'],
        ['建立案件', summary.casesCreated, '所選期間建立、來源為 PRTG 的案件列數。'],
        ['建立交辦單', summary.workOrdersCreated, '所選期間建立、來源為 PRTG 的交辦單列數。'],
        ['曾有回覆的交辦單', summary.workOrdersReplied, '上述建立交辦單中 LastReplyAt 有值的列數，不限回覆日期。'],
        ['抑制的問題訊號', summary.suppressedFindings, '日期分析內容中標記為抑制的 PRTG 特徵數。'],
        ['期間有靜音設定的問題', summary.mutedPrtgProfiles, '來源為 PRTG、靜音區間與所選日期重疊的問題檔案數；不代表該期間曾出現問題。'],
        ['有 PRTG 佐證的主機日', summary.corroboratedHostDays, '含 PRTG 佐證參照或抑制佐證文字的主機日數。']
    ];
    for (const [label, value, description] of definitions) {
        const column = document.createElement('div');
        column.className = 'col-12 col-sm-6 col-lg-4';
        const card = document.createElement('div');
        card.className = 'border rounded p-3 h-100';
        const heading = document.createElement('div');
        heading.className = 'lf-text-label';
        heading.appendChild(headerWithHelp(label, description));
        const number = document.createElement('div');
        number.className = 'fs-4 lf-text-title';
        number.textContent = value == null ? '—' : formatNumber(value);
        card.append(heading, number);
        column.appendChild(card);
        metrics.appendChild(column);
    }
    metrics.classList.remove('d-none');

    if (ruleMarks) {
        ruleMarks.replaceChildren();
        const marks = summary.ruleMarks || [];
        const totalFp = summary.totalFalsePositiveMarks ?? 0;
        const totalHandled = summary.totalHandledMarks ?? 0;
        const totalMarks = totalFp + totalHandled;
        if (marks.length === 0 || totalMarks === 0) {
            const emptyEl = document.createElement('div');
            emptyEl.className = 'lf-text-meta mt-3';
            emptyEl.textContent = '尚無標記';
            ruleMarks.appendChild(emptyEl);
        } else {
            const wrapper = document.createElement('div');
            wrapper.className = 'mt-3';
            const marksHost = document.createElement('div');
            renderTable(marksHost, {
                caption: '分母是已標記的 PRTG 問題',
                columns: [
                    { title: '規則代碼', render: item => item.ruleCode || '(未分類)' },
                    { title: '標記誤報', render: item => formatNumber(item.falsePositive ?? 0) },
                    { title: '已處理', render: item => formatNumber(item.handled ?? 0) }
                ],
                rows: marks,
                footer: ['總計', formatNumber(totalFp), formatNumber(totalHandled)]
            });
            wrapper.appendChild(marksHost);
            ruleMarks.appendChild(wrapper);
        }
    }

    status.textContent = `${summary.from?.slice(0, 10) ?? ''} 至 ${summary.through?.slice(0, 10) ?? ''}，共 ${formatNumber(summary.windowDays)} 天。指標使用不同計算對象，請依各項說明解讀，彼此不共用分母。`;
    // 顯示「—」的格子共用這一句原因；內容都讀得到時整行不出現
    limitations.textContent = summary.limitations || '';
    limitations.classList.toggle('d-none', !summary.limitations);
}

async function loadPrtgEffectiveness() {
    const fromInput = document.getElementById('prtg-effectiveness-from');
    const throughInput = document.getElementById('prtg-effectiveness-through');
    const button = document.getElementById('prtg-effectiveness-refresh');
    const status = document.getElementById('prtg-effectiveness-status');
    const error = document.getElementById('prtg-effectiveness-error');
    const metrics = document.getElementById('prtg-effectiveness-metrics');
    if (!fromInput || !throughInput || !button || !status || !error || !metrics) return;
    error.replaceChildren();
    const rangeError = effectivenessRangeError(fromInput.value, throughInput.value);
    if (rangeError) {
        status.className = 'mb-3';
        status.replaceChildren(statusNote('error', rangeError));
        return;
    }
    const restoreButton = withBusy(button, '查詢中');
    status.className = 'lf-text-meta mb-3';
    status.textContent = '正在讀取使用效果…';
    error.replaceChildren();
    try {
        const query = new URLSearchParams({ from: fromInput.value, through: throughInput.value });
        const summary = await api.get(`/api/prtg/effectiveness?${query.toString()}`, { silent: true });
        renderEffectiveness(summary);
        const hasCount = [summary.lowCoverageSampledHours, summary.prtgFindings, summary.prtgOnlyHostDays, summary.casesCreated, summary.workOrdersCreated,
            summary.workOrdersReplied, summary.suppressedFindings, summary.mutedPrtgProfiles, summary.corroboratedHostDays]
            .some(value => value != null && value > 0);
        if (!hasCount) {
            status.textContent += ' 此期間沒有可計數的資料；若預期應有資料，請先查看環境探測與資料準備度。';
        }
        status.className = 'lf-text-meta mb-3';
    } catch (exception) {
        metrics.classList.add('d-none');
        document.getElementById('prtg-effectiveness-limitations')?.classList.add('d-none');
        const ruleMarks = document.getElementById('prtg-effectiveness-rule-marks');
        if (ruleMarks) ruleMarks.replaceChildren();
        status.className = 'mb-3';
        status.replaceChildren(statusNote('error', '使用效果載入失敗。'));
        const alert = document.createElement('div');
        alert.className = 'alert alert-danger py-2';
        alert.setAttribute('role', 'alert');
        const message = document.createElement('span');
        message.textContent = exception?.message || '目前無法讀取資料。';
        const retry = makeButton('重試', { variant: 'outline-danger', onClick: loadPrtgEffectiveness });
        retry.classList.add('ms-2');
        alert.append(message, retry);
        error.appendChild(alert);
    } finally {
        restoreButton();
    }
}

function bindPrtgEffectiveness() {
    const fromInput = document.getElementById('prtg-effectiveness-from');
    const throughInput = document.getElementById('prtg-effectiveness-through');
    const refresh = document.getElementById('prtg-effectiveness-refresh');
    if (!fromInput || !throughInput || !refresh) return;
    const today = new Date();
    const firstDay = new Date(today.getFullYear(), today.getMonth(), today.getDate() - 29);
    fromInput.value = toLocalDateString(firstDay);
    throughInput.value = toLocalDateString(today);
    refresh.addEventListener('click', loadPrtgEffectiveness);
}

/** 目前已儲存的 PRTG 擷取開關。結構同步只更新鏡像，不會變更這個開關。 */
let prtgEnabled = false;
/** 已儲存的位址與認證是否足以啟動結構同步。 */
let prtgStructureConfigured = false;

/** 目前認證方式的憑證解不開時的欄位提示（其他情況回 null）：這時寫「已設定、留空沿用」會讓人以為不用重新輸入 */
function undecryptableSecretHint(settings, mode, label) {
    return settings.prtgCredentialState === 'undecryptable' && (settings.prtgAuthMode || 'token') === mode
        ? `已儲存的 ${label} 無法解密，請重新輸入並儲存。`
        : null;
}
/** 結構同步是否執行中：開關的閘與執行中的灰掉是同一顆按鈕的兩個理由，任一成立就不能按。 */
let structureSyncRunning = false;
let selectedBackfillTimer = null;
let selectedBackfillPreview = null;
const selectedBackfillHostIds = new Set();
let pendingBackfillHostId = null;
// 指定主機回補的勾選清單：只持有「本次搜尋命中（最多 50 台）」與「已勾選者」，不載入全部主機
let backfillSearcher = null;
let backfillSearchResult = { items: [], total: 0 };
const backfillSeenHosts = new Map(); // hostId → 主機資料，讓已勾選者即使不在本次命中也永遠列出

function selectedBackfillRequest() {
    return {
        hostIds: [...selectedBackfillHostIds].map(Number),
        fromDate: document.getElementById('prtg-selected-backfill-from')?.value,
        toDate: document.getElementById('prtg-selected-backfill-to')?.value
    };
}

function selectedBackfillFormError(request) {
    if (request.hostIds.length < 1 || request.hostIds.length > 5) return '請選擇 1 至 5 台主機。';
    if (!request.fromDate || !request.toDate) return '請選擇起始與結束日期。';
    const days = Math.round((Date.parse(`${request.toDate}T00:00:00Z`) - Date.parse(`${request.fromDate}T00:00:00Z`)) / 86400000) + 1;
    if (days < 1) return '起始日期不得晚於結束日期。';
    if (days > 7) return '日期範圍最多 7 天（含起訖日）。';
    return null;
}

function renderSelectedBackfillHosts() {
    const root = document.getElementById('prtg-selected-backfill-hosts');
    if (!root) return;
    root.replaceChildren();
    const query = document.getElementById('prtg-selected-backfill-search')?.value.trim() ?? '';
    // 命中的主機在前，已勾選但不在本次命中的接在後面（永遠列出，才取消得掉）
    const rows = [...backfillSearchResult.items];
    for (const id of selectedBackfillHostIds) {
        if (!rows.some(host => String(host.hostId) === id) && backfillSeenHosts.has(id)) rows.push(backfillSeenHosts.get(id));
    }
    if (!rows.length) {
        const empty = document.createElement('span');
        empty.className = 'lf-text-meta';
        empty.textContent = query ? '沒有符合的主機。' : '沒有可選的已儲存主機。';
        root.appendChild(empty);
    }
    for (const host of rows) {
        const id = String(host.hostId);
        const label = document.createElement('label');
        label.className = 'form-check d-flex gap-2 align-items-start py-1';
        const checkbox = document.createElement('input');
        checkbox.className = 'form-check-input mt-1';
        checkbox.type = 'checkbox';
        checkbox.value = id;
        checkbox.checked = selectedBackfillHostIds.has(id);
        checkbox.disabled = !checkbox.checked && selectedBackfillHostIds.size >= 5;
        checkbox.addEventListener('change', () => {
            if (checkbox.checked) selectedBackfillHostIds.add(id);
            else selectedBackfillHostIds.delete(id);
            selectedBackfillPreview = null;
            document.getElementById('prtg-selected-backfill-start').disabled = true;
            document.getElementById('prtg-selected-backfill-selection').textContent = `已選 ${selectedBackfillHostIds.size} / 5 台`;
            renderSelectedBackfillHosts();
        });
        const name = document.createElement('span');
        name.textContent = `${host.hostName || '未命名主機'}${host.ipAddress ? ` (${host.ipAddress})` : ''}`;
        label.append(checkbox, name);
        root.appendChild(label);
    }
    if (backfillSearchResult.total > backfillSearchResult.items.length) {
        const more = document.createElement('div');
        more.className = 'lf-text-meta pt-1';
        more.textContent = `共 ${formatNumber(backfillSearchResult.total)} 台符合，只列出前 ${formatNumber(backfillSearchResult.items.length)} 台；請輸入更多關鍵字縮小範圍。`;
        root.appendChild(more);
    }
    document.getElementById('prtg-selected-backfill-selection').textContent = `已選 ${selectedBackfillHostIds.size} / 5 台`;
}

function renderSelectedBackfillPreview(preview) {
    const root = document.getElementById('prtg-selected-backfill-preview-result');
    root.replaceChildren();
    const box = document.createElement('div');
    box.className = preview.hasTargets ? 'alert alert-info' : 'alert alert-warning';
    const estimate = document.createElement('p');
    estimate.className = 'mb-1';
    estimate.textContent = `主機 ${preview.hostCount} 台；日期 ${preview.dayCount} 天（${preview.fromDate?.slice(0, 10)}～${preview.toDate?.slice(0, 10)}）；有目標的主機日 ${preview.daysWithTargets}；預估 PRTG 請求 ${formatNumber(preview.estimatedRequests)} 次。`;
    box.appendChild(estimate);
    const replacementEstimate = document.createElement('p');
    replacementEstimate.className = 'mb-1';
    replacementEstimate.textContent = `可能被取代的 sampled 小時列（上限估計，非保證）：${formatNumber(preview.estimatedSampledRowsToReplace ?? 0)} 列。`;
    box.appendChild(replacementEstimate);
    const note = document.createElement('p');
    note.className = 'mb-0 small';
    note.textContent = preview.hasTargets ? (preview.message || '檢查範圍後，按「確認並開始補值」才會送出請求。') : (preview.message || '此範圍沒有可補值目標，不會啟動回填。');
    box.appendChild(note);
    root.appendChild(box);
    fadeIn(box);
    document.getElementById('prtg-selected-backfill-start').disabled = !preview.hasTargets;
}

function renderSelectedBackfillStatus(status) {
    const text = document.getElementById('prtg-selected-backfill-status-text');
    const progress = document.getElementById('prtg-selected-backfill-progress');
    const cancel = document.getElementById('prtg-selected-backfill-cancel');
    if (!text || !progress || !cancel) return;
    if (status.isRunning) {
        text.textContent = status.latestMessage || 'PRTG 歷史回填執行中…';
        progress.textContent = status.readingStateChanges
            ? `讀取狀態變更 ${status.stateChangesRead} / ${status.stateChangesTotal}`
            : `日期 ${status.daysDone} / ${status.daysTotal}${status.currentDate ? `；目前 ${String(status.currentDate).slice(0, 10)}` : ''}；感測器 ${status.sensorsDone} / ${status.sensorsTotal}`;
        cancel.classList.toggle('d-none', status.runKind !== 'selected' || !status.runId);
        if (!selectedBackfillTimer) selectedBackfillTimer = pollWhile(() => refreshSelectedBackfillStatus({ background: true }), 2000);
        return;
    }
    if (selectedBackfillTimer) { selectedBackfillTimer.stop(); selectedBackfillTimer = null; }
    cancel.classList.add('d-none');
    text.textContent = status.completedAt
        ? `${status.cancelled ? '已停止' : status.success ? '回填完成' : '回填未完整成功'}：${status.latestMessage || ''}`
        : '目前沒有執行中的歷史回填。';
    progress.textContent = status.completedAt
        ? `完成日期 ${status.daysDone} / ${status.daysTotal}；感測器 ${status.sensorsDone} / ${status.sensorsTotal}`
        : '';
}

/**
 * @param {{background?: boolean}} [options] background＝輪詢那一輪（不是使用者操作）：帶背景標頭，不延長閒置時限；
 *   按鈕與載入觸發的更新不帶（也可能被當事件處理器呼叫，第一個參數是 Event，不是選項）。
 */
async function refreshSelectedBackfillStatus(options) {
    const background = options?.background === true;
    try {
        const status = await api.get('/api/admin/settings/prtg-backfill/status', { silent: true, background });
        renderSelectedBackfillStatus(status);
    } catch (error) {
        const root = document.getElementById('prtg-selected-backfill-status-text');
        if (root) root.textContent = `無法讀取回填狀態：${error?.message || '請重新整理狀態。'}`;
    }
}

function bindSelectedBackfill() {
    const hostSearch = document.getElementById('prtg-selected-backfill-search');
    if (!hostSearch) return;
    // 搜尋一律打伺服器（共用 createHostSearcher：debounce＋請求序號）；只取啟用且未合併的主機
    backfillSearcher = createHostSearcher({
        status: 'assignable', delay: 250, pageSize: 50,
        onResult: result => {
            backfillSearchResult = { items: result.items || [], total: result.total || 0 };
            for (const host of backfillSearchResult.items) backfillSeenHosts.set(String(host.hostId), host);
            renderSelectedBackfillHosts();
        },
        onError: error => {
            const root = document.getElementById('prtg-selected-backfill-hosts');
            root.replaceChildren();
            root.appendChild(statusNote('error', `無法載入主機清單：${error?.message || '請重新整理頁面重試。'}`));
        }
    });
    hostSearch.addEventListener('input', () => backfillSearcher.search(hostSearch.value.trim()));
    hostSearch.addEventListener('keydown', event => {
        if (event.key === 'ArrowDown') document.querySelector('#prtg-selected-backfill-hosts input:not(:disabled)')?.focus();
    });
    for (const id of ['prtg-selected-backfill-from', 'prtg-selected-backfill-to']) {
        document.getElementById(id).addEventListener('change', () => {
            selectedBackfillPreview = null;
            document.getElementById('prtg-selected-backfill-start').disabled = true;
        });
    }
    backfillSearcher.run('').then(() => {
        if (pendingBackfillHostId != null) activateSelectedBackfillHost(pendingBackfillHostId);
    });
    document.getElementById('prtg-selected-backfill-preview').addEventListener('click', async event => {
        const request = selectedBackfillRequest();
        const error = selectedBackfillFormError(request);
        if (error) { toast(error, 'warning'); return; }
        const restore = withBusy(event.currentTarget, '預覽中');
        try {
            selectedBackfillPreview = await api.post('/api/admin/settings/prtg-backfill/selected/preview', request, { silent: true });
            renderSelectedBackfillPreview(selectedBackfillPreview);
        } catch (e) { renderError(document.getElementById('prtg-selected-backfill-preview-result'), { message: e?.message || '預覽失敗。', onRetry: () => document.getElementById('prtg-selected-backfill-preview').click() }); }
        finally { restore(); }
    });
    document.getElementById('prtg-selected-backfill-start').addEventListener('click', async () => {
        const request = selectedBackfillRequest();
        if (!selectedBackfillPreview || selectedBackfillFormError(request)) { toast('請先完成有效的預覽。', 'warning'); return; }
        const confirmed = await confirmAction({ title: '確認指定範圍的歷史補值', message: `即將對 ${selectedBackfillPreview.hostCount} 台主機、${selectedBackfillPreview.dayCount} 天執行約 ${formatNumber(selectedBackfillPreview.estimatedRequests)} 次 PRTG 歷史數值請求。這只寫入數值，不會重新評估問題或派送。`, confirmText: '開始補值', confirmVariant: 'primary' });
        if (!confirmed) return;
        const button = document.getElementById('prtg-selected-backfill-start');
        const restore = withBusy(button, '啟動中');
        try {
            await api.post('/api/admin/settings/prtg-backfill/selected/start', request, { silent: true });
            selectedBackfillPreview = null;
            toast('已開始指定範圍的歷史數值補值。', 'success');
            await refreshSelectedBackfillStatus();
        } catch (e) { toast(e?.message || '無法啟動指定範圍回填，請確認條件後重試。', 'danger'); }
        finally { restore(); }
    });
    document.getElementById('prtg-selected-backfill-cancel').addEventListener('click', async event => {
        const status = await api.get('/api/admin/settings/prtg-backfill/status', { silent: true });
        if (!status.isRunning || status.runKind !== 'selected' || !status.runId) return;
        const restore = withBusy(event.currentTarget, '停止中');
        try { await api.post('/api/admin/settings/prtg-backfill/cancel', { runId: status.runId }); toast('已送出停止要求。', 'success'); }
        catch (e) { toast(e?.message || '停止要求失敗，請重新整理狀態後重試。', 'danger'); }
        finally { restore(); await refreshSelectedBackfillStatus(); }
    });
    document.getElementById('prtg-selected-backfill-status-retry').addEventListener('click', refreshSelectedBackfillStatus);
    refreshSelectedBackfillStatus();
}

let fullBackfillPreview = null;

/** 全部重做（忽略完成水位）是否勾選；沒有已完成日子時不會出現這個勾選。 */
function fullBackfillRedoChecked() {
    return document.getElementById('prtg-full-backfill-redo')?.checked === true;
}

/** 全部日子都已完成且沒勾全部重做：按下去後端一定拒絕，直接停用並說明。 */
function syncFullBackfillStart(preview) {
    const start = document.getElementById('prtg-full-backfill-start');
    const hint = document.getElementById('prtg-full-backfill-redo-hint');
    const allDone = preview.completedDays > 0 && preview.completedDays >= preview.dayCount && !fullBackfillRedoChecked();
    if (start) start.disabled = !preview.previewId || allDone;
    if (hint) hint.hidden = !allDone;
}

function renderFullBackfillPreview(preview) {
    const root = document.getElementById('prtg-full-backfill-preview-result');
    const start = document.getElementById('prtg-full-backfill-start');
    if (!root || !start) return;
    // 重新預覽會整段重畫：先記住「全部重做」有沒有勾，不然勾了再按預覽就得再勾一次
    const redoWas = fullBackfillRedoChecked();
    root.replaceChildren();
    const summary = document.createElement('p');
    summary.className = 'small mb-2';
    summary.textContent = (preview.hostScopeText ? `補：${preview.hostScopeText}。` : '') +
        `${preview.fromDate.slice(0, 10)}～${preview.toDate.slice(0, 10)}，${formatNumber(preview.dayCount)} 天、` +
        `${formatNumber(preview.estimatedHistoricRequests)} 次 historicdata；配額時間下界 ${formatNumber(Math.ceil(preview.historicQuotaLowerBoundSeconds / 60))} 分鐘（不含回應延遲）。`;
    root.appendChild(summary);
    const limits = document.createElement('p');
    limits.className = 'lf-text-meta mb-2';
    limits.textContent = `${preview.daysWithTargets} 天有數值目標；另有 ${formatNumber(preview.stateChangeObjects)} 個狀態變更對象，table 分頁成本未知，故不估總 ETA。${preview.message}`;
    root.appendChild(limits);
    const metadata = document.createElement('p');
    metadata.className = 'lf-text-meta text-break mb-2';
    metadata.textContent = `預覽版本 ${preview.contractVersion} / ${preview.buildVersion}，有效至 ${formatDateTime(preview.expiresAtUtc)}；起算日 ${preview.planAnchorLocalDate.slice(0, 10)}。設定與範圍版本已綁定。`;
    root.appendChild(metadata);

    // 完成水位（docs/PRTG-SPEC.md §5）：先前已完整回填、目標沒變的日子預設略過
    if (preview.completedDays > 0) {
        const resume = document.createElement('div');
        resume.className = 'alert alert-info py-2 px-3 small mb-2';
        resume.setAttribute('role', 'status');
        const text = document.createElement('p');
        text.className = 'mb-1';
        text.textContent = `先前已完整回填 ${formatNumber(preview.completedDays)} 天，本次預設略過；剩餘約 ${formatNumber(preview.remainingHistoricRequests)} 次 historicdata。`;
        const check = document.createElement('div');
        check.className = 'form-check mb-0';
        const input = document.createElement('input');
        input.type = 'checkbox';
        input.className = 'form-check-input';
        input.id = 'prtg-full-backfill-redo';
        input.checked = redoWas;
        input.addEventListener('change', () => syncFullBackfillStart(preview));
        const label = document.createElement('label');
        label.className = 'form-check-label';
        label.htmlFor = input.id;
        label.textContent = '全部重做（忽略先前完成的日子，全部重新取數）';
        check.append(input, label);
        const hint = document.createElement('p');
        hint.className = 'mb-0 mt-1';
        hint.id = 'prtg-full-backfill-redo-hint';
        hint.hidden = true;
        hint.textContent = '全部日子都已完整回填；要重新取數請勾選「全部重做」。';
        resume.append(text, check, hint);
        root.appendChild(resume);
    }

    const details = document.createElement('details');
    const heading = document.createElement('summary');
    heading.textContent = '查看逐日工作量';
    details.appendChild(heading);
    const dayTableHost = document.createElement('div');
    dayTableHost.className = 'mt-2';
    renderTable(dayTableHost, {
        caption: '全量歷史回填逐日估算的觸發主機、歷史對應、選取主機與目標感測器數',
        columns: [
            { title: '日期', render: day => day.day.slice(0, 10) },
            { title: '觸發主機', render: day => formatNumber(day.triggeredHosts) },
            { title: '歷史對應主機', render: day => formatNumber(day.mappedHosts) },
            { title: '選取主機', render: day => formatNumber(day.selectedHosts) },
            { title: '目標 sensor', render: day => formatNumber(day.targetSensors) },
            { title: '本次', render: day => day.alreadyCompleted ? '已完成，略過' : '回填' }
        ],
        rows: preview.days || [],
        empty: { title: '沒有逐日資料', hint: '預覽範圍內沒有可回填的日期，請調整範圍後重新預估。', icon: null }
    });
    details.appendChild(dayTableHost); root.appendChild(details);
    syncFullBackfillStart(preview);
}

function bindFullBackfill() {
    const previewButton = document.getElementById('prtg-full-backfill-preview');
    const startButton = document.getElementById('prtg-full-backfill-start');
    const result = document.getElementById('prtg-full-backfill-preview-result');
    if (!previewButton || !startButton || !result) return;
    previewButton.addEventListener('click', async event => {
        const restore = withBusy(event.currentTarget, '預估中');
        fullBackfillPreview = null;
        startButton.disabled = true;
        try {
            fullBackfillPreview = await api.get('/api/admin/settings/prtg-backfill/preview', { silent: true });
            renderFullBackfillPreview(fullBackfillPreview);
        } catch (e) {
            result.textContent = `無法建立全量回填預覽：${e?.message || '請重新整理後重試。'}`;
        } finally { restore(); }
    });
    startButton.addEventListener('click', async event => {
        if (startButton.dataset.pending === 'true') return;
        const button = event.currentTarget;
        const preview = fullBackfillPreview;
        if (!preview?.previewId) { toast('請先取得有效的全量成本預覽。', 'warning'); return; }
        startButton.dataset.pending = 'true';
        let restore = withBusy(button, '等待確認');
        const redo = fullBackfillRedoChecked();
        const skipText = preview.completedDays > 0
            ? (redo ? `已勾選全部重做：先前完成的 ${formatNumber(preview.completedDays)} 天也會重新取數。`
                : `略過先前已完成的 ${formatNumber(preview.completedDays)} 天，剩餘約 ${formatNumber(preview.remainingHistoricRequests)} 次。`)
            : '';
        try {
            const confirmed = await confirmAction({
                title: '確認全量歷史回填',
                message: `全量依目前儲存的觸發主機、歷史對應、sensor 白名單與監看數值範圍執行，不代表全站所有 sensor。${preview.fromDate.slice(0, 10)}～${preview.toDate.slice(0, 10)} 預估 ${formatNumber(preview.estimatedHistoricRequests)} 次 historicdata。${skipText}` +
                    `共享配額時間下界 ${Math.ceil(preview.historicQuotaLowerBoundSeconds / 60)} 分鐘，不含來源延遲；狀態變更另有 ${formatNumber(preview.stateChangeObjects)} 個對象，分頁成本未知。` +
                    '預覽五分鐘有效；設定、範圍、歷史紀錄或對應變更時必須重新預覽。',
                confirmText: '確認並開始', confirmVariant: 'danger'
            });
            if (!confirmed) return;
            // 換忙碌文字要先還原：直接改寫按鈕內容的話，withBusy 不會再換回原字
            restore();
            restore = withBusy(button, '啟動中');
            await api.post('/api/admin/settings/prtg-backfill/start', { previewId: preview.previewId, confirmed: true, resume: !redo }, { silent: true });
            fullBackfillPreview = null;
            result.replaceChildren(document.createTextNode('已啟動全量歷史回填。執行進度與停止控制位於 Runs 頁的 PRTG 狀態卡：'));
            const runsLink = document.createElement('a');
            runsLink.href = result.dataset.runsUrl;
            runsLink.textContent = '查看進度／停止作業';
            result.appendChild(runsLink);
            toast('已開始全量歷史回填。', 'success');
        } catch (e) {
            fullBackfillPreview = null;
            result.textContent = `未啟動：${e?.message || '預覽失效，請重新預估並確認。'}`;
            toast(e?.message || '全量預覽已失效，請重新預估並確認。', 'danger');
        } finally {
            restore();
            delete startButton.dataset.pending;
            if (fullBackfillPreview) syncFullBackfillStart(fullBackfillPreview);
            else startButton.disabled = true;
        }
    });
}

/** PRTG 認證方式切換：依選取模式切換 token / password / passhash 區塊顯示（只動 classList 不設 style.display） */
function syncPrtgAuthFields() {
    const authMode = document.getElementById('prtg-auth-mode')?.value ?? 'token';
    const usernameField = document.getElementById('prtg-auth-username-field');
    const tokenFields = document.getElementById('prtg-auth-token-fields');
    const passwordFields = document.getElementById('prtg-auth-password-fields');
    const passhashFields = document.getElementById('prtg-auth-passhash-fields');

    swap(document.getElementById('prtg-auth-fields'), () => {
        if (usernameField) {
            reveal(usernameField, authMode !== 'token');
        }
        if (tokenFields) {
            reveal(tokenFields, authMode === 'token');
        }
        if (passwordFields) {
            reveal(passwordFields, authMode === 'password');
        }
        if (passhashFields) {
            reveal(passhashFields, authMode === 'passhash');
        }
    });

    const clearHidden = (inputId, checkboxId) => {
        const input = document.getElementById(inputId);
        if (input) input.value = '';
        const checkbox = document.getElementById(checkboxId);
        if (checkbox) checkbox.checked = false;
    };
    if (authMode !== 'token') clearHidden('prtg-api-token', 'prtg-clear-token');
    if (authMode !== 'password') clearHidden('prtg-password', 'prtg-clear-password');
    if (authMode !== 'passhash') clearHidden('prtg-passhash', 'prtg-clear-passhash');
}

let historyRetentionDays = null;

function renderPrtgFields(settings) {
    document.getElementById('prtg-url').value = settings.prtgUrl ?? '';

    const authModeSelect = document.getElementById('prtg-auth-mode');
    if (authModeSelect) {
        authModeSelect.value = settings.prtgAuthMode || 'token';
    }

    document.getElementById('prtg-api-token').value = '';
    const clearTokenCheck = document.getElementById('prtg-clear-token');
    clearTokenCheck.checked = false;
    syncSecretClear(clearTokenCheck, settings.prtgHasApiToken);

    const tokenHint = document.getElementById('prtg-api-token-hint');
    tokenHint.textContent = undecryptableSecretHint(settings, 'token', 'API token') ?? (settings.prtgHasApiToken
        ? '已設定 API token；留空儲存＝沿用既有 API token，輸入新值才會覆蓋。'
        : '尚未設定 API token。');

    const usernameInput = document.getElementById('prtg-username');
    if (usernameInput) {
        usernameInput.value = settings.prtgUsername ?? '';
    }

    const passwordInput = document.getElementById('prtg-password');
    if (passwordInput) {
        passwordInput.value = '';
    }

    const clearPasswordCheck = document.getElementById('prtg-clear-password');
    if (clearPasswordCheck) {
        clearPasswordCheck.checked = false;
        syncSecretClear(clearPasswordCheck, settings.prtgHasPassword);
    }

    const passwordHint = document.getElementById('prtg-password-hint');
    if (passwordHint) {
        passwordHint.textContent = undecryptableSecretHint(settings, 'password', '密碼') ?? (settings.prtgHasPassword
            ? '已設定密碼；留空儲存＝沿用既有密碼，輸入新值才會覆蓋。'
            : '尚未設定密碼。');
    }

    const passhashInput = document.getElementById('prtg-passhash');
    if (passhashInput) {
        passhashInput.value = '';
    }

    const clearPasshashCheck = document.getElementById('prtg-clear-passhash');
    if (clearPasshashCheck) {
        clearPasshashCheck.checked = false;
        syncSecretClear(clearPasshashCheck, settings.prtgHasPasshash);
    }

    const passhashHint = document.getElementById('prtg-passhash-hint');
    if (passhashHint) {
        passhashHint.textContent = undecryptableSecretHint(settings, 'passhash', 'passhash') ?? (settings.prtgHasPasshash
            ? '已設定 passhash；留空儲存＝沿用既有 passhash，輸入新值才會覆蓋。'
            : '尚未設定 passhash。');
    }

    syncPrtgAuthFields();

    document.getElementById('prtg-ignore-ssl').checked = Boolean(settings.prtgIgnoreSslErrors);
    document.getElementById('prtg-trusted-cert').value = settings.prtgTrustedCertificateSha256 ?? '';
    document.getElementById('prtg-timeout-seconds').value = settings.prtgTimeoutSeconds ?? 60;
    document.getElementById('prtg-fetch-concurrency').value = settings.prtgFetchConcurrency ?? 2;
    document.getElementById('prtg-backfill-days').value = settings.prtgBackfillDays ?? 30;
    document.getElementById('prtg-retention-days').value = settings.prtgRetentionDays ?? 180;
    document.getElementById('prtg-sensor-type-whitelist').value =
        (settings.prtgSensorTypeWhitelist ?? []).join('\n');
    document.getElementById('prtg-sensor-type-category-overrides').value =
        (settings.prtgSensorTypeCategoryOverrides ?? []).join('\n');


    prtgEnabled = Boolean(settings.prtgEnabled);
    prtgStructureConfigured = Boolean(settings.prtgUrl?.trim()) && settings.prtgCredentialState === 'ok';
    document.getElementById('prtg-enabled').checked = prtgEnabled;
    const scopeSelect = document.getElementById('prtg-value-fetch-scope');
    if (scopeSelect) {
        scopeSelect.value = toScopeSelectValue(prtgEnabled, settings.prtgValueFetchScope);
        syncScopeFields();
    }
    const strategySelect = document.getElementById('prtg-fetch-strategy');
    if (strategySelect) {
        strategySelect.value = settings.prtgFetchStrategy === 'aggressive' ? 'aggressive' : 'conservative';
        syncStrategyHint();
    }
    syncStructureSyncGate();
    const extraHosts = document.getElementById('prtg-value-fetch-extra-hosts');
    if (extraHosts) extraHosts.value = (settings.prtgValueFetchExtraHosts ?? []).join('\n');
    document.getElementById('prtg-scope-estimate-result')?.replaceChildren();
    document.getElementById('prtg-snapshot-estimate-result')?.replaceChildren();

    document.getElementById('prtg-test-result').replaceChildren();
    renderUpdatedAt(document.getElementById('prtg-config-updated'), settings);
}

/**
 * 載入指示掛在「最後更新」那行（回饋第 45 輪 B7）：與 settings.js 同一個理由——
 * 這區塊是表單，骨架列會把表單節點整片換掉，只能用行內 spinner。
 */
async function loadSettings() {
    const statusEl = document.getElementById('prtg-config-updated');
    if (statusEl) renderSpinner(statusEl, '載入設定中…');
    await guardLoad(statusEl, loadPrtgSettings);
}

async function loadPrtgSettings() {
    setupState.settingsLoading = true;
    renderSetupSummary();
    try {
        const settings = await api.get('/api/admin/settings');
        historyRetentionDays = settings.retentionDays;
        renderPrtgFields(settings);
        setupState.settings = settings;
    } catch (error) {
        setupState.settings = null;
        throw error;
    } finally {
        setupState.settingsLoading = false;
        renderSetupSummary();
    }
}

/**
 * 數值取數對象切換：只有「觸發主機＋指定清單」需要主機名稱輸入框；
 * 關閉擷取或保守策略時不用夜間數值範圍，一併藏起估算按鈕。
 * 用 classList 切換而非 style.display（同本頁認證方式切換的既有作法）。
 */
function syncScopeFields() {
    const scope = document.getElementById('prtg-value-fetch-scope')?.value ?? 'triggered';
    const off = !document.getElementById('prtg-enabled')?.checked;
    const conservative = document.getElementById('prtg-fetch-strategy')?.value !== 'aggressive';
    document.getElementById('prtg-value-fetch-extra-hosts-group')
        ?.classList.toggle('d-none', off || conservative || scope !== 'triggered-plus-list');
    document.getElementById('prtg-scope-estimate-btn')?.classList.toggle('d-none', off);
    if (off || conservative) {
        document.getElementById('prtg-scope-estimate-result')?.replaceChildren();
        document.getElementById('prtg-snapshot-estimate-result')?.replaceChildren();
    }
}

/**
 * 取數策略切換：激進策略顯示警告區塊（負載較高提示）。
 */
function syncStrategyHint() {
    const select = document.getElementById('prtg-fetch-strategy');
    const isAggressive = (select ? select.value : '') === 'aggressive';
    document.getElementById('prtg-strategy-aggressive-hint')
        ?.classList.toggle('d-none', !isAggressive);

    const scopeSelect = document.getElementById('prtg-value-fetch-scope');
    const inapplicableHint = document.getElementById('prtg-scope-inapplicable-hint');
    if (scopeSelect) {
        scopeSelect.disabled = !isAggressive;
    }
    if (inapplicableHint) {
        inapplicableHint.textContent = prtgScopeInapplicableText(false);
        inapplicableHint.classList.toggle('d-none', isAggressive);
    }
    syncScopeFields();
}

/** 鏡像同步以已儲存的 PRTG 位址與認證為準；取樣停用不會阻擋手動更新結構。 */
function syncStructureSyncGate() {
    const btn = document.getElementById('prtg-structure-sync-btn');
    if (btn) btn.disabled = !prtgStructureConfigured || structureSyncRunning;
    document.getElementById('prtg-structure-sync-disabled-hint')
        ?.classList.toggle('d-none', prtgStructureConfigured);
}

function bindScopeControls() {
    document.getElementById('prtg-enabled')?.addEventListener('change', syncScopeFields);
    const select = document.getElementById('prtg-value-fetch-scope');
    if (select) select.addEventListener('change', syncScopeFields);

    const strategySelect = document.getElementById('prtg-fetch-strategy');
    if (strategySelect) strategySelect.addEventListener('change', () => {
        syncStrategyHint();
        const aggressive = strategySelect.value === 'aggressive';
        document.getElementById('prtg-fetch-concurrency').value = aggressive ? '4' : '2';
        document.getElementById('prtg-timeout-seconds').value = aggressive ? '120' : '60';
        document.getElementById('prtg-strategy-suggested-hint')?.classList.remove('d-none');
    });

    const button = document.getElementById('prtg-scope-estimate-btn');
    const result = document.getElementById('prtg-scope-estimate-result');
    if (!button || !result) return;

    button.addEventListener('click', async () => {
        const restore = withBusy(button, '估算中');
        result.replaceChildren();
        result.className = '';
        const snapshotResult = document.getElementById('prtg-snapshot-estimate-result');
        snapshotResult?.replaceChildren();

        try {
            // 估算的是「目前選的模式」而非已儲存的模式——管理者是在決定要不要改設定。
            const scope = document.getElementById('prtg-value-fetch-scope')?.value ?? 'triggered';
            const strategy = document.getElementById('prtg-fetch-strategy')?.value ?? 'conservative';
            const res = await api.get(
                `/api/admin/settings/prtg-fetch-scope/estimate?scope=${encodeURIComponent(scope)}`,
                { silent: true });

            if (!res.success) {
                result.className = '';
                result.replaceChildren(statusNote('error', res.errorMessage || '估算失敗。'));
                return;
            }

            if (snapshotResult) {
                const snapBase = `快照（不受數值取數對象影響）：${formatNumber(res.snapshotTargets)} 顆感測器，每天約 ${formatNumber(res.snapshotRowsPerDay)} 列，保留 ${res.snapshotRetentionDays} 天約 ${formatNumber(res.snapshotRowsAtRetention)} 列`;
                const batches = `每輪 ${formatNumber(res.snapshotBatchCount)} 批（每批最多 100 顆）`;
                if (res.snapshotWarning) {
                    snapshotResult.className = 'd-block';
                    snapshotResult.replaceChildren(statusNote('warning', `${snapBase}，${batches}——${res.snapshotWarning}`));
                } else {
                    snapshotResult.className = 'lf-text-meta d-block';
                    snapshotResult.textContent = `${snapBase}，${batches}`;
                }
            }

            if (scope === 'triggered') {
                if (strategy !== 'aggressive') {
                    result.className = 'lf-text-meta';
                    result.textContent = '保守策略不執行夜間逐 sensor 取數；快照規模已列於上方。';
                    return;
                }
                result.className = 'lf-text-meta';
                result.textContent = '只抓觸發主機：數量逐日變動，事前無法估算。';
                return;
            }

            if (strategy !== 'aggressive') {
                result.className = 'lf-text-meta';
                result.textContent = '保守策略不執行夜間逐 sensor 取數；快照規模已列於上方。';
                return;
            }

            // 觸發主機那一半事前算不出來，估的只有指定清單——要說清楚，否則會被讀成整個模式的規模
            const prefix = scope === 'triggered-plus-list' ? '指定清單部分：' : '';
            const base = `${prefix}主機 ${formatNumber(res.hosts)} 台、device ${formatNumber(res.devices)} 個、` +
                         `sensor ${formatNumber(res.sensors)} 個/晚`;

            result.className = '';
            result.replaceChildren(statusNote(res.warning ? 'warning' : 'success', res.warning ? `${base}——${res.warning}` : base));
        } catch (error) {
            result.className = '';
            result.replaceChildren(statusNote('error', error?.message || '估算失敗。'));
        } finally {
            restore();
        }
    });
}


/** 測試連線回報的伺服器憑證指紋（http 連線或 TLS 前就失敗時沒有）：長字串，放在可任意斷行的容器 */
function presentedFingerprint(sha256) {
    if (!sha256) return null;
    const line = document.createElement('div');
    line.className = 'lf-text-meta lf-break-anywhere mt-1';
    line.append('伺服器出示的憑證指紋：');
    const value = document.createElement('span');
    value.className = 'lf-text-data';
    value.textContent = sha256;
    line.append(value);
    return line;
}

/** 與後端 ServerCertificateTrust.TryNormalize 同一套寫法，只用來比對「是否等於已存值」 */
function normalizeFingerprint(value) {
    // 多個指紋以逗號、分號或換行分隔；各自去掉冒號、空白、連字號並轉大寫，重複的只留一個，以逗號接回
    const pins = (value ?? '').split(/[,;\r\n]/)
        .map(token => token.replace(/[:\s-]/g, '').toUpperCase())
        .filter(Boolean);
    return [...new Set(pins)].join(',');
}

function bindPrtgTest() {
    const button = document.getElementById('prtg-test-btn');
    if (!button) return;

    button.addEventListener('click', async () => {
        const url = document.getElementById('prtg-url').value.trim();
        if (!url) {
            toast('請先輸入 PRTG 位址。', 'warning');
            return;
        }

        const resultEl = document.getElementById('prtg-test-result');
        const restore = withBusy(button, '測試中');
        try {
            const result = await api.post('/api/admin/settings/prtg-test', {
                url,
                authMode: document.getElementById('prtg-auth-mode')?.value ?? 'token',
                username: document.getElementById('prtg-username')?.value.trim() ?? '',
                password: document.getElementById('prtg-password')?.value || null,
                passhash: document.getElementById('prtg-passhash')?.value || null,
                apiToken: document.getElementById('prtg-api-token').value || null,
                ignoreSslErrors: document.getElementById('prtg-ignore-ssl').checked,
                trustedCertificateSha256: document.getElementById('prtg-trusted-cert').value.trim(),
                timeoutSeconds: Number(document.getElementById('prtg-timeout-seconds').value) || 60
            }, { silent: true });

            const saved = setupState.settings;
            const matchesSaved = saved && url === saved.prtgUrl
                && (document.getElementById('prtg-auth-mode')?.value ?? 'token') === (saved.prtgAuthMode || 'token')
                && (document.getElementById('prtg-username')?.value.trim() ?? '') === (saved.prtgUsername ?? '')
                && !document.getElementById('prtg-api-token')?.value
                && !document.getElementById('prtg-password')?.value
                && !document.getElementById('prtg-passhash')?.value
                && !document.getElementById('prtg-clear-token')?.checked
                && !document.getElementById('prtg-clear-password')?.checked
                && !document.getElementById('prtg-clear-passhash')?.checked
                && Boolean(document.getElementById('prtg-ignore-ssl')?.checked) === Boolean(saved.prtgIgnoreSslErrors)
                && normalizeFingerprint(document.getElementById('prtg-trusted-cert')?.value) === (saved.prtgTrustedCertificateSha256 ?? '')
                && (Number(document.getElementById('prtg-timeout-seconds')?.value) || 60) === (saved.prtgTimeoutSeconds ?? 60);
            let text = result.elapsedMs != null
                ? `${result.message}（耗時 ${result.elapsedMs}ms）`
                : `${result.message}`;
            if (result.success && !matchesSaved) text += '；本次測試使用未儲存的表單值，請儲存後重測以確認實際執行設定。';
            // 這兩個欄位在「擷取參數」頁籤，「連線」頁籤的儲存不含它們；測試讀的是兩頁籤的目前值
            const certDiffers = Boolean(document.getElementById('prtg-ignore-ssl')?.checked) !== Boolean(saved?.prtgIgnoreSslErrors)
                || normalizeFingerprint(document.getElementById('prtg-trusted-cert')?.value) !== (saved?.prtgTrustedCertificateSha256 ?? '');
            if (certDiffers) text += '；信任的憑證指紋與忽略憑證錯誤要在「擷取參數」頁籤儲存，這裡的儲存不含這兩項。';
            resultEl.className = '';
            resultEl.replaceChildren(...[statusNote(result.success ? 'success' : 'error', text),
                presentedFingerprint(result.presentedCertificateSha256)].filter(Boolean));
        } catch (error) {
            resultEl.className = '';
            resultEl.replaceChildren(statusNote('error', error?.message || '測試連線失敗。'));
        } finally {
            restore();
        }
    });
}

async function savePrtgSettings(payload) {
    try {
        return await api.put('/api/admin/settings/prtg', {
            ...payload, expectedRevision: setupState.settings?.revision
        });
    } catch (error) {
        if (error.status === 409 && await confirmAction({
            title: '設定已由其他作業更新',
            message: '本次沒有儲存，您的輸入仍保留。重新載入會以最新設定取代目前輸入，是否重新載入？',
            confirmText: '重新載入', cancelText: '保留目前輸入'
        })) await loadSettings();
        throw error;
    }
}

function bindConnectionForm() {
    const form = document.getElementById('prtg-connection-form');
    const saveButton = document.getElementById('prtg-connection-save');
    if (!form || !saveButton) return;

    document.getElementById('prtg-auth-mode')?.addEventListener('change', syncPrtgAuthFields);

    form.addEventListener('submit', async event => {
        event.preventDefault();

        const restore = withBusy(saveButton, '儲存中');
        try {
            const url = document.getElementById('prtg-url').value.trim();
            const authMode = document.getElementById('prtg-auth-mode')?.value ?? 'token';
            const username = document.getElementById('prtg-username')?.value.trim() ?? '';
            const password = document.getElementById('prtg-password')?.value || null;
            const clearPassword = document.getElementById('prtg-clear-password')?.checked ?? false;
            const passhash = document.getElementById('prtg-passhash')?.value || null;
            const clearPasshash = document.getElementById('prtg-clear-passhash')?.checked ?? false;
            const apiToken = document.getElementById('prtg-api-token')?.value || null;
            const clearApiToken = document.getElementById('prtg-clear-token')?.checked ?? false;

            const payload = {
                prtgUrl: url,
                prtgAuthMode: authMode,
                prtgUsername: username,
                prtgPassword: password,
                clearPrtgPassword: clearPassword,
                prtgPasshash: passhash,
                clearPrtgPasshash: clearPasshash,
                prtgApiToken: apiToken,
                clearPrtgApiToken: clearApiToken
            };

            await savePrtgSettings(payload);
            toast('已儲存', 'success');
            await loadSettings();
        } catch {
            // 錯誤訊息已由 api.js 以 toast 顯示
        } finally {
            restore();
        }
    });
}

/** 讀數字欄位：空白或非數字才回 fallback，0 是合法值（例如可用記憶體門檻）不可被 `||` 吞掉。 */

function bindParamsForm() {
    const form = document.getElementById('prtg-params-form');
    const saveButton = document.getElementById('prtg-params-save');
    if (!form || !saveButton) return;

    form.addEventListener('submit', async event => {
        event.preventDefault();

        const prtgRetentionDays = Number(document.getElementById('prtg-retention-days')?.value) || 180;
        if (historyRetentionDays != null && prtgRetentionDays > historyRetentionDays) {
            toast('PRTG 資料保留天數不可大於歷史資料保留天數。', 'warning');
            return;
        }

        const restore = withBusy(saveButton, '儲存中');
        try {
            const ignoreSsl = document.getElementById('prtg-ignore-ssl').checked;
            const timeoutSeconds = Number(document.getElementById('prtg-timeout-seconds').value) || 60;
            const fetchConcurrency = Number(document.getElementById('prtg-fetch-concurrency').value) || 2;
            const backfillDays = Number(document.getElementById('prtg-backfill-days').value) || 30;

            const scopeValue = document.getElementById('prtg-value-fetch-scope')?.value ?? 'triggered';
            const enabled = document.getElementById('prtg-enabled').checked;
            const fetchStrategy = document.getElementById('prtg-fetch-strategy')?.value || 'conservative';

            const payload = {
                prtgEnabled: enabled,
                prtgFetchStrategy: fetchStrategy,
                prtgIgnoreSslErrors: ignoreSsl,
                prtgTrustedCertificateSha256: document.getElementById('prtg-trusted-cert').value.trim(),
                prtgTimeoutSeconds: timeoutSeconds,
                prtgFetchConcurrency: fetchConcurrency,
                prtgBackfillDays: backfillDays,
                prtgRetentionDays: prtgRetentionDays,
                prtgSensorTypeWhitelist: collectLines('prtg-sensor-type-whitelist'),
                prtgSensorTypeCategoryOverrides: collectLines('prtg-sensor-type-category-overrides'),
                prtgValueFetchExtraHosts: collectLines('prtg-value-fetch-extra-hosts'),
                // 關閉時整個鍵不送：範圍留著原值，下次重新啟用不必再選一次
                ...(enabled ? { prtgValueFetchScope: scopeValue } : {})
            };

            await savePrtgSettings(payload);
            toast('已儲存', 'success');
            await loadSettings();
            if (enabled && await confirmAction({
                title: '擷取參數已儲存',
                message: '要現在同步 PRTG 結構與主機對應嗎？這會讓新主機較快進入監看範圍。',
                confirmText: '現在同步',
                confirmVariant: 'primary'
            })) {
                document.getElementById('prtg-structure-sync-btn')?.click();
            }
        } catch {
            // 錯誤訊息已由 api.js 以 toast 顯示
        } finally {
            restore();
        }
    });
}

function notifyRemapWarning(res) {
    if (res && res.remapWarning) {
        toast(res.remapWarning, 'warning');
    }
}

/** 主機對應摘要的計數是純數字；只有衝突主機大於 0 需要處理，才加警示標記（DESIGN-SYSTEM §8.8） */
function mirrorConflictClass(count) {
    return (count ?? 0) > 0 ? 'lf-badge lf-badge--warning' : 'lf-text-data';
}

function renderPrtgMirror(data) {
    if (!data) return;

    const setTxt = (id, text) => {
        const el = document.getElementById(id);
        if (el) el.textContent = text;
    };

    setTxt('prtg-mirror-mapped-hosts', formatNumber(data.mappedHosts));
    setTxt('prtg-mirror-sensor-count', formatNumber(data.sensorCount));
    setTxt('prtg-mirror-last-device-sync', `結構最後同步：${data.lastDeviceSync ? formatDateTime(data.lastDeviceSync) : '-'}`);
    setTxt('prtg-mirror-last-sensor-sync', `最後同步：${data.lastSensorSync ? formatDateTime(data.lastSensorSync) : '-'}`);
    setTxt('prtg-mirror-last-value-at', `數值：${data.lastValueAt ? formatDateTime(data.lastValueAt) : '-'}`);
    setTxt('prtg-mirror-last-state-change-at', `狀態變更：${data.lastStateChangeAt ? formatDateTime(data.lastStateChangeAt) : '-'}`);

    const snapEl = document.getElementById('prtg-mirror-snapshot');
    let snapText;
    // 退避、暫停或取樣不足任一成立就以警示色顯示整列
    let snapAlert = false;
    if (!data.snapshotLastAt) {
        snapText = '數值快照：本次啟動後尚無成功取樣';
    } else {
        snapText = `數值快照：最近 ${formatDateTime(data.snapshotLastAt)}，${formatNumber(data.snapshotSensors)} 顆，間隔 ${data.snapshotIntervalMinutes} 分鐘`;
        if (data.snapshotBackingOff) {
            snapText += `（PRTG 連續失敗 ${data.snapshotConsecutiveFailures} 次，已自動拉長間隔）`;
            snapAlert = true;
        }
    }
    if (data.snapshotSkipReason) {
        snapText += `（目前暫停：${data.snapshotSkipReason}）`;
        snapAlert = true;
    }
    if (data.snapshotAlertText) {
        snapText += `；${data.snapshotAlertText}`;
        snapAlert = true;
    }
    snapEl?.classList.toggle('lf-text-alert', snapAlert);
    if (data.snapshotPendingSamples > 0)
        snapText += `；等待寫入 ${formatNumber(data.snapshotPendingSamples)} 筆（含本小時樣本）`;
    setTxt('prtg-mirror-snapshot', snapText);
    setupState.snapshotAlert = data.snapshotAlert ?? 'none';
    renderSetupSummary();
    getCurrentUser().then(user => renderSnapshotArchive(data.snapshotJournal, user)).catch(() => renderSnapshotArchive(null, null));

    setTxt('prtg-mirror-map-date', `對應基準日：${data.mapDate ? formatDate(data.mapDate) : '無'}`);
    setTxt('prtg-mirror-map-conflict', formatNumber(data.conflictHosts));
    const conflictEl = document.getElementById('prtg-mirror-map-conflict');
    if (conflictEl) conflictEl.className = mirrorConflictClass(data.conflictHosts);
    setTxt('prtg-mirror-map-unmatched', formatNumber(data.unmappedHosts));
    setTxt('prtg-mirror-map-name-mismatch', formatNumber(data.nameMismatchHosts));
    setTxt('prtg-mirror-ip-exclude-count', formatNumber(data.ipExcludeCount || 0));
    setTxt('prtg-mirror-whitelist-count', formatNumber(data.whitelistSensorCount));
    setTxt('prtg-mirror-whitelist-mapped', formatNumber(data.onMappedDeviceCount));

    renderGapFill(document.getElementById('prtg-mirror-gapfill'), data.valueGapFill, { formatNumber, formatDateTime });
    renderPrtgFreshness(data.freshness ?? []);
}

/** 鏡像頁「擷取紀錄」：各類資料最後一次成功擷取；連續取得 0 筆的列加警示 */
function renderPrtgFreshness(items) {
    const el = document.getElementById('prtg-mirror-freshness');
    if (!el) return;
    renderTable(el, {
        columns: [
            { title: '類別', render: f => prtgFreshnessLabel(f.category) },
            { title: '最後成功', render: f => formatDateTime(f.lastSuccessAt) },
            {
                title: '取得筆數',
                render: f => {
                    if (!f.suspicious) return formatNumber(f.lastCount);
                    const warn = document.createElement('span');
                    warn.className = 'lf-text-alert';
                    warn.textContent = `${formatNumber(f.lastCount)}（連續 ${f.zeroStreak} 次取得 0 筆）`;
                    return warn;
                }
            }
        ],
        rows: items,
        empty: { title: '尚無擷取紀錄', hint: '結構同步、快照或取數成功完成後會記錄在這裡。' }
    });
}

/** 停止原因碼的說明（鏡像狀態一行與確認對話共用）。 */
const SNAPSHOT_STOP_LABELS = {
    'database-mismatch': '待寫檔記載的資料庫與目前資料庫不同（資料庫曾重建或換檔）',
    'source-changed': 'PRTG 來源位址或世代變更後，舊樣本仍待處理',
    unavailable: '待寫檔無法讀寫或驗證未通過'
};

/** 「封存舊待寫資料並重新開始」按鈕只給 Maintain 且 ViewAll、且後端判定可封存的人。 */
function canShowSnapshotArchive(user, journal) {
    return Boolean(journal?.stopped && journal.canArchive)
        && hasCapability(user, 'Maintain') && hasCapability(user, 'ViewAll');
}

function snapshotArchiveConfirmMessage(journal) {
    const range = journal.earliest && journal.latest
        ? `${formatDateTime(journal.earliest)} 至 ${formatDateTime(journal.latest)}`
        : '無樣本';
    return `停止原因：${SNAPSHOT_STOP_LABELS[journal.stopCode] ?? journal.stopCode}。`
        + `\n將放棄 ${formatNumber(journal.rows)} 筆舊樣本（${range}，其中 ${formatNumber(journal.rowsInReplayWindow)} 筆仍在重播期限內），不會寫進目前資料庫。`
        + `\n舊檔會整個搬到封存夾，不會刪除：${journal.archiveLocation ?? '待寫目錄旁的封存夾'}。`
        + '\n封存後立即重新開始採集。';
}

/** 鏡像狀態「數值快照」那一行旁的封存入口；不可封存時只顯示原因說明。 */
function renderSnapshotArchive(journal, user) {
    const host = document.getElementById('prtg-mirror-snapshot-archive');
    if (!host) return;
    host.replaceChildren();
    if (!journal?.stopped) return;
    const note = document.createElement('div');
    note.className = 'lf-text-meta';
    note.textContent = `快照已停止：${SNAPSHOT_STOP_LABELS[journal.stopCode] ?? journal.stopCode}。`;
    host.appendChild(note);
    if (!journal.canArchive) {
        if (journal.cannotArchiveReason) {
            const reason = document.createElement('div');
            reason.className = 'lf-text-meta';
            reason.textContent = journal.cannotArchiveReason;
            host.appendChild(reason);
        }
        return;
    }
    if (!canShowSnapshotArchive(user, journal)) return;
    const archive = makeButton('封存舊待寫資料並重新開始', {
        variant: 'outline-secondary',
        onClick: async () => {
            if (!await confirmAction({
                title: '封存舊待寫資料',
                message: snapshotArchiveConfirmMessage(journal),
                confirmText: '封存並重新開始',
                confirmVariant: 'primary'
            })) return;
            try {
                const result = await api.post('/api/prtg-snapshot-diagnostics/archive-journal', {});
                toast(`已放棄 ${formatNumber(result?.rows ?? 0)} 筆舊樣本，待寫檔已搬到 ${result?.location ?? '封存夾'}，快照重新開始`, 'success');
            } catch {
                // 錯誤訊息已由 api.js 以 toast 顯示
            }
            refreshPrtgMirror();
            loadSnapshotDiagnostics();
        }
    });
    archive.classList.add('mt-1');
    host.appendChild(archive);
}

const snapshotStateLabels = {
    stopped: '已停止：待寫檔無法使用',
    'no-targets': '無目標',
    healthy: '正常',
    'ok-covered': '歷史值補足',
    insufficient: '未達標',
    unknown: '資料未知'
};
const snapshotNextSteps = {
    stopped: '到 PRTG 維護 > 鏡像狀態封存舊待寫資料',
    'no-targets': '確認 PRTG 啟用狀態與監看目標。',
    healthy: '—',
    'ok-covered': '數值由歷史資料補足；請查看快照成功／嘗試與原因。',
    insufficient: '查看跳過或寫入失敗原因，並確認涵蓋率。',
    unknown: '目前無法判定；確認快照是否啟用及診斷資料是否已累積。'
};

function renderSnapshotDiagnostics(hours) {
    const host = document.getElementById('prtg-snapshot-diagnostics');
    if (!host) return;
    renderTable(host, {
        columns: [
            { title: '完整小時', render: row => formatDateTime(row.hour) },
            { title: '狀態', render: row => snapshotStateLabels[row.state] ?? '資料未知' },
            // 與「最近一次排程驗收」同一個數（core/prtg-acceptance.js 看 databaseUsableValues）：照表自己數要與驗收段一致
            { title: '品質達標列／目標', render: row => `${formatNumber(row.databaseUsableValues)} / ${row.targets < 0 ? '未知' : formatNumber(row.targets)}` },
            { title: '快照寫入', render: row => formatNumber(row.availableValues) },
            { title: '成功／嘗試', render: row => `${formatNumber(row.successes)} / ${formatNumber(row.attempts)}` },
            { title: '跳過／寫入失敗', render: row => `${formatNumber(row.skips)} / ${formatNumber(row.writeFailures)}` },
            { title: '原因', render: row => [
                ...Object.entries(row.reasons ?? {}).map(([reason, count]) => `${reason} (${formatNumber(count)})`),
                ...(row.failures ?? []).map(f => `${f.label} (${formatNumber(f.count)})`)
            ].join('、') || '—' },
            { title: '建議檢查', render: row => snapshotNextSteps[row.state] ?? snapshotNextSteps.unknown }
        ],
        rows: hours,
        empty: { title: '尚無完整小時資料', hint: '資料累積後會顯示最近 24 個完整小時。' }
    });
    const tableRegion = host.querySelector('.lf-table-wrap');
    if (tableRegion) {
        tableRegion.tabIndex = 0;
        tableRegion.setAttribute('role', 'region');
        tableRegion.setAttribute('aria-label', '快照診斷表格，可水平捲動');
    }
}

async function loadSnapshotDiagnostics() {
    const host = document.getElementById('prtg-snapshot-diagnostics');
    if (host) renderSpinner(host, '讀取快照診斷…');
    try {
        const response = await api.get('/api/prtg-snapshot-diagnostics', { silent: true });
        setupState.snapshotHours = response?.hours ?? [];
        renderSnapshotDiagnostics(setupState.snapshotHours);
    } catch {
        setupState.snapshotHours = null;
        if (host) renderError(host, { message: '快照診斷讀取失敗。請重新載入；不會呼叫 PRTG。', onRetry: loadSnapshotDiagnostics });
    }
    renderSetupSummary();
}

// ── PRTG 鏡像狀態與衝突處理 ──────────────────────────────────────────────

let conflictPage = 1;
let conflictPageSize = loadPageSize('prtg-conflicts');
const selectedConflictDeviceObjids = new Set();
let currentConflictItems = [];
// 讀衝突清單當時的對應版本，清單上的動作都送這一個：背景同步或「重試」會先換掉頁面的版本，
// 拿新版本配舊清單送出，會蓋掉使用者沒看到的指派
let conflictsRevision = null;
const conflictsGuard = createSeqGuard();

function clearConflictSelection(silent = false) {
    const hadSelection = selectedConflictDeviceObjids.size > 0;
    selectedConflictDeviceObjids.clear();
    updateConflictBatchBar();
    const selectAll = document.getElementById('prtg-conflict-select-all');
    if (selectAll) {
        selectAll.checked = false;
        selectAll.indeterminate = false;
    }
    if (!silent && hadSelection) {
        toast('換頁或重新整理已清空選取項目，避免隱藏選取。', 'info');
    }
}

function updateConflictBatchBar() {
    const count = selectedConflictDeviceObjids.size;
    const countEl = document.getElementById('prtg-conflict-selected-count');
    if (countEl) {
        countEl.textContent = `已選 ${count} 台`;
    }
    const submitBtn = document.getElementById('prtg-conflict-batch-submit');
    if (submitBtn) {
        submitBtn.disabled = (count === 0);
    }

    const selectAll = document.getElementById('prtg-conflict-select-all');
    if (selectAll) {
        if (currentConflictItems.length === 0) {
            selectAll.checked = false;
            selectAll.indeterminate = false;
        } else {
            const pageObjids = currentConflictItems.map(i => i.deviceObjid);
            const selectedOnPage = pageObjids.filter(id => selectedConflictDeviceObjids.has(id));
            if (selectedOnPage.length === pageObjids.length) {
                selectAll.checked = true;
                selectAll.indeterminate = false;
            } else if (selectedOnPage.length > 0) {
                selectAll.checked = false;
                selectAll.indeterminate = true;
            } else {
                selectAll.checked = false;
                selectAll.indeterminate = false;
            }
        }
    }
}

function renderConflictsLoading() {
    const container = document.getElementById('prtg-mirror-conflicts-table');
    if (!container) return;
    renderMirrorTableLoading(container);
}

// 鏡像、衝突、未對應主機、名稱不一致四塊一起重整（人工對應、IP 排除、批次指派後共用）
function refreshMirrorViews(conflictOptions) {
    return Promise.all([
        refreshPrtgMirror(),
        refreshConflicts(conflictPage, conflictOptions),
        refreshUnmappedHosts(unmappedPage),
        refreshNameMismatch()
    ]);
}


const STALE_MAPPING_TEXT = '對應剛被別人改過，已經換成最新的，請重新選一次。';

/**
 * 對應版本是整頁共用的一個：別人改過之後不重讀就永遠被擋。版本過期的 409 在這裡重讀對應與版本（不自動重送）。
 * 回 false＝不是這種情形（例如清除作業執行中同樣回 409），照一般失敗處理。
 * @param {*} [sent] 這次送出的版本：指派視窗送的是使用者看到資料當時的版本，不一定是頁面目前的
 */
async function recoverFromStaleMapping(error, sent = scopeRevision) {
    if (error?.status !== 409) return false;
    let latest;
    try {
        latest = await api.get('/api/admin/settings/prtg-scope-revision', { silent: true });
    } catch {
        return false;
    }
    if (latest === sent) return false;
    await refreshMirrorViews({ silentClear: true });
    return true;
}

/** 指派視窗裡的常駐訊息；空字串＝收起 */
function showStaleNote(id, text = STALE_MAPPING_TEXT) {
    const note = document.getElementById(id);
    if (!note) return;
    note.textContent = text;
    note.classList.toggle('d-none', !text);
}

/** 沒有指派視窗的送出點（批次、移除、排除）的失敗出口 */
async function reportMappingFailure(error, fallback, sent) {
    if (await recoverFromStaleMapping(error, sent)) toast(STALE_MAPPING_TEXT, 'warning');
    else toast(error && error.message ? error.message : fallback, 'danger');
}

// 三張清單（衝突／未對應／IP 排除）載入失敗的共用呈現：只差標籤、重試動作與是否有分頁區
function renderListError(containerId, label, errorMessage, retry, paginationId) {
    const container = document.getElementById(containerId);
    if (!container) return;
    renderError(container, {
        message: `載入${label}失敗：${errorMessage || '網路或伺服器錯誤'}`,
        onRetry: retry
    });
    if (paginationId) document.getElementById(paginationId)?.replaceChildren();
}

function renderConflictsError(errorMessage) {
    renderListError('prtg-mirror-conflicts-table', '衝突清單', errorMessage, () => refreshConflicts(conflictPage), 'prtg-conflicts-pagination');
}

function renderUnmappedHostsError(errorMessage) {
    renderListError('prtg-unmatched-table', '未對應主機清單', errorMessage, () => refreshUnmappedHosts(unmappedPage), 'prtg-unmatched-pagination');
}

async function refreshConflicts(page = conflictPage, options = {}) {
    const pageChanged = (page !== conflictPage);
    conflictPage = page;
    if (!options.preserveSelection) {
        clearConflictSelection(!pageChanged && options.silentClear === true);
    }
    renderConflictsLoading();
    const seq = conflictsGuard.next();
    try {
        // 先問版本再讀清單：反過來的話，兩次讀取之間別人的改動會配上新版本
        const revision = await api.get('/api/admin/settings/prtg-scope-revision', { silent: true });
        const res = await api.get(`/api/admin/settings/prtg-host-map?status=conflict&page=${page}&pageSize=${conflictPageSize}`, { silent: true });
        if (!conflictsGuard.isCurrent(seq)) return;
        const total = (res && res.total) ? res.total : 0;
        const totalPages = Math.ceil(total / conflictPageSize);

        if (conflictPage > totalPages && totalPages > 0) {
            return refreshConflicts(totalPages, options);
        }

        conflictsRevision = revision;
        currentConflictItems = (res && res.items) ? res.items : [];
        for (const item of currentConflictItems) item.nameMatched = res.nameMatched; // 整份回應一份，確認框逐裝置讀
        if (options.preserveSelection) {
            const visibleIds = new Set(currentConflictItems.map(i => i.deviceObjid));
            const hiddenCount = [...selectedConflictDeviceObjids].filter(id => !visibleIds.has(id)).length;
            for (const id of [...selectedConflictDeviceObjids]) {
                if (!visibleIds.has(id)) selectedConflictDeviceObjids.delete(id);
            }
            if (hiddenCount > 0) toast(`${hiddenCount} 台裝置已不在目前頁，已取消選取。`, 'info');
        }
        renderConflicts(currentConflictItems);
        renderConflictPagination(totalPages);
        updateConflictBatchBar();
    } catch (error) {
        if (!conflictsGuard.isCurrent(seq)) return;
        // 全站對應清單只開放可檢視全部主機的角色；受限角色看到的是權限說明，不是「載入失敗」——不走 renderListError 的失敗前綴
        if (error && error.status === 403) {
            renderError(document.getElementById('prtg-mirror-conflicts-table'), { message: '需要可檢視全部主機的權限才能查看衝突清單' });
            document.getElementById('prtg-conflicts-pagination')?.replaceChildren();
        } else {
            renderConflictsError(error && error.message ? error.message : '載入衝突清單失敗');
        }
    }
}

/** 衝突清單表頭的全選 checkbox：每次渲染重建，id 維持不變供 updateConflictBatchBar 同步勾選狀態 */
function buildConflictSelectAll() {
    const selectAll = document.createElement('input');
    selectAll.type = 'checkbox';
    selectAll.className = 'form-check-input';
    selectAll.id = 'prtg-conflict-select-all';
    selectAll.title = '全選目前頁';
    selectAll.setAttribute('aria-label', '全選目前頁');
    selectAll.addEventListener('change', () => {
        const shouldCheck = selectAll.checked;
        for (const item of currentConflictItems) {
            if (shouldCheck) {
                selectedConflictDeviceObjids.add(item.deviceObjid);
            } else {
                selectedConflictDeviceObjids.delete(item.deviceObjid);
            }
        }
        const rowCheckboxes = document.querySelectorAll('.prtg-conflict-row-check');
        for (const cb of rowCheckboxes) {
            cb.checked = shouldCheck;
        }
        updateConflictBatchBar();
    });
    return selectAll;
}

function renderConflicts(items) {
    const container = document.getElementById('prtg-mirror-conflicts-table');
    if (!container) return;

    renderTable(container, {
        columns: [
            {
                title: '選取',
                className: 'text-center lf-w-xxs',
                renderHeader: buildConflictSelectAll,
                render: item => {
                    const checkbox = document.createElement('input');
                    checkbox.type = 'checkbox';
                    checkbox.className = 'form-check-input prtg-conflict-row-check';
                    checkbox.value = String(item.deviceObjid);
                    checkbox.dataset.objid = String(item.deviceObjid);
                    checkbox.setAttribute('aria-label', `選取裝置 ${item.deviceObjid}`);
                    checkbox.checked = selectedConflictDeviceObjids.has(item.deviceObjid);
                    checkbox.addEventListener('change', () => {
                        if (checkbox.checked) {
                            selectedConflictDeviceObjids.add(item.deviceObjid);
                        } else {
                            selectedConflictDeviceObjids.delete(item.deviceObjid);
                        }
                        updateConflictBatchBar();
                    });
                    return checkbox;
                }
            },
            { title: 'Device', className: 'lf-w-lg', truncate: true, render: mirrorDeviceText },
            { title: 'IP', className: 'lf-w-md font-monospace', render: item => item.ip || '-' },
            { title: '衝突型別', className: 'lf-w-md', render: item => mirrorKindBadge(item) },
            { title: '說明', className: 'text-muted', render: item => item.note || '-' },
            { title: '操作', className: 'lf-w-mdl', render: mirrorAssignExcludeActions }
        ],
        rows: items || [],
        empty: { title: '無衝突項目', hint: '目前沒有需要人工處理的衝突；同步後若有一個 IP 對到多台主機，或裝置名稱對到多台主機，會列在這裡。', icon: null }
    });
}

function renderConflictPagination(totalPages) {
    const container = document.getElementById('prtg-conflicts-pagination');
    if (!container) return;

    renderPagination(container, {
        page: conflictPage,
        totalPages,
        onPage: page => {
            refreshConflicts(page);
        },
        pageSize: conflictPageSize,
        onPageSize: size => {
            conflictPageSize = size;
            savePageSize('prtg-conflicts', size);
            refreshConflicts(1);
        },
        pageSizeOptions: PAGE_SIZE_OPTIONS
    });
}

// ── PRTG 未對應主機（主機清單內沒有對應到 PRTG 的主機）──────────────────

let unmappedPage = 1;
let unmappedPageSize = loadPageSize('prtg-unmatched');

// 主機頁「沒有對應 PRTG」徽章帶來的定位（?focus=unmatched&hostId=N）。一次性：
// 只有進頁後第一次載入清單會帶 pinHostId，之後翻頁、重新整理都不再釘住
let unmatchedPinHostId = readUnmatchedFocusHostId();
let unmatchedPinApplied = false;   // 第一頁已跳轉高亮過；之後的翻頁只帶 pin 維持順序，不再捲動
// 由 bindUnmatchedControls 設定：展開未對應區塊並捲到定位（沿用徽章按鈕同一套，不另做捲動）
let jumpToUnmatchedSection = null;

function readUnmatchedFocusHostId() {
    const params = new URLSearchParams(location.search);
    if (params.get('focus') !== 'unmatched') return null;
    const hostId = Number(params.get('hostId'));
    return Number.isSafeInteger(hostId) && hostId > 0 ? hostId : null;
}

/** 移除 focus、hostId 參數但保留 hash（頁籤靠 #mirror），重新整理不再定位 */
function clearUnmatchedFocusParams() {
    const params = new URLSearchParams(location.search);
    params.delete('focus');
    params.delete('hostId');
    const query = params.toString();
    history.replaceState(history.state, '', `${location.pathname}${query ? `?${query}` : ''}${location.hash}`);
}

/** 清單載入成功後：跳到未對應區塊；該台確實排在第一筆才高亮那一列 1.5 秒 */
// 初次載入的區塊各自非同步回來，上方區塊長高會把已捲到的位置往下推：
// 從別頁跳過來要等全部載入結束才捲，否則畫面停在錯的地方。
let initialLoadSettled = false;
let afterInitialLoad = null;

function whenInitialLoadSettled(action) {
    if (initialLoadSettled) action();
    else afterInitialLoad = action;
}

function markInitialLoadSettled() {
    initialLoadSettled = true;
    afterInitialLoad?.();
    afterInitialLoad = null;
}

function revealPinnedUnmatchedHost(hostId, items) {
    jumpToUnmatchedSection?.();
    if (items.length === 0 || items[0].hostId !== hostId) return;
    const row = document.getElementById('prtg-unmatched-table')?.querySelector('tbody tr');
    if (!row) return;
    flash(row);
}

/** 鏡像清單表格的載入中佔位：spinner 置中，等待樣式與全站其他區塊一致（ui.js 的 renderSpinner） */
function renderMirrorTableLoading(container) {
    renderSpinner(container);
    container.firstElementChild.classList.add('justify-content-center', 'py-2');
}

/** 衝突清單的 Device 欄文字 */
function mirrorDeviceText(item) {
    return item.deviceName ? `${item.deviceObjid} ${item.deviceName}` : String(item.deviceObjid);
}

/** 衝突清單的型別徽章（衝突只剩 IP 對多主機、名稱對多主機兩種） */
function mirrorKindBadge(item) {
    if (item.conflictKind === 'multi-host') return statusBadge('IP 對多主機', 'info');
    if (item.conflictKind === 'hostname-multi') return statusBadge('名稱對多主機', 'warning');
    return statusBadge(item.conflictKind || '-', 'neutral');
}

/** 衝突清單的操作欄：指派＋排除此 IP */
function mirrorAssignExcludeActions(item) {
    const actions = document.createElement('span');

    const assignBtn = makeButton('指派', { variant: 'outline-primary', opens: 'dialog', onClick: () => openAssignModal(item) });
    assignBtn.classList.add('text-nowrap');
    actions.appendChild(assignBtn);

    const excludeBtn = makeButton('排除此 IP', { variant: 'outline-danger' });
    excludeBtn.classList.add('text-nowrap', 'ms-1');
    if (!item.ip) {
        excludeBtn.disabled = true;
        excludeBtn.title = '此 device 沒有 IP';
    } else {
        excludeBtn.addEventListener('click', async () => {
            if (!requireScopeRevision()) return;
            const seenRevision = conflictsRevision;
            const sameIpDeviceTotal = (item.sameIpDevices && item.sameIpDevices.length > 0) ? item.sameIpDevices.length : 1;
            const confirmed = await confirmAction({
                message: `將排除 IP ${item.ip}：此 IP 底下的 ${sameIpDeviceTotal} 台 PRTG device 都不會再進行主機對應與取數。`
            });
            if (!confirmed) return;
            try {
                const res = await api.put('/api/admin/settings/prtg-ip-excludes', { ip: item.ip, note: null, expectedScopeRevision: seenRevision }, { silent: true });
                toast('已排除此 IP', 'success');
                notifyRemapWarning(res);
                await refreshMirrorViews();
            } catch (error) {
                await reportMappingFailure(error, '排除失敗', seenRevision);
            }
        });
    }
    actions.appendChild(excludeBtn);
    return actions;
}

const UNMAPPED_REASON_TEXT = {
    'no-ip': '主機沒有 IP',
    'ip-excluded': 'IP 已排除',
    'conflict': '此 IP 由多台主機共用',
    'not-in-prtg': 'PRTG 找不到此 IP'
};

function renderUnmappedHostsLoading() {
    const container = document.getElementById('prtg-unmatched-table');
    if (!container) return;
    renderMirrorTableLoading(container);
}

async function refreshUnmappedHosts(page = unmappedPage) {
    unmappedPage = page;
    // 釘住：網址參數只讀一次（成功後清掉網址），但同一次停留的每一頁都帶同一個 pin——
    // 後端是「釘住那台＋其餘原順序」的整份排序，第 2 頁起不帶會變回原順序，漏一台、重複一台。載入失敗就放棄 pin。
    const pinHostId = unmatchedPinHostId;
    const firstPinnedLoad = pinHostId !== null && page === 1 && !unmatchedPinApplied;
    renderUnmappedHostsLoading();
    let loadedItems = null;
    try {
        const pinQuery = pinHostId !== null ? `&pinHostId=${pinHostId}` : '';
        const res = await api.get(`/api/admin/settings/prtg-unmapped-hosts?page=${unmappedPage}&pageSize=${unmappedPageSize}${pinQuery}`, { silent: true });
        const total = (res && res.total) ? res.total : 0;
        const totalPages = Math.ceil(total / unmappedPageSize);

        if (unmappedPage > totalPages && totalPages > 0) {
            return refreshUnmappedHosts(totalPages);
        }

        loadedItems = (res && res.items) ? res.items : [];
        renderUnmappedHosts(loadedItems);
        renderUnmappedHostsPagination(totalPages);
    } catch (error) {
        loadedItems = null;
        unmatchedPinHostId = null;
        renderUnmappedHostsError(error && error.message ? error.message : '載入未對應主機清單失敗');
    }
    if (firstPinnedLoad) {
        unmatchedPinApplied = true;
        clearUnmatchedFocusParams();
        // 載入失敗（含 403）不跳轉，錯誤態照常顯示
        if (loadedItems !== null) whenInitialLoadSettled(() => revealPinnedUnmatchedHost(pinHostId, loadedItems));
    }
}

function renderUnmappedHosts(items) {
    const container = document.getElementById('prtg-unmatched-table');
    if (!container) return;

    renderTable(container, {
        columns: [
            { title: '主機', className: 'lf-w-lg', truncate: true, render: item => item.hostName || `Host ID: ${item.hostId}` },
            { title: 'IP', className: 'lf-w-md font-monospace', render: item => item.ipAddress || '-' },
            {
                title: '原因',
                render: item => {
                    const box = document.createElement('span');
                    box.appendChild(document.createTextNode(UNMAPPED_REASON_TEXT[item.reason] || item.reason || '-'));
                    if (item.reason === 'conflict') {
                        const link = document.createElement('button');
                        link.type = 'button';
                        link.className = 'lf-nav-item lf-nav-item--inline ms-2';
                        link.textContent = '到衝突清單處理';
                        link.addEventListener('click', () => {
                            const target = document.getElementById('prtg-conflicts-section');
                            scrollToElement(target, { block: 'nearest' });
                        });
                        box.appendChild(link);
                    }
                    return box;
                }
            },
            {
                title: '動作',
                className: 'lf-w-mdl',
                render: item => {
                    const btn = makeButton('指派 PRTG 裝置', { variant: 'outline-primary', opens: 'dialog', onClick: () => openHostAssignModal(item) });
                    btn.classList.add('text-nowrap');
                    return btn;
                }
            }
        ],
        rows: items || [],
        empty: { title: '全部主機都已對應到 PRTG 裝置。', hint: '', icon: null }
    });
}

function renderUnmappedHostsPagination(totalPages) {
    const container = document.getElementById('prtg-unmatched-pagination');
    if (!container) return;

    renderPagination(container, {
        page: unmappedPage,
        totalPages,
        onPage: page => {
            refreshUnmappedHosts(page);
        },
        pageSize: unmappedPageSize,
        onPageSize: size => {
            unmappedPageSize = size;
            savePageSize('prtg-unmatched', size);
            refreshUnmappedHosts(1);
        },
        pageSizeOptions: PAGE_SIZE_OPTIONS
    });
}

// ── 名稱不一致（IP 已對上但 PRTG 名稱不同，只提醒）────────────────────────

async function refreshNameMismatch() {
    const section = document.getElementById('prtg-name-mismatch-section');
    const container = document.getElementById('prtg-name-mismatch-table');
    if (!section || !container) return;
    try {
        const items = await api.get('/api/admin/settings/prtg-name-mismatch', { silent: true });
        const rows = Array.isArray(items) ? items : [];
        section.classList.toggle('d-none', rows.length === 0);
        renderTable(container, {
            columns: [
                { title: '主機', className: 'lf-w-lg', truncate: true, render: item => item.hostName || `Host ID: ${item.hostId}` },
                { title: 'IP', className: 'lf-w-md font-monospace', render: item => item.ipAddress || '-' },
                { title: '提醒', className: 'text-muted', render: item => item.note || '-' }
            ],
            rows,
            empty: { title: '無名稱不一致的主機', hint: '', icon: null }
        });
    } catch (error) {
        // 只是提醒資訊：失敗時隱藏整區，不干擾主流程
        section.classList.add('d-none');
    }
}

function renderIpExcludes(items) {
    const container = document.getElementById('prtg-ip-excludes-table');
    if (!container) return;

    renderTable(container, {
        columns: [
            { title: 'IP', className: 'lf-w-md font-monospace', render: item => item.ip || '-' },
            { title: '備註', className: 'lf-text-meta', render: item => item.note || '-' },
            { title: '建立者', className: 'lf-w-md', render: item => item.createdBy || '-' },
            { title: '建立時間', className: 'lf-w-mdl', render: item => (item.createdAt ? formatDateTime(item.createdAt) : '-') },
            {
                title: '操作',
                className: 'lf-w-sm',
                render: item => {
                    const removeBtn = makeButton('移除', { variant: 'outline-danger' });
                    removeBtn.classList.add('text-nowrap');
                    removeBtn.addEventListener('click', async () => {
                        if (!requireScopeRevision()) return;
                        const seenRevision = scopeRevision;   // 確認框開著時版本可能更新
                        const confirmed = await confirmAction({
                            message: `確定要移除 IP ${item.ip} 的排除設定嗎？移除後此 IP 會恢復自動對應。`
                        });
                        if (!confirmed) return;
                        renderLoading(container, 3, { refresh: true });   // 理由見 renderManualMaps 的移除
                        try {
                            const res = await api.delete(`/api/admin/settings/prtg-ip-excludes/${encodeURIComponent(item.ip)}?expectedScopeRevision=${seenRevision}`, { silent: true });
                            toast('已移除 IP 排除設定', 'success');
                            notifyRemapWarning(res);
                            await refreshMirrorViews();
                        } catch (error) {
                            await reportMappingFailure(error, '移除失敗', seenRevision);
                            await refreshPrtgMirror();   // 重畫這張表才會解除停用
                        }
                    });
                    return removeBtn;
                }
            }
        ],
        rows: items || [],
        empty: { title: '無排除 IP', hint: '需要略過某個 IP 時，可從衝突清單點「排除此 IP」。', icon: null }
    });
}

function renderManualMaps(items) {
    const container = document.getElementById('prtg-mirror-manual-maps-table');
    if (!container) return;

    renderTable(container, {
        columns: [
            { title: 'Device Objid', className: 'lf-w-md font-monospace', render: item => String(item.deviceObjid) },
            { title: '主機', className: 'lf-w-lg', truncate: true, render: item => item.hostName || `Host ID: ${item.hostId}` },
            {
                title: '備註',
                className: 'text-muted',
                render: item => {
                    const note = document.createElement('span');
                    note.appendChild(document.createTextNode(item.note || '-'));
                    if (item.sameIpSkippedCount && item.sameIpSkippedCount > 0) {
                        const span = document.createElement('span');
                        span.className = 'text-muted ms-1';
                        span.textContent = `（同 IP 另有 ${item.sameIpSkippedCount} 台 device 已略過）`;
                        note.appendChild(span);
                    }
                    if (item.missingInMirror) {
                        const gone = statusBadge('PRTG 已無此裝置', 'warning');
                        gone.classList.add('ms-1');
                        note.appendChild(gone);
                    }
                    return note;
                }
            },
            { title: '建立者', className: 'lf-w-md', render: item => item.createdBy || '-' },
            {
                title: '操作',
                className: 'lf-w-sm',
                render: item => {
                    const removeBtn = makeButton('移除', { variant: 'outline-danger' });
                    removeBtn.classList.add('text-nowrap');
                    removeBtn.addEventListener('click', async () => {
                        if (!requireScopeRevision()) return;
                        const seenRevision = scopeRevision;   // 確認框開著時版本可能更新
                        const confirmed = await confirmAction({
                            message: `PRTG device ${item.deviceObjid} 目前對到 ${item.hostName || `Host ID: ${item.hostId}`}（人工指定）。` +
                                '確定要移除這個人工主機對應嗎？移除後此 device 會回到自動 IP 對應判定。'
                        });
                        if (!confirmed) return;
                        // 送出到重讀完之前，這張表的列與版本都是舊的：先停用，免得接著移除的下一筆被自己這一筆擋下
                        renderLoading(container, 3, { refresh: true });
                        try {
                            const res = await api.delete(`/api/admin/settings/prtg-manual-map/${item.deviceObjid}?expectedScopeRevision=${seenRevision}`, { silent: true });
                            toast('已移除人工對應', 'success');
                            notifyRemapWarning(res);
                            await refreshMirrorViews();
                        } catch (error) {
                            await reportMappingFailure(error, '移除失敗', seenRevision);
                            await refreshPrtgMirror();   // 重畫這張表才會解除停用
                        }
                    });
                    return removeBtn;
                }
            }
        ],
        rows: items || [],
        empty: { title: '無人工對應項目', hint: '需要手動指定主機時，可從衝突清單或未對應主機清單指派。', icon: null }
    });
}

let assignModal = null;
let assignHostWidget = null; // 無候選主機時的搜尋式主機下拉（有候選主機時為 null，走固定的候選 select）
let currentAssignItem = null;
let currentAssignRevision = null;   // 視窗打開當時衝突清單的版本
let currentFixedHostId = null;

async function openAssignModal(item) {
    const modalEl = document.getElementById('prtg-assign-modal');
    if (!modalEl) return;
    if (!assignModal) {
        assignModal = new bootstrap.Modal(modalEl);
    }

    currentAssignItem = item;
    currentAssignRevision = conflictsRevision;
    currentFixedHostId = null;

    const titleEl = document.getElementById('prtg-assign-modal-title');
    const ipText = item.ip || '無 IP';
    if (titleEl) {
        titleEl.textContent = `指派 device ${item.deviceObjid}（${ipText}）`;
    }

    document.getElementById('prtg-assign-note').value = '';
    showStaleNote('prtg-assign-stale', '');

    const deviceChoiceEl = document.getElementById('prtg-assign-device-choice');
    const hostFixedEl = document.getElementById('prtg-assign-host-fixed');
    const hostSelect = document.getElementById('prtg-assign-host');
    const hostSearchBox = document.getElementById('prtg-assign-host-search');
    const hostSelectGroup = document.getElementById('prtg-assign-host-select-group');
    const hostLabel = hostSelectGroup?.querySelector('label');

    deviceChoiceEl.replaceChildren();
    deviceChoiceEl.classList.add('d-none');
    hostFixedEl.replaceChildren();
    hostFixedEl.classList.add('d-none');
    if (hostSelectGroup) hostSelectGroup.classList.remove('d-none');

    const candidates = item.candidateHosts || [];
    assignHostWidget = null;
    hostSearchBox?.replaceChildren();

    // 依候選主機數量決定目標主機顯示
    if (candidates.length === 0) {
        // 沒有候選：關鍵字搜尋全站主機（伺服器端，最多 50 筆），選取值是 hostId
        assignHostWidget = searchableHostSelect({ platform: null, status: 'assignable', valueField: 'hostId', showIp: true, delay: 250 });
        assignHostWidget.select.id = 'prtg-assign-host-lookup';
        assignHostWidget.search.setAttribute('aria-label', '搜尋目標主機');
        hostSearchBox.appendChild(assignHostWidget.element);
        hostSearchBox.classList.remove('d-none');
        hostSelect.classList.add('d-none');
        if (hostLabel) hostLabel.htmlFor = 'prtg-assign-host-lookup';
        assignModal.show();
    } else {
        hostSearchBox?.classList.add('d-none');
        hostSelect.classList.remove('d-none');
        if (hostLabel) hostLabel.htmlFor = 'prtg-assign-host';

        hostSelect.replaceChildren(new Option('請選擇主機…', ''));
        for (const host of candidates) {
            const option = document.createElement('option');
            option.value = String(host.hostId);
            option.textContent = `${host.hostName}${host.ipAddress ? ` (${host.ipAddress})` : ''}`;
            if (item.hostName && host.hostName === item.hostName) {
                option.selected = true;
            }
            hostSelect.appendChild(option);
        }
        assignModal.show();
    }
}

// ── 依主機指派（主機端發起：選主機 → 搜尋 PRTG 裝置 → 指派）──────────────

let hostAssignModal = null;
let hostAssignTarget = null;
let hostAssignSelectedObjid = null;
let hostAssignSelectedDevice = null;
// 搜尋當時的對應版本：視窗開著時背景同步會更新頁面的版本，拿新版本送出就會蓋掉使用者沒看到的指派
let hostAssignRevision = null;
const hostAssignSearchGuard = createSeqGuard();

function openHostAssignModal(host) {
    const modalEl = document.getElementById('prtg-host-assign-modal');
    if (!modalEl) return;
    if (!hostAssignModal) hostAssignModal = new bootstrap.Modal(modalEl);

    hostAssignTarget = host;
    hostAssignSelectedObjid = null;
    hostAssignSearchGuard.next();
    document.getElementById('prtg-host-assign-host').textContent = host.hostName || `Host ID: ${host.hostId}`;
    document.getElementById('prtg-host-assign-ip').textContent = host.ipAddress || '無 IP';
    // 使用者最常照 IP 找，預設帶入主機 IP
    document.getElementById('prtg-host-assign-query').value = host.ipAddress || '';
    document.getElementById('prtg-host-assign-note').value = '';
    showStaleNote('prtg-host-assign-stale', '');
    document.getElementById('prtg-host-assign-results').replaceChildren();
    document.getElementById('prtg-host-assign-more').classList.add('d-none');
    document.getElementById('prtg-host-assign-submit').disabled = true;
    hostAssignModal.show();
    // 使用者最常照主機 IP 找：有 IP 就直接搜一次，結果出來即可選
    if ((host.ipAddress || '').trim().length >= 2) searchPrtgDevicesForHost();
}

async function searchPrtgDevicesForHost() {
    const input = document.getElementById('prtg-host-assign-query');
    const box = document.getElementById('prtg-host-assign-results');
    const moreEl = document.getElementById('prtg-host-assign-more');
    const q = (input.value || '').trim();
    if (q.length < 2) {
        toast('請至少輸入 2 個字再搜尋', 'warning');
        return;
    }
    const seq = hostAssignSearchGuard.next();
    hostAssignSelectedObjid = null;
    document.getElementById('prtg-host-assign-submit').disabled = true;
    moreEl.classList.add('d-none');
    renderSpinner(box);
    try {
        // 先問版本再搜尋：頁面上的版本可能還沒跟上自己剛送出的那一筆
        const revision = await api.get('/api/admin/settings/prtg-scope-revision', { silent: true }).catch(() => scopeRevision);
        if (!hostAssignSearchGuard.isCurrent(seq)) return;
        hostAssignRevision = revision;
        const res = await api.get(`/api/admin/settings/prtg-devices/search?q=${encodeURIComponent(q)}`, { silent: true });
        if (!hostAssignSearchGuard.isCurrent(seq)) return;
        const items = ((res && res.items) ? res.items : []).slice(0, 20);
        box.replaceChildren();
        if (items.length === 0) {
            const empty = document.createElement('div');
            empty.className = 'lf-text-meta py-2';
            empty.textContent = '找不到符合的 PRTG 裝置。';
            box.appendChild(empty);
            return;
        }
        const list = document.createElement('div');
        list.className = 'list-group';
        for (const dev of items) {
            dev.nameMatched = res.nameMatched; // 整份回應一份，確認框逐裝置讀
            const label = document.createElement('label');
            label.className = 'list-group-item list-group-item-action d-flex gap-2 align-items-start small';
            const radio = document.createElement('input');
            radio.type = 'radio';
            radio.name = 'prtg-host-assign-device';
            radio.className = 'form-check-input mt-1';
            radio.value = String(dev.objid);
            radio.addEventListener('change', () => {
                hostAssignSelectedObjid = Number(dev.objid);
                hostAssignSelectedDevice = dev;
                document.getElementById('prtg-host-assign-submit').disabled = false;
            });
            const text = document.createElement('span');
            const name = document.createElement('span');
            name.className = 'fw-semibold';
            name.textContent = dev.name || String(dev.objid);
            const detail = document.createElement('span');
            detail.className = 'text-muted ms-2';
            detail.textContent = `${dev.groupPath || '-'}　${dev.ip || '無 IP'}`;
            text.append(name, detail);
            const current = currentAssignmentText(dev.current);
            if (current) {
                const line = document.createElement('span');
                line.className = 'd-block lf-text-meta';
                line.textContent = current;
                text.appendChild(line);
            }
            label.append(radio, text);
            list.appendChild(label);
        }
        box.appendChild(list);
        moreEl.classList.toggle('d-none', !(res && res.hasMore));
    } catch (error) {
        if (!hostAssignSearchGuard.isCurrent(seq)) return;
        renderError(box, {
            message: `搜尋失敗：${error && error.message ? error.message : '網路或伺服器錯誤'}`,
            onRetry: searchPrtgDevicesForHost
        });
    }
}

function bindHostAssignModal() {
    const form = document.getElementById('prtg-host-assign-form');
    const submitBtn = document.getElementById('prtg-host-assign-submit');
    const searchBtn = document.getElementById('prtg-host-assign-search');
    const input = document.getElementById('prtg-host-assign-query');
    if (!form || !submitBtn || !searchBtn || !input) return;

    searchBtn.addEventListener('click', searchPrtgDevicesForHost);
    input.addEventListener('keydown', event => {
        if (event.key === 'Enter') {
            event.preventDefault();
            searchPrtgDevicesForHost();
        }
    });

    form.addEventListener('submit', async event => {
        event.preventDefault();
        if (!hostAssignTarget || hostAssignSelectedObjid == null) {
            toast('請先搜尋並選擇一台 PRTG 裝置', 'warning');
            return;
        }
        if (!requireScopeRevision()) return;
        if (!await confirmReassignment([hostAssignSelectedDevice], hostAssignTarget.hostId, hostAssignTarget.hostName)) return;
        showStaleNote('prtg-host-assign-stale', '');
        const note = document.getElementById('prtg-host-assign-note').value.trim() || null;
        const label = `device ${hostAssignSelectedObjid} 指派給 ${hostAssignTarget.hostName || `主機 #${hostAssignTarget.hostId}`}`;
        const assignElement = document.getElementById('prtg-host-assign-modal');
        const restore = withBusy(submitBtn, '指派中', assignElement);
        const sameOpening = holdOpening(assignElement);
        const seenRevision = hostAssignRevision ?? scopeRevision;
        let stale = false;
        try {
            const res = await api.put('/api/admin/settings/prtg-manual-map', {
                expectedScopeRevision: seenRevision,
                deviceObjid: hostAssignSelectedObjid,
                hostId: hostAssignTarget.hostId,
                note
            }, { silent: true });
            toast(`已把 ${label}`, 'success');
            notifyRemapWarning(res);
            if (sameOpening()) hostAssignModal.hide();
            await Promise.all([refreshMirrorViews(), refreshScopePurge()]);
        } catch (error) {
            stale = await recoverFromStaleMapping(error, seenRevision) && sameOpening();
            if (!stale) reportSaveFailure(error, sameOpening, label);
        } finally {
            sameOpening.done();
            restore();
        }
        // 按鈕還原後才重搜：搜尋會清掉已選的裝置並停用送出鈕
        if (stale) {
            showStaleNote('prtg-host-assign-stale');
            // 送出鈕接著會停用、留不住焦點：先移到搜尋欄，Esc 與 Tab 才還在視窗裡
            document.getElementById('prtg-host-assign-query').focus();
            await searchPrtgDevicesForHost();
        }
    });
}

function bindAssignForm() {
    const form = document.getElementById('prtg-assign-form');
    const submitBtn = document.getElementById('prtg-assign-submit');
    if (!form || !submitBtn) return;

    form.addEventListener('submit', async event => {
        event.preventDefault();

        if (!currentAssignItem) return;

        const targetDeviceObjid = currentAssignItem.deviceObjid;

        let targetHostId = currentFixedHostId;
        if (!targetHostId) {
            const hostSelectVal = assignHostWidget ? assignHostWidget.getValue() : document.getElementById('prtg-assign-host').value;
            if (!hostSelectVal) {
                toast('請選擇目標主機', 'warning');
                return;
            }
            targetHostId = Number(hostSelectVal);
        }

        if (!requireScopeRevision()) return;
        const targetName = currentAssignItem.candidateHosts?.find(h => h.hostId === targetHostId)?.hostName ??
            assignHostWidget?.select.options[assignHostWidget.select.selectedIndex]?.textContent;
        if (!await confirmReassignment([currentAssignItem], targetHostId, targetName)) return;
        showStaleNote('prtg-assign-stale', '');
        const note = document.getElementById('prtg-assign-note').value.trim() || null;
        const label = `device ${targetDeviceObjid} 的指派`;

        const assignElement = document.getElementById('prtg-assign-modal');
        const restore = withBusy(submitBtn, '指派中', assignElement);
        const sameOpening = holdOpening(assignElement);
        const seenRevision = currentAssignRevision;
        try {
            const res = await api.put('/api/admin/settings/prtg-manual-map', {
                expectedScopeRevision: seenRevision,
                deviceObjid: targetDeviceObjid,
                hostId: targetHostId,
                note
            }, { silent: true });
            toast(`已指派 device ${targetDeviceObjid}`, 'success');
            notifyRemapWarning(res);
            if (sameOpening()) assignModal.hide();
            await Promise.all([
                refreshPrtgMirror(),
                refreshConflicts(conflictPage),
                refreshUnmappedHosts(unmappedPage),
                refreshNameMismatch(),
                refreshScopePurge()
            ]);
        } catch (error) {
            if (await recoverFromStaleMapping(error, seenRevision) && sameOpening()) {
                const latest = currentConflictItems.find(i => i.deviceObjid === targetDeviceObjid);
                if (latest) {
                    await reopenStaleAssign(latest);
                } else {
                    // 那一筆已經不在清單上：拿舊資料再送，確認框會漏掉別人剛指派的對象
                    if (sameOpening()) assignModal.hide();
                    toast(`對應剛被別人改過，device ${targetDeviceObjid} 已經不在目前的衝突清單。`, 'warning');
                }
            } else {
                reportSaveFailure(error, sameOpening, label);
            }
        } finally {
            sameOpening.done();
            restore();
        }
    });
}

/** 衝突清單指派被擋之後：視窗換成最新清單裡的那一筆（目標主機回到未選、備註保留） */
async function reopenStaleAssign(item) {
    const noteInput = document.getElementById('prtg-assign-note');
    const note = noteInput.value;
    await openAssignModal(item);
    // 清單回傳的主機名稱會讓下拉預選（共用 IP 時是編號最小那台），不是使用者剛選的那台
    document.getElementById('prtg-assign-host').value = '';
    noteInput.value = note;
    showStaleNote('prtg-assign-stale');
}

function bindConflictBatchControls() {
    // 全選 checkbox 在表頭，隨每次 renderConflicts 重建並自帶 change 處理（buildConflictSelectAll）

    const submitBtn = document.getElementById('prtg-conflict-batch-submit');
    // 目標主機：搜尋式下拉（伺服器端搜尋、最多 50 筆），選取值是 hostId
    // 靜態的 select 只是未啟用 JS 時的佔位，載入後換成搜尋式下拉並接手同一個 id（label for 照舊指向它）
    const hostPlaceholder = document.getElementById('prtg-conflict-batch-host');
    let hostSelect = null;
    if (hostPlaceholder) {
        const widget = searchableHostSelect({ platform: null, status: 'assignable', valueField: 'hostId', showIp: true, delay: 250 });
        widget.element.classList.add('lf-minw-md', 'mw-100');
        hostPlaceholder.replaceWith(widget.element);
        widget.select.id = 'prtg-conflict-batch-host';
        widget.search.setAttribute('aria-label', '搜尋目標主機');
        hostSelect = widget.select;
    }
    const noteInput = document.getElementById('prtg-conflict-batch-note');

    if (submitBtn) {
        submitBtn.addEventListener('click', async () => {
            const selectedIds = Array.from(selectedConflictDeviceObjids);
            if (selectedIds.length === 0) {
                toast('請先勾選欲指派的裝置', 'warning');
                return;
            }

            const hostIdVal = hostSelect?.value;
            if (!hostIdVal) {
                toast('請選擇目標主機', 'warning');
                return;
            }
            if (!requireScopeRevision()) return;
            const seenRevision = conflictsRevision;
            const targetHostId = Number(hostIdVal);
            const selectedHostText = hostSelect.options[hostSelect.selectedIndex]?.textContent || `主機 #${targetHostId}`;

            const warning = reassignmentWarning(
                currentConflictItems.filter(i => selectedConflictDeviceObjids.has(i.deviceObjid)), targetHostId, true);
            const confirmed = await confirmAction({
                message: `確認將已選取的 ${selectedIds.length} 台 PRTG 裝置指派給主機「${selectedHostText}」？` +
                    (warning ? `\n${warning}` : '')
            });
            if (!confirmed) return;

            const note = noteInput?.value.trim() || null;
            const restore = withBusy(submitBtn, '處理中');

            try {
                const res = await api.put('/api/admin/settings/prtg-manual-map/batch', {
                    hostId: targetHostId,
                    deviceObjids: selectedIds,
                    expectedScopeRevision: seenRevision,
                    note
                }, { silent: true });

                const succeeded = res?.succeededIds || [];
                const failedDeviceObjid = res?.failedDeviceObjid;
                const failureMessage = res?.failureMessage;
                const remapWarning = res?.remapWarning;

                for (const id of succeeded) {
                    selectedConflictDeviceObjids.delete(id);
                }

                if (!failedDeviceObjid) {
                    toast(`已成功指派 ${succeeded.length} 台裝置`, 'success');
                    if (noteInput) noteInput.value = '';
                } else {
                    const failMsg = `指派裝置 ${failedDeviceObjid} 失敗：${failureMessage || '儲存失敗'}。已成功 ${succeeded.length} 筆，其餘未處理。`;
                    toast(failMsg, 'danger');
                }

                if (remapWarning) {
                    toast(remapWarning, 'warning');
                }
                if (res?.auditWarning) {
                    toast(res.auditWarning, 'warning');
                }

                await refreshMirrorViews({ preserveSelection: true });
            } catch (error) {
                if (await recoverFromStaleMapping(error, seenRevision)) {
                    toast(STALE_MAPPING_TEXT, 'warning');
                } else {
                    toast(error && error.message ? error.message : '批次指派失敗', 'danger');
                    await refreshConflicts(conflictPage, { preserveSelection: true });
                }
            } finally {
                restore();
                updateConflictBatchBar();
            }
        });
    }
}

let scopeRefresh = null;
// 髒旗標：in-flight 那趟進行中又被呼叫，代表寫入端剛完成、那趟讀到的可能是寫入前的快照
let scopeRefreshDirty = false;
function refreshPrtgMirror() {
    if (scopeRefresh) {
        scopeRefreshDirty = true;
        return scopeRefresh;
    }
    scopeRefresh = runScopeRefresh();
    return scopeRefresh;
}
// 一趟進行中又被呼叫（寫入端剛完成）就標髒：這趟讀到的可能是寫入前的快照，不渲染（避免舊值閃現），
// 結束後再跑下一趟；同一趟進行中的多次呼叫合併成下一趟。只有沒被標髒的那趟會渲染，它的失敗照舊往外擲；
// 被標髒那趟的失敗不影響下一趟。
async function runScopeRefresh() {
    for (;;) {
        scopeRefreshDirty = false;
        let failure = null;
        try { await refreshPrtgMirrorCore(() => scopeRefreshDirty); } catch (error) { failure = error; }
        if (!scopeRefreshDirty) {
            // 與「沒被標髒」的判定同步清掉在途：留到 finally 會有一段空窗，期間的呼叫標了髒卻拿到這個已結束的 promise
            scopeRefresh = null;
            if (failure) throw failure;
            return;
        }
    }
}
// 範圍快照：revision 前後各讀一次，中間三個請求各自成敗互不影響（allSettled）。
// 回傳 { mirror, manualMaps, ipExcludes } 各為 { ok: true, value } 或 { ok: false, error }；
// revision 前後一致時另帶 revision（不論各區成敗）。
async function loadScopeSnapshot() {
    const failAll = error => ({
        mirror: { ok: false, error }, manualMaps: { ok: false, error }, ipExcludes: { ok: false, error }
    });
    let before;
    try {
        before = await api.get('/api/admin/settings/prtg-scope-revision', { silent: true });
    } catch (error) {
        return failAll(error);
    }
    const settled = await Promise.allSettled([
        api.get('/api/admin/settings/prtg-mirror', { silent: true }),
        api.get('/api/admin/settings/prtg-manual-map', { silent: true }),
        api.get('/api/admin/settings/prtg-ip-excludes', { silent: true })
    ]);
    let after;
    try {
        after = await api.get('/api/admin/settings/prtg-scope-revision', { silent: true });
    } catch (error) {
        return failAll(error);
    }
    if (before !== after) return failAll(new Error('載入期間 PRTG 範圍已被修改，請重新整理'));
    const pick = item => (item.status === 'fulfilled' ? { ok: true, value: item.value } : { ok: false, error: item.reason });
    const result = { mirror: pick(settled[0]), manualMaps: pick(settled[1]), ipExcludes: pick(settled[2]) };
    // 前後 revision 一致即代表成功的各區都對應這個版本；某區失敗時該區沒有可操作的列，其餘區仍要能帶正確版本送出
    return { ...result, revision: before };
}

// 三區各自渲染：成功就畫、失敗就只在該區顯示對應名稱的錯誤
function renderScopeSnapshot(result) {
    const retry = () => refreshPrtgMirror();
    const errorText = part => part.error?.message || '網路或伺服器錯誤';
    // 鏡像錯誤放在統計卡外的兄弟節點：統計卡內是 renderPrtgMirror 以 id 填值的節點，被錯誤蓋掉後重試成功也填不回來
    if (result.mirror.ok) {
        document.getElementById('prtg-mirror-stats-error')?.replaceChildren();
        renderPrtgMirror(result.mirror.value);
    } else {
        renderListError('prtg-mirror-stats-error', ' PRTG 鏡像', errorText(result.mirror), retry);
        setupState.snapshotAlert = null;
        renderSetupSummary();
    }
    if (result.manualMaps.ok) renderManualMaps(result.manualMaps.value);
    else renderListError('prtg-mirror-manual-maps-table', '人工對應', errorText(result.manualMaps), retry);
    if (result.ipExcludes.ok) renderIpExcludes(result.ipExcludes.value || []);
    else renderListError('prtg-ip-excludes-table', ' IP 排除清單', errorText(result.ipExcludes), retry);
}

let riskReviewPage = 1;
// 翻頁、重評後重讀與鏡像整頁重讀會重疊呼叫：函式開頭先清空再 append，沒有序號守門時兩趟都會把清單接上去（清單與分頁列各出現兩份）
const riskReviewGuard = createSeqGuard();
async function refreshRiskReviewPanel(page = riskReviewPage) {
    const riskReviewEl = document.getElementById('prtg-risk-review');
    if (!riskReviewEl) return;
    riskReviewPage = page;
    const seq = riskReviewGuard.next();
    try {
        const result = await api.get('/api/prtg/risk-review', { silent: true });
        if (!riskReviewGuard.isCurrent(seq)) return;
        riskReviewEl.textContent = `歷史風險重評：尚未檢查 ${formatNumber(result.uncheckedRecords)} 筆、證據不足待重評 ${formatNumber(result.pendingReviewRecords)} 筆、已修訂 ${formatNumber(result.revisedRecords)} 筆。證據不足不會自動降風險；請從主機日詳情核對並明確重跑 NetIQ。`;
        if (result.pendingReviewRecords > 0) {
            const pending = await api.get(`/api/prtg/risk-review/pending?page=${page}`, { silent: true });
            if (!riskReviewGuard.isCurrent(seq)) return;
            const list = document.createElement('ul');
            for (const record of pending.items) {
                const row = document.createElement('li');
                const link = document.createElement('a');
                link.href = appUrl(`/records/${record.hostId}/${record.recordDate.slice(0, 10)}`);
                link.textContent = `${record.hostName}｜${record.recordDate.slice(0, 10)}｜原等級 ${record.riskLevel}｜${record.detailPruned ? '詳情已精簡' : '待重評'}`;
                row.append(link); list.append(row);
            }
            riskReviewEl.append(list);
            const navigation = document.createElement('div');
            navigation.append(document.createTextNode(`第 ${page} 頁，共 ${pending.total} 筆。`));
            for (const [label, target, disabled] of [['上一頁', page - 1, page <= 1], ['下一頁', page + 1, page * 50 >= pending.total]]) {
                const pageButton = makeButton(label, { variant: 'outline-secondary', onClick: () => refreshRiskReviewPanel(target) });
                pageButton.classList.add('ms-2'); pageButton.disabled = disabled; navigation.append(pageButton);
            }
            riskReviewEl.append(navigation);
        }
    } catch { if (riskReviewGuard.isCurrent(seq)) riskReviewEl.textContent = '歷史風險重評狀態無法讀取，請重試。'; }
}

function bindRiskReviewRetry() {
    const retry = document.getElementById('prtg-risk-review-retry');
    if (!retry || retry.dataset.bound === '1') return;
    retry.dataset.bound = '1';
    retry.addEventListener('click', async () => {
        const restore = withBusy(retry, '重評中');
        try { await api.post('/api/prtg/risk-review/retry', {}); await refreshRiskReviewPanel(1); }
        catch (error) { toast(`重評失敗：${error.message}`, 'danger'); }
        finally { restore(); }
    });
}

async function refreshPrtgMirrorCore(isStale = () => false) {
    const snapshot = await loadScopeSnapshot();
    // 讀完快照後的步驟都屬於「渲染」：被標髒（讀的是寫入前的快照）就整個跳過，交給補跑
    if (isStale()) return;
    if (snapshot.revision !== undefined) scopeRevision = snapshot.revision;
    renderScopeSnapshot(snapshot);
    bindRiskReviewRetry();
    if (isStale()) return;
    await refreshRiskReviewPanel(1);
    if (isStale()) return;
    await refreshScopePurge();
}

// ── 監看範圍外資料（預覽＋確認清除）────────────────────────────────────

let scopePurgeStorageKey = null;

function scopePurgeJobStorageKey(user) {
    const actor = user?.isServerAdmin
        ? `server-admin:${String(user.account || '').toLocaleLowerCase()}`
        : `user:${user?.userId ?? 'unknown'}`;
    return `lf-prtg-scope-purge:${actor}`;
}

function renderScopePurge(preview) {
    const btn = document.getElementById('prtg-scope-purge-btn');
    const blockedEl = document.getElementById('prtg-scope-purge-blocked');
    const summaryEl = document.getElementById('prtg-scope-purge-summary');
    const devicesEl = document.getElementById('prtg-scope-purge-devices');
    if (!btn || !blockedEl || !summaryEl || !devicesEl) return;

    // 自動清除被擋下的原因（縮小保護／第一次）：外部來源無關的站內字串，仍一律 textContent
    blockedEl.textContent = preview.blockedReason
        ? `夜間自動清除未執行（${formatDateTime(preview.blockedAt)}）：${preview.blockedReason}`
        : '';
    blockedEl.classList.toggle('d-none', !preview.blockedReason);

    if (!preview.success) {
        summaryEl.textContent = preview.errorMessage || '目前無法預覽。';
        devicesEl.textContent = '';
        devicesEl.closest('details')?.classList.add('d-none');
        btn.disabled = true;
        return;
    }

    const baseline = preview.baselineAt
        ? `基準：${formatDateTime(preview.baselineAt)} 清除時 ${formatNumber(preview.baselineDeviceCount)} 台`
        : '尚無基準（還沒清除過）';
    summaryEl.textContent = `監看裝置 ${formatNumber(preview.monitoredDevices)} 台；範圍外數值 ${formatNumber(preview.values)} 筆、`
        + `狀態變更 ${formatNumber(preview.stateChanges)} 筆，涉及 ${formatNumber(preview.affectedDevices)} 台裝置`
        + (preview.unknownSensors > 0 ? `及 ${formatNumber(preview.unknownSensors)} 顆鏡像已無的感測器` : '')
        + `。${baseline}`;
    if (preview.previousJobId) {
        summaryEl.textContent += `；前次部分作業 ${preview.previousJobId.slice(0, 8)} 已刪除數值 ${formatNumber(preview.previousDeletedValues)} 筆、狀態變更 ${formatNumber(preview.previousDeletedStateChanges)} 筆，尚餘數值 ${formatNumber(preview.previousRemainingValues)} 筆、狀態變更 ${formatNumber(preview.previousRemainingStateChanges)} 筆（已由伺服器連結）`;
    }
    const names = Array.isArray(preview.topDeviceNames) ? preview.topDeviceNames : [];
    const affectedDevices = preview.detailsRestricted
        ? preview.visibleAffectedDevices
        : preview.affectedDevices;
    devicesEl.textContent = names.length > 0
        ? `裝置：${names.join('、')}${affectedDevices > names.length ? ' 等' : ''}`
        : '';
    // 範圍外的裝置名稱多半不在主機清單內：預設收合，只在確認清除前需要看時展開（docs/PRTG-SPEC.md §1）
    devicesEl.closest('details')?.classList.toggle('d-none', names.length === 0);
    btn.dataset.previewId = preview.previewId || '';
    btn.dataset.expiresAtUtc = preview.expiresAtUtc || '';
    const pendingJob = scopePurgeStorageKey && safeSession.get(`${scopePurgeStorageKey}:job-id`);
    const pendingPreview = scopePurgeStorageKey && safeSession.get(`${scopePurgeStorageKey}:preview-id`);
    btn.textContent = pendingJob || pendingPreview ? '檢查／繼續清除' : '確認清除';
    btn.disabled = pendingJob || pendingPreview ? false : (preview.values + preview.stateChanges === 0 || !btn.dataset.previewId);
}

async function refreshScopePurge() {
    try {
        scopePurgeStorageKey = scopePurgeJobStorageKey(await getCurrentUser());
        renderScopePurge(await api.get('/api/admin/settings/prtg-scope-purge/preview', { silent: true }));
    } catch {
        // 失敗時不干擾整體頁面
    }
}

function bindScopePurge() {
    const btn = document.getElementById('prtg-scope-purge-btn');
    btn?.addEventListener('click', async () => {
        if (!scopePurgeStorageKey) scopePurgeStorageKey = scopePurgeJobStorageKey(await getCurrentUser());
        const jobStorageKey = `${scopePurgeStorageKey}:job-id`;
        const previewStorageKey = `${scopePurgeStorageKey}:preview-id`;
        const expiryStorageKey = `${scopePurgeStorageKey}:preview-expires`;
        const savedJobId = safeSession.get(jobStorageKey);
        const savedPreviewId = safeSession.get(previewStorageKey);
        const confirmed = await confirmAction({
            message: savedJobId || savedPreviewId
                ? '要繼續這個已接受的範圍外清除作業嗎？只會處理原預覽時的資料集合。'
                : '確定要清除監看範圍外的 PRTG 數值與狀態變更嗎？刪除後無法復原（重新納入監看的裝置只能靠回填補回保留期內的資料）。'
        });
        if (!confirmed) return;
        const restore = withBusy(btn, '清除中');
        try {
            let job;
            if (savedJobId) {
                job = await api.get(`/api/admin/settings/prtg-scope-purge/jobs/${encodeURIComponent(savedJobId)}`);
                if (job.status === 'paused') {
                    // A paused job advances only after a fresh, explicit user action.
                    job = await api.post(`/api/admin/settings/prtg-scope-purge/jobs/${encodeURIComponent(job.jobId)}/resume`,
                        { expectedRevision: job.revision });
                }
            } else {
                const previewId = savedPreviewId || btn.dataset.previewId;
                const expiresAtUtc = savedPreviewId
                    ? safeSession.get(expiryStorageKey)
                    : btn.dataset.expiresAtUtc;
                // Once POST may have been attempted, the same preview ID is an idempotency key.
                // Retry it even after local expiry so an accepted response lost in transit can be recovered.
                if (!previewId || (!savedPreviewId && (!expiresAtUtc || Date.parse(expiresAtUtc) <= Date.now()))) {
                    safeSession.remove(previewStorageKey);
                    safeSession.remove(expiryStorageKey);
                    throw new Error('預覽已逾期，請重新預覽後再確認。');
                }
                if (!savedPreviewId) {
                    safeSession.set(previewStorageKey, previewId);
                    safeSession.set(expiryStorageKey, expiresAtUtc);
                }
                job = await api.post('/api/admin/settings/prtg-scope-purge/confirm', { previewId });
                safeSession.remove(previewStorageKey);
                safeSession.remove(expiryStorageKey);
                safeSession.set(jobStorageKey, job.jobId);
            }
            while (job.status === 'accepted' || job.status === 'running') {
                job = await api.post(`/api/admin/settings/prtg-scope-purge/jobs/${encodeURIComponent(job.jobId)}/resume`,
                    { expectedRevision: job.revision });
                if (!job.countsReconciled) {
                    const summaryEl = document.getElementById('prtg-scope-purge-summary');
                    if (summaryEl) summaryEl.textContent = `清除進行中：本作業已刪數值 ${formatNumber(job.values)} 筆、狀態變更 ${formatNumber(job.stateChanges)} 筆；預估尚餘數值 ${formatNumber(job.remainingValues)} 筆、狀態變更 ${formatNumber(job.remainingStateChanges)} 筆。其他清理的影響會在安全暫停或完成時核對。`;
                }
            }
            if (job.status === 'complete') {
                safeSession.remove(jobStorageKey);
                toast(`清除完成：本作業刪除數值 ${formatNumber(job.values)} 筆、狀態變更 ${formatNumber(job.stateChanges)} 筆`, 'success');
            } else if (job.status === 'stopped') {
                safeSession.set(`${scopePurgeStorageKey}:stopped-job-id`, job.jobId);
                safeSession.remove(jobStorageKey);
                toast(`清除已停止（${job.stopReason || '範圍已變更'}）；可重新預覽，前次部分進度仍保留。`, 'warning');
            } else {
                toast(`清除已暫停（${job.stopReason || job.status}）；確認目前權限與範圍後，再明確選擇繼續。`, 'warning');
            }
        } catch (error) {
            if (error?.name === 'ApiError' && ['validation_failed', 'conflict', 'scope_purge_busy'].includes(error.code)) {
                // These business responses mean the server rejected this operation. Auth/read
                // failures and transport errors keep the durable preview key for safe recovery.
                safeSession.remove(previewStorageKey);
                safeSession.remove(expiryStorageKey);
            } else if (error instanceof Error && error.name !== 'ApiError') {
                toast(`範圍外清除未完成：${error.message}`, 'danger');
            }
            // A request with unknown outcome keeps its preview/job key for idempotent recovery.
        } finally {
            restore();
        }
        await refreshScopePurge();
    });
}

function bindPrtgMirror() {
    const refreshBtn = document.getElementById('prtg-mirror-refresh');
    refreshBtn?.addEventListener('click', async () => {
        const restore = withBusy(refreshBtn, '載入中');
        try {
            await Promise.all([
                refreshPrtgMirror(),
                refreshConflicts(conflictPage),
                refreshUnmappedHosts(unmappedPage),
                refreshNameMismatch(),
                refreshScopePurge()
            ]);
            toast('已重新整理 PRTG 鏡像狀態', 'success');
        } catch {
            // 錯誤已由 api.js 顯示
        } finally {
            restore();
        }
    });
}

// ── PRTG API 探測（批次B-4，比照 NetIQ 診斷實作）─────────────────────────

let prtgProbePollTimer = null;


async function activateSelectedBackfillHost(hostName) {
    const name = String(hostName || '').trim();
    const normalized = name.toLocaleLowerCase();
    const search = document.getElementById('prtg-selected-backfill-search');
    pendingBackfillHostId = name;
    if (search) search.value = name;
    showTab('prtg-tabs', 'selected-backfill');
    // 以名稱向伺服器查一次（同一個搜尋器，結果同時就是清單的命中列）
    const result = await backfillSearcher?.run(name);
    if (!result) return; // 失敗（清單已顯示錯誤）或已被更新的搜尋取代
    const host = (result.items || []).find(item => String(item.hostName || '').trim().toLocaleLowerCase() === normalized);
    if (!host) return; // 找不到：保留 pending 與搜尋框內的名稱，清單顯示「沒有符合的主機」
    pendingBackfillHostId = null;
    const id = String(host.hostId);
    if (!selectedBackfillHostIds.has(id) && selectedBackfillHostIds.size >= 5) {
        toast('已選滿 5 台主機；請先取消一台再加入這台。', 'warning');
        return;
    }
    selectedBackfillHostIds.add(id);
    // 選取變了：舊預覽作廢，與勾選框改變時同一個處理（「開始補值」要等重新預覽）
    selectedBackfillPreview = null;
    document.getElementById('prtg-selected-backfill-start').disabled = true;
    if (search) search.value = '';
    await backfillSearcher.run('');
    renderSelectedBackfillHosts();
    [...document.querySelectorAll('#prtg-selected-backfill-hosts input[type="checkbox"]')]
        .find(item => item.value === id)?.focus();
}

function renderPrtgProbeStatus(status) {
    setupState.probe = status.isRunning ? 'running' : (status.completedAt ? status.success === true && !status.cancelled : 'never');
    renderSetupSummary();
    const outputEl = document.getElementById('prtg-probe-output');
    const copyButton = document.getElementById('prtg-probe-copy');
    const downloadButton = document.getElementById('prtg-probe-download');
    const startButton = document.getElementById('prtg-probe-start');
    const flowButton = document.getElementById('prtg-probe-flow-start');
    const cancelBtn = document.getElementById('prtg-probe-cancel');
    const statusEl = document.getElementById('prtg-probe-status');

    if (!outputEl || !copyButton || !startButton || !statusEl) return;

    if (cancelBtn) {
        cancelBtn.classList.toggle('d-none', !status.isRunning);
        if (!status.isRunning) cancelBtn.disabled = false;
    }

    const outputText = Array.isArray(status.output) ? status.output.join('\n') : (status.output || '');
    outputEl.value = outputText;
    if (outputText) {
        outputEl.scrollTop = outputEl.scrollHeight;
    }
    copyButton.disabled = !outputText;
    if (downloadButton) downloadButton.disabled = !outputText || status.isRunning;

    if (status.isRunning) {
        startButton.disabled = true;
        if (flowButton) flowButton.disabled = true;
        setSpinnerText(statusEl, `探測中…${elapsedSinceText(status.startedAt)}${status.latestMessage ? ' ' + status.latestMessage : ''}`);
        return;
    }

    startButton.disabled = false;
    if (flowButton) flowButton.disabled = false;
    if (!status.completedAt) {
        statusEl.textContent = '';
        return;
    }
    const outcomeText = status.cancelled
        ? '已停止'
        : (status.success ? '✓ 完成' : '✗ 未通過，請查看輸出');
    statusEl.textContent = `上次執行：${formatDateTime(status.completedAt)} ${outcomeText}`;
}

async function refreshPrtgProbeStatus() {
    let status;
    try {
        status = await api.get('/api/admin/settings/prtg-probe/status', { silent: true });
    } catch {
        setupState.probe = null;
        renderSetupSummary();
        return;
    }
    renderPrtgProbeStatus(status);

    if (status.isRunning && !prtgProbePollTimer) {
        prtgProbePollTimer = pollWhile(async () => {
            const latest = await api.get('/api/admin/settings/prtg-probe/status', { silent: true, background: true }).catch(() => null);
            if (!latest) return;
            renderPrtgProbeStatus(latest);
            if (!latest.isRunning) {
                prtgProbePollTimer.stop();
                prtgProbePollTimer = null;
                return false;
            }
        }, 2000);
    }
}

function bindPrtgProbe() {
    const startButton = document.getElementById('prtg-probe-start');
    const flowButton = document.getElementById('prtg-probe-flow-start');
    const cancelBtn = document.getElementById('prtg-probe-cancel');
    const copyButton = document.getElementById('prtg-probe-copy');
    const downloadButton = document.getElementById('prtg-probe-download');
    const outputEl = document.getElementById('prtg-probe-output');
    if (!startButton || !copyButton || !outputEl) return;

    async function startProbe(dataFlow) {
        // 探測用的是「已儲存」的連線設定；表單連填都沒填時直接前置提示，不必打 API
        if (!document.getElementById('prtg-url')?.value.trim()) {
            toast('請先設定並儲存 PRTG 位址與認證資訊，再執行探測。', 'warning');
            return;
        }

        // 不用 withBusy：啟動成功後按鈕的 disabled 狀態交給輪詢狀態接管
        startButton.disabled = true;
        if (flowButton) flowButton.disabled = true;
        try {
            const path = dataFlow ? '/api/admin/settings/prtg-probe/data-flow/start' : '/api/admin/settings/prtg-probe/start';
            await api.post(path, {}, { silent: true });
            toast(dataFlow ? '已開始小範圍資料流驗證' : '已開始探測 PRTG 環境', 'success');
            await refreshPrtgProbeStatus();
        } catch (error) {
            // 啟動失敗（如尚未設定連線位址、與回填互斥）：訊息要讓使用者看得到，不能靜默
            startButton.disabled = false;
            if (flowButton) flowButton.disabled = false;
            toast(error?.message || '無法啟動 PRTG 探測。', 'danger');
        }
    }
    startButton.addEventListener('click', () => startProbe(false));
    flowButton?.addEventListener('click', () => startProbe(true));

    cancelBtn?.addEventListener('click', async () => {
        const restore = withBusy(cancelBtn, '停止中');
        try {
            await api.post('/api/admin/settings/prtg-probe/cancel', {});
            toast('已送出停止探測要求', 'success');
            await refreshPrtgProbeStatus();
        } catch {
            // 錯誤訊息已由 api.js 以 toast 顯示
        } finally {
            restore();
        }
    });

    copyButton.addEventListener('click', async () => {
        const copied = await copyText(outputEl.value);
        if (copied.ok) toast('已複製探測輸出', 'success');
        else toast(`複製失敗：${copied.reason}`, 'danger');
    });
    downloadButton?.addEventListener('click', () => {
        if (!outputEl.value || downloadButton.disabled) return;
        const blob = new Blob([outputEl.value + '\n'], { type: 'text/plain;charset=utf-8' });
        saveBlobAsFile(blob, `prtg-probe-${new Date().toISOString().replace(/[:.]/g, '-')}.txt`);
    });
}

function bindProbeWhitelistFill() {
    const button = document.getElementById('prtg-sensor-whitelist-probe-fill-btn');
    const input = document.getElementById('prtg-sensor-type-whitelist');
    if (!button || !input) return;
    button.addEventListener('click', async () => {
        const restore = withBusy(button, '讀取中');
        try {
            const status = await api.get('/api/admin/settings/prtg-probe/status', { silent: true });
            if (status.isRunning || !status.completedAt) {
                toast('請先完成一次 PRTG 環境探測，再帶入觀察到的感測器類型。', 'warning');
                return;
            }
            const types = parseProbeSensorTypes(status.output);
            if (types.length === 0) {
                toast('這次探測沒有取得可用的 Type 分布，原白名單未變更。', 'warning');
                return;
            }
            if (input.value.trim() && !await confirmAction({
                title: '取代目前的白名單？',
                message: `探測共觀察到 ${types.length} 種類型。這會取代目前輸入的內容，但不會自動儲存。`,
                confirmText: '帶入類型',
                confirmVariant: 'primary'
            })) return;
            input.value = types.join('\n');
            input.dispatchEvent(new Event('input', { bubbles: true }));
            toast(`已帶入 ${types.length} 種抽樣類型，請確認內容再儲存。`, 'success');
        } catch (error) {
            toast(error?.message || '無法讀取環境探測結果。', 'danger');
        } finally {
            restore();
        }
    });
}

async function refreshScheduleWarning() {
    const banner = document.getElementById('prtg-schedule-banner');
    if (!banner) return;
    try {
        const status = await api.get('/api/admin/schedule/status', { silent: true });
        setupState.schedule = status.scheduleEnabled === true;
        setupState.scheduleStatus = status;
        renderSetupSummary();
        banner.replaceChildren();
        if (status.scheduleEnabled) return;
        const alert = document.createElement('div');
        alert.className = 'alert alert-warning';
        alert.setAttribute('role', 'status');
        alert.append('排程尚未啟用；快照可能持續取值，但每日規則評估不會自動執行。');
        const link = document.createElement('a');
        link.href = appUrl('/runs#settings');
        link.className = 'alert-link ms-2';
        link.textContent = '前往排程設定';
        alert.appendChild(link);
        banner.appendChild(alert);
    } catch {
        setupState.schedule = null;
        setupState.scheduleStatus = null;
        renderSetupSummary();
        renderError(banner, { message: '無法確認排程是否啟用。', onRetry: refreshScheduleWarning });
    }
}

// ── PRTG 資料搬運（任務G）──────────────────────────────────────────────

function bindPrtgDataTransfer() {
    const exportBtn = document.getElementById('prtg-export-btn');
    const importBtn = document.getElementById('prtg-import-btn');
    const importFile = document.getElementById('prtg-import-file');
    const importResult = document.getElementById('prtg-import-result');
    const cancelBtn = document.getElementById('prtg-import-cancel-btn');
    const statusBtn = document.getElementById('prtg-import-status-btn');
    const abandonBtn = document.getElementById('prtg-import-abandon-btn');
    const forgetBtn = document.getElementById('prtg-import-forget-btn');
    let activeController = null;
    let operationBusy = false;
    let pending = null;
    let storageKey = null;
    // 結果訊息走共用出口：失敗／成功用 statusNote（含圖示與 role），一般進度用說明文字角色
    const show = (message, style = 'muted') => {
        if (!importResult) return;
        importResult.className = 'mb-2';
        if (style === 'muted') {
            const text = document.createElement('span');
            text.className = 'lf-text-meta';
            text.textContent = message;
            importResult.replaceChildren(text);
        } else {
            importResult.replaceChildren(statusNote(style === 'danger' ? 'error' : style, message));
        }
    };
    const savePending = value => {
        pending = value;
        try {
            if (storageKey) value ? localStorage.setItem(storageKey, JSON.stringify(value)) : localStorage.removeItem(storageKey);
        } catch { /* 儲存空間不可用時本頁仍可續傳，識別碼持續顯示。 */ }
        if (statusBtn) statusBtn.disabled = operationBusy || !pending;
        if (abandonBtn) abandonBtn.disabled = operationBusy || !pending;
        if (forgetBtn) forgetBtn.disabled = operationBusy || !pending;
        if (importBtn) importBtn.disabled = operationBusy;
    };
    const loadPending = async () => {
        const user = await getCurrentUser();
        storageKey = `lf-prtg-diagnostic:${appUrl('/')}:${user.userId}:${user.isServerAdmin}:${user.account}`;
        if (!pending) {
            try {
                const stored = JSON.parse(localStorage.getItem(storageKey) || 'null');
                if (stored && /^[0-9a-f-]{36}$/i.test(stored.transferId) &&
                    /^[0-9a-f]{64}$/i.test(stored.packageSha256) && Number.isSafeInteger(stored.declaredBytes) && stored.declaredBytes > 0)
                    pending = stored;
            } catch { /* 無效的本機紀錄不授予傳輸資格。 */ }
        }
        savePending(pending);
    };
    const pendingLoaded = loadPending().then(() => {
        if (pending) show(`保留中的傳輸 ${pending.transferId}；選取原檔可續傳，或查詢狀態及明確放棄。`);
    }).catch(error => show(error.message, 'danger'));
    cancelBtn?.addEventListener('click', () => activeController?.abort());
    statusBtn?.addEventListener('click', async () => {
        if (!pending || operationBusy) return;
        operationBusy = true;
        const transferId = pending.transferId;
        savePending(pending);
        try {
            const status = await getDiagnosticTransfer(transferId);
            const names = { receiving: '接收中，可續傳', validating: '驗證中', 'validation-failed': '驗證失敗', complete: '已完成', abandoned: '已放棄' };
            show(`${names[status.state] || '未知狀態'}；已接受 ${formatNumber(status.receivedBytes)} / ${formatNumber(status.declaredBytes)} 位元組。${status.failureCode ? `原因 ${status.failureCode}。` : ''}識別碼 ${status.transferId}`,
                status.state === 'complete' ? 'success' : status.failureCode ? 'danger' : 'muted');
            if (status.state === 'complete' || status.state === 'abandoned') savePending(null);
        } catch (error) { show(`${error.message}。若來源或帳號已變更，可清除此頁續傳紀錄後重新匯入。`, 'danger'); }
        finally { operationBusy = false; savePending(pending); }
    });
    abandonBtn?.addEventListener('click', async () => {
        if (!pending || operationBusy) return;
        operationBusy = true;
        const transferId = pending.transferId;
        savePending(pending);
        try {
            if (!await confirmAction({ title: '放棄診斷傳輸', message: `將停止保留中的傳輸 ${transferId}，之後需重新匯入原檔。`, confirmText: '放棄傳輸' })) return;
            const status = await abandonDiagnosticTransfer(transferId);
            show(`傳輸 ${status.transferId} 已放棄，隔離片段將依保留期限清理。`);
            savePending(null);
        } catch (error) { show(error.message, 'danger'); }
        finally { operationBusy = false; savePending(pending); }
    });
    forgetBtn?.addEventListener('click', async () => {
        if (!pending || operationBusy) return;
        operationBusy = true;
        const transferId = pending.transferId;
        savePending(pending);
        try {
            if (!await confirmAction({ title: '清除此頁續傳紀錄', message: `只清除此瀏覽器的傳輸 ${transferId} 續傳紀錄。伺服器上的診斷片段仍保留；若要停止保留，請使用「放棄保留傳輸」。`, confirmText: '清除續傳紀錄' })) return;
            savePending(null);
            show(`已清除此頁的傳輸 ${transferId} 續傳紀錄，可重新選檔匯入。伺服器片段仍保留。`);
        } catch (error) { show(error.message, 'danger'); }
        finally { operationBusy = false; savePending(pending); }
    });

    exportBtn?.addEventListener('click', async () => {
        const from = document.getElementById('prtg-export-from')?.value?.trim();
        const to = document.getElementById('prtg-export-to')?.value?.trim();

        if (!from || !to) {
            toast('請選擇匯出起始與結束日期。', 'warning');
            return;
        }

        const problem = rangeProblem(from, to);
        if (problem) {
            toast(problem, 'warning');
            return;
        }

        if (exportBtn.disabled) return;
        const restore = withBusy(exportBtn, '匯出中…');
        try {
            const { blob, filename } = await api.download(
                `/api/admin/settings/prtg-export?from=${encodeURIComponent(from)}&to=${encodeURIComponent(to)}`,
                { timeoutMs: 300000, silent: true });
            saveBlobAsFile(blob, filename || `prtg-export-${from}_${to}.json`);
            toast('PRTG 資料已匯出。', 'success');
        } catch (error) {
            // 失敗留在目前頁面以 toast 顯示原因，不整頁跳轉
            if (error?.name !== 'AbortError') toast(error?.message || '匯出失敗，請稍後再試。', 'danger');
        } finally {
            restore();
        }
    });

    importBtn?.addEventListener('click', async () => {
        const file = importFile?.files?.[0];
        if (!file) {
            toast('請先選擇要匯入的 JSON 檔案。', 'warning');
            return;
        }

        if (operationBusy) return;
        operationBusy = true;
        activeController = new AbortController();
        savePending(pending);
        const restore = withBusy(importBtn, '匯入中');
        try {
            await pendingLoaded;
            if (cancelBtn) cancelBtn.disabled = false;
            savePending(pending);
            const data = await uploadDiagnosticFile(file, {
                signal: activeController.signal, resume: pending,
                onSession: savePending,
                progress: (phase, done, total) => {
                    const labels = { hashing: '計算檔案指紋', uploading: '傳送診斷片段', validating: '驗證完整性' };
                    show(`${labels[phase]}：${formatNumber(done)} / ${formatNumber(total)} 位元組${pending ? `；識別碼 ${pending.transferId}` : ''}`);
                }
            });
            show(`診斷包已隔離儲存，正式監控資料與判定未變更。識別碼 ${data.transferId}；${formatNumber(data.receivedBytes)} 位元組已通過完整性驗證。`, 'success');
            toast('診斷包已隔離儲存', 'success');
            savePending(null);
            if (importFile) importFile.value = '';
        } catch (error) {
            show(error.name === 'AbortError' ? '本次操作已取消；已接受的片段保留，選取原檔可續傳。'
                : `匯入未完成：${error?.message || '未知錯誤'}${pending ? `。傳輸 ${pending.transferId} 保留，可查詢狀態後續傳。` : ''}`, error.name === 'AbortError' ? 'muted' : 'danger');
        } finally {
            activeController = null;
            operationBusy = false;
            if (cancelBtn) cancelBtn.disabled = true;
            restore();
            savePending(pending);
        }
    });
}

// ── 初始化 ───────────────────────────────────────────────────────────────────

// ── 同步結構與對應（docs/PRTG-SPEC.md §5a）────────────────────────────

let structureSyncTimer = null;

/**
 * 把同步狀態畫到鏡像頁籤的卡片上。
 * 執行中每 3 秒輪詢一次；結束後停掉輪詢並重新載入鏡像統計，
 * 讓「裝置數／感測器數／對應結果」立刻反映這次同步的成果。
 */
function renderStructureSyncStatus(status) {
    setupState.sync = status;
    renderSetupSummary();
    const statusEl = document.getElementById('prtg-structure-sync-status');
    const progressEl = document.getElementById('prtg-structure-sync-progress');
    const warningsEl = document.getElementById('prtg-structure-sync-warnings');
    warningsEl?.replaceChildren();
    const btn = document.getElementById('prtg-structure-sync-btn');
    const cancelBtn = document.getElementById('prtg-structure-sync-cancel-btn');
    if (!statusEl || !progressEl || !btn) return;

    if (status.isRunning) {
        structureSyncRunning = true;
        btn.disabled = true;
        btn.textContent = '同步中…';
        // 停止鈕只在真的有東西可停時出現：沒有執行中時後端一律回 409
        cancelBtn?.classList.remove('d-none');
        statusEl.textContent = status.latestMessage || '同步進行中…';
        const phase = status.progressPhase;
        // 走與排程作業頁同一份對照表，不把 prtg-sync-devices 這種裸 phase 印給使用者
        const label = PROGRESS_PHASE_LABEL[phase] ?? phase;
        progressEl.textContent = phase && status.progressTotal > 0
            ? `${label}：${status.progressDone} / ${status.progressTotal}`
            : (phase ? `${label}：進行中` : '');
        return;
    }

    structureSyncRunning = false;
    // 未啟用時的閘由 syncStructureSyncGate 設定；這裡是輪詢，不能把它打開
    btn.disabled = !prtgEnabled;
    btn.textContent = '同步結構與對應';
    cancelBtn?.classList.add('d-none');
    if (cancelBtn) cancelBtn.disabled = false;
    progressEl.textContent = '';

    if (!status.lastCompletedAt) {
        // 從未同步過與「同步到 0 筆」是兩件事，文案要分得出來
        statusEl.textContent = '尚未同步。PRTG 剛啟用時請先執行一次，否則主機對應與資源守門的自動偵測都沒有資料可用。';
        return;
    }

    const when = formatDateTime(status.lastCompletedAt);
    const sourceLabel = status.lastSource === 'nightly' ? '（夜間取數）' : '（手動）';
    // 最近一次同步的警告（感測器全部回空、已對應主機的裝置被清除）：逐條列出，文字一律 textContent（外部字串）
    for (const warning of status.lastWarnings ?? []) {
        warningsEl?.appendChild(statusNote('warning', warning));
    }
    if (status.lastSuccess) {
        statusEl.textContent =
            `上次同步：${when}${sourceLabel}　監看感測器 ${status.lastSensors ?? 0}；${prtgHostMapSummary(status)}`;
    } else {
        // 未成功的同步＝鏡像可能只有半套，要說出後續會怎樣，否則使用者不知道該不該重跑
        statusEl.textContent = `上次同步（${when}）未成功：${status.lastErrorMessage || '原因不明'}`
            + '。鏡像可能不完整，夜間取數會重新同步。';
    }
}

/** @param {{background?: boolean}} [options] background＝輪詢那一輪：帶背景標頭，不延長閒置時限；按鈕與載入觸發的不帶 */
async function refreshStructureSyncStatus(options) {
    const background = options?.background === true;
    let read = false;
    try {
        const status = await api.get('/api/admin/settings/prtg-structure-sync/status', { silent: true, background });
        read = true;
        renderStructureSyncStatus(status);

        if (status.isRunning) {
            if (!structureSyncTimer) {
                structureSyncTimer = pollWhile(() => refreshStructureSyncStatus({ background: true }), 3000);
            }
        } else if (structureSyncTimer) {
            structureSyncTimer.stop();
            structureSyncTimer = null;
            await refreshPrtgMirror();
        }
    } catch {
        // 同步結束後重讀鏡像失敗不算「同步狀態讀不到」
        if (read) return;
        setupState.sync = null;
        renderSetupSummary();
    }
}

function bindStructureSync() {
    const btn = document.getElementById('prtg-structure-sync-btn');
    btn?.addEventListener('click', async () => {
        // 按鈕依已儲存的連線設定灰掉；這裡再防一次載入與操作之間的競態。
        if (!prtgStructureConfigured) {
            toast('請先儲存 PRTG 位址與認證，再同步結構與對應。', 'warning');
            return;
        }
        const restore = withBusy(btn, '啟動中');
        try {
            await api.post('/api/admin/settings/prtg-structure-sync/start', {});
            toast('已開始同步結構與對應', 'success');
        } catch {
            // 錯誤訊息已由 api.js 以 toast 顯示
        } finally {
            restore();
        }
        // 輪詢要在 restore 之後：restore 會把按鈕設回可按，若先輪詢再 restore，
        // 同步進行中的「灰掉」會被 restore 打開三秒。
        await refreshStructureSyncStatus();
    });

    const cancelBtn = document.getElementById('prtg-structure-sync-cancel-btn');
    cancelBtn?.addEventListener('click', async () => {
        const restore = withBusy(cancelBtn, '停止中');
        try {
            await api.post('/api/admin/settings/prtg-structure-sync/cancel', {});
            toast('已送出停止要求，進行中的查詢會被中斷', 'success');
        } catch {
            // 錯誤訊息已由 api.js 以 toast 顯示
        } finally {
            restore();
        }
        await refreshStructureSyncStatus();
    });
}

// 規則未套用提示：內建規則有新版本未套用，或沒有任何啟用中的 PRTG 規則時，夜間 PRTG 評估會不完整
async function refreshPrtgRuleBanner() {
    const [status, rules] = await Promise.all([
        api.get('/api/rules/import-status', { silent: true }).catch(() => null),
        api.get('/api/rules', { silent: true }).catch(() => null)
    ]);
    const banner = document.getElementById('prtg-rule-banner');
    if (!banner) return;
    banner.replaceChildren();
    const hasUpdate = status != null && status.hasUpdate === true;
    const noPrtgRules = Array.isArray(rules) && !rules.some(r =>
        r.enabled && String(r.platform).toLowerCase() === 'prtg' && r.prtgRuleCode);
    setupState.rules = status != null && Array.isArray(rules) ? !noPrtgRules && !hasUpdate : null;
    renderSetupSummary();
    if (!hasUpdate && !noPrtgRules) return;
    const alert = document.createElement('div');
    alert.className = 'alert alert-warning';
    // 兩種原因給不同的話：沒有任何啟用中的 PRTG 規則時整晚零評估，比「有新版未套用」嚴重
    alert.appendChild(document.createTextNode(noPrtgRules
        ? '規則庫沒有任何啟用中的 PRTG 規則，PRTG 狀態不會產生任何問題訊號。請套用內建規則更新或啟用 PRTG 規則。'
        : '內建規則有新版本尚未套用，PRTG 規則評估可能不完整。'));
    const link = document.createElement('a');
    link.href = appUrl('/admin/rules');
    link.className = 'ms-2';
    link.textContent = '前往規則維護';
    alert.appendChild(link);
    banner.appendChild(alert);
}

function bindUnmatchedControls() {
    const badge = document.getElementById('prtg-mirror-map-unmatched');
    const section = document.getElementById('prtg-unmatched-section');
    const collapseEl = document.getElementById('prtg-unmatched-collapse');
    const toggleBtn = document.getElementById('prtg-unmatched-toggle-btn');

    const ensureExpanded = () => {
        if (!collapseEl) return;
        if (window.bootstrap?.Collapse) {
            const inst = window.bootstrap.Collapse.getOrCreateInstance(collapseEl, { toggle: false });
            inst.show();
        } else {
            collapseEl.classList.add('show');
        }
        if (toggleBtn) {
            toggleBtn.textContent = '收合';
            toggleBtn.setAttribute('aria-expanded', 'true');
        }
    };

    if (toggleBtn && collapseEl) {
        toggleBtn.addEventListener('click', () => {
            if (window.bootstrap?.Collapse) {
                const inst = window.bootstrap.Collapse.getOrCreateInstance(collapseEl, { toggle: false });
                inst.toggle();
            } else {
                const isShown = collapseEl.classList.contains('show');
                if (isShown) {
                    collapseEl.classList.remove('show');
                    toggleBtn.textContent = '展開';
                    toggleBtn.setAttribute('aria-expanded', 'false');
                } else {
                    collapseEl.classList.add('show');
                    toggleBtn.textContent = '收合';
                    toggleBtn.setAttribute('aria-expanded', 'true');
                }
            }
        });

        collapseEl.addEventListener('shown.bs.collapse', () => {
            toggleBtn.textContent = '收合';
            toggleBtn.setAttribute('aria-expanded', 'true');
        });
        collapseEl.addEventListener('hidden.bs.collapse', () => {
            toggleBtn.textContent = '展開';
            toggleBtn.setAttribute('aria-expanded', 'false');
        });
    }

    const jumpToUnmatched = () => {
        ensureExpanded();
        scrollToElement(section, { block: 'nearest' });
        section.focus();
    };
    if (section) jumpToUnmatchedSection = jumpToUnmatched;

    if (badge && section) {
        badge.addEventListener('click', jumpToUnmatched);
        badge.addEventListener('keydown', event => {
            if (event.key === 'Enter' || event.key === ' ') {
                event.preventDefault();
                jumpToUnmatched();
            }
        });
    }
}

function init() {
    document.getElementById('prtg-snapshot-diagnostics-retry')?.addEventListener('click', loadSnapshotDiagnostics);
    bindFullBackfill();
    bindSelectedBackfill();
    bindPrtgEffectiveness();
    getCurrentUser().then(user => {
        if (hasCapability(user, 'Maintain')) {
            document.getElementById('prtg-data-transfer-advanced')?.classList.remove('d-none');
        }
    }).catch(() => {});
    bindPrtgTest();
    bindPrtgMirror();
    bindScopePurge();
    bindPrtgProbe();
    bindProbeWhitelistFill();
    bindAssignForm();
    bindPrtgDataTransfer();
    bindConnectionForm();
    bindParamsForm();
    bindScopeControls();
    // 監看範圍是可選縮圈，日常用不到：放在擷取參數頁籤、預設收合並記住使用者的選擇
    bindRememberedCollapse(document.getElementById('prtg-monitoring-body'),
        document.getElementById('prtg-monitoring-toggle'), 'prtg-monitoring',
        { header: document.querySelector('[aria-labelledby="prtg-monitoring-title"] > .lf-card__header') });
    bindStructureSync();
    bindConflictBatchControls();
    bindUnmatchedControls();
    bindHostAssignModal();
    bindRememberedCollapse(document.getElementById('prtg-name-mismatch-collapse'),
        document.getElementById('prtg-name-mismatch-toggle-btn'), 'prtg-name-mismatch');
    initCalibration();
    initValueReadiness();
    Promise.allSettled([
        loadSettings(),
        refreshPrtgMirror(),
        loadSnapshotDiagnostics(),
        refreshAcceptanceAi(),
        refreshConflicts(1),
        refreshUnmappedHosts(1),
        refreshNameMismatch(),
        refreshPrtgProbeStatus(),
        refreshStructureSyncStatus(),
        refreshPrtgRuleBanner(),
        refreshScheduleWarning()
    ]).then(markInitialLoadSettled);
}

init();

// 管理者確認來源及有限試點；後端另檢查資格、範圍與版本。
const monitoringForm = document.getElementById('prtg-monitoring-form');
if (monitoringForm) {
    let monitoring = null;
    const status = document.getElementById('prtg-monitoring-status');
    const hostSelect = document.getElementById('prtg-monitoring-hosts');
    const sensorBox = document.getElementById('prtg-monitoring-sensors');
    const selectedSensorBox = document.getElementById('prtg-monitoring-selected-sensors');
    const savedHostBox = document.getElementById('prtg-monitoring-saved-hosts');
    const savedHostSearch = document.getElementById('prtg-monitoring-saved-host-search');
    const selectedSensorSearch = document.getElementById('prtg-monitoring-selected-sensor-search');
    const hostSearch = document.getElementById('prtg-monitoring-host-search');
    const sensorSearch = document.getElementById('prtg-monitoring-sensor-search');
    const hostBatchStatus = document.getElementById('prtg-monitoring-host-batch-status');
    const sensorBatchStatus = document.getElementById('prtg-monitoring-sensor-batch-status');
    const saveButton = monitoringForm.querySelector('button[type="submit"]');
    const hostSelection = new Set();
    const sensorSelection = new Set();
    let hostCursors = [null], hostPageIndex = 0, hostPage = null;
    let sensorCursors = [null], sensorPageIndex = 0, sensorPage = null;
    let savedHostRows = [], savedHostPageIndex = 0, selectedSensorPageIndex = 0;
    let estimateToken = null, estimateFingerprint = null, baselineFingerprint = null;
    let draftVersion = 0;
    const estimateGuard = createSeqGuard(), hostPageGuard = createSeqGuard(), sensorPageGuard = createSeqGuard();
    const monitoringLoadGuard = createSeqGuard(), previewGuard = createSeqGuard();
    let hostPageController = null, sensorPageController = null;
    let hostSearchTimer = null, sensorSearchTimer = null;
    const selectionBatchGuard = createSeqGuard();
    let activeSelectionBatch = null;
    const selectionBatchTimeoutMs = 5 * 60 * 1000;
    function sortedIds(values) { return [...values].map(Number).filter(Number.isSafeInteger).sort((a, b) => a - b); }
    function scopeFingerprint(request) {
        return JSON.stringify([request.revision, request.catalogueToken,
            sortedIds(new Set(request.hostIds)), sortedIds(new Set(request.sensorIds))]);
    }
    function cancelMonitoringPageRequest(kind, clearSearchTimer = true) {
        if (kind === 'host') {
            hostPageGuard.next();
            hostPageController?.abort();
            hostPageController = null;
            if (clearSearchTimer) { clearTimeout(hostSearchTimer); hostSearchTimer = null; }
        } else {
            sensorPageGuard.next();
            sensorPageController?.abort();
            sensorPageController = null;
            if (clearSearchTimer) { clearTimeout(sensorSearchTimer); sensorSearchTimer = null; }
        }
    }
    function invalidateEstimate() {
        draftVersion++; estimateGuard.next();
        if (activeSelectionBatch) cancelSelectionBatch(activeSelectionBatch.kind, '範圍草稿已變更，批次已拒絕套用');
        cancelMonitoringPageRequest('host', false); cancelMonitoringPageRequest('sensor', false);
        estimateToken = null; estimateFingerprint = null;
        document.getElementById('prtg-monitoring-estimate-result').textContent = '範圍已變更，請重新估算。';
        updateSaveButton();
    }
    function updateSaveButton() {
        saveButton.disabled = !monitoring?.canEdit || !estimateToken || estimateFingerprint !== scopeFingerprint(monitoringRequest());
    }
    function monitoringRequest() {
        return { revision: monitoring.revision,
            hostIds: sortedIds(hostSelection), sensorIds: sortedIds(sensorSelection),
            catalogueToken: monitoring.catalogueToken, estimateToken };
    }
    // onSequence：取得本次估算的序號，呼叫端據以判斷失敗時自己是否仍是最新一次
    async function estimateScope(onSequence) {
        const request = monitoringRequest();
        const requestFingerprint = scopeFingerprint(request);
        const requestVersion = draftVersion;
        const sequence = estimateGuard.next();
        onSequence?.(sequence);
        const estimate = await api.post('/api/prtg/monitoring/estimate', request);
        if (!estimateGuard.isCurrent(sequence) || requestVersion !== draftVersion ||
            requestFingerprint !== scopeFingerprint(monitoringRequest())) return null;
        estimateToken = estimate.estimateToken;
        estimateFingerprint = requestFingerprint;
        document.getElementById('prtg-monitoring-estimate-result').textContent =
            `已估算 ${estimate.hostCount} 台主機、${estimate.selectedSensorCount} 顆已選 sensor；候選 ${estimate.availableSensorCount} 顆。` +
            `最低工作量 ${estimate.minimumQueryWork} 次查詢工作。${estimate.queryCost}`;
        updateSaveButton();
        return estimate;
    }
    document.getElementById('prtg-monitoring-estimate').addEventListener('click', async () => {
        if (!monitoring) return;
        const requestVersion = draftVersion;
        let estimateSeq = null;
        try { await estimateScope(started => { estimateSeq = started; }); }
        catch (error) {
            if (requestVersion === draftVersion && estimateGuard.isCurrent(estimateSeq)) {
                estimateToken = null; updateSaveButton(); document.getElementById('prtg-monitoring-estimate-result').textContent = `估算遭拒：${error.message}`;
            }
        }
    });
    let previewOffset = 0;
    async function previewScope(reset = false) {
        if (reset) previewOffset = 0;
        const requestOffset = previewOffset, sequence = previewGuard.next();
        const panel = document.getElementById('prtg-monitoring-preview-result');
        try {
            const data = await api.get(`/api/prtg/monitoring/preview?offset=${requestOffset}&limit=100`);
            if (!previewGuard.isCurrent(sequence) || requestOffset !== previewOffset) return null;
            panel.replaceChildren();
            const summary = document.createElement('p');
            summary.textContent = `${data.day.slice(0, 10)}｜設定 ${data.settingsRevision}｜監看範圍版本 ${data.policyRevision}｜` +
                `顯示 ${data.offset + 1}–${data.offset + data.rows.length}／${data.total}。${data.limitations}`;
            panel.append(summary);
            const list = document.createElement('ul');
            for (const row of data.rows) {
                const item = document.createElement('li');
                item.textContent = `${row.hostName || '未歸戶'}｜${row.sensorName} (#${row.objid})｜` +
                    `評估設定：${row.configuredForEvaluation ? '允許' : '排除'}；規則：${row.ruleIds.join('、') || '無'}；` +
                    `${row.disposition}；${row.notification}；${row.reasons.join('；') || '仍以正式當輪可信資料為準'}`;
                list.append(item);
            }
            panel.append(list);
            if (previewOffset > 0 || data.hasMore) {
                // 可瀏覽的最大 offset 由後端回應告知（ScaleLimits.MaxPreviewOffset）；超過會被後端回 400，所以到頂就停用
                const nextAllowed = data.hasMore && previewOffset + 100 <= data.maxOffset;
                for (const [text, next, allowed] of [['上一頁', previewOffset - 100, previewOffset > 0], ['下一頁', previewOffset + 100, nextAllowed]]) {
                    const pageButton = makeButton(text, { variant: 'outline-secondary', onClick: () => { previewOffset = next; previewScope(); } });
                    pageButton.classList.add('me-2'); pageButton.disabled = !allowed; panel.append(pageButton);
                }
                if (data.hasMore && !nextAllowed) {
                    const cap = document.createElement('p');
                    cap.className = 'lf-text-meta mt-2 mb-0';
                    cap.textContent = '已到可瀏覽的上限，請用篩選縮小範圍。';
                    panel.append(cap);
                }
            }
        } catch (error) {
            if (previewGuard.isCurrent(sequence) && requestOffset === previewOffset)
                panel.textContent = `範圍預覽失敗：${error.message}`;
        }
    }
    document.getElementById('prtg-monitoring-preview').addEventListener('click', () => previewScope(true));
    function sameIdSet(left, right) { return left.size === right.size && [...left].every(id => right.has(id)); }
    /** 選取上限只由後端回傳（ScaleLimits）；還沒載入時視為 0，任何選取都不會被接受 */
    function monitoringLimit(kind) {
        const value = kind === 'host' ? monitoring?.maxHosts : monitoring?.maxSensors;
        return Number.isSafeInteger(value) && value > 0 ? value : 0;
    }
    function commitHostSelection(next) {
        if (next.size > monitoringLimit('host')) {
            hostBatchStatus.textContent = `主機選取超過 ${formatNumber(monitoringLimit('host'))} 台上限；未變更選取。`;
            renderMonitoringHosts();
            return null;
        }
        if (sameIdSet(hostSelection, next)) return 0;
        const added = [...next].filter(id => !hostSelection.has(id)).length;
        hostSelection.clear(); next.forEach(id => hostSelection.add(id));
        invalidateEstimate(); renderMonitoringHosts();
        sensorPageGuard.next(); resetMonitoringSensorPages(); loadMonitoringSensorPage().catch(showSensorError);
        return added;
    }
    function commitSensorSelection(next) {
        if (next.size > monitoringLimit('sensor')) {
            sensorBatchStatus.textContent = `sensor 選取超過 ${formatNumber(monitoringLimit('sensor'))} 顆上限；未變更選取。`;
            renderMonitoringSensors();
            return null;
        }
        if (sameIdSet(sensorSelection, next)) return 0;
        const added = [...next].filter(id => !sensorSelection.has(id)).length;
        sensorSelection.clear(); next.forEach(id => sensorSelection.add(id));
        invalidateEstimate(); renderMonitoringSensors();
        return added;
    }
    function applyCurrentPageSelection(kind, select) {
        if (!monitoring?.canEdit) return;
        const isHost = kind === 'host';
        const rows = isHost ? hostPage?.rows || [] : sensorPage?.rows || [];
        const current = isHost ? hostSelection : sensorSelection;
        const maximum = monitoringLimit(kind);
        const proposed = new Set(current);
        for (const row of rows) {
            const id = Number(isHost ? row.hostId : row.sensorId);
            if (!Number.isSafeInteger(id) || id <= 0) {
                (isHost ? hostBatchStatus : sensorBatchStatus).textContent = '本頁含無效 ID；未變更任何選取。';
                return;
            }
            if (select) proposed.add(id); else proposed.delete(id);
        }
        if (proposed.size > maximum) {
            (isHost ? hostBatchStatus : sensorBatchStatus).textContent =
                `本頁操作會超過 ${formatNumber(maximum)} 筆選取上限；未變更任何選取。`;
            return;
        }
        const added = isHost ? commitHostSelection(proposed) : commitSensorSelection(proposed);
        (isHost ? hostBatchStatus : sensorBatchStatus).textContent = select
            ? `已加入本頁 ${added} 筆；目前選取 ${proposed.size} 筆。`
            : `已取消本頁選取；目前選取 ${proposed.size} 筆。`;
    }
    function updateSelectionBatchUi() {
        const busyKind = activeSelectionBatch?.kind ?? null;
        for (const kind of ['host', 'sensor']) {
            const prefix = `prtg-monitoring-${kind}`;
            for (const suffix of ['select-page', 'clear-page', 'select-search'])
                document.getElementById(`${prefix}-${suffix}`).disabled = busyKind !== null;
            const cancel = document.getElementById(`${prefix}-select-cancel`);
            const isCurrent = busyKind === kind;
            cancel.classList.toggle('d-none', !isCurrent);
            cancel.disabled = !isCurrent;
        }
    }
    function selectionBatchCurrent(batch) {
        const search = batch.kind === 'host' ? hostSearch.value : sensorSearch.value;
        const selectedHosts = batch.kind === 'sensor' ? sortedIds(hostSelection) : null;
        return activeSelectionBatch === batch && selectionBatchGuard.isCurrent(batch.sequence) &&
            batch.draftVersion === draftVersion && monitoring?.revision === batch.revision &&
            monitoring?.catalogueToken === batch.catalogueToken && search === batch.search &&
            JSON.stringify(selectedHosts) === JSON.stringify(batch.selectedHosts);
    }
    function cancelSelectionBatch(kind, reason = '已由使用者停止批次') {
        const batch = activeSelectionBatch;
        if (!batch || batch.kind !== kind) return;
        selectionBatchGuard.next();
        activeSelectionBatch = null;
        if (batch.timeoutTimer) clearTimeout(batch.timeoutTimer);
        batch.controller.abort();
        updateSelectionBatchUi();
        (kind === 'host' ? hostBatchStatus : sensorBatchStatus).textContent = `${reason}；選取保持不變。`;
    }
    async function addCurrentSearchResults(kind) {
        if (!monitoring?.canEdit || activeSelectionBatch) return;
        const isHost = kind === 'host';
        const searchInput = isHost ? hostSearch : sensorSearch;
        const statusBox = isHost ? hostBatchStatus : sensorBatchStatus;
        const maximum = monitoringLimit(kind);
        const batch = {
            kind, sequence: selectionBatchGuard.next(), draftVersion,
            revision: monitoring.revision, catalogueToken: monitoring.catalogueToken,
            search: searchInput.value, selectedHosts: isHost ? null : sortedIds(hostSelection),
            controller: new AbortController(), timeoutTimer: null, timedOut: false
        };
        activeSelectionBatch = batch;
        updateSelectionBatchUi();
        statusBox.textContent = '正在逐頁讀取目前搜尋結果；最多 5 分鐘，可隨時停止。選取尚未變更…';
        batch.timeoutTimer = setTimeout(() => {
            if (activeSelectionBatch !== batch) return;
            batch.timedOut = true;
            batch.controller.abort();
        }, selectionBatchTimeoutMs);
        try {
            const collected = new Set();
            let cursor = null, expectedTotal = null, pageNumber = 0;
            do {
                if (!selectionBatchCurrent(batch)) return;
                let page;
                if (isHost) {
                    const query = new URLSearchParams({ search: batch.search, catalogueToken: batch.catalogueToken });
                    if (cursor) query.set('cursor', cursor);
                    page = await api.get(`/api/prtg/monitoring/hosts?${query.toString()}`, {
                        signal: batch.controller.signal, timeoutMs: 45000, silent: true
                    });
                } else {
                    page = await api.readOnlyPost('/api/prtg/monitoring/sensors', {
                        catalogueToken: batch.catalogueToken, cursor, search: batch.search,
                        hostIds: batch.selectedHosts, offset: pageNumber * 100
                    }, { signal: batch.controller.signal, timeoutMs: 45000, silent: true });
                }
                if (!selectionBatchCurrent(batch)) return;
                if (!page || !Array.isArray(page.rows) || page.rows.length > 100 || !Number.isSafeInteger(page.total) || page.total < 0)
                    throw new Error('目錄回傳格式無效，未變更選取。');
                if (expectedTotal === null) {
                    expectedTotal = page.total;
                    if (expectedTotal > maximum)
                        throw new Error(`目前搜尋結果有 ${formatNumber(expectedTotal)} 筆，超過 ${formatNumber(maximum)} 筆批次選取上限；請縮小搜尋，未變更選取。`);
                } else if (page.total !== expectedTotal) {
                    throw new Error('目錄總數在批次讀取期間變更；已拒絕整批，未變更選取。');
                }
                if (pageNumber > Math.ceil(maximum / 100) || (page.rows.length === 0 && page.nextCursor))
                    throw new Error('目錄分頁沒有前進；已停止批次，未變更選取。');
                for (const row of page.rows) {
                    const id = Number(isHost ? row.hostId : row.sensorId);
                    if (!Number.isSafeInteger(id) || id <= 0)
                        throw new Error('目錄含無效 ID；已拒絕整批，未變更選取。');
                    collected.add(id);
                }
                pageNumber++;
                cursor = page.nextCursor || null;
                if (cursor && pageNumber >= Math.ceil(maximum / 100))
                    throw new Error(`搜尋結果分頁超過 ${formatNumber(maximum)} 筆批次上限；請縮小搜尋，未變更選取。`);
                statusBox.textContent = `已讀取 ${formatNumber(Math.min(collected.size, expectedTotal))}／${formatNumber(expectedTotal)} 筆；選取尚未變更。`;
            } while (cursor);

            if (!selectionBatchCurrent(batch)) return;
            if (collected.size !== expectedTotal)
                throw new Error(`目錄只完整讀到 ${collected.size}／${expectedTotal} 筆；已拒絕部分結果，未變更選取。`);
            const current = isHost ? hostSelection : sensorSelection;
            const proposed = new Set(current);
            collected.forEach(id => proposed.add(id));
            if (proposed.size > maximum)
                throw new Error(`加入搜尋結果後會超過 ${formatNumber(maximum)} 筆選取上限；已拒絕整批，未變更選取。`);
            activeSelectionBatch = null;
            updateSelectionBatchUi();
            const added = isHost ? commitHostSelection(proposed) : commitSensorSelection(proposed);
            statusBox.textContent = `已完整加入搜尋結果 ${formatNumber(added)} 筆；目前選取 ${formatNumber(proposed.size)} 筆。`;
        } catch (error) {
            if (selectionBatchCurrent(batch)) statusBox.textContent = batch.timedOut
                ? '批次超過 5 分鐘整體時間上限，已拒絕套用；選取保持不變。'
                : `批次未套用：${error.message} 選取保持不變。`;
        } finally {
            if (activeSelectionBatch === batch) {
                activeSelectionBatch = null;
                if (batch.timeoutTimer) clearTimeout(batch.timeoutTimer);
                updateSelectionBatchUi();
            }
        }
    }
    function renderMonitoringHosts() {
        hostSelect.replaceChildren();
        for (const host of hostPage?.rows || []) {
            const label = document.createElement('label'); label.className = 'form-check d-block';
            const check = document.createElement('input'); check.type = 'checkbox'; check.className = 'form-check-input';
            check.value = String(host.hostId); check.checked = hostSelection.has(Number(host.hostId));
            check.addEventListener('change', () => {
                const id = Number(check.value);
                const proposed = new Set(hostSelection);
                if (check.checked) proposed.add(id); else proposed.delete(id);
                commitHostSelection(proposed);
            });
            label.append(check, document.createTextNode(`${host.hostName} (#${host.hostId})`)); hostSelect.append(label);
        }
        const offset = hostPageIndex * 100;
        document.getElementById('prtg-monitoring-host-page-info').textContent =
            `主機 ${hostPage?.total ? offset + 1 : 0}–${offset + (hostPage?.rows.length || 0)}／${hostPage?.total || 0}；已選 ${hostSelection.size}`;
        document.getElementById('prtg-monitoring-host-prev').disabled = hostPageIndex === 0;
        document.getElementById('prtg-monitoring-host-next').disabled = !hostPage?.nextCursor;
    }
    function renderSavedHosts() {
        savedHostBox.replaceChildren();
        const search = savedHostSearch.value.trim().toLocaleLowerCase();
        const filtered = savedHostRows.filter(host => `${host.hostId} ${host.hostName} ${host.status}`.toLocaleLowerCase().includes(search));
        const pageCount = Math.max(1, Math.ceil(filtered.length / 100));
        savedHostPageIndex = Math.min(savedHostPageIndex, pageCount - 1);
        const rows = filtered.slice(savedHostPageIndex * 100, savedHostPageIndex * 100 + 100);
        const labels = { eligible: '可選', inactive: '已停用', merged: '已合併', 'not-netiq': '非 NetIQ', 'not-visible': '目前不可見', missing: '目錄已移除' };
        for (const host of rows) {
            const label = document.createElement('label'); label.className = 'd-flex align-items-center gap-2 py-1';
            const remove = makeButton('移除', { variant: 'outline-danger' }); remove.setAttribute('aria-label', `移除已儲存主機 ${host.hostId}`);
            remove.disabled = !monitoring?.canEdit;
            remove.addEventListener('click', () => {
                hostSelection.delete(Number(host.hostId));
                savedHostRows = savedHostRows.filter(item => Number(item.hostId) !== Number(host.hostId));
                invalidateEstimate(); renderSavedHosts(); renderMonitoringHosts();
                sensorPageGuard.next(); resetMonitoringSensorPages(); loadMonitoringSensorPage().catch(showSensorError);
            });
            const text = document.createElement('span');
            text.textContent = `${host.hostName} (#${host.hostId}) — ${labels[host.status] || '狀態未知'}`;
            label.append(remove, text); savedHostBox.append(label);
        }
        const start = filtered.length ? savedHostPageIndex * 100 + 1 : 0;
        const end = rows.length ? Math.min(start + rows.length - 1, filtered.length) : 0;
        document.getElementById('prtg-monitoring-saved-host-page-info').textContent =
            `已儲存主機 ${start}–${end}／${filtered.length}；共 ${savedHostRows.length} 筆`;
        document.getElementById('prtg-monitoring-saved-host-prev').disabled = savedHostPageIndex === 0;
        document.getElementById('prtg-monitoring-saved-host-next').disabled = savedHostPageIndex + 1 >= pageCount;
        if (!rows.length) savedHostBox.textContent = '沒有符合搜尋條件的已儲存主機。';
    }
    async function loadMonitoringHostPage(reset = false) {
        cancelMonitoringPageRequest('host');
        if (reset) { hostCursors = [null]; hostPageIndex = 0; }
        const pageIndex = hostPageIndex, search = hostSearch.value, catalogueToken = monitoring.catalogueToken;
        const cursor = hostCursors[pageIndex], sequence = hostPageGuard.next();
        const controller = new AbortController();
        hostPageController = controller;
        const binding = JSON.stringify([monitoring.revision, catalogueToken, pageIndex, cursor, search]);
        const query = new URLSearchParams({ search, catalogueToken });
        if (cursor) query.set('cursor', cursor);
        let response;
        try { response = await api.get(`/api/prtg/monitoring/hosts?${query.toString()}`, { signal: controller.signal, timeoutMs: 45000 }); }
        catch (error) {
            const currentBinding = monitoring && JSON.stringify([monitoring.revision, monitoring.catalogueToken,
                hostPageIndex, hostCursors[hostPageIndex], hostSearch.value]);
            if (!hostPageGuard.isCurrent(sequence) || binding !== currentBinding) return null;
            throw error;
        } finally {
            if (hostPageController === controller) hostPageController = null;
        }
        const currentBinding = monitoring && JSON.stringify([monitoring.revision, monitoring.catalogueToken,
            hostPageIndex, hostCursors[hostPageIndex], hostSearch.value]);
        if (!hostPageGuard.isCurrent(sequence) || binding !== currentBinding) return null;
        hostPage = response;
        if (hostPage.nextCursor) hostCursors[pageIndex + 1] = hostPage.nextCursor;
        renderMonitoringHosts();
    }
    function resetMonitoringSensorPages() { sensorCursors = [null]; sensorPageIndex = 0; sensorPage = null; }
    function showSensorError(error) {
        sensorBox.textContent = error.status === 403
            ? '所選主機含目前無法選取的項目；請核對已儲存主機及已選 sensor 清單，明確移除失效項目後重新估算。'
            : `sensor 目錄載入失敗：${error.message}`;
    }
    function renderMonitoringSensors() {
        sensorBox.replaceChildren();
        for (const sensor of sensorPage?.rows || []) {
            const label = document.createElement('label'); label.className = 'form-check d-block';
            const check = document.createElement('input'); check.type = 'checkbox'; check.className = 'form-check-input';
            check.value = String(sensor.sensorId); check.checked = sensorSelection.has(Number(sensor.sensorId));
            check.addEventListener('change', () => {
                const id = Number(check.value);
                const proposed = new Set(sensorSelection);
                if (check.checked) proposed.add(id); else proposed.delete(id);
                commitSensorSelection(proposed);
            });
            label.append(check, document.createTextNode(`${sensor.name} (${sensor.sensorId}, ${sensor.sensorType}) — 主機 ${sensor.hostId}${sensor.category ? `；${sensor.category}` : ''}`));
            sensorBox.append(label);
        }
        const offset = sensorPageIndex * 100;
        document.getElementById('prtg-monitoring-sensor-page-info').textContent =
            `sensor ${sensorPage?.total ? offset + 1 : 0}–${offset + (sensorPage?.rows.length || 0)}／${sensorPage?.total || 0}；已選 ${sensorSelection.size}`;
        document.getElementById('prtg-monitoring-sensor-prev').disabled = sensorPageIndex === 0;
        document.getElementById('prtg-monitoring-sensor-next').disabled = !sensorPage?.nextCursor;
        if (!sensorPage?.rows.length) sensorBox.textContent = '此所選主機與搜尋範圍沒有有效的 sensor 對應。';
        renderSelectedSensors();
    }
    function renderSelectedSensors() {
        selectedSensorBox.replaceChildren();
        const search = selectedSensorSearch.value.trim();
        const filtered = sortedIds(sensorSelection).filter(sensorId => String(sensorId).includes(search));
        const pageCount = Math.max(1, Math.ceil(filtered.length / 100));
        selectedSensorPageIndex = Math.min(selectedSensorPageIndex, pageCount - 1);
        const rows = filtered.slice(selectedSensorPageIndex * 100, selectedSensorPageIndex * 100 + 100);
        for (const sensorId of rows) {
            // 內含移除鈕的標籤（DESIGN-SYSTEM §8.8 標籤外觀例外：細框、無圓點）；無底色，移除鈕用一般深色 btn-close
            const chip = statusBadge(String(sensorId), 'neutral');
            const remove = document.createElement('button'); remove.type = 'button'; remove.className = 'btn-close';
            remove.setAttribute('aria-label', `移除 sensor ${sensorId}`); remove.title = `移除 sensor ${sensorId}`;
            remove.disabled = !monitoring?.canEdit;
            remove.addEventListener('click', () => {
                sensorSelection.delete(sensorId); invalidateEstimate(); renderMonitoringSensors();
            });
            chip.append(remove); selectedSensorBox.append(chip);
        }
        const start = filtered.length ? selectedSensorPageIndex * 100 + 1 : 0;
        const end = rows.length ? Math.min(start + rows.length - 1, filtered.length) : 0;
        document.getElementById('prtg-monitoring-selected-sensor-page-info').textContent =
            `已選 sensor ${start}–${end}／${filtered.length}；選取共 ${sensorSelection.size} 顆`;
        document.getElementById('prtg-monitoring-selected-sensor-prev').disabled = selectedSensorPageIndex === 0;
        document.getElementById('prtg-monitoring-selected-sensor-next').disabled = selectedSensorPageIndex + 1 >= pageCount;
        if (!rows.length) selectedSensorBox.textContent = '沒有符合搜尋條件的已選 sensor。';
    }
    async function loadMonitoringSensorPage() {
        cancelMonitoringPageRequest('sensor');
        const sequence = sensorPageGuard.next();
        const pageIndex = sensorPageIndex, hostIds = sortedIds(hostSelection), search = sensorSearch.value;
        const catalogueToken = monitoring.catalogueToken, revision = monitoring.revision, cursor = sensorCursors[pageIndex];
        const binding = JSON.stringify([revision, catalogueToken, pageIndex, cursor, search, hostIds]);
        if (!hostIds.length) {
            if (sensorPageGuard.isCurrent(sequence) && binding === JSON.stringify([monitoring.revision, monitoring.catalogueToken,
                sensorPageIndex, sensorCursors[sensorPageIndex], sensorSearch.value, sortedIds(hostSelection)])) {
                sensorPage = { rows: [], total: 0, nextCursor: null }; renderMonitoringSensors();
            }
            return null;
        }
        const controller = new AbortController();
        sensorPageController = controller;
        let response;
        try {
            response = await api.readOnlyPost('/api/prtg/monitoring/sensors', {
                catalogueToken, cursor, search, hostIds, offset: pageIndex * 100
            }, { signal: controller.signal, timeoutMs: 45000, silent: true });
        } catch (error) {
            const currentBinding = monitoring && JSON.stringify([monitoring.revision, monitoring.catalogueToken,
                sensorPageIndex, sensorCursors[sensorPageIndex], sensorSearch.value, sortedIds(hostSelection)]);
            if (!sensorPageGuard.isCurrent(sequence) || binding !== currentBinding) return null;
            throw error;
        } finally {
            if (sensorPageController === controller) sensorPageController = null;
        }
        const currentBinding = monitoring && JSON.stringify([monitoring.revision, monitoring.catalogueToken,
            sensorPageIndex, sensorCursors[sensorPageIndex], sensorSearch.value, sortedIds(hostSelection)]);
        if (!sensorPageGuard.isCurrent(sequence) || binding !== currentBinding) return null;
        sensorPage = response;
        if (sensorPage.nextCursor) sensorCursors[pageIndex + 1] = sensorPage.nextCursor;
        renderMonitoringSensors();
    }
    async function loadMonitoring() {
        if (activeSelectionBatch) cancelSelectionBatch(activeSelectionBatch.kind, '正在重新載入目錄，批次已拒絕套用');
        cancelMonitoringPageRequest('host'); cancelMonitoringPageRequest('sensor');
        const sequence = monitoringLoadGuard.next();
        hostPageGuard.next(); sensorPageGuard.next(); previewGuard.next();
        const draftVersionAtStart = draftVersion;
        try {
            const response = await api.get('/api/prtg/monitoring');
            if (!monitoringLoadGuard.isCurrent(sequence) || draftVersionAtStart !== draftVersion) return null;
            monitoring = response; draftVersion++; estimateGuard.next();
            hostPageGuard.next(); sensorPageGuard.next();
            // 上限數字只來自後端（ScaleLimits），頁面不寫死
            document.getElementById('prtg-monitoring-selection-limits').textContent =
                `最多選取 ${formatNumber(monitoringLimit('host'))} 台主機與 ${formatNumber(monitoringLimit('sensor'))} 顆 sensor；超過上限會明確拒絕，不會截斷。`;
            const initializedDraftVersion = draftVersion;
            estimateToken = null; estimateFingerprint = null;
            hostSelection.clear(); monitoring.hostIds.forEach(id => hostSelection.add(Number(id)));
            sensorSelection.clear(); monitoring.sensorIds.forEach(id => sensorSelection.add(Number(id)));
            if (Array.isArray(monitoring.savedHosts) && monitoring.savedHosts.length > monitoringLimit('host'))
                throw new Error(`已儲存主機超過 ${formatNumber(monitoringLimit('host'))} 筆修復清單上限；拒絕部分載入。`);
            savedHostRows = Array.isArray(monitoring.savedHosts) ? monitoring.savedHosts.slice() : [];
            savedHostPageIndex = 0; selectedSensorPageIndex = 0;
            for (const input of monitoringForm.querySelectorAll('input,select,button')) input.disabled = !monitoring.canEdit;
            status.textContent = !monitoring.canEdit ? '範圍含不可見主機，請由可見全部範圍的管理者修改。'
                : !monitoring.enabled ? 'PRTG 擷取已停用；儲存的範圍保留，啟用後才評估。'
                : `目前範圍：主機 ${monitoring.hostIds.length ? monitoring.hostIds.length + ' 台' : '全部已對應'}、sensor ${monitoring.sensorIds.length ? monitoring.sensorIds.length + ' 顆' : '不限'}。`;
            // 已保存選取的修復不依賴新候選目錄成功；停用／移除主機仍保留完整已選 ID。
            renderSavedHosts(); renderSelectedSensors();
            baselineFingerprint = scopeFingerprint(monitoringRequest());
            updateSaveButton();
            try { await loadMonitoringHostPage(true); }
            catch (error) {
                if (monitoringLoadGuard.isCurrent(sequence) && initializedDraftVersion === draftVersion)
                    hostSelect.textContent = `主機目錄載入失敗：${error.message}；已儲存選取仍可核對。`;
            }
            if (!monitoringLoadGuard.isCurrent(sequence) || initializedDraftVersion !== draftVersion) return null;
            renderSavedHosts();
            resetMonitoringSensorPages();
            try { await loadMonitoringSensorPage(); }
            catch (error) {
                if (monitoringLoadGuard.isCurrent(sequence) && initializedDraftVersion === draftVersion)
                    showSensorError(error);
            }
            if (!monitoringLoadGuard.isCurrent(sequence) || initializedDraftVersion !== draftVersion) return null;
            baselineFingerprint = scopeFingerprint(monitoringRequest());
            updateSaveButton();
        } catch (error) {
            if (!monitoringLoadGuard.isCurrent(sequence) || draftVersionAtStart !== draftVersion) return null;
            for (const input of monitoringForm.querySelectorAll('input,select,button')) input.disabled = true;
            // 原因要留著，逾時或伺服器錯誤才看得出來；原因本身帶句號時不重複
            status.textContent = `監看範圍載入失敗：${error.message.replace(/。$/, '')}。若是權限不足，請由能檢視範圍內全部主機的管理者處理。`;
        }
    }
    document.getElementById('prtg-monitoring-host-prev').addEventListener('click', async () => {
        if (hostPageIndex > 0) { hostPageIndex--; await loadMonitoringHostPage(); }
    });
    document.getElementById('prtg-monitoring-host-next').addEventListener('click', async () => {
        if (hostPage?.nextCursor) { hostCursors[hostPageIndex + 1] = hostPage.nextCursor; hostPageIndex++; await loadMonitoringHostPage(); }
    });
    document.getElementById('prtg-monitoring-sensor-prev').addEventListener('click', async () => {
        if (sensorPageIndex > 0) { sensorPageIndex--; await loadMonitoringSensorPage(); }
    });
    document.getElementById('prtg-monitoring-sensor-next').addEventListener('click', async () => {
        if (sensorPage?.nextCursor) { sensorCursors[sensorPageIndex + 1] = sensorPage.nextCursor; sensorPageIndex++; await loadMonitoringSensorPage(); }
    });
    document.getElementById('prtg-monitoring-host-select-page').addEventListener('click', () => applyCurrentPageSelection('host', true));
    document.getElementById('prtg-monitoring-host-clear-page').addEventListener('click', () => applyCurrentPageSelection('host', false));
    document.getElementById('prtg-monitoring-host-select-search').addEventListener('click', () => addCurrentSearchResults('host'));
    document.getElementById('prtg-monitoring-host-select-cancel').addEventListener('click', () => cancelSelectionBatch('host'));
    document.getElementById('prtg-monitoring-sensor-select-page').addEventListener('click', () => applyCurrentPageSelection('sensor', true));
    document.getElementById('prtg-monitoring-sensor-clear-page').addEventListener('click', () => applyCurrentPageSelection('sensor', false));
    document.getElementById('prtg-monitoring-sensor-select-search').addEventListener('click', () => addCurrentSearchResults('sensor'));
    document.getElementById('prtg-monitoring-sensor-select-cancel').addEventListener('click', () => cancelSelectionBatch('sensor'));
    document.getElementById('prtg-monitoring-saved-host-prev').addEventListener('click', () => {
        if (savedHostPageIndex > 0) { savedHostPageIndex--; renderSavedHosts(); }
    });
    document.getElementById('prtg-monitoring-saved-host-next').addEventListener('click', () => {
        const search = savedHostSearch.value.trim().toLocaleLowerCase();
        const count = savedHostRows.filter(host => `${host.hostId} ${host.hostName} ${host.status}`.toLocaleLowerCase().includes(search)).length;
        if ((savedHostPageIndex + 1) * 100 < count) { savedHostPageIndex++; renderSavedHosts(); }
    });
    savedHostSearch.addEventListener('input', () => { savedHostPageIndex = 0; renderSavedHosts(); });
    document.getElementById('prtg-monitoring-selected-sensor-prev').addEventListener('click', () => {
        if (selectedSensorPageIndex > 0) { selectedSensorPageIndex--; renderSelectedSensors(); }
    });
    document.getElementById('prtg-monitoring-selected-sensor-next').addEventListener('click', () => {
        const count = sortedIds(sensorSelection).filter(id => String(id).includes(selectedSensorSearch.value.trim())).length;
        if ((selectedSensorPageIndex + 1) * 100 < count) { selectedSensorPageIndex++; renderSelectedSensors(); }
    });
    selectedSensorSearch.addEventListener('input', () => { selectedSensorPageIndex = 0; renderSelectedSensors(); });
    hostSearch.addEventListener('input', () => {
        if (activeSelectionBatch?.kind === 'host') cancelSelectionBatch('host', '主機搜尋文字已變更，批次已拒絕套用');
        cancelMonitoringPageRequest('host');
        clearTimeout(hostSearchTimer); hostSearchTimer = setTimeout(() => loadMonitoringHostPage(true).catch(e => { status.textContent = `主機目錄載入失敗：${e.message}`; }), 250);
    });
    sensorSearch.addEventListener('input', () => {
        if (activeSelectionBatch?.kind === 'sensor') cancelSelectionBatch('sensor', 'sensor 搜尋文字已變更，批次已拒絕套用');
        cancelMonitoringPageRequest('sensor');
        clearTimeout(sensorSearchTimer); sensorSearchTimer = setTimeout(() => {
            resetMonitoringSensorPages(); loadMonitoringSensorPage().catch(showSensorError);
        }, 250);
    });
    window.addEventListener('beforeunload', event => {
        if (monitoring && baselineFingerprint !== scopeFingerprint(monitoringRequest())) {
            event.preventDefault(); event.returnValue = '';
        }
    });
    monitoringForm.addEventListener('submit', async event => {
        event.preventDefault(); if (!monitoring) return;
        saveButton.disabled = true;
        let submitDraftVersion = null;
        try {
            let request = monitoringRequest();
            if (request.sensorIds.length && !request.hostIds.length) throw new Error('指定 sensor 時須同時勾選所屬主機。');
            const requestVersion = draftVersion;
            submitDraftVersion = requestVersion;
            const requestFingerprint = scopeFingerprint(request);
            if (!request.estimateToken || estimateFingerprint !== requestFingerprint) {
                const estimate = await estimateScope();
                if (!estimate) throw new Error('範圍在估算期間已變更，未送出儲存。');
            }
            request = monitoringRequest();
            if (requestVersion !== draftVersion || requestFingerprint !== scopeFingerprint(request))
                throw new Error('範圍在估算期間已變更，未送出儲存。');
            const putRequest = monitoringRequest();
            if (requestVersion !== draftVersion || requestFingerprint !== scopeFingerprint(putRequest))
                throw new Error('範圍在儲存前已變更，未送出儲存。');
            const savedRevision = await api.put('/api/prtg/monitoring', putRequest);
            if (requestVersion === draftVersion && requestFingerprint === scopeFingerprint(monitoringRequest())) {
                await loadMonitoring();
            } else {
                if (typeof savedRevision === 'string' && savedRevision.length) {
                    monitoring.revision = savedRevision;
                    baselineFingerprint = scopeFingerprint({ ...putRequest, revision: savedRevision });
                }
                invalidateEstimate();
                status.textContent = '已儲存送出時的範圍；送出期間表單又有變更，草稿已保留。請重新估算目前草稿，再儲存。';
            }
        } catch (error) {
            if (submitDraftVersion === null || submitDraftVersion === draftVersion)
                status.textContent = `儲存失敗：${error.message}。設定衝突時請重新載入頁面。`;
        }
        finally { updateSaveButton(); }
    });
    loadMonitoring();
}

const operationsStatus = document.getElementById('prtg-operations-status');
if (operationsStatus) {
    const labels = { pending: '等待重試', applied: '已追加／案件已涵蓋', unassigned: '已追加但尚未交辦',
        'waiting-netiq': '等待 NetIQ 成功紀錄', 'scope-paused': '範圍或資源對應已變更', 'rules-changed': '規則已變更，等待重新評估', shadow: '僅診斷證據',
        retry: '寫入或派工待重試', invalid: '證據無效', 'smtp-accepted': '已寄出',
        'no-qualified-recipient': '無合格收件人', 'sending-result-unknown': '寄送結果未知',
        'failed-or-unknown': '未收到 SMTP 確認，可能已送達；重試可能重複',
        'failed-or-not-sent': '寄送未完成（舊狀態）', 'not-sent': '本輪未送出',
        superseded: '已被取代，不再寄送', 'cancelled-formal-revoked': '已取消' };
    async function showOperations() {
        const button = document.getElementById('prtg-operations-refresh');
        button.disabled = true;
        operationsStatus.textContent = '正在讀取處理狀態…';
        try {
            const data = await api.get('/api/prtg/operations');
            operationsStatus.replaceChildren();
            const list = document.createElement('ul');
            // 主列只放看得懂的三項；編號與版本是查問題時才要的，收進「診斷明細」
            const addRow = (main, detailLines) => {
                const row = document.createElement('li');
                const text = document.createElement('span');
                text.textContent = main.join('｜');
                const details = document.createElement('details');
                const summary = document.createElement('summary');
                summary.textContent = '診斷明細';
                details.appendChild(summary);
                for (const line of detailLines) {
                    const item = document.createElement('div');
                    item.className = 'lf-text-meta';
                    item.textContent = line;
                    details.appendChild(item);
                }
                row.append(text, details);
                list.append(row);
            };
            for (const operation of data.operationVersions || []) {
                addRow([operation.kind, formatDateTime(operation.startedAtUtc), operation.state], [
                    `工作編號：${operation.operationId}`,
                    `設定版本：採用 ${operation.adoptedSettingsRevision} → 期望 ${operation.expectedSettingsRevision}`,
                    `範圍版本：採用 ${operation.adoptedScopeRevision} → 期望 ${operation.expectedScopeRevision}`,
                    `最後完成：${operation.lastCompletedStage}`
                ]);
            }
            for (const intent of data.notifications) {
                // 已被取代的項目不再寄送，收件人當時的狀態沒有意義（避免同列出現「等待重試」）
                const recipients = intent.status === 'superseded' ? '不再追蹤收件人'
                    : intent.recipients.map(r => `${labels[r.status] || r.status} ${r.count} 位`).join('、');
                addRow([intent.hostName || `主機 #${intent.hostId}`, intent.recordDate.slice(0, 10), labels[intent.status] || intent.status], [
                    `主機編號：${intent.hostId}`,
                    `通知設定版本：採用 ${intent.adoptedSettingsRevision || '未知'} → 期望 ${intent.expectedSettingsRevision}`,
                    `收件人：${recipients || '—'}`
                ]);
            }
            if (!list.childElementCount) operationsStatus.textContent = '可見範圍內尚無通知意圖。';
            else operationsStatus.append(list);
        } catch (error) { operationsStatus.textContent = `查詢失敗：${error.message}`; }
        finally { button.disabled = false; }
    }
    document.getElementById('prtg-operations-refresh').addEventListener('click', () => showOperations());
    showOperations();
}
