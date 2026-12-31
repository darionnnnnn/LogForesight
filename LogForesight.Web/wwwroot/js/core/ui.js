/**
 * 共用 UI 元件（docs/WEB-SPEC.md §8.1）：toast、確認對話框、表格渲染、載入/空狀態。
 *
 * 集中在這裡的理由與 api.js 相同——「破壞性操作要二次確認」「空狀態要有指引」
 * 「載入中要有回饋」這些規範（§8.6）如果靠每頁自己實作，遲早有頁面漏掉。
 */

/**
 * 內嵌 SVG sprite 圖示（§8.2）。name 一律是開發者提供的常數（sprite 內的 symbol id），
 * 不接受使用者資料——因此以 setAttribute 組 href 無 XSS 疑慮。
 * SVG 元素必須用 createElementNS 建立，一般 createElement 會靜默失效。
 */
// formatUserName 是使用者顯示的單一格式出口（§9）。format.js 也 import 本檔的 icon()，
// 形成循環——但雙方都只在「函式體內」使用彼此、非模組初始化期求值，ESM 的 live binding
// 在此安全（searchableUserSelect 於執行期才呼叫 formatUserName）。
import { formatUserName, formatDateTime, todayLocal } from './format.js';
// 同一個循環 import 安全模式（見上）：api.js 也 import 本檔的 toast，雙方都只在函式體內
// 使用彼此（searchableHostSelect 於執行期才呼叫 api.get）。
import { api, getDisplaySettings } from './api.js';
import { mailNotifyText } from './mail-notify.js';
// 同一個循環 import 安全模式：elements.js 也 import 本檔的 icon()，雙方都只在函式體內使用
import { disclosure } from './elements.js';
import { appUrl } from './paths.js';
import { safeStorage } from './storage.js';
import { createSeqGuard } from './async-guards.js';
import { fadeIn, reveal, scrollToTop, swap, userHasActed } from './motion.js';
import { compareText } from './collation.js';
import { escapeSelectorValue, currentHashId, findByData } from './selectors.js';
import { setFieldError, clearFieldError } from './field-errors.js';

const SVG_NS = 'http://www.w3.org/2000/svg';
const XLINK_NS = 'http://www.w3.org/1999/xlink';

export function icon(name, className) {
    const svg = document.createElementNS(SVG_NS, 'svg');
    svg.setAttribute('class', className ? `lf-icon ${className}` : 'lf-icon');
    svg.setAttribute('aria-hidden', 'true');

    const use = document.createElementNS(SVG_NS, 'use');
    const href = appUrl(`/img/icons.svg#${name}`);
    use.setAttribute('href', href);
    use.setAttributeNS(XLINK_NS, 'xlink:href', href);   // 舊瀏覽器相容
    svg.appendChild(use);
    return svg;
}

/**
 * 說明 icon 鈕（滑過或 focus 顯示 popover），供 JS 動態產生欄位時使用——
 * layout.js 的 initHelpPopovers 只在頁面載入當下掃描一次 DOM，涵蓋不到之後才建立的節點，
 * 這裡自行初始化 popover 實例（docs/archive/FEEDBACK-5-PLAN.md §6）。
 * content/title 皆為開發者常數，不是使用者輸入，直接寫入 data 屬性無 XSS 疑慮。
 */
export function helpIcon(content, title) {
    const btn = document.createElement('button');
    btn.type = 'button';
    btn.className = 'lf-help';
    btn.tabIndex = 0;
    btn.setAttribute('data-bs-toggle', 'popover');
    btn.setAttribute('data-bs-trigger', 'hover focus');
    if (title) btn.setAttribute('data-bs-title', title);
    btn.setAttribute('data-bs-content', content);
    // 內容分行時（一項一行）保留換行
    if (content?.includes?.('\n')) btn.setAttribute('data-bs-custom-class', 'lf-pre-line');
    btn.appendChild(icon('question-circle'));
    new bootstrap.Popover(btn, { trigger: 'hover focus', html: false });
    // 呼叫端拿到按鈕後才掛上畫面，旁邊的欄位名要等掛好才讀得到
    queueMicrotask(() => nameHelpButton(btn));
    return btn;
}

/** 說明鈕的可及名稱：「說明：{popover 標題，沒有就用旁邊的欄位名}」；已有名稱的不覆蓋 */
export function nameHelpButton(btn) {
    if (btn.getAttribute('aria-label') !== null || btn.getAttribute('aria-labelledby') !== null) return;
    const name = btn.getAttribute('data-bs-title') || nearbyText(btn);
    btn.setAttribute('aria-label', name ? `說明：${name}` : '說明');
}

/** 元素前面最近的一段文字（欄位標籤、表頭或區段標題）；控制項與註解節點不算 */
function nearbyText(element) {
    for (let node = element, level = 0; node.parentNode && level < 3; node = node.parentNode, level++) {
        for (let sibling = node.previousSibling; sibling; sibling = sibling.previousSibling) {
            if (['BUTTON', 'INPUT', 'SELECT', 'TEXTAREA'].includes(sibling.tagName) || sibling.nodeType === 8) continue;
            const text = shortName(sibling.textContent);
            if (text) return text;
        }
    }
    return '';
}

/** 拿畫面文字當名稱：收斂空白、去掉結尾的必填星號與冒號、過長截短 */
function shortName(text) {
    return String(text ?? '').replace(/\s+/g, ' ').replace(/[\s*：:]+$/, '').trim().slice(0, 40);
}

/**
 * 表格列內的按鈕與勾選框每列同名，報讀分不出是哪一列：可及名稱補上該列名稱（畫面文字不變）。
 * 列名稱取前兩個有文字的格子（格內有 lf-text-title 就取它）；仍同名時再加列序。
 * 動作不是只針對這一列的（例如處理已勾選的全部），標 `data-lf-row-name="off"` 並自己寫好名稱。
 */
function nameRowControls(tbody) {
    const used = new Set();
    let rowNumber = 0;
    for (const tr of tbody.children) {
        if (tr.classList.contains('lf-row-detail')) continue;
        rowNumber++;
        const parts = [...tr.children].map(cellName).filter(Boolean).slice(0, 2);
        const rowName = parts.join(' ');
        for (const control of rowControls(tr)) {
            if (control.dataset?.lfRowName === 'off') continue;
            const base = control.getAttribute('aria-label') || shortName(control.textContent) || control.title || '選取';
            let name = !rowName || base.includes(parts[0]) ? base : `${base}（${rowName}）`;
            if (used.has(name)) name = `${base}（${rowName ? `${rowName}，` : ''}第 ${rowNumber} 列）`;
            used.add(name);
            control.setAttribute('aria-label', name);
        }
    }
}

/** 列內需要補名稱的控制項：按鈕、按鈕外觀的連結，以及沒有包在 label 裡的勾選框 */
function rowControls(node, inLabel = false) {
    const found = [];
    for (const child of node.children) {
        const checkbox = child.tagName === 'INPUT' && child.type === 'checkbox';
        if (child.tagName === 'BUTTON' || (child.tagName === 'A' && child.classList.contains('btn')) || (checkbox && !inLabel)) found.push(child);
        else found.push(...rowControls(child, inLabel || child.tagName === 'LABEL'));
    }
    return found;
}

function cellName(td) {
    const title = findTitle(td);
    if (title) return shortName(title.textContent);
    return rowControls(td).length ? '' : shortName(td.textContent);
}

function findTitle(node) {
    for (const child of node.children) {
        if (child.classList.contains('lf-text-title')) return child;
        const hit = findTitle(child);
        if (hit) return hit;
    }
    return null;
}

/**
 * 表頭文字＋說明圖示的組合節點（回饋二十輪 J），供欄位定義的 renderHeader() 使用。
 * 說明內容沿用 helpIcon 的 popover 行為（hover 與 focus 都能觸發）。
 */
export function headerWithHelp(title, content, popoverTitle) {
    const wrap = document.createElement('span');
    wrap.className = 'd-inline-flex align-items-center gap-1';
    const text = document.createElement('span');
    text.textContent = title;
    wrap.append(text, helpIcon(content, popoverTitle));
    return wrap;
}

/**
 * 套用回望天數上限與更新說明 popover（排程作業、NetIQ 維護、主機詳情「立即更新」modal 共用）。
 * 設 input 的 max 屬性，並更新說明 icon 的 popover 內容（dispose 舊實例後重建）。
 *
 * @param {string|HTMLElement} inputElOrId 輸入框元素或 id
 * @param {string|HTMLElement} helpElOrId 說明 icon 元素或 id
 * @param {number} maxDays 有效上限天數
 * @param {string} content 說明文字
 */
export function applyBackfillDaysLimit(inputElOrId, helpElOrId, maxDays, content) {
    // maxDays 缺值（舊 API 回應、欄位漏帶）時不動 max 也不換文案——
    // 寧可沒有前端上限也不寫死一個猜測值；後端仍會以有效上限驗證並回 400
    if (!maxDays) return;
    const input = typeof inputElOrId === 'string' ? document.getElementById(inputElOrId) : inputElOrId;
    if (input) {
        input.max = maxDays;
    }
    const help = typeof helpElOrId === 'string' ? document.getElementById(helpElOrId) : helpElOrId;
    if (help) {
        help.setAttribute('data-bs-content', content);
        const inst = bootstrap.Popover.getInstance(help);
        if (inst) {
            inst.dispose();
            new bootstrap.Popover(help, { trigger: 'hover focus', html: false });
        }
    }
}

/** 圖示按鈕缺 title 時的 aria-label 退路對照表（圖示名稱 → 螢幕閱讀器名稱）。 */
const ICON_FALLBACK_LABELS = {
    'x-lg': '關閉',
    'trash': '刪除',
    'pencil': '編輯',
    'arrow-clockwise': '重新整理',
    'clipboard': '複製',
};

/**
 * 統一的按鈕工廠，取代各頁自己寫的 button()/actionButton()（都在組 `btn btn-sm btn-*`）。
 * text 走 textContent；variant/size/iconName 皆為開發者常數。
 * variant 只用設計系統白名單（docs/DESIGN-SYSTEM.md §8.3）：primary／outline-primary／outline-secondary／
 * outline-danger／danger。opens: 'dialog' 表示按了會開 modal 或面板（加 aria-haspopup），
 * 與就地展開（elements.js disclosure）、換頁（連結）三種語意外觀不同。
 * 只有圖示又沒給 title 時，以圖示名稱查 ICON_FALLBACK_LABELS 補 aria-label（查無則用圖示名稱），
 * 並 console.warn 提醒呼叫端補 title——不擲例外，避免單一呼叫點拖垮整頁。
 */
export function button(text, { variant = 'outline-secondary', size = 'sm', icon: iconName, onClick, type = 'button', title, opens, className, disabled } = {}) {
    const btn = document.createElement('button');
    btn.type = type;
    btn.className = (size ? `btn btn-${size} btn-${variant}` : `btn btn-${variant}`) + (className ? ` ${className}` : '');
    if (disabled) btn.disabled = true;
    if (title) btn.title = title;
    if (opens === 'dialog') btn.setAttribute('aria-haspopup', 'dialog');
    if (iconName) btn.appendChild(icon(iconName));
    if (text) {
        const span = document.createElement('span');
        span.textContent = text;
        btn.appendChild(span);
    } else if (title) {
        btn.setAttribute('aria-label', title);
    } else if (iconName) {
        btn.setAttribute('aria-label', ICON_FALLBACK_LABELS[iconName] || iconName);
        console.warn('[ui.button] 圖示按鈕缺少 title：' + iconName);
    }
    if (onClick) btn.addEventListener('click', onClick);
    return btn;
}

/**
 * 換頁的動作做成按鈕外觀時用（「下一筆未處理」「開始設定」之類）：仍是 <a href>，
 * 中鍵／新分頁與瀏覽器的上一頁照常運作。href 由呼叫端以 appUrl() 組好再傳入（可先傳空字串、之後再設）。
 * variant 同 button() 的白名單。
 */
export function linkButton(text, href, { variant = 'outline-primary', size = 'sm', icon: iconName, title } = {}) {
    const link = document.createElement('a');
    link.className = size ? `btn btn-${size} btn-${variant}` : `btn btn-${variant}`;
    if (href) link.href = href;
    if (title) link.title = title;
    if (iconName) link.appendChild(icon(iconName));
    const span = document.createElement('span');
    span.textContent = text;
    link.appendChild(span);
    return link;
}

/**
 * 頁首元件（WEB-SPEC §8.2）：topbar 是每頁唯一的標題（h1），頁首只放「一句話副標」與
 * 頁面層級動作，每頁至多一個 btn-primary（DESIGN-SYSTEM §6b）。沒有動作也沒有必要副標的頁不放。
 *
 * - subtitle：字串（走 textContent）、Node 或 Node／字串陣列（動態主體名稱用 strong 放在開頭）；
 *   字串一律當純文字，不會被解析成 HTML。可省略（只有動作的頁）。
 * - actions：Node 陣列，通常是 button() 產物；保留各按鈕原本的 id 與事件綁定。
 * - help：{ content, title }，以 helpIcon 附在副標後。
 * container 內容會被整個取代，回傳產生的 .lf-page-header（container 不存在時回傳 null）。
 */
export function renderPageHeader(container, { subtitle, actions = [], help } = {}) {
    if (!container) return null;

    const header = document.createElement('div');
    header.className = 'lf-page-header';

    if (subtitle || help) {
        const text = document.createElement('p');
        text.className = 'lf-page-header__subtitle';
        if (Array.isArray(subtitle)) text.append(...subtitle);
        else if (subtitle instanceof Node) text.appendChild(subtitle);
        else if (subtitle) text.textContent = subtitle;
        if (help) text.appendChild(helpIcon(help.content, help.title));
        header.appendChild(text);
    }

    if (actions.length > 0) {
        const bar = document.createElement('div');
        bar.className = 'lf-page-header__actions';
        bar.append(...actions);
        header.appendChild(bar);
    }

    container.replaceChildren(header);
    return header;
}

/**
 * 頁籤（§8.5）：以 Bootstrap 5.3 的 Tab 外掛提供角色、aria 與鍵盤操作，這裡補上本站的配對與 hash 同步。
 *
 * tabsEl 內的 [data-tab] 按鈕與同層 [data-panel] 區塊以 data 值配對（多顆按鈕可共用同一個面板，例如規則頁的三個平台）。
 * 外掛負責：tablist／tab／tabpanel 角色、aria-selected、roving tabindex、左右（上下）方向鍵與 Home／End 切換。
 * 這裡負責：替面板與按鈕配 id、補 aria-controls、面板顯示（d-none）、面板的 aria-labelledby 跟著目前頁籤，
 * 以及 hash 同步——hash 為 true 時，進站依網址 hash 切換對應頁籤，切換頁籤時以 replaceState 同步 hash（不觸發捲動）；
 * 已在本頁時 hashchange 也會跟著切。
 * onChange(name, 按鈕) 在頁籤顯示後呼叫；hash 指向目前已顯示的頁籤時同樣呼叫一次，讓頁面據以載入該頁籤的資料。
 * 回傳 `{ show(name) }`，供頁面以程式切頁籤（不要對頁籤按鈕模擬點擊）。
 */
export function bindTabs(tabsEl, { onChange, hash = false } = {}) {
    if (!tabsEl) return null;
    const scope = tabsEl.parentElement || document;
    const buttons = [...tabsEl.querySelectorAll('[data-tab]')];
    // 只認配得到按鈕的面板：同層可能還有別組頁籤的面板（例如頁面上的對話框內另有一組頁籤）
    const panels = [...scope.querySelectorAll('[data-panel]')]
        .filter(panel => buttons.some(btn => btn.dataset.tab === panel.dataset.panel));
    const tabsId = tabsEl.id || 'lf-tabs';

    const panelFor = name => panels.find(panel => panel.dataset.panel === name) ?? null;

    // 先替每個面板與按鈕配 id、指到對應面板：外掛建立實例時就依 data-bs-target 設定面板角色
    buttons.forEach((btn, index) => {
        if (!btn.id) btn.setAttribute('id', `${tabsId}-tab-${index}`);
        const panel = panelFor(btn.dataset.tab);
        if (!panel) return;
        if (!panel.id) panel.setAttribute('id', `${tabsId}-panel-${btn.dataset.tab}`);
        btn.setAttribute('data-bs-toggle', 'tab');
        btn.setAttribute('data-bs-target', '#' + escapeSelectorValue(panel.id));
        btn.setAttribute('aria-controls', panel.id);
    });
    for (const btn of buttons) {
        if (btn.getAttribute('data-bs-target')) bootstrap.Tab.getOrCreateInstance(btn);
    }

    // 視窗裡的頁籤換內容時視窗跟著變高：面板的外框做高度的過程。頁面上的頁籤直接換
    const swapBox = tabsEl.closest?.('.modal') ? panels[0]?.parentElement : null;

    // 頁籤顯示後同步：面板顯示、面板的標籤指向目前頁籤、hash、頁面回呼
    const apply = (btn, { updateHash }) => {
        const name = btn.dataset.tab;
        for (const panel of panels) {
            panel.classList.toggle('d-none', panel.dataset.panel !== name);
        }
        panelFor(name)?.setAttribute('aria-labelledby', btn.id);
        if (updateHash && hash) {
            try {
                if (window.history && typeof window.history.replaceState === 'function') {
                    history.replaceState(null, '', '#' + name);
                }
            } catch {
                // history.replaceState 不可用時略過
            }
        }
        if (onChange) onChange(name, btn);
    };

    // 外掛的 shown.bs.tab 會冒泡到 tabsEl；event.target 是剛顯示的那顆按鈕
    tabsEl.addEventListener('shown.bs.tab', event => {
        const btn = event.target;
        if (!btn?.dataset?.tab) return;
        if (swapBox) swap(swapBox, () => apply(btn, { updateHash: true }));
        else apply(btn, { updateHash: true });
        if (userHasActed()) fadeIn(panelFor(btn.dataset.tab));
    });

    const show = name => {
        const btn = buttons.find(b => b.dataset.tab === name && b.getAttribute('data-bs-target'));
        if (!btn) return false;
        if (btn.classList.contains('active')) {
            // 外掛對已顯示的頁籤不再觸發事件；面板與回呼仍同步一次
            apply(btn, { updateHash: false });
        } else {
            bootstrap.Tab.getOrCreateInstance(btn).show();
        }
        return true;
    };

    if (hash) {
        const activateFromHash = () => {
            const current = currentHashId();
            if (current) show(current);
        };
        activateFromHash();
        // 已在本頁時點到同頁的深連結（例如全站告示列的「確認並靜音」）只改 hash 不重載，要跟著切頁籤
        window.addEventListener('hashchange', activateFromHash);
    }

    return { show };
}

/**
 * 以程式切到 tabsEl（id）的指定頁籤，等同使用者點了那顆頁籤：外掛切換、hash 同步與 onChange 都照常。
 * 找不到頁籤回 false。頁面不要對頁籤按鈕呼叫 `.click()`。
 */
export function showTab(tabsId, name) {
    const tabsEl = document.getElementById(tabsId);
    if (!tabsEl) return false;
    const btn = findByData('tab', name, tabsEl);
    if (!btn || !btn.getAttribute('data-bs-target')) return false;
    bootstrap.Tab.getOrCreateInstance(btn).show();
    return true;
}

/** 每頁筆數下拉的固定選項（需求：10/20/30/50/100，預設 20）*/
export const PAGE_SIZE_OPTIONS = [10, 20, 30, 50, 100];
export const DEFAULT_PAGE_SIZE = 20;

/**
 * 每頁筆數的偏好記憶（localStorage，per 呼叫端一把 key）：使用者選過一次後，
 * 同一頁下次進來沿用，不必每次都重選。key 為呼叫端自訂字串（如 'records'／'hosts'），
 * 内部統一加前綴避免與其他 localStorage 使用者衝突。
 */
export function loadPageSize(key, fallback = DEFAULT_PAGE_SIZE) {
    const raw = safeStorage.get(`lf.pageSize.${key}`);
    const n = raw ? Number(raw) : NaN;
    return PAGE_SIZE_OPTIONS.includes(n) ? n : fallback;
}

export function savePageSize(key, size) {
    safeStorage.set(`lf.pageSize.${key}`, String(size));
}

/**
 * 收合區記住展開狀態（DESIGN-SYSTEM §6b：日常用不到的內容預設收合、記住使用者的選擇）。
 * 觸發鈕用 Bootstrap 的 data-bs-toggle="collapse"；這裡只負責初始狀態、按鈕文字與 aria-expanded，
 * 以及寫回 localStorage（鍵前綴 lf.collapse.）。localStorage 不可用（隱私模式等）時從收合開始，不擲例外。
 */
export function bindRememberedCollapse(collapseEl, toggleEl, key, { expandText = '展開', collapseText = '收合', header = null } = {}) {
    if (!collapseEl || !toggleEl) return;
    // 觸發鈕在卡片標題列內時，點標題列空白處或標題文字等同按觸發鈕（與「證據」<details> 一樣整列可點）。
    // 標題列上的其他按鈕、連結保有自己的行為；拖曳選字放開不開合。鍵盤與輔助技術仍操作觸發鈕本身，
    // 標題列不加 role／tabindex，避免同一個動作有兩個焦點停駐點
    if (header) {
        header.classList.add('lf-card__header--clickable');
        header.addEventListener('click', event => {
            if (event.target.closest('a, button, input, select, textarea, label, summary, [role="button"], [data-bs-toggle]')) return;
            // 在標題列裡拖曳選字（要複製標題）不算點擊；別處殘留的選取不影響
            const selection = globalThis.getSelection?.();
            if (selection && String(selection).length > 0 && header.contains(selection.anchorNode)) return;
            toggleEl.click();
        });
    }
    const storageKey = `lf.collapse.${key}`;
    const sync = expanded => {
        toggleEl.textContent = expanded ? collapseText : expandText;
        toggleEl.setAttribute('aria-expanded', String(expanded));
    };
    // 讀不到（儲存區不可用）就維持預設收合
    const open = safeStorage.get(storageKey) === 'open';
    // 直接帶 show 類別：載入時不播展開動畫，Bootstrap 依類別判斷目前狀態
    collapseEl.classList.toggle('show', open);
    sync(open);
    const remember = expanded => {
        sync(expanded);
        // 記不住只影響下次預設，不影響本次操作（safeStorage 失敗時靜默略過）
        safeStorage.set(storageKey, expanded ? 'open' : 'closed');
    };
    collapseEl.addEventListener('shown.bs.collapse', () => remember(true));
    collapseEl.addEventListener('hidden.bs.collapse', () => remember(false));
}

/**
 * 分頁列（§8.6-7）：抽出 records.js/audit.js 幾乎相同的手搓分頁。
 * page 為 1-based；onPage(n) 由呼叫端載入該頁。
 * pageSize/onPageSize（選填）：加一個每頁筆數下拉（10/20/30/50/100）。
 * totalPages === 0（無資料）時整個清空；否則至少畫出下拉（如有提供），
 * 頁碼列僅在 totalPages > 1 時出現。
 */
export function renderPagination(container, { page, totalPages, onPage, pageSize, onPageSize, pageSizeOptions = PAGE_SIZE_OPTIONS }) {
    const showPager = !!totalPages && totalPages > 1;
    const showPageSize = !!onPageSize && !!totalPages;

    if (!showPager && !showPageSize) {
        container.replaceChildren();
        return;
    }

    const bar = document.createElement('div');
    bar.className = 'lf-pagination-bar';

    if (showPageSize) {
        bar.appendChild(pageSizeSelect(pageSize, pageSizeOptions, onPageSize));
    }
    if (showPager) {
        bar.appendChild(buildPageNav(page, totalPages, onPage));
    }

    container.replaceChildren(bar);
}

/**
 * 列表頁分頁列的標準接法：result 為 { page, total, pageSize }。換頁與改每頁筆數都呼叫
 * onPage(page, pageSize)——頁面狀態（currentPage、pageSize）仍由頁面持有，在 onPage 內更新並重載。
 * 換頁後捲回頁首；改每頁筆數會存回 pageSizeKey 並回到第 1 頁。
 */
export function renderPager(containerId, result, { pageSizeKey, onPage }) {
    const totalPages = Math.ceil(result.total / result.pageSize);
    renderPagination(document.getElementById(containerId), {
        page: result.page,
        totalPages,
        onPage: page => {
            onPage(page, result.pageSize);
            scrollToTop();
        },
        pageSize: result.pageSize,
        onPageSize: size => {
            savePageSize(pageSizeKey, size);
            onPage(1, size);
        }
    });
}

function pageSizeSelect(current, options, onChange) {
    const wrap = document.createElement('div');
    wrap.className = 'lf-page-size';

    const label = document.createElement('span');
    label.className = 'lf-text-meta';
    label.textContent = '每頁顯示';

    const select = document.createElement('select');
    select.className = 'form-select form-select-sm d-inline-block w-auto';
    select.setAttribute('aria-label', '每頁顯示筆數');
    for (const size of options) {
        const opt = document.createElement('option');
        opt.value = String(size);
        opt.textContent = `${size} 筆`;
        if (size === current) opt.selected = true;
        select.appendChild(opt);
    }
    select.addEventListener('change', () => onChange(Number(select.value)));

    wrap.append(label, select);
    return wrap;
}

function buildPageNav(page, totalPages, onPage) {
    const nav = document.createElement('nav');
    const ul = document.createElement('ul');
    ul.className = 'pagination pagination-sm mb-0';

    const addItem = (label, targetPage, { disabled = false, active = false } = {}) => {
        const li = document.createElement('li');
        li.className = `page-item${disabled ? ' disabled' : ''}${active ? ' active' : ''}`;
        const a = document.createElement('a');
        a.className = 'page-link';
        a.href = '#';
        a.textContent = label;
        if (!disabled && !active) {
            a.addEventListener('click', e => { e.preventDefault(); onPage(targetPage); });
        } else {
            a.addEventListener('click', e => e.preventDefault());
        }
        li.appendChild(a);
        ul.appendChild(li);
    };

    addItem('‹', page - 1, { disabled: page <= 1 });

    // 視窗化頁碼：目前頁前後各 2 頁，頭尾恆顯示
    const windowSize = 2;
    const pages = new Set([1, totalPages]);
    for (let p = page - windowSize; p <= page + windowSize; p++) {
        if (p >= 1 && p <= totalPages) pages.add(p);
    }
    const sorted = [...pages].sort((a, b) => a - b);
    let prev = 0;
    for (const p of sorted) {
        if (p - prev > 1) {
            const li = document.createElement('li');
            li.className = 'page-item disabled';
            li.innerHTML = '<span class="page-link">…</span>';
            ul.appendChild(li);
        }
        addItem(String(p), p, { active: p === page });
        prev = p;
    }

    addItem('›', page + 1, { disabled: page >= totalPages });

    nav.appendChild(ul);
    return nav;
}

/**
 * 預計完成日即時檢查（回覆 modal 與交辦 modal 共用，規則只寫這一份）：
 * change／blur 時早於今天就以 setFieldError 標出欄位（紅框、aria-invalid、aria-describedby）並在欄位下方顯示訊息。
 * 後端另有同一條防線，這裡只是讓使用者在按送出前就看到。
 * @param {HTMLInputElement} input type="date" 的欄位
 * @param {HTMLElement} feedback 錯誤訊息容器（呼叫端建立並放在欄位下方，需帶 aria-live="polite"）
 * @param {{message: string, isActive?: () => boolean}} options message＝錯誤文字；
 *        isActive 回 false（例如狀態不需要日期）時視同通過
 * @returns {{validate: () => boolean, clear: () => void}} validate 會順便更新畫面；回 false 代表有錯
 */
export function bindPastDateCheck(input, feedback, { message, isActive = () => true }) {
    function clear() {
        clearFieldError(input);
    }
    function validate() {
        if (!isActive() || !input.value || input.value >= todayLocal()) {
            clear();
            return true;
        }
        setFieldError(input, message, { feedback });
        return false;
    }
    input.addEventListener('change', validate);
    input.addEventListener('blur', validate);
    return { validate, clear };
}

/** 進度條的寬度與報讀的數值一起設，兩者不會各說各話。percent 為 null＝還不知道進度：滿格、不報數值 */
export function setProgress(barEl, percent) {
    barEl.classList.add('lf-progress-fill');
    barEl.style.setProperty('--lf-progress', `${percent ?? 100}%`);
    if (percent === null) barEl.removeAttribute('aria-valuenow');
    else barEl.setAttribute('aria-valuenow', String(percent));
}

const TOAST_ICONS = { success: 'clipboard-check', warning: 'exclamation-triangle', danger: 'slash-circle', info: 'info-circle' };

/**
 * 右下角提示。type: success | danger | warning | info
 * options.link：{ href, text } 或其陣列——訊息後面附上連結（以 DOM 建立、textContent 填字）。
 */
export function toast(message, type = 'info', delay = 4000, options = {}) {
    let container = document.getElementById('lf-toast-container');
    if (!container) {
        container = document.createElement('div');
        container.id = 'lf-toast-container';
        container.className = 'toast-container position-fixed bottom-0 end-0 p-3';
        document.body.appendChild(container);
    }

    const el = document.createElement('div');
    el.className = `toast lf-toast lf-toast--${type}`;
    el.setAttribute('role', 'alert');
    // message 可以是字串或 Node——後者供「操作完成後給一個追溯／下一步連結」的情境使用
    // （例如統一標記完成後的「檢視這次影響的清單」，體檢 X6）。
    // 一律用 textContent／appendChild，**絕不 innerHTML**：toast 內容可能含主機名或
    // 問題描述，那是攻擊者可控的字串
    const bodyEl = document.createElement('div');
    bodyEl.className = 'toast-body';
    if (message instanceof Node) bodyEl.appendChild(message);
    else bodyEl.textContent = message;
    const links = options.link ? [].concat(options.link) : [];
    links.forEach((item, index) => {
        bodyEl.append(index === 0 ? '　' : '、');
        const a = document.createElement('a');
        a.href = item.href;
        a.className = 'fw-semibold';
        a.textContent = item.text;
        bodyEl.appendChild(a);
    });

    const close = document.createElement('button');
    close.type = 'button';
    close.className = 'btn-close';
    close.setAttribute('data-bs-dismiss', 'toast');
    close.setAttribute('aria-label', '關閉');
    const row = document.createElement('div');
    row.className = 'lf-toast__row';
    row.append(icon(TOAST_ICONS[type] ?? TOAST_ICONS.info), bodyEl, close);
    el.appendChild(row);
    container.appendChild(el);

    const toastInstance = new bootstrap.Toast(el, delay ? { delay } : { autohide: false });   // delay 0：要按關閉才收
    el.addEventListener('hide.bs.toast', () => el.classList.add('is-leaving'));
    el.addEventListener('hidden.bs.toast', () => el.remove());
    toastInstance.show();
}

/**
 * 破壞性操作的二次確認（§8.6-3）。
 * message 必須**具體描述影響**（「將刪除規則 custom-xxx 及其 3 筆抑制設定」），
 * 不是「確定嗎？」——使用者要有足夠資訊才做得了決定。
 */
export function confirmAction({ title = '請確認', message, confirmText = '確定', cancelText = '取消', confirmVariant = 'danger' }) {
    return new Promise(resolve => {
        const el = document.createElement('div');
        el.className = 'modal fade';
        // 標題與對話框的關聯：每次呼叫產生唯一 id，避免同時開多個確認框時撞號
        const titleId = `lf-modal-title-${Math.random().toString(36).slice(2, 10)}`;
        el.setAttribute('aria-labelledby', titleId);
        el.setAttribute('tabindex', '-1');   // 沒有就聚焦不到：焦點留在背景，Esc 沒反應、Enter 會再按一次背景的按鈕
        el.innerHTML = `
            <div class="modal-dialog modal-dialog-centered lf-modal-confirm">
                <div class="modal-content">
                    <div class="modal-header">
                        <h5 class="modal-title"></h5>
                        <button type="button" class="btn-close" data-bs-dismiss="modal" aria-label="關閉"></button>
                    </div>
                    <div class="modal-body"><p class="mb-0"></p></div>
                    <div class="modal-footer">
                        <button type="button" class="btn btn-outline-secondary" data-bs-dismiss="modal" data-lf-cancel>取消</button>
                        <button type="button" class="btn" data-lf-confirm></button>
                    </div>
                </div>
            </div>`;
        // 變動值不進 innerHTML 樣板字串（FrontendConsistencyUiTests 守門）：class 以 classList 補
        el.querySelector('[data-lf-confirm]').classList.add(`btn-${confirmVariant}`);
        const titleEl = el.querySelector('.modal-title');
        titleEl.id = titleId;
        titleEl.textContent = title;
        const body = el.querySelector('.modal-body p');
        body.textContent = message;
        body.classList.add('lf-pre-line');   // 呼叫端用換行字元排條列，textContent 不會自己換行
        el.querySelector('[data-lf-confirm]').textContent = confirmText;
        el.querySelector('[data-lf-cancel]').textContent = cancelText;

        document.body.appendChild(el);
        const modal = new bootstrap.Modal(el);

        // true＝按確定、false＝按取消鈕、null＝其他方式關掉（Esc、右上角 X）。多數呼叫端只分「有沒有確定」，
        // 「取消」另有意義的呼叫端（兩個選項都會做事）要把 null 當成整個動作不做
        let answer = null;
        el.querySelector('[data-lf-confirm]').addEventListener('click', () => {
            answer = true;
            modal.hide();
        });
        el.querySelector('[data-lf-cancel]').addEventListener('click', () => { answer = false; });
        el.addEventListener('hidden.bs.modal', () => {
            el.remove();
            resolve(answer);
        });

        modal.show();
    });
}

/**
 * 需要必填原因的確認對話框（回饋十五輪 C-4）：骨架抽自 confirmAction，加一個必填 textarea——
 * 抑制關聯模式／總量告警等高影響操作都要求說明原因（日後回頭確認「當初為什麼關掉」的唯一依據，
 * 同 rules.js 抑制 modal 的既有慣例），這裡不用 window.prompt 是因為它跟應用程式的 Bootstrap
 * modal 風格完全脫節（無深色模式、擋住 JS 執行緒、無法套版），且不支援多行輸入。
 * @returns {Promise<string|null>} 確認且已填原因時回傳 trim 過的原因字串；取消或未填回傳 null
 */
export function confirmActionWithReason({ title = '請確認', message, reasonLabel = '原因', confirmText = '確定', confirmVariant = 'danger' }) {
    return new Promise(resolve => {
        const el = document.createElement('div');
        el.className = 'modal fade';
        // 標題與對話框的關聯：每次呼叫產生唯一 id，避免同時開多個確認框時撞號
        const titleId = `lf-modal-title-${Math.random().toString(36).slice(2, 10)}`;
        el.setAttribute('aria-labelledby', titleId);
        el.setAttribute('tabindex', '-1');   // 沒有就聚焦不到：焦點留在背景，Esc 沒反應、Enter 會再按一次背景的按鈕
        el.innerHTML = `
            <div class="modal-dialog modal-dialog-centered lf-modal-confirm">
                <div class="modal-content">
                    <div class="modal-header">
                        <h5 class="modal-title"></h5>
                        <button type="button" class="btn-close" data-bs-dismiss="modal" aria-label="關閉"></button>
                    </div>
                    <div class="modal-body">
                        <p></p>
                        <label class="form-label" data-lf-reason-label></label>
                        <textarea class="form-control" data-lf-reason rows="2" required></textarea>
                    </div>
                    <div class="modal-footer">
                        <button type="button" class="btn btn-outline-secondary" data-bs-dismiss="modal">取消</button>
                        <button type="button" class="btn" data-lf-confirm></button>
                    </div>
                </div>
            </div>`;
        el.querySelector('[data-lf-confirm]').classList.add(`btn-${confirmVariant}`);
        const titleEl = el.querySelector('.modal-title');
        titleEl.id = titleId;
        titleEl.textContent = title;
        el.querySelector('.modal-body p').textContent = message;
        // 這個對話框的原因一律必填（未填不能確認）：標籤先講，呼叫端沒寫就補上
        el.querySelector('[data-lf-reason-label]').textContent = reasonLabel.includes('必填') ? reasonLabel : `${reasonLabel}（必填）`;
        el.querySelector('[data-lf-confirm]').textContent = confirmText;
        const textarea = el.querySelector('[data-lf-reason]');

        document.body.appendChild(el);
        const modal = new bootstrap.Modal(el);

        let reason = null;
        textarea.addEventListener('input', () => clearFieldError(textarea));
        el.querySelector('[data-lf-confirm]').addEventListener('click', () => {
            const value = textarea.value.trim();
            if (!value) {
                // 錯誤訊息不帶「（必填）」字樣（呼叫端的標籤可能已含）
                setFieldError(textarea, `請填寫${reasonLabel.replace(/（必填）$/, '')}`);
                return;
            }
            reason = value;
            modal.hide();
        });
        el.addEventListener('hidden.bs.modal', () => {
            el.remove();
            resolve(reason);
        });

        modal.show();
    });
}

/**
 * 通用 modal（骨架抽自 confirmAction，避免第三份動態 modal 複本）：頁尾固定有「關閉」，
 * 會送出的彈窗以 actions 帶入呼叫端建好的按鈕節點，排在「關閉」右邊（次要在前、主要最後；null 略過）；
 * 停用、忙碌等狀態由呼叫端控制。送出表單的按鈕以 `form` 屬性關聯表單，離開表單仍是它的送出鈕。回傳 `{ close(), element }`，close() 以 Bootstrap 的 hide 關閉（走一般關閉流程，onClose 與焦點歸還照常）。body 收 DOM 節點而非 HTML 字串——內容常來自
 * 事件原始訊息等攻擊者可控字串，維持 textContent 純文字組裝原則（S7）。
 * size 可傳 'modal-lg' 等 Bootstrap modal-dialog 尺寸 class；fullscreen 為 true 時改用
 * modal-fullscreen（兩者擇一，同時傳入以 fullscreen 優先）。
 *
 * body 若是呼叫端既有的 DOM 節點（而非新建立的），appendChild 會把它從原位置「搬移」
 * 過來（節點的事件監聽器與內部狀態隨之保留，不是複製）——關閉時傳 onClose 把節點搬回原位，
 * 在 el.remove() **之前**呼叫，讓節點回到 DOM 上有效位置後才銷毀 modal 殼。
 */
export function showDetailModal({ title = '', body, size, fullscreen = false, onClose, actions = [] } = {}) {
    const el = document.createElement('div');
    el.className = 'modal fade';
    // 標題與對話框的關聯（體檢 M6）：沒有 aria-labelledby 時螢幕閱讀器只會唸「對話方塊」，
    // 不會唸出它是什麼對話方塊。id 必須唯一——全站 modal 共用這個工廠，同時開兩個並非不可能
    const titleId = `lf-modal-title-${Math.random().toString(36).slice(2, 10)}`;
    el.setAttribute('aria-labelledby', titleId);
    el.setAttribute('tabindex', '-1');   // 上層關閉後焦點要放得回這個視窗
    el.innerHTML = `
        <div class="modal-dialog modal-dialog-scrollable">
            <div class="modal-content" tabindex="-1">
                <div class="modal-header">
                    <h5 class="modal-title"></h5>
                    <button type="button" class="btn-close" data-bs-dismiss="modal" aria-label="關閉"></button>
                </div>
                <div class="modal-body"></div>
                <div class="modal-footer">
                    <button type="button" class="btn btn-outline-secondary" data-bs-dismiss="modal">關閉</button>
                </div>
            </div>
        </div>`;
    // 變動值（尺寸 class、標題 id）不進 innerHTML 樣板字串，以 classList／setAttribute 補上
    const dialogEl = el.querySelector('.modal-dialog');
    if (fullscreen) dialogEl.classList.add('modal-fullscreen');
    else if (size) dialogEl.classList.add(...String(size).split(/\s+/).filter(Boolean));
    const titleEl = el.querySelector('.modal-title');
    titleEl.setAttribute('id', titleId);
    titleEl.textContent = title;
    if (body) el.querySelector('.modal-body').appendChild(body);
    const footer = el.querySelector('.modal-footer');
    for (const action of actions) if (action) footer.appendChild(action);

    document.body.appendChild(el);
    const modal = new bootstrap.Modal(el);

    // 開啟後把焦點移進對話框（體檢 M6）：不做的話 document.activeElement 仍是 <body>，
    // 鍵盤使用者按 Tab 是從整個頁面最上方開始，而不是從 modal 內開始。
    // 選第一個看得見的可聚焦元素而非固定聚焦關閉鈕——使用者要做的事在 body 裡，不是關掉它；
    // 聚焦藏起來的元素不會成功，焦點會留在背景。
    el.addEventListener('shown.bs.modal', () => {
        const focusable = Array.from(el.querySelectorAll(
            '.modal-body button:not([disabled]), .modal-body a[href], .modal-body input:not([disabled]), ' +
            '.modal-body select:not([disabled]), .modal-body textarea:not([disabled])'))
            .find(node => node.offsetParent !== null);
        (focusable ?? el.querySelector('.modal-content')).focus?.();
    });

    // 關閉時把焦點還給觸發它的元素——不還的話焦點落回 <body>，等於又回到頁面最上方。
    // Bootstrap 只在自己管理 focus 時處理這件事，程式化建立的 modal 要自己記
    const opener = document.activeElement;
    el.addEventListener('hidden.bs.modal', () => {
        onClose?.();
        el.remove();
        if (opener instanceof HTMLElement && document.contains(opener)) opener.focus();
    });
    modal.show();
    // 回傳關閉方法：頁面在送出成功後呼叫 close()，不必模擬點擊 [data-bs-dismiss] 按鈕
    return { close: () => modal.hide(), element: el };
}

/**
 * 表單未儲存變更追蹤（docs/archive/HISTORY.md #2）：離開頁面前跳出瀏覽器原生確認。
 * MPA 站台下 beforeunload 這一個 handler 就涵蓋側欄跳轉、重新整理、關閉分頁，
 * 不需要攔截個別連結。excludeSelector 可排除表單內不算「設定內容」的欄位
 * （例如測完即丟的測試帳密）——這些欄位的變更不該觸發離開提醒。
 */
export function trackUnsaved(form, { excludeSelector } = {}) {
    let dirty = false;

    const markDirty = event => {
        if (excludeSelector && event.target.closest(excludeSelector)) return;
        dirty = true;
    };
    form.addEventListener('input', markDirty);
    form.addEventListener('click', markDirty);

    window.addEventListener('beforeunload', event => {
        if (!dirty) return;
        event.preventDefault();
        event.returnValue = '';
    });

    return { clear: () => { dirty = false; } };
}

/**
 * 表格渲染：欄位定義 → <table>，含空狀態與載入中列。
 * columns: [{ key, title, className, render(row), renderHeader(), sortKey, sortDefaultDir }]
 * renderHeader()（選填）：回傳 Node 時取代 title 文字作為表頭儲存格內容——
 * 目前唯一用途是風險日詳情重點問題表的「選取」欄全選 checkbox（docs/archive/HISTORY.md #7）。
 * rowHref(row)（選填）：回傳非空字串時，該列在第一個沒有互動元素的儲存格放一個真正的 <a href>，
 * 並以延伸點擊區涵蓋整列（`lf-row-link__anchor`，見 attachRowLink）——列保有 <tr> 語意，
 * 可用 Tab 聚焦、Enter 啟用、中鍵或 Ctrl／Cmd 點擊開新分頁；列內既有的 <a>/<button> 仍照自己的行為。
 * rowDetail(row)（選填）：回傳 Node 時，該列下方多一條可展開的細節列（跨欄），
 * 點該列（避開列內連結/按鈕）即展開/收合，首欄前置一個展開箭頭。與 rowHref 互斥使用。
 * sort/onSort（選填，表格排序）：有 sortKey 的欄位表頭變成可點按鈕；點擊時以目前
 * sort（{key, dir}）算出下一個排序狀態（同欄切換 asc/desc，換欄回到 sortDefaultDir
 * ／預設 asc）並呼叫 onSort(key, dir)——切換邏輯集中在這裡，呼叫端只需套用收到的狀態，
 * 不論是重打 API（伺服器分頁頁）還是本地重排（見 sortRows）。
 * 展開列分三層：儲存格不留內距、`.lf-row-detail__fold` 負責高度的過程、`.lf-row-detail__body` 放內距與內容；
 * rowDetail 放進、onRowExpand 與 onRowToggle 收到的都是最裡面那一層。
 * 內容要另外查的 onRowExpand 一律回傳 Promise：等它完成再展開，列只長高一次。
 *
 * onRowToggle（選填）：每次展開／收合都呼叫 onRowToggle(row, expanded, cell)；onRowExpand 只在首次展開呼叫一次，
 * 需要在收合或再展開時做事（例如清掉連動高亮）就用這個；首次展開時 onRowExpand 先於它執行，內容已填好。展開時它回傳的 Promise 一樣會等（第一次查失敗、在這裡重查的內容）。
 * rowKey／expandedKeys（選填，一起給）：呼叫端持有 expandedKeys（Set），表格依它決定哪些列一開始就展開，
 * 並在展開／收合（含 toggleAllTableDetails）時同步更新——同一頁就地重繪後，使用者展開的列維持展開。
 * truncate（選填，欄位選項）：該欄儲存格加 text-truncate 並以完整文字設 title，
 * 過長內容（主機名、問題標籤、sensor 名稱）以省略號收斂、不撐破列高；最大寬度由
 *樣式表的 `.lf-table-wrap td.text-truncate` 決定（不寫 inline）。
 * caption（選填）：螢幕閱讀器用的隱藏表格標題。
 * footer（選填）：頁尾合計列，儲存格內容陣列（字串或 Node），數量對齊 columns。
 * 全站表格密度統一 table-sm（列高目標 36px），自建表格一律改走這裡或 buildKeyValueTable。
 */
export function renderTable(container, { columns, rows, empty, rowHref, rowDetail, onRowExpand, onRowToggle, sort, onSort, stickyLastColumn, caption, footer, rowKey, expandedKeys, caretColumn = 0 }) {
    if (!rows || rows.length === 0) {
        renderEmpty(container, empty);
        return;
    }

    const wrap = document.createElement('div');
    // stickyLastColumn：末欄（動作欄）在橫向捲動時固定在右緣（體檢 W1）。
    // 只有真的有動作欄的表格才開——對一般表格套用會讓最後一欄無謂地浮起來
    wrap.className = 'lf-table-wrap' + (stickyLastColumn ? ' lf-table-wrap--sticky-action' : '');

    const table = document.createElement('table');
    table.className = 'table table-sm table-hover align-middle mb-0';

    if (caption) {
        const captionEl = document.createElement('caption');
        captionEl.className = 'visually-hidden';
        captionEl.textContent = caption;
        table.appendChild(captionEl);
    }

    const thead = document.createElement('thead');
    const headRow = document.createElement('tr');
    for (const col of columns) {
        const th = document.createElement('th');
        // sortKey 與 renderHeader 可以共存（回饋二十輪終檢）：可排序欄位也要能掛說明圖示。
        // 原本兩者互斥，K2 為了讓 headerWithHelp 出來只好把主機數／總次數的 sortKey 刪掉，
        // 使用者可見的排序功能就這樣倒退了
        if (col.sortKey && onSort) {
            th.appendChild(sortHeader(col, sort, onSort));
            const active = sort && sort.key === col.sortKey;
            th.setAttribute('aria-sort', active ? (sort.dir === 'asc' ? 'ascending' : 'descending') : 'none');
        } else if (col.renderHeader) {
            th.appendChild(col.renderHeader());
        } else {
            th.textContent = col.title;
        }
        if (col.className) th.className = col.className;
        headRow.appendChild(th);
    }
    thead.appendChild(headRow);
    table.appendChild(thead);

    const tbody = document.createElement('tbody');
    for (const row of rows) {
        const tr = document.createElement('tr');

        const href = rowHref ? rowHref(row) : null;

        // 兩種展開：rowDetail 進頁即建好 DOM（eager）；onRowExpand 首次展開才建（lazy，
        // docs/archive/FEEDBACK-9-PLAN.md §2）——大資料量（14 天×2000 台的執行明細）不能進頁全抓。
        const detail = rowDetail ? rowDetail(row) : null;
        const expandable = !!detail || !!onRowExpand;

        for (const [index, col] of columns.entries()) {
            const td = document.createElement('td');
            if (col.className) td.className = col.className;

            const content = col.render ? col.render(row) : row[col.key];
            // 非 Node 的值一律走 createTextNode（等同 textContent）而非 innerHTML：
            // 資料裡混有 Event Log 的原始訊息，那是攻擊者可控的字串，絕不能當成 HTML 解析
            const contentNode = content instanceof Node
                ? content
                : document.createTextNode(content === null || content === undefined ? '' : String(content));

            // 長字串截斷：省略號收斂，完整文字放 title 供滑鼠停留查看
            if (col.truncate) {
                td.classList.add('text-truncate');
                const fullText = (contentNode.textContent || '').trim();
                // 有整列連結的列：提示改由 attachRowLink 掛在連結內的 span，td 本身不帶 title
                if (fullText && !href) td.title = fullText;
            }

            // 展開箭頭放在首欄（caretColumn 指定時放那一欄，例如前面另有勾選欄）最前面，作為「這列可展開」的視覺提示。
            // 以 flex 排版包裹箭頭與內容，確保箭頭與第一行內容同列、對齊頂端——
            // 內容是 block 元素（如 issueCell／issueGroupCell）時，箭頭原本會被擠成獨佔一行
            if (expandable && index === caretColumn) {
                const wrap = document.createElement('div');
                wrap.className = 'lf-row-expand-cell';

                const caret = document.createElement('span');
                caret.className = 'lf-row-caret';
                caret.appendChild(icon('chevron-down'));

                const body = document.createElement('div');
                body.className = 'lf-row-expand-cell__body';
                body.appendChild(contentNode);

                wrap.append(caret, body);
                td.appendChild(wrap);
            } else {
                td.appendChild(contentNode);
            }
            tr.appendChild(td);
        }
        if (href) attachRowLink(tr, appUrl(href));
        tbody.appendChild(tr);

        if (expandable) {
            const detailRow = document.createElement('tr');
            detailRow.className = 'lf-row-detail d-none';
            const cell = document.createElement('td');
            cell.colSpan = columns.length;
            const fold = document.createElement('div');
            fold.className = 'lf-row-detail__fold';
            const detailBody = document.createElement('div');
            detailBody.className = 'lf-row-detail__body';
            if (detail) detailBody.appendChild(detail);
            fold.appendChild(detailBody);
            cell.appendChild(fold);
            detailRow.appendChild(cell);
            tbody.appendChild(detailRow);

            let populated = !!detail;   // eager 版本一開始就已填好；lazy 版本首次展開才填
            const key = rowKey && expandedKeys ? rowKey(row) : null;
            tr.classList.add('lf-row-expandable');
            // 展開列同樣要鍵盤可達（體檢 H5），另外補 aria-expanded 讓螢幕閱讀器
            // 知道現在是展開還是收合——只有視覺上的箭頭對輔助技術等於沒有狀態
            tr.setAttribute('aria-expanded', 'false');
            let loading = null;   // 還在查的內容：收起再打開時照樣等它
            const awaitContent = result => {
                if (!result?.then) return;
                loading = result;
                const done = () => { loading = null; };
                result.then(done, done);
            };
            const setExpanded = (open, { instant = false, notify = false } = {}) => {
                tr.classList.toggle('lf-row-open', open);
                tr.setAttribute('aria-expanded', String(open));
                // 首次展開才呼叫 onRowExpand 填內容（之後展開/收合重用同一份 DOM）
                if (open && !populated && onRowExpand) {
                    populated = true;
                    awaitContent(onRowExpand(row, detailBody));
                }
                // 通知要在展開之前：第一次查失敗的內容在這裡重查，回傳的 Promise 一樣要等
                const toggled = notify ? onRowToggle?.(row, open, detailBody) : null;
                if (open) awaitContent(toggled);
                reveal(detailRow, open, { ready: loading, instant });
                if (key !== null) {
                    if (open) expandedKeys.add(key);
                    else expandedKeys.delete(key);
                }
            };
            // 使用者操作的展開／收合（點列、全部展開）：每次都通知 onRowToggle
            tr._lfSetExpanded = (open, { instant = false } = {}) => setExpanded(open, { instant, notify: true });
            // 等內容時列還藏著，開合只看 aria-expanded
            makeRowActivatable(tr, () => tr._lfSetExpanded(tr.getAttribute('aria-expanded') !== 'true'));
            // 重繪前已展開的列直接展開（不是使用者這一次的操作，不通知 onRowToggle）
            if (key !== null && expandedKeys.has(key)) setExpanded(true, { instant: true });
        }
    }
    table.appendChild(tbody);
    nameRowControls(tbody);

    if (Array.isArray(footer) && footer.length > 0) {
        const tfoot = document.createElement('tfoot');
        const footRow = document.createElement('tr');
        footRow.className = 'fw-semibold table-light';
        for (const cell of footer) {
            const td = document.createElement('td');
            td.appendChild(cell instanceof Node ? cell : document.createTextNode(cell === null || cell === undefined ? '' : String(cell)));
            footRow.appendChild(td);
        }
        tfoot.appendChild(footRow);
        table.appendChild(tfoot);
    }
    wrap.appendChild(table);

    container.replaceChildren(wrap);
    bindScrollAffordance(wrap);
}

/**
 * 鍵值表：兩欄（標籤／內容）的小表，外包 .lf-table-wrap，密度與 renderTable 一致（table-sm）。
 * rows: [{ label, value }]，value 可為字串或 Node（字串一律走 textContent）。
 * 另有兩種跨欄列供「結構化明細」使用：{ section: '標題' } 區段標題、{ text: '原文' } 整列原文。
 * options.mono：內容欄改用等寬字並保留換行（權限異動明細的異動前／後值）。
 * 回傳 wrap 節點，由呼叫端自行放進容器或 modal。
 */
export function buildKeyValueTable(rows, { mono = false } = {}) {
    const wrap = document.createElement('div');
    wrap.className = 'lf-table-wrap';

    const table = document.createElement('table');
    table.className = 'table table-sm mb-0 lf-kv-table';

    const tbody = document.createElement('tbody');
    for (const row of rows || []) {
        const tr = document.createElement('tr');
        if (row.section !== undefined) {
            tr.className = 'lf-kv-row--section';
            const th = document.createElement('th');
            th.colSpan = 2;
            th.className = 'lf-kv-section-header';
            th.textContent = row.section;
            tr.appendChild(th);
        } else if (row.text !== undefined) {
            tr.className = 'lf-kv-row--asis';
            const td = document.createElement('td');
            td.colSpan = 2;
            td.className = 'lf-kv-asis-cell';
            td.textContent = row.text;
            tr.appendChild(td);
        } else {
            tr.className = 'lf-kv-row--kv';
            const key = document.createElement('td');
            key.className = 'lf-kv-key small';
            key.textContent = row.label ?? '';

            const val = document.createElement('td');
            val.className = (mono ? 'lf-kv-val' : 'lf-kv-val lf-kv-val--plain') + ' small';
            const value = row.value;
            val.appendChild(value instanceof Node
                ? value
                : document.createTextNode(value === null || value === undefined ? '' : String(value)));
            tr.append(key, val);
        }
        tbody.appendChild(tr);
    }
    table.appendChild(tbody);
    wrap.appendChild(table);
    return wrap;
}

/**
 * 橫向捲動的可見提示（體檢 M2／W1）。
 *
 * `.lf-table-wrap` 早就有 `overflow-x: auto`（頁面本身不溢出 ✅），但**沒有任何視覺提示**——
 * 1024×768（遠端桌面、投影、舊筆電的常見解析度）下依問題視角的內容寬 1512px、
 * 可視寬僅 709px，右側的「處理概況／處理人／動作」整段在畫面外，
 * 第一次使用的人會直接認定「這個視角沒有指派功能」。
 *
 * 作法是右緣內陰影（樣式表）＋只給輔助技術的一句文字，捲到底自動消失。**一處改、全站表格受惠**。
 * 用 class 切換而不是直接改 style：視覺細節留在 CSS，這裡只負責狀態。
 */
function bindScrollAffordance(wrap) {
    // 視覺上是右緣陰影（樣式表）；輔助技術讀不到陰影，另放一句只給它們的文字，跟著可捲動狀態出現
    const srHint = document.createElement('span');
    srHint.className = 'visually-hidden';
    srHint.textContent = '表格可左右捲動';
    srHint.hidden = true;
    wrap.appendChild(srHint);

    const stickyAction = wrap.classList.contains('lf-table-wrap--sticky-action');
    const update = () => {
        // 可視寬度裝不下 16rem 的字時動作欄不固定在右邊（會蓋掉名稱與編號），改成往右捲才看到
        if (stickyAction && wrap.clientWidth) {
            const rem = parseFloat(window.getComputedStyle(document.documentElement).fontSize) || 16;
            wrap.classList.toggle('lf-table-wrap--sticky-action', wrap.clientWidth >= 16 * rem);
        }
        // 1px 容差：捲到底時 scrollLeft 可能因為小數寬度差一點點
        const more = wrap.scrollWidth - wrap.clientWidth - wrap.scrollLeft > 1;
        wrap.classList.toggle('lf-table-wrap--scrollable', more);
        srHint.hidden = !more;
    };

    wrap.addEventListener('scroll', update, { passive: true });

    // 容器寬度會隨側欄收合、字級切換、視窗縮放改變——只綁 window resize 抓不到前兩者
    if (window.ResizeObserver) {
        const observer = new ResizeObserver(update);
        observer.observe(wrap);
        // **表格本身也要觀察**：wrap 的寬度由版面決定，內容再寬它都不會變，
        // 只觀察 wrap 的話「內容變寬」這個真正的觸發條件永遠偵測不到
        // （欄位展開、字級切換、延遲載入的內容都屬於這一類）。
        const table = wrap.querySelector('table');
        if (table) observer.observe(table);
    } else {
        window.addEventListener('resize', update);
    }

    // 立即量一次，不等 requestAnimationFrame：呼叫端已經把 wrap 掛進 DOM，
    // 讀 scrollWidth 會強制重排，量到的就是最終值。
    // 原本用 rAF 是想「等佈局穩定」，但 rAF 在**非前景分頁**會被延後到分頁可見為止——
    // 使用者在背景分頁開啟頁面、切回來時提示不會出現（wrap 寬度沒變，
    // ResizeObserver 也不會再補一次），提示就這樣永久缺席。
    update();
}

/** 列內連結不能包住的互動元素（巢狀互動元素是無效 HTML）；僅供閱讀用的 tabindex 說明句不算 */
const ROW_INTERACTIVE_TAGS = new Set(['A', 'BUTTON', 'INPUT', 'SELECT', 'TEXTAREA', 'LABEL', 'SUMMARY']);

function hasInteractiveDescendant(node) {
    for (const child of node.children || []) {
        if (ROW_INTERACTIVE_TAGS.has(child.tagName)) return true;
        if (hasInteractiveDescendant(child)) return true;
    }
    return false;
}

/**
 * 整列導向：列內放一個真正的 `<a href>`，以延伸點擊區（stretched link）涵蓋整列。
 *
 * 為什麼不是 `role="button"` 的 <tr>：那會讓列失去表格列語意，也不能中鍵或 Ctrl 點擊開新分頁。
 * 為什麼不是把整列包成 <a>：<tr> 不能是 <a> 的子節點，列內本來就可能有自己的連結與按鈕。
 * 連結包在第一個沒有互動元素的儲存格內容外（可見文字即連結名稱）；每格都有互動元素時，
 * 在首格最前面放一個空連結並以首格文字當 aria-label。延伸區與列內互動元素的疊放見 components.css。
 */
function attachRowLink(tr, url) {
    tr.classList.add('lf-row-link');
    const cells = [...tr.children];
    const host = cells.find(td => !hasInteractiveDescendant(td));
    const anchor = document.createElement('a');
    anchor.className = 'lf-row-link__anchor';
    anchor.setAttribute('href', url);
    if (host) {
        anchor.append(...host.childNodes);
        host.appendChild(anchor);
    } else if (cells.length > 0) {
        anchor.setAttribute('aria-label', (cells[0].textContent || '').trim() || '開啟');
        cells[0].prepend(anchor);
    }
    for (const td of cells) attachTruncateTitle(td, url, td === host ? anchor : null);
}

/**
 * 整列連結的列裡，截斷欄的完整文字掛在格內一個帶 title 的 span 上，而不是 <td>：
 * 帶 title 的 <td> 不能抬到延伸點擊區之上（會把延伸區切成只剩一格），但 span 必須在 <a> 之內，
 * 點截斷文字才照樣是原生導向。連結所在格直接用主連結；其他格包一個次要連結
 * （同 href、不進 Tab 順序）。次要連結不設 aria-hidden：被搬進去的是儲存格的真實內容，藏起來螢幕閱讀器就讀不到這一格。
 * 格內有互動元素時不包（連結不能包住按鈕），title 留在 td——這時 td 不會被抬起，提示只在延伸區沒蓋住處出現；
 * 目前沒有表格同時有截斷欄與格內互動元素，新增時要另外處理。
 */
function attachTruncateTitle(td, url, hostAnchor) {
    if (!td.classList.contains('text-truncate')) return;
    const fullText = (td.textContent || '').trim();
    if (!fullText) return;
    if (!hostAnchor && hasInteractiveDescendant(td)) {
        td.title = fullText;
        return;
    }
    const span = document.createElement('span');
    span.title = fullText;
    if (hostAnchor) {
        span.append(...hostAnchor.childNodes);
        hostAnchor.appendChild(span);
        return;
    }
    const link = document.createElement('a');
    link.className = 'lf-row-link__text';
    link.setAttribute('href', url);
    link.setAttribute('tabindex', '-1');
    span.append(...td.childNodes);
    link.appendChild(span);
    td.appendChild(link);
}

/**
 * 讓可展開的列（<tr>）可用鍵盤操作（體檢 H5）。列內元素保有自己的行為（下面的 closest 判斷）。
 * 導向型的整列連結不走這裡，見 attachRowLink。
 *
 * Space 要 preventDefault：不擋的話瀏覽器會把它當成捲動頁面，使用者按下去畫面往下跳一屏。
 */
function makeRowActivatable(tr, activate) {
    tr.setAttribute('role', 'button');
    tr.setAttribute('tabindex', '0');

    tr.addEventListener('click', event => {
        // 讓列內的連結／按鈕／表單控制項保有自己的行為，只有點到空白處才觸發整列動作
        if (event.target.closest('a, button, input, select, textarea, label')) return;
        activate();
    });

    tr.addEventListener('keydown', event => {
        if (event.key !== 'Enter' && event.key !== ' ') return;
        if (event.target !== tr) return;   // 焦點在列內元素上時交給那個元素處理
        event.preventDefault();
        activate();
    });
}

function sortHeader(col, sort, onSort) {
    const active = sort && sort.key === col.sortKey;

    const btn = document.createElement('button');
    btn.type = 'button';
    btn.className = 'lf-th-sort' + (active ? ' lf-th-sort--active' : '');

    if (col.renderHeader) {
        // 說明圖示的 popover 靠 hover/focus，點它不該切換排序——攔在按鈕之前
        const custom = col.renderHeader();
        custom.addEventListener('click', e => {
            if (e.target.closest('.lf-help')) e.stopPropagation();
        });
        btn.appendChild(custom);
    } else {
        const text = document.createElement('span');
        text.textContent = col.title;
        btn.appendChild(text);
    }

    const caret = document.createElement('span');
    caret.className = 'lf-th-sort__caret';
    caret.classList.toggle('lf-th-sort__caret--desc', active && sort.dir === 'desc');
    caret.appendChild(icon('chevron-down'));
    btn.appendChild(caret);

    btn.addEventListener('click', () => {
        const nextDir = active ? (sort.dir === 'asc' ? 'desc' : 'asc') : (col.sortDefaultDir || 'asc');
        onSort(col.sortKey, nextDir);
    });

    return btn;
}

/**
 * 展開或收合容器內表格的所有可展開列（作用範圍：當前 DOM 中的表格列）。
 * @param {HTMLElement} container 包含表格的容器
 * @param {boolean} [expand] true 為展開，false 為收合；未指定時若有未展開列則全部展開，否則全部收合
 * @returns {boolean} 全部切換後的狀態（true＝已全部展開，false＝已全部收合）
 */
export function toggleAllTableDetails(container, expand) {
    if (!container) return false;
    const rows = container.querySelectorAll('tbody tr.lf-row-expandable');
    if (rows.length === 0) return false;

    const shouldExpand = expand !== undefined
        ? expand
        : Array.from(rows).some(r => r.getAttribute('aria-expanded') !== 'true');

    for (const tr of rows) {
        // 先切換顯示，下面就不會再加過渡：整頁幾百列一起動又慢又亂，直接到位
        const detailRow = tr.nextElementSibling;
        if (detailRow?.classList.contains('lf-row-detail')) detailRow.classList.toggle('d-none', !shouldExpand);
        // renderTable 建的列走它自己的切換（同步 expandedKeys、lazy 內容、onRowToggle）
        if (tr._lfSetExpanded) {
            if ((tr.getAttribute('aria-expanded') === 'true') !== shouldExpand) tr._lfSetExpanded(shouldExpand, { instant: true });
            continue;
        }
        if (!detailRow || !detailRow.classList.contains('lf-row-detail')) continue;
        tr.classList.toggle('lf-row-open', shouldExpand);
        tr.setAttribute('aria-expanded', String(shouldExpand));
    }
    return shouldExpand;
}


/**
 * 本地排序（表格清單頁：使用者、規則、告警抑制、執行監控單日明細／異常彙總）。
 * columns 需在要排序的欄位上提供 sortKey；比較值優先取 col.sortValue(row)，
 * 沒有則退回 row[col.key]（多數欄位 render() 回傳 DOM Node 無法直接比較，
 * 因此不拿 render 的結果當排序依據，需要排序的欄位務必補 sortValue 或有對應的 key）。
 * sort 為 null／key 對不到任何欄位時原樣回傳（不排序）。
 */
export function sortRows(rows, columns, sort) {
    if (!sort || !sort.key) return rows;
    const col = columns.find(c => c.sortKey === sort.key);
    if (!col) return rows;

    const valueOf = col.sortValue ?? (r => r[col.key]);
    const sorted = [...rows].sort((a, b) => {
        const va = valueOf(a);
        const vb = valueOf(b);
        if (va == null && vb == null) return 0;
        if (va == null) return -1;
        if (vb == null) return 1;
        // 兩邊都是字串走語系比較（中文順序、"9" 排在 "10" 前）；其餘（數字、日期物件）維持原比較
        if (typeof va === 'string' && typeof vb === 'string') return compareText(va, vb);
        if (va < vb) return -1;
        if (va > vb) return 1;
        return 0;
    });

    if (sort.dir === 'desc') sorted.reverse();
    return sorted;
}

/**
 * 篩選 chip 群組渲染（§5.0 D-0）：問題查詢／規則維護／主機／使用者頁共用同一套視覺與互動，
 * 取代各頁各自手排的裸 btn-group。multi=true 可複選（點擊只切換自己）；multi=false 為單選
 * （點擊會清掉群組內其他 active，適合「狀態」「排序方向」這類互斥篩選）。
 * onToggle(value, nowActive) 由呼叫端更新篩選狀態並重新查詢/重繪；本函式只管畫面與 class。
 */
export function renderChips(container, { items, attr, activeValues, multi = true, onToggle }) {
    container.replaceChildren();
    const active = new Set(activeValues ?? []);

    for (const item of items) {
        const btn = document.createElement('button');
        btn.type = 'button';
        btn.className = 'lf-chip';
        btn.dataset[attr] = item.value;
        if (active.has(item.value)) btn.classList.add('active');
        btn.setAttribute('aria-pressed', active.has(item.value) ? 'true' : 'false');
        if (item.ariaLabel) btn.setAttribute('aria-label', item.ariaLabel);
        if (item.disabled) btn.disabled = true;
        // 標籤限一行，截掉的部分靠提示看全文
        btn.title = item.title || item.label;

        const text = document.createElement('span');
        text.textContent = item.label;
        btn.appendChild(text);

        if (item.count !== undefined && item.count !== null) {
            const count = document.createElement('span');
            count.className = 'lf-chip__count';
            count.textContent = String(item.count);
            btn.appendChild(count);
        }

        btn.addEventListener('click', () => {
            if (!multi) {
                for (const other of container.querySelectorAll('.lf-chip')) {
                    other.classList.remove('active');
                    other.setAttribute('aria-pressed', 'false');
                }
                btn.classList.add('active');
                btn.setAttribute('aria-pressed', 'true');
                onToggle(item.value, true);
                return;
            }
            const nowActive = !btn.classList.contains('active');
            btn.classList.toggle('active', nowActive);
            btn.setAttribute('aria-pressed', nowActive ? 'true' : 'false');
            onToggle(item.value, nowActive);
        });

        container.appendChild(btn);
    }
}

/** 空狀態（§8.6-5）：不留白畫面，要說明「接下來該做什麼」 */
export function renderEmpty(container, { title, hint = '', icon: iconName = 'inbox', failed = false } = {}) {
    // 標題必填：全站規定空狀態要寫明「是什麼資料」為空（沒有篩選寫「尚無＿＿」、篩選後寫「沒有符合條件的＿＿」），
    // 不提供泛用預設值；漏給的呼叫端在主控台出聲，畫面退回不指名的說法
    if (!title) console.warn('renderEmpty：未提供 title，請寫明是什麼資料為空');
    const el = document.createElement('div');
    el.className = 'lf-empty';
    // 載入失敗的說明：重查時不當成舊內容留著（見 hasContentToKeep）
    if (failed) el.classList.add('lf-load-failed');

    if (iconName) {
        const iconWrap = document.createElement('div');
        iconWrap.className = 'lf-empty__icon';
        iconWrap.appendChild(icon(iconName));
        el.appendChild(iconWrap);
    }

    const titleEl = document.createElement('div');
    titleEl.className = 'lf-empty__title';
    titleEl.textContent = title || '目前沒有可顯示的項目';
    el.appendChild(titleEl);

    if (hint) {
        const hintEl = document.createElement('div');
        hintEl.textContent = hint;
        el.appendChild(hintEl);
    }

    container.replaceChildren(el);
    return el;   // 下一步的按鈕放進這一塊裡，才會和說明一起置中
}

/** 載入失敗與真正沒有資料分開呈現；重試保持在原位置，不丟失使用者所在的視角。 */
export function renderError(container, { message = '載入失敗，請再試一次。', onRetry } = {}) {
    const el = document.createElement('div');
    el.className = 'lf-error';
    el.classList.add('lf-load-failed');
    el.setAttribute('role', 'alert');

    const title = document.createElement('div');
    title.className = 'fw-semibold';
    title.textContent = message;
    el.appendChild(title);

    if (typeof onRetry === 'function') {
        const button = document.createElement('button');
        button.type = 'button';
        button.className = 'btn btn-sm btn-outline-danger mt-2';
        button.textContent = '重試';
        button.addEventListener('click', () => onRetry());
        el.appendChild(button);
    }

    container.replaceChildren(el);
}

/**
 * 頁面載入流程的失敗收斂（docs/archive/FEEDBACK-10-PLAN.md §4）。
 *
 * 骨架列（renderLoading）是「等一下就會有東西」的承諾，但各頁的 load()／init() 過去沒有
 * 頂層 catch：中間任何一支 API 失敗或前端例外拋出，流程就中斷在那裡，骨架列**永遠**留在
 * 畫面上——api.js 的錯誤 toast 幾秒後消失，使用者看到的就是「一直在載入」。
 * （實例：主機頁在全新環境沒有任何 Sentinel 時，fillSentinelOptions 寫一個不存在節點的
 * textContent 而丟 TypeError，整頁清單就此卡住。）
 *
 * 用法：把整段載入流程包起來，失敗時把骨架列換成可理解的失敗狀態。
 * containers 可給單一容器或容器陣列（一頁多塊骨架時全部一起收掉）。
 *
 * 失敗狀態附「重試」鈕（回饋第 45 輪 B7）：載入失敗的下一步過去只有「請重新整理頁面」，
 * 而整頁重載會丟掉使用者已經設好的篩選條件。重試只重跑同一段載入流程，先回到骨架狀態
 * 再跑——否則按下去畫面毫無變化，使用者無從判斷有沒有反應。
 *
 * page（詳情頁的整頁容器）：404 或 403 代表整頁沒有東西可看，整頁只留一塊說明與返回出口。
 * 原內容收進隱藏的容器而不是移除，晚到的請求寫得進去、畫面不會再出現；主要請求要帶 silent，
 * 404／403 才不會另跳提示，其他錯誤的提示由這裡補上。
 *
 * 失敗時第一個容器畫說明、其餘清空，清單以外的筆數與頁碼接在清單後面一起交進來。
 * 同一個容器已經有較新的載入時，較早那一次的失敗不畫也不清。
 */
export async function guardLoad(containers, fn, { backLink, page, frame } = {}) {
    const all = [containers].flat().filter(Boolean);
    const turn = {};
    // 記在容器節點上：同一頁的幾份清單各算各的
    for (const container of all) container.lfLoadTurn = turn;
    try {
        return await fn();
    } catch (error) {
        const current = all.filter(container => container.lfLoadTurn === turn);
        if (all.length > 0 && current.length === 0) return undefined;
        if (page) {
            if (error?.status === 404 || error?.status === 403) {
                renderPageUnavailable(page, error, backLink);
                console.error('[load]', error);
                return undefined;
            }
            if (typeof error?.status === 'number' && error.status !== 401) toast(error.message, 'danger');
        }
        // 404 與其他失敗要分開講（體檢 M1）：「請重新整理再試」對「這筆不存在」永遠不會成功，
        // 是誤導。後端一律回可直接顯示的中文（如「找不到這個使用者，可能已被刪除。」），
        // 過去被一視同仁的文案吞掉、只剩幾秒就消失的 toast。
        // 資料量超過上限（413）同理：重新整理不會好，顯示後端的白話說明（下一步寫在說明裡）；重試保留
        const notFound = error?.status === 404;
        const tooLarge = error?.status === 413;
        const state = notFound
            ? {
                title: '找不到資料',
                hint: error.message || '這筆資料可能已被刪除。',
                icon: 'exclamation-triangle'
            }
            : tooLarge ? {
                title: '無法完成',
                hint: error.message || '資料量超過系統可處理的範圍，請聯絡系統管理員。',
                icon: 'exclamation-triangle'
            }
            : {
                title: '載入失敗',
                hint: '請按重試；持續失敗請聯絡系統管理員。',
                icon: 'exclamation-triangle'
            };

        // 一次載入失敗只呈現一塊訊息（體檢 M1 後半）：三個區塊各喊一次「載入失敗」
        // 會讓人以為壞了三個地方，其餘容器清空即可。分在不同頁籤（data-panel）的容器同時只看得到一塊，
        // 每個頁籤各畫一塊，切過去才不會只剩空白
        const shownPanels = new Set();
        const showFailure = () => current.forEach(container => {
            const panel = container.closest('[data-panel]');
            if (shownPanels.has(panel)) {
                container.replaceChildren();
                return;
            }
            shownPanels.add(panel);
            const block = renderEmpty(container, { ...state, failed: true });
            if (notFound && backLink) block.appendChild(backLinkNode(backLink));
            // 404 不給重試鈕：這筆資料不存在，重試永遠不會成功，只會讓人按第二次才死心。
            // 逾時與一般失敗則相反——那多半是暫時的，重試是最合理的下一步。
            if (!notFound) block.appendChild(retryNode(current, fn, { backLink, page, frame }));
        });
        if (frame) swap(frame, showFailure);
        else showFailure();

        // 不吞掉：錯誤細節仍要進 console 供排查（api.js 已負責顯示給使用者看的 toast）
        console.error('[load]', error);
        return undefined;
    }
}

/** 整頁換成一塊「找不到／無法檢視」說明；沒有重試（再試也不會成功） */
function renderPageUnavailable(page, error, backLink) {
    const stash = document.createElement('div');
    stash.className = 'd-none';
    stash.append(...page.childNodes);
    const panel = document.createElement('div');
    renderEmpty(panel, {
        title: error.status === 404 ? '找不到資料' : '無法檢視',
        hint: error.message,
        icon: 'exclamation-triangle'
    });
    if (backLink) panel.appendChild(backLinkNode(backLink));
    page.replaceChildren(stash, panel);
}

/**
 * 可重試失敗狀態底下的「重試」鈕：按下先把所有容器換回骨架列（立即的視覺回饋），
 * 再重跑同一段載入流程——重跑一樣走 guardLoad，因此重試再失敗仍會得到可重試的狀態。
 */
function retryNode(containers, fn, options) {
    const wrap = document.createElement('div');
    wrap.className = 'mt-3';
    wrap.appendChild(button('重試', {
        icon: 'arrow-counterclockwise',
        onClick: () => {
            // span／nav 與標了 data-clear-only 的是清單外的筆數、頁碼與說明，不放骨架
            const retry = () => {
                containers.filter(container => !/^(SPAN|NAV)$/.test(container.tagName) && container.dataset.clearOnly === undefined)
                    .forEach(container => renderLoading(container));
                guardLoad(containers, fn, options);
            };
            // 有外框的地方：失敗說明換成載入中要在同一次量高度裡
            if (options.frame) swap(options.frame, retry);
            else retry();
        }
    }));
    return wrap;
}

/** 404 空狀態底下的「返回清單」出口——錯誤狀態一定要給得出下一步（優先序 8 Error Recovery） */
function backLinkNode({ href, text = '返回清單' }) {
    const wrap = document.createElement('div');
    wrap.className = 'mt-3';
    const link = document.createElement('a');
    link.className = 'btn btn-sm btn-outline-secondary';
    link.href = appUrl(href);
    link.textContent = text;
    wrap.appendChild(link);
    return wrap;
}

/**
 * 執行期讀取 CSS 變數（設計 token）：顏色只在樣式表定義一次，圖表與 style 直塗的地方
 * （吃不到 CSS class）一律走這裡，不再各自寫死色值。fallback 只在變數不存在時使用。
 */
export function cssVar(name, fallback = '') {
    const value = getComputedStyle(document.documentElement).getPropertyValue(name).trim();
    return value || fallback;
}

/**
 * 載入中的骨架列（§8.6-6）。空間立刻留好，骨架本身延遲出現：很快就回來的請求不閃一下。
 *
 * refresh：同一份清單換條件重查時由呼叫端指定，有舊內容就留著（頁面高度不塌）。換成另一台主機、另一個人
 * 不可指定——會把別人的資料留在畫面上。busy 是重查時要停用的範圍，會一起變的內容超出容器時才需要指定。
 */
export function renderLoading(container, rows = 4, { refresh = false, busy = container } = {}) {
    if (refresh && hasContentToKeep(container)) {
        holdWhileRefreshing(container, busy);
        return;
    }
    // 焦點所在的東西（例如「重試」）要被骨架換掉時，先記下來
    const heldFocus = !!container.contains?.(document.activeElement);
    const el = document.createElement('div');
    el.className = 'p-3 lf-loading';
    for (let i = 0; i < rows; i++) {
        const bar = document.createElement('div');
        bar.className = 'lf-skeleton mb-2';
        bar.style.setProperty('--lf-skeleton-width', `${70 + Math.random() * 30}%`);
        el.appendChild(bar);
    }
    container.replaceChildren(el);
    if (heldFocus) focusList(container);
    // 換上骨架以外的內容時淡入一次（樣式表的 .lf-enter 排除骨架本身）；沒有經過骨架的輪詢重畫不受影響
    fadeIn(container);
}

/**
 * 清單是否正在重查（舊內容停用、等新結果）。頁面自己發起的重畫（全選、批次改完、視窗縮放）這時不可動清單：
 * 內容一換停用就解除，使用者會操作到不符合新條件的舊清單。查詢回來的那一次畫不經過這個判定。
 */
export function isRefreshing(busy) {
    return !!busy?.classList.contains('lf-refreshing');
}

function hasContentToKeep(container) {
    const first = container.firstElementChild;
    return !!first && !first.classList.contains('lf-loading') && !first.classList.contains('lf-load-failed');
}

/**
 * 舊內容留在原位但滑鼠、鍵盤都不能按。解除寫在這裡、不由呼叫端負責：容器的內容一被換掉
 * （結果、空狀態、錯誤訊息都算）就解除，漏一處呼叫端那份清單就永遠不能按。
 */
function holdWhileRefreshing(container, busy) {
    // 連續重查只看著一次；較早的回應本來就不重畫，不會提早解除
    if (busy.classList.contains('lf-refreshing')) return;
    busy.classList.add('lf-refreshing');
    busy.setAttribute('aria-busy', 'true');
    busy.inert = true;
    new MutationObserver((_, watch) => {
        watch.disconnect();
        busy.classList.remove('lf-refreshing');
        busy.removeAttribute('aria-busy');
        busy.inert = false;
        fadeIn(container);
        catchLostFocus(busy);
    }).observe(container, { childList: true });
}

/** 重查後原本聚焦的元素（清單裡的按鈕、頁碼）已被換掉，焦點落在頁面最上層時放回清單，不必從頭 Tab */
function catchLostFocus(target) {
    const active = document.activeElement;
    const modal = active?.closest?.('.modal');
    // 焦點還在正要關掉的視窗裡：關完它才會掉，那時再看一次
    if (modal && modal.style.display !== 'none') {
        // 延後一拍：關窗的共用處理（layout.js，掛在 document）要先把焦點還給開啟者，還不回去才輪到清單
        modal.addEventListener('hidden.bs.modal', () => setTimeout(() => catchLostFocus(target)), { once: true });
        return;
    }
    if (active && active !== document.body && !modal) return;
    focusList(target);
}

function focusList(target) {
    target.tabIndex = -1;
    target.focus({ preventScroll: true });
}

/**
 * 區塊內等待指示（§8.6-6 的行內版，docs/archive/FEEDBACK-8-PLAN.md #1）：spinner＋文字，取代各頁
 * 過去各自手刻的純文字「載入中…」「掃描中…」——那些等待動作可能長達數十秒（NetIQ 掃描、
 * probe 執行中），純文字讓人分不清是卡住了還是真的在跑。
 *
 * 全站等待動畫的三種出口到此收斂完畢，不要再長出第四種寫法：
 *   - 整塊清單載入 → renderLoading（骨架列）
 *   - 按鈕忙碌 → withBusy（按鈕內文字換成 spinner＋「⋯中」）
 *   - 其餘區塊內等待（精靈步驟、輪詢中的狀態文字等）→ 這裡
 */
export function renderSpinner(container, text = '載入中…') {
    const el = document.createElement('div');
    el.className = 'lf-text-meta d-flex align-items-center gap-2 lf-fade-in';

    const spinner = document.createElement('span');
    spinner.className = 'spinner-border spinner-border-sm';
    spinner.setAttribute('role', 'status');
    spinner.setAttribute('aria-hidden', 'true');

    const label = document.createElement('span');
    label.textContent = text;

    el.append(spinner, label);
    container.replaceChildren(el);
}

/**
 * 更新既有 spinner 的文字（回饋第 45 輪 A4）：runs.js 的回填與 prtg-admin.js 的探測原本各
 * 自有一份逐行相同的實作。輪詢中只換文字節點、不重建 spinner，避免每次輪詢動畫從頭重置
 * 而閃爍；容器內還沒有 spinner 時（第一次）才走 renderSpinner 整塊重畫。
 */
export function setSpinnerText(container, text) {
    if (!container.querySelector('.spinner-border')) {
        renderSpinner(container, text);
        return;
    }
    const label = container.querySelector('span:last-child');
    if (label) label.textContent = text;
}

/**
 * 勾選清單（users.js/groups.js/hosts.js 原本各自手刻一份幾乎相同的 form-check 清單）：
 * items: [{ id, label, checked }]。id 屬性組成 `${container.id}-${item.id}`，
 * 供同一清單內 label 的 htmlFor 配對；清單為空時顯示 emptyHint 取代整份清單。
 *
 * options.filterable（選填，預設 false）：true 時在清單上方插入文字篩選框，
 * 並將勾選項目包在限高捲動容器內——篩選以隱藏方式（d-none）實作，
 * 不移除 DOM 節點，被篩掉的已勾選項目其 checked 狀態仍保留，
 * 呼叫端 querySelectorAll('input:checked') 依然讀得到。
 */
export function checkboxList(container, items, emptyHint, options) {
    container.replaceChildren();

    if (items.length === 0) {
        const hint = document.createElement('div');
        hint.className = 'lf-text-meta';
        hint.textContent = emptyHint;
        container.appendChild(hint);
        return;
    }

    const filterable = options?.filterable === true;

    // 篩選框（filterable 模式才插入）
    let filterInput = null;
    if (filterable) {
        filterInput = document.createElement('input');
        filterInput.type = 'search';   // 篩選不是資料：關閉視窗時不算「尚未儲存」
        filterInput.className = 'form-control form-control-sm mb-2';
        filterInput.placeholder = '輸入文字篩選…';
        filterInput.setAttribute('aria-label', '篩選清單');
        filterInput.autocomplete = 'off';
        container.appendChild(filterInput);
    }

    // filterable 模式下把勾選項目包在限高捲動容器；否則直接放進 container
    const listRoot = filterable ? document.createElement('div') : container;
    if (filterable) {
        listRoot.className = 'lf-checkbox-list-scroll';
        container.appendChild(listRoot);
    }

    // 無符合項目時的提示行（filterable 模式專用，初始隱藏）
    let noMatchHint = null;
    if (filterable) {
        noMatchHint = document.createElement('div');
        noMatchHint.className = 'lf-text-meta d-none';
        noMatchHint.textContent = '沒有符合的項目';
        listRoot.appendChild(noMatchHint);
    }

    for (const item of items) {
        const wrapper = document.createElement('div');
        wrapper.className = 'form-check';

        const input = document.createElement('input');
        input.className = 'form-check-input';
        input.type = 'checkbox';
        input.value = item.id;
        input.id = `${container.id}-${item.id}`;
        input.checked = item.checked;

        const label = document.createElement('label');
        label.className = 'form-check-label';
        label.htmlFor = input.id;
        label.textContent = item.label;

        wrapper.append(input, label);
        listRoot.appendChild(wrapper);
    }

    // 即時篩選：比對 label 文字，不分大小寫，以隱藏取代移除——勾選狀態不受影響
    if (filterable) {
        filterInput.addEventListener('input', () => {
            const keyword = filterInput.value.trim().toLowerCase();
            // listRoot 下所有 .form-check 即勾選項目列（noMatchHint 不是 .form-check，不會被選到）
            const rows = listRoot.querySelectorAll('.form-check');
            let visibleCount = 0;
            for (const row of rows) {
                const labelEl = row.querySelector('.form-check-label');
                const matches = !keyword || labelEl.textContent.toLowerCase().includes(keyword);
                row.classList.toggle('d-none', !matches);
                if (matches) visibleCount++;
            }
            noMatchHint.classList.toggle('d-none', visibleCount > 0);
        });
    }
}

/**
 * 可搜尋的使用者選單（docs/archive/FEEDBACK-9-PLAN.md §8）：文字框即時篩選＋原生 select。
 * 處理面板指派、跨主機批次指派共用同一份，不各寫一份。
 *
 * 篩選比對顯示名稱＋帳號（不分大小寫）；選項文字一律走 formatUserName()（§9 單一格式出口）。
 * 純前端過濾，使用者清單由呼叫端一次載入（不新增 API）。
 *
 * @param {Array} users `/api/admin/users` 的清單（含 userId/account/displayName/active）
 * @param {object} opts
 *   selectedId  預選的 userId（null＝不預選）
 *   includeNone 是否加「（未指派）」空選項（值＝''）
 *   noneLabel   空選項文字
 *   pinnedNames 置頂並標「（負責人）」的 displayName 集合（改派最常選負責人）
 *   onChange    select 值變更時回呼（帶新的 value 字串；篩選本身不觸發）
 * 選項物件若帶 badges（字串陣列），選項文字後以「・」接上；有帶 badges 的清單視為後端已排序，
 * 只做「負責人置頂」的穩定排序、不再依顯示名稱重排。不帶 badges 時行為不變。
 * @returns {{ element: HTMLElement, getValue: () => string, select: HTMLSelectElement }}
 */
export function searchableUserSelect(users, { selectedId = null, includeNone = false, noneLabel = '（未指派）', pinnedNames = [], onChange } = {}) {
    // input-group（回饋十四輪 UI-8）：搜尋框只是幫助篩選 select 選項的輔助工具，不是獨立的
    // 輸入功能，原本各自成行看起來像兩個平行欄位，容易讓人誤以為要分別填寫兩者。併成一行、
    // 搜尋框佔比縮小（flex-basis 40%）、select 佔滿剩餘寬度，一眼看出「主要選這裡、
    // 打字只是幫忙篩選」的主從關係——互動邏輯（renderOptions／currentValue）完全不變。
    const wrap = document.createElement('div');
    wrap.className = 'input-group input-group-sm';

    const search = document.createElement('input');
    search.type = 'search';
    search.className = 'form-control lf-flex-search';
    search.placeholder = '篩選…';
    search.setAttribute('aria-label', '篩選使用者');
    search.autocomplete = 'off';

    const select = document.createElement('select');
    select.className = 'form-select';
    select.setAttribute('aria-label', '使用者');

    const pinned = new Set(pinnedNames);
    const serverOrdered = users.some(u => Array.isArray(u.badges));
    const sorted = [...users].filter(u => u.active).sort((a, b) => {
        const ap = pinned.has(a.displayName) ? 0 : 1;
        const bp = pinned.has(b.displayName) ? 0 : 1;
        if (serverOrdered) return ap - bp;
        return ap - bp || compareText(a.displayName, b.displayName);
    });

    let currentValue = selectedId != null ? String(selectedId) : '';

    function optionLabel(user) {
        const base = formatUserName(user.displayName, user.account);
        const text = pinned.has(user.displayName) ? `${base}（負責人）` : base;
        return Array.isArray(user.badges) && user.badges.length > 0 ? `${text}・${user.badges.join('・')}` : text;
    }

    function renderOptions() {
        const f = search.value.trim().toLowerCase();
        select.replaceChildren();

        if (includeNone) {
            const none = document.createElement('option');
            none.value = '';
            none.textContent = noneLabel;
            select.appendChild(none);
        }

        for (const user of sorted) {
            const matches = !f || `${user.displayName} ${user.account}`.toLowerCase().includes(f);
            // 目前選中的人即使被篩掉也保留其選項——否則 select.value 會被靜默改成第一項，
            // 使用者一打字就意外「改派」給名單第一人
            if (!matches && String(user.userId) !== currentValue) continue;
            const opt = document.createElement('option');
            opt.value = String(user.userId);
            opt.textContent = optionLabel(user);
            select.appendChild(opt);
        }

        select.value = currentValue;
    }

    search.addEventListener('input', renderOptions);
    select.addEventListener('change', () => {
        currentValue = select.value;
        onChange?.(currentValue);
    });

    renderOptions();
    wrap.append(search, select);
    return { element: wrap, getValue: () => select.value, select };
}

/**
 * 手動派工人選（`POST /api/work-orders/candidates` 的回傳）轉成 searchableUserSelect 的選項。
 * 後端已排序，標記規則在這裡單點定義，三個派工入口共用。
 */
export function candidatesToUserOptions(candidates) {
    return (candidates || []).map(c => {
        const badges = [];
        if (c.recentlyResolvedSameIssue) badges.push('最近處理過');
        if (c.activeLoad > 0) badges.push(`待處理 ${c.todoLoad} 件`, `進行中 ${c.activeLoad} 件`);
        else badges.push('目前沒有進行中');
        if (c.hiddenHostCount > 0) badges.push(`看不到 ${c.hiddenHostCount} 台（將以交辦授與補上）`);
        if (c.hasEmail === false) badges.push('沒有 email');
        if (c.paused) badges.push('暫停接單');
        return { userId: c.userId, account: c.account, displayName: c.displayName, active: true, badges };
    });
}

/**
 * 主機伺服器端搜尋（唯一一份「debounce＋請求序號」）：打 `GET /api/admin/hosts`（該端點本來就是
 * 伺服器端分頁），只取回前 `pageSize`（預設 50）筆命中結果。搜尋式下拉與 PRTG 維護頁的勾選清單共用，
 * 慢回應不會蓋掉較新的結果（序號比對，丟棄過期回應）。
 *
 * @param {object} opts
 *   platform  'windows' | 'linux' | null（null＝不限作業系統，不帶 os 參數）
 *   status    /api/admin/hosts 的 status 篩選（例 'assignable'＝啟用且未合併），null＝不帶
 *   delay     輸入後等待毫秒數（debounce），預設 300
 *   pageSize  每次取回筆數，預設 50
 *   onResult  (result: PagedResult, keyword) => void，只在仍是最新請求時呼叫
 *   onError   (error) => void，同上
 * @returns {{ search: (keyword: string) => void, run: (keyword: string) => Promise<object|null>,
 *             setPlatform: (platform: string|null) => void, cancel: () => void }}
 * run 回傳該次結果；失敗或已被更新的請求取代時回傳 null。
 */
export function createHostSearcher({ platform = null, status = null, delay = 300, pageSize = 50, onResult, onError } = {}) {
    const seq = createSeqGuard();
    let timer = null;
    let currentPlatform = platform;

    async function run(keyword) {
        clearTimeout(timer);
        timer = null;
        const id = seq.next(); // 只採用「目前為止最新發出」的請求結果
        const params = new URLSearchParams({ query: keyword, pageSize: String(pageSize) });
        if (currentPlatform) params.set('os', currentPlatform);
        if (status) params.set('status', status);
        try {
            const result = await api.get(`/api/admin/hosts?${params.toString()}`, { silent: true });
            if (!seq.isCurrent(id)) return null; // 更新的請求已發出，這筆是過期回應，丟棄
            onResult?.(result, keyword);
            return result;
        } catch (error) {
            if (!seq.isCurrent(id)) return null;
            onError?.(error);
            return null;
        }
    }

    return {
        search(keyword) {
            clearTimeout(timer);
            timer = setTimeout(() => run(keyword), delay);
        },
        run,
        setPlatform(newPlatform) { currentPlatform = newPlatform; },
        cancel() {
            clearTimeout(timer);
            timer = null;
            seq.next(); // 讓在途請求變成過期
        }
    };
}

/**
 * 伺服器端搜尋型主機選取器（回饋十五輪 R2）：取代「一次拉單頁上限 200 筆」的做法——
 * 2000 台規模下這個上限讓 90% 的主機選不到，而且失敗方式是靜默的（下拉裡就是沒有那台）。
 * 與 {@link searchableUserSelect} 的差異是查詢方式：使用者清單通常不大，可以整批載入後
 * 純前端篩選；主機清單量級不同，改成輸入時 debounce 打 /api/admin/hosts（見 {@link createHostSearcher}），
 * 只取回前 50 筆命中結果。
 *
 * @param {object} opts
 *   platform     'windows' | 'linux'，對應 /api/admin/hosts 的 os 參數；null＝不限（預設 'windows'）
 *   selectedHost 預選主機（{ hostName, displayName, hostId } 或 null）
 *   onChange     select 值變更時回呼（帶新的值字串）
 *   valueField   選項值取哪個欄位：'hostName'（預設）或 'hostId'
 *   showIp       選項文字附 IP（預設 false）
 *   status       /api/admin/hosts 的 status 篩選（預設不帶）
 *   delay        debounce 毫秒數（預設 300）
 * @returns {{ element: HTMLElement, getValue: () => string, select: HTMLSelectElement, search: HTMLInputElement,
 *             reset: (platform: string, selectedHost?: object|null) => void }}
 */
export function searchableHostSelect({ platform = 'windows', selectedHost = null, onChange,
    valueField = 'hostName', showIp = false, status = null, delay = 300 } = {}) {
    const outer = document.createElement('div');

    const wrap = document.createElement('div');
    wrap.className = 'input-group input-group-sm';

    const search = document.createElement('input');
    search.type = 'search';
    search.className = 'form-control lf-flex-search';
    search.placeholder = '輸入主機名稱、顯示名稱或 IP 搜尋…';
    search.setAttribute('aria-label', '搜尋主機');
    search.autocomplete = 'off';

    const select = document.createElement('select');
    select.className = 'form-select';
    select.setAttribute('aria-label', '主機');

    const hint = document.createElement('div');
    hint.className = 'form-text';

    wrap.append(search, select);
    outer.append(wrap, hint);

    const keyOf = host => String(host[valueField] ?? '');
    let currentValue = selectedHost ? keyOf(selectedHost) : '';
    // 目前選中的主機——即使最新一次搜尋結果沒有它也保留這個選項，否則一打字就把
    // select.value 靜默改掉（同 searchableUserSelect 保留目前選中人的理由）
    let pinned = selectedHost;
    let lastShown = [];

    function optionLabel(host) {
        const name = host.displayName ? `${host.hostName}（${host.displayName}）` : host.hostName;
        return showIp && host.ipAddress ? `${name} (${host.ipAddress})` : name;
    }

    function renderOptions(hosts, total) {
        lastShown = pinned && !hosts.some(h => keyOf(h) === keyOf(pinned)) ? [pinned, ...hosts] : hosts;

        select.replaceChildren();
        const placeholder = document.createElement('option');
        placeholder.value = '';
        placeholder.textContent = '請選擇主機…';
        select.appendChild(placeholder);
        for (const host of lastShown) {
            const opt = document.createElement('option');
            opt.value = keyOf(host);
            opt.textContent = optionLabel(host);
            select.appendChild(opt);
        }
        select.value = currentValue;

        hint.textContent = total === 0 ? '查無符合的主機'
            : total > hosts.length ? `共 ${total} 台，輸入關鍵字縮小範圍` : `共 ${total} 台`;
    }

    const searcher = createHostSearcher({
        platform, status, delay,
        onResult: result => renderOptions(result.items, result.total),
        onError: () => { hint.textContent = '主機清單載入失敗，可稍後重試'; }
    });

    search.addEventListener('input', () => searcher.search(search.value.trim()));
    select.addEventListener('change', () => {
        currentValue = select.value;
        pinned = lastShown.find(h => keyOf(h) === currentValue) ?? null;
        onChange?.(currentValue);
    });

    searcher.run('');

    return {
        element: outer,
        getValue: () => select.value,
        select,
        search,
        // 平台切換時重置（Windows／Linux 規則各自的主機清單不同，見 rules.js 的抑制 modal）
        reset(newPlatform, newSelectedHost = null) {
            searcher.setPlatform(newPlatform);
            // 新清單回來前 getValue() 不能還是上一次選的主機
            select.value = '';
            currentValue = newSelectedHost ? keyOf(newSelectedHost) : '';
            pinned = newSelectedHost;
            search.value = '';
            searcher.run('');
        }
    };
}

/**
 * 標籤／數值對（host-detail.js/runs.js 的資訊格、handling-panel.js 的唯讀欄共用的最小單位）：
 * 回傳 [labelEl, valueEl]，由呼叫端自行決定外層容器（grid col、mb-3 區塊等各頁不同，不強求一致）。
 * labelClass 各頁沿用原本的樣式，value 一律 fw-semibold（三處原本就相同）。
 */
export function labelValue(label, value, { labelClass = 'text-muted' } = {}) {
    const labelEl = document.createElement('div');
    labelEl.className = labelClass;
    labelEl.textContent = label;

    const valueEl = document.createElement('div');
    valueEl.className = 'fw-semibold';
    valueEl.textContent = value;

    return [labelEl, valueEl];
}

/**
 * KPI 卡列（唯一出口）：分組、等高、限寬。各頁不得再自己用「col-6 col-lg-3 ＋ 單張卡」排 KPI（FrontendConsistencyUiTests 守門）。
 *
 * groups：`[{ title?, cards: [{ value, label, variant?, url?, onClick?, sub?, title? }] }]`
 * - sub：可見副標（字串或 Node）；title：完整說明（卡片 title 屬性，副標被截斷時用）。
 * - detail：副標下方的可見補充文字（字串，不截斷、可換行；例如未回報主機名單）。沒給就不產生節點，其他卡的結構與高度不變。
 * - 沒有卡的組不輸出；所有組都沒有卡時回傳空容器，由呼叫端決定要不要顯示。
 * - singleRow：各組排在同一排依卡數分寬、卡片撐滿（搭配 core/reveal.js 只顯示第一排的頁面用）。
 * - 每張卡一律有副標列（沒有副標時是空佔位，保留一行高度）——這是「同列等高」的結構前提，
 *   不能靠 min-height 補丁。有 url 的卡整張是 <a>（href 經 appUrl）；hover 只變陰影與邊框，不位移。
 * 外部字串一律 textContent，不當 HTML 解析。
 */
export function kpiStrip(groups, { singleRow = false } = {}) {
    const strip = document.createElement('div');
    strip.className = singleRow ? 'lf-kpi-strip lf-kpi-strip--row' : 'lf-kpi-strip';

    for (const group of groups ?? []) {
        const cards = (group?.cards ?? []).filter(Boolean);
        if (cards.length === 0) continue;

        const section = document.createElement('section');
        // 各組依卡片數比例分寬：以 class 帶卡數（CSS 的 --lf-kpi-count），不寫 inline style；上限 6 以上同一級
        section.className = `lf-kpi-group lf-kpi-group--n${Math.min(cards.length, 6)}`;

        if (group.title) {
            const titleEl = document.createElement('h2');
            titleEl.className = 'lf-kpi-group__title';
            titleEl.textContent = group.title;
            if (group.help) titleEl.appendChild(group.help);
            section.appendChild(titleEl);
        }

        const grid = document.createElement('div');
        grid.className = 'lf-kpi-grid';

        for (const card of cards) {
            const el = document.createElement(card.url ? 'a' : 'div');
            el.className = card.url ? 'lf-kpi-card lf-kpi-card--link' : 'lf-kpi-card';
            if (card.url) el.href = appUrl(card.url);
            // onClick：就地套用（不換頁）；仍保留 url 讓中鍵／新分頁可用，一般點擊攔下改走 onClick
            if (typeof card.onClick === 'function') {
                el.addEventListener('click', event => {
                    event.preventDefault();
                    card.onClick(event);
                });
            }
            const fullText = card.title || (typeof card.sub === 'string' ? card.sub : '');
            if (fullText) el.title = fullText;

            const valueEl = document.createElement('div');
            // 數字顏色走 KPI 自己的修飾類別（danger＝風險狀態紅、warning＝琥珀、secondary＝次要灰），不借 Bootstrap 的 text-* 工具類
            valueEl.className = card.variant ? `lf-stat__value lf-stat__value--${card.variant}` : 'lf-stat__value';
            valueEl.textContent = card.value;

            const labelEl = document.createElement('div');
            labelEl.className = 'lf-stat__label';
            labelEl.textContent = card.label;

            const subEl = document.createElement('div');
            subEl.className = 'lf-kpi-card__sub';
            if (card.sub !== undefined && card.sub !== null && card.sub !== '') {
                if (typeof card.sub === 'string') subEl.textContent = card.sub;
                else subEl.appendChild(card.sub);
            }

            el.append(valueEl, labelEl, subEl);
            if (typeof card.detail === 'string' && card.detail !== '') {
                const detailEl = document.createElement('div');
                detailEl.className = 'lf-kpi-card__detail lf-text-meta lf-break-anywhere';
                detailEl.textContent = card.detail;
                el.appendChild(detailEl);
            }
            grid.appendChild(el);
        }

        section.appendChild(grid);
        strip.appendChild(section);
    }

    return strip;
}

/**
 * 送出中的按鈕狀態：disable 防連點（§8.6-6）。寬度維持不變，旁邊的東西不會跟著跳：
 * 忙碌文字放不下時畫面上只留轉圈，文字仍在（報讀得到）。
 * 還原只換回自己放的忙碌內容：等待中別處已經改寫按鈕（視窗改開別的動作），寫什麼就留什麼。
 * holder：按鈕所在的視窗，等待中也可以關掉時才傳。停用的按鈕留不住焦點，掉到頁面上的話按 Esc 沒有反應，所以先放在視窗本身。
 */
export function withBusy(button, busyText, holder = null) {
    // 已在忙碌中再呼叫：不重複保存（否則保存到的是 spinner，還原後按鈕文字就不見了）
    if (button.dataset.lfBusy === '1') return () => {};
    button.dataset.lfBusy = '1';
    const hadFocus = document.activeElement === button;
    // 保存原本的子節點（含文字節點）而不是 innerHTML 字串：還原時放回同一批節點，不經 HTML 解析
    const original = Array.from(button.childNodes);
    button.disabled = true;
    if (hadFocus) holder?.focus({ preventScroll: true });
    let busy = null;
    if (busyText) {
        // DOM 組裝：busyText 走文字節點，不當 HTML 解析
        const spinner = document.createElement('span');
        spinner.className = 'spinner-border spinner-border-sm me-2';
        const label = document.createElement('span');
        label.textContent = busyText;
        const width = button.getBoundingClientRect?.().width;
        if (width) button.style.setProperty('--lf-busy-width', `${width}px`);
        button.replaceChildren(spinner, label);
        busy = spinner;
        if (width && button.getBoundingClientRect().width > width + 1) {
            spinner.classList.remove('me-2');
            label.className = 'visually-hidden';
        }
    }
    return () => {
        button.disabled = false;
        delete button.dataset.lfBusy;
        if (busy && Array.from(button.childNodes).includes(busy)) {
            button.replaceChildren(...original);
        }
        // 使用者沒有移到別處就把焦點還給它，否則在視窗裡按 Esc 沒有反應。
        // 只還焦點、不捲動：等待中往下讀的人不能被拉回按鈕那裡
        if (hadFocus && [document.body, holder].includes(document.activeElement)) button.focus({ preventScroll: true });
    };
}

/**
 * 讀多行文字欄位：一行一項，去空白行。元素不存在回空陣列。
 * 設定類頁面共用（白名單、objid 清單、指定主機清單都是這個形狀）。
 */
export function collectLines(id) {
    const el = document.getElementById(id);
    if (!el) return [];
    return el.value.split('\n').map(l => l.trim()).filter(l => l.length > 0);
}

/**
 * 讀數字欄位：空白或非數字回預設值。元素不存在也回預設值。
 * **空白要回預設值而不是 0**——`Number('')` 是 0，直接轉會把清空的 CPU 門檻存成 0。
 */
export function numberOr(id, fallback) {
    const raw = document.getElementById(id)?.value ?? '';
    if (raw.trim() === '') return fallback;
    const n = Number(raw);
    return Number.isFinite(n) ? n : fallback;
}

/** 設定類頁面的「最後更新」提示列（誰在何時改過）；el 不存在時略過 */
export function renderUpdatedAt(el, settings) {
    if (!el) return;
    if (!settings.updatedAt) {
        el.textContent = '尚未有人更新過（目前為系統預設值）。';
        return;
    }
    el.textContent = `最後更新：${formatDateTime(settings.updatedAt)}` +
        (settings.updatedByAccount ? `　更新者：${formatUserName(settings.updatedByDisplayName, settings.updatedByAccount)}` : '');
}

/**
 * 分析執行中提示：AI 對話／問答與批次分析共用同一個模型的序列請求佇列，執行中時回應會明顯變慢。
 * 面板顯示當下查一次，不輪詢；查詢失敗就隱藏提示。hintEl 不存在時略過。
 */
export async function loadRunHint(hintEl) {
    if (!hintEl) return;
    try {
        const activity = await api.get('/api/run-activity', { silent: true });
        hintEl.classList.toggle('d-none', !activity?.isRunning);
    } catch {
        hintEl.classList.add('d-none');
    }
}

/**
 * 確認後解除一條問題靜音（DELETE 同一個端點），回傳是否已解除。
 * 取消或失敗回 false（錯誤已由 api.js 顯示）；成功後的重整動作由呼叫的頁面自己接手。
 */
export async function confirmAndClearMute(rule) {
    // 恢復通知要不要寄取決於交辦單通知開關：依設定說明，不承諾不一定寄出的信
    const notifyText = mailNotifyText(await getDisplaySettings(),
        '進行中交辦單的處理人會在下一封交辦摘要收到恢復通知',
        '目前未啟用交辦單通知，進行中交辦單的處理人不會收到恢復通知，請自行告知');
    const confirmed = await confirmAction({
        title: '解除靜音',
        message: `解除後這個問題會立刻恢復告警與待辦；解除前的日子仍維持已有結論。${notifyText}；已代為結案的單不會重開。`,
        confirmText: '解除',
        confirmVariant: 'danger'
    });
    if (!confirmed) return false;

    try {
        await api.delete(`/api/admin/issue-owners/${encodeURIComponent(rule.sourceName)}/${rule.eventId}/mute`);
        toast('已解除靜音', 'success');
        return true;
    } catch {
        // 錯誤已由 api.js 顯示
        return false;
    }
}

/**
 * 清單頁「勾選列＋表頭全選＋選取列」的共用實作（伺服器端分頁、勾選跨頁保留）。
 *
 * - keyOf(item)：選取鍵；isSelectable(item)：該列能不能勾；getPageItems()：目前這一頁的列
 *   （全選與表頭三態只看本頁可勾選的列）。
 * - labels：{ row, all } 為列／表頭勾選框的 title；bar：{ barId, countId, unit } 為選取列與計數文字（「已選 N {unit}」）。
 *   bar.idleId（選用）：清單標題列上的選取列。它和平常那句說明（idleId）疊在同一格（cshtml 的 .lf-stack），
 *   勾選前後高度相同、表格不動；清單窄時收起的批次動作由選單項目 data-batch-for 代按原本那顆鈕。
 * - onSelectAll()：全選／取消全選後的重繪（頁面通常傳自己的 render）。
 * - onChange()：勾選集合有變（逐列、全選、清除）時呼叫，供頁面同步按鈕狀態（選用）。
 * 回傳的 selected 是 key → 列物件的 Map，由頁面持有並直接讀取（批次動作取 keys()／values()）；
 * 批次動作成功或篩選改變時用 clear() 清空（同步選取列與表頭狀態）。
 */
export function createPageSelection({ keyOf, isSelectable, getPageItems, labels, bar, onSelectAll, onChange }) {
    const selected = new Map();
    /** key → 畫面上那一列的勾選框：清除時就地取消打勾，不必整張表重畫 */
    const rowChecks = new Map();
    let headerCheckboxEl = null;

    if (bar.idleId) {
        document.getElementById(bar.barId)?.addEventListener('click', event => {
            const item = event.target.closest?.('[data-batch-for]');
            if (!item) return;
            // 開出的視窗關閉後焦點要回到看得到的地方：選單項目隨選單收起，先移到選單鈕
            item.closest('.dropdown')?.querySelector('[data-bs-toggle="dropdown"]')?.focus();
            document.getElementById(item.dataset.batchFor)?.click();
        });
    }

    function renderBar() {
        const barEl = document.getElementById(bar.barId);
        if (barEl) {
            reveal(barEl, selected.size > 0);
            if (bar.idleId) reveal(document.getElementById(bar.idleId), selected.size === 0);
            const countEl = document.getElementById(bar.countId);
            if (countEl) {
                countEl.setAttribute('aria-live', 'polite');
                countEl.textContent = `已選 ${selected.size} ${bar.unit}`;
            }
        }
        onChange?.();
    }

    /** 本頁可勾選列是否已全部勾選（checked）、部分勾選（indeterminate）——翻頁、篩選、逐列勾選後都要重新同步 */
    function sync() {
        if (!headerCheckboxEl) return;
        const selectable = getPageItems().filter(isSelectable);
        headerCheckboxEl.checked = selectable.length > 0 && selectable.every(item => selected.has(keyOf(item)));
        headerCheckboxEl.indeterminate = !headerCheckboxEl.checked && selectable.some(item => selected.has(keyOf(item)));
    }

    function rowCheckboxCell(item) {
        if (!isSelectable(item)) return document.createTextNode('');

        const check = document.createElement('input');
        check.type = 'checkbox';
        check.className = 'form-check-input';
        check.checked = selected.has(keyOf(item));
        check.title = labels.row;
        rowChecks.set(keyOf(item), check);

        check.addEventListener('click', event => event.stopPropagation());
        check.addEventListener('change', () => {
            if (check.checked) selected.set(keyOf(item), item);
            else selected.delete(keyOf(item));
            renderBar();
            sync();
        });

        return check;
    }

    /** 表頭全選：只作用在目前這一頁可勾選的列（伺服器端分頁下沒有「全部」的概念） */
    function selectAllHeaderCheckbox() {
        const check = document.createElement('input');
        check.type = 'checkbox';
        check.className = 'form-check-input';
        check.title = labels.all;

        check.addEventListener('click', event => event.stopPropagation());
        check.addEventListener('change', () => {
            const selectable = getPageItems().filter(isSelectable);
            if (check.checked) {
                for (const item of selectable) selected.set(keyOf(item), item);
            } else {
                for (const item of selectable) selected.delete(keyOf(item));
            }
            renderBar();
            if (onSelectAll) onSelectAll();
        });

        headerCheckboxEl = check;
        sync();
        return check;
    }

    function clear() {
        // 按「清除選取」後那顆鈕跟著收起，焦點交給全選框；篩選改變時的清除焦點在別處，不搶
        const inBar = !!document.getElementById(bar.barId)?.contains?.(document.activeElement);
        for (const key of selected.keys()) {
            const check = rowChecks.get(key);
            if (check) check.checked = false;
        }
        selected.clear();
        renderBar();
        sync();
        if (inBar) headerCheckboxEl?.focus();
    }

    return { selected, rowCheckboxCell, selectAllHeaderCheckbox, sync, renderBar, clear };
}

/** 長文字收合的字數門檻：超過才收合並出現「全文」切換鈕。 */
const COLLAPSE_LIMIT = 300;

// 純文字收合元件的列印處理：全站只掛一組 beforeprint／afterprint 監聽。
// 每個元件各掛一組的話，清單每次重繪都會留下一組指向已卸下節點的監聽，越積越多。
const printableCollapsibles = new Set();
let collapsiblePrintHooked = false;

// 登記前先清理：曾接上文件、後來被卸下的節點（清單重繪）才刪；從未接上的新元件不刪（呼叫端是先建立再接上）
function prunePrintableCollapsibles() {
    for (const item of printableCollapsibles) {
        if (item.container.isConnected === true) item.seen = true;
        else if (item.container.isConnected === false && item.seen) printableCollapsibles.delete(item);
    }
}

function hookCollapsiblePrint() {
    if (collapsiblePrintHooked || typeof window === 'undefined' || !window.addEventListener) return;
    collapsiblePrintHooked = true;
    const each = fn => {
        for (const item of printableCollapsibles) {
            if (item.container.isConnected === false) { printableCollapsibles.delete(item); continue; }
            fn(item);
        }
    };
    window.addEventListener('beforeprint', () => each(item => item.beforePrint()));
    window.addEventListener('afterprint', () => each(item => item.afterPrint()));
}

/**
 * 長文字收合（共用元件）：傳入「已填好內容」的容器，回傳要放進 DOM 的元素。
 * 判準只看字數（textContent.length > limit），不量測版面，所以容器還沒接上文件、
 * 或藏在 d-none 區塊裡也一樣判得準。
 * - 純文字模式（容器沒有子元素）：收合時只留前 limit 字內最後一個分隔符之前的內容加「…」，
 *   展開時寫回全文。
 * - 區塊模式（容器有子元素，如 markdown 渲染結果）：不動內容，以 CSS 高度＋漸層遮罩收合
 *   （.lf-collapsible--clamped）。
 * 列印時一律看得到全文：區塊模式由 @media print 解除，純文字模式在 beforeprint 寫回全文。
 * 切換鈕是共用的 disclosure（標籤「全文」、箭頭與 aria-expanded 表達狀態，click 已 stopPropagation，
 * 放在可點擊展開的表格列裡不會連帶觸發列展開）。
 */
export function collapsibleText(container, { limit = COLLAPSE_LIMIT } = {}) {
    const fullText = container.textContent || '';
    const total = fullText.length;
    if (total <= limit) return container;

    if (!container.id) container.id = `lf-collapsible-${Math.random().toString(36).slice(2, 10)}`;

    const blockMode = container.children && container.children.length > 0;
    const clampedClass = 'lf-collapsible--clamped';

    let shortText = '';
    if (!blockMode) {
        let head = fullText.slice(0, limit);
        // 切點落在代理對（emoji 等）的前半後面時往前退一格，不留孤立的半個字
        const lastCode = head.charCodeAt(head.length - 1);
        if (lastCode >= 0xD800 && lastCode <= 0xDBFF) head = head.slice(0, -1);
        let cut = -1;
        for (const sep of [' ', '\n', '\r', '\t', '、', '；', ';', ',', '，', '。']) {
            cut = Math.max(cut, head.lastIndexOf(sep));
        }
        // 最後一個分隔符太靠前（不到 limit 的一半）就不採用，直接在 limit 截斷，避免只剩開頭幾個字
        shortText = `${cut > 0 && cut >= limit / 2 ? head.slice(0, cut) : head}…`;
    }

    const wrap = document.createElement('div');
    wrap.className = 'lf-collapsible';

    let collapsed = true;
    const apply = () => {
        if (blockMode) {
            if (collapsed) container.classList.add(clampedClass);
            else container.classList.remove(clampedClass);
        } else {
            container.textContent = collapsed ? shortText : fullText;
        }
    };
    apply();

    const toggle = disclosure('全文', container, {
        manageTarget: false,
        className: 'lf-collapsible__toggle',
        onToggle: expanded => { collapsed = !expanded; apply(); }
    });
    toggle.title = `全文共 ${total} 字`;

    // 純文字模式的列印：收合中的文字在列印前寫回全文、列印後還原（監聽由 hookCollapsiblePrint 統一掛）
    if (!blockMode) {
        prunePrintableCollapsibles();
        printableCollapsibles.add({
            container,
            seen: false,
            beforePrint: () => { if (collapsed) container.textContent = fullText; },
            afterPrint: () => { if (collapsed) container.textContent = shortText; }
        });
        hookCollapsiblePrint();
    }

    wrap.append(container, toggle);
    return wrap;
}
