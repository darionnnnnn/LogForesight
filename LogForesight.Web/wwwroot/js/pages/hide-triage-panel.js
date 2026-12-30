/**
 * 「不再顯示這個問題…」分流面板（第 81 輪批次 N，F16-1）：三個問句 → 套用既有機制，先說後果再套用。
 * 對照表與判定都在 core/hide-triage.js（純資料、有測試逐格固定）；這裡只負責畫面與送出。
 *
 * 一個 modal、問答全部就地展開（Bootstrap 5.3 不能疊開第二層）；問題查詢「依問題」視角與交辦單頁兩個入口共用這一份，
 * 與靜音 modal 同一個分工理由（issue-mute-modal.js）。入口需要 Maintain：後端三個端點本來就都要它。
 */

import { api, getCurrentUser, hasCapability } from '../core/api.js';
import { toast, withBusy, showDetailModal, button, searchableHostSelect } from '../core/ui.js';
import { holdOpening, reportSaveFailure } from '../core/modal-guard.js';
import { statusNote, roleText } from '../core/elements.js';
import { exclusive, createSeqGuard } from '../core/async-guards.js';
import {
    TRIAGE_DURATIONS, TRIAGE_SCOPES, TRIAGE_ORDERS, TRIAGE_CONCLUSIONS, TRIAGE_MECHANISM_NAMES,
    scopeAvailability, ordersAvailability, coerceOrders, validateTriage, buildTriagePlan, triageSummary, applyTriage
} from '../core/hide-triage.js';
import { loadActiveOrders, loadCurrentMute, muteEndDate, dateOnly, MUTE_UNKNOWN_TEXT } from './issue-mute-modal.js';
import { reveal, swap } from '../core/motion.js';
import { submitSuppression, existingSuppressionText } from '../core/suppression-post.js';

/** 暫時的天數選項（預設 7 天）；後端上限 365 */
const DAY_CHOICES = [1, 7, 30, 90, 180, 365];
const DEFAULT_DAYS = 7;

/** 分段控制：互斥單選，選項可個別停用（停用的選項不能點，理由由呼叫端另行顯示） */
function segmented(label, options, { value, onChange }) {
    const wrap = document.createElement('div');
    wrap.className = 'mb-3 lf-swap';
    const title = document.createElement('div');
    title.className = 'form-label lf-text-label';
    title.textContent = label;
    const group = document.createElement('div');
    group.className = 'btn-group btn-group-sm';
    group.setAttribute('role', 'group');
    group.setAttribute('aria-label', label);
    const buttons = new Map();
    for (const option of options) {
        const btn = button(option.label, { variant: 'outline-secondary', title: option.hint, onClick: () => onChange(option.value) });
        buttons.set(option.value, btn);
        group.appendChild(btn);
    }
    const note = document.createElement('div');
    note.className = 'lf-hint mt-1';
    wrap.append(title, group, note);

    // 按鈕下面的說明行數會跟著答案變：自己是一個外框，下面的欄位才不會瞬間移位
    function sync(current, availability) {
        swap(wrap, () => apply(current, availability));
    }

    function apply(current, availability = () => ({ available: true })) {
        const reasons = [];
        for (const option of options) {
            const btn = buttons.get(option.value);
            const state = availability(option.value);
            const selected = option.value === current;
            btn.disabled = !state.available;
            btn.classList.toggle('active', selected);
            btn.setAttribute('aria-pressed', selected ? 'true' : 'false');
            if (!state.available && state.reason) reasons.push(`「${option.label}」不能選：${state.reason}`);
        }
        const hint = options.find(o => o.value === current)?.hint ?? '';
        note.replaceChildren();
        note.textContent = reasons.length > 0 ? reasons.join(' ') : hint;
    }
    return { element: wrap, sync };
}

/**
 * @param {object} options
 * @param {string} options.source 問題來源
 * @param {number} options.eventId 事件 ID
 * @param {string} options.issueLabel 顯示用的問題標籤
 * @param {string|null} [options.ruleId] 這個問題對得到的規則（沒有規則就不能只對群組或單一主機設定）
 * @param {() => void} [options.onApplied] 套用成功後的重新載入
 */
async function buildHideTriagePanel({ source, eventId, issueLabel, ruleId = null, onApplied }) {
    let user;
    try {
        user = await getCurrentUser();
    } catch {
        return;
    }
    if (!hasCapability(user, 'Maintain')) return;

    const [active, currentMute] = await Promise.all([
        loadActiveOrders(source, eventId),
        loadCurrentMute(source, eventId)
    ]);
    const canClose = hasCapability(user, 'Assign') && hasCapability(user, 'Handle');
    // 進行中的單超過一頁（100 張）時逐張代為結案會漏掉；寧可不提供也不做一半
    const ordersTruncated = active.orders > active.ids.length;
    const ctx = {
        source, eventId, issueLabel, ruleId,
        activeOrders: active.orders, orderIds: active.ids,
        canClose: canClose && !ordersTruncated
    };

    const answers = { duration: 'temporary', scope: 'site', orders: 'pause' };
    const params = { days: DEFAULT_DAYS, reason: '', hostGroupId: '', host: '', groupName: '', conclusion: TRIAGE_CONCLUSIONS[0].value };
    let groups = null;   // null＝尚未載入；[] 載入失敗或沒有

    let modal = null;
    const body = document.createElement('div');
    const form = document.createElement('form');
    body.appendChild(form);

    const lead = document.createElement('div');
    lead.className = 'lf-hint mb-3';
    lead.textContent = '回答三個問題，系統會選對應的做法並先說明後果，確認後才套用。六種做法的差別見問題查詢頁的比較表。';
    form.appendChild(lead);

    // ── 1. 多久 ───────────────────────────────────────────────────────────
    const duration = segmented('多久', TRIAGE_DURATIONS, {
        value: answers.duration,
        onChange: value => { answers.duration = value; refresh(); }
    });
    const daysWrap = document.createElement('div');
    daysWrap.className = 'mb-3';
    const daysLabel = document.createElement('label');
    daysLabel.className = 'form-label lf-text-label';
    daysLabel.textContent = '天數';
    const daysSelect = document.createElement('select');
    daysSelect.className = 'form-select form-select-sm w-auto';
    daysLabel.htmlFor = daysSelect.id = `lf-triage-days-${Math.random().toString(36).slice(2, 8)}`;
    for (const days of DAY_CHOICES) {
        const option = document.createElement('option');
        option.value = String(days);
        option.textContent = days === 1 ? '1 天' : `${days} 天`;
        if (days === DEFAULT_DAYS) option.selected = true;
        daysSelect.appendChild(option);
    }
    daysSelect.addEventListener('change', () => { params.days = Number(daysSelect.value) || DEFAULT_DAYS; refresh(); });
    daysWrap.append(daysLabel, daysSelect);
    // 外框各只包一段會換的內容：包進不換的按鈕組或原因欄，它們第一格就瞬間移位
    const swapBox = (...children) => {
        const box = document.createElement('div');
        box.className = 'lf-swap';
        box.append(...children);
        return box;
    };
    const daysBox = swapBox(daysWrap);
    form.append(duration.element, daysBox);

    // 暫時＋全站就是靜音：已經靜音中的話，送出是以新期間取代，可能提早結束——要先說。
    // 放在範圍選項下面：換範圍時它會出現或收起，放上面就把剛按的那一顆推走
    const muteNote = document.createElement('div');
    muteNote.className = 'mb-3 d-none';
    function syncMuteNote() {
        const show = answers.duration === 'temporary' && answers.scope === 'site' &&
            (currentMute.failed || currentMute.mute !== null);
        if (show) {
            let note;
            if (currentMute.failed) {
                note = statusNote('warning', MUTE_UNKNOWN_TEXT);
            } else {
                const until = dateOnly(currentMute.mute.to);
                const end = muteEndDate(params.days);
                note = statusNote(end < until ? 'warning' : 'info',
                    `目前已靜音到 ${until}` + (end < until ? `，套用後會提早到 ${end} 結束` : ''));
            }
            // 面板的後果摘要已經是 status 區塊，這裡再掛一個兩塊會搶著報讀
            note.removeAttribute('role');
            muteNote.replaceChildren(note);
        }
        reveal(muteNote, show);
    }

    // ── 2. 範圍 ───────────────────────────────────────────────────────────
    const scope = segmented('範圍', TRIAGE_SCOPES, {
        value: answers.scope,
        onChange: value => { answers.scope = value; refresh(); }
    });
    const groupWrap = document.createElement('div');
    groupWrap.className = 'mb-3 d-none';
    const groupLabel = document.createElement('label');
    groupLabel.className = 'form-label lf-text-label';
    groupLabel.textContent = '主機群組';
    const groupSelect = document.createElement('select');
    groupSelect.className = 'form-select form-select-sm';
    groupLabel.htmlFor = groupSelect.id = `lf-triage-group-${Math.random().toString(36).slice(2, 8)}`;
    groupSelect.addEventListener('change', () => {
        params.hostGroupId = groupSelect.value;
        params.groupName = groupSelect.selectedOptions[0]?.textContent ?? '';
        refresh();
        loadGroupPreview();
    });
    groupWrap.append(groupLabel, groupSelect);

    const hostWrap = document.createElement('div');
    hostWrap.className = 'mb-3 d-none';
    const hostLabel = document.createElement('div');
    hostLabel.className = 'form-label lf-text-label';
    hostLabel.textContent = '主機';
    hostWrap.appendChild(hostLabel);
    // 開面板就先查主機清單：切過去才查的話，清單回來時欄位長高，下面的原因欄跟著瞬間下移
    if (scopeAvailability('host', ctx).available) {
        hostWrap.appendChild(searchableHostSelect({
            platform: null,
            onChange: value => { params.host = value; refresh(); }
        }).element);
    }
    const scopeBox = swapBox(groupWrap, hostWrap, muteNote);
    form.append(scope.element, scopeBox);

    // ── 3. 已交辦的單（沒有進行中的單就不問）──────────────────────────────
    const orders = segmented('已交辦的單', TRIAGE_ORDERS, {
        value: answers.orders,
        onChange: value => { answers.orders = value; refresh(); }
    });
    const ordersSummary = document.createElement('div');
    ordersSummary.className = 'lf-text-meta mb-1';
    ordersSummary.textContent = `這個問題目前有 ${active.orders} 張進行中交辦單、共 ${active.hosts} 件。`;
    const ordersBlock = document.createElement('div');
    ordersBlock.append(ordersSummary, orders.element);
    if (active.orders > 0) form.appendChild(ordersBlock);
    if (ordersTruncated) {
        const note = document.createElement('div');
        note.className = 'lf-hint mb-3';
        note.textContent = `進行中的單超過 ${active.ids.length} 張，逐張代為結案可能漏掉，所以不提供「代為結案」。`;
        ordersBlock.appendChild(note);
    }

    // ── 長期＋全站：結論 ─────────────────────────────────────────────────
    const conclusion = segmented('標成什麼結論', TRIAGE_CONCLUSIONS.map(c => ({ ...c, hint: '' })), {
        value: params.conclusion,
        onChange: value => { params.conclusion = value; refresh(); }
    });
    const conclusionBox = swapBox(conclusion.element);
    form.appendChild(conclusionBox);

    // ── 原因 ─────────────────────────────────────────────────────────────
    const reasonLabel = document.createElement('label');
    reasonLabel.className = 'form-label lf-text-label';
    reasonLabel.textContent = '原因（必填）';
    const reasonInput = document.createElement('textarea');
    reasonInput.className = 'form-control form-control-sm';
    reasonInput.rows = 2;
    reasonInput.maxLength = 500;
    reasonLabel.htmlFor = reasonInput.id = `lf-triage-reason-${Math.random().toString(36).slice(2, 8)}`;
    reasonInput.addEventListener('input', () => { params.reason = reasonInput.value; refresh(); });
    const reasonWrap = document.createElement('div');
    reasonWrap.className = 'mb-3';
    reasonWrap.append(reasonLabel, reasonInput);
    form.appendChild(reasonWrap);

    // ── 後果摘要與送出 ────────────────────────────────────────────────────
    const summaryBox = document.createElement('div');
    summaryBox.className = 'border rounded p-2 mb-3';
    summaryBox.setAttribute('role', 'status');
    summaryBox.setAttribute('aria-live', 'polite');
    const errorSlot = document.createElement('div');
    // 同一範圍已經有一筆抑制：就地寫出來，按「取代」才取代（面板本身就是視窗，不再疊確認框）
    const existingSlot = document.createElement('div');
    existingSlot.setAttribute('role', 'alert');
    const summaryFrame = swapBox(summaryBox, existingSlot, errorSlot);
    form.appendChild(summaryFrame);
    let replacing = null;
    let answerVersion = 0;

    form.id = 'hide-triage-form';
    const submitBtn = button('套用', { variant: 'primary', size: null, type: 'submit' });
    submitBtn.setAttribute('form', 'hide-triage-form');

    const groupPreviewGuard = createSeqGuard();
    let groupPreviewText = '';

    async function ensureGroups() {
        if (groups !== null) return;
        groups = [];
        try {
            const result = await api.get('/api/admin/host-groups', { silent: true });
            groups = (result ?? []).filter(g => g.active);
        } catch {
            groups = [];
        }
        groupSelect.replaceChildren();
        const placeholder = document.createElement('option');
        placeholder.value = '';
        placeholder.textContent = '請選擇主機群組…';
        groupSelect.appendChild(placeholder);
        for (const group of groups) {
            const option = document.createElement('option');
            option.value = String(group.groupId);
            option.textContent = group.groupName;
            groupSelect.appendChild(option);
        }
    }

    /** 指定群組時的影響面：與規則維護的抑制預覽同一個端點。取不到就不顯示，不擋套用 */
    async function loadGroupPreview() {
        groupPreviewText = '';
        const show = () => swap(summaryFrame, renderSummary);
        if (answers.scope !== 'group' || !params.hostGroupId || !ruleId) { show(); return; }
        const seq = groupPreviewGuard.next();
        try {
            const query = new URLSearchParams({ scope: 'Group', hostGroupId: String(params.hostGroupId) });
            const preview = await api.get(`/api/rules/${encodeURIComponent(ruleId)}/suppression-preview?${query}`, { silent: true });
            if (!groupPreviewGuard.isCurrent(seq)) return;
            groupPreviewText = `這個群組有 ${preview.affectedHostCount} 台主機；過去 ${preview.windowDays} 天這條規則在這些主機共命中 ${preview.recentHitCount} 次。`;
        } catch {
            if (!groupPreviewGuard.isCurrent(seq)) return;
            groupPreviewText = '';
        }
        show();
    }

    function currentPlan() {
        answers.orders = coerceOrders(answers, ctx);
        return buildTriagePlan(answers, params, ctx);
    }

    function renderSummary() {
        const plan = currentPlan();
        summaryBox.replaceChildren();
        const heading = document.createElement('div');
        heading.className = 'lf-text-label mb-1';
        heading.textContent = '套用後會發生什麼';
        summaryBox.appendChild(heading);
        if (!plan) {
            summaryBox.appendChild(roleText('lf-text-meta', '這個答案組合沒有對應的做法，請改選。'));
            return;
        }
        const lines = triageSummary(answers, params, ctx, plan);
        lines.forEach((line, index) => {
            const row = document.createElement('div');
            if (index === 0) row.className = 'lf-text-title';
            row.textContent = line;
            summaryBox.appendChild(row);
        });
        if (groupPreviewText && answers.scope === 'group') {
            const preview = document.createElement('div');
            preview.className = 'lf-text-meta';
            preview.textContent = groupPreviewText;
            summaryBox.appendChild(preview);
        }
    }

    function showExisting(old) {
        replacing = old;
        existingSlot.replaceChildren(...(old ? [statusNote('warning', `${existingSuppressionText(old)}按「取代」會換成這次的設定。`)] : []));
        submitBtn.textContent = old ? '取代' : '套用';
    }

    function refresh() {
        answerVersion++;
        // 範圍沒有可用規則時，群組與單一主機不能選；已選的要退回全站
        if (!scopeAvailability(answers.scope, ctx).available) answers.scope = 'site';
        answers.orders = coerceOrders(answers, ctx);
        duration.sync(answers.duration);
        swap(daysBox, () => reveal(daysWrap, answers.duration === 'temporary'));
        scope.sync(answers.scope, value => scopeAvailability(value, ctx));
        swap(scopeBox, () => {
            reveal(groupWrap, answers.scope === 'group');
            reveal(hostWrap, answers.scope === 'host');
            syncMuteNote();
        });
        if (answers.scope === 'group') ensureGroups();
        if (active.orders > 0) {
            orders.sync(answers.orders, value => ordersAvailability(value, answers, ctx));
        }
        swap(conclusionBox, () => {
            reveal(conclusion.element, answers.scope === 'site' && answers.duration === 'permanent');
            conclusion.sync(params.conclusion);
        });
        swap(summaryFrame, () => {
            // 改了任何答案，剛才看到的舊筆就不一定是同一個範圍
            if (replacing) showExisting(null);
            renderSummary();
        });
    }
    refresh();

    form.addEventListener('submit', async event => {
        event.preventDefault();
        errorSlot.replaceChildren();
        const problem = validateTriage(answers, params, ctx);
        if (problem) {
            errorSlot.appendChild(statusNote('error', problem));
            return;
        }
        const plan = currentPlan();
        const restore = withBusy(submitBtn, '套用中', modal.element);
        const sameOpening = holdOpening(modal.element);
        try {
            if (plan.mechanism === 'suppression') await applySuppression(plan.requests[0], sameOpening);
            else await applyPlan(plan, sameOpening);
        } finally {
            sameOpening.done();
            restore();
        }
    });

    const failureLabel = `『${issueLabel}』的不再顯示設定`;

    async function applyPlan(plan, sameOpening) {
        const outcome = await applyTriage(plan, api);
        if (outcome.failed) {
            if (outcome.done === 0) {
                reportSaveFailure(outcome.error, sameOpening, failureLabel);
                return;
            }
            // 做到一半的要誠實說，已完成的步驟不回滾
            toast(`${failureLabel}已完成 ${outcome.done} 步，第 ${outcome.done + 1} 步失敗：${outcome.error.message}已完成的設定仍然有效，請核對後再處理剩下的。`,
                'warning', sameOpening() ? undefined : 0);
            onApplied?.();
            return;
        }
        const closeOutcome = outcome.results[0]?.muteCloseOutcome;
        if (closeOutcome?.failedWorkOrderId != null) {
            toast(`『${issueLabel}』已靜音，${closeOutcome.succeeded?.length ?? 0} 張交辦單已結案；#${closeOutcome.failedWorkOrderId} 失敗，另有 ${closeOutcome.notProcessed?.length ?? 0} 張未處理。請先核對再重試。`,
                'warning', sameOpening() ? undefined : 0);
        } else {
            toast(`已用「${TRIAGE_MECHANISM_NAMES[plan.mechanism]}」不再顯示『${issueLabel}』`, 'success');
        }
        if (sameOpening()) modal.close();
        onApplied?.();
    }

    /** 抑制只有一個請求；同一範圍已經有一筆時寫在面板裡，什麼都沒改 */
    async function applySuppression(request, sameOpening) {
        const version = answerVersion;
        let blocked;
        try {
            blocked = await submitSuppression(request.path, { ...request.body, replacesCreatedAt: replacing?.createdAt });
        } catch (error) {
            reportSaveFailure(error, sameOpening, failureLabel);
            return;
        }
        if (blocked !== null) {
            if (!sameOpening()) {
                toast(`沒有套用：${failureLabel}。${existingSuppressionText(blocked.old)}`, 'warning', 0);
                return;
            }
            if (version === answerVersion) {
                showExisting(blocked.old);
            } else {
                showExisting(replacing);
                toast(`沒有套用：送出後又改了答案。${existingSuppressionText(blocked.old)}`, 'warning', 0);
            }
            return;
        }
        toast(`已用「${TRIAGE_MECHANISM_NAMES.suppression}」不再顯示『${issueLabel}』`, 'success');
        if (sameOpening()) modal.close();
        onApplied?.();
    }

    modal = showDetailModal({ title: `不再顯示這個問題：${issueLabel}`, body, size: 'modal-lg', actions: [submitBtn] });
}

/** 分流面板的唯一入口：前置請求回來前再觸發會被忽略，不會疊開第二個對話框 */
export const openHideTriage = exclusive(buildHideTriagePanel);

/** 動作按鈕（問題查詢「更多」選單與交辦單頁捷徑共用的文字與提示） */
export const HIDE_TRIAGE_ACTION = {
    text: '不再顯示這個問題…',
    title: '回答三個問題，系統選對應的做法並先說明後果'
};
