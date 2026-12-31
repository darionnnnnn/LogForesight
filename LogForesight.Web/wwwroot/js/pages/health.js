/**
 * 系統健康（「系統 > 系統健康」頁）：整體狀態與原因、各項維運資訊與少數維護操作。
 */

import { api } from '../core/api.js';
import { toast, withBusy, renderTable, renderError, button as uiButton } from '../core/ui.js';
import { statusNote } from '../core/elements.js';
import { formatDate, formatDateTime, formatNumber, prtgFreshnessLabel, statusBadge, toLocalDateString } from '../core/format.js';
import { appUrl } from '../core/paths.js';
import { PROGRESS_PHASE_LABEL } from '../core/run-phases.js';

/** 慢查詢清單的長度上限，與後端 SqlPerformanceMonitor.TopSlowCapacity 同值 */
const SLOW_QUERY_TOP_N = 10;

/** 慢查詢區塊的容器：「慢查詢」卡片內的靜態節點 */
function resolveSlowQueryHost() {
    return document.getElementById('slow-query-status');
}

/** 展開整體狀態原因指到的卡片；只展開不收合，使用者自己展開的保持原樣 */
function openAlertedCards(reasons) {
    const keys = new Set((reasons ?? []).map(r => r.key));
    for (const card of document.querySelectorAll('[data-health-alert]')) {
        if (card.dataset.healthAlert.split(',').some(key => keys.has(key))) card.open = true;
    }
}

/** 設定頁與初始設定精靈以 #dispatch-readiness 連到派工就緒卡：直接展開 */
function openHashCard() {
    if (location.hash === '#dispatch-readiness') document.getElementById('health-dispatch-readiness-card').open = true;
}

// 收合的卡片印不出內容：列印時全部展開，印完還原使用者的開合
let closedBeforePrint = [];
window.addEventListener('beforeprint', () => {
    closedBeforePrint = [...document.querySelectorAll('main details:not([open])')];
    for (const card of closedBeforePrint) card.open = true;
});
window.addEventListener('afterprint', () => {
    for (const card of closedBeforePrint) card.open = false;
    closedBeforePrint = [];
});

/** 各區塊都來自同一次 /api/health/detail */
async function loadHealth() {
    const setupGuideTask = loadSetupGuideHealth();
    let detail;
    try {
        detail = await api.get('/api/health/detail', { silent: true });
    } catch {
        // 錯誤放在頂端：卡片預設收合，放在卡片裡等於看不到
        renderError(document.getElementById('health-overall'), {
            message: '無法載入系統健康資訊', onRetry: loadHealth
        });
        await setupGuideTask;
        return;
    }
    renderHealthOverall(detail);
    renderBuildInfo(detail);
    renderDispatchReadiness(detail.dispatchReadiness);
    renderFreshness(detail.scheduleFreshness, detail.statusReasons);
    renderPrtgSnapshotHealth(detail.prtgSnapshot);
    renderSiteContinuity(detail.siteContinuity, detail.statusReasons);
    renderSlowQueries(detail.topSlowOperations);
    renderBackgroundJobs(detail);
    renderMemoryHealth(detail.memory, detail.memoryWarning);
    openAlertedCards(detail.statusReasons);
    await Promise.all([loadLoginThrottle(), setupGuideTask]);
}

/**
 * 健康頁頂端：整體狀態與原因清單。原因來自後端唯一的判定（detail.statusReasons，HealthAttention.Evaluate），
 * 這裡不重算。正常時只有一則「系統狀態正常」，不顯示原因清單；需要注意時一則警告（down 為錯誤）加每項一行。
 * 原因文字走 textContent（含 PRTG 回傳的裝置名稱等外部字串）。
 */
function renderHealthOverall(detail) {
    const host = document.getElementById('health-overall');
    if (!host) return;
    const reasons = Array.isArray(detail?.statusReasons) ? detail.statusReasons : [];
    if (detail?.status === 'ok' && reasons.length === 0) {
        host.replaceChildren(statusNote('success', '系統狀態正常'));
        return;
    }
    const down = detail?.status === 'down';
    const children = [statusNote(down ? 'error' : 'warning',
        down ? '系統目前無法正常運作' : `系統需要注意（${formatNumber(reasons.length)} 項）`)];
    if (reasons.length > 0) {
        const list = document.createElement('ul');
        list.className = 'list-unstyled mt-2 mb-0';
        list.setAttribute('data-health-reasons', '1');
        for (const reason of reasons) {
            const item = document.createElement('li');
            item.className = 'mb-1 lf-list-row';
            item.setAttribute('data-reason-key', reason.key ?? '');
            item.textContent = reason.text ?? '';
            list.appendChild(item);
        }
        children.push(list);
    }
    host.replaceChildren(...children);
}

/**
 * 派工就緒卡（第 81 輪批次 U）：八種「派工靜默失效」的狀況逐項列出，每項通過／不通過、影響數量、修正連結。
 * 判定全在後端（detail.dispatchReadiness），這裡只顯示；併入整體狀態的項目（affectsHealth）同時出現在上方的原因清單。
 * 郵件通知沒開時兩個 email 項不在清單內，補一行說明。外部字串（主機名、帳號）一律走 textContent。
 */
function renderDispatchReadiness(readiness) {
    const host = document.getElementById('health-dispatch-readiness');
    if (!host) return;
    if (!readiness) {
        host.replaceChildren();
        return;
    }
    const items = readiness.items ?? [];
    // 有些項目不併入整體狀態，但卡內有不通過的項目就要看得到
    if (readiness.failedCount > 0) host.closest('details').open = true;
    const summary = readiness.failedCount > 0
        ? statusNote('warning', dispatchReadinessSummary(items, readiness.failedCount))
        : statusNote('success', '派工所需的設定都已就緒');
    const table = document.createElement('div');
    renderTable(table, {
        columns: [
            { key: 'title', title: '檢查項目', className: 'lf-col-nowrap' },
            {
                key: 'passed', title: '狀態', className: 'lf-col-nowrap',
                render: r => (r.skipped ? statusBadge('無法判定', 'neutral')
                    : r.passed ? statusBadge('通過', 'success') : statusBadge('不通過', 'warning'))
            },
            { key: 'detail', title: '說明', render: r => dispatchReadinessDetail(r) },
            {
                key: 'fix', title: '', className: 'lf-col-nowrap',
                render: r => {
                    if (r.passed && !r.skipped) return '';
                    const link = document.createElement('a');
                    link.href = appUrl(r.fixUrl);
                    link.textContent = r.fixLabel;
                    return link;
                }
            }
        ],
        rows: items,
        empty: { title: '沒有檢查項目', hint: '後端沒有回傳任何檢查項目，請重新整理頁面；仍是空的請查看站台記錄檔。' }
    });
    const children = [summary, table];
    if (!readiness.mailChecked) {
        const note = document.createElement('p');
        note.className = 'lf-text-meta mt-2 mb-0';
        note.textContent = '郵件通知沒有開啟，「管理員有可用的 email」與「派工池成員都有可用的 email」兩項不列入檢查。';
        children.push(note);
    }
    host.replaceChildren(...children);
}

/** 卡片摘要（有不通過項目時）：自動派工沒開時沒有東西會「靜默失效」，改說沒開，以及另外還有幾項沒通過 */
function dispatchReadinessSummary(items, failedCount) {
    if (!items.some(i => i.id === 'auto-dispatch-off' && !i.passed)) {
        return `有 ${formatNumber(failedCount)} 項會讓派工靜默失效，請逐項處理`;
    }
    return failedCount > 1
        ? `自動派工沒有開；下面另外還有 ${formatNumber(failedCount - 1)} 項未通過`
        : '自動派工沒有開，夜間不會自動派單';
}

/** 說明文字，不通過且有受影響對象時附上名稱（最多後端給的 5 個，其餘以「等 N 項」收尾） */
function dispatchReadinessDetail(item) {
    const span = document.createElement('span');
    const examples = item.examples ?? [];
    let text = item.detail ?? '';
    if (!item.passed && examples.length > 0) {
        const more = item.affected > examples.length ? ` 等 ${formatNumber(item.affected)} 項` : '';
        text += `（${examples.join('、')}${more}）`;
    }
    span.textContent = text;
    return span;
}

/** 版本與站台主機狀態：判斷「站台到底部署了哪一版」只看這一行 */
function renderBuildInfo(detail) {
    const host = document.getElementById('health-build');
    if (!host) return;
    const parts = [`版本 ${detail.version}`];
    if (!detail.buildShaKnown) parts.push('建置時未取得版本識別');
    if (detail.localHostDisabled) parts.push('站台主機已停用，不再分析本機日誌');
    host.textContent = parts.join('　');
}

/** PRTG 快照健康摘要：使用 textContent，診斷文字視為不可信資料。 */
function renderPrtgSnapshotHealth(snapshot) {
    const host = document.getElementById('health-prtg-snapshot');
    if (!host) return;
    if (!snapshot) {
        host.replaceChildren();
        return;
    }
    const labels = { disabled: '未啟用', 'no-targets': '無目標', healthy: '正常', covered: '歷史值補足', insufficient: '未達標', unknown: '資料未知', paused: '預期暫停', stopped: '已停止：待寫檔無法使用', 'no-recent-success': '逾時無成功取樣', 'low-sampling': '取樣不足' };
    const badge = statusBadge(labels[snapshot.state] ?? '資料未知',
        snapshot.warning ? 'warning' : snapshot.state === 'healthy' ? 'success' : 'neutral');
    badge.classList.add('me-2');
    const message = document.createElement('span');
    message.textContent = snapshot.message ?? '';
    const children = [badge, message];
    for (const hour of snapshot.recentHours ?? []) {
        const line = document.createElement('div');
        line.className = 'lf-text-meta mt-1';
        const date = document.createElement('span');
        date.textContent = `${formatDateTime(hour.hour)}：`;
        const data = document.createElement('span');
        data.textContent = snapshot.state === 'low-sampling'
            ? (hour.recorded === false ? '站台未執行' : `快照成功 ${hour.successes ?? 0} 批／嘗試 ${hour.attempts ?? 0} 批`)
            // 寫入筆數可能含重試，也不代表品質達標：不能說成「有可用值」，資料不足時會和上面的結論打架
            : `快照寫入 ${hour.availableValues ?? 0} 筆，目標${hour.targets < 0 ? '數未知' : ` ${hour.targets ?? 0} 個`}${hour.writeFailures ? `，寫入失敗 ${hour.writeFailures} 次` : ''}`;
        line.append(date, data);
        children.push(line);
    }
    host.replaceChildren(...children);
}

/**
 * 站台連續性：行程啟動時刻與近 30 天的停機／環境變更。警示文字取自後端的整體狀態原因（HealthAttention 的 siteDowntime），
 * 這裡不重算門檻；主機名稱等外部字串一律 textContent。
 */
function renderSiteContinuity(site, reasons) {
    const host = document.getElementById('health-site-continuity');
    const eventsHost = document.getElementById('health-site-continuity-events');
    if (!host || !eventsHost) return;
    if (!site) {
        host.replaceChildren();
        eventsHost.replaceChildren();
        return;
    }
    const children = [];
    const alert = (reasons ?? []).find(r => r.key === 'siteDowntime');
    if (alert) children.push(statusNote('warning', alert.text));
    const started = document.createElement('p');
    started.className = 'mb-0';
    started.textContent = `目前行程自 ${formatDateTime(site.processStartedAt)} 起執行；近 24 小時停機合計 ${formatNumber(site.downtimeMinutes24h ?? 0)} 分鐘。`;
    if (alert) started.classList.add('mt-2');
    children.push(started);
    if (site.lastHeartbeatAt) {
        const beat = document.createElement('p');
        beat.className = 'lf-text-meta mb-0 mt-1';
        beat.textContent = `最後心跳 ${formatDateTime(site.lastHeartbeatAt)}（每 5 分鐘一次）`;
        children.push(beat);
    }
    host.replaceChildren(...children);
    renderTable(eventsHost, {
        caption: '近 30 天停機與環境變更',
        columns: [
            { key: 'kind', title: '類型', className: 'lf-col-nowrap', render: r => (r.kind === 'downtime' ? '停機' : '環境變更') },
            { key: 'from', title: '開始', className: 'lf-col-nowrap', render: r => formatDateTime(r.from) },
            { key: 'through', title: '恢復', className: 'lf-col-nowrap', render: r => (r.kind === 'downtime' ? formatDateTime(r.through) : '—') },
            { key: 'detail', title: '說明', render: r => (r.kind === 'downtime' ? `停止 ${formatNumber(r.minutes)} 分鐘` : (r.detail ?? '')) }
        ],
        rows: site.events ?? [],
        empty: { title: '近 30 天沒有停機或環境變更', hint: '站台每 5 分鐘寫一次心跳，兩次心跳相隔超過 15 分鐘（行程重啟、主機睡眠）才會記一筆。' }
    });
}

/** 初始設定提示偏好：hidden 時顯示「重新顯示初始設定提示」按鈕，未 hidden 顯示提示文字 */
async function loadSetupGuideHealth() {
    const host = document.getElementById('health-setup-guide');
    if (!host) return;
    let guide;
    try {
        guide = await api.get('/api/me/setup-guide', { silent: true });
    } catch {
        renderError(host, { message: '無法載入初始設定狀態', onRetry: loadSetupGuideHealth });
        host.closest('details').open = true;
        return;
    }
    renderSetupGuideHealth(guide);
}

function renderSetupGuideHealth(guide) {
    const host = document.getElementById('health-setup-guide');
    if (!host) return;
    if (guide?.hidden) {
        const btn = uiButton('重新顯示初始設定提示', { variant: 'outline-secondary' });
        btn.addEventListener('click', async () => {
            const restore = withBusy(btn, '更新中…');
            try {
                await api.put('/api/me/setup-guide', { hidden: false });
                toast('已重新顯示初始設定提示', 'success');
                await loadSetupGuideHealth();
            } catch {
                // api.js 已顯示錯誤
            } finally {
                restore();
            }
        });
        host.replaceChildren(btn);
    } else {
        const text = document.createElement('span');
        text.className = 'lf-text-meta';
        text.textContent = '初始設定提示會在設定完成前顯示在儀表板';
        host.replaceChildren(text);
    }
}

/** 登入暫停：列出被登入節流暫停的帳號與 IP，可逐筆解除 */
async function loadLoginThrottle() {
    const host = document.getElementById('health-login-throttle');
    if (!host) return;
    let entries;
    try {
        entries = await api.get('/api/health/login-throttle', { silent: true });
    } catch {
        renderError(host, { message: '無法載入登入暫停清單', onRetry: loadLoginThrottle });
        host.closest('details').open = true;
        return;
    }
    if (entries.length > 0) host.closest('details').open = true;   // 有人被暫停：管理員是來解除的
    renderTable(host, {
        columns: [
            { key: 'key', title: '對象' },
            { key: 'kind', title: '類型', render: r => (r.kind === 'ip' ? 'IP' : '帳號') },
            { key: 'blockedUntil', title: '解除時間', render: r => formatDateTime(r.blockedUntil) },
            { key: 'action', title: '', render: r => loginThrottleClearButton(r.key) }
        ],
        rows: entries ?? [],
        empty: { title: '目前沒有被暫停的帳號或 IP', hint: '所有帳號與來源 IP 目前皆處於正常可登入狀態。' }
    });
}

function loginThrottleClearButton(key) {
    const btn = uiButton('解除', { variant: 'outline-secondary' });
    btn.addEventListener('click', async () => {
        const restore = withBusy(btn, '解除中…');
        try {
            await api.delete(`/api/health/login-throttle/${encodeURIComponent(key)}`);
            toast(`已解除 ${key} 的登入暫停`, 'success');
            await loadLoginThrottle();
        } catch {
            // api.js 已顯示錯誤
        } finally {
            restore();
        }
    });
    return btn;
}

/** 排程資料新鮮度：啟用狀態、最近一次成功、狀態徽章；過期且未確認時露出確認靜音列 */
function renderFreshness(freshness, reasons) {
    const host = document.getElementById('health-freshness');
    const ackRow = document.getElementById('health-ack-row');
    if (!host) return;
    const f = freshness ?? {};

    let badge;
    if (f.acked) badge = statusBadge(`已確認，靜音至 ${formatDate(f.ackedUntil)}`, 'secondary');
    else if (f.stale) badge = statusBadge('過期', 'warning');
    else badge = statusBadge('正常', 'success');

    const line = (label, value) => {
        const row = document.createElement('div');
        row.className = 'mb-1';
        const labelEl = document.createElement('span');
        labelEl.className = 'lf-text-label me-2';
        labelEl.textContent = label;
        row.append(labelEl, value);
        return row;
    };
    host.replaceChildren(
        line('排程', f.scheduleEnabled ? '已啟用' : '未啟用'),
        line('最近一次成功更新', f.lastSuccessAt ? formatDateTime(f.lastSuccessAt) : '近 14 天沒有成功紀錄'),
        line('狀態', badge)
    );
    // 排程照跑、但站台主機的 Security 記錄檔讀不到：判定在後端，這裡只顯示那一句
    const unreadable = (reasons ?? []).find(r => r.key === 'securityLog');
    if (unreadable) {
        const note = statusNote('warning', unreadable.text);
        note.classList.add('mb-2');
        host.prepend(note);
    }

    const needAck = !!f.stale && !f.acked;
    ackRow?.classList.toggle('d-none', !needAck);
    if (needAck) {
        const input = document.getElementById('health-ack-until');
        const offsetDay = days => {
            const d = new Date();
            d.setDate(d.getDate() + days);
            return toLocalDateString(d);
        };
        input.min = offsetDay(1);
        input.max = offsetDay(30);
        input.value = offsetDay(1);
    }
}

/** 郵件貢獻帳本佔用分項：五項各附一句白話說明，缺欄位（舊版回應）以 0 計 */
function mailLedgerBreakdown(ledger) {
    const n = (v) => formatNumber(v ?? 0);
    return `佔用分項：已寄收據 ${n(ledger.acceptedKeys)}（已被郵件伺服器接受、用來避免重複寄送）`
        + `；舊格式保留 ${n(ledger.heldKeys)}（舊版寄送紀錄換算而來的保留項目）`
        + `；已預約 ${n(ledger.reservedKeys)}（準備寄送、尚未開始）`
        + `；寄送中 ${n(ledger.attemptedKeys)}（已開始寄送、等待結果）`
        + `；結果不確定 ${n(ledger.unknownKeys)}（寄送結果不確定、為避免重複寄送而保留的項目）`
        + '。寄送中或結果不確定的項目不會自動釋放，因為釋放會造成重複寄信。';
}

/** 郵件貢獻帳本提示：佔用達上限 90% 或有最近一次滿載紀錄才回字串（附五項佔用分項），否則回 null（不顯示） */
function mailLedgerNotice(ledger) {
    if (!ledger) return null;
    const occupied = ledger.occupiedKeys ?? 0;
    const limit = ledger.limit ?? 0;
    const nearFull = limit > 0 && occupied * 10 >= limit * 9;
    if (!nearFull && !ledger.lastFullAtUtc) return null;
    const count = `${formatNumber(occupied)}／上限 ${formatNumber(limit)}`;
    if (ledger.lastFullAtUtc) {
        const head = occupied >= limit ? '郵件貢獻帳本已滿' : '郵件貢獻帳本曾滿載';
        return `${head}（${count}）：最近一次於 ${formatDateTime(ledger.lastFullAtUtc)} 略過收件人 ${ledger.lastFullRecipient ?? '（未知）'}，該收件人本輪不寄。${mailLedgerBreakdown(ledger)}`;
    }
    return `郵件貢獻帳本接近上限（${count}）：滿載後新內容無法記帳，該收件人本輪不寄。${mailLedgerBreakdown(ledger)}`;
}

/**
 * 主機日恢復列：排隊等逐列恢復的超大主機日不算問題；內容無效、主機編號無效、超過單列上限的才需要人看。
 * 原因碼轉成白話，未知的原樣顯示。
 */
export function hostDayRecoveryStatus(recovery) {
    if (!recovery.waiting) return '正常';
    const reasons = {
        'recovery-payload-over-limit': '內容過大',
        'recovery-payload-invalid': '內容無法解析',
        'recovery-host-id-invalid': '主機編號無效'
    };
    const breakdown = Object.entries(recovery.byReason ?? {})
        .map(([code, count]) => `${reasons[code] ?? code} ${formatNumber(count)}`).join('、');
    return recovery.needsAttention > 0
        ? `需要檢查 ${formatNumber(recovery.needsAttention)} 筆（共 ${formatNumber(recovery.waiting)} 筆等待：${breakdown}）`
        : `排隊處理中 ${formatNumber(recovery.waiting)} 筆（${breakdown}）`;
}

/** 後端回的遷移與合併狀態代碼轉成白話 */
function jobStateText(state) {
    const texts = { unknown: '尚未確認', not_started: '尚未開始', pending: '等待中', running: '進行中', completed: '完成', skipped: '略過', failed: '失敗' };
    return texts[state] ?? state ?? '尚未確認';
}

/** 快取統計的名稱（後端回類別名） */
function cacheName(name) {
    const texts = {
        ActionableSnapshotCache: '待處理清單',
        IssueRankingCache: '問題排行',
        NextUnhandledSequenceCache: '下一筆未處理的順序',
        PrtgDeviceIndexCache: 'PRTG 裝置索引',
        IssueOwnedHostIdsCache: '問題負責人的主機',
        SummaryCache: '儀表板與報表摘要'
    };
    return texts[name] ?? name ?? '';
}

/**
 * 升級期的六項一次性資料整理：全部完成或略過、而且沒有失敗件數時併成一列，否則只列還沒好的那幾項。
 * 風險事件那一項在其他五項完成後才開始跑，進度整批跑完才更新，所以未完成時不附筆數。
 */
function upgradeRows(detail) {
    const settled = state => state === 'completed' || state === 'skipped';
    const progress = (done, total) => `進行中（${formatNumber(done ?? 0)} / ${formatNumber(total ?? 0)}）`;
    const withError = (state, error) => (error ? `${jobStateText(state)}（錯誤：${error}）` : jobStateText(state));
    const failures = detail.issueFirstSeenSeedFailures ?? 0;
    const unfinished = [];
    const add = (pending, item, status) => { if (pending) unfinished.push({ item, status }); };

    add(detail.backfillInProgress, '問題排行資料整理', progress(detail.backfillDone, detail.backfillTotal));
    add(!detail.sourceKeyBackfillComplete, '來源名稱鍵回填', progress(detail.sourceKeyBackfillDone, detail.sourceKeyBackfillTotal));
    add(!settled(detail.migrationState), '處理狀態遷移', withError(detail.migrationState, detail.migrationError));
    add(!settled(detail.permissionChangeMigrationState), '權限異動遷移',
        withError(detail.permissionChangeMigrationState, detail.permissionChangeMigrationError));
    add(!settled(detail.issueFirstSeenSeedState) || failures > 0, '首見日合併',
        `${withError(detail.issueFirstSeenSeedState, detail.issueFirstSeenSeedError)}，失敗 ${formatNumber(failures)} 次`);
    add(!detail.riskySourceKeyBackfillComplete, '風險事件資料整理', '尚未完成');

    return unfinished.length > 0 ? unfinished : [{ item: '升級資料整理', status: '完成' }];
}

/** 背景工作：分析、升級資料整理、暫停的郵件收件人等（兩欄表） */
function renderBackgroundJobs(detail) {
    const suspended = detail.suspendedMailRecipients ?? [];
    // 沒有中文對照的階段代碼不顯示，只說執行中
    const phaseLabel = PROGRESS_PHASE_LABEL[detail.analysisPhase];
    const rows = [
        {
            item: '分析執行',
            status: detail.analysisRunning
                ? `執行中${phaseLabel ? `（${phaseLabel}）` : ''}`
                : '未執行'
        },
        ...upgradeRows(detail),
        { item: '被暫停的郵件收件人', status: suspended.length > 0 ? suspended.join('、') : '無' },
        {
            item: '最近一趟分析',
            status: detail.lastRunSucceeded === false ? '失敗' : detail.lastRunSucceeded === true ? '成功' : '站台啟動後尚未執行'
        },
        {
            item: '保留清除',
            status: (detail.retentionFailedSegments ?? []).length > 0
                ? `最近一次有段失敗：${detail.retentionFailedSegments.join('、')}`
                : '正常'
        },
        { item: '密碼欄位加密', status: cryptoStatus(detail) },
        { item: 'AI 服務連線', status: aiProbeStatusText(detail) }
    ];
    if (detail.aiQuestions) rows.push(...aiQuestionRows(detail.aiQuestions));
    if (detail.hostDayRecovery) rows.push({ item: '主機日恢復', status: hostDayRecoveryStatus(detail.hostDayRecovery) });
    const ledgerNotice = mailLedgerNotice(detail.mailContributionLedger);
    if (ledgerNotice) rows.push({ item: '郵件貢獻帳本', status: ledgerNotice });
    // PRTG 擷取：未啟用時後端回 null、不加這列；曾有資料卻連續多次取得 0 筆的類別列出來
    if (Array.isArray(detail.prtgFreshness)) {
        const suspicious = detail.prtgFreshness.filter(f => f.suspicious);
        rows.push({
            item: 'PRTG 擷取',
            status: suspicious.length > 0
                ? suspicious.map(f => `${prtgFreshnessLabel(f.category)} 連續 ${f.zeroStreak} 次取得 0 筆`).join('、')
                : '正常'
        });
    }
    // PRTG 同步警告：未啟用時後端回空清單、不加這列
    if (Array.isArray(detail.prtgFreshness)) {
        const warnings = detail.prtgSyncWarnings ?? [];
        rows.push({ item: 'PRTG 同步警告', status: warnings.length > 0 ? warnings.join('；') : '無' });
    }
    renderTable(document.getElementById('health-background'), {
        columns: [{ key: 'item', title: '項目' }, { key: 'status', title: '狀態' }],
        rows
    });
    const preview = detail.sourceMergePreview ?? [];
    if (preview.length > 0) {
        const note = document.createElement('p');
        note.className = 'lf-text-meta mt-2';
        note.textContent = `來源大小寫合併預覽（最多 50 組）：${preview.map(g =>
            `${g.names.join('／')}（Event ID ${g.eventId}）`).join('；')}`;
        document.getElementById('health-background').appendChild(note);
    }
}

/** 背景工作表「AI 服務連線」列：上次探測結果（沒設定與還沒探測不是故障，照實說） */
function aiProbeStatusText(detail) {
    switch (detail.aiProbeStatus) {
        case 'Ready': return '連線正常';
        case 'Failed': return '連線失敗（白話摘要與互動問答暫時無法使用）';
        case 'NotConfigured': return '尚未設定（以統計模式運作）';
        default: return '尚未探測';
    }
}

/** 背景工作表的詢問 AI 計數（站台啟動後累計，重啟歸零） */
function aiQuestionRows(stats) {
    const n = v => formatNumber(v ?? 0);
    return [
        {
            item: '詢問 AI（站台啟動後）',
            status: `問了 ${n(stats.asked)} 題，其中排過隊 ${n(stats.queued)} 題、失敗 ${n(stats.failed)} 題；另有 ${n(stats.rejectedFull)} 次因人多被拒`
        },
        {
            item: '詢問 AI 的回覆時間',
            status: `15 秒內 ${n(stats.within15Seconds)} 題、15～30 秒 ${n(stats.within30Seconds)} 題、超過 30 秒 ${n(stats.over30Seconds)} 題`
        }
    ];
}

/** bytes 轉 MB 文字（整數、千分位）；null 或非數字顯示「—」 */
function formatMegabytes(bytes) {
    if (bytes === null || bytes === undefined || !Number.isFinite(bytes)) return '—';
    return `${formatNumber(Math.round(bytes / 1048576))} MB`;
}

/** 快取命中率：hits ÷ (hits + misses) 取整數百分比；分母 0 顯示「—」 */
function formatHitRate(hits, misses) {
    const total = (hits ?? 0) + (misses ?? 0);
    if (total <= 0) return '—';
    return `${Math.round(((hits ?? 0) / total) * 100)}%`;
}

/** 記憶體卡：指標表與快取統計表；memory 為 null 時各項顯示「—」，不擲例外 */
function renderMemoryHealth(memory, memoryWarning) {
    const host = document.getElementById('health-memory');
    if (!host) return;
    const m = memory ?? {};
    const pair = (current, peak) => `${formatMegabytes(current)}（峰值 ${formatMegabytes(peak)}）`;
    // hardLimitBytes 是 GC 可用的記憶體總量：有設 HeapHardLimitPercent 時就是硬上限，
    // 沒設時等於實體記憶體（或容器上限），標成「可用記憶體」以免把實體記憶體誤當成設定值
    const hasHardLimit = m.gcHeapHardLimitPercent !== null && m.gcHeapHardLimitPercent !== undefined;
    let hardLimit = '未設定';
    if (m.hardLimitBytes !== null && m.hardLimitBytes !== undefined) {
        const percent = m.hardLimitUsagePercent === null || m.hardLimitUsagePercent === undefined
            ? '' : `（已用 ${m.hardLimitUsagePercent}%）`;
        const setting = hasHardLimit ? `，設定 ${m.gcHeapHardLimitPercent}%` : '，未設硬上限';
        hardLimit = `${formatMegabytes(m.hardLimitBytes)}${percent}${setting}`;
    }
    let gcMode = '—';
    if (memory) {
        gcMode = m.isServerGc ? 'Server' : 'Workstation';
        if (m.gcConserveMemory !== null && m.gcConserveMemory !== undefined) gcMode += `，保守回收 ${m.gcConserveMemory}`;
    }
    const sqliteNone = (m.sqliteHeapBytes === null || m.sqliteHeapBytes === undefined)
        && (m.sqliteHeapHighwaterBytes === null || m.sqliteHeapHighwaterBytes === undefined);
    const rows = [
        { item: '工作集', status: pair(m.workingSetBytes, m.peakWorkingSetBytes) },
        { item: '私有記憶體', status: formatMegabytes(m.privateBytes) },
        { item: '.NET 堆', status: formatMegabytes(m.managedHeapBytes) },
        { item: hasHardLimit ? '.NET 硬上限' : '.NET 可用記憶體', status: hardLimit },
        { item: 'GC 已提交', status: formatMegabytes(m.gcCommittedBytes) },
        { item: '大型物件堆（LOH）', status: formatMegabytes(m.lohSizeBytes) },
        { item: 'GC 模式', status: gcMode },
        { item: 'Gen2 回收次數', status: memory ? formatNumber(m.gen2Collections ?? 0) : '—' },
        { item: 'SQLite 堆', status: sqliteNone ? '不適用' : pair(m.sqliteHeapBytes, m.sqliteHeapHighwaterBytes) },
        { item: 'NLog 規則數', status: m.nlogRuleCount === null || m.nlogRuleCount === undefined ? '—' : formatNumber(m.nlogRuleCount) }
    ];
    const metricsHost = document.createElement('div');
    renderTable(metricsHost, {
        columns: [{ key: 'item', title: '項目' }, { key: 'status', title: '狀態' }],
        rows,
        caption: '記憶體指標'
    });
    const children = [];
    if (memoryWarning) {
        const warn = document.createElement('div');
        warn.className = 'mb-2';
        const badge = statusBadge('警示', 'warning');
        badge.classList.add('me-2');
        const text = document.createElement('span');
        text.textContent = hasHardLimit
            ? '.NET 記憶體已接近上限（硬上限），排程可能因記憶體不足中止'
            : '.NET 記憶體已接近上限（本機可用記憶體），排程可能因記憶體不足中止';
        warn.append(badge, text);
        children.push(warn);
    }
    children.push(metricsHost);
    host.replaceChildren(...children);

    const cacheHost = document.getElementById('health-memory-caches');
    if (!cacheHost) return;
    renderTable(cacheHost, {
        columns: [
            { title: '快取', render: c => cacheName(c.name) },
            { title: '條目', className: 'text-end', render: c => formatNumber(c.entries ?? 0) },
            { title: '元素', className: 'text-end', render: c => formatNumber(c.elements ?? 0) },
            { title: '命中率', className: 'text-end', render: c => formatHitRate(c.hits, c.misses) }
        ],
        rows: Array.isArray(m.caches) ? m.caches : [],
        caption: '快取統計',
        empty: { title: '尚無快取統計', hint: '目前沒有已登記的快取。' }
    });
}

/** 密碼欄位加密：金鑰不相符或曾有密文解不開時顯示警示，否則顯示金鑰來源 */
function cryptoStatus(detail) {
    if (detail.cryptoKeyMismatch) return '金鑰與資料庫不相符：重新輸入全部憑證後重新啟動站台即解除（見 log）';
    if (detail.cryptoDecryptFailure) return '部分憑證無法解密，請重新輸入（見 log）';
    const sourceLabels = { env: '環境變數', file: '金鑰檔', embedded: '內嵌（不建議）' };
    const sourceText = `金鑰來源：${sourceLabels[detail.cryptoKeySource] ?? (detail.cryptoKeySource || '未知')}`;
    return detail.cryptoKeyLocationWarning ? `${sourceText}；⚠ ${detail.cryptoKeyLocationWarning}` : sourceText;
}

/** 「確認並靜音」：成功後 toast 並重新載入本頁 */
function bindFreshnessAck() {
    const btn = document.getElementById('health-ack-btn');
    btn?.addEventListener('click', async () => {
        const until = document.getElementById('health-ack-until').value;
        const ackNote = document.getElementById('health-ack-note');
        ackNote?.replaceChildren();
        if (!until) {
            ackNote?.replaceChildren(statusNote('warning', '請選擇靜音到哪一天'));
            return;
        }
        const restore = withBusy(btn, '確認中…');
        try {
            await api.post('/api/health/freshness-ack', { until });
            toast(`已確認，靜音至 ${until}`, 'success');
            await loadHealth();
        } catch {
            // api.js 已顯示錯誤
        } finally {
            restore();
        }
    });
}

/** 慢查詢區塊的文字（清單為空時顯示這一句，而不是一張空表） */
export const SLOW_QUERY_EMPTY_TEXT = '尚無慢查詢';

/**
 * 資料層慢查詢：最慢的前幾支操作（回饋四十五輪 B6）。
 * 只有「最慢的那一筆」時，管理者知道「最慢 7 秒」卻不知道是哪幾支慢、各慢幾次，
 * 沒辦法決定要去看哪一頁；這裡列出名稱、次數、最大耗時與最近一次發生時間。
 * **清單為空時顯示「尚無慢查詢」**，不是一張只有表頭的空表——空表會讓人以為載入失敗。
 */
export function renderSlowQueries(items, host = resolveSlowQueryHost()) {
    if (!host) return null;

    host.replaceChildren();
    host.classList.remove('d-none');

    const title = document.createElement('div');
    title.className = 'lf-text-title mb-2';
    title.textContent = `資料層慢查詢（最慢 ${SLOW_QUERY_TOP_N} 支）`;
    host.appendChild(title);

    const list = Array.isArray(items) ? items : [];
    if (list.length === 0) {
        const empty = document.createElement('div');
        empty.className = 'lf-text-meta';
        empty.dataset.slowQueryEmpty = '1';
        empty.textContent = SLOW_QUERY_EMPTY_TEXT;
        host.appendChild(empty);
        return host;
    }

    const tableHost = document.createElement('div');
    renderTable(tableHost, {
        columns: [
            { title: '操作', render: item => item.operation ?? '' },
            { title: '次數', render: item => formatNumber(item.count ?? 0) },
            { title: '最大耗時', render: item => `${formatNumber(item.maxMs ?? 0)} ms` },
            { title: '最近一次', render: item => (item.lastAt ? formatDateTime(item.lastAt) : '') }
        ],
        rows: list
    });
    const slowTable = tableHost.querySelector('table');
    if (slowTable) slowTable.id = 'slow-query-table';
    host.appendChild(tableHost);
    return host;
}

bindFreshnessAck();
openHashCard();
loadHealth();
