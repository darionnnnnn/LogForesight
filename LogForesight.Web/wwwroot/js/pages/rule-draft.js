/**
 * 規則編輯視窗的「AI 草擬說明」（docs/WEB-SPEC.md §9.7）：依表單當下的比對條件草擬四個知識庫欄位，
 * 只填空欄；已有內容的欄位在視窗內就地確認才覆蓋。草稿只進表單，由使用者核對後自行儲存。
 */

import { api } from '../core/api.js';
import { createSeqGuard } from '../core/async-guards.js';
import { button } from '../core/ui.js';
import { statusNote } from '../core/elements.js';
import { markModalEdited } from '../core/modal-guard.js';
import { loadAiStatus } from '../core/note-editor.js';

const FIELDS = [
    { key: 'plainExplanation', label: '白話說明' },
    { key: 'impact', label: '不處理的影響' },
    { key: 'likelyCauses', label: '常見原因' },
    { key: 'nextSteps', label: '處置步驟' }
];

const RUN_TEXT = 'AI 草擬說明';
const REVIEW_TEXT = '以下由 AI 草擬，請核對後再儲存';
const UNSURE_TEXT = 'AI 沒有把握，請自行填寫';
const FAILED_TEXT = 'AI 目前無法回應，請稍後再試';

/** 清單欄位在表單是一行一項 */
const toText = value => (Array.isArray(value) ? value.join('\n') : value ?? '').trim();

function meta(text) {
    const el = document.createElement('div');
    el.className = 'lf-text-meta';
    el.textContent = text;
    return el;
}

/**
 * @param {{trigger: HTMLButtonElement, panel: HTMLElement,
 *          fields: Record<'plainExplanation'|'impact'|'likelyCauses'|'nextSteps', HTMLTextAreaElement>,
 *          collect: () => object, onDraft: () => void}} options
 *        collect 回傳送給端點的表單內容；onDraft 在欄位或欄位提示有變動後呼叫（展開知識庫、更新摘要）
 * @returns {{open: () => void, close: () => void}} 開啟（含換一條規則）與關閉視窗時各呼叫一次
 */
export function attachRuleDraft({ trigger, panel, fields, collect, onDraft }) {
    const requestGuard = createSeqGuard();
    const statusGuard = createSeqGuard();
    const notes = {};

    for (const { key } of FIELDS) {
        const note = document.createElement('div');
        note.className = 'form-text d-none';
        fields[key].after(note);
        notes[key] = note;
        fields[key].addEventListener('input', () => setNote(key, ''));
    }

    const hints = document.createElement('div');
    const result = document.createElement('div');
    panel.append(hints, result);

    const abandon = button('放棄', {
        className: 'ms-2 d-none',
        onClick: () => {
            requestGuard.next();   // 這次回應到了也不採用
            setIdle();
        }
    });
    trigger.after(abandon);

    function setNote(key, text) {
        notes[key].textContent = text;
        notes[key].classList.toggle('d-none', !text);
    }

    function setIdle() {
        trigger.disabled = false;
        trigger.textContent = RUN_TEXT;
        abandon.classList.add('d-none');
    }

    function reset() {
        requestGuard.next();
        statusGuard.next();
        setIdle();
        result.replaceChildren();
        for (const { key } of FIELDS) setNote(key, '');
    }

    function fill(key, text) {
        fields[key].value = text;
        setNote(key, '');
        // 程式填入不會觸發使用者輸入事件：不標記的話按 Esc 會直接丟掉草稿
        markModalEdited(fields[key]);
    }

    function apply(draft) {
        const pending = [];
        let filled = 0;
        let unsure = 0;
        for (const { key, label } of FIELDS) {
            const text = toText(draft[key]);
            const current = fields[key].value.trim();
            if (!current) {
                if (text) {
                    fill(key, text);
                    filled++;
                } else {
                    setNote(key, UNSURE_TEXT);
                    unsure++;
                }
            } else if (text && text !== current) {
                pending.push({ key, label, text });
                setNote(key, `AI 草稿：${text.replaceAll('\n', '；')}`);
            }
        }

        const review = filled > 0 ? [statusNote('info', REVIEW_TEXT)] : [];
        if (pending.length > 0) {
            const names = pending.map(p => `「${p.label}」`).join('');
            const overwrite = button('覆蓋', {
                onClick: () => {
                    for (const { key, text } of pending) fill(key, text);
                    result.replaceChildren(statusNote('info', REVIEW_TEXT));
                    onDraft();
                }
            });
            const keep = button('保留原內容', {
                className: 'ms-2',
                onClick: () => {
                    for (const { key } of pending) setNote(key, '');
                    result.replaceChildren(...review);
                }
            });
            const actions = document.createElement('div');
            actions.className = 'mt-1';
            actions.append(overwrite, keep);
            result.replaceChildren(...review,
                statusNote('warning', `${names}已有內容，AI 的草稿列在欄位下方。要覆蓋嗎？`), actions);
        } else if (review.length > 0) {
            result.replaceChildren(...review);
        } else {
            result.replaceChildren(statusNote('info',
                unsure > 0 ? 'AI 沒有把握，沒有填入任何欄位' : 'AI 的草稿與目前內容相同'));
        }
        onDraft();
    }

    trigger.addEventListener('click', async () => {
        const seq = requestGuard.next();
        result.replaceChildren();
        for (const { key } of FIELDS) setNote(key, '');
        trigger.disabled = true;
        trigger.textContent = '草擬中…';
        abandon.classList.remove('d-none');

        let draft = null;
        let errorText = null;
        try {
            draft = await api.post('/api/rules/ai-draft', collect(), { silent: true });
        } catch (err) {
            // 節流（429）與輸入驗證的伺服器訊息對使用者有意義；其餘一律同一句
            errorText = err.status === 429 || err.code === 'validation_failed' ? err.message : FAILED_TEXT;
        }
        if (!requestGuard.isCurrent(seq)) return;   // 已放棄、視窗已關閉或換了一條規則
        setIdle();

        if (errorText || !draft || draft.unavailable || draft.failed) {
            result.replaceChildren(statusNote('error', errorText ?? FAILED_TEXT));
            return;
        }
        apply(draft);
    });

    return {
        open() {
            reset();
            trigger.classList.add('d-none');
            hints.replaceChildren();
            const seq = statusGuard.next();
            // 與「AI 整理」同一份狀態快取；取不到時回 null，當作不可用
            loadAiStatus().then(status => {
                if (!statusGuard.isCurrent(seq) || !status?.available) return;   // AI 未設定：按鈕不出現
                trigger.classList.remove('d-none');
                if (status.external) hints.appendChild(meta('內容會送至外部 AI 服務'));
                if (status.batchBusy) hints.appendChild(meta('AI 分析排程執行中，可能較慢'));
            });
        },
        close: reset
    };
}
