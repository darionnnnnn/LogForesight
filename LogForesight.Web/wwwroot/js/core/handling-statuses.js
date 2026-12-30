/** 問題處理狀態目錄：值域對齊後端 IssueHandlingStatuses.All，畫面名稱、顏色、是否結案、說明欄規則只在這裡定義一次。 */
/** 「無法處理」說明欄下面的那一行：標籤放不下這句話（會換行） */
export const ESCALATED_NOTE_HINT = '管理者會看這段決定結案或改派。';

/** 條件欄位那一格在沒有欄位可填時寫的字，不留一塊空白 */
export const NO_CONDITION_FIELDS_TEXT = '需要日期或天數的狀態，欄位會出現在這裡。';

export const HANDLING_STATUSES = [
    { value: 'open',           label: '未處理',               shortLabel: '未處理',   variant: 'danger',    closed: false, replyable: false, noteRequired: false, noteLabel: '說明（選填）' },
    { value: 'in_progress',    label: '處理中',               shortLabel: '處理中',   variant: 'primary',   closed: false, replyable: true,  noteRequired: false, noteLabel: '處理說明（選填）' },
    { value: 'observing',      label: '觀察中',               shortLabel: '觀察中',   variant: 'info',      closed: false, replyable: true,  noteRequired: false, noteLabel: '觀察備註（選填）' },
    { value: 'escalated',      label: '無法處理（上報管理者）', shortLabel: '無法處理', variant: 'warning',   closed: false, replyable: true,  noteRequired: true,  noteLabel: '無法處理原因（必填）' },
    { value: 'resolved',       label: '已處理',               shortLabel: '已處理',   variant: 'success',   closed: true,  replyable: true,  noteRequired: false, noteLabel: '處理說明（選填）' },
    { value: 'wont_fix',       label: '不處理（評估後決定）',   shortLabel: '不處理',   variant: 'secondary', closed: true,  replyable: true,  noteRequired: true,  noteLabel: '不處理原因（必填）' },
    { value: 'false_positive', label: '誤報',                 shortLabel: '誤報',     variant: 'secondary', closed: true,  replyable: true,  noteRequired: false, noteLabel: '備註（選填）' },
    { value: 'known_noise',    label: '已知雜訊',             shortLabel: '已知雜訊', variant: 'secondary', closed: true,  replyable: true,  noteRequired: false, noteLabel: '備註（選填，供日後回頭確認判斷依據）' }
];

/** 處理人可排定的預計完成日／期限最遠天數；與後端 WorkOrderReplyService.MaxDueDateDays 相同，改一邊要改另一邊 */
export const MAX_DUE_DATE_DAYS = 90;

export function statusMeta(value) { return HANDLING_STATUSES.find(s => s.value === value) ?? null; }

/**
 * 結案但沒有修好的三態（不處理、誤報、已知雜訊）：結案後同一台主機的同一個問題再出現時，
 * 預設會重新派工；處理人回覆這三態會讓該問題之後不再派給任何人，管理者代為結案可自選是否停派。
 * 與後端 DispatchContext 的停派判斷同一組狀態，改一邊要改另一邊。
 */
export function isNoFixClosure(value) { return value === 'wont_fix' || value === 'false_positive' || value === 'known_noise'; }

/** 依條件取出目錄的子集（各頁的「只列結案類」「只列可回覆的」等篩選一律走這裡，不再寫死值與名稱） */
export function statusesWhere(predicate) { return HANDLING_STATUSES.filter(predicate); }

/** 狀態徽章顏色變體（未知值退回 secondary）；各頁的狀態徽章一律走這裡，不再各自從目錄衍生 */
export function statusVariant(value) { return statusMeta(value)?.variant ?? 'secondary'; }

/** 狀態徽章資料：{ label: 簡稱, variant }；未知值回傳 null，由呼叫端決定如何呈現 */
export function statusBadgeMeta(value) {
    const meta = statusMeta(value);
    return meta ? { label: meta.shortLabel, variant: meta.variant } : null;
}

/**
 * 一張單「處理人可回覆的進行中台數」：進行中（counts.active）加上停用主機上的進行中（counts.activeOnDisabledHosts）。
 * counts.active 不含停用主機，但回覆端點與成員清單（status=active）都涵蓋它們，
 * 所以判斷「只剩一台」與回覆彈窗的台數要用這個合計，否則停用主機會被漏算而抓錯主機。
 */
export function replyableCount(counts) {
    return (counts?.active ?? 0) + (counts?.activeOnDisabledHosts ?? 0);
}
