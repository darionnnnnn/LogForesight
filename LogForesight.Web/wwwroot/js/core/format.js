/**
 * 顯示格式化的單點定義（docs/WEB-SPEC.md §8.1、§8.2 原則 3）。
 *
 * 風險等級、嚴重度、處理狀態、執行結果的顏色對應**只在這裡寫一次**：
 * 同一個顏色在圖表、徽章、卡片、時間軸中必須是同一個意義，
 * 各頁自己判斷的話遲早會出現「這頁的黃色是中風險、那頁的黃色是警告」。
 */

import { icon } from './ui.js';

/**
 * 風險類別的中文名由版面從 Core 的 IssueCategoryNames 提供；JS 不再維護翻譯副本。
 */
export const CATEGORY_NAMES = window.LF_LABELS?.categories ?? {};

/** 類別固定顯示順序（由伺服器字典順序決定） */
export const CATEGORY_ORDER = Object.keys(CATEGORY_NAMES);

/** 類別英文列舉 → 中文名，查無回原字串 */
export function categoryName(category) {
    return CATEGORY_NAMES[category] ?? category;
}

/** 風險日紀錄的日誌來源 → 中文（後端列舉 Netiq／Local／Prtg） */
export function logSourceName(value) {
    switch (value) {
        case 'Netiq': return 'NetIQ';
        case 'Local': return '本機';
        case 'Prtg': return 'PRTG';
        default: return '未知';
    }
}

/** NetIQ 取數嘗試狀態 → 中文；對照表與後端 NetiqAttemptStatus 常數同步（有守門測試） */
const NETIQ_ATTEMPT_STATUS_NAMES = {
    'running': '執行中',
    'success': '成功',
    'partial': '部分取得',
    'retained-incomplete': '部分取得，保留上次結果',
    'failed': '失敗',
    'stopped': '已停止',
    'empty-once': '查無資料待複查'
};

export function netiqAttemptStatusName(value) {
    return NETIQ_ATTEMPT_STATUS_NAMES[value] ?? '未知';
}

/** 主機日恢復原因碼的中文（健康頁與排程作業共用）；不認得的回 null，由呼叫端決定怎麼寫 */
export function recoveryReasonText(code) {
    const reasons = {
        'recovery-payload-over-limit': '內容過大',
        'recovery-payload-invalid': '內容無法解析',
        'recovery-host-id-invalid': '主機編號無效'
    };
    return Object.hasOwn(reasons, code) ? reasons[code] : null;
}

/**
 * 使用者名稱的唯一顯示格式（docs/archive/FEEDBACK-8-PLAN.md #6）：「顯示名稱(帳號)」（半形括號）。
 * 全站只要是使用者名稱欄位一律走這裡——分散各頁各自組字串遲早有一處漏改或用了全形括號。
 * 只有帳號（查無顯示名稱）→ 顯示帳號；只有顯示名稱（無帳號可比對）→ 顯示名稱本身。
 */
export function formatUserName(displayName, account) {
    if (displayName && account) return `${displayName}(${account})`;
    return displayName || account || '';
}

/** 風險等級 → 徽章 CSS class（後端回傳中文「高/中/低」） */
const RISK_CLASS = {
    '高': 'lf-badge--high',
    '中': 'lf-badge--mid',
    '低': 'lf-badge--low'
};

/**
 * 嚴重度 → 淡色徽章 variant（對應樣式表的 lf-badge--*）。
 * docs/archive/HISTORY.md #1（B1 三級化）：Critical 已收斂進 High，不再是獨立層級——
 * 原本「特別嚴重」的意義改由 elevatesBadge() 的「重大」徽章承接，不再靠嚴重度本身多分一級。
 */
const SEVERITY_VARIANT = {
    High: 'warning',
    Medium: 'info',
    Low: 'neutral'
};

/**
 * 嚴重度英文列舉 → 中文顯示名。內部值（Set、URL 參數、API 欄位、<option value>）
 * 一律維持英文；只有畫面文字改中文。不帶「風險」後綴，避免和日風險等級的
 * 「高風險/中風險/低風險」（riskBadge）字面撞在一起——兩者色系也不同。
 */
export const SEVERITY_NAMES = window.LF_LABELS?.severities ?? {};

/** 嚴重度英文列舉 → 中文名，查無回原字串 */
export function severityName(severity) {
    return SEVERITY_NAMES[severity] ?? severity;
}

/**
 * 嚴重度合法值，由重到輕（docs/archive/HISTORY.md S11）。取代 record-detail.js／
 * settings.js 各自維護的同值陣列——兩份copy遲早有一份漏改（新增嚴重度時尤其）。
 */
export const SEVERITY_ORDER = Object.keys(SEVERITY_NAMES);

/**
 * 「重大」徽章（docs/archive/HISTORY.md #1，B1 三級化）：命中規則帶
 * ElevatesDayRisk 旗標的問題——這類問題出現當天就直接判定為高風險日，是原「嚴重」等級
 * 唯一的實際作用。詳情頁重點問題列、規則維護頁、跨主機同簽章查詢三處共用同一顆徽章
 * （§8.2 顏色＋文字單一定義原則）。
 */
export function elevatesBadge() {
    const badge = statusBadge('重大', 'danger', {
        title: '命中即列為高風險日（重大）'
    });
    // 旗標外觀（保留淡底）：一般標記是圓點加文字，「重大」要被看見（DESIGN-SYSTEM §8.8）
    badge.classList.add('lf-badge--flag');
    return badge;
}

/**
 * 嚴重度欄：嚴重度徽章＋「重大」旗標（elevatesDayRisk 為真時）。問題排行、風險日詳情、
 * 規則維護頁共用同一個儲存格，「重大」徽章與 tooltip 只有 elevatesBadge() 一個出口。
 */
export function severityCell(severity, elevatesDayRisk) {
    const wrap = document.createElement('span');
    wrap.className = 'd-inline-flex align-items-center gap-1';
    wrap.appendChild(severityBadge(severity));
    if (elevatesDayRisk) wrap.appendChild(elevatesBadge());
    return wrap;
}

/**
 * 交辦單清單的嚴重度欄（我的交辦與交辦總覽共用）：有嚴重度用 severityCell（含「重大」旗標），
 * 推導不到（null 或舊回應缺欄位）顯示「—」；沒有嚴重度時不單獨標重大。
 */
export function workOrderSeverityCell(row) {
    if (!row?.severity) {
        const span = document.createElement('span');
        span.className = 'lf-text-data';
        span.textContent = '—';
        return span;
    }
    return severityCell(row.severity, Boolean(row.critical));
}

/**
 * 交辦單清單列的標記（0 或缺漏不顯示，全 0 回 null）：新 N（今天新增的主機）、退回 N（被退回的成員）、
 * 觀察到期 N（主機）；recurrence 為真時加「復發 N」。我的交辦的復發標記已在主機欄，所以預設不含；
 * 交辦總覽沒有主機欄標記，傳 `{ recurrence: true }`。
 */
export function workOrderFlagBadges(row, { recurrence = false } = {}) {
    const items = [];
    if (row?.newTodayHosts > 0) items.push([`新 ${row.newTodayHosts}`, 'info', `今天新增 ${row.newTodayHosts} 台`]);
    if (recurrence && row?.recurrenceHosts > 0) items.push([`復發 ${row.recurrenceHosts}`, 'warning', `${row.recurrenceHosts} 台是結案後又再發生的問題`]);
    if (row?.returnedMembers > 0) items.push([`退回 ${row.returnedMembers}`, 'warning', `${row.returnedMembers} 個成員被退回、處理人尚未回覆`]);
    if (row?.observationExpiredHosts > 0) items.push([`觀察到期 ${row.observationExpiredHosts}`, 'warning', `${row.observationExpiredHosts} 台觀察期已過，等待結案或再處理`]);
    if (items.length === 0) return null;
    const wrap = document.createElement('div');
    wrap.className = 'd-flex flex-wrap align-items-center gap-1 mt-1';
    for (const [text, variant, title] of items) wrap.appendChild(statusBadge(text, variant, { title }));
    return wrap;
}

/**
 * 出現密度：出現天數 ÷ 期間天數（數字＋密度條）。layout 'row' 為橫排（儀表板、靠右），
 * 'column' 為數字在上、密度條換行在下（問題排行表，欄寬不變）。
 */
export function issueDensityCell(row, { layout = 'row' } = {}) {
    const column = layout === 'column';
    const wrap = document.createElement(column ? 'div' : 'span');
    wrap.className = column
        ? 'd-inline-flex flex-column align-items-center'
        : 'd-inline-flex align-items-center gap-1 justify-content-end';

    const text = document.createElement('span');
    text.className = 'lf-mono small';
    text.textContent = `${row.activeDays}/${row.periodDays}`;
    wrap.appendChild(text);

    const ratio = row.periodDays > 0 ? row.activeDays / row.periodDays : 0;
    const bar = document.createElement('span');
    bar.className = column ? 'lf-density mt-1' : 'lf-density';
    bar.title = `期間 ${row.periodDays} 天內出現 ${row.activeDays} 天（${Math.round(ratio * 100)}%）`;
    const fill = document.createElement('span');
    fill.className = 'lf-density__fill lf-progress-fill';
    fill.style.setProperty('--lf-progress', `${Math.max(4, Math.round(ratio * 100))}%`);
    bar.appendChild(fill);
    wrap.appendChild(bar);

    return wrap;
}

/**
 * 嚴重度計數徽章（顏色＋文字，如「高 3」）：dashboard.js 的分類卡曾自己拼一份，
 * 把 Low 的底色寫成 secondary（其餘頁面都是 neutral）——同一個「低」在不同頁面
 * 因此曾經是兩種顏色。改走這裡，SEVERITY_VARIANT 單一標準不會再走樣。
 */
export function severityCountBadge(severity, count) {
    const badge = statusBadge(`${severityName(severity)} ${count}`, SEVERITY_VARIANT[severity] ?? 'neutral');
    badge.classList.add('lf-badge--level');
    return badge;
}

/**
 * 處理狀態 → { 顯示文字, 淡色徽章 variant }。對外一律三態（docs/archive/HISTORY.md #12）：
 * 後端 RecordListItemDto 的 handlingStatus 已先經 HandlingStatuses.ExternalOf 收斂
 * （不處理/誤報/已知雜訊…併入「已處理」），這裡只需覆蓋三態；未知值一律回退顯示原字串。
 * 詳細結論只在風險日詳情頁呈現（issue 層級走 IssueHandlingStatuses 的六態原樣顯示，
 * 不經過這個徽章工廠）。
 */
const HANDLING_STATUS = {
    open: { text: '未處理', variant: 'danger' },
    in_progress: { text: '處理中', variant: 'primary' },
    resolved: { text: '已處理', variant: 'success' }
};

/**
 * 同一主機日連續幾次 AI 回覆格式異常後放棄補跑。與後端 AiDegradation.MaxAttempts 同值，
 * 由 AiStateUiTests 比對兩邊，改一邊忘了另一邊會紅。
 */
export const AI_DEGRADED_MAX_ATTEMPTS = 3;

/**
 * AI 狀態代碼（後端 HostDayAiStatus）→ 短詞、徽章字、徽章說明。全站唯一一張表。
 * attempts 是回覆格式異常的次數。
 */
const AI_STATE_TEXT = {
    retry: attempts => ({
        short: `待補（第 ${attempts} 次格式異常）`,
        badge: `AI 待補（第 ${attempts} 次格式異常）`,
        latestBadge: 'AI 待補',
        hint: `AI 回覆的格式不合格，目前顯示的是規則判定的結論；系統會在下一次 AI 排程自動再試，連續 ${AI_DEGRADED_MAX_ATTEMPTS} 次不合格就會放棄。`
    }),
    pending: () => ({
        short: '待補',
        badge: 'AI 待補',
        hint: '統計已完成，AI 摘要還沒產生。一直沒有補上時，請管理員看「排程作業」的 AI 卡'
    }),
    abandoned: () => ({
        short: `已放棄（連續 ${AI_DEGRADED_MAX_ATTEMPTS} 次格式異常）`,
        badge: 'AI 已放棄（格式異常）',
        latestBadge: 'AI 已放棄',
        hint: `AI 連續 ${AI_DEGRADED_MAX_ATTEMPTS} 次回覆格式不合格，已不再自動補跑；規則判定的結論與處置建議照常可用。想再試一次，可到排程作業頁選「重新分析」類的執行模式。`
    }),
    // 清單欄位窄，完成的日子只寫「AI」
    done: () => ({ short: '完成', badge: 'AI 摘要', hint: null, listBadge: 'AI', listHint: 'AI 產出摘要' }),
    'not-needed': () => ({ short: '不需要（當天低風險，不送 AI）', badge: '低風險，不需 AI', hint: '當天低風險，直接用規則判斷' }),
    none: () => ({
        short: '沒有摘要（分析當時沒有設定 AI，或詳細資料已清除）',
        badge: '沒有 AI 摘要',
        hint: '分析當時沒有設定 AI（統計模式），或詳細資料已清除'
    })
};

/** 不認得的代碼回 null，由呼叫端決定怎麼寫 */
export function aiStateText(code, attempts = 0) {
    return Object.hasOwn(AI_STATE_TEXT, code) ? AI_STATE_TEXT[code](Number(attempts) || 0) : null;
}

/**
 * 泛用淡色徽章工廠（§8.2「顏色＋文字」）——各頁面自訂狀態徽章（啟用/停用/IP衝突…）
 * 統一走這裡，不手寫 Bootstrap 的實心徽章類別（DESIGN-SYSTEM §8.8，守門測試禁止）。variant 對應樣式表的 lf-badge--*：
 * success | danger | warning | info | primary | neutral | dark。
 * icon（選填）為 sprite symbol id，會以 SVG 前置於文字（取代原本用 emoji 當圖示的做法）。
 */

/** 紀錄的 AI 狀態文字；狀態只由後端的 aiState 決定，不認得回 null */
export function aiStateOf(record) {
    return aiStateText(record?.aiState, record?.aiDegradedAttempts);
}

/** 這一天沒有 AI 寫的摘要，畫面上的文字出自規則 */
export function hasNoAiSummary(code) {
    return code === 'not-needed' || code === 'none';
}

const AI_STATE_VARIANT = { retry: 'warning', pending: 'info', abandoned: 'danger', done: 'secondary', 'not-needed': 'secondary', none: 'secondary' };

/**
 * 每一處放哪些狀態的徽章：list＝問題查詢清單、detail＝風險日詳情、latest＝主機彙總與儀表板的「最新狀況」。
 * 詳情的 done 不在這裡：「AI 摘要」徽章跟著白話總覽的結論列放。
 */
const AI_BADGE_STATES = {
    list: ['done', 'pending', 'retry', 'abandoned'],
    detail: ['pending', 'retry', 'abandoned', 'not-needed', 'none'],
    latest: ['pending', 'retry', 'abandoned']
};

/** AI 狀態徽章；這一處不放時回 null。文字一律 textContent */
export function aiStateBadge(record, place, extraClass = '') {
    const code = record?.aiState;
    if (!AI_BADGE_STATES[place].includes(code)) return null;

    const state = aiStateOf(record);
    const badge = document.createElement('span');
    badge.className = `lf-badge lf-badge--${AI_STATE_VARIANT[code]}${extraClass ? ` ${extraClass}` : ''}`;
    // 清單與「最新狀況」欄位窄，有短版的用短版；完整說明在 title
    badge.textContent = (place === 'list' && state.listBadge) || (place === 'latest' && state.latestBadge) || state.badge;
    badge.title = (place === 'list' && state.listHint) || state.hint;
    return badge;
}

/** 主機彙總與儀表板的「最新狀況」一格：最新一天 AI 待補或已放棄時文字前加徽章，其他只回文字 */
export function latestStatusCell(host, text) {
    const badge = aiStateBadge({ aiState: host.aiState, aiDegradedAttempts: host.latestAiDegradedAttempts }, 'latest', 'me-1');
    if (!badge) return text;
    const wrap = document.createElement('span');
    wrap.appendChild(badge);
    wrap.appendChild(document.createTextNode(text));
    return wrap;
}

const WORK_ORDER_CLOSED_REASON_TEXT = {
    all_closed: '成員全部結案',
    moved: '已併入或改派到另一張單',
    cancelled: '已取消交辦',
    admin_closed: '管理者代為結案',
    empty_dispatch: '派工時該問題已由其他交辦處理，未納入成員'
};

/** 交辦單結案原因代碼 → 中文（總覽與詳情頁的「已結案」徽章提示共用）；不認得的代碼原樣顯示 */
export function workOrderClosedReasonText(code) {
    if (!code) return '';
    return WORK_ORDER_CLOSED_REASON_TEXT[code] ?? code;
}

export function statusBadge(text, variant = 'neutral', { title, icon: iconName } = {}) {
    const span = document.createElement('span');
    span.className = `lf-badge lf-badge--${variant}`;
    if (iconName) span.appendChild(icon(iconName));
    const label = document.createElement('span');
    label.textContent = text;
    span.appendChild(label);
    if (title) span.title = title;
    return span;
}

/**
 * 風險等級徽章元素。title（選填，docs/archive/HISTORY.md #11）：日風險等級的判定依據，
 * 解釋「為什麼是這個風險等級」——日風險等級與問題嚴重度是刻意分開的兩套層級，
 * 高風險日不保證看得到高嚴重度問題（見 record-detail.js renderHeader）。
 */
export function riskBadge(riskLevel, { title } = {}) {
    const span = document.createElement('span');
    span.className = `lf-badge lf-badge--level ${RISK_CLASS[riskLevel] ?? 'lf-badge--low'}`;
    span.textContent = `${riskLevel}風險`;
    if (title) span.title = title;
    return span;
}

/** 嚴重度徽章元素（title 附英文原值，方便與規則設定頁等處的英文值對照） */
export function severityBadge(severity) {
    const badge = statusBadge(severityName(severity), SEVERITY_VARIANT[severity] ?? 'neutral', {
        title: `嚴重度：${severity}`
    });
    badge.classList.add('lf-badge--level');
    return badge;
}

/** 處理狀態徽章元素 */
export function handlingBadge(status) {
    const meta = HANDLING_STATUS[status] ?? { text: status ?? '未處理', variant: 'neutral' };
    return statusBadge(meta.text, meta.variant);
}

/** yyyy-MM-dd（不做隱式時區轉換：後端給的就是主機當地日期） */
export function formatDate(value) {
    if (!value) return '';
    return String(value).slice(0, 10);
}

/** yyyy-MM-dd HH:mm */
export function formatDateTime(value) {
    if (!value) return '';
    const date = new Date(value);
    if (Number.isNaN(date.getTime())) return String(value);

    const pad = n => String(n).padStart(2, '0');
    return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())} ` +
           `${pad(date.getHours())}:${pad(date.getMinutes())}`;
}

/** HH:mm:ss（24 小時制，本地時間）；無法解析回空字串。供「計算完成時間」之類只需要時分秒的顯示 */
export function formatTime(value) {
    if (!value) return '';
    const date = new Date(value);
    if (Number.isNaN(date.getTime())) return '';

    const pad = n => String(n).padStart(2, '0');
    return `${pad(date.getHours())}:${pad(date.getMinutes())}:${pad(date.getSeconds())}`;
}

/**
 * 本地日期字串 yyyy-MM-dd（docs/archive/HISTORY.md S12）。
 * **不可用 `date.toISOString().slice(0, 10)`**——那取的是 UTC 日期，在台灣（UTC+8）
 * 凌晨 0~8 點呼叫會少算一天；reports.js 曾經這樣寫，是這個共用函式要修掉的原始 bug。
 */
export function toLocalDateString(date) {
    const pad = n => String(n).padStart(2, '0');
    return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}`;
}

/** 今天的本地日期字串，等同 toLocalDateString(new Date())。到期日／逾期判斷等「真實時鐘」情境用這個。 */
export function todayLocal() {
    return toLocalDateString(new Date());
}

/** 今天起第 N 天的本地日期字串（快捷「3／7／14 日」與觀察天數換算共用，不各頁自己加天數） */
export function dateAfterDays(days) {
    const target = new Date();
    target.setDate(target.getDate() + days);
    return toLocalDateString(target);
}

/**
 * 分析資料涵蓋的最後一天＝昨天（回饋十九輪批次C）：分析永遠只產到昨天
 * （後端 AnalysisOrchestrator 固定分析 yesterday），期間篩選的預設終點與快捷範圍
 * 錨在這一天，不是 todayLocal()——錨在今天會讓查詢區間的最後一天必然沒有資料。
 * 到期日／逾期判斷等「真實時鐘」情境不要用這個，繼續用 todayLocal()。
 */
export function analysisAnchorLocal() {
    const d = new Date();
    d.setDate(d.getDate() - 1);
    return toLocalDateString(d);
}

/** 千分位數字 */
export function formatNumber(value) {
    if (value === null || value === undefined) return '';
    return Number(value).toLocaleString('zh-TW');
}

/**
 * 交辦單的台數口徑（交辦單頁單頭、我的交辦清單列、交辦總覽清單列共用這一支）：
 * 「台」是不重複主機數，「件」是成員（主機×問題）數——同一台主機結案後再發生會是新的一件，所以件數會大於台數。
 * 累計台數與件數都等於進行中台數時只寫進行中，任一個不同才補「累計」那一段。
 * @param {{activeHosts?: number, totalHosts?: number, counts?: {total?: number}}} row 單頭或清單列
 */
export function hostCountText(row) {
    const active = row?.activeHosts ?? 0;
    const total = row?.totalHosts ?? active;
    const members = row?.counts?.total ?? 0;
    const current = `進行中 ${active} 台`;
    return total === active && members === active ? current : `${current}；累計 ${total} 台、${members} 件`;
}

/** 回覆對象的台數與件數：「台」是不重複主機、「件」是一台主機的一個問題；兩者相同時只寫台 */
export function scopeCountText(hosts, cases) {
    return hosts === cases ? `${hosts} 台` : `${hosts} 台、${cases} 件`;
}

/** 已執行時長「分:秒」（例如 12:05；超過一小時分鐘數照累加）。負值視為 0 */
export function formatElapsed(ms) {
    const totalSeconds = Math.max(0, Math.floor((Number(ms) || 0) / 1000));
    const minutes = Math.floor(totalSeconds / 60);
    const seconds = String(totalSeconds % 60).padStart(2, '0');
    return `${minutes}:${seconds}`;
}

const PRTG_FRESHNESS_LABEL = {
    devices: '裝置',
    sensors: '感測器',
    state_changes: '狀態變更',
    snapshot: '即時快照',
    values: '歷史數值'
};

/** PRTG 擷取紀錄的類別中文名（鏡像頁「擷取紀錄」與系統健康頁共用）；未知類別原樣顯示 */
export function prtgFreshnessLabel(category) {
    return PRTG_FRESHNESS_LABEL[category] ?? category;
}

/** 執行中狀態的「（已執行 分:秒）」附註；沒有開始時間時回空字串（回填與探測狀態共用） */
export function elapsedSinceText(startedAt) {
    if (!startedAt) return '';
    return `（已執行 ${formatElapsed(Date.now() - new Date(startedAt).getTime())}）`;
}

/** 與基準比較的倍數徽章；沒有基準或倍數時回 null */
export function issueBaselineBadge(group) {
    const multiplier = group.baselineDeviationMultiplier;
    if (group.baselineOccurrenceDays < 3 || group.baselineMedianHostCount == null || multiplier == null) return null;
    const m = multiplier.toFixed(1);
    const tooltip = `基準倍數（最近出現主機數 ÷ 過去 30 天基準中位數）：大於 1 表示影響擴大（≥2 為異常擴散）；小於 1（如 ×${m}）表示影響台數低於平時基準，情況正在收斂。`;

    let badge;
    if (multiplier >= 2) {
        badge = statusBadge(`×${m} 擴散`, 'danger', { title: tooltip });
    } else if (multiplier >= 1) {
        badge = statusBadge(`×${m} 正常`, 'neutral', { title: tooltip });
    } else {
        // 收斂用 success 而非 neutral：neutral/secondary/light 三個變體樣式相同，
        // 都用 neutral 的話「正常」與「收斂」在畫面上長得一模一樣，等於沒有區分。
        // 影響台數低於基準本來就是好消息，淡綠底語意也對
        badge = statusBadge(`×${m} 收斂`, 'success', { title: tooltip });
    }
    return badge;
}

/**
 * 基準比較的單行文字：問題查詢展開列與儀表板提示用這一份，問題 CSV 由 ReportCsv.BaselineText 產生，
 * 措辭與四捨五入相同（共用案例 JsBehavior/baseline-text-cases.json）。
 * 過去 30 天出現不足 3 天視為新問題，沒有「平常長什麼樣」可比。
 */
export function issueBaselineText(issue) {
    if (issue.baselineOccurrenceDays < 3 || issue.baselineMedianHostCount == null) {
        return '新問題，無基準';
    }

    const median = Number.isInteger(issue.baselineMedianHostCount)
        ? String(issue.baselineMedianHostCount)
        : issue.baselineMedianHostCount.toFixed(1);
    const multiplier = issue.baselineDeviationMultiplier;

    let multiplierText = '';
    if (multiplier != null) {
        const m = multiplier.toFixed(1);
        if (multiplier >= 2) {
            multiplierText = `（×${m} 擴散）`;
        } else if (multiplier < 1) {
            multiplierText = `（×${m} 收斂）`;
        } else {
            multiplierText = `（×${m}）`;
        }
    }

    return `基準 ${median} 台/日 → ${issue.baselineLatestHostCount} 台` + multiplierText;
}

/** 問題欄：粗體問題標籤＋灰字白話說明（處理人頁與交辦單頁的表格共用） */
export function renderIssueCell(issueLabelText, plainExplanationText) {
    const wrap = document.createElement('div');
    const main = document.createElement('div');
    main.className = 'fw-bold';
    main.textContent = issueLabelText || '';
    wrap.appendChild(main);

    if (plainExplanationText) {
        const sub = document.createElement('div');
        sub.className = 'lf-text-meta';
        sub.textContent = plainExplanationText;
        wrap.appendChild(sub);
    }
    return wrap;
}

/** 日層級／案件項目的狀態文字：逾期時紅字（優先用推導後的狀態文字） */
export function statusText(item) {
    const span = document.createElement('span');
    span.textContent = item.derivedStatusText ?? item.statusText;
    if (item.isOverdue) span.className = 'lf-text-alert';
    return span;
}

/** 預計完成日欄：逾期時紅字並加「逾期」前綴；沒有日期回空字串 */
export function dueCell(item) {
    if (!item.dueDate) return '';
    const span = document.createElement('span');
    span.className = item.isOverdue ? 'lf-text-alert' : '';
    span.textContent = item.isOverdue ? `逾期 ${item.dueDate}` : item.dueDate;
    return span;
}

/** 交辦單來源代碼 → 中文 */
export const ORIGIN_LABELS = {
    manual: '人工交辦',
    owner_rule: '負責人規則',
    auto_dispatch: '自動派工',
    backfill: '系統整併',
    day_assign: '詳情頁指派'
};

/** 交辦單來源徽章；不認得的代碼原樣顯示，空值顯示「未知」 */
export function originBadge(origin) {
    return statusBadge(ORIGIN_LABELS[origin] || origin || '未知', 'neutral');
}
