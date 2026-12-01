/**
 * PRTG 維護頁「鏡像狀態」的「數值缺口補抓」一區（docs/FEEDBACK-82-PLAN.md 定案 11）。
 *
 * 後端只給計數、代碼與原因文字；這裡只負責排版，所有文字一律 textContent。
 * 尚未掃描（pendingGaps 為 null）顯示「尚未掃描」，不顯示空白或 0；掃過沒有缺口顯示待補 0。
 */

/** 功能沒開或設定未完成：不是「暫停」，是「未運作」，用灰色、不寫重試。 */
const NOT_RUNNING_CODES = new Set(['prtg-disabled', 'connection-not-configured', 'whitelist-empty']);

/** 會照節奏自動再試的暫停：附上目前的重試間隔，管理者知道多久後會再試。 */
const RETRY_CODES = new Set(['backoff', 'access-denied']);

/**
 * 狀態詞與顏色訊號（DESIGN-SYSTEM §8.8，圓點加文字）：運作中＝success；剛啟動還沒檢查＝準備中（neutral）；
 * 功能沒開或設定未完成＝未運作（neutral）；其餘暫停＝warning。
 */
function stateWord(gap) {
    if (gap.code === 'starting') return { word: '準備中', tone: 'neutral' };
    if (!gap.paused) return { word: '運作中', tone: 'success' };
    if (NOT_RUNNING_CODES.has(gap.code)) return { word: '未運作', tone: 'neutral' };
    return { word: '暫停', tone: 'warning' };
}

function stateBadge(gap) {
    const { word, tone } = stateWord(gap);
    const badge = document.createElement('span');
    badge.className = `lf-badge lf-badge--${tone}`;
    badge.textContent = word;
    return badge;
}

/**
 * 產生各行文字（純函式，行為測試直接驗證）。
 * @returns {{ state: string, pending: string, recent: string, heavy: string|null }}
 */
export function gapFillLines(gap, { formatNumber, formatDateTime }) {
    const n = formatNumber;
    const t = formatDateTime;
    let state = `：${gap.text}`;
    // 未運作（未啟用、設定不齊）的起始時刻只是站台啟動時間，不是功能關掉的時間，不顯示
    if (gap.paused && gap.pausedSince && !NOT_RUNNING_CODES.has(gap.code)) state += `（自 ${t(gap.pausedSince)} 起）`;
    if (RETRY_CODES.has(gap.code) && gap.intervalMinutes) state += `；目前每 ${n(gap.intervalMinutes)} 分鐘再試一次`;

    const scanned = gap.pendingGaps !== null && gap.pendingGaps !== undefined;
    const pending = scanned
        ? `待補 ${n(gap.pendingGaps)} 個缺口${gap.lastScanAt ? `（最近掃描：${t(gap.lastScanAt)}）` : ''}`
        : '待補：尚未掃描';

    const recent = `近 24 小時補回 ${n(gap.filledLast24h)} 個、確認無資料 ${n(gap.stillShortLast24h)} 個；停止回報 ${n(gap.stoppedSensors)} 顆`;

    const heavy = gap.isHeavy
        ? `量大，建議改用歷史回填；以每分鐘補 1 個估計，約需 ${n(gap.estimatedHours)} 小時。`
        : null;
    return { state, pending, recent, heavy };
}

/** 把補抓狀態畫進容器；gap 為空（舊回應沒有這一節）時整區清空。 */
export function renderGapFill(host, gap, formatters) {
    if (!host) return;
    host.replaceChildren();
    if (!gap) return;
    const lines = gapFillLines(gap, formatters);

    const addRow = (className, ...nodes) => {
        const row = document.createElement('div');
        row.className = className;
        for (const node of nodes) {
            if (typeof node !== 'string') { row.appendChild(node); continue; }
            // 原因文字來自後端狀態，一律當純文字寫入（textContent），不當 HTML 解析
            const span = document.createElement('span');
            span.textContent = node;
            row.appendChild(span);
        }
        host.appendChild(row);
    };
    addRow('lf-text-label', stateBadge(gap), lines.state);
    addRow('lf-text-label', lines.pending);
    addRow('lf-text-label', lines.recent);
    if (lines.heavy) addRow('lf-text-meta', lines.heavy);
}
