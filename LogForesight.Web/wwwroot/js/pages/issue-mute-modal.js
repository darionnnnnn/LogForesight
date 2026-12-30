/**
 * 靜音問題 modal（共用元件）：把一個問題（來源＋事件 ID）在一段期間內完全噤聲——
 * 期間內的新資料不進待辦、不告警、不列在清單，到期自動恢復。
 *
 * 只有這一份：問題查詢的「依問題」視角與問題負責與靜音頁兩個入口都走它，兩邊各寫一份
 * 遲早會漂移成兩套時長換算與必填規則（同 issue-status-reply.js 的分工理由）。
 *
 * 後端（PUT /api/admin/issue-owners/{source}/{eventId}/mute）在今天已處於靜音區間時是
 * **延長**（重設迄日，可縮短）而非新增區間，所以 currentMute 有值時只換標題與按鈕文字，
 * 送出的請求本體完全相同。
 */

import { api, getCurrentUser, hasCapability, getDisplaySettings } from '../core/api.js';
import { toast, withBusy, showDetailModal, button } from '../core/ui.js';
import { holdOpening, reportSaveFailure } from '../core/modal-guard.js';
import { statusNote } from '../core/elements.js';
import { mailNotifyText } from '../core/mail-notify.js';
import { exclusive } from '../core/async-guards.js';
import { formatDateTime, toLocalDateString } from '../core/format.js';
import { reveal } from '../core/motion.js';

/** 前五顆快捷時長；自訂以 days: null 表示，選中時才顯示天數輸入 */
const DURATION_OPTIONS = [
    { label: '1 天', days: 1 },
    { label: '1 週', days: 7 },
    { label: '1 個月', days: 30 },
    { label: '3 個月', days: 90 },
    { label: '6 個月', days: 180 },
    { label: '自訂', days: null }
];

const MIN_DAYS = 1;
const MAX_DAYS = 365;
const DEFAULT_CUSTOM_DAYS = 30;

/** 靜音區間含今天，所以迄日＝今天＋days−1（前端自己算，用於成功訊息與「會不會提早結束」的提示） */
export function muteEndDate(days) {
    const d = new Date();
    d.setDate(d.getDate() + days - 1);
    return toLocalDateString(d);
}

/**
 * 時長與迄日的關係，寫在按鈕下方：區間含今天，所以「1 週」＝今天起共 7 天、迄日是第 7 天（不是第 8 天）。
 * 天數不合法（自訂欄空白、超出範圍）時回提示範圍，不顯示迄日。
 * currentEnd＝目前靜音的迄日：送出是「取代」，選的期間比它早結束時要寫出來，否則按「延長靜音」會不知不覺縮短。
 */
function muteRangeText(days, currentEnd = null) {
    if (!Number.isInteger(days) || days < MIN_DAYS || days > MAX_DAYS) return `請輸入 ${MIN_DAYS}～${MAX_DAYS} 的天數`;
    const end = muteEndDate(days);
    return `靜音至 ${end}（含今天共 ${days} 天${currentEnd && end < currentEnd ? '，比目前的靜音短' : ''}）`;
}

export function dateOnly(value) {
    return formatDateTime(value).slice(0, 10);
}

/**
 * 查這個問題目前進行中的交辦單（張數與台數）。
 * 這是加值資訊，取不到就當作沒有單：靜音本身不該被一次列表請求失敗卡住
 * （後端仍以預設的 pause 處置既有單）。
 */
export async function loadActiveOrders(source, eventId) {
    const params = new URLSearchParams({ status: 'active', page: '1', pageSize: '100' });
    if (source) params.set('source', source);
    if (eventId !== null && eventId !== undefined) params.set('eventId', String(eventId));

    try {
        const data = await api.get(`/api/work-orders?${params}`, { silent: true });
        if (!data) return { orders: 0, hosts: 0, ids: [] };
        const items = data.items ?? [];
        // 張數取後端總數（同一問題一位處理人最多一張，實務上遠少於一頁）；台數加總本頁各單
        return {
            orders: data.total,
            hosts: items.reduce((sum, r) => sum + (r.counts?.active ?? 0), 0),
            // 本頁各單的編號（不再打擾分流的「代為結案」逐張發請求用）；少於 orders＝清單被分頁截斷，呼叫端要自己處理
            ids: items.map(r => r.workOrderId)
        };
    } catch {
        return { orders: 0, hosts: 0, ids: [] };
    }
}

/** 查不到目前靜音時的警示：靜音視窗與「不再顯示」面板同一句 */
export const MUTE_UNKNOWN_TEXT = '無法確認目前是否已靜音；若已靜音，送出後會以這次的期間取代。';

/**
 * 這個問題目前進行中的靜音（沒有為 null）。查不到回 failed：照常開窗，但要讓使用者知道送出可能是取代。
 */
export async function loadCurrentMute(source, eventId) {
    try {
        const rules = await api.get('/api/admin/issue-owners', { silent: true });
        const key = String(source ?? '').toUpperCase();
        const rule = rules.find(r => r.eventId === eventId && r.sourceName.toUpperCase() === key);
        return { mute: rule?.currentMute ?? null, failed: false };
    } catch {
        return { mute: null, failed: true };
    }
}

/**
 * @param {object} options
 * @param {string} options.source 問題來源
 * @param {number} options.eventId 事件 ID
 * @param {string} options.issueLabel 顯示用的問題標籤
 * @param {{to: string, reason: string, byAccount: string}|null} [options.currentMute] 目前靜音區間；有值＝這次是延長，
 *   null＝呼叫端確定目前沒有靜音，不傳＝呼叫端不知道，由本視窗自己查
 * @param {() => void} [options.onApplied] 套用成功後的重新載入
 */
async function buildIssueMuteModal({ source, eventId, issueLabel, currentMute, onApplied }) {
    let modal = null;   // showDetailModal 回傳的控制代碼，送出成功後以 close() 關閉
    // 呼叫端都是 click 監聽（沒有人接這個 Promise），失敗要在這裡收掉
    let user;
    try {
        user = await getCurrentUser();
    } catch {
        return;
    }
    const canClose = hasCapability(user, 'Assign') && hasCapability(user, 'Handle');
    // 結案通知要不要寄取決於交辦單通知開關：依設定說明，不承諾不一定寄出的信
    const [activeOrders, mailSettings, lookup] = await Promise.all([
        loadActiveOrders(source, eventId),
        getDisplaySettings(),
        currentMute === undefined ? loadCurrentMute(source, eventId) : { mute: currentMute, failed: false }
    ]);
    currentMute = lookup.mute;

    const isExtend = !!currentMute;
    const actionText = isExtend ? '延長靜音' : '靜音問題';

    const body = document.createElement('div');
    const form = document.createElement('form');

    // ── 1. 常駐提示：靜音做什麼、不做什麼、什麼情況該改用別的工具 ──────────
    for (const line of [
        '靜音期間的新資料不進待辦、不告警、不列在清單；到期自動恢復。',
        '靜音前就未處理的日子，到期後會回到待辦；要永久結案請改用「統一標記」。',
        '只想對某些主機或群組噤聲，請改用規則維護的「抑制」。'
    ]) {
        const hint = document.createElement('div');
        hint.className = 'lf-hint mb-2';
        hint.textContent = line;
        form.appendChild(hint);
    }

    // ── 2. 目前靜音資訊（延長情境）────────────────────────────────────────
    if (lookup.failed) {
        const unknown = statusNote('warning', MUTE_UNKNOWN_TEXT);
        unknown.classList.add('mb-2');
        form.appendChild(unknown);
    }
    if (isExtend) {
        const current = document.createElement('div');
        current.className = 'alert alert-secondary py-2';
        current.textContent = `目前靜音至 ${dateOnly(currentMute.to)}｜原因：${currentMute.reason ?? ''}` +
            `｜設定者：${currentMute.byAccount ?? ''}`;
        form.appendChild(current);
    }

    // ── 3. 時長 ───────────────────────────────────────────────────────────
    const durationLabel = document.createElement('label');
    durationLabel.className = 'form-label lf-text-label';
    durationLabel.textContent = '靜音時長';
    form.appendChild(durationLabel);

    const durationWrap = document.createElement('div');
    durationWrap.className = 'd-flex flex-wrap gap-1 mb-2';
    form.appendChild(durationWrap);

    const rangeHint = document.createElement('div');
    rangeHint.className = 'lf-hint mb-2';
    rangeHint.setAttribute('aria-live', 'polite');
    form.appendChild(rangeHint);

    const customWrap = document.createElement('div');
    customWrap.className = 'mb-3 d-none';
    const customInput = document.createElement('input');
    customInput.type = 'number';
    customInput.setAttribute('aria-label', '靜音天數');
    customInput.className = 'form-control form-control-sm';
    customInput.min = String(MIN_DAYS);
    customInput.max = String(MAX_DAYS);
    customInput.value = String(DEFAULT_CUSTOM_DAYS);
    const customHint = document.createElement('div');
    customHint.className = 'form-text';
    customHint.textContent = `天數（${MIN_DAYS}～${MAX_DAYS}）`;
    customWrap.append(customInput, customHint);
    form.appendChild(customWrap);

    let selected = DURATION_OPTIONS[1];   // 預設 1 週
    const durationButtons = [];
    for (const option of DURATION_OPTIONS) {
        const btn = button(option.label, {
            onClick: () => {
                selected = option;
                syncDuration();
            }
        });
        durationButtons.push({ option, btn });
        durationWrap.appendChild(btn);
    }

    function syncDuration() {
        for (const entry of durationButtons) {
            entry.btn.classList.toggle('active', entry.option === selected);
            entry.btn.setAttribute('aria-pressed', String(entry.option === selected));
        }
        reveal(customWrap, selected.days === null);
        rangeHint.textContent = muteRangeText(selected.days === null ? Number(customInput.value) : selected.days,
            isExtend ? dateOnly(currentMute.to) : null);
    }
    customInput.addEventListener('input', syncDuration);
    syncDuration();

    // ── 4. 原因（必填）────────────────────────────────────────────────────
    const reasonLabel = document.createElement('label');
    reasonLabel.className = 'form-label lf-text-label';
    reasonLabel.textContent = '原因（必填）';
    const reasonInput = document.createElement('textarea');
    reasonInput.className = 'form-control form-control-sm';
    reasonInput.rows = 2;
    reasonInput.setAttribute('aria-label', '靜音原因');
    reasonInput.maxLength = 500;
    const reasonError = statusNote('error', '請填寫靜音原因');
    reasonError.classList.add('d-none');
    form.append(reasonLabel, reasonInput, reasonError);

    // ── 5. 既有進行中交辦單處置（沒有單就整段不顯示）──────────────────────
    let existingOrdersValue = 'pause';
    if (activeOrders.orders > 0) {
        const section = document.createElement('div');
        section.className = 'mt-3';

        const summary = document.createElement('div');
        summary.className = 'mb-1';
        summary.textContent = `這個問題目前有 ${activeOrders.orders} 張進行中交辦單、共 ${activeOrders.hosts} 件`;
        section.appendChild(summary);

        const groupName = `lf-mute-orders-${Math.random().toString(36).slice(2, 10)}`;
        const choices = [{ value: 'pause', label: '暫停，到期自動恢復' }];
        // 代為結案要同時具 Assign 與 Handle（後端同一條規則，沒有能力送出會整筆 403 零寫入）
        if (canClose) choices.push({ value: 'close', label: '代為結案為『不處理』' });

        for (const choice of choices) {
            const wrap = document.createElement('div');
            wrap.className = 'form-check';
            const input = document.createElement('input');
            input.type = 'radio';
            input.className = 'form-check-input';
            input.name = groupName;
            input.value = choice.value;
            input.id = `${groupName}-${choice.value}`;
            input.checked = choice.value === 'pause';
            input.addEventListener('change', () => {
                if (input.checked) existingOrdersValue = choice.value;
            });
            const label = document.createElement('label');
            label.className = 'form-check-label';
            label.htmlFor = input.id;
            label.textContent = choice.label;
            wrap.append(input, label);
            section.appendChild(wrap);
        }

        if (canClose) {
            const closeNote = document.createElement('div');
            closeNote.className = 'form-text';
            closeNote.textContent = `代為結案：這些交辦單以「不處理」結案，${mailNotifyText(mailSettings, '處理人會在下一封交辦摘要收到通知', '目前未啟用交辦單通知，請自行告知處理人')}；靜音期間不派工，靜音結束後問題再出現會重新自動派工`;
            section.appendChild(closeNote);
        }

        if (!canClose) {
            const note = document.createElement('div');
            note.className = 'lf-text-meta';
            note.textContent = '代為結案需要指派與處理權限';
            section.appendChild(note);
        }

        form.appendChild(section);
    }

    // ── 6. 送出 ───────────────────────────────────────────────────────────
    form.id = 'issue-mute-form';
    const submitBtn = button(actionText, { variant: 'primary', size: null, type: 'submit' });
    submitBtn.setAttribute('form', 'issue-mute-form');

    form.addEventListener('submit', async event => {
        event.preventDefault();

        const reason = reasonInput.value.trim();
        reasonError.classList.toggle('d-none', !!reason);
        if (!reason) {
            reasonInput.focus();
            return;
        }

        let days = selected.days;
        if (days === null) {
            days = Number(customInput.value);
            if (!Number.isInteger(days) || days < MIN_DAYS || days > MAX_DAYS) {
                toast(`自訂天數請填 ${MIN_DAYS}～${MAX_DAYS} 之間的整數`, 'warning');
                return;
            }
        }

        const restore = withBusy(submitBtn, '送出中', modal.element);
        const sameOpening = holdOpening(modal.element);
        try {
            const result = await api.put(
                `/api/admin/issue-owners/${encodeURIComponent(source)}/${eventId}/mute`,
                { days, until: null, reason, existingOrders: existingOrdersValue }, { silent: true });

            const outcome = result?.muteCloseOutcome;
            if (outcome?.failedWorkOrderId != null) {
                toast(`『${issueLabel}』已靜音，${outcome.succeeded?.length ?? 0} 張交辦單已結案；#${outcome.failedWorkOrderId} 失敗，另有 ${outcome.notProcessed?.length ?? 0} 張未處理。失敗的單可能已部分更新，請先核對再重試。${outcome.failureMessage ?? ''}`,
                    'warning', sameOpening() ? undefined : 0);
                onApplied?.();
                return;
            }

            const closedSuffix = existingOrdersValue === 'close'
                ? `，${outcome?.succeeded?.length ?? 0} 張交辦單已代為結案`
                : '';
            toast(`已靜音『${issueLabel}』至 ${muteEndDate(days)}${closedSuffix}`, 'success');

            if (sameOpening()) modal.close();
            onApplied?.();
        } catch (error) {
            // modal 不關，讓使用者改完再送一次
            reportSaveFailure(error, sameOpening, `『${issueLabel}』的靜音`);
        } finally {
            sameOpening.done();
            restore();
        }
    });

    body.appendChild(form);
    modal = showDetailModal({ title: `${actionText}：${issueLabel}`, body, actions: [submitBtn] });
}

/** 靜音 modal 的唯一入口：前置資料請求回來前再觸發會被忽略，不會疊開第二個對話框 */
export const openIssueMuteModal = exclusive(buildIssueMuteModal);
