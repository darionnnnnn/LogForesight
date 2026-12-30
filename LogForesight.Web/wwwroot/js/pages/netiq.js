/**
 * NetIQ 維護（「系統管理 > NetIQ 維護」頁）：Sentinel 連線設定 CRUD ＋ 查詢節流參數
 * ＋ 掃描匯入（§1，回饋第十一輪自「資料匯入」頁搬來）＋ API 診斷，共三個分頁。
 *
 * 掃描精靈自成一個模組（`netiq-import-wizard.js`）：本檔已 400 行，把精靈整段搬進來
 * 會變成千行檔案，而精靈本身是完整獨立的一段流程（掃描→勾選→分組→匯入）。
 */

import { holdOpening, reportSaveFailure } from '../core/modal-guard.js';
import { api, getAiAvailable } from '../core/api.js';
import { renderTable, renderLoading, renderSpinner, toast, confirmAction, withBusy, bindTabs, guardLoad, applyBackfillDaysLimit, renderUpdatedAt, button } from '../core/ui.js';
import { roleText, statusNote, disclosure } from '../core/elements.js';
import { formatDateTime, formatUserName } from '../core/format.js';
import { initNetiqImportTab, refreshScanPicker } from './netiq-import-wizard.js';
import { pollWhile } from '../core/async-guards.js';
import { copyText } from '../core/clipboard.js';
import { readNumberFields } from '../core/number-field.js';
import { setFieldError, clearFieldError } from '../core/field-errors.js';

const tabs = bindTabs(document.getElementById('netiq-tabs'), { hash: true });
initNetiqImportTab({ reloadSentinels: () => reloadSentinels() });

// ── Sentinel 清單與編輯 ──────────────────────────────────────────────────────

const sentinelListContainer = document.getElementById('sentinel-list');
const sentinelForm = document.getElementById('sentinel-form');
const sentinelModal = new bootstrap.Modal(document.getElementById('sentinel-modal'));

let sentinels = [];
let editingSentinel = null;

/** 初次載入與存檔後的重新載入都經這裡：清單讀不到要在清單上說明，不能算成存檔失敗 */
const reloadSentinels = () => guardLoad(sentinelListContainer, loadSentinels);

async function loadSentinels() {
    renderLoading(sentinelListContainer, 3, { refresh: true });
    sentinels = await api.get('/api/admin/sentinels');
    renderSentinels();

    // 設定與匯入現在同一頁（§1）：剛補完探索帳密的 Sentinel 要立刻出現在「匯入」分頁的
    // 掃描下拉裡，否則使用者切過去看不到、以為沒存成功。傳已取回的清單，不讓它再查一次
    refreshScanPicker(sentinels);
}

function renderSentinels() {
    document.getElementById('sentinel-count').textContent = `共 ${sentinels.length} 台`;
    renderProbeSentinelOptions();

    renderTable(sentinelListContainer, {
        columns: [
            { title: '名稱', render: s => roleText('lf-text-title text-nowrap', s.name) },
            { title: '連線位址', render: s => roleText('lf-text-data', s.baseUrl || '') },
            { title: '作業系統', render: s => roleText('lf-text-meta', s.os === 'linux' ? 'Linux' : 'Windows') },
            { title: '探索帳密', render: s => renderDiscoverBadge(s) },
            { title: '主機數', className: 'text-end', render: s => String(s.hostCount) },
            { title: '狀態', render: s => renderSentinelActiveBadge(s.active) },
            { title: '', className: 'text-end', render: s => renderSentinelActions(s) }
        ],
        rows: sentinels,
        empty: { title: '尚無 Sentinel', hint: '按「新增 Sentinel」建立第一台，之後可在本頁的「匯入」分頁對它掃描匯入主機。' }
    });
}

function renderDiscoverBadge(sentinel) {
    const span = document.createElement('span');
    if (sentinel.credentialState === 'undecryptable') {
        // 密文存在但用目前金鑰解不開：canDiscover 仍是 true（只看欄位非空），要先判這個
        span.className = 'lf-badge lf-badge--danger';
        span.textContent = '密碼無法解密';
        span.title = '金鑰檔與資料庫不相符，請編輯後重新輸入密碼';
    } else if (sentinel.canDiscover) {
        span.className = 'lf-badge lf-badge--success';
        span.textContent = '已設定';
    } else {
        span.className = 'lf-text-meta';
        span.textContent = sentinel.hasPassword ? '缺帳號' : '未設定';
    }
    return span;
}

function renderSentinelActiveBadge(active) {
    const span = document.createElement('span');
    span.className = `lf-badge lf-badge--${active ? 'success' : 'secondary'}`;
    span.textContent = active ? '啟用' : '停用（暫停輪巡）';
    return span;
}

function renderSentinelActions(sentinel) {
    const wrap = document.createElement('div');
    wrap.className = 'd-flex gap-1 justify-content-end';

    wrap.appendChild(button('編輯', { variant: 'outline-primary', opens: 'dialog', onClick: () => openSentinelModal(sentinel) }));
    wrap.appendChild(button(sentinel.active ? '停用' : '啟用', { variant: 'outline-secondary', onClick: () => onToggleSentinelActive(sentinel) }));
    wrap.appendChild(button('刪除', { variant: 'outline-danger', onClick: () => onDeleteSentinel(sentinel) }));

    return wrap;
}

async function onToggleSentinelActive(sentinel) {
    try {
        await api.put(`/api/admin/sentinels/${sentinel.sentinelId}/active`, { active: !sentinel.active });
        toast(sentinel.active ? `已停用「${sentinel.name}」（暫停輪巡）` : `已啟用「${sentinel.name}」`, 'success');
        await reloadSentinels();
    } catch {
        // 錯誤已由 api.js 顯示
    }
}

async function onDeleteSentinel(sentinel) {
    const confirmed = await confirmAction({
        title: '刪除 Sentinel',
        message: sentinel.hostCount > 0
            ? `「${sentinel.name}」轄下有 ${sentinel.hostCount} 台使用中的主機，刪除後這些主機會停用並標記為孤兒（可於主機頁重新綁定到其他 Sentinel，歷史紀錄不受影響）。確定要刪除嗎？`
            : `將刪除 Sentinel「${sentinel.name}」。此操作無法復原。`,
        confirmText: '刪除'
    });
    if (!confirmed) return;

    try {
        await api.delete(`/api/admin/sentinels/${sentinel.sentinelId}`);
        toast(`已刪除 Sentinel「${sentinel.name}」`, 'success');
        await reloadSentinels();
    } catch {
        // 錯誤已由 api.js 顯示
    }
}

function openSentinelModal(sentinel) {
    editingSentinel = sentinel ?? null;

    document.getElementById('sentinel-modal-title').textContent = sentinel ? `編輯 ${sentinel.name}` : '新增 Sentinel';
    document.getElementById('sentinel-name').value = sentinel?.name ?? '';
    document.getElementById('sentinel-base-url').value = sentinel?.baseUrl ?? '';
    document.getElementById('sentinel-username').value = sentinel?.username ?? '';
    document.getElementById('sentinel-os').value = sentinel?.os ?? 'windows';
    document.getElementById('sentinel-use-esm').checked = sentinel?.useEsmDirectory ?? false;
    document.getElementById('sentinel-password').value = '';
    document.getElementById('sentinel-password-hint').textContent = sentinel?.credentialState === 'undecryptable'
        ? '已儲存的密碼無法解密（金鑰檔與資料庫不相符），請重新輸入。'
        : sentinel?.hasPassword
            ? '已設定，留空＝不變更。'
            : '留空＝此 Sentinel 無法主動掃描。';
    document.getElementById('sentinel-test-result').replaceChildren();   // 換一台編輯時不留上一台的測試結果
    for (const id of ['sentinel-name', 'sentinel-base-url', 'sentinel-username', 'sentinel-password']) {
        clearFieldError(document.getElementById(id));       // 也不留上一次缺欄位的紅框
    }

    sentinelModal.show();
}

document.getElementById('btn-new-sentinel').addEventListener('click', () => openSentinelModal(null));

/**
 * Sentinel modal 的缺欄位提示：訊息寫在 modal 底部的結果區，小螢幕不一定看得到，
 * 所以同時把該欄標紅並移入焦點；使用者一開始輸入就解除標紅。
 */
function flagMissingField(inputId, message) {
    document.getElementById('sentinel-test-result').replaceChildren(statusNote('warning', message));
    const input = document.getElementById(inputId);
    if (!input) return;
    setFieldError(input, message);
    input.addEventListener('input', () => {
        clearFieldError(input);
        document.getElementById('sentinel-test-result').replaceChildren();
    }, { once: true });
    input.focus();
}

document.getElementById('sentinel-test-connection').addEventListener('click', async () => {
    const baseUrl = document.getElementById('sentinel-base-url').value.trim();
    const username = document.getElementById('sentinel-username').value.trim();
    const password = document.getElementById('sentinel-password').value;
    const resultEl = document.getElementById('sentinel-test-result');

    // 輸入缺漏：就地 statusNote＋該欄標紅並取得焦點，不發出請求
    const missing = !baseUrl ? ['sentinel-base-url', '請先輸入連線位址']
        : !username ? ['sentinel-username', '請先輸入探索帳號']
        : (!password && !editingSentinel?.hasPassword) ? ['sentinel-password', '請先輸入探索密碼'] : null;
    if (missing) { flagMissingField(...missing); return; }

    const testButton = document.getElementById('sentinel-test-connection');
    const sentinelElement = document.getElementById('sentinel-modal');
    const restore = withBusy(testButton, '測試中', sentinelElement);
    const sameOpening = holdOpening(sentinelElement);
    sameOpening.done();   // 只是測試，還沒送出：關閉要照常詢問
    resultEl.replaceChildren();

    try {
        // password 留空＝沿用既有密碼測試，與儲存時的 write-only 語意一致（僅編輯既有 Sentinel 時有效）
        const result = await api.post('/api/admin/sentinels/test-connection', {
            sentinelId: editingSentinel?.sentinelId ?? 0,
            baseUrl,
            username,
            password: password || null
        });

        if (!sameOpening()) return;   // 已改開別台：這台的結果與憑證指紋不能寫進去
        resultEl.replaceChildren(...[result.success
            ? statusNote('success', `${result.message}（耗時 ${result.elapsedMs}ms）`)
            : statusNote('error', result.message), presentedFingerprint(result.presentedCertificateSha256)].filter(Boolean));
    } catch {
        // 輸入不合法（如既有 Sentinel 找不到）由 api.js 以 toast 顯示；此處不用另外處理
    } finally {
        restore();
    }
});

sentinelForm.addEventListener('submit', async event => {
    event.preventDefault();

    const name = document.getElementById('sentinel-name').value.trim();
    if (!name) {
        flagMissingField('sentinel-name', '請輸入 Sentinel 名稱');
        return;
    }

    const saveButton = document.getElementById('sentinel-save');
    const sentinelElement = document.getElementById('sentinel-modal');
    const restore = withBusy(saveButton, '儲存中', sentinelElement);
    const sameOpening = holdOpening(sentinelElement);
    const before = editingSentinel;

    try {
        await api.post('/api/admin/sentinels', {
            sentinelId: editingSentinel?.sentinelId ?? 0,
            name,
            baseUrl: document.getElementById('sentinel-base-url').value.trim(),
            username: document.getElementById('sentinel-username').value.trim(),
            os: document.getElementById('sentinel-os').value,
            useEsmDirectory: document.getElementById('sentinel-use-esm').checked,
            // 留空字串＝不變更（後端 write-only 語意）；沒有勾選清除密碼的介面，
            // 需要清空密碼的情境（例如帳密停用）改用「停用」而非清空密碼
            password: document.getElementById('sentinel-password').value || null
        }, { silent: true });

        // 第一台剛加好時還沒有任何主機，下一步只有匯入：直接切過去
        const isFirst = !before && sentinels.length === 0;
        toast(`${before ? '已更新 Sentinel' : '已新增 Sentinel'} ${name}${isFirst ? '，接著匯入主機' : ''}`, 'success');
        if (sameOpening()) sentinelModal.hide();
        await reloadSentinels();
        if (isFirst) tabs.show('import');
    } catch (error) {
        reportSaveFailure(error, sameOpening, name);
    } finally {
        sameOpening.done();
        restore();
    }
});

// ── 連線與節流參數 ───────────────────────────────────────────────────────────

const advanced = document.getElementById('netiq-advanced');
const advancedToggle = disclosure('進階', advanced);
advanced.before(advancedToggle);

/** 展開「進階」並把焦點移到指定欄位（收合中的欄位無法聚焦）；不是進階裡的欄位就不動 */
function revealAdvanced(field) {
    if (!field || !advanced.contains(field)) return;
    if (advancedToggle.getAttribute('aria-expanded') !== 'true') advancedToggle.click();
    field.focus();
}

// 連到收合區欄位的錨點（#opt-…）
function revealFromHash() {
    revealAdvanced(document.getElementById(location.hash.slice(1)));
}
revealFromHash();
window.addEventListener('hashchange', revealFromHash);

// 瀏覽器內建的欄位驗證（min／max）在送出前發生，事件不冒泡，以擷取階段接
advanced.addEventListener('invalid', event => revealAdvanced(event.target), true);

async function loadOptions() {
    const [options, aiReady] = await Promise.all([
        api.get('/api/admin/netiq/options'),
        getAiAvailable()
    ]);
    document.getElementById('opt-query-delay').value = options.queryDelayMs;
    document.getElementById('opt-page-size').value = options.pageSize;
    document.getElementById('opt-max-results').value = options.maxResultsPerJob;
    document.getElementById('opt-timeout').value = options.timeoutSeconds;
    document.getElementById('opt-retry-count').value = options.retryCount;
    document.getElementById('opt-allow-invalid-certs').checked = options.allowInvalidCertificates;
    document.getElementById('opt-trusted-cert').value = (options.trustedCertificateSha256 ?? '').split(',').join('\n');
    document.getElementById('opt-backfill-days').value = options.backfillDays;
    document.getElementById('opt-max-parallel-servers').value = options.maxParallelServers;
    document.getElementById('opt-max-parallel-queries').value = options.maxParallelQueriesPerServer;
    document.getElementById('opt-chat-live-fetch').checked = options.chatLiveFetchEnabled;
    // 這個選項只服務「詢問 AI」對話的 fallback 路徑，AI 未設定時整條路徑無意義，隱藏但保留值
    // （docs/archive/FEEDBACK-7-PLAN.md）
    document.getElementById('opt-chat-live-fetch-wrap').classList.toggle('d-none', !aiReady);

    // 離線示範資料開關（§13）：僅非 Production 顯示（canUseOfflineDemo）；開啟時亮警示徽章
    document.getElementById('opt-offline-demo').checked = options.useOfflineDemoData;
    document.getElementById('opt-offline-demo-wrap').classList.toggle('d-none', !options.canUseOfflineDemo);
    document.getElementById('opt-offline-demo-badge').classList.toggle('d-none', !options.useOfflineDemoData);

    applyBackfillDaysLimit(
        'opt-backfill-days',
        'opt-backfill-days-help',
        options.maxBackfillDays,
        `每台主機每次執行往回檢查幾天內有沒有缺漏或需要補跑的日子（上限 ${options.maxBackfillDays} 天），已完成的日子不會重跑。正式環境建議 1（只查前一天）——2000 台規模下對 Sentinel 做大量歷史日查詢會拖垮執行時間。需要補較久以前的歷史時可暫時調大此值、跑一次、再調回來。`
    );

    renderUpdatedAt(document.getElementById('netiq-options-updated'), options);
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

document.getElementById('netiq-options-form').addEventListener('submit', async event => {
    event.preventDefault();

    // 數字欄位全是必填：清空的欄位不能被當成 0 送出（readNumberFields 會在欄位上標錯並阻止送出）
    const numbers = readNumberFields({
        queryDelayMs: { source: 'opt-query-delay', integer: true },
        pageSize: { source: 'opt-page-size', integer: true },
        maxResultsPerJob: { source: 'opt-max-results', integer: true },
        timeoutSeconds: { source: 'opt-timeout', integer: true },
        retryCount: { source: 'opt-retry-count', integer: true },
        backfillDays: { source: 'opt-backfill-days', integer: true },
        maxParallelServers: { source: 'opt-max-parallel-servers', integer: true },
        maxParallelQueriesPerServer: { source: 'opt-max-parallel-queries', integer: true }
    });
    if (!numbers.ok) {
        revealAdvanced(advanced.querySelector('.is-invalid'));
        return;
    }

    const saveButton = document.getElementById('netiq-options-save');
    const restore = withBusy(saveButton, '儲存中');
    try {
        const options = await api.put('/api/admin/netiq/options', {
            queryDelayMs: numbers.values.queryDelayMs,
            pageSize: numbers.values.pageSize,
            maxResultsPerJob: numbers.values.maxResultsPerJob,
            timeoutSeconds: numbers.values.timeoutSeconds,
            retryCount: numbers.values.retryCount,
            allowInvalidCertificates: document.getElementById('opt-allow-invalid-certs').checked,
            trustedCertificateSha256: document.getElementById('opt-trusted-cert').value.trim(),
            backfillDays: numbers.values.backfillDays,
            maxParallelServers: numbers.values.maxParallelServers,
            maxParallelQueriesPerServer: numbers.values.maxParallelQueriesPerServer,
            chatLiveFetchEnabled: document.getElementById('opt-chat-live-fetch').checked,
            useOfflineDemoData: document.getElementById('opt-offline-demo').checked
        });
        toast('已儲存連線與節流參數', 'success');
        // 重新套用（含離線示範徽章）——儲存後徽章要即時反映
        document.getElementById('opt-offline-demo').checked = options.useOfflineDemoData;
        document.getElementById('opt-offline-demo-badge').classList.toggle('d-none', !options.useOfflineDemoData);
        // 指紋存成正規化寫法（大寫、無分隔），欄位換成實際存入的值
        document.getElementById('opt-trusted-cert').value = (options.trustedCertificateSha256 ?? '').split(',').join('\n');
        renderUpdatedAt(document.getElementById('netiq-options-updated'), options);
    } catch {
        // 錯誤已由 api.js 顯示
    } finally {
        restore();
    }
});

// ── NetIQ API 診斷（probe，「診斷」分頁）────────────────────────────────────

const probeSentinelSelect = document.getElementById('probe-sentinel');
const probeStartButton = document.getElementById('probe-start');
const probeStateEl = document.getElementById('probe-state');
const probeOutputEl = document.getElementById('probe-output');
const probeCopyButton = document.getElementById('probe-copy');
const metadataProbeStartButton = document.getElementById('probe-metadata-start');
const metadataProbeStateEl = document.getElementById('probe-metadata-state');
const metadataProbeOutputEl = document.getElementById('probe-metadata-output');
const metadataProbeCopyButton = document.getElementById('probe-metadata-copy');

let probePollTimer = null;

function renderProbeSentinelOptions() {
    const previousValue = probeSentinelSelect.value;
    probeSentinelSelect.replaceChildren();

    if (sentinels.length === 0) {
        const option = document.createElement('option');
        option.value = '';
        option.textContent = '（尚無 Sentinel，請先在「設定」分頁新增）';
        probeSentinelSelect.appendChild(option);
        probeSentinelSelect.disabled = true;
        return;
    }

    probeSentinelSelect.disabled = false;
    for (const sentinel of sentinels) {
        const option = document.createElement('option');
        option.value = String(sentinel.sentinelId);
        option.textContent = sentinel.credentialState === 'undecryptable'
            ? `${sentinel.name}（密碼無法解密）`
            : sentinel.canDiscover ? sentinel.name : `${sentinel.name}（帳密未設定）`;
        probeSentinelSelect.appendChild(option);
    }
    if (previousValue && sentinels.some(s => String(s.sentinelId) === previousValue)) {
        probeSentinelSelect.value = previousValue;
    }
}

/** 輪詢更新時只換文字節點、不重建 spinner（避免每次輪詢動畫重置閃爍） */
function setProbeSpinnerText(text) {
    if (!probeStateEl.querySelector('.spinner-border')) {
        renderSpinner(probeStateEl, text);
        return;
    }
    probeStateEl.querySelector('span:last-child').textContent = text;
}

function renderProbeStatus(status) {
    probeSentinelSelect.disabled = status.isRunning || sentinels.length === 0;
    probeStartButton.disabled = status.isRunning;
    metadataProbeStartButton.disabled = status.isRunning;
    if (status.mode === 'metadata-shape') {
        metadataProbeOutputEl.value = status.output || '';
        metadataProbeCopyButton.disabled = !status.output;
        if (status.isRunning) {
            metadataProbeStateEl.textContent = `Sentinel #${status.sentinelId}：執行中（安全欄位形狀探測）…`;
        } else if (status.completedAt) {
            metadataProbeStateEl.replaceChildren(statusNote(status.success ? 'success' : 'error',
                `Sentinel #${status.sentinelId}：上次執行 ${formatDateTime(status.completedAt)}　` +
                (status.success ? '完成' : '未完成；請查看安全原因')));
        } else {
            metadataProbeStateEl.textContent = '';
        }
        return;
    }

    probeOutputEl.value = status.output || '';
    if (status.output) {
        probeOutputEl.scrollTop = probeOutputEl.scrollHeight;
    }
    probeCopyButton.disabled = !status.output;

    if (status.isRunning) {
        probeStartButton.disabled = true;
        setProbeSpinnerText(`執行中（${status.sentinelName}）…${status.latestMessage ? '　' + status.latestMessage : ''}`);
        return;
    }

    probeStartButton.disabled = false;
    if (!status.completedAt) {
        probeStateEl.textContent = '';
        return;
    }
    probeStateEl.replaceChildren(statusNote(status.success ? 'success' : 'error',
        `上次執行：${formatDateTime(status.completedAt)}　` +
        (status.success ? '完成（詳見下方輸出，個別步驟仍可能失敗，請自行檢視）' : '執行中發生錯誤，詳見下方輸出')));
}

async function refreshProbeStatus() {
    let status;
    try {
        status = await api.get('/api/admin/netiq/probe/status', { silent: true });
    } catch {
        return;
    }
    renderProbeStatus(status);

    if (status.isRunning && !probePollTimer) {
        probePollTimer = pollWhile(async () => {
            const latest = await api.get('/api/admin/netiq/probe/status', { silent: true, background: true }).catch(() => null);
            if (!latest) return;
            renderProbeStatus(latest);
            if (!latest.isRunning) {
                probePollTimer = null;
                return false;
            }
        }, 2000);
    }
}

probeStartButton.addEventListener('click', async () => {
    const sentinelId = Number(probeSentinelSelect.value);
    if (!sentinelId) {
        probeStateEl.replaceChildren(statusNote('warning', '請先選擇要診斷的 Sentinel'));
        return;
    }

    // 不用 withBusy：啟動成功後按鈕的 disabled 狀態要交給輪詢邏輯接管（診斷本身還在跑），
    // withBusy 的 restore 會在這裡的 await 之後無條件把 disabled 改回 false，跟輪詢邏輯打架
    probeStartButton.disabled = true;
    try {
        await api.post('/api/admin/netiq/probe/start', {
            sentinelId,
            sampleIp: document.getElementById('probe-sample-ip').value.trim() || null,
            sampleLinuxIp: document.getElementById('probe-sample-linux-ip').value.trim() || null
        });
        toast('已開始診斷，完成前可切換分頁，稍後回來查看即可', 'success');
        await refreshProbeStatus();
    } catch {
        // 錯誤訊息已由 api.js 以 toast 顯示；啟動失敗，交還控制權
        probeStartButton.disabled = false;
    }
});

metadataProbeStartButton.addEventListener('click', async () => {
    const sentinelId = Number(probeSentinelSelect.value);
    if (!sentinelId) {
        metadataProbeStateEl.replaceChildren(statusNote('warning', '請先選擇要探測的 Sentinel'));
        return;
    }

    metadataProbeStartButton.disabled = true;
    try {
        await api.post('/api/admin/netiq/probe/metadata/start', { sentinelId });
        toast('已開始安全欄位探測；報告不含回應值', 'success');
        await refreshProbeStatus();
    } catch {
        metadataProbeStartButton.disabled = false;
    }
});

probeCopyButton.addEventListener('click', async () => {
    const copied = await copyText(probeOutputEl.value);
    if (copied.ok) toast('已複製診斷輸出', 'success');
    else probeStateEl.replaceChildren(statusNote('error', `複製失敗：${copied.reason}`));
});

metadataProbeCopyButton.addEventListener('click', async () => {
    const copied = await copyText(metadataProbeOutputEl.value);
    if (copied.ok) toast('已複製安全欄位形狀報告', 'success');
    else metadataProbeStateEl.replaceChildren(statusNote('error', `複製失敗：${copied.reason}`));
});

reloadSentinels();
// 讀到之後才能儲存：讀不到時欄位是空的，存下去會清掉信任的憑證指紋
const optionsLoadState = document.getElementById('netiq-options-state');
guardLoad(optionsLoadState, async () => {
    await loadOptions();
    optionsLoadState.replaceChildren();
    document.getElementById('netiq-options-save').disabled = false;
});
refreshProbeStatus();
