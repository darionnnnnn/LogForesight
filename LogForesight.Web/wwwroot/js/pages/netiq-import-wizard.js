/**
 * NetIQ 掃描匯入（docs/WEB-SPEC.md §9.9a「匯入」分頁）。
 *
 * §1（回饋第十一輪）自 `imports.js` 整段搬來並抽成獨立模組：Sentinel 的設定與掃描是
 * 同一件事的兩半，本來分在兩頁；搬過來後若直接併進 `netiq.js`（原本已 400 行）
 * 會變成一支千行檔案，所以精靈自成一個模組，由 `netiq.js` 呼叫 `initNetiqImportTab()` 掛載。
 * 行為與搬遷前逐字相同（掃描 → 網段勾選 → 群組指派 → 匯入），API 零改動。
 */

import { api } from '../core/api.js';
import { pollWhile } from '../core/async-guards.js';
import { clearModalGuard } from '../core/modal-guard.js';
import { renderTable, renderLoading, renderSpinner, toast, withBusy, guardLoad, button, checkboxList } from '../core/ui.js';
import { prefill } from '../core/form-assist.js';
import { statusNote } from '../core/elements.js';
import { setFieldError, clearFieldError } from '../core/field-errors.js';
import { formatDateTime, formatUserName } from '../core/format.js';
import { appUrl } from '../core/paths.js';

let scanPicker = null;
let discoverableSentinels = [];

/**
 * 由 netiq.js 的 Sentinel 清單載入完成後呼叫（新增／編輯／停用／刪除後也會再呼叫一次）。
 * **接收已取回的清單而不是自己再打一次 API**：設定與匯入現在同一頁，兩邊各查一次
 * `/api/admin/sentinels` 只是白費一趟往返，剛補完帳密的 Sentinel 也要立刻出現在下拉裡。
 */
export function refreshScanPicker(sentinels) {
    if (!scanPicker) return;

    // 密碼解不開的（credentialState === 'undecryptable'）選了必定失敗，不列入；canDiscover 只看欄位非空
    discoverableSentinels = sentinels.filter(s => s.active && s.canDiscover && s.credentialState !== 'undecryptable');
    renderScanPicker(sentinels);
}

/** 匯入成功後請 netiq.js 重載 Sentinel 清單（主機數會變），它會回頭呼叫 refreshScanPicker */
let onSentinelsChanged = null;

export function initNetiqImportTab({ reloadSentinels } = {}) {
    scanPicker = document.getElementById('netiq-scan-picker');
    if (!scanPicker) return;

    onSentinelsChanged = reloadSentinels;
    renderLoading(scanPicker, 1);   // 等 netiq.js 的清單載入完會由 refreshScanPicker 取代
    bindWizardControls();
    guardLoad(document.getElementById('netiq-import-logs'), loadImportLogs);
}

function renderScanPicker(allSentinels) {
    scanPicker.replaceChildren();

    if (allSentinels.length === 0) {
        scanPicker.appendChild(pickerHint('尚無 Sentinel，請至「設定」分頁新增。'));
        return;
    }

    if (discoverableSentinels.length === 0) {
        // 沒有可選項時依原因分兩句：有密碼解不開的先請重新輸入密碼，其餘是帳密還沒補齊
        const hasUndecryptable = allSentinels.some(s => s.active && s.canDiscover && s.credentialState === 'undecryptable');
        scanPicker.appendChild(pickerHint(hasUndecryptable
            ? '有 Sentinel 的密碼無法解密，請至「設定」分頁重新輸入密碼。'
            : '目前沒有帳密齊備且啟用中的 Sentinel，請至「設定」分頁補上探索帳密。'));
        return;
    }

    const row = document.createElement('div');
    row.className = 'd-flex align-items-center gap-2';

    const select = document.createElement('select');
    select.className = 'form-select lf-maxw-md';
    select.id = 'scan-sentinel-select';
    select.setAttribute('aria-label', 'Sentinel');
    for (const sentinel of discoverableSentinels) {
        select.appendChild(new Option(sentinel.name, sentinel.name));
    }
    row.appendChild(select);

    // 掃描是「查一個網段」不是盲掃全站（docs/NETIQ-API-REFERENCE.md §3.4）——網段必填，
    // 前端先擋空值，格式細節（CIDR 位元數等）交給後端 SentinelQueryBuilder 統一驗證
    const subnetInput = document.createElement('input');
    subnetInput.type = 'text';
    subnetInput.className = 'form-control lf-maxw-md';
    subnetInput.id = 'scan-subnet-input';
    subnetInput.setAttribute('aria-label', '網段');
    subnetInput.placeholder = '網段，例：192.168.0';
    row.appendChild(subnetInput);

    const granularitySelect = document.createElement('select');
    granularitySelect.className = 'form-select w-auto';
    // 寬度依選項內容自動撐開：Bootstrap 的 form-select 預設 width:100%，在這一列會被壓到
    // 固定上限而截斷最長的選項文字（「每段 254 台（預設）」）。改用 auto 交給瀏覽器算，
    // 換字型或使用者放大字級都不會再截斷，不必回頭調魔術數字。
    granularitySelect.id = 'scan-granularity-select';
    granularitySelect.setAttribute('aria-label', '掃描分段大小');
    granularitySelect.appendChild(new Option('每段 254 台（預設）', '24', true, true));
    granularitySelect.appendChild(new Option('每段 62 台（最細）', '26'));
    row.appendChild(granularitySelect);

    const concurrencySelect = document.createElement('select');
    concurrencySelect.className = 'form-select w-auto';
    concurrencySelect.id = 'scan-concurrency-select';
    concurrencySelect.setAttribute('aria-label', '同時查詢數');
    concurrencySelect.appendChild(new Option('單一查詢（預設）', '1', true, true));
    concurrencySelect.appendChild(new Option('同時 2 個查詢', '2'));
    concurrencySelect.appendChild(new Option('同時 3 個查詢', '3'));
    row.appendChild(concurrencySelect);

    const scanStatus = document.createElement('div');
    scanStatus.id = 'scan-picker-status';
    scanStatus.className = 'mt-2';

    const scanButton = button('掃描匯入', { variant: 'primary', size: null, opens: 'dialog' });
    scanButton.addEventListener('click', () => {
        scanStatus.replaceChildren();
        const sentinel = discoverableSentinels.find(s => s.name === select.value);
        const subnetPrefix = subnetInput.value.trim();
        const granularity = granularitySelect.value;
        const concurrency = parseInt(concurrencySelect.value, 10) || 1;
        if (!subnetPrefix) {
            scanStatus.replaceChildren(statusNote('warning', '請輸入要掃描的網段'));
            return;
        }
        if (sentinel) openWizard(sentinel, subnetPrefix, granularity, concurrency);
    });
    row.appendChild(scanButton);

    scanPicker.appendChild(row);
    scanPicker.appendChild(scanStatus);
    scanPicker.appendChild(pickerHint('網段事件量大時選較細的粒度可避免安靜主機被吵雜主機擠掉，代價是掃描時間變長。併發會同時對這台 Sentinel 開多條查詢（各自獨立登入、節流間隔各自計算）；只掃單一網段時併發沒有作用。'));
}

function pickerHint(text) {
    const p = document.createElement('p');
    p.className = 'lf-text-meta mb-0';
    p.textContent = text;
    return p;
}

// ── 掃描匯入紀錄（本分頁只列 NetIQ 來源；完整紀錄仍在「資料匯入」頁） ───────────

async function loadImportLogs() {
    const container = document.getElementById('netiq-import-logs');
    renderLoading(container, 3);

    const logs = (await api.get('/api/imports/logs')).filter(l => l.kind === 'Netiq');

    renderTable(container, {
        columns: [
            { title: '時間', render: l => formatDateTime(l.createdAt) },
            { title: '來源', render: l => l.fileName },
            { title: '操作者', render: l => formatUserName(l.displayName, l.account) },
            {
                title: '結果',
                render: l => `新增 ${l.addedCount}、更新 ${l.updatedCount}` +
                             (l.revivedCount > 0 ? `、復活 ${l.revivedCount}` : '') +
                             (l.createdGroups?.length ? `（新建群組：${l.createdGroups.join('、')}）` : '')
            }
        ],
        rows: logs,
        empty: { title: '尚無掃描匯入紀錄', hint: '選一台 Sentinel、輸入網段掃描匯入後，這裡會留下每次的結果。' }
    });
}

// ── 掃描精靈（docs/archive/HISTORY.md 定案 7-8） ───────────────────────

let wizardModal = null;
let wizardTitle = null;
let wizardHint = null;
let wizardBackButton = null;
let wizardPrimaryButton = null;
let wizardDonePane = null;

let wizardPane = 'subnets';       // 'subnets' | 'groups' | 'done'
let wizardScan = null;            // 最近一次掃描結果（NetiqScanResultDto）
let wizardServer = null;          // 目前掃描的 Sentinel 名稱

let pollHandle = null;   // pollWhile 的控制代碼
let currentJobId = null;

/**
 * 停止輪詢。
 * @param {boolean} forget true＝連工作識別一起丟掉（工作已結束或使用者取消）；
 *   false＝只停定時器、保留 jobId——精靈關掉時背景工作仍在跑，丟掉 jobId 的話重開精靈
 *   會去啟動新掃描並吃到後端「已有掃描進行中」，使用者被鎖到工作自然結束為止。
 */
function stopPolling(forget = true) {
    if (pollHandle) {
        pollHandle.stop();
        pollHandle = null;
    }
    if (forget) {
        currentJobId = null;
    }
}

function bindWizardControls() {
    const modalEl = document.getElementById('netiq-wizard-modal');
    wizardModal = new bootstrap.Modal(modalEl);
    modalEl.addEventListener('hidden.bs.modal', () => {
        // 保留 jobId：背景工作沒有因為關掉畫面而停止，重開精靈要能續看
        stopPolling(false);
    });
    wizardTitle = document.getElementById('wizard-title');
    wizardHint = document.getElementById('wizard-hint');
    wizardBackButton = document.getElementById('wizard-back');
    wizardPrimaryButton = document.getElementById('wizard-primary');

    // 匯入完成畫面：精靈最後一步的結果區（匯入台數、分組結果與下一步）
    wizardDonePane = document.createElement('div');
    wizardDonePane.id = 'wizard-pane-done';
    wizardDonePane.className = 'd-none';
    wizardDonePane.setAttribute('aria-live', 'polite');
    document.getElementById('wizard-pane-groups').after(wizardDonePane);

    wizardBackButton.addEventListener('click', () => {
        if (wizardPane !== 'groups') return;
        wizardPane = 'subnets';
        renderWizardPane();
    });

    wizardPrimaryButton.addEventListener('click', () => {
        if (wizardPane === 'subnets') {
            wizardAdvanceToGroups();
        } else if (wizardPane === 'done') {
            wizardModal.hide();
        } else {
            wizardSubmitImport();
        }
    });

    // 「全選新主機」＝回到預設勾選狀態（新主機與可復活的勾、既有使用中的不勾），不是無條件全選——
    // 無條件全選會把既有主機的歸屬一併改掉，那是另一件事，不該藏在「全選」這個字眼底下。
    document.getElementById('wizard-select-new').addEventListener('click', () => {
        if (!wizardScan) return;

        // 先建 IP → 主機的索引再跑迴圈：掃描結果可達數百上千台，
        // 在迴圈內 flatMap+find 會是 O(n²) 且每輪重建一次完整陣列，大網段直接卡住畫面
        const hostByIp = new Map(wizardScan.subnets.flatMap(s => s.hosts).map(h => [h.ipAddress, h]));

        for (const box of document.querySelectorAll('#wizard-scan-result input.lf-wizard-host:not(:disabled)')) {
            const host = hostByIp.get(box.dataset.ip);
            box.checked = host ? (host.orphanOverlap || !host.exists) : false;
        }
        updateSubnetSelectionHint();
    });

    document.getElementById('wizard-select-none').addEventListener('click', () => {
        for (const box of document.querySelectorAll('#wizard-scan-result input.lf-wizard-host:not(:disabled)')) {
            box.checked = false;
        }
        updateSubnetSelectionHint();
    });
}

function renderScanProgress(jobId, stage, hostsFound) {
    const container = document.getElementById('wizard-scan-result');
    container.replaceChildren();

    const row = document.createElement('div');
    row.className = 'd-flex align-items-center justify-content-between p-3 border rounded bg-light';

    const statusWrap = document.createElement('div');
    const stageText = stage || '掃描中';
    renderSpinner(statusWrap, `${stageText}（已發現 ${hostsFound} 台）…`);

    const cancelBtn = button('取消掃描', { variant: 'outline-danger' });
    cancelBtn.addEventListener('click', async () => {
        cancelBtn.disabled = true;
        cancelBtn.textContent = '取消中…';
        try {
            await api.post(`/api/admin/netiq/scan/${jobId}/cancel`);
        } catch {
            // ApiError 由 api.js 顯示
        }
    });

    row.append(statusWrap, cancelBtn);
    container.appendChild(row);
}

function startPolling(jobId, { resume = false } = {}) {
    stopPolling(false);
    currentJobId = jobId;
    renderScanProgress(jobId, resume ? '接續先前的掃描…' : '主掃描中', 0);

    // 連續失敗計數：單次暫時性錯誤（網路、5xx、逾時）不放棄，後端掃描仍在跑，丟掉 jobId 會讓使用者被鎖到工作結束
    let consecutiveFailures = 0;
    // pollWhile 的約定：回傳 false 即停止輪詢；例外一律在這裡處理（連續失敗計數），不外擲
    const poll = async () => {
        if (currentJobId !== jobId) return false;
        try {
            const job = await api.get(`/api/admin/netiq/scan/${jobId}`, { silent: true, background: true });
            if (currentJobId !== jobId) return false;
            consecutiveFailures = 0;

            if (job.status === 'running') {
                renderScanProgress(jobId, job.stage, job.hostsFound);
                return true;
            }
            if (job.status === 'completed') {
                stopPolling();
                wizardScan = job.result;
                // 續看情境：結果屬於啟動掃描當下的 Sentinel，精靈標題不能跟著重開時的新選擇走
                if (wizardScan?.server) wizardServer = wizardScan.server;
                wizardPrimaryButton.disabled = false;
                renderCoverageNote();
                renderSubnetSelection();
            } else if (job.status === 'failed') {
                stopPolling();
                if (job.error) {
                    toast(job.error, 'danger');
                }
                wizardModal.hide();
            } else if (job.status === 'canceled') {
                stopPolling();
                wizardModal.hide();
            }
            return false;   // 其餘（含未知）狀態不續排
        } catch (error) {
            if (currentJobId !== jobId) return false;
            // 後端對「掃描工作不存在或已逾期」回 HTTP 400＋validation_failed（亦相容 404／not_found）；
            // 只有這種明確回應才放棄工作，其餘錯誤累計連續失敗次數
            const jobGone = (error?.status === 400 && error?.code === 'validation_failed')
                || error?.status === 404 || error?.code === 'not_found';
            if (jobGone) {
                if (error.message) toast(error.message, 'danger');
                stopPolling();
                wizardModal.hide();
                return false;
            }
            consecutiveFailures += 1;
            if (consecutiveFailures >= 3) {
                toast('暫時無法取得掃描進度，請稍後重新開啟精靈', 'danger');
                stopPolling(false);
                wizardModal.hide();
                return false;
            }
            return true;
        }
    };

    pollHandle = pollWhile(poll, 2000);
}

async function openWizard(sentinel, subnetPrefix, granularity = '24', concurrency = 1) {
    stopPolling(false);
    wizardPane = 'subnets';
    wizardScan = null;
    wizardServer = sentinel.name;
    // 每次開精靈都依「這台 Sentinel」的 Os 重設，不沿用上一次開精靈時的選擇——
    // OS 是「這一批」的屬性，此環境 Windows／Linux 的 NetIQ 本來就拆成不同 Sentinel（各自單一 OS），
    // 沿用上一台的選擇會讓人不知不覺把 Linux 主機匯成 Windows（規則面整個錯配，畫面上還看不出來）。
    // 下拉仍保留可改，當作混合環境（單一 Sentinel 同時有兩種 OS）的逃生門。
    document.getElementById('wizard-os').value = sentinel.os === 'linux' ? 'linux' : 'windows';
    document.getElementById('wizard-tier').value = 'standard';

    renderWizardPane();
    wizardModal.show();

    document.getElementById('wizard-coverage-note').replaceChildren();
    document.getElementById('wizard-warnings').replaceChildren();
    renderSpinner(document.getElementById('wizard-scan-result'), '掃描中…');
    wizardPrimaryButton.disabled = true;
    // 上一次掃描還在背景跑（精靈被關掉但工作沒停）→ 只有「同一台 Sentinel 且仍在進行中」
    // 才續看：不同台不能接手——舊結果會配上這裡剛依新選 Sentinel 重設的 OS 預設值匯入，
    // 正是上面那段註解要防的錯配；已結束的舊工作則放掉識別、照常啟動這次要求的新掃描。
    if (currentJobId) {
        let job = null;
        try {
            job = await api.get(`/api/admin/netiq/scan/${currentJobId}`);
        } catch {
            // 工作已逾期/站台重啟：identifier 作廢，走新掃描
        }
        if (job && job.status === 'running') {
            if (job.serverName === sentinel.name) {
                startPolling(currentJobId, { resume: true });
                return;
            }
            toast(`「${job.serverName}」的掃描仍在進行中（${job.subnetPrefix}），請先等它完成或取消後再掃描其他 Sentinel`, 'warning');
            wizardModal.hide();
            return;
        }
        currentJobId = null;
    }

    try {
        const job = await api.post('/api/admin/netiq/scan', {
            server: sentinel.name, subnetPrefix, granularity, concurrency
        });
        startPolling(job.jobId);
    } catch {
        wizardModal.hide();
    }
}

// 涵蓋範圍是顯示出來的事實，不是隱藏假設（docs/NETIQ-API-REFERENCE.md §3.4）——
// 網段範圍掃描只涵蓋窗口內有事件回報的主機，這句話必須在結果最上方，不能只藏在 tooltip 裡
function renderCoverageNote() {
    const noteEl = document.getElementById('wizard-coverage-note');
    noteEl.textContent = wizardScan.coverageNote || '';

    const warningsEl = document.getElementById('wizard-warnings');
    warningsEl.replaceChildren();
    if (wizardScan.warnings && wizardScan.warnings.length > 0) {
        // 每則掃描警告一條 statusNote（warning 型）
        for (const warning of wizardScan.warnings) warningsEl.appendChild(statusNote('warning', warning));
    }
}

function wizardNote(text) {
    const p = document.createElement('p');
    p.className = 'lf-text-meta';
    p.textContent = text;
    return p;
}

function renderWizardPane() {
    document.getElementById('wizard-pane-subnets').classList.toggle('d-none', wizardPane !== 'subnets');
    document.getElementById('wizard-pane-groups').classList.toggle('d-none', wizardPane !== 'groups');
    wizardDonePane.classList.toggle('d-none', wizardPane !== 'done');

    wizardBackButton.classList.toggle('d-none', wizardPane !== 'groups');
    wizardHint.textContent = '';

    if (wizardPane === 'subnets') {
        wizardTitle.textContent = `從「${wizardServer}」掃描匯入`;
        wizardPrimaryButton.textContent = '下一步';
        updateSubnetSelectionHint();
    } else if (wizardPane === 'groups') {
        wizardTitle.textContent = '指派網段所屬主機群組';
        wizardPrimaryButton.textContent = '完成匯入';
    } else {
        wizardTitle.textContent = '匯入完成';
        wizardPrimaryButton.textContent = '關閉';
    }
}

/** grants：匯入後的授權結果（grantImportedGroups 的回傳） */
function renderImportDone(result, { granted, failed, noTarget, failReason }) {
    const summary = document.createElement('p');
    summary.className = 'mb-2';
    summary.textContent = `已匯入 ${result.importedCount} 台，分入 ${result.groupCount} 個群組（未分組 ${result.ungroupedCount} 台）`;

    const detail = wizardNote(`新增 ${result.added}、更新 ${result.updated}` +
        (result.revived > 0 ? `、復活 ${result.revived}` : '') + '。既有主機的群組維持原樣。');

    const access = [];
    if (granted.length > 0) access.push(statusNote('success', `已授權使用者群組「${granted.join('、')}」檢視這次選的主機群組。`));
    if (failed.length > 0) access.push(statusNote('error', `已匯入，但授權未完成：使用者群組「${failed.join('、')}」還看不到這些主機。${failReason ? `原因：${failReason}` : ''}`));

    if (noTarget.length > 0) access.push(statusNote('warning', `沒有授權使用者群組「${noTarget.join('、')}」：這批主機都沒有分組，只有 admin 看得到。`));

    const next = document.createElement('p');
    next.className = 'mb-0 mt-2';
    const link = document.createElement('a');
    link.href = appUrl('/admin/groups') + '#access';
    link.textContent = '設定群組授權';
    if (granted.length > 0 && failed.length === 0) next.append('要調整請到「', link, '」。');
    else next.append('下一步：', link, '——讓部門使用者看得到這些主機。');

    wizardDonePane.replaceChildren(summary, detail, ...access, next);
}

function wizardAdvanceToGroups() {
    if (selectedWizardIps().length === 0) {
        wizardHint.replaceChildren(statusNote('warning', '請至少勾選一台主機'));
        return;
    }
    wizardPane = 'groups';
    renderWizardPane();
    renderGroupAssignment();
}

async function wizardSubmitImport() {
    const selectedIps = selectedWizardIps();
    const groupAssignments = collectGroupAssignments();
    if (!groupAssignments) return;
    const userGroups = selectedAccessGroups();

    const restore = withBusy(wizardPrimaryButton, '匯入中');
    try {
        const result = await api.post('/api/admin/netiq/import', {
            token: wizardScan.token,
            selectedIps,
            groupAssignments,
            os: document.getElementById('wizard-os').value,
            tier: document.getElementById('wizard-tier').value
        });
        const access = await grantImportedGroups(userGroups, result.assignedGroupIds);
        if (access.failed.length > 0) toast('已匯入，但授權未完成', 'warning');
        else toast(`已匯入 ${result.importedCount} 台`, 'success');
        renderImportDone(result, access);
        wizardPane = 'done';
        renderWizardPane();
        clearModalGuard(document.getElementById('netiq-wizard-modal'));   // 已匯入、視窗還開著：關閉時不再問要不要放棄
        // 匯入會改變主機數，Sentinel 清單（含主機數欄）要跟著更新——由 netiq.js 重載，
        // 它會在完成後回頭呼叫 refreshScanPicker
        await onSentinelsChanged?.();
        await loadImportLogs();
    } catch {
        // 錯誤已由 api.js 顯示
    } finally {
        restore();
    }
}

/** 勾選要授權的使用者群組：[{ id, name }] */
function selectedAccessGroups() {
    return Array.from(document.querySelectorAll('#wizard-access-checks input:checked'))
        .map(box => ({ id: box.value, name: accessGroupNames.get(box.value) }));
}

/**
 * 匯入成功後逐一授權：端點是增減式的，只送 grant 就不會動到既有授權。
 * 一個群組失敗不影響其他群組，也不影響已完成的匯入；結果由完成畫面說明。
 */
async function grantImportedGroups(userGroups, assignedGroupIds) {
    const granted = [];
    const failed = [];
    let failReason = '';   // 請求不出 toast（silent），原因寫在完成畫面
    // 全部選「未分組」就沒有主機群組可以授權：勾過的群組要說明，不能默默略過
    if (assignedGroupIds.length === 0) return { granted, failed, noTarget: userGroups.map(group => group.name) };
    for (const group of userGroups) {
        try {
            await api.put(`/api/admin/access/${group.id}`, { grant: assignedGroupIds }, { silent: true });
            granted.push(group.name);
        } catch (error) {
            failed.push(group.name);
            failReason ||= error?.message || '';
        }
    }
    return { granted, failed, noTarget: [], failReason };
}

// ── 精靈步驟 2：網段主機勾選（掃描結果） ─────────────────────────────────────

// 網段主機數超過這個門檻就預設收合——避免一次掃到的長清單把整個精靈撐到要一直捲動；
// summary 上已有的計數（已登錄／可復活）維持可判斷，收合不影響資訊完整性
const WIZARD_SUBNET_COLLAPSE_THRESHOLD = 20;

function renderSubnetSelection() {
    const container = document.getElementById('wizard-scan-result');
    container.replaceChildren();

    const total = document.createElement('div');
    total.className = 'lf-text-meta mb-2';
    total.textContent = `共掃描到 ${wizardScan.totalCount} 台，分佈於 ${wizardScan.subnets.length} 個網段`;
    container.appendChild(total);

    for (const subnet of wizardScan.subnets) {
        const details = document.createElement('details');
        details.className = 'mb-2 border rounded';
        details.open = subnet.hosts.length <= WIZARD_SUBNET_COLLAPSE_THRESHOLD;

        const summary = document.createElement('summary');
        summary.className = 'px-2 py-1 lf-text-meta lf-pointer';

        const segBox = document.createElement('input');
        segBox.type = 'checkbox';
        segBox.className = 'form-check-input me-2';
        segBox.setAttribute('aria-label', `選取網段 ${subnet.cidr}`);
        segBox.addEventListener('click', e => e.stopPropagation());
        segBox.addEventListener('change', () => {
            for (const box of details.querySelectorAll('input.lf-wizard-host:not(:disabled)')) box.checked = segBox.checked;
            updateSubnetSelectionHint();
        });
        summary.appendChild(segBox);

        const label = document.createElement('span');
        label.textContent = `${subnet.cidr}（${subnet.totalCount} 台` +
            (subnet.existingCount > 0 ? `，${subnet.existingCount} 台已登錄` : '') +
            (subnet.orphanOverlapCount > 0 ? `，${subnet.orphanOverlapCount} 台可復活` : '') + '）';
        summary.appendChild(label);
        details.appendChild(summary);

        const body = document.createElement('div');
        // 多欄 grid 取代原本一台一列的直排——網段常有數十台，直排要捲很久
        body.className = 'px-2 pb-2 lf-wizard-host-grid';
        for (const host of subnet.hosts) {
            body.appendChild(wizardHostRow(host));
        }
        details.appendChild(body);
        container.appendChild(details);
    }
    updateSubnetSelectionHint();
}

function wizardHostRow(host) {
    const row = document.createElement('div');
    row.className = 'd-flex align-items-center gap-1 py-1 text-truncate';
    // title 掛在整列而非只掛名稱 span：名稱常被截斷但可視寬度只佔一小塊，
    // 掛在單一 span 上要滑鼠精準停在文字正上方才會出現，掛整列讓滑到 checkbox 旁邊
    // 空白處也看得到完整「IP＋主機名稱」（子元素如「可復活」徽章自己的 title 仍優先顯示，不受影響）。
    row.title = `${host.ipAddress}　${host.hostName}`;

    const box = document.createElement('input');
    box.type = 'checkbox';
    box.className = 'form-check-input lf-wizard-host flex-shrink-0';
    box.dataset.ip = host.ipAddress;
    box.setAttribute('aria-label', `選取 ${host.ipAddress} ${host.hostName}`);
    // 新主機與可復活的預設勾選；使用中的既有主機預設不勾（再勾＝更新歸屬）
    box.checked = host.orphanOverlap || (!host.exists);
    box.addEventListener('change', updateSubnetSelectionHint);
    row.appendChild(box);

    const name = document.createElement('span');
    name.className = 'text-truncate';
    name.textContent = `${host.ipAddress}　${host.hostName}`;
    row.appendChild(name);

    if (host.exists) {
        const badge = document.createElement('span');
        badge.className = 'lf-badge lf-badge--secondary flex-shrink-0';
        badge.textContent = '已登錄';
        row.appendChild(badge);
    }
    if (host.orphanOverlap) {
        const badge = document.createElement('span');
        badge.className = 'lf-badge lf-badge--primary flex-shrink-0';
        badge.textContent = '可復活';
        badge.title = `原屬 ${host.orphanedFrom}，因移除而停用`;
        row.appendChild(badge);
    }
    return row;
}

function selectedWizardIps() {
    return Array.from(document.querySelectorAll('#wizard-scan-result input.lf-wizard-host:checked'))
        .map(box => box.dataset.ip);
}

function updateSubnetSelectionHint() {
    if (wizardPane !== 'subnets') return;
    const count = selectedWizardIps().length;
    wizardHint.textContent = count > 0 ? `已選 ${count} 台` : '';
}

// ── 精靈步驟 3：網段群組指派（只影響本次新增的主機，定案 8） ─────────────────

let accessGroupNames = new Map();   // 使用者群組 id（字串）→ 名稱

async function renderGroupAssignment() {
    const container = document.getElementById('wizard-group-assign');
    container.replaceChildren(wizardNote('載入群組清單中…'));

    // 授權矩陣一次帶回主機群組與「要靠授權才看得到主機」的使用者群組
    const { hostGroups, userGroups } = await api.get('/api/admin/access');
    renderAccessChecks(userGroups);
    const selected = new Set(selectedWizardIps());
    container.replaceChildren();

    for (const subnet of wizardScan.subnets) {
        const selectedInSubnet = subnet.hosts.filter(h => selected.has(h.ipAddress)).length;
        if (selectedInSubnet === 0) continue;

        const row = document.createElement('div');
        row.className = 'row g-2 align-items-center mb-2';
        row.dataset.cidr = subnet.cidr;

        const labelCol = document.createElement('div');
        labelCol.className = 'col-4 lf-text-label';
        labelCol.textContent = `${subnet.cidr}（${selectedInSubnet} 台）`;
        row.appendChild(labelCol);

        const selectCol = document.createElement('div');
        selectCol.className = 'col-4';
        const select = document.createElement('select');
        select.className = 'form-select form-select-sm lf-wizard-group-mode';
        select.setAttribute('aria-label', `${subnet.cidr} 的群組指派`);
        // 已有群組時不預選：猜錯會把主機放進別人的群組，漏選會變成沒人看得到。
        // 沒有群組時第一個選項就是「建立新群組」，由下拉選單預設選取
        if (hostGroups.some(g => g.active)) select.appendChild(new Option('請選擇…', '', true, true));
        // 停用的群組不能授權，也不該再放新主機
        for (const group of hostGroups.filter(g => g.active)) {
            select.appendChild(new Option(group.groupName, `existing:${group.groupId}`));
        }
        select.appendChild(new Option('＋ 建立新群組…', 'new'));
        select.appendChild(new Option('未分組（僅 admin 可見）', 'skip'));
        selectCol.appendChild(select);
        row.appendChild(selectCol);

        const inputCol = document.createElement('div');
        inputCol.className = 'col-4';
        const newNameInput = document.createElement('input');
        newNameInput.type = 'text';
        newNameInput.setAttribute('aria-label', `${subnet.cidr} 的新群組名稱`);
        newNameInput.className = 'form-control form-control-sm lf-wizard-group-new';
        newNameInput.placeholder = '新群組名稱';
        inputCol.appendChild(newNameInput);
        prefill(newNameInput, subnet.cidr);
        inputCol.classList.toggle('d-none', select.value !== 'new');
        row.appendChild(inputCol);

        select.addEventListener('change', () => {
            inputCol.classList.toggle('d-none', select.value !== 'new');
            clearAssignmentError(row);
        });
        newNameInput.addEventListener('input', () => clearAssignmentError(row));

        container.appendChild(row);
    }

    if (container.childElementCount === 0) {
        container.appendChild(wizardNote('沒有需要指派的網段。'));
    }
}

function renderAccessChecks(userGroups) {
    const active = userGroups.filter(g => g.active);
    accessGroupNames = new Map(active.map(g => [String(g.userGroupId), g.userGroupName]));
    checkboxList(document.getElementById('wizard-access-checks'),
        active.map(g => ({ id: g.userGroupId, label: g.userGroupName, checked: false })),
        '還沒有一般使用者的部門群組；匯入後可到「群組與授權」建立並授權。');
}

function clearAssignmentError(row) {
    for (const el of row.querySelectorAll('select, input')) clearFieldError(el);
}

function markAssignmentError(row, field, message) {
    setFieldError(field, message).classList.add('d-block');
}

/**
 * 收集各網段的群組指派；任一列不合（沒選、新群組沒填名稱）就標出欄位、
 * 捲到並 focus 第一個錯誤列，回傳 null 不送出——不再把它默默改成未分組。
 */
function collectGroupAssignments() {
    const assignments = [];
    let firstInvalid = null;
    for (const row of document.querySelectorAll('#wizard-group-assign > .row[data-cidr]')) {
        clearAssignmentError(row);
        const select = row.querySelector('.lf-wizard-group-mode');
        const mode = select.value;
        const assignment = { cidr: row.dataset.cidr, mode: 'skip' };

        if (mode === '') {
            markAssignmentError(row, select, '請選擇群組；不想分組請選「未分組」');
            firstInvalid ??= select;
        } else if (mode.startsWith('existing:')) {
            assignment.mode = 'existing';
            assignment.hostGroupId = Number(mode.split(':')[1]);
        } else if (mode === 'new') {
            const input = row.querySelector('.lf-wizard-group-new');
            const name = input.value.trim();
            if (!name) {
                markAssignmentError(row, input, '請輸入新群組名稱');
                firstInvalid ??= input;
            }
            assignment.mode = 'new';
            assignment.newGroupName = name;
        }
        assignments.push(assignment);
    }
    if (firstInvalid) {
        firstInvalid.scrollIntoView({ block: 'center' });
        firstInvalid.focus();
        return null;
    }
    return assignments;
}
