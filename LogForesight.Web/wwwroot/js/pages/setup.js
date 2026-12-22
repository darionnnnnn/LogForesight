/**
 * 首次啟動精靈（回饋十八輪批次H）：checklist 即精靈骨架。
 *
 * 混合制：「完成」由後端依系統狀態自動判定（見 SetupReadinessService），畫面只讀不算；
 * 「跳過」由使用者手動決定、隨時可逆。每次載入都重新拉 /api/admin/setup/status——
 * 從其他頁按「前往設定」做完事回來，精靈頁本身沒有跨頁狀態同步的負擔，重新整理就拿到最新判定。
 */

import { api, getCurrentUser } from '../core/api.js';
import { adBaseDn, bindSmtpPortHint, prefill } from '../core/form-assist.js';
import { pollWhile } from '../core/async-guards.js';
import { appUrl } from '../core/paths.js';
import { toast, withBusy, guardLoad, button, linkButton, nameHelpButton } from '../core/ui.js';
import { roleText, statusNote, disclosure } from '../core/elements.js';
import { statusBadge } from '../core/format.js';
import { currentHashId, findByData } from '../core/selectors.js';

const stepsContainer = document.getElementById('setup-steps');
let status = null;
let settingsSnapshot = null;
let currentUser = null;   // 收件人帶入登入者 email 用

/**
 * 伺服器依一行一台 trim、去空白、去重
 */
export function parseServers(raw) {
    if (!raw) return [];
    const lines = raw.split('\n').map(s => s.trim()).filter(s => s.length > 0);
    return [...new Set(lines)];
}

/**
 * 收件人依一行一位 trim、去空白、去重
 */
export function parseRecipients(raw) {
    if (!raw) return [];
    const lines = raw.split('\n').map(s => s.trim()).filter(s => s.length > 0);
    return [...new Set(lines)];
}

/**
 * 組合 AI 設定 PUT payload，確保覆蓋最新設定中的 AI 欄位且不覆蓋其他管理者改動
 */
export function buildAiSettingsPayload(latest, { provider, baseUrl, model, azureDeployment, azureApiVersion, apiKey }) {
    return {
        ...latest,
        aiProvider: provider,
        aiBaseUrl: baseUrl,
        aiModel: model,
        aiAzureDeployment: azureDeployment,
        aiAzureApiVersion: azureApiVersion,
        aiApiKey: apiKey || null
    };
}

/**
 * 依 setup/status 回應判定 AI 步驟探活結果
 */
export function checkAiProbeResult(statusData) {
    const aiStep = statusData?.steps?.find(s => s.id === 'ai');
    return {
        isSuccess: Boolean(aiStep?.done),
        detail: aiStep?.detail || (aiStep?.done ? 'AI 服務連線測試成功，可正常提供白話摘要。' : 'AI 服務尚未就緒或連線測試失敗。')
    };
}

/**
 * 精靈步驟的深連結要把返回來源放在 hash 前面；否則 /settings#ad?from=setup
 * 會讓頁籤名稱變成「ad?from=setup」，共用 bindTabs 就找不到 ad。
 */
export function buildSetupTargetUrl(targetUrl) {
    const hashIndex = targetUrl.indexOf('#');
    const path = hashIndex >= 0 ? targetUrl.slice(0, hashIndex) : targetUrl;
    const hash = hashIndex >= 0 ? targetUrl.slice(hashIndex) : '';
    const separator = path.includes('?') ? '&' : '?';
    return appUrl(`${path}${separator}from=setup${hash}`);
}

const CLOUD_AI_DECLARATION = '分析時最多 500 則原始 log 訊息（可能含帳號名稱、來源 IP）會傳送至第三方服務。';

/**
 * 依選擇的 AI Provider 切換表單欄位顯示、標籤與必填提示
 */
export function updateAiProviderView(form, provider, { hasApiKey = false, declaration = '' } = {}) {
    const providerHint = form.querySelector('#setup-ai-provider-hint');
    const baseUrlWrap = form.querySelector('#setup-ai-base-url-wrap');
    const baseUrlLabel = form.querySelector('#setup-ai-base-url-label');
    const baseUrlInput = form.querySelector('#setup-ai-base-url');
    const baseUrlHint = form.querySelector('#setup-ai-base-url-hint');
    const modelWrap = form.querySelector('#setup-ai-model-wrap');
    const modelLabel = form.querySelector('#setup-ai-model-label');
    const modelInput = form.querySelector('#setup-ai-model');
    const azureDepWrap = form.querySelector('#setup-ai-azure-deployment-wrap');
    const azureVerWrap = form.querySelector('#setup-ai-azure-api-version-wrap');
    const apiKeyLabel = form.querySelector('#setup-ai-api-key-label');
    const apiKeyHint = form.querySelector('#setup-ai-api-key-hint');

    const textDeclaration = declaration || CLOUD_AI_DECLARATION;

    if (provider === 'OpenAi') {
        if (providerHint) providerHint.textContent = textDeclaration;
        baseUrlWrap?.classList.remove('d-none');
        if (baseUrlLabel) baseUrlLabel.textContent = 'API 位址（選填）';
        if (baseUrlInput) baseUrlInput.placeholder = 'https://api.openai.com';
        if (baseUrlHint) baseUrlHint.textContent = '留空使用官方端點，要走 proxy 才填。';
        modelWrap?.classList.remove('d-none');
        if (modelLabel) modelLabel.textContent = '模型名稱（必填）';
        if (modelInput) modelInput.placeholder = '例如 gpt-4o、gpt-4o-mini';
        azureDepWrap?.classList.add('d-none');
        azureVerWrap?.classList.add('d-none');
        if (apiKeyLabel) apiKeyLabel.textContent = 'API 金鑰（必填）';
    } else if (provider === 'AzureOpenAi') {
        if (providerHint) providerHint.textContent = textDeclaration;
        baseUrlWrap?.classList.remove('d-none');
        if (baseUrlLabel) baseUrlLabel.textContent = '端點位址（Endpoint，必填）';
        if (baseUrlInput) baseUrlInput.placeholder = 'https://your-resource.openai.azure.com/';
        if (baseUrlHint) baseUrlHint.textContent = '';
        modelWrap?.classList.add('d-none');
        azureDepWrap?.classList.remove('d-none');
        azureVerWrap?.classList.remove('d-none');
        if (apiKeyLabel) apiKeyLabel.textContent = 'API 金鑰（必填）';
    } else {
        if (providerHint) providerHint.textContent = '';
        baseUrlWrap?.classList.remove('d-none');
        if (baseUrlLabel) baseUrlLabel.textContent = 'API 位址';
        if (baseUrlInput) baseUrlInput.placeholder = '例如 http://localhost:8080';
        if (baseUrlHint) baseUrlHint.textContent = '';
        modelWrap?.classList.remove('d-none');
        if (modelLabel) modelLabel.textContent = '模型名稱';
        if (modelInput) modelInput.placeholder = 'local-model';
        azureDepWrap?.classList.add('d-none');
        azureVerWrap?.classList.add('d-none');
        if (apiKeyLabel) apiKeyLabel.textContent = 'API 金鑰（選填）';
    }

    if (apiKeyHint) {
        apiKeyHint.textContent = hasApiKey ? '已設定金鑰' : '';
        if (hasApiKey) apiKeyHint.classList.remove('d-none'); else apiKeyHint.classList.add('d-none');
    }
    const apiKeyInput = form.querySelector('#setup-ai-api-key');
    if (apiKeyInput) {
        apiKeyInput.placeholder = hasApiKey ? '留空＝沿用既有' : (provider === 'Local' ? '選填' : '');
    }
}

async function load() {
    const [statusData, settingsData, user] = await Promise.all([
        api.get('/api/admin/setup/status'),
        api.get('/api/admin/settings'),
        getCurrentUser()
    ]);
    currentUser = user;
    status = statusData;
    settingsSnapshot = settingsData;
    render();
    scheduleCheckingRecheck();

    // 深連結（§ URL 反映狀態）：重整或分享網址時捲到同一步
    const hashId = currentHashId();
    if (hashId) {
        const target = findByData('step-row', hashId);
        target?.scrollIntoView({ block: 'center', behavior: 'smooth' });
    }
}

const CHECKING_RECHECK_INTERVAL_MS = 3000;
const CHECKING_RECHECK_MAX_ATTEMPTS = 5;
let recheckTimer = null;

/** 就地更新單一步驟的圓點、徽章與說明文字；不碰表單，使用者已輸入的值不會被清掉 */
function updateStepInPlace(step) {
    const view = stepViews.get(step.id);
    if (!view) return;
    const meta = STEP_STATE_META[stepState(step)];
    view.dot.style.setProperty('--lf-swatch', meta.dot);
    view.badgeSlot.replaceChildren(statusBadge(meta.badgeText, meta.badgeVariant));
    view.detail.textContent = step.detail;
}

/**
 * 重抓回來的狀態：還在檢查中就不動畫面；有結果時，AI 表單沒被動過才整個重畫（成功後表單該消失、進度要更新），
 * 動過就只更新該步驟的徽章與說明（進度另外更新），避免清掉使用者正在輸入的欄位。
 */
function applyRecheckResult(latest) {
    status = latest;
    const ai = latest.steps.find(s => s.id === 'ai');
    if (!formCache.get('ai')?.dirty) {
        render();
        return;
    }
    renderProgress();
    if (ai) updateStepInPlace(ai);
}

/**
 * AI 步驟「檢查中」（站台尚無探測結果）時，每幾秒重抓一次狀態，最多 5 次；取得結果就依結果更新並停止。
 * 5 次仍沒有結果，徽章改成終態文字「尚未取得結果，請重新整理」。
 * 這是頁面開著就會送的背景請求，一律標 background，不延長閒置時限。
 */
function scheduleCheckingRecheck() {
    recheckTimer?.stop();
    recheckTimer = null;
    recheckExhausted = false;
    if (!status?.steps?.some(s => s.checking)) return;

    let attempts = 0;
    recheckTimer = pollWhile(async () => {
        attempts += 1;
        const latest = await api.get('/api/admin/setup/status', { silent: true, background: true }).catch(() => null);
        if (latest && !latest.steps.some(s => s.checking)) {
            applyRecheckResult(latest);
            recheckTimer = null;
            return false;
        }
        if (attempts >= CHECKING_RECHECK_MAX_ATTEMPTS) {
            recheckExhausted = true;
            const ai = status.steps.find(s => s.checking);
            if (ai) updateStepInPlace(ai);
            recheckTimer = null;
            return false;
        }
    }, CHECKING_RECHECK_INTERVAL_MS);
}

function render() {
    renderProgress();
    renderSteps();
    renderSettledCard();
}

function renderProgress() {
    const total = status.steps.length;
    const done = status.steps.filter(s => s.done).length;
    const skipped = status.steps.filter(s => s.skipped && !s.done).length;
    const settled = done + skipped;

    document.getElementById('setup-progress-text').textContent = `${settled} / ${total} 步已完成`;
    document.getElementById('setup-progress-detail').textContent =
        skipped > 0 ? `已完成 ${done} 步，跳過 ${skipped} 步` : `已完成 ${done} 步`;

    const bar = document.getElementById('setup-progress-bar');
    bar.classList.add('lf-progress-fill');
    bar.style.setProperty('--lf-progress', `${total === 0 ? 0 : Math.round((settled / total) * 100)}%`);
    bar.classList.toggle('bg-success', settled === total && total > 0);
}

// 三態共用一份定義（回饋十八輪體檢輪修正）：狀態字典 dot 顏色與 lf-badge 變體都從同一個
// stepState() 結果查表，兩者不會各自判斷而彼此漂移。dot 顏色走樣式表 tokens（終檢輪修正：
// 原本硬編字面值，樣式表 換色時這裡會漂移）。
const STEP_STATE_META = {
    done: { dot: 'var(--lf-success)', badgeVariant: 'success', badgeText: '已完成' },
    skipped: { dot: 'var(--lf-gray-400)', badgeVariant: 'secondary', badgeText: '已跳過' },
    pending: { dot: 'var(--lf-gray-200)', badgeVariant: 'warning', badgeText: '待設定' },
    // 站台剛啟動、AI 探測還沒回來：不是「待設定」，也不是已完成
    checking: { dot: 'var(--lf-gray-200)', badgeVariant: 'neutral', badgeText: '檢查中' },
    // 重抓到上限仍沒有結果：終態文字，不一直停在「檢查中」
    checkTimeout: { dot: 'var(--lf-gray-200)', badgeVariant: 'secondary', badgeText: '尚未取得結果，請重新整理' }
};

// 每個步驟的可就地更新的畫面節點（重抓結果回來時只更新這些，不重畫整個精靈、不清掉使用者已輸入的表單）
const stepViews = new Map();   // stepId → { dot, badgeSlot, detail }
let recheckExhausted = false;  // 重抓到上限仍沒有結果
const formCache = new Map();   // stepId → { form, dirty }：動過的表單重畫時沿用，輸入不會不見
const openChoice = new Map();  // stepId → 使用者自己展開（含網址指定）或收起的結果
if (currentHashId()) openChoice.set(currentHashId(), true);

/**
 * 就地表單：只有目前要做的步驟（第一個未完成）自動攤開，其他步驟給「展開設定」。
 * 使用者自己展開過、或填過內容的表單不自動收起。
 */
function inlineFormNodes(stepId, createForm, isCurrent) {
    let entry = formCache.get(stepId);
    // 沒動過的表單重建，帶入最新的設定值
    if (!entry?.dirty) {
        const created = { form: createForm(), dirty: false };
        const markDirty = () => { created.dirty = true; };
        created.form.addEventListener('input', markDirty);
        created.form.addEventListener('change', markDirty);
        // 按了測試鈕也算動過：測試進行中遇到重畫，結果才不會寫到已離開畫面的舊表單
        created.form.addEventListener('click', event => { if (event.target.closest?.('button')) markDirty(); });
        formCache.set(stepId, created);
        entry = created;
    }

    const open = openChoice.get(stepId) ?? (isCurrent || entry.dirty);
    entry.form.classList.toggle('d-none', !open);
    if (isCurrent && !openChoice.has(stepId)) return [entry.form];

    const toggle = disclosure('展開設定', entry.form, {
        expanded: open,
        className: 'mt-2',
        onToggle: expanded => openChoice.set(stepId, expanded)
    });
    return [toggle, entry.form];
}

function renderSteps() {
    const focused = document.activeElement;
    const current = status.steps.find(s => !s.done && !s.skipped);
    stepsContainer.replaceChildren();
    stepViews.clear();

    const list = document.createElement('div');
    list.className = 'list-group list-group-flush';

    status.steps.forEach((step, index) => {
        const row = document.createElement('div');
        row.className = 'list-group-item py-3';
        row.dataset.stepRow = step.id;
        row.id = `step-${step.id}`;

        const top = document.createElement('div');
        top.className = 'd-flex align-items-start gap-3';

        const meta = STEP_STATE_META[stepState(step)];

        const dot = document.createElement('span');
        dot.className = 'rounded-circle flex-shrink-0 mt-1 d-inline-block lf-swatch lf-swatch--lg';
        dot.style.setProperty('--lf-swatch', meta.dot);

        const body = document.createElement('div');
        body.className = 'flex-grow-1';

        const titleRow = document.createElement('div');
        titleRow.className = 'd-flex align-items-center gap-2 flex-wrap';

        titleRow.appendChild(roleText('lf-text-title', `${index + 1}. ${step.title}`));

        const badgeSlot = document.createElement('span');
        badgeSlot.appendChild(statusBadge(meta.badgeText, meta.badgeVariant));
        titleRow.appendChild(badgeSlot);
        body.appendChild(titleRow);

        const detail = document.createElement('div');
        detail.className = 'lf-text-meta mt-1';
        detail.textContent = step.detail;
        body.appendChild(detail);
        stepViews.set(step.id, { dot, badgeSlot, detail });

        let createForm = null;
        if (step.id === 'ad' && !step.done) {
            createForm = () => renderAdInlineForm(step);
        } else if (step.id === 'mail' && !step.done) {
            createForm = () => renderMailInlineForm(step);
        } else if (step.id === 'ai' && !step.done && !step.skipped) {
            createForm = () => renderAiInlineForm(step);
        }

        if (createForm) {
            body.append(...inlineFormNodes(step.id, createForm, step.id === current?.id));
        } else {
            formCache.delete(step.id);
            if (step.missing?.length > 0) body.appendChild(renderDispatchMissing(step.missing));
        }

        const actions = document.createElement('div');
        actions.className = 'd-flex gap-2 mt-2';

        if (step.targetUrl && !step.done && step.id !== 'ad' && step.id !== 'mail' && step.id !== 'ai') {
            actions.appendChild(linkButton('前往設定', buildSetupTargetUrl(step.targetUrl), { variant: 'primary' }));
        }

        if (step.canSkip && !step.done) {
            const skipButton = button(step.skipped ? '取消跳過' : '跳過此步', { variant: 'outline-secondary', onClick: () => toggleSkip(step, skipButton) });
            actions.appendChild(skipButton);
        }

        if (actions.children.length > 0) body.appendChild(actions);

        top.append(dot, body);
        row.appendChild(top);
        list.appendChild(row);
    });

    stepsContainer.appendChild(list);
    // 沿用的表單搬回畫面後，游標留在原本的欄位
    if (focused?.isConnected) focused.focus?.();
}

/** 測試與儲存的結果訊息：statusNote 取代整格內容（error 帶 role=alert）；type 為 null 時清空 */
function showNote(el, type, text) {
    el.replaceChildren(...(type ? [statusNote(type, text)] : []));
}

function renderAdInlineForm(step) {
    const template = document.getElementById('setup-ad-template');
    const form = template.content.firstElementChild.cloneNode(true);
    // layout.js 只在頁面載入時掃描一次 popover；範本複製出來的 ? 要自行初始化
    for (const el of form.querySelectorAll('[data-bs-toggle="popover"]')) {
        if (el.classList.contains('lf-help')) nameHelpButton(el);
        new bootstrap.Popover(el, { trigger: 'hover focus', html: false });
    }

    const enabledCheckbox = form.querySelector('#setup-ad-auth-enabled');
    const serversInput = form.querySelector('#setup-ad-servers');
    const searchBaseInput = form.querySelector('#setup-ad-search-base');
    const searchFilterInput = form.querySelector('#setup-ad-search-filter');
    const accountInput = form.querySelector('#setup-ad-test-account');
    const passwordInput = form.querySelector('#setup-ad-test-password');
    const testBtn = form.querySelector('#setup-ad-test-btn');
    const testResult = form.querySelector('#setup-ad-test-result');
    const saveBtn = form.querySelector('#setup-ad-save-btn');
    const saveFeedback = form.querySelector('#setup-ad-save-feedback');

    enabledCheckbox.checked = Boolean(settingsSnapshot?.adAuthEnabled);
    serversInput.value = (settingsSnapshot?.adServers ?? []).join('\n');
    searchBaseInput.value = settingsSnapshot?.adSearchBase ?? '';
    searchFilterInput.value = settingsSnapshot?.adSearchFilter ?? '';
    serversInput.addEventListener('input', () => prefill(searchBaseInput, adBaseDn(serversInput.value)));
    accountInput.value = '';
    passwordInput.value = '';
    passwordInput.setAttribute('autocomplete', 'off');
    testBtn.type = 'button';
    saveBtn.type = 'button';

    testBtn.addEventListener('click', async () => {
        showNote(testResult, null);

        const servers = parseServers(serversInput.value);
        const account = accountInput.value.trim();
        const password = passwordInput.value;

        if (servers.length === 0) {
            showNote(testResult, 'error', '請至少輸入一台 AD 伺服器。');
            serversInput.focus();
            return;
        }
        if (!account) {
            showNote(testResult, 'error', '請輸入測試帳號。');
            accountInput.focus();
            return;
        }
        if (!password) {
            showNote(testResult, 'error', '請輸入測試密碼。');
            passwordInput.focus();
            return;
        }

        const searchBase = searchBaseInput.value.trim();
        const searchFilter = searchFilterInput.value.trim();

        const restore = withBusy(testBtn, '測試中');
        try {
            const result = await api.post('/api/admin/settings/ad-test', {
                servers,
                searchBase,
                searchFilter,
                account,
                password
            });
            showNote(testResult, result.success ? 'success' : 'error', result.message);
        } catch (err) {
            // API exception 由 api.js 顯示（api.js 自動 toast），但表單不可清空
            showNote(testResult, 'error', err?.message || '測試連線失敗。');
        } finally {
            restore();
        }
    });

    saveBtn.addEventListener('click', async () => {
        showNote(saveFeedback, null);

        const adAuthEnabled = enabledCheckbox.checked;
        const adServers = parseServers(serversInput.value);
        const adSearchBase = searchBaseInput.value.trim();
        const adSearchFilter = searchFilterInput.value.trim();

        if (adAuthEnabled && adServers.length === 0) {
            showNote(saveFeedback, 'error', '啟用 AD 驗證時，請至少輸入一台 AD 伺服器。');
            serversInput.focus();
            return;
        }

        const restore = withBusy(saveBtn, '儲存中');
        try {
            const latest = await api.get('/api/admin/settings');
            const payload = {
                ...latest,
                adAuthEnabled,
                adServers,
                adSearchBase,
                adSearchFilter
            };
            await api.put('/api/admin/settings', { ...payload, expectedRevision: latest.revision });
            toast('已儲存 AD 驗證設定', 'success');
            await load();
            const nextIncomplete = status?.steps?.find(s => !s.done && !s.skipped) || status?.steps?.find(s => !s.done);
            if (nextIncomplete) {
                const target = findByData('step-row', nextIncomplete.id);
                target?.scrollIntoView({ block: 'center', behavior: 'smooth' });
            }
        } catch (err) {
            showNote(saveFeedback, 'error', err?.message || '儲存設定失敗。');
        } finally {
            restore();
        }
    });

    return form;
}

function renderMailInlineForm(step) {
    const template = document.getElementById('setup-mail-template');
    const form = template.content.firstElementChild.cloneNode(true);

    const enabledCheckbox = form.querySelector('#setup-mail-enabled');
    const smtpServerInput = form.querySelector('#setup-smtp-server');
    const smtpPortInput = form.querySelector('#setup-smtp-port');
    const smtpUseTlsCheckbox = form.querySelector('#setup-smtp-use-tls');
    const smtpAccountInput = form.querySelector('#setup-smtp-account');
    const smtpPasswordInput = form.querySelector('#setup-smtp-password');
    const mailFromInput = form.querySelector('#setup-mail-from');
    const mailRecipientsInput = form.querySelector('#setup-mail-recipients');
    const mailOnRunCompletedCheckbox = form.querySelector('#setup-mail-on-run-completed');
    const testBtn = form.querySelector('#setup-mail-test-btn');
    const testResult = form.querySelector('#setup-mail-test-result');
    const saveBtn = form.querySelector('#setup-mail-save-btn');
    const saveFeedback = form.querySelector('#setup-mail-save-feedback');

    enabledCheckbox.checked = Boolean(settingsSnapshot?.mailEnabled);
    smtpServerInput.value = settingsSnapshot?.smtpServer ?? '';
    smtpPortInput.value = settingsSnapshot?.smtpPort || 25;
    smtpUseTlsCheckbox.checked = Boolean(settingsSnapshot?.smtpUseTls);
    smtpAccountInput.value = settingsSnapshot?.smtpAccount ?? '';
    smtpPasswordInput.value = '';
    smtpPasswordInput.setAttribute('autocomplete', 'off');
    mailFromInput.value = settingsSnapshot?.mailFrom ?? '';
    mailRecipientsInput.value = (settingsSnapshot?.mailRecipients ?? []).join('\n');
    prefill(mailRecipientsInput, currentUser?.email);
    mailOnRunCompletedCheckbox.checked = Boolean(settingsSnapshot?.mailOnRunCompleted);
    bindSmtpPortHint({
        port: smtpPortInput,
        tls: smtpUseTlsCheckbox,
        hint: form.querySelector('#setup-smtp-port-hint'),
        apply: form.querySelector('#setup-smtp-port-apply')
    });
    testBtn.type = 'button';
    saveBtn.type = 'button';

    // 代勾只做一次：使用者取消勾選後再測試，不能又被勾回
    let triggersAutoChecked = false;

    testBtn.addEventListener('click', async () => {
        showNote(testResult, null);

        const smtpServer = smtpServerInput.value.trim();
        const portVal = smtpPortInput.value.trim();
        const smtpPort = Number(portVal);
        const smtpUseTls = smtpUseTlsCheckbox.checked;
        const smtpAccount = smtpAccountInput.value.trim();
        const smtpPassword = smtpPasswordInput.value;
        const mailFrom = mailFromInput.value.trim();
        const recipients = parseRecipients(mailRecipientsInput.value);

        if (!smtpServer) {
            showNote(testResult, 'error', '請輸入 SMTP 伺服器。');
            smtpServerInput.focus();
            return;
        }

        if (!portVal || !Number.isInteger(smtpPort) || smtpPort < 1 || smtpPort > 65535) {
            showNote(testResult, 'error', 'SMTP Port 必須介於 1~65535。');
            smtpPortInput.focus();
            return;
        }

        if (!mailFrom) {
            showNote(testResult, 'error', '請輸入寄件人。');
            mailFromInput.focus();
            return;
        }

        if (recipients.length === 0) {
            showNote(testResult, 'error', '請至少輸入一位收件人。');
            mailRecipientsInput.focus();
            return;
        }

        const restore = withBusy(testBtn, '寄送中');
        try {
            const result = await api.post('/api/admin/settings/mail-test', {
                smtpServer,
                smtpPort,
                smtpUseTls,
                smtpAccount,
                smtpPassword: smtpPassword || null,
                mailFrom,
                recipients,
                subjectTemplate: settingsSnapshot?.mailSubjectTemplate ?? '',
                bodyIntro: settingsSnapshot?.mailBodyIntro ?? ''
            }, { silent: true });
            let message = result.message;
            const hasTrigger = mailOnRunCompletedCheckbox.checked || Boolean(settingsSnapshot?.mailDailyEnabled
                || settingsSnapshot?.mailWeeklyEnabled || settingsSnapshot?.mailUrgentEnabled);
            if (result.success && !hasTrigger && !triggersAutoChecked) {
                triggersAutoChecked = true;
                enabledCheckbox.checked = true;
                mailOnRunCompletedCheckbox.checked = true;
                // 代勾也算動過這張表單：重畫清單時保留，不會勾了又不見
                enabledCheckbox.dispatchEvent(new Event('change', { bubbles: true }));
                message += ' 已勾選「啟用郵件通知」與「執行摘要」，按「儲存並繼續」才生效。';
            }
            showNote(testResult, result.success ? 'success' : 'error', message);
        } catch (err) {
            showNote(testResult, 'error', err?.message || '測試寄信失敗。');
        } finally {
            restore();
        }
    });

    saveBtn.addEventListener('click', async () => {
        showNote(saveFeedback, null);

        const mailEnabled = enabledCheckbox.checked;
        const smtpServer = smtpServerInput.value.trim();
        const portVal = smtpPortInput.value.trim();
        const smtpPort = Number(portVal);
        const smtpUseTls = smtpUseTlsCheckbox.checked;
        const smtpAccount = smtpAccountInput.value.trim();
        const smtpPassword = smtpPasswordInput.value;
        const mailFrom = mailFromInput.value.trim();
        const mailRecipients = parseRecipients(mailRecipientsInput.value);
        const mailOnRunCompleted = mailOnRunCompletedCheckbox.checked;

        if (!portVal || !Number.isInteger(smtpPort) || smtpPort < 1 || smtpPort > 65535) {
            showNote(saveFeedback, 'error', 'SMTP Port 必須介於 1~65535。');
            smtpPortInput.focus();
            return;
        }

        if (mailEnabled) {
            if (!smtpServer) {
                showNote(saveFeedback, 'error', '請輸入 SMTP 伺服器。');
                smtpServerInput.focus();
                return;
            }

            if (!mailFrom) {
                showNote(saveFeedback, 'error', '請輸入寄件人。');
                mailFromInput.focus();
                return;
            }

            if (mailRecipients.length === 0) {
                showNote(saveFeedback, 'error', '請至少輸入一位收件人。');
                mailRecipientsInput.focus();
                return;
            }
        }

        const restore = withBusy(saveBtn, '儲存中');
        try {
            const latest = await api.get('/api/admin/settings');

            if (mailEnabled) {
                const hasAnyTrigger = mailOnRunCompleted || Boolean(latest?.mailDailyEnabled || latest?.mailWeeklyEnabled || latest?.mailUrgentEnabled);
                if (!hasAnyTrigger) {
                    showNote(saveFeedback, 'error', '請至少勾選一項通知觸發（請勾選「執行摘要」）。');
                    mailOnRunCompletedCheckbox.focus();
                    return;
                }
            }

            const payload = {
                ...latest,
                mailEnabled,
                smtpServer,
                smtpPort,
                smtpUseTls,
                smtpAccount,
                smtpPassword: smtpPassword || null,
                mailFrom,
                mailRecipients,
                mailOnRunCompleted
            };

            await api.put('/api/admin/settings', { ...payload, expectedRevision: latest.revision });
            toast('已儲存郵件通知設定', 'success');
            await load();
            const nextIncomplete = status?.steps?.find(s => !s.done && !s.skipped) || status?.steps?.find(s => !s.done);
            if (nextIncomplete) {
                const target = findByData('step-row', nextIncomplete.id);
                target?.scrollIntoView({ block: 'center', behavior: 'smooth' });
            }
        } catch (err) {
            showNote(saveFeedback, 'error', err?.message || '儲存設定失敗。');
        } finally {
            restore();
        }
    });

    return form;
}

function renderAiInlineForm(step) {
    const template = document.getElementById('setup-ai-template');
    const form = template.content.firstElementChild.cloneNode(true);

    const providerSelect = form.querySelector('#setup-ai-provider');
    const baseUrlInput = form.querySelector('#setup-ai-base-url');
    const modelInput = form.querySelector('#setup-ai-model');
    const azureDepInput = form.querySelector('#setup-ai-azure-deployment');
    const azureVerInput = form.querySelector('#setup-ai-azure-api-version');
    const apiKeyInput = form.querySelector('#setup-ai-api-key');
    const apiKeyHint = form.querySelector('#setup-ai-api-key-hint');
    const saveTestBtn = form.querySelector('#setup-ai-save-test-btn');
    const feedback = form.querySelector('#setup-ai-feedback');

    const currentProvider = settingsSnapshot?.aiProvider || 'Local';
    providerSelect.value = currentProvider;
    baseUrlInput.value = settingsSnapshot?.aiBaseUrl ?? '';
    modelInput.value = settingsSnapshot?.aiModel ?? '';
    azureDepInput.value = settingsSnapshot?.aiAzureDeployment ?? '';
    azureVerInput.value = settingsSnapshot?.aiAzureApiVersion || azureVerInput.dataset.default || '';
    apiKeyInput.value = '';
    apiKeyInput.setAttribute('autocomplete', 'off');
    saveTestBtn.type = 'button';

    const updateFields = p => updateAiProviderView(form, p, {
        hasApiKey: Boolean(settingsSnapshot?.aiHasApiKey)
    });

    providerSelect.addEventListener('change', e => {
        updateFields(e.target.value);
    });

    updateFields(currentProvider);

    saveTestBtn.addEventListener('click', async () => {
        showNote(feedback, null);

        const provider = providerSelect.value;
        const baseUrl = baseUrlInput.value.trim();
        const model = modelInput.value.trim();
        const azureDeployment = azureDepInput.value.trim();
        const azureApiVersion = azureVerInput.value.trim();
        const apiKey = apiKeyInput.value;
        const hasApiKey = Boolean(apiKey || settingsSnapshot?.aiHasApiKey);

        if (provider === 'OpenAi') {
            if (!hasApiKey) {
                showNote(feedback, 'error', '使用 OpenAI 官方 API 時，請輸入 API 金鑰。');
                apiKeyInput.focus();
                return;
            }
            if (!model) {
                showNote(feedback, 'error', '使用 OpenAI 官方 API 時，請輸入模型名稱。');
                modelInput.focus();
                return;
            }
        } else if (provider === 'AzureOpenAi') {
            if (!baseUrl) {
                showNote(feedback, 'error', '使用 Azure OpenAI 時，請輸入端點位址。');
                baseUrlInput.focus();
                return;
            }
            if (!azureDeployment) {
                showNote(feedback, 'error', '使用 Azure OpenAI 時，請輸入部署名稱。');
                azureDepInput.focus();
                return;
            }
            if (!azureApiVersion) {
                showNote(feedback, 'error', '使用 Azure OpenAI 時，請輸入 API 版本。');
                azureVerInput.focus();
                return;
            }
            if (!hasApiKey) {
                showNote(feedback, 'error', '使用 Azure OpenAI 時，請輸入 API 金鑰。');
                apiKeyInput.focus();
                return;
            }
        }

        const restore = withBusy(saveTestBtn, '儲存並測試中');
        try {
            const latest = await api.get('/api/admin/settings');
            const payload = buildAiSettingsPayload(latest, {
                provider,
                baseUrl,
                model,
                azureDeployment,
                azureApiVersion,
                apiKey
            });
            await api.put('/api/admin/settings', { ...payload, expectedRevision: latest.revision });
            settingsSnapshot = await api.get('/api/admin/settings');

            // 明確的同步探測（不看快取、這一次的結果）；狀態端點只回上次探測結果，不能拿它判斷剛存的設定
            await api.post('/api/admin/setup/ai-probe', {}, { silent: true });
            const newStatus = await api.get('/api/admin/setup/status');
            const { isSuccess, detail } = checkAiProbeResult(newStatus);

            if (isSuccess) {
                toast('已儲存 AI 服務設定且連線測試成功', 'success');
                await load();
                const nextIncomplete = status?.steps?.find(s => !s.done && !s.skipped) || status?.steps?.find(s => !s.done);
                if (nextIncomplete) {
                    const target = findByData('step-row', nextIncomplete.id);
                    target?.scrollIntoView({ block: 'center', behavior: 'smooth' });
                }
            } else {
                showNote(feedback, 'error', `儲存成功但連線測試失敗：${detail}`);
                if (apiKeyHint) {
                    apiKeyHint.textContent = settingsSnapshot?.aiHasApiKey ? '已設定金鑰' : '';
                    if (settingsSnapshot?.aiHasApiKey) apiKeyHint.classList.remove('d-none'); else apiKeyHint.classList.add('d-none');
                }
            }
        } catch (err) {
            showNote(feedback, 'error', err?.message || '儲存或測試 AI 設定失敗。');
        } finally {
            restore();
        }
    });

    return form;
}

/**
 * 「處理人員與派工」還缺的項目：說明與連結沿用派工就緒檢查，這裡不另寫條件。
 * 缺的是自動派工開關時，由管理員在這裡按下才開；旁邊可先看會派出哪些。
 */
function renderDispatchMissing(missing) {
    const list = document.createElement('div');
    list.className = 'd-grid gap-2 mt-2';
    missing.forEach((item, index) => {
        const block = document.createElement('div');
        const detail = document.createElement('div');
        detail.textContent = item.detail;
        const actions = document.createElement('div');
        actions.className = 'd-flex flex-wrap gap-2 mt-1';
        block.append(detail, actions);

        // 一個步驟至多一顆主要按鈕：給第一個缺項
        const variant = index === 0 ? 'primary' : 'outline-secondary';
        const fixUrl = buildSetupTargetUrl(item.fixUrl);
        if (item.id === 'auto-dispatch-off') {
            const feedback = document.createElement('div');
            const enableButton = button('開啟自動派工', { variant, onClick: () => enableAutoDispatch(enableButton, feedback) });
            actions.append(enableButton,
                linkButton('先看會派出哪些', buildSetupTargetUrl('/work-orders?section=dispatchable#gaps'), { variant: 'outline-secondary' }),
                linkButton(item.fixLabel, fixUrl, { variant: 'outline-secondary' }));
            block.appendChild(feedback);
        } else {
            actions.appendChild(linkButton(item.fixLabel, fixUrl, { variant }));
        }
        list.appendChild(block);
    });
    return list;
}

async function enableAutoDispatch(enableButton, feedback) {
    showNote(feedback, null);
    const restore = withBusy(enableButton, '開啟中');
    try {
        const latest = await api.get('/api/admin/settings');
        await api.put('/api/admin/settings', { ...latest, autoDispatchEnabled: true, expectedRevision: latest.revision });
        toast('已開啟自動派工', 'success');
        await load();
    } catch (err) {
        showNote(feedback, 'error', err?.message || '開啟自動派工失敗。');
    } finally {
        restore();
    }
}

function stepState(step) {
    if (step.done) return 'done';
    if (step.skipped) return 'skipped';
    if (step.checking) return recheckExhausted ? 'checkTimeout' : 'checking';
    return 'pending';
}

async function toggleSkip(step, skipButton) {
    const restore = withBusy(skipButton, '處理中');
    try {
        status = await api.post(`/api/admin/setup/skip/${encodeURIComponent(step.id)}`, { skipped: !step.skipped });
        render();
    } catch {
        // 錯誤已由 api.js 顯示
    } finally {
        restore();
    }
}

function renderSettledCard() {
    const card = document.getElementById('setup-settled-card');
    const checkbox = document.getElementById('setup-hidden-checkbox');

    card.classList.toggle('d-none', !status.allSettled);
    if (!status.allSettled) return;

    checkbox.checked = status.hidden;
    checkbox.onchange = async () => {
        const wanted = checkbox.checked;
        checkbox.disabled = true;
        try {
            status = await api.post('/api/admin/setup/hidden', { hidden: wanted });
            toast(wanted ? '已隱藏啟動精靈入口' : '已重新顯示啟動精靈入口', 'success');
        } catch {
            checkbox.checked = !wanted;
        } finally {
            checkbox.disabled = false;
        }
    };
}

window.addEventListener('hashchange', () => {
    const stepId = currentHashId();
    openChoice.set(stepId, true);
    if (status) renderSteps();
    findByData('step-row', stepId)?.scrollIntoView({ block: 'center', behavior: 'smooth' });
});

guardLoad(stepsContainer, load);
