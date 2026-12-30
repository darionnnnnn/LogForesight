/**
 * 主機維護（docs/WEB-SPEC.md §9.8、docs/archive/HISTORY.md 步驟 3）。
 *
 * 這一頁除了 CRUD 還負責一件事：把「哪些主機今晚不會被檢查」講出來。
 * 待歸屬、IP 衝突、未分組各自代表一種靜默的失效，藏起來就會變成沒人記得的盲區。
 */

import { setFieldError, clearFieldError } from '../core/field-errors.js';
import { api, getCurrentUser, hasCapability } from '../core/api.js';
import {
    renderTable, renderLoading, toast, withBusy, confirmAction, renderChips, renderPager,
    checkboxList, button, loadPageSize, guardLoad, createPageSelection, isRefreshing
} from '../core/ui.js';
import { conflictNotice } from '../core/conflict-notice.js';
import { statusNote, roleText } from '../core/elements.js';
import { formatDateTime, formatUserName } from '../core/format.js';
import { appUrl } from '../core/paths.js';
import { createSeqGuard } from '../core/async-guards.js';
import { scrollToElement, reveal } from '../core/motion.js';
import { clearModalGuard, holdOpening, reportSaveFailure } from '../core/modal-guard.js';
import { compareText } from '../core/collation.js';

const listContainer = document.getElementById('host-list');
const queueContainer = document.getElementById('netiq-queues');
const searchInput = document.getElementById('host-search');
const sentinelFilter = document.getElementById('sentinel-filter');

// chip 篩選狀態（§5.1 D-2）：狀態沿用舊版下拉的六個值改單選 chip；群組為新增的多選 chip。
// URL 帶 ?status= 時預選（§5.4 D-4：儀表板「未回報主機」計數卡下鑽用）
let statusMode = new URLSearchParams(location.search).get('status') ?? '';
const groupFilter = new Set();
let osFilter = '';   // 空白＝全部；'windows' | 'linux'（docs/LINUX-RULES.md §3）
let prtgMapFilter = ''; // 空白＝全部；'mapped' | 'conflict' | 'unmatched'

// 未回報定義（§5.4 D-4）：只用來顯示 chip 標籤文字，實際篩選在伺服器端（HostAdminService 同一套規則）
const SILENT_CUTOFF_DAYS = 2;
const form = document.getElementById('host-form');
const bulkForm = document.getElementById('bulk-form');
const modal = new bootstrap.Modal(document.getElementById('host-modal'));
const bulkModal = new bootstrap.Modal(document.getElementById('bulk-modal'));

// currentPageHosts：只有目前這一頁的主機（伺服器端分頁，§5.4 D-4）——不是全部主機，
// 篩選/排序/搜尋一律重新呼叫伺服器，不在瀏覽器內對這個陣列做二次篩選
let currentPageHosts = [];
let hostGroups = [];
let users = [];
// 目前使用者是否具 ViewAll：PRTG 維護頁的未對應清單端點要 ViewAll，沒有權限就不把徽章做成連結
let canViewAll = false;
let overview = { sentinelNames: [], ipConflicts: [] };
let editingHost = null;
// 開視窗當下勾選的群組與負責人（新增＝空）：儲存時只送跟它不同的那一項，沒改的送 null（不動）
let opened = { groupIds: [], ownerIds: [] };
// 群組、負責人、Sentinel 的選項都載好才能開表單：用空選項存檔會把既有設定清空
let optionsReady = false;
const createButtons = ['btn-new-host', 'btn-bulk-hosts'].map(id => document.getElementById(id));
let currentPage = 1;
let pageSize = loadPageSize('hosts');
let sort = { key: 'name', dir: 'asc' };   // 表頭點擊排序（取代原本的獨立排序下拉）
let lastResult = null;
let searchDebounce = null;

/**
 * IP 衝突的主機 ID。兩個集合都直接取自後端的衝突明細，前端不自行重算——
 * 「哪些主機會被輪巡」的規則只有 Core 的 NetiqHostList 一份，
 * 前端重算一次就會出現「畫面說會查、批次其實沒查」的分歧。
 */
let conflictIds = new Set();   // 衝突組涵蓋的全部主機（處置時要看到整組）
let unpolledIds = new Set();   // 其中今晚不會被輪巡的那些

/**
 * 批次改群組的勾選狀態（docs/archive/FEEDBACK-5-PLAN.md §8）：hostId → host 物件。
 * 伺服器端分頁下勾選要跨頁／跨篩選保留，所以不能只存 id——開 modal 時要顯示
 * 主機名＋現有群組徽章，而那些主機未必在目前這一頁，只能靠勾選當下存下來的物件。
 * 只在「清除選取」與套用成功後清空，翻頁／篩選不清空。
 */
const selection = createPageSelection({
    keyOf: host => host.hostId,
    // 已併入其他主機的列不給勾選——群組對墓碑紀錄無意義；停用主機可勾（改群組合理）
    isSelectable: host => !host.mergedInto,
    getPageItems: () => currentPageHosts,
    labels: { row: '批次改群組', all: '全選本頁' },
    bar: { barId: 'host-selection-bar', countId: 'host-selection-count', unit: '台', idleId: 'host-selection-idle' },
    onSelectAll: () => redraw()
});
const selectedHosts = selection.selected;
// 批次視窗開啟當下勾選的主機：送出的對象以它為準——前一次送出成功回來會清掉勾選，後開的視窗不能跟著變空
let batchTargets = [];
let batchTargetOwners = new Set();
const batchGroupsModal = new bootstrap.Modal(document.getElementById('batch-groups-modal'));
const batchTierModal = new bootstrap.Modal(document.getElementById('batch-tier-modal'));
const batchOwnersModal = new bootstrap.Modal(document.getElementById('batch-owners-modal'));

/** 清單與它外面的筆數、頁碼：失敗時一起清 */
const LOAD_CONTAINERS = [listContainer, document.getElementById('host-count'), document.getElementById('host-pager')];

async function load() {
    renderLoading(listContainer, 5, { refresh: true });

    const seq = searchGuard.next();
    let currentUser;
    try {
        [hostGroups, users, overview, currentUser] = await Promise.all([
            api.get('/api/admin/host-groups'),
            api.get('/api/admin/users'),
            api.get('/api/admin/netiq/overview'),
            getCurrentUser()
        ]);
    } catch (err) {
        // 期間已送出新的查詢：清單歸它管
        if (searchGuard.isCurrent(seq)) forgetResult();
        throw err;
    }
    canViewAll = hasCapability(currentUser, 'ViewAll');

    conflictIds = new Set(overview.ipConflicts.flatMap(group => group.hosts.map(h => h.hostId)));
    unpolledIds = new Set(
        overview.ipConflicts.flatMap(group => group.hosts.filter(h => !h.isPolled).map(h => h.hostId)));

    fillSentinelOptions();
    optionsReady = true;
    createButtons.forEach(b => { b.disabled = false; });
    setupGroupChips();
    setupOsChips();
    setupPrtgMapChips();
    renderQueues();
    // 清單查詢另記一次 guardLoad：選項載入中使用者已換過篩選時，「最新一次」以查詢送出的先後為準
    await reload();
}

function fillSentinelOptions() {
    const targets = [
        { el: sentinelFilter, keepFirst: '所有 Sentinel' },
        { el: document.getElementById('host-netiq'), keepFirst: null },
        { el: document.getElementById('bulk-netiq'), keepFirst: null }
    ];

    for (const { el } of targets) {
        const current = el.value;
        // 保留第一個選項（全部／待歸屬），其餘重建
        while (el.options.length > 1) el.remove(1);

        for (const name of overview.sentinelNames) {
            const option = document.createElement('option');
            option.value = name;
            option.textContent = name;
            el.appendChild(option);
        }
        // 主機身上掛的值可能已不在清單裡（Sentinel 被刪除）：重建時照樣保留，否則下拉變空白、一存就失去歸屬
        if (el.id === 'host-netiq') setSentinel(current);
        else el.value = current;
    }

    // 有無 Sentinel 都要處理（docs/archive/FEEDBACK-10-PLAN.md §4）：原本只在「沒有」時寫入提示，
    // 之後在 NetIQ 頁補上 Sentinel 再回來，提示不會消失，會一直說「尚未新增任何 Sentinel」
    const hint = document.getElementById('host-netiq-hint');
    const noSentinel = overview.sentinelNames.length === 0;
    // 「填了也沒用」的提示需要被看見：走 statusNote（語意色與圖示由共用元件提供）
    hint.replaceChildren(...(noSentinel
        ? [statusNote('info', '尚未於「NetIQ 維護」頁新增任何 Sentinel，目前只能登錄為待歸屬。')]
        : []));
}

/**
 * 待辦佇列：每一格都是「有主機正處在不會被正確檢查的狀態」，
 * 所以是可點擊的篩選捷徑，不是純數字看板。
 */
function renderQueues() {
    const cards = [
        {
            key: 'pending',
            count: overview.pendingAssignmentCount,
            title: '待歸屬 Sentinel',
            hint: '尚未確定在哪一台 Sentinel 上，確認前不會被輪巡'
        },
        {
            key: 'conflict',
            count: overview.ipConflictCount,
            title: 'IP 衝突',
            hint: '同一 IP 有多台登錄，每組只有最早建立的那台會被輪巡'
        },
        {
            key: 'ungrouped',
            count: overview.ungroupedCount,
            title: '未分組',
            hint: '一般使用者看不到未分組的主機（Admin、Manager、Dev 仍看得到），請補上主機群組'
        }
    ];

    queueContainer.replaceChildren();

    for (const card of cards) {
        const col = document.createElement('div');
        col.className = 'col-12 col-md-4';

        const button = document.createElement('button');
        button.type = 'button';
        button.className = `lf-card w-100 text-start p-3 border-0 ${card.count > 0 ? 'border-start border-4 border-warning' : ''}`;
        button.disabled = card.count === 0;

        const value = document.createElement('div');
        value.className = card.count > 0 ? 'fs-4 lf-text-title' : 'fs-4 lf-text-meta';
        value.textContent = card.count;

        const title = document.createElement('div');
        title.className = 'lf-text-title';
        title.textContent = card.title;

        const hint = document.createElement('div');
        hint.className = 'lf-text-meta';
        hint.textContent = card.count > 0 ? card.hint : '目前沒有待處理項目';

        button.append(value, title, hint);
        button.addEventListener('click', () => {
            statusMode = card.key;
            setupStatusChips();
            currentPage = 1;
            reload();
        });

        col.appendChild(button);
        queueContainer.appendChild(col);
    }
}

/**
 * 狀態單選 chip（沿用舊版下拉的六個值，改用 chip 視覺）＋主機群組多選 chip（§5.1 D-2 新增）。
 * 待辦佇列卡點擊仍走同一個 statusMode，只是改呼叫 setupStatusChips() 同步 active 樣式。
 * §5.4 D-4：篩選改伺服器端分頁，任何 chip 變動都重新查詢（currentPage 重設為 1）。
 */
function setupStatusChips() {
    renderChips(document.getElementById('host-status-chips'), {
        items: [
            { value: '', label: '全部主機' },
            { value: 'local', label: '本機直讀' },
            { value: 'netiq', label: 'NetIQ 來源' },
            { value: 'pending', label: '待歸屬 Sentinel' },
            { value: 'conflict', label: 'IP 衝突' },
            { value: 'silent', label: `未回報（${SILENT_CUTOFF_DAYS} 天以上）` },
            { value: 'ungrouped', label: '未分組' },
            { value: 'inactive', label: '已停用／已併入' }
        ],
        attr: 'status',
        activeValues: [statusMode],
        multi: false,
        onToggle: value => { statusMode = value; currentPage = 1; reload(); }
    });
}

function setupOsChips() {
    renderChips(document.getElementById('host-os-chips'), {
        items: [
            { value: '', label: '全部' },
            { value: 'windows', label: 'Windows' },
            { value: 'linux', label: 'Linux' }
        ],
        attr: 'os',
        activeValues: [osFilter],
        multi: false,
        onToggle: value => { osFilter = value; currentPage = 1; reload(); }
    });
}

function setupPrtgMapChips() {
    renderChips(document.getElementById('host-prtg-chips'), {
        items: [
            { value: '', label: '全部' },
            { value: 'mapped', label: '有對應' },
            { value: 'conflict', label: '衝突' },
            { value: 'unmatched', label: '未對應' }
        ],
        attr: 'prtg',
        activeValues: [prtgMapFilter],
        multi: false,
        onToggle: value => { prtgMapFilter = value; currentPage = 1; reload(); }
    });
}

function setupGroupChips() {
    renderChips(document.getElementById('host-group-chips'), {
        items: hostGroups.map(g => ({ value: String(g.groupId), label: g.groupName })),
        attr: 'group',
        activeValues: [...groupFilter],
        multi: true,
        onToggle: (value, active) => {
            if (active) groupFilter.add(value); else groupFilter.delete(value);
            currentPage = 1;
            reload();
        }
    });
}

/**
 * 目前的篩選條件（不含分頁）。清單查詢與「全選符合篩選」共用同一份組裝——
 * 兩邊各組一次的話，畫面說「符合 N 台」與實際全選到的可能是不同的一批（體檢 X3）。
 */
function activeFilterEntries() {
    const entries = [];
    const keyword = searchInput.value.trim();
    if (keyword) entries.push(['query', keyword]);
    if (statusMode) entries.push(['status', statusMode]);
    if (sentinelFilter.value) entries.push(['sentinel', sentinelFilter.value]);
    if (groupFilter.size > 0) entries.push(['groupIds', [...groupFilter].join(',')]);
    if (osFilter) entries.push(['os', osFilter]);
    if (prtgMapFilter) entries.push(['prtgMap', prtgMapFilter]);
    return entries;
}

/** 是否有任何篩選條件生效；與 currentFilterParams 共用同一份條件清單，新增篩選時兩處不會漏一邊 */
function hasActiveFilter() {
    return activeFilterEntries().length > 0;
}

function currentFilterParams() {
    const params = new URLSearchParams();
    for (const [key, value] of activeFilterEntries()) params.set(key, value);
    params.set('sort', sort.key);
    params.set('dir', sort.dir);
    return params;
}

const searchGuard = createSeqGuard();

/** 伺服器端分頁＋搜尋＋篩選（§5.4 D-4）：任何篩選條件改變都重新呼叫伺服器，不在瀏覽器內二次篩選 */
async function search() {
    const params = currentFilterParams();
    params.set('page', String(currentPage));
    params.set('pageSize', String(pageSize));

    renderLoading(listContainer, 5, { refresh: true });
    const seq = searchGuard.next();
    let result;
    try {
        result = await api.get(`/api/admin/hosts?${params.toString()}`);
    } catch (err) {
        // 過期請求的失敗不處理：使用者此刻在等的是新請求
        if (!searchGuard.isCurrent(seq)) return;
        forgetResult();
        throw err;
    }
    // 回應回來時已有更新的查詢（連打關鍵字、連點篩選）就整份丟掉，不得寫入頁面狀態
    if (!searchGuard.isCurrent(seq)) return;
    lastResult = result;
    currentPageHosts = lastResult.items;
    render();
}

/** 查詢失敗時丟掉上一次的結果，否則之後的重畫會把舊清單蓋回失敗說明與「重試」上 */
function forgetResult() {
    lastResult = null;
    currentPageHosts = [];
}

/**
 * 篩選、換頁、排序後的重載：失敗時換成可重試的失敗態，不留永遠轉圈的骨架。
 * 選項還沒載好時改走完整載入：清單上有「編輯」，用空選項開表單再儲存會清掉既有設定。
 */
function reload() {
    return optionsReady ? guardLoad(LOAD_CONTAINERS, search) : guardLoad(LOAD_CONTAINERS, load);
}

/**
 * 全選符合目前篩選的主機（體檢 X3）。
 *
 * 為什麼需要：批次改群組過去只能逐筆勾，「把某個網段的 500 台加進新群組」＝翻 50 頁、
 * 勾 500 次；實務上使用者會放棄改用 CSV，但 hosts.csv 已於回饋第十一輪 §2a 退役。
 * 伺服器端以**篩選條件**解析出 id 清單，不需要使用者逐頁翻過去。
 */
async function selectAllMatching(button) {
    const restore = withBusy(button, '選取中');
    try {
        const result = await api.get(`/api/admin/hosts/ids?${currentFilterParams().toString()}`);

        // 只知道 id 還不夠：選取列要顯示主機名。已在本頁載入過的用現成物件，
        // 其餘先以 id 佔位；佔位也要帶負責人，批次「移除」才列得出別頁主機上的停用者
        for (const hostId of result.hostIds) {
            if (selectedHosts.has(hostId)) continue;
            const known = currentPageHosts.find(h => h.hostId === hostId);
            selectedHosts.set(hostId, known ??
                { hostId, hostName: `#${hostId}`, ownerUserIds: result.ownerUserIds[hostId] ?? [] });
        }

        if (result.truncated) {
            toast(`符合條件共 ${result.total} 台，本次選取上限 ${result.hostIds.length} 台，` +
                  '請於套用後調整篩選再選取其餘主機。', 'warning', 8000);
        } else {
            toast(`已選取符合目前篩選的 ${result.hostIds.length} 台主機。`, 'success');
        }
        redraw();
    } catch {
        // 錯誤已由 api.js 顯示
    } finally {
        restore();
    }
}

/** 頁面自己發起的重畫（全選、批次改完）：清單重查中只更新選取列，新結果到了自然照選取集合畫 */
function redraw() {
    if (isRefreshing(listContainer)) selection.renderBar();
    else render();
}

function render() {
    // 查詢失敗後清單上是失敗說明，但選取列的動作仍會呼叫這裡：只更新選取列
    if (!lastResult) {
        selection.renderBar();
        return;
    }

    document.getElementById('host-count').textContent = `共 ${lastResult.total} 台`;

    const hasFilter = hasActiveFilter();

    renderTable(listContainer, {
        columns: [
            { title: '', className: 'lf-checkbox-cell', renderHeader: selection.selectAllHeaderCheckbox, render: selection.rowCheckboxCell },
            { title: '主機', sortKey: 'name', render: hostNameCell },
            { title: '來源', sortKey: 'source', render: sourceCell },
            { title: 'IP', sortKey: 'ip', render: h => roleText('lf-text-data text-nowrap', h.ipAddress ?? '') },
            { title: 'OS', sortKey: 'os', render: h => roleText('lf-text-meta', h.os === 'linux' ? 'Linux' : 'Windows') },
            { title: '分級', render: tierCell },
            { title: '角色描述', sortKey: 'roleDesc', render: h => roleText('lf-text-meta', h.roleDesc ?? '') },
            { title: '主機群組', render: h => badges(h.groupNames, '未分組（一般使用者看不到）') },
            { title: '負責人', render: h => badges(h.ownerNames, '未指定') },
            { title: '最近回報', sortKey: 'lastReport', sortDefaultDir: 'desc', render: lastReportCell },
            { title: '', className: 'text-end', render: actionsCell }
        ],
        rows: currentPageHosts,
        sort,
        onSort: (key, dir) => {
            sort = { key, dir };
            currentPage = 1;
            reload();
        },
        empty: !hasFilter && lastResult.total === 0
            ? { title: '尚無主機', hint: '批次分析執行時會自動登記本機；NetIQ 主機請用「新增主機」或「批次登錄 NetIQ 主機」建立。' }
            : { title: '沒有符合條件的主機', hint: '請調整搜尋或篩選條件後再試。' }
    });

    renderPager('host-pager', lastResult, {
        pageSizeKey: 'hosts',
        onPage: (page, size) => { currentPage = page; pageSize = size; reload(); }
    });

    selection.renderBar();
}

function hostNameCell(host) {
    const wrap = document.createElement('div');

    const name = document.createElement('div');
    name.className = 'lf-text-title';
    name.textContent = host.hostName;
    wrap.appendChild(name);

    // Sentinel 回報的主機名：NetIQ 主機以 IP 登錄，沒有這行就認不出是哪台機器
    if (host.displayName) {
        const display = document.createElement('div');
        display.className = 'lf-text-meta';
        display.textContent = host.displayName;
        wrap.appendChild(display);
    }

    const badgeRow = document.createElement('div');
    badgeRow.className = 'mt-1';
    for (const badge of statusBadges(host)) badgeRow.appendChild(badge);
    if (badgeRow.childElementCount > 0) wrap.appendChild(badgeRow);

    return wrap;
}

/**
 * 狀態徽章：只標「需要人做點什麼」的狀態。
 * 一切正常的主機不掛徽章，異常才顯眼——反過來做的話滿畫面徽章等於沒有徽章。
 */
function statusBadges(host) {
    const badges = [];

    if (host.mergedInto) {
        badges.push(badge('已併入其他主機', 'secondary'));
    } else if (!host.active) {
        badges.push(badge('停用（不分析）', 'secondary'));
    } else {
        if (host.source === 'netiq' && !host.netiqServer) {
            badges.push(badge('待歸屬 Sentinel', 'warning'));
        }
        if (unpolledIds.has(host.hostId)) {
            badges.push(badge('IP 衝突：今晚不會輪巡', 'danger'));
        } else if (conflictIds.has(host.hostId)) {
            badges.push(badge('IP 衝突', 'warning'));
        }
        if (host.groupIds.length === 0) {
            badges.push(badge('未分組', 'warning'));
        }
    }

    // PRTG 提示：後端只對未回報主機給值；措辭只陳述 PRTG 看到的事實，不替使用者下診斷
    const prtg = prtgHintBadge(host);
    if (prtg) badges.push(prtg);

    return badges;
}

function prtgHintBadge(host) {
    let text;
    let variant;
    switch (host.prtgHint) {
        case 'down': text = 'PRTG 鏡像：監測項目異常，請查感測器'; variant = 'danger'; break;
        case 'up': text = 'PRTG 鏡像：有監測項目正常，未回報原因待查'; variant = 'warning'; break;
        case 'unknown': text = 'PRTG：無資料'; variant = 'secondary'; break;
        case 'no-map': text = '無 PRTG 對應'; variant = 'secondary'; break;
        default: return null;
    }
    if (host.prtgHintStale) text += '（鏡像過期）';
    if (host.prtgHint === 'no-map' && canViewAll) return prtgUnmatchedLink(host, text, variant);
    return badge(text, variant);
}

/** 「無 PRTG 對應」徽章的連結版：落到 PRTG 維護頁「鏡像狀態」的未對應清單，並把該台釘在最上面 */
function prtgUnmatchedLink(host, text, variant) {
    const link = document.createElement('a');
    link.className = `lf-badge lf-badge--${variant} me-1 lf-touch-36`;
    link.href = appUrl(`/admin/prtg?focus=unmatched&hostId=${encodeURIComponent(host.hostId)}#mirror`);
    link.title = '前往 PRTG 維護頁的未對應主機清單';
    link.textContent = text;
    return link;
}

/** 分級徽章（回饋十九輪批次G）：核心用醒目色引起注意，一般不特別強調，測試用中性色 */
function tierCell(host) {
    const variant = host.tier === 'core' ? 'danger' : host.tier === 'test' ? 'secondary' : 'light border';
    return badge(host.tierText ?? '一般', variant);   // tierText 由後端 HostDtoMapper 供給，前端不維護第二份中文字典
}

function badge(text, variant) {
    const el = document.createElement('span');
    el.className = `lf-badge lf-badge--${variant} me-1`;
    el.textContent = text;
    return el;
}

function sourceCell(host) {
    const wrap = document.createElement('span');
    wrap.className = 'lf-text-meta text-nowrap';
    wrap.textContent = host.source === 'netiq' ? 'NetIQ' : '本機直讀';

    if (host.netiqServer) {
        const server = document.createElement('div');
        server.textContent = host.netiqServer;
        wrap.appendChild(server);
    }
    return wrap;
}

/**
 * 最近回報時間：未回報由伺服器與清單篩選共用的判定標紅。
 * 這正是「沒告警 ≠ 沒問題」的一種——批次沒跑就不會有任何風險紀錄，
 * 畫面上必須看得出是「真的沒事」還是「根本沒在看」。
 *
 * 新主機寬限期亦由同一後端判定，避免頁面與篩選對同一台主機說法不同。
 */
function lastReportCell(host) {
    const span = document.createElement('span');

    if (!host.lastReportAt) {
        span.className = host.isSilent ? 'lf-text-alert' : 'lf-text-meta';
        span.textContent = '尚未回報';
        return span;
    }

    const days = (Date.now() - new Date(host.lastReportAt).getTime()) / 86400000;
    span.textContent = formatDateTime(host.lastReportAt);
    span.className = host.isSilent ? 'lf-text-alert text-nowrap' : 'lf-text-data text-nowrap';
    if (host.isSilent) {
        span.title = `已 ${Math.floor(days)} 天沒有回報`;
    }
    return span;
}

function badges(names, emptyText) {
    if (!names || names.length === 0) {
        const span = document.createElement('span');
        span.className = 'lf-text-meta';
        span.textContent = emptyText;
        return span;
    }

    const wrap = document.createElement('span');
    for (const name of names) {
        const el = document.createElement('span');
        el.className = 'lf-badge lf-badge--light border me-1';
        el.textContent = name;
        wrap.appendChild(el);
    }
    return wrap;
}

function actionsCell(host) {
    const wrap = document.createElement('div');
    wrap.className = 'd-flex gap-1 justify-content-end';

    if (host.mergedInto) {
        wrap.appendChild(button('解除合併', { variant: 'outline-secondary', onClick: () => unmerge(host) }));
        return wrap;
    }

    wrap.appendChild(button('編輯', { variant: 'outline-primary', onClick: () => openModal(host) }));
    wrap.appendChild(host.active
        ? button('停用', { variant: 'outline-secondary', onClick: () => setActive(host, false) })
        : button('啟用', { variant: 'outline-secondary', onClick: () => setActive(host, true) }));

    return wrap;
}

async function setActive(host, active) {
    if (!active) {
        const confirmed = await confirmAction({
            title: '停用主機',
            message: `停用 ${host.hostName} 後將不再分析這台主機，既有的歷史紀錄與報告會保留。要繼續嗎？`,
            confirmText: '停用'
        });
        if (!confirmed) return;
    }

    try {
        const saved = await api.put(`/api/admin/hosts/${host.hostId}/active`, { active });
        toast(active ? '已啟用主機' : '已停用主機', 'success');
        if (saved?.remapWarning) toast(saved.remapWarning, 'warning');
        await guardLoad(LOAD_CONTAINERS, load);
    } catch {
        // 錯誤已由 api.js 顯示
    }
}

async function unmerge(host) {
    const confirmed = await confirmAction({
        title: '解除合併',
        message: `${host.hostName} 將恢復為獨立主機並重新啟用。` +
            '合併時帶入對方的群組／負責人等設定不會自動收回，請解除後一併確認。',
        confirmText: '解除',
        confirmVariant: 'primary'
    });
    if (!confirmed) return;

    try {
        await api.post(`/api/admin/hosts/${host.hostId}/unmerge`, {});
        toast('已解除合併', 'success');
        await guardLoad(LOAD_CONTAINERS, load);
    } catch {
        // 錯誤已由 api.js 顯示
    }
}

const conflictBox = document.getElementById('host-conflict');

function clearConflict() {
    conflictBox.replaceChildren();
    conflictBox.classList.add('d-none');
}

function showConflict() {
    conflictBox.replaceChildren(...conflictNotice(reloadAfterConflict));
    conflictBox.classList.remove('d-none');
    scrollToElement(conflictBox, { block: 'center' });
}

/** 使用者按「重新載入」才換成伺服器的最新值（這時才會丟掉自己填的內容） */
async function reloadAfterConflict(event) {
    const pressed = event.currentTarget;
    const hostId = editingHost?.hostId;
    const modalElement = document.getElementById('host-modal');
    const restore = withBusy(pressed, '載入中', modalElement);
    let fresh = null;
    try {
        fresh = await api.get(`/api/admin/hosts/${hostId}`);
    } catch {
        // 錯誤已由 api.js 顯示；填的內容與提示留著，可以再按一次
    } finally {
        restore();
    }
    if (!fresh) return;
    // 清單與勾選也換成最新：否則關窗後再按「編輯」拿到的還是舊版本
    if (selectedHosts.has(hostId)) selectedHosts.set(hostId, fresh);
    guardLoad(LOAD_CONTAINERS, load);
    // 按鈕已經不在畫面上（視窗關掉或改開別台）：不蓋掉後來的內容
    if (!pressed.offsetParent) return;
    openModal(fresh);
    clearModalGuard(modalElement);   // 內容換成最新值：此刻沒有未儲存的輸入
    modalElement.focus({ preventScroll: true });   // 「重新載入」已收掉：焦點留在視窗裡，Esc 才有作用
}

/** 主機身上有、選項清單沒有的值：保留成勾選中的選項，才不會因清單過舊被當成取消 */
function withKept(options, ids, names) {
    const listed = new Set(options.map(o => o.id));
    const kept = (ids ?? []).map((id, i) => ({ id, label: names?.[i] ?? String(id), checked: true }))
        .filter(o => !listed.has(o.id));
    return options.concat(kept);
}

/** Sentinel 下拉同理：選不到的值瀏覽器會顯示成空白，送出就變成沒有歸屬 */
function setSentinel(name) {
    const select = document.getElementById('host-netiq');
    [...select.options].filter(o => o.dataset.kept).forEach(o => o.remove());
    if (name && ![...select.options].some(o => o.value === name)) {
        const option = document.createElement('option');
        option.value = name;
        option.textContent = name;
        option.dataset.kept = '1';
        select.appendChild(option);
    }
    select.value = name ?? '';
}

function openModal(host) {
    editingHost = host;
    clearConflict();
    clearFieldError(document.getElementById('host-name'));
    document.getElementById('host-modal-title').textContent = host ? `編輯 ${host.hostName}` : '新增主機';
    document.getElementById('host-name').value = host?.hostName ?? '';
    document.getElementById('host-name').disabled = !!host;   // 建立後不可改

    document.getElementById('host-ip').value = host?.ipAddress ?? '';
    setSentinel(host?.netiqServer);
    document.getElementById('host-role-desc').value = host?.roleDesc ?? '';
    document.getElementById('host-os').value = host?.os ?? 'windows';
    document.getElementById('host-tier').value = host?.tier ?? 'standard';
    document.getElementById('host-active').checked = host?.active ?? true;

    checkboxList(document.getElementById('host-groups'), withKept(hostGroups.map(g => ({
        id: g.groupId,
        label: g.groupName,
        checked: host?.groupIds?.includes(g.groupId) ?? false
    })), host?.groupIds, host?.groupNames), '尚無主機群組，請先於「群組與授權」建立。');

    // 已停用的人只在「這台原本就掛著他」時列出：不列出來，儲存時就等於替使用者拿掉
    const owned = new Set(host?.ownerUserIds ?? []);
    checkboxList(document.getElementById('host-owners'), withKept(users.filter(u => u.active || owned.has(u.userId)).map(u => ({
        id: u.userId,
        label: formatUserName(u.displayName, u.account) + (u.active ? '' : '（已停用）'),
        checked: owned.has(u.userId)
    })), host?.ownerUserIds, host?.ownerNames), '尚無使用者，請先建立或匯入使用者。', { filterable: true });

    opened = { groupIds: selectedIds('host-groups'), ownerIds: selectedIds('host-owners') };
    modal.show();
}

function sameIds(a, b) {
    return a.length === b.length && a.every(id => b.includes(id));
}

form.addEventListener('submit', async event => {
    event.preventDefault();

    const hostName = document.getElementById('host-name').value.trim();
    if (!hostName) {
        toast('請輸入主機名稱', 'warning');
        return;
    }

    const groupIds = selectedIds('host-groups');
    const ownerIds = selectedIds('host-owners');

    const saveButton = document.getElementById('host-save');
    const hostModal = document.getElementById('host-modal');
    const restore = withBusy(saveButton, '儲存中', hostModal);
    const sameOpening = holdOpening(hostModal);
    const isNew = !editingHost;
    const mine = opened;
    clearConflict();

    try {
        // 基本欄位、群組、負責人一次送出、比對同一個版本；沒改的清單送 null（不動）
        const saved = await api.post('/api/admin/hosts', {
            hostName,
            ipAddress: document.getElementById('host-ip').value.trim() || null,
            netiqServer: document.getElementById('host-netiq').value.trim() || null,
            roleDesc: document.getElementById('host-role-desc').value.trim(),
            os: document.getElementById('host-os').value,
            tier: document.getElementById('host-tier').value,
            active: document.getElementById('host-active').checked,
            isNew,
            version: editingHost?.version ?? null,
            groupIds: sameIds(groupIds, mine.groupIds) ? null : groupIds,
            ownerUserIds: sameIds(ownerIds, mine.ownerIds) ? null : ownerIds
        }, { silent: true });

        toast(`${isNew ? '已新增主機' : '已更新主機'} ${hostName}`, 'success');
        // 改了 IP／啟用狀態會重算今天的 PRTG 對應；重算失敗不影響儲存，但要說出來，
        // 否則使用者看到 PRTG 區塊還是舊的，會以為存檔沒生效（docs/PRTG-SPEC.md §4）
        if (saved.remapWarning) toast(saved.remapWarning, 'warning');
        if (sameOpening()) modal.hide();
        await guardLoad(LOAD_CONTAINERS, load);
    } catch (error) {
        // 視窗與輸入保留。撞名寫在名稱欄位下面、版本衝突寫在視窗內，都不另外跳通知
        if (error?.code === 'name_taken' && sameOpening()) {
            const nameInput = document.getElementById('host-name');
            setFieldError(nameInput, error.message);
            nameInput.addEventListener('input', () => clearFieldError(nameInput), { once: true });
            nameInput.focus();
        }
        // 只有版本衝突才叫人重新載入；其他 409（例如監看範圍清除中）照後端訊息說
        else if (error?.code === 'conflict' && !isNew && sameOpening()) showConflict();
        else reportSaveFailure(error, sameOpening, hostName);
        // 新增被 400 擋下多半是名稱已被別人建立：訊息叫人到清單找它，清單上要有它。
        // 重載不等它回來：儲存鈕要先恢復，才能接著改
        if (isNew && error?.status === 400) guardLoad(LOAD_CONTAINERS, load);
    } finally {
        sameOpening.done();
        restore();
    }
});

bulkForm.addEventListener('submit', async event => {
    event.preventDefault();

    const lines = document.getElementById('bulk-lines').value;
    if (!lines.trim()) {
        toast('請貼上主機清單', 'warning');
        return;
    }

    const saveButton = document.getElementById('bulk-save');
    const bulkElement = document.getElementById('bulk-modal');
    const restore = withBusy(saveButton, '登錄中', bulkElement);
    const sameOpening = holdOpening(bulkElement);

    try {
        const result = await api.post('/api/admin/netiq/hosts/bulk', {
            netiqServer: document.getElementById('bulk-netiq').value.trim() || null,
            os: document.getElementById('bulk-os').value,
            tier: document.getElementById('bulk-tier').value,
            lines
        }, { silent: true });

        if (sameOpening()) {
            renderBulkResult(result);
            clearModalGuard(document.getElementById('bulk-modal'));   // 已登錄、視窗還開著看略過的行：關閉時不再問要不要放棄
        }
        if (result.addedCount + result.updatedCount > 0) toast(`已新增 ${result.addedCount} 台、更新 ${result.updatedCount} 台`, 'success');
        else toast('沒有登錄任何主機，請看略過的原因', 'warning');
        await guardLoad(LOAD_CONTAINERS, load);
    } catch (error) {
        reportSaveFailure(error, sameOpening, '批次登錄');
    } finally {
        sameOpening.done();
        restore();
    }
});

/**
 * 略過的行逐筆列出。只說「略過 N 行」等於要使用者自己比對哪幾台沒進來，
 * 那是把系統知道的事推回給人做。
 */
function renderBulkResult(result) {
    const container = document.getElementById('bulk-result');
    container.replaceChildren();

    const tone = result.addedCount + result.updatedCount === 0 ? 'warning' : result.skipped.length > 0 ? 'info' : 'success';
    container.appendChild(statusNote(tone,
        `新增 ${result.addedCount} 台、更新 ${result.updatedCount} 台、略過 ${result.skipped.length} 行。`));
    if (result.reactivated.length > 0) {
        container.appendChild(statusNote('info', `原本停用、這次重新啟用：${result.reactivated.join('、')}。`));
    }

    if (result.skipped.length === 0) return;

    const list = document.createElement('ul');
    list.className = 'list-group';

    for (const line of result.skipped) {
        const item = document.createElement('li');
        item.className = 'list-group-item';

        const location = document.createElement('span');
        location.className = 'lf-text-title me-2';
        location.textContent = `第 ${line.lineNumber} 行`;

        const raw = document.createElement('code');
        raw.className = 'me-2';
        raw.textContent = line.rawLine;

        const reason = document.createElement('span');
        reason.className = 'lf-text-meta';
        reason.textContent = line.reason;

        item.append(location, raw, reason);
        list.appendChild(item);
    }

    container.appendChild(list);
}

function selectedIds(containerId) {
    return Array.from(document.querySelectorAll(`#${containerId} input:checked`))
        .map(input => Number(input.value));
}

/**
 * 批次設定群組 modal（docs/archive/FEEDBACK-5-PLAN.md §8）：頂部列出已勾選主機（沿用
 * .lf-bulk-assign-hosts 限高捲動樣式）＋現有群組徽章，套用前先看得到「會動到誰」。
 * 主機物件全部來自逐列勾選當下存下的 selectedHosts，不重新打 API——
 * 這正是選取跨頁保留唯一需要付出的代價：徽章反映的是勾選當下的狀態，
 * 不是即時最新值，但這裡的視窗極短（勾完就套用），可接受。
 */
function openBatchGroupsModal() {
    const hosts = [...selectedHosts.values()].sort((a, b) => compareText(a.hostName, b.hostName));

    batchTargets = [...selectedHosts.keys()];
    document.getElementById('batch-groups-hosts-label').textContent = `已勾選主機（${hosts.length} 台）`;
    const list = document.getElementById('batch-groups-hosts');
    list.replaceChildren();
    for (const host of hosts) {
        const row = document.createElement('div');
        row.className = 'mb-1';
        const name = document.createElement('span');
        name.className = 'me-2';
        name.textContent = host.hostName;
        row.append(name, badges(host.groupNames, '未分組'));
        list.appendChild(row);
    }

    document.getElementById('batch-groups-mode-add').checked = true;
    checkboxList(document.getElementById('batch-groups-checks'), hostGroups.map(g => ({
        id: g.groupId,
        label: g.groupName,
        checked: false
    })), '尚無主機群組，請先於「群組與授權」建立。');

    updateReplaceWarning();
    batchGroupsModal.show();
}

/**
 * 批次設定分級 modal（回饋十九輪批次G，形狀同 openBatchGroupsModal）：頂部列出已勾選主機
 * 與現有分級徽章，套用前先看得到「會動到誰」。
 */
function openBatchTierModal() {
    const hosts = [...selectedHosts.values()].sort((a, b) => compareText(a.hostName, b.hostName));

    batchTargets = [...selectedHosts.keys()];
    document.getElementById('batch-tier-hosts-label').textContent = `已勾選主機（${hosts.length} 台）`;
    const list = document.getElementById('batch-tier-hosts');
    list.replaceChildren();
    for (const host of hosts) {
        const row = document.createElement('div');
        row.className = 'mb-1';
        const name = document.createElement('span');
        name.className = 'me-2';
        name.textContent = host.hostName;
        row.append(name, badge(host.tierText ?? '一般', 'light border'));
        list.appendChild(row);
    }

    document.getElementById('batch-tier-select').value = 'standard';
    batchTierModal.show();
}

/**
 * 批次指派負責人 modal（回饋第 50 輪批次F-2，形狀同 openBatchGroupsModal）：
 * 頂部列出已勾選主機與現有負責人，使用者多選沿用編輯主機的 checkboxList（可篩選）。
 */
function openBatchOwnersModal() {
    const hosts = [...selectedHosts.values()].sort((a, b) => compareText(a.hostName, b.hostName));

    batchTargets = [...selectedHosts.keys()];
    document.getElementById('batch-owners-hosts-label').textContent = `已勾選主機（${hosts.length} 台）`;
    const list = document.getElementById('batch-owners-hosts');
    list.replaceChildren();
    for (const host of hosts) {
        const row = document.createElement('div');
        row.className = 'mb-1';
        const name = document.createElement('span');
        name.className = 'me-2';
        name.textContent = host.hostName;
        row.append(name, badges(host.ownerNames, '未指定'));
        list.appendChild(row);
    }

    document.getElementById('batch-owners-mode-add').checked = true;
    batchTargetOwners = new Set(hosts.flatMap(h => h.ownerUserIds ?? []));
    document.getElementById('batch-owners-checks').replaceChildren();
    renderBatchOwnerChecks();

    batchOwnersModal.show();
}

/**
 * 「移除」要拿得掉已停用的人，所以只有這個模式另外列出掛在勾選主機上的停用者；
 * 切換模式時，還在清單上的勾選保留
 */
function renderBatchOwnerChecks() {
    const mode = document.querySelector('input[name="batch-owners-mode"]:checked')?.value;
    const kept = new Set(selectedIds('batch-owners-checks'));
    const listed = users.filter(u => u.active || (mode === 'remove' && batchTargetOwners.has(u.userId)));
    checkboxList(document.getElementById('batch-owners-checks'), listed.map(u => ({
        id: u.userId,
        label: formatUserName(u.displayName, u.account) + (u.active ? '' : '（已停用）'),
        checked: kept.has(u.userId)
    })), '尚無使用者，請先建立或匯入使用者。', { filterable: true });
}

/** 「取代」模式下若沒勾任何群組，套用後這些主機會全部變成未分組——先警告 */
function updateReplaceWarning() {
    const mode = document.querySelector('input[name="batch-groups-mode"]:checked').value;
    const warning = document.getElementById('batch-groups-replace-warning');

    if (mode !== 'replace' || selectedIds('batch-groups-checks').length > 0) {
        reveal(warning, false);   // 字留著才有東西可以收，下次出現時會換掉
        return;
    }

    warning.replaceChildren(statusNote('error', `${batchTargets.length} 台將變成未分組，一般使用者會看不到。`));
    reveal(warning, true);
}

document.querySelectorAll('input[name="batch-groups-mode"]').forEach(el =>
    el.addEventListener('change', updateReplaceWarning));
document.getElementById('batch-groups-checks').addEventListener('change', updateReplaceWarning);
document.querySelectorAll('input[name="batch-owners-mode"]').forEach(el =>
    el.addEventListener('change', renderBatchOwnerChecks));

document.getElementById('btn-batch-groups').addEventListener('click', openBatchGroupsModal);
document.getElementById('btn-batch-tier').addEventListener('click', openBatchTierModal);
document.getElementById('btn-batch-owners').addEventListener('click', openBatchOwnersModal);
document.getElementById('link-owner-csv').href = appUrl('/admin/imports');
document.getElementById('btn-select-all-matching')
    .addEventListener('click', event => selectAllMatching(event.currentTarget));
document.getElementById('btn-clear-selection').addEventListener('click', () => selection.clear());

/**
 * 批次設定群組後的提示（第 81 輪批次 U，F17-3）：設定的目標群組裡，沒有任何派工池群組看得到的那幾個。
 * 這些群組的主機不會被自動派工，所以要當場講，並附連到授權矩陣的「去授權」。沒有這種群組回 null。
 */
export function noPoolGroupsNotice(noPoolGroups) {
    const names = (noPoolGroups ?? []).map(g => g.groupName);
    if (names.length === 0) return null;
    return {
        message: `主機群組「${names.join('、')}」沒有任何派工池群組看得到，裡面的主機不會被自動派工。`,
        link: { href: appUrl('/admin/groups#access'), text: '去授權' }
    };
}

document.getElementById('batch-groups-form').addEventListener('submit', async event => {
    event.preventDefault();

    const groupIds = selectedIds('batch-groups-checks');
    const mode = document.querySelector('input[name="batch-groups-mode"]:checked').value;
    const hostIds = batchTargets;
    if (mode === 'replace' && groupIds.length === 0 &&
        !await confirmAction({ message: `${hostIds.length} 台將變成未分組，一般使用者會看不到。確定取代？` })) return;

    const saveButton = document.getElementById('batch-groups-save');
    const modalElement = document.getElementById('batch-groups-modal');
    const restore = withBusy(saveButton, '套用中', modalElement);
    const sameOpening = holdOpening(modalElement);
    const label = `${hostIds.length} 台主機的主機群組`;

    try {
        const result = await api.put('/api/admin/hosts/groups/batch', {
            hostIds,
            groupIds,
            mode
        }, { silent: true });

        toast(result.skipped.length > 0
            ? `已更新 ${result.updatedCount} 台主機的主機群組，略過 ${result.skipped.length} 台（已併入其他主機）`
            : `已更新 ${result.updatedCount} 台主機的主機群組`, 'success');

        // F17-3：目標群組沒有任何派工池群組看得到時，當場提醒並附「去授權」
        const notice = noPoolGroupsNotice(result.noPoolGroups);
        if (notice) toast(notice.message, 'warning', 12000, { link: notice.link });

        selection.clear();
        if (sameOpening()) batchGroupsModal.hide();
        await guardLoad(LOAD_CONTAINERS, load);
    } catch (error) {
        reportSaveFailure(error, sameOpening, label);
    } finally {
        sameOpening.done();
        restore();
    }
});

document.getElementById('batch-tier-form').addEventListener('submit', async event => {
    event.preventDefault();

    const tier = document.getElementById('batch-tier-select').value;
    const hostIds = batchTargets;

    const saveButton = document.getElementById('batch-tier-save');
    const modalElement = document.getElementById('batch-tier-modal');
    const restore = withBusy(saveButton, '套用中', modalElement);
    const sameOpening = holdOpening(modalElement);
    const label = `${hostIds.length} 台主機的主機分級`;

    try {
        const result = await api.put('/api/admin/hosts/tier/batch', {
            hostIds,
            tier
        }, { silent: true });

        toast(result.skipped.length > 0
            ? `已更新 ${result.updatedCount} 台主機的主機分級，略過 ${result.skipped.length} 台（已併入其他主機）`
            : `已更新 ${result.updatedCount} 台主機的主機分級`, 'success');

        selection.clear();
        if (sameOpening()) batchTierModal.hide();
        await guardLoad(LOAD_CONTAINERS, load);
    } catch (error) {
        reportSaveFailure(error, sameOpening, label);
    } finally {
        sameOpening.done();
        restore();
    }
});

document.getElementById('batch-owners-form').addEventListener('submit', async event => {
    event.preventDefault();

    const ownerUserIds = selectedIds('batch-owners-checks');
    const mode = document.querySelector('input[name="batch-owners-mode"]:checked').value;
    const hostIds = batchTargets;
    if (ownerUserIds.length === 0 && mode !== 'replace') {
        toast('請至少勾選一位使用者', 'warning');
        return;
    }
    if (ownerUserIds.length === 0 && !await confirmAction({ message: `${hostIds.length} 台將變成沒有負責人，確定取代？` })) return;

    const saveButton = document.getElementById('batch-owners-save');
    const modalElement = document.getElementById('batch-owners-modal');
    const restore = withBusy(saveButton, '套用中', modalElement);
    const sameOpening = holdOpening(modalElement);
    const label = `${hostIds.length} 台主機的負責人`;

    try {
        const result = await api.put('/api/admin/hosts/owners/batch', {
            hostIds,
            ownerUserIds,
            mode
        }, { silent: true });

        // 就地更新：以回傳的主機列替換本頁與勾選中的同一台，保留勾選、頁碼與捲動位置
        const updated = new Map(result.hosts.map(h => [h.hostId, h]));
        // 未回報與 PRTG 提示只有清單查詢才算，回傳的列沒有：沿用畫面上原有的
        const merge = old => {
            const fresh = updated.get(old.hostId);
            return fresh ? { ...fresh, isSilent: old.isSilent, prtgHint: old.prtgHint, prtgHintStale: old.prtgHintStale } : old;
        };
        currentPageHosts = currentPageHosts.map(merge);
        for (const [id, host] of selectedHosts) selectedHosts.set(id, merge(host));
        redraw();

        toast(`已更新 ${result.updatedCount} 台主機的負責人`, 'success');
        if (sameOpening()) batchOwnersModal.hide();
    } catch (error) {
        reportSaveFailure(error, sameOpening, label);
    } finally {
        sameOpening.done();
        restore();
    }
});

document.getElementById('btn-new-host').addEventListener('click', () => openModal(null));
document.getElementById('btn-bulk-hosts').addEventListener('click', () => {
    document.getElementById('bulk-lines').value = '';
    document.getElementById('bulk-os').value = 'windows';
    document.getElementById('bulk-tier').value = 'standard';
    document.getElementById('bulk-result').replaceChildren();
    bulkModal.show();
});

// 搜尋輸入防抖（§5.4 D-4）：伺服器端搜尋改成每次打字都發請求的話，兩千台規模下會塞爆——
// 停止輸入 300ms 後才查詢
searchInput.addEventListener('input', () => {
    clearTimeout(searchDebounce);
    searchDebounce = setTimeout(() => { currentPage = 1; reload(); }, 300);
});
sentinelFilter.addEventListener('change', () => { currentPage = 1; reload(); });
setupStatusChips();

guardLoad(LOAD_CONTAINERS, load);
