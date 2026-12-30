/**
 * NetIQ 掃描匯入（docs/WEB-SPEC.md §9.9a「匯入」分頁）：掃描 → 網段勾選 → 群組指派 → 匯入。
 * Sentinel 的設定與掃描是同一件事的兩半，所以在同一頁；精靈自成一個模組，由 `netiq.js` 呼叫 `initNetiqImportTab()` 掛載。
 */

import { api } from '../core/api.js';
import { pollWhile } from '../core/async-guards.js';
import { clearModalGuard, holdOpening } from '../core/modal-guard.js';
import { renderTable, renderLoading, renderSpinner, toast, withBusy, guardLoad, button, checkboxList } from '../core/ui.js';
import { prefill } from '../core/form-assist.js';
import { statusNote } from '../core/elements.js';
import { setFieldError, clearFieldError } from '../core/field-errors.js';
import { formatDateTime, formatUserName } from '../core/format.js';
import { appUrl } from '../core/paths.js';
import { reveal, swap } from '../core/motion.js';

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
    row.className = 'd-flex flex-wrap align-items-center gap-2';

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
        if (importing) toast('匯入已送出，關閉視窗不會取消；請留在這一頁，完成後會通知。');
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

    wizardPrimaryButton.addEventListener('click', event => {
        if (event.detail > 1) return;   // 連按兩下的第二下：同一顆按鈕這時已經是下一步的動作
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

/** 有焦點的按鈕要停用、換掉或藏起來時，焦點先放在視窗本身：掉到頁面上的話按 Esc 沒有反應 */
function focusWizard() {
    document.getElementById('netiq-wizard-modal').focus({ preventScroll: true });
}

/** 掃描中那一列只畫一次，回傳更新狀態文字的函式：每次輪詢都整列重畫，「取消中…」與鍵盤焦點會跟著不見 */
function renderScanProgress(jobId) {
    const row = document.createElement('div');
    row.className = 'd-flex align-items-center justify-content-between p-3 border rounded bg-light';

    const statusWrap = document.createElement('div');
    const cancelBtn = button('取消掃描', { variant: 'outline-danger' });
    cancelBtn.addEventListener('click', async () => {
        const done = withBusy(cancelBtn, '取消中…', document.getElementById('netiq-wizard-modal'));
        try {
            await api.post(`/api/admin/netiq/scan/${jobId}/cancel`);
        } catch {
            done();   // 沒有取消成（原因由 api.js 顯示）：按鈕復原，可以再按
        }
    });

    row.append(statusWrap, cancelBtn);
    document.getElementById('wizard-scan-result').replaceChildren(row);
    return (stage, hostsFound) => renderSpinner(statusWrap, `${stage || '掃描中'}（已發現 ${hostsFound} 台）…`);
}

function startPolling(jobId, { resume = false } = {}) {
    stopPolling(false);
    currentJobId = jobId;
    const showProgress = renderScanProgress(jobId);
    const sameWizard = holdOpening(document.getElementById('netiq-wizard-modal'));
    sameWizard.done();   // 只是記住這一次開啟，不是送出
    showProgress(resume ? '接續先前的掃描…' : '主掃描中', 0);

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
                showProgress(job.stage, job.hostsFound);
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
                if (sameWizard()) wizardModal.hide();
            } else if (job.status === 'canceled') {
                stopPolling();
                if (sameWizard()) wizardModal.hide();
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
                if (sameWizard()) wizardModal.hide();
                return false;
            }
            consecutiveFailures += 1;
            if (consecutiveFailures >= 3) {
                toast('暫時無法取得掃描進度，請稍後重新開啟精靈', 'danger');
                stopPolling(false);
                if (sameWizard()) wizardModal.hide();
                return false;
            }
            return true;
        }
    };

    pollHandle = pollWhile(poll, 2000);
}

let importing = false;   // 送出中關掉精靈，匯入仍在跑

/** 匯入已經送出：不能回上一步；關閉不會取消它，所以不問要不要放棄，按鈕也不寫「取消」 */
function setImporting(on) {
    importing = on;
    wizardBackButton.disabled = on;
    document.getElementById('wizard-cancel').textContent = on ? '關閉' : '取消';
    const modalEl = document.getElementById('netiq-wizard-modal');
    if (on) modalEl.dataset.lfGuard = 'off';
    else delete modalEl.dataset.lfGuard;
}

async function openWizard(sentinel, subnetPrefix, granularity = '24', concurrency = 1) {
    if (importing) {
        toast('上一批匯入還在進行，完成後再掃描', 'warning');
        return;
    }
    stopPolling(false);
    wizardPane = 'subnets';
    wizardScan = null;
    wizardServer = sentinel.name;
    accessRequest = null;
    assignRows.clear();
    accessRendered = false;
    // 上一輪的指派列與授權勾選連畫面一起清掉：這次清單讀不到時不能還看得到舊的勾選
    document.getElementById('wizard-group-assign').replaceChildren();
    document.getElementById('wizard-access-checks').replaceChildren();
    // 每次開精靈都依「這台 Sentinel」的 Os 重設，不沿用上一次開精靈時的選擇——
    // OS 是「這一批」的屬性，此環境 Windows／Linux 的 NetIQ 本來就拆成不同 Sentinel（各自單一 OS），
    // 沿用上一台的選擇會讓人不知不覺把 Linux 主機匯成 Windows（規則面整個錯配，畫面上還看不出來）。
    // 下拉仍保留可改，當作混合環境（單一 Sentinel 同時有兩種 OS）的逃生門。
    document.getElementById('wizard-os').value = sentinel.os === 'linux' ? 'linux' : 'windows';
    document.getElementById('wizard-tier').value = 'standard';

    // 先清掉上一輪的主機列再畫：頁尾的「已選 N 台」數的是畫面上的勾選框
    document.getElementById('wizard-coverage-note').replaceChildren();
    document.getElementById('wizard-warnings').replaceChildren();
    renderSpinner(document.getElementById('wizard-scan-result'), '掃描中…');
    renderWizardPane();
    wizardPrimaryButton.disabled = true;
    wizardModal.show();
    const sameWizard = holdOpening(document.getElementById('netiq-wizard-modal'));
    sameWizard.done();   // 只是記住這一次開啟，不是送出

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
            if (sameWizard()) wizardModal.hide();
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
        if (sameWizard()) wizardModal.hide();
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
    swap(document.getElementById('wizard-panes'), () => {
        reveal(document.getElementById('wizard-pane-subnets'), wizardPane === 'subnets');
        reveal(document.getElementById('wizard-pane-groups'), wizardPane === 'groups');
        reveal(wizardDonePane, wizardPane === 'done');
    });

    wizardBackButton.classList.toggle('d-none', wizardPane !== 'groups');
    document.getElementById('wizard-cancel').classList.toggle('d-none', wizardPane === 'done');
    wizardPrimaryButton.disabled = wizardPane === 'groups' && !assignReady;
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

    if (document.activeElement?.closest('.d-none')) focusWizard();   // 這一步用不到的按鈕與欄位藏起來了（例如「上一步」）
}

/** 這次新增的主機全部沒有分組：只有 admin 看得到，要先加進主機群組，授權才有對象 */
function addedButUngrouped(result) {
    return result.added > 0 && result.assignedGroupIds.length === 0;
}

/** 讓部門使用者看得到這些主機的下一步：完成畫面與完成通知用同一個連結 */
function nextStepLink(result) {
    const [hash, text] = addedButUngrouped(result) ? ['#host-groups', '把主機加進主機群組'] : ['#access', '設定群組授權'];
    return { href: appUrl('/admin/groups') + hash, text };
}

/** grants：匯入後的授權結果（grantImportedGroups 的回傳） */
function renderImportDone(result, { granted, failed, noTarget, failReason }) {
    const summary = document.createElement('p');
    summary.className = 'mb-2';
    summary.textContent = `已匯入 ${result.importedCount} 台，分入 ${result.groupCount} 個群組（未分組 ${result.ungroupedCount} 台）`;

    const detail = wizardNote(`新增 ${result.added}、更新 ${result.updated}` +
        (result.revived > 0 ? `、復活 ${result.revived}` : '') + '。既有主機的群組維持原樣。');

    const access = [];
    if (granted.length > 0) access.push(statusNote('success', `已授權使用者群組「${granted.join('、')}」檢視主機群組「${result.assignedGroupNames.join('、')}」。`));
    if (failed.length > 0) access.push(statusNote('error', `已匯入，但授權未完成：使用者群組「${failed.join('、')}」還看不到這些主機。${failReason ? `原因：${failReason}` : ''}`));

    if (noTarget.length > 0) access.push(statusNote('warning', `沒有授權使用者群組「${noTarget.join('、')}」：` +
        (addedButUngrouped(result) ? '這次新增的主機都沒有分組，只有 admin 看得到。' : '這次沒有新增主機，既有主機的群組與授權都不變。')));

    const next = document.createElement('p');
    next.className = 'mb-0 mt-2';
    const link = document.createElement('a');
    const { href, text } = nextStepLink(result);
    link.href = href;
    link.textContent = text;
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
    assignReady = false;
    // 換步驟和換上「載入中」要在同一次量高度裡，否則量到的是還沒換完的樣子
    const panes = document.getElementById('wizard-panes');
    swap(panes, () => {
        renderWizardPane();
        // frame：讀取失敗的說明晚到才換上，外框一樣要平順長高
        guardLoad(document.getElementById('wizard-group-assign'), renderGroupAssignment, { frame: panes });
    });
}

async function wizardSubmitImport() {
    const selectedIps = selectedWizardIps();
    const groupAssignments = assignReady ? collectGroupAssignments() : null;   // 清單沒畫好就沒有東西可送
    if (!groupAssignments) return;
    const userGroups = selectedAccessGroups();

    const restore = withBusy(wizardPrimaryButton, '匯入中', document.getElementById('netiq-wizard-modal'));
    setImporting(true);
    let result, access;
    try {
        result = await api.post('/api/admin/netiq/import', {
            token: wizardScan.token,
            selectedIps,
            groupAssignments,
            os: document.getElementById('wizard-os').value,
            tier: document.getElementById('wizard-tier').value
        }, { silent: true });
        access = await grantImportedGroups(userGroups, result.assignedGroupIds);
    } catch (error) {
        const ungranted = userGroups.length > 0 ? '勾選的使用者群組還沒有授權。' : '';
        if (error.status >= 400 && error.status < 500) {
            // 視窗可能已經關掉：通知要說得出是匯入，不能只有原因。只說「這次」：這一批先前有一次沒收到結果時，
            // 那一次可能已經匯完（改過內容再送、掃描結果已清掉都會被拒絕），而授權確定還沒做
            toast(`這次沒有匯入：${error.message}${wizardScan.answerLost ? ungranted : ''}`, 'danger', 12000);
        } else {
            // 只有 4xx 是伺服器明確拒絕。斷線、5xx、回應傳到一半，主機都可能已經匯完。
            // 同樣的內容再送一次，伺服器回上一次的結果，授權也接著做；視窗已經關掉就沒有東西可以再送
            wizardScan.answerLost = true;
            const open = document.getElementById('netiq-wizard-modal').classList.contains('show');
            toast('沒有收到匯入結果，主機可能已經匯入。' + (open
                ? '請再按一次「完成匯入」確認，不會重複匯入；持續失敗請聯絡系統管理員。'
                : `重新掃描就看得到哪些已經登錄。${ungranted}`), 'warning', 12000);
            guardLoad(document.getElementById('netiq-import-logs'), loadImportLogs);
        }
        return;
    } finally {
        restore();
        setImporting(false);
    }
    try {
        // 視窗可能已經關掉、看不到完成畫面：勾了授權卻沒做到，通知裡也要講。
        // 沒有新主機時本來就不動授權，不算沒做到
        const grantMissed = access.failed.length > 0 || (access.noTarget.length > 0 && addedButUngrouped(result));
        if (grantMissed) toast('已匯入，但授權未完成', 'warning', 12000, { link: nextStepLink(result) });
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

/** 這次匯入會新建的主機；群組、作業系統與分級都只作用在它們身上 */
const isNewHost = host => !host.exists && !host.orphanOverlap && !host.merged;

function renderSubnetSelection() {
    const container = document.getElementById('wizard-scan-result');
    if (container.contains(document.activeElement)) focusWizard();   // 「取消掃描」接著被主機清單換掉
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
        const inactiveCount = subnet.hosts.filter(h => h.inactive).length;
        const mergedCount = subnet.hosts.filter(h => h.merged).length;
        label.textContent = `${subnet.cidr}（${subnet.totalCount} 台` +
            (subnet.existingCount > 0 ? `，${subnet.existingCount} 台已登錄` : '') +
            (inactiveCount > 0 ? `（其中 ${inactiveCount} 台停用中）` : '') +
            (subnet.orphanOverlapCount > 0 ? `，${subnet.orphanOverlapCount} 台可復活` : '') +
            (mergedCount > 0 ? `，${mergedCount} 台已併入` : '') + '）';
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
    const row = document.createElement('label');   // 整列都是勾選框的標籤：點名稱也能勾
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
    // 新主機與可復活的預設勾選；使用中的既有主機預設不勾（再勾＝更新歸屬）；已併入別台的不能匯入
    box.disabled = host.merged;
    box.checked = !host.merged && (host.orphanOverlap || !host.exists);
    box.addEventListener('change', updateSubnetSelectionHint);
    row.appendChild(box);

    const name = document.createElement('span');
    name.className = 'text-truncate';
    name.textContent = `${host.ipAddress}　${host.hostName}`;
    row.appendChild(name);

    const badge = (text, kind, title = '') => {
        const el = document.createElement('span');
        el.className = `lf-badge lf-badge--${kind} flex-shrink-0`;
        el.textContent = text;
        if (title) el.title = title;   // 空字串會蓋掉整列的「IP＋主機名稱」提示
        row.appendChild(el);
    };
    if (host.exists && !host.inactive) badge('已登錄', 'secondary');
    if (host.inactive) badge('停用中', 'secondary', '已登錄，目前停用；勾選匯入會重新啟用');
    if (host.orphanOverlap) badge('可復活', 'primary', `原屬 ${host.orphanedFrom}，因移除而停用`);
    if (host.merged) badge('已併入', 'secondary', '已併入別台主機；要分開使用請先到主機清單解除合併');
    return row;
}

function selectedWizardIps() {
    return Array.from(document.querySelectorAll('#wizard-scan-result input.lf-wizard-host:checked'))
        .map(box => box.dataset.ip);
}

function updateSubnetSelectionHint() {
    if (wizardPane !== 'subnets') return;
    const selected = new Set(selectedWizardIps());
    const reactivated = (wizardScan?.subnets ?? []).flatMap(s => s.hosts).filter(h => h.inactive && selected.has(h.ipAddress)).length;
    wizardHint.textContent = selected.size === 0 ? ''
        : `已選 ${selected.size} 台` + (reactivated > 0 ? `，其中 ${reactivated} 台目前停用，匯入後會重新啟用` : '');
}

// ── 精靈步驟 3：網段群組指派（只影響本次新增的主機，定案 8） ─────────────────

let accessRequest = null;   // 這次精靈的授權矩陣：同一次只問一次，失敗才重問
let assignReady = false;    // 網段列都畫好了才能送出
const assignRows = new Map();   // cidr → 列節點：同一次掃描內重用，已選的群組與已填的名稱不會不見
let accessRendered = false;
let accessGroupNames = new Map();   // 使用者群組 id（字串）→ 名稱

function loadAccess() {
    if (accessRequest) return accessRequest;
    const request = api.get('/api/admin/access').catch(error => {
        if (accessRequest === request) accessRequest = null;   // 精靈重開後，這裡可能已經是新一輪的請求
        throw error;
    });
    return accessRequest = request;
}

async function renderGroupAssignment() {
    focusWizard();   // 剛按的「下一步」接著停用、「重試」接著被換掉
    const container = document.getElementById('wizard-group-assign');
    container.replaceChildren(wizardNote('載入群組清單中…'));

    const scan = wizardScan;
    const selected = new Set(selectedWizardIps());
    // 作業系統、分級與授權也只作用在新主機：這次一台新主機都沒勾，就不給填
    const hasNew = scan.subnets.some(s => s.hosts.some(h => selected.has(h.ipAddress) && isNewHost(h)));
    for (const id of ['wizard-new-host-options', 'wizard-access']) document.getElementById(id).classList.toggle('d-none', !hasNew);

    // 授權矩陣一次帶回主機群組與「要靠授權才看得到主機」的使用者群組
    const access = await loadAccess().catch(error => { if (scan === wizardScan) throw error; });
    if (scan !== wizardScan) return;   // 等待期間精靈已重開或重新掃描：不論成敗，這份結果都不屬於現在的畫面
    // 清單晚到：外框跟著平順長高
    swap(document.getElementById('wizard-panes'), () => fillGroupAssignment(access, selected));
}

function fillGroupAssignment({ hostGroups, userGroups }, selected) {
    const container = document.getElementById('wizard-group-assign');
    if (!accessRendered) renderAccessChecks(userGroups);
    accessRendered = true;
    container.replaceChildren();

    for (const subnet of wizardScan.subnets) {
        const chosen = subnet.hosts.filter(h => selected.has(h.ipAddress));
        if (chosen.length === 0) continue;
        const caption = `${subnet.cidr}（${chosen.length} 台）`;
        // 群組只作用在新主機：沒有勾到新主機的網段不給選，免得選了卻沒有作用
        const keepsGroups = !chosen.some(isNewHost);
        const known = keepsGroups ? null : assignRows.get(subnet.cidr);
        if (known) {
            known.firstChild.textContent = caption;
            container.appendChild(known);
            continue;
        }

        const row = document.createElement('div');
        row.className = 'row g-2 align-items-center mb-2';
        row.dataset.cidr = subnet.cidr;

        const labelCol = document.createElement('div');
        labelCol.className = 'col-4 lf-text-label';
        labelCol.textContent = caption;
        row.appendChild(labelCol);
        container.appendChild(row);

        if (keepsGroups) {
            const note = document.createElement('div');
            note.className = 'col-8 lf-text-meta';
            note.textContent = '只有既有主機，群組不變';
            row.appendChild(note);
            continue;
        }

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
        const newNameBox = document.createElement('div');
        newNameBox.appendChild(newNameInput);
        inputCol.appendChild(newNameBox);
        prefill(newNameInput, subnet.cidr);
        reveal(newNameBox, select.value === 'new');
        row.appendChild(inputCol);

        select.addEventListener('change', () => {
            reveal(newNameBox, select.value === 'new');
            clearAssignmentError(row);
        });
        newNameInput.addEventListener('input', () => clearAssignmentError(row));

        assignRows.set(subnet.cidr, row);
    }

    if (container.childElementCount === 0) {
        container.appendChild(wizardNote('沒有需要指派的網段。'));
    }
    assignReady = true;
    renderWizardPane();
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
        const mode = select ? select.value : 'skip';   // 只有既有主機的網段沒有選單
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
