/**
 * 報表（docs/WEB-SPEC.md §9.6）——主管與更高階主管看的期間面。
 *
 * 同一頁三個視角（分段控制，網址 view=）：總覽（這支檔案）、處理成效（reports-effectiveness.js）、
 * 問題類型（reports-category.js）。處理成效與問題類型延後載入——切過去才打各自的端點；期間條件改變時
 * 只重載目前的視角，其他視角標記為待重載。各視角的載入序號守門與列印補載入在 reports-common.js。
 *
 * 總覽的版面由上而下就是閱讀順序：現在是什麼情況（結論句、三個數字）→ 該注意誰（主機、問題兩份清單）
 * → 有沒有在變好（走勢）。
 *
 * §8.4 的驗收標準在這頁兌現：**任何一個數字，最多兩次點擊就能看到組成它的風險日清單**。
 * 實作方式是「組出帶篩選條件的網址再導頁」——問題查詢頁已支援 URL 同步，
 * 所以下鑽不需要在明細端寫任何程式碼。
 *
 * 結構約定（大螢幕模式與重新整理依賴它）：
 *   - 資料只經 loadReport() 載入（序號守門），載入成功後呼叫 renderAll()；
 *   - 結論句、清單與圖表的建立集中在 renderCharts()，要重畫整頁只呼叫 renderAll()；
 *   - 工具列（#report-toolbar）、三個數字（#report-kpi-area）、清單與走勢（#report-charts）各自可單獨隱藏。
 */

import { api as baseApi, getDisplaySettings, clearDisplaySettingsCache } from '../core/api.js';
import { appUrl, recordsUrl } from '../core/paths.js';
import { kpiStrip, toast, guardLoad, renderLoading, button, cssVar, helpIcon, isRefreshing } from '../core/ui.js';
import { formatNumber, categoryName, toLocalDateString } from '../core/format.js';
import * as chartLib from '../core/charts.js';
import { bindRangeChips, rangeFromDays, rangeProblem, setActiveChip } from '../core/date-range.js';
import { registerAiPage } from '../core/ai-assistant.js';
import { aiPlainText } from '../core/markdown-lite.js';
import { createSeqGuard } from '../core/async-guards.js';
import { filterDisclosure, roleText, fact, metaLine } from '../core/elements.js';
import { createWall } from './reports-wall.js';
import {
    VIEWS, viewFromSearch, searchWithView, normalizeView, REPORT_MAX_DAYS, createViewState, loadViewData,
    printAllViews, createWallViewKeeper
} from './reports-common.js';
import { createEffectivenessView } from './reports-effectiveness.js';
import { createCategoryView } from './reports-category.js';

let currentData = null;
// 三個視角各自的載入狀態（序號守門、是否載入過、是否失敗、是否待重載）；總覽的資料在 currentData
const views = { overview: createViewState(), effectiveness: createViewState(), category: createViewState() };
// 保留天數來自第一次 summary 回覆；在那之前不做自動切換（寫死一個猜測值反而會猜錯）
let retentionDays = null;

// 「長區間」門檻：區間夠長才值得看年比而不是前一期。這是區間長度的語意，
// 與保留天數無關（以往這兩件事被混在同一個 180）
const LONG_RANGE_DAYS = 180;
// docs/archive/FEEDBACK-3-PLAN.md #8：資料母體已在後端 RecordRepository 過濾（KPI/排行表格數值
// 本來就正確），只有趨勢圖需要主動隱藏被藏等級的 series——否則圖例仍會列出一組
// 但整組恆為 0，容易被誤讀成「這期間真的沒有中風險日」而不是「被設定藏起來」
let visibleDayRisk = new Set(['高', '中', '低']);
const chartInstances = {};

// 處理狀態顯示範圍（§5）：單選，存 URL（可分享）；不入 localStorage——報表以「全部」為誠實預設
let currentScope = new URLSearchParams(location.search).get('handlingScope') || 'all';
// 使用者點了 chip 但尚未載入成功的範圍：查詢先用它，成功後才成為 currentScope、chip 才亮起
let requestedScope = null;

// 目前選的是哪一顆快捷期間（天數）；手動改日期後為 null（＝自訂期間）
let activePresetDays = null;
// 畫面上的資料是用哪個快捷期間與比較模式取回的（載入成功時記下）。條件文字只讀這份：
// 直接讀輸入欄的話，改了還沒按「套用」的值會被重繪（進大螢幕、視窗縮放）畫成已套用
let appliedView = { presetDays: null, compare: 'previous' };
// 「更多條件」揭露鈕（setupMoreFilters 建立）；條件變動後 refresh() 更新已套用數
let filterMore = null;

// ── 大螢幕模式的轉接（狀態機與排程在 reports-wall.js，見 §9.6「大螢幕模式」）──────────────

/** 大螢幕模式下 API 錯誤不跳 toast：沒有人在操作，通知只會在畫面上堆積；失敗狀態由標頭列呈現 */
const api = {
    ...baseApi,   // 其他方法照原樣，只覆寫 get
    get: (url, options) => baseApi.get(url, wall.isActive() ? { ...options, silent: true } : options)
};

// 本次重繪要不要做圖表進場動畫（renderAll 依模式決定）
let chartAnimate = true;

/** 圖表包裝層外加一道轉接：大螢幕模式生效時圖表不可下鑽；自動更新與縮放的重繪不做進場動畫 */
const charts = {
    ...chartLib,
    bar: (canvas, spec) => chartLib.bar(canvas, adaptChartSpec(spec)),
    line: (canvas, spec) => chartLib.line(canvas, adaptChartSpec(spec))
};

function adaptChartSpec(spec) {
    const adapted = { ...spec };
    if (wall.isActive()) delete adapted.drillTo;
    if (!chartAnimate) adapted.options = { ...spec.options, animation: false };
    return adapted;
}

/**
 * 總覽的載入入口（其他視角走 loadOtherView）。
 * 區間檢查先做、再放骨架列（回饋第 45 輪 B7）：這頁的 summary 是全站最慢的查詢之一，
 * 過去按下查詢到資料回來之間畫面完全沒有變化，使用者只能猜有沒有按到。
 * 檢查不過是直接 return，順序反了會留下一片永遠不會被換掉的骨架列。
 */
async function load() {
    const from = document.getElementById('report-from').value;
    const to = document.getElementById('report-to').value;

    const problem = rangeProblem(from, to, { maxDays: REPORT_MAX_DAYS });
    if (problem) {
        requestedScope = null;   // 沒發出查詢就不留下想切的範圍，否則之後按「查詢」會用沒亮起的範圍
        toast(problem, 'danger');
        return;
    }

    const kpiContainer = document.getElementById('report-kpi');
    // 整個視角都跟著條件變：重查中一起停用
    renderLoading(kpiContainer, 4, { refresh: true, busy: document.getElementById('view-overview') });
    // loadReport 成功渲染才回傳 true；失敗或被新查詢取代時 chip 不動，維持上一次成功的範圍
    if (await guardLoad(kpiContainer, loadReportOrClear)) syncScopeChips();
}

/**
 * 使用者查詢失敗時，上一次的結論、期間、清單與圖表一起收掉：只換三個數字的位置，主管會照著舊數字講。
 * 大螢幕自動更新直接呼叫 loadReport，失敗時照舊保留畫面（標頭列另有提示）。
 */
async function loadReportOrClear() {
    try {
        return await loadReport();
    } catch (err) {
        currentData = null;
        aiPage?.refresh();
        document.getElementById('view-overview').classList.add('lf-report-view--pending');
        // 期間文字是三個視角共用的：已切到別的視角時，上面寫的是那個視角的期間
        if (currentView === 'overview') {
            for (const id of ['report-period-title', 'report-period-meta', 'wall-period-title', 'wall-period-meta']) {
                document.getElementById(id).textContent = '';
            }
        }
        throw err;
    }
}

const reportGuard = createSeqGuard();   // 連按查詢或切換範圍時，慢的舊回應不得蓋掉新結果

/** 實際的取數與渲染；失敗與重試由 load() 的 guardLoad 負責 */
async function loadReport() {
    const scope = requestedScope ?? currentScope;
    const from = document.getElementById('report-from').value;
    const to = document.getElementById('report-to').value;
    const compare = document.getElementById('report-compare').value;
    const presetAtRequest = activePresetDays;

    const seq = reportGuard.next();
    views.overview.dirty = false;   // 發出時就清：在途期間別的視角改了期間，重新標上的待重載不能被這次回應抹掉
    let data;
    let displaySettings;
    try {
        [data, displaySettings] = await Promise.all([
            // 報表允許 366 天區間、非「全部」範圍走記憶體推導，大站台會超過預設 60 秒
            api.get(`/api/reports/summary?from=${from}&to=${to}&handlingScope=${scope}&compare=${compare}`, { timeoutMs: 180000 }),
            getDisplaySettings()
        ]);
    } catch (err) {
        // 過期請求的失敗不處理：失敗態只該屬於最新一次查詢
        if (!reportGuard.isCurrent(seq)) return;
        requestedScope = null;   // 失敗時 chip 與資料都停在上次成功的範圍，不留下沒生效的選擇
        views.overview.dirty = true;   // 畫面上仍是舊條件的資料，切回總覽要再載入
        // 紙上的標題要跟著這次查的期間：另外兩個視角印出來的就是這一期
        if (currentView === 'overview') document.getElementById('print-title').textContent = printTitle(from, to);
        throw err;
    }
    // 回應回來時已有更新的查詢就整份丟掉，不得寫入任何頁面狀態
    if (!reportGuard.isCurrent(seq)) return;
    currentData = data;
    appliedView = { presetDays: presetAtRequest, compare };
    retentionDays = data.retentionDays ?? retentionDays;
    updateYoyOptionLabel();
    // 範圍只在載入成功後才生效，失敗時 chip 與 currentScope 都維持上一次成功的狀態
    currentScope = data.handlingScope || 'all';
    requestedScope = null;
    visibleDayRisk = new Set(displaySettings?.visibleDayRiskLevels ?? ['高', '中', '低']);
    // 要在重畫前拿掉：清單與圖表依看得到的高度排版
    document.getElementById('view-overview').classList.remove('lf-report-view--pending');

    // 同步 URL（可複製分享）：scope=all 時不留參數，保持網址乾淨
    const params = new URLSearchParams(location.search);
    if (currentScope === 'all') params.delete('handlingScope'); else params.set('handlingScope', currentScope);
    history.replaceState(null, '', params.toString() ? `?${params}` : location.pathname);

    renderAll(true);
    return true;
}

const SCOPE_LABEL = { unresolved: '未結案', open: '未處理', unassigned: '未指派' };

/** 列印標題：三個視角一起印，顯示範圍只套用在總覽，紙上要寫明（畫面上的提示在不列印的切換列裡） */
function printTitle(from, to) {
    return `LogForesight 風險報表　${from} ～ ${to}` +
        (currentScope !== 'all' ? `（總覽：${SCOPE_LABEL[currentScope]}；處理成效與問題類型不套用顯示範圍）` : '');
}

/** 列印頁首的第二行：紙離開畫面後，要看得出這份報表是什麼時候、用什麼條件產生的 */
function writePrintMeta() {
    // 總覽沒載成功時手上可能是上一期的資料，不能拿它的日期充數；還沒查過就不寫這一項
    const { failed } = views.overview;
    const data = failed ? null : currentData;
    const now = new Date();
    const time = `${String(now.getHours()).padStart(2, '0')}:${String(now.getMinutes()).padStart(2, '0')}`;
    const slashed = date => date.replaceAll('-', '/');
    document.getElementById('print-meta').textContent = [
        `產製時間 ${slashed(toLocalDateString(now))} ${time}`,
        (failed || data) && `資料最後更新 ${!data ? '未能載入' : data.coverage?.dataThrough ? slashed(data.coverage.dataThrough) : '無資料'}`,
        `顯示範圍 ${SCOPE_LABEL[currentScope] ?? '全部'}`,
        `比較方式 ${(data?.comparisonMode ?? appliedView.compare) === 'yoy' ? '對比去年同期' : '對比前一期'}`
    ].filter(Boolean).join('　');
}

/** 依 scope 附加到下鑽 URL 的處理狀態條件——點進去的清單筆數與卡片數字對得上（§5） */
function scopeDrillParams() {
    if (currentScope === 'unresolved') return '&statuses=open,in_progress';
    if (currentScope === 'open') return '&statuses=open';
    if (currentScope === 'unassigned') return '&unassigned=true';
    return '';
}

/**
 * 重畫整頁的唯一入口（依 currentData）：工具列的條件文字、三個數字、結論句、清單與圖表。
 * 重新整理或切換大螢幕模式時只呼叫它，不必各自記得要重畫哪些區塊。
 * loaded：這次重繪來自一次成功載入（而非縮放或切換模式），完成後通知大螢幕記下更新時間。
 */
function renderAll(loaded = false) {
    // 重查中進出大螢幕、縮放視窗：不把上一期的數字畫回去，那會提早解除停用
    if (!loaded && isRefreshing(document.getElementById('view-overview'))) return;
    // 大螢幕模式下，首次成功載入之後的重繪（自動更新、視窗縮放）只換數字與圖，不做進場動畫
    chartAnimate = !(wall.isActive() && wall.status().loads > 0);
    renderToolbarSummary();
    renderKpi();
    renderCharts();
    if (loaded) {
        views.overview.loaded = true;   // 總覽跟著這次成功載入更新（含大螢幕自動更新）；待重載標記在發出請求時已清
        views.overview.failed = false;
        // 列印補載入失敗時標上的「此部分未能載入」要跟著清掉，否則之後重載成功、再列印仍只印那一句
        document.getElementById('view-overview').classList.remove('lf-report-view--failed');
        // 列印補載入隱藏中的總覽時不動共用的標題與期間（那些屬於目前顯示的視角）
        if (currentView === 'overview') {
            document.getElementById('print-title').textContent = printTitle(currentData.from, currentData.to);
            noteAppliedRange(currentData.from, currentData.to);
        }
        wall.dataLoaded();
    }
}

// ── 工具列 ───────────────────────────────────────────────────────────────────

const PRESET_TITLES = { 1: '昨日', 7: '近 7 天', 30: '近 30 天', 90: '近 90 天' };

function shortDate(date, withYear) {
    return withYear ? date.replaceAll('-', '/') : date.slice(5).replace('-', '/');
}

/**
 * 工具列左側「目前條件」的兩段文字（純函式）：期間名稱（醒目）＋日期、比較基準與非「全部」的顯示範圍（次要）。
 * 例：「近 30 天」＋「10/12–11/10 · 對比前一期」；跨年的區間日期帶年份，避免 01/05–12/20 這種讀不出年的寫法。
 */
function periodSummary({ presetDays, from, to, compare, scope }) {
    const title = PRESET_TITLES[presetDays] ?? '自訂期間';
    const withYear = from.slice(0, 4) !== to.slice(0, 4);
    const range = from === to
        ? shortDate(from, withYear)
        : `${shortDate(from, withYear)}–${shortDate(to, withYear)}`;
    const parts = [range, compare === 'yoy' ? '對比去年同期' : '對比前一期'];
    if (scope && scope !== 'all' && SCOPE_LABEL[scope]) parts.push(`僅${SCOPE_LABEL[scope]}`);
    return { title, meta: parts.join(' · ') };
}

/** range：要顯示的起訖（預設取總覽資料；處理成效、問題類型視角傳入自己回應的起訖） */
function renderToolbarSummary(range = currentData) {
    const summary = periodSummary({
        presetDays: appliedView.presetDays,
        from: range.from,
        to: range.to,
        compare: appliedView.compare,
        scope: currentScope
    });
    document.getElementById('report-period-title').textContent = summary.title;
    document.getElementById('report-period-meta').textContent = summary.meta;
    // 大螢幕標頭列顯示同一份條件文字
    document.getElementById('wall-period-title').textContent = summary.title;
    document.getElementById('wall-period-meta').textContent = summary.meta;
    filterMore?.refresh();
}

/** 「更多條件」已套用幾個：自訂日期 1、比較模式非預設 1、顯示範圍非「全部」1 */
function appliedFilterCount() {
    let count = 0;
    if (activePresetDays == null) count++;
    const days = rangeDays(document.getElementById('report-from').value, document.getElementById('report-to').value);
    if (document.getElementById('report-compare').value !== defaultCompareFor(days)) count++;
    if ((requestedScope ?? currentScope) !== 'all') count++;
    return count;
}

/** 次要條件收進「更多條件」：進頁已有套用中的條件（網址帶範圍、自訂日期）就預設展開 */
function setupMoreFilters() {
    const panel = document.getElementById('report-filter-panel');
    filterMore = filterDisclosure(panel, appliedFilterCount);
    document.getElementById('report-more-slot').replaceWith(filterMore.button);
}

// ── 三個數字 ──────────────────────────────────────────────────────────────────

/** 還沒結案（兩倍寬）／高風險／出現過風險的主機 */
function renderKpi() {
    const container = document.getElementById('report-kpi');
    container.replaceChildren();

    const col = document.createElement('div');
    col.className = 'col-12';
    // 大螢幕上的數字不可點：卡片不帶下鑽網址，kpiStrip 就不會輸出連結
    const cards = buildKpiCards().map(card => (wall.isActive() ? { ...card, url: null } : card));
    const strip = kpiStrip([{ cards }], { singleRow: true });
    strip.classList.add('lf-report-kpi');
    col.appendChild(strip);
    container.appendChild(col);
}

/** 與比較期間的差，能不能比與差多少都由伺服器決定；null 就不寫 */
function compareSub(delta, unit) {
    const label = currentData.comparisonLabel;
    if (delta === null || delta === undefined) return undefined;
    return delta === 0 ? `和${label}一樣多` : `比${label}${delta > 0 ? '多' : '少'} ${formatNumber(Math.abs(delta))} ${unit}`;
}

/** 依主機的清單；那個視角不支援處理狀態條件，縮小顯示範圍時改連明細清單 */
function hostListUrl() {
    const range = { from: currentData.from, to: currentData.to };
    return currentScope === 'all'
        ? recordsUrl({ view: 'host', riskLevels: '高,中', ...range })
        : recordsUrl({ riskLevels: '高,中', ...range }) + scopeDrillParams();
}

/**
 * 「還沒結案」卡的副標：期間總數與高、中各幾筆（中風險被藏起來時只寫高）；顯示範圍是「全部」時再加處理進度。
 * 縮小範圍時資料已抽掉一部分，不能說成整體，也沒有進度可畫。
 */
function handlingSub(handling) {
    const box = document.createElement('div');
    box.className = 'lf-report-hand';
    const sum = field => currentData.trend.reduce((total, point) => total + point[field], 0);
    const levels = `高風險 ${formatNumber(sum('highRisk'))}${visibleDayRisk.has('中') ? `、中風險 ${formatNumber(sum('mediumRisk'))}` : ''}`;
    const total = handling.totalCount;
    const line = text => {
        const el = document.createElement('div');
        el.textContent = text;
        box.appendChild(el);
    };

    if (currentScope !== 'all') {
        // 只有「未指派」含已結案的；不寫出來，和上面沒結案的大數字會對不起來
        const includesClosed = currentScope === 'unassigned' ? '（含已結案）' : '';
        line(`符合「${SCOPE_LABEL[currentScope]}」的 ${formatNumber(total)} 筆${includesClosed}：${levels}`);
        return box;
    }
    line(`這段期間共 ${formatNumber(total)} 筆：${levels}`);
    if (total === 0) return box;

    const open = Math.max(total - handling.resolvedCount - handling.inProgressCount, 0);
    if (open === total) {
        line('還沒有任何一筆開始處理');
        return box;
    }

    const status = charts.statusColors();
    const bar = document.createElement('span');
    bar.className = 'lf-stack-bar';
    const legend = document.createElement('span');
    legend.className = 'lf-report-hand__legend';
    for (const [label, value, color] of [
        ['已處理', handling.resolvedCount, status.success],
        ['處理中', handling.inProgressCount, status.inProgress],
        ['未處理', open, status.unhandled]
    ]) {
        if (value > 0) {
            const segment = document.createElement('span');
            segment.className = 'lf-stack-bar__seg';
            segment.style.setProperty('--lf-share', String((value / total) * 100));
            segment.style.setProperty('--lf-swatch', color);
            bar.appendChild(segment);
        }
        const item = document.createElement('span');
        const dot = document.createElement('span');
        dot.className = 'lf-progress-dot';
        dot.style.setProperty('--lf-swatch', color);
        item.append(dot, document.createTextNode(`${label} ${formatNumber(value)}`));
        legend.appendChild(item);
    }
    box.append(bar, legend);
    return box;
}

/** 有寫數字的卡片，點進去那組條件查到的總數要等於卡上的數字 */
function buildKpiCards() {
    const kpi = currentData.kpi;
    const handling = currentData.handling;
    const range = { from: currentData.from, to: currentData.to };
    return [
        {
            label: '還沒結案（一台主機一天算一筆）',
            value: `${formatNumber(handling.openCount + handling.inProgressCount)} 筆`,
            sub: handlingSub(handling),
            // 網址自帶處理狀態條件，不能再附加 scopeDrillParams（會重複帶 statuses）
            url: recordsUrl({
                statuses: currentScope === 'open' ? 'open' : 'open,in_progress',
                riskLevels: '高,中',
                ...range,
                unassigned: currentScope === 'unassigned' ? 'true' : null
            })
        },
        {
            label: '高風險',
            value: `${formatNumber(kpi.highRiskDays)} 筆`,
            sub: compareSub(currentData.highRiskDaysDelta, '筆'),
            // 下鑽帶上目前顯示範圍（§5）：點進去的清單與卡片數字對得上
            url: recordsUrl({ riskLevels: '高', ...range }) + scopeDrillParams()
        },
        {
            label: '出現過風險的主機',
            value: `${formatNumber(kpi.affectedHosts)} / ${formatNumber(currentData.totalHosts)} 台`,
            sub: compareSub(currentData.affectedHostsDelta, '台'),
            url: hostListUrl()
        }
    ];
}

// ── 結論句 ───────────────────────────────────────────────────────────────────

const VERDICT_HELP = '一筆＝一台主機一天。還沒結案＝未處理加上處理中。' +
    '沒收到或不完整：期間內某台主機某天沒有分析資料，或資料有缺口。資料只到某一天：最新資料早於應有的最後一天。沒告警不等於沒問題。';

/**
 * 結論句：內容與要標紅的片段都由伺服器組好（畫面與「問這頁」同一份），這裡只照著畫。
 * 逾期那幾個字是連到明細的連結；大螢幕沒有人操作，不輸出連結。
 */
function renderVerdict() {
    const { lead, notes, dataNotes } = currentData.verdict;

    const first = document.createElement('p');
    first.className = 'lf-report-verdict__lead mb-0';
    for (const part of lead) {
        if (!part.alert) {
            first.appendChild(document.createTextNode(part.text));
            continue;
        }
        const alert = document.createElement(wall.isActive() ? 'span' : 'a');
        alert.className = 'lf-text-alert';
        alert.textContent = part.text;
        if (!wall.isActive()) {
            alert.href = appUrl(recordsUrl({ riskLevels: '高,中', from: currentData.from, to: currentData.to, overdue: 'true' }) + scopeDrillParams());
        }
        first.appendChild(alert);
    }
    first.appendChild(helpIcon(VERDICT_HELP, '這些數字怎麼算'));

    const second = document.createElement('p');
    second.className = 'lf-report-verdict__sub mb-0';
    if (notes.length > 0) {
        const note = document.createElement('span');
        note.className = 'lf-report-verdict__data';
        note.textContent = `${notes.join('；')}。`;
        second.appendChild(note);
    }
    if (dataNotes.length > 0) {
        const note = document.createElement('span');
        note.className = 'lf-report-verdict__data';
        const dot = document.createElement('span');
        dot.className = 'lf-progress-dot';
        dot.style.setProperty('--lf-swatch', 'var(--lf-warning)');
        note.append(dot, document.createTextNode(dataNotes.join('；')));
        second.appendChild(note);
    }
    document.getElementById('report-verdict').replaceChildren(first, second);
}

// ── 圖表區 ───────────────────────────────────────────────────────────────────

/** 結論句、走勢與兩份清單的所有繪製集中在這裡 */
function renderCharts() {
    renderVerdict();
    renderTrendChart();
    renderLists(LIST_ROWS);
    // 大螢幕沒有人捲動：一屏放不下時清單少列兩筆
    if (wall.isActive()) {
        const content = document.querySelector('.lf-report-page')?.parentElement;
        if (content && content.scrollHeight > content.clientHeight + 1) renderLists(WALL_LIST_ROWS);
    }
}

/**
 * 某張表的完整 CSV 下載連結（F20-4）：與畫面同一組期間、顯示範圍與比較設定，伺服器端依使用者可見範圍輸出整份資料
 * （不是當頁或 Top 10）。table＝trend｜hosts｜issues。
 */
function reportCsvHref(table) {
    const q = new URLSearchParams({
        from: currentData.from, to: currentData.to,
        handlingScope: currentData.handlingScope ?? 'all', compare: currentData.comparisonMode ?? 'previous'
    });
    return appUrl(`/api/reports/export/${table}?${q}`);
}

/** 掛上「表格」切換：重畫後一律回到圖表視圖，不留下上一次的「表格」狀態（否則整張卡只剩空白）。spec.csvTable 有值時加「下載 CSV」 */
function mountToolbar(container, wrapper, spec) {
    wrapper.classList.remove('d-none');
    const { csvTable, ...rest } = spec;
    charts.attachToolbar(container, { canvasWrapper: wrapper, ...rest, ...(csvTable ? { csvHref: reportCsvHref(csvTable) } : {}) });
}

/** 沒資料時收掉上一次的表格切換：舊按鈕留著會讓人切出上一期的數字 */
function clearToolbar(container, wrapper) {
    mountToolbar(container, wrapper, { title: '', tableColumns: [], tableRows: [] });
    container.replaceChildren();
}

/**
 * 走勢（每天有幾台主機有風險）：逐日折線，最多三條——高風險紅線、中風險橘線、前期高風險灰色虛線，都不填色。
 * 線型不同，不只靠顏色區分（色盲安全）。中風險被顯示設定隱藏時不畫；前期超出保留期（previousTrend 為空）時
 * 不畫前期線，保留期提示寫在結論句下面。期間很長時不另做彙總，交給座標軸 autoSkip 省略刻度。
 * 點資料點下鑽：某天、某風險層級的清單；前期線的點下鑽到前期那一天。
 */
function renderTrendChart() {
    const points = currentData.trend;
    const wrapper = document.getElementById('trend-wrapper');
    const toolbar = document.getElementById('trend-toolbar');

    if (points.length === 0 || points.every(p => p.highRisk + p.mediumRisk === 0)) {
        // 沒資料也要收掉上一次的 Chart 實例：canvas 只是藏起來，舊實例不收會一直活著
        chartInstances.trend?.destroy();
        chartInstances.trend = null;
        clearToolbar(toolbar, wrapper);
        charts.renderNoData(wrapper, emptyText('這段期間每天都是 0 台', { scoped: true }));
        return;
    }

    const risk = charts.riskColors();

    // 前期以「期間第幾天」與本期對齊：前期比本期短（資料被保留期截掉一部分）時，對不到的天留空
    const previous = new Map((currentData.previousTrend ?? []).map(p => [p.dayIndex, p]));
    // 前期沒有資料時不畫前期線：一條貼在 0 的線會被讀成「前期零風險」，與結論下方的「比較期間沒有資料」矛盾
    const showPrevious = previous.size > 0 && !currentData.comparisonNoData;
    const showMedium = visibleDayRisk.has('中');   // 中風險被顯示設定藏起來時整條不畫（後端母體已過濾，恆為 0）

    // 資料點小而可點：游標靠近就算命中（pointHitRadius），不必精準對準那個點
    // 期間只有一天時一個點連不成線，不畫點整張圖就是空的
    const line = { tension: 0, pointRadius: points.length === 1 ? 3 : 0, pointHoverRadius: 5, pointHitRadius: 8, fill: false };
    const datasets = [{
        ...line, label: '高風險', kind: 'high', data: points.map(p => p.highRisk),
        borderColor: risk['高'], backgroundColor: risk['高'], borderWidth: 2.5
    }];
    if (showMedium) {
        datasets.push({
            ...line, label: '中風險', kind: 'medium', data: points.map(p => p.mediumRisk),
            borderColor: risk['中'], backgroundColor: risk['中'], borderWidth: 1.5
        });
    }
    if (showPrevious) {
        datasets.push({
            ...line, label: '前期高風險', kind: 'previous',
            data: points.map((_, i) => previous.get(i)?.highRisk ?? null),
            borderColor: cssVar('--lf-gray-400'), backgroundColor: cssVar('--lf-gray-400'), borderWidth: 1.5, borderDash: [6, 4]
        });
    }
    const kinds = datasets.map(d => d.kind);

    chartInstances.trend?.destroy();
    chartInstances.trend = charts.line(document.getElementById('trend-chart'), {
        data: {
            labels: points.map(p => p.date.slice(5)),
            datasets: datasets.map(({ kind, ...dataset }) => dataset)
        },
        options: {
            // 點哪個資料點就下鑽哪一條線：只在游標貼近資料點時命中，不是整條垂直帶
            interaction: { mode: 'nearest', intersect: true },
            scales: {
                x: { grid: { display: false }, ticks: { autoSkip: true, maxRotation: 0 } },
                y: { beginAtZero: true, ticks: { precision: 0 } }
            }
        },
        drillTo: point => {
            const kind = kinds[point.datasetIndex];
            const day = kind === 'previous' ? previous.get(point.index) : points[point.index];
            if (!day) return null;
            // 前期早於保留線的日子（highRisk 為 null）沒有資料可下鑽
            if (kind === 'previous' && day.highRisk == null) return null;
            // 顯示範圍不是「全部」時，線只算該範圍的風險日：下鑽帶同一個範圍，點進去的筆數才對得上
            const level = kind === 'medium' ? '中' : '高';
            return recordsUrl({ riskLevels: level, from: day.date, to: day.date }) + scopeDrillParams();
        }
    });

    mountToolbar(toolbar, wrapper, {
        title: '每天有幾台主機有風險',
        csvTable: 'trend',
        tableColumns: showPrevious ? ['日期', '高風險', '中風險', '錯誤數', '前期高風險'] : ['日期', '高風險', '中風險', '錯誤數'],
        tableRows: points.map((p, i) => showPrevious
            ? [p.date, p.highRisk, p.mediumRisk, p.errorCount, previous.get(i)?.highRisk ?? '']
            : [p.date, p.highRisk, p.mediumRisk, p.errorCount])
    });
}

// ── 堆疊條（處理成效的帳齡卡共用）─────────────────────────────────────────────────────────────────

/**
 * 一條橫向堆疊條＋條下方的「標籤 數字」。純 HTML：寬度以 CSS 變數 --lf-share（百分比）傳入，
 * 顏色以 --lf-swatch 傳入，不寫 style 屬性、不用 innerHTML。條本身 role="img" 並帶可讀的替代文字，
 * 數字也直接寫在畫面上（不靠顏色分辨）。
 * segments: [{ label, value, color }]；值為 0 的段不畫但仍列出數字。
 */
function progressBlock(title, ariaLabel, segments) {
    const block = document.createElement('div');
    block.className = 'lf-report-progress__block';

    const heading = document.createElement('div');
    heading.className = 'lf-text-label';
    heading.textContent = title;

    const sum = segments.reduce((total, seg) => total + seg.value, 0);
    const bar = document.createElement('div');
    bar.className = 'lf-stack-bar';
    bar.setAttribute('role', 'img');
    bar.setAttribute('aria-label', ariaLabel);
    for (const seg of segments) {
        if (seg.value <= 0) continue;
        const el = document.createElement('span');
        el.className = 'lf-stack-bar__seg';
        el.style.setProperty('--lf-share', String((seg.value / sum) * 100));
        el.style.setProperty('--lf-swatch', seg.color);
        bar.appendChild(el);
    }

    const facts = metaLine(segments.map(seg => {
        const item = document.createElement('span');
        const dot = document.createElement('span');
        dot.className = 'lf-progress-dot';
        dot.style.setProperty('--lf-swatch', seg.color);
        item.append(dot, fact(seg.label, formatNumber(seg.value)));
        return item;
    }));

    block.append(heading, bar);
    if (facts) block.appendChild(facts);
    return block;
}

// ── 兩份清單（風險最多的主機、最需要注意的問題）─────────────────────────────────

const LIST_ROWS = 5;
const WALL_LIST_ROWS = 3;

/** 主機在清單上的名稱：有顯示名時為「顯示名（主機名）」——NetIQ 主機的主機名是 IP，單看認不出是哪一台 */
function hostRankLabel(host) {
    return host.displayName ? `${host.displayName}（${host.hostName}）` : host.hostName;
}

/** 清單的一列：整列可點；大螢幕不輸出連結與箭頭。official：畫面上沒寫出來的正式名稱，留給滑鼠提示與報讀 */
function listRow({ href, name, detail, figure, official }) {
    const linked = !wall.isActive() && !!href;
    const row = document.createElement(linked ? 'a' : 'span');
    row.className = 'lf-report-list__row';
    if (linked) row.href = appUrl(href);
    if (official) row.title = official;

    const main = document.createElement('span');
    main.className = 'lf-report-list__main';
    main.appendChild(roleText('lf-report-list__name', name));
    if (detail) main.appendChild(roleText('lf-report-list__detail', detail));
    if (official && !detail?.includes(official)) main.appendChild(roleText('visually-hidden', official));
    row.append(main, roleText('lf-report-list__figure', figure));
    if (linked) {
        const go = roleText('lf-report-list__go', '›');
        go.setAttribute('aria-hidden', 'true');
        row.appendChild(go);
    }

    const item = document.createElement('li');
    item.appendChild(row);
    return item;
}

/**
 * 沒收到資料不能寫成沒有風險：與結論句同一個判斷。
 * scoped＝這一塊吃顯示範圍（走勢、主機清單）：選了範圍時空的只代表沒有符合的，不代表沒有風險。
 */
function emptyText(whenQuiet, { scoped = false } = {}) {
    if (currentData.coverage?.noData && !currentData.handling?.totalCount) return '這段期間還沒有資料';
    return scoped && currentScope !== 'all' ? `沒有符合「${SCOPE_LABEL[currentScope]}」的主機` : whenQuiet;
}

function renderList(wrapper, rows, whenEmpty) {
    if (rows.length === 0) {
        // 清單容器沒有定位，不能用圖表那種絕對定位的空狀態
        const line = document.createElement('p');
        line.className = 'lf-text-meta mb-0';
        line.textContent = whenEmpty;
        wrapper.replaceChildren(line);
        return;
    }
    const list = document.createElement('ol');
    list.className = 'lf-report-list';
    list.append(...rows);
    wrapper.replaceChildren(list);
}

/** 天數不寫超過期間天數：合併過的主機同一天可能有兩筆。期間只有一天時「1 天都高風險」看不懂，只寫等級 */
function hostDaysText(host, days) {
    const high = Math.min(host.highRiskDays, days);
    if (days === 1) return high > 0 ? '高風險' : '中風險';
    if (high === 0) return `中風險 ${Math.min(host.mediumRiskDays, days)} 天`;
    return high === days ? `${days} 天都高風險` : `${days} 天中 ${high} 天高風險`;
}

/** 白話說明的第一句；沒有時回空字串 */
function issueTitle(issue) {
    return (issue.plainExplanation ?? '').split(/[，。]/)[0];
}

function renderLists(limit) {
    renderHostList(limit);
    renderIssueList(limit);
}

function renderHostList(limit) {
    const days = currentData.trend.length;
    const rows = currentData.hostRanking.slice(0, limit).map(host => listRow({
        href: host.hostId > 0 ? `/hosts/${host.hostId}` : null,
        name: hostRankLabel(host),
        detail: aiPlainText(host.latestHeadline ?? ''),
        figure: hostDaysText(host, days)
    }));
    renderList(document.getElementById('host-wrapper'), rows, emptyText('沒有主機出現風險', { scoped: true }));
    renderListActions('host', currentData.rankedHostCount, hostListUrl(),
        currentScope === 'all' ? `看全部 ${formatNumber(currentData.rankedHostCount)} 台` : '看全部');
}

/**
 * 問題清單：標題用規則的白話說明；正式名稱只在沒有白話說明或標題重複時寫在第二行。
 * 「本期新出現」比的是前面等長的那一段（與比較模式無關），那一段不可比時不標。
 */
function renderIssueList(limit) {
    renderIssueRankMeta();
    const issues = currentData.issueRanking.slice(0, limit);
    const titles = issues.map(issueTitle);
    const rows = issues.map((issue, i) => {
        const title = titles[i];
        const needOfficial = !title || titles.filter(t => t === title).length > 1;
        const isNew = issue.isNew && currentData.previousIssuesComparable;
        return listRow({
            href: recordsUrl({
                view: 'issue', source: issue.source, eventId: issue.eventId,
                riskLevels: '高,中,低', from: currentData.from, to: currentData.to
            }),
            name: title || `${categoryName(issue.category)}問題（還沒有白話說明）`,
            detail: [needOfficial ? issue.issueLabel : '', isNew ? '本期新出現' : ''].filter(Boolean).join('・'),
            figure: `${formatNumber(issue.hostCount)} 台，出現 ${formatNumber(issue.activeDays)} 天`,
            official: issue.issueLabel
        });
    });
    renderList(document.getElementById('issue-wrapper'), rows, emptyText('沒有需要注意的問題'));
    renderListActions('issue', currentData.rankedIssueCount,
        recordsUrl({ view: 'issue', riskLevels: '高,中,低', from: currentData.from, to: currentData.to }), '看全部問題');
}

/** 「看全部」只在超過清單列數上限時出現；下載 CSV 是完整清單，幾筆都在。大螢幕兩顆都由樣式表藏起來 */
function renderListActions(prefix, total, url, text) {
    const viewAll = document.getElementById(`${prefix}-view-all`);
    viewAll.classList.toggle('d-none', !(total > LIST_ROWS));
    viewAll.href = appUrl(url);
    viewAll.textContent = text;
    document.getElementById(`${prefix}-csv`).href = reportCsvHref(`${prefix}s`);
}

/**
 * 問題清單標題下的說明，有才寫。**清單不受「顯示範圍」影響必須講出來**：範圍是日層級的過濾，
 * 問題聚合是跨主機跨日的投影，母體不同；背景整理中時數字偏低但看起來正常，也要說。
 */
function renderIssueRankMeta() {
    const notes = [];
    if (currentScope !== 'all') notes.push('不受「顯示範圍」影響');
    if (currentData.issueStatsPending) notes.push(currentData.issueStatsPendingHint ?? '統計整理中，數字可能不完整');
    if (currentData.concludedIssueCount > 0) notes.push(`另有 ${currentData.concludedIssueCount} 個已有結論（未列入）`);
    if (currentData.mutedIssueCount > 0) notes.push(`${currentData.mutedIssueCount} 個靜音中（未列入）`);
    const subtitle = document.getElementById('issue-rank-subtitle');
    subtitle.textContent = notes.join('・');
    subtitle.hidden = notes.length === 0;
}

// ── 視角（總覽／處理成效／問題類型）──────────────────────────────────────────────

/** 每個視角載入中與失敗狀態的容器（骨架列與「重試」鈕畫在這裡） */
const VIEW_CONTAINER = {
    overview: 'report-kpi',
    effectiveness: 'eff-status',
    category: 'cat-status'
};

const effectivenessView = createEffectivenessView({ charts, progressBlock, readToken: cssVar });
const categoryView = createCategoryView();

/** 視角渲染的出口：總覽由 renderAll 負責（資料在 currentData） */
const SUBVIEW_RENDER = {
    effectiveness: data => effectivenessView.render(data),
    category: data => categoryView.render(data)
};

const SUBVIEW_ENDPOINT = {
    effectiveness: '/api/reports/effectiveness',
    category: '/api/reports/category-trend'
};

/** 目前顯示的視角；網址 view= 決定（無效值退回總覽） */
let currentView = viewFromSearch(location.search);

/** 取一個視角的資料需要載入嗎：沒載入過、上次失敗、或期間條件已變動（待重載） */
function needsLoad(view) {
    const state = views[view];
    return !state.loaded || state.failed || state.dirty;
}

/** 期間條件（或範圍）變動後：目前視角之外的其他視角標記為待重載，切過去才載入 */
function markOtherViewsDirty() {
    for (const view of VIEWS) {
        if (view !== currentView) views[view].dirty = true;
    }
}

/**
 * 目前的視角以這組起訖成功載入。與上一次不同就把其他視角標成待重載——
 * 輸入欄改了日期、沒按「查詢」就切視角時，新視角會用新日期載入，其他視角不重載的話工具列與各視角的數字會對不起來。
 */
let appliedRange = null;
let aiPage;
function noteAppliedRange(from, to) {
    const range = `${from}|${to}`;
    if (appliedRange !== null && appliedRange !== range) markOtherViewsDirty();
    appliedRange = range;
    syncAiPage();
}

/** 詢問 AI 的條件：畫面上這份資料實際套用的，不讀還沒按「套用」的輸入欄 */
function syncAiPage() {
    if (appliedRange === null) return;
    const [from, to] = appliedRange.split('|');
    aiPage = registerAiPage({
        getQuery: () => new URLSearchParams({ from, to, handlingScope: currentScope, compare: appliedView.compare, view: currentView }).toString(),
        askPage: true, experimental: true, getBlocked: askBlocked
    });
}

/** 目前視角沒有這段期間的資料（載入中或失敗）時，不能拿上一次成功的期間去回答 */
function askBlocked() {
    const missing = currentView === 'overview' ? !currentData : views[currentView].failed;
    return missing ? { message: '這段期間的報表載入成功後，才能問這一頁。' } : null;
}

/** 「此視角不套用顯示範圍」：在處理成效與問題類型，且顯示範圍不是「全部」時才出現（總覽套用範圍，沒有這個誤會） */
function syncViewNotes() {
    const note = document.getElementById('report-view-note');
    if (note) note.hidden = !(currentView !== 'overview' && currentScope !== 'all');
}

/** 只換面板與切換鈕的狀態，不動網址也不載入（大螢幕進出與初次載入用） */
function applyView(view) {
    currentView = normalizeView(view);
    for (const name of VIEWS) {
        document.getElementById(`view-${name}`).classList.toggle('d-none', name !== currentView);
    }
    for (const btn of document.querySelectorAll('#report-view-switch button')) {
        const on = btn.dataset.view === currentView;
        btn.classList.toggle('active', on);
        btn.setAttribute('aria-pressed', String(on));
    }
    syncViewNotes();
}

/** 使用者切換視角：換面板、寫網址（view=，總覽不留參數）、需要時才載入（延後載入） */
function setView(view) {
    const next = normalizeView(view);
    if (next === currentView) return;
    applyView(next);
    history.replaceState(null, '', searchWithView(location.search, next) || location.pathname);
    syncAiPage();
    if (needsLoad(next)) loadCurrentView();
}

/** 載入目前的視角（不動其他視角的待重載標記：單純切換視角時其他視角的資料仍然有效） */
function loadCurrentView() {
    return currentView === 'overview' ? load() : loadOtherView(currentView);
}

/** 以目前條件重載目前的視角（套用條件、改快捷期間、改顯示範圍）；其他視角標記為待重載，切過去才載入 */
function reload() {
    markOtherViewsDirty();
    return loadCurrentView();
}

/**
 * 處理成效、問題類型的載入入口：與 load() 同一套流程（先檢查區間、再放骨架列、失敗可重試、成功才讓範圍 chip 生效），
 * 檢查文字與 load() 相同，由 rangeProblem 提供。
 */
async function loadOtherView(view) {
    const problem = rangeProblem(document.getElementById('report-from').value, document.getElementById('report-to').value, { maxDays: REPORT_MAX_DAYS });
    if (problem) {
        requestedScope = null;   // 沒發出查詢就不留下沒生效的範圍
        toast(problem, 'danger');
        return;
    }
    const container = document.getElementById(VIEW_CONTAINER[view]);
    // 載入中與失敗時收起這個視角的圖表：舊期間的數字留在骨架列或「重試」下面，看起來像目前條件的結果
    document.getElementById(`view-${view}`).classList.add('lf-report-view--pending');
    renderLoading(container, 3);
    if (await guardLoad(container, () => loadSubView(view))) syncScopeChips();
}

/**
 * 載入處理成效或問題類型：兩者只看期間（不套用顯示範圍、不分比較模式），各自有序號守門——
 * 快速連切視角或連按套用時，慢的舊回應不得蓋掉新結果。成功才讓範圍 chip 生效（與總覽同一規則）。
 */
async function loadSubView(view) {
    const from = document.getElementById('report-from').value;
    const to = document.getElementById('report-to').value;
    const compare = document.getElementById('report-compare').value;
    const presetAtRequest = activePresetDays;
    const scope = requestedScope ?? currentScope;
    const state = views[view];

    let result;
    try {
        result = await loadViewData(state, () => api.get(`${SUBVIEW_ENDPOINT[view]}?from=${from}&to=${to}`, { timeoutMs: 180000 }));
    } catch (err) {
        requestedScope = null;   // loadViewData 只對最新一次請求擲例外：失敗時不留下沒生效的範圍
        document.getElementById(`view-${view}`).classList.add('lf-report-view--failed');
        aiPage?.refresh();
        throw err;
    }
    if (result.stale) return;   // 已有更新的請求：整份丟掉，不寫入任何頁面狀態

    const { data } = result;
    const panel = document.getElementById(`view-${view}`);
    panel.classList.remove('lf-report-view--failed', 'lf-report-view--pending');
    // 按「重試」的焦點停在狀態容器上，容器清空後就不顯示：改放到整個視角，才不掉到頁面最上層
    if (document.getElementById(VIEW_CONTAINER[view]).contains(document.activeElement)) {
        panel.tabIndex = -1;
        panel.focus({ preventScroll: true });
    }
    if (view !== currentView) {
        // 使用者已切到別的視角（或列印補載入隱藏中的視角）：只畫這個面板，不改共用的條件、範圍、網址與工具列摘要
        document.getElementById(VIEW_CONTAINER[view]).replaceChildren();
        SUBVIEW_RENDER[view](data);
        return true;
    }
    appliedView = { presetDays: presetAtRequest, compare };
    currentScope = scope;
    requestedScope = null;
    noteAppliedRange(data.from, data.to);

    // 範圍存網址（與總覽同一規則：all 不留參數）；view 參數不動
    const params = new URLSearchParams(location.search);
    if (currentScope === 'all') params.delete('handlingScope'); else params.set('handlingScope', currentScope);
    history.replaceState(null, '', params.toString() ? `?${params}` : location.pathname);

    document.getElementById('print-title').textContent = printTitle(data.from, data.to);

    renderToolbarSummary(data);
    syncViewNotes();
    document.getElementById(VIEW_CONTAINER[view]).replaceChildren();   // 收掉骨架列
    SUBVIEW_RENDER[view](data);
    return true;
}

// ── 列印：三個視角依序全部印出 ───────────────────────────────────────────────

const PRINT_ALL_CLASS = 'lf-report-print-all';

/** 列印前補載入的單一視角（不動目前的視角、不標記其他視角待重載） */
async function loadForPrint(view) {
    const rendered = view === 'overview' ? await loadReport() : await loadSubView(view);
    // 回應被更新的請求取代（補載入途中使用者切到這個視角又發了一次）：這次沒有畫出任何東西，
    // 當成未能載入，不能讓列印把還在骨架列的畫面當成功印出去
    if (!rendered) throw new Error('列印補載入已被更新的請求取代');
}

/** 等兩個畫面更新（版面與圖表重排）；背景分頁不會觸發 requestAnimationFrame，所以另設上限 */
function nextFrames() {
    return new Promise(resolve => {
        const timer = setTimeout(resolve, 300);
        requestAnimationFrame(() => requestAnimationFrame(() => { clearTimeout(timer); resolve(); }));
    });
}

/** 進行中的列印（連按「列印」時沿用同一次，不重複補載入、不開第二個列印視窗） */
let printInFlight = null;

function printReport() {
    if (printInFlight) return printInFlight;
    const page = document.querySelector('.lf-report-page');
    const cleanup = () => page.classList.remove(PRINT_ALL_CLASS);
    printInFlight = printAllViews({
        views: VIEWS,
        needsLoad: view => needsLoad(view),
        load: loadForPrint,
        onResult: (view, ok) => {
            document.getElementById(`view-${view}`).classList.toggle('lf-report-view--failed', !ok);
            if (!ok) views[view].failed = true;
        },
        // 三個視角都要在輸出裡：列印用的類別讓隱藏中的視角也顯示；印完（或取消）還原。
        // 原本隱藏的視角裡的圖表是在 0 寬度下畫的：顯示後等版面穩定，再讓每張圖依新尺寸畫完才印
        beforePrint: async () => {
            page.classList.add(PRINT_ALL_CLASS);
            window.addEventListener('afterprint', cleanup, { once: true });
            await nextFrames();
            charts.settleCharts();
            writePrintMeta();
        },
        print: () => window.print()
    }).finally(() => { printInFlight = null; });
    return printInFlight;
}

// ── 期間控制 ─────────────────────────────────────────────────────────────────

document.getElementById('report-form').addEventListener('submit', event => {
    event.preventDefault();
    reload();
});

const rangeChips = bindRangeChips({ onApply: ({ days }) => { setRange(days); reload(); } });

document.getElementById('report-view-switch').addEventListener('click', event => {
    const btn = event.target.closest('button[data-view]');
    if (btn) setView(btn.dataset.view);
});

document.getElementById('btn-print-report').addEventListener('click', printReport);
window.addEventListener('beforeprint', writePrintMeta);   // 從瀏覽器選單列印時也要有頁首
document.getElementById('btn-report-fullscreen').addEventListener('click', () => wall.enter());
document.getElementById('wall-exit').appendChild(button('離開大螢幕', { onClick: () => wall.exit() }));

// 處理狀態顯示範圍（§5）：單選 chip，切換即重載（母體改變，全圖表跟著變）
document.getElementById('report-scope-chips').addEventListener('click', onScopeChipClick);

function onScopeChipClick(event) {
    const btn = event.target.closest('button[data-scope]');
    if (!btn) return;
    if (btn.classList.contains('active')) {
        // 已亮起的 chip 也是「取消」出口：有尚未生效的選擇就撤掉，改用目前範圍重查（舊的在途請求由序號守門丟棄）
        if (requestedScope === null) return;
        requestedScope = null;
        reload();
        return;
    }
    requestedScope = btn.dataset.scope;
    reload();
}

/** chip 的 active 一律對齊 currentScope（進頁與每次載入成功後呼叫） */
function syncScopeChips() {
    for (const btn of document.querySelectorAll('#report-scope-chips button')) {
        btn.classList.toggle('active', btn.dataset.scope === currentScope);
    }
    syncViewNotes();
}
syncScopeChips();

let userSelectedCompare = false;

document.getElementById('report-compare').addEventListener('change', () => {
    userSelectedCompare = true;
    filterMore?.refresh();
});

/** 起訖日期字串算出含頭含尾的天數；任一為空回 null */
function rangeDays(from, to) {
    if (!from || !to) return null;
    return Math.round((new Date(to) - new Date(from)) / 86400000) + 1;
}

/**
 * 預設的比較模式。只有「保留天數足以涵蓋去年同期」時，長區間才自動切 yoy：
 * 保留 180 天的站台，去年同期永遠是空的，自動切過去只會得到一頁零。
 * previous 就算殘缺也還有部分資料，配上保留期提示比切到全空模式誠實。
 * retentionDays 還沒拿到（首次查詢前）時一律維持 previous。
 */
function defaultCompareFor(days) {
    if (days == null || days < LONG_RANGE_DAYS) return 'previous';
    if (retentionDays == null) return 'previous';
    return retentionDays >= 365 + days ? 'yoy' : 'previous';
}

/** 去年同期落在保留期外時，在下拉選項上標註——仍可選，只是事先告知會是空的 */
function updateYoyOptionLabel() {
    const option = document.querySelector('#report-compare option[value="yoy"]');
    if (!option) return;

    const base = '對比去年同期';
    const to = document.getElementById('report-to').value;
    if (retentionDays == null || !to) { option.textContent = base; return; }

    // 兩邊都正規化成本地日期字串再比：new Date('YYYY-MM-DD') 是 UTC 午夜、
    // new Date() 帶當下時分，直接比對會在邊界日與後端的純日期判定分岐
    const retentionLine = new Date();
    retentionLine.setDate(retentionLine.getDate() - retentionDays);
    const yoyTo = new Date(to);
    yoyTo.setFullYear(yoyTo.getFullYear() - 1);

    const outOfRetention = toLocalDateString(yoyTo) < toLocalDateString(retentionLine);
    option.textContent = outOfRetention ? `${base}（超出保留期）` : base;
}

function updateDefaultCompare() {
    updateYoyOptionLabel();
    if (userSelectedCompare) return;
    const days = rangeDays(document.getElementById('report-from').value, document.getElementById('report-to').value);
    if (days != null) {
        document.getElementById('report-compare').value = defaultCompareFor(days);
    }
}

// 手動改日期＝自訂期間：快捷期間不再成立，「更多條件」的已套用數要跟著變
function onDateEdited() {
    activePresetDays = null;
    setActiveChip(rangeChips, activePresetDays);
    updateDefaultCompare();
    filterMore?.refresh();
}

document.getElementById('report-from').addEventListener('change', onDateEdited);
document.getElementById('report-to').addEventListener('change', onDateEdited);

function setRange(days) {
    // 期間的計算（錨在昨天、本地日期）在 core/date-range.js，三頁共用
    const { from, to } = rangeFromDays(days);
    document.getElementById('report-from').value = from;
    document.getElementById('report-to').value = to;
    activePresetDays = days;
    setActiveChip(rangeChips, days);

    if (!userSelectedCompare) {
        document.getElementById('report-compare').value = defaultCompareFor(days);
    }
    updateYoyOptionLabel();
    filterMore?.refresh();   // 已套用數跟著輸入欄走，不等載入回來（請求最久 180 秒）
}

// ── 大螢幕模式 ───────────────────────────────────────────────────────────────

/** 大螢幕每一輪自動更新：快捷期間是滾動的（跨過午夜自然前進一天），自訂日期固定不動 */
async function wallRefresh() {
    if (activePresetDays != null) {
        setRange(activePresetDays);
        markOtherViewsDirty();   // 跨過午夜期間前進一天：離開大螢幕回到的其他視角也要換成新期間
    }
    clearDisplaySettingsCache();   // 大螢幕整天不重新整理：管理者改了顯示的風險等級，下一輪更新就要跟上
    try {
        return (await loadReport()) === true;
    } catch {
        return false;   // 保留畫面上的舊資料；失敗狀態由 wall 記下、標頭列呈現，下一輪照常再試
    }
}

/** 標頭列的更新時間與失敗提示、工具列「大螢幕」鈕的顯示（寬度不足 992px 時不提供） */
function syncWallUi() {
    document.getElementById('btn-report-fullscreen').hidden = !wall.canEnter();
    const { updated, stale } = wall.statusText();
    document.getElementById('wall-updated').textContent = updated;
    document.getElementById('wall-stale').textContent = stale;
}

const wall = createWall({
    win: window,
    doc: document,
    loc: location,
    hist: history,
    now: () => Date.now(),
    setTimer: (fn, ms) => setTimeout(fn, ms),
    clearTimer: handle => clearTimeout(handle),
    refresh: wallRefresh,
    rerender: () => { if (currentData) renderAll(); },
    applyScale: scale => {
        // 圖表字級跟著根字級（--lf-wall-scale）與樣式表的大螢幕 token 變化，倍率改變後由 rerender 重建圖表
        const rootStyle = document.documentElement.style;
        if (scale === null) rootStyle.removeProperty('--lf-wall-scale');
        else rootStyle.setProperty('--lf-wall-scale', String(scale));
    },
    setExitVisible: visible => document.getElementById('wall-exit').classList.toggle('is-visible', visible),
    onState: syncWallUi,
    // 大螢幕只顯示總覽：進入時先切回總覽（記下原視角），離開時回到原視角；牆上不輪播
    onActiveChange: active => (active ? wallViews.enter() : wallViews.leave())
});

const wallViews = createWallViewKeeper({
    getView: () => currentView,
    show: view => {
        applyView(view);
        // 進入大螢幕時總覽可能還沒載入（從其他視角直接進來）：補載入，並讓大螢幕的排程接手
        if (initialStarted && needsLoad(view)) trackedLoad();
    },
    restore: view => setView(view)
});

/** 載入總覽並通知大螢幕：它要知道這次載入何時結束（成功或失敗），失敗也要排下一輪重試 */
async function trackedLoad() {
    const before = wall.status().loads;
    wall.loadStarted();
    try {
        await reload();
    } finally {
        wall.loadSettled(wall.status().loads > before);
    }
}

/** 首次載入：停在總覽時走大螢幕的載入追蹤；停在其他視角時只載入那個視角（大螢幕只看總覽，與它無關） */
async function initialLoad() {
    initialStarted = true;
    if (currentView === 'overview') return trackedLoad();
    return reload();
}

let initialStarted = false;
applyView(currentView);
setRange(30);
setupMoreFilters();
document.getElementById('issue-rank-help').appendChild(helpIcon(
    '依嚴重度、影響範圍、是否新出現排序。問題查詢的排法不同，點進去第一名可能不一樣。', '排序依據'));
wall.init();   // 網址帶 display=wall 且寬度足夠時，這裡會先把視角切回總覽
initialLoad();
