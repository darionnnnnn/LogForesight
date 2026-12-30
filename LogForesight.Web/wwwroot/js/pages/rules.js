/**
 * 規則維護（docs/WEB-SPEC.md §9.7）。
 *
 * 四層保護在 UI 上的體現：
 *   - builtin 不顯示刪除鈕（只能停用）
 *   - builtin 被改過時顯示「已修改」徽章與「回復預設」鈕
 *   - 儲存前先跑後端驗證，不合格不寫入
 */

import { api } from '../core/api.js';
import { readNumberField, readNumberFields } from '../core/number-field.js';
import { prtgCategoryLabel } from '../core/prtg-sensor-categories.js';
import { renderAlertToolsTable } from '../core/alert-tools-table.js';
import {
    renderTable, renderLoading, renderSpinner, guardLoad, toast, confirmAction, withBusy, button, bindTabs, renderChips, renderPageHeader,
    renderPagination, sortRows, loadPageSize, savePageSize, searchableHostSelect
} from '../core/ui.js';
import { conflictNotice } from '../core/conflict-notice.js';
import { statusNote, roleText } from '../core/elements.js';
import { moreMenu } from '../core/row-menu.js';
import { categoryName, severityBadge, elevatesBadge, statusBadge, formatDate, formatDateTime, severityName, toLocalDateString as dateText, CATEGORY_NAMES, SEVERITY_ORDER, severityCell } from '../core/format.js';
import { createSeqGuard } from '../core/async-guards.js';
import { reveal, scrollToElement, swap } from '../core/motion.js';
import { submitSuppression, findActive, existingSuppressionText } from '../core/suppression-post.js';
import { clearModalGuard, holdOpening, reportSaveFailure } from '../core/modal-guard.js';
import { attachRuleDraft } from './rule-draft.js';

// chip 篩選狀態（§5.1 D-2）：狀態/來源/抑制/重大為單選（含「全部」＝空字串），嚴重度/類別為多選（空集合＝不限）
const chipFilters = {
    status: '',
    origin: '',
    suppression: '',
    elevates: '',
    severities: new Set(),
    categories: new Set()
};

// docs/LINUX-RULES.md §5.1：Windows規則／Linux規則兩個 tab 共用同一套清單/篩選/排序，
// 只差 Platform 過濾——currentPlatform 由 tab 上的 data-platform 決定，不是獨立的分頁狀態。
let currentPlatform = 'windows';
let suppressionPlatform = '';   // 告警抑制分頁的平台篩選；空字串＝全部
let suppressionTargetType = ''; // 告警抑制分頁的目標型別篩選（回饋十五輪 A-6）；空字串＝全部

// 表頭點擊排序（取代原本的獨立排序下拉）＋本地分頁
// 預設排序＝比對順序（回饋十五輪 B-1）：FindRule／FindLinuxRule 依清單順序取第一個命中，
// 這是使用者最需要先看到的排序，其他欄位排序只是查找輔助
let ruleSort = { key: 'matchOrder', dir: 'asc' };
let rulePage = 1;
let rulePageSize = loadPageSize('rules');
let suppressionSort = { key: 'targetLabel', dir: 'asc' };
let suppressionPage = 1;
let suppressionPageSize = loadPageSize('suppressions');

const ruleModalElement = document.getElementById('rule-modal');
const ruleModal = new bootstrap.Modal(ruleModalElement);
const ruleConflictBox = document.getElementById('rule-conflict');
const restoreModal = new bootstrap.Modal(document.getElementById('restore-modal'));
const suppressModal = new bootstrap.Modal(document.getElementById('suppress-modal'));

let rules = [];
let rulesLoaded = false;   // 載入中或載入失敗：搜尋、篩選與切換平台都先不畫清單
let ruleIdFollowsFields = false;   // 新增規則且 Id 未被手動改過
let suppressions = [];
let editingRule = null;
let templateSourceRuleId = null; // 以此為範本建立時的來源規則 Id（回饋十五輪 R4）；非範本模式為 null
let restoringRuleId = null;
let suppressingRuleId = null;
let hostSelectWidget = null; // 抑制 modal 的主機搜尋型選取器（回饋十五輪 B-2），延遲建立、開 modal 時掛載
let groupOptions = null;  // 抑制 modal 的主機群組下拉候選（範圍選 Group 時用），null = 尚未載入

const kbCollapse = new bootstrap.Collapse(document.getElementById('rule-kb'), { toggle: false });

// 頁首：規則維護說明（原 .lf-hint）；本頁的「新增規則」在規則清單工具列內，不屬頁首
renderPageHeader(document.getElementById('page-header'), {
    subtitle: '規則決定事件怎麼分類、算多嚴重；儲存前會自動驗證。',
    help: {
        title: '關於規則維護',
        content: '儲存前會自動執行驗證（欄位合格、Id 重複、規則遮蔽），不合格不會寫入。停用規則只關掉「規則命中的分類與知識庫」，趨勢層與關聯層對同一事件的偵測不受影響。規則由上而下依「順序」欄比對，第一條命中者生效；新規則一律加在清單最後，本頁不支援調整順序。'
    }
});

// Windows／Linux／PRTG 規則三個頁籤共用 data-tab="rules"（同一個 data-panel）：
// bindTabs 負責切換與鍵盤操作；平台由頁籤按鈕的 data-platform 帶出，點擊與方向鍵切換都經 onChange。
// 刻意不開 hash 同步：三個平台頁籤共用 data-tab="rules"，hash 只能寫成 #rules、表達不出平台，
// 重新整理或 hashchange 會一律退回 Windows 頁籤（TabHashUiTests 守門）。
bindTabs(document.getElementById('rule-tabs'), {
    onChange: (_name, btn) => {
        const platform = btn.dataset.platform;
        if (!platform || platform === currentPlatform) return;
        currentPlatform = platform;
        updateSearchPlaceholder();
        rulePage = 1;
        renderRules();
    }
});

const ruleList = document.getElementById('rule-list');
const suppressionList = document.getElementById('suppression-list');

/** 初次載入與存檔後的重新載入都經這裡：失敗時「規則」與「告警抑制」兩邊都看得到說明與「重試」 */
const reload = () => guardLoad([ruleList, suppressionList,
    ...['rule-count', 'rule-pager', 'suppression-pager'].map(id => document.getElementById(id))], load);

async function load() {
    // 套用內建規則升級後的驗證警告只在「那一次套用」有意義：規則清單重新載入（儲存、刪除…）就清掉，不整頁常駐
    clearRuleImportWarnings();
    rulesLoaded = false;
    // 重新載入時留著舊清單：換成幾列的載入中，長清單會縮短、捲動位置跟著跑掉
    renderLoading(suppressionList, 3, { refresh: true });
    renderLoading(ruleList, 8, { refresh: true });

    [rules, suppressions] = await Promise.all([
        api.get('/api/rules'),
        api.get('/api/rules/suppressions')
    ]);
    rulesLoaded = true;

    renderRules();
    renderSuppressions();
    openPendingRuleFromUrl();
}

/**
 * 交辦單頁與問題查詢的「調整這條規則」帶 ?ruleId= 過來：第一次載入完成後切到該規則的平台頁籤、
 * 把搜尋欄定位到它並直接開編輯（只做一次，之後儲存、刪除的重新載入不會再開）。
 * 找不到（已被刪除）就明說，不留一個沒反應的頁面。
 */
let pendingRuleId = new URLSearchParams(location.search).get('ruleId');
function openPendingRuleFromUrl() {
    if (!pendingRuleId) return;
    const ruleId = pendingRuleId;
    pendingRuleId = null;
    const rule = rules.find(r => r.id === ruleId);
    if (!rule) {
        toast(`找不到規則「${ruleId}」，可能已被刪除。`, 'warning');
        return;
    }
    if (rule.platform !== currentPlatform) {
        document.querySelector(`#rule-tabs [data-platform="${rule.platform}"]`)?.click();
    }
    document.getElementById('rule-search').value = rule.id;
    rulePage = 1;
    renderRules();
    openRuleModal(rule);
}

/**
 * 篩選 toolbar（§5.1 D-2）：狀態/來源/抑制單選 chip，嚴重度/類別多選 chip，取代舊版單一下拉——
 * 舊版下拉一次只能選一種條件（例如「已修改」跟「自訂規則」不能同時看），chip 各自獨立可疊加。
 */
function setupToolbar() {
    renderChips(document.getElementById('rule-status-chips'), {
        items: [
            { value: '', label: '全部' },
            { value: 'enabled', label: '已啟用' },
            { value: 'disabled', label: '已停用' },
            { value: 'modified', label: '已修改' }
        ],
        attr: 'status',
        activeValues: [chipFilters.status],
        multi: false,
        onToggle: value => { chipFilters.status = value; rulePage = 1; renderRules(); }
    });

    renderChips(document.getElementById('rule-origin-chips'), {
        items: [
            { value: '', label: '全部' },
            { value: 'builtin', label: '內建' },
            { value: 'custom', label: '自訂' }
        ],
        attr: 'origin',
        activeValues: [chipFilters.origin],
        multi: false,
        onToggle: value => { chipFilters.origin = value; rulePage = 1; renderRules(); }
    });

    renderChips(document.getElementById('rule-suppression-chips'), {
        items: [
            { value: '', label: '全部' },
            { value: 'suppressed', label: '已抑制' },
            { value: 'none', label: '未抑制' }
        ],
        attr: 'suppression',
        activeValues: [chipFilters.suppression],
        multi: false,
        onToggle: value => { chipFilters.suppression = value; rulePage = 1; renderRules(); }
    });

    renderChips(document.getElementById('rule-severity-chips'), {
        items: SEVERITY_ORDER.map(s => ({ value: s, label: severityName(s) })),
        attr: 'severity',
        activeValues: [...chipFilters.severities],
        multi: true,
        onToggle: (value, active) => {
            if (active) chipFilters.severities.add(value); else chipFilters.severities.delete(value);
            rulePage = 1;
            renderRules();
        }
    });

    renderChips(document.getElementById('rule-category-chips'), {
        items: Object.entries(CATEGORY_NAMES).map(([value, label]) => ({ value, label })),
        attr: 'category',
        activeValues: [...chipFilters.categories],
        multi: true,
        onToggle: (value, active) => {
            if (active) chipFilters.categories.add(value); else chipFilters.categories.delete(value);
            rulePage = 1;
            renderRules();
        }
    });

    // docs/archive/HISTORY.md #1：「重大」快篩——命中即列為高風險日的規則
    renderChips(document.getElementById('rule-elevates-chips'), {
        items: [
            { value: '', label: '全部' },
            { value: 'yes', label: '重大' },
            { value: 'no', label: '一般' }
        ],
        attr: 'elevates',
        activeValues: [chipFilters.elevates],
        multi: false,
        onToggle: value => { chipFilters.elevates = value; rulePage = 1; renderRules(); }
    });

    renderChips(document.getElementById('suppression-platform-chips'), {
        items: [
            { value: '', label: '全部' },
            { value: 'windows', label: 'Windows' },
            { value: 'linux', label: 'Linux' },
            { value: 'prtg', label: 'PRTG' }
        ],
        attr: 'suppressionPlatform',
        activeValues: [suppressionPlatform],
        multi: false,
        onToggle: value => { suppressionPlatform = value; suppressionPage = 1; renderSuppressions(); }
    });

    // 目標型別篩選（回饋十五輪 A-6）：抑制目標從「只有規則」擴為四型後，清單一多就很難找到
    // 特定型別的抑制設定——沿用平台篩選同一套 chip 元件與互動慣例。
    renderChips(document.getElementById('suppression-target-type-chips'), {
        items: [
            { value: '', label: '全部' },
            { value: 'Rule', label: '規則' },
            { value: 'Signature', label: '簽章' },
            { value: 'Correlation', label: '關聯模式' },
            { value: 'Volume', label: '總量' }
        ],
        attr: 'suppressionTargetType',
        activeValues: [suppressionTargetType],
        multi: false,
        onToggle: value => { suppressionTargetType = value; suppressionPage = 1; renderSuppressions(); }
    });
}

/** 搜尋框 placeholder 依平台調整（docs/LINUX-RULES.md §5.1）：Windows 找來源/Event ID，Linux 找 program/訊息，PRTG 找代碼/說明 */
function updateSearchPlaceholder() {
    if (currentPlatform === 'linux') {
        document.getElementById('rule-search').placeholder = '搜尋 program、訊息關鍵字、說明';
    } else if (currentPlatform === 'prtg') {
        document.getElementById('rule-search').placeholder = '搜尋規則代碼、說明';
    } else {
        document.getElementById('rule-search').placeholder = '搜尋來源、Event ID、說明';
    }
}

const RULE_COLUMNS = [
    {
        title: '順序', className: 'text-end', sortKey: 'matchOrder',
        sortValue: r => r.matchOrder, render: r => roleText('lf-text-data', String(r.matchOrder))
    },
    { title: '規則', sortKey: 'id', sortValue: r => r.id, render: r => ruleCell(r) },
    { title: '比對', className: 'lf-minw-sm lf-break-anywhere', render: r => matchCell(r) },
    {
        title: '類別', className: 'lf-col-nowrap', sortKey: 'category', sortValue: r => categoryName(r.category),
        render: r => roleText('lf-text-meta', categoryName(r.category))
    },
    {
        title: '嚴重度', sortKey: 'severity', sortDefaultDir: 'asc',
        sortValue: r => SEVERITY_ORDER.indexOf(r.severity), render: r => severityCell(r.severity, r.elevatesDayRisk)
    },
    {
        title: '門檻', className: 'text-end', sortKey: 'threshold', sortDefaultDir: 'desc',
        sortValue: r => r.platform === 'prtg'
            ? (r.prtgRuleCode === 'disk_free_trend'
                ? (r.prtgDiskTrendThresholds?.lowWaterPercent ?? 0)
                : (r.prtgRuleCode === 'memory_used_trend' || r.prtgRuleCode === 'cpu_load_trend' || r.prtgRuleCode === 'ping_latency_trend'
                    ? (r.prtgTrendThresholds?.targetValue ?? 0)
                    : (r.prtgRuleCode?.startsWith('resource_') ? 90 : r.prtgThreshold)))
            : r.countThreshold,
        render: r => r.platform === 'prtg'
            ? (r.prtgRuleCode === 'disk_free_trend'
                ? `低水位 ${r.prtgDiskTrendThresholds?.lowWaterPercent ?? '—'}%`
                : (r.prtgRuleCode === 'memory_used_trend' || r.prtgRuleCode === 'cpu_load_trend'
                    ? `目標 ${r.prtgTrendThresholds?.targetValue ?? '—'}%`
                    : (r.prtgRuleCode === 'ping_latency_trend'
                        ? `目標 ${r.prtgTrendThresholds?.targetValue ?? '—'}ms`
                        : (r.prtgRuleCode === 'silent' ? '-' : r.prtgRuleCode?.startsWith('resource_') ? '可信完成小時規則' : `${r.prtgThreshold} ${r.prtgRuleCode === 'flapping' ? '次' : '分'}${prtgSensorCategorySuffix(r)}`))))
            : String(r.countThreshold)
    },
    { title: '狀態', render: r => statusCell(r) },
    { title: '', className: 'text-end', render: r => actionsCell(r) }
];

function renderRules() {
    if (!rulesLoaded) return;   // 留著載入中或「重試」，不能說成「沒有符合條件的規則」，也不畫存檔前的清單
    const keyword = document.getElementById('rule-search').value.trim().toLowerCase();

    let filtered = rules.filter(r => r.platform === currentPlatform);
    if (keyword) {
        filtered = filtered.filter(r =>
            r.id.toLowerCase().includes(keyword) ||
            r.description.toLowerCase().includes(keyword) ||
            (r.platform === 'linux'
                ? r.programPattern.toLowerCase().includes(keyword) ||
                  r.eventNamePattern.toLowerCase().includes(keyword) ||
                  r.messagePatterns.some(p => p.toLowerCase().includes(keyword))
                : r.platform === 'prtg'
                    ? (r.prtgRuleCode && r.prtgRuleCode.toLowerCase().includes(keyword))
                    : r.sourcePattern.toLowerCase().includes(keyword) ||
                      r.eventIds.some(id => String(id).includes(keyword))));
    }

    if (chipFilters.status === 'enabled') filtered = filtered.filter(r => r.enabled);
    if (chipFilters.status === 'disabled') filtered = filtered.filter(r => !r.enabled);
    if (chipFilters.status === 'modified') filtered = filtered.filter(r => r.isModified);

    if (chipFilters.origin === 'builtin') filtered = filtered.filter(r => r.origin !== 'custom');
    if (chipFilters.origin === 'custom') filtered = filtered.filter(r => r.origin === 'custom');

    if (chipFilters.suppression === 'suppressed') filtered = filtered.filter(r => !!r.suppression);
    if (chipFilters.suppression === 'none') filtered = filtered.filter(r => !r.suppression);

    if (chipFilters.severities.size > 0) filtered = filtered.filter(r => chipFilters.severities.has(r.severity));
    if (chipFilters.categories.size > 0) filtered = filtered.filter(r => chipFilters.categories.has(r.category));
    if (chipFilters.elevates === 'yes') filtered = filtered.filter(r => r.elevatesDayRisk);
    if (chipFilters.elevates === 'no') filtered = filtered.filter(r => !r.elevatesDayRisk);

    filtered = sortRows(filtered, RULE_COLUMNS, ruleSort);

    document.getElementById('rule-count').textContent = `共 ${filtered.length} 條`;
    // 排序改到非「順序」欄時提醒：畫面上看到的列序不等於實際比對序位（回饋十五輪 B-1）
    document.getElementById('rule-sort-hint').classList.toggle('d-none', ruleSort.key === 'matchOrder');

    const totalPages = Math.max(1, Math.ceil(filtered.length / rulePageSize));
    if (rulePage > totalPages) rulePage = totalPages;
    const pageRows = filtered.slice((rulePage - 1) * rulePageSize, rulePage * rulePageSize);

    renderTable(ruleList, {
        columns: RULE_COLUMNS,
        stickyLastColumn: true,   // 停用、抑制都收在「更多」裡，窄畫面也要一直看得到
        rows: pageRows,
        sort: ruleSort,
        onSort: (key, dir) => {
            ruleSort = { key, dir };
            rulePage = 1;
            renderRules();
        },
        empty: { title: '沒有符合條件的規則', hint: '請調整搜尋或篩選條件。' }
    });

    renderPagination(document.getElementById('rule-pager'), {
        page: rulePage,
        totalPages: filtered.length ? totalPages : 0,
        onPage: p => { rulePage = p; renderRules(); },
        pageSize: rulePageSize,
        onPageSize: size => {
            rulePageSize = size;
            savePageSize('rules', size);
            rulePage = 1;
            renderRules();
        }
    });
}

function ruleCell(rule) {
    const wrap = document.createElement('div');

    const id = document.createElement('div');
    id.className = 'lf-text-data';
    id.textContent = rule.id;
    wrap.appendChild(id);

    const desc = document.createElement('div');
    desc.className = 'lf-text-title';
    desc.textContent = rule.description;
    wrap.appendChild(desc);

    return wrap;
}

function prtgSensorCategorySuffix(rule) {
    const category = rule.prtgSensorCategory;
    if (!category) return '';
    return `（${prtgCategoryLabel(category)}）`;
}

// 三條趨勢規則新建時的暫定門檻（與 Core PrtgTrendThresholds.*Provisional 相同）
const VALUE_TREND_DEFAULTS = {
    memory_used_trend: { windowDays: 35, minimumValidDays: 28, minimumSlopePerDay: 0.3, minimumWorseningDayRatio: 0.70, targetValue: 90, horizonDays: 7, recentDays: 7, baselineMultiplier: 1 },
    cpu_load_trend: { windowDays: 35, minimumValidDays: 28, minimumSlopePerDay: 0.3, minimumWorseningDayRatio: 0.70, targetValue: 70, horizonDays: 7, recentDays: 7, baselineMultiplier: 1 },
    ping_latency_trend: { windowDays: 35, minimumValidDays: 28, minimumSlopePerDay: 0, minimumWorseningDayRatio: 0.60, targetValue: 50, horizonDays: 7, recentDays: 7, baselineMultiplier: 1.5 }
};

function fillValueTrendFields(t) {
    document.getElementById('rule-prtg-vtrend-window').value = t.windowDays;
    document.getElementById('rule-prtg-vtrend-min-days').value = t.minimumValidDays;
    document.getElementById('rule-prtg-vtrend-slope').value = t.minimumSlopePerDay;
    document.getElementById('rule-prtg-vtrend-ratio').value = Math.round(t.minimumWorseningDayRatio * 100);
    document.getElementById('rule-prtg-vtrend-target').value = t.targetValue;
    document.getElementById('rule-prtg-vtrend-horizon').value = t.horizonDays;
    document.getElementById('rule-prtg-vtrend-recent').value = t.recentDays;
    document.getElementById('rule-prtg-vtrend-multiplier').value = t.baselineMultiplier;
}

function isTrendRuleCode(code) {
    return code === 'memory_used_trend' || code === 'cpu_load_trend' || code === 'ping_latency_trend';
}
function isAnyTrendRuleCode(code) {
    return code === 'disk_free_trend' || isTrendRuleCode(code);
}

// silent 規則不可指定分類：代碼選 silent 時鎖住下拉並清成「全部分類」。
function applyPrtgSensorCategoryLock() {
    const select = document.getElementById('rule-prtg-sensor-category');
    const code = document.getElementById('rule-prtg-code').value;
    const isSilent = code === 'silent';
    const isDiskTrend = code === 'disk_free_trend';
    const isTrend = isTrendRuleCode(code);
    const isAnyTrend = isDiskTrend || isTrend;

    if (isSilent) select.value = '';
    if (isDiskTrend) select.value = 'disk';
    if (code === 'memory_used_trend') select.value = 'memory';
    if (code === 'cpu_load_trend') select.value = 'cpu';
    if (code === 'ping_latency_trend') select.value = 'availability';

    select.disabled = isSilent || isDiskTrend;
    if (isTrend) select.disabled = true;

    // 會影響高度的文字也在 swap 裡換：原本的高度要量舊文字、新高度要量新文字
    swap(document.getElementById('rule-prtg-condition-box'), () => {
        reveal(document.getElementById('rule-prtg-disk-trend-fields'), isDiskTrend);
        reveal(document.getElementById('rule-prtg-value-trend-fields'), isTrend);
        reveal(document.getElementById('rule-prtg-trend-preview-container'), isAnyTrend);
        reveal(document.getElementById('rule-match-prtg-threshold'), !isAnyTrend);

        const targetUnit = document.getElementById('rule-prtg-vtrend-target-unit');
        if (targetUnit) {
            targetUnit.textContent = code === 'ping_latency_trend' ? 'ms' : '%';
        }

        const descEl = document.getElementById('rule-disk-preview-description');
        if (descEl) {
            if (code === 'disk_free_trend') {
                descEl.textContent = '預覽只讀已完成日資料，不會儲存或改變規則狀態；最多選 730 日，每頁最多 100 組，評估會依預期歷史點數分批。候選以「完成日 × sensor」配對計數，同一 sensor 跨日會重複計入；本頁就緒與命中數只涵蓋目前頁面。6 日資料不等於已驗證；資料超過 28 日也不等於語意已驗證。啟用時後端會再次檢查 28 日證據，目前正式站真實 28 日證據仍待確認。';
            } else {
                descEl.textContent = '預覽只讀已完成日資料，不會儲存或改變規則狀態；最多選 730 日，每頁最多 100 組，評估會依預期歷史點數分批。候選以「完成日 × sensor」配對計數，同一 sensor 跨日會重複計入；本頁就緒與命中數只涵蓋目前頁面。有效日數不足或語意未確認時不評估。啟用時後端會再次檢查就緒證據。';
            }
        }
    });
}

function matchCell(rule) {
    const wrap = document.createElement('div');

    if (rule.platform === 'prtg') {
        const code = document.createElement('div');
        code.className = 'lf-text-data';
        code.textContent = rule.prtgRuleCode ?? '';
        wrap.appendChild(code);

        const threshold = document.createElement('div');
        threshold.className = 'lf-text-meta';
        if (rule.prtgRuleCode === 'disk_free_trend') {
            const t = rule.prtgDiskTrendThresholds;
            threshold.textContent = t ? `低水位 ${t.lowWaterPercent}% · ${t.minimumDeclinePercentagePointsPerDay} 百分點／日 · ${t.maximumDaysToDepletion} 日內耗盡 · ${t.maximumDaysToLowWater ?? 7} 日內降到低水位` : '磁碟趨勢門檻未設定';
        } else if (isTrendRuleCode(rule.prtgRuleCode)) {
            const t = rule.prtgTrendThresholds;
            const unit = rule.prtgRuleCode === 'ping_latency_trend' ? 'ms' : '%';
            threshold.textContent = t ? `目標 ${t.targetValue}${unit} · 近 ${t.windowDays} 日 (最少 ${t.minimumValidDays} 日)` : '趨勢門檻未設定';
        } else if (rule.prtgRuleCode?.startsWith('resource_')) {
            threshold.textContent = '可信完成小時規則';
        } else if (rule.prtgRuleCode === 'silent') {
            threshold.textContent = '不使用門檻';
        } else if (rule.prtgRuleCode === 'flapping') {
            threshold.textContent = `門檻：${rule.prtgThreshold} 次`;
        } else {
            threshold.textContent = `門檻：${rule.prtgThreshold} 分鐘`;
        }
        threshold.textContent += prtgSensorCategorySuffix(rule);
        wrap.appendChild(threshold);
        return wrap;
    }

    if (rule.platform === 'linux') {
        if (rule.programPattern) {
            const program = document.createElement('div');
            program.className = 'lf-text-data';
            program.textContent = rule.programPattern;
            wrap.appendChild(program);
        }
        if (rule.eventNamePattern) {
            const eventName = document.createElement('div');
            eventName.className = 'lf-text-meta';
            eventName.textContent = `事件名：${rule.eventNamePattern}`;
            wrap.appendChild(eventName);
        }
        if (rule.messagePatterns.length > 0) {
            const messages = document.createElement('div');
            messages.className = 'lf-text-meta';
            messages.textContent = rule.messagePatterns.join(' / ');
            wrap.appendChild(messages);
        }
        return wrap;
    }

    const source = document.createElement('div');
    source.className = 'lf-text-data';
    source.textContent = rule.sourcePattern;
    wrap.appendChild(source);

    const ids = document.createElement('div');
    ids.className = 'lf-text-meta';
    ids.textContent = rule.matchAllEventIds ? '全部事件' : rule.eventIds.join(', ');
    wrap.appendChild(ids);

    return wrap;
}

function statusCell(rule) {
    const wrap = document.createElement('div');
    wrap.className = 'd-flex flex-column gap-1 align-items-start';

    wrap.appendChild(statusBadge(rule.enabled ? '啟用' : '停用', rule.enabled ? 'success' : 'neutral'));
    if (rule.retiredNote) wrap.appendChild(statusBadge('已移除', 'warning', { title: rule.retiredNote }));

    if (rule.origin === 'custom') {
        wrap.appendChild(statusBadge('自訂', 'info'));
    } else if (rule.isModified) {
        // builtin 被改過要標示出來：程式改版時這條不會自動跟進新種子
        wrap.appendChild(statusBadge('已修改', 'warning', {
            title: rule.modifiedByName
                ? `由 ${rule.modifiedByName} 於 ${formatDate(rule.modifiedAt)} 修改`
                : '已被修改過'
        }));
    }

    if (rule.seedHasNewerVersion) {
        wrap.appendChild(statusBadge('種子有新版', 'primary', {
            title: '程式內建種子有更新的內容，可用「回復預設」套用'
        }));
    }

    if (rule.suppression) {
        wrap.appendChild(statusBadge(suppressionBadgeLabel(rule), 'dark', { title: suppressionBadgeTooltip(rule) }));
    }

    return wrap;
}

/** 徽章文字（回饋十五輪 R3）：多筆並存時帶數量，不然「已抑制」三個字看起來像只抑制了一台，
 * 實際上可能同時有 Host＋Site 兩筆——單筆時維持既有的「已抑制／抑制已到期」二選一。 */
function suppressionBadgeLabel(rule) {
    if (rule.suppressionCount > 1) return `已抑制 ×${rule.suppressionCount}`;
    return rule.suppression.isExpired ? '抑制已到期' : '已抑制';
}

/** tooltip 列出前 3 筆明細（範圍＋到期狀態＋原因），筆數更多時提示去「告警抑制」分頁看完整清單——
 * 原生 title 屬性支援 \n 換行，不需要另外掛 popover 元件。 */
function suppressionBadgeTooltip(rule) {
    const preview = rule.suppressionPreview?.length ? rule.suppressionPreview : [rule.suppression];
    const lines = preview.map(s =>
        `${suppressionTargetText(s)}${s.isExpired ? '（已到期）' : ''}：${s.reason}`);
    const remaining = rule.suppressionCount - preview.length;
    if (remaining > 0) lines.push(`其餘 ${remaining} 筆見「告警抑制」分頁`);
    return lines.join('\n');
}

/** 抑制的生效範圍文字（回饋十三輪 F）：Host 顯示主機名、Group 顯示群組名、Site 就是全站——
 * 規則清單的徽章 tooltip 與「告警抑制」分頁的表格共用同一份判斷，避免兩處各寫一套走鐘。 */
function suppressionTargetText(s) {
    if (s.scope === 'Group') return `群組 ${s.hostGroupName ?? '（群組已刪除）'}`;
    if (s.scope === 'Site') return '全站';
    return `主機 ${s.host}`;
}

function actionsCell(rule) {
    const wrap = document.createElement('div');
    wrap.className = 'lf-row-actions';

    // 停用只關掉分類與知識庫顯示，不影響趨勢層／關聯層偵測（同頁首提示與 modal 內的說明）——
    // 選單項也帶一份，逐列操作時不必先展開編輯 modal 才看得到
    const more = [
        {
            text: rule.enabled ? '停用' : '啟用',
            title: rule.enabled ? '停用（不影響趨勢層／關聯層對同一事件的偵測）' : '啟用',
            opens: false,
            run: () => toggleEnabled(rule)
        },
        { text: '抑制告警', title: '抑制告警', run: () => openSuppressModal(rule) }
    ];

    // builtin 規則本身可編輯可回復（見頁首提示），但「改內容」與「照著寫一條新規則」是兩種不同意圖：
    // 以此為範本開新規則 modal，帶入來源欄位值（見 openRuleModal 的 asTemplate 分支）
    if (rule.origin !== 'custom') {
        more.push({ text: '以此為範本建立自訂規則', title: '以此為範本建立自訂規則', run: () => openRuleModal(rule, { asTemplate: true }) });
    }
    if (rule.canRestore) {
        more.push({ text: '回復預設', title: '回復預設', run: () => openRestoreModal(rule) });
    }
    // builtin 沒有刪除——不需要它時請停用（可隨時恢復）
    if (rule.canDelete) {
        more.push({ text: '刪除', title: '刪除', run: () => deleteRule(rule) });
    }

    wrap.append(button('編輯', { variant: 'outline-primary', opens: 'dialog', onClick: () => openRuleModal(rule) }), moreMenu(more));
    return wrap;
}

// ── 編輯 ─────────────────────────────────────────────────────────────────────

/**
 * @param {object|null} rule 編輯／以此為範本時的來源規則；新增規則傳 null
 * @param {{asTemplate?: boolean}} options asTemplate=true：欄位值取自 rule，但視為「新增」——
 *   Id 清空待填（不可沿用來源 Id，會撞重複）、editingRule 不設，儲存時走 POST 新增而非改寫來源規則。
 */
function openRuleModal(rule, { asTemplate = false } = {}) {
    clearDiskPreview();
    clearRuleConflict();
    editingRule = asTemplate ? null : rule;
    document.getElementById('rule-validation').replaceChildren();
    document.getElementById('rule-trial')?.replaceChildren();

    // 範本模式才顯示「同時停用原規則」（回饋十五輪 R4），預設勾選——見官方建議路徑
    // （停用 builtin＋以它為範本複製）的說明，這裡把正確順序內建進同一次儲存操作
    templateSourceRuleId = asTemplate ? rule.id : null;
    document.getElementById('rule-template-disable-original-wrap').classList.toggle('d-none', !asTemplate);
    if (asTemplate) {
        document.getElementById('rule-template-disable-original').checked = true;
        document.getElementById('rule-template-source-id').textContent = rule.id;
    }

    // 編輯既有規則／以其為範本皆沿用來源的平台；新增規則採目前所在分頁（Windows規則/Linux規則）
    // 的平台，平台一經建立不可變更（見 RuleAdminService.BuildRule）。
    const platform = rule?.platform ?? currentPlatform;
    applyPlatformBlocks(platform);

    const isNew = !editingRule;

    const platformLabel = platform === 'linux' ? ' Linux' : (platform === 'prtg' ? ' PRTG' : ' Windows');
    document.getElementById('rule-modal-title').textContent = asTemplate
        ? `以「${rule.id}」為範本建立自訂規則`
        : rule
            ? `編輯規則 ${rule.id}`
            : `新增${platformLabel}規則`;
    document.getElementById('rule-id').value = asTemplate ? suggestCustomId(rule.id) : (rule?.id ?? 'custom-');
    document.getElementById('rule-id').disabled = !isNew;   // Id 是穩定識別鍵，建立後不可改
    ruleIdFollowsFields = isNew && !asTemplate;
    document.getElementById('rule-id-hint').textContent = !isNew
        ? 'Id 一經建立即不可變更（內建規則更新與抑制設定都靠它比對）。'
        : asTemplate ? '系統帶入，可修改；新規則必須以 custom- 開頭。' : '新規則必須以 custom- 開頭。';

    document.getElementById('rule-source').value = rule?.sourcePattern ?? '';
    document.getElementById('rule-event-ids').value = rule?.eventIds.join(', ') ?? '';
    document.getElementById('rule-match-all').checked = rule?.matchAllEventIds ?? false;
    document.getElementById('rule-program').value = rule?.programPattern ?? '';
    document.getElementById('rule-event-name').value = rule?.eventNamePattern ?? '';
    document.getElementById('rule-message-patterns').value = rule?.messagePatterns.join('\n') ?? '';
    document.getElementById('rule-prtg-code').value = rule?.prtgRuleCode ?? 'down';
    document.getElementById('rule-prtg-threshold').value = rule?.prtgThreshold ?? (platform === 'prtg' ? 60 : 0);
    document.getElementById('rule-prtg-sensor-category').value = rule?.prtgSensorCategory ?? '';
    applyPrtgSensorCategoryLock();
    document.getElementById('rule-category').value = rule?.category ?? 'Other';
    document.getElementById('rule-severity').value = rule?.severity ?? 'Medium';
    document.getElementById('rule-elevates-day-risk').checked = rule?.elevatesDayRisk ?? false;
    document.getElementById('rule-description').value = rule?.description ?? '';
    document.getElementById('rule-threshold').value = rule?.countThreshold ?? 1;
    document.getElementById('rule-plain').value = rule?.plainExplanation ?? '';
    document.getElementById('rule-impact').value = rule?.impact ?? '';
    document.getElementById('rule-causes').value = rule?.likelyCauses.join('\n') ?? '';
    document.getElementById('rule-steps').value = rule?.nextSteps.join('\n') ?? '';
    document.getElementById('rule-enabled').checked = rule?.enabled ?? true;
    const trend = rule?.prtgDiskTrendThresholds ?? {
        lowWaterPercent: 20,
        minimumDeclinePercentagePointsPerDay: 0.5,
        maximumDaysToDepletion: 30,
        maximumDaysToLowWater: 7,
        minimumValidDays: 28,
        recentWindowDays: 35,
        minimumDecliningDayRatio: 0.70
    };
    document.getElementById('rule-prtg-trend-low-water').value = trend.lowWaterPercent;
    document.getElementById('rule-prtg-trend-decline').value = trend.minimumDeclinePercentagePointsPerDay;
    document.getElementById('rule-prtg-trend-depletion').value = trend.maximumDaysToDepletion;
    document.getElementById('rule-prtg-trend-low-water-days').value = trend.maximumDaysToLowWater ?? 7;
    document.getElementById('rule-prtg-trend-min-days').value = trend.minimumValidDays;
    document.getElementById('rule-prtg-trend-window').value = trend.recentWindowDays;
    document.getElementById('rule-prtg-trend-ratio').value = trend.minimumDecliningDayRatio * 100;

    fillValueTrendFields(rule?.prtgTrendThresholds
        ?? VALUE_TREND_DEFAULTS[rule?.prtgRuleCode] ?? VALUE_TREND_DEFAULTS.memory_used_trend);

    if (asTemplate && rule?.prtgRuleCode === 'disk_free_trend') document.getElementById('rule-enabled').checked = false;
    if (asTemplate && isTrendRuleCode(rule?.prtgRuleCode)) document.getElementById('rule-enabled').checked = false;
    applyPrtgSensorCategoryLock();

    // 處置知識庫預設收合（漸進揭露）；已填內容的規則自動展開，摘要行顯示填了幾欄
    const kbFilled = updateKbSummary();
    document.querySelector('[data-bs-target="#rule-kb"]').setAttribute('aria-expanded', kbFilled > 0 ? 'true' : 'false');
    if (kbFilled > 0) kbCollapse.show(); else kbCollapse.hide();

    ruleDraft.open();
    ruleModal.show();
}

const KB_FIELD_IDS = { plainExplanation: 'rule-plain', impact: 'rule-impact', likelyCauses: 'rule-causes', nextSteps: 'rule-steps' };

/** 知識庫摘要行依表單目前內容更新，回傳已填欄數 */
function updateKbSummary() {
    const filled = Object.values(KB_FIELD_IDS).filter(id => document.getElementById(id).value.trim()).length;
    document.getElementById('rule-kb-summary').textContent = filled > 0 ? `已填 ${filled}/4 欄` : '未填寫';
    return filled;
}

const ruleDraft = attachRuleDraft({
    trigger: document.getElementById('rule-draft-run'),
    panel: document.getElementById('rule-draft-panel'),
    fields: Object.fromEntries(Object.entries(KB_FIELD_IDS).map(([key, id]) => [key, document.getElementById(id)])),
    collect: () => {
        const rule = collectRule();
        return {
            ruleId: rule.id,
            platform: rule.platform,
            sourcePattern: rule.sourcePattern,
            eventIds: rule.eventIds,
            matchAllEventIds: rule.matchAllEventIds,
            programPattern: rule.programPattern,
            eventNamePattern: rule.eventNamePattern,
            messagePatterns: rule.messagePatterns,
            prtgRuleCode: rule.prtgRuleCode,
            prtgThreshold: rule.prtgThreshold,
            prtgSensorCategory: rule.prtgSensorCategory,
            category: rule.category,
            severity: rule.severity,
            elevatesDayRisk: rule.elevatesDayRisk,
            countThreshold: rule.countThreshold,
            description: rule.description
        };
    },
    onDraft: () => {
        updateKbSummary();
        document.querySelector('[data-bs-target="#rule-kb"]').setAttribute('aria-expanded', 'true');
        kbCollapse.show();
    }
});
document.getElementById('rule-modal').addEventListener('hidden.bs.modal', () => ruleDraft.close());

/** 預設建議的規則 Id：builtin Id 慣例是 builtin-xxx（見 KnownIssueSeed），去掉前綴換成 custom-；
 * 與既有規則重複時加序號。使用者仍可自行改。 */
function suggestCustomId(originalId) {
    const stripped = originalId.startsWith('builtin-') ? originalId.slice('builtin-'.length) : originalId;
    const taken = new Set(rules.map(r => r.id.toLowerCase()));
    const stem = `custom-${stripped}`;
    let id = stem;
    for (let n = 2; taken.has(id.toLowerCase()); n++) id = `${stem}-${n}`;
    return id;
}

/** 新增規則時由比對欄位推出的 Id（來源＋事件編號；各平台取自己的欄位），還沒填就只有前綴 */
function suggestRuleId(platform) {
    const value = id => document.getElementById(id).value;
    const parts = platform === 'prtg' ? [value('rule-prtg-code')]
        : platform === 'linux' ? [value('rule-program'), value('rule-event-name')]
        : [value('rule-source'), value('rule-event-ids').split(',')[0]];
    const stem = parts.map(p => p.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-+|-+$/g, ''))
        .filter(Boolean).join('-').slice(0, 80);
    return stem ? suggestCustomId(stem) : 'custom-';
}

/** 依平台顯示/隱藏比對欄位區塊（Windows：來源+Event ID；Linux：Program+事件名+訊息子字串） */
function applyPlatformBlocks(platform) {
    for (const el of document.querySelectorAll('[data-platform-block]')) {
        reveal(el, el.dataset.platformBlock === platform);
    }
}

function collectRule() {
    const platform = editingRule?.platform ?? currentPlatform;

    const eventIds = document.getElementById('rule-event-ids').value
        .split(',')
        .map(s => Number(s.trim()))
        .filter(n => Number.isInteger(n) && n > 0);

    return {
        id: document.getElementById('rule-id').value.trim(),
        // 開啟編輯時讀到的版本；新增（含以此為範本）沒有舊版本
        version: editingRule?.version ?? null,
        // 新增（含以此為範本）：編號撞到既有規則時伺服器回「編號已存在」，不是版本衝突
        isNew: !editingRule,
        enabled: document.getElementById('rule-enabled').checked,
        platform,
        sourcePattern: document.getElementById('rule-source').value.trim(),
        eventIds,
        matchAllEventIds: document.getElementById('rule-match-all').checked,
        programPattern: document.getElementById('rule-program').value.trim(),
        eventNamePattern: document.getElementById('rule-event-name').value.trim(),
        messagePatterns: splitLines(document.getElementById('rule-message-patterns').value),
        prtgRuleCode: platform === 'prtg' ? document.getElementById('rule-prtg-code').value : null,
        prtgThreshold: platform === 'prtg' && document.getElementById('rule-prtg-code').value !== 'disk_free_trend' && !isTrendRuleCode(document.getElementById('rule-prtg-code').value) ? (Number(document.getElementById('rule-prtg-threshold').value) || 0) : 0,
        prtgSensorCategory: platform === 'prtg' ? (document.getElementById('rule-prtg-sensor-category').value || null) : null,
        prtgDiskTrendThresholds: platform === 'prtg' && document.getElementById('rule-prtg-code').value === 'disk_free_trend' ? {
            lowWaterPercent: readNumberField('rule-prtg-trend-low-water'),
            minimumDeclinePercentagePointsPerDay: readNumberField('rule-prtg-trend-decline'),
            maximumDaysToDepletion: readNumberField('rule-prtg-trend-depletion'),
            maximumDaysToLowWater: readNumberField('rule-prtg-trend-low-water-days'),
            minimumValidDays: readNumberField('rule-prtg-trend-min-days'),
            recentWindowDays: readNumberField('rule-prtg-trend-window'),
            minimumDecliningDayRatio: percentToRatio('rule-prtg-trend-ratio')
        } : null,
        prtgTrendThresholds: platform === 'prtg' && isTrendRuleCode(document.getElementById('rule-prtg-code').value) ? {
            windowDays: readNumberField('rule-prtg-vtrend-window'),
            minimumValidDays: readNumberField('rule-prtg-vtrend-min-days'),
            minimumSlopePerDay: readNumberField('rule-prtg-vtrend-slope'),
            minimumWorseningDayRatio: percentToRatio('rule-prtg-vtrend-ratio'),
            targetValue: readNumberField('rule-prtg-vtrend-target'),
            horizonDays: readNumberField('rule-prtg-vtrend-horizon'),
            recentDays: readNumberField('rule-prtg-vtrend-recent'),
            baselineMultiplier: readNumberField('rule-prtg-vtrend-multiplier')
        } : null,
        category: document.getElementById('rule-category').value,
        severity: document.getElementById('rule-severity').value,
        elevatesDayRisk: document.getElementById('rule-elevates-day-risk').checked,
        description: document.getElementById('rule-description').value.trim(),
        countThreshold: Number(document.getElementById('rule-threshold').value) || 1,
        plainExplanation: document.getElementById('rule-plain').value.trim(),
        impact: document.getElementById('rule-impact').value.trim(),
        likelyCauses: splitLines(document.getElementById('rule-causes').value),
        nextSteps: splitLines(document.getElementById('rule-steps').value)
    };
}

/** 百分比欄位（畫面以 % 輸入）轉成後端的 0～1 比例；沒填回 null，不當成 0 */
function percentToRatio(id) {
    const percent = readNumberField(id);
    return percent === null ? null : percent / 100;
}

function splitLines(text) {
    return text.split('\n').map(s => s.trim()).filter(Boolean);
}

document.getElementById('rule-prtg-code').addEventListener('change', () => {
    const code = document.getElementById('rule-prtg-code').value;
    applyPrtgSensorCategoryLock();
    if (!editingRule && document.getElementById('rule-prtg-code').value === 'disk_free_trend') {
        document.getElementById('rule-enabled').checked = false;
    }
    if (!editingRule && isTrendRuleCode(code)) {
        document.getElementById('rule-enabled').checked = false;
        fillValueTrendFields(VALUE_TREND_DEFAULTS[code]);
    }
});

// Draft preview is read-only: it posts the current form values (including Enabled=false)
// and never writes the returned values back into the rule editor.
const diskPreviewSummary = document.getElementById('rule-disk-preview-summary');
const diskPreviewResults = document.getElementById('rule-disk-preview-results');
const diskPreviewPage = document.getElementById('rule-disk-preview-page');
const diskPreviewPrevious = document.getElementById('rule-disk-preview-previous');
const diskPreviewNext = document.getElementById('rule-disk-preview-next');
let diskPreviewOffset = 0;
let diskPreviewHasResult = false;
const diskPreviewGuard = createSeqGuard();
let diskPreviewFingerprint = '';
let latestDiskPreview = null;

function clearDiskPreview(message = '') {
    diskPreviewGuard.next();
    diskPreviewHasResult = false;
    diskPreviewFingerprint = '';
    latestDiskPreview = null;
    diskPreviewSummary.textContent = message;
    diskPreviewResults.replaceChildren();
    diskPreviewPage.textContent = '尚未試算';
    diskPreviewPrevious.disabled = true;
    diskPreviewNext.disabled = true;
}

document.getElementById('rule-prtg-trend-clear').addEventListener('click', () => {
    diskPreviewOffset = 0;
    clearDiskPreview('預覽結果已清除。');
});

document.getElementById('rule-form').addEventListener('input', followRuleId);

/** Id 跟著比對欄位帶入，使用者自己改過 Id 之後就不再覆蓋 */
function followRuleId(event) {
    if (event.target.id === 'rule-id') {
        ruleIdFollowsFields = false;
        document.getElementById('rule-id-hint').textContent = '新規則必須以 custom- 開頭。';
    }
    if (!ruleIdFollowsFields) return;
    const id = suggestRuleId(currentPlatform);
    document.getElementById('rule-id').value = id;
    document.getElementById('rule-id-hint').textContent = id === 'custom-'
        ? '新規則必須以 custom- 開頭。' : '系統帶入，可修改；新規則必須以 custom- 開頭。';
}

document.getElementById('rule-form').addEventListener('input', event => {
    if (event.target.id === 'rule-disk-preview-days' || event.target.id === 'rule-disk-preview-limit') {
        diskPreviewOffset = 0;
        if (diskPreviewHasResult || diskPreviewSummary.textContent) clearDiskPreview('範圍已變更，請重新試算。');
        return;
    }
    if (event.target.id.startsWith('rule-disk-preview-') || event.target.id === 'rule-prtg-trend-clear') return;
    const prtgCode = document.getElementById('rule-prtg-code').value;
    if ((prtgCode !== 'disk_free_trend' && !isTrendRuleCode(prtgCode)) || !diskPreviewSummary.textContent) return;
    clearDiskPreview('草稿已變更，請重新試算。');
});

async function runDiskPreview(event) {
    const thresholdError = diskTrendThresholdError() || valueTrendThresholdError();
    if (thresholdError) { toast(thresholdError, 'warning'); return; }
    const daysInput = document.getElementById('rule-disk-preview-days');
    const limitInput = document.getElementById('rule-disk-preview-limit');
    const days = readNumberField(daysInput, { required: true, integer: true });
    const limit = readNumberField(limitInput, { required: true, integer: true });
    if (days === null || limit === null) return;   // 空欄位已在欄位上標錯，不當成 0 往下算
    const offset = diskPreviewOffset;
    if (!Number.isInteger(days) || days < 1 || days > 730 || !Number.isInteger(limit) || limit < 1 || limit > 100) {
        toast('日期範圍需為 1–730 個已完成日，每頁配對數需為 1–100。', 'warning'); return;
    }
    const through = new Date();
    through.setDate(through.getDate() - 1);
    through.setHours(12, 0, 0, 0);
    const from = new Date(through);
    from.setDate(from.getDate() - (days - 1));
    const requestBody = { fromDate: dateText(from), throughDate: dateText(through), offset, limit, rule: collectRule() };
    const fingerprint = JSON.stringify(requestBody);
    const requestId = diskPreviewGuard.next();
    const restore = withBusy(document.getElementById('rule-disk-preview-run'), '試算中', ruleModalElement);
    diskPreviewHasResult = false;
    diskPreviewSummary.textContent = '正在計算未儲存草稿…';
    diskPreviewResults.replaceChildren();
    diskPreviewPrevious.disabled = true;
    diskPreviewNext.disabled = true;
    try {
        const result = await api.post('/api/rules/disk-trend-preview', requestBody);
        if (!diskPreviewGuard.isCurrent(requestId)) return;
        const latest = result.latestPreviewAt ? formatDateTime(result.latestPreviewAt) : '—';
        const candidateCount = Number(result.candidateCount ?? 0);
        const assessedCount = Number(result.assessedCount ?? (result.rows ?? []).length);
        const totalCount = Number(result.dateSensorAssessmentRowCount ?? candidateCount);
        const totalPages = Math.max(1, Math.ceil(totalCount / limit));
        const currentPage = totalCount === 0 ? 0 : Math.floor(Number(result.offset ?? offset) / limit) + 1;
        diskPreviewPage.textContent = totalCount === 0 ? '共 0 頁' : `第 ${currentPage}／${totalPages} 頁 · 共 ${totalCount} 組`;
        diskPreviewPrevious.disabled = currentPage <= 1;
        diskPreviewNext.disabled = !result.hasMore;
        diskPreviewHasResult = true;
        diskPreviewFingerprint = fingerprint;
        latestDiskPreview = result;
        const suppressionSummary = result.suppressionEstimateAvailable === false
            ? '符合抑制：無法計算（主機對應不可用）'
            : `符合抑制：${result.suppressedCount ?? 0}（${result.suppressionEstimateNote || '依本頁命中列、主機與完整簽章套用目前抑制；不含靜音／派工閘門。'}）`;
        diskPreviewSummary.textContent = `整段日期範圍（${result.fromDate} 至 ${result.throughDate}）候選配對 ${candidateCount} 組（完成日 × sensor；不是唯一 sensor 數）。本頁 ${assessedCount} 組：已驗證 ${result.verifiedCandidateCount ?? 0}、資料就緒 ${result.dataReadyCount ?? 0}、語意就緒 ${result.semanticReadyCount ?? 0}、適用 ${result.applicableCount ?? 0}、可評估 ${result.eligibleCount ?? 0}、草稿條件命中 ${result.hitCount ?? 0}、唯一命中主機 ${result.uniqueHitHostCount ?? 0}、未受目前抑制的命中配對列 ${result.unsuppressedHitRowCount ?? 0}（僅本頁命中配對列數，受分頁影響；不能推算實際交辦量）、${suppressionSummary}。最近試算：${latest}。正式站真實 28 日證據仍待確認；預覽不代表已驗證或可啟用，也不代表實際交辦量。`;
        const counts = document.createElement('p');
        counts.className = 'lf-text-meta mb-2';
        const reasons = Object.entries(result.exclusionCounts ?? {}).map(([reason, count]) => `${exclusionReasonLabel(reason)}：${count}`).join('；') || '無排除項目';
        counts.textContent = `本頁排除原因（${assessedCount} 組中的配對數）：${reasons}`;
        diskPreviewResults.appendChild(counts);
        const list = document.createElement('ul');
        list.className = 'list-group';
        for (const row of result.rows ?? []) {
            const item = document.createElement('li');
            item.className = 'list-group-item lf-text-meta';
            const flags = `驗證${row.verifiedCandidate ? '通過' : '未通過'}／資料${row.dataReady ? '就緒' : '不足'}／語意${row.semanticReady ? '就緒' : '未確認'}／適用${row.applicable ? '是' : '否'}／可評估${row.eligible ? '是' : '否'}`;
            const readiness = row.exclusionReason
                ? `排除：${exclusionReasonLabel(row.exclusionReason)}`
                : row.applicable ? '具備適用條件' : '尚未符合適用條件';
            const outcome = row.wouldHit ? `草稿條件命中${row.suppressedByCurrentSettings ? '／符合當前抑制估計' : ''}` : row.eligible ? '已評估，未達命中條件' : row.dataReady ? '資料有就緒但本列不可評估' : '沒有足夠資料，無法判斷是否命中';
            const valueMetric = row.currentAvailablePercent != null
                ? `目前可用 ${row.currentAvailablePercent}%`
                : (row.currentValue != null ? `目前值 ${row.currentValue}${row.valueUnit ? `${row.valueUnit}` : ''}` : null);
            const metrics = [valueMetric, `有效日 ${row.validDayCount}`, `可用時數 ${row.usableHours}`, row.estimatedDaysToDepletion == null ? null : `預估耗盡 ${row.estimatedDaysToDepletion} 日`, row.estimatedDaysToLowWater == null ? null : `預估到低水位 ${row.estimatedDaysToLowWater} 日`].filter(Boolean).join('；');
            item.textContent = `${row.completedDate} × Sensor ${row.sensorObjid}／Device ${row.deviceObjid}／Host ${row.hostId} · ${flags} · ${readiness} · ${outcome}${row.reason ? `（${row.reason}）` : ''}${metrics ? ` · ${metrics}` : ''}`;
            list.appendChild(item);
        }
        diskPreviewResults.appendChild(list);
    } catch (error) {
        if (!diskPreviewGuard.isCurrent(requestId)) return;
        diskPreviewSummary.textContent = error?.message || '目前無法完成預覽，請稍後再試。';
        diskPreviewPage.textContent = '尚未試算';
    } finally {
        restore();
    }
}

document.getElementById('rule-disk-preview-run').addEventListener('click', runDiskPreview);
diskPreviewPrevious.addEventListener('click', event => {
    // 空欄位不當成 0（readNumberField 回 null）：偏移量不動，交給 runDiskPreview 在欄位上標錯
    const limit = readNumberField('rule-disk-preview-limit', { integer: true });
    if (limit === null) { runDiskPreview(event); return; }
    if (diskPreviewOffset < limit) return;
    diskPreviewOffset -= limit;
    runDiskPreview(event);
});
diskPreviewNext.addEventListener('click', event => {
    const limit = readNumberField('rule-disk-preview-limit', { integer: true });
    if (limit !== null) diskPreviewOffset += limit;
    runDiskPreview(event);
});

function exclusionReasonLabel(reason) {
    const labels = {
        NoData: '沒有可用資料',
        InsufficientData: '有效資料不足',
        DataNotReady: '資料尚未就緒',
        SemanticNotReady: '感測器語意尚未確認',
        EvidenceInvalid: '語意證據已失效',
        NotApplicable: '不適用於此規則',
        NoTrend: '未形成可用下降趨勢',
        NoHit: '資料可評估，但未達命中門檻'
    };
    return labels[reason] ?? reason;
}

document.getElementById('rule-prtg-code').addEventListener('change', event => {
    reveal(document.getElementById('rule-disk-enable-guard'), isAnyTrendRuleCode(event.target.value));
});

document.getElementById('rule-modal').addEventListener('shown.bs.modal', () => {
    reveal(document.getElementById('rule-disk-enable-guard'), isAnyTrendRuleCode(document.getElementById('rule-prtg-code').value));
});

/** 趨勢門檻欄位全是必填：沒填的欄位標出錯誤（不當成 0），回傳提示文字；全有值回 null */
function missingThresholdMessage(ids) {
    const { ok } = readNumberFields(Object.fromEntries(ids.map(id => [id, { source: id, message: '請輸入數值' }])));
    return ok ? null : '趨勢門檻有欄位沒填，請補齊後再繼續。';
}

function diskTrendThresholdError() {
    if (document.getElementById('rule-prtg-code').value !== 'disk_free_trend') return null;
    const missing = missingThresholdMessage([
        'rule-prtg-trend-low-water', 'rule-prtg-trend-decline', 'rule-prtg-trend-depletion', 'rule-prtg-trend-low-water-days',
        'rule-prtg-trend-min-days', 'rule-prtg-trend-window', 'rule-prtg-trend-ratio'
    ]);
    if (missing) return missing;
    const values = [
        ['rule-prtg-trend-low-water', 0, 100, '低水位必須介於 0–100%。'],
        ['rule-prtg-trend-decline', Number.MIN_VALUE, 100, '最低下降速度必須大於 0 且不超過 100 百分點／日。'],
        ['rule-prtg-trend-depletion', Number.MIN_VALUE, 3650, '最大預估耗盡時間必須大於 0 且不超過 3650 日。'],
        ['rule-prtg-trend-min-days', 2, 365, '最低有效資料天數必須介於 2–365 日。'],
        ['rule-prtg-trend-window', 2, 730, '近期分析視窗必須介於 2–730 日。'],
        ['rule-prtg-trend-ratio', Number.MIN_VALUE, 100, '最低下降日比例必須大於 0 且不超過 100%。']
    ];
    for (const [id, min, max, message] of values) {
        const input = document.getElementById(id);
        const value = Number(input.value);
        if (!input.value || !Number.isFinite(value) || value < min || value > max) return message;
    }
    if (Number(document.getElementById('rule-prtg-trend-window').value) < Number(document.getElementById('rule-prtg-trend-min-days').value)) {
        return '近期分析視窗不得小於最低有效資料天數。';
    }
    return null;
}

function valueTrendThresholdError() {
    if (!isTrendRuleCode(document.getElementById('rule-prtg-code').value)) return null;
    const missing = missingThresholdMessage([
        'rule-prtg-vtrend-window', 'rule-prtg-vtrend-min-days', 'rule-prtg-vtrend-slope', 'rule-prtg-vtrend-ratio',
        'rule-prtg-vtrend-target', 'rule-prtg-vtrend-horizon', 'rule-prtg-vtrend-recent', 'rule-prtg-vtrend-multiplier'
    ]);
    if (missing) return missing;
    const windowDays = Number(document.getElementById('rule-prtg-vtrend-window').value);
    const minDays = Number(document.getElementById('rule-prtg-vtrend-min-days').value);
    const slope = Number(document.getElementById('rule-prtg-vtrend-slope').value);
    const ratio = Number(document.getElementById('rule-prtg-vtrend-ratio').value);
    const target = Number(document.getElementById('rule-prtg-vtrend-target').value);
    const horizon = Number(document.getElementById('rule-prtg-vtrend-horizon').value);
    const recent = Number(document.getElementById('rule-prtg-vtrend-recent').value);
    const multiplier = Number(document.getElementById('rule-prtg-vtrend-multiplier').value);

    if (!Number.isFinite(minDays) || minDays < 2) return '最少有效日必須介於 2–400 日。';
    if (!Number.isFinite(windowDays) || windowDays < minDays || windowDays > 400) return '觀察窗必須介於最少有效日與 400 日之間。';
    if (!Number.isFinite(slope) || slope < 0) return '每日最小斜率必須大於或等於 0。';
    if (!Number.isFinite(ratio) || ratio <= 0 || ratio > 100) return '惡化日比例必須大於 0% 且不超過 100%。';
    if (!Number.isFinite(target) || target < 0) return '門檻目標值必須大於或等於 0。';
    if (!Number.isFinite(horizon) || horizon < 1 || horizon > 365) return '預測期必須介於 1–365 日。';
    if (!Number.isFinite(recent) || recent < 1 || recent > minDays) return '近期天數必須介於 1 與最少有效日之間。';
    if (!Number.isFinite(multiplier) || multiplier < 1) return '基準倍數必須大於或等於 1。';

    return null;
}

document.getElementById('rule-validate').addEventListener('click', async () => {
    const thresholdError = diskTrendThresholdError() || valueTrendThresholdError();
    if (thresholdError) { toast(thresholdError, 'warning'); return; }
    // 驗證要打後端，慢的時候可以連點送出多次請求（同檔其他長時間動作都有 withBusy，這裡原本漏了）
    const restore = withBusy(document.getElementById('rule-validate'), '驗證中', ruleModalElement);
    const sameOpening = holdOpening(ruleModalElement);
    sameOpening.done();   // 只是驗證，還沒送出：關閉要照常詢問
    try {
        const result = await api.post('/api/rules/validate', collectRule());
        if (!sameOpening()) return;   // 已改開別條規則：這條的結果不能寫進去
        showValidation(result);

        if (result.isValid && result.warnings.length === 0) toast('這條規則通過驗證', 'success');
    } catch {
        // 錯誤已由 api.js 顯示
    } finally {
        restore();
    }
});

// ── 規則試算（F19-2）──────────────────────────────────────────────────────────

/**
 * 試算結果的逐行文字（後端算好的數字，這裡只組句）。不支援試算時只回原因一行；
 * 數字一律「現在 → 試算」；下限估計與訊息條件未重算各附一句說明。
 * @returns {string[]}
 */
function ruleTrialLines(result) {
    if (!result.supported) return [result.unsupportedReason || '這條規則無法試算。'];
    const lines = [
        `近 ${result.windowDays} 天命中主機日：${result.hitHostDaysBefore} → ${result.hitHostDaysAfter}`,
        `會被派工的（主機, 問題）：${result.dispatchPairsBefore} → ${result.dispatchPairsAfter}`,
        '含靜音中的問題（試算不排除靜音）。'
    ];
    if (result.elevatedHostDaysBefore !== result.elevatedHostDaysAfter) {
        lines.push(`會判成高風險日的主機日（重大旗標）：${result.elevatedHostDaysBefore} → ${result.elevatedHostDaysAfter}`);
    }
    if (result.isNewRule) lines.push('這是新規則，「→」前的數字是 0（目前沒有這條規則）。');
    if (result.isLowerBound) {
        lines.push('這是下限估計：門檻調低、嚴重度或重大旗標調高、或規則範圍變大時，低於舊門檻而沒被記錄的事件看不到，實際只會比這個數字多。');
    }
    if (result.messageConditionNotRecomputed) {
        lines.push('訊息內容條件是分析當下才比對，試算沿用已記錄的命中結果，改了訊息條件的影響要實際重跑才看得到。');
    }
    return lines;
}

function showRuleTrial(result) {
    const container = document.getElementById('rule-trial');
    container.replaceChildren();
    const box = document.createElement('div');
    box.className = 'mb-3';
    box.appendChild(statusNote(result.supported ? 'info' : 'warning', result.supported ? '試算結果（未儲存，資料庫沒有變動）' : '無法試算'));
    const list = document.createElement('ul');
    list.className = 'lf-text-meta mb-0 mt-1 ps-4';
    for (const line of ruleTrialLines(result)) {
        const li = document.createElement('li');
        li.textContent = line;
        list.appendChild(li);
    }
    box.appendChild(list);
    container.appendChild(box);
    scrollToElement(container, { block: 'center' });
}

const ruleTrialGuard = createSeqGuard();
document.getElementById('rule-trial-run')?.addEventListener('click', async () => {
    const thresholdError = diskTrendThresholdError() || valueTrendThresholdError();
    if (thresholdError) { toast(thresholdError, 'warning'); return; }
    const seq = ruleTrialGuard.next();
    const restore = withBusy(document.getElementById('rule-trial-run'), '試算中', ruleModalElement);
    const sameOpening = holdOpening(ruleModalElement);
    sameOpening.done();   // 只是試算，還沒送出：關閉要照常詢問
    try {
        const result = await api.post('/api/rules/trial', collectRule());
        // 慢的舊回應不得蓋掉較新的試算，也不能寫進後來改開的規則
        if (!ruleTrialGuard.isCurrent(seq) || !sameOpening()) return;
        showRuleTrial(result);
    } catch {
        // 錯誤已由 api.js 顯示
    } finally {
        restore();
    }
});

/** 版本衝突（409）的常駐訊息：保留使用者剛填的內容，不自動覆蓋、不自動關視窗，只提供重新載入 */
function clearRuleConflict() {
    ruleConflictBox.replaceChildren();
    ruleConflictBox.classList.add('d-none');
}

function showRuleConflict() {
    ruleConflictBox.replaceChildren(...conflictNotice(reloadAfterRuleConflict));
    ruleConflictBox.classList.remove('d-none');
    scrollToElement(ruleConflictBox, { block: 'center' });
}

/** 使用者按「重新載入」才換成伺服器的最新內容（這時才會丟掉自己填的內容） */
async function reloadAfterRuleConflict(event) {
    const pressed = event.currentTarget;
    const ruleId = editingRule?.id;
    const restore = withBusy(pressed, '載入中', ruleModalElement);   // 再按一次會多讀一份，晚到的那份蓋掉剛改的內容
    await reload();
    restore();
    // 沒讀到最新內容：填的內容與這則提示都留著，可以再按一次。
    // 按鈕已經不在畫面上（視窗關掉或改開別條）：不再打開視窗，也不蓋掉後來填的內容
    if (!rulesLoaded || !pressed.offsetParent) return;
    clearRuleConflict();
    const fresh = rules.find(r => r.id === ruleId);
    if (!fresh) {
        toast('這條規則已被刪除', 'warning');
        ruleModal.hide();
        return;
    }
    openRuleModal(fresh);
    clearModalGuard(ruleModalElement);   // 內容換成最新值：此刻沒有未儲存的輸入
    ruleModalElement.focus({ preventScroll: true });   // 「重新載入」已收掉：焦點留在視窗裡，Esc 才有作用
}

function showValidation(result) {
    const container = document.getElementById('rule-validation');
    container.replaceChildren();

    if (result.errors.length > 0) {
        container.appendChild(validationNote('error', '規則不合格，無法儲存', result.errors));
    }
    if (result.warnings.length > 0) {
        container.appendChild(validationNote('info', '請注意', result.warnings));
    }
    if (result.isValid && result.warnings.length === 0) {
        container.appendChild(validationNote('success', '通過驗證', []));
    }
    scrollToElement(container, { block: 'center' });
}

/** 驗證結果：標題走 statusNote（語意色與 role 由共用元件決定），逐項說明列在下方 */
function validationNote(type, title, items) {
    const box = document.createElement('div');
    box.className = 'mb-3';
    box.appendChild(statusNote(type, title));

    if (items.length > 0) {
        const list = document.createElement('ul');
        list.className = 'lf-text-meta mb-0 mt-1 ps-4';
        for (const item of items) {
            const li = document.createElement('li');
            li.textContent = item;
            list.appendChild(li);
        }
        box.appendChild(list);
    }

    return box;
}

document.getElementById('rule-form').addEventListener('submit', async event => {
    event.preventDefault();
    const thresholdError = diskTrendThresholdError() || valueTrendThresholdError();
    if (thresholdError) { toast(thresholdError, 'warning'); return; }

    const saveButton = document.getElementById('rule-save');
    const restore = withBusy(saveButton, '儲存中', ruleModalElement);
    const draft = collectRule();
    const isEdit = !!editingRule;
    if (draft.platform === 'prtg' && draft.prtgRuleCode === 'disk_free_trend' && draft.enabled) {
        const days = readNumberField('rule-disk-preview-days', { required: true, integer: true });
        const limit = readNumberField('rule-disk-preview-limit', { required: true, integer: true });
        if (days === null || limit === null) { restore(); return; }
        const through = new Date();
        through.setDate(through.getDate() - 1);
        through.setHours(12, 0, 0, 0);
        const from = new Date(through);
        from.setDate(from.getDate() - (days - 1));
        const currentFingerprint = JSON.stringify({ fromDate: dateText(from), throughDate: dateText(through), offset: diskPreviewOffset, limit, rule: draft });
        if (!diskPreviewHasResult || currentFingerprint !== diskPreviewFingerprint) {
            restore();
            toast('啟用磁碟趨勢規則前，請先對目前草稿與頁面執行試算。', 'warning');
            return;
        }
        const previewResult = await confirmAction({
            title: '確認啟用磁碟趨勢規則',
            message: `最近一次有效草稿試算：${latestDiskPreview.fromDate} 至 ${latestDiskPreview.throughDate}，頁面 ${Math.floor(diskPreviewOffset / limit) + 1}，完成時間 ${formatDateTime(latestDiskPreview.latestPreviewAt)}。目前樣本頁唯一命中主機 ${latestDiskPreview.uniqueHitHostCount ?? 0} 台；未受目前抑制的命中配對列 ${latestDiskPreview.unsuppressedHitRowCount ?? 0} 列。這只表示本頁未受抑制的命中配對列數，受分頁影響且一列可能涉及多位負責人，不能推算實際交辦量；資料只涵蓋目前樣本頁，不代表全站。實際派工仍受既有閘門控制。確定儲存並啟用嗎？`,
            confirmText: '確認啟用', confirmVariant: 'primary'
        });
        if (!previewResult) { restore(); return; }
    } else if (draft.platform === 'prtg' && isTrendRuleCode(draft.prtgRuleCode) && draft.enabled) {
        const days = readNumberField('rule-disk-preview-days', { required: true, integer: true });
        const limit = readNumberField('rule-disk-preview-limit', { required: true, integer: true });
        if (days === null || limit === null) { restore(); return; }
        const through = new Date();
        through.setDate(through.getDate() - 1);
        through.setHours(12, 0, 0, 0);
        const from = new Date(through);
        from.setDate(from.getDate() - (days - 1));
        const currentFingerprint = JSON.stringify({ fromDate: dateText(from), throughDate: dateText(through), offset: diskPreviewOffset, limit, rule: draft });
        if (!diskPreviewHasResult || currentFingerprint !== diskPreviewFingerprint) {
            restore();
            toast('啟用趨勢規則前，請先對目前草稿與頁面執行試算。', 'warning');
            return;
        }
        const previewResult = await confirmAction({
            title: '確認啟用趨勢規則',
            message: `最近一次有效草稿試算：${latestDiskPreview.fromDate} 至 ${latestDiskPreview.throughDate}，頁面 ${Math.floor(diskPreviewOffset / limit) + 1}，完成時間 ${formatDateTime(latestDiskPreview.latestPreviewAt)}。目前樣本頁唯一命中主機 ${latestDiskPreview.uniqueHitHostCount ?? 0} 台；未受目前抑制的命中配對列 ${latestDiskPreview.unsuppressedHitRowCount ?? 0} 列。這只表示本頁未受抑制的命中配對列數，受分頁影響且一列可能涉及多位負責人，不能推算實際交辦量；資料只涵蓋目前樣本頁，不代表全站。實際派工仍受既有閘門控制。確定儲存並啟用嗎？`,
            confirmText: '確認啟用', confirmVariant: 'primary'
        });
        if (!previewResult) { restore(); return; }
    }

    // 範本模式的「同時停用原規則」是儲存流程的一部分，先讀出來——儲存成功後 modal 就關了，
    // 這幾個欄位／module 變數也可能被下一次 openRuleModal 覆寫
    const shouldDisableTemplateSource = templateSourceRuleId &&
        document.getElementById('rule-template-disable-original').checked;
    const sourceRuleId = templateSourceRuleId;
    const sameOpening = holdOpening(ruleModalElement);

    try {
        // silent：409 由常駐訊息處理（保留輸入），其他錯誤在下面補 toast
        await api.post('/api/rules', draft, { silent: true });

        // 先建後停（回饋十五輪 R4）：順序刻意如此——若反過來先停用原規則、新規則卻建立失敗，
        // 會留下「原規則已停用、沒有替代規則生效」的空窗，比遮蔽警告更糟。
        if (shouldDisableTemplateSource) {
            try {
                await api.put(`/api/rules/${encodeURIComponent(sourceRuleId)}/enabled`, { enabled: false }, { silent: true });
                toast(`已新增規則 ${draft.id}，並停用原規則`, 'success');
            } catch {
                toast(`新規則已建立，但停用原規則「${sourceRuleId}」失敗——原規則仍啟用，` +
                    '新規則會被遮蔽，請到清單手動停用', 'warning');
            }
        } else {
            toast(`${isEdit ? '已更新規則' : '已新增規則'} ${draft.id}`, 'success');
        }

        toast('規則變更只影響之後的分析；如需回溯套用到過去的日子，請至「排程作業」頁使用「立即執行」的重新分析模式。', 'info');

        if (sameOpening()) ruleModal.hide();
        await reload();
    } catch (error) {
        if (error?.status === 409 && sameOpening()) showRuleConflict();
        else reportSaveFailure(error, sameOpening, draft.id);
    } finally {
        sameOpening.done();
        restore();
    }
});

async function toggleEnabled(rule) {
    if (!rule.enabled && rule.platform === 'prtg' && rule.prtgRuleCode === 'disk_free_trend') {
        openRuleModal(rule);
        toast('已開啟編輯預覽；請確認目前門檻與日期頁面、完成草稿試算後再儲存啟用。', 'info');
        return;
    }
    if (!rule.enabled && rule.platform === 'prtg' && isTrendRuleCode(rule.prtgRuleCode)) {
        openRuleModal(rule);
        toast('已開啟編輯預覽；請確認目前門檻與日期頁面、完成草稿試算後再儲存啟用。', 'info');
        return;
    }
    await api.put(`/api/rules/${encodeURIComponent(rule.id)}/enabled`, { enabled: !rule.enabled });
    toast(`已${rule.enabled ? '停用' : '啟用'}規則 ${rule.id}`, 'success');
    await reload();
}

async function deleteRule(rule) {
    const suppressionCount = suppressions.filter(s => s.ruleId === rule.id).length;

    const confirmed = await confirmAction({
        title: '刪除自訂規則',
        message: `將刪除規則「${rule.id}」（${rule.description}）` +
                 (suppressionCount > 0 ? `及其 ${suppressionCount} 筆抑制設定` : '') +
                 '。此操作無法復原。',
        confirmText: '刪除'
    });
    if (!confirmed) return;

    await api.delete(`/api/rules/${encodeURIComponent(rule.id)}`);
    toast(`已刪除規則 ${rule.id}`, 'success');
    await reload();
}

// ── 回復預設 ─────────────────────────────────────────────────────────────────

async function openRestoreModal(rule) {
    restoringRuleId = rule.id;
    const body = document.getElementById('restore-body');
    renderLoading(body, 3);
    restoreModal.show();
    const sameOpening = holdOpening(document.getElementById('restore-modal'));
    sameOpening.done();   // 只是讀取，不算送出中

    const preview = await api.get(`/api/rules/${encodeURIComponent(rule.id)}/restore-preview`);
    if (!sameOpening()) return;   // 晚到的差異不畫進後開的視窗
    body.replaceChildren();

    if (preview.differences.length === 0) {
        body.appendChild(validationNote('info', '目前內容與程式內建預設相同，回復不會有任何變化。', []));
        return;
    }

    const note = document.createElement('div');
    note.className = 'lf-text-meta mb-2';
    note.textContent = '回復只還原規則內容，會保留您目前的啟用/停用設定。';
    body.appendChild(note);

    const wrap = document.createElement('div');
    renderTable(wrap, {
        columns: [
            { title: '欄位', render: diff => diff.field },
            { title: '目前內容', render: diff => diff.current || '（空）' },
            {
                title: '內建預設',
                render: diff => diff.seed || '（空）'
            }
        ],
        rows: preview.differences
    });
    body.appendChild(wrap);
}

document.getElementById('restore-confirm').addEventListener('click', async () => {
    const restoreElement = document.getElementById('restore-modal');
    const restore = withBusy(document.getElementById('restore-confirm'), '回復中', restoreElement);
    const sameOpening = holdOpening(restoreElement);
    const ruleId = restoringRuleId;
    try {
        await api.post(`/api/rules/${encodeURIComponent(ruleId)}/restore`, undefined, { silent: true });
        toast(`已將 ${ruleId} 回復為內建預設`, 'success');
        if (sameOpening()) restoreModal.hide();
        await reload();
    } catch (error) {
        reportSaveFailure(error, sameOpening, `回復 ${ruleId} 為預設`, { form: false });
    } finally {
        sameOpening.done();
        restore();
    }
});

// ── 抑制 ─────────────────────────────────────────────────────────────────────

async function openSuppressModal(rule) {
    suppressingRuleId = rule.id;
    document.getElementById('suppress-modal-title').textContent = `抑制告警：${rule.id}`;
    document.getElementById('suppress-reason').value = '';
    document.getElementById('suppress-days').value = '';
    document.getElementById('suppress-scope').value = 'Host';
    ensureHostSelectWidget(rule.platform);
    await Promise.all([ensureGroupOptions(), refreshSuppressionsForModal()]);
    populateGroupOptions();
    updateSuppressScopeVisibility();
    updateExistingSuppression();
    suppressModal.show();
}

/** 別人可能剛建立或解除，開窗時重讀一次；讀不到就用手上的，後端仍會以 409 擋下覆蓋 */
async function refreshSuppressionsForModal() {
    try {
        suppressions = await api.get('/api/rules/suppressions');
    } catch {
        // api.js 已以 toast 顯示錯誤
    }
}

/** 視窗目前寫出的舊筆：按「取代」取代的就是它 */
let shownSuppression = null;

/** 依目前選的範圍與目標重新比對，有未到期的舊筆就寫出來、送出鈕改成「取代」 */
function updateExistingSuppression() {
    shownSuppression = findActive(suppressions, {
        ruleId: suppressingRuleId,
        scope: document.getElementById('suppress-scope').value,
        host: (hostSelectWidget?.getValue() ?? '').trim(),
        hostGroupId: document.getElementById('suppress-group').value
    });
    const box = document.getElementById('suppress-existing');
    if (shownSuppression) {
        box.replaceChildren(statusNote('warning', `${existingSuppressionText(shownSuppression)}建立後會取代它。`));
    }
    reveal(box, shownSuppression !== null);
    document.getElementById('suppress-submit').textContent = shownSuppression ? '取代' : '建立抑制';
}

/** 主機搜尋型選取器（回饋十五輪 B-2）：首次開啟時建立掛載，之後每次開 modal 只需 reset
 * 換平台／清空選取，不必重新建立 DOM——與 group 下拉（一次載入全部）刻意不同，
 * 主機清單改伺服器端搜尋，見 searchableHostSelect 的文件說明。 */
function ensureHostSelectWidget(platform) {
    if (!hostSelectWidget) {
        hostSelectWidget = searchableHostSelect({ platform, onChange: () => updateExistingSuppression() });
        document.getElementById('suppress-host-select').appendChild(hostSelectWidget.element);
    } else {
        hostSelectWidget.reset(platform);
    }
}

/** 首次開啟抑制 modal 時載入主機群組清單（回饋十三輪 F，範圍選「主機群組」時用）。
 * 與群組管理頁同一端點、同 Maintain 權限，不分平台——一個群組本來就可能混合 Windows／Linux 主機。 */
async function ensureGroupOptions() {
    if (groupOptions) return;
    try {
        const result = await api.get('/api/admin/host-groups');
        groupOptions = result.filter(g => g.active);
    } catch {
        groupOptions = [];
    }
}

function populateGroupOptions() {
    const select = document.getElementById('suppress-group');
    select.replaceChildren();

    const placeholder = document.createElement('option');
    placeholder.value = '';
    placeholder.textContent = '請選擇主機群組…';
    select.appendChild(placeholder);

    for (const group of (groupOptions ?? [])) {
        const option = document.createElement('option');
        option.value = String(group.groupId);
        option.textContent = group.groupName;
        select.appendChild(option);
    }
}

/** Site 範圍預設帶到期日而非永久（回饋十四輪 C1）：全站抑制影響面最大，「忘記解除」的
 * 代價也最高，30 天後自動失效比預設永久更安全；使用者仍可手動清空欄位改回永久。 */
const DEFAULT_SITE_SUPPRESSION_DAYS = 30;

/** 範圍下拉切換時，只顯示對應的目標欄位——三選一，其餘兩個連同其必填語意一起隱藏 */
function updateSuppressScopeVisibility() {
    const scope = document.getElementById('suppress-scope').value;
    swap(document.getElementById('suppress-target'), () => {
        reveal(document.getElementById('suppress-host-wrap'), scope === 'Host');
        reveal(document.getElementById('suppress-group-wrap'), scope === 'Group');
        reveal(document.getElementById('suppress-site-wrap'), scope === 'Site');
    });

    const daysInput = document.getElementById('suppress-days');
    if (scope === 'Site' && !daysInput.value) {
        daysInput.value = DEFAULT_SITE_SUPPRESSION_DAYS;
    }
}
document.getElementById('suppress-scope').addEventListener('change', updateSuppressScopeVisibility);
document.getElementById('suppress-scope').addEventListener('change', updateExistingSuppression);
document.getElementById('suppress-group').addEventListener('change', updateExistingSuppression);

/** 送出前的影響面預覽（回饋十四輪 C1）：Group／Site 一鍵就能讓一條規則在大量主機上噤聲，
 * 畫面上原本沒有任何規模提示——送出前先讓人看到「會影響幾台主機、過去這條規則在這些
 * 主機上命中過幾次」再確認。Host 範圍本來就只影響單台主機，不需要這道關卡。
 * 預覽本身失敗（如網路問題）不擋抑制流程——api.js 已經以 toast 顯示過錯誤，這裡只是
 * 少了規模資訊可看，不代表抑制設定本身不能送出。 */
async function confirmSuppressionScope(scope, hostGroupId, sameOpening) {
    if (scope !== 'Group' && scope !== 'Site') return true;

    const params = new URLSearchParams({ scope });
    if (scope === 'Group') params.set('hostGroupId', hostGroupId);

    let preview = null;
    try {
        preview = await api.get(`/api/rules/${encodeURIComponent(suppressingRuleId)}/suppression-preview?${params.toString()}`);
    } catch {
        return true;
    }
    if (!sameOpening()) return true;   // 視窗已經換人：不問，由送出前那一關擋下

    const approxNote = preview.approximateForLinux
        ? '（Linux 規則以同來源程式合計，實際命中此規則的次數可能略低）'
        : preview.approximateForPrtg
            ? '（PRTG 僅按同規則代碼彙總歷史列，未區分分類、sensor 或資料品質；屬粗略歷史估算，不能視為精確影響）' : '';
    return confirmAction({
        title: '確認抑制範圍',
        message: `此抑制將影響 ${preview.affectedHostCount} 台主機；過去 ${preview.windowDays} 天，` +
                 `這條規則在這些主機上共命中 ${preview.recentHitCount} 次${approxNote}。確定要繼續嗎？`,
        confirmText: '確定抑制',
        confirmVariant: 'primary'
    });
}

document.getElementById('suppress-form').addEventListener('submit', async event => {
    event.preventDefault();

    const scope = document.getElementById('suppress-scope').value;
    const host = (hostSelectWidget?.getValue() ?? '').trim();
    const hostGroupId = document.getElementById('suppress-group').value;
    const reason = document.getElementById('suppress-reason').value.trim();

    if (!reason) {
        toast('請填寫原因', 'warning');
        return;
    }
    if (scope === 'Host' && !host) {
        toast('請選擇主機', 'warning');
        return;
    }
    if (scope === 'Group' && !hostGroupId) {
        toast('請選擇主機群組', 'warning');
        return;
    }

    const suppressElement = document.getElementById('suppress-modal');
    const restore = withBusy(document.querySelector('#suppress-form button[type="submit"]'), '建立中', suppressElement);
    const sameOpening = holdOpening(suppressElement);
    const ruleId = suppressingRuleId;
    const days = document.getElementById('suppress-days').value;
    // 視窗寫出舊筆、按的是「取代」才帶那一筆的建立時間
    const replacesCreatedAt = shownSuppression?.createdAt;
    let closedOnSuccess = false;
    try {
        if (!await confirmSuppressionScope(scope, hostGroupId, sameOpening)) return;
        if (!sameOpening()) {
            toast(`沒有建立 ${ruleId} 的抑制：還沒送出，視窗就關掉了`, 'warning', 0);
            return;
        }

        const blocked = await submitSuppression(`/api/rules/${encodeURIComponent(ruleId)}/suppressions`, {
            scope,
            host: scope === 'Host' ? host : null,
            hostGroupId: scope === 'Group' ? Number(hostGroupId) : null,
            reason,
            days: days ? Number(days) : null,
            replacesCreatedAt
        });
        if (blocked !== null) {
            // 別人剛建立或換掉的：讓視窗寫出那一筆，使用者看過再按「取代」
            suppressions = blocked.list;
            if (!sameOpening()) toast(`沒有建立 ${ruleId} 的抑制。${existingSuppressionText(blocked.old)}`, 'warning', 0);
            return;
        }

        toast(`${replacesCreatedAt ? '已取代' : '已建立'}抑制設定 ${ruleId}`, 'success');
        closedOnSuccess = sameOpening();   // 要在 hide() 之前問，關掉就算下一次開啟了
        if (sameOpening()) suppressModal.hide();
        await reload();
    } catch (error) {
        reportSaveFailure(error, sameOpening, ruleId);
    } finally {
        sameOpening.done();
        restore();
        // 被舊筆擋下時清單換過了，依現在的內容重算提示與按鈕字。
        // 建立成功、視窗正在收起時不算，否則淡出中會閃出剛建立的那一筆
        if (!closedOnSuccess || suppressElement.classList.contains('show')) updateExistingSuppression();
    }
});

/** 目標欄的顯示文字（回饋十五輪 A）：Rule 顯示規則 Id，其餘三型顯示建立時記錄的人話標籤 */
function suppressionTargetLabel(s) {
    return s.targetType === 'Rule' || !s.targetType ? s.ruleId : (s.targetLabel ?? '（未命名）');
}

/** 目標型別中文（回饋十五輪 A）：清單頁需要一眼分辨這筆抑制掛在規則、簽章、關聯模式還是總量上 */
const TARGET_TYPE_NAMES = { Rule: '規則', Signature: '簽章', Correlation: '關聯模式', Volume: '總量' };

const SUPPRESSION_COLUMNS = [
    {
        title: '目標', sortKey: 'targetLabel', sortValue: s => suppressionTargetLabel(s),
        render: s => targetCell(s)
    },
    {
        title: '平台', sortKey: 'platform', sortValue: s => s.platform ?? '',
        // Volume 目標不分平台（總量統計不區分來源作業系統），platform 恆為 null——
        // 顯示「—」而不是預設猜成 Windows，誠實反映「這欄對這筆資料不適用」
        render: s => s.platform === 'linux' ? 'Linux' : s.platform === 'windows' ? 'Windows' : '—'
    },
    { title: '範圍', sortKey: 'scope', sortValue: s => s.scope, render: s => roleText('lf-text-meta', suppressionTargetText(s)) },
    { title: '原因', render: s => roleText('lf-text-meta', s.reason ?? '') },
    { title: '到期', className: 'lf-col-nowrap', sortKey: 'expiresAt', sortValue: s => s.expiresAt ? new Date(s.expiresAt).getTime() : Infinity, render: s => expiryCell(s) },
    {
        title: '建立人與時間', className: 'lf-col-nowrap', sortKey: 'createdAt', sortValue: s => new Date(s.createdAt).getTime(),
        render: s => creatorCell(s)
    },
    { title: '', className: 'text-end', render: s => removeSuppressionButton(s) }
];

function targetCell(s) {
    const wrap = document.createElement('div');
    const badge = statusBadge(TARGET_TYPE_NAMES[s.targetType] ?? '規則', 'neutral');
    badge.classList.add('me-1');
    wrap.appendChild(badge);
    wrap.appendChild(roleText('lf-text-title', suppressionTargetLabel(s)));
    if (s.retired) {
        wrap.appendChild(document.createTextNode(' '));
        wrap.appendChild(statusBadge('已退役', 'secondary', { title: '此關聯模式已移除，這筆抑制不再有作用，可刪除' }));
    }
    return wrap;
}

function renderSuppressions() {
    if (!rulesLoaded) return;   // 同 renderRules：不能說成「目前沒有抑制設定」
    let filtered = suppressions;
    // Volume 目標不分平台（platform 恆為 null）——套平台篩選時不該被任一邊排除，
    // 誠實反映「這欄對這筆資料不適用」而不是被平台篩選悄悄吃掉
    if (suppressionPlatform) filtered = filtered.filter(s => s.platform === suppressionPlatform || s.platform == null);
    if (suppressionTargetType) filtered = filtered.filter(s => (s.targetType ?? 'Rule') === suppressionTargetType);
    filtered = sortRows(filtered, SUPPRESSION_COLUMNS, suppressionSort);

    const totalPages = Math.max(1, Math.ceil(filtered.length / suppressionPageSize));
    if (suppressionPage > totalPages) suppressionPage = totalPages;
    const pageRows = filtered.slice((suppressionPage - 1) * suppressionPageSize, suppressionPage * suppressionPageSize);

    renderTable(suppressionList, {
        columns: SUPPRESSION_COLUMNS,
        rows: pageRows,
        sort: suppressionSort,
        onSort: (key, dir) => {
            suppressionSort = { key, dir };
            suppressionPage = 1;
            renderSuppressions();
        },
        empty: {
            title: '目前沒有抑制設定',
            hint: '若某條規則在某台主機、某個主機群組、甚至全站已確認是已知雜訊，可於規則列表的「抑制」建立。'
        }
    });

    renderPagination(document.getElementById('suppression-pager'), {
        page: suppressionPage,
        totalPages: filtered.length ? totalPages : 0,
        onPage: p => { suppressionPage = p; renderSuppressions(); },
        pageSize: suppressionPageSize,
        onPageSize: size => {
            suppressionPageSize = size;
            savePageSize('suppressions', size);
            suppressionPage = 1;
            renderSuppressions();
        }
    });
}

function creatorCell(suppression) {
    const cell = document.createElement('div');
    for (const text of [suppression.suppressedBy || '—', formatDateTime(suppression.createdAt)]) {
        const line = roleText('lf-text-meta', text);
        line.classList.add('d-block');
        cell.appendChild(line);
    }
    return cell;
}

function expiryCell(suppression) {
    const span = document.createElement('span');

    if (!suppression.expiresAt) {
        span.textContent = '永久（直到手動解除）';
        return span;
    }

    span.textContent = formatDate(suppression.lastValidDate);
    if (suppression.isExpired) {
        // 到期後不自動清理、只是恢復告警——這裡標示出來讓人知道可以清掉了
        span.className = 'lf-text-meta';
        span.textContent += '（已到期，告警已恢復）';
    }
    return span;
}

function removeSuppressionButton(suppression) {
    return button('解除', { variant: 'outline-danger', icon: 'trash', onClick: async () => {
        const targetTypeName = TARGET_TYPE_NAMES[suppression.targetType] ?? '規則';
        const confirmed = await confirmAction({
            title: '解除抑制',
            message: `解除後，${targetTypeName}「${suppressionTargetLabel(suppression)}」於${suppressionTargetText(suppression)}的告警將恢復。`,
            confirmText: '解除',
            confirmVariant: 'primary'
        });
        if (!confirmed) return;

        // 統一走 /api/suppressions（回饋十五輪 A-6）：四型共用同一個解除端點，targetType 決定
        // 後端要認哪個目標欄位——Rule 帶 ruleId 走這裡效果與舊的 /api/rules/{id}/suppressions
        // 完全一樣（同一個 service 方法），不需要前端自己分兩條路。
        // 範圍改用 query string（回饋十三輪 F）：Group/Site 沒有「host」可放進 path segment
        const params = new URLSearchParams({ targetType: suppression.targetType ?? 'Rule', scope: suppression.scope });
        if (suppression.ruleId) params.set('ruleId', suppression.ruleId);
        if (suppression.signatureKey) params.set('signatureKey', suppression.signatureKey);
        if (suppression.correlationPatternId) params.set('correlationPatternId', suppression.correlationPatternId);
        if (suppression.volumeKind) params.set('volumeKind', suppression.volumeKind);
        if (suppression.scope === 'Host') params.set('host', suppression.host);
        if (suppression.scope === 'Group') params.set('hostGroupId', String(suppression.hostGroupId));

        await api.delete(`/api/suppressions?${params.toString()}`);
        toast('已解除抑制', 'success');
        await reload();
    } });
}

document.getElementById('btn-new-rule').addEventListener('click', () => openRuleModal(null));
document.getElementById('rule-search').addEventListener('input', () => { rulePage = 1; renderRules(); });

// 詳情頁「誤報」提示連結帶 ?search= 過來（§5.1 D-1 #6）：直接定位到那條規則
const searchParam = new URLSearchParams(location.search).get('search');
if (searchParam) document.getElementById('rule-search').value = searchParam;

updateSearchPlaceholder();
setupToolbar();
reload();

// ── 內建規則升級（docs/archive/WEB-SCHEDULER-PLAN.md §1.4.9，承接 --import-rules）──────

const ruleImportModal = new bootstrap.Modal(document.getElementById('rule-import-modal'));

async function checkRuleImportStatus() {
    const status = await api.get('/api/rules/import-status', { silent: true }).catch(() => null);

    const banner = document.getElementById('rule-import-banner');
    const previewButton = document.getElementById('rule-import-preview-btn');
    if (!status) {
        // 取不到更新狀態不影響規則維護本身，但不能完全無聲：降級說明讓管理者知道這條資訊缺席
        document.getElementById('rule-import-banner-text').textContent =
            '無法取得內建規則更新狀態，其餘功能仍可使用。';
        previewButton.classList.add('d-none');
        banner.classList.remove('d-none');
        return;
    }

    previewButton.classList.remove('d-none');
    if (status.hasUpdate) {
        document.getElementById('rule-import-banner-text').textContent =
            `內建規則有更新（v${status.currentSeedVersion} → v${status.latestSeedVersion}）。套用後，新增或更新的規則才會生效；可先按「預覽差異」看會改哪些。`;
        banner.classList.remove('d-none');
    } else {
        banner.classList.add('d-none');
    }
}

document.getElementById('rule-import-preview-btn').addEventListener('click', () => {
    document.getElementById('rule-import-overwrite').checked = false;
    loadRuleImportPreview();
    ruleImportModal.show();
});

document.getElementById('rule-import-overwrite').addEventListener('change', loadRuleImportPreview);

async function loadRuleImportPreview() {
    const overwrite = document.getElementById('rule-import-overwrite').checked;
    const summaryEl = document.getElementById('rule-import-summary');
    const itemsEl = document.getElementById('rule-import-items');
    const applyButton = document.getElementById('rule-import-apply-btn');

    renderSpinner(summaryEl);
    itemsEl.replaceChildren();
    applyButton.disabled = true;

    const preview = await api.get(`/api/rules/import-preview?overwriteBuiltin=${overwrite}`, { silent: true }).catch(() => null);
    if (!preview) {
        summaryEl.textContent = '載入預覽失敗，請重新開啟這個對話框再試一次。';
        return;
    }

    summaryEl.textContent =
        `將新增 ${preview.added}、將更新 ${preview.updated}、略過 ${preview.skipped}、衝突 ${preview.conflicts}`;

    renderTable(itemsEl, {
        columns: [
            { title: 'Id', render: i => i.id },
            { title: '動作', render: i => importActionBadge(i.action, i.actionText) },
            { title: '說明', render: i => i.detail }
        ],
        rows: preview.items,
        empty: { title: '目前規則庫已與內建種子完全一致', hint: '沒有任何規則需要新增或更新。' }
    });

    applyButton.disabled = preview.added === 0 && preview.updated === 0;
}

function importActionBadge(action, text) {
    const variants = {
        added: 'success', updated: 'primary', skipped_unchanged: 'light',
        skipped_modified: 'warning', conflict: 'danger'
    };
    const span = document.createElement('span');
    span.className = `lf-badge lf-badge--${variants[action] ?? 'secondary'}`;
    span.textContent = text;
    return span;
}

function clearRuleImportWarnings() {
    document.getElementById('rule-import-warnings')?.replaceChildren();
}

/** 套用後的驗證警告：清單逐條列出（textContent），沒有警告就清空這個區塊 */
function renderRuleImportWarnings(warnings) {
    const box = document.getElementById('rule-import-warnings');
    if (!box) return;
    if (!warnings || warnings.length === 0) {
        box.replaceChildren();
        return;
    }
    const list = document.createElement('ul');
    list.className = 'mb-3 ps-3';
    for (const warning of warnings) {
        const item = document.createElement('li');
        item.textContent = warning;
        list.appendChild(item);
    }
    const note = statusNote('warning', `套用完成，另有 ${warnings.length} 項驗證警告（遮蔽偵測或不合格被跳過的規則）；不影響已套用的規則，請檢視後視需要調整。`);
    box.replaceChildren(note, list);
}

async function applyRuleImport() {
    const overwrite = document.getElementById('rule-import-overwrite').checked;
    const applyButton = document.getElementById('rule-import-apply-btn');
    const importElement = document.getElementById('rule-import-modal');
    const restore = withBusy(applyButton, '套用中', importElement);
    const sameOpening = holdOpening(importElement);
    try {
        const result = await api.post('/api/rules/import-apply', { overwriteBuiltin: overwrite }, { silent: true });
        toast(
            `已套用內建規則升級：新增 ${result.added}、更新 ${result.updated}` +
            (result.warnings.length > 0 ? `（另有 ${result.warnings.length} 項驗證警告，見頁面上方）` : ''),
            'success'
        );
        toast('規則變更只影響之後的分析；如需回溯套用到過去的日子，請至「排程作業」頁使用「立即執行」的重新分析模式。', 'info');

        if (sameOpening()) ruleImportModal.hide();
        await checkRuleImportStatus();
        await reload();
        // 警告是非阻斷性資訊（遮蔽偵測／規則不合格被跳過），不塞進 toast 洗版：
        // 留在頁面上方的說明區（純文字），管理者不必打開瀏覽器主控台就能看；
        // 要在套用後那次重新載入之後才畫（load 會清掉舊警告），下一次重新載入再清掉
        renderRuleImportWarnings(result.warnings);
    } catch (error) {
        reportSaveFailure(error, sameOpening, '內建規則升級');
    } finally {
        sameOpening.done();
        restore();
    }
}

document.getElementById('rule-import-apply-btn').addEventListener('click', applyRuleImport);

checkRuleImportStatus();
renderAlertToolsTable(document.getElementById('suppression-alert-tools'));
