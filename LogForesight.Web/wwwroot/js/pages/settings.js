/**
 * 全站設定（「系統管理 > 設定」頁）：未處理計算等級、AI 服務、資料保留天數。
 * 單一表單、單一 PUT，三個卡片對應同一份 SystemSettingsDto。
 */

import { api, getCurrentUser } from '../core/api.js';
import { adBaseDn, bindSmtpPortHint, clearPrefill, isUnseenPrefill, prefill, siteUrlSuggestion, syncSecretClear } from '../core/form-assist.js';
import { renderAlertToolsTable } from '../core/alert-tools-table.js';
import {
    toast, withBusy, trackUnsaved, bindTabs, showTab, icon, confirmAction, renderTable, collectLines,
    guardLoad, renderSpinner, renderEmpty, renderError, renderUpdatedAt, button as uiButton
} from '../core/ui.js';
import { statusNote } from '../core/elements.js';
import {
    formatDate, formatDateTime, formatNumber, formatUserName, severityName, SEVERITY_ORDER,
    prtgFreshnessLabel, statusBadge, toLocalDateString
} from '../core/format.js';
import { appUrl } from '../core/paths.js';
import { alignBrandSubtitles } from '../core/brand-align.js';
import { readNumberField } from '../core/number-field.js';
import { setFieldError, clearFieldError } from '../core/field-errors.js';
import { loadGuardFields, collectGuardPayload, bindGuardPreview } from './prtg-guard.js';

// 外觀／品牌（docs/archive/FEEDBACK-10-PLAN.md §1）：目前選定的圖示 data URI。
// 不放在表單欄位裡——<input type="file"> 的值無法用程式設定，載入既有圖示時填不回去
let brandIconDataUri = '';

/** 與後端 SystemSettingsService.BrandIconMaxKb 同一個門檻（前端先擋是體驗，後端才是防線） */
const BRAND_ICON_MAX_KB = 64;

/** 「還原預設外觀」填回的副標——與 Core 的 SystemSettings.BrandSubtitle 出廠值一致 */
const BRAND_DEFAULT_SUBTITLE = '事件日誌預警';

/** 雲端 AI 提供者的資料外送申報文字：provider 提示與切換確認框共用同一句 */
const CLOUD_AI_DECLARATION = '分析時最多 500 則原始 log 訊息（可能含帳號名稱、來源 IP）會傳送至第三方服務。';

// 未儲存提醒（docs/archive/HISTORY.md #2）：MPA 站台離開頁面前用瀏覽器原生確認攔一次。
// AD 測試帳密／測試連線按鈕不算「設定內容」——測完即丟，不該觸發離開提醒
let unsaved = null;

/**
 * 儲存列的結果訊息（statusNote）：驗證擋下、儲存成功、欄位填回預設等整頁層級的回饋都顯示在
 * 常駐畫面下方的儲存列旁，不論目前在哪個頁籤都看得到；text 為 null 時清除。
 * error 型帶 role="alert"，其餘 role="status"。
 */
let saveNoteType = null;

function showSaveNote(type, text) {
    const host = document.getElementById('settings-save-status');
    if (!host) return;
    saveNoteType = type && text ? type : null;
    host.replaceChildren(...(saveNoteType ? [statusNote(type, text)] : []));
}

// 「已儲存設定」與驗證擋下的訊息只對當下的表單成立：之後再改任何欄位就清掉。
// 「已選擇圖示…」這類 info 是「按儲存才生效」的待辦提醒，留到儲存為止；選圖檔本身的事件不算修改。
document.getElementById('settings-form')?.addEventListener('input', event => {
    if (event.target?.type === 'file') return;
    if (saveNoteType === 'success' || saveNoteType === 'warning') showSaveNote(null);
});

// 兩段式（docs/archive/HISTORY.md #5，2026-07-27 簡化自三段式）：
// 過濾機制已收斂到後端 RecordRepository 單一咽喉點，SiteHidden 對全站一致生效，沒有例外頁。
// 回饋十三輪新增項3：DefaultHidden 模式下儀表板／報表的「風險類型」卡片改為例外中的例外——
// 那兩張卡片沒有像風險日詳情頁一樣的手動展開入口，繼續套用「不過濾」會讓使用者以為
// 取消勾選沒有生效（尤其「其他」類別本來就是低嚴重度雜訊大宗，最容易被注意到）。
const DISPLAY_MODES = [
    {
        value: 'DefaultHidden', label: '預設隱藏，仍可手動開啟',
        hint: '風險日詳情頁預設只顯示勾選層級，未勾選層級的篩選鈕仍在，使用者可自行點開檢視；' +
            '問題查詢頁的下鑽與詢問 AI 下拉同樣不受影響（仍計入全部層級）。' +
            '但儀表板／報表的「風險類型」卡片沒有手動展開的入口，一律只計入上方勾選的嚴重度。'
    },
    {
        value: 'SiteHidden', label: '全站隱藏',
        hint: '未勾選層級的問題在全站一律不計入、不顯示：風險日詳情、詢問 AI 下拉、儀表板風險類型卡、' +
            '報表統計、問題查詢頁的下鑽全部同一套過濾，沒有例外頁。'
    }
];

// 日風險等級（docs/archive/FEEDBACK-3-PLAN.md #8）：中文順序對齊後端 RiskLevels.All（高/中/低，重到輕）
const DAY_RISK_LEVELS = ['高', '中', '低'];

let current = null;
let currentUser = null;   // 收件人帶入登入者 email 用

/**
 * 載入指示掛在「最後更新」那行（回饋第 45 輪 B7）：本頁是一整片表單，不能拿骨架列
 * 把表單節點換掉（renderLoading 會 replaceChildren，表單連同已綁的事件都會消失），
 * 因此用行內 spinner；失敗時同一個容器換成可重試的失敗狀態。
 */
async function load() {
    const statusEl = document.getElementById('settings-updated');
    renderSpinner(statusEl, '載入設定中…');
    await guardLoad(statusEl, loadSettings);
}

async function loadSettings() {
    [current, currentUser] = await Promise.all([api.get('/api/admin/settings'), getCurrentUser()]);
    applySettings(current);
    loadBackfillStatus();   // 獨立打，失敗靜默、不阻塞其餘欄位（見函式註解）
    loadAiUsage();          // 獨立打，失敗靜默（見函式註解）
    loadDispatchPoolWarning(); // 獨立打，失敗靜默
}

/**
 * 整頁套用設定：所有頁籤的欄位一次重繪。載入與存檔成功後都走這一支——
 * 存檔後只重繪部分頁籤會讓沒重繪的頁籤停在送出前的輸入（例如資料保留、資源守門）。
 */
function applySettings(settings) {
    renderSeverityChecks(settings.unhandledSeverities);
    renderDisplayModeButtons(settings.severityDisplayMode);
    renderDayRiskLevelChecks(settings.visibleDayRiskLevels);
    document.getElementById('default-note-phrases').value = (settings.defaultNotePhrases ?? []).join('\n');
    renderAiFields(settings);
    renderAdFields(settings);
    renderAnalysisFields(settings);
    renderRetentionFields(settings);
    renderMailFields(settings);
    renderBrandFields(settings);
    loadGuardFields(settings);
    renderUpdatedAt(document.getElementById('settings-updated'), settings);
    prefillDerivedDefaults();
}

/** 會被系統帶入的欄位要送出的值：沒改過的帶入值只在使用者看得到它時才送，否則送已存值 */
function collectPrefillableFields() {
    const pick = (id, stored, read) => {
        const input = document.getElementById(id);
        return isUnseenPrefill(input) ? stored : read(input);
    };
    return {
        siteBaseUrl: pick('site-base-url', current?.siteBaseUrl ?? '', input => input.value.trim()),
        mailRecipients: pick('mail-recipients', current?.mailRecipients ?? [], () => collectMailRecipients()),
        adSearchBase: pick('ad-search-base', current?.adSearchBase ?? '', input => input.value.trim())
    };
}

/** 整頁套用已存值之後，替沒存過的欄位帶入系統推得出的值 */
function prefillDerivedDefaults() {
    for (const [id, value] of [['site-base-url', siteUrlSuggestion()], ['mail-recipients', currentUser?.email]]) {
        const input = document.getElementById(id);
        clearPrefill(input);
        prefill(input, value);
    }
    // 查詢基準 DN 只在使用者輸入 AD 伺服器時推算（既有站台刻意留空＝查整個網域，不能開頁就改）
    clearPrefill(document.getElementById('ad-search-base'));
}

// 按鈕反白樣式沿用風險日詳情頁的嚴重度篩選鈕（record-detail.js renderSeverityFilter），
// 全站「選擇嚴重度層級」的操作語彙一致
function renderSeverityChecks(selected) {
    const container = document.getElementById('severity-checks');
    container.replaceChildren();

    const selectedSet = new Set(selected);
    for (const severity of SEVERITY_ORDER) {
        // uiButton 預設 type=button：按鈕在 <form> 內，不加會被當成 submit 誤觸儲存
        const btn = uiButton('', { variant: 'outline-secondary', size: null });
        if (selectedSet.has(severity)) btn.classList.add('active');
        btn.setAttribute('aria-pressed', String(selectedSet.has(severity)));
        btn.dataset.severity = severity;
        btn.textContent = severityName(severity);
        btn.addEventListener('click', () => {
            const active = btn.classList.toggle('active');
            btn.setAttribute('aria-pressed', String(active));
        });
        container.appendChild(btn);
    }
}

// 單選（非多選）：點擊即切到該模式，同組其餘按鈕自動取消 active
function renderDisplayModeButtons(selectedMode) {
    const container = document.getElementById('severity-display-mode');
    const hintEl = document.getElementById('severity-display-mode-hint');
    container.replaceChildren();

    const updateHint = mode => {
        hintEl.textContent = DISPLAY_MODES.find(m => m.value === mode)?.hint ?? '';
    };

    for (const mode of DISPLAY_MODES) {
        const btn = uiButton('', { variant: 'outline-secondary', size: null });
        if (mode.value === selectedMode) btn.classList.add('active');
        // aria-pressed：讀屏念得出目前選哪個，也讓它套上全站分段控制的外觀（DESIGN-SYSTEM §8.3）
        btn.setAttribute('aria-pressed', String(mode.value === selectedMode));
        btn.dataset.mode = mode.value;
        btn.textContent = mode.label;
        btn.addEventListener('click', () => {
            container.querySelectorAll('button').forEach(b => {
                b.classList.remove('active');
                b.setAttribute('aria-pressed', 'false');
            });
            btn.classList.add('active');
            btn.setAttribute('aria-pressed', 'true');
            updateHint(mode.value);
        });
        container.appendChild(btn);
    }
    updateHint(selectedMode);
}

function collectDisplayMode() {
    return document.querySelector('#severity-display-mode button.active')?.dataset.mode ?? 'DefaultHidden';
}

/**
 * 日風險等級顯示（docs/archive/FEEDBACK-3-PLAN.md #8）：與上方的問題嚴重度是不同的兩套層級，
 * 按鈕視覺沿用同一套語彙（severity-checks 的樣式），但「高」鎖定為恆選——
 * 全部隱藏會讓儀表板永遠空白，這裡直接用 disabled 擋掉互動，而不是等送出時才報錯。
 */
function renderDayRiskLevelChecks(selected) {
    const container = document.getElementById('day-risk-level-checks');
    container.replaceChildren();

    const selectedSet = new Set(selected);
    for (const level of DAY_RISK_LEVELS) {
        const locked = level === '高';
        const btn = uiButton('', { variant: 'outline-secondary', size: null });
        if (selectedSet.has(level) || locked) btn.classList.add('active');
        btn.setAttribute('aria-pressed', String(selectedSet.has(level) || locked));
        btn.dataset.riskLevel = level;
        btn.textContent = level;

        if (locked) {
            btn.disabled = true;
            btn.title = '「高風險日」為必要顯示項目，無法取消勾選';
        } else {
            btn.addEventListener('click', () => {
                const active = btn.classList.toggle('active');
                btn.setAttribute('aria-pressed', String(active));
            });
        }
        container.appendChild(btn);
    }
}

function collectDayRiskLevels() {
    return [...document.querySelectorAll('#day-risk-level-checks button.active')]
        .map(btn => btn.dataset.riskLevel);
}

/** 已設定金鑰／密碼時，欄位 placeholder 才講「留空＝沿用」；尚未設定就只標選填（狀態句不再重複這件事） */
const KEEP_EXISTING_PLACEHOLDER = '留空＝沿用既有';

/** 設定常駐說明；沒有內容時整個容器隱藏，避免留下空的 form-text */
function setHint(el, text) {
    if (!el) return;
    el.textContent = text;
    el.classList.toggle('d-none', !text);
}

function updateAiProviderFields(provider, hasApiKey = Boolean(current?.aiHasApiKey)) {
    const baseUrlWrap = document.getElementById('ai-base-url-wrap');
    const baseUrlLabel = document.getElementById('ai-base-url-label');
    const baseUrlInput = document.getElementById('ai-base-url');
    const baseUrlHint = document.getElementById('ai-base-url-hint');
    const modelWrap = document.getElementById('ai-model-wrap');
    const modelLabel = document.getElementById('ai-model-label');
    const modelInput = document.getElementById('ai-model');
    const azureDepWrap = document.getElementById('ai-azure-deployment-wrap');
    const azureVerWrap = document.getElementById('ai-azure-api-version-wrap');
    const apiKeyLabel = document.getElementById('ai-api-key-label');
    const providerHint = document.getElementById('ai-provider-hint');

    if (provider === 'OpenAi') {
        setHint(providerHint, CLOUD_AI_DECLARATION);
        baseUrlWrap.classList.remove('d-none');
        baseUrlLabel.textContent = 'API 位址（選填）';
        baseUrlInput.placeholder = 'https://api.openai.com';
        setHint(baseUrlHint, '留空使用官方端點，要走 proxy 才填。');
        modelWrap.classList.remove('d-none');
        modelLabel.textContent = '模型名稱（必填）';
        modelInput.placeholder = '例如 gpt-4o、gpt-4o-mini';
        azureDepWrap.classList.add('d-none');
        azureVerWrap.classList.add('d-none');
        if (apiKeyLabel) apiKeyLabel.textContent = 'API 金鑰（必填）';
    } else if (provider === 'AzureOpenAi') {
        setHint(providerHint, CLOUD_AI_DECLARATION);
        baseUrlWrap.classList.remove('d-none');
        baseUrlLabel.textContent = '端點位址（Endpoint，必填）';
        baseUrlInput.placeholder = 'https://your-resource.openai.azure.com/';
        setHint(baseUrlHint, '');
        modelWrap.classList.add('d-none');
        azureDepWrap.classList.remove('d-none');
        azureVerWrap.classList.remove('d-none');
        if (apiKeyLabel) apiKeyLabel.textContent = 'API 金鑰（必填）';
    } else {
        setHint(providerHint, '');
        baseUrlWrap.classList.remove('d-none');
        baseUrlLabel.textContent = 'API 位址';
        baseUrlInput.placeholder = '例如 http://localhost:8080';
        setHint(baseUrlHint, '留空會停用 AI 分析與加值功能。');
        modelWrap.classList.remove('d-none');
        modelLabel.textContent = '模型名稱';
        modelInput.placeholder = 'local-model';
        azureDepWrap.classList.add('d-none');
        azureVerWrap.classList.add('d-none');
        if (apiKeyLabel) apiKeyLabel.textContent = 'API 金鑰（選填）';
    }

    const apiKeyInput = document.getElementById('ai-api-key');
    if (apiKeyInput) {
        apiKeyInput.placeholder = hasApiKey ? KEEP_EXISTING_PLACEHOLDER : (provider === 'Local' ? '選填' : '');
    }
}

/** 最近一次 GET /api/admin/settings/ai-usage 的回傳值；用於估費計算 */
let aiUsageData = null;

/**
 * 估算金額的唯一計算點（規格限制：反方向禁止複製，只能有一份）。
 * 依累計 promptTokens × inputPrice + completionTokens × outputPrice 計算，
 * 並即時更新 #ai-usage-cost 顯示。
 * 兩個單價都是 0（或空）時顯示「未設定單價」。
 * 此函式同時作為 input 事件處理器（單價欄位改動時即時觸發）。
 */
function calcAndRenderCost() {
    const costEl = document.getElementById('ai-usage-cost');
    if (!costEl) return;

    const inputPrice = Number(document.getElementById('ai-input-price')?.value) || 0;
    const outputPrice = Number(document.getElementById('ai-output-price')?.value) || 0;

    if (inputPrice === 0 && outputPrice === 0) {
        costEl.textContent = '未設定單價';
        return;
    }

    if (!aiUsageData) {
        costEl.textContent = '—';
        return;
    }

    const promptTokens = aiUsageData.total?.promptTokens ?? 0;
    const completionTokens = aiUsageData.total?.completionTokens ?? 0;

    // 金額＝(promptTokens × inputPrice + completionTokens × outputPrice) ÷ 1,000,000
    const cost = (promptTokens * inputPrice + completionTokens * outputPrice) / 1_000_000;
    // 小數位視金額大小而定：小於 1 顯示 4 位，其餘顯示 2 位
    const formatted = cost < 1 ? cost.toFixed(4) : cost.toFixed(2);
    costEl.textContent = formatted;
}

/**
 * 將 AiUsageDto 資料渲染至 AI 頁籤的用量統計區。
 * 同時更新模組狀態 aiUsageData 以供 calcAndRenderCost 使用。
 */
function renderAiUsage(usage) {
    aiUsageData = usage;

    // 今日消耗
    const todayEl = document.getElementById('ai-usage-today-tokens');
    if (todayEl) {
        todayEl.textContent = usage?.today
            ? formatNumber(usage.today.totalTokens)
            : '—';
    }

    // 累計消耗＋起算日小字
    const totalEl = document.getElementById('ai-usage-total-tokens');
    if (totalEl) {
        totalEl.textContent = usage?.total
            ? formatNumber(usage.total.totalTokens)
            : '—';
    }
    const sinceEl = document.getElementById('ai-usage-since');
    if (sinceEl) {
        sinceEl.textContent = usage?.countingSince ? `（自 ${usage.countingSince}）` : '';
    }

    // 累計呼叫次數
    const callsEl = document.getElementById('ai-usage-total-calls');
    if (callsEl) {
        callsEl.textContent = usage?.total ? formatNumber(usage.total.calls) : '—';
    }

    // 未回報 token 提示
    const noTokenHint = document.getElementById('ai-usage-no-token-hint');
    if (noTokenHint) {
        const n = usage?.total?.callsWithoutUsage ?? 0;
        if (n > 0) {
            noTokenHint.textContent =
                `注意：有 ${formatNumber(n)} 次呼叫的模型未回報 token 數（那些呼叫的 token 記 0）。`;
            noTokenHint.classList.remove('d-none');
        } else {
            noTokenHint.classList.add('d-none');
        }
    }

    // 更新時間
    const updatedEl = document.getElementById('ai-usage-updated');
    if (updatedEl) {
        updatedEl.textContent = usage?.updatedAt ? `最後更新：${formatDateTime(usage.updatedAt)}` : '';
    }

    // 重繪 30 天表格
    renderAiUsageDaysTable(usage?.days ?? []);

    // 依新資料即時更新估算金額
    calcAndRenderCost();
}

/**
 * 用 renderTable 渲染近 30 天明細表格。
 * days 為空時 renderTable 呼叫 renderEmpty，顯示「尚無 AI 呼叫紀錄」。
 */
function renderAiUsageDaysTable(days) {
    const container = document.getElementById('ai-usage-days-table');
    if (!container) return;

    renderTable(container, {
        columns: [
            { key: 'date',             title: '日期' },
            { key: 'calls',            title: '呼叫次數',        className: 'text-end', render: r => formatNumber(r.calls) },
            { key: 'promptTokens',     title: 'prompt tokens',   className: 'text-end', render: r => formatNumber(r.promptTokens) },
            { key: 'completionTokens', title: 'completion tokens', className: 'text-end', render: r => formatNumber(r.completionTokens) },
            { key: 'totalTokens',      title: '總計 tokens',     className: 'text-end', render: r => formatNumber(r.totalTokens) }
        ],
        rows: days,
        empty: { title: '尚無 AI 呼叫紀錄', hint: '目前沒有任何 AI 呼叫紀錄。' }
    });
}

/**
 * 非同步載入 AI token 用量統計。
 * 失敗靜默——這是加值資訊，不應阻塞設定頁其餘欄位。
 */
async function loadAiUsage() {
    try {
        const usage = await api.get('/api/admin/settings/ai-usage', { silent: true });
        renderAiUsage(usage);
    } catch {
        // 靜默：載不到統計不影響其他欄位
    }
}

/**
 * 「清空重新計算」按鈕：
 * 先跳既有破壞性操作確認（confirmAction），確認後打
 * POST /api/admin/settings/ai-usage/reset，成功後用回傳值重繪並顯示 toast。
 */
function bindAiUsageReset() {
    const button = document.getElementById('btn-ai-usage-reset');
    if (!button) return;

    button.addEventListener('click', async () => {
        const confirmed = await confirmAction({
            title: '清空 token 用量統計',
            message: '此操作將清除目前所有累計的 token 用量紀錄，清空後無法復原。確定要繼續？',
            confirmText: '清空',
            confirmVariant: 'danger'
        });
        if (!confirmed) return;

        const restore = withBusy(button, '清空中');
        try {
            const usage = await api.post('/api/admin/settings/ai-usage/reset', {});
            renderAiUsage(usage);
            toast('已清空 token 用量統計', 'success');
        } catch {
            // 錯誤由 api.js toast 顯示
        } finally {
            restore();
        }
    });
}

function renderAiFields(settings) {
    const provider = settings.aiProvider || 'Local';
    document.getElementById('ai-provider').value = provider;
    document.getElementById('ai-base-url').value = settings.aiBaseUrl ?? '';
    document.getElementById('ai-model').value = settings.aiModel ?? '';
    document.getElementById('ai-azure-deployment').value = settings.aiAzureDeployment ?? '';
    document.getElementById('ai-azure-api-version').value = settings.aiAzureApiVersion || document.getElementById('ai-azure-api-version').dataset.default || '';
    updateAiProviderFields(provider, Boolean(settings.aiHasApiKey));

    const apiKeyInput = document.getElementById('ai-api-key');
    apiKeyInput.value = '';

    setHint(document.getElementById('ai-api-key-hint'), settings.aiHasApiKey ? '已設定金鑰' : '');

    const clearApiKey = document.getElementById('ai-api-key-clear');
    clearApiKey.checked = false;
    syncSecretClear(clearApiKey, settings.aiHasApiKey);

    // AI 進階參數（§12：自 appsettings 遷入）
    setNumber('ai-timeout-seconds', settings.aiTimeoutSeconds);
    setNumber('ai-retry-count', settings.aiRetryCount);
    setNumber('ai-retry-delay-seconds', settings.aiRetryDelaySeconds);
    setNumber('ai-json-retry-count', settings.aiJsonRetryCount);
    setNumber('ai-max-tokens', settings.aiMaxTokens);
    setNumber('ai-deep-dive-max-tokens', settings.aiDeepDiveMaxTokens);
    setNumber('ai-frequency-penalty', settings.aiFrequencyPenalty);
    setNumber('ai-presence-penalty', settings.aiPresencePenalty);
    document.getElementById('ai-extra-request-fields').value = settings.aiExtraRequestFieldsJson ?? '';

    // 單價欄位（token 用量估費，跟著整頁 form 儲存）
    setNumber('ai-input-price', settings.aiInputPricePerMillion);
    setNumber('ai-output-price', settings.aiOutputPricePerMillion);
    // 重算估費顯示（資料或單價其中一方改動時都要更新）
    calcAndRenderCost();
}

/** 分析參數（§12：伺服器角色／體檢間隔／監控資料夾／掃描頻道／權限異動欄位／匯入上限） */
function renderAnalysisFields(settings) {
    document.getElementById('server-description').value = settings.serverDescription ?? '';
    setNumber('checkup-interval-days', settings.checkupIntervalDays);
    document.getElementById('watched-folders').value = (settings.watchedFolders ?? []).join('\n');
    document.getElementById('analysis-channels').value = (settings.analysisChannels ?? []).join('\n');
    document.getElementById('perm-operator-fields').value = (settings.permissionOperatorFields ?? []).join('\n');
    document.getElementById('perm-member-fields').value = (settings.permissionMemberFields ?? []).join('\n');
    document.getElementById('perm-group-fields').value = (settings.permissionGroupFields ?? []).join('\n');
    document.getElementById('perm-object-fields').value = (settings.permissionObjectFields ?? []).join('\n');
    setNumber('import-max-file-size-kb', settings.importMaxFileSizeKb);
    setNumber('import-max-rows', settings.importMaxRows);
}

function setNumber(id, value) {
    document.getElementById(id).value = value ?? '';
}

/** 一行一項、去除空白行——與後端 SystemSettingsService.NormalizeLines 對齊的寬鬆解析 */

/** docs/archive/HISTORY.md #9：AD 驗證設定——伺服器一行一台，測試帳密欄位不預填（每次都要重新輸入） */
function renderAdFields(settings) {
    document.getElementById('ad-auth-enabled').checked = settings.adAuthEnabled;
    document.getElementById('ad-servers').value = (settings.adServers ?? []).join('\n');
    document.getElementById('ad-search-base').value = settings.adSearchBase ?? '';
    document.getElementById('ad-search-filter').value = settings.adSearchFilter ?? '';
    document.getElementById('account-display-rules').value = settings.accountDisplayRules ?? '';

    document.getElementById('ad-test-account').value = '';
    document.getElementById('ad-test-password').value = '';
    document.getElementById('ad-test-result').replaceChildren();

    renderAdStatus();
}

/**
 * AD 生效狀態。未設定時一般帳號一律登入失敗，而登入頁的訊息與密碼打錯完全相同
 * （刻意不洩漏帳號是否存在），管理者只能從這裡看出差別。
 * 隨勾選與伺服器清單即時更新，不必先儲存。
 */
function renderAdStatus() {
    const box = document.getElementById('ad-status');
    const enabled = document.getElementById('ad-auth-enabled').checked;
    const serverCount = collectAdServers().length;

    box.classList.remove('d-none', 'alert-warning', 'alert-success');
    if (!enabled || serverCount === 0) {
        box.classList.add('alert-warning');
        box.textContent = '目前狀態：AD 驗證未生效——一般帳號一律無法登入（登入頁只會顯示「帳號或密碼錯誤」）。'
            + '請以本機救援帳號（serverAdmin）登入設定，或維持此狀態只用救援帳號管理。';
    } else {
        box.classList.add('alert-success');
        box.textContent = `目前狀態：AD 驗證生效中，共 ${serverCount} 台伺服器依序嘗試。`;
    }
}

/**
 * 使用者名稱顯示規則的前端格式檢查（回饋三十四輪 B2）：格式為「樣式 => 取代文字」，
 * `#` 開頭為註解、空白行略過。回傳錯誤訊息字串（含行號）或 null。
 *
 * **只驗與正則引擎無關的格式**：正則語法一律交給後端驗。前端是 JavaScript RegExp、
 * 後端是 .NET Regex，語法集不同（例如 `\p{IsCJKUnifiedIdeographs}`、變長後查在 .NET 合法、
 * 在 JS 直接丟例外）——在這裡驗語法會把後端接受的規則永遠擋在存檔之外（終檢抓到）。
 */
function validateAccountDisplayRules(text) {
    const lines = (text ?? '').split(/\r\n|\r|\n/);
    for (let i = 0; i < lines.length; i++) {
        const line = lines[i].trim();
        if (line.length === 0 || line.startsWith('#')) continue;

        const arrow = line.indexOf('=>');
        if (arrow < 0) return `第 ${i + 1} 行規則格式錯誤：缺少「=>」分隔符號。`;
        if (line.slice(0, arrow).trim().length === 0) return `第 ${i + 1} 行正則表達式樣式不可為空。`;
    }
    return null;
}

/** 一行一台，去除空白行——與後端 SystemSettingsService.NormalizeAdServers 對齊的寬鬆解析 */
function collectAdServers() {
    return collectLines('ad-servers');
}

function renderRetentionFields(settings) {
    document.getElementById('initial-history-days').value = settings.initialHistoryDays;
    document.getElementById('retention-days').value = settings.retentionDays;
    document.getElementById('raw-event-retention-days').value = settings.rawEventRetentionDays;
    document.getElementById('run-log-retention-days').value = settings.runLogRetentionDays;
    document.getElementById('audit-retention-days').value = settings.auditRetentionDays;
    document.getElementById('report-retention-days').value = settings.reportRetentionDays;

    // 空間告知用實測值：報告全文存在資料庫，管理者要能看到「現在到底佔了多少」
    // 才有辦法決定保留期，一條估算公式他無從驗證
    document.getElementById('report-usage-count').textContent = formatNumber(settings.reportCount ?? 0);
    // 小於 0.1 MB 但確實有資料時顯示「< 0.1」而不是「0.0」——後者看起來像「一份都沒有」，
    // 與旁邊的份數自相矛盾
    const sizeMb = settings.reportSizeMb ?? 0;
    document.getElementById('report-usage-size').textContent =
        sizeMb > 0 && sizeMb < 0.1 ? '< 0.1' : sizeMb.toFixed(1);
}

/** 郵件通知（docs/archive/FEEDBACK-15-PLAN.md 批次D）：密碼欄比照 AI 金鑰，不預填、只顯示是否已設定 */
function renderMailFields(settings) {
    document.getElementById('mail-enabled').checked = settings.mailEnabled;
    document.getElementById('smtp-server').value = settings.smtpServer ?? '';
    document.getElementById('smtp-port').value = settings.smtpPort ?? 25;
    document.getElementById('smtp-use-tls').checked = settings.smtpUseTls;
    syncSmtpPortHint();
    document.getElementById('smtp-account').value = settings.smtpAccount ?? '';

    document.getElementById('smtp-password').value = '';
    document.getElementById('smtp-password').placeholder = settings.smtpHasPassword ? KEEP_EXISTING_PLACEHOLDER : '選填';
    setHint(document.getElementById('smtp-password-hint'), settings.smtpHasPassword ? '已設定密碼' : '');
    const clearSmtpPassword = document.getElementById('smtp-password-clear');
    clearSmtpPassword.checked = false;
    syncSecretClear(clearSmtpPassword, settings.smtpHasPassword);

    document.getElementById('mail-from').value = settings.mailFrom ?? '';
    document.getElementById('mail-recipients').value = (settings.mailRecipients ?? []).join('\n');
    document.getElementById('mail-notify-host-owners').checked = settings.mailNotifyHostOwners;

    document.getElementById('mail-min-risk-level').value = settings.mailMinRiskLevel || '高';
    document.getElementById('mail-on-run-completed').checked = settings.mailOnRunCompleted;
    document.getElementById('mail-urgent-enabled').checked = settings.mailUrgentEnabled;
    document.getElementById('mail-daily-enabled').checked = settings.mailDailyEnabled;
    document.getElementById('mail-daily-time').value = settings.mailDailyTime || '08:00';
    document.getElementById('mail-weekly-enabled').checked = settings.mailWeeklyEnabled;
    document.getElementById('mail-weekly-day').value = settings.mailWeeklyDayOfWeek || 'Monday';
    document.getElementById('mail-weekly-time').value = settings.mailWeeklyTime || '08:00';

    document.getElementById('mail-subject-template').value = settings.mailSubjectTemplate ?? '';
    document.getElementById('mail-body-intro').value = settings.mailBodyIntro ?? '';
    document.getElementById('site-base-url').value = settings.siteBaseUrl ?? '';
    document.getElementById('mail-digest-skip-empty').checked = settings.mailDigestSkipEmpty;
    document.getElementById('mail-notify-work-orders').checked = !!settings.mailNotifyWorkOrders;
    document.getElementById('mail-work-order-digest-times').value = (settings.mailWorkOrderDigestTimes || []).join(', ');
    document.getElementById('escalation-reminder-days').value = settings.escalationReminderDays ?? 3;
    document.getElementById('auto-dispatch-enabled').checked = !!settings.autoDispatchEnabled;
    document.getElementById('mail-test-result').replaceChildren();

    // 已暫停寄送的收件人（回饋十七輪批次B-1）：連續失敗達門檻的地址，通常是打錯字
    const suspended = settings.suspendedMailRecipients ?? [];
    document.getElementById('mail-suspended-recipients-wrap').classList.toggle('d-none', suspended.length === 0);
    document.getElementById('mail-suspended-recipients-list').textContent = suspended.join('、');
}

/** 慢查詢清單的長度上限，與後端 SqlPerformanceMonitor.TopSlowCapacity 同值 */
const SLOW_QUERY_TOP_N = 10;

/** 一行一位、去除空白行——與後端 SystemSettingsService.NormalizeLines 對齊的寬鬆解析 */
function collectMailRecipients() {
    return collectLines('mail-recipients');
}

/**
 * 派工池群組狀態檢查：沒有任何啟用中的派工池群組時，顯示警示
 */
async function loadDispatchPoolWarning() {
    try {
        const groups = await api.get('/api/admin/groups', { silent: true });
        const hasActivePool = Array.isArray(groups) && groups.some(g => g.active && g.dispatchPool);
        const warningEl = document.getElementById('auto-dispatch-no-pool-warning');
        if (warningEl) {
            warningEl.classList.toggle('d-none', hasActivePool);
        }
    } catch {
        // 讀取失敗靜默
    }
}

/**
 * 問題聚合欄背景回填狀態（回饋十三輪 A6，體檢 G2 殘餘）：/api/health/detail 的
 * backfillInProgress/backfillDone/backfillTotal 過去沒有任何維運端讀取點——
 * 回填未完成時問題排行的次數與影響範圍會偏低但看起來正常，這是唯一能發現「數字還不準」的地方。
 * **失敗完全靜默**：這是加值資訊，載不到就不顯示，不該擋住設定頁其餘欄位（同 layout.js 的
 * 工作量徽章慣例）；平常（沒有在回填）也不顯示，避免長駐一個「無事可報」的區塊佔版面。
 */
async function loadBackfillStatus() {
    const el = document.getElementById('backfill-status');
    try {
        const detail = await fetchHealthDetail();
        if (!detail.backfillInProgress) return;

        el.textContent = `問題聚合欄背景回填進行中（${detail.backfillDone} / ${detail.backfillTotal}）——` +
            '完成前，問題排行的次數與影響範圍可能偏低。';
        el.classList.remove('d-none');
    } catch {
        // 靜默：見函式註解
    }
}

/**
 * /api/health/detail 的單一讀取點：資料保留面板的回填狀態與系統健康頁籤共用同一次回應，
 * 不重複打。失敗時清掉快取，下次切到健康頁籤可以重試；refresh 用於確認靜音後重新載入。
 */
let healthDetailPromise = null;
function fetchHealthDetail({ refresh = false } = {}) {
    if (refresh || !healthDetailPromise) {
        const pending = api.get('/api/health/detail', { silent: true });
        pending.catch(() => { if (healthDetailPromise === pending) healthDetailPromise = null; });
        healthDetailPromise = pending;
    }
    return healthDetailPromise;
}

/** 慢查詢區塊的容器：系統健康頁籤「慢查詢」卡片內的靜態節點 */
function resolveSlowQueryHost() {
    return document.getElementById('slow-query-status');
}

/**
 * 系統健康頁籤：切到該頁籤（或 #health 深連結進站）時才呼叫。
 * 三個區塊都來自同一次 /api/health/detail。
 */
async function loadHealthTab({ refresh = false } = {}) {
    const setupGuideTask = loadSetupGuideHealth();
    let detail;
    try {
        detail = await fetchHealthDetail({ refresh });
    } catch {
        document.getElementById('health-overall')?.replaceChildren();
        renderError(document.getElementById('health-freshness'), {
            message: '無法載入系統健康資訊', onRetry: () => loadHealthTab({ refresh: true })
        });
        await setupGuideTask;
        return;
    }
    renderHealthOverall(detail);
    renderBuildInfo(detail);
    renderDispatchReadiness(detail.dispatchReadiness);
    renderFreshness(detail.scheduleFreshness);
    renderPrtgSnapshotHealth(detail.prtgSnapshot);
    renderSiteContinuity(detail.siteContinuity, detail.statusReasons);
    renderSlowQueries(detail.topSlowOperations);
    renderBackgroundJobs(detail);
    renderMemoryHealth(detail.memory, detail.memoryWarning);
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
 * 判定全在後端（detail.dispatchReadiness），這裡只顯示；不通過的項目同時出現在上方的整體狀態原因。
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
    const summary = readiness.failedCount > 0
        ? statusNote('warning', `有 ${formatNumber(readiness.failedCount)} 項會讓派工靜默失效，請逐項處理`)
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
    const labels = { disabled: '未啟用', 'no-targets': '無目標', healthy: '可用', covered: '歷史資料覆蓋', insufficient: '資料不足', unknown: '待確認', paused: '預期暫停', stopped: '已停止：待寫檔無法使用', 'no-recent-success': '逾時無成功取樣', 'low-sampling': '取樣不足' };
    const badge = statusBadge(labels[snapshot.state] ?? '待確認',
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
            : `${hour.availableValues ?? 0} / ${hour.targets < 0 ? '未知' : (hour.targets ?? 0)} 個目標有可用值${hour.writeFailures ? `，寫入失敗 ${hour.writeFailures} 次` : ''}`;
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

/** 初始設定引導偏好：hidden 時顯示「重新顯示初始設定引導」按鈕，未 hidden 顯示提示文字 */
async function loadSetupGuideHealth() {
    const host = document.getElementById('health-setup-guide');
    if (!host) return;
    let guide;
    try {
        guide = await api.get('/api/me/setup-guide', { silent: true });
    } catch {
        renderError(host, { message: '無法載入初始設定狀態', onRetry: loadSetupGuideHealth });
        return;
    }
    renderSetupGuideHealth(guide);
}

function renderSetupGuideHealth(guide) {
    const host = document.getElementById('health-setup-guide');
    if (!host) return;
    if (guide?.hidden) {
        const btn = uiButton('重新顯示初始設定引導', { variant: 'outline-secondary' });
        btn.addEventListener('click', async () => {
            const restore = withBusy(btn, '更新中…');
            try {
                await api.put('/api/me/setup-guide', { hidden: false });
                toast('已重新顯示初始設定引導', 'success');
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
        text.textContent = '引導會在初始設定完成前顯示在儀表板';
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
        return;
    }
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
function renderFreshness(freshness) {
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

/** 背景工作：分析、回填、兩項遷移、首見日合併、暫停的郵件收件人（兩欄表） */
function renderBackgroundJobs(detail) {
    const withError = (state, error) => (error ? `${jobStateText(state)}（錯誤：${error}）` : jobStateText(state));
    const suspended = detail.suspendedMailRecipients ?? [];
    const rows = [
        {
            item: '分析執行',
            status: detail.analysisRunning
                ? `執行中${detail.analysisPhase ? `（${detail.analysisPhase}）` : ''}`
                : '未執行'
        },
        {
            item: '問題聚合欄回填',
            status: detail.backfillInProgress
                ? `進行中（${formatNumber(detail.backfillDone)} / ${formatNumber(detail.backfillTotal)}）`
                : '無進行中的回填'
        },
        {
            item: '來源名稱鍵回填',
            status: detail.sourceKeyBackfillComplete ? '完成' :
                `進行中（${formatNumber(detail.sourceKeyBackfillDone ?? 0)} / ${formatNumber(detail.sourceKeyBackfillTotal ?? 0)}）`
        },
        { item: '處理狀態遷移', status: withError(detail.migrationState, detail.migrationError) },
        { item: '權限異動遷移', status: withError(detail.permissionChangeMigrationState, detail.permissionChangeMigrationError) },
        {
            item: '首見日合併',
            status: `${withError(detail.issueFirstSeenSeedState, detail.issueFirstSeenSeedError)}，失敗 ${formatNumber(detail.issueFirstSeenSeedFailures ?? 0)} 次`
        },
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

/** 「確認並靜音」：成功後 toast 並重新載入系統健康頁籤 */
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
            await loadHealthTab({ refresh: true });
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

/**
 * 外觀／品牌（docs/archive/FEEDBACK-10-PLAN.md §1）：名稱、副標與圖示。
 * 圖示以 data URI 存在 brandIconDataUri 這個模組狀態裡（不是表單欄位）——
 * <input type="file"> 的值不能用程式設定，載入既有圖示時無從「填回」檔案輸入框，
 * 只能把當前值另外記著，送出時一起帶上。
 */
function renderBrandFields(settings) {
    document.getElementById('brand-name').value = settings.brandName ?? '';
    document.getElementById('brand-subtitle').value = settings.brandSubtitle ?? '';
    setBrandIcon(settings.brandIconDataUri ?? '');
    document.getElementById('brand-icon-file').value = '';
}

/**
 * 儲存成功後即時更新側欄品牌區塊（回饋十六輪批次E-3）：原本要整頁重整才看得到新外觀。
 * 空值回退規則與後端 BrandProvider.Get 對齊——名稱空白回出廠預設「LogForesight」，
 * 副標／圖示空白代表刻意不設定，對應節點直接移除／換回內建圖示。
 */
function applyBrandToSidebar(settings) {
    const mark = document.getElementById('lf-brand-mark');
    if (mark) {
        mark.replaceChildren();
        if (settings.brandIconDataUri) {
            const img = document.createElement('img');
            img.src = settings.brandIconDataUri;
            img.alt = '';
            img.className = 'lf-brand__img';
            mark.appendChild(img);
        } else {
            mark.appendChild(icon('speedometer2'));
        }
    }

    const brandName = settings.brandName || 'LogForesight';
    const nameEl = document.getElementById('lf-brand-name');
    if (nameEl) {
        nameEl.textContent = brandName;
        nameEl.title = brandName;
    }

    let subtitleEl = document.getElementById('lf-brand-subtitle');
    if (settings.brandSubtitle) {
        if (!subtitleEl) {
            subtitleEl = document.createElement('span');
            subtitleEl.id = 'lf-brand-subtitle';
            subtitleEl.className = 'lf-brand__subtitle';
            document.querySelector('.lf-brand__text')?.appendChild(subtitleEl);
        }
        subtitleEl.textContent = settings.brandSubtitle;
        subtitleEl.title = settings.brandSubtitle;
    } else if (subtitleEl) {
        subtitleEl.remove();
    }

    // 主標題／副標題文字換了，貼齊要重算（brand-align.js 只在載入時與 resize 時算）
    alignBrandSubtitles();
}

function setBrandIcon(dataUri) {
    brandIconDataUri = dataUri ?? '';

    const preview = document.getElementById('brand-icon-preview');
    preview.replaceChildren();

    if (brandIconDataUri) {
        const img = document.createElement('img');
        img.src = brandIconDataUri;
        img.alt = '';   // 純預覽，旁邊的欄位標籤已說明這是什麼
        preview.appendChild(img);
    } else {
        // 沒有自訂圖示時顯示內建圖示，讓預覽格永遠有東西（空框看起來像壞掉）
        preview.appendChild(icon('speedometer2'));
    }
}

/**
 * 圖示上傳：在瀏覽器端讀成 data URI 後隨整份設定一起送（不另開上傳端點——
 * 這是一張 64KB 以內的小圖，為它建一條 multipart 路徑不划算）。
 * 前端先擋大小與格式，後端 SystemSettingsService.ValidateBrandIcon 仍會再驗一次
 * （前端驗證是體驗，不是防線）。
 */
function bindBrandIcon() {
    const fileInput = document.getElementById('brand-icon-file');

    fileInput.addEventListener('change', () => {
        const file = fileInput.files?.[0];
        if (!file) return;

        if (!['image/png', 'image/jpeg'].includes(file.type)) {
            showSaveNote('warning', '圖示只接受 PNG 或 JPG。');
            fileInput.value = '';
            return;
        }
        if (file.size > BRAND_ICON_MAX_KB * 1024) {
            showSaveNote('warning', `圖示不可超過 ${BRAND_ICON_MAX_KB} KB（目前 ${Math.ceil(file.size / 1024)} KB）。`);
            fileInput.value = '';
            return;
        }

        const reader = new FileReader();
        reader.onload = () => {
            setBrandIcon(String(reader.result));
            showSaveNote('info', '已選擇圖示，按「儲存」後才會套用。');
        };
        reader.onerror = () => showSaveNote('error', '讀取圖片失敗，請換一張圖片再試。');
        reader.readAsDataURL(file);
    });

    document.getElementById('brand-icon-clear').addEventListener('click', () => {
        setBrandIcon('');
        fileInput.value = '';
    });

    document.getElementById('brand-reset').addEventListener('click', () => {
        // 還原＝清空三個欄位，讓後端各自回退到出廠值（名稱空白會被回填為 LogForesight）。
        // 同 AI 進階參數的還原：只填表單、不直接落盤
        document.getElementById('brand-name').value = '';
        document.getElementById('brand-subtitle').value = BRAND_DEFAULT_SUBTITLE;
        setBrandIcon('');
        fileInput.value = '';
        showSaveNote('info', '已還原預設外觀，按「儲存」後才會生效。');
    });
}

function collectSeverities() {
    return [...document.querySelectorAll('#severity-checks button.active')]
        .map(btn => btn.dataset.severity);
}

/**
 * 頁籤化後（docs/archive/FEEDBACK-5-PLAN.md §9），驗證失敗的欄位可能在非作用中頁籤——
 * 先切過去再顯示 toast，否則使用者看不到出錯的欄位在哪。#settings-tabs 位於
 * <form> 外（避免點頁籤誤觸 trackUnsaved 的未儲存提醒），用 data-panel 反查對應頁籤。
 */
function activateTabForElement(el) {
    const panelName = el?.closest('[data-panel]')?.dataset.panel;
    if (!panelName) return;
    showTab('settings-tabs', panelName);
}

/**
 * 讀數字欄：空白回 null，不轉成 0——後端數字欄不收 null，所以送出前由
 * {@link findInvalidNumberFields} 擋下空白；萬一漏網，送 null 也會被後端拒絕，而不是靜默存成 0。
 */
function readNumber(id) {
    const raw = document.getElementById(id).value.trim();
    return raw === '' ? null : Number(raw);
}

/** 送出前逐一檢查表單內的數字欄（空白、超出 min/max、格式不符），回傳 [{ el, message }] */
function findInvalidNumberFields(form) {
    const invalid = [];
    for (const input of form.querySelectorAll('input[type="number"]')) {
        const { validity } = input;
        if (input.value.trim() === '' || validity.badInput) {
            invalid.push({ el: input, message: '請輸入數值' });
        } else if (validity.rangeUnderflow || validity.rangeOverflow) {
            invalid.push({ el: input, message: `請輸入 ${input.min}～${input.max} 之間的數值` });
        } else if (!validity.valid) {
            invalid.push({ el: input, message: '數值格式不符' });
        }
    }
    return invalid;
}

/**
 * 欄位錯誤的呈現（§6b 表單驗證錯誤）：每個欄位紅框＋下方 invalid-feedback，
 * 切到第一個錯誤欄位所在的頁籤（收合在「進階設定」裡就展開）並 focus，toast 只留一則摘要。
 */
function showFieldErrors(errors) {
    for (const { el, message } of errors) {
        setFieldError(el, message);
        el.addEventListener('input', () => clearFieldError(el), { once: true });
    }
    const first = errors[0].el;
    activateTabForElement(first);
    const details = first.closest('details');
    if (details) details.open = true;
    first.focus();
    showSaveNote('warning', `有 ${errors.length} 個欄位需要修正`);
}

function bindForm() {
    const form = document.getElementById('settings-form');
    const saveButton = document.getElementById('settings-save');

    form.addEventListener('submit', async event => {
        event.preventDefault();
        showSaveNote(null);

        // 表單是 novalidate：數字欄空白或超出範圍要自己擋，否則空白會被當成 0 送出
        const invalidFields = findInvalidNumberFields(form);
        if (invalidFields.length > 0) {
            showFieldErrors(invalidFields);
            return;
        }

        const severities = collectSeverities();
        if (severities.length === 0) {
            activateTabForElement(document.getElementById('severity-checks'));
            showSaveNote('warning', '請至少選擇一個層級。');
            return;
        }

        const initialHistoryDays = readNumber('initial-history-days');
        const retentionDays = readNumber('retention-days');
        if (retentionDays < initialHistoryDays) {
            activateTabForElement(document.getElementById('retention-days'));
            showSaveNote('warning', '歷史資料保留天數不可小於首次執行回補天數。');
            return;
        }

        const rawEventRetentionDays = readNumber('raw-event-retention-days');
        const runLogRetentionDays = readNumber('run-log-retention-days');
        const auditRetentionDays = readNumber('audit-retention-days');
        const reportRetentionDays = readNumber('report-retention-days');
        if (rawEventRetentionDays > retentionDays) {
            activateTabForElement(document.getElementById('raw-event-retention-days'));
            showSaveNote('warning', '原始事件內容保留天數不可大於歷史資料保留天數。');
            return;
        }

        // 報告全文存在資料庫，超過歷史資料保留天數之後站上已無入口可點，留著只佔空間
        if (reportRetentionDays > retentionDays) {
            activateTabForElement(document.getElementById('report-retention-days'));
            showSaveNote('warning', '報告保留天數不可大於歷史資料保留天數。');
            return;
        }

        // **只列真的會造成刪除的設定。** 首次執行回補天數刻意不列——它決定的是
        // 「首次執行要往回補幾天」，調小不會刪掉任何既有資料。把不會發生的事寫進
        // 刪除確認，只會讓使用者學會忽略這個對話框。
        const reducedItems = [];
        if (retentionDays < current.retentionDays) {
            reducedItems.push(`歷史資料保留天數：${current.retentionDays} → ${retentionDays} 天（${retentionDays} 天以前的分析紀錄將進入刪除範圍）`);
        }
        if (rawEventRetentionDays < current.rawEventRetentionDays) {
            reducedItems.push(`原始事件內容保留天數：${current.rawEventRetentionDays} → ${rawEventRetentionDays} 天（${rawEventRetentionDays} 天以前的原始事件文字將被清除，統計與問題清單保留）`);
        }
        if (runLogRetentionDays < current.runLogRetentionDays) {
            reducedItems.push(`執行歷程保留天數：${current.runLogRetentionDays} → ${runLogRetentionDays} 天（${runLogRetentionDays} 天以前的紀錄將進入刪除範圍）`);
        }
        if (auditRetentionDays < current.auditRetentionDays) {
            reducedItems.push(`稽核與追責紀錄保留天數：${current.auditRetentionDays} → ${auditRetentionDays} 天（${auditRetentionDays} 天以前的紀錄將進入刪除範圍）`);
        }
        if (reportRetentionDays < current.reportRetentionDays) {
            reducedItems.push(`報告保留天數：${current.reportRetentionDays} → ${reportRetentionDays} 天（${reportRetentionDays} 天以前的報告全文將進入刪除範圍）`);
        }

        if (reducedItems.length > 0) {
            const confirmed = await confirmAction({
                title: '確認資料保留變更',
                message: `${reducedItems.map(x => '• ' + x).join('\n')}\n\n此變更無法復原。確定要儲存？`,
                confirmText: '確定',
                confirmVariant: 'danger'
            });
            if (!confirmed) return;
        }

        const aiProvider = document.getElementById('ai-provider').value;
        const aiBaseUrl = document.getElementById('ai-base-url').value.trim();
        const aiModel = document.getElementById('ai-model').value.trim();
        const aiAzureDeployment = document.getElementById('ai-azure-deployment').value.trim();
        const aiAzureApiVersion = document.getElementById('ai-azure-api-version').value.trim();
        const apiKey = document.getElementById('ai-api-key').value;
        const clearApiKey = document.getElementById('ai-api-key-clear').checked;
        const hasApiKey = apiKey || (current?.aiHasApiKey && !clearApiKey);

        if (aiProvider === 'OpenAi') {
            if (!hasApiKey) {
                activateTabForElement(document.getElementById('ai-api-key'));
                showSaveNote('warning', '使用 OpenAI 官方 API 時，請輸入 API 金鑰。');
                return;
            }
            if (!aiModel) {
                activateTabForElement(document.getElementById('ai-model'));
                showSaveNote('warning', '使用 OpenAI 官方 API 時，請輸入模型名稱。');
                return;
            }
        } else if (aiProvider === 'AzureOpenAi') {
            if (!aiBaseUrl) {
                activateTabForElement(document.getElementById('ai-base-url'));
                showSaveNote('warning', '使用 Azure OpenAI 時，請輸入端點位址。');
                return;
            }
            if (!aiAzureDeployment) {
                activateTabForElement(document.getElementById('ai-azure-deployment'));
                showSaveNote('warning', '使用 Azure OpenAI 時，請輸入部署名稱。');
                return;
            }
            if (!aiAzureApiVersion) {
                activateTabForElement(document.getElementById('ai-azure-api-version'));
                showSaveNote('warning', '使用 Azure OpenAI 時，請輸入 API 版本。');
                return;
            }
            if (!hasApiKey) {
                activateTabForElement(document.getElementById('ai-api-key'));
                showSaveNote('warning', '使用 Azure OpenAI 時，請輸入 API 金鑰。');
                return;
            }
        }

        const adAuthEnabled = document.getElementById('ad-auth-enabled').checked;
        const adServers = collectAdServers();
        if (adAuthEnabled && adServers.length === 0) {
            activateTabForElement(document.getElementById('ad-servers'));
            showSaveNote('warning', '啟用 AD 驗證時，請至少輸入一台 AD 伺服器。');
            return;
        }

        // 使用者名稱顯示規則：前端先擋一次格式與明顯的語法錯誤是體驗，
        // 後端仍會逐行驗一次（前端驗證不是防線）
        const ruleError = validateAccountDisplayRules(document.getElementById('account-display-rules').value);
        if (ruleError) {
            activateTabForElement(document.getElementById('account-display-rules'));
            showSaveNote('warning', ruleError);
            return;
        }

        // 郵件通知（回饋十五輪批次D）：與後端 SystemSettingsService.Update 的驗證規則對齊，
        // 前端先擋一次是體驗，後端仍會再驗一次（前端驗證不是防線）
        const mailEnabled = document.getElementById('mail-enabled').checked;
        const { siteBaseUrl, mailRecipients, adSearchBase } = collectPrefillableFields();
        const mailOnRunCompleted = document.getElementById('mail-on-run-completed').checked;
        const mailDailyEnabled = document.getElementById('mail-daily-enabled').checked;
        const mailWeeklyEnabled = document.getElementById('mail-weekly-enabled').checked;
        const mailUrgentEnabled = document.getElementById('mail-urgent-enabled').checked;
        const smtpServer = document.getElementById('smtp-server').value.trim();
        const mailFrom = document.getElementById('mail-from').value.trim();
        if (mailEnabled && (mailOnRunCompleted || mailDailyEnabled || mailWeeklyEnabled || mailUrgentEnabled)) {
            if (!smtpServer || !mailFrom || mailRecipients.length === 0) {
                activateTabForElement(document.getElementById('mail-recipients'));
                showSaveNote('warning', '已啟用郵件通知的觸發項目，請填妥 SMTP 伺服器、寄件人與至少一位收件人。');
                return;
            }
        }

        // 切換到雲端 provider 時二次確認（由 Local 切到 OpenAi 或 AzureOpenAi）
        const previousAiProvider = current?.aiProvider || 'Local';
        if (previousAiProvider === 'Local' && (aiProvider === 'OpenAi' || aiProvider === 'AzureOpenAi')) {
            const confirmed = await confirmAction({
                title: '確認切換至雲端 AI 服務',
                message: `切換至雲端提供者後，${CLOUD_AI_DECLARATION}\n\n確定要儲存？`,
                confirmText: '確定',
                confirmVariant: 'danger'
            });
            if (!confirmed) return;
        }

        const restore = withBusy(saveButton, '儲存中');
        try {
            current = await api.put('/api/admin/settings', {
                expectedRevision: current.revision,
                // 資源守門（docs/PRTG-SPEC.md §12）：欄位定義與收集都在 prtg-guard.js，這裡只併入
                ...collectGuardPayload(),
                unhandledSeverities: severities,
                severityDisplayMode: collectDisplayMode(),
                visibleDayRiskLevels: collectDayRiskLevels(),
                defaultNotePhrases: collectLines('default-note-phrases'),
                aiProvider,
                aiBaseUrl,
                aiModel,
                aiAzureDeployment,
                aiAzureApiVersion,
                aiApiKey: apiKey || null,
                clearAiApiKey: clearApiKey,
                initialHistoryDays,
                retentionDays,
                rawEventRetentionDays,
                runLogRetentionDays,
                auditRetentionDays,
                reportRetentionDays,
                adAuthEnabled,
                adServers,
                adSearchBase,
                adSearchFilter: document.getElementById('ad-search-filter').value.trim(),
                accountDisplayRules: document.getElementById('account-display-rules').value,
                // AI 進階參數（§12）
                aiTimeoutSeconds: readNumber('ai-timeout-seconds'),
                aiRetryCount: readNumber('ai-retry-count'),
                aiRetryDelaySeconds: readNumber('ai-retry-delay-seconds'),
                aiJsonRetryCount: readNumber('ai-json-retry-count'),
                aiMaxTokens: readNumber('ai-max-tokens'),
                aiDeepDiveMaxTokens: readNumber('ai-deep-dive-max-tokens'),
                aiFrequencyPenalty: readNumber('ai-frequency-penalty'),
                aiPresencePenalty: readNumber('ai-presence-penalty'),
                aiExtraRequestFieldsJson: document.getElementById('ai-extra-request-fields').value.trim(),
                // token 用量單價（跟著整頁 form 儲存）
                aiInputPricePerMillion: readNumber('ai-input-price'),
                aiOutputPricePerMillion: readNumber('ai-output-price'),
                // 分析參數（§12）
                serverDescription: document.getElementById('server-description').value.trim(),
                checkupIntervalDays: readNumber('checkup-interval-days'),
                watchedFolders: collectLines('watched-folders'),
                analysisChannels: collectLines('analysis-channels'),
                permissionOperatorFields: collectLines('perm-operator-fields'),
                permissionMemberFields: collectLines('perm-member-fields'),
                permissionGroupFields: collectLines('perm-group-fields'),
                permissionObjectFields: collectLines('perm-object-fields'),
                importMaxFileSizeKb: readNumber('import-max-file-size-kb'),
                importMaxRows: readNumber('import-max-rows'),
                // 郵件通知（回饋十五輪批次D）
                mailEnabled,
                smtpServer,
                smtpPort: readNumber('smtp-port'),
                smtpUseTls: document.getElementById('smtp-use-tls').checked,
                smtpAccount: document.getElementById('smtp-account').value.trim(),
                smtpPassword: document.getElementById('smtp-password').value || null,
                clearSmtpPassword: document.getElementById('smtp-password-clear').checked,
                mailFrom,
                mailRecipients,
                mailNotifyHostOwners: document.getElementById('mail-notify-host-owners').checked,
                mailMinRiskLevel: document.getElementById('mail-min-risk-level').value,
                mailOnRunCompleted,
                mailDailyEnabled,
                mailDailyTime: document.getElementById('mail-daily-time').value,
                mailWeeklyEnabled,
                mailWeeklyDayOfWeek: document.getElementById('mail-weekly-day').value,
                mailWeeklyTime: document.getElementById('mail-weekly-time').value,
                mailUrgentEnabled,
                mailSubjectTemplate: document.getElementById('mail-subject-template').value.trim(),
                mailBodyIntro: document.getElementById('mail-body-intro').value.trim(),
                siteBaseUrl,
                mailDigestSkipEmpty: document.getElementById('mail-digest-skip-empty').checked,
                mailNotifyWorkOrders: document.getElementById('mail-notify-work-orders').checked,
                mailWorkOrderDigestTimes: document.getElementById('mail-work-order-digest-times').value.split(',').map(s => s.trim()).filter(Boolean),
                escalationReminderDays: readNumber('escalation-reminder-days'),
                autoDispatchEnabled: document.getElementById('auto-dispatch-enabled').checked,
                // 外觀／品牌（docs/archive/FEEDBACK-10-PLAN.md §1）
                brandName: document.getElementById('brand-name').value.trim(),
                brandSubtitle: document.getElementById('brand-subtitle').value.trim(),
                brandIconDataUri: brandIconDataUri
            });
            showSaveNote('success', '已儲存設定');
            applySettings(current);
            applyBrandToSidebar(current);
            unsaved?.clear();
        } catch {
            // 錯誤訊息已由 api.js 以 toast 顯示（與其餘頁面同一套）；這裡吞掉是為了不留下
            // uncaught promise rejection 的 console 雜訊——驗證失敗是預期路徑，不是程式錯誤
        } finally {
            restore();
        }
    });
}

/**
 * 「進階設定」收合區（§6b 資訊密度）：純調校參數預設收合，記住使用者的展開選擇。
 * localStorage 可能被停用或滿了，讀寫都包 try/catch——記不住只是每次回到預設收合。
 */
const ADVANCED_STORAGE_PREFIX = 'lf.settings.advanced.';

function bindAdvancedSections() {
    for (const details of document.querySelectorAll('#settings-form details[data-advanced]')) {
        const key = ADVANCED_STORAGE_PREFIX + details.id;
        try {
            details.open = localStorage.getItem(key) === 'open';
        } catch {
            // 讀不到＝維持預設收合
        }
        details.addEventListener('toggle', () => {
            try {
                localStorage.setItem(key, details.open ? 'open' : 'closed');
            } catch {
                // 寫不進去＝下次回到預設收合
            }
        });
    }
}

/**
 * AD 測試連線（docs/archive/HISTORY.md #9）：用表單目前填的值（不需先儲存）＋
 * 管理者當場輸入的帳密試 bind。這裡是管理者對自己測試，失敗訊息可以顯示細節
 * （與一般登入一律「帳號或密碼錯誤」不同）。
 */
function bindAdTest() {
    const button = document.getElementById('ad-test-btn');

    button.addEventListener('click', async () => {
        const servers = collectAdServers();
        const resultEl = document.getElementById('ad-test-result');
        resultEl.replaceChildren();
        if (servers.length === 0) {
            resultEl.replaceChildren(statusNote('warning', '請至少輸入一台 AD 伺服器。'));
            return;
        }

        const account = document.getElementById('ad-test-account').value.trim();
        const password = document.getElementById('ad-test-password').value;
        if (!account || !password) {
            resultEl.replaceChildren(statusNote('warning', '請輸入測試帳號與密碼。'));
            return;
        }

        const restore = withBusy(button, '測試中');
        try {
            const result = await api.post('/api/admin/settings/ad-test', {
                servers,
                searchBase: document.getElementById('ad-search-base').value.trim() || null,
                searchFilter: document.getElementById('ad-search-filter').value.trim() || null,
                account,
                password
            }, { silent: true });

            resultEl.replaceChildren(statusNote(result.success ? 'success' : 'error', result.message));
        } catch (error) {
            resultEl.replaceChildren(statusNote('error', error?.message || '測試連線失敗。'));
        } finally {
            // 密碼欄不保留：每次測試都要求重新輸入，降低殘留在畫面上的機會
            document.getElementById('ad-test-password').value = '';
            restore();
        }
    });
}

/**
 * 測試寄信（docs/archive/FEEDBACK-15-PLAN.md 批次D）：用表單目前填的值（不需先儲存）試寄一封信。
 * 密碼欄留空時後端自動 fallback 已儲存的密文（見 SystemSettingsService.TestMail），
 * 這裡不需要另外提示——與「儲存」欄位共用同一套「留空＝沿用既有值」語意。
 */
function bindMailTest() {
    const button = document.getElementById('mail-test-btn');

    button.addEventListener('click', async () => {
        const recipients = collectMailRecipients();
        const resultEl = document.getElementById('mail-test-result');
        resultEl.replaceChildren();
        if (recipients.length === 0) {
            resultEl.replaceChildren(statusNote('warning', '請至少輸入一位收件人。'));
            return;
        }
        // 埠號清空不能被當成 0 送出：欄位標錯並停下
        const smtpPort = readNumberField('smtp-port', { required: true, integer: true, message: '請輸入 SMTP 埠號' });
        if (smtpPort === null) return;

        const restore = withBusy(button, '寄送中');
        try {
            const result = await api.post('/api/admin/settings/mail-test', {
                smtpServer: document.getElementById('smtp-server').value.trim(),
                smtpPort,
                smtpUseTls: document.getElementById('smtp-use-tls').checked,
                smtpAccount: document.getElementById('smtp-account').value.trim(),
                smtpPassword: document.getElementById('smtp-password').value || null,
                mailFrom: document.getElementById('mail-from').value.trim(),
                recipients,
                subjectTemplate: document.getElementById('mail-subject-template').value.trim(),
                bodyIntro: document.getElementById('mail-body-intro').value.trim()
            }, { silent: true });

            resultEl.replaceChildren(statusNote(result.success ? 'success' : 'error', result.message));
        } catch (error) {
            resultEl.replaceChildren(statusNote('error', error?.message || '測試寄信失敗。'));
        } finally {
            restore();
        }
    });
}

/**
 * AI 測試連線（批次 D F22-2）：沿用初始設定精靈的同一個同步探測（不看快取、重新探一次）。
 * 測的是已儲存的設定；探測結果文字是後端的固定中文，仍以 statusNote 的 textContent 呈現。
 */
function bindAiTest() {
    const button = document.getElementById('ai-test-btn');
    if (!button) return;

    button.addEventListener('click', async () => {
        const resultEl = document.getElementById('ai-test-result');
        resultEl.replaceChildren();
        const restore = withBusy(button, '測試中');
        try {
            const result = await api.post('/api/admin/setup/ai-probe', {}, { silent: true });
            const tone = result.isReady ? 'success' : result.status === 'NotConfigured' ? 'warning' : 'error';
            resultEl.replaceChildren(statusNote(tone, result.detail));
        } catch (error) {
            resultEl.replaceChildren(statusNote('error', error?.message || '測試連線失敗。'));
        } finally {
            restore();
        }
    });
}

/**
 * AI 進階參數「還原預設值」（docs/archive/FEEDBACK-10-PLAN.md §3）：出廠值由後端隨設定一起送來
 * （`aiAdvancedDefaults`，源頭是 Core 的 SystemSettings 屬性初始器），前端不硬編第二份數字。
 * 只填回欄位、不直接存檔——存檔仍走整頁單一 form 的「儲存」，未儲存提醒（trackUnsaved）
 * 因此會照常亮起，使用者反悔可以直接離開不套用。
 */
function bindAiAdvancedReset() {
    const button = document.getElementById('btn-ai-advanced-reset');

    button.addEventListener('click', () => {
        const defaults = current?.aiAdvancedDefaults;
        if (!defaults) {
            showSaveNote('warning', '尚未載入預設值，請重新整理頁面後再試。');
            return;
        }

        setNumber('ai-timeout-seconds', defaults.timeoutSeconds);
        setNumber('ai-retry-count', defaults.retryCount);
        setNumber('ai-retry-delay-seconds', defaults.retryDelaySeconds);
        setNumber('ai-json-retry-count', defaults.jsonRetryCount);
        setNumber('ai-max-tokens', defaults.maxTokens);
        setNumber('ai-deep-dive-max-tokens', defaults.deepDiveMaxTokens);
        setNumber('ai-frequency-penalty', defaults.frequencyPenalty);
        setNumber('ai-presence-penalty', defaults.presencePenalty);
        document.getElementById('ai-extra-request-fields').value = defaults.extraRequestFieldsJson ?? '';

        // 未儲存提醒不必手動觸發：這顆按鈕在 #settings-form 內，trackUnsaved 監聽的是表單的
        // click（不只 input），按下去本身就已標記為未儲存
        showSaveNote('info', '已填入出廠預設值，按「儲存」後才會生效。');
    });
}

function bindAiProvider() {
    document.getElementById('ai-provider')?.addEventListener('change', e => {
        // 位址欄語意隨 provider 改變（本機端點／OpenAI proxy／Azure endpoint），切換時清空，
        // 否則從 Local 切到雲端會把 localhost 位址一起存出去——請求根本沒出內網，申報卻說會
        const baseUrl = document.getElementById('ai-base-url');
        if (baseUrl) baseUrl.value = '';
        updateAiProviderFields(e.target.value);
    });
}

bindForm();
bindAiProvider();
bindAdTest();
bindMailTest();
bindAiTest();
bindAiAdvancedReset();
bindAiUsageReset();
// 單價欄位改動時即時更新估算金額（不必按儲存、不必打 API）
document.getElementById('ai-input-price')?.addEventListener('input', calcAndRenderCost);
document.getElementById('ai-output-price')?.addEventListener('input', calcAndRenderCost);
// AD 生效狀態同樣即時反映目前欄位內容，不必先儲存
document.getElementById('ad-auth-enabled')?.addEventListener('change', renderAdStatus);
document.getElementById('ad-servers')?.addEventListener('input', renderAdStatus);
document.getElementById('ad-servers')?.addEventListener('input', event =>
    prefill(document.getElementById('ad-search-base'), adBaseDn(event.target.value)));
bindBrandIcon();
const syncSmtpPortHint = bindSmtpPortHint({
    port: document.getElementById('smtp-port'),
    tls: document.getElementById('smtp-use-tls'),
    hint: document.getElementById('smtp-port-hint'),
    apply: document.getElementById('smtp-port-apply')
});
// #settings-tabs 在 <form> 外面，切頁籤的點擊不會冒泡進表單的 trackUnsaved 監聽器，
// 不需要額外排除——見 activateTabForElement 的說明
bindTabs(document.getElementById('settings-tabs'), {
    hash: true,
    onChange: name => { if (name === 'health') loadHealthTab(); }
});
bindFreshnessAck();
bindAdvancedSections();
// 資源守門的「預覽／自動偵測」兩顆鈕（docs/PRTG-SPEC.md §12）
bindGuardPreview();
unsaved = trackUnsaved(document.getElementById('settings-form'), {
    excludeSelector: '#ad-test-account, #ad-test-password, #ad-test-btn, #ad-test-result, ' +
        '#mail-test-btn, #mail-test-result, #ai-test-btn, #ai-test-result, #health-ack-until, #health-ack-btn'
});
load();
renderAlertToolsTable(document.getElementById('auto-dispatch-alert-tools'));

