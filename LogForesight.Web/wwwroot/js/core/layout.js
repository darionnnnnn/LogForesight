/**
 * 主版面的共用行為（docs/WEB-SPEC.md §8.5）：側欄選單、目前使用者、登出。
 *
 * 選單依能力顯示，但這**只是顯示層的方便**——真正的防線在後端的 PermissionFilter。
 * 前端藏起來的按鈕擋不住任何人，藏起來只是為了不讓使用者點到必定失敗的功能。
 */

import { api, getCurrentUser, hasCapability } from './api.js';
import { appUrl, appPath } from './paths.js';
import { icon, button, linkButton, nameHelpButton } from './ui.js';
import { disclosure } from './elements.js';
import { FONT_SCALE_EVENT } from './reveal.js';
import { reveal, transitionsDone } from './motion.js';
import { safeStorage } from './storage.js';
import { normalizeFontScale } from './font-scale.js';
import { formatUserName, formatNumber, formatDateTime } from './format.js';
import { initBrandAlign } from './brand-align.js';
import { installModalGuard } from './modal-guard.js';
import { startBadgePolling } from './badges.js';
import { pollWhile } from './async-guards.js';
import { clearAllDraftsForUser } from './note-editor.js';
import { initHostQuickSearch } from './host-quick-search.js';
import { initAiAssistant } from './ai-assistant.js';

/**
 * 詳情頁路徑前綴 → 父選單 href：詳情頁不在選單上，沒有這張表就沒有任何項目高亮。
 * 比對一律用 appPath()（已去掛載前綴）；parent 以 `/` 結尾代表前綴比對
 * （「我的交辦」的 href 帶使用者編號，是動態值），否則為完整比對。
 */
const DETAIL_PARENTS = [
    { prefix: '/hosts/', parent: '/admin/hosts' },
    { prefix: '/handlers/', parent: '/handlers/' },
    { prefix: '/records/', parent: '/records' },
    { prefix: '/work-orders/', parent: '/work-orders' }
];

/**
 * 選單分組（requires 為 null 代表所有已登入者可見）。分組讓 11 個項目按用途歸類，
 * 避免管理與監控功能平鋪成一長串。空 section（例如一般使用者看不到任何系統管理項）不渲染標題。
 */
const NAV_SECTIONS = [
    {
        label: '監控作業',
        items: [
            // 動態 href：連到「自己」的處理人工作頁——處理人每天的起點，擺在第一位。
            // ServerAdmin 帳號 userId=0，沒有對應的 WebUser，同 BUSINESS_PAGES 的既有邏輯隱藏（hideForServerAdmin）。
            // 條件是 Handle（處理能力）：Manager、Dev 沒有，進去只會看到空清單；只靠主機／問題負責人取得處理能力的人，
            // 後端登入時已把隱含的 User 角色算進 /api/auth/me 的 capabilities，前端用同一份能力判斷即可
            { href: user => `/handlers/${user.userId}`, label: '我的交辦', icon: 'inbox', requires: 'Handle', hideForServerAdmin: true },
            { href: '/', label: '總覽儀表板', icon: 'speedometer2', requires: null },
            { href: '/records', label: '問題查詢', icon: 'search', requires: null },
            { href: '/work-orders', label: '交辦總覽', icon: 'inbox', requires: ['Assign', 'ViewAll'] },
            { href: '/permission-changes', label: '權限異動檢核', icon: 'clipboard-check', requires: 'ConfirmPermission' },
            { href: '/reports', label: '報表', icon: 'file-earmark-text', requires: null }
        ]
    },
    {
        label: '系統管理',
        // 項目最多的一組，視窗矮時最先被自動收合（見 autoCollapseIfNeeded）
        collapsible: true,
        items: [
            { href: '/admin/rules', label: '規則維護', icon: 'sliders', requires: 'Maintain' },
            { href: '/admin/hosts', label: '主機', icon: 'hdd-network', requires: 'Maintain' },
            { href: '/admin/users', label: '使用者', icon: 'people', requires: 'Maintain' },
            { href: '/admin/groups', label: '群組與授權', icon: 'diagram-3', requires: 'Maintain' },
            // 問題負責與靜音（回饋十八輪批次F 建立「問題負責人」、回饋十九輪批次F 擴充機房結論）：
            // 以 (Source,EventId) 為鍵指派跨主機負責人＋記錄機房結論——放在主機／群組之後，
            // 同屬「誰負責什麼」這條動線
            { href: '/admin/issue-owners', label: '問題負責與靜音', icon: 'people', requires: 'Maintain' },
            { href: '/admin/imports', label: '資料匯入', icon: 'upload', requires: 'Maintain' },
            { href: '/admin/netiq', label: 'NetIQ 維護', icon: 'link-45deg', requires: 'Maintain' },
            { href: '/admin/prtg', label: 'PRTG 維護', icon: 'diagram-3', requires: 'Maintain' },
            { href: '/admin/settings', label: '設定', icon: 'gear', requires: 'Maintain' }
        ]
    },
    {
        label: '系統',
        items: [
            // 排程作業（docs/archive/FEEDBACK-6-PLAN.md §2）：陣列＝任一能力即可見（dev 的執行監控與
            // admin/serverAdmin 的排程設定共用同一頁，serverAdmin 有 Maintain 卻沒有 DevMonitor，
            // 沒有這個入口就搆不到全新環境的排程初始設定）
            { href: '/runs', label: '排程作業', icon: 'activity', requires: ['DevMonitor', 'Maintain'] },
            { href: '/admin/health', label: '系統健康', icon: 'activity', requires: 'Maintain' },
            { href: '/audit', label: '稽核紀錄', icon: 'journal-text', requires: 'ViewAudit' },
            // 操作說明書：全登入角色皆可見入口，章節內容由 API 依權限過濾
            { href: '/help/manual', label: '操作說明書', icon: 'info-circle' }
        ]
    }
];

/**
 * serverAdmin 只有維護與稽核能力，沒有業務資料檢視能力——
 * 對它隱藏業務頁面，避免點進去看到一片空白（那不是壞掉，是刻意的最小授權）。
 */
const BUSINESS_PAGES = ['/', '/records', '/reports'];

async function init() {
    let user;
    try {
        user = await getCurrentUser();
    } catch (error) {
        if (error?.status !== 401) renderNavFailure();   // 401 已由 api.js 導向登入頁
        return;
    }

    checkSetupReturnParam();
    renderNav(user);
    renderCurrentUser(user);
    initHostQuickSearch(user);
    bindLogout(user);
    initHelpPopovers();
    startRunActivityPolling();   // 執行中告示：取得使用者成功之後才開始（未登入時上面已提前返回）
    loadHealthBanner(user);
    loadSetupGuide(user);
    initAiAssistant(user);

    if (user.needsAdminSetup) {
        const { toast } = await import('./ui.js');
        toast('目前尚未指派任何 admin 成員，請至「使用者」頁將管理者加入 admin 群組。', 'warning', 10000);
    }
}

/** 取不到目前使用者時側欄不留白：一行說明與重試 */
function renderNavFailure() {
    const nav = document.getElementById('lf-nav');
    if (!nav) return;
    const text = document.createElement('div');
    text.className = 'lf-sidebar__section';
    text.textContent = '選單載入失敗';
    const retry = button('重試', {
        variant: 'outline-light',
        onClick: () => {
            nav.replaceChildren();
            init();
        }
    });
    nav.replaceChildren(text, retry);
}

/** 「跳到主要內容」：只移動焦點、不改網址——依 hash 切頁籤的頁面不受影響 */
function bindSkipLink() {
    const link = document.getElementById('lf-skip-link');
    const main = document.getElementById('lf-main-content');
    if (!link || !main) return;
    link.addEventListener('click', event => {
        event.preventDefault();
        main.focus();
    });
}

function bindMobileMenu() {
    const toggle = document.getElementById('lf-mobile-menu');
    const sidebar = document.querySelector('.lf-sidebar');
    if (!toggle || !sidebar) return;
    const close = () => {
        sidebar.classList.remove('is-mobile-open');
        toggle.setAttribute('aria-expanded', 'false');
    };
    toggle.addEventListener('click', () => {
        const opened = sidebar.classList.toggle('is-mobile-open');
        toggle.setAttribute('aria-expanded', String(opened));
    });
    document.getElementById('lf-nav')?.addEventListener('click', event => {
        if (event.target.closest('a')) close();
    });
    document.addEventListener('keydown', event => {
        if (event.key === 'Escape' && sidebar.classList.contains('is-mobile-open')) {
            close();
            toggle.focus();
        }
    });
}

/**
 * 導覽項目對這位使用者可不可見。requires 可以是單一能力字串，也可以是能力陣列（任一命中即可見，見「排程作業」）；
 * 只是顯示層的方便，真正的防線在後端。獨立成函式讓行為測試能直接執行 production 判斷。
 */
function navItemVisible(item, user) {
    if (item.requires) {
        const needed = Array.isArray(item.requires) ? item.requires : [item.requires];
        if (!needed.some(cap => hasCapability(user, cap))) return false;
    }
    if (user.isServerAdmin && (BUSINESS_PAGES.includes(item.resolvedHref) || item.hideForServerAdmin)) return false;
    return true;
}

function renderNav(user) {
    const nav = document.getElementById('lf-nav');
    if (!nav) return;

    const currentPath = appPath();

    for (const section of NAV_SECTIONS) {
        // href 可以是函式（依目前使用者算出連結，例如「我的交辦」連到自己的處理人頁）——
        // 先一次解析好存成 resolvedHref，下面的可見性判斷與實際渲染都用同一個值，
        // 不必對同一個 item 呼叫函式兩次
        const resolved = section.items.map(item => ({
            ...item,
            resolvedHref: typeof item.href === 'function' ? item.href(user) : item.href
        }));
        const visible = resolved.filter(item => navItemVisible(item, user));
        if (visible.length === 0) continue;   // 整組不可見就連標題一起省略

        const itemsWrap = document.createElement('div');
        itemsWrap.className = 'lf-sidebar__section-items';

        if (section.collapsible) {
            const toggle = document.createElement('button');
            toggle.type = 'button';
            toggle.className = 'lf-sidebar__section lf-sidebar__section--toggle';
            toggle.dataset.section = section.label;

            const label = document.createElement('span');
            label.textContent = section.label;
            toggle.append(label, icon('chevron-down'));

            nav.appendChild(toggle);
            bindSectionToggle(toggle, itemsWrap, section.label);
        } else {
            const heading = document.createElement('div');
            heading.className = 'lf-sidebar__section';
            heading.textContent = section.label;
            nav.appendChild(heading);
        }

        for (const item of visible) {
            const link = document.createElement('a');
            link.href = appUrl(item.resolvedHref);
            link.className = 'lf-sidebar__link';
            link.appendChild(icon(item.icon));

            const label = document.createElement('span');
            label.textContent = item.label;
            link.appendChild(label);

            const detail = DETAIL_PARENTS.find(d => currentPath.startsWith(d.prefix));
            // 前綴型父層（/handlers/）只認「自己的」頁：管理者看別人的處理人頁時，「我的交辦」不亮
            const isActive = detail
                ? (detail.parent.endsWith('/')
                    ? item.resolvedHref.startsWith(detail.parent) && currentPath === item.resolvedHref
                    : item.resolvedHref === detail.parent)
                : (item.resolvedHref === '/'
                    ? currentPath === '/'
                    : currentPath.startsWith(item.resolvedHref));
            if (isActive) {
                link.classList.add('is-active');
                link.setAttribute('aria-current', 'page');
            }

            // 「我的交辦」未結案數（體檢 M7）：一般使用者是每天用得最頻繁的角色，
            // 但過去唯一知道自己有工作的方法是主動點進去——首頁 KPI 顯示的是全站待辦，
            // 指派之後日狀態已推進成處理中，他手上有幾件在畫面上完全看不出來
            if (item.label === '我的交辦' && user?.userId > 0) {
                link.dataset.badgeSource = 'my-work';
            }

            // 「交辦總覽」未讀回覆數：徽章由 core/badges.js 以 data-badge-source 定位並每 60 秒刷新
            if (item.label === '交辦總覽') {
                link.dataset.badgeSource = 'unread-replies';
            }

            itemsWrap.appendChild(link);
        }

        nav.appendChild(itemsWrap);
    }

    // 側欄兩顆徽章（我的交辦、交辦總覽未讀）的刷新與 60 秒輪詢，全站唯一一份
    startBadgePolling(user);

    if (document.querySelector('.lf-sidebar__section--toggle')) {
        autoCollapseIfNeeded();

        // 兩條路徑都掛，不是二選一：ResizeObserver 抓得到側欄本身框變化的所有成因
        // （字級偏好切換、瀏覽器縮放，不只是拉視窗），window resize 則是最基本的保底，
        // 兩者都很便宜，沒有理由只留一條
        const debounced = debounce(autoCollapseIfNeeded, 150);
        const sidebar = document.querySelector('.lf-sidebar');
        if (sidebar && window.ResizeObserver) {
            new ResizeObserver(debounced).observe(sidebar);
        }
        window.addEventListener('resize', debounced);
    }
}

/**
 * 分組收合／展開（目前只有「系統管理」啟用，見 NAV_SECTIONS 的 collapsible 旗標）。
 * 使用者手動點過的狀態記 localStorage、跨頁保留；沒手動點過時交給 autoCollapseIfNeeded
 * 依視窗高度決定，兩者用同一個 class 切換，互不衝突（自動收合不寫 localStorage，
 * 才不會讓「這次視窗矮」的暫時判斷變成往後永遠收合）。
 */
function sectionStorageKey(label) {
    return `lf.sidebar.collapsed.${label}`;
}

function bindSectionToggle(toggle, itemsWrap, label) {
    // aria-controls／aria-expanded（體檢 L9）：過去只在點擊後才設 aria-expanded，
    // 預設展開時屬性根本不存在——螢幕閱讀器讀到的是一顆沒有狀態的按鈕。
    // 這裡先給明確的初始值，並把按鈕與它控制的區塊關聯起來。
    if (!itemsWrap.id) itemsWrap.id = `lf-nav-section-${Math.random().toString(36).slice(2, 8)}`;
    toggle.setAttribute('aria-controls', itemsWrap.id);
    toggle.setAttribute('aria-expanded', 'true');

    const manual = safeStorage.get(sectionStorageKey(label));
    if (manual === 'true') setSectionCollapsed(toggle, itemsWrap, true);

    toggle.addEventListener('click', () => {
        // 以 class 而非 aria-expanded 屬性判斷目前狀態——預設（未收合）時屬性根本不存在，
        // 用屬性的有無反推狀態容易搞反第一次點擊的方向
        const collapsed = itemsWrap.classList.contains('is-collapsed');
        setSectionCollapsed(toggle, itemsWrap, !collapsed);
        safeStorage.set(sectionStorageKey(label), String(!collapsed));
    });
}

function setSectionCollapsed(toggle, itemsWrap, collapsed) {
    toggle.setAttribute('aria-expanded', String(!collapsed));
    itemsWrap.classList.toggle('is-collapsed', collapsed);
}

/**
 * 視窗矮到選單放不下時，自動收合「系統管理」（目前唯一可收合的分組）——
 * 側欄現在貼齊視窗高度（見樣式表），選單项目一多就會被裁切、只能内部捲動，
 * 這裡讓最常不需要天天點的一組先讓路，而不是預設就要捲動才看得到「報表」在下面。
 * 只在使用者**沒有手動設定過**這組的展開狀態時才自動介入，不覆蓋使用者的明確選擇。
 */
function autoCollapseIfNeeded() {
    const nav = document.getElementById('lf-nav');
    const toggle = document.querySelector('.lf-sidebar__section--toggle');
    if (!nav || !toggle) return;
    // 側欄沒有固定顯示時（手機）選單本來就能捲動：打開後自己收起，剛要按的項目會不見
    if (window.matchMedia('(max-width: 767.98px)').matches) return;

    const label = toggle.dataset.section;
    if (safeStorage.get(sectionStorageKey(label)) !== null) return;   // 使用者已手動設定過，不介入

    const itemsWrap = toggle.nextElementSibling;
    const overflowing = nav.scrollHeight > nav.clientHeight;

    // 已經是收合狀態就不用再判斷是否要展開回去——那是使用者要手動做的事，
    // 自動邏輯只負責「不夠高就收」，不負責「夠高了就展開」（避免視窗邊緣抖動時反覆跳動）
    if (overflowing && itemsWrap && !itemsWrap.classList.contains('is-collapsed')) {
        setSectionCollapsed(toggle, itemsWrap, true);
    }
}

function debounce(fn, delayMs) {
    let timer;
    return (...args) => {
        clearTimeout(timer);
        timer = setTimeout(() => fn(...args), delayMs);
    };
}

/**
 * 統一初始化頁面上的說明 popover（§8.6）——把大段 alert 文字收進 popover，
 * 各頁只要在 cshtml 標 data-bs-toggle="popover" 即可，不需自己寫 inline script。
 */
function initHelpPopovers() {
    // 有開著的說明氣泡時，這一次 Esc 只關氣泡。要在擷取階段攔：冒泡階段視窗已經先關了。
    // 掛在 document 一處，之後才建立的氣泡（ui.js、setup.js）同樣有效
    document.addEventListener('keydown', event => {
        if (event.key !== 'Escape') return;
        const open = document.querySelectorAll('[aria-describedby^="popover"]');
        if (open.length === 0) return;
        event.preventDefault();
        event.stopPropagation();
        for (const trigger of open) bootstrap.Popover.getInstance(trigger)?.hide();
    }, true);

    const triggers = document.querySelectorAll('[data-bs-toggle="popover"]');
    for (const el of triggers) {
        // hover 補 focus（原本只有 focus，需要點擊/Tab 到才看得到）——docs/archive/FEEDBACK-5-PLAN.md §6：
        // 常駐說明文字收斂進 icon 後，滑鼠滑過就要能看到，不能還要求使用者先點一下
        new bootstrap.Popover(el, { trigger: 'hover focus', html: false });
        if (el.classList.contains('lf-help')) nameHelpButton(el);
    }
}

function renderCurrentUser(user) {
    const el = document.getElementById('lf-current-user');
    if (!el) return;

    // 「顯示名稱(帳號)」是全站唯一的使用者顯示格式（docs/archive/FEEDBACK-10-PLAN.md §2）——
    // 這裡原本只顯示 displayName、把完整格式藏在 title 裡，是全站唯一的例外，已對齊。
    // 側欄寬度有限，過長由既有的 text-truncate 收尾，title 保留同值供滑過查看
    el.textContent = formatUserName(user.displayName, user.account);
    el.title = el.textContent;
}

function bindLogout(user) {
    const button = document.getElementById('lf-logout');
    if (!button) return;

    button.addEventListener('click', async () => {
        button.disabled = true;
        try {
            await api.post('/api/auth/logout');
            // 主動登出才清草稿；工作階段逾時被導回登入頁不清（重新登入後要能還原）
            clearAllDraftsForUser(user.userId);
        } finally {
            location.href = appUrl('/login');
        }
    });
}

/**
 * 字級偏好（小／中／大／特大／最大）：套在 <html> 的 data-font-scale 上，乘進根字級的縮放倍率
 * （見樣式表）。與登入狀態無關，所以在 init 的 await 之前先跑，避免等 /api/auth/me
 * 回來才縮放造成閃動。中＝預設，不覆寫倍率。
 */
function initFontScale() {
    applyFontScale(normalizeFontScale(safeStorage.get('lf.fontScale')));

    const group = document.getElementById('lf-font-scale');
    if (!group) return;

    group.addEventListener('click', event => {
        const button = event.target.closest('[data-scale]');
        if (!button) return;
        const scale = normalizeFontScale(button.dataset.scale);
        applyFontScale(scale);
        safeStorage.set('lf.fontScale', scale);
    });
}

function applyFontScale(scale) {
    document.documentElement.dataset.fontScale = scale;
    for (const button of document.querySelectorAll('#lf-font-scale [data-scale]')) {
        button.classList.toggle('active', button.dataset.scale === scale);
    }
    window.dispatchEvent(new CustomEvent(FONT_SCALE_EVENT));
}

let isFromSetup = false;

function checkSetupReturnParam() {
    try {
        const params = new URLSearchParams(location.search);
        if (params.get('from') === 'setup') {
            isFromSetup = true;
            params.delete('from');
            const cleanQuery = params.toString();
            history.replaceState(null, '', location.pathname + (cleanQuery ? `?${cleanQuery}` : '') + location.hash);
        }
    } catch {
        // 靜默
    }
}

// ── 頁頂提醒協調器 ────────────────────────────────────────────────────────────

export const ALERT_PRIORITIES = {
    health: 400,
    run: 300,
    'case-sync': 200,
    setup: 100
};

/**
 * 提醒排序純函式（可測）。
 * 輸入來源清單（字串陣列、含 key 的物件陣列或物件字典），輸出最重要的一條 visibleKeys 與超出數量 hiddenCount。
 * pinnedKey＝不論排序都要看得到的那一則（從精靈前往設定頁時的「返回啟動精靈」），不佔那一條的名額。
 */
export function resolveAlerts(sources, pinnedKey = null) {
    if (!sources) return { visibleKeys: [], hiddenCount: 0 };
    let keys = [];
    if (Array.isArray(sources)) {
        for (const item of sources) {
            if (typeof item === 'string') {
                if (ALERT_PRIORITIES[item] !== undefined) keys.push(item);
            } else if (item && typeof item === 'object' && item.key) {
                const val = item.node !== undefined ? item.node : (item.active !== undefined ? item.active : true);
                if (val && ALERT_PRIORITIES[item.key] !== undefined) {
                    keys.push(item.key);
                }
            }
        }
    } else if (typeof sources === 'object') {
        for (const [k, v] of Object.entries(sources)) {
            if (v && ALERT_PRIORITIES[k] !== undefined) {
                keys.push(k);
            }
        }
    }
    keys = [...new Set(keys)];
    keys.sort((a, b) => (ALERT_PRIORITIES[b] ?? 0) - (ALERT_PRIORITIES[a] ?? 0));
    const visibleKeys = keys.slice(0, 1);
    if (pinnedKey && keys.includes(pinnedKey) && !visibleKeys.includes(pinnedKey)) visibleKeys.push(pinnedKey);
    const hiddenCount = keys.length - visibleKeys.length;
    return { visibleKeys, hiddenCount, orderedKeys: keys };
}

const activeAlerts = new Map();
/** 「另有 N 則提醒」是否已展開：放在模組層，背景輪詢重繪告示時不收回 */
let alertsExpanded = false;
let alertsSummary = null;
let alertsToggle = null;

/**
 * 來源登記／移除：node 為 null 代表該來源無提醒。
 */
export function registerAlert(key, node) {
    if (node) {
        activeAlerts.set(key, node);
    } else {
        activeAlerts.delete(key);
    }
    coordinateAlerts();
}

/** 使用者自己關掉的告示：收合完才移除，下面的內容不會突然往上跳 */
async function dismissAlert(key) {
    const node = activeAlerts.get(key);
    if (!node) return;
    reveal(node, false);
    await transitionsDone(node);
    if (activeAlerts.get(key) === node) registerAlert(key, null);
}

function coordinateAlerts() {
    const topContainer = document.getElementById('lf-top-alerts');
    if (!topContainer) return;
    // 摘要列掛在最重要那則告示裡面，告示重建時會跟著離開文件，所以參照要自己留著
    alertsSummary ??= document.getElementById('lf-alerts-summary');

    const { orderedKeys, visibleKeys, hiddenCount } = resolveAlerts(Array.from(activeAlerts.keys()), isFromSetup ? 'setup' : null);
    const shownKeys = alertsExpanded ? orderedKeys : visibleKeys;

    const containers = {
        setup: document.getElementById('lf-setup-return-banner'),
        health: document.getElementById('lf-health-banner'),
        run: document.getElementById('lf-run-activity-banner')
    };

    let caseSyncContainer = document.getElementById('lf-case-sync-banner');
    if (!caseSyncContainer) {
        caseSyncContainer = document.createElement('div');
        caseSyncContainer.id = 'lf-case-sync-banner';
        caseSyncContainer.className = 'lf-no-print';
    }
    containers['case-sync'] = caseSyncContainer;

    // 搬移節點會讓焦點掉回 body：搬完若切換鈕原本有焦點就還給它
    const toggleFocused = !!alertsToggle && document.activeElement === alertsToggle;

    for (const key of shownKeys) {
        const node = activeAlerts.get(key);
        const container = containers[key];
        if (container && node) {
            container.replaceChildren(node);
            container.classList.remove('d-none');
            topContainer.appendChild(container);
        }
    }

    for (const [key, container] of Object.entries(containers)) {
        if (!shownKeys.includes(key) && container) {
            container.replaceChildren();
            if (key === 'setup') container.classList.add('d-none');
            topContainer.appendChild(container);
        }
    }

    renderAlertsSummary(activeAlerts.get(visibleKeys[0]), hiddenCount);
    if (toggleFocused) alertsToggle.focus();
}

/** 「另有 N 則提醒」放在最重要那則告示的同一列，告示區收合時只佔一行 */
function renderAlertsSummary(leadNode, hiddenCount) {
    if (!alertsSummary) return;
    if (!leadNode || hiddenCount === 0) {
        alertsExpanded = false;
        alertsSummary.classList.add('d-none');
        alertsSummary.replaceChildren();
        alertsToggle = null;
        return;
    }
    if (!alertsToggle) {
        alertsToggle = disclosure('', null, {
            expanded: alertsExpanded,
            onToggle: open => {
                alertsExpanded = open;
                coordinateAlerts();
            }
        });
        alertsSummary.replaceChildren(alertsToggle);
    }
    alertsToggle.querySelector('.lf-disclosure__label').textContent = `另有 ${hiddenCount} 則提醒`;
    alertsSummary.className = 'ms-auto lf-no-print';
    (leadNode.querySelector('.lf-alert-line') ?? leadNode).appendChild(alertsSummary);
}

// ── 初始設定引導（回饋五十輪批次F-1c）────────────────────────────────────────

function setupGuideSessionKey(user) {
    return `lf.setupGuide.dismissed.${user?.userId ?? 0}`;
}

function isSetupGuideDismissed(user) {
    try {
        return sessionStorage.getItem(setupGuideSessionKey(user)) === 'true';
    } catch {
        return false;
    }
}

function setSetupGuideDismissed(user) {
    try {
        sessionStorage.setItem(setupGuideSessionKey(user), 'true');
    } catch {
        // sessionStorage 異常時靜默
    }
}

/**
 * 初始設定引導：只有具 Maintain 能力時才查詢，否則零呼叫直接返回。
 */
async function loadSetupGuide(user) {
    if (!hasCapability(user, 'Maintain')) {
        registerAlert('setup', null);
        return;
    }

    if (isSetupGuideDismissed(user) || (!isFromSetup && appPath() !== '/')) {
        registerAlert('setup', null);
        return;
    }

    let status = null;
    let guidePref = null;
    try {
        const [statusRes, guideRes] = await Promise.all([
            api.get('/api/admin/setup/status', { silent: true }),
            api.get('/api/me/setup-guide', { silent: true })
        ]);
        status = statusRes;
        guidePref = guideRes;
    } catch {
        registerAlert('setup', null);
        return;
    }

    const allSettled = Boolean(status?.allSettled ?? status?.AllSettled);
    const hidden = Boolean(guidePref?.hidden ?? guidePref?.Hidden);

    if (allSettled || hidden || isSetupGuideDismissed(user)) {
        registerAlert('setup', null);
        return;
    }

    const steps = status?.steps ?? status?.Steps ?? [];
    const nextStep = steps.find(s => !s.done && !s.skipped);
    if (!nextStep && !isFromSetup) {
        registerAlert('setup', null);
        return;
    }

    const settledCount = steps.filter(s => s.done || s.skipped).length;
    const totalCount = steps.length;

    const bar = document.createElement('div');
    bar.className = 'alert alert-info lf-setup-bar d-flex flex-wrap align-items-center justify-content-between gap-2 py-2';
    bar.setAttribute('role', 'status');

    const content = document.createElement('div');
    content.className = 'lf-setup-bar__content';
    if (isFromSetup) {
        const text = document.createElement('span');
        text.textContent = '設定完成後可回到初始設定精靈';
        content.appendChild(text);
    } else {
        // 進度細條：裝飾性（文字已寫出 N / M），寬度以 style.setProperty 設定（CSP 不放行 style 屬性）
        const progress = document.createElement('span');
        progress.className = 'lf-setup-bar__progress';
        progress.setAttribute('aria-hidden', 'true');
        const fill = document.createElement('span');
        fill.className = 'lf-progress-fill';
        fill.style.setProperty('--lf-progress', `${totalCount > 0 ? Math.round(settledCount / totalCount * 100) : 0}%`);
        progress.appendChild(fill);
        content.appendChild(progress);

        const titleSpan = document.createElement('span');
        titleSpan.textContent = `初始設定：已處理 ${settledCount} / ${totalCount} 步——下一步：${nextStep.title}`;
        content.appendChild(titleSpan);
    }
    bar.appendChild(content);

    const actions = document.createElement('div');
    actions.className = 'd-flex align-items-center gap-2';

    const link = linkButton(isFromSetup ? '返回初始設定精靈' : '繼續設定',
        appUrl(isFromSetup || !nextStep?.id ? '/setup' : `/setup#${encodeURIComponent(nextStep.id)}`), { variant: 'primary' });
    actions.appendChild(link);

    const hideBtn = button('不再顯示');
    hideBtn.addEventListener('click', async () => {
        try {
            await api.put('/api/me/setup-guide', { hidden: true });
            await dismissAlert('setup');
        } catch {
            // api.js 已顯示錯誤；保留提醒，避免把未成功儲存誤呈現成永久關閉。
        }
    });
    actions.appendChild(hideBtn);

    const closeBtn = document.createElement('button');
    closeBtn.type = 'button';
    closeBtn.className = 'btn-close';
    closeBtn.setAttribute('aria-label', '關閉');
    closeBtn.addEventListener('click', () => {
        setSetupGuideDismissed(user);
        dismissAlert('setup');
    });
    actions.appendChild(closeBtn);

    bar.appendChild(actions);

    registerAlert('setup', bar);
}

// ── 全站執行中告示（回饋四十五輪批次A3）──────────────────────────────────────

/**
 * 告示的廣播事件名。頁面模組（例如主機詳情要停用「指定主機更新」）訂閱這個事件即可，
 * 不必各自輪詢 /api/run-activity——多一個輪詢就是多一份在慢的時候打站台的負擔。
 * 訂閱端的 event.detail 是整個 activity 物件（沒在跑或取不到時為 null）。
 */
const RUN_ACTIVITY_EVENT = 'lf:run-activity';

/**
 * 執行中告示（原 dashboard.js，回饋四十五輪批次A3 搬到共用版型）。
 *
 * 分析與網站跑在同一個行程，一跑就是數小時，期間**整站**回應變慢——只有儀表板看得到
 * 原因等於沒有配套：使用者可能正停在問題查詢或報表頁，看到的只是「這頁壞了」。
 *
 * 走共用輪詢出口 pollWhile：下一次的間隔看這一次的狀態（執行中 30 秒、閒置 60 秒）；
 * 連續失敗時退避（最多 5 分鐘），成功一次就回到基本間隔；背景分頁暫停，回到前景立即補一次。
 * 閒置只降頻、**不停掉**——停掉的話停在同一頁不動的使用者永遠等不到下一次執行的告示
 * （原儀表板版本會停，是因為當時只有那一頁在看）。
 */
const RUN_ACTIVITY_ACTIVE_MS = 30000;
const RUN_ACTIVITY_IDLE_MS = 60000;
const RUN_ACTIVITY_BACKOFF_MAX_MS = 300000;

async function refreshRunActivity() {
    let activity = null;
    let failure = null;
    try {
        activity = await api.get('/api/run-activity', { silent: true, background: true });
    } catch (err) {
        // 純加值資訊，失敗就當作沒在跑，畫面上不留錯誤訊息；
        // 刻意不做任何停掉輪詢的事——偶發失敗不代表執行結束，只交給 pollWhile 計失敗退避。
        activity = null;
        failure = err;
    }

    renderRunActivity(activity);

    // 保存最後一次狀態：事件只有「發生的當下」在監聽的人收得到。頁面模組雖與本檔同為
    // deferred module、在第一次回應前就註冊好監聽（所以正常動線靠事件就對），
    // 但**之後才載入**的模組（動態 import、面板延後初始化）錯過了那次事件、又要等下一輪
    // 輪詢才校正——它們讀這個值就不必停在初值。
    window.lfRunActivity = activity;
    window.dispatchEvent(new CustomEvent(RUN_ACTIVITY_EVENT, { detail: activity }));

    if (failure) throw failure;
    return activity;
}

/** 立即取一次，之後交給共用輪詢出口（見 refreshRunActivity 說明） */
function startRunActivityPolling() {
    refreshRunActivity().catch(() => { /* 失敗已當作沒在跑呈現；退避由輪詢出口計 */ });
    pollWhile(
        refreshRunActivity,
        ({ lastResult }) => (lastResult?.isRunning ? RUN_ACTIVITY_ACTIVE_MS : RUN_ACTIVITY_IDLE_MS),
        { pauseWhenHidden: true, backoffMaxMs: RUN_ACTIVITY_BACKOFF_MAX_MS });
}

/**
 * 告示的畫面：向提醒協調器登記執行中狀態與逐日同步狀態。
 */
function renderRunActivity(activity) {
    if (activity?.isRunning) {
        const bar = document.createElement('div');
        bar.className = 'alert alert-info d-flex align-items-center gap-2 py-2';
        bar.setAttribute('role', 'status');       // 進行中狀態用 status（polite），不是 alert——
        bar.setAttribute('aria-live', 'polite');  // 這不是需要打斷讀屏的緊急訊息

        const spinner = document.createElement('span');
        spinner.className = 'spinner-border spinner-border-sm flex-shrink-0';
        spinner.setAttribute('aria-hidden', 'true');
        bar.appendChild(spinner);

        // 有分母才講「第 N/M」——total=0 代表還在掃描/清理階段，這時報進度是假的
        const progressText = activity.total > 0
            ? `分析進行中（第 ${formatNumber(activity.done)}／${formatNumber(activity.total)} ${activity.unitText || ''}）`
            : '分析進行中';
        // 觸發者只有後端給得出來時才講（排程自動跑時是「排程」，有人按的話是那個人）
        const triggerText = activity.triggerText ? `，由${activity.triggerText}觸發` : '';

        const text = document.createElement('span');
        text.textContent = `${progressText}${triggerText}，畫面回應可能較慢。資料仍是完整的，分析完成後會自動恢復。`;
        bar.appendChild(text);

        registerAlert('run', bar);
    } else {
        registerAlert('run', null);
    }

    const syncBar = caseDaySyncBar(activity);
    registerAlert('case-sync', syncBar);
}

/**
 * 逐日同步待處理的告示條；沒有待處理時回 null。
 *
 * 這是與分析執行無關的背景工作，所以不掛 spinner、也不受執行狀態影響——沒有在執行時
 * 一樣要看得到，否則使用者只會覺得「儀表板數字怎麼還沒變」。
 */
function caseDaySyncBar(activity) {
    const pending = activity?.caseDaySyncPending ?? 0;
    if (pending <= 0) return null;

    const bar = document.createElement('div');
    bar.className = 'alert alert-secondary d-flex align-items-center gap-2 py-2';
    bar.setAttribute('role', 'status');
    bar.setAttribute('aria-live', 'polite');

    const text = document.createElement('span');
    text.textContent = `交辦逐日同步：同步中 ${formatNumber(pending)} 件，背景處理中，儀表板與報表數字稍後會更新。`;
    bar.appendChild(text);
    return bar;
}

/**
 * 過期告示的原因句：憑證解不開優先（它是最常見、也最能動手處理的原因）；
 * 其次是最近一趟排程沒成功；最近一趟成功或完全沒有趟次，代表排程根本沒在跑。
 */
function freshnessReason(freshness, canMaintain) {
    if (freshness.credentialIssue) {
        // 只有 DevMonitor 的人進不去維護頁，叫他重新輸入是做不到的指令；解不開的也可能是 AI 或郵件，所以取數只說可能
        const action = canMaintain ? '請重新輸入' : '請通知管理者重新輸入';
        return { text: `有憑證無法解密，相關取數可能失敗；${action}。`, credential: true };
    }
    const statusText = { failed: '失敗', stopped: '已停止', stuck: '異常中斷', running: '正在執行' }[freshness.lastRunStatus];
    return statusText
        ? { text: `最近一趟排程取數${statusText}。`, credential: false }
        : { text: '最近沒有排程取數在跑，請確認站台常駐（IIS 應用程式集區 AlwaysRunning）。', credential: false };
}

/**
 * 健康告示：只有能處理它的人（Maintain／DevMonitor）才查，進頁查一次、不輪詢；其他角色不發任何請求。
 * 兩件事各自獨立、取不到就當沒有：
 *  - 排程資料過期且尚未確認靜音 → 原本那一條（含聯絡人、憑證與確認靜音連結）；
 *  - 整體狀態不是正常（`/api/health/attention`，判定只在後端一份）→ 多列原因清單。
 * 「排程資料過期」這個原因由上面那一條說得更完整，清單裡不重複列。兩者都沒有就向協調器移除。
 */
async function loadHealthBanner(user) {
    if (!hasCapability(user, 'Maintain') && !hasCapability(user, 'DevMonitor')) {
        registerAlert('health', null);
        return;
    }

    const [freshness, attention] = await Promise.all([
        api.get('/api/health/freshness', { silent: true }).catch(() => null),
        api.get('/api/health/attention', { silent: true }).catch(() => null)
    ]);
    const stale = Boolean(freshness?.stale) && !freshness.acked;
    const reasons = (Array.isArray(attention?.reasons) ? attention.reasons : []).filter(r => r?.key !== 'freshness' && r?.text);
    if (!stale && reasons.length === 0) {
        registerAlert('health', null);
        return;
    }

    const bar = document.createElement('div');
    bar.className = 'alert alert-warning py-2';
    bar.setAttribute('role', 'status');
    // 訊息與連結排成一列；原因清單會展開，要放在這一列外面的一般區塊裡
    const line = document.createElement('div');
    line.className = 'lf-alert-line d-flex flex-wrap align-items-center gap-2';
    bar.appendChild(line);

    const text = document.createElement('span');
    const reason = stale ? freshnessReason(freshness, hasCapability(user, 'Maintain')) : { text: '', credential: false };
    let mainTextHasContacts = false;
    if (stale) {
        const lastText = freshness.lastSuccessAt ? formatDateTime(freshness.lastSuccessAt) : '近 14 天沒有紀錄';
        const contacts = !hasCapability(user, 'Maintain') && freshness.adminContacts?.length
            ? `請聯絡：${freshness.adminContacts.join('、')}。`
            : '';
        mainTextHasContacts = contacts !== '';
        text.textContent = `排程資料已超過 48 小時沒有成功更新（最近一次成功：${lastText}）。${reason.text}${contacts}`;
    } else {
        text.textContent = `系統狀態需要注意（${reasons.length} 項）。`;
    }
    line.appendChild(text);

    if (stale) {
        const runsLink = document.createElement('a');
        runsLink.href = appUrl('/runs');
        runsLink.textContent = '查看排程作業';
        line.appendChild(runsLink);
    }

    // 憑證要到各自的維護頁重新輸入；那兩頁需要 Maintain，只有 DevMonitor 的人改看聯絡人
    if (reason.credential && hasCapability(user, 'Maintain')) {
        for (const [label, path] of [['NetIQ 維護', '/admin/netiq'], ['PRTG 維護', '/admin/prtg#connection']]) {
            const link = document.createElement('a');
            link.href = appUrl(path);
            link.textContent = label;
            line.appendChild(link);
        }
    }

    // 確認靜音在系統健康頁、需要 Maintain：只有 DevMonitor 的人看得到告示，但不給他進不去的連結
    if (hasCapability(user, 'Maintain')) {
        const healthLink = document.createElement('a');
        healthLink.href = appUrl('/admin/health');
        healthLink.textContent = stale ? '確認並靜音' : '查看系統健康';
        line.appendChild(healthLink);
    }

    if (reasons.length > 0) {
        const list = document.createElement('ul');
        list.className = 'mt-2 mb-0 ps-3';
        list.setAttribute('data-health-reasons', '1');
        for (const r of reasons) {
            const item = document.createElement('li');
            item.textContent = r.text;
            list.appendChild(item);
        }
        // 原因一律收進揭露：告示在每一頁頂端，常駐清單會把版面頂掉；按鈕寫明項數
        line.appendChild(disclosure(`看 ${reasons.length} 項原因`, list));
        bar.appendChild(list);
        // 沒有 Maintain 的人（開發人員）進不了系統健康頁，只看得到原因：補上下一步，免得看完不知道找誰；主文已列出聯絡人就不重複
        if (!hasCapability(user, 'Maintain') && !mainTextHasContacts) {
            const contact = document.createElement('span');
            contact.setAttribute('data-health-contact', '1');
            contact.textContent = '請聯絡系統管理員。';
            line.appendChild(contact);
        }
    }
    registerAlert('health', bar);
}

/**
 * modal 關閉後把焦點還給開啟它的元素（WCAG 2.4.3）。全站 modal 多由 JS 呼叫 show() 開啟，
 * Bootstrap 只在 data-bs-toggle 觸發時才會歸還焦點；不補的話鍵盤使用者關掉 modal 後焦點停在
 * 已隱藏的 modal 上，Tab 會從頁首重新走起。以事件委派一次涵蓋所有頁面，不需逐頁處理。
 */
function initModalFocusReturn() {
    const openers = new WeakMap();
    document.addEventListener('show.bs.modal', event => {
        const active = document.activeElement;
        if (active && active !== document.body && !event.target.contains(active)) {
            openers.set(event.target, active);
            // 視窗淡入的這一小段，焦點還在開啟它的按鈕上：再按一次 Enter 會開出第二個，兩個疊在一起只關得掉一個
            active.blur();
        }
    });
    // 疊在另一個視窗上時，下層的焦點鎖會在上層開啟的瞬間把焦點拉回下層的「X」，Esc 與 Enter 就打到下層：上層開好後再放進去一次
    document.addEventListener('shown.bs.modal', event => {
        if (!event.target.contains(document.activeElement)) event.target.focus();
    });
    document.addEventListener('hidden.bs.modal', event => {
        const opener = openers.get(event.target);
        openers.delete(event.target);
        // Bootstrap 的焦點鎖全頁只有一組，上層關閉時整組拿掉：替最上面還開著的那一個重新掛上
        const top = [...document.querySelectorAll('.modal.show')].at(-1);
        const trap = top && bootstrap.Modal.getInstance(top)?._focustrap;
        if (trap) {
            trap.deactivate();
            trap.activate();   // 會把焦點放到下層視窗本身
        }
        // 開啟者已被移除（例如列表重繪）就不搶焦點；焦點已被其他程式移到別處也不覆寫
        const focusLost = !document.activeElement || document.activeElement === document.body
            || document.activeElement === top || event.target.contains(document.activeElement);
        if (opener && opener.isConnected && focusLost) opener.focus();
    });
}

if (typeof window !== 'undefined' && window.document) {
    initFontScale();
    initBrandAlign();
    initModalFocusReturn();
    installModalGuard();
    bindSkipLink();
    bindMobileMenu();   // 側欄載入失敗時手機仍要打得開選單看到重試
    init();
}
