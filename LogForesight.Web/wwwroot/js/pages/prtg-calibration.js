/**
 * 校準數值匯出頁面模組（docs/archive/FEEDBACK-37-PLAN.md 批次A4）
 */

import { api, saveBlobAsFile } from '../core/api.js';
import { toast, withBusy, guardLoad, renderLoading, renderSpinner, renderEmpty } from '../core/ui.js';
import { statusNote } from '../core/elements.js';
import { formatNumber, formatTime } from '../core/format.js';

let latestStatusData = null;

/** 四張校準卡的鍵；載入指示與失敗收斂都要逐張處理，不能只管其中一張 */
const CARD_KEYS = [
    'prtg-value-baseline', 'prtg-rule-thresholds',
    'triggered-fetch-magnitude', 'residual-credential-thresholds'
];

function getBadgeClass(status) {
    switch (status) {
        case 'Sufficient':
            return 'badge bg-success';
        case 'Available':
            return 'badge bg-info text-dark';
        case 'Insufficient':
            return 'badge bg-warning text-dark';
        case 'Unavailable':
            return 'badge bg-secondary';
        default:
            return 'badge bg-secondary';
    }
}

function createMetricRow(label, value) {
    const row = document.createElement('div');
    row.className = 'd-flex justify-content-between align-items-center py-1 border-bottom border-light small';

    const labelSpan = document.createElement('span');
    labelSpan.className = 'text-muted';
    labelSpan.textContent = label;

    const valueSpan = document.createElement('span');
    valueSpan.className = 'fw-semibold font-monospace';
    valueSpan.textContent = String(value);

    row.append(labelSpan, valueSpan);
    return row;
}

function renderExplanations(containerId, list) {
    const container = document.getElementById(containerId);
    if (!container) return;
    container.replaceChildren();

    if (!list || list.length === 0) {
        const li = document.createElement('li');
        li.className = 'text-muted';
        li.textContent = '無特殊說明';
        container.appendChild(li);
        return;
    }

    for (const text of list) {
        const li = document.createElement('li');
        li.className = 'mb-1';
        li.textContent = text;
        container.appendChild(li);
    }
}

// 值型基線逐日列序列化後的平均位元組數（估算值，只用於匯出前提示）
const EXPORT_BYTES_PER_BASELINE_ROW = 300;

/** 門檻鍵的中文標籤（後端 CurrentThresholds 的鍵；沒對應到的鍵原樣顯示） */
const THRESHOLD_LABELS = {
    RequiredHosts: '需要主機數',
    AvailableCoverageDays: '可用所需涵蓋天數',
    SufficientCoverageDays: '充足所需涵蓋天數',
    MinDailyUsableHours: '單日可用小時數下限',
    WindowDays: '評估視窗天數',
    AvailableDays: '可用所需天數',
    SufficientDays: '充足所需天數',
    AvailableHits: '可用所需命中筆數',
    SufficientHits: '充足所需命中筆數',
    AvailableHostDays: '可用所需主機日數',
    SufficientHostDays: '充足所需主機日數'
};

/** 門檻現值：後端已算好並隨判定回傳，沒有這一段的話使用者只看得到「目前多少」、
 *  看不到「需要多少」，而這頁存在的理由正是回答「還差多少」 */
function renderThresholds(cardKey, thresholds) {
    const container = document.getElementById(`thresholds-${cardKey}`);
    if (!container) return;
    container.replaceChildren();

    const entries = Object.entries(thresholds ?? {});
    if (entries.length === 0) {
        const empty = document.createElement('div');
        empty.className = 'lf-text-meta';
        empty.textContent = '-';
        container.appendChild(empty);
        return;
    }

    for (const [key, value] of entries) {
        const label = THRESHOLD_LABELS[key] ?? key;
        const displayVal = typeof value === 'number' ? formatNumber(value) : String(value);
        container.appendChild(createMetricRow(label, displayVal));
    }
}

/** 指標值為零或空：揭露類指標（只在有排除時才有意義）此時不顯示 */
const isEmptyMetric = value => value == null || value === '' || value === 0;

/**
 * metricLabels 每列：[鍵, 標籤, 顯示覆寫?, 選項?]；選項 { hideWhenEmpty: true } 的列在值為零或空時不顯示，
 * { format: v => 字串 } 自訂顯示。
 */
function renderCard(cardKey, itemData, metricLabels) {
    if (!itemData) return;

    const badge = document.getElementById(`badge-${cardKey}`);
    if (badge) {
        badge.className = getBadgeClass(itemData.status);
        badge.textContent = itemData.statusText || itemData.status;
    }

    const metricsContainer = document.getElementById(`metrics-${cardKey}`);
    if (metricsContainer) {
        metricsContainer.replaceChildren();
        if (itemData.keyMetrics) {
            for (const [key, label, displayOverride, options] of metricLabels) {
                if (key in itemData.keyMetrics) {
                    const rawVal = itemData.keyMetrics[key];
                    if (options?.hideWhenEmpty && isEmptyMetric(rawVal)) continue;
                    const displayVal = displayOverride ?? (options?.format ? options.format(rawVal)
                        : typeof rawVal === 'number' ? formatNumber(rawVal) : String(rawVal));
                    metricsContainer.appendChild(createMetricRow(label, displayVal));
                }
            }
        }
    }

    renderThresholds(cardKey, itemData.currentThresholds);
    renderExplanations(`explanations-${cardKey}`, itemData.explanations);
}

function updateExportButtonState() {
    const exportBtn = document.getElementById('calibration-export-btn');
    const overrideCheck = document.getElementById('calibration-override-check');
    if (!exportBtn || !overrideCheck) return;

    if (!latestStatusData) {
        exportBtn.disabled = true;
        return;
    }

    if (latestStatusData.canExport) {
        exportBtn.disabled = false;
    } else {
        exportBtn.disabled = !overrideCheck.checked;
    }
}

function renderAssessment(data) {
    latestStatusData = data;

    // 1. PRTG 值型基線
    renderCard('prtg-value-baseline', data.prtgValueBaseline, [
        ['WhitelistedSensors', '白名單感測器數'],
        ['MappedHosts', '已對應主機數'],
        ['MaxCoverageDays', '最長涵蓋天數'],
        ['HostsReachingAvailable', '達可用標準主機數'],
        ['HostsReachingSufficient', '達充足標準主機數'],
        ['EarliestOkDate', '最早有效資料日'],
        ['LatestOkDate', '最晚有效資料日'],
        ['SensorsWithoutValues', '白名單內無數值的 sensor 數'],
        ['UnmappedSensors', '未對應主機的 sensor 數'],
        ['SnapshotTargets', '快照目標感測器數'],
        ['SnapshotSensors24h', '近 24 小時有取樣的感測器數'],
        ['SnapshotCoverage24h', '近 24 小時平均取樣涵蓋（%）'],
        ['ValueBaselineRows', '值型基線逐日列數（決定完整匯出大小）']
    ]);

    // 2. PRTG 狀態規則門檻（只重算 down/flapping/warning）
    renderCard('prtg-rule-thresholds', data.prtgRuleThresholds, [
        ['DistinctCoverageDays', '可信完整涵蓋日數'],
        ['DownSensorDays', 'down sensor-日數'],
        ['FlappingSensorDays', 'flapping sensor-日數'],
        ['WarningSensorDays', 'warning sensor-日數'],
        ['SilentDeviceDays', 'silent device-日數', '未評估'],
        ['TotalRuleHits', '三種狀態規則命中筆數']
    ]);

    // 3. 數值取得量級
    renderCard('triggered-fetch-magnitude', data.triggeredFetchMagnitude, [
        ['DaysWithValues', '有數值天數'],
        ['WindowDays', '評估視窗天數'],
        ['SensorsPerNightMin', '每日 sensor 數（最少）'],
        ['SensorsPerNightMedian', '每日 sensor 數（中位）'],
        ['SensorsPerNightMax', '每日 sensor 數（最多）'],
        ['RowsPerNightMin', '每日列數（最少）'],
        ['RowsPerNightMedian', '每日列數（中位）'],
        ['RowsPerNightMax', '每日列數（最多）'],
        ['UsableRatio', '可用資料佔比（0～1）'],
        ['SampledRatio', '快照取樣佔比（0～1）'],
        ['OkRatio', 'PRTG 真平均佔比（0～1）']
    ]);

    // 4. 殘留判定門檻
    renderCard('residual-credential-thresholds', data.residualCredentialThresholds, [
        ['CandidateHostDays', '候選主機日數'],
        ['DistinctCoverageDays', '相異涵蓋天數'],
        ['SampledCandidates', '已取樣候選數'],
        ['TruncatedRatio', '明細截斷比例'],
        ['MatchedCount', '現行門檻命中數'],
        // 容量揭露：資料量超過上限、只判定了一部分時才出現（後端說明另有一句白話）
        ['HistoryCoverageFrom', '歷史只納入', undefined, { hideWhenEmpty: true, format: date => `${date} 起` }],
        ['CandidatesExcludedByCapacity', '因資料量未判定的候選（筆）', undefined, { hideWhenEmpty: true }],
        ['CandidatesBeyondCountLimit', '超過筆數上限未取的候選（筆）', undefined, { hideWhenEmpty: true }],
        ['RecordsSkippedOversize', '內容過大而略過的紀錄（筆）', undefined, { hideWhenEmpty: true }]
    ]);

    const sizeHint = document.getElementById('calibration-export-size-hint');
    if (sizeHint) {
        const rows = data.prtgValueBaseline?.keyMetrics?.ValueBaselineRows;
        if (rows > 0) {
            const mb = Math.max(0.1, Math.round(rows * EXPORT_BYTES_PER_BASELINE_ROW / 1048576 * 10) / 10);
            sizeHint.textContent = `完整匯出約含 ${formatNumber(rows)} 列逐日資料、約 ${mb} MB；勾選「只匯出摘要」可大幅縮小檔案`;
        } else {
            sizeHint.textContent = '';
        }
    }

    const hint = document.getElementById('calibration-status-hint');
    if (hint) {
        const timeStr = formatTime(new Date());
        if (data.canExport) {
            hint.className = '';
            hint.replaceChildren(statusNote('success', `計算完成（${timeStr}）：四項指標皆達標，可直接匯出`));
        } else {
            // 直接點名是哪幾項卡住匯出——只說「部分指標未達標」會讓使用者得自己四張卡逐一比對
            const blocking = [
                data.prtgValueBaseline,
                data.prtgRuleThresholds,
                data.triggeredFetchMagnitude,
                data.residualCredentialThresholds
            ].filter(item => item && !item.isEligible).map(item => item.itemName);

            hint.className = '';
            hint.replaceChildren(statusNote('warning', blocking.length > 0
                ? `計算完成（${timeStr}）：${blocking.join('、')} 未達標，需勾選覆寫才可匯出`
                : `計算完成（${timeStr}）：部分指標未達標，需勾選覆寫才可匯出`));
        }
    }

    updateExportButtonState();
}

/**
 * 判定查詢是四項重查詢，動輒數十秒：四張卡先放骨架列，狀態那行放 spinner。
 * 失敗時由 guardLoad 收成可重試的狀態：說明與「重試」放在工具列下方的整寬區塊（calibration-empty），
 * 按鈕旁的狀態列只清空——放進狀態列會把「重新計算」擠到垂直置中；四張卡收起，成功（含重試成功）時再出現並清掉錯誤區塊
 * （錯誤 toast 由 api.js 統一發，這裡不再自己發一次）。
 */
async function runAssessment() {
    const calcBtn = document.getElementById('calibration-calc-btn');
    const hintEl = document.getElementById('calibration-status-hint');
    const errorEl = document.getElementById('calibration-empty');
    const metricEls = CARD_KEYS
        .map(key => document.getElementById(`metrics-${key}`))
        .filter(Boolean);
    const restore = withBusy(calcBtn, '計算中…');

    showCards();
    if (hintEl) renderSpinner(hintEl, '判定查詢執行中…');
    metricEls.forEach(el => renderLoading(el, 3));

    try {
        const ok = await guardLoad([errorEl, hintEl, ...metricEls], async () => {
            // 四項重查詢動輒數十秒，預設 60 秒會把它打成逾時
            const data = await api.get(`/api/admin/calibration/status`, { timeoutMs: 300000 });
            showCards();
            renderAssessment(data);
            toast('校準指標評估計算完成', 'success');
            return true;
        });
        if (!ok) document.getElementById('calibration-cards')?.classList.add('d-none');
    } finally {
        restore();
    }
}

async function downloadPackage() {
    const exportBtn = document.getElementById('calibration-export-btn');
    const overrideCheck = document.getElementById('calibration-override-check');
    const isOverride = overrideCheck ? overrideCheck.checked : false;
    const summaryCheck = document.getElementById('calibration-summary-check');
    const isSummary = summaryCheck ? summaryCheck.checked : false;

    const restore = withBusy(exportBtn, '匯出中…');

    try {
        const detailParam = isSummary ? '&detail=summary' : '';
        const { blob, filename } = await api.download(
            `/api/admin/calibration/export?override=${isOverride ? 'true' : 'false'}${detailParam}`,
            { timeoutMs: 300000, silent: true });
        saveBlobAsFile(blob, filename
            || `calibration-${new Date().toISOString().slice(0, 10).replace(/-/g, '')}.json`);

        toast('校準數值封裝檔已成功匯出', 'success');
    } catch (error) {
        toast(error?.message || '下載失敗，請稍後再試。', 'danger');
    } finally {
        restore();
    }
}

function bindEvents() {
    const calcBtn = document.getElementById('calibration-calc-btn');
    calcBtn?.addEventListener('click', runAssessment);

    const overrideCheck = document.getElementById('calibration-override-check');
    overrideCheck?.addEventListener('change', updateExportButtonState);

    const exportBtn = document.getElementById('calibration-export-btn');
    exportBtn?.addEventListener('click', downloadPackage);
}

/** 尚未計算時只顯示一處空狀態，四張卡在第一次計算開始後才出現。 */
function renderCalibrationEmpty() {
    const empty = document.getElementById('calibration-empty');
    if (empty) renderEmpty(empty, { title: '尚未執行判定查詢', hint: '請點選上方「重新計算」。' });
}

function showCards() {
    document.getElementById('calibration-empty')?.replaceChildren();
    document.getElementById('calibration-cards')?.classList.remove('d-none');
}

export function initCalibration() {
    renderCalibrationEmpty();
    bindEvents();
}
